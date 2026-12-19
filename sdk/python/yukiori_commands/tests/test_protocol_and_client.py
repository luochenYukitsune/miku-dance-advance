# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

from __future__ import annotations

import hmac
from pathlib import Path
import queue
import sys
import threading
import unittest
from typing import Any

_SDK_ROOT = Path(__file__).resolve().parents[2]
if str(_SDK_ROOT) not in sys.path:
    sys.path.insert(0, str(_SDK_ROOT))

from yukiori_commands import (
    ALL_PROTOCOL_ERROR_CODES,
    ERROR_FRAME_TOO_LARGE,
    ERROR_HANDSHAKE_REQUIRED,
    ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
    ERROR_PROTOCOL_ERROR,
    ERROR_REVISION_CONFLICT,
    ERROR_TRANSPORT_CLOSED,
    ERROR_UNAUTHORIZED,
    EVENT_KIND_EVENT,
    EVENT_KIND_RESYNC_REQUIRED,
    FRAME_TYPE_EVENT,
    FRAME_TYPE_RESPONSE,
    LateResponseDecision,
    LateResponseGuard,
    OP_COMMAND_RECEIPT,
    OP_COMMAND_SUBMIT,
    OP_EVENTS_REPLAY,
    OP_EVENTS_SUBSCRIBE,
    OP_EVENTS_UNSUBSCRIBE,
    OP_HELLO,
    OP_PING,
    PROTOCOL_VERSION,
    ProjectRevision,
    StreamTransport,
    Transport,
    YukioriCommandClient,
    YukioriCommandError,
    YukioriProtocolError,
    YukioriTransportError,
    decode_ndjson_frame,
    encode_ndjson_frame,
    validate_ndjson_line,
)


class _QueuePipeStream:
    """In-memory thread-safe byte pipe with zero OS sockets or network ports."""

    def __init__(self) -> None:
        self._chunks: queue.Queue[bytes | None] = queue.Queue()
        self._buf = bytearray()
        self._closed = False

    def write(self, data: bytes) -> int:
        if self._closed:
            raise OSError("Pipe is closed.")
        self._chunks.put(bytes(data))
        return len(data)

    def flush(self) -> None:
        pass

    def read(self, size: int = 1) -> bytes:
        while not self._buf:
            chunk = self._chunks.get()
            if chunk is None:
                return b""
            self._buf.extend(chunk)
        n = min(size, len(self._buf))
        out = bytes(self._buf[:n])
        del self._buf[:n]
        return out

    def close(self) -> None:
        if not self._closed:
            self._closed = True
            self._chunks.put(None)


def _create_in_memory_pair() -> tuple[StreamTransport, StreamTransport]:
    c2s = _QueuePipeStream()
    s2c = _QueuePipeStream()
    client = StreamTransport(s2c, c2s, leave_open=False)  # type: ignore[arg-type]
    server = StreamTransport(c2s, s2c, leave_open=False)  # type: ignore[arg-type]
    return client, server


