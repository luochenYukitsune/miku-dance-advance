// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Frozen;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Application.Commands;
using Yukiori.Plugins.Contracts;

namespace Mda.App.Commands;

internal enum HostCommandRollbackKind
{
    None = 0,
    UndoOneStep = 1,
    RedoOneStep = 2
}

/// <summary>
/// Per-command execution helper that bridges least-privilege scoped workspace services
/// and records exact single-step undo state for precise cancellation rollback.
/// </summary>
public sealed class HostCommandExecution
{
    private readonly ICommandHostAdapter _host;

    internal HostCommandExecution(string commandId, string expectedDocumentId, ICommandHostAdapter host)
    {
        CommandId = commandId;
        ExpectedDocumentId = expectedDocumentId;
        _host = host;
    }

    public string CommandId { get; }
    public string ExpectedDocumentId { get; }
    public ICommandHostAdapter Host => _host;
    internal HostCommandRollbackKind RollbackKind { get; private set; }
    internal CommandHostHistoryToken CommitToken { get; private set; }

    public IWorkspaceService CreateScopedWorkspace(string callerId, IReadOnlySet<string> capabilities)
        => _host.CreateScopedWorkspaceService(callerId, capabilities);

    internal Guid RequireExpectedDocumentGuid()
    {
        if ((!Guid.TryParseExact(ExpectedDocumentId, "D", out Guid parsed)
                && !Guid.TryParse(ExpectedDocumentId, out parsed))
            || parsed == Guid.Empty)
        {
            throw new CommandRejectedException(new CommandError(
                CommandErrorCode.RevisionConflict,
                $"Command target document '{ExpectedDocumentId}' is not a valid host document identifier."));
        }

        return parsed;
    }

    internal async ValueTask<WorkspaceSnapshot> CaptureVerifiedSnapshotAsync(
        string callerId,
        CancellationToken cancellationToken)
    {
        Guid expectedDocumentId = RequireExpectedDocumentGuid();
        IWorkspaceService ws = CreateScopedWorkspace(callerId, CommandDomainScopes.ReadOnlyCapabilities);
        WorkspaceSnapshot snapshot = await ws.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.DocumentId != expectedDocumentId)
        {
            throw new CommandRejectedException(new CommandError(
                CommandErrorCode.RevisionConflict,
                $"Active workspace document '{snapshot.DocumentId:D}' no longer matches command target document '{expectedDocumentId:D}'."));
        }

