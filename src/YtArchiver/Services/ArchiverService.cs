using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using YtArchiver.Models;

namespace YtArchiver.Services;

public sealed class ArchiverService
{
    private const int LogRingCap = 1000;

    private sealed class ActiveJobState
    {
        public string ChannelId { get; init; } = string.Empty;
        public int Attempt { get; set; }
        public int MaxAttempts { get; set; }
        public bool DryRun { get; init; }
        public DateTimeOffset StartedAt { get; init; }
        public Process? Process { get; set; }
        public CancellationTokenSource Cts { get; init; } = null!;
    }

    private readonly ConfigStore _configStore;
    private readonly DiscordNotifier _discord;
    private readonly Lock _stateLock = new();
    private readonly LinkedList<LogEntry> _ring = new();
    private readonly List<Channel<LogEntry>> _logSubscribers = [];
    private readonly Dictionary<string, ActiveJobState> _activeJobs = new(StringComparer.Ordinal);
    private readonly Queue<SyncRequest> _pendingQueue = new();
    private readonly HashSet<string> _pendingChannelIds = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _queueSignal = new(0);

    private long _nextSeq = 1;
    private DateTimeOffset? _lastStartedAt;
    private DateTimeOffset? _lastFinishedAt;
    private int _lastExitCode;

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
            var actives = _activeJobs.Values
                .OrderBy(a => a.StartedAt)
                .Select(a => new ActiveJobInfo
                {
                    ChannelId = a.ChannelId,
                    Attempt = a.Attempt,
                    MaxAttempts = a.MaxAttempts,
                    DryRun = a.DryRun,
                    StartedAt = a.StartedAt
                })
                .ToList();

