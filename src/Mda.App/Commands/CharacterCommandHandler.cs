// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application.Commands;
using Yukiori.Plugins.Contracts;

namespace Mda.App.Commands;

/// <summary>
/// Host command handler for the <c>character.*</c> domain:
/// list, add, remove, transform, rename, visibility, and model purpose/role.
/// Uses least-privilege <see cref="PluginCapabilities.WorkspaceRead"/> and <see cref="PluginCapabilities.WorkspaceScene"/>.
/// </summary>
public sealed class CharacterCommandHandler : IHostCommandDomainHandler
{
    public const string ListCommand = "character.list";
    public const string AddCommand = "character.add";
    public const string RemoveCommand = "character.remove";
    public const string TransformCommand = "character.transform";
    public const string RenameCommand = "character.rename";
    public const string VisibilityCommand = "character.visibility";
    public const string PurposeCommand = "character.purpose";

    public IReadOnlyList<HostCommandRegistration> GetRegistrations() =>
    [
        new(ListCommand, CommandDomainScopes.CharacterRead, HandleListAsync),
        new(AddCommand, CommandDomainScopes.CharacterWrite, HandleAddAsync) { PayloadType = typeof(AddCharacterPayload) },
        new(RemoveCommand, CommandDomainScopes.CharacterWrite, HandleRemoveAsync) { PayloadType = typeof(RemoveCharacterPayload) },
        new(TransformCommand, CommandDomainScopes.CharacterWrite, HandleTransformAsync) { PayloadType = typeof(TransformCharacterPayload) },
        new(RenameCommand, CommandDomainScopes.CharacterWrite, HandleRenameAsync) { PayloadType = typeof(RenameCharacterPayload) },
        new(VisibilityCommand, CommandDomainScopes.CharacterWrite, HandleVisibilityAsync) { PayloadType = typeof(VisibilityCharacterPayload) },
        new(PurposeCommand, CommandDomainScopes.CharacterWrite, HandlePurposeAsync) { PayloadType = typeof(PurposeCharacterPayload) }
    ];

    private static async ValueTask<CommandTargetOutcome> HandleListAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        HostCommandJson.EnsureEmptyObject(context.CanonicalPayloadJson);
        WorkspaceSnapshot snapshot = await execution.CaptureVerifiedSnapshotAsync(
            context.Envelope.CallerId,
            cancellationToken).ConfigureAwait(false);
        var models = snapshot.Scene.Models.Select(static m => new
        {
            objectId = m.ObjectId,
            name = m.Name,
            sourcePath = m.SourcePath,
            role = m.Role,
            environmentIndoor = m.EnvironmentIndoor,
            visible = m.Visible,
            position = HostCommandJson.ToArray(m.Position),
            rotation = HostCommandJson.ToArray(m.Rotation),
            scale = m.Scale,
            boneCount = m.Bones.Count,
            morphCount = m.Morphs.Count,
            materialCount = m.Materials.Count
        }).ToArray();

