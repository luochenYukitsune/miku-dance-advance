# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.
"""2F-APP-45 S04 read-only NTFS symlink rejection probe (Mode A / optional Mode B).

Runs strictly on pure Python 3.10+ standard library (compatible with `python -I -B -S -X utf8`).
Never elevates privileges, never modifies OS/registry/developer-mode settings, and never writes
to sealed input directories.
"""

from __future__ import annotations

import argparse
import csv
from dataclasses import dataclass
from datetime import datetime, timezone
import hashlib
import io
import json
import os
from pathlib import Path
import platform
import re
import stat
import subprocess
import sys
from typing import Callable, Sequence

DEFAULT_CHECK_SHA256 = "4A24253E43C18A42BC79C3E69E735356419D3802EDADACC94833A44812D39FEE"
DEFAULT_TABLE_SHA256 = "DD512EFDDA9F39B7CBE7991C40D07DC440AB69CB6CEB8DCEA0443596D8D1E1A7"

ROW0_PROJECT = "Yukiori.Animation"
ROW0_DOCUMENT = "15"
ROW0_REL_PATH = "obj/Yukiori.Animation/Release/net10.0/Yukiori.Animation.GlobalUsings.g.cs"
ROW0_LABEL = f"{ROW0_PROJECT}#{ROW0_DOCUMENT} {ROW0_REL_PATH}"

EXIT_OK = 0
EXIT_FAILED = 1
EXIT_FATAL = 2
EXIT_BLOCKED_1314 = 3

WINERROR_PRIVILEGE_NOT_HELD = 1314
_SHA256_RE = re.compile(r"^[0-9A-Fa-f]{64}$")

if os.name == "nt":
    import ctypes
    from ctypes import wintypes

    _GET_FILE_ATTRIBUTES_W = ctypes.WinDLL("kernel32", use_last_error=True).GetFileAttributesW
    _GET_FILE_ATTRIBUTES_W.argtypes = [wintypes.LPCWSTR]
    _GET_FILE_ATTRIBUTES_W.restype = wintypes.DWORD
else:
    _GET_FILE_ATTRIBUTES_W = None


class ProbeFatalError(ValueError):
    """Fatal preflight / input-integrity / root-boundary error (exit code 2)."""


@dataclass(frozen=True)
class PathAttr:
    exists: bool
    is_dir: bool
    is_reparse_point: bool


@dataclass(frozen=True)
class ProbeOps:
    get_path_info: Callable[[Path], PathAttr]
    create_symlink: Callable[[Path, Path, bool], None]
    run_check: Callable[[Path, Path, Path], tuple[int, str, str]]
    remove_reparse_point: Callable[[Path, bool], None]


def _real_get_path_info(path: Path) -> PathAttr:
    if os.name == "nt" and _GET_FILE_ATTRIBUTES_W is not None:
        flags = _GET_FILE_ATTRIBUTES_W(str(path))
        if flags == 0xFFFFFFFF:
            return PathAttr(exists=False, is_dir=False, is_reparse_point=False)
        return PathAttr(
            exists=True,
            is_dir=bool(flags & stat.FILE_ATTRIBUTE_DIRECTORY),
            is_reparse_point=bool(flags & stat.FILE_ATTRIBUTE_REPARSE_POINT),
        )
    try:
        st = path.lstat()
    except FileNotFoundError:
        return PathAttr(exists=False, is_dir=False, is_reparse_point=False)
    is_link = stat.S_ISLNK(st.st_mode)
    is_dir = stat.S_ISDIR(st.st_mode)
    if is_link:
        try:
            is_dir = stat.S_ISDIR(path.stat().st_mode)
        except OSError:
            is_dir = False
    return PathAttr(exists=True, is_dir=is_dir, is_reparse_point=is_link)


def _real_create_symlink(link_path: Path, target_path: Path, target_is_directory: bool) -> None:
    link_path.symlink_to(target_path, target_is_directory=target_is_directory)


