# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Exercise SDK notice staging with local sources and miniature archives only."""
from itertools import count
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock
import warnings
from zipfile import ZipFile

from assets import check_notices, collect_notices
from pack import produce, write_notice_import

ROOT = Path(__file__).resolve().parents[2]
DECLARATION = "THIRD_PARTY_NOTICES.md"
LICENSE = "third_party/nanoem-pmm/LICENSE.MIT"
BOUNDARY = "third_party/nanoem-pmm/LICENSE.md"
PMM_MPL = "third_party/nanoem-pmm/LICENSE.MPL"
SHARP_COPY = "notices/LICENSE.SharpZipLib.txt"
BULLET_COPY = "notices/LICENSE.Nanoem.txt"
SABA = "third_party/saba/LICENCE.txt"
BABYLON = "src/Yukiori.Animation/LICENSE.BabylonMmd.txt"
CREDITS = "src/Yukiori.Physics.Bullet/LICENSE.BulletCredits.txt"
GIMPACT = "src/Yukiori.Physics.Bullet/GIMPACT-LICENSE-ZLIB.TXT"
SMAA = "third_party/smaa/LICENSE.txt"
FSR1 = "third_party/fsr1/LICENSE.txt"
FSR_API = "third_party/fsr-api/LICENSE.md"
FSR_API_3P = "third_party/fsr-api/3rdpartynotice.md"
XESS_API = "third_party/xess-api/LICENSE.txt"
XESS_API_3P = "third_party/xess-api/third-party-programs.txt"
LINKS = {"Application": [SABA], "Formats": [SABA], "Physics": [SABA], "Animation": [SABA, BABYLON],
         "Physics.Bullet": [CREDITS, GIMPACT],
         "Rendering.D3D12": [SMAA, FSR1, FSR_API, FSR_API_3P, XESS_API, XESS_API_3P]}


