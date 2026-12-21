using System.Text.Json;
using YtArchiver.Models;
using YtArchiver.Services;
using YtArchiver.Web;

var (configPath, remainingArgs) = ExtractGlobalConfigFlag(args);
if (remainingArgs.Count == 0 || remainingArgs[0] is "-h" or "--help" or "help")
{
    PrintUsage();
    return 0;
}

var cmd = remainingArgs[0].ToLowerInvariant();
var cmdArgs = remainingArgs.Skip(1).ToList();

if (cmd == "init")
{
    return RunInit(configPath, cmdArgs);
}

var resolvedCfgPath = configPath ?? Path.Combine(Directory.GetCurrentDirectory(), "yt-archiver.json");
var store = new ConfigStore(resolvedCfgPath);

return cmd switch
{
    "doctor" => RunDoctor(store),
    "add" => RunAdd(store, cmdArgs),
    "edit" => RunEdit(store, cmdArgs),
    "remove" or "rm" => RunRemove(store, cmdArgs),
    "list" or "ls" => RunList(store),
    "status" => RunStatus(store),
    "sync" => await RunSyncAsync(store, cmdArgs, all: false),
    "sync-all" => await RunSyncAsync(store, cmdArgs, all: true),
    "logs" => RunLogs(store, cmdArgs),
    "search" => await RunSearchAsync(store, cmdArgs),
    "reindex" => await RunReindexAsync(store),
    "config" => RunConfig(store, cmdArgs),
    "discord" => await RunDiscordAsync(store, cmdArgs),
    "schedule" => RunSchedule(store, cmdArgs),
    "serve" => await RunServeAsync(resolvedCfgPath, cmdArgs),
    _ => UnknownCommand(cmd)
};

static int UnknownCommand(string cmd)
{
    Console.Error.WriteLine($"Unknown command: {cmd}\n");
    PrintUsage();
    return 1;
}

static (string? ConfigPath, List<string> Remaining) ExtractGlobalConfigFlag(string[] argv)
{
    string? cfg = null;
    var rest = new List<string>();
    for (var i = 0; i < argv.Length; i++)
    {
        if ((argv[i] is "-c" or "--config") && i + 1 < argv.Length && rest.Count == 0)
        {
            cfg = argv[++i];
        }
        else
        {
            rest.Add(argv[i]);
        }
    }
    return (cfg, rest);
}

static int RunInit(string? configPath, List<string> args)
{
    var dir = Directory.GetCurrentDirectory();
    for (var i = 0; i < args.Count; i++)
    {
        if (args[i] == "--dir" && i + 1 < args.Count) dir = Path.GetFullPath(args[++i]);
    }
    var targetCfg = configPath ?? Path.Combine(dir, "yt-archiver.json");
    if (File.Exists(targetCfg))
    {
        Console.WriteLine($"Config already exists: {targetCfg}");
        return 0;
    }

    var store = new ConfigStore(targetCfg);
    store.Update(cfg =>
    {
        cfg.ArchiveDir = Path.Combine(dir, "archives");
        cfg.LogDir = Path.Combine(dir, "logs");
        Directory.CreateDirectory(cfg.ArchiveDir);
        Directory.CreateDirectory(cfg.LogDir);
    });
    var snap = store.Snapshot();
    Console.WriteLine("Initialized yt-archiver:");
    Console.WriteLine($"  Config   : {snap.ConfigPath}");
    Console.WriteLine($"  Archives : {snap.ArchiveDir}");
    Console.WriteLine($"  Logs     : {snap.LogDir}");
    return 0;
}