        return snapshot;
    }

    internal void MarkCommittedUndoStep(CommandHostHistoryToken commitToken)
    {
        if (RollbackKind != HostCommandRollbackKind.None)
            throw new InvalidOperationException($"Command '{CommandId}' attempted to record multiple workspace rollback steps.");
        RollbackKind = HostCommandRollbackKind.UndoOneStep;
        CommitToken = commitToken;
    }

    internal void MarkCommittedRedoRollback(CommandHostHistoryToken commitToken)
    {
        if (RollbackKind != HostCommandRollbackKind.None)
            throw new InvalidOperationException($"Command '{CommandId}' attempted to record multiple workspace rollback steps.");
        RollbackKind = HostCommandRollbackKind.RedoOneStep;
        CommitToken = commitToken;
    }

    public async ValueTask<TResult> ExecuteWorkspaceEditAsync<TResult>(
        string callerId,
        IReadOnlySet<string> capabilities,
        string undoDescription,
        Func<IWorkspaceTransaction, ValueTask<TResult>> action,
        CancellationToken cancellationToken)
    {
        if (RollbackKind != HostCommandRollbackKind.None)
            throw new InvalidOperationException($"Command '{CommandId}' attempted to record multiple workspace rollback steps.");

        Guid expectedDocumentId = RequireExpectedDocumentGuid();
        IWorkspaceService service = _host.CreateScopedWorkspaceService(callerId, capabilities);
        TResult captured = default!;
        bool actionCompleted = false;
        CommandHostEditBaseline baseline = default;
        bool baselineCaptured = false;
        CommandHostHistoryToken? committedToken = null;
        ExceptionDispatchInfo? callbackException = null;

        WorkspaceEditResult editResult = await service.EditAsync(
            undoDescription,
            async tx =>
            {
                try
                {
                    // Atomically capture DocumentId, revision, and history stack top inside the live
                    // UI-owner EditAsync transaction BEFORE invoking the command's mutation delegate.
                    // Record the rollback token synchronously upon commit before editGate releases.
                    baseline = _host.CaptureActiveEditBaseline(tx, token =>
                    {
                        committedToken = token;
                        MarkCommittedUndoStep(token);
                    });
                    baselineCaptured = true;

                    if (baseline.DocumentId != expectedDocumentId)
                    {
                        throw new CommandRejectedException(new CommandError(
                            CommandErrorCode.RevisionConflict,
                            $"Active workspace document '{baseline.DocumentId:D}' no longer matches command target document '{expectedDocumentId:D}'."));
                    }

                    captured = await action(tx).ConfigureAwait(false);
                    actionCompleted = true;
                }
                catch (Exception ex)
                {
                    callbackException = ExceptionDispatchInfo.Capture(ex);
                    throw;
                }
            },
            cancellationToken).ConfigureAwait(false);

        if (callbackException is not null)
            callbackException.Throw();

        if (!editResult.Succeeded)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException(editResult.ErrorMessage ?? $"Workspace edit '{undoDescription}' failed.");
        }

        // Fallback for custom ICommandHostAdapter implementations that do not invoke onCommitted:
        // record UndoOneStep only when this EditAsync advanced the edit revision on the same document.
        if (!committedToken.HasValue
            && actionCompleted
            && baselineCaptured
            && editResult.Revision > baseline.PluginEditRevision)
        {
            MarkCommittedUndoStep(new CommandHostHistoryToken(
                baseline.DocumentId,
                HistoryVersion: baseline.HistoryToken.HistoryVersion,
                TopUndoEntryId: 0,
                TopRedoEntryId: 0,
                HasExactHistoryIdentity: false));
        }

        return captured;
    }
}

/// <summary>
/// Registration metadata and executor delegate for a single host command.
/// </summary>
public sealed record HostCommandRegistration(
    string CommandName,
    string RequiredScope,
    Func<CommandExecutionContext, HostCommandExecution, CancellationToken, ValueTask<CommandTargetOutcome>> ExecuteAsync)
{
    // Protocol adapters describe the same DTO that the handler deserializes.
    internal Type PayloadType { get; init; } = typeof(EmptyCommandPayload);
}

/// <summary>
/// Contract implemented by each of the 6 host command domain handlers.
/// </summary>
public interface IHostCommandDomainHandler
{
    IReadOnlyList<HostCommandRegistration> GetRegistrations();
}

internal sealed record EmptyCommandPayload;

