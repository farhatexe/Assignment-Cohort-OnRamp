using System.Text;
using System.Text.RegularExpressions;
using Scraper.Core.Content;

namespace Scraper.Core.Graph;

/// <summary>A labelled section of a course record, for example "Prerequisite" and its text.</summary>
public sealed record RecordSection(string Label, string Text);

/// <summary>
/// One course as read from a stored page, without any model: its identity and every structured fact
/// the page states (graph/ontology.md, "What is not extracted by the LLM"). <see cref="Text"/> is what
/// the extraction model reads; spans it returns must come from that text.
/// </summary>
public sealed record CourseRecord
{
    public required string Institution { get; init; }

    public required string Code { get; init; }

    /// <summary>The Course node key: "csu:CS 445", "uoft:CSC311H1", "mit:18.06:spring-2010".</summary>
    public required string Key { get; init; }

    public required string Title { get; init; }

    /// <summary>The first line of the record as the page writes it (supporting text of the rule facts).</summary>
    public required string Header { get; init; }

    public string? Credits { get; init; }

    public string? Hours { get; init; }

    public string? Term { get; init; }

    public string? Level { get; init; }

    public IReadOnlyList<string> TermsOffered { get; init; } = [];

    /// <summary>Null when the page names no department (four MIT "RES." resource pages): no placeholder node is made.</summary>
    public string? DepartmentKey { get; init; }

    public string? DepartmentName { get; init; }

    public string? DepartmentCode { get; init; }

    /// <summary>Labelled sections (Toronto's "Prerequisite", CSU's "Prerequisite:" ...), in page order.</summary>
    public IReadOnlyList<RecordSection> Sections { get; init; } = [];

    /// <summary>MIT topics from the page's own topic lists, matched to the closed list; with the line they came from.</summary>
    public IReadOnlyList<(string Topic, string Line)> PageTopics { get; init; } = [];

    /// <summary>Earlier numbers stated by the page (Toronto "Previous Course Number", MIT "(formerly 18.443)"), normalized.</summary>
    public IReadOnlyList<(string Code, string Span)> PreviousCodes { get; init; } = [];

    /// <summary>Toronto breadth categories: number, name and the line they came from.</summary>
    public IReadOnlyList<(int Number, string Name, string Span)> Breadth { get; init; } = [];

    /// <summary>The record's text for the extraction model.</summary>
    public required string Text { get; init; }

    /// <summary>
    /// Whether the record has anything only the model can read: requirement, exclusion and
    /// cross-listing sentences, or a description to take topics from. MIT records do not
    /// (their topics are on the page, and OpenCourseWare lists no requirements).
    /// </summary>
    public bool NeedsModel => Institution != "mit";
}

/// <summary>
/// Reads the course records of a stored page from its blocks and selector fields (items G4, G5 of the
/// checklist): CSU's record lines, Toronto's labelled paragraphs, MIT's "Departments" and "Topics" lists.
/// A page that is not a course page (an index page, the test site) has no records.
/// </summary>
public static partial class CourseRecords
{
    /// <summary>Toronto's labels: each is a paragraph of its own, followed by one paragraph of text.</summary>
    public static readonly IReadOnlyList<string> TorontoLabels =
    [
        "Hours", "Previous Course Number", "Prerequisite", "Corequisite", "Recommended Preparation", "Exclusion",
        "Breadth Requirements", "Distribution Requirements", "Course Experience", "University-Based Experience",
    ];

    public static IReadOnlyList<CourseRecord> Read(
        Ontology ontology, string siteKey, string title, IReadOnlyDictionary<string, string> fields, IReadOnlyList<ContentBlock> blocks)
    {
        var institution = ontology.InstitutionForSite(siteKey);
        return institution?.Key switch
        {
            "csu" => ReadCsu(ontology, fields, blocks),
            "uoft" => ReadToronto(ontology, title, blocks) is { } t ? [t] : [],
            "mit" => ReadMit(ontology, title, fields, blocks) is { } m ? [m] : [],
            _ => [],
        };
    }

