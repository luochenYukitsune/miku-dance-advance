# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Cross-language deterministic JSON canonicalizer and SHA-256 request hasher.

Byte-for-byte aligned with C# ``Yukiori.Application.Commands.CanonicalJsonHasher``:
- Object keys sorted by UTF-16 code unit order (``key.encode("utf-16-be")``), NOT Unicode code-point order.
- Strict duplicate-key rejection (after JSON escape decoding).
- Exact decimal number normalization without IEEE-754 float rounding:
  * ``-0`` / ``-0.0`` / ``0e99`` -> ``"0"``
  * scientific exponent in ``[-6, 21)`` -> fixed-point without trailing zeros
  * outside ``[-6, 21)`` -> lowercase ``e`` without ``+`` (e.g. ``1.25e23``, ``5e-8``)
  * rejects ``NaN`` / ``Infinity`` / ``-Infinity``
- Maximum container nesting depth 64 (configurable up to 512), maximum UTF-8 payload 1 MiB.
- Strict rejection of unpaired UTF-16 surrogates ``U+D800..U+DFFF``.
"""

from __future__ import annotations

from dataclasses import dataclass
from decimal import Decimal
import hashlib
import math
from typing import Any

from .errors import (
    CanonicalJsonError,
    ERROR_DUPLICATE_JSON_KEY,
    ERROR_INVALID_PAYLOAD,
    ERROR_PAYLOAD_DEPTH_LIMIT_EXCEEDED,
    ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
)

DEFAULT_MAX_DEPTH = 64
MAX_ALLOWED_DEPTH = 512
DEFAULT_MAX_PAYLOAD_BYTES = 1024 * 1024

_INT64_MAX = (1 << 63) - 1
_INT64_MIN = -(1 << 63)

_WHITESPACE = frozenset((" ", "\t", "\r", "\n"))
_HEX_DIGITS = frozenset("0123456789abcdefABCDEF")


@dataclass(frozen=True)
class CanonicalJsonDigest:
    canonical_json: str
    sha256_hex: str


@dataclass(frozen=True)
class _NumberToken:
    normalized: str


def _validate_limits(max_depth: int, max_payload_bytes: int) -> None:
    if max_depth < 1 or max_depth > MAX_ALLOWED_DEPTH:
        raise ValueError(f"max_depth must be between 1 and {MAX_ALLOWED_DEPTH}, got {max_depth}.")
    if max_payload_bytes < 2:
        raise ValueError(f"max_payload_bytes must be at least 2, got {max_payload_bytes}.")


def _contains_unpaired_surrogate(text: str) -> bool:
    for ch in text:
        code = ord(ch)
        if 0xD800 <= code <= 0xDFFF:
            return True
    return False


def _normalize_number_literal(raw: str) -> str:
    """Exact port of C# CanonicalJsonHasher.TryNormalizeNumber."""
    if not raw:
        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload contains an empty JSON number.")

    n = len(raw)
    pos = 0
    negative = False
    if raw[pos] == "-":
        negative = True
        pos += 1
        if pos >= n:
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload contains an invalid JSON number.")

    # RFC 8259 forbids leading zeros on multi-digit integers.
    int_start = pos
    if raw[pos] == "0":
        pos += 1
        if pos < n and "0" <= raw[pos] <= "9":
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "JSON numbers must not have leading zeros.")
    elif "1" <= raw[pos] <= "9":
        pos += 1
        while pos < n and "0" <= raw[pos] <= "9":
            pos += 1
    else:
        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload contains an invalid JSON number.")
    int_end = pos

    frac_start = -1
    frac_end = -1
    if pos < n and raw[pos] == ".":
        pos += 1
        frac_start = pos
        while pos < n and "0" <= raw[pos] <= "9":
            pos += 1
        frac_end = pos
        if frac_end == frac_start:
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "JSON number fractional part must have digits.")

    parsed_exponent = 0
    if pos < n and raw[pos] in ("e", "E"):
        pos += 1
        exp_negative = False
        if pos < n and raw[pos] in ("+", "-"):
            exp_negative = raw[pos] == "-"
            pos += 1
        exp_start = pos
        if pos >= n or not ("0" <= raw[pos] <= "9"):
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "JSON number exponent must have digits.")
        magnitude = 0
        while pos < n and "0" <= raw[pos] <= "9":
            digit = ord(raw[pos]) - 48
            if magnitude <= (_INT64_MAX - digit) // 10:
                magnitude = (magnitude * 10) + digit
            else:
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "JSON number exponent overflows 64-bit integer range.")
            pos += 1
        if pos == exp_start:
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "JSON number exponent is empty.")
        parsed_exponent = -magnitude if exp_negative else magnitude

    if pos != n:
        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload contains trailing characters in JSON number.")

    raw_digits = raw[int_start:int_end] + (raw[frac_start:frac_end] if frac_start >= 0 else "")
    frac_length = (frac_end - frac_start) if frac_start >= 0 else 0

    first_non_zero = 0
    raw_len = len(raw_digits)
    while first_non_zero < raw_len and raw_digits[first_non_zero] == "0":
        first_non_zero += 1

    if first_non_zero == raw_len:
        return "0"

    last_non_zero = raw_len - 1
    while last_non_zero > first_non_zero and raw_digits[last_non_zero] == "0":
        last_non_zero -= 1

    trimmed_trailing_zeros = (raw_len - 1) - last_non_zero
    digits = raw_digits[first_non_zero : last_non_zero + 1]

    scale_exponent = parsed_exponent - frac_length + trimmed_trailing_zeros
    if scale_exponent < _INT64_MIN or scale_exponent > _INT64_MAX:
        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "JSON number scale exponent overflows 64-bit integer range.")

    scientific_exponent = scale_exponent + len(digits) - 1
    if scientific_exponent < _INT64_MIN or scientific_exponent > _INT64_MAX:
        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "JSON number scientific exponent overflows 64-bit integer range.")

    prefix = "-" if negative else ""
    if -6 <= scientific_exponent < 21:
        if scale_exponent >= 0:
            return prefix + digits + ("0" * scale_exponent)
        if scientific_exponent >= 0:
            int_digits = scientific_exponent + 1
            return prefix + digits[:int_digits] + "." + digits[int_digits:]
        return prefix + "0." + ("0" * (-scientific_exponent - 1)) + digits

    if len(digits) > 1:
        mantissa = digits[0] + "." + digits[1:]
    else:
        mantissa = digits[0]
    return f"{prefix}{mantissa}e{scientific_exponent}"


