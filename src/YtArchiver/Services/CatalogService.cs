using System.Text;
using System.Text.Json;
using YtArchiver.Models;

namespace YtArchiver.Services;

public sealed class CatalogService
{
    private static readonly string[] MediaExts = [".mp4", ".mkv", ".webm", ".m4v", ".mov", ".opus", ".m4a", ".mp3", ".flac", ".wav"];
    private static readonly string[] ThumbExts = [".jpg", ".jpeg", ".webp", ".png"];
    private static readonly string[] SubExts = [".vtt", ".srt", ".ass"];

    private readonly ConfigStore _configStore;
    private readonly Lock _lock = new();
    private Dictionary<string, VideoEntry> _entries = new(StringComparer.Ordinal);
    private DateTimeOffset? _lastIndexedAt;

    public CatalogService(ConfigStore configStore)
    {
        _configStore = configStore;
        LoadPersistedIndex();
    }

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    public DateTimeOffset? LastIndexedAt
    {
        get { lock (_lock) return _lastIndexedAt; }
    }

    public Task<int> RebuildAllAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var cfg = _configStore.Snapshot();
            var archiveDir = cfg.ArchiveDir;
            var next = new Dictionary<string, VideoEntry>(StringComparer.Ordinal);

            if (Directory.Exists(archiveDir))
            {
                foreach (var chDir in Directory.EnumerateDirectories(archiveDir))
                {
                    ct.ThrowIfCancellationRequested();
                    var dirName = Path.GetFileName(chDir);
                    if (string.IsNullOrEmpty(dirName) || dirName.StartsWith('.')) continue;
                    var matched = cfg.Channels.FirstOrDefault(c =>
                        c.GetFolderName().Equals(dirName, StringComparison.Ordinal) ||
                        c.Id.Equals(dirName, StringComparison.Ordinal));
                    var chId = matched?.Id ?? dirName;
                    ScanChannelDir(archiveDir, chId, chDir, next, ct);
                }
            }

