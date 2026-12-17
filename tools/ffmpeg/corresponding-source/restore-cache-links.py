#!/usr/bin/env python3
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Verify FFmpeg corresponding-source archive hashes and restore cache symlink aliases (Python 3.8+)."""

import hashlib
import json
import pathlib

CHUNK_BYTES = 1024 * 1024


def sha256_file(path: pathlib.Path) -> str:
    digest = hashlib.sha256()
    with path.open('rb') as handle:
        while True:
            chunk = handle.read(CHUNK_BYTES)
            if not chunk:
                break
            digest.update(chunk)
    return digest.hexdigest()


def resolve_within_root(root: pathlib.Path, rel_path: str) -> pathlib.Path:
    if not rel_path or rel_path.startswith(('/', '\\')):
        raise ValueError(f'Unsafe relative path in sources-manifest.json: {rel_path}')
    parts = pathlib.PurePosixPath(rel_path.replace('\\', '/')).parts
    if '..' in parts:
        raise ValueError(f'Parent traversal rejected in sources-manifest.json: {rel_path}')
    candidate = root.joinpath(*parts)
    resolved_root = root.resolve()
    resolved_parent = candidate.parent.resolve()
    if resolved_parent != resolved_root and resolved_root not in resolved_parent.parents:
        raise ValueError(f'Destination escapes root directory: {rel_path}')
    return candidate


def main() -> None:
    root = pathlib.Path(__file__).resolve().parent
    manifest_text = (root / 'sources-manifest.json').read_text(encoding='utf-8')
    manifest = json.loads(manifest_text)

    for archive in manifest['archives']:
        rel_path = archive['path']
        archive_path = resolve_within_root(root, rel_path)
        actual_hash = sha256_file(archive_path)
        expected_hash = str(archive['sha256']).lower()
        if actual_hash != expected_hash:
            raise AssertionError(f'SHA-256 mismatch for {rel_path}: expected {expected_hash}, got {actual_hash}')

    for alias in manifest['aliases']:
        alias_name = alias['name']
        target = alias['target']
        if '/' in target or '\\' in target or target in ('', '.', '..'):
            raise ValueError(f'Unsafe alias target in sources-manifest.json: {target}')
        link_path = resolve_within_root(root, alias_name)
        link_path.parent.mkdir(parents=True, exist_ok=True)
        if not link_path.is_symlink():
            link_path.symlink_to(target)

    print('Source hashes verified; cache aliases restored.')


if __name__ == '__main__':
    main()
