using System.Diagnostics;
using System.Text;
using YtArchiver.Models;

namespace YtArchiver.Services;

public sealed class ArchiverBackgroundWorker : BackgroundService
{
    private readonly ArchiverService _archiver;
    private readonly ConfigStore _configStore;
    private readonly CatalogService _catalog;

    public ArchiverBackgroundWorker(
        ArchiverService archiver,
        ConfigStore configStore,
        CatalogService catalog)
    {
        _archiver = archiver;
        _configStore = configStore;
        _catalog = catalog;

        _archiver.ChannelSynced += async channelId =>
        {
            await _catalog.ReindexChannelAsync(channelId);
        };
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial catalog scan if empty
        if (_catalog.Count == 0)
        {
            _ = Task.Run(() => _catalog.RebuildAllAsync(stoppingToken), stoppingToken);
        }

        var queueTask = _archiver.RunQueueLoopAsync(stoppingToken);
        var schedTask = RunSchedulerLoopAsync(stoppingToken);
        await Task.WhenAll(queueTask, schedTask);
    }

    private async Task RunSchedulerLoopAsync(CancellationToken ct)
    {
        var lastRun = DateTimeOffset.UtcNow;
        var initialCfg = _configStore.Snapshot();
        if (initialCfg.Scheduler.Enabled && initialCfg.Scheduler.RunOnStartup)
        {
            _archiver.Enqueue(new SyncRequest { Trigger = "scheduler-startup" });
            lastRun = DateTimeOffset.UtcNow;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (await timer.WaitForNextTickAsync(ct))
        {
            var cfg = _configStore.Snapshot();
            if (!cfg.Scheduler.Enabled) continue;

            var intervalMin = Math.Max(5, cfg.Scheduler.IntervalMinutes);
            if (DateTimeOffset.UtcNow - lastRun >= TimeSpan.FromMinutes(intervalMin))
            {
                if (!_archiver.GetStatus().Running)
                {
                    _archiver.Enqueue(new SyncRequest { Trigger = "scheduler" });
                    lastRun = DateTimeOffset.UtcNow;
                }
            }
        }
    }
}

public static class OsScheduleGenerator
{
    public static (string Service, string Timer) GenerateSystemd(AppConfig cfg, string? interval)
    {
        var (exe, cfgPath) = ResolveExeAndConfig(cfg);
        var cal = NormalizeCalendar(interval);

        var service = $"""
            [Unit]
            Description=yt-archiver YouTube Channel Archiver
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=oneshot
            Nice=10
            IOSchedulingClass=idle
            ExecStart="{exe}" --config "{cfgPath}" sync-all
            """;

        var timer = $"""
            [Unit]
            Description=Periodic yt-archiver sync timer

            [Timer]
            OnCalendar={cal}
            RandomizedDelaySec=10m
            Persistent=true

            [Install]
            WantedBy=timers.target
            """;

        return (service + "\n", timer + "\n");
    }

    public static string GenerateSystemdWebService(AppConfig cfg, string host = "127.0.0.1", int port = 8080)
    {
        var (exe, cfgPath) = ResolveExeAndConfig(cfg);
        return $"""
            [Unit]
            Description=yt-archiver Web Dashboard & Built-in Scheduler
            After=network-online.target

            [Service]
            Type=simple
            Restart=on-failure
            RestartSec=5
            ExecStart="{exe}" --config "{cfgPath}" serve --host {host} --port {port}

            [Install]
            WantedBy=default.target
            """ + "\n";
    }

    public static string GenerateCron(AppConfig cfg, string? expr)
    {
        var (exe, cfgPath) = ResolveExeAndConfig(cfg);
        var cronExpr = string.IsNullOrWhiteSpace(expr) ? "0 3 * * *" : expr.Trim();
        var logFile = Path.Combine(cfg.LogDir, "cron.log");
        return $"{cronExpr} flock -n /tmp/yt-archiver.lock \"{exe}\" --config \"{cfgPath}\" sync-all >> \"{logFile}\" 2>&1 # yt-archiver-managed";
    }

    public static string GenerateWindowsTask(AppConfig cfg, string? interval)
    {
        var (exe, cfgPath) = ResolveExeAndConfig(cfg);
        var (sc, mo) = (interval ?? "daily").ToLowerInvariant() switch
        {
            "hourly" => ("HOURLY", "1"),
            "6h" => ("HOURLY", "6"),
            "12h" => ("HOURLY", "12"),
            "weekly" => ("WEEKLY", "1"),
            _ => ("DAILY", "1")
        };

        return $"""
            # Run in PowerShell (Windows Task Scheduler)
            $action = New-ScheduledTaskAction -Execute "{exe}" -Argument '--config "{cfgPath}" sync-all'
            $trigger = New-ScheduledTaskTrigger -Daily -At 3am
            Register-ScheduledTask -TaskName "YtArchiverSync" -Action $action -Trigger $trigger -Description "Periodic yt-archiver channel sync" -Force

            # Or via schtasks.exe (cmd):
            schtasks /Create /F /TN "YtArchiverSync" /SC {sc} /MO {mo} /ST 03:00 /TR "\"{exe}\" --config \"{cfgPath}\" sync-all"
            """;
    }

