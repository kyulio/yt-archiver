using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using YtArchiver.Models;
using YtArchiver.Services;

var tmpRoot = Path.Combine(Path.GetTempPath(), $"yt-archiver-dotnet-test-{Guid.NewGuid():N}");
Directory.CreateDirectory(tmpRoot);

try
{
    TestValidation();
    TestConfigPersistenceAndInheritance(tmpRoot);
    TestCommandBuilderToggles(tmpRoot);
    await TestCatalogSearchAndCommentsAsync(tmpRoot);
    await TestMockSyncAndDiscordNotifierAsync(tmpRoot);
    await TestParallelSyncAsync(tmpRoot);
    await TestDiskFreeAndStorageQuotaAsync(tmpRoot);
    TestScheduleGenerators(tmpRoot);

    Console.WriteLine("ALL .NET TESTS PASSED!");
    return 0;
}
finally
{
    try { Directory.Delete(tmpRoot, recursive: true); } catch { }
}

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception($"Assertion failed: {msg}");
}

static void TestValidation()
{
    Assert(ConfigStore.IsValidChannelId("my_channel-01"), "valid id");
    Assert(!ConfigStore.IsValidChannelId("../escape"), "traversal rejected");
    Assert(!ConfigStore.IsValidChannelId("bad/id"), "slash rejected");
    Assert(ConfigStore.IsValidUrl("https://www.youtube.com/@demo"), "valid url");
    Assert(!ConfigStore.IsValidUrl("ftp://example.com"), "ftp rejected");
    Assert(ConfigStore.DeriveIdFromUrl("https://www.youtube.com/@Hello_World/videos") == "hello_world", "derive slug");
    Assert(ConfigStore.ExtractHandleFromUrl("https://www.youtube.com/@%ED%85%8C%EC%8A%A4%ED%8A%B8") == "테스트", "decode Korean handle");
    Assert(ConfigStore.BuildChannelFolderName("SampleCh", "https://www.youtube.com/@%ED%85%8C%EC%8A%A4%ED%8A%B8", "sample") == "SampleCh@테스트", "build Name@handle folder");
    Console.WriteLine("[PASS] validation & URL slug derivation");
}

static void TestConfigPersistenceAndInheritance(string tmpRoot)
{
    var cfgPath = Path.Combine(tmpRoot, "cfg-test", "yt-archiver.json");
    var store = new ConfigStore(cfgPath);
    store.Update(c =>
    {
        c.Defaults.CookiesFromBrowser = "firefox";
        c.Defaults.WriteComments = true;
        c.Discord.Enabled = true;
        c.Discord.WebhookUrl = "https://discord.com/api/webhooks/1/abc";
    });

    var added = store.TryAddChannel(new ChannelConfig
    {
        Id = "demo",
        Name = "Demo",
        Url = "https://www.youtube.com/@demo",
        Overrides = new ArchiveOptions { WriteComments = false, MaxResolution = 1080 }
    }, out var err);
    Assert(added, $"add channel failed: {err}");

    var reloaded = new ConfigStore(cfgPath).Snapshot();
    Assert(reloaded.Discord.Enabled, "discord persisted");
    Assert(reloaded.Channels.Count == 1, "channel persisted");

    var resolved = ArchiveOptions.Resolve(reloaded.Defaults, reloaded.Channels[0].Overrides);
    Assert(resolved.WriteComments == false, "override disables comments");
    Assert(resolved.LiveChat == true, "inherits live chat");
    Assert(resolved.MaxResolution == 1080, "override max res");
    Assert(resolved.CookiesFromBrowser == "firefox", "inherits cookies");
    Console.WriteLine("[PASS] config persistence & inheritance");
}

