function Get-LibOpusPackage {
    [pscustomobject]@{
        Artifact = 'redraincast-libopus-windows'
        Version = '1.5.2-r1'
        Architecture = 'arm64'
        SourceUrl = 'https://downloads.xiph.org/releases/opus/opus-1.5.2.tar.gz'
        SourceHash = '65c1d2f78b9f2fb20082c38cbe47c951ad5839345876e46941612ee87f9a7ce1'
        LicenseHash = '01e1167d54a096d123cf6dfbbeb19587278845c6481d2d66d545669846079551'
        ToolchainNotices = [ordered]@{
            'LLVM-LICENSE.txt' = '8d85c1057d742e597985c7d4e6320b015a9139385cff4cbae06ffc0ebe89afee'
            'MinGW-COPYING.txt' = '99a69660981156c21336fdb5661f89341b013c94e4bf9e1c7467b4745718397f'
            'COPYING.MinGW-w64-runtime.txt' = '1db8da07b436c68833c0673ffee3d9fcb2526047f3820b81661865dfedc79a1f'
            'COPYING.MinGW-w64.txt' = 'f38e6194bd3bfa1b654f118e5acefe0aead437bbe669eee43957ccc65a7127f1'
            'COPYING.winpthreads.txt' = '63263614cdd29f2f93cba85e992f041b31f9fc7b4033692f31269489a8a1b177'
            'COPYING.winstorecompat.txt' = 'fa7368d1f93d890c173177475d8ec7aff265a7d08f1f364d66f74d138978ce36'
        }
        Files = @('libopus.dll', 'Opus-LICENSE.txt', 'opus.h', 'opus_defines.h', 'opus_types.h',
            'opus_multistream.h', 'opus_projection.h', 'config.h', 'CMakeCache.txt',
            'LLVM-LICENSE.txt', 'MinGW-COPYING.txt', 'COPYING.MinGW-w64-runtime.txt',
            'COPYING.MinGW-w64.txt', 'COPYING.winpthreads.txt', 'COPYING.winstorecompat.txt',
            'compile_commands.json', 'build.ninja', 'aarch64-w64-windows-gnu.cfg', 'mingw32-common.cfg',
            'configure.log', 'build.log', 'pe-inspection.txt', 'abi-test.json',
            'Build-LibOpus.ps1', 'LibOpusPackage.ps1', 'LibOpusAbiTest.c',
            'Test-LibOpusPackage.ps1', 'manifest.json')
        Exports = @('opus_get_version_string', 'opus_encoder_create', 'opus_encoder_destroy',
            'opus_encode', 'opus_encoder_ctl', 'opus_decoder_create', 'opus_decoder_destroy',
            'opus_decode', 'opus_decoder_ctl', 'opus_packet_get_nb_samples')
    }
}

function Assert-LibOpusSource {
    param([Parameter(Mandatory = $true)][string]$Archive)
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256 -ErrorAction Stop).Hash -ne
        (Get-LibOpusPackage).SourceHash) {
        throw 'Opus source archive SHA256 mismatch; source must not be extracted or used.'
    }
}

function Assert-LibOpusPe {
    param(
        [Parameter(Mandatory = $true)][string]$Dll,
        [Parameter(Mandatory = $true)][string]$ReadObj
    )
    $inspection = @(& $ReadObj --file-headers --coff-exports --coff-imports $Dll 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "Opus PE inspection failed: $inspection" }
    $text = $inspection -join "`n"
    if ($text -notmatch 'Machine: IMAGE_FILE_MACHINE_ARM64 \(0xAA64\)' -or
        $text -notmatch 'IMAGE_FILE_DLL') { throw 'Opus binary must be an ARM64 PE DLL.' }
    foreach ($symbol in (Get-LibOpusPackage).Exports) {
        if ($text -notmatch "(?m)^\s+Name: $([regex]::Escape($symbol))\s*$") {
            throw "Opus DLL missing required export: $symbol"
        }
    }
    foreach ($import in [regex]::Matches($text, '(?s)Import \{\s+Name: ([^\r\n]+)')) {
        if ($import.Groups[1].Value.Trim() -notmatch '^(?i:KERNEL32\.dll|msvcrt\.dll|ucrtbase\.dll|api-ms-win-[a-z0-9-]+\.dll)$') {
            throw "Unexpected Opus DLL dependency: $($import.Groups[1].Value)"
        }
    }
    return $text
}

