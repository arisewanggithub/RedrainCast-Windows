param(
    [Parameter(Mandatory = $true)][string]$OutputDirectory,
    [string]$CacheDirectory = "$env:LOCALAPPDATA\RedrainCast-build-cache",
    [string]$ToolchainDirectory = "$env:LOCALAPPDATA\Copilot\Toolchains\llvm-mingw-20261202-ucrt-aarch64",
    [string]$CMake = "$env:LOCALAPPDATA\RedrainCast-build-cache\cmake-3.31.6-arm64\cmake-3.31.6-windows-arm64\bin\cmake.exe",
    [string]$Ninja = "$env:LOCALAPPDATA\RedrainCast-build-cache\ninja-1.13.1-arm64\ninja.exe"
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'LibOpusPackage.ps1')
$package = Get-LibOpusPackage
$root = Split-Path -Parent $PSScriptRoot
if ($env:PROCESSOR_ARCHITECTURE -cne 'ARM64') { throw 'This local foundation build requires a native ARM64 Windows host.' }
$output = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd('\')
if ($output.Equals($root, [StringComparison]::OrdinalIgnoreCase) -or
    $output.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Opus outputs must be private and outside the shared repository.'
}
if (Test-Path -LiteralPath $output) { throw 'Opus output must be a new directory; existing work is preserved.' }
$compiler = Join-Path $ToolchainDirectory 'bin\aarch64-w64-mingw32-clang.exe'
$readobj = Join-Path $ToolchainDirectory 'bin\llvm-readobj.exe'
$tools = [ordered]@{
    compiler = $compiler
    compiler_backend = (Join-Path $ToolchainDirectory 'bin\clang-23.exe')
    linker = (Join-Path $ToolchainDirectory 'bin\ld.lld.exe')
    archiver = (Join-Path $ToolchainDirectory 'bin\llvm-ar.exe')
    cmake = $CMake; ninja = $Ninja; readobj = $readobj
}
$toolEvidence = [ordered]@{}
foreach ($key in $tools.Keys) {
    $path = (Resolve-Path -LiteralPath $tools[$key] -ErrorAction Stop).Path
    $version = @(& $path --version 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "Cannot execute required tool: $path" }
    $header = @(& $readobj --file-headers $path 2>&1) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $header -notmatch 'Machine: IMAGE_FILE_MACHINE_ARM64 \(0xAA64\)') {
        throw "Required tool is not native ARM64: $path"
    }
    $toolEvidence[$key] = [ordered]@{
        path = $path; sha256 = (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant()
        version = $version -join "`n"
    }
}
New-Item -ItemType Directory -Path $CacheDirectory -Force | Out-Null
$archive = Join-Path $CacheDirectory 'opus-1.5.2.tar.gz'
if (-not (Test-Path -LiteralPath $archive)) {
    $partial = Join-Path $CacheDirectory ("opus-" + [guid]::NewGuid().ToString('N') + '.partial')
    try {
        & curl.exe -fL $package.SourceUrl -o $partial
        if ($LASTEXITCODE -ne 0) { throw 'Official Opus source download failed.' }
        Assert-LibOpusSource -Archive $partial
        Move-Item -LiteralPath $partial -Destination $archive
    } finally { if (Test-Path -LiteralPath $partial) { Remove-Item -LiteralPath $partial } }
}
Assert-LibOpusSource -Archive $archive
New-Item -ItemType Directory -Path $output | Out-Null
$sourceRoot = Join-Path $output 'source'
New-Item -ItemType Directory -Path $sourceRoot | Out-Null
& tar.exe -xf $archive -C $sourceRoot
if ($LASTEXITCODE -ne 0) { throw 'Verified Opus source extraction failed.' }
$source = Join-Path $sourceRoot 'opus-1.5.2'
if ((Get-FileHash -LiteralPath (Join-Path $source 'COPYING')).Hash -ne $package.LicenseHash) {
    throw 'Official Opus source license mismatch.'
}
$build = Join-Path $output 'build'
$payload = Join-Path $output 'package'
New-Item -ItemType Directory -Path $payload | Out-Null
$commands = New-Object 'System.Collections.Generic.List[object]'
function Invoke-OpusTool([string]$Executable, [string[]]$Arguments, [string]$Log) {
    $commands.Add([ordered]@{ executable = $Executable; arguments = $Arguments })
    $lines = @(& $Executable @Arguments 2>&1)
    $exitCode = $LASTEXITCODE
    [IO.File]::WriteAllLines($Log, [string[]]$lines, (New-Object Text.UTF8Encoding($false)))
    if ($exitCode -ne 0) { throw "Opus command failed ($exitCode); see $Log" }
}
$configure = @('-S', $source, '-B', $build, '-G', 'Ninja',
    "-DCMAKE_MAKE_PROGRAM=$Ninja", "-DCMAKE_C_COMPILER=$compiler",
    '-DCMAKE_BUILD_TYPE=Release', '-DCMAKE_SYSTEM_NAME=Windows', '-DCMAKE_SYSTEM_PROCESSOR=ARM64',
    '-DCMAKE_EXPORT_COMPILE_COMMANDS=ON',
    '-DCMAKE_C_FLAGS_RELEASE=-O2 -DNDEBUG', '-DCMAKE_SHARED_LINKER_FLAGS=-static -Wl,--no-insert-timestamp',
    '-DOPUS_BUILD_SHARED_LIBRARY=ON', '-DOPUS_BUILD_TESTING=OFF', '-DOPUS_BUILD_PROGRAMS=OFF',
    '-DOPUS_CUSTOM_MODES=OFF', '-DOPUS_FIXED_POINT=OFF', '-DOPUS_FLOAT_APPROX=OFF',
    '-DOPUS_FAST_MATH=OFF', '-DOPUS_DRED=OFF', '-DOPUS_OSCE=OFF', '-DOPUS_DEEP_PLC=OFF',
    '-DOPUS_HARDENING=ON', '-DOPUS_FUZZING=OFF')
$oldPath = $env:PATH
try {
    $env:PATH = (Join-Path $ToolchainDirectory 'bin') + ';' + $env:PATH
    Invoke-OpusTool $CMake $configure (Join-Path $payload 'configure.log')
    Invoke-OpusTool $CMake @('--build', $build, '--parallel', '2') (Join-Path $payload 'build.log')
    $dlls = @(Get-ChildItem -LiteralPath $build -File -Filter '*opus*.dll')
    if ($dlls.Count -ne 1) { throw 'Expected exactly one newly built Opus DLL.' }
    Copy-Item -LiteralPath $dlls[0].FullName -Destination (Join-Path $payload 'libopus.dll')
    $inspection = Assert-LibOpusPe -Dll (Join-Path $payload 'libopus.dll') -ReadObj $readobj
    [IO.File]::WriteAllText((Join-Path $payload 'pe-inspection.txt'), $inspection)
    foreach ($header in @('opus.h', 'opus_defines.h', 'opus_types.h', 'opus_multistream.h', 'opus_projection.h')) {
        Copy-Item -LiteralPath (Join-Path $source "include\$header") -Destination $payload
    }
    Copy-Item -LiteralPath (Join-Path $source 'COPYING') -Destination (Join-Path $payload 'Opus-LICENSE.txt')
    foreach ($notice in $package.ToolchainNotices.Keys) {
        $origin = switch ($notice) {
            'LLVM-LICENSE.txt' { Join-Path $ToolchainDirectory 'LICENSE.TXT' }
            'MinGW-COPYING.txt' { Join-Path $ToolchainDirectory 'aarch64-w64-mingw32\share\mingw32\COPYING' }
            default { Join-Path $ToolchainDirectory "aarch64-w64-mingw32\share\mingw32\$notice" }
        }
        if ((Get-FileHash -LiteralPath $origin).Hash -ne $package.ToolchainNotices[$notice]) {
            throw "Installed compiler/runtime notice does not match the reviewed pin: $notice"
        }
        Copy-Item -LiteralPath $origin -Destination (Join-Path $payload $notice)
    }
    foreach ($configuration in @('aarch64-w64-windows-gnu.cfg', 'mingw32-common.cfg')) {
        Copy-Item -LiteralPath (Join-Path $ToolchainDirectory "bin\$configuration") -Destination $payload
    }
    foreach ($file in @('config.h', 'CMakeCache.txt', 'compile_commands.json', 'build.ninja')) {
        Copy-Item -LiteralPath (Join-Path $build $file) -Destination $payload
    }
    $testSource = Join-Path $root 'tests\tools\LibOpusAbiTest.c'
    $testExe = Join-Path $output 'LibOpusAbiTest.exe'
    Invoke-OpusTool $compiler @('-std=c11', '-O2', '-Wall', '-Wextra', '-Werror', '-municode',
        '-static', '-Wl,--no-insert-timestamp', '-I', $payload, $testSource, '-o', $testExe) (Join-Path $output 'abi-compile.log')
    Invoke-OpusTool $testExe @((Join-Path $payload 'libopus.dll')) (Join-Path $payload 'abi-test.json')
    $repeat = Join-Path $output 'abi-repeat.json'
    Invoke-OpusTool $testExe @((Join-Path $payload 'libopus.dll')) $repeat
    if ((Get-FileHash -LiteralPath $repeat).Hash -ne (Get-FileHash -LiteralPath (Join-Path $payload 'abi-test.json')).Hash) {
        throw 'Opus native ABI test is not deterministic across process invocations.'
    }
} finally { $env:PATH = $oldPath }
Copy-Item -LiteralPath $PSCommandPath -Destination $payload
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LibOpusPackage.ps1') -Destination $payload
Copy-Item -LiteralPath $testSource -Destination $payload
Copy-Item -LiteralPath (Join-Path $root 'tests\tools\Test-LibOpusPackage.ps1') -Destination $payload
$files = [ordered]@{}
foreach ($name in $package.Files | Where-Object { $_ -cne 'manifest.json' }) {
    $file = Get-Item -LiteralPath (Join-Path $payload $name)
    $files[$name] = [ordered]@{ bytes = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant() }
}
$manifest = [ordered]@{
    artifact = $package.Artifact; version = $package.Version; architecture = 'arm64'
    publication = 'unpublished'; runtime_integrated = $false; profile_enabled = $false
    source = [ordered]@{
        url = $package.SourceUrl; sha256 = $package.SourceHash; version = '1.5.2'; modified = $false
        license = 'BSD-3-Clause (see Opus-LICENSE.txt, including patent references)'; license_sha256 = $package.LicenseHash
    }
    host = [ordered]@{ os = [Environment]::OSVersion.VersionString; architecture = $env:PROCESSOR_ARCHITECTURE }
    tools = $toolEvidence; commands = @($commands.ToArray())
    tests = [ordered]@{
        native_abi = 'abi-test.json'; repeated_process_result_identical = $true
        upstream_suite = 'Not run: upstream CMake exposes those tests only for static builds.'
        scope = 'Standalone library ABI/determinism only; no runtime, PTS, presentation or bilateral proof.'
    }
    files = $files
}
[IO.File]::WriteAllText((Join-Path $payload 'manifest.json'),
    ($manifest | ConvertTo-Json -Depth 12), (New-Object Text.UTF8Encoding($false)))
$null = Assert-LibOpusPackage -Directory $payload -ReadObj $readobj
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = Join-Path $output "$($package.Artifact)-arm64-$($package.Version).zip"
[IO.Compression.ZipFile]::CreateFromDirectory($payload, $zip)
$zipHash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$zip.sha256", "$zipHash  $([IO.Path]::GetFileName($zip))`n")
Write-Output "Unpublished standalone Opus foundation (NOT installed/shipped/runtime-integrated): $zip"
Write-Output "SHA256: $zipHash"
