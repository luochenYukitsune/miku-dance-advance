# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Unit tests for scripts/sdk/pack.py release mode, sdk-provenance.json and verify.py version resolution."""
from argparse import Namespace
import base64
import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch
from zipfile import ZipFile

from pack import (
    DEFAULT_RELEASE_DESCRIPTION,
    SEMVER_RE,
    SHA40_RE,
    assert_no_host_paths,
    build_provenance,
    produce,
    validate_release_options,
    write_notice_import,
)
import verify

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


def make_nuspec(pkg_id, version, description, repository_commit=None):
    repo_xml = (
        f'<repository type="git" commit="{repository_commit}" />'
        if repository_commit is not None
        else ""
    )
    return (
        '<?xml version="1.0" encoding="utf-8"?>'
        '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">'
        "<metadata>"
        f"<id>{pkg_id}</id>"
        f"<version>{version}</version>"
        "<authors>Yukiori</authors>"
        f"<description>{description}</description>"
        f"{repo_xml}"
        "</metadata>"
        "</package>"
    ).encode("utf-8")


def write_fake_core_package(feed, tool, project, built, targets, common, *, pkg_version, nuspec_version, nuspec_description, repository_commit):
    pkg_path = feed / f"Yukiori.Core.{pkg_version}.nupkg"
    with ZipFile(pkg_path, "w") as archive:
        archive.writestr(
            "Yukiori.Core.nuspec",
            make_nuspec("Yukiori.Core", nuspec_version, nuspec_description, repository_commit=repository_commit),
        )
        for rel in CORE_FILES:
            archive.writestr(rel, (ROOT / rel).read_bytes())
        archive.writestr("lib/net10.0/Yukiori.Core.dll", built.read_bytes())
        archive.writestr("buildTransitive/" + targets.name, targets.read_bytes())
        archive.writestr("buildTransitive/" + common.name, common.read_bytes())
    return pkg_path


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
        for bad_ver in ("1.2", "v1.2.3", "1.2.3+meta", "1.2.3 ", "1.2.3\n", "0.2.0-rc.1\n"):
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
        for bad_commit in ("", "   ", "deadbeef", COMMIT_40 + "\n", " " + COMMIT_40):
            with self.subTest(bad_commit=bad_commit):
                with self.assertRaisesRegex(RuntimeError, "--commit"):
                    validate_release_options(
                        make_options(release=True, version="1.2.3", commit=bad_commit)
                    )
        self.assertIsNone(SEMVER_RE.match("1.2.3\n"))
        self.assertIsNone(SEMVER_RE.match("0.2.0-rc.1\n"))
        self.assertIsNone(SHA40_RE.match(COMMIT_40 + "\n"))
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
        with patch("pack.Path") as mocked_path:
            mocked_path.return_value.resolve.return_value = "/srv/custom-build-root"
            with self.assertRaisesRegex(RuntimeError, "host root path leaked"):
                assert_no_host_paths(
                    '{"note": "staged under /srv/custom-build-root/kit"}',
                    forbidden_roots=("/srv/custom-build-root",),
                )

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
            pkg_path = write_fake_core_package(
                feed,
                tool,
                project,
                built,
                targets,
                common,
                pkg_version=release_cfg["version"],
                nuspec_version=release_cfg["version"],
                nuspec_description=release_cfg["description"],
                repository_commit=COMMIT_40,
            )

            produce(tool, [project], feed, release_cfg=release_cfg)
            build_args = tool.build.call_args.args
            self.assertIn("-p:ContinuousIntegrationBuild=true", build_args)
            self.assertIn("-p:Deterministic=true", build_args)
            self.assertIn(f"-p:PackageVersion={release_cfg['version']}", build_args)
            self.assertIn(f"-p:RepositoryCommit={COMMIT_40}", build_args)
            self.assertNotIn("-p:Description=Local-verification-only", build_args)

            dep_path = feed / "thirdparty.sample.2.1.0.nupkg"
            with ZipFile(dep_path, "x") as archive:
                archive.writestr(
                    "ThirdParty.Sample.nuspec",
                    make_nuspec("ThirdParty.Sample", "2.1.0", "External dependency"),
                )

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
            self.assertEqual(len(provenance["packages"]), 2)
            by_id = {item["id"]: item for item in provenance["packages"]}
            self.assertEqual(set(by_id), {"Yukiori.Core", "ThirdParty.Sample"})
            entry = by_id["Yukiori.Core"]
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
            dep_entry = by_id["ThirdParty.Sample"]
            dep_raw = dep_path.read_bytes()
            self.assertEqual(dep_entry["version"], "2.1.0")
            self.assertEqual(dep_entry["kind"], "dependency")
            self.assertEqual(dep_entry["sha256"], hashlib.sha256(dep_raw).hexdigest())
            self.assertEqual(dep_entry["sha512"], hashlib.sha512(dep_raw).hexdigest())

    def test_produce_rejects_mismatched_release_nuspec_metadata(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            feed = base / "feed"
            feed.mkdir()
            tool = Mock(root=base / "producer", exe=Path("dotnet.exe"))
            project = base / "Yukiori.Core" / "Yukiori.Core.csproj"
            project.parent.mkdir()
            built = tool.root / "bin" / "Yukiori.Core" / "Release/net10.0" / "Yukiori.Core.dll"
            built.parent.mkdir(parents=True)
            built.write_bytes(b"deterministic-assembly")
            targets = write_notice_import(tool, project)
            common = ROOT / "scripts/sdk/Yukiori.Notices.xml"
            release_cfg = dict(
                version="0.9.0-rc.1",
                description=DEFAULT_RELEASE_DESCRIPTION,
                commit=COMMIT_40,
            )
            cases = (
                ("nuspec version mismatch", dict(nuspec_version="0.9.0-rc.2", nuspec_description=DEFAULT_RELEASE_DESCRIPTION, repository_commit=COMMIT_40)),
                ("nuspec description mismatch", dict(nuspec_version="0.9.0-rc.1", nuspec_description="Wrong description", repository_commit=COMMIT_40)),
                ("nuspec repository commit mismatch", dict(nuspec_version="0.9.0-rc.1", nuspec_description=DEFAULT_RELEASE_DESCRIPTION, repository_commit=None)),
                ("nuspec repository commit mismatch", dict(nuspec_version="0.9.0-rc.1", nuspec_description=DEFAULT_RELEASE_DESCRIPTION, repository_commit="f" * 40)),
            )
            for pattern, kwargs in cases:
                with self.subTest(pattern=pattern, kwargs=kwargs):
                    write_fake_core_package(
                        feed,
                        tool,
                        project,
                        built,
                        targets,
                        common,
                        pkg_version=release_cfg["version"],
                        **kwargs,
                    )
                    with self.assertRaisesRegex(RuntimeError, pattern):
                        produce(tool, [project], feed, release_cfg=release_cfg)


def make_provenance_data(
    version="0.2.0-rc.1",
    *,
    bepu=False,
    bullet=False,
    dxc=False,
    plugin=False,
    dep_versions=None,
    kit=None,
):
    deps = {
        "SharpZipLib": "1.4.2",
        "BepuPhysics": "2.4.0",
        "BepuUtilities": "2.4.0",
        "Vortice.Direct3D12": "2.3.0",
        "Vortice.D3DCompiler": "2.3.0",
        "Vortice.DirectX": "2.3.0",
        "Vortice.DXGI": "2.3.0",
        "Vortice.Mathematics": "1.4.25",
        "SharpGen.Runtime": "2.0.0-beta.13",
        "SharpGen.Runtime.COM": "2.0.0-beta.13",
        "PolySharp": "1.10.0",
    }
    if dep_versions:
        deps.update(dep_versions)
    ids = set(verify.ALLOWED["Cpu"])
    if bepu:
        ids |= verify.ALLOWED["Bepu"]
    if bullet:
        ids |= verify.ALLOWED["Bullet"]
    if dxc:
        ids |= verify.ALLOWED["Modern"]
    if plugin:
        ids |= verify.ALLOWED["Plugin"]
    packages = []
    feed_packages = {}
    for pkg_id in sorted(ids):
        is_yukiori = pkg_id.startswith("Yukiori.")
        pkg_ver = version if is_yukiori else deps[pkg_id]
        file_ver = pkg_ver if is_yukiori else pkg_ver.split("+", 1)[0]
        filename = f"{pkg_id}.{file_ver}.nupkg" if is_yukiori else f"{pkg_id.lower()}.{file_ver}.nupkg"
        raw = f"{pkg_id}/{pkg_ver}".encode("utf-8")
        if kit is not None:
            path = kit / "feed" / filename
            path.parent.mkdir(parents=True, exist_ok=True)
            if is_yukiori:
                with ZipFile(path, "w") as package:
                    package.writestr(pkg_id + ".nuspec", make_nuspec(
                        pkg_id, pkg_ver, DEFAULT_RELEASE_DESCRIPTION, COMMIT_40))
                    package.writestr(f"lib/net10.0/{pkg_id}.dll", raw)
                raw = path.read_bytes()
            else:
                path.write_bytes(raw)
        sha256 = hashlib.sha256(raw).hexdigest()
        sha512_raw = hashlib.sha512(raw).digest()
        packages.append(dict(
            file=filename,
            id=pkg_id,
            version=pkg_ver,
            kind="yukiori" if is_yukiori else "dependency",
            bytes=len(raw),
            sha256=sha256,
            sha512=sha512_raw.hex(),
            nupkgSha512Base64=base64.b64encode(sha512_raw).decode("ascii"),
        ))
        feed_packages[filename] = sha256
    data = dict(
        schemaVersion=1,
        mode="release",
        version=version,
        commitSha=COMMIT_40,
        description=DEFAULT_RELEASE_DESCRIPTION,
        deterministic=True,
        continuousIntegrationBuild=True,
        selection=dict(bepu=bepu, bullet=bullet, dxc=dxc, plugin=plugin),
        toolchain=dict(dotnetExe="dotnet.exe", dotnetVersion="10.0.102", pythonVersion="3.13.0"),
        packages=packages,
    )
    return data, feed_packages


def stage_sample_kit(kit, *, plugin=False):
    sample = kit / "sample"
    sample.mkdir(parents=True, exist_ok=True)
    (kit / "Host.cs").write_text("// host\n", encoding="utf-8")
    sources = {name for names in verify.SOURCE.values() for name in names}
    for name in sources:
        if name in ("HelloPlugin", "NotesPlugin") and not plugin:
            continue
        (sample / f"{name}.cs").write_text(f"// {name}\n", encoding="utf-8")


class VerifyProvenanceResolutionTests(unittest.TestCase):
    def test_release_provenance_resolves_non_default_versions_including_plugin(self):
        for release_version in ("1.2.3", "0.2.0-rc.1"):
            with self.subTest(release_version=release_version), TemporaryDirectory() as tmp:
                base = Path(tmp)
                kit = base / "kit"
                stage_sample_kit(kit, plugin=True)
                provenance, feed_packages = make_provenance_data(
                    release_version, bepu=True, bullet=True, plugin=True, kit=kit
                )
                (kit / verify.PROVENANCE).write_text(
                    json.dumps(provenance, indent=2) + "\n", encoding="utf-8"
                )
                versions = verify.load_package_versions(kit, feed_packages=feed_packages)
                self.assertEqual(versions["Yukiori.Application"], release_version)
                self.assertEqual(versions["Yukiori.Physics.Bepu"], release_version)
                self.assertEqual(versions["Yukiori.Physics.Bullet"], release_version)
                self.assertEqual(versions["Yukiori.Plugins"], release_version)
                self.assertEqual(versions["Yukiori.Plugins.Contracts"], release_version)
                self.assertEqual(versions["SharpZipLib"], "1.4.2")
                self.assertEqual(versions["BepuPhysics"], "2.4.0")
                self.assertEqual(versions["BepuUtilities"], "2.4.0")

                with patch.object(verify, "KIT", kit), patch.object(verify, "SAMPLE", kit / "sample"):
                    for profile, expected_refs in (
                        ("Cpu", {"Yukiori.Application": release_version}),
                        ("Bepu", {"Yukiori.Application": release_version, "Yukiori.Physics.Bepu": release_version}),
                        ("Bullet", {"Yukiori.Application": release_version, "Yukiori.Physics.Bullet": release_version}),
                        ("Plugin", {"Yukiori.Plugins": release_version}),
                        (verify.HELLO, {"Yukiori.Plugins.Contracts": release_version}),
                        (verify.NOTES, {"Yukiori.Plugins.Contracts": release_version}),
                    ):
                        csproj, direct = verify.project(base / "proj" / profile, profile, versions=versions)
                        self.assertEqual(direct, expected_refs)
                        xml = csproj.read_text(encoding="utf-8")
                        for pkg_id, pkg_ver in expected_refs.items():
                            self.assertIn(f'<PackageReference Include="{pkg_id}" Version="[{pkg_ver}]" />', xml)

    def test_release_commit_must_match_each_package_even_after_rehash(self):
        for name, version, commit, diagnostic in (
            (verify.CONTRACT, "1.2.3", None, "repository commit"),
            (verify.CONTRACT, "1.2.3", "a" * 40, "repository commit"),
            (verify.APP, "1.2.3", COMMIT_40, "identity"),
            (verify.CONTRACT, "1.2.4", COMMIT_40, "identity"),
        ):
            with self.subTest(name=name, version=version, commit=commit), TemporaryDirectory() as tmp:
                kit = Path(tmp)
                data, hashes = make_provenance_data("1.2.3", plugin=True, kit=kit)
                entry = next(e for e in data["packages"] if e["id"] == verify.CONTRACT)
                path = kit / "feed" / entry["file"]
                with ZipFile(path, "w") as package:
                    package.writestr(verify.CONTRACT + ".nuspec", make_nuspec(
                        name, version, DEFAULT_RELEASE_DESCRIPTION, commit))
                hashes[path.name] = entry["sha256"] = hashlib.sha256(path.read_bytes()).hexdigest()
                (kit / verify.PROVENANCE).write_text(json.dumps(data), encoding="utf-8")
                with self.assertRaisesRegex(RuntimeError, diagnostic):
                    verify.load_package_versions(kit, feed_packages=hashes)

    def test_conflicting_repository_declarations_are_rejected(self):
        with TemporaryDirectory() as tmp:
            kit = Path(tmp)
            data, hashes = make_provenance_data("1.2.3", kit=kit)
            entry = next(e for e in data["packages"] if e["id"] == verify.APP)
            path = kit / "feed" / entry["file"]
            spec = make_nuspec(verify.APP, "1.2.3", DEFAULT_RELEASE_DESCRIPTION, COMMIT_40)
            with ZipFile(path, "w") as package:
                package.writestr(verify.APP + ".nuspec", spec.replace(
                    b"</metadata>", b'<repository commit="other" /></metadata>'))
            hashes[path.name] = entry["sha256"] = hashlib.sha256(path.read_bytes()).hexdigest()
            (kit / verify.PROVENANCE).write_text(json.dumps(data), encoding="utf-8")
            with self.assertRaisesRegex(RuntimeError, "duplicate <repository>"):
                verify.load_package_versions(kit, feed_packages=hashes)

    def test_game_images_match_selected_release_packages(self):
        from test_deployment_isolation import NOTICES_DIR, audit_distribution_tree

        with TemporaryDirectory() as tmp:
            kit, game = Path(tmp) / "kit", Path(tmp) / "game"
            data, _ = make_provenance_data("1.2.3", bepu=True, plugin=True, kit=kit)
            (kit / verify.PROVENANCE).write_text(json.dumps(data), encoding="utf-8")
            (game / NOTICES_DIR).mkdir(parents=True)
            declaration = Path("THIRD_PARTY_NOTICES.md")
            (game / NOTICES_DIR / declaration).write_bytes(b"test")
            (game / "LICENSE").write_bytes(b"host")
            selected = {verify.APP, verify.CONTRACT}
            for name in selected:
                (game / (name + ".dll")).write_bytes(f"{name}/1.2.3".encode())

            def audit():
                return audit_distribution_tree(
                    game, expected_notices={declaration: b"test"}, host_license_bytes=b"host",
                    release_provenance_kit=kit, expected_yukiori=selected)

            self.assertEqual(audit()["provenanceVersion"], "1.2.3")
            for name in sorted(selected):
                image = game / (name + ".dll")
                original = image.read_bytes()
                image.write_bytes(b"other build")
                with self.assertRaisesRegex(RuntimeError, name):
                    audit()
                image.unlink()
                with self.assertRaisesRegex(RuntimeError, name):
                    audit()
                image.write_bytes(original)
            # The ordinary CI kit uses different versions for the application and the contract.
            local = Path(tmp) / "local"
            local.mkdir()
            for name, version in ((verify.APP, "1.0.0"), (verify.CONTRACT, "4.0.0")):
                with ZipFile(local / f"{name}.{version}.nupkg", "w") as package:
                    package.writestr(f"lib/net10.0/{name}.dll", (game / (name + ".dll")).read_bytes())
            result = audit_distribution_tree(
                game, expected_notices={declaration: b"test"}, host_license_bytes=b"host",
                package_feed=local, expected_yukiori=selected)
            self.assertIsNone(result["provenanceVersion"])
            private_copy = game / "plugins" / "example" / "Yukiori.Plugins.Contracts.dll"
            private_copy.parent.mkdir(parents=True)
            private_copy.write_bytes((game / private_copy.name).read_bytes())
            with self.assertRaisesRegex(RuntimeError, "Yukiori.Plugins.Contracts"):
                audit_distribution_tree(
                    game, expected_notices={declaration: b"test"}, host_license_bytes=b"host",
                    package_feed=local, expected_yukiori=selected)
            private_copy.unlink()
            (game / "Yukiori.Physics.Bepu.dll").write_bytes(b"unselected")
            with self.assertRaisesRegex(RuntimeError, "Yukiori.Physics.Bepu"):
                audit()

    def test_local_mode_without_provenance_falls_back_to_default_versions(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            kit = base / "kit"
            stage_sample_kit(kit, plugin=True)
            self.assertIsNone(verify.load_package_versions(kit))
            with patch.object(verify, "KIT", kit), patch.object(verify, "SAMPLE", kit / "sample"):
                for profile, expected_refs in (
                    ("Cpu", {"Yukiori.Application": "1.0.0"}),
                    ("Modern", {"Yukiori.Application": "1.0.0", "Yukiori.Rendering.D3D12": "2.0.0"}),
                    ("Plugin", {"Yukiori.Plugins": "2.0.0"}),
                    (verify.HELLO, {"Yukiori.Plugins.Contracts": "4.0.0"}),
                    (verify.NOTES, {"Yukiori.Plugins.Contracts": "4.0.0"}),
                ):
                    csproj, direct = verify.project(base / "proj" / profile, profile, versions=None)
                    self.assertEqual(direct, expected_refs)
                    xml = csproj.read_text(encoding="utf-8")
                    for pkg_id, pkg_ver in expected_refs.items():
                        self.assertIn(f'<PackageReference Include="{pkg_id}" Version="[{pkg_ver}]" />', xml)

    def test_corrupt_missing_or_mismatched_provenance_is_rejected(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)

            # 1. Corrupt / invalid JSON
            bad_json_kit = base / "bad-json"
            bad_json_kit.mkdir()
            (bad_json_kit / verify.PROVENANCE).write_text("{not-json", encoding="utf-8")
            with self.assertRaisesRegex(RuntimeError, "invalid sdk-provenance.json"):
                verify.load_package_versions(bad_json_kit)

            # 2. Duplicate JSON key
            dup_key_kit = base / "dup-key"
            dup_key_kit.mkdir()
            (dup_key_kit / verify.PROVENANCE).write_text(
                '{"schemaVersion": 1, "schemaVersion": 1}', encoding="utf-8"
            )
            with self.assertRaisesRegex(RuntimeError, "duplicate JSON key"):
                verify.load_package_versions(dup_key_kit)

            # 3. Unsupported schemaVersion (including bool True) & invalid mode / version
            for label, mutator, pattern in (
                ("bool-schema", lambda d: d.__setitem__("schemaVersion", True), "unsupported schemaVersion"),
                ("bad-mode", lambda d: d.__setitem__("mode", "local"), "mode must be release"),
                ("newline-version", lambda d: d.__setitem__("version", "1.2.3\n"), "invalid release version"),
                ("missing-commit", lambda d: d.pop("commitSha"), "invalid commitSha"),
                ("newline-commit", lambda d: d.update(commitSha=COMMIT_40 + "\n"), "invalid commitSha"),
                ("bad-selection", lambda d: d.__setitem__("selection", {"bepu": False}), "invalid selection"),
                ("empty-packages", lambda d: d.__setitem__("packages", []), "non-empty list"),
            ):
                with self.subTest(case=label):
                    kit = base / label
                    kit.mkdir()
                    data, _ = make_provenance_data("1.2.3")
                    mutator(data)
                    (kit / verify.PROVENANCE).write_text(json.dumps(data), encoding="utf-8")
                    with self.assertRaisesRegex(RuntimeError, pattern):
                        verify.load_package_versions(kit)

            # 4. Missing Yukiori package & missing dependency package
            for missing_id in ("Yukiori.Plugins.Contracts", "SharpZipLib"):
                with self.subTest(missing_id=missing_id):
                    kit = base / ("missing-" + missing_id)
                    kit.mkdir()
                    data, _ = make_provenance_data("0.2.0-rc.1", plugin=True)
                    data["packages"] = [item for item in data["packages"] if item["id"] != missing_id]
                    (kit / verify.PROVENANCE).write_text(json.dumps(data), encoding="utf-8")
                    with self.assertRaisesRegex(RuntimeError, f"missing package.*{missing_id}"):
                        verify.load_package_versions(kit)

            # 5. Version mismatch between Yukiori package and top-level release version
            for bad_pkg in ("Yukiori.Core", "Yukiori.Plugins.Contracts"):
                with self.subTest(mismatch_pkg=bad_pkg):
                    kit = base / ("mismatch-" + bad_pkg)
                    kit.mkdir()
                    data, _ = make_provenance_data("0.2.0-rc.1", plugin=True)
                    for item in data["packages"]:
                        if item["id"] == bad_pkg:
                            item["version"] = "4.0.0" if bad_pkg == verify.CONTRACT else "1.0.0"
                            item["file"] = f"{bad_pkg}.{item['version']}.nupkg"
                    (kit / verify.PROVENANCE).write_text(json.dumps(data), encoding="utf-8")
                    with self.assertRaisesRegex(RuntimeError, f"version mismatch.*{bad_pkg}"):
                        verify.load_package_versions(kit)

            # 6. Feed manifest (packages.json) mismatch against provenance
            drift_kit = base / "feed-drift"
            drift_kit.mkdir()
            data, feed_packages = make_provenance_data("1.2.3")
            (drift_kit / verify.PROVENANCE).write_text(json.dumps(data), encoding="utf-8")
            tampered_feed = dict(feed_packages)
            tampered_feed["Yukiori.Core.1.2.3.nupkg"] = "0" * 64
            with self.assertRaisesRegex(RuntimeError, "does not match packages.json"):
                verify.load_package_versions(drift_kit, feed_packages=tampered_feed)

            # 7. Requesting profile not included in provenance selection (e.g. Plugin when plugin=False)
            cpu_only_kit = base / "cpu-only"
            cpu_only_kit.mkdir()
            data, feed_packages = make_provenance_data("1.2.3", plugin=False, kit=cpu_only_kit)
            (cpu_only_kit / verify.PROVENANCE).write_text(json.dumps(data), encoding="utf-8")
            versions = verify.load_package_versions(cpu_only_kit, feed_packages=feed_packages)
            with self.assertRaisesRegex(RuntimeError, "missing package.*Yukiori.Plugins"):
                verify.resolve_direct_references("Plugin", versions)
            with self.assertRaisesRegex(RuntimeError, "missing package.*Yukiori.Plugins.Contracts"):
                verify.resolve_direct_references(verify.HELLO, versions)

    def test_release_provenance_normalizes_semver2_dependency_build_metadata(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            for idx, valid_meta in enumerate((
                "1.10.0+db53c4a2b3e931e0bf2489b0e405979421e44b64",
                "1.10.0+build.2026.1",
            )):
                with self.subTest(valid_meta=valid_meta):
                    kit = base / f"kit-modern-{idx}"
                    kit.mkdir()
                    data, feed_packages = make_provenance_data(
                        "0.9.0-rc.1",
                        dxc=True,
                        dep_versions={"PolySharp": valid_meta},
                        kit=kit,
                    )
                    (kit / verify.PROVENANCE).write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
                    versions = verify.load_package_versions(kit, feed_packages=feed_packages)
                    self.assertEqual(versions["PolySharp"], "1.10.0")
                    self.assertIn("polysharp.1.10.0.nupkg", feed_packages)

            # A .nupkg filename that failed to strip +buildmetadata must be rejected.
            unstripped_kit = base / "unstripped-filename"
            unstripped_kit.mkdir()
            raw_meta = "1.10.0+db53c4a2b3e931e0bf2489b0e405979421e44b64"
            unstripped_data, unstripped_feed = make_provenance_data(
                "0.9.0-rc.1",
                dxc=True,
                dep_versions={"PolySharp": raw_meta},
            )
            unstripped_name = f"polysharp.{raw_meta}.nupkg"
            for entry in unstripped_data["packages"]:
                if entry["id"] == "PolySharp":
                    old_name = entry["file"]
                    entry["file"] = unstripped_name
                    unstripped_feed[unstripped_name] = unstripped_feed.pop(old_name)
                    break
            (unstripped_kit / verify.PROVENANCE).write_text(json.dumps(unstripped_data), encoding="utf-8")
            with self.assertRaisesRegex(RuntimeError, "does not match"):
                verify.load_package_versions(unstripped_kit, feed_packages=unstripped_feed)

            for idx, bad_meta in enumerate((
                "1.10.0+",
                "1.10.0+a+b",
                "1.10.0+.",
                "1.10.0+.abc",
                "1.10.0+abc.",
                "1.10.0+a..b",
            )):
                with self.subTest(bad_meta=bad_meta):
                    bad_kit = base / f"bad-meta-{idx}"
                    bad_kit.mkdir()
                    bad_data, bad_feed = make_provenance_data(
                        "0.9.0-rc.1",
                        dxc=True,
                        dep_versions={"PolySharp": bad_meta},
                    )
                    (bad_kit / verify.PROVENANCE).write_text(json.dumps(bad_data), encoding="utf-8")
                    with self.assertRaisesRegex(RuntimeError, "invalid dependency version"):
                        verify.load_package_versions(bad_kit, feed_packages=bad_feed)


if __name__ == "__main__":
    unittest.main()
