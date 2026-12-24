"""Verify the distributable contract and refusal to expose build paths."""
from pathlib import Path
import hashlib
import json
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
REPOSITORY = "idontwantfame/jellyfin-plugin-first-added"
VERSION = ET.parse(ROOT / "Jellyfin.Plugin.FirstAdded/Jellyfin.Plugin.FirstAdded.csproj").findtext(".//AssemblyVersion")


class PackageTests(unittest.TestCase):
    def setUp(self):
        self.workspace = tempfile.TemporaryDirectory(prefix="first-added-package-")
        self.addCleanup(self.workspace.cleanup)
        self.root = Path(self.workspace.name)
        project = "Jellyfin.Plugin.FirstAdded"
        for relative in (
            "scripts/package.py", "LICENSE", "CHANGELOG.md", "manifest.json", f"{project}/{project}.csproj",
            f"{project}/bin/Release/net10.0/{project}.dll",
        ):
            target = self.root / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(ROOT / relative, target)

    def run_package(self, repository="example/plugin", *options):
        return subprocess.run(
            [sys.executable, str(self.root / "scripts/package.py"), "--repository", repository, *options],
            capture_output=True, text=True, check=False,
        )

    def catalogue(self, folder="dist"):
        return json.loads((self.root / folder / "manifest.json").read_text())

    def published_entry(self, version):
        return {
            "version": version, "changelog": "Older.", "targetAbi": "12.0.0.0", "timestamp": "2026-01-02T00:00:00Z",
            "sourceUrl": f"https://github.com/{REPOSITORY}/releases/download/v{version}/first-added_{version}.zip",
            "checksum": "0" * 32,
        }

    def write_catalogue(self, *entries):
        catalogue = self.catalogue(".")
        (self.root / "manifest.json").write_text(json.dumps([{**catalogue[0], "versions": list(entries)}]))

    def test_archive_and_catalogue_match(self):
        self.assertEqual(self.run_package().returncode, 0)
        archive = self.root / f"dist/first-added_{VERSION}.zip"
        payload = archive.read_bytes()
        with zipfile.ZipFile(archive) as package:
            self.assertEqual(sorted(package.namelist()), ["Jellyfin.Plugin.FirstAdded.dll", "LICENSE"])
            self.assertFalse(package.comment)
        for algorithm in ("sha256", "md5"):
            digest = archive.with_suffix(archive.suffix + "." + algorithm).read_text().split()[0]
            self.assertEqual(digest, hashlib.new(algorithm, payload).hexdigest())
        catalogue = json.loads((self.root / "dist/manifest.json").read_text())
        self.assertEqual(catalogue[0]["owner"], "example")
        self.assertEqual(catalogue[0]["imageUrl"], "https://raw.githubusercontent.com/example/plugin/main/assets/logo.png")
        self.assertEqual(catalogue[0]["guid"], "c7d4af3e-1b9d-4f06-b0c8-cce9bc55ac91")
        entry = catalogue[0]["versions"][0]
        self.assertEqual(entry["checksum"], hashlib.md5(payload).hexdigest())
        self.assertEqual(entry["targetAbi"], "12.0.0.0")
        self.assertEqual(entry["sourceUrl"], f"https://github.com/example/plugin/releases/download/v{VERSION}/" + archive.name)

    def test_older_versions_stay_in_the_catalogue(self):
        older = [self.published_entry("0.0.10.0"), self.published_entry("0.0.9.0")]
        self.write_catalogue(*older)
        self.assertEqual(self.run_package(REPOSITORY).returncode, 0)
        versions = self.catalogue()[0]["versions"]
        self.assertEqual([entry["version"] for entry in versions], [VERSION, "0.0.10.0", "0.0.9.0"])
        self.assertEqual(versions[1:], older)

    def test_packaging_again_adds_nothing(self):
        self.write_catalogue(self.published_entry("0.0.9.0"))
        self.assertEqual(self.run_package(REPOSITORY, "--timestamp", "2026-03-04T05:06:07Z").returncode, 0)
        first = self.catalogue()
        shutil.copyfile(self.root / "dist/manifest.json", self.root / "manifest.json")
        result = self.run_package(REPOSITORY)
        self.assertEqual(result.returncode, 0)
        self.assertEqual(self.catalogue(), first)
        self.assertEqual(result.stderr, "")

    def test_changed_bytes_of_a_published_version_are_reported(self):
        self.write_catalogue(self.published_entry(VERSION))
        result = self.run_package(REPOSITORY)
        self.assertEqual(result.returncode, 0)
        self.assertEqual([entry["version"] for entry in self.catalogue()[0]["versions"]], [VERSION])
        self.assertIn("different checksum", result.stderr)

    def test_a_fork_does_not_list_downloads_of_another_repository(self):
        self.write_catalogue(self.published_entry("0.0.9.0"))
        self.assertEqual(self.run_package("example/plugin").returncode, 0)
        self.assertEqual([entry["version"] for entry in self.catalogue()[0]["versions"]], [VERSION])

    def test_changelog_and_date_belong_to_the_version(self):
        (self.root / "CHANGELOG.md").write_text(
            f"# Changelog\n\n## Unreleased\n\n- Later.\n\n## {VERSION}\n\n- First change.\n- Second change.\n\n## 0.0.9.0\n\n- Older.\n")
        self.assertEqual(self.run_package(REPOSITORY, "--timestamp", "2026-03-04T05:06:07Z").returncode, 0)
        entry = self.catalogue()[0]["versions"][0]
        self.assertEqual(entry["changelog"], "- First change.\n- Second change.")
        self.assertEqual(entry["timestamp"], "2026-03-04T05:06:07Z")
        metadata = json.loads((self.root / "dist/metadata.json").read_text())
        self.assertEqual((metadata["changelog"], metadata["timestamp"]), (entry["changelog"], entry["timestamp"]))

    def test_missing_release_data_is_rejected(self):
        for name, content in (("CHANGELOG.md", "# Changelog\n\n## Unreleased\n\n- Later.\n"), ("manifest.json", None)):
            with self.subTest(name):
                path = self.root / name
                original = path.read_text()
                path.unlink()
                if content is not None:
                    path.write_text(content)
                result = self.run_package(REPOSITORY)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(name, result.stderr)
                self.assertNotIn("Traceback", result.stderr)
                self.assertFalse((self.root / "dist").exists())
                path.write_text(original)

    def test_invalid_timestamp_is_rejected(self):
        for value in ("", "yesterday", "2026-13-01T00:00:00Z"):
            with self.subTest(value):
                self.assertNotEqual(self.run_package(REPOSITORY, "--timestamp", value).returncode, 0)
                self.assertFalse((self.root / "dist").exists())

    def test_dll_of_another_version_is_rejected(self):
        dll = self.root / "Jellyfin.Plugin.FirstAdded/bin/Release/net10.0/Jellyfin.Plugin.FirstAdded.dll"
        other = "9" + VERSION[1:]
        dll.write_bytes(dll.read_bytes().replace(VERSION.encode("utf-16-le"), other.encode("utf-16-le")))
        result = self.run_package()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(other, result.stderr)
        self.assertFalse((self.root / "dist").exists())

    def test_private_build_path_is_rejected(self):
        dll = self.root / "Jellyfin.Plugin.FirstAdded/bin/Release/net10.0/Jellyfin.Plugin.FirstAdded.dll"
        dll.write_bytes(str(Path.home()).encode("utf-16-le"))
        result = self.run_package()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("local build path", result.stderr)
        self.assertFalse((self.root / "dist").exists())

    def test_invalid_repository_is_rejected(self):
        self.assertNotEqual(self.run_package("https://example.invalid/project").returncode, 0)


if __name__ == "__main__":
    unittest.main()