def _write_canonical_string(value: str) -> str:
    """Exact port of C# CanonicalJsonHasher.WriteCanonicalString."""
    if _contains_unpaired_surrogate(value):
        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "String contains an unpaired UTF-16 surrogate.")

    out = ['"']
    for ch in value:
        code = ord(ch)
        if ch == '"':
            out.append('\\"')
        elif ch == "\\":
            out.append("\\\\")
        elif ch == "\b":
            out.append("\\b")
        elif ch == "\f":
            out.append("\\f")
        elif ch == "\n":
            out.append("\\n")
        elif ch == "\r":
            out.append("\\r")
        elif ch == "\t":
            out.append("\\t")
        elif code < 0x20:
            out.append(f"\\u{code:04x}")
        else:
            out.append(ch)
    out.append('"')
    return "".join(out)


class _StrictJsonParser:
    def __init__(self, text: str, max_depth: int) -> None:
        self._text = text
        self._len = len(text)
        self._pos = 0
        self._max_depth = max_depth

    def parse(self) -> Any:
        self._skip_ws()
        if self._pos >= self._len:
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload JSON contains no tokens.")
        value = self._parse_value(depth=0)
        self._skip_ws()
        if self._pos != self._len:
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload JSON contains trailing tokens.")
        return value

    def _skip_ws(self) -> None:
        text = self._text
        n = self._len
        p = self._pos
        while p < n and text[p] in _WHITESPACE:
            p += 1
        self._pos = p

    def _parse_value(self, depth: int) -> Any:
        self._skip_ws()
        if self._pos >= self._len:
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Unexpected end of JSON input.")

        ch = self._text[self._pos]
        if ch == "{":
            return self._parse_object(depth)
        if ch == "[":
            return self._parse_array(depth)
        if ch == '"':
            return self._parse_string()
        if ch == "t":
            return self._parse_literal("true", True)
        if ch == "f":
            return self._parse_literal("false", False)
        if ch == "n":
            return self._parse_literal("null", None)
        if ch == "-" or ("0" <= ch <= "9"):
            return self._parse_number()

        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, f"Unexpected JSON token starting with '{ch}'.")

    def _parse_literal(self, literal: str, value: Any) -> Any:
        if self._text.startswith(literal, self._pos):
            self._pos += len(literal)
            return value
        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, f"Invalid JSON token at offset {self._pos}.")

    def _parse_object(self, depth: int) -> dict[str, Any]:
        next_depth = depth + 1
        if next_depth > self._max_depth:
            raise CanonicalJsonError(
                ERROR_PAYLOAD_DEPTH_LIMIT_EXCEEDED,
                f"Command payload nesting depth exceeds limit ({self._max_depth}).",
            )

        self._pos += 1  # consume '{'
        self._skip_ws()
        props: dict[str, Any] = {}
        if self._pos < self._len and self._text[self._pos] == "}":
            self._pos += 1
            return props

        while True:
            self._skip_ws()
            if self._pos >= self._len or self._text[self._pos] != '"':
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Expected property name string inside JSON object.")
            key = self._parse_string()
            if key in props:
                raise CanonicalJsonError(
                    ERROR_DUPLICATE_JSON_KEY,
                    f"Duplicate JSON object key '{key}' is not allowed.",
                )

            self._skip_ws()
            if self._pos >= self._len or self._text[self._pos] != ":":
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, f"Expected ':' after property '{key}'.")
            self._pos += 1

            value = self._parse_value(next_depth)
            props[key] = value

            self._skip_ws()
            if self._pos >= self._len:
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Unterminated JSON object.")
            sep = self._text[self._pos]
            if sep == "}":
                self._pos += 1
                return props
            if sep == ",":
                self._pos += 1
                continue
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Expected ',' or '}' in JSON object.")

    def _parse_array(self, depth: int) -> list[Any]:
        next_depth = depth + 1
        if next_depth > self._max_depth:
            raise CanonicalJsonError(
                ERROR_PAYLOAD_DEPTH_LIMIT_EXCEEDED,
                f"Command payload nesting depth exceeds limit ({self._max_depth}).",
            )

        self._pos += 1  # consume '['
        self._skip_ws()
        items: list[Any] = []
        if self._pos < self._len and self._text[self._pos] == "]":
            self._pos += 1
            return items

        while True:
            items.append(self._parse_value(next_depth))
            self._skip_ws()
            if self._pos >= self._len:
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Unterminated JSON array.")
            sep = self._text[self._pos]
            if sep == "]":
                self._pos += 1
                return items
            if sep == ",":
                self._pos += 1
                continue
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Expected ',' or ']' in JSON array.")

    def _parse_string(self) -> str:
        self._pos += 1  # consume '"'
        out: list[str] = []
        text = self._text
        n = self._len

        while self._pos < n:
            ch = text[self._pos]
            code = ord(ch)
            if ch == '"':
                self._pos += 1
                return "".join(out)
            if code < 0x20:
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Unescaped control character in JSON string.")
            if 0xD800 <= code <= 0xDFFF:
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Unpaired UTF-16 surrogate in JSON string.")
            if ch != "\\":
                out.append(ch)
                self._pos += 1
                continue

            self._pos += 1
            if self._pos >= n:
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Unterminated escape sequence in JSON string.")
            esc = text[self._pos]
            self._pos += 1
            if esc == '"':
                out.append('"')
            elif esc == "\\":
                out.append("\\")
            elif esc == "/":
                out.append("/")
            elif esc == "b":
                out.append("\b")
            elif esc == "f":
                out.append("\f")
            elif esc == "n":
                out.append("\n")
            elif esc == "r":
                out.append("\r")
            elif esc == "t":
                out.append("\t")
            elif esc == "u":
                unit = self._read_hex4()
                if 0xD800 <= unit <= 0xDBFF:
                    # Must be immediately followed by a valid low surrogate \uDC00..\uDFFF.
                    if not text.startswith("\\u", self._pos):
                        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Unpaired high UTF-16 surrogate escape in JSON string.")
                    self._pos += 2
                    low = self._read_hex4()
                    if not (0xDC00 <= low <= 0xDFFF):
                        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Invalid low UTF-16 surrogate escape in JSON string.")
                    codepoint = 0x10000 + (((unit - 0xD800) << 10) | (low - 0xDC00))
                    out.append(chr(codepoint))
                elif 0xDC00 <= unit <= 0xDFFF:
                    raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Unpaired low UTF-16 surrogate escape in JSON string.")
                else:
                    out.append(chr(unit))
            else:
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, f"Invalid JSON escape sequence '\\{esc}'.")

        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Unterminated JSON string.")

    def _read_hex4(self) -> int:
        if self._pos + 4 > self._len:
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Truncated \\uXXXX escape sequence in JSON string.")
        hex_str = self._text[self._pos : self._pos + 4]
        for ch in hex_str:
            if ch not in _HEX_DIGITS:
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, f"Invalid hex digits '{hex_str}' in \\u escape.")
        self._pos += 4
        return int(hex_str, 16)

    def _parse_number(self) -> _NumberToken:
        start = self._pos
        text = self._text
        n = self._len
        p = start
        if p < n and text[p] == "-":
            p += 1
        while p < n and text[p] in "0123456789.eE+-":
            p += 1
        raw = text[start:p]
        self._pos = p
        return _NumberToken(_normalize_number_literal(raw))


