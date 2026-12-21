#!/usr/bin/env bash
# yt-archive.sh - Lightweight standalone Bash channel archiver using yt-dlp
# Supports all archive items with toggles, incremental archive, rate limiting, retries, and cookies.
set -euo pipefail

ARCHIVE_DIR="${ARCHIVE_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/archives}"
YT_DLP="${YT_DLP:-yt-dlp}"

# Archive item toggles (1=on, 0=off)
DOWNLOAD_VIDEO=1
AUDIO_ONLY=0
MAX_RES=0
MERGE_FORMAT="mkv"
WRITE_METADATA=1
WRITE_THUMBNAIL=1
EMBED_THUMBNAIL=0
EMBED_METADATA=1
WRITE_SUBS=1
WRITE_AUTO_SUBS=1
SUB_LANGS="ko,en"
SUB_FORMAT="srt/best"
EMBED_SUBS=0
WRITE_COMMENTS=1
LIVE_CHAT=1
ORGANIZE_SUBFOLDERS=1

# Rate limiting & retries
SLEEP_MIN=3
SLEEP_MAX=8
SLEEP_REQ=1
SLEEP_SUBS=2
LIMIT_RATE=""
RETRIES=10
WRAPPER_RETRIES=2
WRAPPER_DELAY=30

# Auth
COOKIES_BROWSER=""
COOKIES_FILE=""

CHANNEL_ID=""
DRY_RUN=0
URL=""
EXTRA_ARGS=()

usage() {
  cat <<'EOF'
Usage: yt-archive.sh <channel_url> [options]

Options:
  --id <slug>              Channel folder ID (default: derived from URL)
  --dir <path>             Base archive directory
  --no-video               Metadata/subs/comments only (--skip-download)
  --audio-only             Extract audio only (opus)
  --max-res <height>       Cap video height (e.g. 1080; 0=best)
  --merge-format <fmt>     Container format (mkv|mp4|webm, default: mkv)
  --no-metadata            Skip .info.json and .description
  --no-thumbnail           Skip thumbnail download
  --embed-thumbnail        Embed thumbnail into media
  --no-subs                Skip subtitles (and auto-subs)
  --no-auto-subs           Skip auto-generated subtitles
  --sub-langs <langs>      Subtitle languages (default: ko,en; use 'all' for all)
  --embed-subs             Embed subtitles into video
  --no-comments            Skip comments
  --no-live-chat           Skip live chat replay
  --flat-folder            Save media/subs/metadata/thumbs in one flat video folder
  --cookies-browser <name> Load cookies from browser (firefox, chrome, chromium, brave...)
  --cookies-file <path>    Load cookies from Netscape cookies.txt
  --limit-rate <rate>      Bandwidth limit (e.g. 5M)
  --sleep <sec>            Min sleep interval between videos (default: 3)
  --max-sleep <sec>        Max sleep interval between videos (default: 8)
  --dry-run                Simulate without downloading
  --                       Pass remaining args directly to yt-dlp
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    -h|--help) usage; exit 0 ;;
    --id) CHANNEL_ID="$2"; shift 2 ;;
    --dir) ARCHIVE_DIR="$2"; shift 2 ;;
    --no-video) DOWNLOAD_VIDEO=0; shift ;;
    --audio-only) AUDIO_ONLY=1; shift ;;
    --max-res) MAX_RES="$2"; shift 2 ;;
    --merge-format) MERGE_FORMAT="$2"; shift 2 ;;
    --no-metadata) WRITE_METADATA=0; shift ;;
    --no-thumbnail) WRITE_THUMBNAIL=0; shift ;;
    --embed-thumbnail) EMBED_THUMBNAIL=1; shift ;;
    --no-subs) WRITE_SUBS=0; WRITE_AUTO_SUBS=0; shift ;;
    --no-auto-subs) WRITE_AUTO_SUBS=0; shift ;;
    --sub-langs) SUB_LANGS="$2"; shift 2 ;;
    --embed-subs) EMBED_SUBS=1; shift ;;
    --no-comments) WRITE_COMMENTS=0; shift ;;
    --no-live-chat) LIVE_CHAT=0; shift ;;
    --flat-folder) ORGANIZE_SUBFOLDERS=0; shift ;;
    --cookies-browser) COOKIES_BROWSER="$2"; shift 2 ;;
    --cookies-file) COOKIES_FILE="$2"; shift 2 ;;
    --limit-rate) LIMIT_RATE="$2"; shift 2 ;;
    --sleep) SLEEP_MIN="$2"; shift 2 ;;
    --max-sleep) SLEEP_MAX="$2"; shift 2 ;;
    --dry-run) DRY_RUN=1; shift ;;
    --) shift; EXTRA_ARGS+=("$@"); break ;;
    http://*|https://*) URL="$1"; shift ;;
    *) echo "Unknown option: $1" >&2; usage; exit 1 ;;
  esac
