# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.
"""Zero-dependency documentation integrity checker.

Checks all non-third-party Markdown files and the Jekyll docs site configuration:
1. Relative Markdown links and image references (including HTML <img> tags).
2. Markdown heading/HTML anchors for relative #fragment links.
3. In-repository GitHub blob/tree main links against the local checkout.
4. Jekyll site navigation (docs/_data/navigation.yml), excludes (docs/_config.yml),
   searchable frontmatter titles, orphan pages, out-of-docs relative escapes, and
   layout static asset references.
5. Path/drive-letter privacy hygiene (rejects local absolute user paths and
   single-machine drive letters while allowing explicit generic /path/to/ placeholders).

Read-only: never modifies any file; exits 1 when problems are found.
"""

from __future__ import annotations

import argparse
import os
import pathlib
import re
import sys
import urllib.parse
from dataclasses import dataclass

ROOT = pathlib.Path(__file__).resolve().parent.parent
SKIP_DIRS = frozenset({
    '.git',
    '.idea',
    '.vs',
    'TestResults',
    '__pycache__',
    'bin',
    'compatibility',
    'node_modules',
    'obj',
    'third_party',
    'upstream',
})
REPO_MAIN_URL_RE = re.compile(
    r'^https://github\.com/luochenYukitsune/miku-dance-advance/(?:blob|tree)/main/([^#?]+)'
)
MD_LINK_RE = re.compile(
    r'(!?)\[([^\]]*)\]\(\s*(?:<([^>\n]+)>|([^)\s]+))(?:\s+(?:"[^"]*"|\'[^\']*\'))?\s*\)'
)
HTML_IMG_RE = re.compile(r'<img\b[^>]*\bsrc\s*=\s*["\']([^"\']+)["\']', re.IGNORECASE)
HTML_ID_RE = re.compile(r'\b(?:id|name)\s*=\s*["\']([^"\']+)["\']', re.IGNORECASE)
ATX_HEADING_RE = re.compile(r'^#{1,6}\s+(.+?)\s*#*\s*$')
RELATIVE_URL_ASSET_RE = re.compile(r"""\{\{\s*['"](/[^'"]+)['"]\s*\|\s*relative_url\s*\}\}""")

# Privacy / single-machine path hygiene patterns (generic; never embed local usernames).
HYGIENE_PATTERNS: tuple[tuple[str, re.Pattern[str]], ...] = (
    (
        'Windows user profile path',
        re.compile(r'(?<![A-Za-z0-9_])[A-Za-z]:[/\\]Users[/\\]', re.IGNORECASE),
    ),
    (
        'POSIX home directory path',
        re.compile(r'(?<![A-Za-z0-9_./])(?:/Users|/home)/[A-Za-z0-9._-]+/'),
    ),
    (
        'hardcoded single-machine workspace drive letter',
        re.compile(r"\bworkspace(?:'s)?\s+[A-Za-z]:(?=\s|$)", re.IGNORECASE),
    ),
    (
        'concrete Windows drive-letter path (use a placeholder like <dir>/...)',
        re.compile(r'(?<![A-Za-z0-9_])[A-Za-z]:[/\\](?!path[/\\]to[/\\])'),
    ),
)


@dataclass
class CheckStats:
    markdown_files: int = 0
    relative_links: int = 0
    image_refs: int = 0
    anchors_checked: int = 0
    github_main_links: int = 0
    nav_entries: int = 0
    published_site_pages: int = 0


def is_skipped(path: pathlib.Path, root: pathlib.Path) -> bool:
    return any(part in SKIP_DIRS for part in path.relative_to(root).parts)


def discover_markdown_files(root: pathlib.Path) -> list[pathlib.Path]:
    return sorted(p for p in root.rglob('*.md') if p.is_file() and not is_skipped(p, root))