            lock (_lock)
            {
                _entries = next;
                _lastIndexedAt = DateTimeOffset.UtcNow;
            }
            SavePersistedIndex(archiveDir);
            return next.Count;
        }, ct);
    }

    public Task<int> ReindexChannelAsync(string channelId, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var cfg = _configStore.Snapshot();
            var archiveDir = cfg.ArchiveDir;
            var matched = cfg.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.Ordinal));
            var chDir = Path.Combine(archiveDir, matched?.GetFolderName() ?? channelId);
            var scanned = new Dictionary<string, VideoEntry>(StringComparer.Ordinal);

            if (Directory.Exists(chDir))
            {
                ScanChannelDir(archiveDir, channelId, chDir, scanned, ct);
            }

            lock (_lock)
            {
                var toRemove = _entries.Values
                    .Where(v => v.ChannelId.Equals(channelId, StringComparison.Ordinal))
                    .Select(v => v.Key)
                    .ToList();
                foreach (var k in toRemove) _entries.Remove(k);
                foreach (var kv in scanned) _entries[kv.Key] = kv.Value;
                _lastIndexedAt = DateTimeOffset.UtcNow;
            }
            SavePersistedIndex(archiveDir);
            return scanned.Count;
        }, ct);
    }

    public CatalogPageResult Search(CatalogQuery query)
    {
        List<VideoEntry> snapshot;
        lock (_lock)
        {
            snapshot = [.. _entries.Values];
        }

        IEnumerable<VideoEntry> q = snapshot;

        if (!string.IsNullOrWhiteSpace(query.ChannelId))
        {
            q = q.Where(v => v.ChannelId.Equals(query.ChannelId, StringComparison.Ordinal));
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            var terms = query.Search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            q = q.Where(v => terms.All(t => MatchesTerm(v, t)));
        }

        q = (query.Sort ?? "date_desc").ToLowerInvariant() switch
        {
            "date_asc" => q.OrderBy(v => v.UploadDate, StringComparer.Ordinal).ThenBy(v => v.Title, StringComparer.OrdinalIgnoreCase),
            "title" => q.OrderBy(v => v.Title, StringComparer.OrdinalIgnoreCase),
            "size_desc" => q.OrderByDescending(v => v.MediaBytes),
            "views_desc" => q.OrderByDescending(v => v.ViewCount),
            "duration_desc" => q.OrderByDescending(v => v.DurationSeconds),
            _ => q.OrderByDescending(v => v.UploadDate, StringComparer.Ordinal).ThenByDescending(v => v.IndexedAt)
        };

        var all = q.ToList();
        var pageSize = Math.Clamp(query.PageSize <= 0 ? 24 : query.PageSize, 1, 100);
        var page = Math.Max(1, query.Page);
        var items = all.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        return new CatalogPageResult
        {
            Total = all.Count,
            Page = page,
            PageSize = pageSize,
            Items = items
        };
    }

    public VideoEntry? GetByKey(string key)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(key, out var e) ? e : null;
        }
    }

    public int DeleteVideos(IReadOnlyList<string> keys, bool removeFromArchiveTxt = false)
    {
        if (keys.Count == 0) return 0;
        var cfg = _configStore.Snapshot();
        var root = Path.GetFullPath(cfg.ArchiveDir);
        var deleted = 0;
        var archiveIdsToRemoveByChannel = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            VideoEntry? entry;
            lock (_lock)
            {
                _entries.TryGetValue(key, out entry);
            }
            if (entry is null) continue;

            var ch = cfg.Channels.FirstOrDefault(c => c.Id.Equals(entry.ChannelId, StringComparison.Ordinal));
            var chFolder = ch?.GetFolderName() ?? entry.ChannelId;
            var chDir = Path.GetFullPath(Path.Combine(root, chFolder));

            var dirsToPrune = new HashSet<string>(StringComparer.Ordinal);
            var candidateRelPaths = new List<string?>
            {
                entry.MediaRelPath,
                entry.ThumbnailRelPath,
                entry.InfoJsonRelPath
            };
            foreach (var s in entry.Subtitles) candidateRelPaths.Add(s.RelPath);

            // Also find sibling .description and .live_chat.json
            if (!string.IsNullOrWhiteSpace(entry.InfoJsonRelPath) &&
                entry.InfoJsonRelPath.EndsWith(".info.json", StringComparison.OrdinalIgnoreCase))
            {
                var infoFull = ResolveSafePath(entry.InfoJsonRelPath);
                if (infoFull is not null)
                {
                    var stem = infoFull[..^".info.json".Length];
                    var baseName = Path.GetFileName(stem);
                    var infoDir = Path.GetDirectoryName(infoFull) ?? chDir;
                    var videoDir = Path.GetFileName(infoDir).Equals("metadata", StringComparison.OrdinalIgnoreCase)
                        ? (Directory.GetParent(infoDir)?.FullName ?? infoDir)
                        : infoDir;

                    TryDeleteFileInside(root, stem + ".description", dirsToPrune);
                    TryDeleteFileInside(root, Path.Combine(videoDir, "subtitles", baseName + ".live_chat.json"), dirsToPrune);
                    TryDeleteFileInside(root, Path.Combine(videoDir, baseName + ".live_chat.json"), dirsToPrune);
                }
            }

            foreach (var rel in candidateRelPaths)
            {
                var full = ResolveSafePath(rel);
                if (full is not null)
                {
                    TryDeleteFileInside(root, full, dirsToPrune);
                }
            }

            // Clean up empty subfolders (metadata/thumbnails/subtitles) and empty video dir, never chDir
            foreach (var dir in dirsToPrune.OrderByDescending(d => d.Length))
            {
                PruneEmptyParentsUpTo(dir, chDir);
            }

            if (removeFromArchiveTxt && !string.IsNullOrWhiteSpace(entry.VideoId))
            {
                if (!archiveIdsToRemoveByChannel.TryGetValue(chDir, out var idSet))
                {
                    idSet = new HashSet<string>(StringComparer.Ordinal);
                    archiveIdsToRemoveByChannel[chDir] = idSet;
                }
                idSet.Add(entry.VideoId);
            }

            lock (_lock)
            {
                _entries.Remove(key);
            }
            deleted++;
        }

        foreach (var (chDir, idSet) in archiveIdsToRemoveByChannel)
        {
            RemoveIdsFromArchiveTxt(Path.Combine(chDir, "archive.txt"), idSet);
        }

        if (deleted > 0)
        {
            SavePersistedIndex(cfg.ArchiveDir);
        }
        return deleted;
    }

    public int PurgeChannelVideos(string channelId)
    {
        var cfg = _configStore.Snapshot();
        var root = Path.GetFullPath(cfg.ArchiveDir);
        var ch = cfg.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.Ordinal));
        var chFolder = ch?.GetFolderName() ?? channelId;
        var chDir = Path.GetFullPath(Path.Combine(root, chFolder));

        if (!chDir.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return 0;
        }

        if (Directory.Exists(chDir))
        {
            Directory.Delete(chDir, recursive: true);
        }

        int removed;
        lock (_lock)
        {
            var keys = _entries.Values
                .Where(v => v.ChannelId.Equals(channelId, StringComparison.Ordinal))
                .Select(v => v.Key)
                .ToList();
            foreach (var k in keys) _entries.Remove(k);
            removed = keys.Count;
        }
        SavePersistedIndex(cfg.ArchiveDir);
        return removed;
    }

    private static void TryDeleteFileInside(string root, string fullPath, HashSet<string> dirsToPrune)
    {
        var normalized = Path.GetFullPath(fullPath);
        if (!normalized.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;
        if (!File.Exists(normalized)) return;
        try
        {
            File.Delete(normalized);
            var parent = Path.GetDirectoryName(normalized);
            if (!string.IsNullOrEmpty(parent)) dirsToPrune.Add(parent);
        }
        catch { }
    }

    private static void PruneEmptyParentsUpTo(string startDir, string stopDir)
    {
        var cur = Path.GetFullPath(startDir);
        var boundary = Path.GetFullPath(stopDir);
        while (!string.IsNullOrEmpty(cur) &&
               cur.StartsWith(boundary + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            try
            {
                if (Directory.Exists(cur) && !Directory.EnumerateFileSystemEntries(cur).Any())
                {
                    Directory.Delete(cur);
                    cur = Path.GetDirectoryName(cur) ?? string.Empty;
                }
                else
                {
                    break;
                }
            }
            catch
            {
                break;
            }
        }
    }

    private static void RemoveIdsFromArchiveTxt(string archiveFile, HashSet<string> videoIds)
    {
        if (!File.Exists(archiveFile) || videoIds.Count == 0) return;
        try
        {
            var lines = File.ReadAllLines(archiveFile, Encoding.UTF8);
            var kept = lines.Where(line =>
            {
                var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return parts.Length < 2 || !videoIds.Contains(parts[^1]);
            }).ToArray();
            if (kept.Length != lines.Length)
            {
                File.WriteAllLines(archiveFile, kept, new UTF8Encoding(false));
            }
        }
        catch { }
    }

    public string? ResolveSafePath(string? relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath)) return null;
        var cfg = _configStore.Snapshot();
        var root = Path.GetFullPath(cfg.ArchiveDir);
        var candidate = Path.GetFullPath(Path.Combine(root, relPath));
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return null;
        }
        return File.Exists(candidate) ? candidate : null;
    }

    public List<CommentItem> LoadComments(string key, int limit = 100)
    {
        var entry = GetByKey(key);
        if (entry?.InfoJsonRelPath is null) return [];
        var full = ResolveSafePath(entry.InfoJsonRelPath);
        if (full is null) return [];

        var result = new List<CommentItem>();
        try
        {
            using var fs = File.OpenRead(full);
            using var doc = JsonDocument.Parse(fs);
            if (!doc.RootElement.TryGetProperty("comments", out var comments) ||
                comments.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var c in comments.EnumerateArray())
            {
                if (result.Count >= limit) break;
                result.Add(new CommentItem
                {
                    Author = GetJsonString(c, "author") ?? "Unknown",
                    Text = GetJsonString(c, "text") ?? string.Empty,
                    LikeCount = GetJsonLong(c, "like_count"),
                    TimeText = GetJsonString(c, "_time_text") ?? string.Empty
                });
            }
        }
        catch { }
        return result;
    }

    private static bool MatchesTerm(VideoEntry v, string term)
    {
        return v.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
               || v.Uploader.Contains(term, StringComparison.OrdinalIgnoreCase)
               || v.ChannelId.Contains(term, StringComparison.OrdinalIgnoreCase)
               || v.VideoId.Contains(term, StringComparison.OrdinalIgnoreCase)
               || v.Description.Contains(term, StringComparison.OrdinalIgnoreCase)
               || v.Tags.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static void ScanChannelDir(
        string archiveRoot,
        string channelId,
        string chDir,
        Dictionary<string, VideoEntry> target,
        CancellationToken ct)
    {
        var infoFiles = new List<string>();
        var mediaByDir = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        try
        {
            foreach (var file in Directory.EnumerateFiles(chDir, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (file.EndsWith(".info.json", StringComparison.OrdinalIgnoreCase))
                {
                    infoFiles.Add(file);
                }
                else
                {
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    if (MediaExts.Contains(ext))
                    {
                        var dir = Path.GetDirectoryName(file) ?? chDir;
                        if (!mediaByDir.TryGetValue(dir, out var list))
                        {
                            list = [];
                            mediaByDir[dir] = list;
                        }
                        list.Add(file);
                    }
                }
            }
        }
        catch { }

        var matchedMedia = new HashSet<string>(StringComparer.Ordinal);

        foreach (var infoPath in infoFiles)
        {
            ct.ThrowIfCancellationRequested();
            var entry = ParseInfoJson(archiveRoot, channelId, infoPath, matchedMedia);
            if (entry is not null)
            {
                target[entry.Key] = entry;
            }
        }

        // Also index standalone media files that have no .info.json (when metadata was disabled)
        foreach (var (_, files) in mediaByDir)
        {
            foreach (var mediaPath in files)
            {
                if (matchedMedia.Contains(mediaPath)) continue;
                var fileName = Path.GetFileNameWithoutExtension(mediaPath);
                var ext = Path.GetExtension(mediaPath).TrimStart('.').ToLowerInvariant();
                var videoId = ExtractBracketId(fileName) ?? ConfigStore.Slugify(fileName);
                if (string.IsNullOrEmpty(videoId)) videoId = Guid.NewGuid().ToString("N")[..11];

                var key = $"{channelId}:{videoId}";
                if (target.ContainsKey(key)) continue;

                var fi = new FileInfo(mediaPath);
                var dir = Path.GetDirectoryName(mediaPath) ?? chDir;
                var stem = Path.Combine(dir, fileName);

                var entry = new VideoEntry
                {
                    Key = key,
                    ChannelId = channelId,
                    VideoId = videoId,
                    Title = fileName,
                    Uploader = channelId,
                    UploadDate = ExtractDatePrefix(fileName) ?? fi.LastWriteTime.ToString("yyyy-MM-dd"),
                    MediaRelPath = ToRelPath(archiveRoot, mediaPath),
                    MediaExt = ext,
                    MediaBytes = fi.Length,
                    ThumbnailRelPath = FindVideoThumbnail(archiveRoot, dir, fileName),
                    IndexedAt = DateTimeOffset.UtcNow
                };
                target[key] = entry;
            }
        }
    }

    private static VideoEntry? ParseInfoJson(
        string archiveRoot,
        string channelId,
        string infoPath,
        HashSet<string> matchedMedia)
    {
        try
        {
            using var fs = File.OpenRead(infoPath);
            using var doc = JsonDocument.Parse(fs);
            var root = doc.RootElement;

            // Skip channel/playlist-level .info.json files
            var type = GetJsonString(root, "_type");
            if (string.Equals(type, "playlist", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(type, "multi_video", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var videoId = GetJsonString(root, "id");
            if (string.IsNullOrWhiteSpace(videoId)) return null;

            var stem = infoPath[..^".info.json".Length];
            var infoDir = Path.GetDirectoryName(infoPath) ?? archiveRoot;
            var baseName = Path.GetFileName(stem);

            // Support both organized (<videoDir>/metadata/<name>.info.json) and flat (<videoDir>/<name>.info.json)
            var videoDir = Path.GetFileName(infoDir).Equals("metadata", StringComparison.OrdinalIgnoreCase)
                ? (Directory.GetParent(infoDir)?.FullName ?? infoDir)
                : infoDir;

            string? mediaPath = FindVideoMedia(videoDir, infoDir, baseName, videoId);
            if (mediaPath is not null)
            {
                matchedMedia.Add(mediaPath);
            }

            long mediaBytes = 0;
            string? mediaExt = null;
            if (mediaPath is not null)
            {
                mediaBytes = new FileInfo(mediaPath).Length;
                mediaExt = Path.GetExtension(mediaPath).TrimStart('.').ToLowerInvariant();
            }

            var subs = new List<SubtitleFileRef>();
            var hasLiveChat = false;
            var seenSubPaths = new HashSet<string>(StringComparer.Ordinal);
            string[] subSearchDirs = [Path.Combine(videoDir, "subtitles"), videoDir];
            foreach (var subDir in subSearchDirs)
            {
                if (!Directory.Exists(subDir)) continue;
                try
                {
                    foreach (var f in Directory.EnumerateFiles(subDir))
                    {
                        var fn = Path.GetFileName(f);
                        if (!fn.StartsWith(baseName + ".", StringComparison.Ordinal)) continue;
                        var tail = fn[(baseName.Length + 1)..];
                        if (tail.Equals("live_chat.json", StringComparison.OrdinalIgnoreCase))
                        {
                            hasLiveChat = true;
                            continue;
                        }
                        var ext = Path.GetExtension(tail).ToLowerInvariant();
                        if (SubExts.Contains(ext))
                        {
                            var rel = ToRelPath(archiveRoot, f);
                            if (seenSubPaths.Add(rel))
                            {
                                var lang = tail[..^ext.Length];
                                subs.Add(new SubtitleFileRef { Lang = lang, RelPath = rel });
                            }
                        }
                    }
                }
                catch { }
            }

            var tags = new List<string>();
            if (root.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagsEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } s)
                    {
                        tags.Add(s);
                        if (tags.Count >= 20) break;
                    }
                }
            }

            var commentCount = (int)GetJsonLong(root, "comment_count");
            if (commentCount == 0 && root.TryGetProperty("comments", out var cEl) && cEl.ValueKind == JsonValueKind.Array)
            {
                commentCount = cEl.GetArrayLength();
            }

            var desc = GetJsonString(root, "description") ?? string.Empty;
            if (desc.Length > 4000) desc = desc[..4000];

            return new VideoEntry
            {
                Key = $"{channelId}:{videoId}",
                ChannelId = channelId,
                VideoId = videoId,
                Title = GetJsonString(root, "title") ?? baseName,
                Uploader = GetJsonString(root, "uploader") ?? GetJsonString(root, "channel") ?? channelId,
                UploadDate = FormatUploadDate(GetJsonString(root, "upload_date")),
                DurationSeconds = (int)GetJsonLong(root, "duration"),
                ViewCount = GetJsonLong(root, "view_count"),
                LikeCount = GetJsonLong(root, "like_count"),
                CommentCount = commentCount,
                Description = desc,
                Tags = tags,
                WebpageUrl = GetJsonString(root, "webpage_url") ?? $"https://www.youtube.com/watch?v={videoId}",
                MediaRelPath = mediaPath is not null ? ToRelPath(archiveRoot, mediaPath) : null,
                MediaExt = mediaExt,
                MediaBytes = mediaBytes,
                ThumbnailRelPath = FindVideoThumbnail(archiveRoot, videoDir, baseName),
                InfoJsonRelPath = ToRelPath(archiveRoot, infoPath),
                Subtitles = subs,
                HasLiveChat = hasLiveChat,
                IndexedAt = DateTimeOffset.UtcNow
            };
        }
        catch
        {
            return null;
        }
    }

    private static string? FindVideoMedia(string videoDir, string infoDir, string baseName, string videoId)
    {
        string[] dirs = videoDir == infoDir ? [videoDir] : [videoDir, infoDir];
        foreach (var d in dirs)
        {
            foreach (var ext in MediaExts)
            {
                var p = Path.Combine(d, baseName + ext);
                if (File.Exists(p)) return p;
            }
        }
        // Fallback: match by [videoId] inside videoDir
        if (Directory.Exists(videoDir))
        {
            try
            {
                var idTag = $"[{videoId}]";
                foreach (var f in Directory.EnumerateFiles(videoDir))
                {
                    var ext = Path.GetExtension(f).ToLowerInvariant();
                    if (MediaExts.Contains(ext) && Path.GetFileName(f).Contains(idTag, StringComparison.Ordinal))
                    {
                        return f;
                    }
                }
            }
            catch { }
        }
        return null;
    }

    private static string? FindVideoThumbnail(string archiveRoot, string videoDir, string baseName)
    {
        string[] dirs = [Path.Combine(videoDir, "thumbnails"), videoDir];
        foreach (var d in dirs)
        {
            if (!Directory.Exists(d)) continue;
            foreach (var ext in ThumbExts)
            {
                var p = Path.Combine(d, baseName + ext);
                if (File.Exists(p)) return ToRelPath(archiveRoot, p);
            }
        }
        return null;
    }

    private static string ToRelPath(string root, string fullPath)
        => Path.GetRelativePath(root, fullPath).Replace('\\', '/');

    private static string FormatUploadDate(string? raw)
    {
        if (raw is { Length: 8 } && raw.All(char.IsAsciiDigit))
        {
            return $"{raw[..4]}-{raw[4..6]}-{raw[6..8]}";
        }
        return raw ?? string.Empty;
    }

    private static string? ExtractBracketId(string name)
    {
        var open = name.LastIndexOf('[');
        var close = name.LastIndexOf(']');
        if (open >= 0 && close > open + 1)
        {
            var id = name[(open + 1)..close];
            if (id.Length is >= 4 and <= 32) return id;
        }
        return null;
    }

    private static string? ExtractDatePrefix(string name)
    {
        if (name.Length >= 10 && name[4] == '-' && name[7] == '-')
        {
            return name[..10];
        }
        return null;
    }

    private static string? GetJsonString(JsonElement el, string prop)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long GetJsonLong(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt64(out var l)) return l;
            if (v.TryGetDouble(out var d)) return (long)d;
        }
        return 0;
    }

    private void LoadPersistedIndex()
    {
        try
        {
            var cfg = _configStore.Snapshot();
            var idxPath = Path.Combine(cfg.ArchiveDir, ".catalog.json");
            if (!File.Exists(idxPath)) return;
            var json = File.ReadAllText(idxPath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<VideoEntry>>(json, ConfigStore.JsonOptions);
            if (list is null) return;
            lock (_lock)
            {
                _entries = list.ToDictionary(v => v.Key, StringComparer.Ordinal);
                _lastIndexedAt = File.GetLastWriteTimeUtc(idxPath);
            }
        }
        catch { }
    }

    private void SavePersistedIndex(string archiveDir)
    {
        try
        {
            Directory.CreateDirectory(archiveDir);
            List<VideoEntry> list;
            lock (_lock) list = [.. _entries.Values];
            var idxPath = Path.Combine(archiveDir, ".catalog.json");
            var tmp = $"{idxPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, ConfigStore.JsonOptions), new UTF8Encoding(false));
            File.Move(tmp, idxPath, overwrite: true);
        }
        catch { }
    }
}
