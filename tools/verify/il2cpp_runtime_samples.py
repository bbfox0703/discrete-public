#!/usr/bin/env python3
"""IL2CPP runtime samples: golden-sample games whose runtime starts outside the game, for discrete_dll_test.

    uv run python -I tools/verify/il2cpp_runtime_samples.py list               # unpack them, print the run folders
    uv run python -I tools/verify/il2cpp_runtime_samples.py add <game folder>  # record an installed golden-sample game
    uv run python -I tools/verify/il2cpp_runtime_samples.py check              # unpack + agree with the samples (a gate)

A game's GameAssembly.dll starts its runtime without Unity: il2cpp_set_data_dir on the folder holding
Metadata/global-metadata.dat, then il2cpp_init. That lets discrete_dll_test drive the real IL2CPP backend code (the
resolver, the assembly enumeration, the image map) against what a game ships. GameAssembly.dll and the metadata come
from the golden samples (golden_samples.py); a newer runtime also imports Unity's baselib.dll from its own folder, and
that file is packed into the private companion repository (il2cpp-runtimes/<id>.tar.xz plus
il2cpp-runtimes/manifest.json, <id> being the golden sample's). A baselib.dll is only ever recorded beside the
GameAssembly.dll it shipped with: `add` refuses a game whose GameAssembly.dll is not a golden sample's.

`add` starts the runtime once, in a child process, and records what it saw: how many assemblies the domain holds and
whether Assembly-CSharp is one. discrete_dll_test checks the backend against those. Each run folder under
out/il2cpp-runtime-samples/<id>/ (git-ignored) holds GameAssembly.dll, baselib.dll when needed,
il2cpp_data/Metadata/global-metadata.dat and sample.json.

`check` exits 0 with "SKIPPED" where there is no private repository. `add` only writes into the private repository's
working tree.
"""
from __future__ import annotations

import hashlib
import io
import json
import shutil
import struct
import subprocess
import sys
import tarfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))   # `python -I` leaves the script's own folder out
import golden_samples  # noqa: E402

REPO = HERE.parents[1]
CACHE = REPO / "out" / "il2cpp-runtime-samples"
ASSEMBLY = "GameAssembly.dll"
BASELIB = "baselib.dll"


def samples_dir() -> Path | None:
    p = golden_samples.private_dir()
    return None if p is None else p / "il2cpp-runtimes"


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def load_manifest(folder: Path | None) -> list[dict]:
    path = None if folder is None else folder / "manifest.json"
    if path is None or not path.is_file():
        return []
    return json.loads(path.read_text(encoding="utf-8"))["samples"]


def save_manifest(folder: Path, samples: list[dict]) -> None:
    samples.sort(key=lambda x: x["id"])
    (folder / "manifest.json").write_text(json.dumps({"samples": samples}, indent=1, ensure_ascii=False) + "\n",
                                          encoding="utf-8", newline="\n")


def imports(data: bytes) -> list[str]:
    """The DLL names a PE imports, lower-cased."""
    pe = struct.unpack_from("<I", data, 0x3C)[0]
    nsec = struct.unpack_from("<H", data, pe + 6)[0]
    optsz = struct.unpack_from("<H", data, pe + 20)[0]
    opt = pe + 24
    dirs = opt + (112 if struct.unpack_from("<H", data, opt)[0] == 0x20B else 96)
    secs = [struct.unpack_from("<IIII", data, opt + optsz + i * 40 + 8) for i in range(nsec)]

    def off(rva: int) -> int:
        for vsize, va, rawsize, raw in secs:
            if va <= rva < va + max(vsize, rawsize):
                return rva - va + raw
        raise ValueError(f"RVA {rva:#x} is in no section")

    rva = struct.unpack_from("<I", data, dirs + 8)[0]
    out = []
    if rva == 0:
        return out
    o = off(rva)
    while True:
        name_rva = struct.unpack_from("<I", data, o + 12)[0]
        if name_rva == 0:
            return out
        n = off(name_rva)
        out.append(data[n:data.index(b"\0", n)].decode("ascii").lower())
        o += 20


def golden_by_assembly() -> dict[str, dict]:
    return {s["assembly_sha256"]: s for s in golden_samples.load_manifest(golden_samples.samples_dir())}


