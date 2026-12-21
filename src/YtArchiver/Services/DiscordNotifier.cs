using System.Text;
using System.Text.Json;
using YtArchiver.Models;

namespace YtArchiver.Services;

public sealed class DiscordNotifier
{
    private readonly HttpClient _http;

    public DiscordNotifier(HttpClient? http = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    }

    public static object BuildSyncEmbedPayload(DiscordConfig cfg, SyncResult result, bool isStart = false)
    {
        string title;
        string desc;
        int color;

        if (isStart)
        {
            title = $"아카이브 시작: {result.ChannelName}";
            desc = $"채널 `{result.ChannelId}` 동기화를 시작했습니다.{(result.DryRun ? " (시뮬레이션)" : "")}";
            color = 0x58A6FF; // Blue
        }
        else if (result.Cancelled)
        {
            title = $"아카이브 중지됨: {result.ChannelName}";
            desc = $"채널 `{result.ChannelId}` 동기화가 사용자에 의해 중지되었습니다.";
            color = 0xD29922; // Yellow
        }
        else if (result.ExitCode == 0)
        {
            title = $"아카이브 완료: {result.ChannelName}";
            desc = $"채널 `{result.ChannelId}` 동기화가 완료되었습니다.{(result.DryRun ? " (시뮬레이션)" : "")}";
            color = 0x3FB950; // Green
        }
        else
        {
            title = $"아카이브 오류: {result.ChannelName}";
            desc = $"채널 `{result.ChannelId}` 동기화 중 오류가 발생했습니다 (exit code `{result.ExitCode}`).";
            color = 0xF85149; // Red
        }

        var fields = isStart
            ? Array.Empty<object>()
            : new object[]
            {
                new { name = "신규 영상", value = $"+{result.NewVideos}", inline = true },
                new { name = "누적 영상", value = $"{result.TotalVideos}", inline = true },
                new { name = "소요 시간", value = FormatDuration(result.Duration), inline = true }
            };

        return new
        {
            username = string.IsNullOrWhiteSpace(cfg.BotName) ? "yt-archiver" : cfg.BotName,
            embeds = new[]
            {
                new
                {
                    title,
                    description = desc,
                    color,
                    fields,
                    timestamp = DateTimeOffset.UtcNow.ToString("O"),
                    footer = new { text = $"yt-archiver ({Environment.MachineName})" }
                }
            }
        };
    }

    public async Task NotifyStartAsync(DiscordConfig cfg, ChannelConfig ch, bool dryRun, CancellationToken ct = default)
    {
        if (!cfg.Enabled || !cfg.NotifyOnStart || string.IsNullOrWhiteSpace(cfg.WebhookUrl)) return;
        var payload = BuildSyncEmbedPayload(cfg, new SyncResult
        {
            ChannelId = ch.Id,
            ChannelName = ch.Name,
            DryRun = dryRun
        }, isStart: true);
        await SendRawAsync(cfg.WebhookUrl, payload, ct);
    }

    public async Task NotifyResultAsync(DiscordConfig cfg, SyncResult result, CancellationToken ct = default)
    {
        if (!cfg.Enabled || string.IsNullOrWhiteSpace(cfg.WebhookUrl)) return;
        var shouldSend = result.ExitCode == 0 ? cfg.NotifyOnComplete : cfg.NotifyOnError;
        if (!shouldSend) return;

        var payload = BuildSyncEmbedPayload(cfg, result, isStart: false);
        await SendRawAsync(cfg.WebhookUrl, payload, ct);
    }

    public async Task<(bool Ok, string Message)> SendTestAsync(DiscordConfig cfg, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cfg.WebhookUrl))
        {
            return (false, "Discord Webhook URL이 비어 있습니다.");
        }
        if (!ConfigStore.IsValidUrl(cfg.WebhookUrl))
        {
            return (false, "올바른 Webhook URL 형식이 아닙니다.");
        }

        var payload = new
        {
            username = string.IsNullOrWhiteSpace(cfg.BotName) ? "yt-archiver" : cfg.BotName,
            embeds = new[]
            {
                new
                {
                    title = "yt-archiver 웹훅 연결 테스트",
                    description = $"Discord 알림이 정상적으로 연결되었습니다! ({Environment.OSVersion})",
                    color = 0x58A6FF,
                    timestamp = DateTimeOffset.UtcNow.ToString("O")
                }
            }
        };

        return await SendRawAsync(cfg.WebhookUrl, payload, ct);
    }

    private async Task<(bool Ok, string Message)> SendRawAsync(string webhookUrl, object payload, CancellationToken ct)
    {
        try
        {
            var json = JsonSerializer.Serialize(payload, ConfigStore.JsonOptions);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(webhookUrl, content, ct);
            if (resp.IsSuccessStatusCode)
            {
                return (true, "Discord 알림을 전송했습니다.");
            }
            var body = await resp.Content.ReadAsStringAsync(ct);
            return (false, $"HTTP {(int)resp.StatusCode}: {body}");
        }
        catch (Exception ex)
        {
            return (false, $"전송 실패: {ex.Message}");
        }
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours}h {ts.Minutes}m {ts.Seconds}s";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes}m {ts.Seconds}s";
        return $"{ts.TotalSeconds:F1}s";
    }
}
