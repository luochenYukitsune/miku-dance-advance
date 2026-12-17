# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.
"""Unit tests for scripts/sdk/pack.py optional release mode and sdk-provenance.json."""
from argparse import Namespace
import base64
import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock
from zipfile import ZipFile

from pack import (
    DEFAULT_RELEASE_DESCRIPTION,
    assert_no_host_paths,
    build_provenance,
    produce,
    validate_release_options,
    write_notice_import,
)

ROOT = Path(__file__).resolve().parents[2]
COMMIT_40 = "0123456789abcdef0123456789abcdef01234567"
CORE_FILES = (
    "LICENSE",
    "LICENSING.md",
    "THIRD_PARTY_NOTICES.md",
    "third_party/nanoem-pmm/LICENSE.MIT",
    "third_party/nanoem-pmm/LICENSE.md",
    "third_party/nanoem-pmm/LICENSE.MPL",
)


def make_options(**overrides):
    base = dict(
        release=False,
        version=None,
        description=None,
        commit=None,
        bepu=False,
        bullet=None,
        dxc=None,
        plugin=False,
    )
    base.update(overrides)
    return Namespace(**base)


def make_nuspec(pkg_id, version, description):
    return (
        '<?xml version="1.0" encoding="utf-8"?>'
        '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">'
        "<metadata>"
        f"<id>{pkg_id}</id>"
        f"<version>{version}</version>"
        "<authors>Yukiori</authors>"
        f"<description>{description}</description>"
        "</metadata>"
        "</package>"
    ).encode("utf-8")


class PackReleaseModeTests(unittest.TestCase):
    def test_default_local_mode_returns_none(self):
        self.assertIsNone(validate_release_options(make_options()))

    def test_release_only_flags_rejected_without_release(self):
        for kwargs in (
            dict(version="1.2.3"),
            dict(description="Custom"),
            dict(commit=COMMIT_40),
        ):
            with self.subTest(kwargs=kwargs):
                with self.assertRaisesRegex(RuntimeError, "requires --release"):
                    validate_release_options(make_options(**kwargs))

    def test_release_requires_valid_semver_and_commit_and_non_local_description(self):
        with self.assertRaisesRegex(RuntimeError, "--version"):
            validate_release_options(make_options(release=True))
        for bad_ver in ("1.2", "v1.2.3", "1.2.3+meta", "1.2.3 "):
            with self.subTest(bad_ver=bad_ver):
                with self.assertRaisesRegex(RuntimeError, "--version"):
                    validate_release_options(make_options(release=True, version=bad_ver, commit=COMMIT_40))
        with self.assertRaisesRegex(RuntimeError, "Local-verification-only"):
            validate_release_options(
                make_options(
                    release=True,
                    version="1.2.3-rc.1",
                    description="Local-verification-only",
                    commit=COMMIT_40,
                )
            )
        with self.assertRaisesRegex(RuntimeError, "--commit"):
            validate_release_options(
                make_options(release=True, version="1.2.3", commit="deadbeef")
            )
        cfg = validate_release_options(
            make_options(release=True, version="1.2.3-rc.1", commit=COMMIT_40.upper())
        )
        self.assertEqual(
            cfg,
            dict(
                version="1.2.3-rc.1",
                description=DEFAULT_RELEASE_DESCRIPTION,
                commit=COMMIT_40,
            ),
        )

    def test_assert_no_host_paths_rejects_leaks(self):
        assert_no_host_paths('{"output": "out/Yukiori.Core.1.2.3.nupkg"}')
        for leak in (
            '{"path": "C:\\\\Users\\\\dev\\\\repo"}',
            '{"path": "D:/work/repo"}',
            '{"path": "/home/runner/work/repo"}',
            '{"path": "/Users/dev/work"}',
            '{"path": "\\\\\\\\server\\\\share\\\\pkg"}',
        ):
            with self.subTest(leak=leak):
                with self.assertRaisesRegex(RuntimeError, "leaked"):
                    assert_no_host_paths(leak)

    def test_produce_and_provenance_in_release_mode(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            feed = base / "feed"
            feed.mkdir()
            tool = Mock(root=base / "producer", exe=Path("dotnet.exe"))
            tool.run.return_value = "10.0.102\n"
            project = base / "Yukiori.Core" / "Yukiori.Core.csproj"
            project.parent.mkdir()
            dll = "Yukiori.Core.dll"
            built = tool.root / "bin" / "Yukiori.Core" / "Release/net10.0" / dll
            built.parent.mkdir(parents=True)
            built.write_bytes(b"deterministic-assembly")
            targets = write_notice_import(tool, project)
            common = ROOT / "scripts/sdk/Yukiori.Notices.xml"
            release_cfg = dict(
                version="0.9.0-rc.1",
                description=DEFAULT_RELEASE_DESCRIPTION,
                commit=COMMIT_40,
            )
            pkg_path = feed / f"Yukiori.Core.{release_cfg['version']}.nupkg"
            with ZipFile(pkg_path, "x") as archive:
                archive.writestr(
                    "Yukiori.Core.nuspec",
                    make_nuspec("Yukiori.Core", release_cfg["version"], release_cfg["description"]),
                )
                for rel in CORE_FILES:
                    archive.writestr(rel, (ROOT / rel).read_bytes())
                archive.writestr("lib/net10.0/" + dll, built.read_bytes())
                archive.writestr("buildTransitive/" + targets.name, targets.read_bytes())
                archive.writestr("buildTransitive/" + common.name, common.read_bytes())

            produce(tool, [project], feed, release_cfg=release_cfg)
            build_args = tool.build.call_args.args
            self.assertIn("-p:ContinuousIntegrationBuild=true", build_args)
            self.assertIn("-p:Deterministic=true", build_args)
            self.assertIn(f"-p:PackageVersion={release_cfg['version']}", build_args)
            self.assertIn(f"-p:RepositoryCommit={COMMIT_40}", build_args)
            self.assertNotIn("-p:Description=Local-verification-only", build_args)

            provenance = build_provenance(
                tool,
                feed,
                ["Yukiori.Core"],
                make_options(release=True, version=release_cfg["version"], commit=COMMIT_40),
                release_cfg,
            )
            text = json.dumps(provenance, indent=2, sort_keys=True) + "\n"
            assert_no_host_paths(text, forbidden_roots=(ROOT, base))
            self.assertEqual(provenance["schemaVersion"], 1)
            self.assertEqual(provenance["mode"], "release")
            self.assertTrue(provenance["deterministic"])
            self.assertTrue(provenance["continuousIntegrationBuild"])
            self.assertEqual(provenance["commitSha"], COMMIT_40)
            self.assertEqual(provenance["toolchain"]["dotnetVersion"], "10.0.102")
            self.assertEqual(len(provenance["packages"]), 1)
            entry = provenance["packages"][0]
            raw = pkg_path.read_bytes()
            self.assertEqual(entry["id"], "Yukiori.Core")
            self.assertEqual(entry["version"], release_cfg["version"])
            self.assertEqual(entry["kind"], "yukiori")
            self.assertEqual(entry["sha256"], hashlib.sha256(raw).hexdigest())
            self.assertEqual(entry["sha512"], hashlib.sha512(raw).hexdigest())
            self.assertEqual(
                entry["nupkgSha512Base64"],
                base64.b64encode(hashlib.sha512(raw).digest()).decode("ascii"),
            )


if __name__ == "__main__":
    unittest.main()
