<#
.SYNOPSIS
    Fetch the ffmpeg SHARED build required by the FFME video preview (T-019).

.DESCRIPTION
    FFME.Windows 7.0.361-beta.1 binds to FFmpeg.AutoGen 7.0.0, i.e. the ffmpeg 7.x
    ABI (avcodec-61 / avformat-61 / avutil-59 / ...). It does NOT ship the native
    libraries. This script downloads one named ffmpeg 7.1 SHARED win64 build, refuses
    it unless its SHA-256 is the one named with it, and lays the required DLLs +
    ffmpeg.exe / ffprobe.exe FLAT into the repo-local  ffmpeg-shared/  folder (T-417).

    The build and its hash are in  packaging/ffmpeg-pin.txt . Beside the binaries it
    writes  ffmpeg-build.txt : the address, the archive's SHA-256 and each file's.
    package.ps1 checks the folder against it and puts it into the package.

    These binaries are gitignored (see root .gitignore). Every dev / CI box that
    wants to run the FFME preview must run this script once.

    App startup (src/App/App.xaml.cs) points Unosquare.FFME.Library.FFmpegDirectory
    at this folder (in dev) so FFME can P/Invoke-load the shared libs.

.PARAMETER Url
    Another build than the pinned one (an LGPL one, say). Needs -Sha256.

.PARAMETER Sha256
    The SHA-256 of the file at -Url, from its publisher.

.PARAMETER Dest
    The folder to fill. package.ps1 takes a build other than the pinned one only from
    a folder it is given with -FfmpegSource.

.NOTES
    Source : https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases (n7.1 gpl shared)
    Moving the pin: docs/operations/DEV.md.
#>
[CmdletBinding()]
param(
    [string] $Url,
    [string] $Sha256,
    [string] $Dest
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"   # Windows PowerShell's progress bar slows a large download many times over.

# Not a parameter default: Windows PowerShell leaves $PSScriptRoot empty there when the script is run with -File.
$shared = Join-Path (Split-Path -Parent $PSScriptRoot) "ffmpeg-shared"
if (-not $Dest) { $Dest = $shared }

# .NET, not Get-FileHash: Windows PowerShell started from under PowerShell 7 inherits a module path it cannot load that from.
function Get-Sha256 {
    param([string] $Path)
    $stream = [System.IO.File]::OpenRead($Path)
    try { return -join ([System.Security.Cryptography.SHA256]::Create().ComputeHash($stream) | ForEach-Object { $_.ToString("x2") }) }
    finally { $stream.Dispose() }
}

if (-not $Url) {
    if ($Sha256) { throw "-Sha256 goes with -Url. For the pinned build pass neither." }
    $pin = @{}
    foreach ($line in Get-Content (Join-Path $PSScriptRoot "ffmpeg-pin.txt")) {
        if ($line -match '^(url|sha256)=(.+)$') { $pin[$Matches[1]] = $Matches[2].Trim() }
    }
    $Url = $pin['url']
    $Sha256 = $pin['sha256']
    if (-not $Url) { throw "packaging/ffmpeg-pin.txt names no url." }
}
if ($Sha256 -notmatch '^[0-9a-fA-F]{64}$') {
    throw "No SHA-256 for $Url. A build is unpacked only when its hash is known: pass -Sha256 with -Url."
}
$Sha256 = $Sha256.ToLowerInvariant()

$Dest = [System.IO.Path]::GetFullPath($Dest)
Write-Host "Fetching ffmpeg SHARED build (ffmpeg 7.x, for FFME preview)..."
Write-Host "  URL : $Url"
Write-Host "  Dest: $Dest"

$tmp    = New-Item -ItemType Directory -Path ([System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), [System.Guid]::NewGuid().ToString()))
$zip    = Join-Path $tmp "ffmpeg-shared.zip"

try {
    Invoke-WebRequest -Uri $Url -OutFile $zip -UseBasicParsing

    # Checked before it is unpacked: nothing from a file that differs reaches the disk beside the app.
    $actual = Get-Sha256 $zip
    if ($actual -ne $Sha256) {
        throw "SHA-256 mismatch for $Url : expected $Sha256, got $actual. Nothing was unpacked and $Dest was not changed."
    }

    Expand-Archive -Path $zip -DestinationPath $tmp -Force

    $bin = Get-ChildItem -Path $tmp -Directory -Recurse |
           Where-Object { $_.Name -eq "bin" } |
           Select-Object -First 1
    if (-not $bin) { throw "Could not find bin/ folder inside the extracted archive." }

    # The shared DLLs plus ffmpeg.exe / ffprobe.exe.
    $files = @(Get-ChildItem -Path $bin.FullName -Filter *.dll -File)
    if (-not ($files | Where-Object { $_.Name -like "avcodec-*.dll" })) {
        throw "avcodec-*.dll is not in the archive - the FFME preview would not load."
    }
    foreach ($exe in @("ffmpeg.exe", "ffprobe.exe")) {
        $src = Join-Path $bin.FullName $exe
        if (-not (Test-Path $src)) { throw "$exe is not in the archive." }
        $files += Get-Item $src
    }

    New-Item -ItemType Directory -Path $Dest -Force | Out-Null

    # Files of the build before go: another build may not have them, and package.ps1 takes every DLL here. That is
    # every DLL in ffmpeg-shared/, which is this script's own folder, and in another folder only those the record lists.
    $record = Join-Path $Dest "ffmpeg-build.txt"
    $old = @($files | ForEach-Object { $_.Name })
    if (Test-Path $record) {
        $old += @(Get-Content $record | ForEach-Object { if ($_ -match '^file=[0-9a-f]{64}  (.+)$') { [System.IO.Path]::GetFileName($Matches[1]) } })
    }
    if ($Dest -eq [System.IO.Path]::GetFullPath($shared)) {
        $old += @(Get-ChildItem -Path $Dest -Filter *.dll -File | ForEach-Object { $_.Name })
    }
    $old = @($old | Sort-Object -Unique | ForEach-Object { Join-Path $Dest $_ } | Where-Object { Test-Path $_ })

    # Nothing is touched while one of them is in use (the app is open), so a working folder stays whole.
    foreach ($path in $old) {
        try { [System.IO.File]::Open($path, "Open", "ReadWrite", "None").Dispose() }
        catch { throw "$path is in use or cannot be written. Close the app and anything running ffmpeg, then fetch again. Nothing was changed." }
    }

    # The record goes first and the new one is written last, so a copy that stops halfway leaves none.
    if (Test-Path $record) { Remove-Item $record -Force }
    foreach ($path in $old) { Remove-Item $path -Force }

    $lines = @(
        "# The FFmpeg build in this folder, as fetched: the release file, its SHA-256, and each file's.",
        "url=$Url",
        "sha256=$Sha256")
    foreach ($file in $files) {
        Copy-Item $file.FullName -Destination $Dest -Force
        $lines += "file=" + (Get-Sha256 $file.FullName) + "  " + $file.Name
    }
    Set-Content -Path $record -Value $lines -Encoding ascii

    Write-Host ""
    Write-Host "Done. $Dest now contains:"
    Get-ChildItem -Path $Dest | Select-Object -ExpandProperty Name | ForEach-Object { Write-Host "  $_" }
    Write-Host ""
    Write-Host "These files are gitignored and MUST NOT be committed."
}
finally {
    Remove-Item -Path $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
