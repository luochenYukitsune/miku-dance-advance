// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Mcp;

/// <summary>
/// Supported MCP wire protocol revision identifiers.
/// </summary>
public static class McpProtocolVersions
{
    public const string V20250326 = "2025-03-26";
    public const string V20241105 = "2024-11-05";
    public const string Latest = V20250326;

    public static IReadOnlyList<string> Supported { get; } = [V20250326, V20241105];

    public static bool IsSupported(string? version) =>
        string.Equals(version, V20250326, StringComparison.Ordinal) ||
        string.Equals(version, V20241105, StringComparison.Ordinal);
}

/// <summary>
/// Lifecycle state of an <see cref="McpSession"/>.
/// </summary>
public enum McpSessionState
{
    Created = 0,
    Initializing = 1,
    Ready = 2,
    Closed = 3
}

/// <summary>
/// Peer metadata supplied by an MCP client during <c>initialize</c>.
/// </summary>
public sealed record McpPeerInfo(string Name, string Version);

/// <summary>
/// Configuration options controlling MCP session handshake and server metadata.
/// </summary>
public sealed record McpSessionOptions(
    bool RequireInitializedNotification = true,
    string ServerName = "Yukiori.Mcp",
    string ServerVersion = "1.0.0")
{
    public static McpSessionOptions Default { get; } = new();

    /// <summary>Require an explicit command id and document revision before authorizing a write.</summary>
    public bool RequireWriteTarget { get; init; }
}

/// <summary>
/// Thread-safe MCP session holding lifecycle state (<c>Created -> Initializing -> Ready -> Closed</c>),
/// immutable caller identity, and the host-controlled <see cref="McpAuthorizationPolicy"/> boundary.
/// </summary>
/// <remarks>
/// Security boundary note: <see cref="McpSession"/> enforces functional authorization and confirmation
/// isolation within the application layer. When hosted in-process, it does not provide an OS process sandbox;
/// host-only operations (<see cref="UpdatePolicy"/>, <see cref="Close"/>, and confirmation approval) must
/// never be exposed over the untrusted JSON-RPC transport.
/// </remarks>
public sealed class McpSession : IDisposable
{
    private readonly Lock _gate = new();
    private readonly TimeProvider _timeProvider;
    private readonly IMcpConfirmationHostAuthority? _confirmationAuthority;
    private McpSessionState _state;
    private McpAuthorizationPolicy _policy;
    private string? _negotiatedProtocolVersion;
    private McpPeerInfo? _clientInfo;
    private DateTimeOffset? _initializedAtUtc;
    private DateTimeOffset? _closedAtUtc;
    private long _policyGeneration;

    public string SessionId { get; }
    public string CallerId { get; }
    public McpSessionOptions Options { get; }
    public McpPeerInfo ServerInfo { get; }
    public DateTimeOffset CreatedAtUtc { get; }

    public McpSession(
        string callerId,
        McpAuthorizationPolicy? initialPolicy = null,
        string? sessionId = null,
        McpSessionOptions? options = null,
        IMcpConfirmationHostAuthority? confirmationAuthority = null,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(callerId))
            throw new ArgumentException("CallerId must not be empty or whitespace.", nameof(callerId));

        Options = options ?? McpSessionOptions.Default;
        if (string.IsNullOrWhiteSpace(Options.ServerName))
            throw new ArgumentException("ServerName must not be blank.", nameof(options));
        if (string.IsNullOrWhiteSpace(Options.ServerVersion))
            throw new ArgumentException("ServerVersion must not be blank.", nameof(options));

        _timeProvider = timeProvider ?? TimeProvider.System;
        _confirmationAuthority = confirmationAuthority;
        _policy = initialPolicy ?? McpAuthorizationPolicy.ReadOnly;
        _state = McpSessionState.Created;

