# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Official pure-stdlib Python 3.10+ client SDK for Yukiori Wire Protocol v1.0."""

from __future__ import annotations

from collections.abc import Callable, Iterator, Mapping, Sequence
import queue
import threading
import uuid
from typing import Any

from .errors import (
    ERROR_HANDSHAKE_REQUIRED,
    ERROR_SNAPSHOT_RESYNC_REQUIRED,
    ERROR_PROTOCOL_ERROR,
    ERROR_TIMEOUT,
    ERROR_TRANSPORT_CLOSED,
    YukioriCommandError,
    YukioriProtocolError,
    YukioriTransportError,
)
from .protocol import (
    CommandErrorInfo,
    CommandEvent,
    CommandReceipt,
    DEFAULT_MAX_FRAME_BYTES,
    EVENT_KIND_EVENT,
    EVENT_KIND_RESYNC_REQUIRED,
    EventNotification,
    EventReplayPage,
    FRAME_TYPE_EVENT,
    FRAME_TYPE_REQUEST,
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
    PingResponse,
    ProjectRevision,
    ReceiptLookupResult,
    SessionInfo,
    decode_ndjson_frame,
    encode_ndjson_frame,
)
from .transport import Transport


class _PendingRequest:
    def __init__(
        self,
        conn_id: int,
        on_response_sync: Callable[[dict[str, Any], int], None] | None = None,
    ) -> None:
        self.conn_id = conn_id
        self.on_response_sync = on_response_sync
        self.event = threading.Event()
        self.response: dict[str, Any] | None = None
        self.error: Exception | None = None

    def set_response(self, response: dict[str, Any]) -> None:
        self.response = response
        self.event.set()

    def set_error(self, error: Exception) -> None:
        self.error = error
        self.event.set()


class EventSubscription:
    """Client-side event subscription handle with optional built-in LateResponseGuard filtering."""

    def __init__(
        self,
        client: YukioriCommandClient,
        subscription_id: str,
        snapshot_resync_required: bool,
        latest_sequence: int,
        oldest_retained_sequence: int,
        replayed_events: tuple[CommandEvent, ...],
        *,
        filter_late_revisions: bool = True,
        buffer_capacity: int = 128,
        conn_id: int = 0,
    ) -> None:
        self._client = client
        self._conn_id = conn_id
        self.subscription_id = subscription_id
        self.snapshot_resync_required = snapshot_resync_required
        self.latest_sequence = latest_sequence
        self.oldest_retained_sequence = oldest_retained_sequence
        self.replayed_events = replayed_events
        self._filter_late_revisions = filter_late_revisions
        self._guard = LateResponseGuard()
        self._queue: queue.Queue[EventNotification | None] = queue.Queue(maxsize=max(1, buffer_capacity))
        self._last_accepted_sequence = 0
        self._dropped_late_or_duplicate_count = 0
        self._lock = threading.Lock()
        self._closed = False
        self._sentinel_seen = False

        for evt in replayed_events:
            if evt.sequence > self._last_accepted_sequence:
                self._last_accepted_sequence = evt.sequence
            if evt.mutation_kind == "SwitchDocument":
                self._guard.reset_for_document(evt.document_id, evt.revision)
            else:
                self._guard.try_accept(ProjectRevision(evt.document_id, evt.revision), allow_equal_revision=True)

    @property
    def dropped_late_or_duplicate_count(self) -> int:
        with self._lock:
            return self._dropped_late_or_duplicate_count

    def _enqueue_item_locked(self, item: EventNotification | None) -> None:
        """Enqueues an item while holding ``self._lock`` so sentinel ordering cannot race."""
        try:
            self._queue.put_nowait(item)
        except queue.Full:
            # A closing subscription must not evict the final resync notification.
            # A nonempty queue already wakes the reader, which checks _closed on drain.
            if item is None:
                return
            try:
                self._queue.get_nowait()
            except queue.Empty:
                pass
            if item.event is not None:
                item = EventNotification(
                    subscription_id=self.subscription_id,
                    is_resync_required=True,
                    event=None,
                    resync_reason="Client event buffer overflow. Resync from snapshot.",
                    latest_sequence=item.event.sequence,
                )
            self._queue.put_nowait(item)

    def _push_event(self, evt: CommandEvent) -> None:
        with self._lock:
            if self._closed:
                return
            if self._filter_late_revisions:
                if evt.sequence <= self._last_accepted_sequence:
                    self._dropped_late_or_duplicate_count += 1
                    return
                if evt.mutation_kind == "SwitchDocument":
                    self._guard.reset_for_document(evt.document_id, evt.revision)
                else:
                    decision = self._guard.try_accept(
                        ProjectRevision(evt.document_id, evt.revision),
                        allow_equal_revision=True,
                    )
                    if decision != LateResponseDecision.ACCEPTED:
                        self._dropped_late_or_duplicate_count += 1
                        return
                self._last_accepted_sequence = evt.sequence

            self._enqueue_item_locked(
                EventNotification(subscription_id=self.subscription_id, is_resync_required=False, event=evt)
            )

    def _push_resync(
        self,
        reason: str,
        latest_sequence: int | None,
        oldest_retained_sequence: int | None,
    ) -> None:
        with self._lock:
            if self._closed:
                return
            self._enqueue_item_locked(
                EventNotification(
                    subscription_id=self.subscription_id,
                    is_resync_required=True,
                    event=None,
                    resync_reason=reason,
                    latest_sequence=latest_sequence,
                    oldest_retained_sequence=oldest_retained_sequence,
                )
            )

    def _complete(self) -> bool:
        with self._lock:
            if self._closed:
                return False
            self._closed = True
            self._enqueue_item_locked(None)
            return True

    def get(self, timeout: float | None = None) -> EventNotification | None:
        """Blocks until the next live notification arrives, or returns None once the subscription closes."""
        with self._lock:
            if self._sentinel_seen or (self._closed and self._queue.empty()):
                return None
        try:
            item = self._queue.get(timeout=timeout)
        except queue.Empty as exc:
            raise YukioriTransportError(
                ERROR_TIMEOUT,
                "Timed out waiting for next event notification.",
                retryable=True,
            ) from exc
        if item is None:
            with self._lock:
                self._sentinel_seen = True
            return None
        return item

    def __iter__(self) -> Iterator[EventNotification]:
        while True:
            item = self.get(timeout=None)
            if item is None:
                return
            yield item

    def close(self) -> None:
        if not self._complete():
            return
        self._client._unsubscribe_internal(self.subscription_id)

    def __enter__(self) -> EventSubscription:
        return self

    def __exit__(self, exc_type: Any, exc: Any, tb: Any) -> None:
        self.close()