static int RunDoctor(ConfigStore store)
{
    var r = DoctorService.Inspect(store.Snapshot());
    Console.WriteLine("=== yt-archiver Doctor ===");
    Console.WriteLine($"OS          : {r.OsDescription}");
    Console.WriteLine($"Config file : {r.ConfigPath} ({(r.ConfigExists ? "found" : "not created yet - run 'init'")})");
    Console.WriteLine($"Archive dir : {r.ArchiveDir}");
    Console.WriteLine(r.YtDlpVersion is not null
        ? $"[OK]   yt-dlp  : {r.YtDlpVersion}"
        : $"[FAIL] yt-dlp  : not found\n       Install : {r.InstallHint}");
    Console.WriteLine(r.FfmpegVersion is not null
        ? $"[OK]   ffmpeg  : {r.FfmpegVersion}"
        : $"[WARN] ffmpeg  : not found\n       Install : {r.InstallHint}");
    Console.WriteLine(r.JsRuntime is not null
        ? $"[OK]   JS      : {r.JsRuntime}"
        : "[INFO] JS runtime (deno/node) not found (optional)");
    Console.WriteLine($"[INFO] Disk free: {r.DiskFreeHuman}");
    Console.WriteLine($"[INFO] Channels : {r.ChannelCount}");
    return r.YtDlpVersion is not null ? 0 : 1;
}

static int RunAdd(ConfigStore store, List<string> args)
{
    if (args.Count == 0)
    {
        Console.Error.WriteLine("Usage: yt-archiver add <url> [--id <slug>] [--name <name>] [options]");
        return 1;
    }

    var ch = new ChannelConfig { Url = args[0], Enabled = true };
    if (!ParseArchiveFlags(args, 1, ch.Overrides, ch, out _)) return 1;
    if (!store.TryAddChannel(ch, out var err))
    {
        Console.Error.WriteLine($"Error: {err}");
        return 1;
    }
    Console.WriteLine($"Added channel '{ch.Id}' ({ch.Url})");
    return 0;
}

static int RunEdit(ConfigStore store, List<string> args)
{
    if (args.Count == 0)
    {
        Console.Error.WriteLine("Usage: yt-archiver edit <id> [options]");
        return 1;
    }
    var id = args[0];
    var ok = store.TryUpdateChannel(id, ch =>
    {
        if (!ParseArchiveFlags(args, 1, ch.Overrides, ch, out _))
            throw new ArgumentException("Invalid flags");
    }, out var err);

    if (!ok)
    {
        Console.Error.WriteLine($"Error: {err}");
        return 1;
    }
    Console.WriteLine($"Updated channel '{id}'.");
    return 0;
}

static int RunRemove(ConfigStore store, List<string> args)
{
    if (args.Count == 0)
    {
        Console.Error.WriteLine("Usage: yt-archiver remove <id>");
        return 1;
    }
    if (!store.RemoveChannel(args[0]))
    {
        Console.Error.WriteLine($"Channel not found: {args[0]}");
        return 1;
    }
    Console.WriteLine($"Removed channel '{args[0]}' from config (archived files kept on disk).");
    return 0;
}

static int RunList(ConfigStore store)
{
    var cfg = store.Snapshot();
    if (cfg.Channels.Count == 0)
    {
        Console.WriteLine("No channels configured. Add one with:\n  yt-archiver add https://www.youtube.com/@channel");
        return 0;
    }
    Console.WriteLine($"{"ID",-18} {"STATE",-8} {"VIDEOS",7} {"SIZE",10} {"LAST SYNC",-19} URL");
    Console.WriteLine(new string('-', 92));
    foreach (var ch in cfg.Channels)
    {
        var st = ArchiverService.GetChannelStats(cfg, ch.Id);
        var ts = st.HasSynced ? st.LastSyncTime!.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "never";
        Console.WriteLine($"{ch.Id,-18} {(ch.Enabled ? "enabled" : "paused"),-8} {st.VideoCount,7} {st.DiskSizeHuman,10} {ts,-19} {ch.Url}");
    }
    return 0;
}