def _serialize_node(node: Any, depth: int, max_depth: int) -> str:
    if node is None:
        return "null"
    if isinstance(node, bool):
        return "true" if node else "false"
    if isinstance(node, _NumberToken):
        return node.normalized
    if isinstance(node, int):
        return _normalize_number_literal(str(node))
    if isinstance(node, Decimal):
        if not node.is_finite():
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Non-finite Decimal values (NaN/Infinity) are not valid JSON.")
        return _normalize_number_literal(str(node))
    if isinstance(node, float):
        if not math.isfinite(node):
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Non-finite float values (NaN/Infinity) are not valid JSON.")
        return _normalize_number_literal(repr(node))
    if isinstance(node, str):
        return _write_canonical_string(node)
    if isinstance(node, (list, tuple)):
        next_depth = depth + 1
        if next_depth > max_depth:
            raise CanonicalJsonError(
                ERROR_PAYLOAD_DEPTH_LIMIT_EXCEEDED,
                f"Command payload nesting depth exceeds limit ({max_depth}).",
            )
        return "[" + ",".join(_serialize_node(item, next_depth, max_depth) for item in node) + "]"
    if isinstance(node, dict):
        next_depth = depth + 1
        if next_depth > max_depth:
            raise CanonicalJsonError(
                ERROR_PAYLOAD_DEPTH_LIMIT_EXCEEDED,
                f"Command payload nesting depth exceeds limit ({max_depth}).",
            )
        for key in node.keys():
            if not isinstance(key, str):
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "JSON object keys must be strings.")
            if _contains_unpaired_surrogate(key):
                raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "JSON object key contains an unpaired UTF-16 surrogate.")
        # UTF-16 code unit ordering matches C# StringComparer.Ordinal exactly.
        sorted_keys = sorted(node.keys(), key=lambda s: s.encode("utf-16-be"))
        parts = [f"{_write_canonical_string(k)}:{_serialize_node(node[k], next_depth, max_depth)}" for k in sorted_keys]
        return "{" + ",".join(parts) + "}"

    raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, f"Unsupported value type '{type(node).__name__}' for canonical JSON.")


