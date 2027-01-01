<#
.SYNOPSIS
    Say which FFmpeg build a folder holds, for the record a package carries (T-417).

.DESCRIPTION
    Reads the ffmpeg-build.txt that fetch-ffmpeg-shared wrote beside the binaries and checks
    every *.dll, ffmpeg.exe and ffprobe.exe in the folder against it. Returns the record's
    lines when the folder is still what was fetched, and otherwise lines that say the build
    is not recorded.

.PARAMETER Source
    The folder package.ps1 takes ffmpeg from.

.PARAMETER RequirePinned
    Throw unless the folder is exactly the build packaging/ffmpeg-pin.txt names.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Source,
    [switch] $RequirePinned
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# .NET, not Get-FileHash: Windows PowerShell started from under PowerShell 7 inherits a module path it cannot load that from.
function Get-Sha256 {
    param([string] $Path)
    $stream = [System.IO.File]::OpenRead($Path)
    try { return -join ([System.Security.Cryptography.SHA256]::Create().ComputeHash($stream) | ForEach-Object { $_.ToString('x2') }) }
    finally { $stream.Dispose() }
}

$record = Join-Path $Source 'ffmpeg-build.txt'
$present = @(Get-ChildItem -Path $Source -File |
    Where-Object { $_.Extension -eq '.dll' -or $_.Name -eq 'ffmpeg.exe' -or $_.Name -eq 'ffprobe.exe' })

$problem = $null
$lines = @()
$fetchedSha = $null
if (-not (Test-Path $record)) {
    $problem = 'it has no ffmpeg-build.txt, so what is in it is not known'
}
else {
    $lines = @(Get-Content $record)
    $fetched = @{}
    foreach ($line in $lines) {
        if ($line -match '^sha256=([0-9a-f]{64})$') { $fetchedSha = $Matches[1] }
        elseif ($line -match '^file=([0-9a-f]{64})  (.+)$') { $fetched[$Matches[2]] = $Matches[1] }
    }

    $differ = @($present |
        Where-Object { $fetched[$_.Name] -ne (Get-Sha256 $_.FullName) } |
        ForEach-Object { $_.Name })
    $differ += @($fetched.Keys | Where-Object { @($present | ForEach-Object { $_.Name }) -notcontains $_ })
    if (-not $fetchedSha -or $differ.Count -gt 0) {
        $problem = "its files are not the ones the fetch put there ($($differ -join ', '))"
    }
}

if ($RequirePinned) {
    $pinnedSha = @(Get-Content (Join-Path $PSScriptRoot 'ffmpeg-pin.txt') |
        ForEach-Object { if ($_ -match '^sha256=([0-9a-fA-F]{64})\s*$') { $Matches[1].ToLowerInvariant() } })
    if (-not $problem -and ($pinnedSha.Count -ne 1 -or $fetchedSha -ne $pinnedSha[0])) {
        $problem = 'it holds another build than packaging/ffmpeg-pin.txt names'
    }
    if ($problem) {
        throw "'$Source' is not the pinned build: $problem. Run packaging/fetch-ffmpeg-shared.ps1 (or .sh)."
    }
}

if ($problem) {
    # No path of this machine goes into a package.
    return @(
        '# The FFmpeg build in this package is not recorded: it was packaged from a folder',
        '# that packaging/fetch-ffmpeg-shared did not fill, or that changed since.')
}

# No path of this machine and no signed address goes into a package: only a plain http(s) one is carried.
return @($lines | ForEach-Object {
    if ($_ -like 'url=*' -and $_ -notmatch '^url=https?://[^/@?#]+(/[^?#]*)?$') { 'url=not recorded (a local or signed address)' }
    else { $_ }
})