/// <summary>
/// Strict JSON codec and numeric/vector validators shared by all 6 host command handlers.
/// Enforces <see cref="JsonUnmappedMemberHandling.Disallow"/> and finite floating-point checks.
/// </summary>
internal static class HostCommandJson
{
    internal static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        Converters = { new JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false) }
    };

    internal static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public static T Deserialize<T>(string canonicalPayloadJson)
    {
        try
        {
            T? payload = JsonSerializer.Deserialize<T>(canonicalPayloadJson, ReadOptions);
            if (payload is null)
                throw RejectInvalidPayload("Command payload must be a JSON object.");
            return payload;
        }
        catch (CommandRejectedException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new CommandRejectedException(
                new CommandError(CommandErrorCode.InvalidPayload, "Command payload failed schema validation.", ex.Message),
                ex);
        }
    }

    public static void EnsureEmptyObject(string canonicalPayloadJson)
        => _ = Deserialize<EmptyCommandPayload>(canonicalPayloadJson);

    public static string Serialize<T>(T value)
        => JsonSerializer.Serialize(value, WriteOptions);

    public static CommandRejectedException RejectInvalidPayload(string message, string? details = null)
        => new(new CommandError(CommandErrorCode.InvalidPayload, message, details));

    public static Guid RequireGuid(Guid? value, string fieldName)
    {
        if (!value.HasValue || value.Value == Guid.Empty)
            throw RejectInvalidPayload($"Field '{fieldName}' must be a non-empty GUID.");
        return value.Value;
    }

    public static Guid? OptionalGuid(Guid? value, string fieldName)
    {
        if (value.HasValue && value.Value == Guid.Empty)
            throw RejectInvalidPayload($"Field '{fieldName}' cannot be an empty GUID when provided.");
        return value;
    }

    public static string RequireNonBlank(string? value, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw RejectInvalidPayload($"Field '{fieldName}' must not be empty or whitespace.");
        return value;
    }

    public static float RequireFiniteFloat(float? value, string fieldName)
    {
        if (!value.HasValue || !float.IsFinite(value.Value))
            throw RejectInvalidPayload($"Field '{fieldName}' must be a finite number.");
        return value.Value;
    }

    public static float RequireFiniteFloat(float value, string fieldName)
    {
        if (!float.IsFinite(value))
            throw RejectInvalidPayload($"Field '{fieldName}' must be a finite number.");
        return value;
    }

    public static double RequireFiniteDouble(double? value, string fieldName)
    {
        if (!value.HasValue || !double.IsFinite(value.Value))
            throw RejectInvalidPayload($"Field '{fieldName}' must be a finite number.");
        return value.Value;
    }

    public static float RequirePositiveFiniteFloat(float? value, string fieldName)
    {
        float v = RequireFiniteFloat(value, fieldName);
        if (v <= 0f)
            throw RejectInvalidPayload($"Field '{fieldName}' must be strictly positive.");
        return v;
    }

    public static float RequireNonNegativeFiniteFloat(float? value, string fieldName)
    {
        float v = RequireFiniteFloat(value, fieldName);
        if (v < 0f)
            throw RejectInvalidPayload($"Field '{fieldName}' cannot be negative.");
        return v;
    }

    public static Vector2 RequireVector2(float[]? values, string fieldName)
    {
        if (values is null || values.Length != 2)
            throw RejectInvalidPayload($"Field '{fieldName}' must be a 2-element finite float array.");
        float x = RequireFiniteFloat(values[0], $"{fieldName}[0]");
        float y = RequireFiniteFloat(values[1], $"{fieldName}[1]");
        return new Vector2(x, y);
    }

    public static Vector3 RequireVector3(float[]? values, string fieldName)
    {
        if (values is null || values.Length != 3)
            throw RejectInvalidPayload($"Field '{fieldName}' must be a 3-element finite float array.");
        float x = RequireFiniteFloat(values[0], $"{fieldName}[0]");
        float y = RequireFiniteFloat(values[1], $"{fieldName}[1]");
        float z = RequireFiniteFloat(values[2], $"{fieldName}[2]");
        return new Vector3(x, y, z);
    }

    public static Vector3 RequireNonNegativeVector3(float[]? values, string fieldName)
    {
        Vector3 v = RequireVector3(values, fieldName);
        if (v.X < 0f || v.Y < 0f || v.Z < 0f)
            throw RejectInvalidPayload($"Field '{fieldName}' components cannot be negative.");
        return v;
    }

    public static Vector4 RequireVector4(float[]? values, string fieldName)
    {
        if (values is null || values.Length != 4)
            throw RejectInvalidPayload($"Field '{fieldName}' must be a 4-element finite float array.");
        float x = RequireFiniteFloat(values[0], $"{fieldName}[0]");
        float y = RequireFiniteFloat(values[1], $"{fieldName}[1]");
        float z = RequireFiniteFloat(values[2], $"{fieldName}[2]");
        float w = RequireFiniteFloat(values[3], $"{fieldName}[3]");
        return new Vector4(x, y, z, w);
    }

    public static Quaternion RequireNormalizedQuaternion(float[]? values, string fieldName)
    {
        if (values is null || values.Length != 4)
            throw RejectInvalidPayload($"Field '{fieldName}' must be a 4-element finite float array [x, y, z, w].");
        float x = RequireFiniteFloat(values[0], $"{fieldName}[0]");
        float y = RequireFiniteFloat(values[1], $"{fieldName}[1]");
        float z = RequireFiniteFloat(values[2], $"{fieldName}[2]");
        float w = RequireFiniteFloat(values[3], $"{fieldName}[3]");
        var q = new Quaternion(x, y, z, w);
        float lenSq = q.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= 1e-12f)
            throw RejectInvalidPayload($"Field '{fieldName}' must be a non-zero finite quaternion.");
        return Quaternion.Normalize(q);
    }

    public static float[] ToArray(Vector2 v) => [v.X, v.Y];
    public static float[] ToArray(Vector3 v) => [v.X, v.Y, v.Z];
    public static float[] ToArray(Vector4 v) => [v.X, v.Y, v.Z, v.W];
    public static float[] ToArray(Quaternion q) => [q.X, q.Y, q.Z, q.W];
}

