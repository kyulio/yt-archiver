# yt-archiver

[한국어](#한국어) | [English](#english)

---

## 한국어

`yt-dlp`와 `ffmpeg` 기반 YouTube 채널 아카이브 CLI 및 로컬 웹 대시보드입니다 (.NET 10, Linux / Windows / macOS).

### 동작

- 채널별 `archive.txt`(`--download-archive`)로 신규 영상만 증분 동기화합니다.
- 영상/오디오, `.info.json`, 설명, 썸네일, 자막/자동자막(`ko,en` 또는 `all`), 댓글, 라이브 채팅 리플레이를 전역(`yt-archiver.json`) 및 채널별로 켜고 끌 수 있습니다.
- 내장 `HttpListener` 웹 UI에서 아카이브 검색, Range 스트리밍 재생(`.srt`→WebVTT 변환), 댓글 열람, 실시간 로그(SSE), 다크모드를 제공합니다.
- Discord 웹훅 알림과 내장 주기 스케줄러 / OS 스케줄러(`systemd --user`, `crontab`, Windows 작업 스케줄러) 생성을 지원합니다.

### 설치 및 빌드

```bash
# 의존성 설치
sudo pacman -S yt-dlp ffmpeg              # Arch Linux
brew install yt-dlp ffmpeg                # macOS
winget install yt-dlp.yt-dlp Gyan.FFmpeg  # Windows
```

```bash
# 빌드 및 테스트 (.NET 10 SDK)
git clone https://github.com/kyulio/yt-archiver.git
cd yt-archiver
dotnet build YtArchiver.sln -c Release
dotnet run --project tests/YtArchiver.Tests -c Release --no-build
```

### 사용법

#### 1. 웹 대시보드

```bash
./src/YtArchiver/bin/Release/net10.0/yt-archiver serve
# http://127.0.0.1:8080 접속 (포트 변경: --port 9000, 외부 접속: --host 0.0.0.0)
```

1. 좌측 `채널` → `채널 추가`에서 YouTube 채널 URL을 등록합니다. 필요 시 접힘 메뉴에서 항목 제외, 최대 해상도, 자막 언어(`all` = 전체 자막), 브라우저 쿠키를 개별 지정합니다.
2. 채널 행의 `동기화` 또는 좌측 하단 `전체 동기화`를 누릅니다. 진행 상황은 `로그` 탭에서 실시간으로 확인합니다.
3. 완료 후 `아카이브` 탭에서 제목·채널·태그·ID로 검색하고 항목을 클릭해 바로 재생하거나 댓글을 확인합니다.
4. `설정` 탭에서 기본 수집 항목, Discord 웹훅 알림, 내장 자동 실행 주기를 변경하고 저장합니다.

#### 2. CLI

```bash
BIN=./src/YtArchiver/bin/Release/net10.0/yt-archiver

$BIN init                                              # yt-archiver.json, archives/, logs/ 생성
$BIN doctor                                            # yt-dlp, ffmpeg, 디스크 상태 확인
$BIN add https://www.youtube.com/@handle --id mych     # 채널 추가
$BIN add https://www.youtube.com/@m2 --id m2 --max-res 1080 --sub-langs all --no-comments --cookies-browser firefox
$BIN sync mych --dry-run                               # 시뮬레이션
$BIN sync mych                                         # 단일 채널 동기화
$BIN sync-all                                          # 활성 채널 전체 동기화
$BIN list                                              # 채널 목록 및 용량
$BIN search "검색어"                                    # 아카이브 영상 검색
```

Discord 웹훅 및 예약 실행:

```bash
$BIN config set discord_webhook "https://discord.com/api/webhooks/..."
$BIN config set discord_enabled true
$BIN discord test

$BIN schedule systemd --interval daily --install
$BIN schedule windows --interval daily
```

#### 3. 단독 경량 스크립트 (빌드 불필요)

```bash
./scripts/yt-archive.sh https://www.youtube.com/@handle --max-res 1080 --sub-langs all --no-comments
.\scripts\yt-archive.ps1 -Url "https://www.youtube.com/@handle" -MaxRes 1080 -SubLangs all -NoComments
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
- Toggles video/audio, `.info.json`, description, thumbnail, manual/auto subtitles (`ko,en` or `all`), comments, and live chat replay globally (`yt-archiver.json`) or per channel.
- Serves an embedded web UI via .NET `HttpListener` with archive search, HTTP 206 Range playback (`.srt` to WebVTT conversion), comment viewer, SSE logs, and light/dark themes.
- Supports Discord webhook notifications, a built-in interval scheduler, and `systemd --user` / `crontab` / Windows Task Scheduler config generation.

### Install & Build

```bash
# Dependencies
sudo pacman -S yt-dlp ffmpeg              # Arch Linux
brew install yt-dlp ffmpeg                # macOS
winget install yt-dlp.yt-dlp Gyan.FFmpeg  # Windows
```

```bash
# Build & test (.NET 10 SDK)
git clone https://github.com/kyulio/yt-archiver.git
cd yt-archiver
dotnet build YtArchiver.sln -c Release
dotnet run --project tests/YtArchiver.Tests -c Release --no-build
```

### Usage

#### 1. Web Dashboard

```bash
./src/YtArchiver/bin/Release/net10.0/yt-archiver serve
# Open http://127.0.0.1:8080 (custom port: --port 9000, LAN bind: --host 0.0.0.0)
```

1. Open `채널` → `채널 추가` and paste a YouTube channel URL. Expand the optional sections to override archive items, max resolution, subtitle languages (`all` for all tracks), or browser cookies.
2. Run a single channel sync or `전체 동기화` from the left rail and monitor progress in `로그`.
3. Search archived videos in `아카이브` by title, channel, tag, or ID, then click a row to stream and inspect comments.
4. Configure defaults, Discord webhooks, and the built-in periodic scheduler under `설정`.

#### 2. CLI

```bash
BIN=./src/YtArchiver/bin/Release/net10.0/yt-archiver

$BIN init                                              # Create yt-archiver.json, archives/, logs/
$BIN doctor                                            # Check yt-dlp, ffmpeg, disk free space
$BIN add https://www.youtube.com/@handle --id mych     # Add channel
$BIN add https://www.youtube.com/@m2 --id m2 --max-res 1080 --sub-langs all --no-comments --cookies-browser firefox
$BIN sync mych --dry-run                               # Dry run
$BIN sync mych                                         # Sync single channel
$BIN sync-all                                          # Sync all enabled channels
$BIN list                                              # List channels and disk usage
$BIN search "keyword"                                  # Search archived videos
```

Discord webhook and OS scheduling:

```bash
$BIN config set discord_webhook "https://discord.com/api/webhooks/..."
$BIN config set discord_enabled true
$BIN discord test

$BIN schedule systemd --interval daily --install
$BIN schedule windows --interval daily
```

#### 3. Standalone Scripts (no build required)

```bash
./scripts/yt-archive.sh https://www.youtube.com/@handle --max-res 1080 --sub-langs all --no-comments
.\scripts\yt-archive.ps1 -Url "https://www.youtube.com/@handle" -MaxRes 1080 -SubLangs all -NoComments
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