class YukioriCommandClient:
    """Thread-safe pure-stdlib Python 3.10+ client for Yukiori Wire Protocol v1.0.

    Supports context manager (``with``), correlated request/response over a dedicated
    reader thread, idempotent retries reusing the same ``command_id``, built-in
    ``LateResponseGuard`` filtering, and typed helper methods for all 6 host domains.
    """

    def __init__(
        self,
        transport: Transport | None = None,
        *,
        transport_factory: Callable[[], Transport] | None = None,
        client_name: str = "yukiori-python-sdk",
        client_version: str = "1.0.0",
        max_frame_bytes: int = DEFAULT_MAX_FRAME_BYTES,
        request_timeout: float = 30.0,
        max_idempotent_retry_attempts: int = 0,
        event_buffer_capacity: int = 128,
    ) -> None:
        if transport is None and transport_factory is None:
            raise ValueError("Either transport or transport_factory must be provided.")
        if transport is not None and transport_factory is not None:
            raise ValueError("Specify either transport or transport_factory, not both.")
        if max_frame_bytes < 256:
            raise ValueError("max_frame_bytes must be at least 256.")
        if request_timeout <= 0:
            raise ValueError("request_timeout must be positive.")
        if max_idempotent_retry_attempts < 0:
            raise ValueError("max_idempotent_retry_attempts cannot be negative.")

        self._injected_transport: Transport | None = transport
        self._transport: Transport | None = None
        self._transport_factory = transport_factory
        self._client_name = client_name
        self._client_version = client_version
        self._max_frame_bytes = max_frame_bytes
        self._request_timeout = request_timeout
        self._max_idempotent_retry_attempts = max_idempotent_retry_attempts
        self._event_buffer_capacity = event_buffer_capacity

        self._state_lock = threading.Lock()
        self._reconnect_lock = threading.Lock()
        self._write_lock = threading.Lock()
        self._revision_lock = threading.Lock()
        self._pending: dict[str, _PendingRequest] = {}
        self._subscriptions: dict[str, EventSubscription] = {}
        self._reader_thread: threading.Thread | None = None
        self._connection_id = 0
        self._active_conn_id = 0
        self._last_disconnect_error: Exception | None = None
        self._next_request_id = 0
        self._session_token: str | None = None
        self._session_info: SessionInfo | None = None
        self._closed = False
        self.revision_guard = LateResponseGuard()
        self._head_conn_id = 0
        self._head_sequence = 0
        self._recovery_window: str | None = None

    def __repr__(self) -> str:
        return (
            f"YukioriCommandClient(client_name={self._client_name!r}, "
            f"connected={self.is_connected}, token=[REDACTED])"
        )

    @property
    def session_info(self) -> SessionInfo | None:
        with self._state_lock:
            return self._session_info

    @property
    def is_connected(self) -> bool:
        with self._state_lock:
            return (
                not self._closed
                and self._active_conn_id != 0
                and self._transport is not None
                and self._session_info is not None
            )

    def connect(self, token: str) -> SessionInfo:
        """Connects the underlying transport (if using a factory) and completes ``hello`` handshake."""
        if not token or not token.strip():
            raise ValueError("Session authentication token must not be empty.")
        with self._reconnect_lock:
            with self._state_lock:
                if self._closed:
                    raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client is already closed.", retryable=False)
                self._session_token = token
            return self._connect_and_handshake_locked(token)

    def submit(
        self,
        command_name: str,
        payload: Mapping[str, Any] | None = None,
        *,
        command_id: str | None = None,
        document_id: str | None = None,
        expected_revision: int | None = None,
        requested_scopes: Sequence[str] | None = None,
    ) -> CommandReceipt:
        """Submits a command envelope with automatic UUID generation and optional idempotent retry."""
        with self._state_lock:
            if self._closed:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client is closed.", retryable=False)
        if not command_name or not command_name.strip():
            raise ValueError("command_name must not be empty.")

        effective_command_id = command_id if command_id and command_id.strip() else str(uuid.uuid4())
        body: dict[str, Any] = {
            "commandId": effective_command_id,
            "commandName": command_name,
            "payload": {} if payload is None else dict(payload),
        }
        if document_id is not None:
            body["documentId"] = document_id
        if expected_revision is not None:
            body["expectedRevision"] = expected_revision
        if requested_scopes is not None:
            body["requestedScopes"] = list(requested_scopes)

        with self._revision_lock:
            origin = self.revision_guard.last_applied
            original_window = self._recovery_window

        def observe_response(frame: dict[str, Any], conn_id: int) -> None:
            if not frame.get("ok"):
                return
            raw = frame["body"]
            head = raw.get("currentHead")
            if head is not None:
                self._observe_head(conn_id, ProjectRevision(head["documentId"], head["revision"]),
                                   head["latestEventSequence"], True, head["recoveryWindow"])
            elif raw.get("succeeded") and not raw.get("replayedFromLedger") and raw.get("documentId") is not None:
                self._observe_head(conn_id, ProjectRevision(raw["documentId"], raw["revision"]),
                                   None, command_name == "scene.new")

        max_attempts = (self._max_idempotent_retry_attempts + 1) if self._transport_factory is not None else 1
        last_error: Exception | None = None

        for attempt in range(max_attempts):
            # Keep attempt_conn_id = 0 until an authenticated connection is actually obtained so a
            # concurrent caller arriving during another thread's hello handshake does not pass
            # the in-flight new conn_id to _reconnect() and tear down the healthy new connection.
            attempt_conn_id = 0
            try:
                attempt_conn_id = self._ensure_authenticated()
                if attempt and origin is not None:
                    with self._revision_lock:
                        current = self.revision_guard.last_applied
                        legacy = self._recovery_window is None
                        if legacy != (original_window is None) or (
                            legacy and (not current or origin.document_id != current.document_id)
                        ):
                            raise YukioriCommandError(
                                ERROR_SNAPSHOT_RESYNC_REQUIRED,
                                "Cannot verify the original retry window or document on a legacy connection.",
                            )
                    body["retryDocumentId"] = origin.document_id
                    if original_window is not None:
                        body["retryWindow"] = original_window
                resp = self._send_request(
                    OP_COMMAND_SUBMIT, body, expected_conn_id=attempt_conn_id, on_response_sync=observe_response
                )
                return _parse_receipt(resp)
            except YukioriTransportError as exc:
                if (
                    exc.retryable
                    and exc.code == ERROR_TRANSPORT_CLOSED
                    and self._transport_factory is not None
                    and attempt + 1 < max_attempts
                ):
                    last_error = exc
                    try:
                        self._reconnect(attempt_conn_id)
                    except YukioriTransportError as reconnect_exc:
                        last_error = reconnect_exc
                        if not reconnect_exc.retryable:
                            raise
                    continue
                raise

        if last_error is not None:
            raise last_error
        raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Command submission failed.")

    def get_receipt(self, command_id: str) -> ReceiptLookupResult:
        if not command_id or not command_id.strip():
            raise ValueError("command_id must not be empty.")
        self._ensure_authenticated()
        resp = self._send_request(OP_COMMAND_RECEIPT, {"commandId": command_id})
        receipt_raw = resp.get("receipt")
        return ReceiptLookupResult(
            command_id=str(resp["commandId"]),
            found=bool(resp["found"]),
            pruned=bool(resp["pruned"]),
            status=str(resp["status"]),
            receipt=_parse_receipt(receipt_raw) if isinstance(receipt_raw, dict) else None,
        )

    def replay_events_since(
        self,
        last_seen_sequence: int = 0,
        *,
        max_count: int | None = None,
    ) -> EventReplayPage:
        if last_seen_sequence < 0:
            raise ValueError("last_seen_sequence cannot be negative.")
        self._ensure_authenticated()
        body: dict[str, Any] = {"lastSeenSequence": last_seen_sequence}
        if max_count is not None:
            body["maxCount"] = max_count
        resp = self._send_request(OP_EVENTS_REPLAY, body)
        events = tuple(_parse_event(e) for e in resp.get("events", ()))
        err_raw = resp.get("error")
        return EventReplayPage(
            snapshot_resync_required=bool(resp["snapshotResyncRequired"]),
            latest_sequence=int(resp["latestSequence"]),
            oldest_retained_sequence=int(resp["oldestRetainedSequence"]),
            events=events,
            has_more=bool(resp.get("hasMore", False)),
            error=_parse_error_info(err_raw) if isinstance(err_raw, dict) else None,
        )

    def subscribe_events(
        self,
        *,
        last_seen_sequence: int | None = None,
        filter_late_revisions: bool = True,
    ) -> EventSubscription:
        if last_seen_sequence is not None and last_seen_sequence < 0:
            raise ValueError("last_seen_sequence cannot be negative.")
        self._ensure_authenticated()
        body: dict[str, Any] = {}
        if last_seen_sequence is not None:
            body["lastSeenSequence"] = last_seen_sequence

        created_sub: list[EventSubscription] = []

        def _register_subscription_sync(frame: dict[str, Any], conn_id: int) -> None:
            if not frame.get("ok", False):
                return
            resp_body = frame.get("body")
            if not isinstance(resp_body, dict):
                raise YukioriProtocolError(
                    ERROR_PROTOCOL_ERROR,
                    "IPC response for 'events.subscribe' did not contain an object body.",
                )
            sub_id = str(resp_body["subscriptionId"])
            replayed = tuple(_parse_event(e) for e in resp_body.get("replayedEvents", ()))
            for evt in replayed:
                self._observe_event(conn_id, evt)
            sub = EventSubscription(
                self,
                sub_id,
                bool(resp_body["snapshotResyncRequired"]),
                int(resp_body["latestSequence"]),
                int(resp_body["oldestRetainedSequence"]),
                replayed,
                filter_late_revisions=filter_late_revisions,
                buffer_capacity=self._event_buffer_capacity,
                conn_id=conn_id,
            )
            # Register synchronously on the reader thread BEFORE reading the next frame
            # so immediate live event or resync_required pushes are never lost.
            with self._state_lock:
                if self._active_conn_id == conn_id and not self._closed:
                    self._subscriptions[sub_id] = sub
                else:
                    sub._complete()
            created_sub.append(sub)

        try:
            _ = self._send_request(OP_EVENTS_SUBSCRIBE, body, on_response_sync=_register_subscription_sync)
        except Exception:
            if created_sub:
                created_sub[0].close()
            raise

        if not created_sub:
            raise YukioriProtocolError(
                ERROR_PROTOCOL_ERROR,
                "IPC response for 'events.subscribe' did not register a subscription.",
            )
        return created_sub[0]

    def ping(self) -> PingResponse:
        conn_id = self._ensure_authenticated()

        def observe_ping(frame: dict[str, Any], epoch: int) -> None:
            if frame.get("ok"):
                head = frame["body"]
                self._observe_head(epoch, ProjectRevision(head["documentId"], head["revision"]),
                                   head["latestEventSequence"], True)

        resp = self._send_request(OP_PING, {}, expected_conn_id=conn_id, on_response_sync=observe_ping)
        return PingResponse(
            server_time_utc=str(resp["serverTimeUtc"]),
            document_id=str(resp["documentId"]),
            revision=int(resp["revision"]),
            latest_event_sequence=int(resp["latestEventSequence"]),
        )

    # ==================== 1. Character Domain (7 commands) ====================

    def list_characters(self, **call_opts: Any) -> CommandReceipt:
        return self.submit("character.list", {}, **call_opts)

    def add_character(
        self,
        source_path: str,
        *,
        name: str | None = None,
        role: str | None = None,
        environment_indoor: bool | None = None,
        position: Sequence[float] | None = None,
        rotation: Sequence[float] | None = None,
        scale: float | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            sourcePath=source_path,
            name=name,
            role=role,
            environmentIndoor=environment_indoor,
            position=list(position) if position is not None else None,
            rotation=list(rotation) if rotation is not None else None,
            scale=scale,
        )
        return self.submit("character.add", payload, **call_opts)

    def remove_character(self, object_id: str, **call_opts: Any) -> CommandReceipt:
        return self.submit("character.remove", {"objectId": object_id}, **call_opts)

    def transform_character(
        self,
        object_id: str,
        position: Sequence[float],
        *,
        rotation: Sequence[float] | None = None,
        scale: float | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            objectId=object_id,
            position=list(position),
            rotation=list(rotation) if rotation is not None else None,
            scale=scale,
        )
        return self.submit("character.transform", payload, **call_opts)

    def rename_character(self, object_id: str, name: str, **call_opts: Any) -> CommandReceipt:
        return self.submit("character.rename", {"objectId": object_id, "name": name}, **call_opts)

    def set_character_visibility(self, object_id: str, visible: bool, **call_opts: Any) -> CommandReceipt:
        return self.submit("character.visibility", {"objectId": object_id, "visible": visible}, **call_opts)

    def set_character_purpose(
        self,
        object_id: str,
        role: str,
        *,
        environment_indoor: bool | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(objectId=object_id, role=role, environmentIndoor=environment_indoor)
        return self.submit("character.purpose", payload, **call_opts)

    # ==================== 2. Motion Domain (8 commands) ====================

    def get_motion(self, object_id: str, **call_opts: Any) -> CommandReceipt:
        return self.submit("motion.get", {"objectId": object_id}, **call_opts)

    def seek_motion(
        self,
        frame: float,
        *,
        run_physics_pre_roll: bool | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(frame=frame, runPhysicsPreRoll=run_physics_pre_roll)
        return self.submit("motion.seek", payload, **call_opts)

    def set_bone_keyframes(
        self,
        object_id: str,
        keyframes: Sequence[Mapping[str, Any]],
        **call_opts: Any,
    ) -> CommandReceipt:
        return self.submit("motion.bone.set", {"objectId": object_id, "keyframes": [dict(k) for k in keyframes]}, **call_opts)

    def remove_bone_keyframes(
        self,
        object_id: str,
        bone_name: str,
        frames: Sequence[int],
        **call_opts: Any,
    ) -> CommandReceipt:
        return self.submit(
            "motion.bone.remove",
            {"objectId": object_id, "boneName": bone_name, "frames": list(frames)},
            **call_opts,
        )

    def set_morph_keyframes(
        self,
        object_id: str,
        keyframes: Sequence[Mapping[str, Any]],
        **call_opts: Any,
    ) -> CommandReceipt:
        return self.submit("motion.morph.set", {"objectId": object_id, "keyframes": [dict(k) for k in keyframes]}, **call_opts)

    def remove_morph_keyframes(
        self,
        object_id: str,
        morph_name: str,
        frames: Sequence[int],
        **call_opts: Any,
    ) -> CommandReceipt:
        return self.submit(
            "motion.morph.remove",
            {"objectId": object_id, "morphName": morph_name, "frames": list(frames)},
            **call_opts,
        )

    def set_ik_keyframe(
        self,
        object_id: str,
        frame: int,
        visible: bool,
        *,
        switches: Mapping[str, bool] | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            objectId=object_id,
            frame=frame,
            visible=visible,
            switches=dict(switches) if switches is not None else None,
        )
        return self.submit("motion.ik.set", payload, **call_opts)

    def set_animation_flags(
        self,
        object_id: str,
        *,
        ik_enabled: bool | None = None,
        morphs_enabled: bool | None = None,
        physics_enabled: bool | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            objectId=object_id,
            ikEnabled=ik_enabled,
            morphsEnabled=morphs_enabled,
            physicsEnabled=physics_enabled,
        )
        return self.submit("motion.flags.set", payload, **call_opts)

    # ==================== 3. Camera Domain (2 commands) ====================

    def get_camera(self, **call_opts: Any) -> CommandReceipt:
        return self.submit("camera.get", {}, **call_opts)

    def set_camera(
        self,
        look_at: Sequence[float],
        angle_radians: Sequence[float],
        distance: float,
        fov_degrees: float,
        *,
        perspective: bool | None = None,
        parent_object_id: str | None = None,
        parent_bone_index: int | None = None,
        ignore_parent_rotation: bool | None = None,
        view_offset: Sequence[float] | None = None,
        register_keyframe: bool | None = None,
        frame: int | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            lookAt=list(look_at),
            angleRadians=list(angle_radians),
            distance=distance,
            fovDegrees=fov_degrees,
            perspective=perspective,
            parentObjectId=parent_object_id,
            parentBoneIndex=parent_bone_index,
            ignoreParentRotation=ignore_parent_rotation,
            viewOffset=list(view_offset) if view_offset is not None else None,
            registerKeyframe=register_keyframe,
            frame=frame,
        )
        return self.submit("camera.set", payload, **call_opts)

    # ==================== 4. Lighting Domain (9 commands) ====================

    def get_lighting(self, **call_opts: Any) -> CommandReceipt:
        return self.submit("lighting.get", {}, **call_opts)

    def set_main_light(
        self,
        color: Sequence[float],
        direction: Sequence[float],
        *,
        register_keyframe: bool | None = None,
        frame: int | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            color=list(color),
            direction=list(direction),
            registerKeyframe=register_keyframe,
            frame=frame,
        )
        return self.submit("lighting.main.set", payload, **call_opts)

    def set_self_shadow(
        self,
        mode: int,
        distance: float,
        *,
        register_keyframe: bool | None = None,
        frame: int | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            mode=mode,
            distance=distance,
            registerKeyframe=register_keyframe,
            frame=frame,
        )
        return self.submit("lighting.self_shadow.set", payload, **call_opts)

    def add_native_light(
        self,
        name: str,
        kind: str,
        position: Sequence[float],
        color: Sequence[float],
        *,
        rotation: Sequence[float] | None = None,
        intensity: float | None = None,
        range: float | None = None,
        inner_cone_radians: float | None = None,
        outer_cone_radians: float | None = None,
        enabled: bool | None = None,
        cast_shadows: bool | None = None,
        group_id: str | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            name=name,
            kind=kind,
            position=list(position),
            rotation=list(rotation) if rotation is not None else None,
            color=list(color),
            intensity=intensity,
            range=range,
            innerConeRadians=inner_cone_radians,
            outerConeRadians=outer_cone_radians,
            enabled=enabled,
            castShadows=cast_shadows,
            groupId=group_id,
        )
        return self.submit("lighting.native.add", payload, **call_opts)

    def update_native_light(
        self,
        light_id: str,
        *,
        name: str | None = None,
        kind: str | None = None,
        position: Sequence[float] | None = None,
        rotation: Sequence[float] | None = None,
        color: Sequence[float] | None = None,
        intensity: float | None = None,
        range: float | None = None,
        inner_cone_radians: float | None = None,
        outer_cone_radians: float | None = None,
        enabled: bool | None = None,
        cast_shadows: bool | None = None,
        group_id: str | None = None,
        clear_group: bool | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            lightId=light_id,
            name=name,
            kind=kind,
            position=list(position) if position is not None else None,
            rotation=list(rotation) if rotation is not None else None,
            color=list(color) if color is not None else None,
            intensity=intensity,
            range=range,
            innerConeRadians=inner_cone_radians,
            outerConeRadians=outer_cone_radians,
            enabled=enabled,
            castShadows=cast_shadows,
            groupId=group_id,
            clearGroup=clear_group,
        )
        return self.submit("lighting.native.update", payload, **call_opts)

    def remove_native_light(self, light_id: str, **call_opts: Any) -> CommandReceipt:
        return self.submit("lighting.native.remove", {"lightId": light_id}, **call_opts)

    def add_light_group(
        self,
        name: str,
        *,
        enabled: bool | None = None,
        intensity: float | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(name=name, enabled=enabled, intensity=intensity)
        return self.submit("lighting.group.add", payload, **call_opts)

    def remove_light_group(self, group_id: str, **call_opts: Any) -> CommandReceipt:
        return self.submit("lighting.group.remove", {"groupId": group_id}, **call_opts)

    def set_lighting_settings(
        self,
        environment_strength: float,
        exposure_ev: float,
        **call_opts: Any,
    ) -> CommandReceipt:
        return self.submit(
            "lighting.settings.set",
            {"environmentStrength": environment_strength, "exposureEv": exposure_ev},
            **call_opts,
        )

    # ==================== 5. Scene Domain (6 commands) ====================

    def get_scene_snapshot(self, **call_opts: Any) -> CommandReceipt:
        return self.submit("scene.snapshot", {}, **call_opts)

    def update_scene_settings(
        self,
        *,
        width: int | None = None,
        height: int | None = None,
        fps_numerator: int | None = None,
        fps_denominator: int | None = None,
        physics_backend: str | None = None,
        shared_physics_world: bool | None = None,
        coupled_soft_bodies: bool | None = None,
        gravity: Sequence[float] | None = None,
        ground_enabled: bool | None = None,
        self_shadow_enabled: bool | None = None,
        ground_shadow_enabled: bool | None = None,
        outline_enabled: bool | None = None,
        background_color: Sequence[float] | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            width=width,
            height=height,
            fpsNumerator=fps_numerator,
            fpsDenominator=fps_denominator,
            physicsBackend=physics_backend,
            sharedPhysicsWorld=shared_physics_world,
            coupledSoftBodies=coupled_soft_bodies,
            gravity=list(gravity) if gravity is not None else None,
            groundEnabled=ground_enabled,
            selfShadowEnabled=self_shadow_enabled,
            groundShadowEnabled=ground_shadow_enabled,
            outlineEnabled=outline_enabled,
            backgroundColor=list(background_color) if background_color is not None else None,
        )
        return self.submit("scene.settings.update", payload, **call_opts)

    def set_scene_selection(
        self,
        *,
        selected_object_id: str | None = None,
        clear_selected_object: bool | None = None,
        selected_bone_indices: Sequence[int] | None = None,
        selected_morph_index: int | None = None,
        clear_selected_morph: bool | None = None,
        selected_material_index: int | None = None,
        clear_selected_material: bool | None = None,
        selected_light_ids: Sequence[str] | None = None,
        selected_light_group_ids: Sequence[str] | None = None,
        active_inspector_page: str | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            selectedObjectId=selected_object_id,
            clearSelectedObject=clear_selected_object,
            selectedBoneIndices=list(selected_bone_indices) if selected_bone_indices is not None else None,
            selectedMorphIndex=selected_morph_index,
            clearSelectedMorph=clear_selected_morph,
            selectedMaterialIndex=selected_material_index,
            clearSelectedMaterial=clear_selected_material,
            selectedLightIds=list(selected_light_ids) if selected_light_ids is not None else None,
            selectedLightGroupIds=list(selected_light_group_ids) if selected_light_group_ids is not None else None,
            activeInspectorPage=active_inspector_page,
        )
        return self.submit("scene.selection.set", payload, **call_opts)

    def undo_scene(self, **call_opts: Any) -> CommandReceipt:
        return self.submit("scene.undo", {}, **call_opts)

    def redo_scene(self, **call_opts: Any) -> CommandReceipt:
        return self.submit("scene.redo", {}, **call_opts)

    def new_scene(self, **call_opts: Any) -> CommandReceipt:
        return self.submit("scene.new", {}, **call_opts)

    # ==================== 6. Export Domain (2 commands) ====================

    def validate_export(
        self,
        media_kind: str,
        destination: str,
        *,
        width: int | None = None,
        height: int | None = None,
        fps_numerator: int | None = None,
        fps_denominator: int | None = None,
        start_frame: int | None = None,
        end_frame: int | None = None,
        physics_pre_roll_frames: int | None = None,
        include_end_frame: bool | None = None,
        transparent_background: bool | None = None,
        background_color: Sequence[float] | None = None,
        encoder: str | None = None,
        ffmpeg_path: str | None = None,
        ffprobe_path: str | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            mediaKind=media_kind,
            destination=destination,
            width=width,
            height=height,
            fpsNumerator=fps_numerator,
            fpsDenominator=fps_denominator,
            startFrame=start_frame,
            endFrame=end_frame,
            physicsPreRollFrames=physics_pre_roll_frames,
            includeEndFrame=include_end_frame,
            transparentBackground=transparent_background,
            backgroundColor=list(background_color) if background_color is not None else None,
            encoder=encoder,
            ffmpegPath=ffmpeg_path,
            ffprobePath=ffprobe_path,
        )
        return self.submit("export.validate", payload, **call_opts)

    def run_export(
        self,
        media_kind: str,
        destination: str,
        *,
        width: int | None = None,
        height: int | None = None,
        fps_numerator: int | None = None,
        fps_denominator: int | None = None,
        start_frame: int | None = None,
        end_frame: int | None = None,
        physics_pre_roll_frames: int | None = None,
        include_end_frame: bool | None = None,
        transparent_background: bool | None = None,
        background_color: Sequence[float] | None = None,
        encoder: str | None = None,
        ffmpeg_path: str | None = None,
        ffprobe_path: str | None = None,
        **call_opts: Any,
    ) -> CommandReceipt:
        payload = _compact_dict(
            mediaKind=media_kind,
            destination=destination,
            width=width,
            height=height,
            fpsNumerator=fps_numerator,
            fpsDenominator=fps_denominator,
            startFrame=start_frame,
            endFrame=end_frame,
            physicsPreRollFrames=physics_pre_roll_frames,
            includeEndFrame=include_end_frame,
            transparentBackground=transparent_background,
            backgroundColor=list(background_color) if background_color is not None else None,
            encoder=encoder,
            ffmpegPath=ffmpeg_path,
            ffprobePath=ffprobe_path,
        )
        return self.submit("export.run", payload, **call_opts)

    # ==================== Lifecycle & Transport Plumbing ====================

    def close(self) -> None:
        with self._state_lock:
            if self._closed:
                return
            self._closed = True
            self._session_token = None
            active_transport = self._transport
            injected_transport = self._injected_transport

        # Unblock any in-flight read or handshake immediately before acquiring _reconnect_lock.
        for t in (active_transport, injected_transport):
            if t is not None:
                try:
                    t.close()
                except Exception:
                    pass

        with self._reconnect_lock:
            self._teardown_connection_locked(
                YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client was closed.", retryable=False),
                target_conn_id=None,
                close_transport=True,
            )
            with self._state_lock:
                extra = self._injected_transport
                self._injected_transport = None
            if extra is not None:
                try:
                    extra.close()
                except Exception:
                    pass

    def __enter__(self) -> YukioriCommandClient:
        return self

    def __exit__(self, exc_type: Any, exc: Any, tb: Any) -> None:
        self.close()

    def _connect_and_handshake_locked(self, token: str) -> SessionInfo:
        with self._state_lock:
            if self._closed:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client is already closed.", retryable=False)
            has_existing = self._active_conn_id != 0 or self._transport is not None
            injected_already_used = self._transport_factory is None and (has_existing or self._connection_id > 0)

        if injected_already_used:
            raise YukioriTransportError(
                ERROR_TRANSPORT_CLOSED,
                "Cannot call connect() more than once with a single injected transport; use transport_factory for reconnects.",
                retryable=False,
            )

        if has_existing:
            self._teardown_connection_locked(
                YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Replacing previous IPC connection.", retryable=True),
                target_conn_id=None,
                close_transport=True,
            )

        if self._transport_factory is not None:
            transport = self._transport_factory()
        else:
            if self._injected_transport is None:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "No transport or transport_factory configured.", retryable=False)
            transport = self._injected_transport

        with self._state_lock:
            if self._closed:
                should_close = True
            else:
                should_close = False
                self._connection_id += 1
                conn_id = self._connection_id
                self._active_conn_id = conn_id
                self._transport = transport
                self._session_info = None
                self._last_disconnect_error = None
                reader = threading.Thread(
                    target=self._read_loop,
                    args=(transport, conn_id),
                    name=f"yukiori-ipc-reader-{conn_id}",
                    daemon=True,
                )
                self._reader_thread = reader

        if should_close:
            try:
                transport.close()
            except Exception:
                pass
            raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client was closed during connect.", retryable=False)

        reader.start()

        try:
            resp = self._send_request(
                OP_HELLO,
                {
                    "token": token,
                    "clientName": self._client_name,
                    "clientVersion": self._client_version,
                },
                expected_conn_id=conn_id,
                allow_unauthenticated=True,
            )
            info = SessionInfo(
                session_id=str(resp["sessionId"]),
                protocol_version=str(resp["protocolVersion"]),
                caller_id=str(resp["callerId"]),
                granted_scopes=tuple(str(s) for s in resp.get("grantedScopes", ())),
                document_id=str(resp["documentId"]),
                revision=int(resp["revision"]),
                latest_event_sequence=int(resp["latestEventSequence"]),
            )
            with self._state_lock:
                if self._closed or self._active_conn_id != conn_id:
                    raise YukioriTransportError(
                        ERROR_TRANSPORT_CLOSED,
                        "IPC transport closed during handshake.",
                        retryable=True,
                    )
                with self._revision_lock:
                    self._head_conn_id = conn_id
                    self._head_sequence = info.latest_event_sequence
                    self._recovery_window = resp.get("recoveryWindow")
                    self.revision_guard.reset_for_document(info.document_id, info.revision)
                self._session_info = info
            return info
        except Exception as exc:
            self._teardown_connection_locked(
                exc,
                target_conn_id=conn_id,
                close_transport=True,
            )
            raise

    def _reconnect(self, failed_conn_id: int) -> None:
        with self._reconnect_lock:
            with self._state_lock:
                if self._closed or self._transport_factory is None or not self._session_token:
                    raise YukioriTransportError(
                        ERROR_TRANSPORT_CLOSED,
                        "Cannot reconnect without a transport_factory and token.",
                        retryable=False,
                    )
                # Generation guard: if another concurrent thread already established a newer
                # healthy connection, reuse it instead of tearing it down.
                if (
                    self._active_conn_id > failed_conn_id
                    and self._transport is not None
                    and self._session_info is not None
                ):
                    return
                token = self._session_token

            self._teardown_connection_locked(
                YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Reconnecting IPC transport.", retryable=True),
                target_conn_id=None,
                close_transport=True,
            )
            self._connect_and_handshake_locked(token)

    def _teardown_connection_locked(
        self,
        reason: Exception,
        *,
        target_conn_id: int | None,
        close_transport: bool,
    ) -> None:
        pending_to_fail: list[_PendingRequest] = []
        subs_to_complete: list[EventSubscription] = []
        with self._state_lock:
            conn_id = target_conn_id if target_conn_id is not None else self._active_conn_id
            transport: Transport | None = None
            reader: threading.Thread | None = None

            if target_conn_id is None or self._active_conn_id == target_conn_id:
                self._active_conn_id = 0
                self._session_info = None
                transport = self._transport
                self._transport = None
                reader = self._reader_thread
                self._reader_thread = None

            if conn_id != 0:
                for req_id in [k for k, v in self._pending.items() if v.conn_id == conn_id]:
                    pending_to_fail.append(self._pending.pop(req_id))
                for sub_id in [k for k, v in self._subscriptions.items() if v._conn_id == conn_id]:
                    subs_to_complete.append(self._subscriptions.pop(sub_id))
            elif target_conn_id is None:
                pending_to_fail = list(self._pending.values())
                self._pending.clear()
                subs_to_complete = list(self._subscriptions.values())
                self._subscriptions.clear()

        if transport is not None and close_transport:
            try:
                transport.close()
            except Exception:
                pass

        if reader is not None and reader is not threading.current_thread():
            reader.join(timeout=2.0)

        for pending in pending_to_fail:
            pending.set_error(reason)
        for sub in subs_to_complete:
            sub._complete()

    def _ensure_authenticated(self) -> int:
        with self._state_lock:
            if self._closed:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client is closed.", retryable=False)
            if self._active_conn_id != 0 and self._transport is not None and self._session_info is not None:
                return self._active_conn_id
            if self._session_token is None:
                raise YukioriCommandError(
                    ERROR_HANDSHAKE_REQUIRED,
                    "Client must call connect(token) before sending requests.",
                )
        raise YukioriTransportError(
            ERROR_TRANSPORT_CLOSED,
            "IPC transport is disconnected.",
            retryable=True,
        )

    def _unsubscribe_internal(self, subscription_id: str) -> None:
        with self._state_lock:
            self._subscriptions.pop(subscription_id, None)
            if self._closed or self._active_conn_id == 0 or self._transport is None or self._session_info is None:
                return
        try:
            self._send_request(OP_EVENTS_UNSUBSCRIBE, {"subscriptionId": subscription_id})
        except Exception:
            pass

    def _send_request(
        self,
        op: str,
        body: dict[str, Any],
        *,
        expected_conn_id: int | None = None,
        allow_unauthenticated: bool = False,
        on_response_sync: Callable[[dict[str, Any], int], None] | None = None,
    ) -> dict[str, Any]:
        with self._state_lock:
            if self._closed:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client is closed.", retryable=False)
            if not allow_unauthenticated and self._session_info is None:
                if self._session_token is None:
                    raise YukioriCommandError(
                        ERROR_HANDSHAKE_REQUIRED,
                        "Client must call connect(token) before sending requests.",
                    )
                raise YukioriTransportError(
                    ERROR_TRANSPORT_CLOSED,
                    "IPC transport is disconnected.",
                    retryable=True,
                )
            transport = self._transport
            conn_id = self._active_conn_id
            if transport is None or conn_id == 0:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "IPC transport is not connected.", retryable=True)
            if expected_conn_id is not None and conn_id != expected_conn_id:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "IPC transport connection changed.", retryable=True)

            self._next_request_id += 1
            req_id = f"req-{self._next_request_id}"
            pending = _PendingRequest(conn_id, on_response_sync)
            self._pending[req_id] = pending

        try:
            frame = {
                "type": FRAME_TYPE_REQUEST,
                "id": req_id,
                "op": op,
                "protocolVersion": PROTOCOL_VERSION,
                "body": body,
            }
            encoded = encode_ndjson_frame(frame, max_frame_bytes=self._max_frame_bytes)
            with self._write_lock:
                transport.write_line(encoded, max_bytes=self._max_frame_bytes)

            if not pending.event.wait(timeout=self._request_timeout):
                raise YukioriTransportError(
                    ERROR_TIMEOUT,
                    f"IPC request '{op}' timed out after {self._request_timeout:.2f}s.",
                    retryable=True,
                )

            if pending.error is not None:
                raise pending.error
            if pending.response is None:
                raise YukioriProtocolError(ERROR_PROTOCOL_ERROR, f"IPC request '{op}' completed without a response frame.")

            resp = pending.response
            if not resp.get("ok", False):
                err = resp.get("error")
                if isinstance(err, dict):
                    raise YukioriCommandError(
                        str(err.get("code", ERROR_PROTOCOL_ERROR)),
                        str(err.get("message", "IPC request failed.")),
                        retryable=bool(err.get("retryable", False)),
                        details=err.get("details"),
                    )
                raise YukioriProtocolError(ERROR_PROTOCOL_ERROR, f"IPC operation '{op}' failed without error details.")

            resp_body = resp.get("body")
            if not isinstance(resp_body, dict):
                raise YukioriProtocolError(ERROR_PROTOCOL_ERROR, f"IPC response for '{op}' did not contain an object body.")
            return resp_body
        finally:
            with self._state_lock:
                self._pending.pop(req_id, None)

    def _read_loop(self, transport: Transport, conn_id: int) -> None:
        reason: Exception = YukioriTransportError(
            ERROR_TRANSPORT_CLOSED,
            "IPC transport closed by remote peer.",
            retryable=True,
        )
        try:
            while True:
                raw_line = transport.read_line(max_bytes=self._max_frame_bytes)
                if raw_line is None:
                    break
                frame = decode_ndjson_frame(raw_line, max_frame_bytes=self._max_frame_bytes)
                self._dispatch_frame(frame, conn_id)
        except Exception as exc:
            reason = exc
        finally:
            pending_to_fail: list[_PendingRequest] = []
            subs_to_complete: list[EventSubscription] = []
            should_close_transport = False

            with self._state_lock:
                if self._active_conn_id == conn_id:
                    self._active_conn_id = 0
                    self._transport = None
                    self._session_info = None
                    self._last_disconnect_error = reason
                    if self._reader_thread is threading.current_thread():
                        self._reader_thread = None
                    should_close_transport = True

                # Only fail/complete entries owned by THIS connection generation so a late-exiting
                # reader thread can never disrupt a newly established connection.
                for req_id in [k for k, v in self._pending.items() if v.conn_id == conn_id]:
                    pending_to_fail.append(self._pending.pop(req_id))
                for sub_id in [k for k, v in self._subscriptions.items() if v._conn_id == conn_id]:
                    subs_to_complete.append(self._subscriptions.pop(sub_id))

            if should_close_transport:
                try:
                    transport.close()
                except Exception:
                    pass

            for pending in pending_to_fail:
                pending.set_error(reason)
            for sub in subs_to_complete:
                sub._complete()

    def _dispatch_frame(self, frame: dict[str, Any], conn_id: int) -> None:
        frame_type = frame.get("type")
        if frame_type == FRAME_TYPE_RESPONSE:
            req_id = frame.get("id")
            if isinstance(req_id, str) and req_id:
                with self._state_lock:
                    pending = self._pending.pop(req_id, None)
                if pending is not None:
                    if pending.on_response_sync is not None:
                        try:
                            pending.on_response_sync(frame, conn_id)
                        except Exception as exc:
                            pending.set_error(exc)
                            return
                    pending.set_response(frame)
            elif not frame.get("ok", False) and isinstance(frame.get("error"), dict):
                err = frame["error"]
                self._fail_pending_for_conn(
                    conn_id,
                    YukioriCommandError(
                        str(err.get("code", ERROR_PROTOCOL_ERROR)),
                        str(err.get("message", "Uncorrelated server error.")),
                        retryable=bool(err.get("retryable", False)),
                        details=err.get("details"),
                    ),
                )
        elif frame_type == FRAME_TYPE_EVENT:
            sub_id = frame.get("subscriptionId")
            kind = frame.get("kind")
            if not isinstance(sub_id, str) or not sub_id:
                return
            with self._state_lock:
                sub = self._subscriptions.get(sub_id)
            if kind == EVENT_KIND_EVENT and isinstance(frame.get("event"), dict):
                evt = _parse_event(frame["event"])
                if sub is not None:
                    self._observe_event(conn_id, evt)
                    sub._push_event(evt)
            elif kind == EVENT_KIND_RESYNC_REQUIRED and sub is not None:
                sub._push_resync(
                    str(frame.get("resyncReason", "Server requested snapshot resync.")),
                    frame.get("latestSequence"),
                    frame.get("oldestRetainedSequence"),
                )

    def _observe_event(self, conn_id: int, evt: CommandEvent) -> None:
        self._observe_head(conn_id, ProjectRevision(evt.document_id, evt.revision),
                           evt.sequence, evt.mutation_kind == "SwitchDocument", is_event=True)

    def _observe_head(
        self, conn_id: int, revision: ProjectRevision, sequence: int | None, can_switch: bool,
        recovery_window: str | None = None, *, is_event: bool = False,
    ) -> None:
        with self._revision_lock:
            if conn_id != self._head_conn_id or (sequence is not None and sequence < self._head_sequence):
                return
            if is_event and sequence == self._head_sequence:
                return
            current = self.revision_guard.last_applied
            if current and current.document_id == revision.document_id:
                self.revision_guard.try_accept(revision, allow_equal_revision=True)
            elif can_switch:
                self.revision_guard.reset_for_document(revision.document_id, revision.revision)
            else:
                return
            if sequence is not None:
                self._head_sequence = sequence
            if recovery_window is not None:
                self._recovery_window = recovery_window

    def _fail_pending_for_conn(self, conn_id: int, reason: Exception) -> None:
        with self._state_lock:
            pending_items = [self._pending.pop(k) for k, v in list(self._pending.items()) if v.conn_id == conn_id]
        for pending in pending_items:
            pending.set_error(reason)


