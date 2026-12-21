# yt-archiver

[한국어](#한국어) | [English](#english)

---

## 한국어

`yt-dlp`와 `ffmpeg` 기반 YouTube 채널 아카이브 CLI 및 로컬 웹 대시보드입니다 (.NET 10, Linux / Windows / macOS).

### 동작

- 채널별 `archive.txt`(`--download-archive`)로 신규 영상만 증분 동기화합니다.
- 영상/오디오, `.info.json`, 설명, 썸네일, 자막/자동자막, 댓글, 라이브 채팅 리플레이를 전역(`yt-archiver.json`) 및 채널별로 켜고 끌 수 있습니다.
- 내장 `HttpListener` 웹 UI에서 아카이브 검색, Range 스트리밍 재생(`.srt`→WebVTT 변환), 댓글 열람, 실시간 로그(SSE)를 제공합니다.
- Discord 웹훅 알림과 내장 주기 스케줄러 / OS 스케줄러(`systemd --user`, `crontab`, Windows 작업 스케줄러) 생성을 지원합니다.

### 빠른 시작

```bash
# 의존성 설치
sudo pacman -S yt-dlp ffmpeg        # Arch Linux
brew install yt-dlp ffmpeg          # macOS
winget install yt-dlp.yt-dlp Gyan.FFmpeg  # Windows
```

```bash
# 빌드 및 테스트 (.NET 10 SDK)
git clone https://github.com/kyulio/yt-archiver.git
cd yt-archiver
dotnet build YtArchiver.sln -c Release
dotnet run --project tests/YtArchiver.Tests -c Release --no-build
```

```bash
# 기본 사용
BIN=./src/YtArchiver/bin/Release/net10.0/yt-archiver

$BIN init
$BIN doctor
$BIN add https://www.youtube.com/@handle --id mych --max-res 1080 --no-comments
$BIN sync mych --dry-run
$BIN sync mych
$BIN search "검색어"
$BIN serve --host 127.0.0.1 --port 8080
```

```bash
# Discord 웹훅 / 예약 실행
$BIN config set discord_webhook "https://discord.com/api/webhooks/..."
$BIN config set discord_enabled true
$BIN discord test

$BIN schedule systemd --interval daily --install
$BIN schedule windows --interval daily
```

```bash
# 단독 경량 스크립트 (빌드 불필요)
./scripts/yt-archive.sh https://www.youtube.com/@handle --max-res 1080 --no-comments
.\scripts\yt-archive.ps1 -Url "https://www.youtube.com/@handle" -MaxRes 1080 -NoComments
```

### 구조

`yt-archiver.json`에 전역 설정과 채널 목록을 저장합니다. 채널의 `overrides`가 `null`이거나 생략되면 전역 값을 상속합니다.

```text
.
├── yt-archiver.json
├── archives/
│   ├── .catalog.json
│   └── <channel_id>/
│       ├── archive.txt
│       └── <date> - <title> [<id>]/
├── logs/<channel_id>.log
├── src/YtArchiver/
├── tests/YtArchiver.Tests/
└── scripts/
```

### 한계점

- 추출·병합은 외부 `yt-dlp`, `ffmpeg`에 의존합니다.
- 브라우저 직접 재생 시 기본 `mkv` 컨테이너는 코덱에 따라 재생되지 않을 수 있습니다 (`mergeFormat`을 `mp4`로 변경 권장).
- 웹 UI에는 로그인 인증이 없으므로 `127.0.0.1` 또는 인증 리버스 프록시 뒤에서 사용해야 합니다.
- 댓글과 라이브 채팅 수집을 켜면 영상당 요청 수가 늘어 동기화 시간이 길어집니다.

### 라이선스

`AGPL-3.0-or-later` (`LICENSE` 참고). `yt-dlp`(Unlicense)와 `ffmpeg`(LGPL/GPL)는 포함되지 않습니다.

---

## English

Cross-platform YouTube channel archiver CLI and local web dashboard built on .NET 10, `yt-dlp`, and `ffmpeg` (Linux / Windows / macOS).

### Behavior

- Syncs only new uploads per channel using `archive.txt` (`--download-archive`).
- Toggles video/audio, `.info.json`, description, thumbnail, manual/auto subtitles, comments, and live chat replay globally (`yt-archiver.json`) or per channel.
- Serves an embedded web UI via .NET `HttpListener` with archive search, HTTP 206 Range playback (`.srt` to WebVTT conversion), comment viewer, and SSE logs.
- Supports Discord webhook notifications, a built-in interval scheduler, and `systemd --user` / `crontab` / Windows Task Scheduler config generation.

### Quick Start

```bash
# Dependencies
sudo pacman -S yt-dlp ffmpeg        # Arch Linux
brew install yt-dlp ffmpeg          # macOS
winget install yt-dlp.yt-dlp Gyan.FFmpeg  # Windows
```

```bash
# Build & test (.NET 10 SDK)
git clone https://github.com/kyulio/yt-archiver.git
cd yt-archiver
dotnet build YtArchiver.sln -c Release
dotnet run --project tests/YtArchiver.Tests -c Release --no-build
```

```bash
# Basic usage
BIN=./src/YtArchiver/bin/Release/net10.0/yt-archiver

$BIN init
$BIN doctor
$BIN add https://www.youtube.com/@handle --id mych --max-res 1080 --no-comments
$BIN sync mych --dry-run
$BIN sync mych
$BIN search "keyword"
$BIN serve --host 127.0.0.1 --port 8080
```

```bash
# Discord webhook & scheduling
$BIN config set discord_webhook "https://discord.com/api/webhooks/..."
$BIN config set discord_enabled true
$BIN discord test

$BIN schedule systemd --interval daily --install
$BIN schedule windows --interval daily
```

```bash
# Standalone scripts (no build required)
./scripts/yt-archive.sh https://www.youtube.com/@handle --max-res 1080 --no-comments
.\scripts\yt-archive.ps1 -Url "https://www.youtube.com/@handle" -MaxRes 1080 -NoComments
```

### Layout

Global defaults and channels are stored in `yt-archiver.json`. Omitted or `null` fields in a channel's `overrides` inherit from `defaults`.

```text
.
├── yt-archiver.json
├── archives/
│   ├── .catalog.json
│   └── <channel_id>/
│       ├── archive.txt
│       └── <date> - <title> [<id>]/
├── logs/<channel_id>.log
├── src/YtArchiver/
├── tests/YtArchiver.Tests/
└── scripts/
```

### Limitations

- Relies on external `yt-dlp` and `ffmpeg` binaries on `PATH`.
- Default `mkv` output may not play in all browsers; set `mergeFormat` to `mp4` if browser playback is needed.
- No built-in authentication on the web server; keep it on `127.0.0.1` or behind an authenticated reverse proxy.
- Enabling comments and live chat increases requests per video and slows down large channel syncs.

### License

`AGPL-3.0-or-later` (see `LICENSE`). External `yt-dlp` (Unlicense) and `ffmpeg` (LGPL/GPL) binaries are not bundled.
