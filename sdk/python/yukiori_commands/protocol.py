# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Wire Protocol v1.0 NDJSON framing validation, dataclasses, and LateResponseGuard."""

from __future__ import annotations

from dataclasses import dataclass, field
from enum import Enum
import json
import threading
from typing import Any

from .errors import (
    ERROR_FRAME_TOO_LARGE,
    ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
    ERROR_PROTOCOL_ERROR,
    YukioriProtocolError,
)

PROTOCOL_VERSION = "1.0"
DEFAULT_MAX_FRAME_BYTES = 1024 * 1024

FRAME_TYPE_REQUEST = "request"
FRAME_TYPE_RESPONSE = "response"
FRAME_TYPE_EVENT = "event"

OP_HELLO = "hello"
OP_COMMAND_SUBMIT = "command.submit"
OP_COMMAND_RECEIPT = "command.receipt"
OP_EVENTS_REPLAY = "events.replay"
OP_EVENTS_SUBSCRIBE = "events.subscribe"
OP_EVENTS_UNSUBSCRIBE = "events.unsubscribe"
OP_PING = "ping"

EVENT_KIND_EVENT = "event"
EVENT_KIND_RESYNC_REQUIRED = "resync_required"


def validate_ndjson_line(raw_line: bytes, max_frame_bytes: int = DEFAULT_MAX_FRAME_BYTES) -> bytes:
    """Validates a single UTF-8 NDJSON frame without trailing newline."""
    if not raw_line:
        raise YukioriProtocolError(ERROR_PROTOCOL_ERROR, "Empty NDJSON frame is not allowed.")
    if len(raw_line) > max_frame_bytes:
        raise YukioriProtocolError(
            ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
            f"NDJSON frame ({len(raw_line)} bytes) exceeds limit ({max_frame_bytes} bytes).",
            details=ERROR_FRAME_TOO_LARGE,
        )
    if raw_line.startswith(b"\xef\xbb\xbf"):
        raise YukioriProtocolError(ERROR_PROTOCOL_ERROR, "NDJSON frame must not begin with a UTF-8 BOM.")

    for idx, b in enumerate(raw_line):
        if b < 0x20:
            raise YukioriProtocolError(
                ERROR_PROTOCOL_ERROR,
                f"NDJSON frame contains forbidden unescaped control character 0x{b:02X} at byte offset {idx}.",
            )

    try:
        raw_line.decode("utf-8", errors="strict")
    except UnicodeDecodeError as exc:
        raise YukioriProtocolError(
            ERROR_PROTOCOL_ERROR,
            "NDJSON frame contains invalid UTF-8 byte sequences.",
            details=str(exc),
        ) from exc

    return raw_line


def encode_ndjson_frame(frame: dict[str, Any], max_frame_bytes: int = DEFAULT_MAX_FRAME_BYTES) -> bytes:
    """Serializes a wire frame dict into a validated single-line UTF-8 payload (without trailing LF)."""
    text = json.dumps(frame, ensure_ascii=False, separators=(",", ":"), allow_nan=False)
    data = text.encode("utf-8", errors="strict")
    return validate_ndjson_line(data, max_frame_bytes=max_frame_bytes)


def decode_ndjson_frame(raw_line: bytes, max_frame_bytes: int = DEFAULT_MAX_FRAME_BYTES) -> dict[str, Any]:
    """Validates and parses a single-line UTF-8 NDJSON frame into a JSON object dict."""
    validated = validate_ndjson_line(raw_line, max_frame_bytes=max_frame_bytes)
    try:
        parsed = json.loads(validated.decode("utf-8", errors="strict"))
    except (ValueError, UnicodeDecodeError) as exc:
        raise YukioriProtocolError(
            ERROR_PROTOCOL_ERROR,
            "Malformed JSON in NDJSON frame.",
            details=str(exc),
        ) from exc
    if not isinstance(parsed, dict):
        raise YukioriProtocolError(ERROR_PROTOCOL_ERROR, "Wire frame must be a JSON object.")
    return parsed


class LateResponseDecision(Enum):
    ACCEPTED = "Accepted"
    REJECTED_STALE_REVISION = "RejectedStaleRevision"
    REJECTED_DUPLICATE_REVISION = "RejectedDuplicateRevision"
    REJECTED_DOCUMENT_MISMATCH = "RejectedDocumentMismatch"


@dataclass(frozen=True)
class ProjectRevision:
    document_id: str
    revision: int


class LateResponseGuard:
    """Thread-safe monotonic revision guard matching C# ``LateResponseGuard``."""

    def __init__(self, initial_applied: ProjectRevision | None = None) -> None:
        self._lock = threading.Lock()
        self._last_applied: ProjectRevision | None = initial_applied

    @property
    def last_applied(self) -> ProjectRevision | None:
        with self._lock:
            return self._last_applied

    def try_accept(
        self,
        candidate: ProjectRevision,
        *,
        allow_equal_revision: bool = False,
    ) -> LateResponseDecision:
        with self._lock:
            if self._last_applied is None:
                self._last_applied = candidate
                return LateResponseDecision.ACCEPTED

            current = self._last_applied
            if current.document_id != candidate.document_id:
                return LateResponseDecision.REJECTED_DOCUMENT_MISMATCH
            if candidate.revision < current.revision:
                return LateResponseDecision.REJECTED_STALE_REVISION
            if candidate.revision == current.revision:
                return (
                    LateResponseDecision.ACCEPTED
                    if allow_equal_revision
                    else LateResponseDecision.REJECTED_DUPLICATE_REVISION
                )

            self._last_applied = candidate
            return LateResponseDecision.ACCEPTED

    def reset_for_document(self, document_id: str, initial_revision: int = 0) -> None:
        if not document_id or not document_id.strip():
            raise ValueError("document_id must not be empty.")
        if initial_revision < 0:
            raise ValueError("initial_revision cannot be negative.")
        with self._lock:
            self._last_applied = ProjectRevision(document_id=document_id, revision=initial_revision)


@dataclass(frozen=True)
class SessionInfo:
    session_id: str
    protocol_version: str
    caller_id: str
    granted_scopes: tuple[str, ...]
    document_id: str
    revision: int
    latest_event_sequence: int


@dataclass(frozen=True)
class CommandErrorInfo:
    code: str
    message: str
    retryable: bool = False
    details: Any = None


@dataclass(frozen=True)
class CommandReceipt:
    protocol_version: str
    command_id: str
    succeeded: bool
    document_id: str | None
    revision: int | None
    replayed_from_ledger: bool
    result: Any
    error: CommandErrorInfo | None
    completed_at_utc: str


@dataclass(frozen=True)
class ReceiptLookupResult:
    command_id: str
    found: bool
    pruned: bool
    status: str
    receipt: CommandReceipt | None = None


@dataclass(frozen=True)
class CommandEvent:
    sequence: int
    command_id: str
    command_name: str
    document_id: str
    revision: int
    mutation_kind: str
    payload: Any
    occurred_at_utc: str


@dataclass(frozen=True)
class EventReplayPage:
    snapshot_resync_required: bool
    latest_sequence: int
    oldest_retained_sequence: int
    events: tuple[CommandEvent, ...] = field(default_factory=tuple)
    has_more: bool = False
    error: CommandErrorInfo | None = None


@dataclass(frozen=True)
class EventNotification:
    subscription_id: str
    is_resync_required: bool
    event: CommandEvent | None = None
    resync_reason: str | None = None
    latest_sequence: int | None = None
    oldest_retained_sequence: int | None = None


@dataclass(frozen=True)
class PingResponse:
    server_time_utc: str
    document_id: str
    revision: int
    latest_event_sequence: int