def _compact_dict(**kwargs: Any) -> dict[str, Any]:
    return {k: v for k, v in kwargs.items() if v is not None}


def _parse_error_info(raw: Mapping[str, Any]) -> CommandErrorInfo:
    return CommandErrorInfo(
        code=str(raw.get("code", ERROR_PROTOCOL_ERROR)),
        message=str(raw.get("message", "")),
        retryable=bool(raw.get("retryable", False)),
        details=raw.get("details"),
    )


def _parse_receipt(raw: Mapping[str, Any]) -> CommandReceipt:
    err_raw = raw.get("error")
    rev_raw = raw.get("revision")
    return CommandReceipt(
        protocol_version=str(raw.get("protocolVersion", PROTOCOL_VERSION)),
        command_id=str(raw["commandId"]),
        succeeded=bool(raw["succeeded"]),
        document_id=str(raw["documentId"]) if raw.get("documentId") is not None else None,
        revision=int(rev_raw) if rev_raw is not None else None,
        replayed_from_ledger=bool(raw.get("replayedFromLedger", False)),
        result=raw.get("result"),
        error=_parse_error_info(err_raw) if isinstance(err_raw, Mapping) else None,
        completed_at_utc=str(raw.get("completedAtUtc", "")),
    )


def _parse_event(raw: Mapping[str, Any]) -> CommandEvent:
    return CommandEvent(
        sequence=int(raw["sequence"]),
        command_id=str(raw["commandId"]),
        command_name=str(raw["commandName"]),
        document_id=str(raw["documentId"]),
        revision=int(raw["revision"]),
        mutation_kind=str(raw["mutationKind"]),
        payload=raw.get("payload"),
        occurred_at_utc=str(raw.get("occurredAtUtc", "")),
    )
