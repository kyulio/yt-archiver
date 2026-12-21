<#
.SYNOPSIS
  yt-archive.ps1 - Lightweight standalone Windows PowerShell channel archiver using yt-dlp.
.EXAMPLE
  .\scripts\yt-archive.ps1 -Url "https://www.youtube.com/@handle" -NoComments -MaxRes 1080 -CookiesBrowser chrome
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Url,

    [string]$Id = "",
    [string]$ArchiveDir = (Join-Path (Split-Path -Parent $PSScriptRoot) "archives"),
    [string]$YtDlp = "yt-dlp",

    [switch]$NoVideo,
    [switch]$AudioOnly,
    [int]$MaxRes = 0,
    [string]$MergeFormat = "mkv",
    [switch]$NoMetadata,
    [switch]$NoThumbnail,
    [switch]$EmbedThumbnail,
    [switch]$NoSubs,
    [switch]$NoAutoSubs,
    [string]$SubLangs = "ko,en",
    [string]$SubFormat = "srt/best",
    [switch]$EmbedSubs,
    [switch]$NoComments,
    [switch]$NoLiveChat,
    [switch]$FlatFolder,

    [int]$SleepMin = 3,
    [int]$SleepMax = 8,
    [int]$SleepReq = 1,
    [int]$SleepSubs = 2,
    [string]$LimitRate = "",
    [int]$Retries = 10,
    [int]$WrapperRetries = 2,
    [int]$WrapperDelay = 30,

    [string]$CookiesBrowser = "",
    [string]$CookiesFile = "",
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"

if (-not (Get-Command $YtDlp -ErrorAction SilentlyContinue)) {
    Write-Error "'$YtDlp' not found. Install with: winget install yt-dlp.yt-dlp Gyan.FFmpeg"
    exit 127
}

if ([string]::IsNullOrWhiteSpace($Id)) {
    if ($Url -match '/@([^/?#]+)') {
        $raw = $Matches[1]
    } else {
        $raw = ($Url.Split('?')[0].TrimEnd('/') -split '/')[-1]
    }
    $Id = ($raw.ToLowerInvariant() -replace '[^a-z0-9_-]', '-' -replace '-+', '-').Trim('-', '_')
    if ([string]::IsNullOrWhiteSpace($Id)) {
        $Id = "channel-$([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())"
    }
}

$targetDir = Join-Path $ArchiveDir $Id
New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
$archiveFile = Join-Path $targetDir "archive.txt"

$tplDir = "%(upload_date>%Y-%m-%d)s - %(title).120B [%(id)s]"
$tplFile = "%(upload_date>%Y-%m-%d)s - %(title).120B [%(id)s].%(ext)s"

$argsList = [System.Collections.Generic.List[string]]::new()
$argsList.AddRange([string[]]@(
    "--newline", "--ignore-errors", "--no-overwrites", "--continue",
    "--download-archive", $archiveFile,
    "-P", $targetDir,
    "-o", "$tplDir/$tplFile"
))

if (-not $FlatFolder) {
    $argsList.AddRange([string[]]@(
        "-o", "subtitle:$tplDir/subtitles/$tplFile",
        "-o", "thumbnail:$tplDir/thumbnails/$tplFile",
        "-o", "infojson:$tplDir/metadata/$tplFile",
        "-o", "description:$tplDir/metadata/$tplFile",
        "-o", "pl_infojson:metadata/%(title).120B [%(id)s].%(ext)s",
        "-o", "pl_description:metadata/%(title).120B [%(id)s].%(ext)s",
        "-o", "pl_thumbnail:thumbnails/%(title).120B [%(id)s].%(ext)s"
    ))
}

