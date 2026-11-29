#!/usr/bin/env python3
"""The golden samples: the game files the golden hashes were recorded from, kept in the private repository.

    uv run python -I tools/verify/golden_samples.py list               # unpack them, print the metadata paths
    uv run python -I tools/verify/golden_samples.py fixtures           # every fixture the harnesses will use
    uv run python -I tools/verify/golden_samples.py add <global-metadata.dat> [...]   # pack an installed game
    uv run python -I tools/verify/golden_samples.py check              # every golden entry has a sample (a gate)

A game updates or moves, and its golden entry then has nothing to be compared with. So the two files an entry is keyed
by (global-metadata.dat and the GameAssembly.dll beside it) are packed, as they were, into the private companion
repository: golden-samples/<id>.tar.xz plus golden-samples/manifest.json. Nothing of a game is tracked here.

The private repository is DISCRETE_PRIVATE_DIR, else the folder discrete-private beside this checkout (beside the main
checkout for a git worktree). Samples are unpacked once into out/golden-samples/ (git-ignored) under the layout the
harnesses expect and verified against the manifest; metadata_golden.py, r2_golden.py and build.cmd use them when
DISCRETE_METADATA_FIXTURES is not set.

`add` only writes into the private repository's working tree; committing there is a separate step. `check` exits 0 with
"SKIPPED" where there is no private repository, which a CI runner and other people's clones are.
"""
from __future__ import annotations

import hashlib
import io
import json
import os
import shutil
import subprocess
import sys
import tarfile
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
CACHE = REPO / "out" / "golden-samples"
METADATA = "global-metadata.dat"
ASSEMBLY = "GameAssembly.dll"


def private_dir() -> Path | None:
    env = os.environ.get("DISCRETE_PRIVATE_DIR")
    if env:
        p = Path(env)
        if not p.is_dir():
            raise SystemExit(f"golden_samples: DISCRETE_PRIVATE_DIR names {p}, which is not a folder")
        return p
    roots = [REPO]
    git = subprocess.run(["git", "rev-parse", "--path-format=absolute", "--git-common-dir"], cwd=REPO,
                         capture_output=True, text=True, encoding="utf-8")
    if git.returncode == 0:
        roots.append(Path(git.stdout.strip()).parent)
    for root in roots:
        p = root.parent / "discrete-private"
        if p.is_dir():
            return p
    return None


def samples_dir() -> Path | None:
    p = private_dir()
    return None if p is None else p / "golden-samples"


def sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as fh:
        for chunk in iter(lambda: fh.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def load_manifest(folder: Path | None) -> list[dict]:
    path = None if folder is None else folder / "manifest.json"
    if path is None or not path.is_file():
        return []
    return json.loads(path.read_text(encoding="utf-8"))["samples"]


def sample_paths(s: dict) -> tuple[str, str]:
    """The sample's two members, relative to its own folder: (metadata, assembly)."""
    return (f"{s['game']}/{s['data_dir']}/il2cpp_data/Metadata/{METADATA}", f"{s['game']}/{ASSEMBLY}")


def unpack(folder: Path, s: dict) -> Path:
    """The sample's global-metadata.dat in the cache, unpacked and verified when it is not there yet."""
    target = CACHE / s["id"]
    meta, asm = sample_paths(s)
    if (target / meta).is_file() and (target / asm).is_file():
        return target / meta
    archive = folder / s["archive"]
    if sha256(archive) != s["archive_sha256"]:
        raise SystemExit(f"golden_samples: {archive} does not match the manifest")
    CACHE.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=CACHE) as tmp:
        with tarfile.open(archive, "r:xz") as tar:
            for name, want in ((meta, s["metadata_sha256"]), (asm, s["assembly_sha256"])):
                src = tar.extractfile(name)
                out = Path(tmp) / "s" / name
                out.parent.mkdir(parents=True, exist_ok=True)
                with out.open("wb") as fh:
                    shutil.copyfileobj(src, fh, 1 << 20)
                if sha256(out) != want:
                    raise SystemExit(f"golden_samples: {name} in {archive} does not match the manifest")
        shutil.rmtree(target, ignore_errors=True)
        os.replace(Path(tmp) / "s", target)
    return target / meta


def unpacked_fixtures() -> list[str]:
    """The metadata path of every sample, unpacked; empty where there is no private repository."""
    folder = samples_dir()
    return [str(unpack(folder, s)) for s in load_manifest(folder)]


def local_list() -> list[str]:
    local = HERE / "fixtures.local.txt"
    if not local.is_file():
        return []
    rows = (line.split("#", 1)[0].strip() for line in local.read_text(encoding="utf-8").splitlines())
    return [r for r in rows if r]


