# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Offline closed-source game distribution audit, repository source/dependency/notice
integrity checks, and non-elevated reparse/path-boundary rejection tests."""

from __future__ import annotations

import ast
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from zipfile import ZipFile

THIS_DIR = Path(__file__).resolve().parent
if str(THIS_DIR) not in sys.path:
    sys.path.insert(0, str(THIS_DIR))

from assets import (  # noqa: E402
    BABYLON,
    BULLET_CREDITS,
    BULLET_GIMPACT,
    FSR1,
    FSR_API,
    FSR_API_3P,
    LINK_DIGESTS,
    PMM_BOUNDARY,
    PMM_LICENSE,
    PMM_MPL,
    SABA,
    SHARPGEN,
    SMAA,
    VORTICE_MATH,
    VORTICE_WINDOWS,
    XESS_API,
    XESS_API_3P,
    library,
)
from offline import digest, read, require  # noqa: E402
from pack import assert_no_host_paths  # noqa: E402
import verify  # noqa: E402

REPO = THIS_DIR.parents[1]
NOTICES_DIR = Path("Licenses/Yukiori")
FORBIDDEN_VENDOR_BINARIES = (
    "amd_fidelityfx_loader_dx12.dll",
    "amd_fidelityfx_upscaler_dx12.dll",
    "libxess.dll",
    "nvngx_dlss.dll",
    "mmd_dlss.dll",
)
MARKDOWN_LINK_RE = re.compile(r"\]\(([^)\s]+)\)")
DRIVE_OR_UNC_RE = re.compile(r"(?:^[A-Za-z]:[\\/]|^\\\\)")
DEVICE_NAME_RE = re.compile(r"^(?:con|prn|aux|nul|com[0-9]|lpt[0-9])(?:\.|$)", re.IGNORECASE)
FILE_ATTRIBUTE_REPARSE_POINT = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x0400)
LOCKFILE_SEARCH_ROOTS = ("src", "tests", "tools", "examples")
EXCLUDED_SCAN_DIRS = frozenset({".git", "bin", "obj", "TestResults", ".vs", ".idea", "__pycache__"})


def is_reparse_or_symlink(path: Path) -> bool:
    try:
        st = os.lstat(path)
    except OSError:
        return False
    if stat.S_ISLNK(st.st_mode):
        return True
    attrs = getattr(st, "st_file_attributes", 0)
    return bool(attrs & FILE_ATTRIBUTE_REPARSE_POINT)


def create_non_elevated_dir_link(link_path: Path, target_dir: Path) -> None:
    """Create a directory reparse point without elevation (NTFS junction on Windows, symlink elsewhere)."""
    if os.name == "nt":
        result = subprocess.run(
            ["cmd", "/c", "mklink", "/J", str(link_path), str(target_dir)],
            capture_output=True,
            text=True,
            timeout=15,
        )
        require(result.returncode == 0, f"mklink /J failed: {result.stdout} {result.stderr}")
    else:
        link_path.symlink_to(target_dir, target_is_directory=True)
    require(is_reparse_or_symlink(link_path), f"expected reparse point or symlink at {link_path}")


def remove_dir_link(link_path: Path) -> None:
    if not os.path.lexists(link_path):
        return
    require(is_reparse_or_symlink(link_path), f"refusing to remove non-reparse path: {link_path}")
    if os.name == "nt":
        result = subprocess.run(
            ["cmd", "/c", "rmdir", str(link_path)],
            capture_output=True,
            text=True,
            timeout=15,
        )
        require(
            result.returncode == 0,
            f"rmdir failed for reparse point {link_path} (exit {result.returncode}): {result.stdout} {result.stderr}",
        )
    else:
        link_path.unlink()


def assert_safe_relative_path(relative: str) -> Path:
    require(isinstance(relative, str) and bool(relative), "empty relative path")
    require("\\" not in relative and "//" not in relative and not relative.endswith("/"),
            f"unsafe path separator: {relative}")
    require(not relative.startswith("/") and ":" not in relative and DRIVE_OR_UNC_RE.search(relative) is None,
            f"unsafe absolute or drive path: {relative}")
    parts = relative.split("/")
    for part in parts:
        require(part not in ("", ".", ".."), f"path traversal component: {relative}")
        require(not part.endswith((" ", ".")), f"trailing dot/space in path: {relative}")
        require(DEVICE_NAME_RE.match(part) is None, f"reserved device name in path: {relative}")
    return Path(*parts)


def assert_tree_has_no_reparse_points(root: Path) -> None:
    # Check reparse/symlink status before exists() so dangling junctions report as redirected roots.
    require(not is_reparse_or_symlink(root), f"redirected root directory: {root}")
    require(root.exists() and root.is_dir(), f"missing directory: {root}")
    stack = [root]
    while stack:
        current = stack.pop()
        with os.scandir(current) as entries:
            for entry in entries:
                item = Path(entry.path)
                require(not is_reparse_or_symlink(item), f"redirected entry inside tree: {item.relative_to(root)}")
                if entry.is_dir(follow_symlinks=False):
                    stack.append(item)


def check_game_images(root: Path, feed: Path, versions: dict[str, str] | None, selected: set[str], actual: set[Path]):
    """Compare the selected managed components, not every optional package in the kit."""
    expected = {Path(name + ".dll") for name in selected}
    require(actual == expected, f"game Yukiori assembly difference: {sorted(map(str, expected ^ actual))}")
    for name in sorted(selected):
        version = verify.package_version(name, versions)
        member, = library(name)
        with ZipFile(feed / f"{name}.{version}.nupkg") as package:
            require(package.namelist().count(member) == 1, f"{name} missing or duplicate assembly")
            expected_hash = hashlib.sha256(package.read(member)).hexdigest()
        require(digest(root / (name + ".dll")) == expected_hash, f"{name} game assembly mismatch")


def audit_distribution_tree(
    root: Path,
    *,
    expected_notices: dict[Path, bytes],
    host_license_bytes: bytes,
    required_plugins: tuple[str, ...] = (),
    expected_assets: dict[str, bytes] | None = None,
    allow_pdb: bool = False,
    release_provenance_kit: Path | None = None,
    expected_yukiori: set[str] | None = None,
    package_feed: Path | None = None,
) -> dict[str, object]:
    """Audit an ordinary host or simulated closed-source game distribution directory."""
    assert_tree_has_no_reparse_points(root)

    # 1. Host proprietary LICENSE and optional proprietary assets remain verbatim.
    host_license = root / "LICENSE"
    require(host_license.is_file(), "missing host LICENSE")
    require(host_license.read_bytes() == host_license_bytes, "host proprietary LICENSE was modified or overwritten")
    for rel, expected_bytes in (expected_assets or {}).items():
        asset_path = root / assert_safe_relative_path(rel)
        require(asset_path.is_file(), f"missing host asset: {rel}")
        require(asset_path.read_bytes() == expected_bytes, f"host asset modified: {rel}")

    # 2. Licenses/Yukiori matches expected notices byte-for-byte with zero leakage or broken links.
    notices_root = root / NOTICES_DIR
    require(notices_root.is_dir(), f"missing {NOTICES_DIR.as_posix()} directory")
    actual_notices = {
        p.relative_to(notices_root): p.read_bytes()
        for p in notices_root.rglob("*")
        if p.is_file()
    }
    missing = sorted(p.as_posix() for p in set(expected_notices) - set(actual_notices))
    extra = sorted(p.as_posix() for p in set(actual_notices) - set(expected_notices))
    require(not missing, f"missing Yukiori notice(s): {', '.join(missing)}")
    require(not extra, f"unexpected Yukiori notice(s): {', '.join(extra)}")
    for rel_path, expected_bytes in expected_notices.items():
        require(actual_notices[rel_path] == expected_bytes, f"tampered Yukiori notice: {rel_path.as_posix()}")

    declaration = actual_notices.get(Path("THIRD_PARTY_NOTICES.md"))
    require(declaration is not None, "missing THIRD_PARTY_NOTICES.md in Licenses/Yukiori")
    require(b"dlss-api" not in declaration.lower(), "retired dlss-api reference leaked into THIRD_PARTY_NOTICES.md")
    for rel_path in expected_notices:
        if rel_path.as_posix() in LINK_DIGESTS or rel_path.as_posix() == "LICENSE":
            link_token = f"]({rel_path.as_posix()})".encode("utf-8")
            require(declaration.count(link_token) == 1, f"broken relative notice link: {rel_path.as_posix()}")

    # 3. Scan full tree for forbidden vendor DLLs, retired DLSS/NGX artifacts, and unintended PDBs.
    file_count = 0
    yukiori_images = set()
    for item in root.rglob("*"):
        if not item.is_file():
            continue
        file_count += 1
        lower_name = item.name.lower()
        if lower_name.startswith("yukiori.") and lower_name.endswith(".dll"):
            yukiori_images.add(item.relative_to(root))
        require(lower_name not in FORBIDDEN_VENDOR_BINARIES, f"forbidden vendor closed-source binary: {item.name}")
        require("dlss" not in lower_name and "nvngx" not in lower_name, f"retired DLSS/NGX artifact: {item.name}")
        if not allow_pdb:
            require(not lower_name.endswith(".pdb"), f"unexpected debug symbol in distribution: {item.name}")

    # 4. Deployed plugins satisfy API 3 manifest contract and path boundaries.
    verified_plugins: list[str] = []
    if required_plugins:
        plugins_root = root / "plugins"
        require(plugins_root.is_dir(), "missing plugins directory")
        for plugin_id in required_plugins:
            safe_id = assert_safe_relative_path(plugin_id)
            plugin_dir = plugins_root / safe_id
            require(plugin_dir.is_dir(), f"missing deployed plugin directory: {plugin_id}")
            manifest_path = plugin_dir / "mda-plugin.json"
            require(manifest_path.is_file(), f"missing plugin manifest: {plugin_id}/mda-plugin.json")
            manifest = read(manifest_path)
            require(manifest.get("schemaVersion") == 1, f"invalid plugin schemaVersion for {plugin_id}")
            require(manifest.get("id") == plugin_id, f"plugin id mismatch for {plugin_id}")
            require(manifest.get("apiVersion") == 3, f"unsupported plugin apiVersion for {plugin_id}")
            entry_assembly = manifest.get("entryAssembly")
            entry_rel = assert_safe_relative_path(entry_assembly)
            entry_path = (plugin_dir / entry_rel).resolve()
            require(entry_path.is_relative_to(plugin_dir.resolve()), f"plugin entry escapes directory: {entry_assembly}")
            require(entry_path.is_file(), f"missing plugin entry assembly: {entry_assembly}")
            verified_plugins.append(plugin_id)

    # 5. Optional release SDK provenance cross-check (zero host paths, zero local-only description).
    provenance_version = None
    versions = None
    if release_provenance_kit is not None:
        prov_path = release_provenance_kit / verify.PROVENANCE
        require(prov_path.is_file(), "missing sdk-provenance.json in release kit")
        raw_prov = prov_path.read_text(encoding="utf-8")
        assert_no_host_paths(raw_prov, forbidden_roots=(REPO, root, release_provenance_kit))
        require("local-verification-only" not in raw_prov.lower(), "local-only description leaked in release provenance")
        feed_packages = {}
        package_feed = package_feed or release_provenance_kit / "feed"
        for entry in package_feed.iterdir():
            require(entry.is_file(), f"unexpected non-file entry in release feed: {entry.name}")
            feed_packages[entry.name] = digest(entry)
        versions = verify.load_package_versions(release_provenance_kit, feed_packages=feed_packages,
                                                feed_dir=package_feed)
        require(versions is not None, "failed to load release versions from sdk-provenance.json")
        provenance_version = read(prov_path)["version"]

    # 6. Local kits have no release receipt. Their selected images must still match the feed.
    if package_feed is not None or expected_yukiori is not None:
        require(package_feed is not None and expected_yukiori, "missing game feed or selected Yukiori components")
        check_game_images(root, package_feed, versions, expected_yukiori, yukiori_images)

    return {
        "filesAudited": file_count,
        "noticesAudited": len(actual_notices),
        "pluginsAudited": verified_plugins,
        "provenanceVersion": provenance_version,
    }


def _find_tracked_lockfiles(repo_root: Path) -> list[Path]:
    found: list[Path] = []
    for root_name in LOCKFILE_SEARCH_ROOTS:
        search_root = repo_root / root_name
        if not search_root.is_dir():
            continue
        for current, dirs, files in os.walk(search_root):
            dirs[:] = sorted(d for d in dirs if d not in EXCLUDED_SCAN_DIRS)
            if "packages.lock.json" in files:
                found.append(Path(current) / "packages.lock.json")
    return sorted(found)


def verify_repo_source_and_dependency_integrity(repo_root: Path = REPO) -> dict[str, int]:
    """Verify lockfiles, upstream NuGet notices, runtimepack pin, FFmpeg corresponding-source,
    upscaling/DXC manifests, and THIRD_PARTY_NOTICES.md relative link integrity."""
    # 1. All 39 packages.lock.json files parse cleanly with version == 1 and zero duplicate keys.
    lockfiles = _find_tracked_lockfiles(repo_root)
    require(len(lockfiles) == 39, f"expected 39 packages.lock.json files, found {len(lockfiles)}")
    for lock in lockfiles:
        data = read(lock)
        require(data.get("version") == 1, f"unexpected lockfile version in {lock.relative_to(repo_root)}")
        require(isinstance(data.get("dependencies"), dict), f"missing dependencies in {lock.relative_to(repo_root)}")

    # 2. third_party/nuget-notices/manifest.json verbatim originals + Avalonia dual copyright & NOTICE.md.
    nuget_root = repo_root / "third_party/nuget-notices"
    nuget_manifest = read(nuget_root / "manifest.json")
    require(nuget_manifest.get("schemaVersion") == 1, "unexpected nuget-notices schemaVersion")
    entries = nuget_manifest.get("entries", [])
    require(len(entries) == 10, f"expected 10 upstream NuGet notice entries (UP-05..UP-14), found {len(entries)}")
    verified_nuget_files = 0
    for entry in entries:
        for file_rec in entry.get("files", []):
            rel = assert_safe_relative_path(file_rec["path"])
            file_path = nuget_root / rel
            require(file_path.is_file(), f"missing archived NuGet notice: {file_rec['path']}")
            raw = file_path.read_bytes()
            require(len(raw) == file_rec["bytes"], f"byte size mismatch: {file_rec['path']}")
            require(hashlib.sha256(raw).hexdigest() == file_rec["sha256"], f"sha256 mismatch: {file_rec['path']}")
            verified_nuget_files += 1
    require(verified_nuget_files == 13, f"expected 13 archived NuGet notice files, found {verified_nuget_files}")
    mdi_notice = (nuget_root / "UP-06/LICENSE.MaterialDesignIcons").read_text(encoding="utf-8")
    for required_marker in ("Pictogrammers Free License", "Icons: Apache 2.0", "Code: MIT"):
        require(required_marker in mdi_notice, f"UP-06 LICENSE.MaterialDesignIcons missing marker: {required_marker}")
    av_113 = (nuget_root / "UP-08/licence.md").read_text(encoding="utf-8")
    av_110 = (nuget_root / "UP-09/licence.md").read_text(encoding="utf-8")
    av_notice = (nuget_root / "UP-08/NOTICE.md").read_text(encoding="utf-8")
    require("AvaloniaUI OÜ" in av_113, "UP-08 licence missing AvaloniaUI OÜ copyright")
    require(".NET Foundation and Contributors" in av_110, "UP-09 licence missing .NET Foundation copyright")
    for required_clause in ("Microsoft Public License (MS-PL)", "Silverlight Toolkit", "Metsys.Bson", "Chromium", "Flutter"):
        require(required_clause in av_notice, f"Avalonia NOTICE.md missing required attribution: {required_clause}")

    # 3. tools/dotnet-runtime/manifest.json matches global.json SDK version and blocks SDK root digests.
    global_json = read(repo_root / "global.json")
    runtime_manifest = read(repo_root / "tools/dotnet-runtime/manifest.json")
    require(runtime_manifest["sdkVersion"] == global_json["sdk"]["version"], "dotnet-runtime manifest SDK version drift")
    require(runtime_manifest["runtimePackId"] == "Microsoft.NETCore.App.Runtime.win-x64", "unexpected runtimePackId")
    require(runtime_manifest["expectedLicenseExpression"] == "MIT", "expected MIT runtimepack license expression")
    require(len(runtime_manifest.get("blockedSdkRootDigests", [])) >= 2, "missing blockedSdkRootDigests")

    # 4. FFmpeg manifest + LF-only corresponding-source templates.
    ffmpeg_manifest = read(repo_root / "tools/ffmpeg/manifest.json")
    require(ffmpeg_manifest["license"] == "GPL-3.0-or-later", "unexpected FFmpeg license")
    require(len(ffmpeg_manifest["ffmpegCommit"]) == 40 and len(ffmpeg_manifest["buildCommit"]) == 40,
            "FFmpeg manifest must pin 40-char commits")
    corr_dir = repo_root / "tools/ffmpeg/corresponding-source"
    for filename in ("build-from-source.sh", "restore-cache-links.py", "README-FFmpeg-sources.md"):
        raw = (corr_dir / filename).read_bytes()
        require(not raw.startswith(b"\xef\xbb\xbf"), f"unexpected UTF-8 BOM in {filename}")
        require(b"\r" not in raw, f"CRLF detected in Linux corresponding-source file: {filename}")
    restore_py = (corr_dir / "restore-cache-links.py").read_text(encoding="utf-8")
    # Enforce Python 3.8 syntax via feature_version=(3, 8); the file_digest check guards against
    # the known Python 3.11+ hashlib API regression (runtime stdlib parity is not exhaustive).
    ast.parse(restore_py, feature_version=(3, 8))
    require("file_digest" not in restore_py, "restore-cache-links.py must stay Python 3.8+ compatible (no file_digest)")

    # 5. Upscaling manifest (dual-vendor FSR + XeSS, zero DLSS/NGX) & DXC license pins.
    upscaling = read(repo_root / "tools/upscaling/manifest.json")
    providers = upscaling.get("providers", {})
    require(set(providers) == {"fsr", "xess"}, f"expected dual-vendor upscalers {{fsr, xess}}, got {set(providers)}")
    upscaling_repo_map = {
        ("fsr", "LICENSE.md"): repo_root / FSR_API,
        ("fsr", "3rdpartynotice.md"): repo_root / FSR_API_3P,
        ("xess", "LICENSE.txt"): repo_root / XESS_API,
        ("xess", "third-party-programs.txt"): repo_root / XESS_API_3P,
    }
    for (prov, fname), repo_file in upscaling_repo_map.items():
        matched = [item for item in providers[prov]["files"] if item["path"] == fname]
        require(len(matched) == 1, f"missing {prov}/{fname} in tools/upscaling/manifest.json")
        raw = repo_file.read_bytes()
        require(len(raw) == matched[0]["bytes"] and hashlib.sha256(raw).hexdigest() == matched[0]["sha256"],
                f"repo/manifest mismatch for {prov}/{fname}")

    dxc_manifest = read(repo_root / "tools/dxc/manifest.json")
    for item in dxc_manifest["files"]:
        if item["path"].startswith("LICENSE-"):
            lic_path = repo_root / "tools/dxc/licenses" / item["path"]
            require(lic_path.is_file() and digest(lic_path) == item["sha256"], f"DXC license mismatch: {item['path']}")

    # 6. THIRD_PARTY_NOTICES.md relative links resolve on disk and contain no stale references.
    tpn_text = (repo_root / "THIRD_PARTY_NOTICES.md").read_text(encoding="utf-8-sig")
    for stale in ("dlss-api", "PMA_FORMAT_PLAN.md", "UPSCALING_OPEN_SOURCE_REUSE.md"):
        require(stale not in tpn_text, f"stale reference {stale} in THIRD_PARTY_NOTICES.md")
    checked_links = 0
    for raw_target in MARKDOWN_LINK_RE.findall(tpn_text):
        if raw_target.startswith(("http://", "https://", "mailto:", "#")):
            continue
        target = raw_target.split("#", 1)[0]
        if not target:
            continue
        rel = assert_safe_relative_path(target)
        require((repo_root / rel).exists(), f"broken relative link in THIRD_PARTY_NOTICES.md: {raw_target}")
        checked_links += 1
    require(checked_links >= 20, f"expected >=20 local notice links, found {checked_links}")

    return {
        "lockfiles": len(lockfiles),
        "nugetUpstreamFiles": verified_nuget_files,
        "thirdPartyLinks": checked_links,
    }


def build_expected_notices_for_parts(parts: tuple[str, ...]) -> dict[Path, bytes]:
    links = [Path("LICENSE"), Path("LICENSING.md"), Path(PMM_LICENSE), Path(PMM_BOUNDARY), Path(PMM_MPL)]
    if set(parts) & {"Formats", "Animation", "Physics", "Application"}:
        links.append(Path(SABA))
    if "Animation" in parts:
        links.append(Path(BABYLON))
    if "Physics.Bullet" in parts:
        links.extend([Path(BULLET_CREDITS), Path(BULLET_GIMPACT)])
    if "Rendering.D3D12" in parts:
        links.extend([
            Path(SMAA),
            Path(FSR1),
            Path(FSR_API),
            Path(FSR_API_3P),
            Path(XESS_API),
            Path(XESS_API_3P),
            Path(SHARPGEN),
            Path(VORTICE_WINDOWS),
            Path(VORTICE_MATH),
        ])
    result = {path: (REPO / path).read_bytes() for path in [Path("THIRD_PARTY_NOTICES.md"), *links]}
    for part in parts:
        proj_dir = REPO / "src" / ("Yukiori." + part)
        for notice in sorted((*proj_dir.glob("LICENSE.*.txt"), *proj_dir.glob("GIMPACT-LICENSE-*.TXT"))):
            result[Path(notice.name)] = notice.read_bytes()
    if "Rendering.D3D12" in parts:
        for notice in sorted((REPO / "tools/dxc/licenses").glob("LICENSE-*.txt")):
            result[Path(notice.name)] = notice.read_bytes()
    return result


class CorrespondingSourceAndDependencyIntegrityTests(unittest.TestCase):
    def test_repo_lockfiles_notices_runtimepack_ffmpeg_and_upscalers_are_intact(self):
        summary = verify_repo_source_and_dependency_integrity(REPO)
        self.assertEqual(summary["lockfiles"], 39)
        self.assertEqual(summary["nugetUpstreamFiles"], 13)
        self.assertGreaterEqual(summary["thirdPartyLinks"], 20)


class SimulatedClosedSourceGameAuditTests(unittest.TestCase):
    GAME_LICENSE = b"Proprietary Closed-Source Game EULA - All Rights Reserved.\n"
    GAME_ASSET = b"STARLIGHT-PAK-V1-BINARY-PAYLOAD"
    CPU_BEPU_PLUGIN = ("Core", "Animation", "Formats", "Physics", "Application", "Physics.Bepu", "Plugins", "Plugins.Contracts")

    def _stage_game_tree(self, root: Path, parts=CPU_BEPU_PLUGIN, *, include_plugin: bool = True):
        expected_notices = build_expected_notices_for_parts(parts)
        root.mkdir(parents=True, exist_ok=True)
        (root / "LICENSE").write_bytes(self.GAME_LICENSE)
        (root / "StarlightClosedGame.dll").write_bytes(b"simulated-closed-source-game-assembly")
        data_dir = root / "Data"
        data_dir.mkdir()
        (data_dir / "scene.pak").write_bytes(self.GAME_ASSET)
        notices_root = root / NOTICES_DIR
        for rel_path, content in expected_notices.items():
            dest = notices_root / rel_path
            dest.parent.mkdir(parents=True, exist_ok=True)
            dest.write_bytes(content)
        if include_plugin:
            plugin_dir = root / "plugins" / "mda.hello"
            plugin_dir.mkdir(parents=True)
            (plugin_dir / "Mda.HelloPlugin.dll").write_bytes(b"simulated-plugin-binary")
            (plugin_dir / "mda-plugin.json").write_text(
                json.dumps({
                    "schemaVersion": 1,
                    "id": "mda.hello",
                    "name": "Hello Plugin",
                    "version": "1.0.0",
                    "entryAssembly": "Mda.HelloPlugin.dll",
                    "entryType": "Mda.HelloPlugin.HelloPlugin",
                    "apiVersion": 3,
                    "minimumHostVersion": "0.1.0",
                    "capabilities": ["editor.commands"],
                }),
                encoding="utf-8",
            )
        return expected_notices

    def test_valid_closed_source_game_with_plugin_and_notices_passes(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            for label, parts in (
                ("cpu-bepu-plugin", self.CPU_BEPU_PLUGIN),
                ("modern-bepu-plugin", (*self.CPU_BEPU_PLUGIN, "Rendering.D3D12")),
            ):
                with self.subTest(profile=label):
                    game_dir = base / f"StarlightClosedGame-{label}"
                    expected = self._stage_game_tree(game_dir, parts=parts)
                    if "Rendering.D3D12" in parts:
                        for rel in (SHARPGEN, VORTICE_WINDOWS, VORTICE_MATH):
                            self.assertIn(Path(rel), expected)
                    result = audit_distribution_tree(
                        game_dir,
                        expected_notices=expected,
                        host_license_bytes=self.GAME_LICENSE,
                        required_plugins=("mda.hello",),
                        expected_assets={"Data/scene.pak": self.GAME_ASSET},
                    )
                    self.assertEqual(result["pluginsAudited"], ["mda.hello"])
                    self.assertEqual(result["noticesAudited"], len(expected))

    def test_rejects_overwritten_proprietary_license_and_tampered_notices(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            game_dir = base / "GameLicenseClobbered"
            expected = self._stage_game_tree(game_dir)
            (game_dir / "LICENSE").write_bytes((REPO / "LICENSE").read_bytes())
            with self.assertRaisesRegex(RuntimeError, "proprietary LICENSE"):
                audit_distribution_tree(
                    game_dir,
                    expected_notices=expected,
                    host_license_bytes=self.GAME_LICENSE,
                    required_plugins=("mda.hello",),
                )

            tampered_dir = base / "GameNoticeTampered"
            expected = self._stage_game_tree(tampered_dir)
            (tampered_dir / NOTICES_DIR / SABA).write_bytes(b"corrupted")
            with self.assertRaisesRegex(RuntimeError, "tampered Yukiori notice"):
                audit_distribution_tree(
                    tampered_dir,
                    expected_notices=expected,
                    host_license_bytes=self.GAME_LICENSE,
                    required_plugins=("mda.hello",),
                )

    def test_rejects_unselected_backend_notices_vendor_dlls_dlss_and_pdbs(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            for label, rel, content, pattern in (
                ("unselected-d3d12-notice", f"{NOTICES_DIR.as_posix()}/{FSR_API}", b"extra", "unexpected Yukiori notice"),
                ("retired-dlss-dll", "nvngx_dlss.dll", b"MZ", "forbidden vendor closed-source binary"),
                ("vendor-fsr-dll", "amd_fidelityfx_upscaler_dx12.dll", b"MZ", "forbidden vendor closed-source binary"),
                ("vendor-xess-dll", "libxess.dll", b"MZ", "forbidden vendor closed-source binary"),
                ("leaked-pdb", "StarlightClosedGame.pdb", b"BSJB", "unexpected debug symbol"),
            ):
                with self.subTest(case=label):
                    game_dir = base / label
                    expected = self._stage_game_tree(game_dir)
                    target = game_dir / rel
                    target.parent.mkdir(parents=True, exist_ok=True)
                    target.write_bytes(content)
                    with self.assertRaisesRegex(RuntimeError, pattern):
                        audit_distribution_tree(
                            game_dir,
                            expected_notices=expected,
                            host_license_bytes=self.GAME_LICENSE,
                            required_plugins=("mda.hello",),
                        )

    def test_rejects_plugin_path_escape_and_wrong_api_version(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            escape_dir = base / "PluginEscape"
            expected = self._stage_game_tree(escape_dir)
            manifest_path = escape_dir / "plugins/mda.hello/mda-plugin.json"
            manifest = read(manifest_path)
            manifest["entryAssembly"] = "../outside.dll"
            manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
            with self.assertRaisesRegex(RuntimeError, "path traversal"):
                audit_distribution_tree(
                    escape_dir,
                    expected_notices=expected,
                    host_license_bytes=self.GAME_LICENSE,
                    required_plugins=("mda.hello",),
                )

            wrong_api_dir = base / "PluginWrongApi"
            expected = self._stage_game_tree(wrong_api_dir)
            manifest_path = wrong_api_dir / "plugins/mda.hello/mda-plugin.json"
            manifest = read(manifest_path)
            manifest["apiVersion"] = 2
            manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
            with self.assertRaisesRegex(RuntimeError, "unsupported plugin apiVersion"):
                audit_distribution_tree(
                    wrong_api_dir,
                    expected_notices=expected,
                    host_license_bytes=self.GAME_LICENSE,
                    required_plugins=("mda.hello",),
                )

    def test_rejects_non_elevated_directory_reparse_point_inside_distribution(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            outside = base / "outside-secret"
            outside.mkdir()
            (outside / "secret.txt").write_bytes(b"do-not-follow")
            game_dir = base / "GameWithReparse"
            expected = self._stage_game_tree(game_dir)
            link_path = game_dir / "plugins/redirected"
            create_non_elevated_dir_link(link_path, outside)
            try:
                with self.assertRaisesRegex(RuntimeError, "redirected entry inside tree"):
                    audit_distribution_tree(
                        game_dir,
                        expected_notices=expected,
                        host_license_bytes=self.GAME_LICENSE,
                        required_plugins=("mda.hello",),
                    )
                self.assertEqual((outside / "secret.txt").read_bytes(), b"do-not-follow")
            finally:
                remove_dir_link(link_path)

    def test_rejects_redirected_and_dangling_root_reparse_points(self):
        with TemporaryDirectory() as tmp:
            base = Path(tmp)
            target = base / "real-target"
            target.mkdir()
            root_link = base / "redirected-root"
            create_non_elevated_dir_link(root_link, target)
            try:
                with self.assertRaisesRegex(RuntimeError, "redirected root directory"):
                    assert_tree_has_no_reparse_points(root_link)
                # Remove backing target to form a dangling junction/symlink and verify it still reports redirected root.
                target.rmdir()
                with self.assertRaisesRegex(RuntimeError, "redirected root directory"):
                    assert_tree_has_no_reparse_points(root_link)
            finally:
                remove_dir_link(root_link)


if __name__ == "__main__":
    unittest.main()