    /// <summary>The text of every block, one line each (list items one line each), as the chunker writes them.</summary>
    private static IEnumerable<(ContentBlock Block, string Line)> Lines(IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var b in blocks)
        {
            if (b.Items is { Count: > 0 } items)
            {
                foreach (var i in items)
                {
                    yield return (b, i);
                }
            }
            else if (b.Text is { Length: > 0 } t)
            {
                yield return (b, t);
            }
        }
    }

    // ---- CSU: "CS 445 Introduction to Machine Learning Credits: 4 (3-2-0)" then a body paragraph
    // "Course Description: ...Prerequisite: ...Term Offered: Spring.Grade Mode: ..." ----

    private static List<CourseRecord> ReadCsu(Ontology ontology, IReadOnlyDictionary<string, string> fields, IReadOnlyList<ContentBlock> blocks)
    {
        var subject = fields.TryGetValue("subject", out var s) ? CsuSubject().Match(s) : Match.Empty;
        var records = new List<CourseRecord>();
        string? header = null;
        var body = new List<string>();

        void Flush()
        {
            if (header is not null && CsuRecord(ontology, header, body, subject) is { } r)
            {
                records.Add(r);
            }

            header = null;
            body.Clear();
        }

        foreach (var (block, line) in Lines(blocks))
        {
            if (block.Type == BlockTypes.Heading)
            {
                Flush();
                continue;
            }

            if (CsuHeader().IsMatch(line))
            {
                Flush();
                header = line;
            }
            else if (header is not null)
            {
                body.Add(line);
            }
        }

        Flush();

        // Some pages list a course twice (the "as", "jtc" and "math" pages: 289 courses, with the
        // same header). One course is one record: keep the fuller text.
        return [.. records.GroupBy(r => r.Key, StringComparer.Ordinal).Select(g => g.MaxBy(r => r.Text.Length)!)];
    }

    private static CourseRecord? CsuRecord(Ontology ontology, string header, List<string> body, Match subject)
    {
        var m = CsuHeader().Match(header);
        var code = ontology.NormalizeCode("csu", m.Groups["code"].Value);
        if (code is null)
        {
            return null;
        }

        var credits = CreditsAndHours().Match(m.Groups["credits"].Value.Trim());
        var text = string.Join(' ', body);
        var labelled = new List<RecordSection>();
        var matches = CsuLabel().Matches(text);
        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : text.Length;
            labelled.Add(new RecordSection(matches[i].Groups["label"].Value, text[start..end].Trim()));
        }

        var terms = labelled.FirstOrDefault(x => x.Label.StartsWith("Term", StringComparison.Ordinal))?.Text.TrimEnd('.') ?? string.Empty;
        var prefix = code[..code.IndexOf(' ', StringComparison.Ordinal)];
        var departmentName = subject.Success && subject.Groups["code"].Value == prefix ? subject.Groups["name"].Value.Trim() : prefix;
        return new CourseRecord
        {
            Institution = "csu",
            Code = code,
            Key = Ontology.CourseKey("csu", code),
            Title = m.Groups["title"].Value.Trim(),
            Header = header,
            Credits = credits.Success ? credits.Groups[1].Value : m.Groups["credits"].Value.Trim(),
            Hours = credits.Success && credits.Groups[2].Success ? credits.Groups[2].Value : null,
            TermsOffered = [.. TermSplit().Split(terms).Select(t => t.Trim()).Where(t => t.Length > 0)],
            DepartmentKey = $"csu:{prefix}",
            DepartmentName = departmentName,
            DepartmentCode = prefix,
            Sections = labelled,
            Text = body.Count == 0 ? header : header + "\n" + string.Join('\n', body),
        };
    }

    // ---- Toronto: title "CSC311H1: Introduction to Machine Learning"; label paragraphs ----

    private static CourseRecord? ReadToronto(Ontology ontology, string title, IReadOnlyList<ContentBlock> blocks)
    {
        var t = TorontoTitle().Match(title);
        var code = t.Success ? ontology.NormalizeCode("uoft", t.Groups["code"].Value) : null;
        if (code is null)
        {
            return null;
        }

        var sections = new List<RecordSection>();
        var description = new List<string>();
        string? label = null;
        foreach (var (_, line) in Lines(blocks))
        {
            if (TorontoLabels.Contains(line.Trim(), StringComparer.Ordinal))
            {
                label = line.Trim();
                continue;
            }

            if (label is not null)
            {
                sections.Add(new RecordSection(label, line.Trim()));
                label = null;
            }
            else
            {
                description.Add(line.Trim());
            }
        }

        string? Section(string name) => sections.FirstOrDefault(x => x.Label == name)?.Text;

        var previous = new List<(string, string)>();
        if (Section("Previous Course Number") is { } prev)
        {
            foreach (Match c in TorontoCode().Matches(prev))
            {
                if (ontology.NormalizeCode("uoft", c.Value) is { } p && p != code)
                {
                    previous.Add((p, prev));
                }
            }
        }

        var breadth = new List<(int, string, string)>();
        if (Section("Breadth Requirements") is { } b)
        {
            foreach (Match c in BreadthCategory().Matches(b))
            {
                breadth.Add((int.Parse(c.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture), c.Groups["name"].Value.Trim(), b));
            }
        }

        var text = new StringBuilder(title.Trim());
        foreach (var d in description)
        {
            text.Append('\n').Append(d);
        }

        foreach (var section in sections.Where(x => x.Label is "Prerequisite" or "Corequisite" or "Recommended Preparation" or "Exclusion"))
        {
            text.Append('\n').Append(section.Label).Append(": ").Append(section.Text);
        }

        var prefix = code[..3];
        return new CourseRecord
        {
            Institution = "uoft",
            Code = code,
            Key = Ontology.CourseKey("uoft", code),
            Title = t.Groups["title"].Value.Trim(),
            Header = title.Trim(),
            Hours = Section("Hours"),
            DepartmentKey = $"uoft:{prefix}",
            DepartmentName = prefix,
            DepartmentCode = prefix,
            Sections = sections,
            PreviousCodes = previous,
            Breadth = breadth,
            Text = text.ToString(),
        };
    }

    // ---- MIT: courseNumber "18.06 | Spring 2010 | Undergraduate"; "Departments" and "Topics" lists ----

    private static CourseRecord? ReadMit(Ontology ontology, string title, IReadOnlyDictionary<string, string> fields, IReadOnlyList<ContentBlock> blocks)
    {
        if (!fields.TryGetValue("courseNumber", out var number))
        {
            return null;
        }

        var parts = number.Split('|', StringSplitOptions.TrimEntries);
        var code = ontology.NormalizeCode("mit", parts[0]);
        if (code is null)
        {
            return null;
        }

        var term = parts.Length > 1 ? parts[1] : null;
        string? heading = null;
        string? department = null;
        var topics = new List<(string, string)>();
        var description = new List<string>();
        foreach (var block in blocks)
        {
            if (block.Type == BlockTypes.Heading)
            {
                heading = block.Text?.Trim();
                continue;
            }

            if (heading == "Departments" && department is null && block.Items is { Count: > 0 } d)
            {
                department = d[0].Trim();
            }
            else if (heading == "Topics" && block.Items is { } items)
            {
                foreach (var line in items)
                {
                    foreach (var topic in ontology.SplitTopics(line))
                    {
                        if (!topics.Exists(x => x.Item1 == topic))
                        {
                            topics.Add((topic, line));
                        }
                    }
                }
            }
            else if (heading == "Course Description" && block.Text is { Length: > 0 } p)
            {
                description.Add(p.Trim());
            }
        }

        var previous = new List<(string, string)>();
        if (Formerly().Match(parts[0]) is { Success: true } f && ontology.NormalizeCode("mit", f.Groups[1].Value) is { } old && old != code)
        {
            previous.Add((old, number));
        }

        return new CourseRecord
        {
            Institution = "mit",
            Code = code,
            Key = Ontology.CourseKey("mit", code, term),
            Title = title.Trim(),
            Header = number,
            Term = term,
            Level = parts.Length > 2 ? parts[2] : null,
            DepartmentKey = department is null ? null : $"mit:{Ontology.Slug(department)}",
            DepartmentName = department,
            PageTopics = topics,
            PreviousCodes = previous,
            Text = string.Join('\n', [title.Trim(), .. description]),
        };
    }

    [GeneratedRegex(@"^(?<code>[A-Z]{1,4} \d{3}[A-Z0-9]{0,2}) (?<title>.*?)\s*Credits?: (?<credits>.+)$")]
    private static partial Regex CsuHeader();

    [GeneratedRegex(@"^(?<name>.*?)(?:-[A-Z]{1,4})?\s*\((?<code>[A-Z]{1,4})\)\s*$")]
    private static partial Regex CsuSubject();

    [GeneratedRegex(@"^(\S+)\s*(?:\((.*)\))?$")]
    private static partial Regex CreditsAndHours();

    [GeneratedRegex(@"(?<label>Course Description|Prerequisite|Corequisite|Registration Information|Restrictions?|Terms? Offered|Grade Modes?|Special Course Fee|Also Offered As|Additional Information|Credit allowed for only one of the following|Credit not allowed for both):\s*")]
    private static partial Regex CsuLabel();

    [GeneratedRegex(@",|\band\b")]
    private static partial Regex TermSplit();

    [GeneratedRegex(@"^(?<code>[A-Z]{3}[A-D0-9]\d{2}[HY]\d):\s*(?<title>.+)$")]
    private static partial Regex TorontoTitle();

    [GeneratedRegex(@"[A-Z]{3}[A-D0-9]\d{2}[HY]\d")]
    private static partial Regex TorontoCode();

    [GeneratedRegex(@"(?<name>[A-Z][^()+]*?)\s*\((?<n>[1-5])\)")]
    private static partial Regex BreadthCategory();

    [GeneratedRegex(@"\(formerly ([^)]+)\)", RegexOptions.IgnoreCase)]
    private static partial Regex Formerly();
}
