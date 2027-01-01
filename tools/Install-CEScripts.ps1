<#
.SYNOPSIS
    Deploy Discrete Lua scripts + DLLs into Cheat Engine's discrete folder.

.DESCRIPTION
    Copies every *.lua bridge script + the backend DLLs
    (Discrete-Mono, Discrete-IL2CPP and the 32-bit x86\Discrete-Mono) into
    <CE-install>\discrete\ so CE Lua's `dofile` can pick them up. Lua list is
    glob-driven, so new scripts ship automatically without editing this file.

    Two source modes:
      * release  Copy *.lua + DLLs from dist/ — use post-build.cmd. (Default.)
      * scripts  Copy *.lua from scripts/ + DLLs from dist/ — use during live
                 iteration on the Lua bridge without re-running build.cmd.

    CE typically lives in C:\Program Files\Cheat Engine which requires admin.
    The script detects this and self-elevates via Start-Process -Verb RunAs.

    Exit code: 0 when every file was copied, by this process or the elevated one.

.PARAMETER CePath
    Cheat Engine install directory. If omitted, the script tries (in order):
      1. $env:CE_PATH
      2. C:\Program Files\Cheat Engine
      3. C:\Program Files (x86)\Cheat Engine
    The chosen directory must contain cheatengine-x86_64.exe.

.PARAMETER Mode
    'release' (default) or 'scripts'. See description.

.PARAMETER Force
    Reserved — overwrite-without-prompt is already the default. Kept for
    forward-compat.

.EXAMPLE
    .\tools\Install-CEScripts.ps1
    .\tools\Install-CEScripts.ps1 -Mode scripts
    .\tools\Install-CEScripts.ps1 -CePath 'D:\Tools\CE'
#>

[CmdletBinding()]
param(
    [string]$CePath,

    [ValidateSet('release', 'scripts')]
    [string]$Mode = 'release',

    [switch]$Force,

    # Internal — set when the script re-launches itself elevated. Don't pass
    # manually.
    [switch]$IsElevatedRelaunch
)

$ErrorActionPreference = 'Stop'
$RepoRoot = Split-Path -Parent $PSScriptRoot

function Write-Step([string]$Text) { Write-Host ">> $Text" -ForegroundColor Yellow }
function Write-Ok  ([string]$Text) { Write-Host "   [OK] $Text" -ForegroundColor Green }
function Write-Fail([string]$Text) { Write-Host "   [FAIL] $Text" -ForegroundColor Red }
function Write-Info([string]$Text) { Write-Host "   $Text" -ForegroundColor Gray }

# The elevated window closes with the script, so its last message needs a pause.
function Wait-ElevatedWindow {
    Write-Host '  (Elevated window — press Enter to close)' -ForegroundColor DarkGray
    [void](Read-Host)
}

trap {
    if ($IsElevatedRelaunch) {
        Write-Fail "$_"
        Wait-ElevatedWindow
        exit 1
    }
    break   # the caller gets the error
}

# One argument of a native command line. A backslash before the closing quote would
# escape it, so trailing ones are doubled; D:\ stays a root that way.
function Format-NativeArgument {
    param([string]$Value)
    return '"' + ($Value -replace '(\\+)$', '$1$1') + '"'
}

# ---------------------------------------------------------------------------
# Resolve CE install directory
# ---------------------------------------------------------------------------
function Resolve-CePath {
    param([string]$Override)

    $candidates = @()
    if ($Override)         { $candidates += $Override }
    if ($env:CE_PATH)      { $candidates += $env:CE_PATH }
    $candidates += 'C:\Program Files\Cheat Engine'
    $candidates += 'C:\Program Files (x86)\Cheat Engine'

    foreach ($c in $candidates) {
        if (-not $c) { continue }
        $exe = Join-Path $c 'cheatengine-x86_64.exe'
        if (Test-Path $exe) { return (Resolve-Path $c).Path }
    }

    throw "Could not locate Cheat Engine install. Tried: $($candidates -join ', '). Set CE_PATH env var or pass -CePath."
}

$cePath        = Resolve-CePath -Override $CePath
$discreteDir   = Join-Path $cePath 'discrete'
$distDir       = Join-Path $RepoRoot 'dist'
$scriptsDir    = Join-Path $RepoRoot 'scripts'

Write-Step 'Resolved paths'
Write-Info ("CE install:  {0}" -f $cePath)
Write-Info ("Target dir:  {0}" -f $discreteDir)
Write-Info ("Source mode: {0}" -f $Mode)

# ---------------------------------------------------------------------------
# Build file list per mode
#
# Lua scripts are picked up by glob (`*.lua`) — the same convention the dist
# copy uses — so a new script is deployed without touching this file. DLL
# names are enumerated since the dist tree contains other DLLs
# we don't want to deploy into CE — Skia, HarfBuzz, Avalonia native libs.
# Name is the path below the target dir: the 32-bit DLL has the file name of the
# 64-bit one, and discrete_utils.lua looks for it under x86\.
# ---------------------------------------------------------------------------
$sourceFiles = New-Object System.Collections.Generic.List[object]

$dllNames = @('Discrete-Mono.dll', 'Discrete-IL2CPP.dll', 'x86\Discrete-Mono.dll')

