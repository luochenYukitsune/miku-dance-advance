// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.Commands;
using Yukiori.Plugins.Contracts;

namespace Mda.App.Commands;

/// <summary>
/// Host command handler for the <c>camera.*</c> domain:
/// reading camera pose/keyframe state and updating camera pose or keyframes.
/// Uses least-privilege <see cref="PluginCapabilities.WorkspaceRead"/> and <see cref="PluginCapabilities.WorkspaceAnimation"/>.
/// </summary>
public sealed class CameraCommandHandler : IHostCommandDomainHandler
{
    public const string GetCommand = "camera.get";
    public const string SetCommand = "camera.set";

    public IReadOnlyList<HostCommandRegistration> GetRegistrations() =>
    [
        new(GetCommand, CommandDomainScopes.CameraRead, HandleGetAsync),
        new(SetCommand, CommandDomainScopes.CameraWrite, HandleSetAsync) { PayloadType = typeof(SetCameraPayload) }
    ];

    private static async ValueTask<CommandTargetOutcome> HandleGetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        HostCommandJson.EnsureEmptyObject(context.CanonicalPayloadJson);
        Guid expectedDocId = execution.RequireExpectedDocumentGuid();
        CommandHostCameraState cameraState = await execution.Host.CaptureCameraStateAsync(
            expectedDocId,
            cancellationToken).ConfigureAwait(false);

        CameraSnapshot cam = cameraState.Camera;
        string resultJson = HostCommandJson.Serialize(new
        {
            lookAt = HostCommandJson.ToArray(cam.LookAt),
            angleRadians = HostCommandJson.ToArray(cam.AngleRadians),
            distance = cam.Distance,
            fovDegrees = cam.FovDegrees,
            perspective = cam.Perspective,
            parentObjectId = cam.ParentObjectId,
            parentBoneIndex = cam.ParentBoneIndex,
            ignoreParentRotation = cam.IgnoreParentRotation,
            viewOffset = HostCommandJson.ToArray(cam.ViewOffset),
            keyframeCount = cameraState.KeyframeCount
        });

        return new CommandTargetOutcome(resultJson, AdvancesRevision: false, EmitEvent: false);
    }

    private static async ValueTask<CommandTargetOutcome> HandleSetAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        SetCameraPayload payload = HostCommandJson.Deserialize<SetCameraPayload>(context.CanonicalPayloadJson);
        Vector3 lookAt = HostCommandJson.RequireVector3(payload.LookAt, "lookAt");
        Vector3 angleRadians = HostCommandJson.RequireVector3(payload.AngleRadians, "angleRadians");
        float distance = HostCommandJson.RequireFiniteFloat(payload.Distance, "distance");
        float fovDegrees = HostCommandJson.RequireFiniteFloat(payload.FovDegrees, "fovDegrees");
        if (fovDegrees <= 0f || fovDegrees >= 180f)
            throw HostCommandJson.RejectInvalidPayload("Field 'fovDegrees' must be strictly between 0 and 180.");

        bool perspective = payload.Perspective ?? true;
        Guid? parentObjectId = HostCommandJson.OptionalGuid(payload.ParentObjectId, "parentObjectId");
        if (payload.ParentBoneIndex.HasValue && payload.ParentBoneIndex.Value < 0)
            throw HostCommandJson.RejectInvalidPayload("Field 'parentBoneIndex' cannot be negative.");
        if (payload.ParentBoneIndex.HasValue && !parentObjectId.HasValue)
            throw HostCommandJson.RejectInvalidPayload("Field 'parentBoneIndex' requires 'parentObjectId'.");

        Vector2 viewOffset = payload.ViewOffset is null
            ? Vector2.Zero
            : HostCommandJson.RequireVector2(payload.ViewOffset, "viewOffset");
        bool registerKeyframe = payload.RegisterKeyframe ?? false;

        var pose = new CameraSnapshot(
            lookAt,
            angleRadians,
            distance,
            fovDegrees,
            perspective,
            parentObjectId,
            payload.ParentBoneIndex,
            payload.IgnoreParentRotation ?? false,
            viewOffset);

        uint? effectiveFrame = await execution.ExecuteWorkspaceEditAsync(
            context.Envelope.CallerId,
            CommandDomainScopes.CameraWriteCapabilities,
            $"Command: {SetCommand}",
            tx =>
            {
                uint? resolvedFrame = registerKeyframe
                    ? (payload.Frame ?? (uint)Math.Max(0, (long)Math.Floor(tx.Snapshot.Playback.CurrentFrame)))
                    : null;
                tx.SetCameraPose(pose, registerKeyframe, tx is WorkspacePluginStagedTransaction ? payload.Frame : resolvedFrame);
                return ValueTask.FromResult(resolvedFrame);
            },
            cancellationToken).ConfigureAwait(false);

        Vector3 effectiveLookAt = lookAt;
        Vector2 effectiveViewOffset = viewOffset;
        float effectiveFovDegrees = fovDegrees;
        if (registerKeyframe)
        {
            var folded = new PmmCameraPose(
                lookAt,
                angleRadians,
                distance,
                fovDegrees,
                perspective,
                IgnoreParentRotation: pose.IgnoreParentRotation,
                ViewOffset: viewOffset).ToKeyframePose();
            effectiveLookAt = folded.LookAt;
            effectiveViewOffset = folded.ViewOffset;
            effectiveFovDegrees = Math.Clamp((int)MathF.Round(folded.Fov), 1, 180);
        }

        return new CommandTargetOutcome(HostCommandJson.Serialize(new
        {
            lookAt = HostCommandJson.ToArray(effectiveLookAt),
            angleRadians = HostCommandJson.ToArray(angleRadians),
            distance,
            fovDegrees = effectiveFovDegrees,
            perspective,
            parentObjectId,
            parentBoneIndex = payload.ParentBoneIndex,
            ignoreParentRotation = pose.IgnoreParentRotation,
            viewOffset = HostCommandJson.ToArray(effectiveViewOffset),
            registeredKeyframe = registerKeyframe,
            frame = effectiveFrame
        }));
    }

    private sealed record SetCameraPayload
    {
        public float[]? LookAt { get; init; }
        public float[]? AngleRadians { get; init; }
        public float? Distance { get; init; }
        public float? FovDegrees { get; init; }
        public bool? Perspective { get; init; }
        public Guid? ParentObjectId { get; init; }
        public int? ParentBoneIndex { get; init; }
        public bool? IgnoreParentRotation { get; init; }
        public float[]? ViewOffset { get; init; }
        public bool? RegisterKeyframe { get; init; }
        public uint? Frame { get; init; }
    }
}
