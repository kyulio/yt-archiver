using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using YtArchiver.Models;

namespace YtArchiver.Services;

public sealed class ArchiverService
{
    private const int LogRingCap = 1000;

    private readonly ConfigStore _configStore;
    private readonly DiscordNotifier _discord;
    private readonly Channel<SyncRequest> _queue = Channel.CreateUnbounded<SyncRequest>();
    private readonly Lock _stateLock = new();
    private readonly LinkedList<LogEntry> _ring = new();
    private readonly List<Channel<LogEntry>> _logSubscribers = [];

    private long _nextSeq = 1;
    private bool _running;
    private string? _currentChannel;
    private int _currentAttempt;
    private int _maxAttempts;
    private int _queuedJobs;
    private DateTimeOffset? _startedAt;
    private DateTimeOffset? _finishedAt;
    private int _lastExitCode;

    private Process? _activeProcess;
    private CancellationTokenSource? _activeJobCts;

    public event Func<string, Task>? ChannelSynced;

    public ArchiverService(ConfigStore configStore, DiscordNotifier discord)
    {
        _configStore = configStore;
        _discord = discord;
    }

    public RuntimeStatus GetStatus()
    {
        lock (_stateLock)
        {
            return new RuntimeStatus
            {
                Running = _running,
                CurrentChannel = _currentChannel,
                CurrentAttempt = _currentAttempt,
                MaxAttempts = _maxAttempts,
                QueuedJobs = _queuedJobs,
                StartedAt = _startedAt,
                FinishedAt = _finishedAt,
                LastExitCode = _lastExitCode
            };
        }
    }

    public (long NextSeq, List<LogEntry> Lines) GetLogsSince(long sinceSeq)
    {
        lock (_stateLock)
        {
            var list = _ring.Where(e => e.Seq >= sinceSeq).ToList();
            return (_nextSeq, list);
        }
    }

