function Get-NativePackage {
    param([Parameter(Mandatory = $true)][ValidateSet('arm64', 'x64')][string]$Architecture)
    $files = [ordered]@{
        'FFmpeg-LICENSE.txt' = 'b634ab5640e258563c536e658cad87080553df6f34f62269a21d554844e58bfe'
        'FFmpeg-CREDITS.txt' = '28ecc96d495fa5ad48c76739a8f8d2c8980548d7a171585a6eb3f27a9ac8e4a2'
        'Opus-LICENSE.txt' = '01e1167d54a096d123cf6dfbbeb19587278845c6481d2d66d545669846079551'
        'config_components.h' = '4666e34eacd02052b5957ac7299f27dceaf031068a7188b9b2b787f498749e45'
    }
    if ($Architecture -eq 'arm64') {
        $archiveHash = 'a892a5b3e0a4d432c63d6056c2042f4a9e20edfd6547bf42abb8979da847a3fb'
        $files['avcodec-61.dll'] = 'e51b7f485faf9e6f92f2a2e48a458ec14cd5f8542c449be2502d10cd4e935829'
        $files['avutil-59.dll'] = 'f24542356abf0f50029b81044f99dc05adcf937c1acaef57da0eea37357aa8bf'
        $files['swresample-5.dll'] = 'cf4632e8a52d401aa5865134dbda61c19c4b6a25ae1f7e4ea8c72f58500531b7'
        $files['config.h'] = '8332a131ae0cac9908e5fd30737c0d05e2588f7e3095613814b14e025691e319'
        $files['FFmpeg-build-manifest.json'] = 'aec38dd972cbe84cf5cdbe6caa1075eea6d29de1d9473d3ea50aeebe34380b1c'
    } else {
        $archiveHash = '1c8b4cac68cf1aa64e8e2197ab2cfa8f7559d4ca1f60c39e40ec9e1631b45b49'
        $files['avcodec-61.dll'] = 'ea0b7a208b489f80b4ad788b337889f45c8af3f0eff95f9f517edee96b277235'
        $files['avutil-59.dll'] = 'fe6a580dd84356013eb3588ca3251a19ddb042baff245ad3dcb1b2e12721f50c'
        $files['swresample-5.dll'] = '2a40a1dbd279677af244288e8a7d8f1fcd7f047162cbd34ecb853c3cedd21dc7'
        $files['config.h'] = '372fd2d3205de4a8ff93fd8e9cb9a72eeb362a3cace93abd05197b0f91b1f2d0'
        $files['FFmpeg-build-manifest.json'] = '66fa5e2e1b70a3a1558157071eab4dbff9cedbb13b97fce4ad596caba4e4c895'
    }
    [pscustomobject]@{
        Artifact = 'redraincast-ffmpeg-windows-decoders'
        Version = '7.1.3-r3'
        ArchiveHash = $archiveHash
        Files = $files
    }
}

function Assert-NativePackage {
    param(
        [Parameter(Mandatory = $true)][ValidateSet('arm64', 'x64')][string]$Architecture,
        [Parameter(Mandatory = $true)][string]$Directory
    )
    $package = Get-NativePackage -Architecture $Architecture
    $entries = @(Get-ChildItem -LiteralPath $Directory -Force -ErrorAction Stop)
    if ($entries.Count -ne $package.Files.Count -or
        @($entries | Where-Object { $_.PSIsContainer -or -not $package.Files.Contains($_.Name) }).Count -ne 0) {
        throw "Native inputs must contain only the pinned $($package.Version) media runtime and its notices."
    }
    foreach ($file in $package.Files.Keys) {
        $path = Join-Path $Directory $file
        # MSBuild's Windows PowerShell child may inherit incompatible pwsh module paths.
        $sha256 = [Security.Cryptography.SHA256]::Create()
        $stream = $null
        try {
            $stream = [IO.File]::OpenRead($path)
            $hash = [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '').ToLowerInvariant()
        } finally {
            if ($null -ne $stream) { $stream.Dispose() }
            $sha256.Dispose()
        }
        if ($hash -ne $package.Files[$file]) {
            throw "Native $($package.Version) SHA256 mismatch: $file. Preserve existing inputs and run tools\PrepareNative.ps1 in a clean checkout."
        }
    }
}
