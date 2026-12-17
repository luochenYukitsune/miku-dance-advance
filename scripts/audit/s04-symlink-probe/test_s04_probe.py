# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.
"""Self-contained verification suite for s04_symlink_probe.py (2F-APP-45 S04 Mode A).

Verifies:
1. Real local invocation against sealed check.py & generated.tsv cleanly returns either
   status=blocked_1314 (rc=3, unprivileged Windows) or status=passed (rc=0, privileged
   Windows runner with 4/4 C1-C4 rejections) without elevating privileges or mutating inputs.
2. Simulated privileged-environment stubs driving the REAL relocated check.py confirm
   C1-C4 NTFS symlink traps are all rejected with exact stderr and 100% SHA-256 preservation.
3. Tampering interception (pre-run & post-run), wrong-root / reparse-point interception,
   and post-PR-#110 governance boundary metadata invariants.
"""

from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
import uuid

THIS_DIR = Path(__file__).resolve().parent
if str(THIS_DIR) not in sys.path:
    sys.path.insert(0, str(THIS_DIR))

import s04_symlink_probe as probe  # noqa: E402

REPO_ROOT = THIS_DIR.parents[2]
SEALED_DIR = THIS_DIR
SEALED_CHECK = SEALED_DIR / "check.py"
SEALED_TABLE = SEALED_DIR / "generated.tsv"
PROBE_SCRIPT = THIS_DIR / "s04_symlink_probe.py"
EXPECTED_GOVERNANCE_BOUNDARY = {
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


def _sha256_file(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def _norm_key(path: Path) -> str:
    raw = os.path.abspath(str(path))
    return raw.casefold() if os.name == "nt" else raw


def _assert_no_privacy_leak(test_case: unittest.TestCase, text: str) -> None:
    test_case.assertIsNone(re.search(r"(?<![A-Za-z0-9_])[A-Za-z]:[/\\]", text), "drive path leaked")
    test_case.assertIsNone(re.search(r"(?i)(?:^|[^A-Za-z])Users[/\\]", text), "home dir path leaked")
    for env_key in ("USERNAME", "USERDOMAIN", "COMPUTERNAME"):
        val = os.environ.get(env_key, "")
        if len(val) >= 3:
            test_case.assertNotIn(val.lower(), text.lower(), f"{env_key} leaked")


def _assert_governance_boundary(test_case: unittest.TestCase, report: dict[str, object]) -> None:
    test_case.assertEqual(report.get("governance_boundary"), EXPECTED_GOVERNANCE_BOUNDARY)


class FakeSymlinkOps:
    """In-memory NTFS symlink stub that executes the REAL relocated check.py logic."""

    def __init__(self, *, extra_reparse_paths: set[str] | None = None) -> None:
        self.real = probe.default_ops()
        self.symlinks: dict[str, tuple[Path, bool]] = {}
        self.extra_reparse: set[str] = set(extra_reparse_paths or set())
        self.created_symlinks: list[tuple[Path, Path, bool]] = []

    def get_path_info(self, path: Path) -> probe.PathAttr:
        key = _norm_key(path)
        if key in self.symlinks:
            _, is_dir = self.symlinks[key]
            return probe.PathAttr(exists=True, is_dir=is_dir, is_reparse_point=True)
        if key in self.extra_reparse:
            real_info = self.real.get_path_info(path)
            return probe.PathAttr(
                exists=True,
                is_dir=real_info.is_dir if real_info.exists else True,
                is_reparse_point=True,
            )
        return self.real.get_path_info(path)

    def create_symlink(self, link_path: Path, target_path: Path, target_is_directory: bool) -> None:
        key = _norm_key(link_path)
        if target_is_directory:
            link_path.mkdir(exist_ok=False)
        else:
            with link_path.open("xb") as handle:
                handle.write(b"<simulated-symlink-placeholder>")
        self.symlinks[key] = (target_path, target_is_directory)
        self.created_symlinks.append((link_path, target_path, target_is_directory))

    def remove_reparse_point(self, path: Path, is_dir: bool) -> None:
        key = _norm_key(path)
        self.symlinks.pop(key, None)
        if is_dir:
            if path.exists():
                path.rmdir()
        else:
            if path.exists():
                path.unlink()

    def run_check(self, entry: Path, root: Path, manifest: Path) -> tuple[int, str, str]:
        """Run the actual relocated check.py verify() with GetFileAttributesW stubbed."""
        ns = runpy.run_path(str(entry))
        fn_globals = ns["check_component"].__globals__
        if os.name == "nt":
            real_attrs = fn_globals["attributes"]

            def _patched_attributes(raw_path: str) -> int:
                key = _norm_key(Path(raw_path))
                if key in self.symlinks:
                    _, is_dir = self.symlinks[key]
                    flags = stat.FILE_ATTRIBUTE_REPARSE_POINT
                    if is_dir:
                        flags |= stat.FILE_ATTRIBUTE_DIRECTORY
                    return flags
                return real_attrs(raw_path)

            fn_globals["attributes"] = _patched_attributes
        else:
            real_check_component = fn_globals["check_component"]

            def _patched_check_component(p: Path, directory: bool, label: str) -> None:
                key = _norm_key(p)
                if key in self.symlinks:
                    raise ValueError("redirected " + label)
                real_check_component(p, directory, label)

            fn_globals["check_component"] = _patched_check_component

        try:
            result = ns["verify"](root, manifest)
            return 0, json.dumps(result) + "\n", ""
        except ValueError as exc:
            return 1, "", str(exc) + "\n"
        except OSError:
            return 1, "", "unreadable input\n"

    def to_probe_ops(self) -> probe.ProbeOps:
        return probe.ProbeOps(
            get_path_info=self.get_path_info,
            create_symlink=self.create_symlink,
            run_check=self.run_check,
            remove_reparse_point=self.remove_reparse_point,
        )


class S04SymlinkProbeTests(unittest.TestCase):
    def setUp(self) -> None:
        self.assertTrue(SEALED_CHECK.is_file(), "sealed check.py must exist")
        self.assertTrue(SEALED_TABLE.is_file(), "sealed generated.tsv must exist")
        scratch_base = Path(os.environ.get("RUNNER_TEMP") or tempfile.gettempdir())
        self.case_dir = scratch_base / f"mda-s04-probe-tests-{uuid.uuid4().hex}"
        self.case_dir.mkdir(parents=True, exist_ok=False)

    def tearDown(self) -> None:
        if self.case_dir.exists():
            shutil.rmtree(self.case_dir)

    def _run_cli(self, args: list[str]) -> subprocess.CompletedProcess[str]:
        creationflags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        return subprocess.run(
            [sys.executable, "-I", "-B", "-S", "-X", "utf8", str(PROBE_SCRIPT), *args],
            cwd=str(REPO_ROOT),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            creationflags=creationflags,
        )

    @staticmethod
    def _expected_c1_to_c4_stderr() -> dict[str, str]:
        return {
            "C1-child-file-symlink": f"redirected {probe.ROW0_LABEL}",
            "C2-manifest-file-symlink": "redirected table",
            "C3-root-dir-symlink": "redirected root",
            "C4-ancestor-dir-symlink": f"redirected {probe.ROW0_LABEL}",
        }

    def _assert_passed_cases(self, report: dict[str, object]) -> None:
        self.assertEqual(report["status"], "passed")
        self.assertEqual(report["exit_code"], 0)
        self.assertEqual(report["permission_probe"], "file_symlink_supported")
        self.assertEqual(report["summary"], {"total_cases": 4, "passed_cases": 4, "failed_cases": 0})
        cases = report["cases"]
        assert isinstance(cases, list)
        expected_stderr = self._expected_c1_to_c4_stderr()
        self.assertEqual([c["id"] for c in cases], list(expected_stderr.keys()))
        for case in cases:
            self.assertTrue(case["passed"], case)
            self.assertTrue(case["reparse_point_verified"], case)
            self.assertEqual(case["actual_rc"], 1)
            self.assertEqual(case["actual_stdout"], "")
            self.assertEqual(case["actual_stderr"], expected_stderr[case["id"]])

    @unittest.skipUnless(os.name == "nt", "Windows NTFS symlink probe applies to Windows")
    def test_real_local_probe_returns_blocked_1314_and_preserves_inputs(self) -> None:
        pre_check = _sha256_file(SEALED_CHECK)
        pre_table = _sha256_file(SEALED_TABLE)
        self.assertEqual(pre_check, probe.DEFAULT_CHECK_SHA256)
        self.assertEqual(pre_table, probe.DEFAULT_TABLE_SHA256)

        leaf = self.case_dir / "real-leaf"
        out_json = self.case_dir / "out" / "local-result.json"

        proc = self._run_cli(
            [
                "--leaf",
                str(leaf),
                "--check-script",
                str(SEALED_CHECK),
                "--expected-check-sha256",
                probe.DEFAULT_CHECK_SHA256,
                "--table",
                str(SEALED_TABLE),
                "--expected-table-sha256",
                probe.DEFAULT_TABLE_SHA256,
                "--out",
                str(out_json),
            ]
        )

        self.assertIn(proc.returncode, (probe.EXIT_BLOCKED_1314, probe.EXIT_OK), proc.stdout + proc.stderr)
        self.assertEqual(proc.stderr.strip(), "")
        self.assertFalse(leaf.exists(), "auto-created leaf should be cleanly removed")
        self.assertTrue(out_json.is_file(), "sanitized JSON report must be written")

        raw_report = out_json.read_text(encoding="utf-8")
        _assert_no_privacy_leak(self, raw_report)
        _assert_no_privacy_leak(self, proc.stdout)

        report = json.loads(raw_report)
        self.assertEqual(report["mode"], "mode-a")
        self.assertEqual(report["input_preservation"], "verified")
        self.assertTrue(report["inputs"]["check_script"]["unchanged"])
        self.assertTrue(report["inputs"]["table"]["unchanged"])
        _assert_governance_boundary(self, report)

        if proc.returncode == probe.EXIT_BLOCKED_1314:
            self.assertIn("status=blocked_1314", proc.stdout)
            self.assertEqual(report["status"], "blocked_1314")
            self.assertEqual(report["exit_code"], 3)
            self.assertEqual(report["permission_probe"], "winerror_1314")
            self.assertEqual(report["permission_probe_detail"]["winerror"], 1314)
            self.assertEqual(report["cases"], [])
        else:
            self.assertIn("status=passed", proc.stdout)
            self._assert_passed_cases(report)

        # Sealed originals 100% untouched.
        self.assertEqual(_sha256_file(SEALED_CHECK), probe.DEFAULT_CHECK_SHA256)
        self.assertEqual(_sha256_file(SEALED_TABLE), probe.DEFAULT_TABLE_SHA256)

    @unittest.skipUnless(os.name == "nt", "Windows NTFS symlink probe applies to Windows")
    def test_real_local_probe_accepts_precreated_empty_leaf(self) -> None:
        leaf = self.case_dir / "precreated-empty-leaf"
        leaf.mkdir()
        out_json = self.case_dir / "out-empty.json"

        proc = self._run_cli(
            [
                "--leaf",
                str(leaf),
                "--check-script",
                str(SEALED_CHECK),
                "--table",
                str(SEALED_TABLE),
                "--out",
                str(out_json),
            ]
        )

        self.assertIn(proc.returncode, (probe.EXIT_BLOCKED_1314, probe.EXIT_OK), proc.stdout + proc.stderr)
        expected_status = "status=blocked_1314" if proc.returncode == probe.EXIT_BLOCKED_1314 else "status=passed"
        self.assertIn(expected_status, proc.stdout)
        self.assertTrue(leaf.is_dir())
        self.assertEqual(list(leaf.iterdir()), [], "precreated leaf must remain empty after cleanup")
        report = json.loads(out_json.read_text(encoding="utf-8"))
        self.assertEqual(report["input_preservation"], "verified")
        _assert_governance_boundary(self, report)
        self.assertEqual(_sha256_file(SEALED_CHECK), probe.DEFAULT_CHECK_SHA256)
        self.assertEqual(_sha256_file(SEALED_TABLE), probe.DEFAULT_TABLE_SHA256)

    def test_simulated_privileged_c1_to_c4_rejected_by_real_check_py(self) -> None:
        fake = FakeSymlinkOps()
        leaf = self.case_dir / "sim-leaf"
        out_json = self.case_dir / "sim-out" / "s04-sim-result.json"

        rc, report = probe.run_probe(
            leaf_raw=str(leaf),
            check_script_raw=str(SEALED_CHECK),
            expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
            table_raw=str(SEALED_TABLE),
            expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
            out_raw=str(out_json),
            ops=fake.to_probe_ops(),
        )

        self.assertEqual(rc, probe.EXIT_OK)
        self.assertEqual(report["status"], "passed")
        self.assertEqual(report["mode"], "mode-a")
        self.assertEqual(report["permission_probe"], "file_symlink_supported")
        self.assertTrue(report["permission_probe_detail"]["reparse_point_verified"])
        self.assertFalse(report["permission_probe_detail"]["is_directory"])
        self.assertEqual(report["input_preservation"], "verified")
        self.assertEqual(report["summary"], {"total_cases": 4, "passed_cases": 4, "failed_cases": 0})
        self.assertFalse(leaf.exists(), "auto-created leaf must be cleaned up")

        cases = report["cases"]
        assert isinstance(cases, list)
        self.assertEqual(
            [c["id"] for c in cases],
            [
                "C1-child-file-symlink",
                "C2-manifest-file-symlink",
                "C3-root-dir-symlink",
                "C4-ancestor-dir-symlink",
            ],
        )
        expected_stderr = {
            "C1-child-file-symlink": f"redirected {probe.ROW0_LABEL}",
            "C2-manifest-file-symlink": "redirected table",
            "C3-root-dir-symlink": "redirected root",
            "C4-ancestor-dir-symlink": f"redirected {probe.ROW0_LABEL}",
        }
        for case in cases:
            self.assertTrue(case["passed"], case)
            self.assertTrue(case["reparse_point_verified"], case)
            self.assertEqual(case["actual_rc"], 1)
            self.assertEqual(case["actual_stdout"], "")
            self.assertEqual(case["actual_stderr"], expected_stderr[case["id"]])

        raw_report = out_json.read_text(encoding="utf-8")
        _assert_no_privacy_leak(self, raw_report)
        _assert_governance_boundary(self, report)
        self.assertEqual(_sha256_file(SEALED_CHECK), probe.DEFAULT_CHECK_SHA256)
        self.assertEqual(_sha256_file(SEALED_TABLE), probe.DEFAULT_TABLE_SHA256)

    def test_simulated_unrejected_trap_causes_rc1_failure(self) -> None:
        fake = FakeSymlinkOps()
        real_run_check = fake.run_check
        call_count = 0

        def _broken_first_case(entry: Path, root: Path, manifest: Path) -> tuple[int, str, str]:
            nonlocal call_count
            call_count += 1
            if call_count == 1:
                return 1, "", "missing Yukiori.Animation#15 wrong-reason\n"
            return real_run_check(entry, root, manifest)

        ops = probe.ProbeOps(
            get_path_info=fake.get_path_info,
            create_symlink=fake.create_symlink,
            run_check=_broken_first_case,
            remove_reparse_point=fake.remove_reparse_point,
        )

        rc, report = probe.run_probe(
            leaf_raw=str(self.case_dir / "fail-leaf"),
            check_script_raw=str(SEALED_CHECK),
            expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
            table_raw=str(SEALED_TABLE),
            expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
            ops=ops,
        )

        self.assertEqual(rc, probe.EXIT_FAILED)
        self.assertEqual(report["status"], "failed")
        self.assertEqual(report["summary"], {"total_cases": 4, "passed_cases": 3, "failed_cases": 1})
        self.assertFalse(report["cases"][0]["passed"])

    def test_tampered_check_script_rejected_rc2(self) -> None:
        disposable = self.case_dir / "tampered-inputs"
        disposable.mkdir()
        bad_check = disposable / "check.py"
        bad_check.write_bytes(SEALED_CHECK.read_bytes() + b"\n")
        good_table = disposable / "generated.tsv"
        good_table.write_bytes(SEALED_TABLE.read_bytes())
        out_json = self.case_dir / "should-not-exist.json"

        proc = self._run_cli(
            [
                "--leaf",
                str(self.case_dir / "leaf"),
                "--check-script",
                str(bad_check),
                "--table",
                str(good_table),
                "--out",
                str(out_json),
            ]
        )

        self.assertEqual(proc.returncode, probe.EXIT_FATAL)
        self.assertIn("status=fatal", proc.stderr)
        self.assertIn("check_script sha256 mismatch", proc.stderr)
        self.assertFalse(out_json.exists())

    def test_tampered_table_rejected_rc2(self) -> None:
        disposable = self.case_dir / "tampered-table"
        disposable.mkdir()
        good_check = disposable / "check.py"
        good_check.write_bytes(SEALED_CHECK.read_bytes())
        bad_table = disposable / "generated.tsv"
        raw = bytearray(SEALED_TABLE.read_bytes())
        raw[-1] = ord(" ")
        bad_table.write_bytes(bytes(raw))
        out_json = self.case_dir / "should-not-exist.json"

        proc = self._run_cli(
            [
                "--leaf",
                str(self.case_dir / "leaf"),
                "--check-script",
                str(good_check),
                "--table",
                str(bad_table),
                "--out",
                str(out_json),
            ]
        )

        self.assertEqual(proc.returncode, probe.EXIT_FATAL)
        self.assertIn("table sha256 mismatch", proc.stderr)
        self.assertFalse(out_json.exists())

    def test_bad_expected_sha256_and_bad_row0_rejected_rc2(self) -> None:
        out_json = self.case_dir / "bad-sha.json"
        proc = self._run_cli(
            [
                "--leaf",
                str(self.case_dir / "leaf"),
                "--check-script",
                str(SEALED_CHECK),
                "--expected-check-sha256",
                "not-a-sha256",
                "--table",
                str(SEALED_TABLE),
                "--out",
                str(out_json),
            ]
        )
        self.assertEqual(proc.returncode, probe.EXIT_FATAL)
        self.assertFalse(out_json.exists())

        row0_dir = self.case_dir / "row0-in"
        row0_dir.mkdir()
        bad_row0 = row0_dir / "bad-row0.cs"
        bad_row0.write_bytes(b"not-the-real-row0-content")
        with self.assertRaisesRegex(probe.ProbeFatalError, "row0_file"):
            probe.run_probe(
                leaf_raw=str(self.case_dir / "leaf-row0"),
                check_script_raw=str(SEALED_CHECK),
                expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
                table_raw=str(SEALED_TABLE),
                expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
                row0_file_raw=str(bad_row0),
            )

    def test_post_run_input_tampering_detected_rc1(self) -> None:
        disposable = self.case_dir / "mutable-inputs"
        disposable.mkdir()
        copy_check = disposable / "check.py"
        copy_table = disposable / "generated.tsv"
        copy_check.write_bytes(SEALED_CHECK.read_bytes())
        copy_table.write_bytes(SEALED_TABLE.read_bytes())

        fake = FakeSymlinkOps()
        real_run_check = fake.run_check
        mutated = False

        def _mutating_run_check(entry: Path, root: Path, manifest: Path) -> tuple[int, str, str]:
            nonlocal mutated
            res = real_run_check(entry, root, manifest)
            if not mutated:
                mutated = True
                copy_table.write_bytes(copy_table.read_bytes() + b"!")
            return res

        ops = probe.ProbeOps(
            get_path_info=fake.get_path_info,
            create_symlink=fake.create_symlink,
            run_check=_mutating_run_check,
            remove_reparse_point=fake.remove_reparse_point,
        )

        rc, report = probe.run_probe(
            leaf_raw=str(self.case_dir / "post-tamper-leaf"),
            check_script_raw=str(copy_check),
            expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
            table_raw=str(copy_table),
            expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
            ops=ops,
        )

        self.assertEqual(rc, probe.EXIT_FAILED)
        self.assertEqual(report["status"], "failed")
        self.assertEqual(report["input_preservation"], "tampered")
        self.assertFalse(report["inputs"]["table"]["unchanged"])
        self.assertTrue(report["inputs"]["check_script"]["unchanged"])

    def test_wrong_root_leaf_overlaps_input_dir_rejected_rc2(self) -> None:
        disposable = self.case_dir / "in-root"
        disposable.mkdir()
        copy_check = disposable / "check.py"
        copy_table = disposable / "generated.tsv"
        copy_check.write_bytes(SEALED_CHECK.read_bytes())
        copy_table.write_bytes(SEALED_TABLE.read_bytes())

        for bad_leaf in (disposable, disposable / "nested-leaf", self.case_dir):
            out_json = self.case_dir / "overlap-out.json"
            with self.assertRaisesRegex(probe.ProbeFatalError, "leaf overlaps"):
                probe.run_probe(
                    leaf_raw=str(bad_leaf),
                    check_script_raw=str(copy_check),
                    expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
                    table_raw=str(copy_table),
                    expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
                    out_raw=str(out_json),
                )
            self.assertFalse(out_json.exists())

    def test_wrong_root_nonempty_leaf_and_traversal_rejected_rc2(self) -> None:
        nonempty = self.case_dir / "nonempty-leaf"
        nonempty.mkdir()
        (nonempty / "stray.txt").write_text("occupied", encoding="utf-8")

        with self.assertRaisesRegex(probe.ProbeFatalError, "must be empty"):
            probe.run_probe(
                leaf_raw=str(nonempty),
                check_script_raw=str(SEALED_CHECK),
                expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
                table_raw=str(SEALED_TABLE),
                expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
            )

        traversal = str(self.case_dir / "sub" / ".." / "escape-leaf")
        proc = self._run_cli(
            [
                "--leaf",
                traversal,
                "--check-script",
                str(SEALED_CHECK),
                "--table",
                str(SEALED_TABLE),
            ]
        )
        self.assertEqual(proc.returncode, probe.EXIT_FATAL)
        self.assertIn("lexical parent traversal", proc.stderr)

    def test_wrong_root_out_inside_leaf_or_input_rejected_rc2(self) -> None:
        leaf = self.case_dir / "good-leaf"
        with self.assertRaisesRegex(probe.ProbeFatalError, "out path overlaps leaf"):
            probe.run_probe(
                leaf_raw=str(leaf),
                check_script_raw=str(SEALED_CHECK),
                expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
                table_raw=str(SEALED_TABLE),
                expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
                out_raw=str(leaf / "inside.json"),
            )

        with self.assertRaisesRegex(probe.ProbeFatalError, "out path overlaps sealed input"):
            probe.run_probe(
                leaf_raw=str(leaf),
                check_script_raw=str(SEALED_CHECK),
                expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
                table_raw=str(SEALED_TABLE),
                expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
                out_raw=str(SEALED_DIR / "forbidden.json"),
            )

    def test_reparse_point_in_input_or_leaf_ancestor_rejected_rc2(self) -> None:
        ancestor = self.case_dir / "ancestor-dir"
        ancestor.mkdir()
        fake_leaf_ancestor = FakeSymlinkOps(extra_reparse_paths={_norm_key(ancestor)})
        with self.assertRaisesRegex(probe.ProbeFatalError, "reparse point rejected in ancestor of leaf"):
            probe.run_probe(
                leaf_raw=str(ancestor / "child-leaf"),
                check_script_raw=str(SEALED_CHECK),
                expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
                table_raw=str(SEALED_TABLE),
                expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
                ops=fake_leaf_ancestor.to_probe_ops(),
            )

        fake_check_link = FakeSymlinkOps(extra_reparse_paths={_norm_key(SEALED_CHECK)})
        with self.assertRaisesRegex(probe.ProbeFatalError, "reparse point rejected at check_script"):
            probe.run_probe(
                leaf_raw=str(self.case_dir / "clean-leaf"),
                check_script_raw=str(SEALED_CHECK),
                expected_check_sha256=probe.DEFAULT_CHECK_SHA256,
                table_raw=str(SEALED_TABLE),
                expected_table_sha256=probe.DEFAULT_TABLE_SHA256,
                ops=fake_check_link.to_probe_ops(),
            )


if __name__ == "__main__":
    unittest.main(verbosity=2)
