"""Exercise SDK notice staging with local sources and miniature archives only."""
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from zipfile import ZipFile

from assets import copy_notices

ROOT = Path(__file__).resolve().parents[2]
DECLARATION = "THIRD_PARTY_NOTICES.md"
LICENSE = "third_party/nanoem-pmm/LICENSE.MIT"
BOUNDARY = "third_party/nanoem-pmm/LICENSE.md"
BULLET_COPY = "notices/LICENSE.Nanoem.txt"


class NoticeTests(unittest.TestCase):
    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.feed = Path(folder.name)
        self.target = self.feed / "run"
        self.target.mkdir()
        self.files = {name: (ROOT / name).read_bytes() for name in ("LICENSE", DECLARATION, LICENSE, BOUNDARY)}

    def package(self, name, files):
        key = "Yukiori." + name + "/1.0.0"
        with ZipFile(self.feed / (key.replace("/", ".") + ".nupkg"), "x") as archive:
            for path, data in files.items():
                archive.writestr(path, data)
        return key

    def test_formats_preserves_offline_targets_by_itself(self):
        copy_notices(self.feed, [self.package("Formats", self.files)], self.target)
        for path, data in self.files.items():
            self.assertEqual((self.target / path).read_bytes(), data)

    def test_another_package_cannot_mask_a_missing_target(self):
        complete = self.package("Formats", self.files)
        del self.files[LICENSE]
        incomplete = self.package("Application", self.files)
        with self.assertRaisesRegex(RuntimeError, "missing or duplicate notice"):
            copy_notices(self.feed, [complete, incomplete], self.target)

    def test_rejects_wrong_content(self):
        self.files[LICENSE] = self.files[BOUNDARY]
        with self.assertRaisesRegex(RuntimeError, "wrong notice"):
            copy_notices(self.feed, [self.package("Formats", self.files)], self.target)

    def test_rejects_broken_relative_link_even_with_both_files(self):
        link = b"](" + BOUNDARY.encode() + b")"
        self.assertIn(link, self.files[DECLARATION])
        self.files[DECLARATION] = self.files[DECLARATION].replace(link, b"](LICENSE.md)")
        with self.assertRaisesRegex(RuntimeError, "missing notice link"):
            copy_notices(self.feed, [self.package("Formats", self.files)], self.target)

    def test_bullet_keeps_legacy_name(self):
        self.files[BULLET_COPY] = self.files[LICENSE]
        copy_notices(self.feed, [self.package("Physics.Bullet", self.files)], self.target)
        self.assertEqual((self.target / "LICENSE.Nanoem.txt").read_bytes(), self.files[LICENSE])
        self.assertEqual((self.target / LICENSE).read_bytes(), self.files[LICENSE])

    def test_rejects_conflicting_legacy_copy(self):
        self.files[BULLET_COPY] = b"different"
        with self.assertRaisesRegex(RuntimeError, "conflicting notice"):
            copy_notices(self.feed, [self.package("Physics.Bullet", self.files)], self.target)

    def test_does_not_overwrite_an_existing_conflict(self):
        original = self.target / BOUNDARY
        original.parent.mkdir(parents=True)
        original.write_bytes(b"existing")
        with self.assertRaisesRegex(RuntimeError, "conflicting notice"):
            copy_notices(self.feed, [self.package("Formats", self.files)], self.target)
        self.assertEqual(original.read_bytes(), b"existing")


if __name__ == "__main__":
    unittest.main()
