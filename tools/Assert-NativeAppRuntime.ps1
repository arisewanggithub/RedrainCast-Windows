param(
    [Parameter(Mandatory = $true)][ValidateSet('arm64', 'x64')][string]$Architecture,
    [Parameter(Mandatory = $true)][string]$Directory
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'NativePackage.ps1')
Assert-NativePackage -Architecture $Architecture -Directory $Directory