        return new CommandTargetOutcome(
            HostCommandJson.Serialize(new { models }),
            AdvancesRevision: false,
            EmitEvent: false);
    }

    private static async ValueTask<CommandTargetOutcome> HandleAddAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        AddCharacterPayload payload = HostCommandJson.Deserialize<AddCharacterPayload>(context.CanonicalPayloadJson);
        string sourcePath = HostCommandJson.RequireNonBlank(payload.SourcePath, "sourcePath");
        if (payload.Name is not null && string.IsNullOrWhiteSpace(payload.Name))
            throw HostCommandJson.RejectInvalidPayload("Field 'name' cannot be whitespace when provided.");

        WorkspaceModelRole role = payload.Role ?? WorkspaceModelRole.Unspecified;
        if (!Enum.IsDefined(role))
            throw HostCommandJson.RejectInvalidPayload($"Field 'role' has unsupported value '{role}'.");

        Vector3? position = payload.Position is null ? null : HostCommandJson.RequireVector3(payload.Position, "position");
        Quaternion? rotation = payload.Rotation is null ? null : HostCommandJson.RequireNormalizedQuaternion(payload.Rotation, "rotation");
        float scale = payload.Scale.HasValue
            ? HostCommandJson.RequirePositiveFiniteFloat(payload.Scale, "scale")
            : 1f;

        var request = new WorkspaceAddModelRequest(
            sourcePath,
            payload.Name,
            role,
            payload.EnvironmentIndoor,
            position,
            rotation,
            scale);

        ModelSnapshot added = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.CharacterWriteCapabilities,
            $"Command: {AddCommand}",
            tx => tx.AddModelAsync(request, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        string resultJson = HostCommandJson.Serialize(new
        {
            objectId = added.ObjectId,
            name = added.Name,
            role = added.Role,
            environmentIndoor = added.EnvironmentIndoor,
            visible = added.Visible,
            position = HostCommandJson.ToArray(added.Position),
            rotation = HostCommandJson.ToArray(added.Rotation),
            scale = added.Scale
        });

        return new CommandTargetOutcome(resultJson);
    }

    private static async ValueTask<CommandTargetOutcome> HandleRemoveAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        RemoveCharacterPayload payload = HostCommandJson.Deserialize<RemoveCharacterPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");

        await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.CharacterWriteCapabilities,
            $"Command: {RemoveCommand}",
            tx =>
            {
                tx.RemoveModel(objectId);
                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new { objectId, removed = true }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleTransformAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        TransformCharacterPayload payload = HostCommandJson.Deserialize<TransformCharacterPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        Vector3 position = HostCommandJson.RequireVector3(payload.Position, "position");
        Quaternion? requestedRotation = payload.Rotation is null
            ? null
            : HostCommandJson.RequireNormalizedQuaternion(payload.Rotation, "rotation");
        float? requestedScale = payload.Scale.HasValue
            ? HostCommandJson.RequirePositiveFiniteFloat(payload.Scale, "scale")
            : null;

        ModelSnapshot updated = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.CharacterWriteCapabilities,
            $"Command: {TransformCommand}",
            tx =>
            {
                ModelSnapshot? existing = tx.Snapshot.Scene.Models.FirstOrDefault(m => m.ObjectId == objectId);
                Quaternion effectiveRotation = requestedRotation ?? existing?.Rotation ?? Quaternion.Identity;
                float effectiveScale = requestedScale ?? existing?.Scale ?? 1f;
                tx.SetModelTransform(objectId, position, effectiveRotation, effectiveScale);
                return ValueTask.FromResult(tx.Snapshot.Scene.Models.Single(m => m.ObjectId == objectId));
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            objectId,
            position = HostCommandJson.ToArray(updated.Position),
            rotation = HostCommandJson.ToArray(updated.Rotation),
            scale = updated.Scale
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleRenameAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        RenameCharacterPayload payload = HostCommandJson.Deserialize<RenameCharacterPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        string name = HostCommandJson.RequireNonBlank(payload.Name, "name");

        string storedName = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.CharacterWriteCapabilities,
            $"Command: {RenameCommand}",
            tx =>
            {
                try
                {
                    tx.RenameModel(objectId, name);
                }
                catch (ArgumentException error) when (error.ParamName == nameof(name))
                {
                    throw HostCommandJson.RejectInvalidPayload(error.Message);
                }
                return ValueTask.FromResult(tx.Snapshot.Scene.Models.Single(m => m.ObjectId == objectId).Name);
            },
            cancellationToken).ConfigureAwait(false);

        // A normalized no-op returns a receipt but commits no workspace history step.
        bool applied = execution.RollbackKind == HostCommandRollbackKind.UndoOneStep;
        return new CommandTargetOutcome(
            HostCommandJson.Serialize(new { objectId, name = storedName }),
            AdvancesRevision: applied,
            EmitEvent: applied);
    }

    private static async ValueTask<CommandTargetOutcome> HandleVisibilityAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        VisibilityCharacterPayload payload = HostCommandJson.Deserialize<VisibilityCharacterPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        if (!payload.Visible.HasValue)
            throw HostCommandJson.RejectInvalidPayload("Field 'visible' is required.");
        bool visible = payload.Visible.Value;

        await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.CharacterWriteCapabilities,
            $"Command: {VisibilityCommand}",
            tx =>
            {
                tx.SetModelVisibility(objectId, visible);
                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new { objectId, visible }));
    }

    private static async ValueTask<CommandTargetOutcome> HandlePurposeAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        PurposeCharacterPayload payload = HostCommandJson.Deserialize<PurposeCharacterPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        if (!payload.Role.HasValue || !Enum.IsDefined(payload.Role.Value))
            throw HostCommandJson.RejectInvalidPayload("Field 'role' must be a valid WorkspaceModelRole.");
        WorkspaceModelRole role = payload.Role.Value;
        if (payload.EnvironmentIndoor.HasValue && role != WorkspaceModelRole.Environment)
            throw HostCommandJson.RejectInvalidPayload("Field 'environmentIndoor' is only valid when 'role' is 'Environment'.");

        ModelSnapshot updated = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.CharacterWriteCapabilities,
            $"Command: {PurposeCommand}",
            tx =>
            {
                bool? priorIndoor = tx.Snapshot.Scene.Models.FirstOrDefault(m => m.ObjectId == objectId)?.EnvironmentIndoor;
                bool? effectiveIndoor = role == WorkspaceModelRole.Environment
                    ? (payload.EnvironmentIndoor ?? priorIndoor)
                    : null;
                tx.SetModelPurpose(objectId, role, effectiveIndoor);
                return ValueTask.FromResult(tx.Snapshot.Scene.Models.Single(m => m.ObjectId == objectId));
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            objectId,
            role = updated.Role,
            environmentIndoor = updated.EnvironmentIndoor
        }));
    }

    private sealed record AddCharacterPayload
    {
        public string? SourcePath { get; init; }
        public string? Name { get; init; }
        public WorkspaceModelRole? Role { get; init; }
        public bool? EnvironmentIndoor { get; init; }
        public float[]? Position { get; init; }
        public float[]? Rotation { get; init; }
        public float? Scale { get; init; }
    }

    private sealed record RemoveCharacterPayload
    {
        public Guid? ObjectId { get; init; }
    }

    private sealed record TransformCharacterPayload
    {
        public Guid? ObjectId { get; init; }
        public float[]? Position { get; init; }
        public float[]? Rotation { get; init; }
        public float? Scale { get; init; }
    }

    private sealed record RenameCharacterPayload
    {
        public Guid? ObjectId { get; init; }
        public string? Name { get; init; }
    }

    private sealed record VisibilityCharacterPayload
    {
        public Guid? ObjectId { get; init; }
        public bool? Visible { get; init; }
    }

    private sealed record PurposeCharacterPayload
    {
        public Guid? ObjectId { get; init; }
        public WorkspaceModelRole? Role { get; init; }
        public bool? EnvironmentIndoor { get; init; }
    }
}