def strip_code_preserving_lines(text: str) -> list[str]:
    """Return lines with fenced code blocks blanked and inline code spans removed."""
    cleaned_lines: list[str] = []
    in_fence = False
    fence_marker = ''
    for line in text.splitlines():
        stripped = line.lstrip()
        if not in_fence:
            if stripped.startswith('```') or stripped.startswith('~~~'):
                in_fence = True
                fence_marker = stripped[:3]
                cleaned_lines.append('')
                continue
            cleaned_lines.append(re.sub(r'`[^`]*`', '', line))
        else:
            if stripped.startswith(fence_marker):
                in_fence = False
                fence_marker = ''
            cleaned_lines.append('')
    return cleaned_lines


def slugify_heading(heading: str) -> str:
    value = heading.strip().lower()
    value = re.sub(r'`([^`]*)`', r'\1', value)
    value = re.sub(r'\[([^\]]+)\]\([^\)]+\)', r'\1', value)
    value = re.sub(r'<[^>]+>', '', value)
    value = re.sub(r'[^\w\s\-\u4e00-\u9fff\u3040-\u30ff\uac00-\ud7af]', '', value)
    value = re.sub(r'\s+', '-', value.strip())
    return value


def extract_anchors(path: pathlib.Path) -> set[str]:
    anchors: set[str] = set()
    counts: dict[str, int] = {}
    text = path.read_text(encoding='utf-8-sig')
    in_fence = False
    fence_marker = ''
    for line in text.splitlines():
        stripped = line.lstrip()
        if not in_fence:
            if stripped.startswith('```') or stripped.startswith('~~~'):
                in_fence = True
                fence_marker = stripped[:3]
                continue
        else:
            if stripped.startswith(fence_marker):
                in_fence = False
                fence_marker = ''
            continue

        heading_match = ATX_HEADING_RE.match(line)
        if heading_match:
            base = slugify_heading(heading_match.group(1))
            if base:
                if base in counts:
                    counts[base] += 1
                    anchors.add(f'{base}-{counts[base]}')
                else:
                    counts[base] = 0
                    anchors.add(base)
        for html_id in HTML_ID_RE.findall(line):
            anchors.add(html_id.strip().lower())
    return anchors


def extract_frontmatter(text: str) -> str | None:
    if not (text.startswith('---\n') or text.startswith('---\r\n')):
        return None
    end_idx = text.find('\n---', 3)
    if end_idx == -1:
        return None
    return text[3:end_idx]


def parse_config_excludes(config_path: pathlib.Path) -> list[str]:
    excludes: list[str] = []
    in_exclude = False
    for line in config_path.read_text(encoding='utf-8-sig').splitlines():
        if re.match(r'^exclude\s*:', line):
            in_exclude = True
            continue
        if in_exclude:
            match = re.match(r'^\s+-\s+(.+?)\s*$', line)
            if match:
                item = match.group(1).strip().strip('"').strip("'")
                excludes.append(item)
            elif line.strip() and not line.lstrip().startswith('#'):
                in_exclude = False
    return excludes


def parse_navigation_urls(nav_path: pathlib.Path) -> list[str]:
    text = nav_path.read_text(encoding='utf-8-sig')
    return [m.strip().strip('"').strip("'") for m in re.findall(r'^\s+url:\s*(\S+)', text, re.MULTILINE)]


def nav_url_to_doc_path(url: str) -> str:
    clean = url.lstrip('/')
    if not clean:
        return 'index.md'
    if clean.endswith('/'):
        return clean + 'index.md'
    if clean.endswith('.html'):
        return clean[:-5] + '.md'
    return clean + '.md'


def is_within(child: pathlib.Path, parent: pathlib.Path) -> bool:
    try:
        child.resolve().relative_to(parent.resolve())
        return True
    except ValueError:
        return False