def canonicalize_and_hash(
    payload: str | bytes | bytearray,
    *,
    max_depth: int = DEFAULT_MAX_DEPTH,
    max_payload_bytes: int = DEFAULT_MAX_PAYLOAD_BYTES,
) -> CanonicalJsonDigest:
    """Validates, canonicalizes, and SHA-256 hashes a JSON text or UTF-8 byte payload."""
    _validate_limits(max_depth, max_payload_bytes)

    if isinstance(payload, (bytes, bytearray)):
        raw_bytes = bytes(payload)
        if len(raw_bytes) > max_payload_bytes:
            raise CanonicalJsonError(
                ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
                f"Command payload size ({len(raw_bytes)} bytes) exceeds limit ({max_payload_bytes} bytes).",
            )
        if not raw_bytes:
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload JSON must not be empty.")
        try:
            text = raw_bytes.decode("utf-8", errors="strict")
        except UnicodeDecodeError as exc:
            raise CanonicalJsonError(
                ERROR_INVALID_PAYLOAD,
                "Command payload contains invalid UTF-8 byte sequences.",
                details=str(exc),
            ) from exc
    elif isinstance(payload, str):
        if _contains_unpaired_surrogate(payload):
            raise CanonicalJsonError(
                ERROR_INVALID_PAYLOAD,
                "Command payload contains invalid UTF-16 surrogate data.",
            )
        raw_bytes = payload.encode("utf-8", errors="strict")
        if len(raw_bytes) > max_payload_bytes:
            raise CanonicalJsonError(
                ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
                f"Command payload size ({len(raw_bytes)} bytes) exceeds limit ({max_payload_bytes} bytes).",
            )
        if not raw_bytes:
            raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload JSON must not be empty.")
        text = payload
    else:
        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload must be JSON text or UTF-8 bytes.")

    # Reject UTF-8 BOM just like C# Utf8JsonReader does when BOM is not stripped.
    if text.startswith("\ufeff"):
        raise CanonicalJsonError(ERROR_INVALID_PAYLOAD, "Command payload JSON must not begin with a UTF-8 BOM.")

    parsed = _StrictJsonParser(text, max_depth=max_depth).parse()
    canonical = _serialize_node(parsed, depth=0, max_depth=max_depth)
    canonical_bytes = canonical.encode("utf-8", errors="strict")
    digest_hex = hashlib.sha256(canonical_bytes).hexdigest()
    return CanonicalJsonDigest(canonical_json=canonical, sha256_hex=digest_hex)


