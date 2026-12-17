#!/usr/bin/env python3
# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""收集安装包与固定版本 FFmpeg GPL 源码包，生成 SHA256SUMS.txt，并创建/更新公开的 GitHub Release（支持预发布版或正式版）。"""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import importlib.util
import json
import pathlib
import re
import shutil
import subprocess

FFMPEG_BUILD_MATERIALS_ASSET = 'FFmpeg-9.0.2-build-materials.zip'
FFMPEG_SOURCE_ASSETS = (
    'FFmpeg-9.0.2-dependency-sources-1.zip',
    'FFmpeg-9.0.2-dependency-sources-2.zip',
    FFMPEG_BUILD_MATERIALS_ASSET,
    'ffmpeg-n9.0.2-57-gd838f9f9ae-win64-gpl-9.0.zip',
)
REQUIRED_ACCEPTANCE_CHECKS = (
    'editorWorkflow',
    'gpuAndVisual',
    'saveReopen',
    'imageAndVideoExport',
    'localizationAndKeyboard',
    'outsideWorkspace',
)
_SHA256_RE = re.compile(r'^[0-9a-fA-F]{64}$')
_COMMIT_SHA_RE = re.compile(r'^[0-9a-fA-F]{40}$')
_TAG_RE = re.compile(r'^v\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z][0-9A-Za-z._-]*)?$')
_DRIVE_PREFIX_RE = re.compile(r'^[A-Za-z]:')


def _load_json_object(path: pathlib.Path, label: str) -> dict[str, object]:
    if not path.is_file():
        raise SystemExit(f'缺少{label}文件：{path}')
    try:
        data = json.loads(path.read_text(encoding='utf-8-sig'))
    except (OSError, json.JSONDecodeError) as exc:
        raise SystemExit(f'无法解析{label} JSON：{path}（{exc}）') from exc
    if not isinstance(data, dict):
        raise SystemExit(f'{label} 必须是 JSON 对象：{path}')
    return data


def _is_valid_relative_path(value: object) -> bool:
    if not isinstance(value, str) or not value.strip():
        return False
    normalized = value.replace('\\', '/')
    if normalized.startswith('/') or _DRIVE_PREFIX_RE.match(normalized):
        return False
    return '..' not in pathlib.PurePosixPath(normalized).parts


def _index_manifest_files(manifest: dict[str, object]) -> dict[str, str]:
    raw_files = manifest.get('files')
    if not isinstance(raw_files, list) or not raw_files:
        raise SystemExit('package-manifest.json 缺少非空 files 清单。')
    indexed: dict[str, str] = {}
    for item in raw_files:
        if not isinstance(item, dict):
            raise SystemExit('package-manifest.json 的 files 条目格式非法。')
        rel = item.get('path')
        digest = item.get('sha256')
        if not _is_valid_relative_path(rel) or not isinstance(digest, str) or not _SHA256_RE.fullmatch(digest):
            raise SystemExit(f'package-manifest.json 存在非法文件路径或哈希：{rel!r}')
        norm = str(rel).replace('\\', '/')
        if norm in indexed:
            raise SystemExit(f'package-manifest.json 存在重复文件路径：{norm}')
        indexed[norm] = digest.lower()
    return indexed


