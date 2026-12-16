#!/usr/bin/env python3
"""Collect the locked Windows reader's Cargo and standard library notices in an isolated publish directory.

Run after a locked build, before sealing the runtime file list. Reads only local
Cargo metadata, archives and the build toolchain. No installation, downloads or release operations.
"""
import argparse
import io
import json
import os
import subprocess
import tarfile
import tomllib
from pathlib import Path, PurePosixPath

from prepare_release import (ROOT, READER, READER_NOTICES, READER_TARGET, RUST_LIBRARY_FILES,
                             check_history, check_standard_library, json_bytes, plain_path, require, sha256)


def license_files(archive: Path, package: str, checksum: str) -> dict[str, str]:
    data = archive.read_bytes()
    require(sha256(data) == checksum, f"Cargo cache differs from lockfile for {package}")
    texts = {}
    with tarfile.open(fileobj=io.BytesIO(data), mode="r:gz") as bundle:
        for member in bundle:
            path = PurePosixPath(member.name)
            if not path.name.upper().startswith(("LICENSE", "LICENCE", "NOTICE", "COPYING", "COPYRIGHT")):
                continue
            require(member.isfile() and path.parts[0] == package and ".." not in path.parts,
                    f"Unexpected license entry in {package}")
            name = path.relative_to(package).as_posix()
            text = bundle.extractfile(member).read().decode("utf-8")
            require(text.strip() and name not in texts, f"Invalid license text in {package}")
            texts[name] = text
    require(texts, f"No notices in {package}")
    return texts


def standard_library(project: Path, texts: dict[str, str]) -> dict:
    # Run next to Cargo.toml so rustup applies the same toolchain override.
    rustc = os.environ.get("RUSTC") or "rustc"
    version = subprocess.check_output([rustc, "-vV"], cwd=project).decode().splitlines()
    info = dict(line.split(": ", 1) for line in version if ": " in line)
    root = Path(subprocess.check_output([rustc, "--print", "sysroot"], cwd=project).decode().strip())
    files = {}
    for name in RUST_LIBRARY_FILES:
        path = root / "share/doc/rust" / name
        require(path.is_file(), f"Missing Rust standard library notice: {name}")
        data = path.read_bytes()
        require(data.strip(), f"Empty Rust standard library notice: {name}")
        digest = sha256(data)
        texts[digest] = data.decode("utf-8")
        files[name] = digest
    library = {"release": info.get("release", ""), "commit": info.get("commit-hash", ""), "files": files}
    check_standard_library(library, texts)
    return library


def generate(publish: Path) -> None:
    reader, output = publish / READER, publish / READER_NOTICES
    plain_path(reader)
    plain_path(output)
    require(reader.is_file() and not output.exists(), "Use a newly built reader package without existing notices")
    project = ROOT / "rust/history"
    lock = (project / "Cargo.lock").read_bytes()
    checksums = {(p["name"], p["version"]): p["checksum"] for p in tomllib.loads(lock.decode())["package"]
                 if "checksum" in p}
    graph = json.loads(subprocess.check_output([
        "cargo", "metadata", "--locked", "--offline", "--format-version", "1", "--filter-platform", READER_TARGET
    ], cwd=project))
    crates = []
    texts = {}
    for p in sorted(graph["packages"], key=lambda item: (item["name"], item["version"])):
        if p["id"] == graph["resolve"]["root"]:
            continue
        key = (p["name"], p["version"])
        require(p["source"] == "registry+https://github.com/rust-lang/crates.io-index" and key in checksums
                and p["license"], f"Review unrecognized dependency {key}")
        package = "-".join(key)
        # Match the registry selected by Cargo, including a non-default CARGO_HOME.
        source = Path(p["manifest_path"]).parent
        archive = source.parents[2] / "cache" / source.parent.name / (package + ".crate")
        files = {}
        for name, text in license_files(archive, package, checksums[key]).items():
            digest = sha256(text.encode())
            texts[digest] = text
            files[name] = digest
        crates.append({"name": key[0], "version": key[1], "license": p["license"], "sha256": checksums[key],
                       "source": f"https://crates.io/crates/{key[0]}/{key[1]}", "files": files})
    require(crates, "Empty Windows dependency graph")
    result = {"target": READER_TARGET, "readerSha256": sha256(reader), "lockSha256": sha256(lock),
              "rustStandardLibrary": standard_library(project, texts), "crates": crates, "textsBySha256": texts}
    with output.open("xb") as target:
        target.write(json_bytes(result))
    print(f"Collected Rust {result['rustStandardLibrary']['release']} standard library notices, "
          f"{len(crates)} locked Windows dependencies including build tools, {len(texts)} unique texts.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("publish", type=Path)
    parser.add_argument("--source-archive", type=Path, help="Also check the host pin and reader inputs against this source ZIP")
    args = parser.parse_args()
    generate(args.publish)
    if args.source_archive:
        files = {p.relative_to(args.publish).as_posix(): p for p in args.publish.rglob("*") if p.is_file()}
        check_history(files, args.source_archive)
        print("Verified reader, host pin, lockfile and notices.")
