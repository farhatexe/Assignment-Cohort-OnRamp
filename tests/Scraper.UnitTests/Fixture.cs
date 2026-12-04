namespace Scraper.UnitTests;

/// <summary>Reads saved files from the Fixtures folder (tests never hit live sites).</summary>
internal static class Fixture
{
    public static string Read(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));
}