function Assert-LibOpusPackage {
    param(
        [Parameter(Mandatory = $true)][string]$Directory,
        [Parameter(Mandatory = $true)][string]$ReadObj
    )
    $package = Get-LibOpusPackage
    $entries = @(Get-ChildItem -LiteralPath $Directory -Force -ErrorAction Stop)
    if ($entries.Count -ne $package.Files.Count -or
        @($entries | Where-Object { $_.PSIsContainer -or $_.Name -cnotin $package.Files }).Count -ne 0) {
        throw 'Standalone Opus package must contain only its exact approved flat file set.'
    }
    $manifest = Get-Content -LiteralPath (Join-Path $Directory 'manifest.json') -Raw | ConvertFrom-Json
    if ($manifest.artifact -cne $package.Artifact -or $manifest.version -cne $package.Version -or
        $manifest.architecture -cne 'arm64' -or $manifest.runtime_integrated -cne $false -or
        $manifest.profile_enabled -cne $false -or $manifest.publication -cne 'unpublished' -or
        $manifest.source.url -cne $package.SourceUrl -or $manifest.source.sha256 -cne $package.SourceHash -or
        $manifest.source.version -cne '1.5.2' -or
        $manifest.source.modified -cne $false -or $manifest.source.license_sha256 -cne $package.LicenseHash) {
        throw 'Standalone Opus provenance identity/source/status mismatch.'
    }
    if ($manifest.host.architecture -cne 'ARM64' -or [string]::IsNullOrWhiteSpace($manifest.host.os) -or
        @($manifest.commands).Count -lt 5 -or $manifest.tests.repeated_process_result_identical -cne $true) {
        throw 'Standalone Opus build provenance is incomplete.'
    }
    foreach ($tool in @('compiler', 'compiler_backend', 'linker', 'archiver', 'cmake', 'ninja', 'readobj')) {
        $evidence = $manifest.tools.$tool
        if ([string]::IsNullOrWhiteSpace($evidence.path) -or
            [string]::IsNullOrWhiteSpace($evidence.version) -or $evidence.sha256 -cnotmatch '^[a-f0-9]{64}$') {
            throw "Standalone Opus tool provenance is incomplete: $tool"
        }
    }
    foreach ($command in $manifest.commands) {
        if ([string]::IsNullOrWhiteSpace($command.executable) -or @($command.arguments).Count -eq 0) {
            throw 'Standalone Opus command provenance is incomplete.'
        }
    }
    $properties = @($manifest.files.PSObject.Properties)
    if ($properties.Count -ne ($package.Files.Count - 1) -or
        @($properties | Where-Object { $_.Name -ceq 'manifest.json' -or $_.Name -cnotin $package.Files }).Count -ne 0) {
        throw 'Standalone Opus manifest must hash every payload file exactly once.'
    }
    foreach ($property in $properties) {
        $file = Get-Item -LiteralPath (Join-Path $Directory $property.Name) -ErrorAction Stop
        if ($file.Length -le 0 -or $file.Length -ne $property.Value.bytes -or
            (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne $property.Value.sha256) {
            throw "Standalone Opus payload SHA256/size mismatch: $($property.Name)"
        }
    }
    if ((Get-FileHash -LiteralPath (Join-Path $Directory 'Opus-LICENSE.txt')).Hash -ne $package.LicenseHash) {
        throw 'Standalone Opus official license SHA256 mismatch.'
    }
    foreach ($notice in $package.ToolchainNotices.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $Directory $notice)).Hash -ne $package.ToolchainNotices[$notice]) {
            throw "Standalone Opus compiler/runtime notice SHA256 mismatch: $notice"
        }
    }
    $abi = Get-Content -LiteralPath (Join-Path $Directory 'abi-test.json') -Raw | ConvertFrom-Json
    if ($abi.passed -cne $true -or $abi.version -cne 'libopus 1.5.2' -or
        $abi.sample_rate -ne 48000 -or $abi.channels -ne 2 -or $abi.frame_samples -ne 960 -or
        $abi.application -cne 'audio' -or $abi.bitrate -ne 192000 -or $abi.fec -ne 0 -or $abi.dtx -ne 0 -or
        $abi.lookahead -le 0 -or $abi.lookahead -ge 960 -or $abi.frames -ne 12 -or
        $abi.decoded_energy -le 0 -or $abi.packet_fnv1a32 -cnotmatch '^[a-f0-9]{8}$' -or
        $abi.deterministic -cne $true) {
        throw 'Standalone Opus native ABI evidence mismatch.'
    }
    $null = Assert-LibOpusPe -Dll (Join-Path $Directory 'libopus.dll') -ReadObj $ReadObj
    return $manifest
}