done

if [[ -z "$URL" ]]; then
  echo "Error: channel URL is required." >&2
  usage
  exit 1
fi

if ! command -v "$YT_DLP" >/dev/null 2>&1; then
  echo "Error: '$YT_DLP' not found. Install it with: sudo pacman -S yt-dlp" >&2
  exit 127
fi

if [[ -z "$CHANNEL_ID" ]]; then
  if [[ "$URL" =~ /@([^/?]+) ]]; then
    CHANNEL_ID="${BASH_REMATCH[1]}"
  else
    CHANNEL_ID="$(basename "${URL%%\?*}")"
  fi
  CHANNEL_ID="$(echo "$CHANNEL_ID" | tr '[:upper:]' '[:lower:]' | sed 's/[^a-z0-9_-]/-/g; s/--*/-/g; s/^-//; s/-$//')"
  [[ -z "$CHANNEL_ID" ]] && CHANNEL_ID="channel-$(date +%s)"
fi

TARGET_DIR="${ARCHIVE_DIR}/${CHANNEL_ID}"
mkdir -p "$TARGET_DIR"

TPL_DIR="%(upload_date>%Y-%m-%d)s - %(title).120B [%(id)s]"
TPL_FILE="%(upload_date>%Y-%m-%d)s - %(title).120B [%(id)s].%(ext)s"

ARGS=(
  --newline
  --ignore-errors
  --no-overwrites
  --continue
  --download-archive "${TARGET_DIR}/archive.txt"
  -P "$TARGET_DIR"
  -o "${TPL_DIR}/${TPL_FILE}"
)

if [[ "$ORGANIZE_SUBFOLDERS" -eq 1 ]]; then
  ARGS+=(
    -o "subtitle:${TPL_DIR}/subtitles/${TPL_FILE}"
    -o "thumbnail:${TPL_DIR}/thumbnails/${TPL_FILE}"
    -o "infojson:${TPL_DIR}/metadata/${TPL_FILE}"
    -o "description:${TPL_DIR}/metadata/${TPL_FILE}"
    -o "pl_infojson:metadata/%(title).120B [%(id)s].%(ext)s"
    -o "pl_description:metadata/%(title).120B [%(id)s].%(ext)s"
    -o "pl_thumbnail:thumbnails/%(title).120B [%(id)s].%(ext)s"
  )
fi

if [[ "$DOWNLOAD_VIDEO" -eq 0 ]]; then
  ARGS+=(--skip-download)
elif [[ "$AUDIO_ONLY" -eq 1 ]]; then
  ARGS+=(-x --audio-format opus --audio-quality 0)
else
  if [[ "$MAX_RES" -gt 0 ]]; then
    ARGS+=(-f "bestvideo[height<=${MAX_RES}]+bestaudio/best[height<=${MAX_RES}]/best")
  else
    ARGS+=(-f "bestvideo+bestaudio/best")
  fi
  ARGS+=(--merge-output-format "$MERGE_FORMAT" --embed-chapters)
fi

if [[ "$WRITE_METADATA" -eq 1 ]]; then
  ARGS+=(--write-info-json --write-description)
fi
if [[ "$WRITE_THUMBNAIL" -eq 1 ]]; then
  ARGS+=(--write-thumbnail --convert-thumbnails jpg)
fi
if [[ "$DOWNLOAD_VIDEO" -eq 1 && "$EMBED_THUMBNAIL" -eq 1 ]]; then
  ARGS+=(--embed-thumbnail)