    public (ChannelReader<LogEntry> Reader, IDisposable Subscription) SubscribeLogs()
    {
        var ch = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.DropOldest
        });
        lock (_stateLock)
        {
            _logSubscribers.Add(ch);
        }
        return (ch.Reader, new Unsubscriber(_stateLock, _logSubscribers, ch));
    }

    public void Enqueue(SyncRequest req)
    {
        lock (_stateLock)
        {
            _queuedJobs++;
        }
        _queue.Writer.TryWrite(req);
        AppendLog($"[queue] 작업 등록: {(string.IsNullOrEmpty(req.ChannelId) ? "전체 채널" : req.ChannelId)} (trigger={req.Trigger}{(req.DryRun ? ", dry-run" : "")})", false, null);
    }

    public void RequestStop()
    {
        Process? proc;
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            proc = _activeProcess;
            cts = _activeJobCts;
        }
        try { cts?.Cancel(); } catch { }
        try
        {
            if (proc is not null && !proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch { }
        AppendLog("[control] 중지 신호를 전송했습니다.", false, null);
    }

    public async Task RunQueueLoopAsync(CancellationToken hostCt)
    {
        await foreach (var req in _queue.Reader.ReadAllAsync(hostCt))
        {
            lock (_stateLock)
            {
                _queuedJobs = Math.Max(0, _queuedJobs - 1);
            }
            try
            {
                if (string.IsNullOrWhiteSpace(req.ChannelId))
                {
                    await SyncAllAsync(req.CliOverrides, req.DryRun, echoStdout: false, hostCt);
                }
                else
                {
                    var cfg = _configStore.Snapshot();
                    var ch = cfg.Channels.FirstOrDefault(c => c.Id.Equals(req.ChannelId, StringComparison.Ordinal));
                    if (ch is not null)
                    {
                        await SyncChannelAsync(cfg, ch, req.CliOverrides, req.DryRun, echoStdout: false, hostCt);
                    }
                    else
                    {
                        AppendLog($"[warn] 채널 '{req.ChannelId}'을(를) 찾을 수 없습니다.", false, null);
                    }
                }
            }
            catch (OperationCanceledException) when (hostCt.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AppendLog($"[error] 작업 처리 중 예외: {ex.Message}", false, null);
            }
        }
    }

    public async Task<int> SyncAllAsync(
        ArchiveOptions? cliOverride,
        bool dryRun,
        bool echoStdout,
        CancellationToken ct = default)
    {
        var cfg = _configStore.Snapshot();
        var enabled = cfg.Channels.Where(c => c.Enabled).ToList();
        if (enabled.Count == 0)
        {
            AppendLog("활성화된 채널이 없습니다.", echoStdout, null);
            return 0;
        }

        var overall = 0;
        foreach (var ch in enabled)
        {
            if (ct.IsCancellationRequested)
            {
                overall = 130;
                break;
            }
            var res = await SyncChannelAsync(cfg, ch, cliOverride, dryRun, echoStdout, ct);
            if (res.ExitCode != 0) overall = res.ExitCode;
            if (res.Cancelled) break;
        }
        return overall;
    }

    public async Task<SyncResult> SyncChannelAsync(
        AppConfig cfg,
        ChannelConfig ch,
        ArchiveOptions? cliOverride,
        bool dryRun,
        bool echoStdout,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var chDir = Path.Combine(cfg.ArchiveDir, ch.Id);
        var archiveFile = Path.Combine(chDir, "archive.txt");
        var logFile = Path.Combine(cfg.LogDir, $"{ch.Id}.log");

        Directory.CreateDirectory(chDir);
        Directory.CreateDirectory(cfg.LogDir);

        var beforeCount = CountArchiveLines(archiveFile);
        var resolved = ArchiveOptions.Resolve(cfg.Defaults, ch.Overrides, cliOverride);
        var args = YtDlpCommandBuilder.BuildArgs(cfg, ch, cliOverride, dryRun);
        var maxAttempts = 1 + Math.Max(0, resolved.WrapperRetries ?? 2);
        var retryDelay = Math.Max(1, resolved.WrapperRetryDelay ?? 30);

        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_stateLock)
        {
            _running = true;
            _currentChannel = ch.Id;
            _currentAttempt = 1;
            _maxAttempts = maxAttempts;
            _startedAt = DateTimeOffset.UtcNow;
            _activeJobCts = jobCts;
        }

        using var logWriter = new StreamWriter(logFile, append: true, new UTF8Encoding(false)) { AutoFlush = true };

        AppendLog($"=== Sync started: {ch.Id} ({ch.Url}){(dryRun ? " [DRY-RUN]" : "")} ===", echoStdout, logWriter);

        if (!dryRun && !CheckStorageQuota(cfg, ch.Id, resolved, out var quotaReason))
        {
            AppendLog($"[quota] {quotaReason} — 동기화를 건너뜁니다.", echoStdout, logWriter);
            sw.Stop();
            SaveLastSyncMeta(chDir, DateTimeOffset.UtcNow, 28);
            lock (_stateLock)
            {
                _running = false;
                _currentChannel = null;
                _finishedAt = DateTimeOffset.UtcNow;
                _lastExitCode = 28;
                _activeJobCts = null;
            }
            var quotaRes = new SyncResult
            {
                ChannelId = ch.Id,
                ChannelName = ch.Name,
                ExitCode = 28,
                NewVideos = 0,
                TotalVideos = beforeCount,
                Duration = sw.Elapsed,
                DryRun = false,
                Cancelled = false
            };
            await _discord.NotifyResultAsync(cfg.Discord, quotaRes, CancellationToken.None);
            return quotaRes;
        }

        AppendLog($"CMD: {YtDlpCommandBuilder.FormatPreview(cfg.YtDlpBin, args)}", echoStdout, logWriter);

        await _discord.NotifyStartAsync(cfg.Discord, ch, dryRun, ct);

        var exitCode = 0;
        var cancelled = false;
        var quotaExceeded = false;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (jobCts.IsCancellationRequested)
            {
                cancelled = true;
                exitCode = 130;
                break;
            }

            lock (_stateLock) _currentAttempt = attempt;

            if (attempt > 1)
            {
                AppendLog($"Retry attempt {attempt}/{maxAttempts} after {retryDelay}s delay...", echoStdout, logWriter);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(retryDelay), jobCts.Token);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                    exitCode = 130;
                    break;
                }
            }

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(jobCts.Token);
            Task? monitorTask = null;
            var hasQuota = !dryRun && (cfg.MaxArchiveSizeGb > 0 || cfg.MinFreeSpaceGb > 0 || (resolved.MaxChannelSizeGb ?? 0) > 0);
            if (hasQuota)
            {
                monitorTask = MonitorQuotaAsync(cfg, ch.Id, resolved, attemptCts, reason =>
                {
                    quotaExceeded = true;
                    AppendLog($"[quota] {reason} — 동기화를 자동 중단합니다.", echoStdout, logWriter);
                });
            }

            (exitCode, cancelled) = await RunSingleProcessAsync(cfg.YtDlpBin, args, echoStdout, logWriter, attemptCts.Token);
            if (monitorTask is not null)
            {
                attemptCts.Cancel();
                try { await monitorTask; } catch { }
            }

            if (quotaExceeded)
            {
                exitCode = 28; // ENOSPC-style quota exit code
                cancelled = false;
                break;
            }
            if (exitCode == 0 || exitCode == 127 || cancelled)
            {
                break;
            }
        }

        sw.Stop();
        var afterCount = CountArchiveLines(archiveFile);
        var newVideos = Math.Max(0, afterCount - beforeCount);

        AppendLog($"=== Sync finished: {ch.Id} (exit={exitCode}, +{newVideos} new, {sw.Elapsed.TotalSeconds:F1}s) ===", echoStdout, logWriter);

        if (!dryRun)
        {
            SaveLastSyncMeta(chDir, DateTimeOffset.UtcNow, exitCode);
        }

        lock (_stateLock)
        {
            _running = false;
            _currentChannel = null;
            _finishedAt = DateTimeOffset.UtcNow;
            _lastExitCode = exitCode;
            _activeJobCts = null;
        }

        var result = new SyncResult
        {
            ChannelId = ch.Id,
            ChannelName = ch.Name,
            ExitCode = exitCode,
            NewVideos = newVideos,
            TotalVideos = afterCount,
            Duration = sw.Elapsed,
            DryRun = dryRun,
            Cancelled = cancelled
        };

        if (!dryRun && ChannelSynced is not null)
        {
            try { await ChannelSynced.Invoke(ch.Id); } catch { }
        }

        await _discord.NotifyResultAsync(cfg.Discord, result, CancellationToken.None);
        return result;
    }

    private async Task<(int ExitCode, bool Cancelled)> RunSingleProcessAsync(
        string bin,
        List<string> args,
        bool echoStdout,
        StreamWriter logWriter,
        CancellationToken ct)
    {
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = bin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args)
        {
            proc.StartInfo.ArgumentList.Add(a);
        }

        try
        {
            if (!proc.Start())
            {
                AppendLog($"ERROR: Failed to start '{bin}'.", echoStdout, logWriter);
                return (127, false);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR: Failed to execute '{bin}': {ex.Message}", echoStdout, logWriter);
            return (127, false);
        }

        lock (_stateLock) _activeProcess = proc;

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
        });

        var stdoutTask = PumpStreamAsync(proc.StandardOutput, echoStdout, logWriter);
        var stderrTask = PumpStreamAsync(proc.StandardError, echoStdout, logWriter);

        try
        {
            await proc.WaitForExitAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask);
            return (proc.ExitCode, false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask); } catch { }
            return (130, true);
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeProcess, proc)) _activeProcess = null;
            }
        }
    }

    private async Task PumpStreamAsync(StreamReader reader, bool echoStdout, StreamWriter logWriter)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            if (line.Length > 0)
            {
                AppendLog(line, echoStdout, logWriter);
            }
        }
    }

    private void AppendLog(string message, bool echoStdout, StreamWriter? logWriter)
    {
        var now = DateTimeOffset.Now;
        var formatted = $"[{now:yyyy-MM-dd HH:mm:ss}] {message}";

        LogEntry entry;
        List<Channel<LogEntry>> subs;
        lock (_stateLock)
        {
            entry = new LogEntry { Seq = _nextSeq++, Timestamp = now, Text = formatted };
            _ring.AddLast(entry);
            while (_ring.Count > LogRingCap) _ring.RemoveFirst();
            subs = [.. _logSubscribers];
        }

        foreach (var s in subs) s.Writer.TryWrite(entry);

        if (logWriter is not null)
        {
            lock (logWriter)
            {
                logWriter.WriteLine(formatted);
            }
        }

        if (echoStdout)
        {
            Console.WriteLine(formatted);
        }
    }

    public static ChannelStats GetChannelStats(AppConfig cfg, string channelId)
    {
        var chDir = Path.Combine(cfg.ArchiveDir, channelId);
        var archiveFile = Path.Combine(chDir, "archive.txt");
        var metaFile = Path.Combine(chDir, ".last_sync");

        var stats = new ChannelStats
        {
            VideoCount = CountArchiveLines(archiveFile),
            DiskBytes = ComputeDirSize(chDir)
        };
        stats.DiskSizeHuman = ConfigStore.FormatBytes(stats.DiskBytes);

        if (File.Exists(metaFile))
        {
            try
            {
                var parts = File.ReadAllText(metaFile).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 &&
                    long.TryParse(parts[0], out var unixSec) &&
                    int.TryParse(parts[1], out var rc))
                {
                    stats.HasSynced = true;
                    stats.LastSyncTime = DateTimeOffset.FromUnixTimeSeconds(unixSec);
                    stats.LastExitCode = rc;
                }
            }
            catch { }
        }
        return stats;
    }

    public static string ReadChannelLogTail(AppConfig cfg, string channelId, int maxBytes = 65536)
    {
        var path = Path.Combine(cfg.LogDir, $"{channelId}.log");
        if (!File.Exists(path)) return string.Empty;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > maxBytes)
        {
            fs.Seek(-maxBytes, SeekOrigin.End);
        }
        using var sr = new StreamReader(fs, Encoding.UTF8);
        return sr.ReadToEnd();
    }

    public static bool CheckStorageQuota(
        AppConfig cfg,
        string channelId,
        ArchiveOptions resolved,
        out string reason)
    {
        const double BytesPerGb = 1024d * 1024d * 1024d;
        reason = string.Empty;

        if (cfg.MaxArchiveSizeGb > 0)
        {
            var used = ComputeDirSize(cfg.ArchiveDir);
            var maxBytes = (long)(cfg.MaxArchiveSizeGb * BytesPerGb);
            if (used >= maxBytes)
            {
                reason = $"전체 아카이브 용량 제한 도달 ({ConfigStore.FormatBytes(used)} / {cfg.MaxArchiveSizeGb:0.##} GB)";
                return false;
            }
        }

        var chLimitGb = resolved.MaxChannelSizeGb ?? 0;
        if (chLimitGb > 0)
        {
            var chUsed = ComputeDirSize(Path.Combine(cfg.ArchiveDir, channelId));
            var chMaxBytes = (long)(chLimitGb * BytesPerGb);
            if (chUsed >= chMaxBytes)
            {
                reason = $"채널 '{channelId}' 용량 제한 도달 ({ConfigStore.FormatBytes(chUsed)} / {chLimitGb:0.##} GB)";
                return false;
            }
        }

        if (cfg.MinFreeSpaceGb > 0)
        {
            var free = DoctorService.GetDiskFreeBytes(cfg.ArchiveDir);
            var minFreeBytes = (long)(cfg.MinFreeSpaceGb * BytesPerGb);
            if (free >= 0 && free <= minFreeBytes)
            {
                reason = $"디스크 여유 공간 부족 (여유 {ConfigStore.FormatBytes(free)} <= 최소 {cfg.MinFreeSpaceGb:0.##} GB)";
                return false;
            }
        }

        return true;
    }

    private static async Task MonitorQuotaAsync(
        AppConfig cfg,
        string channelId,
        ArchiveOptions resolved,
        CancellationTokenSource attemptCts,
        Action<string> onExceeded)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(attemptCts.Token))
            {
                if (!CheckStorageQuota(cfg, channelId, resolved, out var reason))
                {
                    onExceeded(reason);
                    attemptCts.Cancel();
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public static long CountArchiveLines(string archiveFile)
    {
        if (!File.Exists(archiveFile)) return 0;
        long count = 0;
        foreach (var line in File.ReadLines(archiveFile))
        {
            if (!string.IsNullOrWhiteSpace(line)) count++;
        }
        return count;
    }

    public static long ComputeDirSize(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    private static void SaveLastSyncMeta(string chDir, DateTimeOffset ts, int exitCode)
    {
        try
        {
            File.WriteAllText(Path.Combine(chDir, ".last_sync"), $"{ts.ToUnixTimeSeconds()} {exitCode}\n");
        }
        catch { }
    }

    private sealed class Unsubscriber(Lock stateLock, List<Channel<LogEntry>> list, Channel<LogEntry> ch) : IDisposable
    {
        public void Dispose()
        {
            lock (stateLock) list.Remove(ch);
            ch.Writer.TryComplete();
        }
    }
}
