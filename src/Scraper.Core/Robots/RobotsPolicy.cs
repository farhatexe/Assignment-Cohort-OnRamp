namespace Scraper.Core.Robots;

/// <summary>
/// A parsed robots.txt file, following RFC 9309:
/// - the most specific user-agent group wins ("*" is the fallback);
/// - the longest matching rule wins, and Allow wins a tie;
/// - "*" matches any characters and "$" anchors the end of the path.
/// </summary>
public sealed class RobotsPolicy
{
    private readonly List<Group> _groups;

    private RobotsPolicy(List<Group> groups) => _groups = groups;

    /// <summary>Used when robots.txt is missing (4xx): everything is allowed.</summary>
    public static RobotsPolicy AllowAll { get; } = new([]);

    /// <summary>Used when robots.txt cannot be fetched (5xx / network): crawl nothing.</summary>
    public static RobotsPolicy DisallowAll { get; } = new([new Group(["*"], [new Rule("/", false)], null)]);

    public static RobotsPolicy Parse(string? content)
    {
        var groups = new List<Group>();
        List<string>? agents = null;
        List<Rule>? rules = null;
        double? delay = null;
        var lastWasAgent = false;

        foreach (var rawLine in (content ?? string.Empty).Split('\n'))
        {
            var line = rawLine;
            var hash = line.IndexOf('#', StringComparison.Ordinal);
            if (hash >= 0)
            {
                line = line[..hash];
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();

            if (key == "user-agent")
            {
                if (!lastWasAgent)
                {
                    Flush();
                    agents = [];
                    rules = [];
                    delay = null;
                }

                agents!.Add(value.ToLowerInvariant());
                lastWasAgent = true;
                continue;
            }

            lastWasAgent = false;
            if (agents is null)
            {
                continue; // rule before any user-agent line: ignored by the RFC
            }

            switch (key)
            {
                case "allow" when value.Length > 0:
                    rules!.Add(new Rule(value, true));
                    break;
                case "disallow" when value.Length > 0:
                    rules!.Add(new Rule(value, false));
                    break;
                case "crawl-delay" when double.TryParse(value, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var seconds):
                    delay = seconds;
                    break;
            }
        }

        Flush();
        return new RobotsPolicy(groups);

        void Flush()
        {
            if (agents is { Count: > 0 })
            {
                groups.Add(new Group(agents, rules ?? [], delay));
            }
        }
    }

    public bool IsAllowed(string userAgent, string pathAndQuery)
    {
        var group = FindGroup(userAgent);
        if (group is null)
        {
            return true;
        }

        if (pathAndQuery == "/robots.txt")
        {
            return true;
        }

        Rule? best = null;
        foreach (var rule in group.Rules)
        {
            if (!Matches(rule.Pattern, pathAndQuery))
            {
                continue;
            }

            if (best is null ||
                rule.Pattern.Length > best.Pattern.Length ||
                (rule.Pattern.Length == best.Pattern.Length && rule.Allow))
            {
                best = rule;
            }
        }

        return best?.Allow ?? true;
    }

    public double? CrawlDelaySeconds(string userAgent) => FindGroup(userAgent)?.CrawlDelay;

    private Group? FindGroup(string userAgent)
    {
        // Product token = first word of the User-Agent, e.g. "BookScraper" from "BookScraper/1.0 (+mailto:..)".
        var token = userAgent.Split('/', ' ')[0].ToLowerInvariant();
        return _groups.FirstOrDefault(g => g.Agents.Any(a => a != "*" && token.Contains(a, StringComparison.Ordinal)))
            ?? _groups.FirstOrDefault(g => g.Agents.Contains("*"));
    }

    internal static bool Matches(string pattern, string path)
    {
        var anchored = pattern.EndsWith('$');
        if (anchored)
        {
            pattern = pattern[..^1];
        }

        return Match(pattern, 0, path, 0, anchored);
    }

    private static bool Match(string pattern, int pi, string path, int si, bool anchored)
    {
        while (pi < pattern.Length)
        {
            if (pattern[pi] == '*')
            {
                for (var k = si; k <= path.Length; k++)
                {
                    if (Match(pattern, pi + 1, path, k, anchored))
                    {
                        return true;
                    }
                }

                return false;
            }

            if (si >= path.Length || pattern[pi] != path[si])
            {
                return false;
            }

            pi++;
            si++;
        }

        return !anchored || si == path.Length;
    }

    private sealed record Rule(string Pattern, bool Allow);

    private sealed record Group(List<string> Agents, List<Rule> Rules, double? CrawlDelay);
}
