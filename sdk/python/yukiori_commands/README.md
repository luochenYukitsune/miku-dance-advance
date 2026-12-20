# Yukiori Commands Python SDK (`yukiori_commands`)

Official **pure-stdlib Python 3.10+** client SDK for Yukiori Wire Protocol v1.0 over local NDJSON IPC transports.

## Highlights

- **Zero third-party dependencies**: uses only the Python standard library (no `pywin32`, no external PyPI packages, no subprocesses).
- **Cross-language Canonical JSON parity**: `canonical_json.py` matches C# `Yukiori.Application.Commands.CanonicalJsonHasher` byte-for-byte, including UTF-16 code-unit key sorting (`key.encode("utf-16-be")`), strict duplicate-key rejection, exact decimal normalization without IEEE-754 float rounding, 64-level nesting limit, 1 MiB payload bound, and SHA-256 request hashing.
- **Full-duplex local transports**:
  - `NamedPipeTransport` (Windows): pure `ctypes` + `kernel32` `FILE_FLAG_OVERLAPPED` async full-duplex pipe I/O.
  - `UnixSocketTransport` (Linux/macOS): `socket.AF_UNIX`.
  - `StreamTransport`: wraps binary streams or `socket.socketpair()` for deterministic offline testing and custom embeddings.
- **Six host command domains**: typed helpers covering all 34 commands (`character.*`, `motion.*`, `camera.*`, `lighting.*`, `scene.*`, `export.*`), plus `get_receipt()`, `replay_events_since()`, `subscribe_events()` (with built-in `LateResponseGuard`), and `ping()`.

## Quick Usage

```python
from yukiori_commands import NamedPipeTransport, YukioriCommandClient

with YukioriCommandClient(transport_factory=lambda: NamedPipeTransport("yukiori-cmd-example"),
                          max_idempotent_retry_attempts=2) as client:
    session = client.connect(token="<session-token-from-host>")
    snapshot = client.get_scene_snapshot()
    print(session.caller_id, snapshot.revision)
```

## Retries and document changes

A replay returns the **original** result and revision. The client's revision guard follows the
current host head from new responses, ping, and ordered events. After a subscription reports a
gap (including a local queue overflow), read a fresh snapshot before continuing.
Replay pages can be smaller than the requested count to fit the wire frame. When
`has_more` is true, continue after the last returned sequence. An oversized single
event or subscription backlog requires a snapshot.

A `FrameTooLarge` receipt error can follow a committed command. Check the current
host state and do not retry the operation to retrieve the oversized result.

Use a new command ID for each operation. On a single live ledger the default limits are 1,024
completed receipts and 4,096 additional retired IDs. A different payload for a retained ID or
a submission for a retired ID fails with IdempotencyConflict. On automatic reconnect the SDK
keeps the first observed target and recovery window. A retained result is replayable, but an
unknown ID from an expired window requires SnapshotResyncRequired recovery. Inspect the
receipt and current snapshot before deciding whether to issue a new command.

There is no durable deduplication across restarts or after both limits. A manual submission
with a forgotten ID and no original window is indistinguishable from a new operation. Avoid
blind manual retries. Pass document_id and expected_revision for edits based on a specific
snapshot. Window checks require a host that advertises recoveryWindow.

## Security Boundary Notice

Local IPC (`PipeOptions.CurrentUserOnly` NamedPipe on Windows or owner-only Unix domain socket on POSIX) paired with a 32-byte CSPRNG session token enforces a **cross-process boundary**, **current-user ACL**, **constant-time token authentication**, and **server-authoritative least-privilege scope clamping** (clients cannot escalate scopes on the wire).

However, another process running under the **same OS user account** with debugging or process-memory inspection privileges is **not** isolated by an OS-level security sandbox. Never log or commit session tokens.

## Running the Unit Tests

From the repository root:

```bash
python -m unittest discover -s sdk/python/yukiori_commands/tests -v
```

## License

MPL-2.0 (see repository `LICENSE`). Local verification artifacts are not authorized for public package release.
