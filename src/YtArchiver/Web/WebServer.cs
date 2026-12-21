using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YtArchiver.Models;
using YtArchiver.Services;

namespace YtArchiver.Web;

public sealed partial class WebServer
{
    private readonly ConfigStore _store;
    private readonly ArchiverService _archiver;
    private readonly CatalogService _catalog;
    private readonly DiscordNotifier _discord;

    private static readonly JsonSerializerOptions JsonOpts = ConfigStore.JsonOptions;

    public WebServer(
        ConfigStore store,
        ArchiverService archiver,
        CatalogService catalog,
        DiscordNotifier discord)
    {
        _store = store;
        _archiver = archiver;
        _catalog = catalog;
        _discord = discord;
    }

    public async Task RunAsync(string host, int port, CancellationToken ct)
    {
        using var listener = new HttpListener();
        var bindHost = host is "0.0.0.0" or "*" or "+" ? "+" : host;
        listener.Prefixes.Add($"http://{bindHost}:{port}/");
        listener.Start();

        using var reg = ct.Register(() =>
        {
            try { listener.Stop(); } catch { }
        });

        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync();
            }
            catch (HttpListenerException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            _ = Task.Run(() => HandleContextAsync(ctx, ct), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            var method = req.HttpMethod.ToUpperInvariant();
            var rawPath = req.Url?.AbsolutePath ?? "/";
            var path = rawPath.Length > 1 ? rawPath.TrimEnd('/') : rawPath;

            if (method == "GET" && (path == "/" || path == "/index.html"))
            {
                await WriteTextAsync(res, 200, LoadEmbeddedHtml(), "text/html; charset=utf-8");
                return;
            }

            if (method == "GET" && path == "/api/status")
            {
                await HandleGetStatusAsync(res);
                return;
            }

            if (path == "/api/config")
            {
                if (method == "GET")
                {
                    await WriteJsonAsync(res, 200, _store.Snapshot());
                    return;
                }
                if (method == "PUT")
                {
                    var incoming = await ReadJsonAsync<AppConfig>(req);
                    if (incoming is null) { await WriteErrorAsync(res, 400, "Invalid JSON"); return; }
                    var prevArchiveDir = _store.Snapshot().ArchiveDir;
                    var newArchiveDir = prevArchiveDir;
                    _store.Update(cfg =>
                    {
                        if (!string.IsNullOrWhiteSpace(incoming.ArchiveDir))
                        {
                            cfg.ArchiveDir = ConfigStore.ExpandPath(incoming.ArchiveDir);
                            newArchiveDir = cfg.ArchiveDir;
                        }
                        if (!string.IsNullOrWhiteSpace(incoming.LogDir))
                            cfg.LogDir = ConfigStore.ExpandPath(incoming.LogDir);
                        if (!string.IsNullOrWhiteSpace(incoming.YtDlpBin)) cfg.YtDlpBin = incoming.YtDlpBin.Trim();
                        if (!string.IsNullOrWhiteSpace(incoming.FfmpegBin)) cfg.FfmpegBin = incoming.FfmpegBin.Trim();
                        cfg.MaxArchiveSizeGb = Math.Max(0, incoming.MaxArchiveSizeGb);
                        cfg.MinFreeSpaceGb = Math.Max(0, incoming.MinFreeSpaceGb);
                        if (incoming.MaxConcurrentJobs > 0)
                            cfg.MaxConcurrentJobs = Math.Clamp(incoming.MaxConcurrentJobs, 1, 8);
                        if (incoming.Defaults is not null) cfg.Defaults = incoming.Defaults;
                        if (incoming.Discord is not null) cfg.Discord = incoming.Discord;
                        if (incoming.Scheduler is not null) cfg.Scheduler = incoming.Scheduler;
                    });
                    if (!string.Equals(prevArchiveDir, newArchiveDir, StringComparison.Ordinal))
                    {
                        try { Directory.CreateDirectory(newArchiveDir); } catch { }
                        _ = Task.Run(() => _catalog.RebuildAllAsync());
                    }
                    await WriteJsonAsync(res, 200, new { ok = true });
                    return;
                }
            }

            if (method == "POST" && path == "/api/discord/test")
            {
                var body = await ReadJsonAsync<DiscordConfig>(req);
                var cfg = body is not null && !string.IsNullOrWhiteSpace(body.WebhookUrl)
                    ? body
                    : _store.Snapshot().Discord;
                var (ok, msg) = await _discord.SendTestAsync(cfg, ct);
                if (ok) await WriteJsonAsync(res, 200, new { ok = true, message = msg });
                else await WriteErrorAsync(res, 400, msg);
                return;
            }

            if (path == "/api/channels")
            {
                if (method == "GET")
                {
                    await HandleGetChannelsAsync(res);
                    return;
                }
                if (method == "POST")
                {
                    var incoming = await ReadJsonAsync<ChannelConfig>(req);
                    if (incoming is null) { await WriteErrorAsync(res, 400, "Invalid JSON"); return; }
                    incoming.Overrides ??= new ArchiveOptions();
                    if (!_store.TryAddChannel(incoming, out var err))
                    {
                        await WriteErrorAsync(res, 400, err);
                        return;
                    }
                    await WriteJsonAsync(res, 201, new { ok = true, id = incoming.Id });
                    return;
                }
            }

            if (path.StartsWith("/api/channels/", StringComparison.Ordinal))
            {
                var sub = path["/api/channels/".Length..];
                if (method == "DELETE" && sub.EndsWith("/videos", StringComparison.Ordinal))
                {
                    var chId = Uri.UnescapeDataString(sub[..^"/videos".Length]);
                    if (!ConfigStore.IsValidChannelId(chId)) { await WriteErrorAsync(res, 400, "Invalid channel ID"); return; }
                    if (_archiver.GetStatus().ActiveJobs.Any(j => j.ChannelId.Equals(chId, StringComparison.Ordinal)))
                    {
                        await WriteErrorAsync(res, 409, "동기화 중인 채널의 영상은 삭제할 수 없습니다. 먼저 중지해 주세요.");
                        return;
                    }
                    var purged = _catalog.PurgeChannelVideos(chId);
                    await WriteJsonAsync(res, 200, new { ok = true, deleted = purged });
                    return;
                }

                var id = Uri.UnescapeDataString(sub);
                if (!ConfigStore.IsValidChannelId(id)) { await WriteErrorAsync(res, 400, "Invalid channel ID"); return; }

                if (method == "PUT")
                {
                    var incoming = await ReadJsonAsync<ChannelConfig>(req);
                    if (incoming is null) { await WriteErrorAsync(res, 400, "Invalid JSON"); return; }
                    var ok = _store.TryUpdateChannel(id, ch =>
                    {
                        if (!string.IsNullOrWhiteSpace(incoming.Name)) ch.Name = incoming.Name.Trim();
                        if (!string.IsNullOrWhiteSpace(incoming.Url)) ch.Url = incoming.Url.Trim();
                        if (!string.IsNullOrWhiteSpace(incoming.FolderName))
                            ch.FolderName = ConfigStore.SanitizeFolderName(incoming.FolderName);
                        if (!string.IsNullOrWhiteSpace(incoming.ChannelTab))
                            ch.ChannelTab = incoming.ChannelTab.Trim().ToLowerInvariant();
                        ch.Enabled = incoming.Enabled;
                        if (incoming.Overrides is not null) ch.Overrides = incoming.Overrides;
                    }, out var err);
                    if (ok) await WriteJsonAsync(res, 200, new { ok = true });
                    else await WriteErrorAsync(res, 400, err);
                    return;
                }

                if (method == "DELETE")
                {
                    if (_store.RemoveChannel(id)) await WriteJsonAsync(res, 200, new { ok = true });
                    else await WriteErrorAsync(res, 404, "Channel not found");
                    return;
                }
            }

            if (method == "POST" && path == "/api/sync-all")
            {
                var body = await ReadJsonAsync<SyncTriggerBody>(req);
                _archiver.Enqueue(new SyncRequest { ChannelId = null, DryRun = body?.DryRun ?? false, Trigger = "web" });
                await WriteJsonAsync(res, 202, new { ok = true });
                return;
            }

            if (method == "POST" && path.StartsWith("/api/sync/", StringComparison.Ordinal))
            {
                var id = Uri.UnescapeDataString(path["/api/sync/".Length..]);
                var cfg = _store.Snapshot();
                if (!cfg.Channels.Any(c => c.Id.Equals(id, StringComparison.Ordinal)))
                {
                    await WriteErrorAsync(res, 404, "Channel not found");
                    return;
                }
                var body = await ReadJsonAsync<SyncTriggerBody>(req);
                _archiver.Enqueue(new SyncRequest { ChannelId = id, DryRun = body?.DryRun ?? false, Trigger = "web" });
                await WriteJsonAsync(res, 202, new { ok = true });
                return;
            }

            if (method == "POST" && path == "/api/stop")
            {
                _archiver.RequestStop(null);
                await WriteJsonAsync(res, 200, new { ok = true });
                return;
            }

            if (method == "POST" && path.StartsWith("/api/stop/", StringComparison.Ordinal))
            {
                var id = Uri.UnescapeDataString(path["/api/stop/".Length..]);
                _archiver.RequestStop(id);
                await WriteJsonAsync(res, 200, new { ok = true });
                return;
            }

            if (method == "GET" && path == "/api/logs")
            {
                var ch = req.QueryString["channel"];
                if (!string.IsNullOrWhiteSpace(ch))
                {
                    if (!ConfigStore.IsValidChannelId(ch)) { await WriteErrorAsync(res, 400, "Invalid channel ID"); return; }
                    var text = ArchiverService.ReadChannelLogTail(_store.Snapshot(), ch);
                    await WriteJsonAsync(res, 200, new { text });
                    return;
                }
                long.TryParse(req.QueryString["since"], out var since);
                var (nextSeq, lines) = _archiver.GetLogsSince(since);
                await WriteJsonAsync(res, 200, new { nextSeq, lines = lines.Select(l => l.Text).ToList() });
                return;
            }

            if (method == "GET" && path == "/api/logs/stream")
            {
                await HandleLogStreamSseAsync(res, ct);
                return;
            }

            if (method == "GET" && path == "/api/catalog")
            {
                var q = new CatalogQuery
                {
                    Search = req.QueryString["q"],
                    ChannelId = req.QueryString["channel"],
                    Sort = req.QueryString["sort"] ?? "date_desc",
                    Page = int.TryParse(req.QueryString["page"], out var p) ? p : 1,
                    PageSize = int.TryParse(req.QueryString["pageSize"], out var ps) ? ps : 24
                };
                await WriteJsonAsync(res, 200, _catalog.Search(q));
                return;
            }

            if (method == "POST" && path == "/api/catalog/reindex")
            {
                var count = await _catalog.RebuildAllAsync(ct);
                await WriteJsonAsync(res, 200, new { ok = true, count });
                return;
            }

            if (method == "POST" && path == "/api/catalog/delete")
            {
                var body = await ReadJsonAsync<DeleteVideosBody>(req);
                if (body?.Keys is null || body.Keys.Count == 0)
                {
                    await WriteErrorAsync(res, 400, "삭제할 영상을 선택해 주세요.");
                    return;
                }
                var activeSet = _archiver.GetStatus().ActiveJobs.Select(j => j.ChannelId).ToHashSet(StringComparer.Ordinal);
                foreach (var k in body.Keys)
                {
                    var e = _catalog.GetByKey(k);
                    if (e is not null && activeSet.Contains(e.ChannelId))
                    {
                        await WriteErrorAsync(res, 409, $"채널 '{e.ChannelId}'이(가) 동기화 중입니다. 먼저 중지해 주세요.");
                        return;
                    }
                }
                var deleted = _catalog.DeleteVideos(body.Keys, body.RemoveFromArchive);
                await WriteJsonAsync(res, 200, new { ok = true, deleted });
                return;
            }

            if (method == "GET" && path.StartsWith("/api/catalog/", StringComparison.Ordinal))
            {
                var tail = path["/api/catalog/".Length..];
                if (tail.EndsWith("/comments", StringComparison.Ordinal))
                {
                    var key = Uri.UnescapeDataString(tail[..^"/comments".Length]);
                    var limit = int.TryParse(req.QueryString["limit"], out var l) ? Math.Clamp(l, 1, 500) : 100;
                    await WriteJsonAsync(res, 200, new { comments = _catalog.LoadComments(key, limit) });
                    return;
                }
                else
                {
                    var key = Uri.UnescapeDataString(tail);
                    var entry = _catalog.GetByKey(key);
                    if (entry is null) { await WriteErrorAsync(res, 404, "Video not found"); return; }
                    var comments = _catalog.LoadComments(key, 60);
                    await WriteJsonAsync(res, 200, new { video = entry, comments });
                    return;
                }
            }

            if (method == "GET" && path.StartsWith("/api/media/", StringComparison.Ordinal))
            {
                var key = Uri.UnescapeDataString(path["/api/media/".Length..]);
                await HandleStreamMediaAsync(req, res, key, ct);
                return;
            }

            if (method == "GET" && path.StartsWith("/api/thumb/", StringComparison.Ordinal))
            {
                var key = Uri.UnescapeDataString(path["/api/thumb/".Length..]);
                var entry = _catalog.GetByKey(key);
                var full = _catalog.ResolveSafePath(entry?.ThumbnailRelPath);
                if (full is null) { res.StatusCode = 404; res.Close(); return; }
                var mime = Path.GetExtension(full).ToLowerInvariant() switch
                {
                    ".png" => "image/png",
                    ".webp" => "image/webp",
                    _ => "image/jpeg"
                };
                var bytes = await File.ReadAllBytesAsync(full, ct);
                res.StatusCode = 200;
                res.ContentType = mime;
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes, ct);
                res.Close();
                return;
            }

            if (method == "GET" && path.StartsWith("/api/subtitle/", StringComparison.Ordinal))
            {
                var rest = path["/api/subtitle/".Length..];
                var slash = rest.LastIndexOf('/');
                if (slash <= 0) { res.StatusCode = 400; res.Close(); return; }
                var key = Uri.UnescapeDataString(rest[..slash]);
                var lang = Uri.UnescapeDataString(rest[(slash + 1)..]);
                var entry = _catalog.GetByKey(key);
                var sub = entry?.Subtitles.FirstOrDefault(s => s.Lang.Equals(lang, StringComparison.OrdinalIgnoreCase));
                var full = _catalog.ResolveSafePath(sub?.RelPath);
                if (full is null) { res.StatusCode = 404; res.Close(); return; }

                var text = await File.ReadAllTextAsync(full, Encoding.UTF8, ct);
                if (full.EndsWith(".srt", StringComparison.OrdinalIgnoreCase))
                {
                    text = ConvertSrtToVtt(text);
                }
                await WriteTextAsync(res, 200, text, "text/vtt; charset=utf-8");
                return;
            }

            if (method == "GET" && path == "/api/schedule")
            {
                var type = (req.QueryString["type"] ?? "systemd").ToLowerInvariant();
                var expr = req.QueryString["expr"] ?? "daily";
                var cfg = _store.Snapshot();
                string preview = type switch
                {
                    "cron" => "# crontab -e\n" + OsScheduleGenerator.GenerateCron(cfg, expr),
                    "windows" => OsScheduleGenerator.GenerateWindowsTask(cfg, expr),
                    "systemd-web" => "# ~/.config/systemd/user/yt-archiver-web.service\n" + OsScheduleGenerator.GenerateSystemdWebService(cfg),
                    _ => FormatSystemdPreview(cfg, expr)
                };
                await WriteJsonAsync(res, 200, new { preview });
                return;
            }

            if (method == "POST" && path == "/api/schedule/install")
            {
                var body = await ReadJsonAsync<ScheduleInstallBody>(req);
                var cfg = _store.Snapshot();
                var (ok, msg) = (body?.Type ?? "systemd").ToLowerInvariant() switch
                {
                    "cron" => OsScheduleGenerator.InstallCron(cfg, body?.Expr),
                    "systemd" => OsScheduleGenerator.InstallSystemd(cfg, body?.Expr),
                    _ => (false, "해당 스케줄 타입은 위의 미리보기 명령을 복사해 실행해 주세요.")
                };
                if (ok) await WriteJsonAsync(res, 200, new { ok = true, message = msg });
                else await WriteErrorAsync(res, 400, msg);
                return;
            }

            await WriteErrorAsync(res, 404, "Endpoint not found");
        }
        catch (Exception ex)
        {
            try { await WriteErrorAsync(res, 500, ex.Message); } catch { }
        }
    }

    private async Task HandleGetStatusAsync(HttpListenerResponse res)
    {
        var cfg = _store.Snapshot();
        var doc = DoctorService.Inspect(cfg);
        var rt = _archiver.GetStatus();

        long totalVideos = 0;
        var enabledCount = 0;
        foreach (var ch in cfg.Channels)
        {
            if (ch.Enabled) enabledCount++;
            var st = ArchiverService.GetChannelStats(cfg, ch.Id);
            totalVideos += st.VideoCount;
        }
        var totalBytes = ArchiverService.ComputeDirSize(cfg.ArchiveDir);

        await WriteJsonAsync(res, 200, new
        {
            running = rt.Running,
            activeCount = rt.ActiveCount,
            activeJobs = rt.ActiveJobs,
            maxConcurrentJobs = cfg.MaxConcurrentJobs,
            currentChannel = rt.CurrentChannel,
            currentAttempt = rt.CurrentAttempt,
            maxAttempts = rt.MaxAttempts,
            queuedJobs = rt.QueuedJobs,
            lastExitCode = rt.LastExitCode,
            channelCount = cfg.Channels.Count,
            enabledCount,
            totalVideos,
            indexedVideos = _catalog.Count,
            totalBytes,
            totalSizeHuman = ConfigStore.FormatBytes(totalBytes),
            diskFreeBytes = doc.DiskFreeBytes,
            diskFreeHuman = doc.DiskFreeHuman,
            archiveDir = cfg.ArchiveDir,
            maxArchiveSizeGb = cfg.MaxArchiveSizeGb,
            minFreeSpaceGb = cfg.MinFreeSpaceGb,
            os = doc.OsDescription,
            ytDlpVersion = doc.YtDlpVersion ?? "",
            ffmpegVersion = doc.FfmpegVersion ?? "",
            jsRuntime = doc.JsRuntime ?? "",
            installHint = doc.InstallHint,
            schedulerEnabled = cfg.Scheduler.Enabled,
            schedulerIntervalMinutes = cfg.Scheduler.IntervalMinutes,
            discordEnabled = cfg.Discord.Enabled
        });
    }

    private async Task HandleGetChannelsAsync(HttpListenerResponse res)
    {
        var cfg = _store.Snapshot();
        var list = cfg.Channels.Select(ch =>
        {
            var st = ArchiverService.GetChannelStats(cfg, ch.Id);
            return new
            {
                id = ch.Id,
                name = ch.Name,
                url = ch.Url,
                folderName = ch.GetFolderName(),
                handle = ConfigStore.ExtractHandleFromUrl(ch.Url) ?? "",
                channelTab = string.IsNullOrWhiteSpace(ch.ChannelTab) ? "all" : ch.ChannelTab,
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
        await WriteJsonAsync(res, 200, new { channels = list });
    }

    private async Task HandleLogStreamSseAsync(HttpListenerResponse res, CancellationToken ct)
    {
        res.StatusCode = 200;
        res.ContentType = "text/event-stream; charset=utf-8";
        res.Headers["Cache-Control"] = "no-cache";
        res.SendChunked = true;

        var (_, existing) = _archiver.GetLogsSince(0);
        try
        {
            foreach (var item in existing.TakeLast(100))
            {
                var chunk = Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(item.Text)}\n\n");
                await res.OutputStream.WriteAsync(chunk, ct);
            }
            await res.OutputStream.FlushAsync(ct);

            var (reader, sub) = _archiver.SubscribeLogs();
            using (sub)
            {
                await foreach (var entry in reader.ReadAllAsync(ct))
                {
                    var chunk = Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(entry.Text)}\n\n");
                    await res.OutputStream.WriteAsync(chunk, ct);
                    await res.OutputStream.FlushAsync(ct);
                }
            }
        }
        catch { }
        finally
        {
            try { res.Close(); } catch { }
        }
    }

    private async Task HandleStreamMediaAsync(HttpListenerRequest req, HttpListenerResponse res, string key, CancellationToken ct)
    {
        var entry = _catalog.GetByKey(key);
        var full = _catalog.ResolveSafePath(entry?.MediaRelPath);
        if (entry is null || full is null)
        {
            res.StatusCode = 404;
            res.Close();
            return;
        }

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

        await using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
        var totalLen = fs.Length;
        long start = 0;
        long end = totalLen - 1;
        var isPartial = false;

        var rangeHeader = req.Headers["Range"];
        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader[6..].Split(',')[0].Trim();
            var parts = spec.Split('-');
            if (parts.Length == 2)
            {
                if (long.TryParse(parts[0], out var s))
                {
                    start = Math.Clamp(s, 0, Math.Max(0, totalLen - 1));
                    if (long.TryParse(parts[1], out var e))
                    {
                        end = Math.Clamp(e, start, Math.Max(0, totalLen - 1));
                    }
                    isPartial = true;
                }
                else if (long.TryParse(parts[1], out var suffix) && suffix > 0)
                {
                    start = Math.Max(0, totalLen - suffix);
                    isPartial = true;
                }
            }
        }

        var length = totalLen == 0 ? 0 : (end - start + 1);
        res.Headers["Accept-Ranges"] = "bytes";
        res.ContentType = mime;
        res.ContentLength64 = length;
        if (isPartial)
        {
            res.StatusCode = 206;
            res.Headers["Content-Range"] = $"bytes {start}-{end}/{totalLen}";
        }
        else
        {
            res.StatusCode = 200;
        }

        if (length > 0)
        {
            fs.Seek(start, SeekOrigin.Begin);
            var buffer = new byte[65536];
            var remaining = length;
            try
            {
                while (remaining > 0 && !ct.IsCancellationRequested)
                {
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var n = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct);
                    if (n <= 0) break;
                    await res.OutputStream.WriteAsync(buffer.AsMemory(0, n), ct);
                    remaining -= n;
                }
            }
            catch { }
        }
        try { res.Close(); } catch { }
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpListenerRequest req)
    {
        if (!req.HasEntityBody) return default;
        using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
        var text = await sr.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(text)) return default;
        try { return JsonSerializer.Deserialize<T>(text, JsonOpts); }
        catch { return default; }
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int status, object payload)
    {
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        await WriteTextAsync(res, status, json, "application/json; charset=utf-8");
    }

    private static async Task WriteErrorAsync(HttpListenerResponse res, int status, string message)
        => await WriteJsonAsync(res, status, new { error = message });

    private static async Task WriteTextAsync(HttpListenerResponse res, int status, string content, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        res.StatusCode = status;
        res.ContentType = contentType;
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static string FormatSystemdPreview(AppConfig cfg, string expr)
    {
        var (svc, tmr) = OsScheduleGenerator.GenerateSystemd(cfg, expr);
        return $"# ~/.config/systemd/user/yt-archiver.service\n{svc}\n# ~/.config/systemd/user/yt-archiver.timer\n{tmr}";
    }

    [GeneratedRegex(@"(\d{2}:\d{2}:\d{2}),(\d{3})")]
    private static partial Regex SrtTimeRegex();

    private static string ConvertSrtToVtt(string srt)
        => "WEBVTT\n\n" + SrtTimeRegex().Replace(srt.Replace("\r\n", "\n"), "$1.$2");

    private static string LoadEmbeddedHtml()
    {
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream("YtArchiver.wwwroot.index.html");
        if (stream is not null)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        return "<html><body><h1>yt-archiver UI resource not found</h1></body></html>";
    }

    private sealed record SyncTriggerBody(bool DryRun);
    private sealed record ScheduleInstallBody(string? Type, string? Expr);
    private sealed record DeleteVideosBody(List<string>? Keys, bool RemoveFromArchive);
}