def load_fixtures() -> list[str]:
    """$DISCRETE_METADATA_FIXTURES (';'-separated) when set; else the git-ignored fixtures.local.txt (one path per
    line, '#' comments; template: fixtures.example.txt) followed by the golden samples."""
    env = os.environ.get("DISCRETE_METADATA_FIXTURES", "")
    if env:
        return [p for p in env.split(";") if p]
    return local_list() + unpacked_fixtures()


def add(paths: list[str]) -> int:
    folder = samples_dir()
    if folder is None:
        print("golden_samples: no private repository (DISCRETE_PRIVATE_DIR, or discrete-private beside this one)",
              file=sys.stderr)
        return 2
    folder.mkdir(exist_ok=True)
    samples = load_manifest(folder)
    for arg in paths:
        meta = Path(arg).resolve()
        if meta.name != METADATA or len(meta.parents) < 4 or not meta.parents[2].name.endswith("_Data"):
            print(f"golden_samples: not a <root>/<X>_Data/il2cpp_data/Metadata/{METADATA} path: {meta}", file=sys.stderr)
            return 2
        root = meta.parents[3]
        s = {"game": root.name, "data_dir": meta.parents[2].name,
             "metadata_version": int.from_bytes(meta.read_bytes()[4:8], "little"),
             "metadata_sha256": sha256(meta), "assembly_sha256": sha256(root / ASSEMBLY)}
        s["id"] = s["metadata_sha256"][:12]
        s["archive"] = s["id"] + ".tar.xz"
        have = next((x for x in samples if x["id"] == s["id"]), None)
        if have is not None:
            if have["assembly_sha256"] != s["assembly_sha256"]:
                print(f"golden_samples: {s['game']}: same metadata as a sample, another {ASSEMBLY}", file=sys.stderr)
                return 2
            print(f"have  {s['id']}  {s['game']}")
            continue
        archive = folder / s["archive"]
        with tarfile.open(archive, "w:xz", preset=9) as tar:
            for name, src in zip(sample_paths(s), (meta, root / ASSEMBLY)):
                data = src.read_bytes()
                info = tarfile.TarInfo(name)
                info.size = len(data)
                tar.addfile(info, io.BytesIO(data))
        s["archive_sha256"] = sha256(archive)
        samples.append(s)
        print(f"added {s['id']}  {s['game']}  {archive.stat().st_size / 1e6:.1f} MB")
        # After each sample, so an interrupted run leaves a manifest of what is there.
        samples.sort(key=lambda x: x["id"])
        (folder / "manifest.json").write_text(json.dumps({"samples": samples}, indent=1, ensure_ascii=False) + "\n",
                                              encoding="utf-8", newline="\n")
    return 0


def check() -> int:
    folder = samples_dir()
    samples = load_manifest(folder)
    if not samples:
        print("SKIPPED: no private repository with golden samples here")
        return 0
    keys = {f"{s['metadata_sha256']}+{s['assembly_sha256']}" for s in samples}
    images = {s["assembly_sha256"] for s in samples}
    bad = [f"{s['id']}: {s['archive']} is missing" for s in samples if not (folder / s["archive"]).is_file()]
    meta = json.loads((HERE / "metadata_golden.json").read_text(encoding="utf-8"))["entries"]
    bad += [f"metadata_golden.json {k[:12]}: no sample" for k in meta if k not in keys]
    bad += [f"sample {k[:12]}: no metadata_golden.json entry" for k in keys if k not in meta]
    r2 = json.loads((HERE / "r2_golden.json").read_text(encoding="utf-8"))["entries"]
    recorded = {k.split("@", 1)[1] for k in r2 if "@" in k}
    bad += [f"r2_golden.json image {i[:12]}: no sample" for i in sorted(recorded - images)]
    bad += [f"sample image {i[:12]}: no r2_golden.json entry" for i in sorted(images - recorded)]
    if bad:
        print(f"CHECK FAILED: the golden entries and the samples in {folder} disagree:")
        print("\n".join("    " + b for b in bad))
        return 1
    print(f"CHECK OK: {len(samples)} golden samples, one for every golden entry")
    return 0


def main(argv: list[str]) -> int:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    if argv[:1] in (["list"], ["fixtures"]):
        for p in unpacked_fixtures() if argv[0] == "list" else load_fixtures():
            print(p)
        return 0
    if argv[:1] == ["add"] and len(argv) > 1:
        return add(argv[1:])
    if argv[:1] == ["check"]:
        return check()
    print(__doc__.split("\n\n")[1], file=sys.stderr)
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
