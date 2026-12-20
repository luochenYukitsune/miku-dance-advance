# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

from __future__ import annotations

from decimal import Decimal
import json
from pathlib import Path
import sys
import unittest

_SDK_ROOT = Path(__file__).resolve().parents[2]
if str(_SDK_ROOT) not in sys.path:
    sys.path.insert(0, str(_SDK_ROOT))

from yukiori_commands.canonical_json import (
    DEFAULT_MAX_DEPTH,
    canonicalize_and_hash,
    canonicalize_value,
    compute_command_request_hash,
)
from yukiori_commands.errors import (
    CanonicalJsonError,
    ERROR_DUPLICATE_JSON_KEY,
    ERROR_INVALID_PAYLOAD,
    ERROR_PAYLOAD_DEPTH_LIMIT_EXCEEDED,
    ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
)


VECTORS_PATH = Path(__file__).resolve().parent / "vectors" / "canonical_json_vectors.json"


class CanonicalJsonVectorTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls) -> None:
        cls.vectors = json.loads(VECTORS_PATH.read_text(encoding="utf-8"))

    def test_shared_canonical_vectors(self) -> None:
        self.assertTrue(self.vectors["canonicalVectors"])
        for entry in self.vectors["canonicalVectors"]:
            with self.subTest(vector=entry["name"]):
                digest = canonicalize_and_hash(entry["inputJson"])
                self.assertEqual(entry["expectedCanonicalJson"], digest.canonical_json)
                self.assertEqual(entry["expectedSha256Hex"], digest.sha256_hex)
                # Canonical output must be strictly idempotent.
                re_digest = canonicalize_and_hash(digest.canonical_json)
                self.assertEqual(digest, re_digest)

    def test_shared_request_hash_vectors(self) -> None:
        self.assertTrue(self.vectors["requestHashVectors"])
        for entry in self.vectors["requestHashVectors"]:
            with self.subTest(vector=entry["name"]):
                actual = compute_command_request_hash(
                    entry["protocolVersion"],
                    entry["commandName"],
                    entry["documentId"],
                    entry["expectedRevision"],
                    entry["payloadJson"],
                )
                self.assertEqual(entry["expectedRequestHash"], actual)

    def test_shared_invalid_vectors(self) -> None:
        self.assertTrue(self.vectors["invalidVectors"])
        for entry in self.vectors["invalidVectors"]:
            with self.subTest(vector=entry["name"]):
                with self.assertRaises(CanonicalJsonError) as ctx:
                    canonicalize_and_hash(entry["inputJson"])
                self.assertEqual(entry["expectedErrorCode"], ctx.exception.code)

    def test_depth_limit_exact_boundary(self) -> None:
        at_limit = ("[" * DEFAULT_MAX_DEPTH) + ("]" * DEFAULT_MAX_DEPTH)
        digest = canonicalize_and_hash(at_limit)
        self.assertEqual(at_limit, digest.canonical_json)

        over_limit = ("[" * (DEFAULT_MAX_DEPTH + 1)) + ("]" * (DEFAULT_MAX_DEPTH + 1))
        with self.assertRaises(CanonicalJsonError) as ctx:
            canonicalize_and_hash(over_limit)
        self.assertEqual(ERROR_PAYLOAD_DEPTH_LIMIT_EXCEEDED, ctx.exception.code)

    def test_size_limit_enforcement(self) -> None:
        small_limit = 64
        ok_payload = '{"a":"' + ("x" * 20) + '"}'
        self.assertEqual(ok_payload, canonicalize_and_hash(ok_payload, max_payload_bytes=small_limit).canonical_json)

        too_big = '{"a":"' + ("x" * 100) + '"}'
        with self.assertRaises(CanonicalJsonError) as ctx:
            canonicalize_and_hash(too_big, max_payload_bytes=small_limit)
        self.assertEqual(ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED, ctx.exception.code)

    def test_raw_unpaired_surrogate_and_invalid_utf8_rejected(self) -> None:
        with self.assertRaises(CanonicalJsonError) as ctx_surrogate:
            canonicalize_and_hash('{"s":"\ud800"}')
        self.assertEqual(ERROR_INVALID_PAYLOAD, ctx_surrogate.exception.code)

        with self.assertRaises(CanonicalJsonError) as ctx_utf8:
            canonicalize_and_hash(b'{"a":"\xff\xfe"}')
        self.assertEqual(ERROR_INVALID_PAYLOAD, ctx_utf8.exception.code)

    def test_canonicalize_in_memory_decimal_without_float_loss(self) -> None:
        value = {
            "\ue000": Decimal("-0.000"),
            "\U0001f600": Decimal("1.2500E+23"),
            "exact": Decimal("123456789012345678901234567890.000100"),
        }
        digest = canonicalize_value(value)
        self.assertEqual(
            '{"exact":1.234567890123456789012345678900001e29,"\U0001f600":1.25e23,"\ue000":0}',
            digest.canonical_json,
        )

    def test_canonicalize_value_rejects_non_finite_numbers(self) -> None:
        for bad in (float("nan"), float("inf"), float("-inf"), Decimal("NaN"), Decimal("Infinity")):
            with self.assertRaises(CanonicalJsonError) as ctx:
                canonicalize_value({"v": bad})
            self.assertEqual(ERROR_INVALID_PAYLOAD, ctx.exception.code)

    def test_duplicate_key_unicode_escape_rejected(self) -> None:
        with self.assertRaises(CanonicalJsonError) as ctx:
            canonicalize_and_hash(r'{"\u0061":1,"a":2}')
        self.assertEqual(ERROR_DUPLICATE_JSON_KEY, ctx.exception.code)


if __name__ == "__main__":
    unittest.main()
