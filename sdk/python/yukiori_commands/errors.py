# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Error codes and exception hierarchy for the Yukiori pure-stdlib Python command SDK."""

from __future__ import annotations

from typing import Any


# Exact 1:1 mappings of all 13 non-None C# CommandErrorCode values.
ERROR_INVALID_ENVELOPE = "InvalidEnvelope"
ERROR_UNSUPPORTED_PROTOCOL_VERSION = "UnsupportedProtocolVersion"
ERROR_INVALID_PAYLOAD = "InvalidPayload"
ERROR_DUPLICATE_JSON_KEY = "DuplicateJsonKey"
ERROR_PAYLOAD_DEPTH_LIMIT_EXCEEDED = "PayloadDepthLimitExceeded"
ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED = "PayloadSizeLimitExceeded"
ERROR_UNAUTHORIZED = "Unauthorized"
ERROR_IDEMPOTENCY_CONFLICT = "IdempotencyConflict"
ERROR_REVISION_CONFLICT = "RevisionConflict"
ERROR_COMMAND_NOT_FOUND = "CommandNotFound"
ERROR_EXECUTION_FAILED = "ExecutionFailed"
ERROR_CANCELLED = "Cancelled"
ERROR_SNAPSHOT_RESYNC_REQUIRED = "SnapshotResyncRequired"

ALL_PROTOCOL_ERROR_CODES: frozenset[str] = frozenset(
    {
        ERROR_INVALID_ENVELOPE,
        ERROR_UNSUPPORTED_PROTOCOL_VERSION,
        ERROR_INVALID_PAYLOAD,
        ERROR_DUPLICATE_JSON_KEY,
        ERROR_PAYLOAD_DEPTH_LIMIT_EXCEEDED,
        ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
        ERROR_UNAUTHORIZED,
        ERROR_IDEMPOTENCY_CONFLICT,
        ERROR_REVISION_CONFLICT,
        ERROR_COMMAND_NOT_FOUND,
        ERROR_EXECUTION_FAILED,
        ERROR_CANCELLED,
        ERROR_SNAPSHOT_RESYNC_REQUIRED,
    }
)

# Transport-level wire error codes.
ERROR_PROTOCOL_ERROR = "ProtocolError"
ERROR_UNKNOWN_OPERATION = "UnknownOperation"
ERROR_FRAME_TOO_LARGE = "FrameTooLarge"
ERROR_HANDSHAKE_REQUIRED = "HandshakeRequired"
ERROR_HANDSHAKE_TIMEOUT = "HandshakeTimeout"
ERROR_SUBSCRIPTION_LIMIT_EXCEEDED = "SubscriptionLimitExceeded"
ERROR_SUBSCRIPTION_NOT_FOUND = "SubscriptionNotFound"
ERROR_TRANSPORT_CLOSED = "TransportClosed"
ERROR_TIMEOUT = "Timeout"
ERROR_SERVER_SHUTTING_DOWN = "ServerShuttingDown"

RETRYABLE_WIRE_CODES: frozenset[str] = frozenset(
    {
        ERROR_REVISION_CONFLICT,
        ERROR_CANCELLED,
        ERROR_SNAPSHOT_RESYNC_REQUIRED,
        ERROR_TRANSPORT_CLOSED,
        ERROR_TIMEOUT,
        ERROR_SERVER_SHUTTING_DOWN,
    }
)


class YukioriCommandError(Exception):
    """Base structured exception for Yukiori IPC and command errors."""

    def __init__(
        self,
        code: str,
        message: str,
        *,
        retryable: bool = False,
        details: Any = None,
    ) -> None:
        super().__init__(f"{code}: {message}" if details is None else f"{code}: {message} ({details})")
        self.code = code
        self.message = message
        self.retryable = bool(retryable)
        self.details = details


class CanonicalJsonError(YukioriCommandError):
    """Raised when JSON payload canonicalization or validation fails."""


class YukioriProtocolError(YukioriCommandError):
    """Raised on malformed NDJSON frames or wire protocol violations."""


class YukioriTransportError(YukioriCommandError):
    """Raised on local IPC transport disconnection, EOF, or I/O failures."""
