using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using YtArchiver.Models;

namespace YtArchiver.Services;

public sealed partial class ConfigStore
{
    private readonly Lock _lock = new();
    private AppConfig _config;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public ConfigStore(string configPath)
    {
        var fullPath = Path.GetFullPath(configPath);
        var baseDir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        _config = AppConfig.CreateDefault(baseDir);
        _config.ConfigPath = fullPath;

        if (File.Exists(fullPath))
        {
            LoadFromDisk(fullPath);
        }
    }

    public string ConfigPath
    {
        get
        {
            lock (_lock) return _config.ConfigPath;
        }
    }

    public AppConfig Snapshot()
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(_config, JsonOptions);
            var copy = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions)
                       ?? AppConfig.CreateDefault(Directory.GetCurrentDirectory());
            copy.ConfigPath = _config.ConfigPath;
            return copy;
        }
    }

    public void Save()
    {
        lock (_lock)
        {
            SaveLocked();
        }
    }

    public void Update(Action<AppConfig> mutator)
    {
        lock (_lock)
        {
            mutator(_config);
            SaveLocked();
        }
    }

    public bool TryAddChannel(ChannelConfig ch, out string error)
    {
        error = string.Empty;
        if (!IsValidUrl(ch.Url))
        {
            error = "Invalid URL (must start with http:// or https://).";
            return false;
        }
        if (string.IsNullOrWhiteSpace(ch.Id))
        {
            ch.Id = DeriveIdFromUrl(ch.Url, ch.Name);
        }
        if (!IsValidChannelId(ch.Id))
        {
            error = "Invalid channel ID (cannot contain path separators or control characters, max 64 chars).";
            return false;
        }
        if (string.IsNullOrWhiteSpace(ch.Name))
        {
            var handle = ExtractHandleFromUrl(ch.Url);
            ch.Name = !string.IsNullOrEmpty(handle) ? handle : ch.Id;
        }
        if (string.IsNullOrWhiteSpace(ch.FolderName))
        {
            ch.FolderName = BuildChannelFolderName(ch.Name, ch.Url, ch.Id);
        }
        else
        {
            ch.FolderName = SanitizeFolderName(ch.FolderName);
        }

        lock (_lock)
        {
            if (_config.Channels.Any(c => c.Id.Equals(ch.Id, StringComparison.OrdinalIgnoreCase)))
            {
                error = $"Channel '{ch.Id}' already exists.";
                return false;
            }
            _config.Channels.Add(ch);
            SaveLocked();
            return true;
        }
    }

    public bool TryUpdateChannel(string id, Action<ChannelConfig> mutator, out string error)
    {
        error = string.Empty;
        lock (_lock)
        {
            var existing = _config.Channels.FirstOrDefault(c => c.Id.Equals(id, StringComparison.Ordinal));
            if (existing is null)
            {
                error = $"Channel '{id}' not found.";
                return false;
            }
            mutator(existing);
            if (!IsValidUrl(existing.Url))
            {
                error = "Invalid channel URL.";
                return false;
            }
            SaveLocked();
            return true;
        }
    }

    public bool RemoveChannel(string id)
    {
        lock (_lock)
        {
            var removed = _config.Channels.RemoveAll(c => c.Id.Equals(id, StringComparison.Ordinal)) > 0;
            if (removed) SaveLocked();
            return removed;
        }
    }

    private void LoadFromDisk(string path)
    {
        var text = File.ReadAllText(path, Encoding.UTF8);
        var loaded = JsonSerializer.Deserialize<AppConfig>(text, JsonOptions);
        if (loaded is null) return;

        var baseDir = Path.GetDirectoryName(path) ?? Directory.GetCurrentDirectory();
        var fallback = AppConfig.CreateDefault(baseDir);

        loaded.ConfigPath = path;
        if (string.IsNullOrWhiteSpace(loaded.ArchiveDir)) loaded.ArchiveDir = fallback.ArchiveDir;
        if (string.IsNullOrWhiteSpace(loaded.LogDir)) loaded.LogDir = fallback.LogDir;
        if (string.IsNullOrWhiteSpace(loaded.YtDlpBin)) loaded.YtDlpBin = "yt-dlp";
        if (string.IsNullOrWhiteSpace(loaded.FfmpegBin)) loaded.FfmpegBin = "ffmpeg";
        loaded.Defaults ??= ArchiveOptions.CreateGlobalDefaults();
        loaded.Defaults.OrganizeSubfolders ??= true;
        loaded.Defaults.ConcurrentFragments ??= 4;
        if (loaded.MaxConcurrentJobs <= 0) loaded.MaxConcurrentJobs = 2;
        loaded.Discord ??= new DiscordConfig();
        loaded.Scheduler ??= new SchedulerConfig();
        loaded.Channels ??= [];

        _config = loaded;
    }

    private void SaveLocked()
    {
        var dir = Path.GetDirectoryName(_config.ConfigPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var tmp = $"{_config.ConfigPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(_config, JsonOptions);
        File.WriteAllText(tmp, json, new UTF8Encoding(false));
        File.Move(tmp, _config.ConfigPath, overwrite: true);
    }

    private static readonly char[] ForbiddenPathChars = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    public static bool IsValidChannelId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64) return false;
        if (id is "." or ".." || id.Contains("..", StringComparison.Ordinal)) return false;
        foreach (var c in id)
        {
            if (char.IsControl(c) || ForbiddenPathChars.Contains(c)) return false;
        }
        return true;
    }

    public static bool IsValidUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 512) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme is "http" or "https";
    }

    public static string? ExtractHandleFromUrl(string url)
    {
        var atIdx = url.IndexOf("/@", StringComparison.Ordinal);
        if (atIdx < 0) return null;
        var raw = url[(atIdx + 2)..];
        var sep = raw.IndexOfAny(['/', '?', '#']);
        if (sep >= 0) raw = raw[..sep];
        try { raw = Uri.UnescapeDataString(raw); } catch { }
        raw = raw.Trim();
        return string.IsNullOrEmpty(raw) ? null : raw;
    }

    public static string SanitizeFolderName(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input.Trim())
        {
            if (char.IsControl(ch)) continue;
            if (ForbiddenPathChars.Contains(ch)) sb.Append('_');
            else sb.Append(ch);
            if (sb.Length >= 96) break;
        }
        var res = sb.ToString().Trim(' ', '.');
        while (res.Contains("..", StringComparison.Ordinal))
        {
            res = res.Replace("..", "_", StringComparison.Ordinal);
        }
        return res;
    }

    public static string BuildChannelFolderName(string? name, string url, string fallbackId)
    {
        var cleanName = SanitizeFolderName(name ?? string.Empty);
        var handle = ExtractHandleFromUrl(url);
        var cleanHandle = handle is not null ? SanitizeFolderName(handle) : string.Empty;

        if (!string.IsNullOrEmpty(cleanName) && !string.IsNullOrEmpty(cleanHandle))
        {
            // Avoid duplicating @handle if user already typed "Name@handle"
            if (cleanName.Contains('@')) return cleanName;
            return $"{cleanName}@{cleanHandle}";
        }
        if (!string.IsNullOrEmpty(cleanHandle)) return $"@{cleanHandle}";
        if (!string.IsNullOrEmpty(cleanName)) return cleanName;
        return SanitizeFolderName(fallbackId);
    }

    public static string DeriveIdFromUrl(string url, string? preferredName = null)
    {
        var handle = ExtractHandleFromUrl(url);
        string raw;
        if (!string.IsNullOrEmpty(handle))
        {
            raw = handle;
        }
        else if (!string.IsNullOrWhiteSpace(preferredName))
        {
            raw = preferredName;
        }
        else
        {
            var clean = url.Split('?', '#')[0].TrimEnd('/');
            var lastSlash = clean.LastIndexOf('/');
            raw = lastSlash >= 0 ? clean[(lastSlash + 1)..] : clean;
            try { raw = Uri.UnescapeDataString(raw); } catch { }
        }

        var slug = Slugify(raw);
        return string.IsNullOrEmpty(slug) ? $"ch-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}" : slug;
    }

    public static string Slugify(string input)
    {
        var sb = new StringBuilder();
        var prevDash = false;
        foreach (var ch in input.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                prevDash = false;
            }
            else if (ch is '_' or '-')
            {
                if (sb.Length > 0 && !prevDash)
                {
                    sb.Append(ch);
                    prevDash = true;
                }
            }
            else if (sb.Length > 0 && !prevDash)
            {
                sb.Append('-');
                prevDash = true;
            }
            if (sb.Length >= 64) break;
        }
        return sb.ToString().Trim('-', '_');
    }

    public static string ExpandPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var p = path.Trim();
        if (p == "~" || p.StartsWith("~/", StringComparison.Ordinal) || p.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            p = p.Length == 1 ? home : Path.Combine(home, p[2..]);
        }
        return Path.GetFullPath(p);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "N/A";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = bytes;
        var idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx == 0 ? $"{bytes} B" : $"{val:F2} {units[idx]}";
    }
}
