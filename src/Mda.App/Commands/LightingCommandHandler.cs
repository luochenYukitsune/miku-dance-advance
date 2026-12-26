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
/// Host command handler for the <c>lighting.*</c> domain:
/// reading lighting state, main directional light, self-shadow, modern native lights,
/// light groups, and project-level lighting settings.
/// Grants least-privilege <see cref="PluginCapabilities.WorkspaceAnimation"/> for main-light/self-shadow
/// and <see cref="PluginCapabilities.WorkspaceLighting"/> for modern native lighting operations.
/// </summary>
public sealed class LightingCommandHandler : IHostCommandDomainHandler
{
    public const string GetCommand = "lighting.get";
    public const string MainSetCommand = "lighting.main.set";
    public const string SelfShadowSetCommand = "lighting.self_shadow.set";
    public const string NativeAddCommand = "lighting.native.add";
    public const string NativeUpdateCommand = "lighting.native.update";
    public const string NativeRemoveCommand = "lighting.native.remove";
    public const string GroupAddCommand = "lighting.group.add";
    public const string GroupRemoveCommand = "lighting.group.remove";
    public const string SettingsSetCommand = "lighting.settings.set";

    public IReadOnlyList<HostCommandRegistration> GetRegistrations() =>
    [
        new(GetCommand, CommandDomainScopes.LightingRead, HandleGetAsync),
        new(MainSetCommand, CommandDomainScopes.LightingWrite, HandleMainSetAsync) { PayloadType = typeof(MainLightPayload) },
        new(SelfShadowSetCommand, CommandDomainScopes.LightingWrite, HandleSelfShadowSetAsync) { PayloadType = typeof(SelfShadowPayload) },
        new(NativeAddCommand, CommandDomainScopes.LightingWrite, HandleNativeAddAsync) { PayloadType = typeof(NativeLightAddPayload) },
        new(NativeUpdateCommand, CommandDomainScopes.LightingWrite, HandleNativeUpdateAsync) { PayloadType = typeof(NativeLightUpdatePayload) },
        new(NativeRemoveCommand, CommandDomainScopes.LightingWrite, HandleNativeRemoveAsync) { PayloadType = typeof(LightIdPayload) },
        new(GroupAddCommand, CommandDomainScopes.LightingWrite, HandleGroupAddAsync) { PayloadType = typeof(LightGroupAddPayload) },
        new(GroupRemoveCommand, CommandDomainScopes.LightingWrite, HandleGroupRemoveAsync) { PayloadType = typeof(GroupIdPayload) },
        new(SettingsSetCommand, CommandDomainScopes.LightingWrite, HandleSettingsSetAsync) { PayloadType = typeof(LightingSettingsPayload) }
    ];

    private static async ValueTask<CommandTargetOutcome> HandleGetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        HostCommandJson.EnsureEmptyObject(context.CanonicalPayloadJson);
        WorkspaceSnapshot snapshot = await execution.CaptureVerifiedSnapshotAsync(
            context.Envelope.CallerId,
            cancellationToken).ConfigureAwait(false);
        SceneSnapshot scene = snapshot.Scene;

        string resultJson = HostCommandJson.Serialize(new
        {
            mainLight = new
            {
                color = HostCommandJson.ToArray(scene.MainLight.Color),
                direction = HostCommandJson.ToArray(scene.MainLight.Direction)
            },
            selfShadow = new
            {
                mode = scene.SelfShadow.Mode,
                distance = scene.SelfShadow.Distance
            },
            settings = new
            {
                environmentStrength = scene.LightingSettings.EnvironmentStrength,
                exposureEv = scene.LightingSettings.ExposureEv
            },
            nativeLights = scene.NativeLights.Select(static l => new
            {
                lightId = l.Id,
                name = l.Name,
                kind = l.Kind,
                position = HostCommandJson.ToArray(l.Position),
                rotation = HostCommandJson.ToArray(l.Rotation),
                color = HostCommandJson.ToArray(l.Color),
                intensity = l.Intensity,
                range = l.Range,
                innerConeRadians = l.InnerConeRadians,
                outerConeRadians = l.OuterConeRadians,
                enabled = l.Enabled,
                castShadows = l.CastShadows,
                groupId = l.GroupId
            }).ToArray(),
            lightGroups = scene.LightGroups.Select(static g => new
            {
                groupId = g.Id,
                name = g.Name,
                enabled = g.Enabled,
                intensity = g.Intensity
            }).ToArray(),
            skyEnvironment = new
            {
                enabled = scene.SkyEnvironment.Enabled,
                environmentId = scene.SkyEnvironment.EnvironmentId
            }
        });