static int RunStatus(ConfigStore store)
{
    var cfg = store.Snapshot();
    long totalVideos = 0, totalBytes = 0;
    foreach (var ch in cfg.Channels)
    {
        var st = ArchiverService.GetChannelStats(cfg, ch.Id);
        totalVideos += st.VideoCount;
        totalBytes += st.DiskBytes;
    }
    Console.WriteLine("=== Archive Status ===");
    Console.WriteLine($"Channels        : {cfg.Channels.Count} total ({cfg.Channels.Count(c => c.Enabled)} enabled)");
    Console.WriteLine($"Archived videos : {totalVideos}");
    Console.WriteLine($"Archive size    : {ConfigStore.FormatBytes(totalBytes)}");
    Console.WriteLine($"Disk free       : {ConfigStore.FormatBytes(DoctorService.GetDiskFreeBytes(cfg.ArchiveDir))}");
    Console.WriteLine($"Discord webhook : {(cfg.Discord.Enabled ? "enabled" : "disabled")}");
    Console.WriteLine($"Built-in sched  : {(cfg.Scheduler.Enabled ? $"every {cfg.Scheduler.IntervalMinutes}m" : "disabled")}\n");
    return RunList(store);
}

static async Task<int> RunSyncAsync(ConfigStore store, List<string> args, bool all)
{
    var overrides = new ArchiveOptions();
    string? targetId = null;
    var startIdx = 0;
    if (!all)
    {
        if (args.Count == 0)
        {
            Console.Error.WriteLine("Usage: yt-archiver sync <id> [--dry-run] [option overrides]");
            return 1;
        }
        targetId = args[0];
        startIdx = 1;
    }

    if (!ParseArchiveFlags(args, startIdx, overrides, null, out var dryRun)) return 1;

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    var discord = new DiscordNotifier();
    var archiver = new ArchiverService(store, discord);
    var catalog = new CatalogService(store);
    archiver.ChannelSynced += async chId => await catalog.ReindexChannelAsync(chId);

    if (all)
    {
        return await archiver.SyncAllAsync(overrides, dryRun, echoStdout: true, cts.Token);
    }

    var cfg = store.Snapshot();
    var ch = cfg.Channels.FirstOrDefault(c => c.Id.Equals(targetId, StringComparison.Ordinal));
    if (ch is null)
    {
        Console.Error.WriteLine($"Channel not found: {targetId}");
        return 1;
    }
    var res = await archiver.SyncChannelAsync(cfg, ch, overrides, dryRun, echoStdout: true, cts.Token);
    return res.ExitCode;
}

static int RunLogs(ConfigStore store, List<string> args)
{
    if (args.Count == 0 || !ConfigStore.IsValidChannelId(args[0]))
    {
        Console.Error.WriteLine("Usage: yt-archiver logs <channel_id>");
        return 1;
    }
    var text = ArchiverService.ReadChannelLogTail(store.Snapshot(), args[0]);
    Console.WriteLine(string.IsNullOrEmpty(text) ? $"No logs found for '{args[0]}'." : text);
    return 0;
}

static async Task<int> RunSearchAsync(ConfigStore store, List<string> args)
{
    var catalog = new CatalogService(store);
    if (catalog.Count == 0) await catalog.RebuildAllAsync();

    var query = string.Join(' ', args);
    var res = catalog.Search(new CatalogQuery { Search = query, PageSize = 30 });
    Console.WriteLine($"Found {res.Total} video(s) for \"{query}\":\n");
    foreach (var v in res.Items)
    {
        Console.WriteLine($"[{v.UploadDate}] ({v.ChannelId}) {v.Title}");
        Console.WriteLine($"  ID: {v.VideoId} | Size: {ConfigStore.FormatBytes(v.MediaBytes)} | {v.WebpageUrl}");
    }
    return 0;
}

static async Task<int> RunReindexAsync(ConfigStore store)
{
    var catalog = new CatalogService(store);
    var count = await catalog.RebuildAllAsync();
    Console.WriteLine($"Indexed {count} archived video(s).");
    return 0;
}