def _real_run_check(entry: Path, root: Path, manifest: Path) -> tuple[int, str, str]:
    creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    proc = subprocess.run(
        [sys.executable, "-I", "-B", "-S", "-X", "utf8", str(entry), str(root), str(manifest)],
        cwd=str(entry.parent),
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        creationflags=creationflags,
    )
    return proc.returncode, proc.stdout, proc.stderr


def _real_remove_reparse_point(path: Path, is_dir: bool) -> None:
    if os.name == "nt" and is_dir:
        os.rmdir(path)
    else:
        os.unlink(path)


def default_ops() -> ProbeOps:
    return ProbeOps(
        get_path_info=_real_get_path_info,
        create_symlink=_real_create_symlink,
        run_check=_real_run_check,
        remove_reparse_point=_real_remove_reparse_point,
    )


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def _normalize_sha256(raw: str, label: str) -> str:
    value = raw.strip()
    if not _SHA256_RE.match(value):
        raise ProbeFatalError(f"invalid expected sha256 for {label}")
    return value.upper()


def _validate_and_absolutize(raw: str, label: str) -> Path:
    if not raw or "\x00" in raw:
        raise ProbeFatalError(f"invalid path for {label}")
    candidate = Path(raw)
    if ".." in candidate.parts:
        raise ProbeFatalError(f"lexical parent traversal rejected for {label}")
    # Use os.path.abspath (lexical only; never follows symlinks unlike Path.resolve).
    abs_path = Path(os.path.abspath(raw))
    if not abs_path.is_absolute() or ".." in abs_path.parts:
        raise ProbeFatalError(f"non-absolute path rejected for {label}")
    if os.name == "nt":
        if len(abs_path.drive) != 2 or abs_path.drive[1] != ":":
            raise ProbeFatalError(f"unsupported drive or UNC path rejected for {label}")
        for part in abs_path.parts[1:]:
            if ":" in part or part.endswith((".", " ")):
                raise ProbeFatalError(f"unsafe Windows path component rejected for {label}")
    return abs_path


def _norm_parts(path: Path) -> tuple[str, ...]:
    parts = path.parts
    if os.name == "nt":
        return tuple(p.casefold() for p in parts)
    return parts


def _paths_overlap(a: Path, b: Path) -> bool:
    pa = _norm_parts(a)
    pb = _norm_parts(b)
    n = min(len(pa), len(pb))
    return pa[:n] == pb[:n]


def _is_strict_descendant(path: Path, ancestor: Path) -> bool:
    pp = _norm_parts(path)
    ap = _norm_parts(ancestor)
    return len(pp) > len(ap) and pp[: len(ap)] == ap


def _guard_existing_path(path: Path, expect_dir: bool, label: str, ops: ProbeOps) -> None:
    for ancestor in reversed(path.parents):
        info = ops.get_path_info(ancestor)
        if not info.exists:
            raise ProbeFatalError(f"missing ancestor for {label}")
        if info.is_reparse_point:
            raise ProbeFatalError(f"reparse point rejected in ancestor of {label}")
        if not info.is_dir:
            raise ProbeFatalError(f"non-directory ancestor for {label}")
    leaf_info = ops.get_path_info(path)
    if not leaf_info.exists:
        raise ProbeFatalError(f"missing {label}")
    if leaf_info.is_reparse_point:
        raise ProbeFatalError(f"reparse point rejected at {label}")
    if leaf_info.is_dir != expect_dir:
        raise ProbeFatalError(f"unexpected path type at {label}")


def _guard_existing_ancestors(path: Path, label: str, ops: ProbeOps) -> None:
    saw_missing = False
    for ancestor in reversed(path.parents):
        info = ops.get_path_info(ancestor)
        if not info.exists:
            saw_missing = True
            continue
        if saw_missing:
            raise ProbeFatalError(f"inconsistent ancestor chain for {label}")
        if info.is_reparse_point:
            raise ProbeFatalError(f"reparse point rejected in ancestor of {label}")
        if not info.is_dir:
            raise ProbeFatalError(f"non-directory ancestor for {label}")


