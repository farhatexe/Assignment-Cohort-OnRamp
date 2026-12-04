using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Scraper.Core.Content;

public enum ChangeKind
{
    /// <summary>First time we store this page.</summary>
    New,

    /// <summary>Content differs from the latest stored version: create a new version.</summary>
    Changed,

    /// <summary>Same content (or HTTP 304): no new version.</summary>
    Unchanged,
}

/// <summary>
/// Decides whether a fetched page is new, changed or unchanged.
/// The hash is computed on the CLEANED content (title + blocks + fields), not on the raw HTML,
/// so rotating ads, timestamps or session tokens in the markup do not create fake versions.
/// </summary>
public static class ChangeDetector
{
    private static readonly JsonSerializerOptions HashJson = new() { WriteIndented = false };

    public static string ComputeHash(CleanedPage page)
    {
        var canonical = JsonSerializer.Serialize(
            new
            {
                page.Title,
                page.Blocks,
                Fields = page.Fields.OrderBy(f => f.Key, StringComparer.Ordinal).ToList(),
            },
            HashJson);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    /// <param name="previousHash">Hash of the latest stored version, or null if none.</param>
    /// <param name="newHash">Hash of the freshly fetched content (ignored when notModified).</param>
    /// <param name="notModified">The server answered 304 to our ETag / If-Modified-Since request.</param>
    public static ChangeKind Detect(string? previousHash, string? newHash, bool notModified)
    {
        if (previousHash is null)
        {
            return notModified ? ChangeKind.Unchanged : ChangeKind.New;
        }

        if (notModified)
        {
            return ChangeKind.Unchanged;
        }

        return string.Equals(previousHash, newHash, StringComparison.Ordinal) ? ChangeKind.Unchanged : ChangeKind.Changed;
    }
}