def check_markdown_files(
    root: pathlib.Path,
    md_files: list[pathlib.Path],
    stats: CheckStats,
    problems: list[str],
) -> None:
    root_resolved = root.resolve()
    anchors_cache: dict[pathlib.Path, set[str]] = {}

    for path in md_files:
        stats.markdown_files += 1
        rel = path.relative_to(root).as_posix()
        raw_text = path.read_text(encoding='utf-8-sig')

        # 1. Privacy & drive-letter hygiene (including code blocks).
        for lineno, raw_line in enumerate(raw_text.splitlines(), 1):
            for label, pattern in HYGIENE_PATTERNS:
                match = pattern.search(raw_line)
                if match:
                    problems.append(
                        f'{rel}:{lineno}: 隐私/盘符卫生违规（{label}）：命中 `{match.group(0)}`'
                    )

        # 2. Markdown links, images, anchors, and GitHub main URLs (excluding code).
        cleaned_lines = strip_code_preserving_lines(raw_text)
        for lineno, line in enumerate(cleaned_lines, 1):
            for match in MD_LINK_RE.finditer(line):
                is_image = bool(match.group(1))
                target = (match.group(3) or match.group(4) or '').strip()
                if not target or target.startswith(('mailto:', 'tel:', 'javascript:', 'data:')):
                    continue

                if target.startswith(('http://', 'https://')):
                    gh_match = REPO_MAIN_URL_RE.match(target)
                    if gh_match:
                        stats.github_main_links += 1
                        repo_rel = urllib.parse.unquote(gh_match.group(1)).rstrip('/')
                        if not (root / repo_rel).exists():
                            problems.append(f'{rel}:{lineno}: 仓内 GitHub main 链接目标不存在：{target}')
                    continue

                if is_image:
                    stats.image_refs += 1
                else:
                    stats.relative_links += 1

                path_part, _, fragment = target.partition('#')
                path_part = urllib.parse.unquote(path_part.split('?', 1)[0])
                fragment = urllib.parse.unquote(fragment)

                if not path_part:
                    target_path = path
                else:
                    target_path = (path.parent / path_part).resolve()

                if not is_within(target_path, root_resolved):
                    problems.append(f'{rel}:{lineno}: 相对链接越出仓库根目录：{target}')
                    continue

                if not target_path.exists():
                    kind = '图片引用' if is_image else '相对链接'
                    problems.append(f'{rel}:{lineno}: 失效{kind}：{target}')
                    continue

                if fragment and not is_image and target_path.is_file() and target_path.suffix.lower() == '.md':
                    stats.anchors_checked += 1
                    if target_path not in anchors_cache:
                        anchors_cache[target_path] = extract_anchors(target_path)
                    if fragment.lower() not in anchors_cache[target_path]:
                        problems.append(f'{rel}:{lineno}: 失效锚点：{target}')

            for img_src in HTML_IMG_RE.findall(line):
                src = img_src.strip()
                if not src or src.startswith(('http://', 'https://', 'data:', '{{')):
                    continue
                stats.image_refs += 1
                img_path = (path.parent / urllib.parse.unquote(src.split('?', 1)[0])).resolve()
                if not is_within(img_path, root_resolved) or not img_path.exists():
                    problems.append(f'{rel}:{lineno}: 失效 HTML 图片引用：{src}')


