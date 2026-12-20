# Copyright (c) 2026 luochen Yukitsune.
# SPDX-License-Identifier: MPL-2.0
# This Source Code Form is subject to the terms of the Mozilla Public
# License, v. 2.0. If a copy of the MPL was not distributed with this
# file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Pure-stdlib local IPC transports (in-memory streams, Unix domain socket, Windows OVERLAPPED NamedPipe).

Zero third-party packages (no pywin32) and zero external subprocesses (no shell or ACL utilities).
"""

from __future__ import annotations

from abc import ABC, abstractmethod
import ctypes
from ctypes import wintypes
import io
import os
import socket
import sys
import threading
from typing import Callable

from .errors import (
    ERROR_FRAME_TOO_LARGE,
    ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
    ERROR_PROTOCOL_ERROR,
    ERROR_TRANSPORT_CLOSED,
    YukioriProtocolError,
    YukioriTransportError,
)
from .protocol import DEFAULT_MAX_FRAME_BYTES, validate_ndjson_line


class Transport(ABC):
    """Abstract full-duplex line-oriented NDJSON IPC transport."""

    @abstractmethod
    def read_line(self, max_bytes: int = DEFAULT_MAX_FRAME_BYTES) -> bytes | None:
        """Reads a single LF-delimited UTF-8 NDJSON frame (without LF), or returns None on clean EOF."""

    @abstractmethod
    def write_line(self, data: bytes, max_bytes: int = DEFAULT_MAX_FRAME_BYTES) -> None:
        """Validates and writes a single UTF-8 NDJSON line followed by ``\\n``."""

    @abstractmethod
    def close(self) -> None:
        """Closes the transport idempotently and unblocks pending reads."""


def _read_bounded_line_from_reader(
    read_one: Callable[[], bytes],
    max_bytes: int,
) -> bytes | None:
    buf = bytearray()
    exceeded = False
    total_read = 0

    while True:
        chunk = read_one()
        if not chunk:
            if total_read == 0:
                return None
            if exceeded:
                raise YukioriProtocolError(
                    ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
                    f"Incoming NDJSON frame exceeded maximum allowed size of {max_bytes} bytes before EOF.",
                    details=ERROR_FRAME_TOO_LARGE,
                )
            raise YukioriProtocolError(
                ERROR_PROTOCOL_ERROR,
                "Transport ended with an incomplete NDJSON line missing trailing newline.",
            )

        b = chunk[0]
        if b == 0x0A:  # '\n'
            if exceeded:
                raise YukioriProtocolError(
                    ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
                    f"Incoming NDJSON frame exceeded maximum allowed size of {max_bytes} bytes.",
                    details=ERROR_FRAME_TOO_LARGE,
                )
            if buf and buf[-1] == 0x0D:
                del buf[-1]
            return validate_ndjson_line(bytes(buf), max_frame_bytes=max_bytes)

        total_read += 1
        if not exceeded:
            if len(buf) > max_bytes or (len(buf) == max_bytes and b != 0x0D):
                exceeded = True
                buf.clear()
            else:
                buf.append(b)
        elif total_read >= max_bytes * 4:
            raise YukioriProtocolError(
                ERROR_PAYLOAD_SIZE_LIMIT_EXCEEDED,
                f"Incoming NDJSON frame exceeded maximum allowed size of {max_bytes} bytes.",
                details=ERROR_FRAME_TOO_LARGE,
            )


class StreamTransport(Transport):
    """Wraps a pair of binary streams or a connected stream/socket for deterministic testing and embedding."""

    def __init__(
        self,
        read_stream: io.BufferedIOBase | io.RawIOBase | socket.socket,
        write_stream: io.BufferedIOBase | io.RawIOBase | socket.socket | None = None,
        *,
        leave_open: bool = False,
    ) -> None:
        self._read_obj = read_stream
        self._write_obj = read_stream if write_stream is None else write_stream
        self._leave_open = leave_open
        self._read_lock = threading.Lock()
        self._write_lock = threading.Lock()
        self._closed = False

    def read_line(self, max_bytes: int = DEFAULT_MAX_FRAME_BYTES) -> bytes | None:
        if self._closed:
            return None
        with self._read_lock:
            if self._closed:
                return None

            def _read_one() -> bytes:
                try:
                    if isinstance(self._read_obj, socket.socket):
                        return self._read_obj.recv(1)
                    data = self._read_obj.read(1)
                    return b"" if data is None else bytes(data)
                except OSError as exc:
                    if self._closed:
                        return b""
                    raise YukioriTransportError(
                        ERROR_TRANSPORT_CLOSED,
                        "Transport read failed.",
                        retryable=True,
                        details=str(exc),
                    ) from exc

            return _read_bounded_line_from_reader(_read_one, max_bytes)

    def write_line(self, data: bytes, max_bytes: int = DEFAULT_MAX_FRAME_BYTES) -> None:
        validated = validate_ndjson_line(data, max_frame_bytes=max_bytes)
        payload = validated + b"\n"
        with self._write_lock:
            if self._closed:
                raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "Transport is closed.", retryable=True)
            try:
                if isinstance(self._write_obj, socket.socket):
                    self._write_obj.sendall(payload)
                else:
                    # Raw streams may accept only a prefix, even part of a UTF-8 character.
                    remaining = memoryview(payload)
                    while remaining:
                        written = self._write_obj.write(remaining)
                        if written is None or written == 0:
                            raise OSError("Stream write made no progress.")
                        if written < 0 or written > len(remaining):
                            raise OSError("Stream returned an invalid write count.")
                        remaining = remaining[written:]
                    self._write_obj.flush()
            except (OSError, ValueError, NotImplementedError) as exc:
                raise YukioriTransportError(
                    ERROR_TRANSPORT_CLOSED,
                    "Transport write failed.",
                    retryable=True,
                    details=str(exc),
                ) from exc

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        if self._leave_open:
            return

        for obj in (self._write_obj, self._read_obj):
            try:
                if isinstance(obj, socket.socket):
                    try:
                        obj.shutdown(socket.SHUT_RDWR)
                    except OSError:
                        pass
                obj.close()
            except OSError:
                pass


class UnixSocketTransport(StreamTransport):
    """Local Unix Domain Socket transport using Python stdlib ``socket.AF_UNIX``."""

    def __init__(self, socket_path: str, *, timeout: float | None = None) -> None:
        if not hasattr(socket, "AF_UNIX"):
            raise YukioriTransportError(
                ERROR_TRANSPORT_CLOSED,
                "AF_UNIX sockets are not supported on this Python platform.",
            )
        if not socket_path or not socket_path.strip():
            raise ValueError("socket_path must not be empty.")

        sock = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
        try:
            if timeout is not None:
                sock.settimeout(timeout)
            sock.connect(socket_path)
            sock.settimeout(None)
        except OSError as exc:
            sock.close()
            raise YukioriTransportError(
                ERROR_TRANSPORT_CLOSED,
                f"Failed to connect to Unix domain socket '{os.path.basename(socket_path)}'.",
                retryable=True,
                details=str(exc),
            ) from exc

        super().__init__(sock, sock, leave_open=False)


class _OVERLAPPED(ctypes.Structure):
    _fields_ = [
        ("Internal", ctypes.c_void_p),
        ("InternalHigh", ctypes.c_void_p),
        ("Offset", wintypes.DWORD),
        ("OffsetHigh", wintypes.DWORD),
        ("hEvent", wintypes.HANDLE),
    ]


class NamedPipeTransport(Transport):
    """Windows full-duplex OVERLAPPED NamedPipe client using pure stdlib ``ctypes`` (zero pywin32)."""

    _GENERIC_READ = 0x80000000
    _GENERIC_WRITE = 0x40000000
    _OPEN_EXISTING = 3
    _FILE_FLAG_OVERLAPPED = 0x40000000
    _INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value
    _ERROR_IO_PENDING = 997
    _ERROR_BROKEN_PIPE = 109
    _ERROR_PIPE_NOT_CONNECTED = 233
    _ERROR_OPERATION_ABORTED = 995
    _WAIT_OBJECT_0 = 0x00000000
    _WAIT_TIMEOUT = 0x00000102
    _WAIT_FAILED = 0xFFFFFFFF
    _INFINITE = 0xFFFFFFFF

    def __init__(self, pipe_name: str, *, connect_timeout_ms: int = 5000) -> None:
        if sys.platform != "win32":
            raise YukioriTransportError(
                ERROR_TRANSPORT_CLOSED,
                "NamedPipeTransport is only available on Windows.",
            )
        if not pipe_name or not pipe_name.strip():
            raise ValueError("pipe_name must not be empty.")
        if any(ch in pipe_name for ch in ("\\", "/", "\x00")):
            raise ValueError("pipe_name must not contain path separators or NUL bytes.")

        self._kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        self._configure_win32_signatures()

        self._handle: int | None = None
        self._close_event: int | None = None
        self._read_event: int | None = None
        self._write_event: int | None = None
        self._state_lock = threading.Lock()
        self._read_lock = threading.Lock()
        self._write_lock = threading.Lock()
        self._closed = False

        full_name = f"\\\\.\\pipe\\{pipe_name}"
        try:
            self._handle = self._open_pipe_with_wait(full_name, connect_timeout_ms)
            self._close_event = self._create_event(manual_reset=True)
            self._read_event = self._create_event(manual_reset=True)
            self._write_event = self._create_event(manual_reset=True)
        except Exception:
            self.close()
            raise

    def _configure_win32_signatures(self) -> None:
        k32 = self._kernel32
        k32.CreateFileW.argtypes = [
            wintypes.LPCWSTR,
            wintypes.DWORD,
            wintypes.DWORD,
            ctypes.c_void_p,
            wintypes.DWORD,
            wintypes.DWORD,
            wintypes.HANDLE,
        ]
        k32.CreateFileW.restype = wintypes.HANDLE

        k32.WaitNamedPipeW.argtypes = [wintypes.LPCWSTR, wintypes.DWORD]
        k32.WaitNamedPipeW.restype = wintypes.BOOL

        k32.CreateEventW.argtypes = [ctypes.c_void_p, wintypes.BOOL, wintypes.BOOL, wintypes.LPCWSTR]
        k32.CreateEventW.restype = wintypes.HANDLE

        k32.SetEvent.argtypes = [wintypes.HANDLE]
        k32.SetEvent.restype = wintypes.BOOL

        k32.ResetEvent.argtypes = [wintypes.HANDLE]
        k32.ResetEvent.restype = wintypes.BOOL

        k32.ReadFile.argtypes = [
            wintypes.HANDLE,
            ctypes.c_void_p,
            wintypes.DWORD,
            ctypes.POINTER(wintypes.DWORD),
            ctypes.POINTER(_OVERLAPPED),
        ]
        k32.ReadFile.restype = wintypes.BOOL

        k32.WriteFile.argtypes = [
            wintypes.HANDLE,
            ctypes.c_void_p,
            wintypes.DWORD,
            ctypes.POINTER(wintypes.DWORD),
            ctypes.POINTER(_OVERLAPPED),
        ]
        k32.WriteFile.restype = wintypes.BOOL

        k32.GetOverlappedResult.argtypes = [
            wintypes.HANDLE,
            ctypes.POINTER(_OVERLAPPED),
            ctypes.POINTER(wintypes.DWORD),
            wintypes.BOOL,
        ]
        k32.GetOverlappedResult.restype = wintypes.BOOL

        k32.WaitForMultipleObjects.argtypes = [
            wintypes.DWORD,
            ctypes.POINTER(wintypes.HANDLE),
            wintypes.BOOL,
            wintypes.DWORD,
        ]
        k32.WaitForMultipleObjects.restype = wintypes.DWORD

        k32.CancelIoEx.argtypes = [wintypes.HANDLE, ctypes.POINTER(_OVERLAPPED)]
        k32.CancelIoEx.restype = wintypes.BOOL

        k32.CloseHandle.argtypes = [wintypes.HANDLE]
        k32.CloseHandle.restype = wintypes.BOOL

    def _create_event(self, *, manual_reset: bool) -> int:
        ev = self._kernel32.CreateEventW(None, manual_reset, False, None)
        if not ev:
            raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "CreateEventW failed for NamedPipeTransport.")
        return int(ev)

    def _open_pipe_with_wait(self, full_name: str, timeout_ms: int) -> int:
        k32 = self._kernel32
        handle = k32.CreateFileW(
            full_name,
            self._GENERIC_READ | self._GENERIC_WRITE,
            0,
            None,
            self._OPEN_EXISTING,
            self._FILE_FLAG_OVERLAPPED,
            None,
        )
        if handle != self._INVALID_HANDLE_VALUE:
            return int(handle)

        err = ctypes.get_last_error()
        if err == 231 and timeout_ms > 0:  # ERROR_PIPE_BUSY
            if k32.WaitNamedPipeW(full_name, timeout_ms):
                handle = k32.CreateFileW(
                    full_name,
                    self._GENERIC_READ | self._GENERIC_WRITE,
                    0,
                    None,
                    self._OPEN_EXISTING,
                    self._FILE_FLAG_OVERLAPPED,
                    None,
                )
                if handle != self._INVALID_HANDLE_VALUE:
                    return int(handle)
                err = ctypes.get_last_error()

        raise YukioriTransportError(
            ERROR_TRANSPORT_CLOSED,
            f"Failed to connect to Windows NamedPipe (Win32 error {err}).",
            retryable=True,
        )

    def _read_one_byte(self) -> bytes:
        with self._state_lock:
            if self._closed or self._handle is None or self._read_event is None or self._close_event is None:
                return b""
            handle = self._handle
            read_event = self._read_event
            close_event = self._close_event

        k32 = self._kernel32
        k32.ResetEvent(read_event)
        ov = _OVERLAPPED()
        ov.hEvent = read_event
        buf = (ctypes.c_ubyte * 1)()
        transferred = wintypes.DWORD(0)

        ok = k32.ReadFile(handle, buf, 1, None, ctypes.byref(ov))
        if ok:
            if not k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(transferred), False):
                err = ctypes.get_last_error()
                if err in (self._ERROR_BROKEN_PIPE, self._ERROR_PIPE_NOT_CONNECTED, self._ERROR_OPERATION_ABORTED):
                    return b""
                raise YukioriTransportError(
                    ERROR_TRANSPORT_CLOSED,
                    f"NamedPipe GetOverlappedResult(read) failed (Win32 error {err}).",
                    retryable=True,
                )
        else:
            err = ctypes.get_last_error()
            if err in (self._ERROR_BROKEN_PIPE, self._ERROR_PIPE_NOT_CONNECTED, self._ERROR_OPERATION_ABORTED):
                return b""
            if err != self._ERROR_IO_PENDING:
                raise YukioriTransportError(
                    ERROR_TRANSPORT_CLOSED,
                    f"NamedPipe ReadFile failed (Win32 error {err}).",
                    retryable=True,
                )

            handles = (wintypes.HANDLE * 2)(read_event, close_event)
            wait_res = k32.WaitForMultipleObjects(2, handles, False, self._INFINITE)
            if wait_res != self._WAIT_OBJECT_0:
                wait_err = ctypes.get_last_error() if wait_res == self._WAIT_FAILED else 0
                k32.CancelIoEx(handle, ctypes.byref(ov))
                # Must wait synchronously for the kernel to complete IRP cancellation so `ov`
                # and `buf` are no longer referenced by kernel I/O before returning or closing handles.
                k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(transferred), True)
                if wait_res == self._WAIT_FAILED:
                    raise YukioriTransportError(
                        ERROR_TRANSPORT_CLOSED,
                        f"NamedPipe WaitForMultipleObjects(read) failed (Win32 error {wait_err}).",
                        retryable=True,
                    )
                return b""

            if not k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(transferred), True):
                err = ctypes.get_last_error()
                if err in (self._ERROR_BROKEN_PIPE, self._ERROR_PIPE_NOT_CONNECTED, self._ERROR_OPERATION_ABORTED):
                    return b""
                raise YukioriTransportError(
                    ERROR_TRANSPORT_CLOSED,
                    f"NamedPipe GetOverlappedResult(read) failed (Win32 error {err}).",
                    retryable=True,
                )

        if transferred.value == 0:
            return b""
        return bytes((buf[0],))

    def read_line(self, max_bytes: int = DEFAULT_MAX_FRAME_BYTES) -> bytes | None:
        with self._state_lock:
            if self._closed:
                return None
        with self._read_lock:
            with self._state_lock:
                if self._closed:
                    return None
            return _read_bounded_line_from_reader(self._read_one_byte, max_bytes)

    def write_line(self, data: bytes, max_bytes: int = DEFAULT_MAX_FRAME_BYTES) -> None:
        validated = validate_ndjson_line(data, max_frame_bytes=max_bytes)
        payload = validated + b"\n"
        with self._write_lock:
            with self._state_lock:
                if self._closed or self._handle is None or self._write_event is None or self._close_event is None:
                    raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "NamedPipeTransport is closed.", retryable=True)
                handle = self._handle
                write_event = self._write_event
                close_event = self._close_event

            k32 = self._kernel32
            view = memoryview(payload)
            offset = 0
            total = len(payload)

            while offset < total:
                k32.ResetEvent(write_event)
                ov = _OVERLAPPED()
                ov.hEvent = write_event
                chunk = bytes(view[offset:])
                raw = ctypes.create_string_buffer(chunk, len(chunk))
                written = wintypes.DWORD(0)

                ok = k32.WriteFile(handle, raw, len(chunk), None, ctypes.byref(ov))
                if ok:
                    if not k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(written), False):
                        err = ctypes.get_last_error()
                        raise YukioriTransportError(
                            ERROR_TRANSPORT_CLOSED,
                            f"NamedPipe GetOverlappedResult(write) failed (Win32 error {err}).",
                            retryable=True,
                        )
                else:
                    err = ctypes.get_last_error()
                    if err != self._ERROR_IO_PENDING:
                        raise YukioriTransportError(
                            ERROR_TRANSPORT_CLOSED,
                            f"NamedPipe WriteFile failed (Win32 error {err}).",
                            retryable=True,
                        )
                    handles = (wintypes.HANDLE * 2)(write_event, close_event)
                    wait_res = k32.WaitForMultipleObjects(2, handles, False, self._INFINITE)
                    if wait_res != self._WAIT_OBJECT_0:
                        wait_err = ctypes.get_last_error() if wait_res == self._WAIT_FAILED else 0
                        k32.CancelIoEx(handle, ctypes.byref(ov))
                        # Must wait synchronously for the kernel to complete IRP cancellation so `ov`
                        # and `raw` are no longer referenced by kernel I/O before raising or closing handles.
                        k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(written), True)
                        if wait_res == self._WAIT_FAILED:
                            raise YukioriTransportError(
                                ERROR_TRANSPORT_CLOSED,
                                f"NamedPipe WaitForMultipleObjects(write) failed (Win32 error {wait_err}).",
                                retryable=True,
                            )
                        raise YukioriTransportError(
                            ERROR_TRANSPORT_CLOSED,
                            "NamedPipeTransport closed during write.",
                            retryable=True,
                        )
                    if not k32.GetOverlappedResult(handle, ctypes.byref(ov), ctypes.byref(written), True):
                        err = ctypes.get_last_error()
                        raise YukioriTransportError(
                            ERROR_TRANSPORT_CLOSED,
                            f"NamedPipe GetOverlappedResult(write) failed (Win32 error {err}).",
                            retryable=True,
                        )

                if written.value == 0:
                    raise YukioriTransportError(ERROR_TRANSPORT_CLOSED, "NamedPipe wrote zero bytes.", retryable=True)
                offset += written.value

    def close(self) -> None:
        with self._state_lock:
            if self._closed:
                return
            self._closed = True
            close_event = self._close_event
            handle = self._handle

        k32 = self._kernel32
        if close_event is not None:
            k32.SetEvent(close_event)
        if handle is not None:
            k32.CancelIoEx(handle, None)

        # Wait for any active read/write calls to finish cancelling and release their locks
        # before closing OS handles, preventing native UAF or handle-reuse races.
        with self._read_lock:
            with self._write_lock:
                with self._state_lock:
                    handles_to_close = (
                        self._handle,
                        self._read_event,
                        self._write_event,
                        self._close_event,
                    )
                    self._handle = None
                    self._read_event = None
                    self._write_event = None
                    self._close_event = None

                for h in handles_to_close:
                    if h is not None:
                        k32.CloseHandle(h)
