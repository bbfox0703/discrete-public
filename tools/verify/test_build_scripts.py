#!/usr/bin/env python3
"""What build.cmd, build.ps1 and two of the tools/*.ps1 scripts decide, without building, injecting or dumping anything.

    uv run python tools/verify/test_build_scripts.py

build.cmd runs as a copy whose PowerShell line only prints. Of the .ps1 files one function at a time is taken out of the
script and run in Windows PowerShell with the functions it calls replaced.

Exit code: 0 passed, 1 failed.
"""
from __future__ import annotations

import concurrent.futures
import re
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
failed = checks = 0


def check(what: str, got: object, want: object) -> None:
    global failed, checks
    checks += 1
    if got != want:
        failed += 1
        print(f"FAIL: {what}: got {got!r}, want {want!r}")


def quoted(value: object) -> str:
    return "'" + str(value).replace("'", "''") + "'"


def run_function(script: str, name: str, before: str, call: str) -> subprocess.CompletedProcess[str]:
    """`call`, with function `name` of a .ps1 file defined and `before` run first."""
    command = (f"$ErrorActionPreference = 'Stop'; [Console]::OutputEncoding = [Text.Encoding]::UTF8; {before}; "
               f"$ast = [Management.Automation.Language.Parser]::ParseFile({quoted(REPO / script)}, [ref]$null, [ref]$null); "
               f"$fn = $ast.Find({{ $args[0] -is [Management.Automation.Language.FunctionDefinitionAst] -and "
               f"$args[0].Name -eq {quoted(name)} }}, $true); "
               f". ([scriptblock]::Create($fn.Extent.Text)); {call}")
    return subprocess.run(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", command],
                          stdin=subprocess.DEVNULL, capture_output=True, text=True, encoding="utf-8", errors="replace")


def test_build_cmd(tmp: Path) -> None:
    text = (REPO / "build.cmd").read_text(encoding="utf-8")
    text, replaced = re.subn(r"^powershell (.*)$", r"echo RUN \1", text, flags=re.M)
    check("build.cmd has one PowerShell line", replaced, 1)
    folder = tmp / "copy (1)"   # a name that closes a block of the script when it is expanded there
    folder.mkdir()
    copy = folder / "build.cmd"
    copy.write_bytes(text.replace("\n", "\r\n").encode())

    def run(*args: str) -> tuple[int, str | None, str]:
        """Exit code, the arguments build.ps1 would get up to the log file, and everything printed."""
        p = subprocess.run(["cmd", "/d", "/c", str(copy), *args], cwd=tmp, stdin=subprocess.DEVNULL,
                           capture_output=True, text=True, errors="replace")
        m = re.search(r"^RUN .*build\.ps1\"(.*?)-LogFile", p.stdout, re.M)
        return p.returncode, " ".join(m[1].split()) if m else None, p.stdout

    for args, want in [
        ([], "-Mode Release -Target All -Backend Both"),
        (["dll"], "-Mode Release -Target DLL -Backend Both"),
        (["Il2Cpp"], "-Mode Release -Target DLL -Backend IL2CPP"),
        (["mono", "debug"], "-Mode Debug -Target DLL -Backend Mono"),
        (["publish", "clean"], "-Mode Publish -Target All -Backend Both -Clean"),
    ]:
        code, got, out = run(*args)
        check(f"build {args}", (code, got), (0, want))
        check(f"build {args}: the hint for a run without arguments", ("No arguments" in out, "build mono " in out),
              (not args, not args))
    for args in (["/?"], ["clean", "/?"], ["dll", "/?"], ["/?", "clean"], ["-h"], ["clean", "--help"]):
        code, got, out = run(*args)
        check(f"build {args} prints the usage", (code, got, "Usage: build" in out, "ERROR" in out), (0, None, True, False))
    code, got, out = run("clean", "nonsense")
    check("build clean nonsense", (code, got, "Unknown argument 'nonsense'" in out), (1, None, True))


def test_dll_legs() -> None:
    """The x64 / x86 builds of Build-Dll. The x86 leg of `Both` is a child process, here one that only prints."""
    stubs = ("function Write-Info { }; function Write-Banner { }; $Mode = 'Release'; $PSCommandPath = 'CHILD'; "
             "function Build-DllForArch($Arch, $BackendForArch) { [Console]::WriteLine(\"$Arch $BackendForArch\"); $true }")
    for arch, backend, want in [
        ("Both", "IL2CPP", ["x64 IL2CPP"]),
        ("x86", "IL2CPP", []),
        ("x64", "IL2CPP", ["x64 IL2CPP"]),
        ("x86", "Both", ["x86 Mono"]),
        ("x64", "Mono", ["x64 Mono"]),
    ]:
        p = run_function("build.ps1", "Build-Dll", f"{stubs}; $Arch = '{arch}'; $Backend = '{backend}'",
                         "'result ' + (Build-Dll)")
        check(f"Build-Dll -Arch {arch} -Backend {backend}", p.stdout.split("\n")[:-1], [*want, "result True"])