static void TestCommandBuilderToggles(string tmpRoot)
{
    var cfg = AppConfig.CreateDefault(tmpRoot);
    var ch = new ChannelConfig { Id = "ch1", Name = "Ch1", Url = "https://www.youtube.com/@ch1" };

    var allOn = YtDlpCommandBuilder.BuildArgs(cfg, ch);
    Assert(allOn.Contains("--write-info-json"), "info json");
    Assert(allOn.Contains("--write-description"), "description");
    Assert(allOn.Contains("--write-thumbnail"), "thumbnail");
    Assert(allOn.Contains("--write-subs"), "subs");
    Assert(!allOn.Contains("--write-auto-subs"), "auto subs off by default");
    Assert(allOn.Contains("all"), "default sub langs is all");
    Assert(allOn.Contains("--write-comments"), "comments");

    var ov = new ArchiveOptions
    {
        WriteComments = false,
        LiveChat = false,
        WriteThumbnail = false,
        WriteAutoSubs = true,
        SubLangs = "ko,en",
        MaxResolution = 720,
        CookiesFromBrowser = "chrome"
    };
    var filtered = YtDlpCommandBuilder.BuildArgs(cfg, ch, ov, dryRun: true);
    Assert(!filtered.Contains("--write-comments"), "comments excluded");
    Assert(!filtered.Contains("--write-thumbnail"), "thumbnail excluded");
    Assert(filtered.Contains("--write-auto-subs"), "auto subs enabled via override");
    Assert(filtered.Contains("ko,en"), "live chat excluded from langs");
    Assert(filtered.Contains("bestvideo[height<=720]+bestaudio/best[height<=720]/best"), "max res applied");
    Assert(filtered.Contains("--cookies-from-browser") && filtered.Contains("chrome"), "browser cookies");
    Assert(filtered.Contains("--simulate"), "dry run");

    var allSubsWithChat = YtDlpCommandBuilder.BuildArgs(cfg, ch, new ArchiveOptions { SubLangs = "all", LiveChat = true });
    Assert(allSubsWithChat.Contains("all") && !allSubsWithChat.Contains("all,live_chat"), "all subs includes live chat");

    var allSubsNoChat = YtDlpCommandBuilder.BuildArgs(cfg, ch, new ArchiveOptions { SubLangs = "all", LiveChat = false });
    Assert(allSubsNoChat.Contains("all,-live_chat"), "all subs without live chat excludes live_chat");
    Assert(allOn.Contains("--no-write-playlist-metafiles"), "disables playlist avatar/metadata files");
    Assert(!allOn.Any(a => a.StartsWith("pl_thumbnail:")), "no channel-level pl_thumbnail");
    Assert(allOn.Any(a => a.StartsWith("subtitle:") && a.Contains("/subtitles/")), "organized subtitle subfolder");
    Assert(allOn.Any(a => a.StartsWith("infojson:") && a.Contains("/metadata/")), "organized metadata subfolder");
    Assert(allOn.Any(a => a.StartsWith("thumbnail:") && a.Contains("/thumbnails/")), "organized thumbnail subfolder");

    var videosOnlyCh = new ChannelConfig { Id = "vch", Name = "V", Url = "https://www.youtube.com/@test", ChannelTab = "videos" };
    var videosArgs = YtDlpCommandBuilder.BuildArgs(cfg, videosOnlyCh);
    Assert(videosArgs.Last() == "https://www.youtube.com/@test/videos", "channelTab=videos appends /videos");

    var flat = YtDlpCommandBuilder.BuildArgs(cfg, ch, new ArchiveOptions { OrganizeSubfolders = false });
    Assert(!flat.Any(a => a.StartsWith("subtitle:")), "flat layout disables per-type output paths");
    Assert(allOn.Contains("--concurrent-fragments") && allOn.Contains("4"), "concurrent fragments flag");
    Console.WriteLine("[PASS] yt-dlp command builder & toggles");
}