static int RunConfig(ConfigStore store, List<string> args)
{
    if (args.Count == 0 || args[0] == "show")
    {
        Console.WriteLine(JsonSerializer.Serialize(store.Snapshot(), ConfigStore.JsonOptions));
        return 0;
    }
    if (args[0] == "set" && args.Count >= 3)
    {
        var key = args[1].ToLowerInvariant();
        var val = args[2];
        var ok = true;
        store.Update(cfg =>
        {
            switch (key)
            {
                case "archive_dir": cfg.ArchiveDir = ConfigStore.ExpandPath(val); break;
                case "log_dir": cfg.LogDir = ConfigStore.ExpandPath(val); break;
                case "max_archive_size_gb": cfg.MaxArchiveSizeGb = Math.Max(0, double.Parse(val, System.Globalization.CultureInfo.InvariantCulture)); break;
                case "min_free_space_gb": cfg.MinFreeSpaceGb = Math.Max(0, double.Parse(val, System.Globalization.CultureInfo.InvariantCulture)); break;
                case "max_concurrent_jobs": cfg.MaxConcurrentJobs = Math.Clamp(int.Parse(val), 1, 8); break;
                case "yt_dlp_bin": cfg.YtDlpBin = val; break;
                case "ffmpeg_bin": cfg.FfmpegBin = val; break;
                case "discord_enabled": cfg.Discord.Enabled = ParseBool(val); break;
                case "discord_webhook": cfg.Discord.WebhookUrl = val; break;
                case "scheduler_enabled": cfg.Scheduler.Enabled = ParseBool(val); break;
                case "scheduler_interval_minutes": cfg.Scheduler.IntervalMinutes = int.Parse(val); break;
                default:
                    ok = ApplyOptionKeyValue(cfg.Defaults, key, val);
                    break;
            }
        });
        if (!ok)
        {
            Console.Error.WriteLine($"Unknown config key: {key}");
            return 1;
        }
        Console.WriteLine($"Updated {key} = {val}");
        return 0;
    }
    Console.Error.WriteLine("Usage: yt-archiver config show | config set <key> <value>");
    return 1;
}

static async Task<int> RunDiscordAsync(ConfigStore store, List<string> args)
{
    if (args.Count > 0 && args[0] == "test")
    {
        var notifier = new DiscordNotifier();
        var (ok, msg) = await notifier.SendTestAsync(store.Snapshot().Discord);
        Console.WriteLine(msg);
        return ok ? 0 : 1;
    }
    Console.Error.WriteLine("Usage: yt-archiver discord test");
    return 1;
}

static int RunSchedule(ConfigStore store, List<string> args)
{
    if (args.Count == 0)
    {
        Console.Error.WriteLine("Usage: yt-archiver schedule <systemd|systemd-web|cron|windows> [--interval <spec>|--expr <cron>] [--install]");
        return 1;
    }
    var mode = args[0].ToLowerInvariant();
    string? spec = null;
    var install = false;
    for (var i = 1; i < args.Count; i++)
    {
        if (args[i] is "--interval" or "--expr" && i + 1 < args.Count) spec = args[++i];
        else if (args[i] == "--install") install = true;
    }
    var cfg = store.Snapshot();

    if (mode == "systemd")
    {
        if (install)
        {
            var (ok, msg) = OsScheduleGenerator.InstallSystemd(cfg, spec);
            Console.WriteLine(msg);
            return ok ? 0 : 1;
        }
        var (svc, tmr) = OsScheduleGenerator.GenerateSystemd(cfg, spec);
        Console.WriteLine($"# ~/.config/systemd/user/yt-archiver.service\n{svc}\n# ~/.config/systemd/user/yt-archiver.timer\n{tmr}");
        return 0;
    }
    if (mode == "systemd-web")
    {
        Console.WriteLine(OsScheduleGenerator.GenerateSystemdWebService(cfg));
        return 0;
    }
    if (mode == "cron")
    {
        if (install)
        {
            var (ok, msg) = OsScheduleGenerator.InstallCron(cfg, spec);
            Console.WriteLine(msg);
            return ok ? 0 : 1;
        }
        Console.WriteLine(OsScheduleGenerator.GenerateCron(cfg, spec));
        return 0;
    }
    if (mode == "windows")
    {
        Console.WriteLine(OsScheduleGenerator.GenerateWindowsTask(cfg, spec));
        return 0;
    }

    Console.Error.WriteLine($"Unknown schedule mode: {mode}");
    return 1;
}

