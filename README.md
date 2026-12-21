# yt-archiver

크로스플랫폼(Linux · Windows · macOS) **C# (.NET 10) 기반 YouTube 채널 아카이브 툴**입니다.  
외부 NuGet 의존성 없이 단일 실행 파일로 동작하며, **CLI + 내장 웹 대시보드(아카이브 검색·재생) + Discord 알림 + 경량 셸 스크립트**를 모두 제공합니다.

## 주요 기능

- **크로스플랫폼 (.NET 10)**: Linux, Windows, macOS 동일 코드/동일 설정으로 실행.
- **웹 아카이브 탐색 · 검색 · 재생**:
  - 저장된 `.info.json`·영상·썸네일·자막을 자동 인덱싱
  - 제목, 채널, 업로더, 설명, 태그, 영상 ID 전문 검색 + 정렬 + 필터링
  - 브라우저에서 바로 영상/오디오 스트리밍 재생 (Range 시킹 지원, `.srt` 자막 자동 WebVTT 변환) + 아카이브된 댓글 열람
- **Discord 웹훅 알림**: 동기화 시작/완료(신규 영상 수, 소요 시간)/오류 시 리치 임베드 알림 + 웹/CLI 원클릭 테스트.
- **모든 아카이브 항목 지원 + 자유롭게 제외 가능 (전역 / 채널별 / 1회성)**:
  - 최고 화질 영상+오디오 (`mkv` / `mp4` / `webm`), 최대 해상도 제한, 오디오 전용 추출
  - 메타데이터 (`.info.json`, `.description`), 썸네일 저장 및 임베드
  - 자막 (`ko,en` 등 + 자동 생성 자막 + 영상 임베드)
  - 댓글 (`--write-comments`) 및 라이브 채팅 리플레이 (`live_chat`)
- **증분 동기화 & 작업 큐**: 채널별 `archive.txt` (`--download-archive`), 다중 채널 순차 큐, 실시간 SSE 로그 스트리밍, 즉시 중지.
- **요청 간격 제한 · 재시도 · 브라우저 쿠키**: 슬립 간격, 속도 제한, 래퍼 자동 재시도, `--cookies-from-browser` / `cookies.txt`.
- **주기적 자동 실행**: 내장 크로스플랫폼 스케줄러 + `systemd --user` / `crontab` / Windows 작업 스케줄러 생성 지원.
- **경량 단독 스크립트**: [scripts/yt-archive.sh](scripts/yt-archive.sh) (Linux/macOS), [scripts/yt-archive.ps1](scripts/yt-archive.ps1) (Windows).

---

## 사전 준비

- **Arch Linux**: `sudo pacman -S yt-dlp ffmpeg` (선택: `deno`)
- **Windows**: `winget install yt-dlp.yt-dlp Gyan.FFmpeg`
- **macOS**: `brew install yt-dlp ffmpeg`

---

## 빌드 & 테스트

```bash
dotnet build -c Release
dotnet run --project tests/YtArchiver.Tests
```

단일 실행 파일 배포 예시 (선택):
```bash
# Linux
dotnet publish src/YtArchiver -c Release -r linux-x64 --self-contained false -p:PublishSingleFile=true -o publish/linux

# Windows
dotnet publish src/YtArchiver -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish/win
```

---

## 빠른 시작

```bash
# 1. 초기화 & 환경 점검
dotnet run --project src/YtArchiver -- init
dotnet run --project src/YtArchiver -- doctor

# 2. 웹 대시보드 실행 (http://127.0.0.1:8080)
dotnet run --project src/YtArchiver -- serve --port 8080

# 3. CLI로 채널 추가 및 아카이브
dotnet run --project src/YtArchiver -- add https://www.youtube.com/@handle --id mych --no-comments --max-res 1080
dotnet run --project src/YtArchiver -- sync mych --dry-run
dotnet run --project src/YtArchiver -- sync mych

# 4. 아카이브 영상 CLI 검색
dotnet run --project src/YtArchiver -- search "키워드"

# 5. Discord 웹훅 설정 및 테스트
dotnet run --project src/YtArchiver -- config set discord_webhook "https://discord.com/api/webhooks/..."
dotnet run --project src/YtArchiver -- config set discord_enabled true
dotnet run --project src/YtArchiver -- discord test

# 6. OS 자동 실행 스케줄 (systemd / cron / windows)
dotnet run --project src/YtArchiver -- schedule systemd --interval daily --install
dotnet run --project src/YtArchiver -- schedule windows --interval daily
```

---

## 경량 스크립트 단독 사용

```bash
# Linux / macOS
./scripts/yt-archive.sh https://www.youtube.com/@handle --no-comments --max-res 1080

# Windows PowerShell
.\scripts\yt-archive.ps1 -Url "https://www.youtube.com/@handle" -NoComments -MaxRes 1080
```

---

## 라이선스

이 프로젝트는 [GNU Affero General Public License v3.0 (AGPL-3.0-or-later)](LICENSE)를 따릅니다.  
Copyright (C) 2026 kyulio

- 수정본을 배포하거나 네트워크(웹 서버)로 서비스할 경우 수정된 소스 코드를 AGPLv3로 공개해야 합니다.
- 외부 실행 도구인 `yt-dlp` (The Unlicense)와 `ffmpeg` (LGPL/GPL)는 저장소에 포함되지 않으며, 사용자가 별도로 설치해 런타임에 호출합니다.
