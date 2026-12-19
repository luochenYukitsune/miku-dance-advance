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