/// <summary>
/// Single-owner host command router implementing <see cref="ICommandExecutionTarget"/> for
/// <see cref="UnifiedCommandCoordinator"/> across all 6 host domains (character, motion, camera,
/// lighting, scene, export). Enforces scope authorization, least-privilege workspace capabilities,
/// and exact single-step cancellation rollback when (and only when) a command committed 1 undo step
/// on an unchanged <see cref="ICommandHostAdapter.DocumentId"/>.
/// </summary>
public sealed class HostCommandDispatcher : ICommandExecutionTarget
{
    private readonly ICommandHostAdapter _host;
    private readonly FrozenDictionary<string, HostCommandRegistration> _registrations;
    private HostCommandExecution? _activeExecution;
    private ProjectRevisionState? Revisions { get; init; }

    public HostCommandDispatcher(ICommandHostAdapter host)
        : this(host, CreateDefaultHandlers())
    {
    }

    public HostCommandDispatcher(ICommandHostAdapter host, IEnumerable<IHostCommandDomainHandler> domainHandlers)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        ArgumentNullException.ThrowIfNull(domainHandlers);

        var map = new Dictionary<string, HostCommandRegistration>(StringComparer.Ordinal);
        foreach (IHostCommandDomainHandler handler in domainHandlers)
        {
            ArgumentNullException.ThrowIfNull(handler);
            IReadOnlyList<HostCommandRegistration> registrations = handler.GetRegistrations()
                ?? throw new ArgumentException($"Domain handler '{handler.GetType().FullName}' returned null registrations.", nameof(domainHandlers));
            foreach (HostCommandRegistration registration in registrations)
            {
                if (registration is null)
                    throw new ArgumentException($"Domain handler '{handler.GetType().FullName}' returned a null command registration.", nameof(domainHandlers));
                if (string.IsNullOrWhiteSpace(registration.CommandName))
                    throw new ArgumentException("Registered command name must not be blank.", nameof(domainHandlers));
                if (string.IsNullOrWhiteSpace(registration.RequiredScope))
                    throw new ArgumentException($"Command '{registration.CommandName}' must specify a required scope.", nameof(domainHandlers));
                if (registration.ExecuteAsync is null)
                    throw new ArgumentException($"Command '{registration.CommandName}' must specify an executor delegate.", nameof(domainHandlers));
                if (!map.TryAdd(registration.CommandName, registration))
                    throw new ArgumentException($"Duplicate host command registration '{registration.CommandName}'.", nameof(domainHandlers));
            }
        }

        _registrations = map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public IReadOnlyCollection<string> RegisteredCommands => _registrations.Keys;

    public bool TryGetRequiredScope(string commandName, out string requiredScope)
    {
        if (_registrations.TryGetValue(commandName, out HostCommandRegistration? registration))
        {
            requiredScope = registration.RequiredScope;
            return true;
        }

        requiredScope = string.Empty;
        return false;
    }

