param(
    [ValidateSet('arm64', 'x64')][string]$Architecture = 'arm64',
    [string]$CacheDirectory = "$env:LOCALAPPDATA\RedrainCast-build-cache"
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'NativePackage.ps1')
$package = Get-NativePackage -Architecture $Architecture
$artifact = $package.Artifact
$version = $package.Version
$tag = "redraincast-ffmpeg-$version"
$hash = $package.ArchiveHash
New-Item -ItemType Directory -Path $CacheDirectory -Force | Out-Null
$archive = Join-Path $CacheDirectory "$artifact-$Architecture-$version.zip"
if (-not (Test-Path -LiteralPath $archive)) {
    $partial = Join-Path $CacheDirectory ([guid]::NewGuid().ToString('N') + '.partial')
    try {
        & curl.exe -fL "https://github.com/arisewanggithub/RedrainCast-Native/releases/download/$tag/$artifact-$Architecture-$version.zip" -o $partial
        if ($LASTEXITCODE -ne 0) { throw 'Native dependency download failed.' }
        if ((Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash -ne $hash) { throw 'Native archive SHA256 mismatch.' }
        Move-Item -LiteralPath $partial -Destination $archive
    } finally { if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial } }
}
if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $hash) {
    throw 'Cached native archive SHA256 mismatch; cache was left untouched.'
}
$native = Join-Path $root "native\win-$Architecture"
if ((Test-Path -LiteralPath $native) -and @(Get-ChildItem -LiteralPath $native -Force).Count -gt 0) {
    throw 'Native output already exists. Preserve it; select a clean checkout for regeneration.'
}
$extract = Join-Path $CacheDirectory ("decoder-extract-" + [guid]::NewGuid().ToString('N'))
Add-Type -AssemblyName System.IO.Compression.FileSystem
New-Item -ItemType Directory -Path $extract | Out-Null
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extract)
    New-Item -ItemType Directory -Path $native -Force | Out-Null
    Move-Item -LiteralPath (Join-Path $extract 'manifest.json') -Destination (Join-Path $extract 'FFmpeg-build-manifest.json')
    Assert-NativePackage -Architecture $Architecture -Directory $extract
    foreach ($file in $package.Files.Keys) {
        Copy-Item -LiteralPath (Join-Path $extract $file) -Destination $native
    }
    Assert-NativePackage -Architecture $Architecture -Directory $native
} finally {
    $owned = (Resolve-Path -LiteralPath $extract).Path
    if ((Split-Path -Parent $owned) -ne (Resolve-Path -LiteralPath $CacheDirectory).Path -or
        (Split-Path -Leaf $owned) -notmatch '^decoder-extract-[a-f0-9]{32}$') { throw 'Refusing unsafe extraction cleanup.' }
    Remove-Item -LiteralPath $owned -Recurse -Force
}
Write-Output "Prepared checksum-pinned FFmpeg $version media runtime for $Architecture."