static async Task<int> RunServeAsync(string cfgPath, List<string> args)
{
    var host = "127.0.0.1";
    var port = 8080;
    for (var i = 0; i < args.Count; i++)
    {
        if (args[i] == "--host" && i + 1 < args.Count) host = args[++i];
        else if (args[i] == "--port" && i + 1 < args.Count && int.TryParse(args[++i], out var p)) port = p;
    }

    var store = new ConfigStore(cfgPath);
    if (!File.Exists(cfgPath))
    {
        var snap = store.Snapshot();
        Directory.CreateDirectory(snap.ArchiveDir);
        Directory.CreateDirectory(snap.LogDir);
        store.Save();
    }

    var discord = new DiscordNotifier();
    var archiver = new ArchiverService(store, discord);
    var catalog = new CatalogService(store);
    var worker = new ArchiverBackgroundWorker(archiver, store, catalog);
    var server = new WebServer(store, archiver, catalog, discord);

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        archiver.RequestStop();
        cts.Cancel();
    };

    Console.WriteLine($"yt-archiver Web Dashboard running at http://{host}:{port}");
    Console.WriteLine($"Config file : {store.ConfigPath}");
    Console.WriteLine("Press Ctrl+C to stop.");

    var workerTask = worker.RunAsync(cts.Token);
    var serverTask = server.RunAsync(host, port, cts.Token);

    try
    {
        await Task.WhenAll(workerTask, serverTask);
    }
    catch (OperationCanceledException)
    {
    }
    Console.WriteLine("Shutting down yt-archiver web server.");
    return 0;
}

static bool ParseBool(string s)
    => s.Equals("true", StringComparison.OrdinalIgnoreCase) || s is "1" or "yes" or "on";

static bool ApplyOptionKeyValue(ArchiveOptions o, string key, string val)
{
    bool? ParseNullableBool(string v) => v.Equals("inherit", StringComparison.OrdinalIgnoreCase) ? null : ParseBool(v);
    int? ParseNullableInt(string v) => v.Equals("inherit", StringComparison.OrdinalIgnoreCase) ? null : int.Parse(v);

    switch (key.ToLowerInvariant())
    {
        case "download_video": o.DownloadVideo = ParseNullableBool(val); return true;
        case "audio_only": o.AudioOnly = ParseNullableBool(val); return true;
        case "video_format": o.VideoFormat = val; return true;
        case "merge_format": o.MergeFormat = val; return true;
        case "max_resolution": o.MaxResolution = ParseNullableInt(val); return true;
        case "write_info_json": o.WriteInfoJson = ParseNullableBool(val); return true;
        case "write_description": o.WriteDescription = ParseNullableBool(val); return true;
        case "write_thumbnail": o.WriteThumbnail = ParseNullableBool(val); return true;
        case "embed_thumbnail": o.EmbedThumbnail = ParseNullableBool(val); return true;
        case "embed_metadata": o.EmbedMetadata = ParseNullableBool(val); return true;
        case "write_subs": o.WriteSubs = ParseNullableBool(val); return true;
        case "write_auto_subs": o.WriteAutoSubs = ParseNullableBool(val); return true;
        case "sub_langs": o.SubLangs = val; return true;
        case "sub_format": o.SubFormat = val; return true;
        case "embed_subs": o.EmbedSubs = ParseNullableBool(val); return true;
        case "write_comments": o.WriteComments = ParseNullableBool(val); return true;
        case "live_chat": o.LiveChat = ParseNullableBool(val); return true;
        case "sleep_interval": o.SleepInterval = ParseNullableInt(val); return true;
        case "max_sleep_interval": o.MaxSleepInterval = ParseNullableInt(val); return true;
        case "sleep_requests": o.SleepRequests = ParseNullableInt(val); return true;
        case "sleep_subtitles": o.SleepSubtitles = ParseNullableInt(val); return true;
        case "limit_rate": o.LimitRate = val; return true;
        case "retries": o.Retries = ParseNullableInt(val); return true;
        case "fragment_retries": o.FragmentRetries = ParseNullableInt(val); return true;
        case "concurrent_fragments": o.ConcurrentFragments = ParseNullableInt(val); return true;
        case "wrapper_retries": o.WrapperRetries = ParseNullableInt(val); return true;
        case "wrapper_retry_delay": o.WrapperRetryDelay = ParseNullableInt(val); return true;
        case "cookies_from_browser": o.CookiesFromBrowser = val; return true;
        case "cookies_file": o.CookiesFile = val; return true;
        case "output_template": o.OutputTemplate = val; return true;
        case "organize_subfolders": o.OrganizeSubfolders = ParseNullableBool(val); return true;
        case "extra_args": o.ExtraArgs = val; return true;
        case "max_channel_size_gb": o.MaxChannelSizeGb = val.Equals("inherit", StringComparison.OrdinalIgnoreCase) ? null : Math.Max(0, double.Parse(val, System.Globalization.CultureInfo.InvariantCulture)); return true;
        default: return false;
    }
}