def _safe_remove_tree(root: Path, ops: ProbeOps) -> None:
    """Remove a directory tree bottom-up without ever descending into reparse points."""
    info = ops.get_path_info(root)
    if not info.exists:
        return
    if info.is_reparse_point:
        ops.remove_reparse_point(root, info.is_dir)
        return
    if not info.is_dir:
        root.unlink()
        return
    for entry in list(root.iterdir()):
        e_info = ops.get_path_info(entry)
        if not e_info.exists:
            continue
        if e_info.is_reparse_point:
            ops.remove_reparse_point(entry, e_info.is_dir)
        elif e_info.is_dir:
            _safe_remove_tree(entry, ops)
        else:
            entry.unlink()
    root.rmdir()


def _write_new_file(path: Path, data: bytes, base: Path, ops: ProbeOps) -> None:
    if not _is_strict_descendant(path, base):
        raise ProbeFatalError("destination escapes sandbox")
    path.parent.mkdir(parents=True, exist_ok=True)
    _guard_existing_path(path.parent, True, "sandbox destination parent", ops)
    with path.open("xb") as handle:
        handle.write(data)


def _sanitize_text(text: str, redact_paths: Sequence[Path]) -> str:
    cleaned = text.strip()
    for p in redact_paths:
        s = str(p)
        for variant in (s, s.replace("\\", "/"), s.replace("/", "\\")):
            if variant:
                cleaned = cleaned.replace(variant, "<redacted-path>")
    return cleaned


def _parse_row0(table_bytes: bytes) -> dict[str, str]:
    try:
        rows = list(csv.DictReader(io.StringIO(table_bytes.decode("utf-8")), delimiter="\t"))
    except (UnicodeDecodeError, csv.Error) as exc:
        raise ProbeFatalError("invalid generated.tsv encoding or format") from exc
    if len(rows) != 42:
        raise ProbeFatalError("unexpected row count in generated.tsv")
    row0 = rows[0]
    if (
        row0.get("project") != ROW0_PROJECT
        or row0.get("document") != ROW0_DOCUMENT
        or row0.get("path") != ROW0_REL_PATH
    ):
        raise ProbeFatalError("unexpected row0 anchor in generated.tsv")
    return row0


def _governance_boundary() -> dict[str, object]:
    return {
        "current_own_code_license": "MPL-2.0 (no Exhibit B; effective from PR #110)",
        "historical_releases_license": "AGPL-3.0-only (non-retroactive)",
        "third_party_and_proprietary_policy": "retain_all_with_maintainer_declaration_confirmation",
        "release_authorized": False,
        "legacy_seven_closed": "0/7",
        "note": (
            "Technical symlink rejection evidence for 2F-APP-45 S04 only; "
            "does not alter third-party/proprietary terms, close legacy seven items, or authorize release."
        ),
    }


