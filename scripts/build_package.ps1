# Build and Package Script for LocalClip (Windows x64)
# The CI-only -SkipNativeBuild switch requires a previously compiled owned host.
param([switch]$SkipNativeBuild)

$ErrorActionPreference = "Stop"

$RootDir = (Get-Item $PSScriptRoot).Parent.FullName
. (Join-Path $PSScriptRoot 'FlickPackageStaging.ps1')
$DistDir = Join-Path $RootDir "dist"
$PackageName = "Flick-v1.1.0-win-x64"
$PackageDir = Join-Path $DistDir $PackageName
$ZipPath = Join-Path $DistDir "$PackageName.zip"

Write-Host "=== Step 1: Cleaning previous build and dist artifacts ===" -ForegroundColor Cyan
if (Test-Path $PackageDir) { Remove-Item -Recurse -Force $PackageDir }
if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
New-Item -ItemType Directory -Path $PackageDir -Force | Out-Null

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw "dotnet SDK not found on PATH" }
if (-not $SkipNativeBuild -and -not (Get-Command g++ -ErrorAction SilentlyContinue)) {
    throw "MinGW-w64 g++ not found on PATH"
}
if (-not $SkipNativeBuild -and -not (Get-Command windres -ErrorAction SilentlyContinue)) {
    throw "MinGW-w64 windres is required for the capture worker's product/version metadata"
}
if (-not (Test-Path (Join-Path $RootDir "tools\\obs\\runtime\\bin\\64bit\\obs.dll"))) { throw "Missing pinned OBS runtime. Run scripts/setup_tools.ps1." }
if (-not (Test-Path (Join-Path $RootDir "tools\\ffmpeg\\ffmpeg.exe"))) { throw "Missing FFmpeg runtime. Run scripts/setup_tools.ps1." }
& (Join-Path $PSScriptRoot "check_ffmpeg_runtime.ps1") -RuntimeRoot (Join-Path $RootDir "tools\ffmpeg")
& (Join-Path $PSScriptRoot "check_obs_runtime.ps1") -RuntimeRoot (Join-Path $RootDir "tools\obs\runtime")

Write-Host "=== Step 2: Compiling Native CaptureHost (C++ MinGW) ===" -ForegroundColor Cyan
$HostSrc = Join-Path $RootDir "src\LocalClip.CaptureHost\main.cpp"
$HostOut = Join-Path $RootDir "tools\obs\runtime\bin\64bit\LocalClip.CaptureHost.exe"
$ObsInc = Join-Path $RootDir "tools\obs\include\libobs"
$HostInc = Join-Path $RootDir "src\LocalClip.CaptureHost"
$ObsBin = Join-Path $RootDir "tools\obs\runtime\bin\64bit"

