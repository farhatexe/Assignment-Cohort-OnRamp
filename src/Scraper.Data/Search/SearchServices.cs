using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Scraper.Core.Search;

namespace Scraper.Data.Search;

public sealed record SearchHit(
    Guid DocumentId,
    string Url,
    string SiteKey,
    string Title,
    string SnippetHtml,
    double Rank,
    int Version,
    DateTimeOffset CrawledAt);

public sealed record SearchResult(IReadOnlyList<SearchHit> Items, int Total, int Page, int PageSize);

/// <summary>Keyword search on a real full-text index (never LIKE '%term%').</summary>
public interface ISearchService
{
    Task<SearchResult> SearchAsync(string query, string? site, int page, int pageSize, CancellationToken ct);
}

/// <summary>
/// PostgreSQL: generated tsvector column (title weighted A, body weighted B) + GIN index.
/// websearch_to_tsquery accepts Google-like syntax ("quoted phrase", -exclude, or).
/// ts_headline builds the snippet; we mark matches with control characters and HTML-encode later.
/// </summary>
public sealed class PostgresSearchService(ScraperDbContext db) : ISearchService
{
    private static readonly string HeadlineOptions =
        $"StartSel={SnippetHighlighter.Start}, StopSel={SnippetHighlighter.Stop}, MaxFragments=2, MaxWords=35, MinWords=12, FragmentDelimiter=\" … \"";

    // SQL text is constant; every user value (query, site, paging) is passed as a parameter.
    private const string From = """
        FROM "Documents" d, websearch_to_tsquery('english', @q) query
        WHERE d."SearchVector" @@ query AND NOT d."IsRemoved"
        """;

    private const string SiteFilter = """ AND d."SiteKey" = @site""";

    private const string Select = """
        SELECT d."Id", d."Url", d."SiteKey", d."Title", d."Version", d."CrawledAt",
               ts_rank(d."SearchVector", query)::float8 AS "Rank",
               ts_headline('english', d."PlainText", query, @opts) AS "Snippet"

        """;

    private const string Paging = """

        ORDER BY "Rank" DESC, d."Id"
        LIMIT @take OFFSET @skip
        """;

    public async Task<SearchResult> SearchAsync(string query, string? site, int page, int pageSize, CancellationToken ct)
    {
        var from = site is null ? From : From + SiteFilter;
        var rowsSql = Select + from + Paging;
        var countSql = "SELECT COUNT(*)::int AS \"Value\" " + from;

        var rows = await db.Database.SqlQueryRaw<Row>(
                rowsSql,
                Parameters(query, site, new NpgsqlParameter("opts", HeadlineOptions),
                    new NpgsqlParameter("take", pageSize), new NpgsqlParameter("skip", (page - 1) * pageSize)))
            .ToListAsync(ct);

        var total = await db.Database.SqlQueryRaw<int>(countSql, Parameters(query, site)).SingleAsync(ct);

        return new SearchResult(rows.Select(r => r.ToHit(SnippetHighlighter.ToSafeHtml(r.Snippet))).ToList(), total, page, pageSize);
    }

    private static object[] Parameters(string query, string? site, params DbParameter[] extra)
    {
        var list = new List<object> { new NpgsqlParameter("q", query) };
        if (site is not null)
        {
            list.Add(new NpgsqlParameter("site", site));
        }

        list.AddRange(extra);
        return list.ToArray();
    }
}

/// <summary>
/// SQL Server: full-text catalog + FULLTEXT INDEX on Documents(Title, PlainText).
/// FREETEXTTABLE does stemming and returns a RANK. SQL Server has no ts_headline equivalent,
/// so the snippet is cut and highlighted in C# around the query terms.
/// </summary>
public sealed class SqlServerSearchService(ScraperDbContext db) : ISearchService
{
    // SQL text is constant; every user value (query, site, paging) is passed as a parameter.
    private const string From = """
        FROM FREETEXTTABLE(dbo.Documents, (Title, PlainText), @q, LANGUAGE 1033) ft
        JOIN dbo.Documents d ON d.Id = ft.[KEY]
        WHERE d.IsRemoved = 0
        """;

    private const string SiteFilter = " AND d.SiteKey = @site";

    private const string Select = """
        SELECT d.Id, d.Url, d.SiteKey, d.Title, d.Version, d.CrawledAt,
               CAST(ft.[RANK] AS float) AS [Rank], d.PlainText AS Snippet

        """;

    private const string Paging = """

        ORDER BY ft.[RANK] DESC, d.Id
        OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY
        """;

    public async Task<SearchResult> SearchAsync(string query, string? site, int page, int pageSize, CancellationToken ct)
    {
        var from = site is null ? From : From + SiteFilter;
        var rowsSql = Select + from + Paging;
        var countSql = "SELECT COUNT(*) AS Value " + from;

        var rows = await db.Database.SqlQueryRaw<Row>(
                rowsSql,
                Parameters(query, site, new SqlParameter("take", pageSize), new SqlParameter("skip", (page - 1) * pageSize)))
            .ToListAsync(ct);

        var total = await db.Database.SqlQueryRaw<int>(countSql, Parameters(query, site)).SingleAsync(ct);

        var terms = SnippetHighlighter.Terms(query);
        var hits = rows.Select(r => r.ToHit(SnippetHighlighter.ToSafeHtml(SnippetHighlighter.BuildMarkedSnippet(r.Snippet, terms))));
        return new SearchResult(hits.ToList(), total, page, pageSize);
    }

    private static object[] Parameters(string query, string? site, params DbParameter[] extra)
    {
        var list = new List<object> { new SqlParameter("q", query) };
        if (site is not null)
        {
            list.Add(new SqlParameter("site", site));
        }

        list.AddRange(extra);
        return list.ToArray();
    }
}

internal sealed class Row
{
    public Guid Id { get; set; }

    public string Url { get; set; } = string.Empty;

    public string SiteKey { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public int Version { get; set; }

    public DateTimeOffset CrawledAt { get; set; }

    public double Rank { get; set; }

    public string Snippet { get; set; } = string.Empty;

    public SearchHit ToHit(string snippetHtml) => new(Id, Url, SiteKey, Title, snippetHtml, Rank, Version, CrawledAt);
}
