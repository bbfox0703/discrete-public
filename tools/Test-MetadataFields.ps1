<#
.SYNOPSIS
    Dump every field of an IL2CPP type from global-metadata.dat.
    Includes const literals that the IL2CPP runtime strips from
    its field iterator.

.PARAMETER Namespace / Name
    Type to look up. Default: UnityEngine.Object.

.EXAMPLE
    .\tools\Test-MetadataFields.ps1
    .\tools\Test-MetadataFields.ps1 -Namespace UnityEngine -Name Vector3
    .\tools\Test-MetadataFields.ps1 -Namespace System -Name Int32
#>
[CmdletBinding()]
param(
    [string] $Namespace = 'UnityEngine',
    [string] $Name      = 'Object',
    [int]    $TimeoutMs = 3000
)

$ErrorActionPreference = 'Stop'

# The plain name can lead to another game, so it serves only when no game has its own pipe.
$names = @(if ($env:DISCRETE_PID) { "DiscreteBfx_$env:DISCRETE_PID" } else { Get-ChildItem '\\.\pipe\' | Where-Object Name -like 'DiscreteBfx_*' | ForEach-Object Name })
if ($names.Count -gt 1) { throw "Several games answer ($($names -join ', ')). Set `$env:DISCRETE_PID to the process id to test." }
$client = New-Object System.IO.Pipes.NamedPipeClientStream('.', $(if ($names) { $names[0] } else { 'DiscreteBfx' }), 'InOut')
try { $client.Connect($TimeoutMs) }
catch { throw "Pipe connect failed. Inject the DLL first via .\tools\Test-Handshake.ps1." }

$writer = New-Object System.IO.StreamWriter($client); $writer.AutoFlush = $true
$reader = New-Object System.IO.StreamReader($client)

try {
    $req = @{
        id   = 1
        cmd  = 'il2cppGetMetadataTypeFields'
        args = @{ namespace = $Namespace; name = $Name }
    } | ConvertTo-Json -Compress
    $writer.WriteLine($req)
    $line = $reader.ReadLine()
    if (-not $line) { throw 'Empty response' }
    $resp = $line | ConvertFrom-Json
    if ($resp.result.error) {
        Write-Host "ERROR: $($resp.result.error)" -ForegroundColor Red
        return
    }

    Write-Host ''
    Write-Host "$($resp.result.namespace).$($resp.result.name)" -ForegroundColor Cyan
    Write-Host ("  type_index : {0}" -f $resp.result.type_index)
    Write-Host ("  token      : 0x{0:X8}" -f $resp.result.token)
    Write-Host ("  flags      : 0x{0:X}" -f $resp.result.flags)
    Write-Host ("  field range: [{0} .. {1}) -- {2} fields" -f `
        $resp.result.field_start,
        ($resp.result.field_start + $resp.result.field_count),
        $resp.result.field_count)
    if ($null -ne $resp.result.registration_found) {
        $regTxt = if ($resp.result.registration_found) { 'YES' } else { 'no' }
        $clr = if ($resp.result.registration_found) { 'Green' } else { 'DarkYellow' }
        Write-Host ("  Il2CppMetadataRegistration: {0}" -f $regTxt) -ForegroundColor $clr
    }
    Write-Host ''

    foreach ($f in $resp.result.fields) {
        $hasDefault = if ($f.default) { 'CONST' } else { '     ' }
        '{0,4}  {1}  {2,-40}  type#{3}' -f $f.index, $hasDefault, $f.name, $f.type_index | Write-Host
        if ($f.default) {
            ('         hex16 = {0}   (raw_size={1}, data#{2})' -f `
                $f.default.raw_hex_first16, $f.default.raw_size, $f.default.data_index) | Write-Host
            if ($null -ne $f.default.type_tag) {
                $valTxt = if ($null -ne $f.default.value) { "= $($f.default.value)" } else { '(no decode)' }
                $encTxt = if ($f.default.enc_bytes) { "  enc=$($f.default.enc_bytes)B" } else { '' }
                ('         tag=0x{0:X2}  {1}{2}' -f $f.default.type_tag, $valTxt, $encTxt) `
                    | Write-Host -ForegroundColor Cyan
            }
            if ($f.default.decoded_string) {
                $s = $f.default.decoded_string
                if ($s.Length -gt 100) { $s = $s.Substring(0, 97) + '...' }
                '         string = "{0}"' -f $s | Write-Host -ForegroundColor Green
            }
        }
    }
}
finally {
    $client.Close()
}
