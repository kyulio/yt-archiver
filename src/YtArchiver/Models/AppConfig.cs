using System.Text.Json.Serialization;

namespace YtArchiver.Models;

public sealed class AppConfig
{
    public string ArchiveDir { get; set; } = string.Empty;
    public string LogDir { get; set; } = string.Empty;
    public string YtDlpBin { get; set; } = "yt-dlp";
    public string FfmpegBin { get; set; } = "ffmpeg";
    public double MaxArchiveSizeGb { get; set; } = 0; // 0 = unlimited
    public double MinFreeSpaceGb { get; set; } = 0;   // 0 = disabled
    public int MaxConcurrentJobs { get; set; } = 2;   // 1..8 parallel channel syncs

    public ArchiveOptions Defaults { get; set; } = ArchiveOptions.CreateGlobalDefaults();
    public DiscordConfig Discord { get; set; } = new();
    public SchedulerConfig Scheduler { get; set; } = new();
    public List<ChannelConfig> Channels { get; set; } = [];

    [JsonIgnore]
    public string ConfigPath { get; set; } = string.Empty;

    public static AppConfig CreateDefault(string baseDir)
    {
        var fullBase = Path.GetFullPath(baseDir);
        return new AppConfig
        {
            ConfigPath = Path.Combine(fullBase, "yt-archiver.json"),
            ArchiveDir = Path.Combine(fullBase, "archives"),
            LogDir = Path.Combine(fullBase, "logs"),
            YtDlpBin = "yt-dlp",
            FfmpegBin = "ffmpeg",
            Defaults = ArchiveOptions.CreateGlobalDefaults(),
            Discord = new DiscordConfig(),
            Scheduler = new SchedulerConfig(),
            Channels = []
        };
    }
}

public sealed class ArchiveOptions
{
    // Media & format
    public bool? DownloadVideo { get; set; }
    public bool? AudioOnly { get; set; }
    public string? VideoFormat { get; set; }
    public string? MergeFormat { get; set; }
    public int? MaxResolution { get; set; }

    // Metadata & thumbnails
    public bool? WriteInfoJson { get; set; }
    public bool? WriteDescription { get; set; }
    public bool? WriteThumbnail { get; set; }
    public bool? EmbedThumbnail { get; set; }
    public bool? EmbedMetadata { get; set; }

    // Subtitles
    public bool? WriteSubs { get; set; }
    public bool? WriteAutoSubs { get; set; }
    public string? SubLangs { get; set; }
    public string? SubFormat { get; set; }
    public bool? EmbedSubs { get; set; }

    // Comments & live chat
    public bool? WriteComments { get; set; }
    public bool? LiveChat { get; set; }

    // Rate limiting & retries
    public int? SleepInterval { get; set; }
    public int? MaxSleepInterval { get; set; }
    public int? SleepRequests { get; set; }
    public int? SleepSubtitles { get; set; }
    public string? LimitRate { get; set; }
    public int? Retries { get; set; }
    public int? FragmentRetries { get; set; }
    public int? ConcurrentFragments { get; set; }
    public int? WrapperRetries { get; set; }
    public int? WrapperRetryDelay { get; set; }

    // Authentication
    public string? CookiesFromBrowser { get; set; }
    public string? CookiesFile { get; set; }

    // Output & advanced
    public string? OutputTemplate { get; set; }
    public bool? OrganizeSubfolders { get; set; } // subtitles/, metadata/, thumbnails/ inside each video folder
    public string? ExtraArgs { get; set; }
    public double? MaxChannelSizeGb { get; set; } // null = inherit/unlimited, 0 = unlimited

    public static ArchiveOptions CreateGlobalDefaults() => new()
    {
        DownloadVideo = true,
        AudioOnly = false,
        VideoFormat = "bestvideo+bestaudio/best",
        MergeFormat = "mkv",
        MaxResolution = 0,

        WriteInfoJson = true,
        WriteDescription = true,
        WriteThumbnail = true,
        EmbedThumbnail = false,
        EmbedMetadata = true,

        WriteSubs = true,
        WriteAutoSubs = true,
        SubLangs = "ko,en",
        SubFormat = "srt/best",
        EmbedSubs = false,

        WriteComments = true,
        LiveChat = true,

        SleepInterval = 3,
        MaxSleepInterval = 8,
        SleepRequests = 1,
        SleepSubtitles = 2,
        LimitRate = "",
        Retries = 10,
        FragmentRetries = 10,
        ConcurrentFragments = 4,
        WrapperRetries = 2,
        WrapperRetryDelay = 30,

        CookiesFromBrowser = "",
        CookiesFile = "",

        OutputTemplate = "%(upload_date>%Y-%m-%d)s - %(title).120B [%(id)s]/%(upload_date>%Y-%m-%d)s - %(title).120B [%(id)s].%(ext)s",
        OrganizeSubfolders = true,
        ExtraArgs = ""
    };

    public static ArchiveOptions Resolve(ArchiveOptions global, ArchiveOptions? ch, ArchiveOptions? cli = null)
    {
        var s1 = Merge(global, ch);
        return Merge(s1, cli);
    }

    private static string? ResolveStr(string? baseVal, string? ov)
    {
        if (string.IsNullOrEmpty(ov)) return baseVal;
        return ov.Equals("none", StringComparison.OrdinalIgnoreCase) ? "" : ov;
    }

