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
/// Host command handler for the <c>motion.*</c> domain:
/// actor motion queries, playback seek, bone/morph/IK keyframe registration/removal, and animation flags.
/// Uses least-privilege <see cref="PluginCapabilities.WorkspaceRead"/> and <see cref="PluginCapabilities.WorkspaceAnimation"/>.
/// </summary>
public sealed class MotionCommandHandler : IHostCommandDomainHandler
{
    public const string GetCommand = "motion.get";
    public const string SeekCommand = "motion.seek";
    public const string BoneSetCommand = "motion.bone.set";
    public const string BoneRemoveCommand = "motion.bone.remove";
    public const string MorphSetCommand = "motion.morph.set";
    public const string MorphRemoveCommand = "motion.morph.remove";
    public const string IkSetCommand = "motion.ik.set";
    public const string FlagsSetCommand = "motion.flags.set";

    public IReadOnlyList<HostCommandRegistration> GetRegistrations() =>
    [
        new(GetCommand, CommandDomainScopes.MotionRead, HandleGetAsync) { PayloadType = typeof(ObjectIdPayload) },
        new(SeekCommand, CommandDomainScopes.MotionWrite, HandleSeekAsync) { PayloadType = typeof(SeekPayload) },
        new(BoneSetCommand, CommandDomainScopes.MotionWrite, HandleBoneSetAsync) { PayloadType = typeof(BoneSetPayload) },
        new(BoneRemoveCommand, CommandDomainScopes.MotionWrite, HandleBoneRemoveAsync) { PayloadType = typeof(TrackRemovePayload) },
        new(MorphSetCommand, CommandDomainScopes.MotionWrite, HandleMorphSetAsync) { PayloadType = typeof(MorphSetPayload) },
        new(MorphRemoveCommand, CommandDomainScopes.MotionWrite, HandleMorphRemoveAsync) { PayloadType = typeof(MorphRemovePayload) },
        new(IkSetCommand, CommandDomainScopes.MotionWrite, HandleIkSetAsync) { PayloadType = typeof(IkSetPayload) },
        new(FlagsSetCommand, CommandDomainScopes.MotionWrite, HandleFlagsSetAsync) { PayloadType = typeof(AnimationFlagsPayload) }
    ];

    private static async ValueTask<CommandTargetOutcome> HandleGetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        ObjectIdPayload payload = HostCommandJson.Deserialize<ObjectIdPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        Guid expectedDocId = execution.RequireExpectedDocumentGuid();

        ActorMotionSnapshot motion = await execution.Host.CaptureActorMotionAsync(
            expectedDocId,
            objectId,
            cancellationToken).ConfigureAwait(false);
        string resultJson = HostCommandJson.Serialize(new
        {
            objectId = motion.ObjectId,
            modelName = motion.ModelName,
            boneKeyframeCount = motion.BoneKeyframes.Count,
            morphKeyframeCount = motion.MorphKeyframes.Count,
            ikKeyframeCount = motion.IkKeyframes.Count,
            boneKeyframes = motion.BoneKeyframes.Select(static k => new
            {
                boneName = k.BoneName,
                frame = k.Frame,
                translation = HostCommandJson.ToArray(k.Translation),
                rotation = HostCommandJson.ToArray(k.Rotation)
            }).ToArray(),
            morphKeyframes = motion.MorphKeyframes.Select(static k => new
            {
                morphName = k.MorphName,
                frame = k.Frame,
                weight = k.Weight
            }).ToArray(),
            ikKeyframes = motion.IkKeyframes.Select(static k => new
            {
                frame = k.Frame,
                visible = k.Visible,
                switches = k.Switches
            }).ToArray()
        });

