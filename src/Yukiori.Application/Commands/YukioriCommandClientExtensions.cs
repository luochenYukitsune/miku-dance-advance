// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;

namespace Yukiori.Application.Commands;

/// <summary>
/// Request options shared by all typed six-domain client extension methods.
/// </summary>
public sealed record CommandCallOptions(
    string? CommandId = null,
    string? DocumentId = null,
    long? ExpectedRevision = null,
    IReadOnlyList<string>? RequestedScopes = null);

/// <summary>
/// Bone keyframe input payload for <c>motion.bone.set</c>.
/// </summary>
public sealed record BoneKeyframeCommandInput(
    string BoneName,
    uint Frame,
    float[] Translation,
    float[]? Rotation = null);

/// <summary>
/// Morph keyframe input payload for <c>motion.morph.set</c>.
/// </summary>
public sealed record MorphKeyframeCommandInput(
    string MorphName,
    uint Frame,
    float Weight);

/// <summary>
/// Pure-BCL strongly typed helper extension methods over <see cref="YukioriCommandClient"/>
/// covering all 34 commands across the 6 host domains (character, motion, camera, lighting, scene, export).
/// </summary>
public static class YukioriCommandClientExtensions
{
    // ==================== 1. Character Domain (7 commands) ====================

    public static Task<CommandResultEnvelope> ListCharactersAsync(
        this YukioriCommandClient client,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "character.list", new { }, options, cancellationToken);