class _InMemoryMockIpcServer:
    """Deterministic zero-network Wire Protocol v1.0 mock server for SDK testing."""

    def __init__(
        self,
        *,
        token: str,
        granted_scopes: tuple[str, ...],
        caller_id: str = "py-test-caller",
        drop_on_first_submit: bool = False,
    ) -> None:
        self.token = token
        self.granted_scopes = set(granted_scopes)
        self.caller_id = caller_id
        self.drop_on_first_submit = drop_on_first_submit
        self.document_id = "doc-py-1"
        self.revision = 0
        self.events: list[dict[str, Any]] = []
        self.receipts: dict[str, dict[str, Any]] = {}
        self.executed_commands: list[tuple[str, str, dict[str, Any]]] = []
        self._drop_triggered = False
        self._threads: list[threading.Thread] = []
        self._server_transports: list[StreamTransport] = []
        self._lock = threading.Lock()
        self._active_sub_transport: StreamTransport | None = None
        self._active_sub_id: str | None = None

    def connect_client(self) -> StreamTransport:
        client_t, server_t = _create_in_memory_pair()
        with self._lock:
            self._server_transports.append(server_t)
        thread = threading.Thread(target=self._serve_connection, args=(server_t,), daemon=True)
        thread.start()
        self._threads.append(thread)
        return client_t

    def push_raw_event_frame(self, frame: dict[str, Any]) -> None:
        with self._lock:
            t = self._active_sub_transport
        if t is None:
            raise AssertionError("No active subscription transport.")
        t.write_line(encode_ndjson_frame(frame))

    def close(self) -> None:
        with self._lock:
            transports = list(self._server_transports)
        for t in transports:
            t.close()
        for th in self._threads:
            th.join(timeout=2.0)

    def _serve_connection(self, transport: StreamTransport) -> None:
        authenticated = False
        try:
            while True:
                line = transport.read_line()
                if line is None:
                    return
                req = decode_ndjson_frame(line)
                req_id = req["id"]
                op = req["op"]
                body = req.get("body") or {}

                if not authenticated:
                    if op != OP_HELLO:
                        self._send_err(transport, req_id, ERROR_UNAUTHORIZED, "Handshake required.", details=ERROR_HANDSHAKE_REQUIRED)
                        continue
                    provided = str(body.get("token", ""))
                    if not hmac.compare_digest(self.token.encode("utf-8"), provided.encode("utf-8")):
                        self._send_err(transport, req_id, ERROR_UNAUTHORIZED, "Invalid token.")
                        continue
                    authenticated = True
                    with self._lock:
                        self._send_ok(
                            transport,
                            req_id,
                            {
                                "sessionId": "sess-py-1",
                                "protocolVersion": PROTOCOL_VERSION,
                                "callerId": self.caller_id,
                                "grantedScopes": sorted(self.granted_scopes),
                                "documentId": self.document_id,
                                "revision": self.revision,
                                "latestEventSequence": len(self.events),
                            },
                        )
                    continue

                if op == OP_PING:
                    with self._lock:
                        self._send_ok(
                            transport,
                            req_id,
                            {
                                "serverTimeUtc": "2026-12-19T00:00:00Z",
                                "documentId": self.document_id,
                                "revision": self.revision,
                                "latestEventSequence": len(self.events),
                            },
                        )
                elif op == OP_COMMAND_SUBMIT:
                    cmd_id = str(body["commandId"])
                    cmd_name = str(body["commandName"])
                    payload = dict(body.get("payload") or {})
                    requested_scopes = body.get("requestedScopes")
                    if requested_scopes:
                        if not set(requested_scopes).issubset(self.granted_scopes):
                            self._send_err(transport, req_id, ERROR_UNAUTHORIZED, "Scope escalation denied.")
                            continue

                    with self._lock:
                        if cmd_id in self.receipts:
                            replayed = dict(self.receipts[cmd_id])
                            replayed["replayedFromLedger"] = True
                            self._send_ok(transport, req_id, replayed)
                            continue

                        expected_rev = body.get("expectedRevision")
                        if expected_rev is not None and expected_rev != self.revision:
                            receipt = {
                                "protocolVersion": PROTOCOL_VERSION,
                                "commandId": cmd_id,
                                "succeeded": False,
                                "documentId": self.document_id,
                                "revision": self.revision,
                                "replayedFromLedger": False,
                                "error": {
                                    "code": ERROR_REVISION_CONFLICT,
                                    "message": "Revision conflict.",
                                    "retryable": True,
                                },
                                "completedAtUtc": "2026-12-19T00:00:00Z",
                            }
                            self.receipts[cmd_id] = receipt
                            self._send_ok(transport, req_id, receipt)
                            continue

                        self.executed_commands.append((cmd_id, cmd_name, payload))
                        self.revision += 1
                        evt = {
                            "sequence": len(self.events) + 1,
                            "commandId": cmd_id,
                            "commandName": cmd_name,
                            "documentId": self.document_id,
                            "revision": self.revision,
                            "mutationKind": "Apply",
                            "payload": {"echo": cmd_name},
                            "occurredAtUtc": "2026-12-19T00:00:00Z",
                        }
                        self.events.append(evt)
                        receipt = {
                            "protocolVersion": PROTOCOL_VERSION,
                            "commandId": cmd_id,
                            "succeeded": True,
                            "documentId": self.document_id,
                            "revision": self.revision,
                            "replayedFromLedger": False,
                            "result": {"commandName": cmd_name, "payload": payload},
                            "completedAtUtc": "2026-12-19T00:00:00Z",
                        }
                        self.receipts[cmd_id] = receipt

                        if self.drop_on_first_submit and not self._drop_triggered:
                            self._drop_triggered = True
                            # Simulate transport drop right after server committed the command.
                            transport.close()
                            return

                    self._send_ok(transport, req_id, receipt)

                elif op == OP_COMMAND_RECEIPT:
                    cmd_id = str(body["commandId"])
                    with self._lock:
                        rec = self.receipts.get(cmd_id)
                    if rec is not None:
                        replayed = dict(rec)
                        replayed["replayedFromLedger"] = True
                        self._send_ok(
                            transport,
                            req_id,
                            {"commandId": cmd_id, "found": True, "pruned": False, "status": "completed", "receipt": replayed},
                        )
                    else:
                        self._send_ok(
                            transport,
                            req_id,
                            {"commandId": cmd_id, "found": False, "pruned": False, "status": "not_found"},
                        )

                elif op == OP_EVENTS_REPLAY:
                    last_seq = int(body.get("lastSeenSequence", 0))
                    with self._lock:
                        slice_events = [e for e in self.events if e["sequence"] > last_seq]
                        latest = len(self.events)
                        oldest = 1 if self.events else 0
                    self._send_ok(
                        transport,
                        req_id,
                        {
                            "snapshotResyncRequired": False,
                            "latestSequence": latest,
                            "oldestRetainedSequence": oldest,
                            "events": slice_events,
                            "hasMore": False,
                        },
                    )

                elif op == OP_EVENTS_SUBSCRIBE:
                    sub_id = "sub-py-1"
                    with self._lock:
                        self._active_sub_transport = transport
                        self._active_sub_id = sub_id
                        latest = len(self.events)
                        oldest = 1 if self.events else 0
                        last_seq = body.get("lastSeenSequence")
                        replayed = [e for e in self.events if e["sequence"] > last_seq] if last_seq is not None else []
                    self._send_ok(
                        transport,
                        req_id,
                        {
                            "subscriptionId": sub_id,
                            "snapshotResyncRequired": False,
                            "latestSequence": latest,
                            "oldestRetainedSequence": oldest,
                            "replayedEvents": replayed,
                        },
                    )

                elif op == OP_EVENTS_UNSUBSCRIBE:
                    self._send_ok(transport, req_id, {"subscriptionId": str(body["subscriptionId"]), "removed": True})
        except Exception:
            pass
        finally:
            transport.close()

    @staticmethod
    def _send_ok(transport: Transport, req_id: str, body: dict[str, Any]) -> None:
        frame = {"type": FRAME_TYPE_RESPONSE, "id": req_id, "ok": True, "body": body}
        transport.write_line(encode_ndjson_frame(frame))

    @staticmethod
    def _send_err(transport: Transport, req_id: str, code: str, message: str, *, details: Any = None) -> None:
        err: dict[str, Any] = {"code": code, "message": message, "retryable": False}
        if details is not None:
            err["details"] = details
        frame = {"type": FRAME_TYPE_RESPONSE, "id": req_id, "ok": False, "error": err}
        transport.write_line(encode_ndjson_frame(frame))


