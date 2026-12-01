<#
.SYNOPSIS
  5.2.7 (GitHub issue #7): keeps the release symbols, never ships them. Called by build.cmd after the publish is staged and before
  the installer / portable files are made from .artifacts\stage.

.DESCRIPTION
  Every build keeps its own set (5.2.7 review): symbols\<version>\<build>\, where <build> is "<Glide.exe PE timestamp>-<Glide.Native.dll
  PE timestamp>" (hex). A rebuild of the same version never replaces the PDBs of a build that was already published; only the same
  build (identical timestamps) is rewritten. symbols\<version>\latest.txt names the newest set (tools\release.ps1 checks it).
  1. MOVES every .pdb under -Stage (Glide.pdb from the NativeAOT publish, any other) into symbols\<version>\<build>\ at the repo root.
  2. Copies the native bridge's PDB (-NativePdb, from native\Glide.Native\build) there too.
  3. Writes symbols\<version>\<build>\modules.txt: for Glide.exe and Glide.Native.dll, the PE timestamp and SizeOfImage (the
     "modules=Glide.exe@<timestamp>:<size>" of a crash.log stack line), the file size and the PDB identity (CodeView GUID + age).
     No binary is kept: no runnable Glide.exe may stay on disk.
  4. Fails when a .pdb is still in -Stage, when a binary's PDB is missing, or when a binary's debug directory names its PDB with
     a folder (the build folder holds the user name; /PDBALTPATH must leave the file name only).

  Mapping a frame: docs/audits/crash-issue-7.md ("Reading a stack= line").
#>
param(
    [Parameter(Mandatory = $true)][string]$Stage,
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$NativePdb,
    [string]$SymbolsRoot
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $SymbolsRoot) { $SymbolsRoot = Join-Path $root 'symbols' }
$Stage = (Resolve-Path $Stage).Path
$versionRoot = Join-Path $SymbolsRoot $Version

function Read-PeIdentity([string]$path) {
    $bytes = [IO.File]::ReadAllBytes($path)
    $pe = [BitConverter]::ToInt32($bytes, 0x3C)
    if ([BitConverter]::ToUInt32($bytes, $pe) -ne 0x4550) { throw "$path is not a PE file" }
    $timestamp = [BitConverter]::ToUInt32($bytes, $pe + 8)
    $sections = [BitConverter]::ToUInt16($bytes, $pe + 6)
    $optionalSize = [BitConverter]::ToUInt16($bytes, $pe + 20)
    $optional = $pe + 24
    $magic = [BitConverter]::ToUInt16($bytes, $optional)
    $sizeOfImage = [BitConverter]::ToUInt32($bytes, $optional + 56)
    $directories = if ($magic -eq 0x20B) { $optional + 112 } else { $optional + 96 }
    $debugRva = [BitConverter]::ToUInt32($bytes, $directories + 6 * 8)
    $debugSize = [BitConverter]::ToUInt32($bytes, $directories + 6 * 8 + 4)
    $pdbName = ''; $guid = ''; $age = 0
    if ($debugRva -ne 0) {
        # RVA -> file offset through the section table.
        $table = $optional + $optionalSize
        $debugOffset = -1
        for ($i = 0; $i -lt $sections; $i++) {
            $s = $table + 40 * $i
            $va = [BitConverter]::ToUInt32($bytes, $s + 12)
            $vsize = [Math]::Max([BitConverter]::ToUInt32($bytes, $s + 8), [BitConverter]::ToUInt32($bytes, $s + 16))
            if ($debugRva -ge $va -and $debugRva -lt $va + $vsize) { $debugOffset = $debugRva - $va + [BitConverter]::ToUInt32($bytes, $s + 20); break }
        }
        for ($entry = 0; $debugOffset -ge 0 -and $entry -lt [int]($debugSize / 28); $entry++) {
            $e = $debugOffset + 28 * $entry
            if ([BitConverter]::ToUInt32($bytes, $e + 12) -ne 2) { continue } # IMAGE_DEBUG_TYPE_CODEVIEW
            $raw = [int][BitConverter]::ToUInt32($bytes, $e + 24)
            if ([BitConverter]::ToUInt32($bytes, $raw) -ne 0x53445352) { continue } # 'RSDS'
            $guidBytes = New-Object byte[] 16
            [Array]::Copy($bytes, $raw + 4, $guidBytes, 0, 16)
            $guid = ([Guid]::new($guidBytes)).ToString('N').ToUpperInvariant()
            $age = [BitConverter]::ToUInt32($bytes, $raw + 20)
            $end = $raw + 24
            while ($end -lt $bytes.Length -and $bytes[$end] -ne 0) { $end++ }
            $pdbName = [Text.Encoding]::UTF8.GetString($bytes, $raw + 24, $end - $raw - 24)
        }
    }
    [pscustomobject]@{ Timestamp = $timestamp; SizeOfImage = $sizeOfImage; Bytes = $bytes.Length; Pdb = $pdbName; Guid = $guid; Age = $age }
}

# The build's identity decides its folder: older builds of the same version (a published one) are never touched.
foreach ($name in @('Glide.exe', 'Glide.Native.dll')) { if (-not (Test-Path (Join-Path $Stage $name))) { throw "$name missing from the stage" } }
$exeId = Read-PeIdentity (Join-Path $Stage 'Glide.exe')
$nativeId = Read-PeIdentity (Join-Path $Stage 'Glide.Native.dll')
$build = '{0:X8}-{1:X8}' -f $exeId.Timestamp, $nativeId.Timestamp
$out = Join-Path $versionRoot $build
if (Test-Path $out) { Remove-Item -Recurse -Force $out } # the very same build again: its PDBs are rewritten
New-Item -ItemType Directory -Force $out | Out-Null

# 1. Move every .pdb out of the stage (keeping sub-folders, if any).
foreach ($pdb in @(Get-ChildItem $Stage -Recurse -File -Filter '*.pdb')) {
    $relative = $pdb.FullName.Substring($Stage.TrimEnd('\').Length + 1)
    $target = Join-Path $out $relative
    New-Item -ItemType Directory -Force (Split-Path -Parent $target) | Out-Null
    Move-Item -LiteralPath $pdb.FullName -Destination $target -Force
}
# 2. The native bridge's PDB (not in the stage: only its DLL is copied there).
if ($NativePdb) {
    if (-not (Test-Path $NativePdb)) { throw "native PDB missing: $NativePdb (CMake Release must build with /Zi /DEBUG)" }
    Copy-Item -LiteralPath $NativePdb -Destination (Join-Path $out (Split-Path -Leaf $NativePdb)) -Force
}

$left = @(Get-ChildItem $Stage -Recurse -File -Filter '*.pdb')
if ($left.Count -gt 0) { throw "a .pdb is still in the stage: $($left[0].FullName)" }

# 3. modules.txt
$lines = @(
    "# Glide $Version symbols (tools\archive-symbols.ps1, written by build.cmd). Never shipped.",
    '# A crash.log stack line lists modules=<name>@<timestamp>:<SizeOfImage>; the build whose line below has the same',
    '# timestamp and size is the one these PDBs belong to. Map a frame: docs/audits/crash-issue-7.md ("Reading a stack= line").'
)
foreach ($name in @('Glide.exe', 'Glide.Native.dll')) {
    $binary = Join-Path $Stage $name
    if (-not (Test-Path $binary)) { throw "$name missing from the stage" }
    $id = Read-PeIdentity $binary
    if (-not $id.Pdb) { throw "$name has no CodeView debug entry: its PDB was not produced (DebugType / CMake /DEBUG)" }
    if ($id.Pdb -match '[\\/:]') { throw "$name names its PDB with a folder ('$($id.Pdb)'): /PDBALTPATH must leave the file name only" }
    if (-not (Test-Path (Join-Path $out $id.Pdb))) { throw "$name's PDB $($id.Pdb) is not in $out" }
    $lines += ('{0} timestamp={1:X8} size={2:X} file_bytes={3} pdb={4} pdb_guid={5} pdb_age={6}' -f $name, $id.Timestamp, $id.SizeOfImage, $id.Bytes, $id.Pdb, $id.Guid, $id.Age)
}
[IO.File]::WriteAllLines((Join-Path $out 'modules.txt'), $lines, (New-Object Text.UTF8Encoding $false))
[IO.File]::WriteAllText((Join-Path $versionRoot 'latest.txt'), $build, (New-Object Text.UTF8Encoding $false))
Write-Host "      Symbols: symbols\$Version\$build\ ($((Get-ChildItem $out -File -Recurse -Filter '*.pdb' | ForEach-Object Name) -join ', '), modules.txt)"