    public static Task<CommandResultEnvelope> AddCharacterAsync(
        this YukioriCommandClient client,
        string sourcePath,
        string? name = null,
        string? role = null,
        bool? environmentIndoor = null,
        float[]? position = null,
        float[]? rotation = null,
        float? scale = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(
            client,
            "character.add",
            new
            {
                sourcePath,
                name,
                role,
                environmentIndoor,
                position,
                rotation,
                scale
            },
            options,
            cancellationToken);

    public static Task<CommandResultEnvelope> RemoveCharacterAsync(
        this YukioriCommandClient client,
        Guid objectId,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "character.remove", new { objectId }, options, cancellationToken);

    public static Task<CommandResultEnvelope> TransformCharacterAsync(
        this YukioriCommandClient client,
        Guid objectId,
        float[] position,
        float[]? rotation = null,
        float? scale = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "character.transform", new { objectId, position, rotation, scale }, options, cancellationToken);

    public static Task<CommandResultEnvelope> RenameCharacterAsync(
        this YukioriCommandClient client,
        Guid objectId,
        string name,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "character.rename", new { objectId, name }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetCharacterVisibilityAsync(
        this YukioriCommandClient client,
        Guid objectId,
        bool visible,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "character.visibility", new { objectId, visible }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetCharacterPurposeAsync(
        this YukioriCommandClient client,
        Guid objectId,
        string role,
        bool? environmentIndoor = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "character.purpose", new { objectId, role, environmentIndoor }, options, cancellationToken);

    // ==================== 2. Motion Domain (8 commands) ====================

    public static Task<CommandResultEnvelope> GetMotionAsync(
        this YukioriCommandClient client,
        Guid objectId,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "motion.get", new { objectId }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SeekMotionAsync(
        this YukioriCommandClient client,
        double frame,
        bool? runPhysicsPreRoll = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "motion.seek", new { frame, runPhysicsPreRoll }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetBoneKeyframesAsync(
        this YukioriCommandClient client,
        Guid objectId,
        IReadOnlyList<BoneKeyframeCommandInput> keyframes,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "motion.bone.set", new { objectId, keyframes }, options, cancellationToken);

    public static Task<CommandResultEnvelope> RemoveBoneKeyframesAsync(
        this YukioriCommandClient client,
        Guid objectId,
        string boneName,
        IReadOnlyList<uint> frames,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "motion.bone.remove", new { objectId, boneName, frames }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetMorphKeyframesAsync(
        this YukioriCommandClient client,
        Guid objectId,
        IReadOnlyList<MorphKeyframeCommandInput> keyframes,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "motion.morph.set", new { objectId, keyframes }, options, cancellationToken);

    public static Task<CommandResultEnvelope> RemoveMorphKeyframesAsync(
        this YukioriCommandClient client,
        Guid objectId,
        string morphName,
        IReadOnlyList<uint> frames,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "motion.morph.remove", new { objectId, morphName, frames }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetIkKeyframeAsync(
        this YukioriCommandClient client,
        Guid objectId,
        uint frame,
        bool visible,
        IReadOnlyDictionary<string, bool>? switches = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "motion.ik.set", new { objectId, frame, visible, switches }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetAnimationFlagsAsync(
        this YukioriCommandClient client,
        Guid objectId,
        bool? ikEnabled = null,
        bool? morphsEnabled = null,
        bool? physicsEnabled = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "motion.flags.set", new { objectId, ikEnabled, morphsEnabled, physicsEnabled }, options, cancellationToken);

    // ==================== 3. Camera Domain (2 commands) ====================

    public static Task<CommandResultEnvelope> GetCameraAsync(
        this YukioriCommandClient client,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "camera.get", new { }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetCameraAsync(
        this YukioriCommandClient client,
        float[] lookAt,
        float[] angleRadians,
        float distance,
        float fovDegrees,
        bool? perspective = null,
        Guid? parentObjectId = null,
        int? parentBoneIndex = null,
        bool? ignoreParentRotation = null,
        float[]? viewOffset = null,
        bool? registerKeyframe = null,
        uint? frame = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(
            client,
            "camera.set",
            new
            {
                lookAt,
                angleRadians,
                distance,
                fovDegrees,
                perspective,
                parentObjectId,
                parentBoneIndex,
                ignoreParentRotation,
                viewOffset,
                registerKeyframe,
                frame
            },
            options,
            cancellationToken);

    // ==================== 4. Lighting Domain (9 commands) ====================

    public static Task<CommandResultEnvelope> GetLightingAsync(
        this YukioriCommandClient client,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "lighting.get", new { }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetMainLightAsync(
        this YukioriCommandClient client,
        float[] color,
        float[] direction,
        bool? registerKeyframe = null,
        uint? frame = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "lighting.main.set", new { color, direction, registerKeyframe, frame }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetSelfShadowAsync(
        this YukioriCommandClient client,
        byte mode,
        float distance,
        bool? registerKeyframe = null,
        uint? frame = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "lighting.self_shadow.set", new { mode, distance, registerKeyframe, frame }, options, cancellationToken);

    public static Task<CommandResultEnvelope> AddNativeLightAsync(
        this YukioriCommandClient client,
        string name,
        string kind,
        float[] position,
        float[] color,
        float[]? rotation = null,
        float? intensity = null,
        float? range = null,
        float? innerConeRadians = null,
        float? outerConeRadians = null,
        bool? enabled = null,
        bool? castShadows = null,
        Guid? groupId = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(
            client,
            "lighting.native.add",
            new
            {
                name,
                kind,
                position,
                rotation,
                color,
                intensity,
                range,
                innerConeRadians,
                outerConeRadians,
                enabled,
                castShadows,
                groupId
            },
            options,
            cancellationToken);

    public static Task<CommandResultEnvelope> UpdateNativeLightAsync(
        this YukioriCommandClient client,
        Guid lightId,
        string? name = null,
        string? kind = null,
        float[]? position = null,
        float[]? rotation = null,
        float[]? color = null,
        float? intensity = null,
        float? range = null,
        float? innerConeRadians = null,
        float? outerConeRadians = null,
        bool? enabled = null,
        bool? castShadows = null,
        Guid? groupId = null,
        bool? clearGroup = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(
            client,
            "lighting.native.update",
            new
            {
                lightId,
                name,
                kind,
                position,
                rotation,
                color,
                intensity,
                range,
                innerConeRadians,
                outerConeRadians,
                enabled,
                castShadows,
                groupId,
                clearGroup
            },
            options,
            cancellationToken);

    public static Task<CommandResultEnvelope> RemoveNativeLightAsync(
        this YukioriCommandClient client,
        Guid lightId,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "lighting.native.remove", new { lightId }, options, cancellationToken);

    public static Task<CommandResultEnvelope> AddLightGroupAsync(
        this YukioriCommandClient client,
        string name,
        bool? enabled = null,
        float? intensity = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "lighting.group.add", new { name, enabled, intensity }, options, cancellationToken);

    public static Task<CommandResultEnvelope> RemoveLightGroupAsync(
        this YukioriCommandClient client,
        Guid groupId,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "lighting.group.remove", new { groupId }, options, cancellationToken);

    public static Task<CommandResultEnvelope> SetLightingSettingsAsync(
        this YukioriCommandClient client,
        float environmentStrength,
        float exposureEv,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "lighting.settings.set", new { environmentStrength, exposureEv }, options, cancellationToken);

    // ==================== 5. Scene Domain (6 commands) ====================

    public static Task<CommandResultEnvelope> GetSceneSnapshotAsync(
        this YukioriCommandClient client,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "scene.snapshot", new { }, options, cancellationToken);

    public static Task<CommandResultEnvelope> UpdateSceneSettingsAsync(
        this YukioriCommandClient client,
        int? width = null,
        int? height = null,
        int? fpsNumerator = null,
        int? fpsDenominator = null,
        string? physicsBackend = null,
        bool? sharedPhysicsWorld = null,
        bool? coupledSoftBodies = null,
        float[]? gravity = null,
        bool? groundEnabled = null,
        bool? selfShadowEnabled = null,
        bool? groundShadowEnabled = null,
        bool? outlineEnabled = null,
        float[]? backgroundColor = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(
            client,
            "scene.settings.update",
            new
            {
                width,
                height,
                fpsNumerator,
                fpsDenominator,
                physicsBackend,
                sharedPhysicsWorld,
                coupledSoftBodies,
                gravity,
                groundEnabled,
                selfShadowEnabled,
                groundShadowEnabled,
                outlineEnabled,
                backgroundColor
            },
            options,
            cancellationToken);

    public static Task<CommandResultEnvelope> SetSceneSelectionAsync(
        this YukioriCommandClient client,
        Guid? selectedObjectId = null,
        bool? clearSelectedObject = null,
        IReadOnlyList<int>? selectedBoneIndices = null,
        int? selectedMorphIndex = null,
        bool? clearSelectedMorph = null,
        int? selectedMaterialIndex = null,
        bool? clearSelectedMaterial = null,
        IReadOnlyList<Guid>? selectedLightIds = null,
        IReadOnlyList<Guid>? selectedLightGroupIds = null,
        string? activeInspectorPage = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(
            client,
            "scene.selection.set",
            new
            {
                selectedObjectId,
                clearSelectedObject,
                selectedBoneIndices,
                selectedMorphIndex,
                clearSelectedMorph,
                selectedMaterialIndex,
                clearSelectedMaterial,
                selectedLightIds,
                selectedLightGroupIds,
                activeInspectorPage
            },
            options,
            cancellationToken);

    public static Task<CommandResultEnvelope> UndoSceneAsync(
        this YukioriCommandClient client,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "scene.undo", new { }, options, cancellationToken);

    public static Task<CommandResultEnvelope> RedoSceneAsync(
        this YukioriCommandClient client,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "scene.redo", new { }, options, cancellationToken);

    public static Task<CommandResultEnvelope> NewSceneAsync(
        this YukioriCommandClient client,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(client, "scene.new", new { }, options, cancellationToken);

    // ==================== 6. Export Domain (2 commands) ====================

    public static Task<CommandResultEnvelope> ValidateExportAsync(
        this YukioriCommandClient client,
        string mediaKind,
        string destination,
        int? width = null,
        int? height = null,
        int? fpsNumerator = null,
        int? fpsDenominator = null,
        uint? startFrame = null,
        uint? endFrame = null,
        uint? physicsPreRollFrames = null,
        bool? includeEndFrame = null,
        bool? transparentBackground = null,
        float[]? backgroundColor = null,
        string? encoder = null,
        string? ffmpegPath = null,
        string? ffprobePath = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(
            client,
            "export.validate",
            new
            {
                mediaKind,
                destination,
                width,
                height,
                fpsNumerator,
                fpsDenominator,
                startFrame,
                endFrame,
                physicsPreRollFrames,
                includeEndFrame,
                transparentBackground,
                backgroundColor,
                encoder,
                ffmpegPath,
                ffprobePath
            },
            options,
            cancellationToken);

    public static Task<CommandResultEnvelope> RunExportAsync(
        this YukioriCommandClient client,
        string mediaKind,
        string destination,
        int? width = null,
        int? height = null,
        int? fpsNumerator = null,
        int? fpsDenominator = null,
        uint? startFrame = null,
        uint? endFrame = null,
        uint? physicsPreRollFrames = null,
        bool? includeEndFrame = null,
        bool? transparentBackground = null,
        float[]? backgroundColor = null,
        string? encoder = null,
        string? ffmpegPath = null,
        string? ffprobePath = null,
        CommandCallOptions? options = null,
        CancellationToken cancellationToken = default) =>
        SubmitTypedAsync(
            client,
            "export.run",
            new
            {
                mediaKind,
                destination,
                width,
                height,
                fpsNumerator,
                fpsDenominator,
                startFrame,
                endFrame,
                physicsPreRollFrames,
                includeEndFrame,
                transparentBackground,
                backgroundColor,
                encoder,
                ffmpegPath,
                ffprobePath
            },
            options,
            cancellationToken);

    private static Task<CommandResultEnvelope> SubmitTypedAsync<TPayload>(
        YukioriCommandClient client,
        string commandName,
        TPayload payload,
        CommandCallOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        string payloadJson = JsonSerializer.Serialize(payload, CommandTransportProtocol.SerializerOptions);
        return client.SubmitAsync(
            commandName,
            payloadJson,
            commandId: options?.CommandId,
            documentId: options?.DocumentId,
            expectedRevision: options?.ExpectedRevision,
            requestedScopes: options?.RequestedScopes,
            cancellationToken: cancellationToken);
    }
}