class ProtocolAndClientTests(unittest.TestCase):
    def test_protocol_error_codes_cover_all_13_non_none_codes(self) -> None:
        self.assertEqual(13, len(ALL_PROTOCOL_ERROR_CODES))

    def test_ndjson_framing_rejects_oversized_and_control_chars(self) -> None:
        with self.assertRaises(YukioriProtocolError) as ctx_size:
            validate_ndjson_line(b'{"a":"' + (b"x" * 200) + b'"}', max_frame_bytes=64)
        self.assertEqual(ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED, ctx_size.exception.code)
        self.assertEqual(ERROR_FRAME_TOO_LARGE, ctx_size.exception.details)

        with self.assertRaises(YukioriProtocolError) as ctx_ctrl:
            validate_ndjson_line(b'{"a":"hi\x07"}')
        self.assertEqual(ERROR_PROTOCOL_ERROR, ctx_ctrl.exception.code)

        with self.assertRaises(YukioriProtocolError) as ctx_bom:
            validate_ndjson_line(b'\xef\xbb\xbf{"a":1}')
        self.assertEqual(ERROR_PROTOCOL_ERROR, ctx_bom.exception.code)

    def test_stream_transport_bounded_read_prevents_oversized_frame_oom(self) -> None:
        client_t, server_t = _create_in_memory_pair()
        try:
            # Write raw oversized line directly into the underlying stream bypassing write_line cap.
            server_t._write_obj.write((b"x" * 500) + b"\n")  # type: ignore[union-attr]
            with self.assertRaises(YukioriProtocolError) as ctx:
                client_t.read_line(max_bytes=64)
            self.assertEqual(ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED, ctx.exception.code)
        finally:
            client_t.close()
            server_t.close()

    def test_handshake_ping_scope_escalation_and_six_domains(self) -> None:
        server = _InMemoryMockIpcServer(
            token="secret-token-123",
            granted_scopes=("character.read", "character.write", "motion.write", "camera.write", "lighting.write", "scene.read", "scene.write", "export.run"),
        )
        try:
            with YukioriCommandClient(server.connect_client()) as client:
                session = client.connect("secret-token-123")
                self.assertEqual("py-test-caller", session.caller_id)
                self.assertEqual("1.0", session.protocol_version)

                ping = client.ping()
                self.assertEqual("doc-py-1", ping.document_id)
                self.assertEqual(0, ping.revision)

                # Scope escalation on wire must be rejected.
                with self.assertRaises(YukioriCommandError) as ctx_esc:
                    client.submit("scene.snapshot", {}, requested_scopes=["admin.root"])
                self.assertEqual(ERROR_UNAUTHORIZED, ctx_esc.exception.code)

                # Exercise helpers across all 6 host domains.
                r1 = client.add_character("hero.pmx", name="Miku", position=[1.0, 0.0, 2.0])
                r2 = client.set_bone_keyframes("00000000-0000-0000-0000-000000000001", [{"boneName": "root", "frame": 10, "translation": [0, 1, 0]}])
                r3 = client.set_camera([0, 10, 0], [0, 0, 0], 45.0, 30.0)
                r4 = client.set_main_light([1.0, 1.0, 1.0], [-0.5, -1.0, 0.5])
                r5 = client.get_scene_snapshot()
                r6 = client.validate_export("PngImage", "out.png")

                self.assertTrue(all(r.succeeded for r in (r1, r2, r3, r4, r5, r6)))
                self.assertEqual(6, r6.revision)

                # Receipt lookup and event replay.
                lookup = client.get_receipt(r1.command_id)
                self.assertTrue(lookup.found)
                self.assertFalse(lookup.pruned)
                self.assertEqual("completed", lookup.status)
                self.assertIsNotNone(lookup.receipt)
                self.assertTrue(lookup.receipt.replayed_from_ledger)  # type: ignore[union-attr]

                replay = client.replay_events_since(2)
                self.assertFalse(replay.snapshot_resync_required)
                self.assertEqual(4, len(replay.events))
                self.assertEqual([3, 4, 5, 6], [e.sequence for e in replay.events])
        finally:
            server.close()

    def test_idempotent_retry_reuses_same_command_id_and_executes_once(self) -> None:
        server = _InMemoryMockIpcServer(
            token="retry-token",
            granted_scopes=("scene.write",),
            drop_on_first_submit=True,
        )
        try:
            with YukioriCommandClient(
                transport_factory=server.connect_client,
                max_idempotent_retry_attempts=2,
            ) as client:
                client.connect("retry-token")
                receipt = client.update_scene_settings(width=1920, height=1080)
                self.assertTrue(receipt.succeeded)
                self.assertTrue(receipt.replayed_from_ledger)
                self.assertEqual(1, len(server.executed_commands))
                self.assertEqual(receipt.command_id, server.executed_commands[0][0])
        finally:
            server.close()

    def test_subscription_late_response_guard_filters_stale_and_duplicate_pushes(self) -> None:
        server = _InMemoryMockIpcServer(token="sub-token", granted_scopes=("scene.write",))
        try:
            with YukioriCommandClient(server.connect_client()) as client:
                client.connect("sub-token")
                with client.subscribe_events(filter_late_revisions=True) as sub:
                    # Push revision 5 -> accepted.
                    server.push_raw_event_frame(
                        {
                            "type": FRAME_TYPE_EVENT,
                            "subscriptionId": sub.subscription_id,
                            "kind": EVENT_KIND_EVENT,
                            "event": {
                                "sequence": 1,
                                "commandId": "c1",
                                "commandName": "scene.settings.update",
                                "documentId": "doc-py-1",
                                "revision": 5,
                                "mutationKind": "Apply",
                                "payload": {},
                                "occurredAtUtc": "2026-12-19T00:00:00Z",
                            },
                        }
                    )
                    # Push stale revision 3 -> filtered out.
                    server.push_raw_event_frame(
                        {
                            "type": FRAME_TYPE_EVENT,
                            "subscriptionId": sub.subscription_id,
                            "kind": EVENT_KIND_EVENT,
                            "event": {
                                "sequence": 2,
                                "commandId": "c2",
                                "commandName": "scene.settings.update",
                                "documentId": "doc-py-1",
                                "revision": 3,
                                "mutationKind": "Apply",
                                "payload": {},
                                "occurredAtUtc": "2026-12-19T00:00:00Z",
                            },
                        }
                    )
                    # Push duplicate sequence=1 rev=5 -> filtered out.
                    server.push_raw_event_frame(
                        {
                            "type": FRAME_TYPE_EVENT,
                            "subscriptionId": sub.subscription_id,
                            "kind": EVENT_KIND_EVENT,
                            "event": {
                                "sequence": 1,
                                "commandId": "c1",
                                "commandName": "scene.settings.update",
                                "documentId": "doc-py-1",
                                "revision": 5,
                                "mutationKind": "Apply",
                                "payload": {},
                                "occurredAtUtc": "2026-12-19T00:00:00Z",
                            },
                        }
                    )
                    # Push non-mutating newer sequence=3 with equal revision=5 (e.g. export.run) -> accepted.
                    server.push_raw_event_frame(
                        {
                            "type": FRAME_TYPE_EVENT,
                            "subscriptionId": sub.subscription_id,
                            "kind": EVENT_KIND_EVENT,
                            "event": {
                                "sequence": 3,
                                "commandId": "c3",
                                "commandName": "export.run",
                                "documentId": "doc-py-1",
                                "revision": 5,
                                "mutationKind": "Apply",
                                "payload": {},
                                "occurredAtUtc": "2026-12-19T00:00:00Z",
                            },
                        }
                    )
                    # Push SwitchDocument to doc-py-2@0 -> accepted and resets guard.
                    server.push_raw_event_frame(
                        {
                            "type": FRAME_TYPE_EVENT,
                            "subscriptionId": sub.subscription_id,
                            "kind": EVENT_KIND_EVENT,
                            "event": {
                                "sequence": 4,
                                "commandId": "c4",
                                "commandName": "scene.new",
                                "documentId": "doc-py-2",
                                "revision": 0,
                                "mutationKind": "SwitchDocument",
                                "payload": {},
                                "occurredAtUtc": "2026-12-19T00:00:00Z",
                            },
                        }
                    )
                    # Push resync notification -> delivered directly.
                    server.push_raw_event_frame(
                        {
                            "type": FRAME_TYPE_EVENT,
                            "subscriptionId": sub.subscription_id,
                            "kind": EVENT_KIND_RESYNC_REQUIRED,
                            "resyncReason": "Slow consumer overflow",
                            "latestSequence": 10,
                            "oldestRetainedSequence": 5,
                        }
                    )

                    n1 = sub.get(timeout=2.0)
                    n2 = sub.get(timeout=2.0)
                    n3 = sub.get(timeout=2.0)
                    n4 = sub.get(timeout=2.0)

                    self.assertIsNotNone(n1)
                    self.assertEqual(5, n1.event.revision)  # type: ignore[union-attr]
                    self.assertIsNotNone(n2)
                    self.assertEqual(3, n2.event.sequence)  # type: ignore[union-attr]
                    self.assertEqual(5, n2.event.revision)  # type: ignore[union-attr]
                    self.assertIsNotNone(n3)
                    self.assertEqual("doc-py-2", n3.event.document_id)  # type: ignore[union-attr]
                    self.assertEqual(0, n3.event.revision)  # type: ignore[union-attr]
                    self.assertIsNotNone(n4)
                    self.assertTrue(n4.is_resync_required)  # type: ignore[union-attr]
                    self.assertEqual(2, sub.dropped_late_or_duplicate_count)
        finally:
            server.close()

    def test_late_response_guard_decisions(self) -> None:
        guard = LateResponseGuard(ProjectRevision("doc-a", 3))
        self.assertEqual(LateResponseDecision.REJECTED_STALE_REVISION, guard.try_accept(ProjectRevision("doc-a", 2)))
        self.assertEqual(LateResponseDecision.REJECTED_DUPLICATE_REVISION, guard.try_accept(ProjectRevision("doc-a", 3)))
        self.assertEqual(LateResponseDecision.ACCEPTED, guard.try_accept(ProjectRevision("doc-a", 3), allow_equal_revision=True))
        self.assertEqual(LateResponseDecision.REJECTED_DOCUMENT_MISMATCH, guard.try_accept(ProjectRevision("doc-b", 4)))
        self.assertEqual(LateResponseDecision.ACCEPTED, guard.try_accept(ProjectRevision("doc-a", 4)))


if __name__ == "__main__":
    unittest.main()