        return new CommandTargetOutcome(resultJson, AdvancesRevision: false, EmitEvent: false);
    }

    private static async ValueTask<CommandTargetOutcome> HandleMainSetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        MainLightPayload payload = HostCommandJson.Deserialize<MainLightPayload>(context.CanonicalPayloadJson);
        Vector3 color = HostCommandJson.RequireNonNegativeVector3(payload.Color, "color");
        Vector3 direction = HostCommandJson.RequireVector3(payload.Direction, "direction");
        float dirLenSq = direction.LengthSquared();
        if (!float.IsFinite(dirLenSq) || dirLenSq <= 1e-12f)
            throw HostCommandJson.RejectInvalidPayload("Field 'direction' must be a non-zero finite vector.");

        bool registerKeyframe = payload.RegisterKeyframe ?? false;
        var lightPose = new LightSnapshot(color, direction);

        uint? effectiveFrame = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.LightingAnimationCapabilities,
            $"Command: {MainSetCommand}",
            tx =>
            {
                uint? resolvedFrame = registerKeyframe
                    ? (payload.Frame ?? (uint)Math.Max(0, (long)Math.Floor(tx.Snapshot.Playback.CurrentFrame)))
                    : null;
                tx.SetMainLightPose(lightPose, registerKeyframe, tx is WorkspacePluginStagedTransaction ? payload.Frame : resolvedFrame);
                return ValueTask.FromResult(resolvedFrame);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            color = HostCommandJson.ToArray(color),
            direction = HostCommandJson.ToArray(direction),
            registeredKeyframe = registerKeyframe,
            frame = effectiveFrame
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleSelfShadowSetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        SelfShadowPayload payload = HostCommandJson.Deserialize<SelfShadowPayload>(context.CanonicalPayloadJson);
        if (!payload.Mode.HasValue || payload.Mode.Value > 2)
            throw HostCommandJson.RejectInvalidPayload("Field 'mode' must be 0, 1, or 2.");
        float distance = HostCommandJson.RequireNonNegativeFiniteFloat(payload.Distance, "distance");
        bool registerKeyframe = payload.RegisterKeyframe ?? false;

        var pose = new SelfShadowSnapshot(payload.Mode.Value, distance);
        uint? effectiveFrame = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.LightingAnimationCapabilities,
            $"Command: {SelfShadowSetCommand}",
            tx =>
            {
                uint? resolvedFrame = registerKeyframe
                    ? (payload.Frame ?? (uint)Math.Max(0, (long)Math.Floor(tx.Snapshot.Playback.CurrentFrame)))
                    : null;
                tx.SetSelfShadowPose(pose, registerKeyframe, tx is WorkspacePluginStagedTransaction ? payload.Frame : resolvedFrame);
                return ValueTask.FromResult(resolvedFrame);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            mode = pose.Mode,
            distance = pose.Distance,
            registeredKeyframe = registerKeyframe,
            frame = effectiveFrame
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleNativeAddAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        NativeLightAddPayload payload = HostCommandJson.Deserialize<NativeLightAddPayload>(context.CanonicalPayloadJson);
        string name = HostCommandJson.RequireNonBlank(payload.Name, "name");
        if (!payload.Kind.HasValue || !Enum.IsDefined(payload.Kind.Value))
            throw HostCommandJson.RejectInvalidPayload("Field 'kind' must be a valid NativeLightKind.");
        Vector3 position = HostCommandJson.RequireVector3(payload.Position, "position");
        Quaternion rotation = payload.Rotation is null
            ? Quaternion.Identity
            : HostCommandJson.RequireNormalizedQuaternion(payload.Rotation, "rotation");
        Vector3 color = HostCommandJson.RequireNonNegativeVector3(payload.Color, "color");
        float intensity = payload.Intensity.HasValue
            ? HostCommandJson.RequireNonNegativeFiniteFloat(payload.Intensity, "intensity")
            : 1f;
        float range = payload.Range.HasValue
            ? HostCommandJson.RequirePositiveFiniteFloat(payload.Range, "range")
            : 10f;
        float innerCone = payload.InnerConeRadians.HasValue
            ? HostCommandJson.RequireNonNegativeFiniteFloat(payload.InnerConeRadians, "innerConeRadians")
            : 0.35f;
        float outerCone = payload.OuterConeRadians.HasValue
            ? HostCommandJson.RequireNonNegativeFiniteFloat(payload.OuterConeRadians, "outerConeRadians")
            : 0.7f;
        if (innerCone > MathF.PI)
            throw HostCommandJson.RejectInvalidPayload("Field 'innerConeRadians' cannot exceed PI radians.");
        if (outerCone > MathF.PI)
            throw HostCommandJson.RejectInvalidPayload("Field 'outerConeRadians' cannot exceed PI radians.");
        if (outerCone < innerCone)
            throw HostCommandJson.RejectInvalidPayload("Field 'outerConeRadians' must be greater than or equal to 'innerConeRadians'.");

        bool enabled = payload.Enabled ?? true;
        bool castShadows = payload.CastShadows ?? true;
        Guid? groupId = HostCommandJson.OptionalGuid(payload.GroupId, "groupId");

        var descriptor = new NativeLightSnapshot(
            Guid.Empty,
            name,
            payload.Kind.Value,
            position,
            rotation,
            color,
            intensity,
            range,
            innerCone,
            outerCone,
            enabled,
            castShadows,
            groupId);

        Guid createdId = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.LightingNativeCapabilities,
            $"Command: {NativeAddCommand}",
            tx => ValueTask.FromResult(tx.AddNativeLight(descriptor)),
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            lightId = createdId,
            name,
            kind = payload.Kind.Value,
            intensity,
            range,
            enabled
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleNativeUpdateAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        NativeLightUpdatePayload payload = HostCommandJson.Deserialize<NativeLightUpdatePayload>(context.CanonicalPayloadJson);
        Guid lightId = HostCommandJson.RequireGuid(payload.LightId, "lightId");

        if (payload.Name is not null && string.IsNullOrWhiteSpace(payload.Name))
            throw HostCommandJson.RejectInvalidPayload("Field 'name' cannot be whitespace when provided.");
        if (payload.Kind.HasValue && !Enum.IsDefined(payload.Kind.Value))
            throw HostCommandJson.RejectInvalidPayload($"Field 'kind' has unsupported value '{payload.Kind.Value}'.");

        Vector3? position = payload.Position is null ? null : HostCommandJson.RequireVector3(payload.Position, "position");
        Quaternion? rotation = payload.Rotation is null ? null : HostCommandJson.RequireNormalizedQuaternion(payload.Rotation, "rotation");
        Vector3? color = payload.Color is null ? null : HostCommandJson.RequireNonNegativeVector3(payload.Color, "color");
        float? intensity = payload.Intensity.HasValue
            ? HostCommandJson.RequireNonNegativeFiniteFloat(payload.Intensity, "intensity")
            : null;
        float? range = payload.Range.HasValue
            ? HostCommandJson.RequirePositiveFiniteFloat(payload.Range, "range")
            : null;
        float? innerCone = payload.InnerConeRadians.HasValue
            ? HostCommandJson.RequireNonNegativeFiniteFloat(payload.InnerConeRadians, "innerConeRadians")
            : null;
        float? outerCone = payload.OuterConeRadians.HasValue
            ? HostCommandJson.RequireNonNegativeFiniteFloat(payload.OuterConeRadians, "outerConeRadians")
            : null;
        if (innerCone.HasValue && innerCone.Value > MathF.PI)
            throw HostCommandJson.RejectInvalidPayload("Field 'innerConeRadians' cannot exceed PI radians.");
        if (outerCone.HasValue && outerCone.Value > MathF.PI)
            throw HostCommandJson.RejectInvalidPayload("Field 'outerConeRadians' cannot exceed PI radians.");
        if (innerCone.HasValue && outerCone.HasValue && outerCone.Value < innerCone.Value)
            throw HostCommandJson.RejectInvalidPayload("Field 'outerConeRadians' must be greater than or equal to 'innerConeRadians'.");

        Guid? groupId = HostCommandJson.OptionalGuid(payload.GroupId, "groupId");
        bool clearGroup = payload.ClearGroup ?? false;
        if (groupId.HasValue && clearGroup)
            throw HostCommandJson.RejectInvalidPayload("Fields 'groupId' and 'clearGroup=true' cannot be combined.");

        if (payload.Name is null
            && !payload.Kind.HasValue
            && position is null
            && rotation is null
            && color is null
            && !intensity.HasValue
            && !range.HasValue
            && !innerCone.HasValue
            && !outerCone.HasValue
            && !payload.Enabled.HasValue
            && !payload.CastShadows.HasValue
            && !groupId.HasValue
            && !clearGroup)
        {
            throw HostCommandJson.RejectInvalidPayload("At least one mutable light property must be provided.");
        }

        NativeLightSnapshot updated = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.LightingNativeCapabilities,
            $"Command: {NativeUpdateCommand}",
            tx =>
            {
                NativeLightSnapshot? current = tx.Snapshot.Scene.NativeLights.FirstOrDefault(l => l.Id == lightId);
                if (current is null)
                    throw new KeyNotFoundException($"Native light '{lightId:D}' was not found.");

                float mergedInner = innerCone ?? current.InnerConeRadians;
                float mergedOuter = outerCone ?? current.OuterConeRadians;
                if (mergedOuter < mergedInner)
                    throw HostCommandJson.RejectInvalidPayload("Field 'outerConeRadians' must be greater than or equal to 'innerConeRadians'.");

                NativeLightSnapshot merged = current with
                {
                    Name = payload.Name ?? current.Name,
                    Kind = payload.Kind ?? current.Kind,
                    Position = position ?? current.Position,
                    Rotation = rotation ?? current.Rotation,
                    Color = color ?? current.Color,
                    Intensity = intensity ?? current.Intensity,
                    Range = range ?? current.Range,
                    InnerConeRadians = mergedInner,
                    OuterConeRadians = mergedOuter,
                    Enabled = payload.Enabled ?? current.Enabled,
                    CastShadows = payload.CastShadows ?? current.CastShadows,
                    GroupId = clearGroup ? null : (groupId ?? current.GroupId)
                };

                tx.UpdateNativeLight(merged);
                return ValueTask.FromResult(tx.Snapshot.Scene.NativeLights.Single(l => l.Id == lightId));
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            lightId = updated.Id,
            name = updated.Name,
            kind = updated.Kind,
            intensity = updated.Intensity,
            range = updated.Range,
            enabled = updated.Enabled
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleNativeRemoveAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        LightIdPayload payload = HostCommandJson.Deserialize<LightIdPayload>(context.CanonicalPayloadJson);
        Guid lightId = HostCommandJson.RequireGuid(payload.LightId, "lightId");

        await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.LightingNativeCapabilities,
            $"Command: {NativeRemoveCommand}",
            tx =>
            {
                tx.RemoveNativeLight(lightId);
                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new { lightId, removed = true }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleGroupAddAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        LightGroupAddPayload payload = HostCommandJson.Deserialize<LightGroupAddPayload>(context.CanonicalPayloadJson);
        string name = HostCommandJson.RequireNonBlank(payload.Name, "name");
        bool enabled = payload.Enabled ?? true;
        float intensity = payload.Intensity.HasValue
            ? HostCommandJson.RequireNonNegativeFiniteFloat(payload.Intensity, "intensity")
            : 1f;

        Guid groupId = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.LightingNativeCapabilities,
            $"Command: {GroupAddCommand}",
            tx => ValueTask.FromResult(tx.AddLightGroup(name, enabled, intensity)),
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            groupId,
            name,
            enabled,
            intensity
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleGroupRemoveAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        GroupIdPayload payload = HostCommandJson.Deserialize<GroupIdPayload>(context.CanonicalPayloadJson);
        Guid groupId = HostCommandJson.RequireGuid(payload.GroupId, "groupId");

        await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.LightingNativeCapabilities,
            $"Command: {GroupRemoveCommand}",
            tx =>
            {
                tx.RemoveLightGroup(groupId);
                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new { groupId, removed = true }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleSettingsSetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        LightingSettingsPayload payload = HostCommandJson.Deserialize<LightingSettingsPayload>(context.CanonicalPayloadJson);
        float environmentStrength = HostCommandJson.RequireNonNegativeFiniteFloat(payload.EnvironmentStrength, "environmentStrength");
        float exposureEv = HostCommandJson.RequireFiniteFloat(payload.ExposureEv, "exposureEv");

        await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.LightingNativeCapabilities,
            $"Command: {SettingsSetCommand}",
            tx =>
            {
                tx.SetLightingSettings(environmentStrength, exposureEv);
                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            environmentStrength,
            exposureEv
        }));
    }

    private sealed record MainLightPayload
    {
        public float[]? Color { get; init; }
        public float[]? Direction { get; init; }
        public bool? RegisterKeyframe { get; init; }
        public uint? Frame { get; init; }
    }

    private sealed record SelfShadowPayload
    {
        public byte? Mode { get; init; }
        public float? Distance { get; init; }
        public bool? RegisterKeyframe { get; init; }
        public uint? Frame { get; init; }
    }

    private sealed record NativeLightAddPayload
    {
        public string? Name { get; init; }
        public NativeLightKind? Kind { get; init; }
        public float[]? Position { get; init; }
        public float[]? Rotation { get; init; }
        public float[]? Color { get; init; }
        public float? Intensity { get; init; }
        public float? Range { get; init; }
        public float? InnerConeRadians { get; init; }
        public float? OuterConeRadians { get; init; }
        public bool? Enabled { get; init; }
        public bool? CastShadows { get; init; }
        public Guid? GroupId { get; init; }
    }

    private sealed record NativeLightUpdatePayload
    {
        public Guid? LightId { get; init; }
        public string? Name { get; init; }
        public NativeLightKind? Kind { get; init; }
        public float[]? Position { get; init; }
        public float[]? Rotation { get; init; }
        public float[]? Color { get; init; }
        public float? Intensity { get; init; }
        public float? Range { get; init; }
        public float? InnerConeRadians { get; init; }
        public float? OuterConeRadians { get; init; }
        public bool? Enabled { get; init; }
        public bool? CastShadows { get; init; }
        public Guid? GroupId { get; init; }
        public bool? ClearGroup { get; init; }
    }

    private sealed record LightIdPayload
    {
        public Guid? LightId { get; init; }
    }

    private sealed record LightGroupAddPayload
    {
        public string? Name { get; init; }
        public bool? Enabled { get; init; }
        public float? Intensity { get; init; }
    }

    private sealed record GroupIdPayload
    {
        public Guid? GroupId { get; init; }
    }

    private sealed record LightingSettingsPayload
    {
        public float? EnvironmentStrength { get; init; }
        public float? ExposureEv { get; init; }
    }
}
