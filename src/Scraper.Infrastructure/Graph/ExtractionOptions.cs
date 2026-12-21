namespace Scraper.Infrastructure.Graph;

/// <summary>
/// Graph extraction settings (environment: Extraction__*). Off by default, because every record
/// sent to Claude costs money: it is switched on for a run that was approved, with a spending cap.
/// Always off on SQL Server: Phase 2 needs PostgreSQL.
/// </summary>
public sealed class ExtractionOptions
{
    public const string Section = "Extraction";

    /// <summary>Run the extract consumer on the workers, accept POST /graph/extract, and queue an extract job after each new indexed version.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Stop calling the model once extraction calls (Role Extraction in ModelCalls) have cost this
    /// many US dollars in total. Records not reached are left for a later POST /graph/extract.
    /// </summary>
    public decimal MaxCostUsd { get; set; } = 5m;

    /// <summary>Extract jobs one worker runs at the same time (each makes one call per course record, one after another).</summary>
    public int Concurrency { get; set; } = 2;

    /// <summary>Attempts before a failing extract job goes to the dead-letter queue.</summary>
    public int MaxAttempts { get; set; } = 5;

    public int BaseDelaySeconds { get; set; } = 10;

    public int MaxDelaySeconds { get; set; } = 600;

    /// <summary>Output budget per record. A record's facts fit easily; a truncated answer is stored as Invalid.</summary>
    public int MaxTokens { get; set; } = 4096;

    /// <summary>
    /// How often the workers check whether the current facts changed and rebuild the graph tables (M11).
    /// This runs whenever the database is PostgreSQL, extraction on or off: it makes no model call. 0 turns it off.
    /// </summary>
    public int GraphBuildSeconds { get; set; } = 60;
}
