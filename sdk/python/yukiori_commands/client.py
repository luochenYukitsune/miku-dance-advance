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
    def __init__(self) -> None:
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
    ) -> None:
        self._client = client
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

    def _enqueue_item(self, item: EventNotification | None) -> None:
        try:
            self._queue.put_nowait(item)
        except queue.Full:
            try:
                self._queue.get_nowait()
            except queue.Empty:
                pass
            try:
                self._queue.put_nowait(item)
            except queue.Full:
                pass

    def _push_event(self, evt: CommandEvent) -> None:
        if self._closed:
            return
        if self._filter_late_revisions:
            with self._lock:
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

        self._enqueue_item(EventNotification(subscription_id=self.subscription_id, is_resync_required=False, event=evt))

    def _push_resync(
        self,
        reason: str,
        latest_sequence: int | None,
        oldest_retained_sequence: int | None,
    ) -> None:
        if self._closed:
            return
        self._enqueue_item(
            EventNotification(
                subscription_id=self.subscription_id,
                is_resync_required=True,
                event=None,
                resync_reason=reason,
                latest_sequence=latest_sequence,
                oldest_retained_sequence=oldest_retained_sequence,
            )
        )

    def _complete(self) -> None:
        self._closed = True
        self._enqueue_item(None)

    def get(self, timeout: float | None = None) -> EventNotification | None:
        """Blocks until the next live notification arrives, or returns None once the subscription closes."""
        try:
            return self._queue.get(timeout=timeout)
        except queue.Empty as exc:
            raise YukioriTransportError(
                ERROR_TIMEOUT,
                "Timed out waiting for next event notification.",
                retryable=True,
            ) from exc

    def __iter__(self) -> Iterator[EventNotification]:
        while True:
            item = self._queue.get()
            if item is None:
                return
            yield item

    def close(self) -> None:
        if self._closed:
            return
        self._complete()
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

        self._transport: Transport | None = transport
        self._transport_factory = transport_factory
        self._client_name = client_name
        self._client_version = client_version
        self._max_frame_bytes = max_frame_bytes
        self._request_timeout = request_timeout
        self._max_idempotent_retry_attempts = max_idempotent_retry_attempts
        self._event_buffer_capacity = event_buffer_capacity

        self._state_lock = threading.Lock()
        self._reconnect_lock = threading.Lock()
        self._pending: dict[str, _PendingRequest] = {}
        self._subscriptions: dict[str, EventSubscription] = {}
        self._reader_thread: threading.Thread | None = None
        self._next_request_id = 0
        self._session_token: str | None = None
        self._session_info: SessionInfo | None = None
        self._closed = False
        self.revision_guard = LateResponseGuard()

    @property
    def session_info(self) -> SessionInfo | None:
        return self._session_info

    @property
    def is_connected(self) -> bool:
        return not self._closed and self._session_info is not None and self._transport is not None

    def connect(self, token: str) -> SessionInfo:
        """Connects the underlying transport (if using a factory) and completes ``hello`` handshake."""
        if self._closed:
            raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client is already closed.")
        if not token or not token.strip():
            raise ValueError("Session authentication token must not be empty.")
        self._session_token = token
        return self._connect_and_handshake(token)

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
        if self._closed:
            raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client is closed.")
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

        max_attempts = (self._max_idempotent_retry_attempts + 1) if self._transport_factory is not None else 1
        last_error: Exception | None = None

        for attempt in range(max_attempts):
            try:
                self._ensure_authenticated()
                resp = self._send_request(OP_COMMAND_SUBMIT, body)
                receipt = _parse_receipt(resp)
                if receipt.succeeded and receipt.document_id is not None and receipt.revision is not None:
                    self._update_revision_guard(
                        ProjectRevision(receipt.document_id, receipt.revision),
                        is_switch_document=self._is_different_document(receipt.document_id),
                    )
                return receipt
            except YukioriCommandError as exc:
                if exc.retryable and self._transport_factory is not None and attempt + 1 < max_attempts:
                    last_error = exc
                    self._reconnect()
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
        resp = self._send_request(OP_EVENTS_SUBSCRIBE, body)
        sub_id = str(resp["subscriptionId"])
        replayed = tuple(_parse_event(e) for e in resp.get("replayedEvents", ()))
        sub = EventSubscription(
            self,
            sub_id,
            bool(resp["snapshotResyncRequired"]),
            int(resp["latestSequence"]),
            int(resp["oldestRetainedSequence"]),
            replayed,
            filter_late_revisions=filter_late_revisions,
            buffer_capacity=self._event_buffer_capacity,
        )
        with self._state_lock:
            self._subscriptions[sub_id] = sub
        return sub

    def ping(self) -> PingResponse:
        self._ensure_authenticated()
        resp = self._send_request(OP_PING, {})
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
        if self._closed:
            return
        self._closed = True
        self._teardown_connection(
            YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Client was closed.", retryable=False)
        )

    def __enter__(self) -> YukioriCommandClient:
        return self

    def __exit__(self, exc_type: Any, exc: Any, tb: Any) -> None:
        self.close()

    def _connect_and_handshake(self, token: str) -> SessionInfo:
        if self._transport is None:
            if self._transport_factory is None:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "No transport or transport_factory configured.")
            self._transport = self._transport_factory()

        transport = self._transport
        self._reader_thread = threading.Thread(
            target=self._read_loop,
            args=(transport,),
            name="yukiori-ipc-reader",
            daemon=True,
        )
        self._reader_thread.start()

        resp = self._send_request(
            OP_HELLO,
            {
                "token": token,
                "clientName": self._client_name,
                "clientVersion": self._client_version,
            },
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
        self._session_info = info
        self.revision_guard.reset_for_document(info.document_id, info.revision)
        return info

    def _reconnect(self) -> None:
        with self._reconnect_lock:
            if self._closed or self._transport_factory is None or not self._session_token:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Cannot reconnect without a transport_factory and token.")
            self._teardown_connection(
                YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Reconnecting IPC transport.", retryable=True)
            )
            self._connect_and_handshake(self._session_token)

    def _teardown_connection(self, reason: Exception) -> None:
        self._session_info = None
        transport = self._transport
        self._transport = None
        reader = self._reader_thread
        self._reader_thread = None

        if transport is not None:
            try:
                transport.close()
            except Exception:
                pass

        if reader is not None and reader is not threading.current_thread():
            reader.join(timeout=2.0)

        self._fail_all_pending(reason)
        self._complete_all_subscriptions()

    def _ensure_authenticated(self) -> None:
        if self._session_info is None or self._transport is None:
            raise YukioriCommandError(
                ERROR_HANDSHAKE_REQUIRED,
                "Client must call connect(token) before sending requests.",
            )

    def _unsubscribe_internal(self, subscription_id: str) -> None:
        with self._state_lock:
            self._subscriptions.pop(subscription_id, None)
        if self._closed or self._transport is None or self._session_info is None:
            return
        try:
            self._send_request(OP_EVENTS_UNSUBSCRIBE, {"subscriptionId": subscription_id})
        except Exception:
            pass

    def _send_request(self, op: str, body: dict[str, Any]) -> dict[str, Any]:
        transport = self._transport
        if transport is None:
            raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "IPC transport is not connected.", retryable=True)

        pending = _PendingRequest()
        with self._state_lock:
            self._next_request_id += 1
            req_id = f"req-{self._next_request_id}"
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

    def _read_loop(self, transport: Transport) -> None:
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
                self._dispatch_frame(frame)
        except Exception as exc:
            reason = exc
        finally:
            self._fail_all_pending(reason)
            self._complete_all_subscriptions()

    def _dispatch_frame(self, frame: dict[str, Any]) -> None:
        frame_type = frame.get("type")
        if frame_type == FRAME_TYPE_RESPONSE:
            req_id = frame.get("id")
            if isinstance(req_id, str) and req_id:
                with self._state_lock:
                    pending = self._pending.pop(req_id, None)
                if pending is not None:
                    pending.set_response(frame)
            elif not frame.get("ok", False) and isinstance(frame.get("error"), dict):
                err = frame["error"]
                self._fail_all_pending(
                    YukioriCommandError(
                        str(err.get("code", ERROR_PROTOCOL_ERROR)),
                        str(err.get("message", "Uncorrelated server error.")),
                        retryable=bool(err.get("retryable", False)),
                        details=err.get("details"),
                    )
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
                self._update_revision_guard(
                    ProjectRevision(evt.document_id, evt.revision),
                    is_switch_document=(evt.mutation_kind == "SwitchDocument"),
                )
                if sub is not None:
                    sub._push_event(evt)
            elif kind == EVENT_KIND_RESYNC_REQUIRED and sub is not None:
                sub._push_resync(
                    str(frame.get("resyncReason", "Server requested snapshot resync.")),
                    frame.get("latestSequence"),
                    frame.get("oldestRetainedSequence"),
                )

    def _is_different_document(self, document_id: str) -> bool:
        last = self.revision_guard.last_applied
        return last is not None and last.document_id != document_id

    def _update_revision_guard(self, revision: ProjectRevision, *, is_switch_document: bool) -> None:
        if is_switch_document:
            self.revision_guard.reset_for_document(revision.document_id, revision.revision)
        else:
            self.revision_guard.try_accept(revision, allow_equal_revision=True)

    def _fail_all_pending(self, reason: Exception) -> None:
        with self._state_lock:
            pending_items = list(self._pending.values())
            self._pending.clear()
        for pending in pending_items:
            pending.set_error(reason)

    def _complete_all_subscriptions(self) -> None:
        with self._state_lock:
            subs = list(self._subscriptions.values())
            self._subscriptions.clear()
        for sub in subs:
            sub._complete()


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
