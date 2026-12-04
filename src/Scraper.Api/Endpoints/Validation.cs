namespace Scraper.Api.Endpoints;

/// <summary>Shared input checks; failures become a 400 ValidationProblem response.</summary>
internal static class Validation
{
    public const int MaxPageSize = 100;

    public static Dictionary<string, string[]> Paging(int page, int pageSize)
    {
        var errors = new Dictionary<string, string[]>();
        if (page < 1)
        {
            errors["page"] = ["page must be 1 or more"];
        }

        if (pageSize is < 1 or > MaxPageSize)
        {
            errors["pageSize"] = [$"pageSize must be between 1 and {MaxPageSize}"];
        }

        return errors;
    }
}