    public static (bool Ok, string Message) InstallSystemd(AppConfig cfg, string? interval)
    {
        if (!OperatingSystem.IsLinux())
        {
            return (false, "systemd user timer는 Linux에서만 설치할 수 있습니다.");
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var unitDir = Path.Combine(home, ".config", "systemd", "user");
        Directory.CreateDirectory(unitDir);

        var (svc, tmr) = GenerateSystemd(cfg, interval);
        var svcPath = Path.Combine(unitDir, "yt-archiver.service");
        var tmrPath = Path.Combine(unitDir, "yt-archiver.timer");

        File.WriteAllText(svcPath, svc, new UTF8Encoding(false));
        File.WriteAllText(tmrPath, tmr, new UTF8Encoding(false));

        var r1 = RunSimple("systemctl", "--user", "daemon-reload");
        var r2 = r1 == 0 ? RunSimple("systemctl", "--user", "enable", "--now", "yt-archiver.timer") : r1;

        if (r1 == 0 && r2 == 0)
        {
            return (true, $"systemd user timer 설치 및 활성화 완료:\n  {svcPath}\n  {tmrPath}\n확인: systemctl --user list-timers yt-archiver.timer");
        }
        return (true, $"유닛 파일 생성 완료:\n  {svcPath}\n  {tmrPath}\n수동 활성화:\n  systemctl --user daemon-reload && systemctl --user enable --now yt-archiver.timer");
    }

    public static (bool Ok, string Message) InstallCron(AppConfig cfg, string? expr)
    {
        if (OperatingSystem.IsWindows())
        {
            return (false, "Windows에서는 Task Scheduler 탭을 이용해 주세요.");
        }

        var line = GenerateCron(cfg, expr);
        string existing;
        try
        {
            using var p = new Process();
            p.StartInfo = new ProcessStartInfo("crontab", "-l")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            p.Start();
            existing = p.StandardOutput.ReadToEnd();
            p.WaitForExit(3000);
        }
        catch
        {
            return (false, $"crontab 명령을 찾을 수 없습니다.\n수동 등록:\n  {line}");
        }

        var sb = new StringBuilder();
        foreach (var l in existing.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(l) || l.Contains("# yt-archiver-managed", StringComparison.Ordinal)) continue;
            sb.AppendLine(l.TrimEnd('\r'));
        }
        sb.AppendLine(line);

        try
        {
            using var wp = new Process();
            wp.StartInfo = new ProcessStartInfo("crontab", "-")
            {
                RedirectStandardInput = true,
                UseShellExecute = false
            };
            wp.Start();
            wp.StandardInput.Write(sb.ToString());
            wp.StandardInput.Close();
            wp.WaitForExit(3000);
            return wp.ExitCode == 0
                ? (true, $"crontab 등록 완료:\n  {line}")
                : (false, $"crontab 등록 실패. 수동 등록:\n  {line}");
        }
        catch (Exception ex)
        {
            return (false, $"crontab 오류: {ex.Message}");
        }
    }

    private static (string Exe, string CfgPath) ResolveExeAndConfig(AppConfig cfg)
    {
        var exe = Environment.ProcessPath ?? "yt-archiver";
        var cfgPath = Path.GetFullPath(cfg.ConfigPath);
        return (exe, cfgPath);
    }

    private static string NormalizeCalendar(string? interval) => (interval ?? "daily").ToLowerInvariant() switch
    {
        "" or "daily" => "*-*-* 03:00:00",
        "hourly" => "hourly",
        "6h" => "*-*-* 00/6:00:00",
        "12h" => "*-*-* 00/12:00:00",
        "weekly" => "Sun *-*-* 03:00:00",
        _ => interval!
    };

    private static int RunSimple(string bin, params string[] args)
    {
        try
        {
            using var p = new Process();
            p.StartInfo = new ProcessStartInfo
            {
                FileName = bin,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (var a in args) p.StartInfo.ArgumentList.Add(a);
            p.Start();
            p.WaitForExit(5000);
            return p.HasExited ? p.ExitCode : 1;
        }
        catch
        {
            return 127;
        }
    }
}
