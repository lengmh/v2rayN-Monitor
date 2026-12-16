"""Source archive regressions; standard library only, no product execution."""
import importlib.util
import json
import posixpath
import subprocess
import tempfile
import unittest
import zipfile
from pathlib import Path, PurePosixPath
from xml.etree import ElementTree

ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("prepare_release", ROOT / "scripts/prepare_release.py")
release = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(release)


class SourceArchiveTests(unittest.TestCase):
    @unittest.skipUnless((ROOT / ".git").exists(), "Source export requires a Git checkout")
    def test_export_retains_explicit_project_inputs(self):
        with tempfile.TemporaryDirectory() as directory:
            archive = Path(directory) / "source.zip"
            identity = release.prepare_source_archive(archive, "HEAD")
            with zipfile.ZipFile(archive) as source:
                names = set(source.namelist())
                sdk_config = subprocess.check_output(
                    ["git", "-C", str(ROOT), "show", identity["sourceCommit"] + ":global.json"])
                self.assertEqual(source.read("global.json"), sdk_config)
                for name in names:
                    if not name.endswith(".csproj"):
                        continue
                    project = ElementTree.fromstring(source.read(name))
                    for item in project.iter():
                        if item.tag not in {"EmbeddedResource", "Compile", "ProjectReference"}:
                            continue
                        include = item.get("Include")
                        if not include or any(c in include for c in "*$?"):
                            continue
                        target = posixpath.normpath(str(PurePosixPath(name).parent / include))
                        self.assertIn(target, names, f"{name} requires {target}")

    def test_reader_source_allowlist_excludes_build_output(self):
        project = ROOT / "rust/history"
        modules = {p.relative_to(ROOT).as_posix() for p in (project / "src").glob("*.rs")}
        self.assertTrue(modules <= release.READER_INPUTS)
        for path in release.READER_INPUTS | {"web/.nvmrc", "scripts/prepare_history_notices.py"}:
            self.assertTrue(release.allowed_source_name(path))
        self.assertFalse(release.allowed_source_name("rust/history/target/release/monitor-history.exe"))
        self.assertFalse(release.allowed_source_name("rust/history/src/private.rs"))

    def test_runtime_excludes_saved_cleanup_policy(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            commit = "a" * 40
            receipt = root / "receipt.json"
            receipt.write_text(json.dumps({
                "version": "0.2.1", "sourceCommit": commit, "productVersion": "0.2.1+" + commit,
                "selfContained": True, "runtime": "win-x64", "files": [{"name": "data/Retention.json"}]
            }))
            with self.assertRaisesRegex(ValueError, "Runtime data or configuration"):
                release.read_runtime(root, receipt)

    def test_reader_notices_follow_the_reader_and_its_build_inputs(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            archive = root / "source.zip"
            lock = b'[[package]]\nname="monitor-history"\ndependencies=["example"]\n' \
                   b'[[package]]\nname="example"\nversion="1"\nchecksum="synthetic"\n'
            with zipfile.ZipFile(archive, "w") as source:
                for name in release.READER_INPUTS:
                    source.writestr(name, lock if name.endswith("Cargo.lock") else b"synthetic")
            reader = root / "example.exe"
            reader.write_bytes(b"synthetic /rustc/" + b"a" * 40 + b"/library/core/src/lib.rs")
            host = root / "host.dll"
            host.write_bytes(b"ordinary")
            files = {"V2rayN-Monitor.dll": host}
            release.check_history(files, archive)
            pinned = b"\x13HistoryReaderSha256@" + release.sha256(reader).upper().encode() + b"\x00\x00"
            host.write_bytes(pinned)
            with self.assertRaisesRegex(ValueError, "missing the history reader"):
                release.check_history(files, archive)
            files[release.READER] = reader
            with self.assertRaisesRegex(ValueError, "requires matching"):
                release.check_history(files, archive)
            report = root / "notice.json"
            files[release.READER_NOTICES] = report
            digest = release.sha256(b"example")
            library = {"release": "1.100.0", "commit": "a" * 40,
                       "files": {name: digest for name in ("COPYRIGHT-library.html", "licenses/MIT.txt",
                                                           "licenses/Apache-2.0.txt")}}
            value = {"target": release.READER_TARGET, "lockSha256": release.sha256(lock),
                     "rustStandardLibrary": library,
                     "readerSha256": release.sha256(reader), "textsBySha256": {digest: "example"},
                     "crates": [{"name": "example", "version": "1", "sha256": "synthetic",
                                 "license": "MIT", "files": {"LICENSE": digest}}]}
            report.write_text(json.dumps(value))
            host.write_bytes(b"ordinary")
            with self.assertRaisesRegex(ValueError, "Mismatched reader and host"):
                release.check_history(files, archive)
            host.write_bytes(pinned)
            release.check_history(files, archive)
            for invalid in ({}, library | {"release": ""}, library | {"commit": "unknown"},
                            library | {"commit": "b" * 40},
                            library | {"files": {"COPYRIGHT-library.html": digest}},
                            library | {"files": library["files"] | {"licenses/MIT.txt": "missing"}}):
                with self.subTest(library=invalid), self.assertRaisesRegex(ValueError, "standard library"):
                    report.write_text(json.dumps(value | {"rustStandardLibrary": invalid}))
                    release.check_history(files, archive)
            report.write_text(json.dumps({k: v for k, v in value.items() if k != "rustStandardLibrary"}))
            with self.assertRaisesRegex(ValueError, "standard library"):
                release.check_history(files, archive)
            for patch in ({"textsBySha256": {digest: "changed"}}, {"lockSha256": ""}, {"crates": []},
                          {"readerSha256": ""}, {"target": "other"}):
                with self.subTest(patch=patch), self.assertRaises(ValueError):
                    report.write_text(json.dumps(value | patch))
                    release.check_history(files, archive)

    def test_source_validation_requires_schemas_and_sdk_config(self):
        required = {"Directory.Build.props", "global.json", "V2rayNMonitor.sln", "src/Host/Host.csproj", "LICENSE",
                    "web/package.json", "web/package-lock.json", "docs/proposals/scope-ledger-v2.sql",
                    "docs/proposals/scope-ledger-v3.sql"}
        with tempfile.TemporaryDirectory() as directory:
            for missing in ("docs/proposals/scope-ledger-v2.sql", "docs/proposals/scope-ledger-v3.sql", "global.json"):
                with self.subTest(missing=missing):
                    archive = Path(directory) / "incomplete.zip"
                    with zipfile.ZipFile(archive, "w") as source:
                        for name in required - {missing}:
                            source.writestr(name, b"synthetic source")
                    with self.assertRaisesRegex(ValueError, "Incomplete rebuild source archive"):
                        release.read_source(archive)


if __name__ == "__main__":
    unittest.main()