def unpack(folder: Path, s: dict) -> Path:
    """The sample's run folder, written and verified when it is not complete yet."""
    target = CACHE / s["id"]
    if (target / "sample.json").is_file():
        return target
    golden = golden_by_assembly().get(s["assembly_sha256"])
    if golden is None:
        raise SystemExit(f"il2cpp_runtime_samples: {s['id']}: no golden sample has this {ASSEMBLY}")
    meta = golden_samples.unpack(golden_samples.samples_dir(), golden)
    asm = golden_samples.CACHE / golden["id"] / golden_samples.sample_paths(golden)[1]
    shutil.rmtree(target, ignore_errors=True)
    (target / "il2cpp_data" / "Metadata").mkdir(parents=True)
    shutil.copyfile(asm, target / ASSEMBLY)
    shutil.copyfile(meta, target / "il2cpp_data" / "Metadata" / golden_samples.METADATA)
    if s["baselib"] is not None:
        archive = folder / s["baselib"]["archive"]
        if sha256(archive.read_bytes()) != s["baselib"]["archive_sha256"]:
            raise SystemExit(f"il2cpp_runtime_samples: {archive} does not match the manifest")
        with tarfile.open(archive, "r:xz") as tar:
            data = tar.extractfile(BASELIB).read()
        if sha256(data) != s["baselib"]["sha256"]:
            raise SystemExit(f"il2cpp_runtime_samples: {BASELIB} in {archive} does not match the manifest")
        (target / BASELIB).write_bytes(data)
    (target / "sample.json").write_text(json.dumps({k: s[k] for k in ("game", "assemblies", "required")}) + "\n",
                                        encoding="utf-8", newline="\n")
    return target


PROBE = r"""
import ctypes, json, os, sys
d = sys.argv[1]
os.add_dll_directory(d)
ga = ctypes.WinDLL(os.path.join(d, "GameAssembly.dll"))
ga.il2cpp_set_data_dir.argtypes = [ctypes.c_char_p]
ga.il2cpp_init.argtypes = [ctypes.c_char_p]
ga.il2cpp_init.restype = ctypes.c_int
ga.il2cpp_domain_get.restype = ctypes.c_void_p
ga.il2cpp_domain_get_assemblies.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_size_t)]
ga.il2cpp_domain_get_assemblies.restype = ctypes.POINTER(ctypes.c_void_p)
ga.il2cpp_assembly_get_image.argtypes = [ctypes.c_void_p]
ga.il2cpp_assembly_get_image.restype = ctypes.c_void_p
ga.il2cpp_image_get_name.argtypes = [ctypes.c_void_p]
ga.il2cpp_image_get_name.restype = ctypes.c_char_p
ga.il2cpp_set_data_dir(os.path.join(d, "il2cpp_data").encode())
if ga.il2cpp_init(b"IL2CPP Root Domain") == 0:
    print(json.dumps({"error": "il2cpp_init returned 0"}), flush=True)
    os._exit(1)
n = ctypes.c_size_t()
arr = ga.il2cpp_domain_get_assemblies(ga.il2cpp_domain_get(), ctypes.byref(n))
names = [ga.il2cpp_image_get_name(ga.il2cpp_assembly_get_image(arr[i])).decode() for i in range(n.value)]
print(json.dumps({"names": names}), flush=True)
os._exit(0)  # the runtime's own shutdown is not what is being measured
"""


def probe(run_dir: Path) -> list[str]:
    """The assembly names the runtime in run_dir reports, with the backend's ".dll" stripped."""
    r = subprocess.run([sys.executable, "-I", "-c", PROBE, str(run_dir)], capture_output=True, text=True,
                       encoding="utf-8", timeout=180)
    lines = [ln for ln in r.stdout.splitlines() if ln.startswith("{")]
    got = json.loads(lines[-1]) if lines else {"error": f"exit {r.returncode}: {r.stderr.strip()[-400:]}"}
    if r.returncode != 0 or "names" not in got:
        raise SystemExit(f"il2cpp_runtime_samples: the runtime in {run_dir} did not start: {got.get('error')}")
    return [n[:-4] if n.endswith(".dll") else n for n in got["names"]]


