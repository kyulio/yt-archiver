using System.Text;
using YtArchiver.Models;

namespace YtArchiver.Services;

public static class YtDlpCommandBuilder
{
    private const string DefaultTemplate =
        "%(upload_date>%Y-%m-%d)s - %(title).120B [%(id)s]/%(upload_date>%Y-%m-%d)s - %(title).120B [%(id)s].%(ext)s";

    public static List<string> BuildArgs(
        AppConfig cfg,
        ChannelConfig channel,
        ArchiveOptions? cliOverride = null,
        bool dryRun = false)
    {
        var opt = ArchiveOptions.Resolve(cfg.Defaults, channel.Overrides, cliOverride);
        var chDir = Path.Combine(cfg.ArchiveDir, channel.GetFolderName());
        var archiveFile = Path.Combine(chDir, "archive.txt");

        var tpl = string.IsNullOrWhiteSpace(opt.OutputTemplate) ? DefaultTemplate : opt.OutputTemplate!;
        var args = new List<string>
        {
            "--newline",
            "--ignore-errors",
            "--no-overwrites",
            "--continue",
            "--no-write-playlist-metafiles",
            "--download-archive", archiveFile,
            "-P", chDir,
            "-o", tpl
        };

        if (opt.OrganizeSubfolders ?? true)
        {
            var (dirPart, filePart) = SplitTemplateDirAndFile(tpl);
            string SubPath(string folder) => string.IsNullOrEmpty(dirPart)
                ? $"{folder}/{filePart}"
                : $"{dirPart}/{folder}/{filePart}";

            args.Add("-o"); args.Add($"subtitle:{SubPath("subtitles")}");
            args.Add("-o"); args.Add($"thumbnail:{SubPath("thumbnails")}");
            args.Add("-o"); args.Add($"infojson:{SubPath("metadata")}");
            args.Add("-o"); args.Add($"description:{SubPath("metadata")}");
        }

        if (!string.IsNullOrWhiteSpace(cfg.FfmpegBin) &&
            !cfg.FfmpegBin.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase))
        {
            args.Add("--ffmpeg-location");
            args.Add(cfg.FfmpegBin);
        }

        // Media & format
        var dlVideo = opt.DownloadVideo ?? true;
        var audioOnly = opt.AudioOnly ?? false;
        var mergeFmt = opt.MergeFormat ?? "mkv";

        if (!dlVideo)
        {
            args.Add("--skip-download");
        }
        else if (audioOnly)
        {
            args.Add("-x");
            args.Add("--audio-format");
            var audioFmt = mergeFmt.ToLowerInvariant() is "mp3" or "m4a" or "flac" or "opus" or "wav"
                ? mergeFmt.ToLowerInvariant()
                : "opus";
            args.Add(audioFmt);
            args.Add("--audio-quality");
            args.Add("0");
        }
        else
        {
            var maxRes = opt.MaxResolution ?? 0;
            var formatStr = maxRes > 0
                ? $"bestvideo[height<={maxRes}]+bestaudio/best[height<={maxRes}]/best"
                : (string.IsNullOrWhiteSpace(opt.VideoFormat) ? "bestvideo+bestaudio/best" : opt.VideoFormat!);
            args.Add("-f");
            args.Add(formatStr);

            if (!string.IsNullOrWhiteSpace(mergeFmt))
            {
                args.Add("--merge-output-format");
                args.Add(mergeFmt);
            }
            args.Add("--embed-chapters");
        }

        // Metadata & thumbnails
        if (opt.WriteInfoJson ?? true) args.Add("--write-info-json");
        if (opt.WriteDescription ?? true) args.Add("--write-description");
        if (opt.WriteThumbnail ?? true)
        {
            args.Add("--write-thumbnail");
            args.Add("--convert-thumbnails");
            args.Add("jpg");
        }
        if (dlVideo && (opt.EmbedThumbnail ?? false)) args.Add("--embed-thumbnail");
        if (dlVideo && (opt.EmbedMetadata ?? true)) args.Add("--embed-metadata");

        // Subtitles & Live chat
        var wantSubs = opt.WriteSubs ?? true;
        var wantAutoSubs = opt.WriteAutoSubs ?? true;
        var wantLiveChat = opt.LiveChat ?? true;

        if (wantSubs || wantLiveChat) args.Add("--write-subs");
        if (wantAutoSubs) args.Add("--write-auto-subs");

        if (wantSubs || wantAutoSubs || wantLiveChat)
        {
            var langs = (wantSubs || wantAutoSubs)
                ? (string.IsNullOrWhiteSpace(opt.SubLangs) ? "ko,en" : opt.SubLangs!.Trim())
                : string.Empty;

            if (langs.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                langs = wantLiveChat ? "all" : "all,-live_chat";
            }
            else if (wantLiveChat && !langs.Contains("live_chat", StringComparison.OrdinalIgnoreCase))
            {
                langs = string.IsNullOrEmpty(langs) ? "live_chat" : $"{langs},live_chat";
            }

            args.Add("--sub-langs");
            args.Add(langs);

            if ((wantSubs || wantAutoSubs) && !string.IsNullOrWhiteSpace(opt.SubFormat))
            {
                args.Add("--sub-format");
                args.Add(opt.SubFormat!);
            }

            if (dlVideo && !audioOnly && (opt.EmbedSubs ?? false) && (wantSubs || wantAutoSubs))
            {
                args.Add("--embed-subs");
            }
        }

