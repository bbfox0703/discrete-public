<#
.SYNOPSIS
    Sample IL2CPP lazy-init slots: what each holds now, and the token it held
    before its code ran.

.DESCRIPTION
    `IL2CPPLazyInitSlotScanner` finds every
    `lea reg, [rip+SLOT]; call rel32` 2-instruction sequence in
    GameAssembly.dll's `.text`. The slot at SLOT_ADDR ends up holding
    an Il2CppClass* after `il2cpp_codegen_initialize_method` runs.

    From metadata v27 on, a slot whose code has not run holds a token,
    kind << 29 | index << 1 | 1; for kind 1 (TypeInfo) the index points into
    Il2CppMetadataRegistration.types[]. Before v27 such a slot is null.

    This script asks the DLL for a sample of N slots and dumps:
      * Slot address + leaIP + callIP + callTarget
      * Current value at the slot (null, a token, or a pointer)
      * 64 bytes of raw context (16 before + 48 starting at the slot)
      * The token the slot held when the DLL first saw it, if it held one

.EXAMPLE
    .\tools\Test-LazyInitSlots.ps1 -OnlyNonZero -Limit 8
    .\tools\Test-LazyInitSlots.ps1 -Limit 16
#>
[CmdletBinding()]
param(
    [int]  $Limit       = 16,
    [int]  $BytesBefore = 16,
    [int]  $BytesAfter  = 48,
    [switch] $OnlyNonZero,
    [int]  $TimeoutMs   = 30000
)

$ErrorActionPreference = 'Stop'

# The plain name can lead to another game, so it serves only when no game has its own pipe.
$names = @(if ($env:DISCRETE_PID) { "DiscreteBfx_$env:DISCRETE_PID" } else { Get-ChildItem '\\.\pipe\' | Where-Object Name -like 'DiscreteBfx_*' | ForEach-Object Name })
if ($names.Count -gt 1) { throw "Several games answer ($($names -join ', ')). Set `$env:DISCRETE_PID to the process id to test." }
$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $(if ($names) { $names[0] } else { 'DiscreteBfx' }), 'InOut')
try { $client.Connect($TimeoutMs) }
catch { throw 'Pipe connect failed. Inject the DLL first via Pick & inject.' }
$writer = New-Object System.IO.StreamWriter($client); $writer.AutoFlush = $true
$reader = New-Object System.IO.StreamReader($client)

function Send-Cmd([string] $Cmd, [hashtable] $Body, [int] $Id) {
    $req = @{ id = $Id; cmd = $Cmd; args = $Body } | ConvertTo-Json -Compress -Depth 6
    $writer.WriteLine($req)
    $line = $reader.ReadLine()
    if (-not $line) { throw "Empty response for $Cmd" }
    return ($line | ConvertFrom-Json).result
}

# Decode N hex bytes as 8 qwords + raw bytes per line.
function Show-Context([string] $hex, [int] $slotByteOffset, [string] $indent = '         ') {
    if (-not $hex) {
        Write-Host "$indent (no context)" -ForegroundColor DarkGray
        return
    }
    $total = [int]($hex.Length / 2)
    $qwords = [int]($total / 8)
    Write-Host ("$indent context ({0} bytes; slot starts at +0x{1:X2}):" -f $total, $slotByteOffset) -ForegroundColor DarkGray
    for ($qi = 0; $qi -lt $qwords; ++$qi) {
        $byteOff = $qi * 8
        $bytes = New-Object byte[] 8
        for ($bi = 0; $bi -lt 8; ++$bi) {
            $bytes[$bi] = [Convert]::ToByte($hex.Substring(($byteOff + $bi) * 2, 2), 16)
        }
        $v   = [BitConverter]::ToUInt64($bytes, 0)
        $lo32 = [BitConverter]::ToUInt32($bytes, 0)
        $hi32 = [BitConverter]::ToUInt32($bytes, 4)
        $marker = if ($byteOff -eq $slotByteOffset) { '>>' } else { '  ' }
        $colour = if ($byteOff -eq $slotByteOffset) { 'Cyan' } elseif ($byteOff -lt $slotByteOffset) { 'DarkGray' } else { 'Gray' }
        Write-Host ("$indent $marker +0x{0:X2}  0x{1:X16}    lo32=0x{2:X8} ({2,10:N0})   hi32=0x{3:X8}" -f `
            $byteOff, $v, $lo32, $hi32) -ForegroundColor $colour
    }
}

try {
    Write-Host ''
    Write-Host "==[ dumpLazyInitSlots  Limit=$Limit  OnlyNonZero=$OnlyNonZero ]==" -ForegroundColor Green

    $start = Get-Date
    $r = Send-Cmd 'dumpLazyInitSlots' @{
        limit       = $Limit
        bytesBefore = $BytesBefore
        bytesAfter  = $BytesAfter
        onlyNonZero = [bool]$OnlyNonZero
    } 1
    $elapsed = ((Get-Date) - $start).TotalMilliseconds

    if ($r.error) {
        Write-Host "ERROR: $($r.error)" -ForegroundColor Red
        return
    }

    Write-Host ("elapsed           : {0:N0} ms"     -f $elapsed)
    Write-Host ("totalSlots        : {0:N0}"        -f $r.totalSlots)
    Write-Host ("nonZeroSlots      : {0:N0}  ({1:N1}%)" -f $r.nonZeroSlots, ($r.nonZeroSlots * 100.0 / [math]::Max(1, $r.totalSlots)))
    Write-Host ("pointerLikeSlots  : {0:N0}  ({1:N1}%)" -f $r.pointerLikeSlots, ($r.pointerLikeSlots * 100.0 / [math]::Max(1, $r.totalSlots)))
    Write-Host ("returned          : {0}"           -f $r.returned)
    Write-Host ""

    $i = 0
    foreach ($s in $r.slots) {
        $i++
        $loc = $s.valueLocation
        $marker = switch ($loc) {
            'heap'             { '✓' }
            'in-module'        { '·' }
            'non-pointer-like' { '?' }
            default            { '·' }
        }
        $colour = switch ($loc) {
            'heap'             { 'Cyan' }
            'in-module'        { 'DarkGray' }
            'non-pointer-like' { 'Yellow' }
            default            { 'DarkGray' }
        }
        Write-Host ("[$i] $marker  slot={0}  cur={1}  ({2})" -f $s.slotAddress, $s.currentValue, $loc) -ForegroundColor $colour
        Write-Host ("    leaIP={0}  callIP={1}  callTarget={2}" -f $s.leaIP, $s.callIP, $s.callTarget) -ForegroundColor DarkGray
        if ($s.token) {
            $t = $s.token
            $resolved = if ($t.resolvedClassPtr) { " -> Il2CppClass*={0}" -f $t.resolvedClassPtr } else { '' }
            Write-Host ("    token: kind={0} ({1})  index={2}{3}" -f `
                $t.kind, $t.kindName, $t.index, $resolved) -ForegroundColor Magenta
        }
        Show-Context $s.contextHex $s.contextSlotOffset
        Write-Host ""
    }

    Write-Host '==[ NOTES ]==' -ForegroundColor Green
    Write-Host '- ">>" marks the slot itself (offset 0).'
    Write-Host '- valueLocation: "heap" = currentValue points outside GameAssembly.dll (likely Il2CppClass*).'
    Write-Host '                "in-module" = points into the module (likely a string literal / metadata constant — NOT a class).'
    Write-Host '                "non-pointer-like" = usually a token: see the token line.'
    Write-Host '- Focus on "heap" entries: those are most likely real lazy-init class-pointer cache slots.'
}
finally {
    $client.Close()
}