static bool ParseArchiveFlags(
    List<string> args,
    int startIdx,
    ArchiveOptions opts,
    ChannelConfig? ch,
    out bool dryRun)
{
    dryRun = false;
    for (var i = startIdx; i < args.Count; i++)
    {
        var a = args[i];
        switch (a)
        {
            case "--dry-run": dryRun = true; break;
            case "--id" when ch is not null && i + 1 < args.Count: ch.Id = args[++i]; break;
            case "--name" when ch is not null && i + 1 < args.Count: ch.Name = args[++i]; break;
            case "--url" when ch is not null && i + 1 < args.Count: ch.Url = args[++i]; break;
            case "--folder" when ch is not null && i + 1 < args.Count: ch.FolderName = args[++i]; break;
            case "--tab" when ch is not null && i + 1 < args.Count: ch.ChannelTab = args[++i]; break;
            case "--enable" when ch is not null: ch.Enabled = true; break;
            case "--disable" when ch is not null: ch.Enabled = false; break;
            case "--video": opts.DownloadVideo = true; opts.AudioOnly = false; break;
            case "--no-video": opts.DownloadVideo = false; opts.AudioOnly = false; break;
            case "--audio-only": opts.DownloadVideo = true; opts.AudioOnly = true; break;
            case "--no-audio-only": opts.AudioOnly = false; break;
            case "--max-res" when i + 1 < args.Count: opts.MaxResolution = int.Parse(args[++i]); break;
            case "--merge-format" when i + 1 < args.Count: opts.MergeFormat = args[++i]; break;
            case "--metadata": opts.WriteInfoJson = true; opts.WriteDescription = true; break;
            case "--no-metadata": opts.WriteInfoJson = false; opts.WriteDescription = false; break;
            case "--thumbnail": opts.WriteThumbnail = true; break;
            case "--no-thumbnail": opts.WriteThumbnail = false; break;
            case "--embed-thumbnail": opts.EmbedThumbnail = true; break;
            case "--no-embed-thumbnail": opts.EmbedThumbnail = false; break;
            case "--subs": opts.WriteSubs = true; break;
            case "--no-subs": opts.WriteSubs = false; opts.WriteAutoSubs = false; break;
            case "--auto-subs": opts.WriteAutoSubs = true; break;
            case "--no-auto-subs": opts.WriteAutoSubs = false; break;
            case "--sub-langs" when i + 1 < args.Count: opts.SubLangs = args[++i]; break;
            case "--embed-subs": opts.EmbedSubs = true; break;
            case "--no-embed-subs": opts.EmbedSubs = false; break;
            case "--comments": opts.WriteComments = true; break;
            case "--no-comments": opts.WriteComments = false; break;
            case "--live-chat": opts.LiveChat = true; break;
            case "--no-live-chat": opts.LiveChat = false; break;
            case "--organize-subfolders": opts.OrganizeSubfolders = true; break;
            case "--flat-folder": opts.OrganizeSubfolders = false; break;
            case "--cookies-browser" when i + 1 < args.Count: opts.CookiesFromBrowser = args[++i]; break;
            case "--cookies-file" when i + 1 < args.Count: opts.CookiesFile = args[++i]; break;
            case "--limit-rate" when i + 1 < args.Count: opts.LimitRate = args[++i]; break;
            case "--max-size-gb" when i + 1 < args.Count: opts.MaxChannelSizeGb = Math.Max(0, double.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture)); break;
            case "--sleep" when i + 1 < args.Count: opts.SleepInterval = int.Parse(args[++i]); break;
            case "--max-sleep" when i + 1 < args.Count: opts.MaxSleepInterval = int.Parse(args[++i]); break;
            case "--concurrent-fragments" when i + 1 < args.Count: opts.ConcurrentFragments = Math.Clamp(int.Parse(args[++i]), 1, 16); break;
            case "--set" when i + 1 < args.Count:
                var kv = args[++i];
                var eq = kv.IndexOf('=');
                if (eq <= 0 || !ApplyOptionKeyValue(opts, kv[..eq], kv[(eq + 1)..]))
                {
                    Console.Error.WriteLine($"Invalid --set option: {kv}");
                    return false;
                }
                break;
            default:
                Console.Error.WriteLine($"Unknown argument: {a}");
                return false;
        }
    }
    return true;
}

