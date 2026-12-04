param([string]$ArchiveDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $root 'tools\NativePackage.ps1')
$scratchParent = Join-Path $root 'artifacts'
$scratch = Join-Path $scratchParent ("RedrainCast-NativeTest-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$count = 0
function Reject([scriptblock]$Action, [string]$Message) {
    $failure = $null
    try { & $Action } catch { $failure = $_ }
    if ($null -eq $failure -or $failure.Exception.Message -notmatch $Message) {
        throw "Expected rejection matching '$Message', got '$failure'."
    }
    $script:count++
}
function Test-AppNativeRuntimeGuard([string]$Directory, [bool]$ExpectSuccess, [bool]$Output = $false) {
    $appRoot = Join-Path $scratch 'app-guard'
    $appProject = Join-Path $appRoot 'src\RedrainCast.App\RedrainCast.App.csproj'
    $target = if ($Output) { 'ValidateBuiltNativeAppRuntime' } else { 'ValidateNativeAppRuntime' }
    $native = if ($Output) { Join-Path $appRoot 'out\native\win-arm64' } else { Join-Path $appRoot 'native\win-arm64' }
    New-Item -ItemType Directory -Path (Split-Path -Parent $appProject), (Join-Path $appRoot 'tools'), $native -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'src\RedrainCast.App\RedrainCast.App.csproj') -Destination $appProject -Force
    Copy-Item -LiteralPath (Join-Path $root 'Directory.Build.props') -Destination $appRoot -Force
    foreach ($file in @('NativePackage.ps1', 'Assert-NativeAppRuntime.ps1')) {
        Copy-Item -LiteralPath (Join-Path $root "tools\$file") -Destination (Join-Path $appRoot 'tools') -Force
    }
    foreach ($file in (Get-NativePackage -Architecture arm64).Files.Keys) {
        Copy-Item -LiteralPath (Join-Path $Directory $file) -Destination $native -Force
    }
    $previousExitCode = Get-Variable -Name LASTEXITCODE -Scope Global -ValueOnly -ErrorAction SilentlyContinue
    try {
        $result = @(& dotnet msbuild $appProject "-t:$target" -p:Platform=ARM64 -p:RuntimeIdentifier=win-arm64 "-p:TargetDir=$appRoot\out\" "-p:PublishDir=$appRoot\publish\" -nologo 2>&1) -join "`n"
        if ($ExpectSuccess -and $LASTEXITCODE -ne 0) { throw "Expected app native guard to accept pinned inputs: $result" }
        if (-not $ExpectSuccess -and ($LASTEXITCODE -eq 0 -or $result -notmatch 'SHA256 mismatch:')) {
            throw "Expected app native guard to reject stale inputs: $result"
        }
    } finally {
        # Expected rejection must not become the GitHub Actions shell's final exit code.
        $global:LASTEXITCODE = $previousExitCode
    }
    $script:count++
}
try {
    foreach ($arch in @('arm64', 'x64')) {
        $package = Get-NativePackage -Architecture $arch
        $directory = Join-Path $scratch $arch
        New-Item -ItemType Directory -Path $directory | Out-Null
        foreach ($file in $package.Files.Keys) {
            [IO.File]::WriteAllText((Join-Path $directory $file), 'stale package fixture')
        }
        if ($arch -eq 'arm64') {
            foreach ($output in @($false, $true)) {
                & {
                    $previousExitCode = Get-Variable -Name LASTEXITCODE -Scope Global -ValueOnly -ErrorAction SilentlyContinue
                    try {
                        $global:LASTEXITCODE = 73
                        Test-AppNativeRuntimeGuard -Directory $directory -ExpectSuccess $false -Output $output
                        if ($global:LASTEXITCODE -ne 73) { throw 'Expected native guard failure leaked LASTEXITCODE into the caller.' }
                        $script:count++
                    } finally { $global:LASTEXITCODE = $previousExitCode }
                }
            }
        }
        Reject { Assert-NativePackage -Architecture $arch -Directory $directory } 'SHA256 mismatch:'
        $license = Join-Path $directory 'Opus-LICENSE.txt'
        Remove-Item -LiteralPath $license
        Reject { Assert-NativePackage -Architecture $arch -Directory $directory } 'must contain only'
        New-Item -ItemType Directory -Path $license | Out-Null
        Reject { Assert-NativePackage -Architecture $arch -Directory $directory } 'must contain only'
        Remove-Item -LiteralPath $license
        [IO.File]::WriteAllText($license, 'stale package fixture')
        $unexpected = Join-Path $directory 'unapproved.dll'
        [IO.File]::WriteAllText($unexpected, 'unexpected')
        Reject { Assert-NativePackage -Architecture $arch -Directory $directory } 'must contain only'
        Remove-Item -LiteralPath $unexpected

        if ($ArchiveDirectory) {
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $archive = Join-Path $ArchiveDirectory "$($package.Artifact)-$arch-$($package.Version).zip"
            if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $package.ArchiveHash) {
                throw "Actual $arch archive does not match the immutable release pin."
            }
            $actual = Join-Path $scratch "$arch-actual"
            [IO.Compression.ZipFile]::ExtractToDirectory($archive, $actual)
            Move-Item -LiteralPath (Join-Path $actual 'manifest.json') -Destination (Join-Path $actual 'FFmpeg-build-manifest.json')
            Assert-NativePackage -Architecture $arch -Directory $actual
            if ($arch -eq 'arm64') {
                Test-AppNativeRuntimeGuard -Directory $actual -ExpectSuccess $true
                Test-AppNativeRuntimeGuard -Directory $actual -ExpectSuccess $true -Output $true
            }
            $count++
            $other = if ($arch -eq 'arm64') { 'x64' } else { 'arm64' }
            Reject { Assert-NativePackage -Architecture $other -Directory $actual } 'SHA256 mismatch:'
            foreach ($file in @('Opus-LICENSE.txt', 'FFmpeg-build-manifest.json', 'avcodec-61.dll', 'config.h')) {
                $path = Join-Path $actual $file
                $bytes = [IO.File]::ReadAllBytes($path)
                try {
                    [IO.File]::WriteAllText($path, 'tampered')
                    Reject { Assert-NativePackage -Architecture $arch -Directory $actual } "SHA256 mismatch: $([regex]::Escape($file))"
                } finally { [IO.File]::WriteAllBytes($path, $bytes) }
            }
        }
    }
    $hashTest = Join-Path $scratch 'Test-HashWithoutUtility.ps1'
    @'
param([string]$NativeScript, [string]$Directory)
$ErrorActionPreference = 'Stop'
Import-Module Microsoft.PowerShell.Management
. $NativeScript
Remove-Module Microsoft.PowerShell.Utility -Force -ErrorAction SilentlyContinue
$PSModuleAutoLoadingPreference = 'None'
if (Get-Command Get-FileHash -ErrorAction SilentlyContinue) {
    throw 'Hash regression requires Get-FileHash to be unavailable.'
}
function Get-NativePackage {
    param([string]$Architecture)
    [pscustomobject]@{
        Version = 'hash-fixture'
        Files = [ordered]@{
            'abc.bin' = 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad'
            'empty.bin' = 'e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855'
        }
    }
}
[IO.Directory]::CreateDirectory($Directory) > $null
[IO.File]::WriteAllBytes((Join-Path $Directory 'abc.bin'), [byte[]](97, 98, 99))
[IO.File]::WriteAllBytes((Join-Path $Directory 'empty.bin'), [byte[]]@())
Assert-NativePackage -Architecture arm64 -Directory $Directory
$path = Join-Path $Directory 'abc.bin'
$stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Write, [IO.FileShare]::None)
$stream.Dispose()
[IO.File]::WriteAllBytes($path, [byte[]](0, 255, 128))
$failure = $null
try { Assert-NativePackage -Architecture arm64 -Directory $Directory } catch { $failure = $_ }
if ($null -eq $failure -or $failure.Exception.Message -notmatch 'SHA256 mismatch: abc.bin') {
    throw "Expected SHA256 mismatch without Get-FileHash, got '$failure'."
}
$stream = [IO.File]::Open($path, [IO.FileMode]::Open, [IO.FileAccess]::Write, [IO.FileShare]::None)
$stream.Dispose()
'@ | Set-Content -LiteralPath $hashTest
    & powershell.exe -NoProfile -NonInteractive -File $hashTest -NativeScript (Join-Path $root 'tools\NativePackage.ps1') -Directory (Join-Path $scratch 'hash-fixture')
    if ($LASTEXITCODE -ne 0) { throw 'Native hashing must work in Windows PowerShell without the Utility module.' }
    $count++
    Write-Output "Passed $count native package guard checks."
} finally {
    $owned = (Resolve-Path -LiteralPath $scratch).Path
    if ((Split-Path -Parent $owned) -ne $scratchParent -or
        (Split-Path -Leaf $owned) -notmatch '^RedrainCast-NativeTest-[a-f0-9]{32}$') {
        throw 'Refusing unsafe test cleanup.'
    }
    Remove-Item -LiteralPath $owned -Recurse -Force
}