function Add-LuaScriptsFromDir {
    param([string]$Dir, [System.Collections.Generic.List[object]]$Sink)
    if (-not (Test-Path $Dir)) { return 0 }
    $found = Get-ChildItem -Path $Dir -Filter '*.lua' -File -ErrorAction SilentlyContinue
    foreach ($f in $found) { $Sink.Add([pscustomobject]@{ Path = $f.FullName; Name = $f.Name }) }
    return $found.Count
}

switch ($Mode) {
    'release' {
        if (-not (Test-Path $distDir)) {
            throw "dist\ not found at $distDir. Run build.cmd first, or use -Mode scripts for live-iteration deploys."
        }
        $luaCount = Add-LuaScriptsFromDir -Dir $distDir -Sink $sourceFiles
        if ($luaCount -eq 0) {
            Write-Warning "No *.lua found in dist\ — did the build complete?"
        }
        foreach ($n in $dllNames) {
            $f = Join-Path $distDir $n
            if (Test-Path $f) { $sourceFiles.Add([pscustomobject]@{ Path = $f; Name = $n }) }
            else              { Write-Warning "Skipping missing $n in dist\" }
        }
    }
    'scripts' {
        # Lua from scripts/ (live edits), DLLs still come from dist/
        $luaCount = Add-LuaScriptsFromDir -Dir $scriptsDir -Sink $sourceFiles
        if ($luaCount -eq 0) {
            Write-Warning "No *.lua found in scripts\ — repo layout looks wrong."
        }
        foreach ($n in $dllNames) {
            $f = Join-Path $distDir $n
            if (Test-Path $f) { $sourceFiles.Add([pscustomobject]@{ Path = $f; Name = $n }) }
            else              { Write-Warning "Skipping missing $n in dist\ (build the DLL first)" }
        }
    }
}

if ($sourceFiles.Count -eq 0) {
    throw "No source files resolved. Nothing to copy."
}

# ---------------------------------------------------------------------------
# Self-elevate if the target tree isn't writable
# ---------------------------------------------------------------------------
function Test-WriteAccess {
    param([string]$Dir)

    # Walk up until we hit an existing dir, then probe with a temp file.
    $probe = $Dir
    while ($probe -and -not (Test-Path $probe)) { $probe = Split-Path -Parent $probe }
    if (-not $probe) { return $false }

    try {
        $temp = Join-Path $probe (".discrete-write-test-{0}.tmp" -f ([Guid]::NewGuid().ToString('N')))
        New-Item -Path $temp -ItemType File -Force | Out-Null
        Remove-Item -Path $temp -Force
        return $true
    } catch {
        return $false
    }
}

$writable = Test-WriteAccess -Dir $discreteDir
$isAdmin  = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
              [Security.Principal.WindowsBuiltInRole]::Administrator)

if (-not $writable) {
    if ($isAdmin) {
        # We're already elevated and still can't write — surface that, don't loop.
        throw "Already elevated but cannot write to $discreteDir. Check folder ACLs."
    }
    if ($IsElevatedRelaunch) {
        # Sanity: avoid infinite re-elevation loops.
        throw "Re-elevation didn't yield write access to $discreteDir. Aborting."
    }

    Write-Step 'Need admin to write to Program Files — re-launching elevated...'
    $argList = @(
        '-NoProfile',
        '-ExecutionPolicy', 'Bypass',
        '-File', (Format-NativeArgument $PSCommandPath),
        '-CePath', (Format-NativeArgument $cePath),
        '-Mode',   $Mode,
        '-IsElevatedRelaunch'
    )
    if ($Force) { $argList += '-Force' }

    $elevated = Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList $argList -Wait -PassThru
    $code = $elevated.ExitCode
    if ($null -eq $code) { $code = 1 }   # "exit $null" would report success
    if ($code -ne 0) {
        Write-Fail "The elevated copy failed, or its window was closed before Enter (exit code $code)."
    }
    exit $code
}

# ---------------------------------------------------------------------------
# Copy
# ---------------------------------------------------------------------------
if (-not (Test-Path $discreteDir)) {
    Write-Step "Creating $discreteDir"
    New-Item -Path $discreteDir -ItemType Directory -Force | Out-Null
}

Write-Step ("Deploying {0} file(s) to {1}" -f $sourceFiles.Count, $discreteDir)
$copied = 0
foreach ($src in $sourceFiles) {
    $dest = Join-Path $discreteDir $src.Name
    $destDir = Split-Path -Parent $dest
    if (-not (Test-Path $destDir)) { New-Item -Path $destDir -ItemType Directory -Force | Out-Null }
    Copy-Item -Path $src.Path -Destination $dest -Force
    $sz = '{0:N1} KB' -f ((Get-Item $dest).Length / 1KB)
    Write-Ok ("{0,-30}  {1}" -f $src.Name, $sz)
    $copied++
}

Write-Host ''
Write-Step ("Done. {0} file(s) deployed." -f $copied)
Write-Host ''
Write-Host '  Next step in CE:' -ForegroundColor Cyan
Write-Host ('    dofile([[{0}\unity_dump.lua]])' -f $discreteDir) -ForegroundColor White
Write-Host ''

if ($IsElevatedRelaunch) { Wait-ElevatedWindow }

# Said outright: without it a caller reads the exit code of whatever native
# program it ran before.
exit 0
