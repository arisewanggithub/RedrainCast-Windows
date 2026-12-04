<#
.SYNOPSIS
Creates a scoped redraincast.inventory.v2 manifest and prints its identity reference.
.DESCRIPTION
Absolute identity paths and relative names are restricted to ASCII so duplicate
detection agrees with the Python verifier's Unicode casefold. Non-ASCII names
fail closed. Only local drives are accepted; scope and exclusion arrays must
already be ordinal-sorted. Output must be a new file outside the inventory
root; no existing file is overwritten. Source exclusions such as bin and obj
must be explicitly supplied.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('source', 'bundle', 'runtime')][string]$Kind,
    [Parameter(Mandatory = $true)][string]$Root,
    [string[]]$Trees = @(),
    [string[]]$Files = @(),
    [string[]]$ChildSetRoots = @(),
    [string[]]$ExcludeDirectories = @(),
    [Parameter(Mandatory = $true)][string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$Kind = $Kind.ToLowerInvariant()

function Assert-AbsoluteWindowsPath([string]$Path) {
    if ($Path -notmatch '^[A-Za-z]:\\' -or $Path -match '[^\x00-\x7f]') {
        throw "Expected an ASCII absolute local Windows filesystem path: $Path"
    }
}

Assert-AbsoluteWindowsPath $Root
Assert-AbsoluteWindowsPath $OutputPath
$rootPath = [IO.Path]::GetFullPath($Root)
$output = [IO.Path]::GetFullPath($OutputPath)
Assert-AbsoluteWindowsPath $rootPath
Assert-AbsoluteWindowsPath $output

if (-not ('RedrainCast.InteropInventory.NativeFile' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace RedrainCast.InteropInventory
{
    public sealed class FileIdentity
    {
        public ulong Volume;
        public string FileId;
        public long Size;
        public long LastWrite;
    }

    public static class NativeFile
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime
        {
            public uint Low;
            public uint High;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleInformation
        {
            public uint Attributes;
            public FileTime Creation;
            public FileTime Access;
            public FileTime Write;
            public uint VolumeSerial;
            public uint SizeHigh;
            public uint SizeLow;
            public uint Links;
            public uint IndexHigh;
            public uint IndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdInformation
        {
            public ulong VolumeSerial;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
            public byte[] FileId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInformation info);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind,
            out FileIdInformation info, uint size);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFileType(SafeFileHandle handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path,
            uint length, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint GetDriveTypeW(string root);

        public static void RequireLocalDrive(string root)
        {
            uint type = GetDriveTypeW(root);
            if (type != 2 && type != 3 && type != 5 && type != 6)
                throw new IOException("Inventory path must use an available local drive.");
        }

        public static string CanonicalPath(SafeFileHandle handle)
        {
            var path = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
            if (length == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not resolve inventory path.");
            if (length >= path.Capacity) throw new IOException("Resolved inventory path is too long.");
            string value = path.ToString();
            if (!value.StartsWith(@"\\?\", StringComparison.Ordinal))
                throw new IOException("Resolved inventory path has an unsupported form.");
            return value.Substring(4);
        }

        public static string CanonicalDirectory(string path)
        {
            const uint ShareReadWriteDelete = 7;
            const uint OpenExisting = 3;
            const uint OpenReparsePoint = 0x00200000;
            const uint BackupSemantics = 0x02000000;
            using (SafeFileHandle handle = CreateFileW(path, 0, ShareReadWriteDelete, IntPtr.Zero,
                OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not inspect inventory directory.");
                if (GetFileType(handle) != 1)
                    throw new IOException("Inventory directory is not a disk directory.");
                HandleInformation info;
                if (!GetFileInformationByHandle(handle, out info))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not inspect inventory directory.");
                if ((info.Attributes & 0x10) == 0 || (info.Attributes & 0x400) != 0)
                    throw new IOException("Inventory directory is not a regular directory.");
                return CanonicalPath(handle);
            }
        }

        public static FileStream OpenRead(string path)
        {
            const uint GenericRead = 0x80000000;
            const uint ShareRead = 1;
            const uint OpenExisting = 3;
            const uint OpenReparsePoint = 0x00200000;
            SafeFileHandle handle = CreateFileW(path, GenericRead, ShareRead, IntPtr.Zero,
                OpenExisting, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "Could not open inventory file without following its final component.");
            }
            try { return new FileStream(handle, FileAccess.Read, 4096, false); }
            catch { handle.Dispose(); throw; }
        }

        public static FileIdentity Inspect(FileStream stream)
        {
            if (GetFileType(stream.SafeFileHandle) != 1)
                throw new IOException("Inventory entry is not a disk file.");
            HandleInformation basic;
            if (!GetFileInformationByHandle(stream.SafeFileHandle, out basic))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not inspect inventory file.");
            const uint Directory = 0x10;
            const uint ReparsePoint = 0x400;
            if ((basic.Attributes & (Directory | ReparsePoint)) != 0)
                throw new IOException("Inventory entry is a directory or reparse point.");
            FileIdInformation id;
            if (!GetFileInformationByHandleEx(stream.SafeFileHandle, 18, out id,
                    (uint)Marshal.SizeOf(typeof(FileIdInformation))))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Full file identity is unavailable.");
            if (id.VolumeSerial == 0 || id.FileId == null || id.FileId.Length != 16 ||
                Array.TrueForAll(id.FileId, value => value == 0))
                throw new IOException("Full file identity is unavailable.");
            ulong length = ((ulong)basic.SizeHigh << 32) | basic.SizeLow;
            if (length > long.MaxValue) throw new IOException("Inventory file is too large.");
            return new FileIdentity
            {
                Volume = id.VolumeSerial,
                FileId = BitConverter.ToString(id.FileId),
                Size = (long)length,
                LastWrite = unchecked((long)(((ulong)basic.Write.High << 32) | basic.Write.Low))
            };
        }

        public static string EntryType(string path)
        {
            const uint ShareReadWriteDelete = 7;
            const uint OpenExisting = 3;
            const uint OpenReparsePoint = 0x00200000;
            const uint BackupSemantics = 0x02000000;
            using (SafeFileHandle handle = CreateFileW(path, 0, ShareReadWriteDelete, IntPtr.Zero,
                OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero))
            {
                if (handle.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not inspect inventory child.");
                if (GetFileType(handle) != 1)
                    throw new IOException("Inventory child is not a disk file or directory.");
                HandleInformation info;
                if (!GetFileInformationByHandle(handle, out info))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not inspect inventory child.");
                const uint Directory = 0x10;
                const uint ReparsePoint = 0x400;
                if ((info.Attributes & ReparsePoint) != 0)
                    throw new IOException("Inventory child is a reparse point.");
                return (info.Attributes & Directory) != 0 ? "directory" : "file";
            }
        }

        public static void RequireSame(FileIdentity expected, FileIdentity actual)
        {
            if (expected.Volume != actual.Volume || expected.FileId != actual.FileId ||
                expected.Size != actual.Size || expected.LastWrite != actual.LastWrite)
                throw new IOException("Inventory file identity, size or last-write time changed.");
        }
    }
}
'@
}

function Assert-NoReparse([string]$Path) {
    $current = $Path
    while ($current) {
        try {
            $attributes = [IO.File]::GetAttributes($current)
            if (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Reparse point is not permitted: $current"
            }
        }
        catch [IO.FileNotFoundException] { }
        catch [IO.DirectoryNotFoundException] { }
        $parent = [IO.Path]::GetDirectoryName($current)
        if (-not $parent -or $parent -eq $current) { break }
        $current = $parent
    }
}

function Assert-RelativeName([string]$Name, [bool]$AllowRoot = $false, [bool]$Basename = $false) {
    if ($AllowRoot -and $Name -ceq '.') { return }
    if (-not $Name -or $Name -match '[^\x20-\x7e]' -or $Name -match '[/:"<>|?*]' -or
        [IO.Path]::IsPathRooted($Name)) {
        throw "Invalid or non-ASCII relative Windows path: $Name"
    }
    $parts = $Name.Split('\')
    if ($Basename -and $parts.Length -ne 1) { throw "Expected a basename: $Name" }
    foreach ($part in $parts) {
        if (-not $part -or $part -eq '.' -or $part -eq '..' -or $part.EndsWith(' ') -or $part.EndsWith('.')) {
            throw "Noncanonical or escaping relative Windows path: $Name"
        }
    }
}

function Sort-Names([string[]]$Names, [bool]$AllowRoot = $false, [bool]$Basename = $false,
    [bool]$RequireSorted = $false) {
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $previous = $null
    foreach ($name in $Names) {
        Assert-RelativeName $name $AllowRoot $Basename
        if (-not $seen.Add($name)) { throw "Duplicate or case-colliding name: $name" }
        if ($RequireSorted -and $null -ne $previous -and
            [StringComparer]::Ordinal.Compare($previous, $name) -gt 0) {
            throw 'Scope and exclusion arrays must already be sorted in ordinal order.'
        }
        $previous = $name
    }
    $sorted = [string[]]@($Names)
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    return ,$sorted
}

[RedrainCast.InteropInventory.NativeFile]::RequireLocalDrive([IO.Path]::GetPathRoot($rootPath))
[RedrainCast.InteropInventory.NativeFile]::RequireLocalDrive([IO.Path]::GetPathRoot($output))
Assert-NoReparse $rootPath
$canonicalRoot = [RedrainCast.InteropInventory.NativeFile]::CanonicalDirectory($rootPath)
Assert-AbsoluteWindowsPath $canonicalRoot
if (-not [string]::Equals($rootPath.TrimEnd('\'), $canonicalRoot.TrimEnd('\'),
        [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Inventory root must use its canonical local path.'
}
$rootItem = Get-Item -LiteralPath $rootPath -Force
if (-not $rootItem.PSIsContainer -or $rootItem.PSProvider.Name -ne 'FileSystem') {
    throw "Inventory root must be an existing filesystem directory: $rootPath"
}
$rootPath = $rootItem.FullName
Assert-AbsoluteWindowsPath $rootPath
$rootPrefix = if ($rootPath.EndsWith('\')) { $rootPath } else { $rootPath + '\' }
if ($output.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase) -or
    [string]::Equals($output, $rootPath, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Output must be outside the inventory root.'
}
$outputParent = [IO.Path]::GetDirectoryName($output)
Assert-NoReparse $outputParent
if (-not (Test-Path -LiteralPath $outputParent -PathType Container)) { throw "Output parent missing: $outputParent" }
$canonicalOutputParent = [RedrainCast.InteropInventory.NativeFile]::CanonicalDirectory($outputParent)
$canonicalOutput = [IO.Path]::Combine($canonicalOutputParent, [IO.Path]::GetFileName($output))
Assert-AbsoluteWindowsPath $canonicalOutput
$canonicalRootPrefix = if ($canonicalRoot.EndsWith('\')) { $canonicalRoot } else { $canonicalRoot + '\' }
if ($canonicalOutput.StartsWith($canonicalRootPrefix, [StringComparison]::OrdinalIgnoreCase) -or
    [string]::Equals($canonicalOutput, $canonicalRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Output must be outside the inventory root.'
}
if (Test-Path -LiteralPath $output) { throw "Output already exists: $output" }

$treeNames = Sort-Names $Trees $true $false $true
$fileNames = Sort-Names $Files $false $false $true
$membershipNames = Sort-Names $ChildSetRoots $true $false $true
$excludedNames = Sort-Names $ExcludeDirectories $false $true $true
if ($treeNames.Count + $fileNames.Count + $membershipNames.Count -eq 0) { throw 'Inventory scope is empty.' }
if ($Kind -eq 'bundle' -and ($treeNames.Count -ne 1 -or $treeNames[0] -cne '.' -or
    $fileNames.Count -ne 0 -or $membershipNames.Count -ne 0 -or $excludedNames.Count -ne 0)) {
    throw 'Bundle scope requires trees=["."], no explicit files, child sets or exclusions.'
}

$excluded = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($name in $excludedNames) { [void]$excluded.Add($name) }
$identities = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
$fileEntries = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
$directoryEntries = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)

function Get-Relative([string]$Path) {
    if ([string]::Equals($Path, $rootPath, [StringComparison]::OrdinalIgnoreCase)) { return '.' }
    if (-not $Path.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Path escaped root: $Path" }
    $relative = $Path.Substring($rootPrefix.Length)
    Assert-RelativeName $relative
    return $relative
}

function Remember([string]$Path) {
    $name = Get-Relative $Path
    if ($identities.ContainsKey($name) -and $identities[$name] -cne $name) {
        throw "Case-colliding paths: $($identities[$name]) and $name"
    }
    $identities[$name] = $name
    return $name
}

function Get-Scoped([string]$Name) {
    if ($Name -ceq '.') { return $rootPath }
    foreach ($part in $Name.Split('\')) {
        if ($excluded.Contains($part)) { throw "Explicit scope enters an excluded directory: $Name" }
    }
    $path = [IO.Path]::GetFullPath([IO.Path]::Combine($rootPath, $Name))
    if (-not $path.StartsWith($rootPrefix, [StringComparison]::OrdinalIgnoreCase)) { throw "Path escaped root: $Name" }
    return $path
}

function Add-File([string]$Path) {
    Assert-NoReparse $Path
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or $item.PSProvider.Name -ne 'FileSystem') { throw "Scoped file missing or wrong type: $Path" }
    $name = Remember $item.FullName
    $stream = [RedrainCast.InteropInventory.NativeFile]::OpenRead($item.FullName)
    try {
        Assert-AbsoluteWindowsPath ([RedrainCast.InteropInventory.NativeFile]::CanonicalPath($stream.SafeFileHandle))
        $before = [RedrainCast.InteropInventory.NativeFile]::Inspect($stream)
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $digest = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
        finally { $sha.Dispose() }
        $after = [RedrainCast.InteropInventory.NativeFile]::Inspect($stream)
        [RedrainCast.InteropInventory.NativeFile]::RequireSame($before, $after)
        Assert-NoReparse $item.FullName
        $final = [RedrainCast.InteropInventory.NativeFile]::OpenRead($item.FullName)
        try {
            $current = [RedrainCast.InteropInventory.NativeFile]::Inspect($final)
            [RedrainCast.InteropInventory.NativeFile]::RequireSame($before, $current)
            Assert-NoReparse $item.FullName
        }
        finally { $final.Dispose() }
        $fileEntries[$name] = [ordered]@{ path = $name; size = $before.Size; sha256 = $digest }
    }
    finally { $stream.Dispose() }
}

function Add-Tree([string]$Path) {
    Assert-NoReparse $Path
    $item = Get-Item -LiteralPath $Path -Force
    if (-not $item.PSIsContainer -or $item.PSProvider.Name -ne 'FileSystem') { throw "Scoped directory missing or wrong type: $Path" }
    Assert-AbsoluteWindowsPath ([RedrainCast.InteropInventory.NativeFile]::CanonicalDirectory($item.FullName))
    if (-not [string]::Equals($item.FullName, $rootPath, [StringComparison]::OrdinalIgnoreCase)) {
        [void]$directoryEntries.Add((Remember $item.FullName))
    }
    foreach ($child in @(Get-ChildItem -LiteralPath $item.FullName -Force)) {
        Assert-RelativeName $child.Name $false $true
        if (($child.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Reparse point is not permitted: $($child.FullName)" }
        Assert-NoReparse $child.FullName
        if ($child.PSIsContainer -and $excluded.Contains($child.Name)) { continue }
        if ($child.PSIsContainer) { Add-Tree $child.FullName }
        else { Add-File $child.FullName }
    }
}

foreach ($name in $treeNames) { Add-Tree (Get-Scoped $name) }
foreach ($name in $fileNames) { Add-File (Get-Scoped $name) }

$childSets = [Collections.Generic.List[object]]::new()
foreach ($name in $membershipNames) {
    $path = Get-Scoped $name
    Assert-NoReparse $path
    $directory = Get-Item -LiteralPath $path -Force
    if (-not $directory.PSIsContainer -or $directory.PSProvider.Name -ne 'FileSystem') { throw "Child-set directory missing: $path" }
    Assert-AbsoluteWindowsPath ([RedrainCast.InteropInventory.NativeFile]::CanonicalDirectory($directory.FullName))
    $children = @(Get-ChildItem -LiteralPath $path -Force)
    $names = Sort-Names ([string[]]@($children | ForEach-Object { $_.Name })) $false $true
    $byName = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($child in $children) {
        if (($child.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "Reparse point is not permitted: $($child.FullName)" }
        Assert-NoReparse $child.FullName
        $byName[$child.Name] = $child
    }
    $entries = [Collections.Generic.List[object]]::new()
    foreach ($childName in $names) {
        $child = $byName[$childName]
        $type = [RedrainCast.InteropInventory.NativeFile]::EntryType($child.FullName)
        if (($type -ceq 'directory') -ne [bool]$child.PSIsContainer) {
            throw "Child-set entry type changed: $($child.FullName)"
        }
        Assert-NoReparse $child.FullName
        $entries.Add([ordered]@{ name = $childName; type = $type })
    }
    $childSets.Add([ordered]@{ path = $name; entries = @($entries.ToArray()) })
}

$sortedDirectories = [string[]]@($directoryEntries)
[Array]::Sort($sortedDirectories, [StringComparer]::Ordinal)
$sortedFiles = [string[]]@($fileEntries.Keys)
[Array]::Sort($sortedFiles, [StringComparer]::Ordinal)
$inventoryFiles = [Collections.Generic.List[object]]::new()
foreach ($name in $sortedFiles) { $inventoryFiles.Add($fileEntries[$name]) }
$manifest = [ordered]@{
    schema = 'redraincast.inventory.v2'; kind = $Kind; root = $rootPath
    scope = [ordered]@{ trees = @($treeNames); files = @($fileNames); childSetRoots = @($membershipNames) }
    exclusions = [ordered]@{ directoryNames = @($excludedNames) }; reparsePolicy = 'reject'
    directories = @($sortedDirectories); files = @($inventoryFiles.ToArray()); childSets = @($childSets.ToArray())
}
$bytes = [Text.UTF8Encoding]::new($false).GetBytes(($manifest | ConvertTo-Json -Depth 12))
$outputStream = [IO.File]::Open($output, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try { $outputStream.Write($bytes, 0, $bytes.Length) }
catch { $outputStream.Dispose(); [IO.File]::Delete($output); throw }
finally { $outputStream.Dispose() }
$hash = [Security.Cryptography.SHA256]::Create()
try { $manifestHash = [BitConverter]::ToString($hash.ComputeHash($bytes)).Replace('-', '') }
finally { $hash.Dispose() }
[ordered]@{ path = $output; size = [long]$bytes.Length; sha256 = $manifestHash } | ConvertTo-Json