static async Task TestCatalogSearchAndCommentsAsync(string tmpRoot)
{
    var dir = Path.Combine(tmpRoot, "cat-test");
    var cfgPath = Path.Combine(dir, "yt-archiver.json");
    var store = new ConfigStore(cfgPath);
    var snap = store.Snapshot();
    var vidDir = Path.Combine(snap.ArchiveDir, "techch", "2026-12-01 - CSharp Guide [abc12345678]");
    Directory.CreateDirectory(vidDir);

    var stem = Path.Combine(vidDir, "2026-12-01 - CSharp Guide [abc12345678]");
    var infoJson = """
    {
      "id": "abc12345678",
      "title": "C# 10 크로스플랫폼 아카이버 만들기",
      "uploader": "Tech Channel",
      "upload_date": "20261201",
      "duration": 612,
      "view_count": 12345,
      "like_count": 500,
      "description": "유튜브 채널 아카이브와 디스코드 알림 튜토리얼",
      "tags": ["csharp", "dotnet", "yt-dlp"],
      "webpage_url": "https://www.youtube.com/watch?v=abc12345678",
      "comments": [
        { "author": "ViewerA", "text": "너무 유용해요!", "like_count": 42, "_time_text": "1 day ago" }
      ]
    }
    """;
    File.WriteAllText(stem + ".info.json", infoJson, Encoding.UTF8);
    File.WriteAllBytes(stem + ".mp4", new byte[2048]);
    File.WriteAllBytes(stem + ".jpg", new byte[128]);
    File.WriteAllText(stem + ".ko.srt", "1\n00:00:01,000 --> 00:00:03,000\n안녕하세요\n", Encoding.UTF8);
    File.WriteAllText(stem + ".live_chat.json", "{}\n", Encoding.UTF8);

    // Also add an organized-subfolder video (metadata/, thumbnails/, subtitles/)
    var orgDir = Path.Combine(snap.ArchiveDir, "techch", "2026-12-02 - Organized Video [xyz98765432]");
    Directory.CreateDirectory(Path.Combine(orgDir, "metadata"));
    Directory.CreateDirectory(Path.Combine(orgDir, "thumbnails"));
    Directory.CreateDirectory(Path.Combine(orgDir, "subtitles"));
    const string orgBase = "2026-12-02 - Organized Video [xyz98765432]";
    File.WriteAllText(Path.Combine(orgDir, "metadata", orgBase + ".info.json"), """
    {
      "id": "xyz98765432",
      "title": "하위 폴더 정리 테스트",
      "uploader": "Tech Channel",
      "upload_date": "20261202",
      "duration": 180
    }
    """, Encoding.UTF8);
    File.WriteAllBytes(Path.Combine(orgDir, orgBase + ".mkv"), new byte[4096]);
    File.WriteAllBytes(Path.Combine(orgDir, "thumbnails", orgBase + ".jpg"), new byte[256]);
    File.WriteAllText(Path.Combine(orgDir, "subtitles", orgBase + ".en.srt"), "1\n00:00:01,000 --> 00:00:02,000\nHi\n", Encoding.UTF8);
    File.WriteAllText(Path.Combine(orgDir, "subtitles", orgBase + ".live_chat.json"), "{}\n", Encoding.UTF8);

    var catalog = new CatalogService(store);
    var indexed = await catalog.RebuildAllAsync();
    Assert(indexed == 2, $"expected 2 indexed (flat + organized), got {indexed}");

    var orgItem = catalog.GetByKey("techch:xyz98765432");
    Assert(orgItem is not null, "organized video indexed");
    Assert(orgItem!.MediaBytes == 4096 && orgItem.MediaExt == "mkv", "organized media resolved");
    Assert(orgItem.ThumbnailRelPath is not null && orgItem.ThumbnailRelPath.Contains("thumbnails/"), "organized thumb resolved");
    Assert(orgItem.Subtitles.Count == 1 && orgItem.Subtitles[0].Lang == "en", "organized subtitle resolved");
    Assert(orgItem.HasLiveChat, "organized live chat resolved");

    var search1 = catalog.Search(new CatalogQuery { Search = "크로스플랫폼 디스코드" });
    Assert(search1.Total == 1, "multi-term Korean search");
    var item = search1.Items[0];
    Assert(item.HasLiveChat, "detected live chat");
    Assert(item.Subtitles.Count == 1 && item.Subtitles[0].Lang == "ko", "detected ko subtitle");
    Assert(item.MediaBytes == 2048, "detected media size");

    var comments = catalog.LoadComments(item.Key);
    Assert(comments.Count == 1 && comments[0].Author == "ViewerA", "loaded comments");

    Assert(catalog.ResolveSafePath("../outside.txt") is null, "path traversal blocked");
    Assert(catalog.ResolveSafePath(item.MediaRelPath) is not null, "safe path resolved");

    // Delete single organized video + remove from archive.txt
    var archiveTxt = Path.Combine(snap.ArchiveDir, "techch", "archive.txt");
    File.WriteAllText(archiveTxt, "youtube abc12345678\nyoutube xyz98765432\n", Encoding.UTF8);
    var delCount = catalog.DeleteVideos(["techch:xyz98765432"], removeFromArchiveTxt: true);
    Assert(delCount == 1, "deleted 1 organized video");
    Assert(!Directory.Exists(orgDir), "empty organized video folder pruned");
    Assert(!File.ReadAllText(archiveTxt).Contains("xyz98765432"), "removed id from archive.txt");
    Assert(File.ReadAllText(archiveTxt).Contains("abc12345678"), "kept other id in archive.txt");

    // Purge remaining videos of channel
    var purged = catalog.PurgeChannelVideos("techch");
    Assert(purged == 1, "purged remaining channel video");
    Assert(!Directory.Exists(Path.Combine(snap.ArchiveDir, "techch")), "channel archive dir removed");
    Assert(catalog.Count == 0, "catalog empty after purge");
    Console.WriteLine("[PASS] archive catalog indexing, search, comments & deletion");
}

