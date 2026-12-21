using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YtArchiver.Models;
using YtArchiver.Services;

namespace YtArchiver.Web;

public static partial class ApiEndpoints
{
    public static void MapYtArchiverEndpoints(this WebApplication app)
    {
        // Embedded single-page Web Dashboard
        app.MapGet("/", () =>
        {
            var html = LoadEmbeddedHtml();
            return Results.Content(html, "text/html; charset=utf-8");
        });

        // Status & Diagnostics
        app.MapGet("/api/status", (ConfigStore store, ArchiverService archiver, CatalogService catalog) =>
        {
            var cfg = store.Snapshot();
            var doc = DoctorService.Inspect(cfg);
            var rt = archiver.GetStatus();

            long totalVideos = 0;
            long totalBytes = 0;
            var enabledCount = 0;
            foreach (var ch in cfg.Channels)
            {
                if (ch.Enabled) enabledCount++;
                var st = ArchiverService.GetChannelStats(cfg, ch.Id);
                totalVideos += st.VideoCount;
                totalBytes += st.DiskBytes;
            }

            return Results.Ok(new
            {
                running = rt.Running,
                currentChannel = rt.CurrentChannel,
                currentAttempt = rt.CurrentAttempt,
                maxAttempts = rt.MaxAttempts,
                queuedJobs = rt.QueuedJobs,
                lastExitCode = rt.LastExitCode,
                channelCount = cfg.Channels.Count,
                enabledCount,
                totalVideos,
                indexedVideos = catalog.Count,
                totalBytes,
                totalSizeHuman = ConfigStore.FormatBytes(totalBytes),
                diskFreeBytes = doc.DiskFreeBytes,
                diskFreeHuman = doc.DiskFreeHuman,
                archiveDir = cfg.ArchiveDir,
                os = doc.OsDescription,
                ytDlpVersion = doc.YtDlpVersion ?? "",
                ffmpegVersion = doc.FfmpegVersion ?? "",
                jsRuntime = doc.JsRuntime ?? "",
                installHint = doc.InstallHint,
                schedulerEnabled = cfg.Scheduler.Enabled,
                schedulerIntervalMinutes = cfg.Scheduler.IntervalMinutes,
                discordEnabled = cfg.Discord.Enabled
            });
        });

        // Global Config
        app.MapGet("/api/config", (ConfigStore store) => Results.Ok(store.Snapshot()));

        app.MapPut("/api/config", (ConfigStore store, AppConfig incoming) =>
        {
            store.Update(cfg =>
            {
                if (!string.IsNullOrWhiteSpace(incoming.ArchiveDir)) cfg.ArchiveDir = incoming.ArchiveDir.Trim();
                if (!string.IsNullOrWhiteSpace(incoming.LogDir)) cfg.LogDir = incoming.LogDir.Trim();
                if (!string.IsNullOrWhiteSpace(incoming.YtDlpBin)) cfg.YtDlpBin = incoming.YtDlpBin.Trim();
                if (!string.IsNullOrWhiteSpace(incoming.FfmpegBin)) cfg.FfmpegBin = incoming.FfmpegBin.Trim();
                if (incoming.Defaults is not null) cfg.Defaults = incoming.Defaults;
                if (incoming.Discord is not null) cfg.Discord = incoming.Discord;
                if (incoming.Scheduler is not null) cfg.Scheduler = incoming.Scheduler;
            });
            return Results.Ok(new { ok = true });
        });

        // Discord Webhook Test
        app.MapPost("/api/discord/test", async (DiscordNotifier discord, ConfigStore store, DiscordConfig? body, CancellationToken ct) =>
        {
            var cfg = body is not null && !string.IsNullOrWhiteSpace(body.WebhookUrl)
                ? body
                : store.Snapshot().Discord;
            var (ok, msg) = await discord.SendTestAsync(cfg, ct);
            return ok
                ? Results.Ok(new { ok = true, message = msg })
                : Results.BadRequest(new { error = msg });
        });

        // Channels CRUD
        app.MapGet("/api/channels", (ConfigStore store) =>
        {
            var cfg = store.Snapshot();
            var list = cfg.Channels.Select(ch =>
            {
                var st = ArchiverService.GetChannelStats(cfg, ch.Id);
                return new
                {
                    id = ch.Id,
                    name = ch.Name,
                    url = ch.Url,
                    enabled = ch.Enabled,
                    overrides = ch.Overrides,
                    videoCount = st.VideoCount,
                    diskBytes = st.DiskBytes,
                    diskSizeHuman = st.DiskSizeHuman,
                    hasSynced = st.HasSynced,
                    lastSyncStr = st.LastSyncTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                    lastExitCode = st.LastExitCode
                };
            });
            return Results.Ok(new { channels = list });
        });

        app.MapPost("/api/channels", (ConfigStore store, ChannelConfig incoming) =>
        {
            incoming.Overrides ??= new ArchiveOptions();
            if (!store.TryAddChannel(incoming, out var err))
            {
                return Results.BadRequest(new { error = err });
            }
            return Results.Created($"/api/channels/{incoming.Id}", new { ok = true, id = incoming.Id });
        });

        app.MapPut("/api/channels/{id}", (string id, ConfigStore store, ChannelConfig incoming) =>
        {
            if (!ConfigStore.IsValidChannelId(id))
            {
                return Results.BadRequest(new { error = "Invalid channel ID." });
            }
            var ok = store.TryUpdateChannel(id, ch =>
            {
                if (!string.IsNullOrWhiteSpace(incoming.Name)) ch.Name = incoming.Name.Trim();
                if (!string.IsNullOrWhiteSpace(incoming.Url)) ch.Url = incoming.Url.Trim();
                ch.Enabled = incoming.Enabled;
                if (incoming.Overrides is not null) ch.Overrides = incoming.Overrides;
            }, out var err);

            return ok ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = err });
        });

        app.MapDelete("/api/channels/{id}", (string id, ConfigStore store) =>
        {
            if (!ConfigStore.IsValidChannelId(id))
                return Results.BadRequest(new { error = "Invalid channel ID." });
            return store.RemoveChannel(id)
                ? Results.Ok(new { ok = true })
                : Results.NotFound(new { error = "Channel not found." });
        });

        // Sync Controls
        app.MapPost("/api/sync/{id}", (string id, ConfigStore store, ArchiverService archiver, SyncTriggerBody? body) =>
        {
            var cfg = store.Snapshot();
            if (!cfg.Channels.Any(c => c.Id.Equals(id, StringComparison.Ordinal)))
            {
                return Results.NotFound(new { error = "Channel not found." });
            }
            archiver.Enqueue(new SyncRequest
            {
                ChannelId = id,
                DryRun = body?.DryRun ?? false,
                Trigger = "web"
            });
            return Results.Accepted(value: new { ok = true });
        });

        app.MapPost("/api/sync-all", (ArchiverService archiver, SyncTriggerBody? body) =>
        {
            archiver.Enqueue(new SyncRequest
            {
                ChannelId = null,
                DryRun = body?.DryRun ?? false,
                Trigger = "web"
            });
            return Results.Accepted(value: new { ok = true });
        });

        app.MapPost("/api/stop", (ArchiverService archiver) =>
        {
            archiver.RequestStop();
            return Results.Ok(new { ok = true });
        });

        // Logs (polling + SSE live stream + per-channel file)
        app.MapGet("/api/logs", (HttpRequest req, ConfigStore store, ArchiverService archiver) =>
        {
            var ch = req.Query["channel"].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(ch))
            {
                if (!ConfigStore.IsValidChannelId(ch))
                    return Results.BadRequest(new { error = "Invalid channel ID." });
                var text = ArchiverService.ReadChannelLogTail(store.Snapshot(), ch);
                return Results.Ok(new { text });
            }

            long.TryParse(req.Query["since"].FirstOrDefault(), out var since);
            var (nextSeq, lines) = archiver.GetLogsSince(since);
            return Results.Ok(new
            {
                nextSeq,
                lines = lines.Select(l => l.Text).ToList()
            });
        });

        app.MapGet("/api/logs/stream", async (HttpContext ctx, ArchiverService archiver, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection = "keep-alive";

            var (_, existing) = archiver.GetLogsSince(0);
            foreach (var item in existing.TakeLast(100))
            {
                await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(item.Text)}\n\n", ct);
            }
            await ctx.Response.Body.FlushAsync(ct);

            var (reader, sub) = archiver.SubscribeLogs();
            using (sub)
            {
                await foreach (var entry in reader.ReadAllAsync(ct))
                {
                    await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(entry.Text)}\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
        });

        // Archive Catalog & Search
        app.MapGet("/api/catalog", (HttpRequest req, CatalogService catalog) =>
        {
            var q = new CatalogQuery
            {
                Search = req.Query["q"].FirstOrDefault(),
                ChannelId = req.Query["channel"].FirstOrDefault(),
                Sort = req.Query["sort"].FirstOrDefault() ?? "date_desc",
                Page = int.TryParse(req.Query["page"].FirstOrDefault(), out var p) ? p : 1,
                PageSize = int.TryParse(req.Query["pageSize"].FirstOrDefault(), out var ps) ? ps : 24
            };
            return Results.Ok(catalog.Search(q));
        });

        app.MapPost("/api/catalog/reindex", async (CatalogService catalog, CancellationToken ct) =>
        {
            var count = await catalog.RebuildAllAsync(ct);
            return Results.Ok(new { ok = true, count });
        });

        app.MapGet("/api/catalog/{key}", (string key, CatalogService catalog) =>
        {
            var entry = catalog.GetByKey(key);
            if (entry is null) return Results.NotFound(new { error = "Video not found." });
            var comments = catalog.LoadComments(key, 60);
            return Results.Ok(new { video = entry, comments });
        });

        app.MapGet("/api/catalog/{key}/comments", (string key, HttpRequest req, CatalogService catalog) =>
        {
            var limit = int.TryParse(req.Query["limit"].FirstOrDefault(), out var l) ? Math.Clamp(l, 1, 500) : 100;
            return Results.Ok(new { comments = catalog.LoadComments(key, limit) });
        });

        // Range-enabled Video / Audio Streaming
        app.MapGet("/api/media/{key}", (string key, CatalogService catalog) =>
        {
            var entry = catalog.GetByKey(key);
            var full = catalog.ResolveSafePath(entry?.MediaRelPath);
            if (entry is null || full is null) return Results.NotFound();

            var mime = (entry.MediaExt ?? "").ToLowerInvariant() switch
            {
                "mp4" or "m4v" => "video/mp4",
                "webm" => "video/webm",
                "mkv" => "video/x-matroska",
                "mov" => "video/quicktime",
                "opus" => "audio/ogg",
                "m4a" => "audio/mp4",
                "mp3" => "audio/mpeg",
                "flac" => "audio/flac",
                "wav" => "audio/wav",
                _ => "application/octet-stream"
            };
            return Results.File(full, mime, enableRangeProcessing: true);
        });

        // Thumbnail
        app.MapGet("/api/thumb/{key}", (string key, CatalogService catalog) =>
        {
            var entry = catalog.GetByKey(key);
            var full = catalog.ResolveSafePath(entry?.ThumbnailRelPath);
            if (full is null) return Results.NotFound();

            var ext = Path.GetExtension(full).ToLowerInvariant();
            var mime = ext switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => "image/jpeg"
            };
            return Results.File(full, mime);
        });

        // Subtitles (converts .srt to WebVTT on the fly for browser <track> playback)
        app.MapGet("/api/subtitle/{key}/{lang}", (string key, string lang, CatalogService catalog) =>
        {
            var entry = catalog.GetByKey(key);
            var sub = entry?.Subtitles.FirstOrDefault(s => s.Lang.Equals(lang, StringComparison.OrdinalIgnoreCase));
            var full = catalog.ResolveSafePath(sub?.RelPath);
            if (full is null) return Results.NotFound();

            var text = File.ReadAllText(full, Encoding.UTF8);
            if (full.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
            {
                text = ConvertSrtToVtt(text);
            }
            return Results.Content(text, "text/vtt; charset=utf-8");
        });

        // OS Schedule Preview & Install
        app.MapGet("/api/schedule", (HttpRequest req, ConfigStore store) =>
        {
            var type = (req.Query["type"].FirstOrDefault() ?? "systemd").ToLowerInvariant();
            var expr = req.Query["expr"].FirstOrDefault() ?? "daily";
            var cfg = store.Snapshot();

            string preview = type switch
            {
                "cron" => "# crontab -e\n" + OsScheduleGenerator.GenerateCron(cfg, expr),
                "windows" => OsScheduleGenerator.GenerateWindowsTask(cfg, expr),
                "systemd-web" => "# ~/.config/systemd/user/yt-archiver-web.service\n" + OsScheduleGenerator.GenerateSystemdWebService(cfg),
                _ => FormatSystemdPreview(cfg, expr)
            };
            return Results.Ok(new { preview });
        });

        app.MapPost("/api/schedule/install", (ConfigStore store, ScheduleInstallBody body) =>
        {
            var cfg = store.Snapshot();
            var (ok, msg) = (body.Type ?? "systemd").ToLowerInvariant() switch
            {
                "cron" => OsScheduleGenerator.InstallCron(cfg, body.Expr),
                "systemd" => OsScheduleGenerator.InstallSystemd(cfg, body.Expr),
                _ => (false, "해당 스케줄 타입은 위의 미리보기 명령을 복사해 실행해 주세요.")
            };
            return ok
                ? Results.Ok(new { ok = true, message = msg })
                : Results.BadRequest(new { error = msg });
        });
    }

    private static string FormatSystemdPreview(AppConfig cfg, string expr)
    {
        var (svc, tmr) = OsScheduleGenerator.GenerateSystemd(cfg, expr);
        return $"# ~/.config/systemd/user/yt-archiver.service\n{svc}\n# ~/.config/systemd/user/yt-archiver.timer\n{tmr}";
    }

    [GeneratedRegex(@"(\d{2}:\d{2}:\d{2}),(\d{3})")]
    private static partial Regex SrtTimeRegex();

    private static string ConvertSrtToVtt(string srt)
    {
        var normalized = srt.Replace("\r\n", "\n");
        var vtt = SrtTimeRegex().Replace(normalized, "$1.$2");
        return "WEBVTT\n\n" + vtt;
    }

    private static string LoadEmbeddedHtml()
    {
        // Prefer disk file during development if present next to cwd, else embedded resource
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("YtArchiver.wwwroot.index.html");
        if (stream is not null)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        return "<html><body><h1>yt-archiver UI resource not found</h1></body></html>";
    }

    public sealed record SyncTriggerBody(bool DryRun);
    public sealed record ScheduleInstallBody(string? Type, string? Expr);
}
