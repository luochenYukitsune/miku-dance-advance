#!/usr/bin/env python3
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Offline regression tests for FFmpeg corresponding-source LF templates and deterministic refresh."""
from __future__ import annotations

import importlib.util
import json
import pathlib
import py_compile
import tempfile
import unittest
import zipfile

REPO_ROOT = pathlib.Path(__file__).resolve().parent.parent
TEMPLATES_DIR = REPO_ROOT / 'tools' / 'ffmpeg' / 'corresponding-source'
MANIFEST_PATH = REPO_ROOT / 'tools' / 'ffmpeg' / 'manifest.json'
REFRESH_SCRIPT = REPO_ROOT / 'scripts' / 'ci-refresh-ffmpeg-materials.py'


def _load_refresh_module():
    spec = importlib.util.spec_from_file_location('ci_refresh_ffmpeg_materials', REFRESH_SCRIPT)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


REFRESH = _load_refresh_module()

SAMPLE_BUILD_SH = (
    "#!/bin/bash\n"
    "set -e\n"
    "    git clone --filter=blob:none --branch='$GIT_BRANCH' '$FFMPEG_REPO' ffmpeg\n"
    'docker run -v "$PWD/ffbuild":/ffbuild -v "$BUILD_SCRIPT":/build.sh image\n'
)


def _make_provenance_bytes(manifest: dict[str, object]) -> bytes:
    files = manifest['files']
    assert isinstance(files, dict)
    payload = {
        'archive_sha256': manifest['assetSha256'],
        'upstream_build_commit': manifest['buildCommit'],
        'ffmpeg.exe': {'sha256': files['ffmpeg.exe']},
        'ffprobe.exe': {'sha256': files['ffprobe.exe']},
    }
    return (json.dumps(payload, indent=2) + '\n').encode('utf-8')


def _build_synthetic_donor_zip(
    dest: pathlib.Path,
    *,
    recipe_count: int = 294,
    build_sh_content: bytes | None = None,
    provenance_override: bytes | None = None,
) -> dict[str, bytes]:
    manifest = json.loads(MANIFEST_PATH.read_text(encoding='utf-8-sig'))
    sealed_contents = {
        'ffmpeg-source.tar.gz': b'\x1f\x8b\x08\x00synthetic-tar-gz-bytes',
        'binary-job.log': b'FFmpeg build log line 1\n',
        'version.txt': b'ffmpeg version n9.0.2-57-gd838f9f9ae-20261114\n',
        'buildconf.txt': b'--enable-gpl\n',
        'license.txt': b'GPL-3.0-or-later\n',
        'sources-manifest.json': b'{"archives":[],"aliases":[]}\n',
        'binary-provenance.json': provenance_override or _make_provenance_bytes(manifest),
    }
    recipe_contents: dict[str, bytes] = {
        'build-recipes/build.sh': build_sh_content if build_sh_content is not None else SAMPLE_BUILD_SH.encode('utf-8'),
    }
    for idx in range(1, recipe_count):
        recipe_contents[f'build-recipes/scripts.d/{idx:03d}-dep.sh'] = f'#!/bin/bash\necho {idx}\n'.encode('utf-8')

    with zipfile.ZipFile(dest, 'w') as zf:
        for name, data in sealed_contents.items():
            info = zipfile.ZipInfo(name, date_time=(2026, 11, 14, 12, 37, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            zf.writestr(info, data)
        # Seed legacy CRLF versions of the 3 helper files as in historical donor archives.
        zf.writestr('build-from-source.sh', b'#!/bin/bash\r\necho legacy\r\n')
        zf.writestr('restore-cache-links.py', b'import hashlib\r\n')
        zf.writestr('README-FFmpeg-sources.md', b'These materials accompany MDA 0.1.29.\r\n')
        for name, data in recipe_contents.items():
            info = zipfile.ZipInfo(name, date_time=(2026, 11, 14, 12, 37, 0))
            info.compress_type = zipfile.ZIP_DEFLATED
            zf.writestr(info, data)

    return {**sealed_contents, **recipe_contents}


class FfmpegMaterialsTests(unittest.TestCase):
    def test_repo_templates_are_utf8_no_bom_pure_lf_and_valid(self) -> None:
        for filename, _ in REFRESH.TEMPLATE_SPECS:
            path = TEMPLATES_DIR / filename
            self.assertTrue(path.is_file(), f'Missing template: {path}')
            raw = path.read_bytes()
            self.assertFalse(raw.startswith(b'\xef\xbb\xbf'), f'Unexpected BOM in {filename}')
            self.assertEqual(raw.count(b'\r'), 0, f'CR/CRLF found in {filename}')
            text = raw.decode('utf-8')
            if filename.endswith(('.sh', '.py')):
                self.assertIn('SPDX-License-Identifier: MPL-2.0', text)

        restore_py = TEMPLATES_DIR / 'restore-cache-links.py'
        restore_text = restore_py.read_text(encoding='utf-8')
        self.assertNotIn('file_digest', restore_text, 'Must stay compatible with Python 3.8+')
        self.assertIn("with path.open('rb')", restore_text)
        with tempfile.TemporaryDirectory() as tmp:
            py_compile.compile(str(restore_py), cfile=str(pathlib.Path(tmp) / 'restore.pyc'), doraise=True)

        readme_text = (TEMPLATES_DIR / 'README-FFmpeg-sources.md').read_text(encoding='utf-8')
        self.assertIn('tools/ffmpeg/manifest.json', readme_text)
        self.assertNotIn('bundled with MDA 0.1.29.', readme_text)
        self.assertNotIn('对应 MDA 0.1.29 内置的 FFmpeg', readme_text)

    def test_refresh_preserves_upstream_bytes_sets_posix_modes_and_is_idempotent(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            donor = root / 'donor.zip'
            out1 = root / 'normalized-1.zip'
            out2 = root / 'normalized-2.zip'
            expected_preserved = _build_synthetic_donor_zip(donor)

            summary1 = REFRESH.refresh_ffmpeg_materials(donor, out1)
            self.assertEqual(summary1['memberCount'], 304)
            self.assertEqual(summary1['recipeCount'], 294)

            with zipfile.ZipFile(out1, 'r') as zf:
                infos = {i.filename: i for i in zf.infolist()}
                self.assertEqual(len(infos), 304)
                for name, original_bytes in expected_preserved.items():
                    self.assertEqual(zf.read(name), original_bytes, f'Upstream member altered: {name}')
                for filename, expected_mode in REFRESH.TEMPLATE_SPECS:
                    self.assertEqual(zf.read(filename), (TEMPLATES_DIR / filename).read_bytes())
                    actual_mode = (infos[filename].external_attr >> 16) & 0o177777
                    self.assertEqual(actual_mode, expected_mode, f'Wrong POSIX mode on {filename}')
                    self.assertEqual(infos[filename].create_system, 3)

            summary2 = REFRESH.refresh_ffmpeg_materials(out1, out2)
            self.assertEqual(summary1['sha256'], summary2['sha256'], 'Second normalization must be byte-identical')
            self.assertEqual(out1.read_bytes(), out2.read_bytes())

    def test_refresh_supports_in_place_normalization(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            archive = pathlib.Path(tmp) / 'FFmpeg-9.0.2-build-materials.zip'
            _build_synthetic_donor_zip(archive)
            summary1 = REFRESH.refresh_ffmpeg_materials(archive, archive)
            summary2 = REFRESH.refresh_ffmpeg_materials(archive, archive)
            self.assertEqual(summary1['sha256'], summary2['sha256'])

    def test_refresh_rejects_crlf_template_and_broken_build_sh_anchor(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            donor = root / 'donor.zip'
            _build_synthetic_donor_zip(donor)

            bad_templates = root / 'bad-templates'
            bad_templates.mkdir()
            for filename, _ in REFRESH.TEMPLATE_SPECS:
                raw = (TEMPLATES_DIR / filename).read_bytes()
                if filename == 'build-from-source.sh':
                    raw = raw.replace(b'\n', b'\r\n')
                (bad_templates / filename).write_bytes(raw)
            with self.assertRaisesRegex(ValueError, 'pure LF'):
                REFRESH.refresh_ffmpeg_materials(donor, root / 'out-crlf.zip', templates_dir=bad_templates)

            broken_donor = root / 'broken-anchor.zip'
            _build_synthetic_donor_zip(broken_donor, build_sh_content=b'#!/bin/bash\necho missing-anchor\n')
            with self.assertRaisesRegex(ValueError, 'exact anchor match'):
                REFRESH.refresh_ffmpeg_materials(broken_donor, root / 'out-broken.zip')

            crlf_recipe_donor = root / 'crlf-recipe.zip'
            _build_synthetic_donor_zip(
                crlf_recipe_donor,
                build_sh_content=SAMPLE_BUILD_SH.replace('\n', '\r\n').encode('utf-8'),
            )
            with self.assertRaisesRegex(ValueError, 'CR/CRLF'):
                REFRESH.refresh_ffmpeg_materials(crlf_recipe_donor, root / 'out-crlf-recipe.zip')

    def test_refresh_rejects_provenance_mismatch_and_wrong_member_count(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            bad_prov = json.dumps({
                'archive_sha256': '0' * 64,
                'upstream_build_commit': '0' * 40,
                'ffmpeg.exe': {'sha256': '0' * 64},
                'ffprobe.exe': {'sha256': '0' * 64},
            }).encode('utf-8')
            donor_bad_prov = root / 'bad-prov.zip'
            _build_synthetic_donor_zip(donor_bad_prov, provenance_override=bad_prov)
            with self.assertRaisesRegex(ValueError, 'SHA-256 mismatch'):
                REFRESH.refresh_ffmpeg_materials(donor_bad_prov, root / 'out-prov.zip')

            donor_short = root / 'short.zip'
            _build_synthetic_donor_zip(donor_short, recipe_count=10)
            with self.assertRaisesRegex(ValueError, 'Unexpected member count'):
                REFRESH.refresh_ffmpeg_materials(donor_short, root / 'out-short.zip')


if __name__ == '__main__':
    unittest.main(verbosity=2)