        SessionId = string.IsNullOrWhiteSpace(sessionId) ? GenerateSessionId() : sessionId.Trim();
        CallerId = callerId.Trim();
        ServerInfo = new McpPeerInfo(Options.ServerName.Trim(), Options.ServerVersion.Trim());
        CreatedAtUtc = _timeProvider.GetUtcNow();
    }

    public McpSessionState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public McpAuthorizationPolicy Policy
    {
        get
        {
            lock (_gate)
            {
                return _policy;
            }
        }
    }

    public long PolicyGeneration
    {
        get
        {
            lock (_gate)
            {
                return _policyGeneration;
            }
        }
    }

    public string? NegotiatedProtocolVersion
    {
        get
        {
            lock (_gate)
            {
                return _negotiatedProtocolVersion;
            }
        }
    }

    public McpPeerInfo? ClientInfo
    {
        get
        {
            lock (_gate)
            {
                return _clientInfo;
            }
        }
    }

    public DateTimeOffset? InitializedAtUtc
    {
        get
        {
            lock (_gate)
            {
                return _initializedAtUtc;
            }
        }
    }

    public DateTimeOffset? ClosedAtUtc
    {
        get
        {
            lock (_gate)
            {
                return _closedAtUtc;
            }
        }
    }

    /// <summary>
    /// Host-controlled policy update (upgrade or downgrade). Cancels any pending or unconsumed
    /// confirmation challenges bound to this session so approvals cannot cross authorization tiers.
    /// </summary>
    public void UpdatePolicy(McpAuthorizationPolicy newPolicy)
    {
        ArgumentNullException.ThrowIfNull(newPolicy);

        lock (_gate)
        {
            if (_state == McpSessionState.Closed)
                throw new InvalidOperationException($"Cannot update policy on closed MCP session '{SessionId}'.");

            _policy = newPolicy;
            _policyGeneration++;
        }

        _confirmationAuthority?.CancelForSession(SessionId, "Session authorization policy changed.");
    }

    /// <summary>
    /// Evaluates tool authorization against the session's active policy snapshot.
    /// </summary>
    public McpAuthorizationDecision AuthorizeTool(McpToolDescriptor tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        return Policy.Evaluate(tool);
    }

    /// <summary>
    /// Returns true when the active policy covers the scopes required to access a command receipt.
    /// </summary>
    public bool CanAccessReceipt(CommandScopeSet requiredScopes) => Policy.CoversScopes(requiredScopes);

    /// <summary>
    /// Transitions <c>Created -> Initializing</c> (or directly to <c>Ready</c> when
    /// <see cref="McpSessionOptions.RequireInitializedNotification"/> is false).
    /// </summary>
    public bool TryBeginInitialize(string protocolVersion, McpPeerInfo? clientInfo, out McpError? error)
    {
        lock (_gate)
        {
            if (_state == McpSessionState.Closed)
            {
                error = new McpError(McpErrorCode.SessionClosed, $"MCP session '{SessionId}' is closed.");
                return false;
            }

            if (_state != McpSessionState.Created)
            {
                error = new McpError(McpErrorCode.InvalidRequest, $"MCP session '{SessionId}' is already initialized.");
                return false;
            }

            if (!McpProtocolVersions.IsSupported(protocolVersion))
            {
                string safeVersion = TruncateForError(protocolVersion, maxLength: 64);
                error = new McpError(
                    McpErrorCode.UnsupportedProtocolVersion,
                    $"MCP protocol version '{safeVersion}' is not supported. Supported versions: {string.Join(", ", McpProtocolVersions.Supported)}.");
                return false;
            }

            _negotiatedProtocolVersion = protocolVersion;
            _clientInfo = clientInfo;
            if (Options.RequireInitializedNotification)
            {
                _state = McpSessionState.Initializing;
            }
            else
            {
                _state = McpSessionState.Ready;
                _initializedAtUtc = _timeProvider.GetUtcNow();
            }

            error = null;
            return true;
        }
    }

    /// <summary>
    /// Completes the MCP handshake upon receiving <c>notifications/initialized</c>.
    /// </summary>
    public bool TryMarkInitialized(out McpError? error)
    {
        lock (_gate)
        {
            if (_state == McpSessionState.Closed)
            {
                error = new McpError(McpErrorCode.SessionClosed, $"MCP session '{SessionId}' is closed.");
                return false;
            }

            if (_state == McpSessionState.Created)
            {
                error = new McpError(McpErrorCode.NotInitialized, $"MCP session '{SessionId}' has not completed 'initialize'.");
                return false;
            }

            if (_state == McpSessionState.Initializing)
            {
                _state = McpSessionState.Ready;
                _initializedAtUtc = _timeProvider.GetUtcNow();
            }

            error = null;
            return true;
        }
    }

    /// <summary>
    /// Verifies that the session is currently ready for tool discovery and invocation.
    /// </summary>
    public bool TryEnsureReady(out McpError? error)
    {
        lock (_gate)
        {
            if (_state == McpSessionState.Closed)
            {
                error = new McpError(McpErrorCode.SessionClosed, $"MCP session '{SessionId}' is closed.");
                return false;
            }

            if (_state != McpSessionState.Ready)
            {
                error = new McpError(McpErrorCode.NotInitialized, $"MCP session '{SessionId}' is not ready (state: {_state}).");
                return false;
            }

            error = null;
            return true;
        }
    }

    /// <summary>
    /// Idempotently closes this session and cancels any pending or unconsumed confirmation challenges.
    /// </summary>
    public bool Close()
    {
        bool transitioned;
        lock (_gate)
        {
            if (_state == McpSessionState.Closed)
                return false;

            _state = McpSessionState.Closed;
            _closedAtUtc = _timeProvider.GetUtcNow();
            transitioned = true;
        }

        if (transitioned)
            _confirmationAuthority?.CancelForSession(SessionId, "MCP session closed.");

        return transitioned;
    }

    public void Dispose() => Close();

    private static string TruncateForError(string? value, int maxLength)
    {
        if (value is null)
            return "<null>";
        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }

    private static string GenerateSessionId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        string id = "mcp_" + Convert.ToHexStringLower(bytes);
        CryptographicOperations.ZeroMemory(bytes);
        return id;
    }
}