def add(game: str) -> int:
    folder = samples_dir()
    if folder is None:
        print("il2cpp_runtime_samples: no private repository (DISCRETE_PRIVATE_DIR, or discrete-private beside this "
              "one)", file=sys.stderr)
        return 2
    root = Path(game).resolve()
    asm_bytes = (root / ASSEMBLY).read_bytes()
    golden = golden_by_assembly().get(sha256(asm_bytes))
    if golden is None:
        print(f"il2cpp_runtime_samples: {root / ASSEMBLY} is no golden sample's; add the game with golden_samples.py "
              "first", file=sys.stderr)
        return 2
    samples = [s for s in load_manifest(folder) if s["id"] != golden["id"]]
    s = {"id": golden["id"], "game": golden["game"], "metadata_version": golden["metadata_version"],
         "assembly_sha256": golden["assembly_sha256"], "baselib": None}
    folder.mkdir(exist_ok=True)
    if BASELIB in imports(asm_bytes):
        data = (root / BASELIB).read_bytes()
        archive = folder / f"{s['id']}.tar.xz"
        with tarfile.open(archive, "w:xz", preset=9) as tar:
            info = tarfile.TarInfo(BASELIB)
            info.size = len(data)
            tar.addfile(info, io.BytesIO(data))
        s["baselib"] = {"archive": archive.name, "archive_sha256": sha256(archive.read_bytes()),
                        "sha256": sha256(data)}
    s["assemblies"], s["required"] = 0, []
    shutil.rmtree(CACHE / s["id"], ignore_errors=True)
    run_dir = unpack(folder, s)
    names = probe(run_dir)
    s["assemblies"] = len(names)
    s["required"] = [n for n in ("mscorlib", "Assembly-CSharp") if n in names]
    (run_dir / "sample.json").unlink()
    unpack(folder, s)
    samples.append(s)
    save_manifest(folder, samples)
    print(f"added {s['id']}  {s['game']}  v{s['metadata_version']}  {s['assemblies']} assemblies  "
          f"{'with ' + BASELIB if s['baselib'] else 'no ' + BASELIB}")
    return 0


def disagreements(s: dict, golden: dict[str, dict], needs_baselib: bool | None) -> list[str]:
    bad = []
    if s["assembly_sha256"] not in golden:
        bad.append(f"{s['id']}: no golden sample has its {ASSEMBLY}")
    if needs_baselib is not None and needs_baselib != (s["baselib"] is not None):
        bad.append(f"{s['id']}: {ASSEMBLY} {'imports' if needs_baselib else 'does not import'} {BASELIB}, the "
                   f"manifest says otherwise")
    if s["assemblies"] <= 0 or "mscorlib" not in s["required"]:
        bad.append(f"{s['id']}: no assemblies recorded")
    return bad


def check() -> int:
    folder = samples_dir()
    samples = load_manifest(folder)
    if not samples:
        print("SKIPPED: no private repository with IL2CPP runtime samples here")
        return 0
    golden = golden_by_assembly()
    bad = []
    for s in samples:
        bad += disagreements(s, golden, None)
        if bad:
            continue
        run_dir = unpack(folder, s)
        bad += disagreements(s, golden, BASELIB in imports((run_dir / ASSEMBLY).read_bytes()))
    # Negative control: the comparison has to notice a manifest that drops a needed baselib.dll.
    with_baselib = next((s for s in samples if s["baselib"] is not None), None)
    if with_baselib is not None and not disagreements(dict(with_baselib, baselib=None), golden, True):
        bad.append("negative control: a sample that needs baselib.dll and records none was not caught")
    if bad:
        print(f"CHECK FAILED: the IL2CPP runtime samples in {folder} disagree with what they hold:")
        print("\n".join("    " + b for b in bad))
        return 1
    print(f"CHECK OK: {len(samples)} IL2CPP runtime samples, "
          f"{sum(s['baselib'] is not None for s in samples)} with {BASELIB}")
    return 0


def main(argv: list[str]) -> int:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    if argv == ["list"]:
        folder = samples_dir()
        for s in load_manifest(folder):
            print(unpack(folder, s))
        return 0
    if argv[:1] == ["add"] and len(argv) == 2:
        return add(argv[1])
    if argv == ["check"]:
        return check()
    print(__doc__.split("\n\n")[1], file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
