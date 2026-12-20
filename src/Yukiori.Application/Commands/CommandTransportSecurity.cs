// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using System.Text;

namespace Yukiori.Application.Commands;

/// <summary>
/// Cryptographically random session token helper with constant-time comparison and
/// redacted string representation to prevent accidental token leakage in logs or exceptions.
/// </summary>
/// <remarks>
/// Security boundary notice: local IPC (NamedPipe with <c>CurrentUserOnly</c> ACL or
/// user-only Unix domain socket) plus session token authentication enforces a cross-process
/// boundary, same-user access control, and least-privilege scope clamping. However, another
/// process running under the same OS user account with debugging or memory-inspection privileges
/// is NOT isolated by an OS-level security sandbox.
/// </remarks>
public static class CommandSessionToken
{
    public const int DefaultTokenByteLength = 32;

    /// <summary>
    /// Generates a new 32-byte (64 lowercase hex characters) CSPRNG session token.
    /// </summary>
    public static string Generate(int byteLength = DefaultTokenByteLength)
    {
        if (byteLength < 16)
            throw new ArgumentOutOfRangeException(nameof(byteLength), byteLength, "Session token must be at least 16 random bytes.");

        byte[] bytes = RandomNumberGenerator.GetBytes(byteLength);
        try
        {
            return Convert.ToHexStringLower(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>
    /// Compares two session tokens in constant time using SHA-256 digests and
    /// <see cref="CryptographicOperations.FixedTimeEquals"/> so length differences do not leak timing information.
    /// </summary>
    public static bool FixedTimeEquals(string expectedToken, string? providedToken)
    {
        if (string.IsNullOrEmpty(expectedToken) || string.IsNullOrEmpty(providedToken))
            return false;

        byte[] expectedBytes = Encoding.UTF8.GetBytes(expectedToken);
        byte[] providedBytes = Encoding.UTF8.GetBytes(providedToken);
        byte[] expectedDigest = SHA256.HashData(expectedBytes);
        byte[] providedDigest = SHA256.HashData(providedBytes);

        try
        {
            bool digestEqual = CryptographicOperations.FixedTimeEquals(expectedDigest, providedDigest);
            bool exactEqual = expectedBytes.Length == providedBytes.Length
                && CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
            return digestEqual & exactEqual;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedBytes);
            CryptographicOperations.ZeroMemory(providedBytes);
            CryptographicOperations.ZeroMemory(expectedDigest);
            CryptographicOperations.ZeroMemory(providedDigest);
        }
    }
}

/// <summary>
/// Server-authoritative identity and maximum granted scopes bound to an authenticated IPC session.
/// Clients can narrow their scopes per command, but can never escalate above <see cref="GrantedScopes"/>.
/// </summary>
public sealed class CommandSessionPrincipal
{
    public string CallerId { get; }
    public CommandScopeSet GrantedScopes { get; }
    public string? DisplayName { get; }

    public CommandSessionPrincipal(
        string callerId,
        CommandScopeSet grantedScopes,
        string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(callerId))
            throw new ArgumentException("CallerId must not be empty or whitespace.", nameof(callerId));
        ArgumentNullException.ThrowIfNull(grantedScopes);

        CallerId = callerId.Trim();
        GrantedScopes = grantedScopes;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
    }

    /// <summary>
    /// Resolves the effective scopes for an incoming command request.
    /// When <paramref name="requestedScopes"/> is null or empty, the session's <see cref="GrantedScopes"/>
    /// are used. When provided, every requested scope MUST be covered by <see cref="GrantedScopes"/>
    /// or the request is rejected with <see cref="CommandErrorCode.Unauthorized"/>.
    /// </summary>
    public bool TryResolveEffectiveScopes(
        IReadOnlyList<string>? requestedScopes,
        out CommandScopeSet effectiveScopes,
        out CommandError? error)
    {
        if (requestedScopes is null || requestedScopes.Count == 0)
        {
            effectiveScopes = GrantedScopes;
            error = null;
            return true;
        }

        CommandScopeSet requested;
        try
        {
            requested = CommandScopeSet.From(requestedScopes);
        }
        catch (ArgumentException ex)
        {
            effectiveScopes = CommandScopeSet.Empty;
            error = new CommandError(CommandErrorCode.InvalidEnvelope, "Requested scopes contain an empty or whitespace entry.", ex.Message);
            return false;
        }

        if (!GrantedScopes.Covers(requested))
        {
            effectiveScopes = CommandScopeSet.Empty;
            error = new CommandError(
                CommandErrorCode.Unauthorized,
                $"Caller '{CallerId}' requested scopes outside the session's server-granted scope boundary.");
            return false;
        }

        effectiveScopes = requested;
        error = null;
        return true;
    }
}

/// <summary>
/// Authenticates incoming IPC <c>hello</c> handshake tokens into server-authoritative principals.
/// </summary>
public interface ICommandSessionAuthenticator
{
    bool TryAuthenticate(string? token, out CommandSessionPrincipal? principal);
}

/// <summary>
/// Constant-time token authenticator mapping one or more secret session tokens to
/// server-authoritative <see cref="CommandSessionPrincipal"/> bindings.
/// </summary>
public sealed class TokenCommandSessionAuthenticator : ICommandSessionAuthenticator
{
    private readonly (string Token, CommandSessionPrincipal Principal)[] _bindings;

    public TokenCommandSessionAuthenticator(string token, CommandSessionPrincipal principal)
        : this([(token, principal)])
    {
    }

    public TokenCommandSessionAuthenticator(IEnumerable<(string Token, CommandSessionPrincipal Principal)> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        var list = new List<(string Token, CommandSessionPrincipal Principal)>();
        foreach (var (token, principal) in bindings)
        {
            if (string.IsNullOrWhiteSpace(token))
                throw new ArgumentException("Session authentication token must not be empty or whitespace.", nameof(bindings));
            if (principal is null)
                throw new ArgumentException("Session principal must not be null.", nameof(bindings));
            list.Add((token, principal));
        }

        if (list.Count == 0)
            throw new ArgumentException("At least one token binding is required.", nameof(bindings));

        _bindings = list.ToArray();
    }

    public bool TryAuthenticate(string? token, out CommandSessionPrincipal? principal)
    {
        CommandSessionPrincipal? matched = null;
        bool anyMatched = false;

        // Evaluate all bindings without early exit to keep lookup timing uniform across entries.
        for (int i = 0; i < _bindings.Length; i++)
        {
            if (CommandSessionToken.FixedTimeEquals(_bindings[i].Token, token))
            {
                matched = _bindings[i].Principal;
                anyMatched = true;
            }
        }

        principal = anyMatched ? matched : null;
        return anyMatched;
    }

    public override string ToString() => $"TokenCommandSessionAuthenticator(Bindings={_bindings.Length}, Tokens=[REDACTED])";
}
