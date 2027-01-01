#Requires -Version 5.1
<#
.SYNOPSIS
    Say which .NET runtime a self-contained publish carries, from its runtimeconfig.json (T-419).

.DESCRIPTION
    A self-contained publish ships the runtime patch of the SDK that built it, so a PC with an older SDK releases
    an older runtime, and the dependency audit does not see it. Writes one line, for example
    "Microsoft.NETCore.App 10.0.16, Microsoft.WindowsDesktop.App 10.0.16". It throws when the file is missing or
    names no included runtime (a framework-dependent build carries none). packaging/package.ps1 prints the line.

.PARAMETER RuntimeConfig
    The publish's <app>.runtimeconfig.json, the one the single-file exe embeds.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$RuntimeConfig
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not (Test-Path -LiteralPath $RuntimeConfig -PathType Leaf)) {
    throw "runtimeconfig.json not found at '$RuntimeConfig', so the bundled .NET runtime is unknown."
}
$Json = Get-Content -Raw -LiteralPath $RuntimeConfig | ConvertFrom-Json

# Asked property by property: under strict mode a missing one is an error with no useful message.
$Included = @()
if ($Json -and $Json.PSObject.Properties['runtimeOptions'] -and $Json.runtimeOptions.PSObject.Properties['includedFrameworks']) {
    $Included = @($Json.runtimeOptions.includedFrameworks)
}
if ($Included.Count -eq 0) {
    throw "'$RuntimeConfig' names no included runtime: that build is not self-contained."
}

($Included | ForEach-Object { "$($_.name) $($_.version)" }) -join ', '
