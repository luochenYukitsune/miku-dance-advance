#!/usr/bin/env python3
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Offline unit tests for scripts/ci-publish-release.py formal release hard gate."""
from __future__ import annotations

import hashlib
import importlib.util
import json
import pathlib
import tempfile
import unittest

REPO_ROOT = pathlib.Path(__file__).resolve().parent.parent
PUBLISH_SCRIPT = REPO_ROOT / 'scripts' / 'ci-publish-release.py'


def _load_publish_module():
    spec = importlib.util.spec_from_file_location('ci_publish_release', PUBLISH_SCRIPT)
    assert spec is not None and spec.loader is not None
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


PUBLISH = _load_publish_module()
SAMPLE_COMMIT = 'a' * 40
SAMPLE_TAG = 'v1.0.0'
SAMPLE_VERSION = '1.0.0'


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def _write_json(path: pathlib.Path, obj: object) -> str:
    raw = (json.dumps(obj, indent=2) + '\n').encode('utf-8')
    path.write_bytes(raw)
    return _sha256_bytes(raw)


def _create_valid_formal_fixture(
    root: pathlib.Path,
    *,
    acceptance_override: dict[str, object] | None = None,
    manifest_override: dict[str, object] | None = None,
    meta_override: dict[str, object] | None = None,
    collection_override: dict[str, object] | None = None,
    tamper_acceptance_after_manifest: bool = False,
) -> dict[str, pathlib.Path]:
    installer = root / f'MDA-{SAMPLE_VERSION}-win-x64-setup.exe'
    installer_bytes = b'MZ-synthetic-installer-binary'
    installer.write_bytes(installer_bytes)
    installer_sha = _sha256_bytes(installer_bytes)

    app_sha = _sha256_bytes(b'synthetic-mda-app-dll')
    runtime_collection = {
        'schemaVersion': 1,
        'sourceKind': 'runtimepack-nuget',
        'runtimePackVersion': '10.0.2',
        'pinMatched': True,
        'sdkRootContaminationBlocked': True,
    }
    if collection_override:
        runtime_collection.update(collection_override)
    collection_path = root / 'collection.json'
    collection_sha = _write_json(collection_path, runtime_collection)

    acceptance: dict[str, object] = {
        'schemaVersion': 1,
        'mode': 'formal-real-machine',
        'formalReleaseEligible': True,
        'status': 'passed',
        'commit': SAMPLE_COMMIT,
        'checks': [
            {'id': check_id, 'status': 'passed', 'evidence': f'evidence/{check_id}.log'}
            for check_id in PUBLISH.REQUIRED_ACCEPTANCE_CHECKS
        ],
        'payload': {
            'files': [
                {'path': 'Mda.App.dll', 'sha256': app_sha},
            ],
        },
    }
    if acceptance_override:
        acceptance.update(acceptance_override)
    acceptance_path = root / 'release-acceptance.json'
    acceptance_sha = _write_json(acceptance_path, acceptance)

    manifest: dict[str, object] = {
        'schemaVersion': 1,
        'product': 'MDA',
        'version': SAMPLE_VERSION,
        'selfContained': True,
        'installerCompiled': True,
        'releaseEvidencePayloadBound': True,
        'classicComponentIncluded': True,
        'classicProductionReady': True,
        'files': [
            {'path': 'Mda.App.dll', 'bytes': 21, 'sha256': app_sha},
            {'path': 'release-acceptance.json', 'bytes': acceptance_path.stat().st_size, 'sha256': acceptance_sha},
            {'path': 'licenses/dotnet-runtime/collection.json', 'bytes': collection_path.stat().st_size, 'sha256': collection_sha},
        ],
    }
    if manifest_override:
        manifest.update(manifest_override)
    manifest_path = root / 'package-manifest.json'
    manifest_sha = _write_json(manifest_path, manifest)

    if tamper_acceptance_after_manifest:
        acceptance_path.write_bytes(acceptance_path.read_bytes() + b' ')
        acceptance_sha = _sha256_bytes(acceptance_path.read_bytes())

    meta: dict[str, object] = {
        'schemaVersion': 1,
        'installerFile': installer.name,
        'installerSha256': installer_sha,
        'installerBytes': len(installer_bytes),
        'version': SAMPLE_VERSION,
        'commit': SAMPLE_COMMIT,
        'acceptanceMode': 'formal-real-machine',
        'acceptanceSha256': acceptance_sha,
        'packageManifestSha256': manifest_sha,
        'classicComponentIncluded': True,
        'classicProductionReady': True,
        'runtimePackVersion': '10.0.2',
        'runtimePackPinMatched': True,
        'sdkRootContaminationBlocked': True,
    }
    if meta_override:
        meta.update(meta_override)
    meta_path = root / 'installer-meta.json'
    _write_json(meta_path, meta)

    return {
        'installer': installer,
        'acceptance': acceptance_path,
        'manifest': manifest_path,
        'meta': meta_path,
        'collection': collection_path,
    }


class PublishReleaseGateTests(unittest.TestCase):
    def test_formal_release_passes_when_all_gates_satisfied(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp))
            result = PUBLISH.validate_formal_release_gate(
                is_prerelease=False,
                tag=SAMPLE_TAG,
                commit=SAMPLE_COMMIT,
                installer_path=paths['installer'],
                acceptance_path=paths['acceptance'],
                manifest_path=paths['manifest'],
                installer_meta_path=paths['meta'],
                runtime_collection_path=paths['collection'],
            )
            self.assertEqual(result['mode'], 'formal')
            self.assertEqual(result['boundPayloadFiles'], 1)

    def test_prerelease_allows_ci_prerelease_placeholder_and_verifies_installer_hash(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            root = pathlib.Path(tmp)
            paths = _create_valid_formal_fixture(
                root,
                acceptance_override={'mode': 'ci-prerelease', 'formalReleaseEligible': False, 'checks': [], 'payload': {'fileCount': 1}},
                manifest_override={'releaseEvidencePayloadBound': False, 'classicProductionReady': False},
                meta_override={'acceptanceMode': 'ci-prerelease', 'classicProductionReady': False, 'runtimePackPinMatched': False},
            )
            result = PUBLISH.validate_formal_release_gate(
                is_prerelease=True,
                tag=SAMPLE_TAG,
                commit=SAMPLE_COMMIT,
                installer_path=paths['installer'],
                acceptance_path=paths['acceptance'],
                manifest_path=paths['manifest'],
                installer_meta_path=paths['meta'],
            )
            self.assertEqual(result['mode'], 'prerelease')

            # Prerelease still rejects mismatched installer SHA-256 in installer-meta.json.
            bad_meta = root / 'bad-meta.json'
            meta_obj = json.loads(paths['meta'].read_text(encoding='utf-8'))
            meta_obj['installerSha256'] = '0' * 64
            _write_json(bad_meta, meta_obj)
            with self.assertRaisesRegex(SystemExit, 'SHA-256'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=True,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    installer_meta_path=bad_meta,
                )

    def test_formal_release_rejects_ci_prerelease_and_placeholder_modes(self) -> None:
        for bad_mode in ('ci-prerelease', 'ci-smoke', 'manual-placeholder'):
            with self.subTest(mode=bad_mode), tempfile.TemporaryDirectory() as tmp:
                paths = _create_valid_formal_fixture(pathlib.Path(tmp), acceptance_override={'mode': bad_mode})
                with self.assertRaisesRegex(SystemExit, '占位回执'):
                    PUBLISH.validate_formal_release_gate(
                        is_prerelease=False,
                        tag=SAMPLE_TAG,
                        commit=SAMPLE_COMMIT,
                        installer_path=paths['installer'],
                        acceptance_path=paths['acceptance'],
                        manifest_path=paths['manifest'],
                        installer_meta_path=paths['meta'],
                    )

    def test_formal_release_rejects_missing_sidecars_and_commit_mismatch(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp))
            with self.assertRaisesRegex(SystemExit, '必须同时提供'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                )

        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp), acceptance_override={'commit': 'b' * 40})
            with self.assertRaisesRegex(SystemExit, '提交不匹配'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    acceptance_path=paths['acceptance'],
                    manifest_path=paths['manifest'],
                    installer_meta_path=paths['meta'],
                )

    def test_formal_release_rejects_incomplete_checks_and_missing_payload_binding(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            partial_checks = [
                {'id': cid, 'status': 'passed', 'evidence': 'ok.log'}
                for cid in PUBLISH.REQUIRED_ACCEPTANCE_CHECKS[:-1]
            ]
            paths = _create_valid_formal_fixture(pathlib.Path(tmp), acceptance_override={'checks': partial_checks})
            with self.assertRaisesRegex(SystemExit, 'outsideWorkspace'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    acceptance_path=paths['acceptance'],
                    manifest_path=paths['manifest'],
                    installer_meta_path=paths['meta'],
                )

        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp), acceptance_override={'payload': {'fileCount': 10}})
            with self.assertRaisesRegex(SystemExit, 'payload.files'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    acceptance_path=paths['acceptance'],
                    manifest_path=paths['manifest'],
                    installer_meta_path=paths['meta'],
                )

    def test_formal_release_rejects_sidecar_tampering(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp), tamper_acceptance_after_manifest=True)
            with self.assertRaisesRegex(SystemExit, 'release-acceptance.json 哈希'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    acceptance_path=paths['acceptance'],
                    manifest_path=paths['manifest'],
                    installer_meta_path=paths['meta'],
                )

    def test_formal_release_rejects_installer_meta_commit_tampering(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp), meta_override={'commit': 'c' * 40})
            with self.assertRaisesRegex(SystemExit, 'installer-meta.json 提交不匹配'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    acceptance_path=paths['acceptance'],
                    manifest_path=paths['manifest'],
                    installer_meta_path=paths['meta'],
                )

        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp), meta_override={'commit': ''})
            with self.assertRaisesRegex(SystemExit, 'installer-meta.json 缺少合法的 40 位提交哈希'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    acceptance_path=paths['acceptance'],
                    manifest_path=paths['manifest'],
                    installer_meta_path=paths['meta'],
                )

    def test_formal_release_rejects_unverified_classic_and_runtimepack_failures(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp), manifest_override={'classicProductionReady': False})
            with self.assertRaisesRegex(SystemExit, 'Classic'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    acceptance_path=paths['acceptance'],
                    manifest_path=paths['manifest'],
                    installer_meta_path=paths['meta'],
                )

        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp), meta_override={'runtimePackPinMatched': False})
            with self.assertRaisesRegex(SystemExit, 'runtimePackPinMatched'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    acceptance_path=paths['acceptance'],
                    manifest_path=paths['manifest'],
                    installer_meta_path=paths['meta'],
                )

        with tempfile.TemporaryDirectory() as tmp:
            paths = _create_valid_formal_fixture(pathlib.Path(tmp), meta_override={'sdkRootContaminationBlocked': False})
            with self.assertRaisesRegex(SystemExit, 'sdkRootContaminationBlocked'):
                PUBLISH.validate_formal_release_gate(
                    is_prerelease=False,
                    tag=SAMPLE_TAG,
                    commit=SAMPLE_COMMIT,
                    installer_path=paths['installer'],
                    acceptance_path=paths['acceptance'],
                    manifest_path=paths['manifest'],
                    installer_meta_path=paths['meta'],
                )


if __name__ == '__main__':
    unittest.main(verbosity=2)
