$ErrorActionPreference = 'Stop'
$generator = Join-Path (Split-Path $PSScriptRoot -Parent) 'tools\New-InteropInventory.ps1'
$artifacts = Join-Path (Get-Location).Path 'artifacts'
$work = Join-Path $artifacts ('interop-inventory-test-' + [Guid]::NewGuid().ToString('N'))
$junction = Join-Path $work 'root\link'
$created = $false

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Assert-Fails([scriptblock]$Action, [string]$Message) {
    $failed = $false
    try { & $Action | Out-Null } catch { $failed = $true }
    if (-not $failed) { throw $Message }
}

function Remove-Fixture([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($null -eq $item) { return }
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
        if ($item.PSIsContainer) { [IO.Directory]::Delete($Path) } else { [IO.File]::Delete($Path) }
        return
    }
    if ($item.PSIsContainer) {
        foreach ($child in @(Get-ChildItem -LiteralPath $Path -Force)) { Remove-Fixture $child.FullName }
        [IO.Directory]::Delete($Path)
    }
    else { [IO.File]::Delete($Path) }
}

try {
    if (-not (Test-Path -LiteralPath $artifacts -PathType Container)) {
        New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
    }
    New-Item -ItemType Directory -Path $work -ErrorAction Stop | Out-Null
    $created = $true
    $root = Join-Path $work 'root'
    $outside = Join-Path $work 'outside'
    New-Item -ItemType Directory -Path $root, $outside -Force | Out-Null
    foreach ($directory in @('src\empty', 'src\bin', 'src\obj', 'versions\v1', 'versions\v2')) {
        New-Item -ItemType Directory -Path (Join-Path $root $directory) -Force | Out-Null
    }
    [IO.File]::WriteAllText((Join-Path $root 'src\A.txt'), 'alpha')
    [IO.File]::WriteAllText((Join-Path $root 'src\b.txt'), 'beta')
    [IO.File]::WriteAllText((Join-Path $root 'src\bin\ignored.txt'), 'ignored')
    [IO.File]::WriteAllText((Join-Path $root 'src\obj\ignored.txt'), 'ignored')
    [IO.File]::WriteAllText((Join-Path $root 'versions\v1\hostfxr.dll'), 'host')

    $manifestPath = Join-Path $outside 'source.json'
    $reference = (& $generator -Kind source -Root $root -Trees @('src', 'versions\v1') `
        -Files @('src\A.txt') -ChildSetRoots @('src', 'versions') `
        -ExcludeDirectories @('bin', 'obj') -OutputPath $manifestPath | ConvertFrom-Json)
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    Assert-True ($manifest.schema -ceq 'redraincast.inventory.v2' -and $manifest.kind -ceq 'source') 'identity'
    Assert-True (($manifest.scope.trees -join '|') -ceq 'src|versions\v1' -and
        ($manifest.exclusions.directoryNames -join '|') -ceq 'bin|obj') 'sorted scope'
    Assert-True (($manifest.directories -join '|') -ceq 'src|src\empty|versions\v1') 'empty or explicit tree directories'
    Assert-True (($manifest.files.path -join '|') -ceq 'src\A.txt|src\b.txt|versions\v1\hostfxr.dll') 'file scope or overlap'
    Assert-True (($manifest.childSets[0].entries.name -join '|') -ceq 'A.txt|b.txt|bin|empty|obj') 'child set must include exclusions'
    Assert-True (($manifest.childSets[0].entries.type -join '|') -ceq 'file|file|directory|directory|directory') 'child set file and directory types'
    Assert-True (($manifest.childSets[1].entries.name -join '|') -ceq 'v1|v2') 'runtime parent membership'
    Assert-True (($manifest.childSets[1].entries.type -join '|') -ceq 'directory|directory') 'child set types'
    $fileHash = (Get-FileHash -LiteralPath (Join-Path $root 'src\A.txt') -Algorithm SHA256).Hash
    Assert-True ($manifest.files[0].size -eq 5 -and $manifest.files[0].sha256 -ceq $fileHash) 'file identity'
    Assert-True ($reference.path -ceq $manifestPath -and $reference.size -eq (Get-Item -LiteralPath $manifestPath).Length -and
        $reference.sha256 -ceq (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash) 'manifest identity'
    $repeatPath = Join-Path $outside 'source-repeat.json'
    $repeat = (& $generator -Kind source -Root $root -Trees @('src', 'versions\v1') `
        -Files @('src\A.txt') -ChildSetRoots @('src', 'versions') `
        -ExcludeDirectories @('bin', 'obj') -OutputPath $repeatPath | ConvertFrom-Json)
    Assert-True ($repeat.sha256 -ceq $reference.sha256 -and $repeat.size -eq $reference.size) 'inventory is not deterministic'
    $runtimePath = Join-Path $outside 'runtime.json'
    & $generator -Kind runtime -Root $root -Trees @('versions\v1') -ChildSetRoots @('versions') -OutputPath $runtimePath | Out-Null
    $runtime = Get-Content -LiteralPath $runtimePath -Raw | ConvertFrom-Json
    Assert-True ($runtime.kind -ceq 'runtime' -and $runtime.files.path -ccontains 'versions\v1\hostfxr.dll' -and
        ($runtime.childSets[0].entries.name -join '|') -ceq 'v1|v2') 'runtime scope'

    $originalPath = Join-Path $root 'src\A.txt'
    $otherPath = Join-Path $root 'src\identity-other.txt'
    [IO.File]::WriteAllText($otherPath, 'bravo')
    [IO.File]::SetLastWriteTimeUtc($otherPath, [IO.File]::GetLastWriteTimeUtc($originalPath))
    $originalHandle = [RedrainCast.InteropInventory.NativeFile]::OpenRead($originalPath)
    try {
        $originalIdentity = [RedrainCast.InteropInventory.NativeFile]::Inspect($originalHandle)
        $sameHandle = [RedrainCast.InteropInventory.NativeFile]::OpenRead($originalPath)
        try {
            $sameIdentity = [RedrainCast.InteropInventory.NativeFile]::Inspect($sameHandle)
            [RedrainCast.InteropInventory.NativeFile]::RequireSame($originalIdentity, $sameIdentity)
        }
        finally { $sameHandle.Dispose() }
        $otherHandle = [RedrainCast.InteropInventory.NativeFile]::OpenRead($otherPath)
        try {
            $otherIdentity = [RedrainCast.InteropInventory.NativeFile]::Inspect($otherHandle)
            Assert-True ($originalIdentity.Size -eq $otherIdentity.Size -and
                $originalIdentity.LastWrite -eq $otherIdentity.LastWrite) 'identity fixture metadata differs'
            Assert-Fails { [RedrainCast.InteropInventory.NativeFile]::RequireSame($originalIdentity, $otherIdentity) } `
                'different file identity accepted despite matching size and time'
        }
        finally { $otherHandle.Dispose() }
    }
    finally { $originalHandle.Dispose() }
    [IO.File]::Delete($otherPath)

    Assert-Fails { & $generator -Kind source -Root $root -Trees @('src', 'SRC') -OutputPath (Join-Path $outside 'duplicate.json') } 'duplicate scope accepted'
    foreach ($case in @('trees', 'files', 'children', 'exclusions')) {
        $unsortedOutput = Join-Path $outside ("unsorted-$case.json")
        switch ($case) {
            'trees' {
                Assert-Fails { & $generator -Kind source -Root $root -Trees @('versions\v1', 'src') `
                    -OutputPath $unsortedOutput } 'unsorted trees accepted'
            }
            'files' {
                Assert-Fails { & $generator -Kind source -Root $root -Files @('src\b.txt', 'src\A.txt') `
                    -OutputPath $unsortedOutput } 'unsorted files accepted'
            }
            'children' {
                Assert-Fails { & $generator -Kind source -Root $root -ChildSetRoots @('versions', 'src') `
                    -OutputPath $unsortedOutput } 'unsorted child-set roots accepted'
            }
            'exclusions' {
                Assert-Fails { & $generator -Kind source -Root $root -Trees @('src') `
                    -ExcludeDirectories @('obj', 'bin') -OutputPath $unsortedOutput } 'unsorted exclusions accepted'
            }
        }
        Assert-True (-not (Test-Path -LiteralPath $unsortedOutput)) "unsorted $case wrote an output"
    }
    Assert-Fails { & $generator -Kind source -Root $root -Files @('..\escape.txt') -OutputPath (Join-Path $outside 'escape.json') } 'escape accepted'
    Assert-Fails { & $generator -Kind source -Root $root -Files @('src\bin\ignored.txt') -ExcludeDirectories @('bin') -OutputPath (Join-Path $outside 'excluded.json') } 'excluded explicit path accepted'
    Assert-Fails { & $generator -Kind source -Root $root -Trees @('.') -OutputPath (Join-Path $root 'manifest.json') } 'manifest inside root accepted'
    Assert-Fails { & $generator -Kind source -Root $root -Trees @('.') -OutputPath $manifestPath } 'existing manifest overwritten'
    Assert-Fails { & $generator -Kind bundle -Root $root -Trees @('.') -ExcludeDirectories @('bin') -OutputPath (Join-Path $outside 'bundle-invalid.json') } 'incomplete bundle scope accepted'

    $bundlePath = Join-Path $outside 'bundle.json'
    & $generator -Kind bundle -Root $root -Trees @('.') -OutputPath $bundlePath | Out-Null
    $bundle = Get-Content -LiteralPath $bundlePath -Raw | ConvertFrom-Json
    Assert-True ($bundle.files.path -ccontains 'src\bin\ignored.txt') 'bundle must inventory extras'

    $nonAscii = Join-Path $root ('src\' + [char]0x00DF + '.txt')
    [IO.File]::WriteAllText($nonAscii, 'unicode')
    Assert-Fails { & $generator -Kind source -Root $root -Trees @('src') -OutputPath (Join-Path $outside 'unicode.json') } 'non-ASCII scope accepted'
    $unicodeChildSet = Join-Path $outside 'unicode-childset.json'
    Assert-Fails { & $generator -Kind source -Root $root -ChildSetRoots @('src') -OutputPath $unicodeChildSet } 'non-ASCII child-set name accepted'
    Assert-True (-not (Test-Path -LiteralPath $unicodeChildSet)) 'non-ASCII child set wrote an output'
    Remove-Item -LiteralPath $nonAscii

    $unicodeRoot = Join-Path $work ('root-' + [char]0x00DF)
    New-Item -ItemType Directory -Path $unicodeRoot | Out-Null
    Assert-True ([RedrainCast.InteropInventory.NativeFile]::CanonicalDirectory($unicodeRoot).Contains([string][char]0x00DF)) `
        'canonical directory path hid non-ASCII'
    $unicodeRootOutput = Join-Path $outside 'unicode-root.json'
    Assert-Fails { & $generator -Kind source -Root $unicodeRoot -Trees @('.') -OutputPath $unicodeRootOutput } 'non-ASCII absolute root accepted'
    Assert-True (-not (Test-Path -LiteralPath $unicodeRootOutput)) 'non-ASCII root wrote an output'
    $unicodeOutput = Join-Path $outside ('output-' + [char]0x00DF + '.json')
    Assert-Fails { & $generator -Kind source -Root $root -Trees @('src') -OutputPath $unicodeOutput } 'non-ASCII absolute output accepted'
    Assert-True (-not (Test-Path -LiteralPath $unicodeOutput)) 'non-ASCII output was created'

    New-Item -ItemType Junction -Path $junction -Target (Join-Path $root 'src') | Out-Null
    Assert-Fails { & $generator -Kind source -Root $root -Trees @('.') -OutputPath (Join-Path $outside 'reparse.json') } 'reparse point accepted'
    Assert-Fails { & $generator -Kind runtime -Root $root -ChildSetRoots @('.') -OutputPath (Join-Path $outside 'child-reparse.json') } 'child-set reparse point accepted'
    [IO.Directory]::Delete($junction)
    Write-Output 'Interop inventory tests passed.'
}
finally {
    if ($created) {
        $attributes = $null
        try { $attributes = [IO.File]::GetAttributes($junction) }
        catch [IO.FileNotFoundException] { }
        catch [IO.DirectoryNotFoundException] { }
        if ($null -ne $attributes) {
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -or
                ($attributes -band [IO.FileAttributes]::Directory) -eq 0) {
                throw "Fixture junction path was replaced: $junction"
            }
            [IO.Directory]::Delete($junction)
        }
        Remove-Fixture $work
    }
}
