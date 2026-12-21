using System.Diagnostics;
using System.Runtime.InteropServices;
using YtArchiver.Models;

namespace YtArchiver.Services;

public sealed record DoctorReport(
    string OsDescription,
    string ConfigPath,
    bool ConfigExists,
    string ArchiveDir,
    string? YtDlpVersion,
    string? FfmpegVersion,
    string? JsRuntime,
    long DiskFreeBytes,
    string DiskFreeHuman,
    int ChannelCount,
    string InstallHint);

public static class DoctorService
{
    public static DoctorReport Inspect(AppConfig cfg)
    {
        var ytVer = CaptureFirstLine(cfg.YtDlpBin, "--version");
        var ffVer = CaptureFirstLine(cfg.FfmpegBin, "-version");
        var deno = CaptureFirstLine("deno", "--version");
        var node = deno is null ? CaptureFirstLine("node", "--version") : null;
        var jsRuntime = deno is not null ? $"deno {deno}" : (node is not null ? $"node {node}" : null);

        var free = GetDiskFreeBytes(cfg.ArchiveDir);

        string hint;
        if (OperatingSystem.IsWindows())
            hint = "winget install yt-dlp.yt-dlp Gyan.FFmpeg";
        else if (OperatingSystem.IsMacOS())
            hint = "brew install yt-dlp ffmpeg";
        else
            hint = "sudo pacman -S yt-dlp ffmpeg  (또는 apt install yt-dlp ffmpeg)";

        return new DoctorReport(
            OsDescription: $"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})",
            ConfigPath: cfg.ConfigPath,
            ConfigExists: File.Exists(cfg.ConfigPath),
            ArchiveDir: cfg.ArchiveDir,
            YtDlpVersion: ytVer,
            FfmpegVersion: ffVer,
            JsRuntime: jsRuntime,
            DiskFreeBytes: free,
            DiskFreeHuman: ConfigStore.FormatBytes(free),
            ChannelCount: cfg.Channels.Count,
            InstallHint: hint);
    }

    public static long GetDiskFreeBytes(string path)
    {
        try
        {
            var expanded = ConfigStore.ExpandPath(path);
            if (string.IsNullOrEmpty(expanded))
            {
                expanded = Directory.GetCurrentDirectory();
            }

            // Walk up to the nearest existing ancestor directory (handles not-yet-created folders)
            var probe = expanded;
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
            {
                var parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || parent == probe) break;
                probe = parent;
            }
            if (string.IsNullOrEmpty(probe) || !Directory.Exists(probe))
            {
                probe = Directory.GetCurrentDirectory();
            }

            if (OperatingSystem.IsWindows())
            {
                var root = Path.GetPathRoot(probe);
                if (string.IsNullOrEmpty(root)) return -1;
                return new DriveInfo(root).AvailableFreeSpace;
            }

            // On Linux/macOS, DriveInfo(existingDir) calls statvfs on that exact mount point
            return new DriveInfo(probe).AvailableFreeSpace;
        }
        catch
        {
            return -1;
        }
    }

    public static string? CaptureFirstLine(string bin, string arg)
    {
        try
        {
            using var p = new Process();
            p.StartInfo = new ProcessStartInfo
            {
                FileName = bin,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            p.StartInfo.ArgumentList.Add(arg);
            if (!p.Start()) return null;

            var line = p.StandardOutput.ReadLine() ?? p.StandardError.ReadLine();
            p.WaitForExit(3000);
            if (!p.HasExited)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            return p.ExitCode == 0 && !string.IsNullOrWhiteSpace(line) ? line.Trim() : null;
        }
        catch
        {
            return null;
        }
    }
}