def canonicalize_value(
    value: Any,
    *,
    max_depth: int = DEFAULT_MAX_DEPTH,
    max_payload_bytes: int = DEFAULT_MAX_PAYLOAD_BYTES,
) -> CanonicalJsonDigest:
    """Serializes an in-memory Python value (dict/list/str/int/Decimal/float/bool/None) to canonical JSON."""
    _validate_limits(max_depth, max_payload_bytes)
    canonical = _serialize_node(value, depth=0, max_depth=max_depth)
    canonical_bytes = canonical.encode("utf-8", errors="strict")
    if len(canonical_bytes) > max_payload_bytes:
        raise CanonicalJsonError(
            ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
            f"Canonicalized payload size ({len(canonical_bytes)} bytes) exceeds limit ({max_payload_bytes} bytes).",
        )
    return CanonicalJsonDigest(
        canonical_json=canonical,
        sha256_hex=hashlib.sha256(canonical_bytes).hexdigest(),
    )


def compute_command_request_hash(
    protocol_version: str,
    command_name: str,
    document_id: str | None,
    expected_revision: int | None,
    payload: str | bytes | bytearray | Any,
    *,
    max_depth: int = DEFAULT_MAX_DEPTH,
    max_payload_bytes: int = DEFAULT_MAX_PAYLOAD_BYTES,
) -> str:
    """Computes the deterministic SHA-256 request fingerprint matching C# ``ComputeCommandRequestHash``."""
    if isinstance(payload, (str, bytes, bytearray)):
        payload_digest = canonicalize_and_hash(payload, max_depth=max_depth, max_payload_bytes=max_payload_bytes)
    else:
        payload_digest = canonicalize_value(payload, max_depth=max_depth, max_payload_bytes=max_payload_bytes)

    doc_json = "null" if document_id is None else _write_canonical_string(document_id)
    rev_json = "null" if expected_revision is None else str(int(expected_revision))

    envelope_json = (
        "{"
        + f"{_write_canonical_string('commandName')}:{_write_canonical_string(command_name)},"
        + f"{_write_canonical_string('documentId')}:{doc_json},"
        + f"{_write_canonical_string('expectedRevision')}:{rev_json},"
        + f"{_write_canonical_string('payload')}:{payload_digest.canonical_json},"
        + f"{_write_canonical_string('protocolVersion')}:{_write_canonical_string(protocol_version)}"
        + "}"
    )
    return hashlib.sha256(envelope_json.encode("utf-8", errors="strict")).hexdigest()