def validate_formal_release_gate(
    *,
    is_prerelease: bool,
    tag: str,
    commit: str,
    installer_path: pathlib.Path,
    acceptance_path: pathlib.Path | None = None,
    manifest_path: pathlib.Path | None = None,
    installer_meta_path: pathlib.Path | None = None,
    runtime_collection_path: pathlib.Path | None = None,
) -> dict[str, object]:
    """Offline release gate executed before any GitHub API or gh CLI call."""
    if not _TAG_RE.fullmatch(tag):
        raise SystemExit(f'非法的发布标签：{tag}')
    version = tag[1:]
    expected_installer_name = f'MDA-{version}-win-x64-setup.exe'
    resolved_installer = installer_path.resolve()
    if not resolved_installer.is_file() or resolved_installer.name != expected_installer_name:
        raise SystemExit(f'安装包文件名或路径不匹配：{resolved_installer}（期望 {expected_installer_name}）')
    actual_installer_sha = sha256_file(resolved_installer)

    if is_prerelease:
        if installer_meta_path is not None:
            meta = _load_json_object(installer_meta_path, 'installer-meta.json')
            if meta.get('installerFile') != expected_installer_name or meta.get('version') != version:
                raise SystemExit('预发布版 installer-meta.json 的安装包名或版本与发布标签不一致。')
            if str(meta.get('installerSha256', '')).lower() != actual_installer_sha:
                raise SystemExit('预发布版 installer-meta.json 的安装包 SHA-256 与实际 .exe 不一致。')
        return {
            'mode': 'prerelease',
            'version': version,
            'installerSha256': actual_installer_sha,
        }

    # Formal release (prerelease=false): enforce full acceptance, payload binding,
    # Classic readiness, sidecar cryptographic linkage, and pinned .NET runtimepack gate.
    if not _COMMIT_SHA_RE.fullmatch(commit):
        raise SystemExit(f'正式版发布的 --commit 必须是 40 位十六进制 SHA：{commit!r}')
    if acceptance_path is None or manifest_path is None or installer_meta_path is None:
        raise SystemExit('正式版发布（prerelease=false）必须同时提供 --acceptance、--package-manifest 与 --installer-meta。')

    acceptance = _load_json_object(acceptance_path, 'release-acceptance.json')
    manifest = _load_json_object(manifest_path, 'package-manifest.json')
    meta = _load_json_object(installer_meta_path, 'installer-meta.json')

    if acceptance.get('schemaVersion') != 1 or acceptance.get('status') != 'passed':
        raise SystemExit('正式版发布拒绝：release-acceptance.json 必须满足 schemaVersion=1 且 status="passed"。')

    raw_mode = acceptance.get('mode')
    if isinstance(raw_mode, str) and raw_mode.strip():
        mode_lower = raw_mode.strip().lower()
        if mode_lower == 'ci-prerelease' or mode_lower.startswith('ci-') or 'placeholder' in mode_lower:
            raise SystemExit(f'正式版发布拒绝占位回执模式：{raw_mode}')
    if acceptance.get('formalReleaseEligible') is False:
        raise SystemExit('正式版发布拒绝：release-acceptance.json 标记 formalReleaseEligible=false。')

    acceptance_commit = acceptance.get('commit')
    if not isinstance(acceptance_commit, str) or not _COMMIT_SHA_RE.fullmatch(acceptance_commit):
        raise SystemExit('正式版发布拒绝：release-acceptance.json 缺少合法的 40 位提交哈希 commit。')
    if acceptance_commit.lower() != commit.lower():
        raise SystemExit(
            f'正式版发布拒绝：release-acceptance.json 提交不匹配（回执={acceptance_commit}，目标={commit}）。'
        )

    raw_checks = acceptance.get('checks')
    if not isinstance(raw_checks, list):
        raise SystemExit('正式版发布拒绝：release-acceptance.json 缺少 checks 检查列表。')
    for check_id in REQUIRED_ACCEPTANCE_CHECKS:
        matches = [
            row for row in raw_checks
            if isinstance(row, dict)
            and row.get('id') == check_id
            and row.get('status') == 'passed'
            and isinstance(row.get('evidence'), str)
            and row['evidence'].strip() != ''
        ]
        if len(matches) != 1:
            raise SystemExit(f'正式版发布拒绝：release-acceptance.json 未闭环必选验收项 {check_id}（命中 {len(matches)} 条）。')

    payload_obj = acceptance.get('payload')
    payload_files = payload_obj.get('files') if isinstance(payload_obj, dict) else None
    if not isinstance(payload_files, list) or not payload_files:
        raise SystemExit('正式版发布拒绝：release-acceptance.json 缺少非空 payload.files 逐件哈希绑定。')

    if manifest.get('version') != version:
        raise SystemExit(f'正式版发布拒绝：package-manifest.json 版本不匹配（{manifest.get("version")} != {version}）。')
    if manifest.get('selfContained') is not True or manifest.get('installerCompiled') is not True:
        raise SystemExit('正式版发布拒绝：package-manifest.json 必须满足 selfContained=true 且 installerCompiled=true。')
    if manifest.get('releaseEvidencePayloadBound') is not True:
        raise SystemExit('正式版发布拒绝：package-manifest.json 未绑定正式验收载荷（releaseEvidencePayloadBound!=true）。')
    if manifest.get('classicComponentIncluded') is True and manifest.get('classicProductionReady') is not True:
        raise SystemExit('正式版发布拒绝：安装包包含未完成真机验收的 Classic 组件（classicProductionReady!=true）。')

    manifest_files = _index_manifest_files(manifest)
    actual_acceptance_sha = sha256_file(acceptance_path)
    actual_manifest_sha = sha256_file(manifest_path)

    if manifest_files.get('release-acceptance.json') != actual_acceptance_sha:
        raise SystemExit('正式版发布拒绝：package-manifest.json 中锁定的 release-acceptance.json 哈希与侧车文件不一致。')

    seen_bound: set[str] = set()
    for entry in payload_files:
        if not isinstance(entry, dict):
            raise SystemExit('正式版发布拒绝：acceptance.payload.files 存在非法条目。')
        rel = entry.get('path')
        digest = entry.get('sha256')
        if not _is_valid_relative_path(rel) or not isinstance(digest, str) or not _SHA256_RE.fullmatch(digest):
            raise SystemExit(f'正式版发布拒绝：acceptance.payload.files 存在非法路径或哈希：{rel!r}')
        norm = str(rel).replace('\\', '/')
        if norm in seen_bound:
            raise SystemExit(f'正式版发布拒绝：acceptance.payload.files 存在重复路径：{norm}')
        seen_bound.add(norm)
        if manifest_files.get(norm) != digest.lower():
            raise SystemExit(f'正式版发布拒绝：acceptance.payload.files 条目与 package-manifest.json 不一致：{norm}')

    if meta.get('installerFile') != expected_installer_name or meta.get('version') != version:
        raise SystemExit('正式版发布拒绝：installer-meta.json 的安装包文件名或版本不匹配。')
    meta_commit = meta.get('commit')
    if not isinstance(meta_commit, str) or not _COMMIT_SHA_RE.fullmatch(meta_commit):
        raise SystemExit('正式版发布拒绝：installer-meta.json 缺少合法的 40 位提交哈希 commit。')
    if meta_commit.lower() != commit.lower():
        raise SystemExit(
            f'正式版发布拒绝：installer-meta.json 提交不匹配（meta={meta_commit}，目标={commit}）。'
        )
    if str(meta.get('installerSha256', '')).lower() != actual_installer_sha:
        raise SystemExit('正式版发布拒绝：installer-meta.json 的 installerSha256 与实际 .exe 不一致。')
    if str(meta.get('packageManifestSha256', '')).lower() != actual_manifest_sha:
        raise SystemExit('正式版发布拒绝：installer-meta.json 的 packageManifestSha256 与侧车 package-manifest.json 不一致。')
    if str(meta.get('acceptanceSha256', '')).lower() != actual_acceptance_sha:
        raise SystemExit('正式版发布拒绝：installer-meta.json 的 acceptanceSha256 与侧车 release-acceptance.json 不一致。')
    if meta.get('classicComponentIncluded') is True and meta.get('classicProductionReady') is not True:
        raise SystemExit('正式版发布拒绝：installer-meta.json 显示包含未验收 Classic 组件。')
    if meta.get('runtimePackPinMatched') is not True:
        raise SystemExit('正式版发布拒绝：.NET 运行时包未命中 tools/dotnet-runtime/manifest.json 锁定版本与哈希（runtimePackPinMatched!=true）。')
    if meta.get('sdkRootContaminationBlocked') is not True:
        raise SystemExit('正式版发布拒绝：未确认阻断 .NET SDK 根目录声明污染（sdkRootContaminationBlocked!=true）。')

    if runtime_collection_path is not None:
        collection = _load_json_object(runtime_collection_path, 'licenses/dotnet-runtime/collection.json')
        if (
            collection.get('schemaVersion') != 1
            or collection.get('sourceKind') != 'runtimepack-nuget'
            or collection.get('pinMatched') is not True
            or collection.get('sdkRootContaminationBlocked') is not True
        ):
            raise SystemExit('正式版发布拒绝：runtime collection.json 未满足锁定 runtimepack 与反污染要求。')
        if manifest_files.get('licenses/dotnet-runtime/collection.json') != sha256_file(runtime_collection_path):
            raise SystemExit('正式版发布拒绝：runtime collection.json 哈希与 package-manifest.json 不一致。')

    return {
        'mode': 'formal',
        'version': version,
        'installerSha256': actual_installer_sha,
        'boundPayloadFiles': len(seen_bound),
    }


