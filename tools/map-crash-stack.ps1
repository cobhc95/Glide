<#
.SYNOPSIS
  5.2.7 (GitHub issue #7): maps the frames of a crash.log "stack=" line to functions and source lines with the archived PDBs.

.DESCRIPTION
  Reads a crash.log stack line (stack=... scan=... modules=...) and, for every "<module>+0x<offset>" whose PDB is in the symbols
  folder (symbols\<version>\, written by build.cmd / tools\archive-symbols.ps1), prints the function, the offset into it and the
  source file and line. Frames of other modules (Windows, drivers, codecs) and raw addresses are printed as they are.
  Uses the dbghelp.dll that ships with Windows: no debugger, no binary needed (only the PDB). It checks the line's
  modules=<name>@<timestamp>:<size> against symbols\<version>\modules.txt and warns when the build differs (offsets would be wrong).
  5.2.7 (review): every build keeps its own set, symbols\<version>\<build>\ (tools\archive-symbols.ps1). For each line the set whose
  modules.txt has the line's Glide.exe / Glide.Native.dll timestamp and size is used (printed as "symbols: <folder>"); without a
  match, the newest set (latest.txt) with a warning. -Symbols <folder> forces one set.

.EXAMPLE
  powershell -NoProfile -File tools\map-crash-stack.ps1 -Version 5.2.7 -Line "stack=0xD,Glide.exe+0x51C3D0,... modules=Glide.exe@6B0C90DA:2A3F000"
  powershell -NoProfile -File tools\map-crash-stack.ps1 -Version 5.2.7 -LogFile C:\path\to\crash.log
#>
param(
    [string]$Line,
    [string]$LogFile,
    [string]$Version,
    [string]$Symbols,
    [string]$SymbolsRoot
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$sets = @()
if ($Symbols) { $sets = @((Resolve-Path $Symbols).Path) }
else {
    if (-not $Version) {
        $props = [xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)
        $Version = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
    }
    if (-not $SymbolsRoot) { $SymbolsRoot = Join-Path $root 'symbols' }
    $versionRoot = Join-Path $SymbolsRoot $Version
    if (-not (Test-Path $versionRoot)) { throw "no symbols folder $versionRoot (it is written by a release build: build.cmd)" }
    # Every build's set (and a flat set written before 5.2.7's per-build folders), the newest (latest.txt) first.
    $latest = Join-Path $versionRoot 'latest.txt'
    $latestName = if (Test-Path $latest) { (Get-Content $latest -Raw).Trim() } else { '' }
    $sets = @(Get-ChildItem $versionRoot -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'modules.txt') } |
        Sort-Object @{ Expression = { $_.Name -ne $latestName } }, @{ Expression = { $_.LastWriteTimeUtc }; Descending = $true } | ForEach-Object FullName)
    if (Test-Path (Join-Path $versionRoot 'modules.txt')) { $sets += $versionRoot }
    if (-not $sets) { throw "no symbol set in $versionRoot" }
}
$lines = @()
if ($Line) { $lines += $Line }
if ($LogFile) { $lines += @(Get-Content $LogFile | Where-Object { $_ -like 'stack=*' }) }
if (-not $lines) { throw 'pass -Line "stack=..." or -LogFile crash.log' }

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class GlideDbgHelp
{
    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SymInitializeW(IntPtr process, string searchPath, bool invade);
    [DllImport("dbghelp.dll", SetLastError = true)]
    public static extern bool SymCleanup(IntPtr process);
    [DllImport("dbghelp.dll")]
    public static extern uint SymSetOptions(uint options);
    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ulong SymLoadModuleExW(IntPtr process, IntPtr file, string imageName, string moduleName, ulong baseOfDll, uint dllSize, IntPtr data, uint flags);
    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SymFromAddrW(IntPtr process, ulong address, out ulong displacement, IntPtr symbol);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct IMAGEHLP_LINEW64 { public uint SizeOfStruct; public IntPtr Key; public uint LineNumber; public IntPtr FileName; public ulong Address; }
    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SymGetLineFromAddrW64(IntPtr process, ulong address, out uint displacement, ref IMAGEHLP_LINEW64 line);

    public static string Describe(IntPtr process, ulong address)
    {
        const int maxName = 1024;
        // SYMBOL_INFOW: 88 bytes of fields, then the name.
        IntPtr buffer = Marshal.AllocHGlobal(88 + maxName * 2);
        try
        {
            for (int i = 0; i < 88 + maxName * 2; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteInt32(buffer, 0, 88);          // SizeOfStruct
            Marshal.WriteInt32(buffer, 80, maxName);    // MaxNameLen
            ulong displacement;
            if (!SymFromAddrW(process, address, out displacement, buffer)) return null;
            int nameLength = Marshal.ReadInt32(buffer, 76);
            string name = Marshal.PtrToStringUni(IntPtr.Add(buffer, 84), Math.Min(nameLength, maxName));
            var text = new StringBuilder(name).Append("+0x").Append(displacement.ToString("X"));
            var line = new IMAGEHLP_LINEW64 { SizeOfStruct = (uint)Marshal.SizeOf(typeof(IMAGEHLP_LINEW64)) };
            uint lineDisplacement;
            if (SymGetLineFromAddrW64(process, address, out lineDisplacement, ref line))
                text.Append("  (").Append(Marshal.PtrToStringUni(line.FileName)).Append(':').Append(line.LineNumber).Append(')');
            return text.ToString();
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
'@

# What an archived build is: modules.txt lines "<name> timestamp=XXXXXXXX size=XXXX ... pdb=<pdb>".
function Read-Archived([string]$set) {
    $archived = @{}
    $modulesTxt = Join-Path $set 'modules.txt'
    if (Test-Path $modulesTxt) {
        foreach ($entry in Get-Content $modulesTxt) {
            if ($entry -match '^(\S+) timestamp=([0-9A-F]+) size=([0-9A-F]+) .*pdb=(\S+)') {
                $archived[$Matches[1]] = [pscustomobject]@{ Timestamp = $Matches[2]; Size = $Matches[3]; Pdb = $Matches[4] }
            }
        }
    }
    $archived
}

# The set of the build that wrote the line: one whose Glide.exe or Glide.Native.dll identity matches the line's modules=.
function Select-Set([string]$text) {
    $identities = @{}
    if ($text -match 'modules=(\S+)') {
        foreach ($module in $Matches[1].Split(',')) { if ($module -match '^(.+)@([0-9A-F]+):([0-9A-F]+)$') { $identities[$Matches[1]] = "$($Matches[2]):$($Matches[3])" } }
    }
    foreach ($set in $sets) {
        $archived = Read-Archived $set
        foreach ($name in @('Glide.exe', 'Glide.Native.dll')) {
            if ($identities.ContainsKey($name) -and $archived.ContainsKey($name) -and $identities[$name] -eq "$($archived[$name].Timestamp):$($archived[$name].Size)") { return $set }
        }
    }
    if ($identities.ContainsKey('Glide.exe') -or $identities.ContainsKey('Glide.Native.dll')) {
        Write-Warning "no archived symbol set matches this line's build; using $($sets[0]). Offsets of Glide's frames will not match."
    }
    $sets[0]
}

$process = [IntPtr]::new(0x6C1DE) # a pseudo handle: dbghelp only uses it as a key (no process is read)
[void][GlideDbgHelp]::SymSetOptions(0x2 -bor 0x10 -bor 0x40) # UNDNAME | LOAD_LINES | LOAD_ANYTHING (local folder only, no symbol server)
foreach ($text in $lines) {
    $set = Select-Set $text
    Write-Host "symbols: $set"
    $archived = Read-Archived $set
    if (-not [GlideDbgHelp]::SymInitializeW($process, $set, $false)) { throw 'SymInitialize failed' }
    try {
        $bases = @{}
        $nextBase = [uint64]0x10000000
        # Build check: the line's modules= identity against the set's modules.txt.
        if ($text -match 'modules=(\S+)') {
            foreach ($module in $Matches[1].Split(',')) {
                if ($module -match '^(.+)@([0-9A-F]+):([0-9A-F]+)$' -and $archived.ContainsKey($Matches[1])) {
                    $a = $archived[$Matches[1]]
                    if ($a.Timestamp -ne $Matches[2] -or $a.Size -ne $Matches[3]) {
                        Write-Warning "$($Matches[1]) in the line is build $($Matches[2]):$($Matches[3]); $set holds $($a.Timestamp):$($a.Size). Offsets will not match."
                    }
                }
            }
        }
        foreach ($part in ($text -split ' ')) {
            if ($part -notmatch '^(stack|scan)=(.*)$') { continue }
            $kind = $Matches[1]
            Write-Host "${kind}:"
            $index = -1
            foreach ($frame in $Matches[2].Split(',')) {
                $index++
                $mapped = $null
                if ($frame -match '^(.+)\+0x([0-9A-Fa-f]+)$') {
                    $module = $Matches[1]
                    $offset = [Convert]::ToUInt64($Matches[2], 16)
                    $pdbName = if ($archived.ContainsKey($module)) { $archived[$module].Pdb } else { [IO.Path]::ChangeExtension($module, '.pdb') }
                    $pdb = Join-Path $set $pdbName
                    if (Test-Path $pdb) {
                        if (-not $bases.ContainsKey($module)) {
                            $size = if ($archived.ContainsKey($module)) { [Convert]::ToUInt32($archived[$module].Size, 16) } else { [uint32]0x10000000 }
                            $base = [GlideDbgHelp]::SymLoadModuleExW($process, [IntPtr]::Zero, $pdb, $module, $nextBase, $size, [IntPtr]::Zero, 0)
                            $bases[$module] = $base
                            $nextBase += [uint64]0x40000000
                        }
                        # A frame after the first is a return address: look up the call instruction before it (its line, not the next).
                        $lookup = if ($kind -eq 'stack' -and $index -gt 0 -and $offset -gt 0) { $offset - 1 } else { $offset }
                        if ($bases[$module]) { $mapped = [GlideDbgHelp]::Describe($process, $bases[$module] + $lookup) }
                    }
                }
                if ($mapped) { Write-Host ("  {0,-32} {1}" -f $frame, $mapped) } else { Write-Host "  $frame" }
            }
        }
    }
    finally { [void][GlideDbgHelp]::SymCleanup($process) }
}