static async Task TestMockSyncAndDiscordNotifierAsync(string tmpRoot)
{
    var dir = Path.Combine(tmpRoot, "sync-test");
    var cfgPath = Path.Combine(dir, "yt-archiver.json");
    var mockScript = Path.Combine(dir, "mock-yt-dlp.sh");
    Directory.CreateDirectory(dir);

    File.WriteAllText(mockScript, """
        #!/usr/bin/env bash
        echo "[mock] running $*"
        archive=""
        while [[ $# -gt 0 ]]; do
          if [[ "$1" == "--download-archive" ]]; then archive="$2"; shift 2; continue; fi
          shift
        done
        echo "youtube vid00000001" >> "$archive"
        exit 0
        """, new UTF8Encoding(false));

    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(mockScript,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    var postedBodies = new List<string>();
    var fakeHandler = new FakeHttpHandler(body => postedBodies.Add(body));
    var discord = new DiscordNotifier(new HttpClient(fakeHandler));

    var store = new ConfigStore(cfgPath);
    store.Update(c =>
    {
        c.YtDlpBin = mockScript;
        c.Defaults.WrapperRetries = 0;
        c.Discord.Enabled = true;
        c.Discord.WebhookUrl = "https://discord.com/api/webhooks/test/token";
        c.Discord.NotifyOnStart = true;
        c.Discord.NotifyOnComplete = true;
    });
    store.TryAddChannel(new ChannelConfig { Id = "mockch", Name = "Mock Ch", Url = "https://www.youtube.com/@mock" }, out _);

    var archiver = new ArchiverService(store, discord);
    var snap = store.Snapshot();
    var res = await archiver.SyncChannelAsync(snap, snap.Channels[0], null, dryRun: false, echoStdout: false);

    Assert(res.ExitCode == 0, "mock sync exit 0");
    Assert(res.NewVideos == 1, $"expected 1 new video, got {res.NewVideos}");
    Assert(postedBodies.Count == 2, $"expected 2 Discord embeds (start+complete), got {postedBodies.Count}");
    Assert(postedBodies[1].Contains("아카이브 완료"), "Discord completion embed content");
    Console.WriteLine("[PASS] mock yt-dlp sync runner & Discord webhook embeds");
}

static async Task TestParallelSyncAsync(string tmpRoot)
{
    var dir = Path.Combine(tmpRoot, "parallel-test");
    var cfgPath = Path.Combine(dir, "yt-archiver.json");
    var mockScript = Path.Combine(dir, "slow-yt-dlp.sh");
    Directory.CreateDirectory(dir);

    File.WriteAllText(mockScript, """
        #!/usr/bin/env bash
        sleep 0.5
        exit 0
        """, new UTF8Encoding(false));

    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(mockScript,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    var store = new ConfigStore(cfgPath);
    store.Update(c =>
    {
        c.YtDlpBin = mockScript;
        c.MaxConcurrentJobs = 2;
        c.Defaults.WrapperRetries = 0;
    });
    store.TryAddChannel(new ChannelConfig { Id = "p1", Name = "P1", Url = "https://www.youtube.com/@p1" }, out _);
    store.TryAddChannel(new ChannelConfig { Id = "p2", Name = "P2", Url = "https://www.youtube.com/@p2" }, out _);

    var archiver = new ArchiverService(store, new DiscordNotifier());
    var sw = Stopwatch.StartNew();
    var rc = await archiver.SyncAllAsync(null, dryRun: true, echoStdout: false);
    sw.Stop();

    Assert(rc == 0, "parallel sync exit 0");
    Assert(sw.Elapsed.TotalMilliseconds < 950, $"expected parallel execution (<950ms), took {sw.Elapsed.TotalMilliseconds:F0}ms");
    Console.WriteLine($"[PASS] parallel multi-channel sync ({sw.Elapsed.TotalMilliseconds:F0}ms for 2x500ms jobs)");
}

static async Task TestDiskFreeAndStorageQuotaAsync(string tmpRoot)
{
    var nonExistentSubdir = Path.Combine(tmpRoot, "does-not-exist-yet", "nested");
    var free = DoctorService.GetDiskFreeBytes(nonExistentSubdir);
    Assert(free > 0, "GetDiskFreeBytes resolves nearest existing mount point");

    var dir = Path.Combine(tmpRoot, "quota-test");
    var cfgPath = Path.Combine(dir, "yt-archiver.json");
    var store = new ConfigStore(cfgPath);
    var snap = store.Snapshot();
    var chDir = Path.Combine(snap.ArchiveDir, "qch");
    Directory.CreateDirectory(chDir);
    File.WriteAllBytes(Path.Combine(chDir, "blob.bin"), new byte[1024 * 1024]); // 1 MB

    // 0.0005 GB (~512 KB) cap should block
    snap.MaxArchiveSizeGb = 0.0005;
    Assert(!ArchiverService.CheckStorageQuota(snap, "qch", snap.Defaults, out var r1) && r1.Contains("전체 아카이브"), "global quota blocks");

    // Disable global, test per-channel cap
    snap.MaxArchiveSizeGb = 0;
    var chOpts = ArchiveOptions.Clone(snap.Defaults);
    chOpts.MaxChannelSizeGb = 0.0005;
    Assert(!ArchiverService.CheckStorageQuota(snap, "qch", chOpts, out var r2) && r2.Contains("qch"), "channel quota blocks");

    // Test min free space cap (absurdly huge 9999999 GB)
    chOpts.MaxChannelSizeGb = 0;
    snap.MinFreeSpaceGb = 9999999;
    Assert(!ArchiverService.CheckStorageQuota(snap, "qch", chOpts, out var r3) && r3.Contains("여유 공간"), "min free space blocks");

    // Verify SyncChannelAsync returns exit 28 without running yt-dlp when over quota
    snap.MinFreeSpaceGb = 0;
    snap.MaxArchiveSizeGb = 0.0005;
    var archiver = new ArchiverService(store, new DiscordNotifier());
    var ch = new ChannelConfig { Id = "qch", Name = "QCh", Url = "https://www.youtube.com/@qch" };
    var syncRes = await archiver.SyncChannelAsync(snap, ch, null, dryRun: false, echoStdout: false);
    Assert(syncRes.ExitCode == 28, $"expected exit 28 on quota exceeded, got {syncRes.ExitCode}");
    Console.WriteLine("[PASS] mount-point disk free check & storage quota enforcement");
}

static void TestScheduleGenerators(string tmpRoot)
{
    var cfg = AppConfig.CreateDefault(tmpRoot);
    var (svc, tmr) = OsScheduleGenerator.GenerateSystemd(cfg, "6h");
    Assert(svc.Contains("sync-all"), "systemd service");
    Assert(tmr.Contains("OnCalendar=*-*-* 00/6:00:00"), "systemd timer");
    var cron = OsScheduleGenerator.GenerateCron(cfg, "15 4 * * *");
    Assert(cron.Contains("15 4 * * *") && cron.Contains("yt-archiver-managed"), "cron");
    var win = OsScheduleGenerator.GenerateWindowsTask(cfg, "daily");
    Assert(win.Contains("Register-ScheduledTask") && win.Contains("schtasks"), "windows task");
    Console.WriteLine("[PASS] cross-platform schedule generators (Linux/macOS/Windows)");
}

sealed class FakeHttpHandler(Action<string> onPost) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";
        onPost(body);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }
}