def run_probe(
    *,
    leaf_raw: str,
    check_script_raw: str,
    expected_check_sha256: str,
    table_raw: str,
    expected_table_sha256: str,
    out_raw: str | None = None,
    row0_file_raw: str | None = None,
    ops: ProbeOps | None = None,
) -> tuple[int, dict[str, object]]:
    """Execute the 7-step deterministic S04 symlink probe state machine."""
    active_ops = ops or default_ops()

    # Step 1: Physical path & root-boundary preflight.
    exp_check = _normalize_sha256(expected_check_sha256, "check_script")
    exp_table = _normalize_sha256(expected_table_sha256, "table")

    leaf = _validate_and_absolutize(leaf_raw, "leaf")
    check_script = _validate_and_absolutize(check_script_raw, "check_script")
    table_path = _validate_and_absolutize(table_raw, "table")
    row0_file = _validate_and_absolutize(row0_file_raw, "row0_file") if row0_file_raw else None
    out_path = _validate_and_absolutize(out_raw, "out") if out_raw else None

    if leaf == leaf.parent:
        raise ProbeFatalError("filesystem root rejected as leaf")

    _guard_existing_path(check_script, False, "check_script", active_ops)
    _guard_existing_path(table_path, False, "table", active_ops)
    if row0_file is not None:
        _guard_existing_path(row0_file, False, "row0_file", active_ops)

    input_dirs = [check_script.parent, table_path.parent]
    if row0_file is not None:
        input_dirs.append(row0_file.parent)

    for input_dir in input_dirs:
        if _paths_overlap(leaf, input_dir):
            raise ProbeFatalError("leaf overlaps sealed input directory")

    _guard_existing_ancestors(leaf, "leaf", active_ops)
    leaf_info = active_ops.get_path_info(leaf)
    if leaf_info.exists:
        if leaf_info.is_reparse_point:
            raise ProbeFatalError("reparse point rejected at leaf")
        if not leaf_info.is_dir:
            raise ProbeFatalError("leaf exists as non-directory")
        if any(leaf.iterdir()):
            raise ProbeFatalError("leaf directory must be empty")

    if out_path is not None:
        if _paths_overlap(leaf, out_path):
            raise ProbeFatalError("out path overlaps leaf directory")
        for input_dir in input_dirs:
            if _paths_overlap(input_dir, out_path):
                raise ProbeFatalError("out path overlaps sealed input directory")
        _guard_existing_ancestors(out_path, "out", active_ops)
        out_info = active_ops.get_path_info(out_path)
        if out_info.exists:
            if out_info.is_reparse_point or out_info.is_dir:
                raise ProbeFatalError("unsafe existing out path")

    # Step 2: Seal input digest locking (strictly read-only).
    check_bytes = check_script.read_bytes()
    table_bytes = table_path.read_bytes()
    pre_check_sha = _sha256_bytes(check_bytes)
    pre_table_sha = _sha256_bytes(table_bytes)

    if pre_check_sha != exp_check:
        raise ProbeFatalError("check_script sha256 mismatch")
    if pre_table_sha != exp_table:
        raise ProbeFatalError("table sha256 mismatch")

    row0 = _parse_row0(table_bytes)
    mode = "mode-b" if row0_file is not None else "mode-a"
    row0_bytes: bytes | None = None
    pre_row0_sha: str | None = None
    exp_row0_sha: str | None = None
    if row0_file is not None:
        row0_bytes = row0_file.read_bytes()
        pre_row0_sha = _sha256_bytes(row0_bytes)
        exp_row0_sha = row0["sha256"].upper()
        if len(row0_bytes) != int(row0["bytes"]) or pre_row0_sha != exp_row0_sha:
            raise ProbeFatalError("row0_file digest or byte length mismatch")

    created_leaf = not leaf_info.exists
    probe_dir = leaf / "_probe"
    run_dir = leaf / "run"

    permission_probe = "not_run"
    probe_detail: dict[str, object] = {
        "winerror": None,
        "reparse_point_verified": False,
        "is_directory": False,
    }
    cases: list[dict[str, object]] = []
    status = "failed"
    exit_code = EXIT_FAILED
    redact_list = [leaf, check_script.parent, table_path.parent, Path.cwd()]
    if row0_file is not None:
        redact_list.append(row0_file.parent)

    try:
        if created_leaf:
            leaf.mkdir(parents=True, exist_ok=False)
            _guard_existing_path(leaf, True, "leaf", active_ops)

        # Step 3: No-modification permission probe inside isolated _probe leaf.
        probe_dir.mkdir(exist_ok=False)
        probe_target = probe_dir / "target.txt"
        _write_new_file(probe_target, b"s04-symlink-permission-probe\n", leaf, active_ops)
        probe_link = probe_dir / "probe-link.txt"

        try:
            active_ops.create_symlink(probe_link, probe_target, False)
        except OSError as exc:
            winerr = getattr(exc, "winerror", None)
            probe_detail["winerror"] = winerr
            if winerr == WINERROR_PRIVILEGE_NOT_HELD:
                permission_probe = "winerror_1314"
                status = "blocked_1314"
                exit_code = EXIT_BLOCKED_1314
            else:
                permission_probe = "os_error"
                probe_detail["errno"] = exc.errno
                status = "failed"
                exit_code = EXIT_FAILED
        else:
            p_info = active_ops.get_path_info(probe_link)
            probe_detail["reparse_point_verified"] = bool(p_info.exists and p_info.is_reparse_point)
            probe_detail["is_directory"] = bool(p_info.is_dir)
            if not (p_info.exists and p_info.is_reparse_point and not p_info.is_dir):
                permission_probe = "symlink_attribute_not_verified"
                status = "failed"
                exit_code = EXIT_FAILED
            else:
                permission_probe = "file_symlink_supported"
                _safe_remove_tree(probe_dir, active_ops)

                # Step 4: Stage relocated read-only copies inside leaf/run.
                run_dir.mkdir(exist_ok=False)
                relocated_check = run_dir / "check.py"
                relocated_table = run_dir / "generated.tsv"
                link_target = run_dir / "link-target.txt"

                _write_new_file(relocated_check, check_bytes, leaf, active_ops)
                _write_new_file(relocated_table, table_bytes, leaf, active_ops)
                target_payload = (
                    row0_bytes
                    if row0_bytes is not None
                    else b"// 2F-APP-45 S04 Mode A synthetic symlink target\n"
                )
                _write_new_file(link_target, target_payload, leaf, active_ops)

                # Step 5: Construct and execute C1-C4 NTFS symlink traps.
                def _run_trap(
                    *,
                    case_id: str,
                    kind: str,
                    symlink_path: Path,
                    target_path: Path,
                    target_is_dir: bool,
                    case_root: Path,
                    case_table: Path,
                    expected_stderr: str,
                ) -> dict[str, object]:
                    active_ops.create_symlink(symlink_path, target_path, target_is_dir)
                    s_info = active_ops.get_path_info(symlink_path)
                    reparse_ok = bool(
                        s_info.exists and s_info.is_reparse_point and s_info.is_dir == target_is_dir
                    )
                    rc, raw_out, raw_err = active_ops.run_check(
                        relocated_check, case_root, case_table
                    )
                    err_stripped = raw_err.strip()
                    out_stripped = raw_out.strip()
                    passed = (
                        reparse_ok
                        and rc == 1
                        and out_stripped == ""
                        and err_stripped == expected_stderr
                    )
                    return {
                        "id": case_id,
                        "kind": kind,
                        "rel_symlink_path": symlink_path.relative_to(run_dir).as_posix(),
                        "reparse_point_verified": reparse_ok,
                        "expected_rc": 1,
                        "actual_rc": rc,
                        "expected_stdout": "",
                        "actual_stdout": (
                            "" if out_stripped == "" else _sanitize_text(raw_out, redact_list)
                        ),
                        "expected_stderr": expected_stderr,
                        "actual_stderr": (
                            err_stripped
                            if err_stripped == expected_stderr
                            else _sanitize_text(raw_err, redact_list)
                        ),
                        "passed": passed,
                    }

                # C1: Child file symlink at rows[0] leaf path.
                c1_root = run_dir / "c1-child-file"
                c1_link = c1_root / ROW0_REL_PATH
                c1_link.parent.mkdir(parents=True, exist_ok=False)
                _guard_existing_path(c1_link.parent, True, "c1 parent", active_ops)
                cases.append(
                    _run_trap(
                        case_id="C1-child-file-symlink",
                        kind="file_symlink",
                        symlink_path=c1_link,
                        target_path=link_target,
                        target_is_dir=False,
                        case_root=c1_root,
                        case_table=relocated_table,
                        expected_stderr=f"redirected {ROW0_LABEL}",
                    )
                )

                # C2: Manifest file symlink passed as generated.tsv.
                c2_root = run_dir / "c2-root"
                c2_root.mkdir(exist_ok=False)
                c2_link = run_dir / "c2-manifest-link.tsv"
                cases.append(
                    _run_trap(
                        case_id="C2-manifest-file-symlink",
                        kind="file_symlink",
                        symlink_path=c2_link,
                        target_path=relocated_table,
                        target_is_dir=False,
                        case_root=c2_root,
                        case_table=c2_link,
                        expected_stderr="redirected table",
                    )
                )

                # C3: Root directory symlink passed as BUILD_ROOT.
                c3_real_root = run_dir / "c3-real-root"
                c3_real_root.mkdir(exist_ok=False)
                c3_link = run_dir / "c3-root-symlink"
                cases.append(
                    _run_trap(
                        case_id="C3-root-dir-symlink",
                        kind="dir_symlink",
                        symlink_path=c3_link,
                        target_path=c3_real_root,
                        target_is_dir=True,
                        case_root=c3_link,
                        case_table=relocated_table,
                        expected_stderr="redirected root",
                    )
                )

                # C4: Ancestor directory symlink inside BUILD_ROOT (obj/Yukiori.Animation).
                c4_real_target = run_dir / "c4-real-target"
                c4_real_file = (
                    c4_real_target
                    / "Release"
                    / "net10.0"
                    / "Yukiori.Animation.GlobalUsings.g.cs"
                )
                _write_new_file(c4_real_file, target_payload, leaf, active_ops)
                c4_root = run_dir / "c4-ancestor-root"
                (c4_root / "obj").mkdir(parents=True, exist_ok=False)
                c4_link = c4_root / "obj" / ROW0_PROJECT
                cases.append(
                    _run_trap(
                        case_id="C4-ancestor-dir-symlink",
                        kind="dir_symlink",
                        symlink_path=c4_link,
                        target_path=c4_real_target,
                        target_is_dir=True,
                        case_root=c4_root,
                        case_table=relocated_table,
                        expected_stderr=f"redirected {ROW0_LABEL}",
                    )
                )

                all_passed = len(cases) == 4 and all(bool(c["passed"]) for c in cases)
                status = "passed" if all_passed else "failed"
                exit_code = EXIT_OK if all_passed else EXIT_FAILED
    finally:
        # Step 7 (cleanup): Always remove sandbox artifacts without following reparse points.
        _safe_remove_tree(probe_dir, active_ops)
        _safe_remove_tree(run_dir, active_ops)
        if created_leaf and active_ops.get_path_info(leaf).exists:
            try:
                if not any(leaf.iterdir()):
                    leaf.rmdir()
            except OSError:
                pass

    # Step 6: Post-run input preservation re-hash (100% unchanged verification).
    _guard_existing_path(check_script, False, "check_script (post)", active_ops)
    _guard_existing_path(table_path, False, "table (post)", active_ops)
    post_check_sha = _sha256_bytes(check_script.read_bytes())
    post_table_sha = _sha256_bytes(table_path.read_bytes())
    check_unchanged = post_check_sha == pre_check_sha == exp_check
    table_unchanged = post_table_sha == pre_table_sha == exp_table

    inputs_report: dict[str, object] = {
        "check_script": {
            "logical_name": "check.py",
            "expected_sha256": exp_check,
            "pre_sha256": pre_check_sha,
            "post_sha256": post_check_sha,
            "bytes": len(check_bytes),
            "unchanged": check_unchanged,
        },
        "table": {
            "logical_name": "generated.tsv",
            "expected_sha256": exp_table,
            "pre_sha256": pre_table_sha,
            "post_sha256": post_table_sha,
            "bytes": len(table_bytes),
            "unchanged": table_unchanged,
        },
    }

    preserved = check_unchanged and table_unchanged
    if row0_file is not None and row0_bytes is not None:
        _guard_existing_path(row0_file, False, "row0_file (post)", active_ops)
        post_row0_sha = _sha256_bytes(row0_file.read_bytes())
        row0_unchanged = post_row0_sha == pre_row0_sha == exp_row0_sha
        inputs_report["row0_file"] = {
            "logical_name": "Yukiori.Animation.GlobalUsings.g.cs",
            "expected_sha256": exp_row0_sha,
            "pre_sha256": pre_row0_sha,
            "post_sha256": post_row0_sha,
            "bytes": len(row0_bytes),
            "unchanged": row0_unchanged,
        }
        preserved = preserved and row0_unchanged

    input_preservation = "verified" if preserved else "tampered"
    if not preserved:
        status = "failed"
        exit_code = EXIT_FAILED

    passed_count = sum(1 for c in cases if c["passed"])
    report: dict[str, object] = {
        "schema_version": 1,
        "probe_id": "2F-APP-45-S04",
        "mode": mode,
        "status": status,
        "exit_code": exit_code,
        "permission_probe": permission_probe,
        "permission_probe_detail": probe_detail,
        "environment": {
            "os_name": os.name,
            "platform": platform.system(),
            "python_version": platform.python_version(),
            "timestamp_utc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        },
        "inputs": inputs_report,
        "input_preservation": input_preservation,
        "cases": cases,
        "summary": {
            "total_cases": len(cases),
            "passed_cases": passed_count,
            "failed_cases": len(cases) - passed_count,
        },
        "governance_boundary": _governance_boundary(),
    }

    if out_path is not None:
        out_path.parent.mkdir(parents=True, exist_ok=True)
        _guard_existing_path(out_path.parent, True, "out parent", active_ops)
        final_out_info = active_ops.get_path_info(out_path)
        if final_out_info.exists and (final_out_info.is_reparse_point or final_out_info.is_dir):
            raise ProbeFatalError("unsafe existing out path")
        serialized = json.dumps(report, indent=2, ensure_ascii=False) + "\n"
        with out_path.open("w", encoding="utf-8", newline="\n") as handle:
            handle.write(serialized)

    return exit_code, report


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="2F-APP-45 S04 read-only NTFS symlink rejection probe (Mode A / optional Mode B)."
    )
    parser.add_argument(
        "--leaf",
        required=True,
        help="Path to an isolated non-existent or empty leaf directory for the sandbox trial.",
    )
    parser.add_argument(
        "--check-script",
        required=True,
        help="Read-only path to sealed check.py.",
    )
    parser.add_argument(
        "--expected-check-sha256",
        default=DEFAULT_CHECK_SHA256,
        help="Expected 64-hex SHA-256 of check.py.",
    )
    parser.add_argument(
        "--table",
        required=True,
        help="Read-only path to sealed generated.tsv.",
    )
    parser.add_argument(
        "--expected-table-sha256",
        default=DEFAULT_TABLE_SHA256,
        help="Expected 64-hex SHA-256 of generated.tsv.",
    )
    parser.add_argument(
        "--row0-file",
        default=None,
        help="Optional Mode B read-only path to sealed Yukiori.Animation.GlobalUsings.g.cs.",
    )
    parser.add_argument(
        "--out",
        default=None,
        help="Optional output path for sanitized JSON report (must be outside leaf and input dirs).",
    )
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)
    try:
        rc, report = run_probe(
            leaf_raw=args.leaf,
            check_script_raw=args.check_script,
            expected_check_sha256=args.expected_check_sha256,
            table_raw=args.table,
            expected_table_sha256=args.expected_table_sha256,
            out_raw=args.out,
            row0_file_raw=args.row0_file,
        )
    except ProbeFatalError as exc:
        print(f"status=fatal reason={exc}", file=sys.stderr)
        return EXIT_FATAL

    summary = report["summary"]
    assert isinstance(summary, dict)
    print(
        f"status={report['status']} "
        f"mode={report['mode']} "
        f"permission_probe={report['permission_probe']} "
        f"passed={summary['passed_cases']}/{summary['total_cases']} "
        f"input_preservation={report['input_preservation']} "
        f"rc={rc}"
    )
    return rc


if __name__ == "__main__":
    sys.exit(main())
