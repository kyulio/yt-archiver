namespace YtArchiver.Models;

public sealed class VideoEntry
{
    public string Key { get; set; } = string.Empty;          // "{channelId}:{videoId}"
    public string ChannelId { get; set; } = string.Empty;
    public string VideoId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Uploader { get; set; } = string.Empty;
    public string UploadDate { get; set; } = string.Empty;   // YYYY-MM-DD
    public int DurationSeconds { get; set; }
    public long ViewCount { get; set; }
    public long LikeCount { get; set; }
    public int CommentCount { get; set; }
    public string Description { get; set; } = string.Empty;
    public List<string> Tags { get; set; } = [];
    public string WebpageUrl { get; set; } = string.Empty;

    public string? MediaRelPath { get; set; }
    public string? MediaExt { get; set; }
    public long MediaBytes { get; set; }
    public string? ThumbnailRelPath { get; set; }
    public string? InfoJsonRelPath { get; set; }
    public List<SubtitleFileRef> Subtitles { get; set; } = [];
    public bool HasLiveChat { get; set; }
    public DateTimeOffset IndexedAt { get; set; }
}

public sealed class SubtitleFileRef
{
    public string Lang { get; set; } = string.Empty;
    public string RelPath { get; set; } = string.Empty;
}

public sealed class CatalogQuery
{
    public string? Search { get; set; }
    public string? ChannelId { get; set; }
    public string Sort { get; set; } = "date_desc"; // date_desc, date_asc, title, size_desc, views_desc, duration_desc
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 24;
}

public sealed class CatalogPageResult
{
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
    public List<VideoEntry> Items { get; set; } = [];
}

public sealed class ChannelStats
{
    public long VideoCount { get; set; }
    public long DiskBytes { get; set; }
    public string DiskSizeHuman { get; set; } = "0 B";
    public bool HasSynced { get; set; }
    public DateTimeOffset? LastSyncTime { get; set; }
    public int LastExitCode { get; set; }
}

public sealed class CommentItem
{
    public string Author { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public long LikeCount { get; set; }
    public string TimeText { get; set; } = string.Empty;
}
