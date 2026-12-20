# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

from __future__ import annotations

import ctypes
from ctypes import wintypes
import hmac
import io
from pathlib import Path
import queue
import sys
import threading
import time
import unittest
from unittest import mock
import uuid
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
    NamedPipeTransport,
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


from yukiori_commands.client import EventSubscription
from yukiori_commands.protocol import CommandEvent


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


class StreamWriteTests(unittest.TestCase):
    def test_short_writes_complete_utf8_frame_and_lf_before_flush(self) -> None:
        class ShortWriter(io.RawIOBase):
            def __init__(self) -> None:
                self.output = bytearray()
                self.flushed: list[bytes] = []

            def writable(self) -> bool:
                return True

            def write(self, data: bytes | memoryview) -> int:
                chunk = data[:3]
                self.output.extend(chunk)
                return len(chunk)

            def flush(self) -> None:
                self.flushed.append(bytes(self.output))

        # Three-byte writes split the four-byte character and leave LF for the last write.
        frame = '{"x":"😀"}'.encode("utf-8")
        with ShortWriter() as writer:
            transport = StreamTransport(writer, leave_open=True)
            transport.write_line(frame, max_bytes=len(frame))
            self.assertEqual(frame + b"\n", writer.output)
            self.assertEqual([frame + b"\n"], writer.flushed)

    def test_no_progress_or_invalid_count_stops_after_partial_write(self) -> None:
        for count in (0, None, -1, 6):
            with self.subTest(count=count):
                writer = mock.Mock(spec=io.RawIOBase)
                writer.write.side_effect = [3, count]
                with self.assertRaises(YukioriTransportError) as result:
                    StreamTransport(writer).write_line(b'{"x":1}')
                self.assertEqual(ERROR_TRANSPORT_CLOSED, result.exception.code)
                self.assertTrue(result.exception.retryable)
                self.assertEqual([mock.call(b'{"x":1}\n'), mock.call(b'":1}\n')], writer.write.call_args_list)
                writer.flush.assert_not_called()

    def test_partial_write_error_preserves_cause_without_resending(self) -> None:
        failure = BrokenPipeError("write interrupted")
        writer = mock.Mock(spec=io.RawIOBase)
        writer.write.side_effect = [3, failure]
        with self.assertRaises(YukioriTransportError) as result:
            StreamTransport(writer).write_line(b'{"x":1}')
        self.assertIs(failure, result.exception.__cause__)
        self.assertEqual(ERROR_TRANSPORT_CLOSED, result.exception.code)
        self.assertEqual(2, writer.write.call_count)
        writer.flush.assert_not_called()

    def test_unwritable_stream_reports_transport_error(self) -> None:
        closed = io.BytesIO()
        closed.close()
        with io.BufferedReader(io.BytesIO()) as reader, io.RawIOBase() as raw:
            for stream, cause in ((reader, io.UnsupportedOperation), (raw, NotImplementedError), (closed, ValueError)):
                with self.subTest(stream=type(stream).__name__):
                    with self.assertRaises(YukioriTransportError) as result:
                        StreamTransport(stream).write_line(b"{}")
                    self.assertEqual(ERROR_TRANSPORT_CLOSED, result.exception.code)
                    self.assertIsInstance(result.exception.__cause__, cause)

    def test_flush_error_propagates_after_complete_line(self) -> None:
        writer = mock.Mock(spec=io.BufferedIOBase)
        writer.write.side_effect = [2, 1]
        failure = OSError("flush failed")
        writer.flush.side_effect = failure
        with self.assertRaises(YukioriTransportError) as result:
            StreamTransport(writer).write_line(b"{}")
        self.assertIs(failure, result.exception.__cause__)
        self.assertEqual([mock.call(b"{}\n"), mock.call(b"\n")], writer.write.call_args_list)
        writer.flush.assert_called_once_with()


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

    def test_replayed_new_does_not_replace_newer_heads(self) -> None:
        server = _InMemoryMockIpcServer(token="fixture", granted_scopes=("scene.write",))
        self.addCleanup(server.close)
        with YukioriCommandClient(server.connect_client()) as client:
            client.connect("fixture")
            # Frozen B@0 is still available after editing B or switching to C.
            old = dict(protocolVersion=PROTOCOL_VERSION, commandId="new", succeeded=True,
                       documentId="B", revision=0, completedAtUtc="2026-12-19T00:00:00Z")
            for seq, doc, rev in ((2, "B", 1), (3, "C", 0)):
                server.receipts["new"] = dict(old, currentHead=dict(
                    documentId=doc, revision=rev, latestEventSequence=seq, recoveryWindow="window"))
                reply = client.new_scene(command_id="new")
                self.assertTrue(reply.replayed_from_ledger)
                self.assertEqual(("B", 0), (reply.document_id, reply.revision))
                self.assertEqual(ProjectRevision(doc, rev), client.revision_guard.last_applied)
                server.receipts["new"] = old
                client.new_scene(command_id="new")
                self.assertEqual(ProjectRevision(doc, rev), client.revision_guard.last_applied)
            self.assertEqual([], server.executed_commands)

    def test_reconnect_retains_original_target_and_window(self) -> None:
        pairs = [_create_in_memory_pair() for _ in range(2)]
        transports = iter(pair[0] for pair in pairs)
        requests = []

        def serve() -> None:
            for index, (_, peer) in enumerate(pairs):
                hello = decode_ndjson_frame(peer.read_line() or b"")
                _InMemoryMockIpcServer._send_ok(peer, hello["id"], dict(
                    protocolVersion=PROTOCOL_VERSION, callerId="client", sessionId=str(index),
                    grantedScopes=["scene.write"], documentId=("A", "B")[index],
                    revision=0, latestEventSequence=index, recoveryWindow=("before", "after")[index]))
                req = decode_ndjson_frame(peer.read_line() or b"")
                requests.append(req["body"])
                if index == 0:
                    peer.close()
                    continue
                _InMemoryMockIpcServer._send_ok(peer, req["id"], dict(
                    protocolVersion=PROTOCOL_VERSION, commandId="lost", succeeded=False,
                    documentId="B", revision=0, error=dict(code=ERROR_REVISION_CONFLICT, message="wrong target")))

        thread = threading.Thread(target=serve, daemon=True)
        thread.start()
        try:
            with YukioriCommandClient(transport_factory=lambda: next(transports),
                                      max_idempotent_retry_attempts=1) as client:
                client.connect("fixture")
                receipt = client.new_scene(command_id="lost")
                self.assertFalse(receipt.succeeded)
                self.assertEqual(ERROR_REVISION_CONFLICT, receipt.error.code)
                self.assertEqual(ProjectRevision("B", 0), client.revision_guard.last_applied)
            self.assertEqual(["lost", "lost"], [r["commandId"] for r in requests])
            self.assertEqual("A", requests[1]["retryDocumentId"])
            self.assertEqual("before", requests[1]["retryWindow"])
        finally:
            for _, peer in pairs:
                peer.close()
            thread.join(timeout=2)

    def test_local_queue_overflow_requires_resync(self) -> None:
        server = _InMemoryMockIpcServer(token="fixture", granted_scopes=("scene.read",))
        self.addCleanup(server.close)
        with YukioriCommandClient(server.connect_client(), event_buffer_capacity=1) as client:
            client.connect("fixture")
            with client.subscribe_events() as sub:
                for seq, mutation in ((1, "SwitchDocument"), (2, "Apply")):
                    server.push_raw_event_frame(dict(
                        type=FRAME_TYPE_EVENT, subscriptionId=sub.subscription_id, kind=EVENT_KIND_EVENT,
                        event=dict(sequence=seq, commandId=str(seq), commandName="scene.new" if seq == 1 else "character.add",
                                   documentId="B", revision=seq-1, mutationKind=mutation,
                                   payload={}, occurredAtUtc="2026-12-19T00:00:00Z")))
                client.ping()  # read-loop barrier after both pushes
                sub.close()  # the final resync must remain readable after shutdown
                note = sub.get(timeout=2)
                self.assertTrue(note.is_resync_required)
                self.assertEqual(2, note.latest_sequence)
                self.assertIsNone(note.event)
                self.assertIsNone(sub.get(timeout=2))
                self.assertEqual(ProjectRevision("B", 1), client.revision_guard.last_applied)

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

    # ==================== Regression Tests for D-1, D-2, E-1..E-5 ====================

    def test_named_pipe_transport_cancel_io_waits_for_get_overlapped_result_and_checks_wait_failed(self) -> None:
        """D-1 / R2-B3: CancelIoEx MUST be followed by GetOverlappedResult(..., True) without Windows-only ctypes calls."""
        calls: list[tuple[str, Any]] = []

        class _FakeKernel32:
            def __init__(self, wait_return: int, *, sync_success: bool = False) -> None:
                self.wait_return = wait_return
                self.sync_success = sync_success
                self.last_error = 0
                self._pending_len = 1

            def ResetEvent(self, h: int) -> int:
                calls.append(("ResetEvent", h))
                return 1

            def ReadFile(self, h: int, buf: Any, n: int, transferred: Any, ov: Any) -> int:
                calls.append(("ReadFile", transferred))
                self._pending_len = 1
                if self.sync_success:
                    buf[0] = ord("A")
                    return 1
                self.last_error = NamedPipeTransport._ERROR_IO_PENDING
                return 0

            def WriteFile(self, h: int, buf: Any, n: int, written: Any, ov: Any) -> int:
                calls.append(("WriteFile", written))
                self._pending_len = int(n)
                if self.sync_success:
                    return 1
                self.last_error = NamedPipeTransport._ERROR_IO_PENDING
                return 0

            def WaitForMultipleObjects(self, count: int, handles: Any, wait_all: int, timeout: int) -> int:
                calls.append(("WaitForMultipleObjects", self.wait_return))
                if self.wait_return == NamedPipeTransport._WAIT_FAILED:
                    self.last_error = 6  # ERROR_INVALID_HANDLE
                return self.wait_return

            def CancelIoEx(self, h: int, ov: Any) -> int:
                calls.append(("CancelIoEx", h))
                return 1

            def GetOverlappedResult(self, h: int, ov: Any, out_bytes: Any, wait: bool) -> int:
                calls.append(("GetOverlappedResult", bool(wait)))
                if self.sync_success and not wait:
                    out_bytes._obj.value = self._pending_len
                    return 1
                self.last_error = NamedPipeTransport._ERROR_OPERATION_ABORTED
                return 0

            def SetEvent(self, h: int) -> int:
                return 1

            def CloseHandle(self, h: int) -> int:
                return 1

        active_k32: list[_FakeKernel32] = []

        def _make_fake_pipe(wait_return: int, *, sync_success: bool = False) -> NamedPipeTransport:
            k32 = _FakeKernel32(wait_return, sync_success=sync_success)
            active_k32[:] = [k32]
            t = NamedPipeTransport.__new__(NamedPipeTransport)
            t._kernel32 = k32  # type: ignore[assignment]
            t._handle = 101
            t._close_event = 201
            t._read_event = 202
            t._write_event = 203
            t._state_lock = threading.Lock()
            t._read_lock = threading.Lock()
            t._write_lock = threading.Lock()
            t._closed = False
            return t

        def _forbid_set_last_error(*_args: Any, **_kwargs: Any) -> None:
            raise AssertionError("Cross-platform D-1 test must not call Windows-only ctypes.set_last_error.")

        # Patch ctypes.get_last_error with create=True so this test runs cleanly on Windows, Linux, and macOS.
        with mock.patch.object(
            ctypes,
            "get_last_error",
            side_effect=lambda: active_k32[0].last_error,
            create=True,
        ), mock.patch.object(
            ctypes,
            "set_last_error",
            side_effect=_forbid_set_last_error,
            create=True,
        ):
            # 1. ReadFile interrupted by close_event (WAIT_OBJECT_0 + 1)
            calls.clear()
            t_read_close = _make_fake_pipe(NamedPipeTransport._WAIT_OBJECT_0 + 1)
            self.assertEqual(b"", t_read_close._read_one_byte())
            self.assertIn(("ReadFile", None), calls)
            self.assertIn(("CancelIoEx", 101), calls)
            self.assertIn(("GetOverlappedResult", True), calls)
            self.assertLess(calls.index(("CancelIoEx", 101)), calls.index(("GetOverlappedResult", True)))

            # 2. ReadFile WAIT_FAILED -> cancels, waits GetOverlappedResult(..., True), raises transport error
            calls.clear()
            t_read_fail = _make_fake_pipe(NamedPipeTransport._WAIT_FAILED)
            with self.assertRaises(YukioriTransportError):
                t_read_fail._read_one_byte()
            self.assertIn(("ReadFile", None), calls)
            self.assertLess(calls.index(("CancelIoEx", 101)), calls.index(("GetOverlappedResult", True)))

            # 3. WriteFile interrupted by close_event (WAIT_OBJECT_0 + 1)
            calls.clear()
            t_write_close = _make_fake_pipe(NamedPipeTransport._WAIT_OBJECT_0 + 1)
            with self.assertRaises(YukioriTransportError):
                t_write_close.write_line(b'{"ok":true}')
            self.assertIn(("WriteFile", None), calls)
            self.assertLess(calls.index(("CancelIoEx", 101)), calls.index(("GetOverlappedResult", True)))

            # 4. WriteFile WAIT_FAILED -> cancels, waits GetOverlappedResult(..., True), raises transport error
            calls.clear()
            t_write_fail = _make_fake_pipe(NamedPipeTransport._WAIT_FAILED)
            with self.assertRaises(YukioriTransportError):
                t_write_fail.write_line(b'{"ok":true}')
            self.assertIn(("WriteFile", None), calls)
            self.assertLess(calls.index(("CancelIoEx", 101)), calls.index(("GetOverlappedResult", True)))

            # 5. Synchronous ReadFile/WriteFile completion queries GetOverlappedResult(..., False)
            calls.clear()
            t_read_sync = _make_fake_pipe(NamedPipeTransport._WAIT_OBJECT_0, sync_success=True)
            self.assertEqual(b"A", t_read_sync._read_one_byte())
            self.assertIn(("ReadFile", None), calls)
            self.assertIn(("GetOverlappedResult", False), calls)

            calls.clear()
            t_write_sync = _make_fake_pipe(NamedPipeTransport._WAIT_OBJECT_0, sync_success=True)
            t_write_sync.write_line(b'{"ok":true}')
            self.assertIn(("WriteFile", None), calls)
            self.assertIn(("GetOverlappedResult", False), calls)

    def test_named_pipe_transport_concurrent_close_closes_handles_exactly_once_and_real_win32_pipe(self) -> None:
        """D-2: Concurrent close() must touch/close each OS handle strictly once; also test real Win32 pipe."""
        log_lock = threading.Lock()
        set_events: list[int] = []
        cancel_ios: list[int] = []
        closed_handles: list[int] = []

        class _TrackingKernel32:
            def SetEvent(self, h: int) -> int:
                with log_lock:
                    set_events.append(h)
                return 1

            def CancelIoEx(self, h: int, ov: Any) -> int:
                with log_lock:
                    cancel_ios.append(h)
                return 1

            def CloseHandle(self, h: int) -> int:
                with log_lock:
                    closed_handles.append(h)
                return 1

        t = NamedPipeTransport.__new__(NamedPipeTransport)
        t._kernel32 = _TrackingKernel32()  # type: ignore[assignment]
        t._handle = 1001
        t._close_event = 1002
        t._read_event = 1003
        t._write_event = 1004
        t._state_lock = threading.Lock()
        t._read_lock = threading.Lock()
        t._write_lock = threading.Lock()
        t._closed = False

        barrier = threading.Barrier(8)
        threads = [
            threading.Thread(target=lambda: (barrier.wait(), t.close()))
            for _ in range(8)
        ]
        for th in threads:
            th.start()
        for th in threads:
            th.join(timeout=5.0)

        self.assertEqual([1002], set_events)
        self.assertEqual([1001], cancel_ios)
        self.assertEqual([1001, 1002, 1003, 1004], sorted(closed_handles))

        # Part 2: Real Win32 OVERLAPPED NamedPipe round-trip and close-during-blocking-read safety.
        if sys.platform == "win32":
            k32 = ctypes.WinDLL("kernel32", use_last_error=True)
            k32.CreateNamedPipeW.argtypes = [
                wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.DWORD,
                wintypes.DWORD, wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p,
            ]
            k32.CreateNamedPipeW.restype = wintypes.HANDLE
            k32.ConnectNamedPipe.argtypes = [wintypes.HANDLE, ctypes.c_void_p]
            k32.ConnectNamedPipe.restype = wintypes.BOOL
            k32.ReadFile.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
            k32.ReadFile.restype = wintypes.BOOL
            k32.WriteFile.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD), ctypes.c_void_p]
            k32.WriteFile.restype = wintypes.BOOL
            k32.DisconnectNamedPipe.argtypes = [wintypes.HANDLE]
            k32.DisconnectNamedPipe.restype = wintypes.BOOL
            k32.CloseHandle.argtypes = [wintypes.HANDLE]
            k32.CloseHandle.restype = wintypes.BOOL

            pipe_name = f"yukiori-py-d1d2-{uuid.uuid4().hex}"
            full_name = f"\\\\.\\pipe\\{pipe_name}"
            server_h = k32.CreateNamedPipeW(full_name, 0x00000003, 0x00000000, 1, 4096, 4096, 0, None)
            self.assertNotEqual(NamedPipeTransport._INVALID_HANDLE_VALUE, server_h)

            server_ready = threading.Event()
            server_done = threading.Event()
            received_on_server: list[bytes] = []

            def _pipe_server() -> None:
                try:
                    k32.ConnectNamedPipe(server_h, None)
                    buf = ctypes.create_string_buffer(256)
                    n = wintypes.DWORD(0)
                    if k32.ReadFile(server_h, buf, 256, ctypes.byref(n), None):
                        received_on_server.append(buf.raw[: n.value])
                        reply = b'{"echo":true}\n'
                        w = wintypes.DWORD(0)
                        k32.WriteFile(server_h, reply, len(reply), ctypes.byref(w), None)
                    server_ready.set()
                    server_done.wait(timeout=5.0)
                finally:
                    k32.DisconnectNamedPipe(server_h)
                    k32.CloseHandle(server_h)

            srv_th = threading.Thread(target=_pipe_server, daemon=True)
            srv_th.start()
            pipe_client = NamedPipeTransport(pipe_name, connect_timeout_ms=3000)
            try:
                pipe_client.write_line(b'{"hello":1}')
                line = pipe_client.read_line()
                self.assertEqual(b'{"echo":true}', line)
                self.assertTrue(server_ready.wait(timeout=3.0))
                self.assertEqual([b'{"hello":1}\n'], received_on_server)

                # Start blocking read on background thread, then close pipe_client from main thread.
                read_result: list[bytes | None] = []
                read_th = threading.Thread(target=lambda: read_result.append(pipe_client.read_line()), daemon=True)
                read_th.start()
                time.sleep(0.05)
                pipe_client.close()
                read_th.join(timeout=3.0)
                self.assertFalse(read_th.is_alive())
                self.assertEqual([None], read_result)
            finally:
                pipe_client.close()
                server_done.set()
                srv_th.join(timeout=3.0)

    def test_read_loop_exit_clears_connection_state_and_generation_isolates_late_reader(self) -> None:
        """E-1: _read_loop exit marks disconnected immediately and late old reader never corrupts new conn."""
        # Part 1: Peer closes while idle -> is_connected becomes False and ping fails fast (not 30s timeout).
        server = _InMemoryMockIpcServer(token="e1-token", granted_scopes=("scene.read",))
        try:
            with YukioriCommandClient(server.connect_client(), request_timeout=30.0) as client:
                client.connect("e1-token")
                self.assertTrue(client.is_connected)
                server.close()

                deadline = time.monotonic() + 3.0
                while client.is_connected and time.monotonic() < deadline:
                    time.sleep(0.01)

                self.assertFalse(client.is_connected)
                self.assertIsNone(client.session_info)

                t0 = time.monotonic()
                with self.assertRaises(YukioriTransportError) as ctx:
                    client.ping()
                elapsed = time.monotonic() - t0
                self.assertEqual(ERROR_TRANSPORT_CLOSED, ctx.exception.code)
                self.assertLess(elapsed, 2.0)
        finally:
            server.close()

        # Part 2: Delayed exit of old _read_loop(conn_id=1) must not disturb active conn_id=2.
        release_old_read = threading.Event()
        old_read_entered = threading.Event()

        class _DelayedExitTransport(Transport):
            def read_line(self, max_bytes: int = 1024) -> bytes | None:
                old_read_entered.set()
                release_old_read.wait(timeout=5.0)
                return None

            def write_line(self, data: bytes, max_bytes: int = 1024) -> None:
                pass

            def close(self) -> None:
                pass

        server2 = _InMemoryMockIpcServer(token="e1-gen", granted_scopes=("scene.read", "scene.write"))
        try:
            with YukioriCommandClient(transport_factory=server2.connect_client) as client2:
                client2.connect("e1-gen")
                with client2.subscribe_events() as sub2:
                    # Spawn a synthetic stale reader belonging to an older conn_id=0 that exits now.
                    stale_t = _DelayedExitTransport()
                    stale_thread = threading.Thread(target=client2._read_loop, args=(stale_t, 999999), daemon=True)
                    stale_thread.start()
                    self.assertTrue(old_read_entered.wait(timeout=2.0))
                    release_old_read.set()
                    stale_thread.join(timeout=2.0)

                    # Active connection & subscription remain completely healthy!
                    self.assertTrue(client2.is_connected)
                    ping = client2.ping()
                    self.assertEqual("doc-py-1", ping.document_id)
                    server2.push_raw_event_frame(
                        {
                            "type": FRAME_TYPE_EVENT,
                            "subscriptionId": sub2.subscription_id,
                            "kind": EVENT_KIND_EVENT,
                            "event": {
                                "sequence": 1,
                                "commandId": "still-alive",
                                "commandName": "scene.op",
                                "documentId": "doc-py-1",
                                "revision": 1,
                                "mutationKind": "Apply",
                                "payload": {},
                                "occurredAtUtc": "2026-12-19T00:00:00Z",
                            },
                        }
                    )
                    note = sub2.get(timeout=2.0)
                    self.assertIsNotNone(note)
                    self.assertEqual(1, note.event.sequence)  # type: ignore[union-attr]
        finally:
            server2.close()

    def test_concurrent_reconnect_epoch_guard_connect_cleanup_and_non_transport_retryable_does_not_reconnect(self) -> None:
        """E-2: Concurrent reconnect shares single new conn; bad handshake cleans up; non-transport retryable preserves conn."""
        # Part 1: Handshake failure closes created transport and leaves client disconnected; retry connect works.
        created_transports: list[StreamTransport] = []
        server = _InMemoryMockIpcServer(token="e2-secret", granted_scopes=("scene.write",))
        try:
            def _factory() -> StreamTransport:
                t = server.connect_client()
                created_transports.append(t)
                return t

            with YukioriCommandClient(transport_factory=_factory, max_idempotent_retry_attempts=2) as client:
                with self.assertRaises(YukioriCommandError) as bad_auth:
                    client.connect("wrong-secret")
                self.assertEqual(ERROR_UNAUTHORIZED, bad_auth.exception.code)
                self.assertFalse(client.is_connected)
                self.assertTrue(created_transports[0]._closed)

                # Second connect succeeds cleanly with no leaked reader thread.
                info = client.connect("e2-secret")
                self.assertTrue(client.is_connected)
                self.assertEqual("py-test-caller", info.caller_id)
        finally:
            server.close()

        # Part 2: Wire-level retryable non-transport YukioriCommandError does NOT tear down healthy connection.
        c_t, s_t = _create_in_memory_pair()
        factory_count = 0

        def _server_non_transport_retryable() -> None:
            try:
                # hello
                req = decode_ndjson_frame(s_t.read_line() or b"")
                _InMemoryMockIpcServer._send_ok(
                    s_t,
                    req["id"],
                    {
                        "sessionId": "s-e2",
                        "protocolVersion": PROTOCOL_VERSION,
                        "callerId": "c-e2",
                        "grantedScopes": ["scene.write"],
                        "documentId": "doc-e2",
                        "revision": 0,
                        "latestEventSequence": 0,
                    },
                )
                # submit -> wire error with retryable=True (non-transport business error)
                req2 = decode_ndjson_frame(s_t.read_line() or b"")
                frame = {
                    "type": FRAME_TYPE_RESPONSE,
                    "id": req2["id"],
                    "ok": False,
                    "error": {"code": ERROR_REVISION_CONFLICT, "message": "Busy", "retryable": True},
                }
                s_t.write_line(encode_ndjson_frame(frame))
                # ping -> proves connection stayed open and healthy!
                req3 = decode_ndjson_frame(s_t.read_line() or b"")
                _InMemoryMockIpcServer._send_ok(
                    s_t,
                    req3["id"],
                    {"serverTimeUtc": "2026-12-19T00:00:00Z", "documentId": "doc-e2", "revision": 0, "latestEventSequence": 0},
                )
            except Exception:
                pass

        th = threading.Thread(target=_server_non_transport_retryable, daemon=True)
        th.start()

        def _single_factory() -> Transport:
            nonlocal factory_count
            factory_count += 1
            return c_t

        with YukioriCommandClient(transport_factory=_single_factory, max_idempotent_retry_attempts=2) as client_nt:
            client_nt.connect("tok")
            with self.assertRaises(YukioriCommandError) as ctx_nt:
                client_nt.submit("scene.op", {})
            self.assertEqual(ERROR_REVISION_CONFLICT, ctx_nt.exception.code)
            self.assertTrue(client_nt.is_connected)
            self.assertEqual(1, factory_count)
            self.assertEqual("doc-e2", client_nt.ping().document_id)
        th.join(timeout=2.0)
        s_t.close()

        # Part 3: Concurrent reconnect epoch guard + transient reconnect failure within retry budget.
        srv3 = _InMemoryMockIpcServer(token="e2-conc", granted_scopes=("scene.write",), drop_on_first_submit=False)
        factory_calls = 0
        fail_once_on_reconnect = True
        first_server_transports: list[StreamTransport] = []

        class _DropAfterTwoServer:
            def __init__(self) -> None:
                self.session_idx = 0

            def connect(self) -> StreamTransport:
                nonlocal factory_calls, fail_once_on_reconnect
                factory_calls += 1
                if factory_calls == 2 and fail_once_on_reconnect:
                    fail_once_on_reconnect = False
                    raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Transient reconnect refusal", retryable=True)
                t = srv3.connect_client()
                if factory_calls == 1:
                    first_server_transports.append(t)
                return t

        wrapper = _DropAfterTwoServer()
        try:
            with YukioriCommandClient(transport_factory=wrapper.connect, max_idempotent_retry_attempts=3) as client3:
                client3.connect("e2-conc")
                # Force disconnect on connection #1 before launching 2 concurrent submits.
                first_server_transports[0].close()
                deadline = time.monotonic() + 2.0
                while client3.is_connected and time.monotonic() < deadline:
                    time.sleep(0.01)

                results: list[Any] = []
                errors: list[Exception] = []
                b = threading.Barrier(2)

                def _worker(idx: int) -> None:
                    try:
                        b.wait()
                        results.append(client3.submit("scene.conc", {"idx": idx}, command_id=f"e2-conc-{idx}"))
                    except Exception as exc:
                        errors.append(exc)

                t1 = threading.Thread(target=_worker, args=(1,))
                t2 = threading.Thread(target=_worker, args=(2,))
                t1.start()
                t2.start()
                t1.join(timeout=5.0)
                t2.join(timeout=5.0)

                self.assertEqual([], errors)
                self.assertEqual(2, len(results))
                self.assertTrue(all(r.succeeded for r in results))
                # 1 initial + 1 transient failed reconnect + 1 shared successful reconnect = 3 (no extra storm!).
                self.assertEqual(3, factory_calls)
        finally:
            srv3.close()

    def test_event_subscription_full_queue_concurrent_push_and_complete_never_hangs_consumer(self) -> None:
        """E-3: Full queue (capacity=1) under concurrent _push_event/_complete always delivers None sentinel."""
        class _DummyClient:
            def _unsubscribe_internal(self, sub_id: str) -> None:
                pass

        for round_idx in range(15):
            sub = EventSubscription(
                _DummyClient(),  # type: ignore[arg-type]
                f"sub-e3-{round_idx}",
                False,
                0,
                0,
                (),
                filter_late_revisions=False,
                buffer_capacity=1,
            )
            stop_push = threading.Event()

            def _flood() -> None:
                seq = 1
                while not stop_push.is_set() and seq <= 500:
                    sub._push_event(
                        CommandEvent(
                            sequence=seq,
                            command_id=f"c-{seq}",
                            command_name="scene.op",
                            document_id="doc-e3",
                            revision=seq,
                            mutation_kind="Apply",
                            payload={},
                            occurred_at_utc="2026-12-19T00:00:00Z",
                        )
                    )
                    seq += 1

            consumed = threading.Event()

            def _consume() -> None:
                for _ in sub:
                    pass
                consumed.set()

            p_th = threading.Thread(target=_flood, daemon=True)
            c_th = threading.Thread(target=_consume, daemon=True)
            p_th.start()
            c_th.start()
            time.sleep(0.002)
            sub._complete()
            stop_push.set()
            p_th.join(timeout=2.0)
            c_th.join(timeout=2.0)
            self.assertTrue(consumed.is_set(), f"Consumer hung on round {round_idx}")
            # Subsequent get() after close must return None immediately without blocking.
            self.assertIsNone(sub.get(timeout=0.5))

    def test_subscribe_events_receives_immediate_first_event_and_resync_without_race_loss(self) -> None:
        """E-4: Immediate live event and resync_required written back-to-back after subscribe response are never lost."""
        for round_idx in range(10):
            client_t, server_t = _create_in_memory_pair()
            sub_id = f"sub-e4-{round_idx}"

            def _burst_server() -> None:
                try:
                    req = decode_ndjson_frame(server_t.read_line() or b"")
                    _InMemoryMockIpcServer._send_ok(
                        server_t,
                        req["id"],
                        {
                            "sessionId": f"s-e4-{round_idx}",
                            "protocolVersion": PROTOCOL_VERSION,
                            "callerId": "c-e4",
                            "grantedScopes": ["scene.read"],
                            "documentId": "doc-e4",
                            "revision": 0,
                            "latestEventSequence": 0,
                        },
                    )
                    sub_req = decode_ndjson_frame(server_t.read_line() or b"")
                    _InMemoryMockIpcServer._send_ok(
                        server_t,
                        sub_req["id"],
                        {
                            "subscriptionId": sub_id,
                            "snapshotResyncRequired": False,
                            "latestSequence": 0,
                            "oldestRetainedSequence": 0,
                            "replayedEvents": [],
                        },
                    )
                    # Push first live event + resync_required immediately with zero delay.
                    server_t.write_line(
                        encode_ndjson_frame(
                            {
                                "type": FRAME_TYPE_EVENT,
                                "subscriptionId": sub_id,
                                "kind": EVENT_KIND_EVENT,
                                "event": {
                                    "sequence": 1,
                                    "commandId": "c-first",
                                    "commandName": "scene.op",
                                    "documentId": "doc-e4",
                                    "revision": 1,
                                    "mutationKind": "Apply",
                                    "payload": {},
                                    "occurredAtUtc": "2026-12-19T00:00:00Z",
                                },
                            }
                        )
                    )
                    server_t.write_line(
                        encode_ndjson_frame(
                            {
                                "type": FRAME_TYPE_EVENT,
                                "subscriptionId": sub_id,
                                "kind": EVENT_KIND_RESYNC_REQUIRED,
                                "resyncReason": "Immediate overflow",
                                "latestSequence": 2,
                                "oldestRetainedSequence": 2,
                            }
                        )
                    )
                    # Handle subsequent unsubscribe request cleanly so sub.close() returns immediately.
                    unsub_line = server_t.read_line()
                    if unsub_line is not None:
                        unsub_req = decode_ndjson_frame(unsub_line)
                        _InMemoryMockIpcServer._send_ok(
                            server_t,
                            unsub_req["id"],
                            {"subscriptionId": sub_id, "removed": True},
                        )
                except Exception:
                    pass

            th = threading.Thread(target=_burst_server, daemon=True)
            th.start()
            try:
                with YukioriCommandClient(client_t) as client:
                    client.connect("tok")
                    with client.subscribe_events() as sub:
                        n1 = sub.get(timeout=2.0)
                        n2 = sub.get(timeout=2.0)
                        self.assertIsNotNone(n1)
                        self.assertFalse(n1.is_resync_required)  # type: ignore[union-attr]
                        self.assertEqual(1, n1.event.sequence)  # type: ignore[union-attr]
                        self.assertIsNotNone(n2)
                        self.assertTrue(n2.is_resync_required)  # type: ignore[union-attr]
                        self.assertEqual(2, n2.latest_sequence)  # type: ignore[union-attr]
            finally:
                server_t.close()
                th.join(timeout=2.0)

    def test_submit_late_old_document_receipt_does_not_rollback_revision_guard(self) -> None:
        """E-5: A late receipt carrying an older document_id must NOT reset client.revision_guard."""
        client_t, server_t = _create_in_memory_pair()

        def _doc_switch_server() -> None:
            try:
                req = decode_ndjson_frame(server_t.read_line() or b"")
                _InMemoryMockIpcServer._send_ok(
                    server_t,
                    req["id"],
                    {
                        "sessionId": "s-e5",
                        "protocolVersion": PROTOCOL_VERSION,
                        "callerId": "c-e5",
                        "grantedScopes": ["scene.write"],
                        "documentId": "doc-A",
                        "revision": 5,
                        "latestEventSequence": 0,
                    },
                )
                # 1. Explicit scene.new -> switches document to doc-B@0
                req_new = decode_ndjson_frame(server_t.read_line() or b"")
                _InMemoryMockIpcServer._send_ok(
                    server_t,
                    req_new["id"],
                    {
                        "protocolVersion": PROTOCOL_VERSION,
                        "commandId": req_new["body"]["commandId"],
                        "succeeded": True,
                        "documentId": "doc-B",
                        "revision": 0,
                        "replayedFromLedger": False,
                        "completedAtUtc": "2026-12-19T00:00:00Z",
                    },
                )
                # 2. Late/stale receipt from non-scene.new command returning old doc-A@5
                req_late = decode_ndjson_frame(server_t.read_line() or b"")
                _InMemoryMockIpcServer._send_ok(
                    server_t,
                    req_late["id"],
                    {
                        "protocolVersion": PROTOCOL_VERSION,
                        "commandId": req_late["body"]["commandId"],
                        "succeeded": True,
                        "documentId": "doc-A",
                        "revision": 5,
                        "replayedFromLedger": False,
                        "completedAtUtc": "2026-12-19T00:00:00Z",
                    },
                )
            except Exception:
                pass

        th = threading.Thread(target=_doc_switch_server, daemon=True)
        th.start()
        try:
            with YukioriCommandClient(client_t) as client:
                client.connect("tok")
                self.assertEqual(ProjectRevision("doc-A", 5), client.revision_guard.last_applied)

                r_new = client.new_scene()
                self.assertTrue(r_new.succeeded)
                self.assertEqual(ProjectRevision("doc-B", 0), client.revision_guard.last_applied)

                # Late old-document receipt must NOT roll revision_guard back to doc-A@5!
                r_late = client.submit("scene.settings.update", {"width": 1280})
                self.assertTrue(r_late.succeeded)
                self.assertEqual(ProjectRevision("doc-B", 0), client.revision_guard.last_applied)
        finally:
            server_t.close()
            th.join(timeout=2.0)

    def test_injected_transport_repeated_or_concurrent_connect_fails_fast_without_dual_readers(self) -> None:
        """R2-B4 (E-2): Single injected transport rejects repeat/concurrent connect() immediately without dual readers."""

        class _ConcurrencyCheckingTransport(Transport):
            def __init__(self, inner: Transport) -> None:
                self._inner = inner
                self._lock = threading.Lock()
                self._active_reads = 0
                self.max_concurrent_reads = 0

            def read_line(self, max_bytes: int = 1024 * 1024) -> bytes | None:
                with self._lock:
                    self._active_reads += 1
                    if self._active_reads > self.max_concurrent_reads:
                        self.max_concurrent_reads = self._active_reads
                try:
                    return self._inner.read_line(max_bytes)
                finally:
                    with self._lock:
                        self._active_reads -= 1

            def write_line(self, data: bytes, max_bytes: int = 1024 * 1024) -> None:
                self._inner.write_line(data, max_bytes)

            def close(self) -> None:
                self._inner.close()

        # Part 1: Sequential repeat connect() on an active injected transport fails fast with retryable=False.
        server1 = _InMemoryMockIpcServer(token="r2b4-tok", granted_scopes=("scene.read",))
        try:
            checked1 = _ConcurrencyCheckingTransport(server1.connect_client())
            with YukioriCommandClient(transport=checked1) as client1:
                info1 = client1.connect("r2b4-tok")
                self.assertTrue(client1.is_connected)
                self.assertEqual("doc-py-1", info1.document_id)

                t0 = time.monotonic()
                with self.assertRaises(YukioriTransportError) as ctx1:
                    client1.connect("r2b4-tok")
                elapsed1 = time.monotonic() - t0

                self.assertEqual(ERROR_TRANSPORT_CLOSED, ctx1.exception.code)
                self.assertFalse(ctx1.exception.retryable)
                # Must NOT wait 2.0s in reader.join(timeout=2.0).
                self.assertLess(elapsed1, 1.0)
                self.assertEqual(1, checked1.max_concurrent_reads)
                # Existing healthy connection stays intact.
                self.assertTrue(client1.is_connected)
                self.assertEqual("doc-py-1", client1.ping().document_id)
        finally:
            server1.close()

        # Part 2: Concurrent connect() from two threads on a single injected transport allows strictly one winner.
        server2 = _InMemoryMockIpcServer(token="r2b4-conc", granted_scopes=("scene.read",))
        try:
            checked2 = _ConcurrencyCheckingTransport(server2.connect_client())
            with YukioriCommandClient(transport=checked2) as client2:
                barrier = threading.Barrier(2)
                successes: list[Any] = []
                failures: list[Exception] = []
                out_lock = threading.Lock()

                def _try_connect() -> None:
                    barrier.wait()
                    try:
                        res = client2.connect("r2b4-conc")
                        with out_lock:
                            successes.append(res)
                    except Exception as exc:
                        with out_lock:
                            failures.append(exc)

                t0 = time.monotonic()
                th1 = threading.Thread(target=_try_connect)
                th2 = threading.Thread(target=_try_connect)
                th1.start()
                th2.start()
                th1.join(timeout=5.0)
                th2.join(timeout=5.0)
                elapsed2 = time.monotonic() - t0

                self.assertEqual(1, len(successes))
                self.assertEqual(1, len(failures))
                self.assertIsInstance(failures[0], YukioriTransportError)
                err2 = failures[0]
                assert isinstance(err2, YukioriTransportError)
                self.assertEqual(ERROR_TRANSPORT_CLOSED, err2.code)
                self.assertFalse(err2.retryable)
                self.assertLess(elapsed2, 1.0)
                self.assertEqual(1, checked2.max_concurrent_reads)
                self.assertEqual("doc-py-1", client2.ping().document_id)
        finally:
            server2.close()

        # Part 3: Consumed injected transport (after failed handshake) also rejects second connect() immediately.
        server3 = _InMemoryMockIpcServer(token="r2b4-good", granted_scopes=("scene.read",))
        try:
            checked3 = _ConcurrencyCheckingTransport(server3.connect_client())
            with YukioriCommandClient(transport=checked3) as client3:
                with self.assertRaises(YukioriCommandError) as auth_ctx:
                    client3.connect("r2b4-bad")
                self.assertEqual(ERROR_UNAUTHORIZED, auth_ctx.exception.code)

                with self.assertRaises(YukioriTransportError) as reuse_ctx:
                    client3.connect("r2b4-good")
                self.assertEqual(ERROR_TRANSPORT_CLOSED, reuse_ctx.exception.code)
                self.assertFalse(reuse_ctx.exception.retryable)
                self.assertLessEqual(checked3.max_concurrent_reads, 1)
        finally:
            server3.close()

        # Part 4: transport_factory mode cleanly closes old transport and joins old reader on repeat connect().
        server4 = _InMemoryMockIpcServer(token="r2b4-factory", granted_scopes=("scene.read",))
        created4: list[StreamTransport] = []
        try:
            def _factory4() -> StreamTransport:
                t = server4.connect_client()
                created4.append(t)
                return t

            with YukioriCommandClient(transport_factory=_factory4) as client4:
                client4.connect("r2b4-factory")
                first_reader = client4._reader_thread
                self.assertIsNotNone(first_reader)

                client4.connect("r2b4-factory")
                self.assertEqual(2, len(created4))
                self.assertTrue(created4[0]._closed)
                assert first_reader is not None
                self.assertFalse(first_reader.is_alive())
                self.assertTrue(client4.is_connected)
                self.assertEqual("doc-py-1", client4.ping().document_id)
        finally:
            server4.close()

    def test_submit_during_in_progress_reconnect_hello_reuses_new_conn_without_tearing_it_down(self) -> None:
        """R3-B1: Concurrent submit() during another caller's reconnect hello passes 0 and reuses the new conn."""
        second_hello_in_flight = threading.Event()
        release_second_hello = threading.Event()
        caller_b_entered_reconnect = threading.Event()

        class _HoldSecondHelloTransport(Transport):
            def __init__(self, inner: StreamTransport) -> None:
                self._inner = inner
                self._held = False

            def read_line(self, max_bytes: int = 1024 * 1024) -> bytes | None:
                line = self._inner.read_line(max_bytes)
                if line is not None and not self._held and b'"sessionId"' in line:
                    self._held = True
                    second_hello_in_flight.set()
                    release_second_hello.wait(timeout=5.0)
                return line

            def write_line(self, data: bytes, max_bytes: int = 1024 * 1024) -> None:
                self._inner.write_line(data, max_bytes)

            def close(self) -> None:
                release_second_hello.set()
                self._inner.close()

        server = _InMemoryMockIpcServer(token="r3b1-tok", granted_scopes=("scene.write", "scene.read"))
        created_transports: list[StreamTransport] = []
        factory_calls = 0

        def _factory() -> Transport:
            nonlocal factory_calls
            factory_calls += 1
            raw = server.connect_client()
            created_transports.append(raw)
            if factory_calls == 2:
                return _HoldSecondHelloTransport(raw)
            return raw

        try:
            with YukioriCommandClient(transport_factory=_factory, max_idempotent_retry_attempts=1) as client:
                client.connect("r3b1-tok")
                self.assertEqual(1, factory_calls)

                # Force idle disconnect on conn #1 so Caller A triggers reconnect to conn #2.
                created_transports[0].close()
                deadline = time.monotonic() + 2.0
                while client.is_connected and time.monotonic() < deadline:
                    time.sleep(0.01)
                self.assertFalse(client.is_connected)

                seen_reconnect_args: list[int] = []
                out_lock = threading.Lock()
                orig_reconnect = client._reconnect

                def _reconnect_spy(failed_conn_id: int) -> None:
                    with out_lock:
                        seen_reconnect_args.append(failed_conn_id)
                        if len(seen_reconnect_args) >= 2:
                            caller_b_entered_reconnect.set()
                    orig_reconnect(failed_conn_id)

                results: list[Any] = []
                errors: list[Exception] = []

                def _run_submit(cmd_name: str, cmd_id: str) -> None:
                    try:
                        receipt = client.submit(cmd_name, {"cmd": cmd_id}, command_id=cmd_id)
                        with out_lock:
                            results.append(receipt)
                    except Exception as exc:
                        with out_lock:
                            errors.append(exc)

                with mock.patch.object(client, "_reconnect", side_effect=_reconnect_spy):
                    th_a = threading.Thread(target=_run_submit, args=("scene.r3b1_a", "r3b1-a"))
                    th_a.start()
                    self.assertTrue(second_hello_in_flight.wait(timeout=5.0))

                    # Verify conn #2 is in-flight (active_conn_id == 2, session_info still None).
                    with client._state_lock:
                        self.assertEqual(2, client._active_conn_id)
                        self.assertIsNone(client._session_info)

                    # Caller B arrives during conn #2's hello handshake and parks on _reconnect_lock.
                    th_b = threading.Thread(target=_run_submit, args=("scene.r3b1_b", "r3b1-b"))
                    th_b.start()
                    self.assertTrue(caller_b_entered_reconnect.wait(timeout=5.0))
                    self.assertTrue(th_b.is_alive())

                    # Allow conn #2 hello to complete; both callers must share conn #2 with zero teardown.
                    release_second_hello.set()
                    th_a.join(timeout=5.0)
                    th_b.join(timeout=5.0)

                self.assertFalse(th_a.is_alive())
                self.assertFalse(th_b.is_alive())
                self.assertEqual([], errors)
                self.assertEqual(2, len(results))
                self.assertTrue(all(r.succeeded for r in results))
                self.assertEqual([0, 0], seen_reconnect_args)
                self.assertEqual(2, factory_calls)
                self.assertFalse(created_transports[1]._closed)
                self.assertTrue(client.is_connected)
                self.assertEqual("doc-py-1", client.ping().document_id)
                self.assertEqual(2, len(server.executed_commands))
        finally:
            release_second_hello.set()
            server.close()


if __name__ == "__main__":
    unittest.main()