class NoticeTests(unittest.TestCase):
    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.feed = Path(folder.name)
        self.target = self.feed / "run"
        self.target.mkdir()
        self.versions = count()
        self.files = {name: (ROOT / name).read_bytes() for name in
                      ("LICENSE", "LICENSING.md", DECLARATION, LICENSE, BOUNDARY, PMM_MPL)}

    def linked(self, name):
        files = {}
        for path in LINKS.get(name, []):
            files[path] = (ROOT / path).read_bytes()
            if path.startswith("src/"):
                files["notices/" + Path(path).name] = files[path]
        return files

    def package(self, name, files, extra=(), *, include_links=True):
        if include_links:
            files = {**self.linked(name), **files}
        key = f"Yukiori.{name}/1.0.{next(self.versions)}"
        with ZipFile(self.feed / (key.replace("/", ".") + ".nupkg"), "x") as archive:
            for path, data in files.items():
                archive.writestr(path, data)
            with warnings.catch_warnings():
                warnings.filterwarnings("ignore", message="Duplicate name:", category=UserWarning)
                for path, data in extra:
                    archive.writestr(path, data)
        return key

    def test_formats_preserves_offline_targets_by_itself(self):
        self.assertEqual(collect_notices(self.feed, [self.package("Formats", self.files)]),
                         {**self.files, SABA: (ROOT / SABA).read_bytes()})

    def test_linked_files_are_required_by_owner_even_with_flat_copies(self):
        for part, paths in LINKS.items():
            for path in ["LICENSING.md", *paths]:
                for fault in ("absent", "corrupt", "link"):
                    with self.subTest(part=part, path=path, fault=fault):
                        files = {**self.files, **self.linked(part)}
                        if fault == "absent":
                            del files[path]
                        elif fault == "corrupt":
                            files[path] = b"wrong"
                        else:
                            link = b"](" + path.encode() + b")"
                            self.assertIn(link, files[DECLARATION])
                            files[DECLARATION] = files[DECLARATION].replace(link, b"](other)")
                        key = self.package(part, files, include_links=False)
                        with self.assertRaisesRegex(RuntimeError, "notice"):
                            collect_notices(self.feed, [key])

    def test_nested_duplicate_entries_compare_every_copy(self):
        for part, path in (("Formats", SABA), ("Animation", BABYLON), ("Physics.Bullet", CREDITS),
                           ("Physics.Bullet", GIMPACT), ("Rendering.D3D12", FSR1), ("Rendering.D3D12", FSR_API),
                           ("Rendering.D3D12", FSR_API_3P), ("Rendering.D3D12", XESS_API_3P)):
            data = (ROOT / path).read_bytes()
            for pair in ((data, data), (data, b"wrong"), (b"wrong", data)):
                with self.subTest(part=part, identical=pair[0] == pair[1]):
                    files = {**self.files, **self.linked(part)}
                    del files[path]
                    key = self.package(part, files, [(path, value) for value in pair], include_links=False)
                    if pair[0] == pair[1]:
                        self.assertEqual(collect_notices(self.feed, [key])[path], data)
                    else:
                        with self.assertRaisesRegex(RuntimeError, "conflicting notice"):
                            collect_notices(self.feed, [key])

    def test_unselected_links_do_not_ship(self):
        for path in (SMAA, FSR1, FSR_API, FSR_API_3P, XESS_API, XESS_API_3P, CREDITS, GIMPACT,
                     "native/Mmd.Modern.Mikktspace/LICENSE.MikkTSpace.txt"):
            key = self.package("Core", self.files, [(path, (ROOT / path).read_bytes())])
            with self.assertRaisesRegex(RuntimeError, "unexpected notice"):
                collect_notices(self.feed, [key])
        for part in ("Core", "Rendering.D3D12"):
            key = self.package(part, self.files, [("third_party/dlss-api/LICENSE.txt", b"retired dlss notice")])
            with self.assertRaisesRegex(RuntimeError, "unexpected notice"):
                collect_notices(self.feed, [key])

    def test_rendering_d3d12_ships_fsr1_and_vendor_api_notices(self):
        expected_links = (SMAA, FSR1, FSR_API, FSR_API_3P, XESS_API, XESS_API_3P)
        key = self.package("Rendering.D3D12", self.files)
        notices = collect_notices(self.feed, [key])
        for path in expected_links:
            self.assertEqual(notices[path], (ROOT / path).read_bytes())
        tool = Mock(root=self.feed / "d3d12-producer")
        project = self.feed / "d3d12-proj" / "Yukiori.Rendering.D3D12.csproj"
        project.parent.mkdir()
        targets = write_notice_import(tool, project)
        xml_text = targets.read_text(encoding="utf-8")
        for path in expected_links:
            self.assertIn(f'TargetPath="Licenses/Yukiori/{path}"', xml_text)
        self.assertNotIn("dlss-api", xml_text.lower())
        for binary in ("amd_fidelityfx", "libxess.dll", "nvngx_dlss.dll", "mmd_dlss.dll"):
            self.assertNotIn(binary, xml_text.lower())

    def test_one_package_cannot_supply_another_packages_saba_link(self):
        good = self.package("Physics", self.files)
        bad = self.package("Formats", self.files, include_links=False)
        for order in ([good, bad], [bad, good]):
            with self.assertRaisesRegex(RuntimeError, "missing or duplicate notice " + SABA):
                collect_notices(self.feed, order)

    def test_flat_bytes_cannot_replace_a_link_in_output(self):
        key = self.package("Animation", self.files)
        root = self.target / "Licenses/Yukiori"
        for path, data in {**self.files, **self.linked("Animation")}.items():
            if path == BABYLON:
                continue
            target = root / path.removeprefix("notices/")
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
        with self.assertRaisesRegex(RuntimeError, "missing notice " + BABYLON):
            check_notices(self.feed, [key], self.target)
        self.assertFalse((root / BABYLON).exists())

    def test_another_package_cannot_mask_a_missing_target(self):
        complete = self.package("Formats", self.files)
        del self.files[LICENSE]
        incomplete = self.package("Application", self.files)
        with self.assertRaisesRegex(RuntimeError, "missing or duplicate notice"):
            check_notices(self.feed, [complete, incomplete], self.target)

    def test_rejects_wrong_content(self):
        self.files[LICENSE] = self.files[BOUNDARY]
        with self.assertRaisesRegex(RuntimeError, "wrong notice"):
            check_notices(self.feed, [self.package("Formats", self.files)], self.target)

    def test_rejects_broken_relative_link_even_with_both_files(self):
        link = b"](" + BOUNDARY.encode() + b")"
        self.assertIn(link, self.files[DECLARATION])
        self.files[DECLARATION] = self.files[DECLARATION].replace(link, b"](LICENSE.md)")
        with self.assertRaisesRegex(RuntimeError, "missing notice link"):
            check_notices(self.feed, [self.package("Formats", self.files)], self.target)

    def test_bullet_keeps_legacy_name(self):
        self.files[BULLET_COPY] = self.files[LICENSE]
        notices = collect_notices(self.feed, [self.package("Physics.Bullet", self.files)])
        self.assertEqual(notices["LICENSE.Nanoem.txt"], self.files[LICENSE])
        self.assertEqual(notices[LICENSE], self.files[LICENSE])

    def test_rejects_conflicting_legacy_copy(self):
        self.files[BULLET_COPY] = b"different"
        with self.assertRaisesRegex(RuntimeError, "conflicting notice"):
            check_notices(self.feed, [self.package("Physics.Bullet", self.files)], self.target)

    def test_link_roles_cannot_be_swapped_or_masked(self):
        full = b"](" + LICENSE.encode() + b")"
        boundary = b"](" + BOUNDARY.encode() + b")"
        declaration = self.files[DECLARATION]
        line, = (row for row in declaration.splitlines() if row.startswith(b"- Full notices:"))
        swapped = line.replace(full, b"](swap)").replace(boundary, full).replace(b"](swap)", boundary)
        for index, replacement in enumerate((swapped, swapped + b"\n" + line,
                                              line.replace(boundary, full) + b"\n- [Other" + boundary,
                                              line.replace(full, boundary) + b"\n- [Other" + full)):
            with self.subTest(index=index):
                files = {**self.files, DECLARATION: declaration.replace(line, replacement)}
                target = self.feed / f"out{index}"
                target.mkdir()
                with self.assertRaisesRegex(RuntimeError, "missing notice link"):
                    check_notices(self.feed, [self.package(f"Links{index}", files)], target)

    def test_conflicting_entries_in_either_order(self):
        other = self.package("Core", self.files)
        for name, notice, data in (("Physics.Bullet", BULLET_COPY, self.files[LICENSE]),
                                   ("Formats", SHARP_COPY, b"SharpZipLib")):
            for first in (True, False):
                with self.subTest(notice=notice, wrong_first=first):
                    pair = (b"wrong", data) if first else (data, b"wrong")
                    key = self.package(f"{name}{first}",
                                       self.files, [(notice, value) for value in pair])
                    for order, keys in enumerate(([key, other], [other, key])):
                        target = self.feed / f"{name}{first}-{order}"
                        target.mkdir()
                        with self.assertRaisesRegex(RuntimeError, "conflicting notice"):
                            check_notices(self.feed, keys, target)
                        self.assertFalse((target / Path(notice).name).exists())

    def test_identical_flat_entries_merge_but_originals_remain_unique(self):
        for index, name in enumerate((DECLARATION, LICENSE, BOUNDARY, PMM_MPL)):
            key = self.package(f"Original{index}", self.files, [(name, self.files[name])])
            with self.assertRaisesRegex(RuntimeError, "missing or duplicate notice"):
                check_notices(self.feed, [key], self.target)
        copies = [(BULLET_COPY, self.files[LICENSE]), (SHARP_COPY, b"SharpZipLib")]
        keys = [self.package("Formats", self.files, copies[1:] * 2),
                self.package("Physics.Bullet", self.files, copies * 2)]
        for order in (keys, keys[::-1]):
            notices = collect_notices(self.feed, order)
            for name, data in copies:
                self.assertEqual(data, notices[Path(name).name])

    def test_pack_checks_every_entry_against_the_project(self):
        # Give the real pack verifier prebuilt outputs without running MSBuild.
        tool = Mock(root=self.feed / "producer")
        for index, values in enumerate(((b"wrong", b"source"), (b"source", b"wrong"),
                                        (b"wrong", b"wrong"), (), (b"source", b"source"))):
            with self.subTest(values=values):
                name = f"Formats{index}"
                project = self.feed / name / f"Yukiori.{name}.csproj"
                project.parent.mkdir()
                (project.parent / Path(SHARP_COPY).name).write_bytes(b"source")
                dll = project.stem + ".dll"
                built = tool.root / "bin" / project.stem / "Release/net10.0" / dll
                built.parent.mkdir(parents=True)
                built.write_bytes(b"assembly")
                targets = write_notice_import(tool, project)
                common = ROOT / "scripts/sdk/Yukiori.Notices.xml"
                self.package(name, {**self.files, "lib/net10.0/" + dll: built.read_bytes(),
                                    "buildTransitive/" + targets.name: targets.read_bytes(),
                                    "buildTransitive/" + common.name: common.read_bytes()},
                             [(SHARP_COPY, value) for value in values])
                if values == (b"source", b"source"):
                    produce(tool, [project], self.feed)
                else:
                    with self.assertRaisesRegex(RuntimeError, "notice"):
                        produce(tool, [project], self.feed)

    def test_verifier_cannot_repair_missing_output(self):
        key = self.package("Core", self.files)
        with self.assertRaisesRegex(RuntimeError, "missing notice"):
            check_notices(self.feed, [key], self.target)
        self.assertEqual(list(self.target.iterdir()), [])

    def test_cross_package_conflict_in_both_orders(self):
        first = self.package("Animation", self.files, [(SHARP_COPY, b"first")])
        second = self.package("Formats", self.files, [(SHARP_COPY, b"second")])
        for order in ([first, second], [second, first]):
            with self.assertRaisesRegex(RuntimeError, "conflicting notice"):
                check_notices(self.feed, order, self.target)

    def test_does_not_overwrite_an_existing_conflict(self):
        root = self.target / "Licenses/Yukiori"
        for name, data in {**self.files, **self.linked("Formats")}.items():
            (root / name).parent.mkdir(parents=True, exist_ok=True)
            (root / name).write_bytes(data)
        original = root / BOUNDARY
        original.write_bytes(b"existing")
        with self.assertRaisesRegex(RuntimeError, "conflicting notice"):
            check_notices(self.feed, [self.package("Formats", self.files)], self.target)
        self.assertEqual(original.read_bytes(), b"existing")


if __name__ == "__main__":
    unittest.main()