            var first = actives.FirstOrDefault();
            return new RuntimeStatus
            {
                Running = actives.Count > 0,
                ActiveCount = actives.Count,
                ActiveJobs = actives,
                CurrentChannel = actives.Count <= 1
                    ? first?.ChannelId
                    : string.Join(", ", actives.Select(a => a.ChannelId)),
                CurrentAttempt = first?.Attempt ?? 0,
                MaxAttempts = first?.MaxAttempts ?? 0,
                QueuedJobs = _pendingQueue.Count,
                StartedAt = first?.StartedAt ?? _lastStartedAt,
                FinishedAt = _lastFinishedAt,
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
        var cfg = _configStore.Snapshot();
        var targets = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ChannelId))
        {
            targets.AddRange(cfg.Channels.Where(c => c.Enabled).Select(c => c.Id));
            if (targets.Count == 0)
            {
                AppendLog("[queue] 활성화된 채널이 없습니다.", false, null);
                return;
            }
        }
        else
        {
            targets.Add(req.ChannelId);
        }

        var added = 0;
        lock (_stateLock)
        {
            foreach (var chId in targets)
            {
                if (_activeJobs.ContainsKey(chId) || _pendingChannelIds.Contains(chId))
                {
                    continue;
                }
                _pendingQueue.Enqueue(new SyncRequest
                {
                    ChannelId = chId,
                    DryRun = req.DryRun,
                    CliOverrides = req.CliOverrides,
                    Trigger = req.Trigger
                });
                _pendingChannelIds.Add(chId);
                added++;
            }
        }

        if (added > 0)
        {
            _queueSignal.Release();
            AppendLog($"[queue] {added}개 채널 작업 등록 ({string.Join(", ", targets)}{(req.DryRun ? ", dry-run" : "")})", false, null);
        }
        else
        {
            AppendLog("[queue] 이미 실행 중이거나 대기 중인 채널입니다.", false, null);
        }
    }

    public void RequestStop(string? channelId = null)
    {
        List<ActiveJobState> toStop;
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(channelId))
            {
                toStop = _activeJobs.TryGetValue(channelId, out var one) ? [one] : [];
            }
            else
            {
                toStop = [.. _activeJobs.Values];
                _pendingQueue.Clear();
                _pendingChannelIds.Clear();
            }
        }

        foreach (var job in toStop)
        {
            try { job.Cts.Cancel(); } catch { }
            try
            {
                if (job.Process is not null && !job.Process.HasExited)
                {
                    job.Process.Kill(entireProcessTree: true);
                }
            }
            catch { }
        }

        AppendLog(string.IsNullOrWhiteSpace(channelId)
            ? "[control] 모든 작업에 중지 신호를 전송했습니다."
            : $"[control] '{channelId}' 작업에 중지 신호를 전송했습니다.", false, null);
    }

    public async Task RunQueueLoopAsync(CancellationToken hostCt)
    {
        var runningTasks = new List<Task>();

        while (!hostCt.IsCancellationRequested)
        {
            var launched = false;
            var maxConc = Math.Clamp(_configStore.Snapshot().MaxConcurrentJobs, 1, 8);

            while (true)
            {
                SyncRequest? nextReq = null;
                lock (_stateLock)
                {
                    if (_activeJobs.Count >= maxConc || _pendingQueue.Count == 0)
                    {
                        break;
                    }

                    // Find next queued request whose channel isn't currently active
                    var count = _pendingQueue.Count;
                    for (var i = 0; i < count; i++)
                    {
                        var candidate = _pendingQueue.Dequeue();
                        var cid = candidate.ChannelId!;
                        if (!_activeJobs.ContainsKey(cid))
                        {
                            _pendingChannelIds.Remove(cid);
                            nextReq = candidate;
                            break;
                        }
                        _pendingQueue.Enqueue(candidate);
                    }
                }

                if (nextReq is null) break;
                launched = true;

                var reqCopy = nextReq;
                var task = Task.Run(async () =>
                {
                    try
                    {
                        var cfg = _configStore.Snapshot();
                        var ch = cfg.Channels.FirstOrDefault(c => c.Id.Equals(reqCopy.ChannelId, StringComparison.Ordinal));
                        if (ch is not null)
                        {
                            await SyncChannelAsync(cfg, ch, reqCopy.CliOverrides, reqCopy.DryRun, echoStdout: false, hostCt);
                        }
                        else
                        {
                            AppendLog($"[warn] 채널 '{reqCopy.ChannelId}'을(를) 찾을 수 없습니다.", false, null);
                        }
                    }
                    catch (OperationCanceledException) when (hostCt.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"[{reqCopy.ChannelId}] 예외: {ex.Message}", false, null);
                    }
                    finally
                    {
                        _queueSignal.Release();
                    }
                }, hostCt);

                runningTasks.Add(task);
            }

            runningTasks.RemoveAll(t => t.IsCompleted);

            if (!launched)
            {
                try
                {
                    await _queueSignal.WaitAsync(hostCt);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        if (runningTasks.Count > 0)
        {
            try { await Task.WhenAll(runningTasks); } catch { }
        }
    }

    public async Task<int> SyncAllAsync(
        ArchiveOptions? cliOverride,
        bool dryRun,
        bool echoStdout,
        CancellationToken ct = default,
        int? maxConcurrencyOverride = null)
    {
        var cfg = _configStore.Snapshot();
        var enabled = cfg.Channels.Where(c => c.Enabled).ToList();
        if (enabled.Count == 0)
        {
            AppendLog("활성화된 채널이 없습니다.", echoStdout, null);
            return 0;
        }

        var maxConc = Math.Clamp(maxConcurrencyOverride ?? cfg.MaxConcurrentJobs, 1, 8);
        if (maxConc > 1 && enabled.Count > 1)
        {
            AppendLog($"=== 병렬 동기화 시작: {enabled.Count}개 채널 (동시 실행 최대 {maxConc}개) ===", echoStdout, null);
        }

        using var sem = new SemaphoreSlim(maxConc, maxConc);
        var overall = 0;
        var overallLock = new Lock();

        var tasks = enabled.Select(async ch =>
        {
            await sem.WaitAsync(ct);
            try
            {
                if (ct.IsCancellationRequested) return;
                var res = await SyncChannelAsync(cfg, ch, cliOverride, dryRun, echoStdout, ct);
                if (res.ExitCode != 0)
                {
                    lock (overallLock) overall = res.ExitCode;
                }
            }
            finally
            {
                sem.Release();
            }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            return 130;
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
        var chDir = Path.Combine(cfg.ArchiveDir, ch.GetFolderName());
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
        var jobState = new ActiveJobState
        {
            ChannelId = ch.Id,
            Attempt = 1,
            MaxAttempts = maxAttempts,
            DryRun = dryRun,
            StartedAt = DateTimeOffset.UtcNow,
            Cts = jobCts
        };

        lock (_stateLock)
        {
            _activeJobs[ch.Id] = jobState;
            _lastStartedAt = jobState.StartedAt;
        }

        using var logWriter = new StreamWriter(logFile, append: true, new UTF8Encoding(false)) { AutoFlush = true };

        void LogCh(string msg) => AppendLog($"[{ch.Id}] {msg}", echoStdout, logWriter);

        try
        {
            LogCh($"=== Sync started ({ch.Url}){(dryRun ? " [DRY-RUN]" : "")} ===");

            if (!dryRun && !CheckStorageQuota(cfg, ch, resolved, out var quotaReason))
            {
                LogCh($"[quota] {quotaReason} — 동기화를 건너뜁니다.");
                sw.Stop();
                SaveLastSyncMeta(chDir, DateTimeOffset.UtcNow, 28);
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
                lock (_stateLock)
                {
                    _lastExitCode = 28;
                    _lastFinishedAt = DateTimeOffset.UtcNow;
                }
                await _discord.NotifyResultAsync(cfg.Discord, quotaRes, CancellationToken.None);
                return quotaRes;
            }

            LogCh($"CMD: {YtDlpCommandBuilder.FormatPreview(cfg.YtDlpBin, args)}");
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

                lock (_stateLock) jobState.Attempt = attempt;

                if (attempt > 1)
                {
                    LogCh($"Retry attempt {attempt}/{maxAttempts} after {retryDelay}s delay...");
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
                    monitorTask = MonitorQuotaAsync(cfg, ch, resolved, attemptCts, reason =>
                    {
                        quotaExceeded = true;
                        LogCh($"[quota] {reason} — 동기화를 자동 중단합니다.");
                    });
                }

                (exitCode, cancelled) = await RunSingleProcessAsync(jobState, cfg.YtDlpBin, args, echoStdout, logWriter, attemptCts.Token);
                if (monitorTask is not null)
                {
                    attemptCts.Cancel();
                    try { await monitorTask; } catch { }
                }

                if (quotaExceeded)
                {
                    exitCode = 28;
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

            LogCh($"=== Sync finished (exit={exitCode}, +{newVideos} new, {sw.Elapsed.TotalSeconds:F1}s) ===");

            if (!dryRun)
            {
                SaveLastSyncMeta(chDir, DateTimeOffset.UtcNow, exitCode);
            }

            lock (_stateLock)
            {
                _lastFinishedAt = DateTimeOffset.UtcNow;
                _lastExitCode = exitCode;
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
        finally
        {
            lock (_stateLock)
            {
                _activeJobs.Remove(ch.Id);
            }
        }
    }

    private async Task<(int ExitCode, bool Cancelled)> RunSingleProcessAsync(
        ActiveJobState jobState,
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
                AppendLog($"[{jobState.ChannelId}] ERROR: Failed to start '{bin}'.", echoStdout, logWriter);
                return (127, false);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"[{jobState.ChannelId}] ERROR: Failed to execute '{bin}': {ex.Message}", echoStdout, logWriter);
            return (127, false);
        }

        lock (_stateLock) jobState.Process = proc;

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
        });

        var stdoutTask = PumpStreamAsync(jobState.ChannelId, proc.StandardOutput, echoStdout, logWriter);
        var stderrTask = PumpStreamAsync(jobState.ChannelId, proc.StandardError, echoStdout, logWriter);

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
                if (ReferenceEquals(jobState.Process, proc)) jobState.Process = null;
            }
        }
    }

    private async Task PumpStreamAsync(string channelId, StreamReader reader, bool echoStdout, StreamWriter logWriter)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            if (line.Length > 0)
            {
                AppendLog($"[{channelId}] {line}", echoStdout, logWriter);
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

    public static ChannelStats GetChannelStats(AppConfig cfg, ChannelConfig ch)
    {
        var chDir = Path.Combine(cfg.ArchiveDir, ch.GetFolderName());
        return GetChannelStatsByDir(chDir);
    }

    public static ChannelStats GetChannelStats(AppConfig cfg, string channelId)
    {
        var found = cfg.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.Ordinal));
        var chDir = Path.Combine(cfg.ArchiveDir, found?.GetFolderName() ?? channelId);
        return GetChannelStatsByDir(chDir);
    }

    private static ChannelStats GetChannelStatsByDir(string chDir)
    {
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
        ChannelConfig ch,
        ArchiveOptions resolved,
        out string reason)
        => CheckStorageQuota(cfg, ch.Id, ch.GetFolderName(), resolved, out reason);

    public static bool CheckStorageQuota(
        AppConfig cfg,
        string channelId,
        ArchiveOptions resolved,
        out string reason)
    {
        var found = cfg.Channels.FirstOrDefault(c => c.Id.Equals(channelId, StringComparison.Ordinal));
        return CheckStorageQuota(cfg, channelId, found?.GetFolderName() ?? channelId, resolved, out reason);
    }

    private static bool CheckStorageQuota(
        AppConfig cfg,
        string channelId,
        string folderName,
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
            var chUsed = ComputeDirSize(Path.Combine(cfg.ArchiveDir, folderName));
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
        ChannelConfig ch,
        ArchiveOptions resolved,
        CancellationTokenSource attemptCts,
        Action<string> onExceeded)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(attemptCts.Token))
            {
                if (!CheckStorageQuota(cfg, ch, resolved, out var reason))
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