fi
if [[ "$DOWNLOAD_VIDEO" -eq 1 && "$EMBED_METADATA" -eq 1 ]]; then
  ARGS+=(--embed-metadata)
fi

EFFECTIVE_SUBS=""
if [[ "$WRITE_SUBS" -eq 1 || "$WRITE_AUTO_SUBS" -eq 1 ]]; then
  EFFECTIVE_SUBS="$SUB_LANGS"
fi
if [[ "${EFFECTIVE_SUBS,,}" == "all" ]]; then
  ARGS+=(--write-subs)
  if [[ "$LIVE_CHAT" -eq 1 ]]; then
    EFFECTIVE_SUBS="all"
  else
    EFFECTIVE_SUBS="all,-live_chat"
  fi
elif [[ "$LIVE_CHAT" -eq 1 ]]; then
  ARGS+=(--write-subs)
  if [[ -n "$EFFECTIVE_SUBS" ]]; then
    [[ "$EFFECTIVE_SUBS" != *"live_chat"* ]] && EFFECTIVE_SUBS="${EFFECTIVE_SUBS},live_chat"
  else
    EFFECTIVE_SUBS="live_chat"
  fi
elif [[ "$WRITE_SUBS" -eq 1 ]]; then
  ARGS+=(--write-subs)
fi
[[ "$WRITE_AUTO_SUBS" -eq 1 ]] && ARGS+=(--write-auto-subs)
if [[ -n "$EFFECTIVE_SUBS" ]]; then
  ARGS+=(--sub-langs "$EFFECTIVE_SUBS")
  [[ "$WRITE_SUBS" -eq 1 || "$WRITE_AUTO_SUBS" -eq 1 ]] && ARGS+=(--sub-format "$SUB_FORMAT")
  [[ "$DOWNLOAD_VIDEO" -eq 1 && "$AUDIO_ONLY" -eq 0 && "$EMBED_SUBS" -eq 1 ]] && ARGS+=(--embed-subs)
fi

[[ "$WRITE_COMMENTS" -eq 1 ]] && ARGS+=(--write-comments)

if [[ "$SLEEP_MIN" -gt 0 ]]; then
  ARGS+=(--sleep-interval "$SLEEP_MIN")
  [[ "$SLEEP_MAX" -gt "$SLEEP_MIN" ]] && ARGS+=(--max-sleep-interval "$SLEEP_MAX")
fi
[[ "$SLEEP_REQ" -gt 0 ]] && ARGS+=(--sleep-requests "$SLEEP_REQ")
[[ "$SLEEP_SUBS" -gt 0 && -n "$EFFECTIVE_SUBS" ]] && ARGS+=(--sleep-subtitles "$SLEEP_SUBS")
[[ -n "$LIMIT_RATE" ]] && ARGS+=(--limit-rate "$LIMIT_RATE")
ARGS+=(--retries "$RETRIES" --fragment-retries "$RETRIES" --extractor-retries 3)

[[ -n "$COOKIES_BROWSER" ]] && ARGS+=(--cookies-from-browser "$COOKIES_BROWSER")
[[ -n "$COOKIES_FILE" ]] && ARGS+=(--cookies "$COOKIES_FILE")
[[ "$DRY_RUN" -eq 1 ]] && ARGS+=(--simulate)
[[ ${#EXTRA_ARGS[@]} -gt 0 ]] && ARGS+=("${EXTRA_ARGS[@]}")

ARGS+=(-- "$URL")

MAX_ATTEMPTS=$((1 + WRAPPER_RETRIES))
for (( attempt=1; attempt<=MAX_ATTEMPTS; attempt++ )); do
  echo "[$(date '+%F %T')] Archiving '${CHANNEL_ID}' (attempt ${attempt}/${MAX_ATTEMPTS})"
  if "$YT_DLP" "${ARGS[@]}"; then
    echo "[$(date '+%F %T')] Done: ${CHANNEL_ID}"
    exit 0
  fi
  rc=$?
  if (( attempt < MAX_ATTEMPTS )); then
    echo "[$(date '+%F %T')] Failed (exit $rc). Retrying in ${WRAPPER_DELAY}s..." >&2
    sleep "$WRAPPER_DELAY"
  else
    exit "$rc"
  fi
done