    private static ArchiveOptions Merge(ArchiveOptions g, ArchiveOptions? o)
    {
        if (o is null) return Clone(g);
        return new ArchiveOptions
        {
            DownloadVideo = o.DownloadVideo ?? g.DownloadVideo,
            AudioOnly = o.AudioOnly ?? g.AudioOnly,
            VideoFormat = ResolveStr(g.VideoFormat, o.VideoFormat),
            MergeFormat = ResolveStr(g.MergeFormat, o.MergeFormat),
            MaxResolution = o.MaxResolution ?? g.MaxResolution,

            WriteInfoJson = o.WriteInfoJson ?? g.WriteInfoJson,
            WriteDescription = o.WriteDescription ?? g.WriteDescription,
            WriteThumbnail = o.WriteThumbnail ?? g.WriteThumbnail,
            EmbedThumbnail = o.EmbedThumbnail ?? g.EmbedThumbnail,
            EmbedMetadata = o.EmbedMetadata ?? g.EmbedMetadata,

            WriteSubs = o.WriteSubs ?? g.WriteSubs,
            WriteAutoSubs = o.WriteAutoSubs ?? g.WriteAutoSubs,
            SubLangs = ResolveStr(g.SubLangs, o.SubLangs),
            SubFormat = ResolveStr(g.SubFormat, o.SubFormat),
            EmbedSubs = o.EmbedSubs ?? g.EmbedSubs,

            WriteComments = o.WriteComments ?? g.WriteComments,
            LiveChat = o.LiveChat ?? g.LiveChat,

            SleepInterval = o.SleepInterval ?? g.SleepInterval,
            MaxSleepInterval = o.MaxSleepInterval ?? g.MaxSleepInterval,
            SleepRequests = o.SleepRequests ?? g.SleepRequests,
            SleepSubtitles = o.SleepSubtitles ?? g.SleepSubtitles,
            LimitRate = ResolveStr(g.LimitRate, o.LimitRate),
            Retries = o.Retries ?? g.Retries,
            FragmentRetries = o.FragmentRetries ?? g.FragmentRetries,
            ConcurrentFragments = o.ConcurrentFragments ?? g.ConcurrentFragments,
            WrapperRetries = o.WrapperRetries ?? g.WrapperRetries,
            WrapperRetryDelay = o.WrapperRetryDelay ?? g.WrapperRetryDelay,

            CookiesFromBrowser = ResolveStr(g.CookiesFromBrowser, o.CookiesFromBrowser),
            CookiesFile = ResolveStr(g.CookiesFile, o.CookiesFile),
            OutputTemplate = ResolveStr(g.OutputTemplate, o.OutputTemplate),
            OrganizeSubfolders = o.OrganizeSubfolders ?? g.OrganizeSubfolders,
            ExtraArgs = ResolveStr(g.ExtraArgs, o.ExtraArgs),
            MaxChannelSizeGb = o.MaxChannelSizeGb ?? g.MaxChannelSizeGb
        };
    }

    public static ArchiveOptions Clone(ArchiveOptions o) => new()
    {
        DownloadVideo = o.DownloadVideo,
        AudioOnly = o.AudioOnly,
        VideoFormat = o.VideoFormat,
        MergeFormat = o.MergeFormat,
        MaxResolution = o.MaxResolution,
        WriteInfoJson = o.WriteInfoJson,
        WriteDescription = o.WriteDescription,
        WriteThumbnail = o.WriteThumbnail,
        EmbedThumbnail = o.EmbedThumbnail,
        EmbedMetadata = o.EmbedMetadata,
        WriteSubs = o.WriteSubs,
        WriteAutoSubs = o.WriteAutoSubs,
        SubLangs = o.SubLangs,
        SubFormat = o.SubFormat,
        EmbedSubs = o.EmbedSubs,
        WriteComments = o.WriteComments,
        LiveChat = o.LiveChat,
        SleepInterval = o.SleepInterval,
        MaxSleepInterval = o.MaxSleepInterval,
        SleepRequests = o.SleepRequests,
        SleepSubtitles = o.SleepSubtitles,
        LimitRate = o.LimitRate,
        Retries = o.Retries,
        FragmentRetries = o.FragmentRetries,
        ConcurrentFragments = o.ConcurrentFragments,
        WrapperRetries = o.WrapperRetries,
        WrapperRetryDelay = o.WrapperRetryDelay,
        CookiesFromBrowser = o.CookiesFromBrowser,
        CookiesFile = o.CookiesFile,
        OutputTemplate = o.OutputTemplate,
        OrganizeSubfolders = o.OrganizeSubfolders,
        ExtraArgs = o.ExtraArgs,
        MaxChannelSizeGb = o.MaxChannelSizeGb
    };
}

public sealed class ChannelConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string? FolderName { get; set; }
    public string ChannelTab { get; set; } = "all"; // all, videos, streams, shorts
    public bool Enabled { get; set; } = true;
    public ArchiveOptions Overrides { get; set; } = new();

    public string GetFolderName() => string.IsNullOrWhiteSpace(FolderName) ? Id : FolderName!;
}

public sealed class DiscordConfig
{
    public bool Enabled { get; set; } = false;
    public string WebhookUrl { get; set; } = string.Empty;
    public string BotName { get; set; } = "yt-archiver";
    public bool NotifyOnStart { get; set; } = false;
    public bool NotifyOnComplete { get; set; } = true;
    public bool NotifyOnError { get; set; } = true;
}

public sealed class SchedulerConfig
{
    public bool Enabled { get; set; } = false;
    public int IntervalMinutes { get; set; } = 360; // Every 6 hours
    public bool RunOnStartup { get; set; } = false;
}
