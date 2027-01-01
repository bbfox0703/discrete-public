#!/usr/bin/env python3
"""Checks tools/Install-CEScripts.ps1 without running it.

    uv run python tools/verify/test_install_ce_scripts.py

The script copies into a Cheat Engine install and may ask for elevation, so it is never
started here. Windows PowerShell parses it; then:
  1. Its quoting function is called alone, and the result goes through a real
     Start-Process into a child process that reports the arguments it received.
  2. The parsed script is asked what the elevated window and the exit code depend on:
     the arguments of the relaunch, the -PassThru, the trap and the last statement.
  3. The 32-bit Mono DLL is deployed under the name the bridge looks for.

NOT covered: the UAC prompt, the elevated process, and the copy itself.

Exit code: 0 passed, 2 not Windows (skipped), anything else failed.
"""

from __future__ import annotations

import json
import os
import subprocess
import sys
import tempfile
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
SCRIPT = REPO_ROOT / "tools" / "Install-CEScripts.ps1"

PATHS = [
    r"C:\My Projects\discrete\tools\Install-CEScripts.ps1",
    r"C:\Plain\tools\Install-CEScripts.ps1",
    "C:\\Program Files\\Cheat Engine\\",
    r"C:\Program Files\Cheat Engine",
    "D:\\",
]

# One line each: PARSE leaves the script's syntax tree in $a.
PARSE = ("$t = $null; $e = $null; $a = [Management.Automation.Language.Parser]::ParseFile("
         "$env:T_SCRIPT, [ref]$t, [ref]$e); if ($e.Count) { throw $e[0].Message }; ")
ROUND_TRIP = (PARSE + "$f = $a.Find({ $args[0].Name -eq 'Format-NativeArgument' }, $true).Body.GetScriptBlock(); "
              "$list = @('-I', (& $f $env:T_CHILD), (& $f $env:T_OUT)); "
              "$env:T_PATHS -split '\\|' | ForEach-Object { $list += (& $f $_); $list += 'end' }; "
              "$p = Start-Process -FilePath $env:T_PYTHON -ArgumentList $list -WindowStyle Hidden -Wait -PassThru; "
              "exit $p.ExitCode")
SHAPE = (PARSE + "$start = $a.Find({ $args[0].GetType().Name -eq 'CommandAst' -and "
         "$args[0].GetCommandName() -eq 'Start-Process' }, $true); "
         "$assign = $a.FindAll({ $args[0].GetType().Name -eq 'AssignmentStatementAst' }, $true); "
         "[Console]::OutputEncoding = [Text.Encoding]::UTF8; "
         "@{ start = $start.Extent.Text; trap = \"$($a.EndBlock.Traps)\"; "
         "last = $a.EndBlock.Statements[-1].Extent.Text; "
         "relaunch = \"$($assign | Where-Object { $_.Left.Extent.Text -eq '$argList' } | Select-Object -First 1)\"; "
         "dlls = \"$($assign | Where-Object { $_.Left.Extent.Text -eq '$dllNames' })\" } | ConvertTo-Json -Compress")

CHILD = "import json, sys; json.dump(sys.argv[2:], open(sys.argv[1], 'w', encoding='utf-8'))"

failures = 0


def check(cond: bool, msg: str) -> None:
    global failures
    if not cond:
        failures += 1
        print(f"FAIL: {msg}", file=sys.stderr)


def powershell(command: str, **env: str) -> str:
    proc = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
                          env={**os.environ, "T_SCRIPT": str(SCRIPT), **env},
                          capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=120)
    if proc.returncode != 0:
        raise SystemExit(f"FAIL: powershell.exe exited with {proc.returncode}\n{proc.stdout}{proc.stderr}")
    return proc.stdout


def main() -> int:
    if os.name != "nt":
        print("SKIP: Windows PowerShell is needed", file=sys.stderr)
        return 2

    with tempfile.TemporaryDirectory(prefix="install ce ") as tmp:
        child, out = Path(tmp, "child.py"), Path(tmp, "argv.json")
        child.write_text(CHILD, encoding="utf-8")
        powershell(ROUND_TRIP, T_CHILD=str(child), T_OUT=str(out), T_PATHS="|".join(PATHS), T_PYTHON=sys.executable)
        got = json.loads(out.read_text(encoding="utf-8"))
    want = [arg for path in PATHS for arg in (path, "end")]
    check(got == want, f"a path reaches the child as it is: got {got}, want {want}")

    shape = json.loads(powershell(SHAPE))
    check("-NoExit" not in shape["relaunch"], "the elevated window ends with the script, so -Wait returns")
    for value in ("$PSCommandPath", "$cePath"):
        check(f"(Format-NativeArgument {value})" in shape["relaunch"], f"{value} is quoted: {shape['relaunch']}")
    check("-PassThru" in shape["start"] and "-Wait" in shape["start"], f"its exit code is read: {shape['start']}")
    trap = shape["trap"]
    check(0 < trap.find("Wait-ElevatedWindow") < trap.find("exit 1") < trap.find("break"),
          f"a failure pauses the elevated window, then fails: {trap!r}")
    check(shape["last"] == "exit 0", f"a finished copy says so: {shape['last']!r}")

    wanted = (REPO_ROOT / "scripts" / "discrete_utils.lua").read_text(encoding="utf-8")
    check(r"'x86\Discrete-Mono.dll'" in shape["dlls"] and r'"x86\\Discrete-Mono.dll"' in wanted,
          f"the 32-bit DLL goes where discrete_utils.lua looks: {shape['dlls']}")

    if failures == 0:
        print("OK: Install-CEScripts.ps1")
    return 1 if failures else 0


if __name__ == "__main__":
    raise SystemExit(main())