def test_inject_dll(tmp: Path) -> None:
    mono, il2cpp = "Discrete-Mono.dll", "Discrete-IL2CPP.dll"

    def find(root: Path, backend: str, is32: bool, rest: str = "") -> tuple[int, str]:
        p = run_function("tools/Inject-Dll.ps1", "Find-InjectDll", "",
                         f"try {{ Find-InjectDll -Root {quoted(root)} -Backend {backend} -Is32Bit ${is32} {rest} }} "
                         f"catch {{ \"$_\"; exit 3 }}")
        return p.returncode, p.stdout.strip().replace("\r\n", "\n")

    def put(path: Path) -> str:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(b"")
        return str(path)

    root = tmp / "nothing built"
    root.mkdir()
    for backend, is32, places in [("Mono", False, ["dist\\" + mono, "build\\dll-mono-release-x64\\bin\\" + mono]),
                                  ("IL2CPP", False, ["dist\\" + il2cpp]), ("Mono", True, ["dist\\x86\\" + mono])]:
        code, out = find(root, backend, is32)
        check(f"no DLL, {backend}, 32-bit {is32}", (code, "Build first" in out, [str(root / x) in out for x in places]),
              (3, True, [True] * len(places)))

    root = tmp / "x86 [only]"
    x86 = put(root / "dist" / "x86" / mono)
    check("a 32-bit target with the x86 build alone", find(root, "Mono", True), (0, x86))
    check("a 64-bit target never gets the x86 build", find(root, "Mono", False)[0], 3)
    built = put(root / "build" / "dll-mono-release-x64" / "bin" / mono)
    check("the x64 build folder", find(root, "Mono", False), (0, built))
    dist = put(root / "dist" / mono)
    check("dist before the build folder", find(root, "Mono", False), (0, dist))
    check("a 32-bit target keeps the x86 build", find(root, "Mono", True), (0, x86))
    own = put(tmp / "own" / mono)
    check("-BuildDir", find(root, "Mono", False, f"-BuildDir {quoted(tmp / 'own')}"), (0, own))
    check("-DllPath", find(root, "Mono", True, f"-DllPath {quoted(own)}"), (0, own))
    code, out = find(root, "Mono", False, f"-DllPath {quoted(tmp / 'gone.dll')}")
    check("a missing -DllPath is named", (code, str(tmp / "gone.dll") in out), (3, True))


def test_heap_histogram(tmp: Path) -> None:
    """Every row of `dumpheap -stat` counts as a type, whatever separates the groups of its numbers."""
    dump = tmp / "x.dmp"
    dump.write_bytes(b"")
    for what, sep in [("comma", ","), ("dot", "."), ("no-break space", "\u00a0"), ("narrow no-break space", "\u202f")]:
        rows = [f"7ffa1c2d{i:04x} {count:>12} {size:>14} Some.Type{i}" for i, (count, size) in enumerate(
            (f"{c:,}".replace(",", sep), f"{s:,}".replace(",", sep))
            for c, s in [(1, 24), (999, 48000), (1000, 64000), (1234567, 98765432)])]
        lines = ["Statistics:", "          MT        Count      TotalSize Class Name", *rows, "Total 1,236,567 objects",
                 "", "Fragmented blocks larger than 0.5 MB:", "         Address           Size      Followed By",
                 *(f"01f2a00{i}0000 {f'{600000 + i:,}'.replace(',', sep):>14}     01f2b0000028 Some.Type{i}" for i in range(4))]
        array = ",".join(quoted(line) for line in lines)
        p = run_function("tools/Capture-DotnetDump.ps1", "Invoke-Analyze",
                         f"function Write-Section {{ }}; function dotnet-dump {{ {array} }}",
                         f"Invoke-Analyze -file {quoted(dump)} -top 3 -pattern 'nothing'")
        shown = [line.rstrip("\r") for line in p.stdout.split("\n") if "Some.Type" in line or "Total " in line]
        check(f"the three largest types, {what}", shown, rows[1:])


def main() -> int:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        with concurrent.futures.ThreadPoolExecutor() as pool:
            for job in [pool.submit(test_build_cmd, root), pool.submit(test_dll_legs),
                        pool.submit(test_inject_dll, root), pool.submit(test_heap_histogram, root)]:
                job.result()
    print(f"test_build_scripts: {checks - failed}/{checks} checks passed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
