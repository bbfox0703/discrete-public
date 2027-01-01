#!/usr/bin/env python3
"""Mono runtime samples: a game's own mono-2.0-bdwgc.dll or mono.dll, kept in the private repository.

    uv run python -I tools/verify/mono_runtime_samples.py list                 # unpack them, print the DLL paths
    uv run python -I tools/verify/mono_runtime_samples.py add <dll> --game <name> --unity <version>
    uv run python -I tools/verify/mono_runtime_samples.py check                # unpack + the export facts (a gate)

What the Mono backend assumes about a runtime's exports has to hold for the runtime a game ships, and that runtime is
Unity's build of Mono, not a published one. The DLL is packed unchanged into the private companion repository
(mono-runtimes/<id>.tar.xz plus mono-runtimes/manifest.json) and unpacked into out/mono-runtime-samples/<id>/
(git-ignored) beside a sample.json, where discrete_dll_test loads it without running it and binds the resolver against
it. The samples cover the shapes the resolver meets: x64 and x86, with and without the v2 gchandle pair, and the older
mono.dll.

`check` reads each sample's export code and compares what it finds with what the manifest records:

  gchandle_v2             mono_gchandle_new_v2 and mono_gchandle_free_v2 are both exported.
  gchandle_new_is_v2      mono_gchandle_new and mono_gchandle_new_v2 run the same code to the same jump, so the
                          legacy call returns the v2 handle, which is pointer-sized.
  gchandle_free_truncates mono_gchandle_free zero-extends ecx (`mov ecx, ecx`) and then jumps where
                          mono_gchandle_free_v2 jumps, so a handle above 4 GiB passed to it is a different handle.

The last two are why the backend pins arguments with the v2 pair whenever both exist (PickMonoGcHandleApi). They are
read from x64 code; an x86 sample and a runtime without the pair record them as null. `check` exits 0 with "SKIPPED" where there is no private
repository. `add` only writes into the private repository's working tree.
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import shutil
import struct
import sys
import tarfile
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))   # `python -I` leaves the script's own folder out
from golden_samples import private_dir  # noqa: E402

REPO = HERE.parents[1]
CACHE = REPO / "out" / "mono-runtime-samples"
DLLS = ("mono-2.0-bdwgc.dll", "mono.dll")
MACHINES = {0x8664: "x64", 0x14C: "x86"}
V2_PAIR = ("mono_gchandle_new_v2", "mono_gchandle_free_v2")
FACTS = ("gchandle_v2", "gchandle_new_is_v2", "gchandle_free_truncates")


def samples_dir() -> Path | None:
    p = private_dir()
    return None if p is None else p / "mono-runtimes"


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def load_manifest(folder: Path | None) -> list[dict]:
    path = None if folder is None else folder / "manifest.json"
    if path is None or not path.is_file():
        return []
    return json.loads(path.read_text(encoding="utf-8"))["samples"]


class Pe:
    """The export table and code bytes of a PE image read from disk."""

    def __init__(self, data: bytes):
        self.data = data
        if data[:2] != b"MZ":
            raise ValueError("not a PE image")
        pe = struct.unpack_from("<I", data, 0x3C)[0]
        if data[pe:pe + 4] != b"PE\0\0":
            raise ValueError("not a PE image")
        self.machine = struct.unpack_from("<H", data, pe + 4)[0]
        nsec = struct.unpack_from("<H", data, pe + 6)[0]
        optsz = struct.unpack_from("<H", data, pe + 20)[0]
        opt = pe + 24
        magic = struct.unpack_from("<H", data, opt)[0]
        dirs = opt + (112 if magic == 0x20B else 96)
        self.sections = []
        for i in range(nsec):
            s = opt + optsz + i * 40
            vsize, va, rawsize, raw = struct.unpack_from("<IIII", data, s + 8)
            self.sections.append((va, max(vsize, rawsize), raw))
        self.exports: dict[str, int] = {}
        erva = struct.unpack_from("<I", data, dirs)[0]
        if erva == 0:
            return
        e = self.offset(erva)
        count, funcs, names, ords = struct.unpack_from("<IIII", data, e + 24)
        funcs, names, ords = self.offset(funcs), self.offset(names), self.offset(ords)
        for i in range(count):
            no = self.offset(struct.unpack_from("<I", data, names + 4 * i)[0])
            name = data[no:data.index(b"\0", no)].decode("ascii")
            ordinal = struct.unpack_from("<H", data, ords + 2 * i)[0]
            self.exports[name] = struct.unpack_from("<I", data, funcs + 4 * ordinal)[0]

    def offset(self, rva: int) -> int:
        for va, size, raw in self.sections:
            if va <= rva < va + size:
                return rva - va + raw
        raise ValueError(f"rva {rva:#x} is in no section")

    def code(self, name: str, n: int = 32) -> tuple[int, bytes]:
        rva = self.exports[name]
        o = self.offset(rva)
        return rva, self.data[o:o + n]


def jmp_target(rva: int, code: bytes, at: int) -> int | None:
    """Where a `jmp rel32` at `at` goes, or None when there is none."""
    if at + 5 > len(code) or code[at] != 0xE9:
        return None
    return rva + at + 5 + struct.unpack_from("<i", code, at + 1)[0]


def same_code_to_jump(pe: Pe, a: str, b: str) -> bool:
    """`a` and `b` run the same bytes and then jump to the same place."""
    ra, ca = pe.code(a)
    rb, cb = pe.code(b)
    for at in range(len(ca)):
        if ca[:at] != cb[:at]:
            return False
        ta, tb = jmp_target(ra, ca, at), jmp_target(rb, cb, at)
        if ta is not None and ta == tb:
            return True
    return False


def free_truncates(pe: Pe, legacy: str, v2: str) -> bool:
    """`legacy` is `mov ecx, ecx` and a jump to where `v2` jumps first."""
    rl, cl = pe.code(legacy)
    rv, cv = pe.code(v2)
    return cl[:2] == b"\x8B\xC9" and jmp_target(rl, cl, 2) is not None \
        and jmp_target(rl, cl, 2) == jmp_target(rv, cv, 0)


def facts(pe: Pe) -> dict:
    v2 = all(n in pe.exports for n in V2_PAIR)
    if MACHINES.get(pe.machine) != "x64" or not v2:
        return {"gchandle_v2": v2, "gchandle_new_is_v2": None, "gchandle_free_truncates": None}
    return {
        "gchandle_v2": v2,
        "gchandle_new_is_v2": same_code_to_jump(pe, "mono_gchandle_new", "mono_gchandle_new_v2"),
        "gchandle_free_truncates": free_truncates(pe, "mono_gchandle_free", "mono_gchandle_free_v2"),
    }


def controls(pe: Pe) -> list[str]:
    """The readers must say no where the code differs, or a yes from them proves nothing."""
    bad = []
    if facts(pe)["gchandle_new_is_v2"] is None:
        return bad
    if same_code_to_jump(pe, "mono_gchandle_new", "mono_gchandle_free_v2"):
        bad.append("control: mono_gchandle_new read as the same code as mono_gchandle_free_v2")
    if free_truncates(pe, "mono_gchandle_free_v2", "mono_gchandle_free"):
        bad.append("control: mono_gchandle_free_v2 read as truncating")
    return bad


def unpack(folder: Path, s: dict) -> Path:
    target = CACHE / s["id"] / s["dll"]
    target.parent.mkdir(parents=True, exist_ok=True)
    # Always written: discrete_dll_test reads it, and the manifest may have gained a field since.
    (target.parent / "sample.json").write_text(
        json.dumps({k: s[k] for k in ("game", "arch", "dll", "gchandle_v2")}) + "\n", encoding="utf-8", newline="\n")
    if target.is_file() and sha256(target.read_bytes()) == s["dll_sha256"]:
        return target
    archive = folder / s["archive"]
    if sha256(archive.read_bytes()) != s["archive_sha256"]:
        raise SystemExit(f"mono_runtime_samples: {archive} does not match the manifest")
    with tarfile.open(archive, "r:xz") as tar:
        data = tar.extractfile(s["dll"]).read()
    if sha256(data) != s["dll_sha256"]:
        raise SystemExit(f"mono_runtime_samples: {s['dll']} in {archive} does not match the manifest")
    with tempfile.NamedTemporaryFile(dir=target.parent, delete=False) as fh:
        fh.write(data)
    os.replace(fh.name, target)
    return target


def write_manifest(folder: Path, samples: list[dict]) -> None:
    samples.sort(key=lambda x: x["id"])
    (folder / "manifest.json").write_text(json.dumps({"samples": samples}, indent=1, ensure_ascii=False) + "\n",
                                          encoding="utf-8", newline="\n")


def add(argv: list[str]) -> int:
    folder = samples_dir()
    if folder is None:
        print("mono_runtime_samples: no private repository (DISCRETE_PRIVATE_DIR, or discrete-private beside this one)",
              file=sys.stderr)
        return 2
    if len(argv) != 5 or argv[1] != "--game" or argv[3] != "--unity":
        print(__doc__.split("\n\n")[1], file=sys.stderr)
        return 2
    path, game, unity = Path(argv[0]), argv[2], argv[4]
    if path.name not in DLLS:
        print(f"mono_runtime_samples: expected {' or '.join(DLLS)}, got {path.name}", file=sys.stderr)
        return 2
    data = path.read_bytes()
    pe = Pe(data)
    s = {"game": game, "unity": unity, "arch": MACHINES.get(pe.machine, hex(pe.machine)),
         "dll": path.name, "dll_sha256": sha256(data), **facts(pe)}
    s["id"] = s["dll_sha256"][:12]
    s["archive"] = s["id"] + ".tar.xz"
    folder.mkdir(exist_ok=True)
    samples = load_manifest(folder)
    if any(x["id"] == s["id"] for x in samples):
        print(f"have  {s['id']}  {game}")
        return 0
    archive = folder / s["archive"]
    with tarfile.open(archive, "w:xz", preset=9) as tar:
        info = tarfile.TarInfo(path.name)
        info.size = len(data)
        tar.addfile(info, io.BytesIO(data))
    s["archive_sha256"] = sha256(archive.read_bytes())
    samples.append(s)
    write_manifest(folder, samples)
    print(f"added {s['id']}  {game}  {s['arch']}  {archive.stat().st_size / 1e6:.1f} MB  "
          + "  ".join(f"{k}={s[k]}" for k in FACTS))
    return 0


def check() -> int:
    folder = samples_dir()
    samples = load_manifest(folder)
    if not samples:
        print("SKIPPED: no private repository with Mono runtime samples here")
        return 0
    bad = []
    for s in samples:
        pe = Pe(unpack(folder, s).read_bytes())
        got = facts(pe)
        bad += [f"{s['id']} ({s['game']}): {k} is {got[k]}, the manifest says {s.get(k)}"
                for k in FACTS if got[k] != s.get(k)]
        bad += [f"{s['id']} ({s['game']}): {c}" for c in controls(pe)]
    if bad:
        print(f"CHECK FAILED: the Mono runtime samples in {folder} and their export code disagree:")
        print("\n".join("    " + b for b in bad))
        return 1
    print(f"CHECK OK: {len(samples)} Mono runtime sample(s), unpacked into {CACHE}")
    return 0


def main(argv: list[str]) -> int:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    if argv[:1] == ["list"]:
        folder = samples_dir()
        for s in load_manifest(folder):
            print(unpack(folder, s))
        return 0
    if argv[:1] == ["add"]:
        return add(argv[1:])
    if argv[:1] == ["check"]:
        return check()
    print(__doc__.split("\n\n")[1], file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
