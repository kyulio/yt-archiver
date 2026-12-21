# yt-archiver

[한국어](#한국어) | [English](#english)

---

## 한국어

`yt-dlp`와 `ffmpeg`를 감싸 여러 YouTube 채널을 증분 아카이브하고, 로컬에 저장된 영상·메타데이터·댓글을 웹에서 검색하고 재생하는 .NET 10 CLI 및 로컬 웹 도구입니다. Python 래퍼나 외부 DB 서버 없이 Linux, Windows, macOS에서 단일 실행 파일로 채널을 정기 백업하려는 개인 사용자를 대상으로 합니다.

### 핵심 동작

- 채널별 `archive.txt`(`--download-archive`)를 유지해 이미 받은 영상을 건너뛰고 신규 업로드만 순차 동기화합니다.
- 영상/오디오, `.info.json`, 설명, 썸네일, 자막/자동자막, 댓글, 라이브 채팅 리플레이를 전역 기본값(`yt-archiver.json`)과 채널별 오버라이드로 개별 켜고 끌 수 있습니다.
- 외부 NuGet이나 ASP.NET 런타임 없이 .NET 기본 `HttpListener`로 웹 대시보드를 띄우며, `.info.json` 기반 로컬 검색 인덱스와 HTTP 206 Range 스트리밍(`.srt`→WebVTT 변환 포함)을 제공합니다.
- 동기화 시작·완료·오류 시 Discord 웹훅 임베드를 전송하고, 내장 주기 스케줄러 또는 OS 스케줄러(`systemd --user`, `crontab`, Windows 작업 스케줄러) 설정을 생성합니다.

### 빠른 시작

사전 도구 설치:

```bash
# Arch Linux
sudo pacman -S yt-dlp ffmpeg

# macOS
brew install yt-dlp ffmpeg

# Windows
winget install yt-dlp.yt-dlp Gyan.FFmpeg
```

빌드 및 테스트 (.NET 10 SDK 필요):

```bash
git clone https://github.com/kyulio/yt-archiver.git
cd yt-archiver
dotnet build YtArchiver.sln -c Release
dotnet run --project tests/YtArchiver.Tests -c Release --no-build
```

초기화, 채널 추가, 동기화:

```bash
BIN=./src/YtArchiver/bin/Release/net10.0/yt-archiver

$BIN init
$BIN doctor
$BIN add https://www.youtube.com/@handle --id mych --max-res 1080 --no-comments
$BIN sync mych --dry-run
$BIN sync mych
$BIN search "검색어"
```

로컬 웹 대시보드 실행 (`http://127.0.0.1:8080`):

```bash
$BIN serve --host 127.0.0.1 --port 8080
```

Discord 웹훅 및 자동 실행 설정:

```bash
$BIN config set discord_webhook "https://discord.com/api/webhooks/..."
$BIN config set discord_enabled true
$BIN discord test

$BIN schedule systemd --interval daily --install
$BIN schedule windows --interval daily
```

단독 경량 스크립트 사용 (컴파일 없이 단일 채널 아카이브):

```bash
# Linux / macOS
./scripts/yt-archive.sh https://www.youtube.com/@handle --max-res 1080 --no-comments

# Windows PowerShell
.\scripts\yt-archive.ps1 -Url "https://www.youtube.com/@handle" -MaxRes 1080 -NoComments
```

### 설정 및 디렉토리 구조

`yt-archiver.json`에 전역 기본값(`defaults`), Discord 설정(`discord`), 내장 스케줄러(`scheduler`), 채널 목록(`channels`)을 저장합니다. 채널의 `overrides` 필드가 `null`이거나 생략되면 전역 설정을 상속합니다.

```text
.
├── yt-archiver.json          # 전역 및 채널별 설정 (CLI/웹 공용)
├── archives/
│   ├── .catalog.json         # 로컬 검색 인덱스 캐시
│   └── <channel_id>/
│       ├── archive.txt       # yt-dlp 증분 기록
│       ├── .last_sync        # 마지막 동기화 시각 및 종료 코드
│       └── <date> - <title> [<id>]/
├── logs/
│   └── <channel_id>.log      # 채널별 실행 로그
├── src/YtArchiver/           # .NET 10 소스 및 임베드 웹 UI (wwwroot/index.html)
├── tests/YtArchiver.Tests/   # 단위·통합 테스트
└── scripts/                  # 단독 실행용 Bash / PowerShell 스크립트
```

### 알려진 한계점

- 실제 추출과 병합은 외부 `yt-dlp`와 `ffmpeg`에 의존하므로, YouTube 사양 변경 시 `yt-dlp`를 별도로 업데이트해야 합니다.
- 웹 플레이어는 브라우저 기본 디코더에 의존합니다. 기본 병합 포맷인 `mkv`는 브라우저에 따라 재생되지 않을 수 있으며, 브라우저 직접 재생이 주 목적이면 `mergeFormat`을 `mp4`로 설정해야 합니다.
- 웹 대시보드에는 별도 로그인 인증이 없습니다. 기본 바인딩(`127.0.0.1`)으로 로컬에서만 사용하거나, 외부 노출 시 인증이 붙은 리버스 프록시 뒤에 두어야 합니다.
- 검색 인덱스는 `.info.json`을 스캔해 `.catalog.json`과 메모리에 유지하므로, 수만 편 이상의 대규모 아카이브에서는 전체 재색인 시간이 길어집니다.
- 댓글과 라이브 채팅 수집을 켜면 영상당 요청 수가 늘어 채널 전체 동기화 시간이 길어지며, 필요 시 채널별로 끌 수 있습니다.

### 라이선스

GNU Affero General Public License v3.0 (`AGPL-3.0-or-later`). 전문은 `LICENSE`를 참고하십시오. 외부 실행 도구인 `yt-dlp`(Unlicense)와 `ffmpeg`(LGPL/GPL)는 저장소에 포함되지 않습니다.

---

## English

`yt-archiver` is a .NET 10 CLI and local web dashboard that wraps `yt-dlp` and `ffmpeg` to incrementally archive YouTube channels, index downloaded metadata for search, and stream archived files in a browser. It targets individual users who want scheduled multi-channel archiving on Linux, Windows, or macOS without a Python runtime or external database server.

### Core Behavior

- Tracks downloaded video IDs per channel via `archive.txt` (`--download-archive`) so repeated runs fetch only new uploads.
- Supports video/audio, `.info.json`, descriptions, thumbnails, manual/auto subtitles, comments, and live chat replay; each option can be toggled globally in `yt-archiver.json`, overridden per channel, or overridden per run via CLI flags.
- Serves an embedded web UI using the built-in .NET `HttpListener` (no NuGet packages or ASP.NET Core runtime required), with `.info.json` full-text search, HTTP 206 Range media streaming, and on-the-fly `.srt` to WebVTT subtitle conversion.
- Sends Discord webhook embeds on sync start, completion, or failure, and includes a cross-platform built-in interval scheduler alongside generators for `systemd --user`, `crontab`, and Windows Task Scheduler.

### Quick Start

Install runtime dependencies:

```bash
# Arch Linux
sudo pacman -S yt-dlp ffmpeg

# macOS
brew install yt-dlp ffmpeg

# Windows
winget install yt-dlp.yt-dlp Gyan.FFmpeg
```

Build and run tests (requires .NET 10 SDK):

```bash
git clone https://github.com/kyulio/yt-archiver.git
cd yt-archiver
dotnet build YtArchiver.sln -c Release
dotnet run --project tests/YtArchiver.Tests -c Release --no-build
```

Initialize, add a channel, and sync:

```bash
BIN=./src/YtArchiver/bin/Release/net10.0/yt-archiver

$BIN init
$BIN doctor
$BIN add https://www.youtube.com/@handle --id mych --max-res 1080 --no-comments
$BIN sync mych --dry-run
$BIN sync mych
$BIN search "keyword"
```

Start the local web dashboard (`http://127.0.0.1:8080`):

```bash
$BIN serve --host 127.0.0.1 --port 8080
```

Configure Discord webhook and OS scheduling:

```bash
$BIN config set discord_webhook "https://discord.com/api/webhooks/..."
$BIN config set discord_enabled true
$BIN discord test

$BIN schedule systemd --interval daily --install
$BIN schedule windows --interval daily
```

Standalone single-channel scripts (no build required):

```bash
# Linux / macOS
./scripts/yt-archive.sh https://www.youtube.com/@handle --max-res 1080 --no-comments

# Windows PowerShell
.\scripts\yt-archive.ps1 -Url "https://www.youtube.com/@handle" -MaxRes 1080 -NoComments
```

### Configuration and Layout

All settings live in `yt-archiver.json` (`defaults`, `discord`, `scheduler`, `channels`). Omitted or `null` values in a channel's `overrides` object inherit from `defaults`.

```text
.
├── yt-archiver.json          # Global and per-channel config shared by CLI and Web UI
├── archives/
│   ├── .catalog.json         # Cached search index
│   └── <channel_id>/
│       ├── archive.txt       # yt-dlp download archive log
│       ├── .last_sync        # Last sync timestamp and exit code
│       └── <date> - <title> [<id>]/
├── logs/
│   └── <channel_id>.log      # Per-channel sync logs
├── src/YtArchiver/           # .NET 10 source and embedded web UI (wwwroot/index.html)
├── tests/YtArchiver.Tests/   # Unit and integration tests
└── scripts/                  # Standalone Bash and PowerShell wrappers
```

### Limitations

- Extraction and muxing rely entirely on external `yt-dlp` and `ffmpeg` binaries; YouTube changes require updating `yt-dlp`.
- In-browser playback depends on browser codec support. The default `mkv` container may not play in every browser; set `mergeFormat` to `mp4` if browser playback is a priority.
- The HTTP server has no built-in authentication. Keep it bound to `127.0.0.1` or place it behind an authenticated reverse proxy.
- Search scans `.info.json` files into memory and persists `.catalog.json`; full reindexing slows down on archives with tens of thousands of videos.
- Enabling comments and live chat replay adds extra requests per video and noticeably increases total channel sync time.

### License

Licensed under the GNU Affero General Public License v3.0 (`AGPL-3.0-or-later`). See `LICENSE` for the full text. External binaries `yt-dlp` (Unlicense) and `ffmpeg` (LGPL/GPL) are not bundled.
