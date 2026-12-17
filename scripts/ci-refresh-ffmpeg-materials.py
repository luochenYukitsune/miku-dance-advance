#!/usr/bin/env python3
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Deterministically normalize and verify FFmpeg-9.0.2-build-materials.zip.

Preserves all 7 sealed upstream/build root files and all build-recipes/** entries byte-for-byte,
replaces only the 3 repo-controlled LF helper files from tools/ffmpeg/corresponding-source/,
sets deterministic timestamps and POSIX permissions, and verifies output integrity.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import pathlib
import re
import tempfile
import zipfile

REPO_ROOT = pathlib.Path(__file__).resolve().parent.parent
DEFAULT_TEMPLATES_DIR = REPO_ROOT / 'tools' / 'ffmpeg' / 'corresponding-source'
DEFAULT_MANIFEST_PATH = REPO_ROOT / 'tools' / 'ffmpeg' / 'manifest.json'
DEFAULT_EXPECTED_MEMBERS = 304
DETERMINISTIC_ZIP_DATE = (2026, 11, 15, 0, 0, 0)

SEALED_ROOT_FILES = (
    'ffmpeg-source.tar.gz',
    'binary-job.log',
    'version.txt',
    'buildconf.txt',
    'license.txt',
    'sources-manifest.json',
    'binary-provenance.json',
)

TEMPLATE_SPECS = (
    ('build-from-source.sh', 0o100755),
    ('restore-cache-links.py', 0o100755),
    ('README-FFmpeg-sources.md', 0o100644),
)

BUILD_SH_ANCHORS = (
    "    git clone --filter=blob:none --branch='$GIT_BRANCH' '$FFMPEG_REPO' ffmpeg",
    '-v "$PWD/ffbuild":/ffbuild -v "$BUILD_SCRIPT":/build.sh',
)

LF_TEXT_SUFFIXES = ('.sh', '.py', '.md')
_DRIVE_PREFIX_RE = re.compile(r'^[A-Za-z]:')


def sha256_file(path: pathlib.Path) -> str:
    digest = hashlib.sha256()
    with path.open('rb') as handle:
        for chunk in iter(lambda: handle.read(4 * 1024 * 1024), b''):
            digest.update(chunk)
    return digest.hexdigest()


def _validate_member_name(name: str) -> None:
    if not name or name.startswith(('/', '\\')) or '\\' in name or _DRIVE_PREFIX_RE.match(name):
        raise ValueError(f'Unsafe ZIP member name: {name!r}')
    parts = pathlib.PurePosixPath(name).parts
    if '..' in parts:
        raise ValueError(f'Path traversal rejected in ZIP member name: {name!r}')


def _load_templates(templates_dir: pathlib.Path) -> dict[str, tuple[bytes, int]]:
    templates: dict[str, tuple[bytes, int]] = {}
    for filename, posix_mode in TEMPLATE_SPECS:
        path = templates_dir / filename
        if not path.is_file():
            raise ValueError(f'Missing FFmpeg corresponding-source template: {path}')
        raw = path.read_bytes()
        if raw.startswith(b'\xef\xbb\xbf'):
            raise ValueError(f'Template must be UTF-8 without BOM: {filename}')
        if b'\r' in raw:
            raise ValueError(f'Template must use pure LF line endings (found CR): {filename}')
        try:
            raw.decode('utf-8')
        except UnicodeDecodeError as exc:
            raise ValueError(f'Template is not valid UTF-8: {filename}') from exc
        templates[filename] = (raw, posix_mode)
    return templates


def _assert_build_sh_anchors(build_sh_bytes: bytes, source_label: str) -> None:
    if b'\r' in build_sh_bytes:
        raise ValueError(f'{source_label} contains CR/CRLF line endings.')
    text = build_sh_bytes.decode('utf-8')
    for anchor in BUILD_SH_ANCHORS:
        count = text.count(anchor)
        if count != 1:
            raise ValueError(
                f'Expected exact anchor match (count=1, actual={count}) in {source_label}: {anchor}'
            )


def _assert_provenance_matches_manifest(provenance_bytes: bytes, manifest_path: pathlib.Path) -> None:
    manifest = json.loads(manifest_path.read_text(encoding='utf-8-sig'))
    provenance = json.loads(provenance_bytes.decode('utf-8-sig'))

    for exe_name in ('ffmpeg.exe', 'ffprobe.exe'):
        expected_sha = str(manifest['files'][exe_name]).lower()
        actual_sha = str(provenance.get(exe_name, {}).get('sha256', '')).lower()
        if actual_sha != expected_sha:
            raise ValueError(
                f'binary-provenance.json {exe_name} SHA-256 mismatch: {actual_sha} != {expected_sha}'
            )

    expected_archive_sha = str(manifest['assetSha256']).lower()
    actual_archive_sha = str(provenance.get('archive_sha256', '')).lower()
    if actual_archive_sha != expected_archive_sha:
        raise ValueError(
            f'binary-provenance.json archive_sha256 mismatch: {actual_archive_sha} != {expected_archive_sha}'
        )

    expected_commit = str(manifest['buildCommit']).lower()
    actual_commit = str(provenance.get('upstream_build_commit', '')).lower()
    if actual_commit != expected_commit:
        raise ValueError(
            f'binary-provenance.json upstream_build_commit mismatch: {actual_commit} != {expected_commit}'
        )


def _clone_zip_info(info: zipfile.ZipInfo) -> zipfile.ZipInfo:
    cloned = zipfile.ZipInfo(filename=info.filename, date_time=info.date_time)
    cloned.compress_type = info.compress_type
    cloned.comment = info.comment
    cloned.extra = info.extra
    cloned.create_system = info.create_system
    cloned.create_version = info.create_version
    cloned.extract_version = info.extract_version
    cloned.flag_bits = info.flag_bits
    cloned.internal_attr = info.internal_attr
    cloned.external_attr = info.external_attr
    return cloned


def refresh_ffmpeg_materials(
    input_zip: pathlib.Path,
    output_zip: pathlib.Path,
    *,
    templates_dir: pathlib.Path = DEFAULT_TEMPLATES_DIR,
    manifest_path: pathlib.Path = DEFAULT_MANIFEST_PATH,
    expected_member_count: int | None = DEFAULT_EXPECTED_MEMBERS,
) -> dict[str, object]:
    """Normalize donor FFmpeg build-materials ZIP and return verification summary."""
    input_path = input_zip.resolve()
    output_path = output_zip.resolve()
    if not input_path.is_file():
        raise ValueError(f'Input ZIP does not exist: {input_path}')
    if not manifest_path.is_file():
        raise ValueError(f'FFmpeg manifest does not exist: {manifest_path}')

    templates = _load_templates(templates_dir)
    template_names = set(templates.keys())
    sealed_set = set(SEALED_ROOT_FILES)

    # Step 1: Validate input archive structure, sealed root files, provenance, and build.sh anchors.
    # Preserved entries are buffered in memory (~20-30 MiB for the pinned FFmpeg-9.0.2-build-materials.zip);
    # switch to a two-pass sorted stream copy if a future donor archive grows substantially larger.
    preserved_entries: list[tuple[zipfile.ZipInfo, bytes]] = []
    seen_names: set[str] = set()
    root_seen: set[str] = set()
    recipe_count = 0
    provenance_bytes: bytes | None = None
    build_sh_bytes: bytes | None = None

    with zipfile.ZipFile(input_path, 'r') as src:
        for info in src.infolist():
            name = info.filename
            _validate_member_name(name)
            if name in seen_names:
                raise ValueError(f'Duplicate ZIP member in input: {name}')
            seen_names.add(name)

            if name in template_names:
                continue

            if name in sealed_set:
                raw = src.read(info)
                root_seen.add(name)
                if name == 'binary-provenance.json':
                    provenance_bytes = raw
                preserved_entries.append((_clone_zip_info(info), raw))
                continue

            if name.startswith('build-recipes/'):
                raw = src.read(info)
                recipe_count += 1
                if name == 'build-recipes/build.sh':
                    build_sh_bytes = raw
                preserved_entries.append((_clone_zip_info(info), raw))
                continue

            raise ValueError(f'Unexpected member in FFmpeg build-materials ZIP: {name}')

    missing_sealed = [name for name in SEALED_ROOT_FILES if name not in root_seen]
    if missing_sealed:
        raise ValueError(f'Missing sealed root files in FFmpeg build-materials ZIP: {", ".join(missing_sealed)}')
    if provenance_bytes is None:
        raise ValueError('Missing binary-provenance.json in FFmpeg build-materials ZIP.')
    if build_sh_bytes is None:
        raise ValueError('Missing build-recipes/build.sh in FFmpeg build-materials ZIP.')

    _assert_provenance_matches_manifest(provenance_bytes, manifest_path)
    _assert_build_sh_anchors(build_sh_bytes, 'input build-recipes/build.sh')

    # Step 2 & 3: Write deterministic output ZIP atomically, preserving upstream entries verbatim.
    output_path.parent.mkdir(parents=True, exist_ok=True)
    preserved_entries.sort(key=lambda pair: pair[0].filename)

    fd, tmp_name = tempfile.mkstemp(prefix='.ffmpeg-refresh-', suffix='.zip', dir=str(output_path.parent))
    os.close(fd)
    tmp_path = pathlib.Path(tmp_name)
    try:
        with zipfile.ZipFile(tmp_path, 'w') as dst:
            for info, raw in preserved_entries:
                dst.writestr(info, raw, compress_type=info.compress_type)
            for filename, posix_mode in TEMPLATE_SPECS:
                raw, _ = templates[filename]
                tpl_info = zipfile.ZipInfo(filename=filename, date_time=DETERMINISTIC_ZIP_DATE)
                tpl_info.compress_type = zipfile.ZIP_DEFLATED
                tpl_info.create_system = 3
                tpl_info.external_attr = posix_mode << 16
                dst.writestr(tpl_info, raw, compress_type=zipfile.ZIP_DEFLATED)

        # Step 4 & 5: Re-read output ZIP to verify member count, LF text hygiene, POSIX modes, and anchors.
        with zipfile.ZipFile(tmp_path, 'r') as verify_zip:
            infos = verify_zip.infolist()
            names = [info.filename for info in infos]
            if len(names) != len(set(names)):
                raise ValueError('Output ZIP contains duplicate members.')
            if expected_member_count is not None and len(infos) != expected_member_count:
                raise ValueError(
                    f'Unexpected member count in output ZIP: actual={len(infos)}, expected={expected_member_count}'
                )
            info_by_name = {info.filename: info for info in infos}
            for filename, posix_mode in TEMPLATE_SPECS:
                out_info = info_by_name.get(filename)
                if out_info is None:
                    raise ValueError(f'Missing replaced template in output ZIP: {filename}')
                actual_mode = (out_info.external_attr >> 16) & 0o177777
                if actual_mode != posix_mode:
                    raise ValueError(
                        f'POSIX mode mismatch for {filename}: actual={oct(actual_mode)}, expected={oct(posix_mode)}'
                    )
            for info in infos:
                if info.is_dir():
                    continue
                lower_name = info.filename.lower()
                if lower_name.endswith(LF_TEXT_SUFFIXES):
                    data = verify_zip.read(info)
                    if b'\r' in data:
                        raise ValueError(f'CR/CRLF detected in output ZIP member: {info.filename}')
            _assert_build_sh_anchors(verify_zip.read('build-recipes/build.sh'), 'output build-recipes/build.sh')

        os.replace(tmp_path, output_path)
    except Exception:
        if tmp_path.exists():
            tmp_path.unlink()
        raise

    return {
        'output': str(output_path),
        'sha256': sha256_file(output_path),
        'memberCount': len(preserved_entries) + len(TEMPLATE_SPECS),
        'recipeCount': recipe_count,
        'replacedTemplates': [name for name, _ in TEMPLATE_SPECS],
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--input', type=pathlib.Path, required=True, help='Input donor FFmpeg-9.0.2-build-materials.zip')
    parser.add_argument('--output', type=pathlib.Path, required=True, help='Output normalized ZIP path (may equal --input)')
    parser.add_argument('--templates-dir', type=pathlib.Path, default=DEFAULT_TEMPLATES_DIR)
    parser.add_argument('--manifest', type=pathlib.Path, default=DEFAULT_MANIFEST_PATH)
    parser.add_argument('--expected-member-count', type=int, default=DEFAULT_EXPECTED_MEMBERS)
    args = parser.parse_args(argv)

    summary = refresh_ffmpeg_materials(
        args.input,
        args.output,
        templates_dir=args.templates_dir,
        manifest_path=args.manifest,
        expected_member_count=args.expected_member_count,
    )
    print(
        f"Normalized FFmpeg build materials: members={summary['memberCount']} "
        f"sha256={summary['sha256']}"
    )
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