def check_jekyll_site(root: pathlib.Path, stats: CheckStats, problems: list[str]) -> None:
    docs_root = root / 'docs'
    config_path = docs_root / '_config.yml'
    nav_path = docs_root / '_data' / 'navigation.yml'
    if not (config_path.is_file() and nav_path.is_file()):
        return

    docs_resolved = docs_root.resolve()
    excludes = parse_config_excludes(config_path)
    exclude_set = set(excludes)
    for item in excludes:
        if not (docs_root / item).exists():
            problems.append(f'docs/_config.yml: exclude 项不存在：{item}')

    nav_urls = parse_navigation_urls(nav_path)
    stats.nav_entries = len(nav_urls)
    nav_doc_set: set[str] = set()
    for url in nav_urls:
        doc_rel = nav_url_to_doc_path(url)
        nav_doc_set.add(doc_rel)
        if not (docs_root / doc_rel).is_file():
            problems.append(f'docs/_data/navigation.yml: 导航目标不存在：{url} -> docs/{doc_rel}')
        elif doc_rel in exclude_set:
            problems.append(f'docs/_data/navigation.yml: 导航目标已被 _config.yml 排除：{url} -> docs/{doc_rel}')

    doc_mds = sorted(
        p.relative_to(docs_root).as_posix()
        for p in docs_root.rglob('*.md')
        if p.is_file() and not is_skipped(p, root)
    )
    for doc_rel in doc_mds:
        if doc_rel in exclude_set:
            continue
        stats.published_site_pages += 1
        doc_path = docs_root / doc_rel
        rel = f'docs/{doc_rel}'
        raw_text = doc_path.read_text(encoding='utf-8-sig')
        frontmatter = extract_frontmatter(raw_text)
        has_title = bool(frontmatter and re.search(r'^title:\s*\S', frontmatter, re.MULTILINE))
        if not has_title:
            problems.append(f'{rel}: 未被 docs/_config.yml 排除但缺少 frontmatter title（无法进入站内搜索）')
        if doc_rel not in nav_doc_set:
            problems.append(f'{rel}: 孤页（既未加入 docs/_data/navigation.yml，也未加入 docs/_config.yml exclude）')

        for lineno, line in enumerate(strip_code_preserving_lines(raw_text), 1):
            for match in MD_LINK_RE.finditer(line):
                target = (match.group(3) or match.group(4) or '').strip()
                if not target or target.startswith(('http://', 'https://', 'mailto:', 'tel:', 'javascript:', '#')):
                    continue
                path_part = urllib.parse.unquote(target.partition('#')[0].split('?', 1)[0])
                if not path_part:
                    continue
                resolved = (doc_path.parent / path_part).resolve()
                if not is_within(resolved, docs_resolved):
                    problems.append(f'{rel}:{lineno}: 文档站已发布页面存在越出 docs/ 的相对链接：{target}')
                else:
                    target_doc_rel = resolved.relative_to(docs_resolved).as_posix()
                    if target_doc_rel in exclude_set:
                        problems.append(f'{rel}:{lineno}: 文档站已发布页面指向被排除的内部文档：{target}')

    layout_path = docs_root / '_layouts' / 'default.html'
    if layout_path.is_file():
        layout_text = layout_path.read_text(encoding='utf-8-sig')
        for asset in RELATIVE_URL_ASSET_RE.findall(layout_text):
            if asset == '/':
                continue
            asset_rel = asset.lstrip('/')
            asset_path = docs_root / asset_rel
            if asset_path.exists():
                continue
            if asset_rel.endswith('.css') and (docs_root / (asset_rel[:-4] + '.scss')).exists():
                continue
            problems.append(f'docs/_layouts/default.html: 静态资源缺失：{asset}')


def parse_args(argv: list[str] | None = None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description='Check Markdown links, images, anchors, Jekyll docs navigation/orphans, and path hygiene.'
    )
    parser.add_argument(
        '--check',
        action='store_true',
        help='Run read-only validation and exit non-zero on any error (default behavior).',
    )
    parser.add_argument(
        '--root',
        type=pathlib.Path,
        default=ROOT,
        help='Repository root directory to inspect (default: parent of scripts/).',
    )
    parser.add_argument(
        '--skip-site',
        action='store_true',
        help='Skip Jekyll site navigation/orphan/exclude checks (diagnostic use only).',
    )
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, 'reconfigure'):
        sys.stdout.reconfigure(encoding='utf-8')
    args = parse_args(argv)
    root = args.root.resolve()
    stats = CheckStats()
    problems: list[str] = []

    md_files = discover_markdown_files(root)
    check_markdown_files(root, md_files, stats, problems)
    if not args.skip_site:
        check_jekyll_site(root, stats, problems)

    summary = (
        f'已检查 {stats.markdown_files} 份 Markdown：'
        f'{stats.relative_links} 条相对链接、{stats.image_refs} 处图片引用、'
        f'{stats.anchors_checked} 处锚点、{stats.github_main_links} 条仓内 GitHub main 链接'
    )
    if not args.skip_site:
        summary += f'；文档站 {stats.nav_entries} 条导航、{stats.published_site_pages} 份发布页'
    print(summary)

    in_ci = 'GITHUB_ACTIONS' in os.environ
    for problem in problems[:200]:
        print(('::error::' + problem) if in_ci else problem)
    if len(problems) > 200:
        print(f'……另有 {len(problems) - 200} 处')

    if problems:
        print(f'共发现 {len(problems)} 处文档问题。')
        return 1
    print('文档检查通过：0 错。')
    return 0


if __name__ == '__main__':
    sys.exit(main())