        // Comments
        if (opt.WriteComments ?? true) args.Add("--write-comments");

        // Rate limiting & retries
        var sleepMin = opt.SleepInterval ?? 0;
        var sleepMax = opt.MaxSleepInterval ?? 0;
        if (sleepMin > 0)
        {
            args.Add("--sleep-interval");
            args.Add(sleepMin.ToString());
            if (sleepMax > sleepMin)
            {
                args.Add("--max-sleep-interval");
                args.Add(sleepMax.ToString());
            }
        }

        var sleepReq = opt.SleepRequests ?? 0;
        if (sleepReq > 0)
        {
            args.Add("--sleep-requests");
            args.Add(sleepReq.ToString());
        }

        var sleepSubs = opt.SleepSubtitles ?? 0;
        if (sleepSubs > 0 && (wantSubs || wantAutoSubs || wantLiveChat))
        {
            args.Add("--sleep-subtitles");
            args.Add(sleepSubs.ToString());
        }

        if (!string.IsNullOrWhiteSpace(opt.LimitRate))
        {
            args.Add("--limit-rate");
            args.Add(opt.LimitRate!);
        }

        var retries = opt.Retries ?? 0;
        if (retries > 0)
        {
            args.Add("--retries");
            args.Add(retries.ToString());
        }

        var fragRetries = opt.FragmentRetries ?? 0;
        if (fragRetries > 0)
        {
            args.Add("--fragment-retries");
            args.Add(fragRetries.ToString());
        }

        var concFrags = opt.ConcurrentFragments ?? 1;
        if (concFrags > 1)
        {
            args.Add("--concurrent-fragments");
            args.Add(Math.Clamp(concFrags, 1, 16).ToString());
        }

        args.Add("--extractor-retries");
        args.Add("3");

        // Authentication
        if (!string.IsNullOrWhiteSpace(opt.CookiesFromBrowser))
        {
            args.Add("--cookies-from-browser");
            args.Add(opt.CookiesFromBrowser!);
        }
        if (!string.IsNullOrWhiteSpace(opt.CookiesFile))
        {
            args.Add("--cookies");
            args.Add(opt.CookiesFile!);
        }

        // Extra args (safely tokenized without shell)
        if (!string.IsNullOrWhiteSpace(opt.ExtraArgs))
        {
            args.AddRange(TokenizeArgs(opt.ExtraArgs!));
        }

        if (dryRun) args.Add("--simulate");

        args.Add("--");
        args.Add(ResolveChannelTargetUrl(channel.Url, channel.ChannelTab));
        return args;
    }

    public static string ResolveChannelTargetUrl(string url, string? tab)
    {
        if (string.IsNullOrWhiteSpace(tab) || tab.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }
        var clean = url.TrimEnd('/');
        var lower = clean.ToLowerInvariant();
        if (lower.EndsWith("/videos") || lower.EndsWith("/streams") || lower.EndsWith("/shorts") || lower.Contains("playlist?list="))
        {
            return url;
        }
        var targetTab = tab.ToLowerInvariant() switch
        {
            "videos" => "videos",
            "streams" => "streams",
            "shorts" => "shorts",
            _ => string.Empty
        };
        return string.IsNullOrEmpty(targetTab) ? url : $"{clean}/{targetTab}";
    }

    private static (string DirPart, string FilePart) SplitTemplateDirAndFile(string tpl)
    {
        var normalized = tpl.Replace('\\', '/');
        var slash = normalized.LastIndexOf('/');
        if (slash < 0) return (string.Empty, normalized);
        return (normalized[..slash], normalized[(slash + 1)..]);
    }

    public static List<string> TokenizeArgs(string input)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        char quote = '\0';
        var inToken = false;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else if (c == '\\' && quote == '"' && i + 1 < input.Length)
                {
                    current.Append(input[++i]);
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (char.IsWhiteSpace(c))
            {
                if (inToken)
                {
                    result.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                inToken = true;
            }
            else if (c == '\\' && i + 1 < input.Length)
            {
                current.Append(input[++i]);
                inToken = true;
            }
            else
            {
                current.Append(c);
                inToken = true;
            }
        }

        if (inToken)
        {
            result.Add(current.ToString());
        }
        return result;
    }

    public static string FormatPreview(string bin, IReadOnlyList<string> args)
    {
        var sb = new StringBuilder(bin);
        foreach (var a in args)
        {
            sb.Append(' ');
            if (a.Length == 0 || a.Any(ch => char.IsWhiteSpace(ch) || ch is '"' or '\'' or '$' or '%'))
            {
                sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
            }
            else
            {
                sb.Append(a);
            }
        }
        return sb.ToString();
    }
}