    public static IReadOnlyList<IHostCommandDomainHandler> CreateDefaultHandlers() =>
    [
        new CharacterCommandHandler(),
        new MotionCommandHandler(),
        new CameraCommandHandler(),
        new LightingCommandHandler(),
        new SceneCommandHandler(),
        new ExportCommandHandler()
    ];

    public static UnifiedCommandCoordinator CreateCoordinator(
        ICommandHostAdapter host,
        CommandIdempotencyLedger? ledger = null,
        CommandEventStream? eventStream = null,
        CanonicalJsonOptions? jsonOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        var revisions = new ProjectRevisionState(host.DocumentId.ToString("D"), 0);
        var dispatcher = new HostCommandDispatcher(host) { Revisions = revisions };
        return new UnifiedCommandCoordinator(dispatcher, revisions, ledger, eventStream, jsonOptions, timeProvider);
    }

    public async ValueTask<CommandTargetOutcome> ExecuteAsync(
        CommandExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        _activeExecution = null;

        if (!_registrations.TryGetValue(context.Envelope.CommandName, out HostCommandRegistration? registration))
        {
            throw new CommandRejectedException(new CommandError(
                CommandErrorCode.CommandNotFound,
                $"Unknown host command '{context.Envelope.CommandName}'."));
        }

        if (!context.Envelope.Scopes.Contains(registration.RequiredScope))
        {
            throw new CommandRejectedException(new CommandError(
                CommandErrorCode.Unauthorized,
                $"Caller '{context.Envelope.CallerId}' lacks required scope '{registration.RequiredScope}' for command '{registration.CommandName}'."));
        }

        var target = _host is EditorWorkspaceCommandHostAdapter editor && Revisions is not null
            ? editor.ForRevision(Revisions, context.Envelope.ExpectedRevision)
            : _host;
        var execution = new HostCommandExecution(context.Envelope.CommandId, context.CurrentRevision.DocumentId, target);
        _activeExecution = execution;

        try
        {
            var result = await registration.ExecuteAsync(context, execution, cancellationToken)
                .ConfigureAwait(false);
            if (!result.AdvancesRevision && !result.EmitEvent &&
                target is EditorWorkspaceCommandHostAdapter { ObservedRevision: { } captured })
                return result with { CapturedRevision = captured };
            return result;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new CommandRejectedException(
                new CommandError(CommandErrorCode.Unauthorized, ex.Message),
                ex);
        }
        catch (JsonException ex)
        {
            throw new CommandRejectedException(
                new CommandError(CommandErrorCode.InvalidPayload, "Command payload failed JSON schema validation.", ex.Message),
                ex);
        }
    }

    public async ValueTask RollbackAsync(
        CommandExecutionContext context,
        Exception? failure,
        CancellationToken cancellationToken)
    {
        HostCommandExecution? active = _activeExecution;
        _activeExecution = null;

        if (active is null || !string.Equals(active.CommandId, context.Envelope.CommandId, StringComparison.Ordinal))
            return;

        if (active.RollbackKind == HostCommandRollbackKind.None)
            return;

        // Atomically verify DocumentId and exact history entry identity before rolling back 1 step on the UI owner thread.
        CommandHostRollbackStatus status = active.RollbackKind switch
        {
            HostCommandRollbackKind.UndoOneStep => await _host.TryRollbackUndoOneStepAsync(
                active.CommitToken,
                CancellationToken.None).ConfigureAwait(false),
            HostCommandRollbackKind.RedoOneStep => await _host.TryRollbackRedoOneStepAsync(
                active.CommitToken,
                CancellationToken.None).ConfigureAwait(false),
            _ => CommandHostRollbackStatus.Applied
        };

        if (status != CommandHostRollbackStatus.Applied)
        {
            throw new InvalidOperationException(
                $"Failed to roll back command '{active.CommandId}' via '{active.RollbackKind}' on document '{active.CommitToken.DocumentId:D}' (status: {status}).");
        }
    }
}
