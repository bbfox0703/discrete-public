#!/usr/bin/env python3
"""The labels metadata-cli `symbols` writes, over a small synthetic metadata file and GameAssembly.dll.

    uv run python tools/verify/test_metadata_cli_symbols.py                       # build/cli-release/bin
    uv run python tools/verify/test_metadata_cli_symbols.py --cli-dir build/cli-debug/bin

A debugger keeps one address per name. Method tokens start again in every image, so two assemblies that declare the same
type give the same label; where the addresses differ it must say which assembly it is from, in all three files alike.

Exit code: 0 passed, 1 failed, 2 no metadata-cli.exe (run `build.cmd cli` first).
"""
from __future__ import annotations

import argparse
import json
import re
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))   # `python -I` leaves the script's own folder out
from test_metadata_cli_types import REPO, metadata  # noqa: E402

BASE = 0x180000000
SECTION_RVA, SECTION_FILE = 0x1000, 0x400

# (image, namespace, name, index of the declaring type), RVA of the type's one method, its label
CASES = [
    (("A.dll", "", "<Module>", None), 0x9000, "_Module___Run_t06000001"),            # one address, folded
    (("A.dll", "Game", "Player", None), 0x9010, "Game_Player__Run_t06000002_A"),
    (("A.dll", "", "Status", 1), 0x9020, "Game_Player_Status__Run_t06000003"),
    (("A.dll", "Game", "Enemy", None), 0x9030, "Game_Enemy__Run_t06000004"),
    (("A.dll", "", "Game_Player__Run_t06000002_D", None), 0x9060, "Game_Player__Run_t06000002_D__Run_t06000005"),
    (("B-1.dll", "", "<Module>", None), 0x9000, "_Module___Run_t06000001"),
    (("B-1.dll", "Game", "Player", None), 0x9040, "Game_Player__Run_t06000002_B_1_rva9040"),
    (("B.1.dll", "", "<Module>", None), 0x9000, "_Module___Run_t06000001"),
    (("B.1.dll", "Game", "Player", None), 0x9050, "Game_Player__Run_t06000002_B_1_rva9050"),
    (("C.dll", "", "<Module>", None), 0x9000, "_Module___Run_t06000001"),
    (("C.dll", "Game", "Player", None), 0x9010, "Game_Player__Run_t06000002_C"),     # folded with A's, still named apart
    # An assembly whose name makes the label of a method of A.dll, which keeps it.
    (("D__Run_t06000005.dll", "", "<Module>", None), 0x9000, "_Module___Run_t06000001"),
    (("D__Run_t06000005.dll", "Game", "Player", None), 0x9070, "Game_Player__Run_t06000002_D__Run_t06000005_rva9070"),
]


def game_assembly() -> bytes:
    """A PE32+ with one data section: per image a codeGenModule {name, method count, method pointers}, and the array."""
    data = bytearray()

    def put(blob: bytes) -> int:
        data.extend(bytes(-len(data) % 8))
        data.extend(blob)
        return BASE + SECTION_RVA + len(data) - len(blob)

    modules = []
    for image in dict.fromkeys(row[0] for row, _, _ in CASES):
        pointers = [BASE + rva for row, rva, _ in CASES if row[0] == image]
        name_at, table_at = put(image.encode() + b"\0"), put(struct.pack(f"<{len(pointers)}Q", *pointers))
        modules.append(put(struct.pack("<QQQ", name_at, len(pointers), table_at)))
    put(bytes(8) + struct.pack(f"<{len(modules)}Q", *modules) + bytes(8))

    headers = bytearray(SECTION_FILE)
    struct.pack_into("<2s", headers, 0, b"MZ")
    struct.pack_into("<I", headers, 0x3C, 0x40)
    struct.pack_into("<4sHHIIIHH", headers, 0x40, b"PE\0\0", 0x8664, 1, 0, 0, 0, 240, 0x2022)
    optional = 0x40 + 24
    struct.pack_into("<H", headers, optional, 0x20B)
    struct.pack_into("<Q", headers, optional + 24, BASE)
    struct.pack_into("<I", headers, optional + 56, 0x10000)
    struct.pack_into("<8sIIIIIIHHI", headers, optional + 240, b".data", len(data), SECTION_RVA, len(data), SECTION_FILE,
                     0, 0, 0, 0, 0xC0000040)
    return bytes(headers + data)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--cli-dir", default=str(REPO / "build" / "cli-release" / "bin"))
    exe = Path(ap.parse_args().cli_dir) / "metadata-cli.exe"
    if not exe.is_file():
        print(f"missing {exe} -- run `build.cmd cli` first", file=sys.stderr)
        return 2

    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        (root / "global-metadata.dat").write_bytes(metadata([row for row, _, _ in CASES]))
        (root / "GameAssembly.dll").write_bytes(game_assembly())
        p = subprocess.run([str(exe), "symbols", str(root / "GameAssembly.dll"), str(root / "global-metadata.dat"),
                            str(root / "out")], capture_output=True, text=True, encoding="utf-8", check=False)
        if p.returncode != 0:
            print(f"FAIL: symbols: exit code {p.returncode}: {p.stderr}")
            return 1
        dd64 = json.loads((root / "out.dd64").read_text(encoding="utf-8"))
        ghidra = (root / "out.ghidra.txt").read_text(encoding="utf-8")
        idc = (root / "out.idc").read_text(encoding="utf-8")

    got = {
        "dd64": [(x["text"], int(x["address"], 16)) for x in dd64["labels"]],
        "ghidra": [(label, int(at, 16) - BASE) for label, at, _ in map(str.split, ghidra.splitlines())],
        "idc": [(label, int(at, 16) - BASE) for at, label in re.findall(r'MakeName\((\w+), "(.*?)"\);', idc)],
    }
    want = [(label, rva) for _, rva, label in CASES]
    failed = 0
    # Only one row of an address may name its function; a second would take the name away.
    seen: set[int] = set()
    want_kinds = []
    for _, rva, _ in CASES:
        want_kinds.append("l" if rva in seen else "f")
        seen.add(rva)
    kinds = [line.split()[2] for line in ghidra.splitlines()]
    if kinds != want_kinds or "l" not in kinds:
        failed += 1
        print(f"FAIL: ghidra: types {kinds}, want {want_kinds}")
    for name, rows in got.items():
        if rows != want:
            failed += 1
            print(f"FAIL: {name}:")
            for g, w in zip(rows, want):
                print(f"    {'  ' if g == w else '->'} got {g[0]} @ {g[1]:#x}, want {w[0]} @ {w[1]:#x}")
            if len(rows) != len(want):
                print(f"    {len(rows)} rows, want {len(want)}")
    print(f"test_metadata_cli_symbols: {len(got) + 1 - failed}/{len(got) + 1} checks passed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
