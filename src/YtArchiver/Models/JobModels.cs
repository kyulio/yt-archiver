namespace YtArchiver.Models;

public sealed class SyncRequest
{
    public string? ChannelId { get; set; } // null or empty = sync-all
    public bool DryRun { get; set; }
    public ArchiveOptions? CliOverrides { get; set; }
    public string Trigger { get; set; } = "manual"; // manual, web, scheduler
}

public sealed class LogEntry
{
    public long Seq { get; set; }
    public DateTimeOffset Timestamp { get; set; }
    public string Text { get; set; } = string.Empty;
}

public sealed class ActiveJobInfo
{
    public string ChannelId { get; set; } = string.Empty;
    public int Attempt { get; set; }
    public int MaxAttempts { get; set; }
    public bool DryRun { get; set; }
    public DateTimeOffset StartedAt { get; set; }
}

public sealed class RuntimeStatus
{
    public bool Running { get; set; }
    public string? CurrentChannel { get; set; }
    public int CurrentAttempt { get; set; }
    public int MaxAttempts { get; set; }
    public int QueuedJobs { get; set; }
    public int ActiveCount { get; set; }
    public List<ActiveJobInfo> ActiveJobs { get; set; } = [];
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int LastExitCode { get; set; }
}

public sealed class SyncResult
{
    public string ChannelId { get; set; } = string.Empty;
    public string ChannelName { get; set; } = string.Empty;
    public int ExitCode { get; set; }
    public long NewVideos { get; set; }
    public long TotalVideos { get; set; }
    public TimeSpan Duration { get; set; }
    public bool DryRun { get; set; }
    public bool Cancelled { get; set; }
}
