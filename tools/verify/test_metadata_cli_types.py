#!/usr/bin/env python3
"""How metadata-cli `type` / `method` find the type a user names, over a small synthetic metadata file.

    uv run python tools/verify/test_metadata_cli_types.py                       # build/cli-release/bin
    uv run python tools/verify/test_metadata_cli_types.py --cli-dir build/cli-debug/bin

A name is not an identity: a nested type has an empty namespace and a leaf name, and two images may declare the same
full name. Such a name must be refused with every type listed, and the spellings listed must each lead somewhere.

Exit code: 0 passed, 1 failed, 2 no metadata-cli.exe (run `build.cmd cli` first).
"""
from __future__ import annotations

import argparse
import json
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]

# Offsets of each table's (offset, size) pair in the v29 header (dll/rust/src/metadata/layout.rs, header_v29).
STRINGS, METHODS, FIELDS, NESTED, TYPES, IMAGES, HEADER_SIZE = 24, 48, 96, 128, 160, 168, 184

# (image, namespace, name, index of the declaring type)
ROWS = [
    ("A.dll", "", "<Module>", None),
    ("A.dll", "Game", "Player", None),
    ("A.dll", "", "Status", 1),
    ("A.dll", "Game", "Enemy", None),
    ("A.dll", "", "Status", 3),
    ("A.dll", "", "Only", 3),
    ("B.dll", "", "<Module>", None),
    ("B.dll", "Game", "Player", None),
    ("B.dll", "", "Status", None),
]


def metadata(rows: list[tuple] = ROWS) -> bytes:
    """A v29 file with one field and one method `Run` per type. Tokens start again in every image."""
    heap = bytearray(b"\0")

    def name(text: str) -> int:
        if not text:
            return 0
        heap.extend(text.encode() + b"\0")
        return len(heap) - len(text.encode()) - 1

    children = [[i for i, r in enumerate(rows) if r[3] == t] for t in range(len(rows))]
    nested, types, fields, methods = [], b"", b"", b""
    for t, (_, ns, leaf, _) in enumerate(rows):
        row = bytearray(88)
        struct.pack_into("<iiii", row, 0, name(leaf), name(ns), 0, -1)
        struct.pack_into("<ii", row, 32, t, t)                  # first field, first method
        struct.pack_into("<i", row, 48, len(nested))
        struct.pack_into("<HHHHH", row, 64, 1, 0, 1, 0, len(children[t]))   # methods, -, fields, -, nested types
        first_of_image = next(i for i, r in enumerate(rows) if r[0] == rows[t][0])
        struct.pack_into("<I", row, 84, 0x02000001 + t - first_of_image)
        types += row
        nested += children[t]
        fields += struct.pack("<iiI", name(f"field{t}"), 0, 0x04000001 + t - first_of_image)
        methods += struct.pack("<iiiiiIHHHH", name("Run"), t, 0, 0, -1, 0x06000001 + t - first_of_image, 0, 0, 0, 0)
    images = b""
    for image in dict.fromkeys(r[0] for r in rows):
        own = [i for i, r in enumerate(rows) if r[0] == image]
        images += struct.pack("<iiiI", name(image), 0, own[0], len(own)) + bytes(24)

    out = bytearray(HEADER_SIZE)
    struct.pack_into("<Ii", out, 0, 0xFAB11BAF, 29)
    for at, table in ((STRINGS, bytes(heap)), (METHODS, methods), (FIELDS, fields), (TYPES, types), (IMAGES, images),
                      (NESTED, struct.pack(f"<{len(nested)}i", *nested))):
        struct.pack_into("<ii", out, at, len(out), len(table))
        out += table
    return bytes(out)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--cli-dir", default=str(REPO / "build" / "cli-release" / "bin"))
    exe = Path(ap.parse_args().cli_dir) / "metadata-cli.exe"
    if not exe.is_file():
        print(f"missing {exe} -- run `build.cmd cli` first", file=sys.stderr)
        return 2

    failed = checks = 0
    with tempfile.TemporaryDirectory() as tmp:
        spec = Path(tmp) / "global-metadata.dat"
        spec.write_bytes(metadata())

        def ask(command: str, ns: str, name: str) -> tuple[int, int | None, str]:
            """Exit code, the row the answer is about (by its own field or method), and stderr."""
            args = [str(exe), "--no-binary", command, str(spec), ns, name] + (["Run"] if command == "method" else [])
            p = subprocess.run(args, capture_output=True, text=True, encoding="utf-8", check=False)
            if p.returncode != 0:
                return p.returncode, None if p.stdout == "" else -1, p.stderr
            doc = json.loads(p.stdout)
            return 0, (doc["fields"] if command == "type" else doc["overloads"])[0]["index"], p.stderr

        def listed(err: str) -> list[str]:
            return [line for line in err.splitlines() if line.startswith("  ")]

        def check(what: str, got: object, want: object) -> None:
            nonlocal failed, checks
            checks += 1
            if got != want:
                failed += 1
                print(f"FAIL: {what}: got {got!r}, want {want!r}")

        for command in ("type", "method"):
            for ns, name, row in [
                ("Game", "Enemy", 3),               # unique
                ("", "Only", 5),                    # unique leaf of a nested type
                ("Game", "Player/Status", 2),       # the namespace is the outermost type's
                ("Game", "Enemy/Status", 4),
                ("", "index:2", 2),
                ("-", "index:2", 2),
                ("", "index:7", 7),
                ("Game", "index:8", 8),
            ]:
                check(f"{command} {ns!r} {name!r}", ask(command, ns, name)[:2], (0, row))

            code, out, err = ask(command, "", "Status")
            check(f"{command} Status is refused, with nothing on stdout", (code, out), (1, None))
            check(f"{command} Status lists every type", listed(err), [
                '  index:2  A.dll  "Game" "Player/Status"',
                '  index:4  A.dll  "Game" "Enemy/Status"',
                '  index:8  B.dll  "" "Status"',
            ])
            code, out, err = ask(command, "Game", "Player")
            check(f"{command} Game.Player in two images is refused", (code, out), (1, None))
            check(f"{command} Game.Player lists both images", listed(err), [
                '  index:1  A.dll  "Game" "Player"',
                '  index:7  B.dll  "Game" "Player"',
            ])
            for ns, name in [("", "Player/Status"), ("Game", "Status"), ("Game", "Player/Only"),
                             ("", "index:9"), ("", "index:-1"), ("", "index:2x"), ("", "index:")]:
                code, out, err = ask(command, ns, name)
                check(f"{command} {ns!r} {name!r} is not found",
                      (code, out, err.splitlines()[-1]), (1, None, f"metadata-cli: type not found: {ns}.{name}"))

    print(f"test_metadata_cli_types: {checks - failed}/{checks} checks passed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