def _refresh_build_materials(archive_path: pathlib.Path) -> str:
    refresh_script = pathlib.Path(__file__).resolve().parent / 'ci-refresh-ffmpeg-materials.py'
    spec = importlib.util.spec_from_file_location('ci_refresh_ffmpeg_materials', refresh_script)
    if spec is None or spec.loader is None:
        raise SystemExit(f'无法加载 FFmpeg 材料规范化脚本：{refresh_script}')
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    summary = module.refresh_ffmpeg_materials(archive_path, archive_path)
    return str(summary['sha256'])


def gh(*args: str) -> str:
    return subprocess.check_output(['gh', *args], text=True, encoding='utf-8')


def sha256_file(path: pathlib.Path) -> str:
    h = hashlib.sha256()
    with path.open('rb') as f:
        for chunk in iter(lambda: f.read(4 * 1024 * 1024), b''):
            h.update(chunk)
    return h.hexdigest()


def find_donor_release(repo: str, current_tag: str) -> tuple[str, dict[str, str]] | None:
    releases = json.loads(gh('api', f'repos/{repo}/releases?per_page=50'))
    for rel in releases:
        if rel.get('tag_name') == current_tag or rel.get('draft'):
            continue
        assets = {a['name']: a.get('digest', '') for a in rel.get('assets', [])}
        if all(name in assets for name in FFMPEG_SOURCE_ASSETS[:3]):
            return rel['tag_name'], assets
    return None


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('--repo', required=True)
    p.add_argument('--tag', required=True)
    p.add_argument('--commit', required=True)
    p.add_argument('--installer', type=pathlib.Path, required=True)
    p.add_argument('--notes', type=pathlib.Path, required=True)
    p.add_argument('--staging-dir', type=pathlib.Path, required=True)
    p.add_argument('--prerelease', default='true', help='true 为预发布版（默认），false 为正式版')
    p.add_argument('--acceptance', type=pathlib.Path, default=None, help='侧车 release-acceptance.json 路径（正式版必填）')
    p.add_argument('--package-manifest', type=pathlib.Path, default=None, help='侧车 package-manifest.json 路径（正式版必填）')
    p.add_argument('--installer-meta', type=pathlib.Path, default=None, help='侧车 installer-meta.json 路径（正式版必填）')
    p.add_argument('--runtime-collection', type=pathlib.Path, default=None, help='可选：licenses/dotnet-runtime/collection.json 路径')
    args = p.parse_args()
    is_prerelease = args.prerelease.strip().lower() not in ('false', '0', 'no')

    gate_result = validate_formal_release_gate(
        is_prerelease=is_prerelease,
        tag=args.tag,
        commit=args.commit,
        installer_path=args.installer,
        acceptance_path=args.acceptance,
        manifest_path=args.package_manifest,
        installer_meta_path=args.installer_meta,
        runtime_collection_path=args.runtime_collection,
    )
    version = str(gate_result['version'])
    expected_installer_name = f'MDA-{version}-win-x64-setup.exe'
    installer = args.installer.resolve()

    notes_text = args.notes.read_text(encoding='utf-8')
    if '## 中文' not in notes_text or '## English' not in notes_text or notes_text.index('## 中文') > notes_text.index('## English'):
        raise SystemExit('发布说明必须包含 "## 中文" 和 "## English"，且中文在前。')

    stage = args.staging_dir.resolve()
    if stage.exists():
        shutil.rmtree(stage)
    stage.mkdir(parents=True)

    staged_files: list[pathlib.Path] = []
    staged_installer = stage / expected_installer_name
    shutil.copy2(installer, staged_installer)
    staged_files.append(staged_installer)

    donor = find_donor_release(args.repo, args.tag)
    if not donor:
        raise SystemExit('未在历史 Release 中找到可复用的 FFmpeg 9.0.2 对应源码包附件。')
    donor_tag, donor_digests = donor
    print(f'从历史版本 {donor_tag} 复用固定版本 FFmpeg 源码附件…')
    def download_verified(name: str) -> tuple[pathlib.Path, str]:
        subprocess.run(['gh', 'release', 'download', donor_tag, '-R', args.repo, '-p', name, '-D', str(stage)], check=True)
        downloaded = stage / name
        actual = sha256_file(downloaded)
        expected_digest = donor_digests[name]
        if expected_digest.startswith('sha256:') and actual != expected_digest[7:].lower():
            raise SystemExit(f'复用附件 {name} 哈希校验不符：{actual} != {expected_digest}')
        return downloaded, actual

    digests = {staged_installer.name: sha256_file(staged_installer)}
    with ThreadPoolExecutor(max_workers=3) as pool:
        for downloaded, digest in pool.map(download_verified, (n for n in FFMPEG_SOURCE_ASSETS if n in donor_digests)):
            staged_files.append(downloaded)
            digests[downloaded.name] = digest

    build_materials_path = stage / FFMPEG_BUILD_MATERIALS_ASSET
    if build_materials_path.is_file():
        refreshed_digest = _refresh_build_materials(build_materials_path)
        digests[FFMPEG_BUILD_MATERIALS_ASSET] = refreshed_digest

    checksum_lines = [f'{digests[name]}  {name}' for name in sorted(digests)]
    sums_file = stage / 'SHA256SUMS.txt'
    sums_file.write_text('\n'.join(checksum_lines) + '\n', encoding='utf-8')
    upload_list = [str(f) for f in staged_files] + [str(sums_file)]

    existing = subprocess.run(['gh', 'release', 'view', args.tag, '-R', args.repo, '--json', 'id'],
                              capture_output=True, text=True)
    title = f'MDA {version}'
    if existing.returncode == 0:
        subprocess.run(['gh', 'release', 'upload', args.tag, *upload_list, '--clobber', '-R', args.repo], check=True)
        edit_cmd = [
            'gh', 'release', 'edit', args.tag, '-R', args.repo,
            '--title', title, '--notes-file', str(args.notes.resolve()),
            '--draft=false', f'--prerelease={"true" if is_prerelease else "false"}',
        ]
        if not is_prerelease:
            edit_cmd.append('--latest')
        subprocess.run(edit_cmd, check=True)
    else:
        create_cmd = [
            'gh', 'release', 'create', args.tag, *upload_list, '-R', args.repo,
            '--target', args.commit, '--title', title,
            '--notes-file', str(args.notes.resolve()),
            '--prerelease' if is_prerelease else '--latest',
        ]
        subprocess.run(create_cmd, check=True)

    rel_info = json.loads(gh('release', 'view', args.tag, '-R', args.repo, '--json', 'url,isDraft,isPrerelease,assets'))
    if rel_info.get('isDraft') or bool(rel_info.get('isPrerelease')) != is_prerelease:
        raise SystemExit('Release 发布类型状态不符合预期。')
    remote_assets = {a['name']: a.get('digest', '') for a in rel_info.get('assets', [])}
    digests[sums_file.name] = sha256_file(sums_file)
    for name, digest in digests.items():
        if remote_assets.get(name) != 'sha256:' + digest:
            raise SystemExit(f'远端附件哈希核验失败：{name}')
    kind_label = '预发布版' if is_prerelease else '正式版'
    print(f'{kind_label}已公开：' + rel_info['url'])


if __name__ == '__main__':
    main()