        return new CommandTargetOutcome(resultJson, AdvancesRevision: false, EmitEvent: false);
    }

    private static async ValueTask<CommandTargetOutcome> HandleSeekAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        SeekPayload payload = HostCommandJson.Deserialize<SeekPayload>(context.CanonicalPayloadJson);
        double frame = HostCommandJson.RequireFiniteDouble(payload.Frame, "frame");
        if (frame < 0d || frame > uint.MaxValue)
            throw HostCommandJson.RejectInvalidPayload("Field 'frame' must be between 0 and 4294967295.");

        bool runPhysicsPreRoll = payload.RunPhysicsPreRoll ?? true;
        Guid expectedDocId = execution.RequireExpectedDocumentGuid();
        // Reject already-cancelled callers before mutating the live playback head.
        cancellationToken.ThrowIfCancellationRequested();

        // Intentionally advances coordinator revision so listeners observe the new playback head
        // without pushing a transient playhead move onto the document Undo stack. Once SeekAsync
        // mutates playback on the UI owner, commit atomically even if post-apply cancellation arrives
        // so receipt, revision, and playhead remain strictly consistent.
        CommandHostPlaybackState playback = await execution.Host.SeekAsync(
            expectedDocId,
            frame,
            runPhysicsPreRoll,
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(
            HostCommandJson.Serialize(new
            {
                currentFrame = playback.CurrentFrame,
                durationFrames = playback.DurationFrames,
                isPlaying = playback.IsPlaying
            }),
            IrreversibleCommit: true);
    }

    private static async ValueTask<CommandTargetOutcome> HandleBoneSetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        BoneSetPayload payload = HostCommandJson.Deserialize<BoneSetPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        if (payload.Keyframes is null || payload.Keyframes.Count == 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'keyframes' must be a non-empty array.");

        var keyframes = new BoneKeyframeData[payload.Keyframes.Count];
        for (int i = 0; i < payload.Keyframes.Count; i++)
        {
            BoneKeyframeInput item = payload.Keyframes[i]
                ?? throw HostCommandJson.RejectInvalidPayload($"Field 'keyframes[{i}]' must not be null.");
            string boneName = HostCommandJson.RequireNonBlank(item.BoneName, $"keyframes[{i}].boneName");
            if (!item.Frame.HasValue)
                throw HostCommandJson.RejectInvalidPayload($"Field 'keyframes[{i}].frame' is required.");
            Vector3 translation = HostCommandJson.RequireVector3(item.Translation, $"keyframes[{i}].translation");
            Quaternion rotation = item.Rotation is null
                ? Quaternion.Identity
                : HostCommandJson.RequireNormalizedQuaternion(item.Rotation, $"keyframes[{i}].rotation");
            keyframes[i] = new BoneKeyframeData(boneName, item.Frame.Value, translation, rotation);
        }

        await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.MotionWriteCapabilities,
            $"Command: {BoneSetCommand}",
            tx =>
            {
                tx.RegisterBoneKeyframes(objectId, keyframes);
                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            objectId,
            registeredCount = keyframes.Length
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleBoneRemoveAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        TrackRemovePayload payload = HostCommandJson.Deserialize<TrackRemovePayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        string boneName = HostCommandJson.RequireNonBlank(payload.BoneName, "boneName");
        if (payload.Frames is null || payload.Frames.Count == 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'frames' must be a non-empty array.");

        uint[] uniqueFrames = payload.Frames.Distinct().ToArray();

        int removedCount = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.MotionWriteCapabilities,
            $"Command: {BoneRemoveCommand}",
            tx =>
            {
                int? beforeCount = tx.Snapshot.Scene.Models
                    .FirstOrDefault(m => m.ObjectId == objectId)?
                    .Bones.FirstOrDefault(b => string.Equals(b.Name, boneName, StringComparison.Ordinal))?
                    .KeyframeCount;
                tx.RemoveBoneKeyframes(objectId, boneName, uniqueFrames);
                int? afterCount = tx.Snapshot.Scene.Models
                    .FirstOrDefault(m => m.ObjectId == objectId)?
                    .Bones.FirstOrDefault(b => string.Equals(b.Name, boneName, StringComparison.Ordinal))?
                    .KeyframeCount;
                int actualRemoved = beforeCount.HasValue && afterCount.HasValue
                    ? Math.Max(0, beforeCount.Value - afterCount.Value)
                    : uniqueFrames.Length;
                return ValueTask.FromResult(actualRemoved);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            objectId,
            boneName,
            removedCount
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleMorphSetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        MorphSetPayload payload = HostCommandJson.Deserialize<MorphSetPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        if (payload.Keyframes is null || payload.Keyframes.Count == 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'keyframes' must be a non-empty array.");

        var keyframes = new MorphKeyframeData[payload.Keyframes.Count];
        for (int i = 0; i < payload.Keyframes.Count; i++)
        {
            MorphKeyframeInput item = payload.Keyframes[i]
                ?? throw HostCommandJson.RejectInvalidPayload($"Field 'keyframes[{i}]' must not be null.");
            string morphName = HostCommandJson.RequireNonBlank(item.MorphName, $"keyframes[{i}].morphName");
            if (!item.Frame.HasValue)
                throw HostCommandJson.RejectInvalidPayload($"Field 'keyframes[{i}].frame' is required.");
            float weight = HostCommandJson.RequireFiniteFloat(item.Weight, $"keyframes[{i}].weight");
            keyframes[i] = new MorphKeyframeData(morphName, item.Frame.Value, weight);
        }

        await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.MotionWriteCapabilities,
            $"Command: {MorphSetCommand}",
            tx =>
            {
                tx.RegisterMorphKeyframes(objectId, keyframes);
                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            objectId,
            registeredCount = keyframes.Length
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleMorphRemoveAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        MorphRemovePayload payload = HostCommandJson.Deserialize<MorphRemovePayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        string morphName = HostCommandJson.RequireNonBlank(payload.MorphName, "morphName");
        if (payload.Frames is null || payload.Frames.Count == 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'frames' must be a non-empty array.");

        uint[] uniqueFrames = payload.Frames.Distinct().ToArray();

        int removedCount = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.MotionWriteCapabilities,
            $"Command: {MorphRemoveCommand}",
            tx =>
            {
                int? beforeCount = tx.Snapshot.Scene.Models
                    .FirstOrDefault(m => m.ObjectId == objectId)?
                    .Morphs.FirstOrDefault(m => string.Equals(m.Name, morphName, StringComparison.Ordinal))?
                    .KeyframeCount;
                tx.RemoveMorphKeyframes(objectId, morphName, uniqueFrames);
                int? afterCount = tx.Snapshot.Scene.Models
                    .FirstOrDefault(m => m.ObjectId == objectId)?
                    .Morphs.FirstOrDefault(m => string.Equals(m.Name, morphName, StringComparison.Ordinal))?
                    .KeyframeCount;
                int actualRemoved = beforeCount.HasValue && afterCount.HasValue
                    ? Math.Max(0, beforeCount.Value - afterCount.Value)
                    : uniqueFrames.Length;
                return ValueTask.FromResult(actualRemoved);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            objectId,
            morphName,
            removedCount
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleIkSetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        IkSetPayload payload = HostCommandJson.Deserialize<IkSetPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        if (!payload.Frame.HasValue)
            throw HostCommandJson.RejectInvalidPayload("Field 'frame' is required.");
        if (!payload.Visible.HasValue)
            throw HostCommandJson.RejectInvalidPayload("Field 'visible' is required.");

        if (payload.Switches is not null)
        {
            foreach (string key in payload.Switches.Keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw HostCommandJson.RejectInvalidPayload("Field 'switches' cannot contain empty bone names.");
            }
        }

        var keyframe = new IkKeyframeData(payload.Frame.Value, payload.Visible.Value, payload.Switches);
        await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.MotionWriteCapabilities,
            $"Command: {IkSetCommand}",
            tx =>
            {
                tx.RegisterIkKeyframe(objectId, keyframe);
                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            objectId,
            frame = keyframe.Frame,
            visible = keyframe.Visible
        }));
    }

    private static async ValueTask<CommandTargetOutcome> HandleFlagsSetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        AnimationFlagsPayload payload = HostCommandJson.Deserialize<AnimationFlagsPayload>(context.CanonicalPayloadJson);
        Guid objectId = HostCommandJson.RequireGuid(payload.ObjectId, "objectId");
        if (!payload.IkEnabled.HasValue && !payload.MorphsEnabled.HasValue && !payload.PhysicsEnabled.HasValue)
            throw HostCommandJson.RejectInvalidPayload("At least one of 'ikEnabled', 'morphsEnabled', or 'physicsEnabled' must be provided.");

        ModelSnapshot updated = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.MotionWriteCapabilities,
            $"Command: {FlagsSetCommand}",
            tx =>
            {
                tx.SetModelAnimationFlags(objectId, payload.IkEnabled, payload.MorphsEnabled, payload.PhysicsEnabled);
                return ValueTask.FromResult(tx.Snapshot.Scene.Models.Single(m => m.ObjectId == objectId));
            },
            cancellationToken).ConfigureAwait(false);

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            objectId,
            ikEnabled = updated.IkEnabled,
            morphsEnabled = updated.MorphsEnabled,
            physicsEnabled = updated.PhysicsEnabled
        }));
    }

    private sealed record ObjectIdPayload
    {
        public Guid? ObjectId { get; init; }
    }

    private sealed record SeekPayload
    {
        public double? Frame { get; init; }
        public bool? RunPhysicsPreRoll { get; init; }
    }

    private sealed record BoneSetPayload
    {
        public Guid? ObjectId { get; init; }
        public IReadOnlyList<BoneKeyframeInput>? Keyframes { get; init; }
    }

    private sealed record BoneKeyframeInput
    {
        public string? BoneName { get; init; }
        public uint? Frame { get; init; }
        public float[]? Translation { get; init; }
        public float[]? Rotation { get; init; }
    }

    private sealed record TrackRemovePayload
    {
        public Guid? ObjectId { get; init; }
        public string? BoneName { get; init; }
        public IReadOnlyList<uint>? Frames { get; init; }
    }

    private sealed record MorphSetPayload
    {
        public Guid? ObjectId { get; init; }
        public IReadOnlyList<MorphKeyframeInput>? Keyframes { get; init; }
    }

    private sealed record MorphKeyframeInput
    {
        public string? MorphName { get; init; }
        public uint? Frame { get; init; }
        public float? Weight { get; init; }
    }

    private sealed record MorphRemovePayload
    {
        public Guid? ObjectId { get; init; }
        public string? MorphName { get; init; }
        public IReadOnlyList<uint>? Frames { get; init; }
    }

    private sealed record IkSetPayload
    {
        public Guid? ObjectId { get; init; }
        public uint? Frame { get; init; }
        public bool? Visible { get; init; }
        public Dictionary<string, bool>? Switches { get; init; }
    }

    private sealed record AnimationFlagsPayload
    {
        public Guid? ObjectId { get; init; }
        public bool? IkEnabled { get; init; }
        public bool? MorphsEnabled { get; init; }
        public bool? PhysicsEnabled { get; init; }
    }
}