if ($NoVideo) {
    $argsList.Add("--skip-download")
} elseif ($AudioOnly) {
    $argsList.AddRange([string[]]@("-x", "--audio-format", "opus", "--audio-quality", "0"))
} else {
    if ($MaxRes -gt 0) {
        $argsList.AddRange([string[]]@("-f", "bestvideo[height<=$MaxRes]+bestaudio/best[height<=$MaxRes]/best"))
    } else {
        $argsList.AddRange([string[]]@("-f", "bestvideo+bestaudio/best"))
    }
    $argsList.AddRange([string[]]@("--merge-output-format", $MergeFormat, "--embed-chapters"))
}

if (-not $NoMetadata) {
    $argsList.AddRange([string[]]@("--write-info-json", "--write-description"))
}
if (-not $NoThumbnail) {
    $argsList.AddRange([string[]]@("--write-thumbnail", "--convert-thumbnails", "jpg"))
}
if (-not $NoVideo -and $EmbedThumbnail) { $argsList.Add("--embed-thumbnail") }
if (-not $NoVideo) { $argsList.Add("--embed-metadata") }

$wantSubs = -not $NoSubs
$wantAuto = (-not $NoSubs) -and (-not $NoAutoSubs)
$wantChat = -not $NoLiveChat

if ($wantSubs -or $wantChat) { $argsList.Add("--write-subs") }
if ($wantAuto) { $argsList.Add("--write-auto-subs") }
if ($wantSubs -or $wantAuto -or $wantChat) {
    $langs = if ($wantSubs -or $wantAuto) { $SubLangs.Trim() } else { "" }
    if ($langs -ieq "all") {
        $langs = if ($wantChat) { "all" } else { "all,-live_chat" }
    } elseif ($wantChat -and ($langs -notlike "*live_chat*")) {
        $langs = if ($langs) { "$langs,live_chat" } else { "live_chat" }
    }
    $argsList.AddRange([string[]]@("--sub-langs", $langs))
    if ($wantSubs -or $wantAuto) { $argsList.AddRange([string[]]@("--sub-format", $SubFormat)) }
    if (-not $NoVideo -and -not $AudioOnly -and $EmbedSubs -and ($wantSubs -or $wantAuto)) {
        $argsList.Add("--embed-subs")
    }
}

if (-not $NoComments) { $argsList.Add("--write-comments") }

if ($SleepMin -gt 0) {
    $argsList.AddRange([string[]]@("--sleep-interval", "$SleepMin"))
    if ($SleepMax -gt $SleepMin) { $argsList.AddRange([string[]]@("--max-sleep-interval", "$SleepMax")) }
}
if ($SleepReq -gt 0) { $argsList.AddRange([string[]]@("--sleep-requests", "$SleepReq")) }
if ($SleepSubs -gt 0 -and ($wantSubs -or $wantAuto -or $wantChat)) { $argsList.AddRange([string[]]@("--sleep-subtitles", "$SleepSubs")) }
if ($LimitRate) { $argsList.AddRange([string[]]@("--limit-rate", $LimitRate)) }
$argsList.AddRange([string[]]@("--retries", "$Retries", "--fragment-retries", "$Retries", "--extractor-retries", "3"))

if ($CookiesBrowser) { $argsList.AddRange([string[]]@("--cookies-from-browser", $CookiesBrowser)) }
if ($CookiesFile) { $argsList.AddRange([string[]]@("--cookies", $CookiesFile)) }
if ($DryRun) { $argsList.Add("--simulate") }

$argsList.Add("--")
$argsList.Add($Url)

$maxAttempts = 1 + $WrapperRetries
for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
    Write-Host "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] Archiving '$Id' (attempt $attempt/$maxAttempts)"
    & $YtDlp @argsList
    if ($LASTEXITCODE -eq 0) {
        Write-Host "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] Done: $Id"
        exit 0
    }
    if ($attempt -lt $maxAttempts) {
        Write-Warning "Failed (exit $LASTEXITCODE). Retrying in ${WrapperDelay}s..."
        Start-Sleep -Seconds $WrapperDelay
    } else {
        exit $LASTEXITCODE
    }
}
