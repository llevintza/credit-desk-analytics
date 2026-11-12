namespace Desk.Data.App;

/// <summary>
/// One run of the public market data ingest (ADR-0030, #545): when it ran, which as-of date it built, how it ended,
/// the rows it wrote per table and the database size after it. Written by the ingest (#546), never by the seeder, which
/// never truncates <c>app.ingest_run</c>. Kept 400 days (ADR-0030 D9).
/// </summary>
public sealed class IngestRun
{
    public const int StatusMaxLength = 16;
    /// <summary>A full hex commit id.</summary>
    public const int GitShaMaxLength = 40;

    public long RunId { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>Null while the run is in flight.</summary>
    public DateTimeOffset? FinishedAt { get; set; }
    /// <summary>The as-of date the run built; null when it failed before choosing one.</summary>
    public DateOnly? AsOfDate { get; set; }
    public string Status { get; set; } = IngestRunStatus.Running;
    /// <summary>JSON object of table name to rows written, e.g. <c>{"market.public_series": 15}</c>.</summary>
    public string? RowsByTable { get; set; }
    /// <summary><c>pg_database_size</c> after the run, in MiB.</summary>
    public decimal? DbSizeMb { get; set; }
    public string? GitSha { get; set; }
}

public static class IngestRunStatus
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    public static readonly string[] All = [Running, Succeeded, Failed];
}
