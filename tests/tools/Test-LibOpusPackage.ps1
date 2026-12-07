param(
    [Parameter(Mandatory = $true)][string]$Archive,
    [Parameter(Mandatory = $true)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ExpectedArchiveHash,
    [Parameter(Mandatory = $true)][string]$SourceArchive,
    [string]$ToolchainDirectory = "$env:LOCALAPPDATA\Copilot\Toolchains\llvm-mingw-20261202-ucrt-aarch64"
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $root 'tools\LibOpusPackage.ps1')
Assert-LibOpusSource -Archive $SourceArchive
if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $ExpectedArchiveHash) {
    throw 'Standalone Opus archive SHA256 mismatch; refusing extraction.'
}
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("RedrainCast-OpusTest-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$count = 0
function Reject([scriptblock]$Action, [string]$Message) {
    $failure = $null
    try { & $Action | Out-Null } catch { $failure = $_ }
    if ($null -eq $failure -or $failure.Exception.Message -notmatch $Message) {
        throw "Expected rejection matching '$Message', got '$failure'."
    }
    $script:count++
}
try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $payload = Join-Path $scratch 'package'
    [IO.Compression.ZipFile]::ExtractToDirectory($Archive, $payload)
    $readobj = Join-Path $ToolchainDirectory 'bin\llvm-readobj.exe'
    $manifest = Assert-LibOpusPackage -Directory $payload -ReadObj $readobj
    $count++
    $testExe = Join-Path $scratch 'LibOpusAbiTest.exe'
    & (Join-Path $ToolchainDirectory 'bin\aarch64-w64-mingw32-clang.exe') -std=c11 -O2 -Wall -Wextra -Werror `
        -municode -static '-Wl,--no-insert-timestamp' -I $payload (Join-Path $root 'tests\tools\LibOpusAbiTest.c') -o $testExe
    if ($LASTEXITCODE -ne 0) { throw 'Extracted-package ABI test compilation failed.' }
    $actual = @(& $testExe (Join-Path $payload 'libopus.dll')) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw 'Extracted-package native ABI test failed.' }
    $expected = Get-Content -LiteralPath (Join-Path $payload 'abi-test.json') -Raw
    if ($actual.Trim() -cne $expected.Trim()) { throw 'Extracted-package native results differ from build evidence.' }
    $count++
    $badSource = Join-Path $scratch 'bad-source.tar.gz'
    [IO.File]::WriteAllText($badSource, 'not the pinned official source')
    Reject { Assert-LibOpusSource -Archive $badSource } 'source archive SHA256 mismatch'
    $extra = Join-Path $payload 'unexpected.dll'
    [IO.File]::WriteAllText($extra, 'unexpected')
    Reject { Assert-LibOpusPackage -Directory $payload -ReadObj $readobj } 'exact approved flat file set'
    Remove-Item -LiteralPath $extra
    foreach ($name in @('libopus.dll', 'Opus-LICENSE.txt', 'LLVM-LICENSE.txt', 'COPYING.MinGW-w64-runtime.txt',
        'opus.h', 'config.h', 'compile_commands.json', 'abi-test.json', 'pe-inspection.txt')) {
        $path = Join-Path $payload $name
        $bytes = [IO.File]::ReadAllBytes($path)
        try {
            [IO.File]::WriteAllText($path, 'tampered')
            Reject { Assert-LibOpusPackage -Directory $payload -ReadObj $readobj } 'payload SHA256/size mismatch'
        } finally { [IO.File]::WriteAllBytes($path, $bytes) }
    }
    $license = Join-Path $payload 'Opus-LICENSE.txt'
    $licenseBytes = [IO.File]::ReadAllBytes($license)
    Remove-Item -LiteralPath $license
    Reject { Assert-LibOpusPackage -Directory $payload -ReadObj $readobj } 'exact approved flat file set'
    [IO.File]::WriteAllBytes($license, $licenseBytes)
    $manifestPath = Join-Path $payload 'manifest.json'
    $manifestBytes = [IO.File]::ReadAllBytes($manifestPath)
    foreach ($field in @('architecture', 'profile_enabled', 'runtime_integrated', 'version')) {
        try {
            $changed = $manifest | ConvertTo-Json -Depth 12 | ConvertFrom-Json
            if ($field -in @('profile_enabled', 'runtime_integrated')) { $changed.$field = $true }
            else { $changed.$field = 'wrong' }
            $changed | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
            Reject { Assert-LibOpusPackage -Directory $payload -ReadObj $readobj } 'provenance identity/source/status mismatch'
        } finally { [IO.File]::WriteAllBytes($manifestPath, $manifestBytes) }
    }
    try {
        $changed = $manifest | ConvertTo-Json -Depth 12 | ConvertFrom-Json
        $changed.tools.compiler_backend = $null
        $changed | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
        Reject { Assert-LibOpusPackage -Directory $payload -ReadObj $readobj } 'tool provenance is incomplete'
    } finally { [IO.File]::WriteAllBytes($manifestPath, $manifestBytes) }
    $dll = Join-Path $payload 'libopus.dll'
    $original = [IO.File]::ReadAllBytes($dll)
    $wrongMachine = [byte[]]$original.Clone()
    $peOffset = [BitConverter]::ToInt32($wrongMachine, 0x3c)
    $wrongMachine[$peOffset + 4] = 0x64
    $wrongMachine[$peOffset + 5] = 0x86
    $badDll = Join-Path $scratch 'wrong-machine.dll'
    [IO.File]::WriteAllBytes($badDll, $wrongMachine)
    Reject { Assert-LibOpusPe -Dll $badDll -ReadObj $readobj } 'must be an ARM64 PE DLL'
    $missingExport = [byte[]]$original.Clone()
    $ascii = [Text.Encoding]::ASCII.GetString($missingExport)
    $nameOffset = $ascii.IndexOf("opus_encode`0", [StringComparison]::Ordinal)
    if ($nameOffset -lt 0) { throw 'Required export fixture was not found.' }
    $missingExport[$nameOffset + 5] = [byte][char]'x'
    $badDll = Join-Path $scratch 'missing-export.dll'
    [IO.File]::WriteAllBytes($badDll, $missingExport)
    Reject { Assert-LibOpusPe -Dll $badDll -ReadObj $readobj } 'missing required export: opus_encode'
    try {
        $changed = $manifest | ConvertTo-Json -Depth 12 | ConvertFrom-Json
        $notice = Join-Path $payload 'COPYING.MinGW-w64-runtime.txt'
        $noticeBytes = [IO.File]::ReadAllBytes($notice)
        [IO.File]::WriteAllText($notice, 'replaced notice with matching manifest hash')
        $changed.files.'COPYING.MinGW-w64-runtime.txt'.bytes = (Get-Item -LiteralPath $notice).Length
        $changed.files.'COPYING.MinGW-w64-runtime.txt'.sha256 = (Get-FileHash -LiteralPath $notice).Hash
        $changed | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
        Reject { Assert-LibOpusPackage -Directory $payload -ReadObj $readobj } 'compiler/runtime notice SHA256 mismatch'
    } finally {
        [IO.File]::WriteAllBytes($notice, $noticeBytes)
        [IO.File]::WriteAllBytes($manifestPath, $manifestBytes)
    }
    Write-Output "Passed $count standalone Opus package/ABI checks; archive SHA256 $ExpectedArchiveHash."
} finally {
    $owned = (Resolve-Path -LiteralPath $scratch).Path
    if ((Split-Path -Parent $owned) -ne ([IO.Path]::GetTempPath()).TrimEnd('\') -or
        (Split-Path -Leaf $owned) -notmatch '^RedrainCast-OpusTest-[a-f0-9]{32}$') {
        throw 'Refusing unsafe Opus test cleanup.'
    }
    Remove-Item -LiteralPath $owned -Recurse -Force
}