static void PrintUsage()
{
    Console.WriteLine("""
        yt-archiver - Cross-platform YouTube Channel Archiver (.NET 10 + yt-dlp)

        Usage:
          yt-archiver [-c|--config <path>] <command> [options]

        Commands:
          init [--dir <path>]            Initialize config and archive folders
          add <url> [options]            Add a channel
          edit <id> [options]            Edit channel settings / overrides
          remove <id>                    Remove channel from config (keeps files)
          list                           List channels and archive stats
          sync <id> [--dry-run] [opts]   Sync a single channel (incremental)
          sync-all [--dry-run] [opts]    Sync all enabled channels
          status                         Show archive summary and disk status
          logs <id>                      Show recent log output for a channel
          search <query>                 Search archived videos
          reindex                        Rebuild local video search index
          config show                    Print JSON configuration
          config set <key> <value>       Update global / Discord / scheduler config
          discord test                   Send a test Discord Webhook embed
          schedule <systemd|systemd-web|cron|windows> [--interval <spec>] [--install]
          serve [--host 127.0.0.1] [--port 8080]
                                         Start Web Dashboard (Archive Browser + Player + Scheduler)
          doctor                         Check yt-dlp, ffmpeg, JS runtime, and disk space

        Archive toggle flags (add / edit / sync / sync-all):
          --id <slug>  --name <name>  --url <url>  --enable  --disable
          --video / --no-video           --audio-only / --no-audio-only
          --max-res <height>             --merge-format <mkv|mp4|webm>
          --metadata / --no-metadata     --thumbnail / --no-thumbnail  --embed-thumbnail
          --subs / --no-subs             --auto-subs / --no-auto-subs  --sub-langs <ko,en|all>  --embed-subs
          --comments / --no-comments     --live-chat / --no-live-chat
          --cookies-browser <browser>    --cookies-file <path>
          --limit-rate <rate>            --sleep <sec>  --max-sleep <sec>
          --set <key=value>              (use 'inherit' to clear channel override)
        """);
}