if (-not $SkipNativeBuild) {
    $ResourceOut = Join-Path $DistDir "capture-version.o"
    windres -I "$HostInc" (Join-Path $HostInc "nativeversion.rc") -O coff -o "$ResourceOut"
    if ($LASTEXITCODE -ne 0) { throw "Failed to compile native capture product/version resources" }
    g++ -O2 -std=c++17 -static-libgcc -static-libstdc++ `
        -I "$ObsInc" -I "$HostInc" "$HostSrc" "$ResourceOut" `
        -L "$ObsBin" "-Wl,-Bstatic,--whole-archive" -lwinpthread "-Wl,--no-whole-archive,-Bdynamic" -lobs -ldwmapi -lole32 `
        -o "$HostOut"
    if ($LASTEXITCODE -ne 0) { throw "Failed to compile LocalClip.CaptureHost.exe" }
    Write-Host "CaptureHost compiled successfully to: $HostOut" -ForegroundColor Green
}
else {
    if (-not (Test-Path -LiteralPath $HostOut -PathType Leaf)) {
        throw "CI requested -SkipNativeBuild but verified host binary is missing: $HostOut"
    }
    Write-Host "Using capture host prebuilt and verified by dedicated MSYS2 compilation step." -ForegroundColor Yellow
}

Write-Host "=== Step 3: Publishing WPF Application (Release win-x64) ===" -ForegroundColor Cyan
$AppCsproj = Join-Path $RootDir "src\LocalClip.App\LocalClip.App.csproj"
$publishStage = New-FlickPublishStage $DistDir
try {
    dotnet publish "$AppCsproj" -c Release -r win-x64 --self-contained true -o $publishStage.Path --nologo
    if ($LASTEXITCODE -ne 0) { throw "Dotnet publish failed" }
    Write-Host "=== Step 4: Assembling Portable Package ===" -ForegroundColor Cyan
    Copy-FlickPublishedApplication $publishStage $PackageDir
}
finally { Remove-FlickPublishStage $publishStage }

# Create Tools directory structure
$ToolsDest = Join-Path $PackageDir "tools"
New-Item -ItemType Directory -Path (Join-Path $ToolsDest "ffmpeg") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $ToolsDest "obs") -Force | Out-Null

# Copy FFmpeg tools
Copy-Item (Join-Path $RootDir "tools\ffmpeg\ffmpeg.exe") (Join-Path $ToolsDest "ffmpeg\") -Force
Copy-Item (Join-Path $RootDir "tools\ffmpeg\ffprobe.exe") (Join-Path $ToolsDest "ffmpeg\") -Force
Copy-Item (Join-Path $RootDir "tools\ffmpeg\UPSTREAM-LICENSE.txt") (Join-Path $ToolsDest "ffmpeg\") -Force
Copy-Item (Join-Path $RootDir "tools\ffmpeg\UPSTREAM-README.txt") (Join-Path $ToolsDest "ffmpeg\") -Force
& (Join-Path $PSScriptRoot "check_ffmpeg_runtime.ps1") -RuntimeRoot (Join-Path $ToolsDest "ffmpeg")

# Copy OBS runtime
Copy-Item (Join-Path $RootDir "tools\obs\runtime") (Join-Path $ToolsDest "obs\") -Recurse -Force
& (Join-Path $PSScriptRoot "check_obs_runtime.ps1") -RuntimeRoot (Join-Path $ToolsDest "obs\runtime")
& (Join-Path $PSScriptRoot "check_capture_host_runtime.ps1") `
    -HostPath (Join-Path $PackageDir "tools\obs\runtime\bin\64bit\LocalClip.CaptureHost.exe") `
    -EvidencePath (Join-Path $DistDir "capture-runtime/portable.json")

# Copy Licenses & Legal Notices
Copy-Item (Join-Path $RootDir "LICENSE") $PackageDir -Force
Copy-Item (Join-Path $RootDir "LICENSE-NOTICE.md") $PackageDir -Force
Copy-Item (Join-Path $RootDir "THIRD-PARTY-NOTICES.md") $PackageDir -Force
Copy-Item (Join-Path $RootDir "docs") (Join-Path $PackageDir "docs") -Recurse -Force

# The former installer copied binaries into %LOCALAPPDATA%\LocalClip and
# its uninstaller deleted that whole directory (including user metadata).
# Do not embed those unsafe scripts. Use the conventional Inno Setup wizard
# via scripts/build_installer.ps1; this portable ZIP also runs without setup.
$BrandIco = Join-Path $RootDir "src\LocalClip.App\Assets\Brand\Flick.ico"
if (-not (Test-Path -LiteralPath $BrandIco -PathType Leaf)) {
    throw "Flick branded icon missing after WPF publish"
}
Copy-Item -LiteralPath $BrandIco -Destination (Join-Path $DistDir "Flick.ico") -Force
if (-not (Test-Path -LiteralPath (Join-Path $PackageDir "Flick.exe"))) {
    throw "Expected Flick.exe not found in published portable package"
}

# Generate User Readme
$Readme = @'
# Flick 1.1.0 Preview 1 — UNSIGNED

This Windows x64 preview is the Flick 1.1 redesign: one window with a clip shelf, a new editor, Rewind, instant-apply Settings and one-gesture sharing. Recordings, the library and existing settings are retained. Exact-source package and installer checks are required before publication; physical gameplay acceptance remains separate.

## Start and save a replay

1. Keep every bundled OBS, FFmpeg and .NET file together. Run Flick.exe for portable use, or use the matching Flick-Setup.exe for a per-user installation.
2. On first run, a short setup card shows what Flick records, your save shortcut and an optional switch to start replay automatically when you launch a game. Replay is off when you open Flick normally. Click the status pill or press Ctrl+Shift+F9 to start replay, then Save clip or Ctrl+Shift+F8 once the buffer is ready.
3. A save is successful only after its original MKV is validated and indexed; a toast then offers Copy for Discord and Open. A failed save shows a toast and plays a distinct sound. Recording health in the pill menu shows the actual encoder, buffer and source.
4. Keep replay ready in the background (Settings > General) starts only the saved, currently available source when Flick launches into the tray.

## Optional automatic game replay

Zero-setup game detection and automatic replay are opt-in: offered in first-run setup and off for upgraded installs (approved-game users see a one-time offer). When on, Flick recognises games from its built-in list or from Steam, Epic, Riot, Battle.net, EA, Ubisoft and Xbox / Game Pass library folders, checking only the foreground window every 3 seconds; replay starts with the game and stops when it exits. Settings > Games lets you ignore a game, add one Flick missed and keep per-game quality, length and microphone settings. Stopping replay pauses automatic replay; starting it resumes.

## Audio

With a detected game, Record game audio separately (Settings > Audio, on by default) records the game on its own track and a running voice-chat app (Discord, TeamSpeak, Mumble and similar) on the Voice track; music players, browsers and other apps are not captured in that mode. Turn it off to use System audio or explicitly selected Game/Voice apps. An unavailable process refuses or stops capture instead of silently substituting system audio. Microphone capture remains an independent, explicit opt-in. Game/Voice tracks do not identify individual people or prove endpoint isolation; physical app/Discord/endpoint acceptance remains pending.

## Shelf, editor and Rewind

Clips are named after the game when known and grouped by day, with chips for All, Favorites and each game, search, sort, quick look on Space and hover-scrub previews made only while the PC is idle. Ctrl- or Shift-select clips to favorite, export or delete them; deletes wait behind a 6-second Undo.

The editor trims on a filmstrip timeline with loop selection, J/K/L scrubbing, frame step, 0.5x/2x preview, markers, per-track mute and gain, Save frame as PNG and Enter to export and copy. Trim and audio settings affect derived copies only; originals are never changed. Rewind opens the live buffer in the editor so you can keep part of it as a clip or discard it with Undo.

## Prepare a real file to share

Drag a card into Discord, press Ctrl+C on a card, or click Copy for Discord on the toast. Flick prepares a size-capped H.264/AAC MP4 (Original, 9:16 or 1:1 with bars, or 9:16 Fill crop) ahead of time while idle. Copy and drag provide a Windows file attachment; they do not upload or paste a URL. Flick never sends a message by itself. Optional webhook posting requires a configured destination and explicit confirmation. AMD and Intel hardware-encoder export and stream-copy export are untested on real hardware.

## Settings, storage, updates and removal

Settings apply as you change them. Settings, the library index and bounded local diagnostics live separately from installed binaries under LocalAppData/LocalClip. Original/imported videos and exports stay in their selected folders. Settings > Storage shows disk use; an optional storage limit moves the oldest clips to the Recycle Bin, never favorites or imported clips. Local capture/edit/export requires no account, and there are no automatic uploads.

Installed copies can check Settings > General > Software Updates; updates are available only after a matching verified release is published. Portable copies require quitting Flick before replacing the extracted app folder.

Use Settings > About > Uninstall Flick or Windows Installed Apps to remove the program. Silent uninstall preserves user data. The interactive uninstaller separately asks whether to remove app-owned preferences and the library index. Recordings, exports and imported files are kept. Do not use historical LocalClip uninstall scripts.

## Requirements and qualification limits

Targets Windows 11 x64 with working Direct3D11 graphics, current drivers and the Microsoft Visual C++ v14 x64 runtime. Selected-app audio uses the documented process-loopback API floor of Windows build 20348, and still requires successful attachment. Available NVIDIA/AMD/Intel H.264 encoders are attempted; optional x264 fallback is capped at 1280x720 and 30 fps and can increase CPU use or reduce gameplay performance.

GPU/hybrid setups, hotkeys during games, actual audio isolation, Discord transfer, default-device changes, high-DPI interaction and endurance/performance are not universally qualified. No leak-free, zero-impact or all-GPU claim is made.

This preview has no trusted publisher signature. Windows Smart App Control may block it. Checksums verify transfer consistency, not publisher trust; keep Windows security protections enabled. SignPath/trusted signing and Microsoft Store certification remain separate work.

See docs/USER-GUIDE.md. Original Flick source remains GPL-2.0-or-later; bundled components retain their separate notices and obligations.
'@
$Readme | Set-Content (Join-Path $PackageDir "README.md") -Encoding utf8

Write-Host "=== Step 5: Creating Portable ZIP Archive ===" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $PackageDir "*") -DestinationPath $ZipPath -CompressionLevel Optimal -Force
Write-Host "Portable ZIP created at: $ZipPath" -ForegroundColor Green

Write-Host "=== Step 6: Calculating SHA-256 Checksums ===" -ForegroundColor Cyan
$ZipHash = (Get-FileHash -Path $ZipPath -Algorithm SHA256).Hash
$ExeHash = (Get-FileHash -Path (Join-Path $PackageDir "Flick.exe") -Algorithm SHA256).Hash
$HostHash = (Get-FileHash -Path (Join-Path $PackageDir "tools\obs\runtime\bin\64bit\LocalClip.CaptureHost.exe") -Algorithm SHA256).Hash

$ChecksumContent = @"
# Flick v1.1.0 Preview (unsigned Windows x64 redesign candidate) SHA-256 Checksums
$ZipHash  Flick-v1.1.0-win-x64.zip
$ExeHash  Flick.exe
$HostHash  LocalClip.CaptureHost.exe
"@
$ChecksumContent | Set-Content (Join-Path $DistDir "SHA256SUMS.txt") -Encoding utf8
Write-Host "Checksums written to: $(Join-Path $DistDir 'SHA256SUMS.txt')" -ForegroundColor Green
Write-Host "`nAll build and packaging steps completed successfully!" -ForegroundColor Green
