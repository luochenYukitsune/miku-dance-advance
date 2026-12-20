// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using Yukiori.Formats.Interchange;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

/// <summary>Outcome of committing a plugin-imported asset into neutral workspace state.</summary>
public sealed record EditorPluginImportCommitResult(
    ImportedAssetKind Kind,
    Guid? ObjectId = null,
    string? AssetName = null);

/// <summary>
/// Host integration for Domain 4 <see cref="IPluginAssetImporter"/> and <see cref="IPluginAssetExporter"/>.
/// Runs plugin I/O off the UI thread and commits neutral project data in one atomic Undo step, leaving zero
/// runtime or serialization dependency on the importing plugin.
/// </summary>
public static class EditorPluginInterchangeService
{
    /// <summary>Existing unattended imports retain their automatic acceptance policy.</summary>
    public static Task<EditorPluginImportCommitResult> ImportWithPluginAsync(
        EditorProjectWorkspace workspace,
        IPluginAssetImporter importer,
        string sourcePath,
        ImportedAssetKind? preferredKind = null,
        StyleMaterialBindingData? options = null,
        WorkspaceModelRole defaultMeshRole = WorkspaceModelRole.Character,
        Guid? targetObjectId = null,
        uint targetPoseFrame = 0,
        CancellationToken cancellationToken = default)
        => ImportWithPluginReviewAsync(workspace, importer, sourcePath, static _ => Task.FromResult(true),
            preferredKind, options, defaultMeshRole, targetObjectId, targetPoseFrame, cancellationToken);

    /// <summary>Invokes the reviewer on the workspace owner before staging any lossy mesh.</summary>
    public static async Task<EditorPluginImportCommitResult> ImportWithPluginReviewAsync(
        EditorProjectWorkspace workspace,
        IPluginAssetImporter importer,
        string sourcePath,
        Func<ConversionDiagnosticReport, Task<bool>> confirmMesh,
        ImportedAssetKind? preferredKind = null,
        StyleMaterialBindingData? options = null,
        WorkspaceModelRole defaultMeshRole = WorkspaceModelRole.Character,
        Guid? targetObjectId = null,
        uint targetPoseFrame = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(importer);
        ArgumentNullException.ThrowIfNull(confirmMesh);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        string fullSourcePath = Path.GetFullPath(sourcePath);
        var imported = await Task.Run(
            () => importer.ImportAsync(new PluginAssetImportRequest(fullSourcePath, preferredKind, options), cancellationToken),
            cancellationToken).ConfigureAwait(false);

        if (imported is null)
            throw new InvalidDataException($"Importer '{importer.ImporterId}' returned null asset data.");
        if ((importer.SupportedKinds & imported.Kind) == 0)
            throw new InvalidOperationException($"Importer '{importer.ImporterId}' returned unsupported kind '{imported.Kind}'.");

        return await workspace.ExecuteOnUiOwnerAsync<EditorPluginImportCommitResult>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (imported)
            {
                case ImportedMeshAsset mesh:
                    return CommitMeshAsync(workspace, mesh, defaultMeshRole, confirmMesh, cancellationToken);

                case ImportedMotionAsset motion:
                {
                    var session = workspace.Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
                    bool hasActorKeys = (motion.BoneKeyframes?.Count ?? 0) > 0
                        || (motion.MorphKeyframes?.Count ?? 0) > 0
                        || (motion.IkKeyframes?.Count ?? 0) > 0;
                    Guid? resolvedActorId = null;
                    string actorModelName = "Model";
                    if (hasActorKeys)
                    {
                        var actor = ResolveTargetActor(workspace, targetObjectId);
                        resolvedActorId = actor.ObjectId;
                        actorModelName = string.IsNullOrWhiteSpace(actor.Model.Name) ? "Model" : actor.Model.Name;
                    }

                    var (actorVmd, sceneVmd) = PluginAssetInterchangeConverters.ConvertMotionToVmd(ToNeutralMotion(motion), actorModelName);
                    if (actorVmd is null && sceneVmd is null)
                        return Task.FromResult(new EditorPluginImportCommitResult(ImportedAssetKind.Motion, resolvedActorId, motion.Name));

                    workspace.Edit(edit =>
                    {
                        if (actorVmd is not null && resolvedActorId is { } actorId)
                        {
                            int idx = edit.Motions.FindIndex(m => m.ObjectId == actorId);
                            if (idx < 0)
                                throw new InvalidOperationException(EditorLocalization.Text("选中的模型已被移除。"));
                            edit.Motions[idx] = workspace.CaptureActorMotion(edit.Motions[idx], actorVmd);
                        }
                        if (sceneVmd is not null)
                        {
                            edit.SceneMotion = SceneMotionAsset.FromMotion(
                                sceneVmd,
                                edit.SceneMotion?.Name ?? "scene.vmd",
                                new VmdWriteOptions { AnsiCodePage = edit.SceneMotion?.AnsiCodePage ?? 932 });
                        }
                    });
                    workspace.PluginService?.EventBus.Publish(
                        new AnimationChangedEvent(DateTimeOffset.UtcNow, workspace.DocumentId, actorVmd is not null ? resolvedActorId : null, "import-motion"));
                    return Task.FromResult(new EditorPluginImportCommitResult(ImportedAssetKind.Motion, resolvedActorId, motion.Name));
                }

                case ImportedPoseAsset pose:
                {
                    var actor = ResolveTargetActor(workspace, targetObjectId);
                    var vpd = PluginAssetInterchangeConverters.ConvertPoseToVpd(ToNeutralPose(pose));
                    var records = VpdMotionAdapter.Convert(vpd, actor.Model, targetPoseFrame);
                    var editor = new MotionEditor(actor.Motion);
                    var plan = editor.PrepareRegister(records);
                    editor.Apply(plan, confirmOverwrite: true);
                    workspace.CommitMotion(actor.ObjectId, editor.ExportMotion());
                    return Task.FromResult(new EditorPluginImportCommitResult(ImportedAssetKind.Pose, actor.ObjectId, pose.Name));
                }

                case ImportedLightPackAsset lightPack:
                {
                    if (workspace.ProjectFormat != EditorProjectFormat.Modern)
                        throw new NotSupportedException("Native light packs are only supported in Modern engine projects.");
                    var snapshot = PluginAssetInterchangeConverters.ConvertLightPackToSnapshot(ToNeutralLightPack(lightPack));
                    workspace.EditLighting(new EditorLightingDraft(snapshot));
                    return Task.FromResult(new EditorPluginImportCommitResult(ImportedAssetKind.LightPack, null, lightPack.Name));
                }

                default:
                    throw new NotSupportedException($"Unsupported imported asset type '{imported.GetType().Name}'.");
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<EditorPluginImportCommitResult> CommitMeshAsync(
        EditorProjectWorkspace workspace, ImportedMeshAsset mesh, WorkspaceModelRole defaultMeshRole,
        Func<ConversionDiagnosticReport, Task<bool>> confirmMesh, CancellationToken cancellationToken)
    {
        var conversion = await Task.Run(
            () => PluginAssetInterchangeConverters.ConvertMeshToPmxWithDiagnostics(ToNeutralMesh(mesh)), cancellationToken);
        string stageDir = Path.Combine(workspace.PackageCacheDirectory, "imported-assets", Guid.NewGuid().ToString("N"));
        string pmxPath = await PluginAssetInterchangeConverters.StageReviewedMeshAsync(
            conversion, stageDir, confirmMesh, cancellationToken);
        SceneAnimationModelAsset asset;
        try
        {
            asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, workspace.Preferences.PmxMaxBytes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception loadError)
        {
            // Only this unpublished import owns the new directory. Never remove files after AddModel starts.
            try { Directory.Delete(stageDir, recursive: true); }
            catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException)
            {
                loadError.Data["MeshImportCleanupError"] = cleanupError;
            }
            throw;
        }

        var role = defaultMeshRole == WorkspaceModelRole.Unspecified ? ModelRole.Character : (ModelRole)defaultMeshRole;
        Guid id = workspace.AddModel(pmxPath, asset, new EditorModelImportOptions(new ModelPurpose(role)));
        return new EditorPluginImportCommitResult(ImportedAssetKind.Mesh, id, mesh.Name);
    }

    public static async Task ExportWithPluginAsync(
        EditorProjectWorkspace workspace,
        IPluginAssetExporter exporter,
        string destinationPath,
        Guid? actorObjectId = null,
        StyleMaterialBindingData? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(exporter);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        string fullDestPath = Path.GetFullPath(destinationPath);
        var snapshot = await workspace.CaptureWorkspaceSnapshotAsync(cancellationToken).ConfigureAwait(false);

        ActorMotionSnapshot? actorMotion = null;
        Guid? targetActor = actorObjectId ?? snapshot.Selection.SelectedObjectId ?? snapshot.Scene.Models.FirstOrDefault()?.ObjectId;
        if (targetActor is { } id && snapshot.Scene.Models.Any(m => m.ObjectId == id))
            actorMotion = await workspace.CaptureActorMotionAsync(id, cancellationToken).ConfigureAwait(false);

        SceneTracksSnapshot? sceneTracks = snapshot.HasProject
            ? await workspace.CaptureSceneTracksAsync(cancellationToken).ConfigureAwait(false)
            : null;

        var request = new PluginAssetExportRequest(fullDestPath, snapshot, actorMotion, sceneTracks, options);
        await Task.Run(() => exporter.ExportAsync(request, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static SceneActorMotion ResolveTargetActor(EditorProjectWorkspace workspace, Guid? targetObjectId)
    {
        var motions = workspace.Motions;
        if (motions.Count == 0)
            throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        if (targetObjectId is { } id)
            return motions.FirstOrDefault(m => m.ObjectId == id)
                ?? throw new ArgumentException($"Model '{id:D}' was not found in the workspace.", nameof(targetObjectId));
        return motions[0];
    }

    private static NeutralImportedMesh ToNeutralMesh(ImportedMeshAsset mesh)
    {
        if (string.IsNullOrWhiteSpace(mesh.Name))
            throw new InvalidDataException("Imported mesh requires a non-empty name.");
        if (mesh.Vertices is null)
            throw new InvalidDataException("Imported mesh requires a non-null vertex collection.");
        if (mesh.Indices is null)
            throw new InvalidDataException("Imported mesh requires a non-null index collection.");

        return new(
            mesh.Name,
            mesh.Vertices.Select(static v => v is null
                ? throw new InvalidDataException("Imported mesh contains a null vertex entry.")
                : new NeutralImportedVertex(v.Position, v.Normal, v.Uv, v.BoneIndices, v.BoneWeights, v.EdgeScale)).ToArray(),
            mesh.Indices,
            (mesh.Materials ?? []).Select(static m => m is null
                ? throw new InvalidDataException("Imported mesh contains a null material entry.")
                : new NeutralImportedMaterial(m.Name, m.Diffuse, m.Specular, m.SpecularPower, m.Ambient, m.DiffuseTextureIndex, m.BothFaces, m.EdgeEnabled, m.EdgeColor, m.EdgeSize)).ToArray(),
            (mesh.Textures ?? []).Select(static t => t is null
                ? throw new InvalidDataException("Imported mesh contains a null texture entry.")
                : new NeutralImportedTexture(t.Name, t.Width, t.Height, (NeutralImportedPixelFormat)t.Format, t.Pixels)).ToArray(),
            mesh.Bones?.Select(static b => b is null
                ? throw new InvalidDataException("Imported mesh contains a null bone entry.")
                : new NeutralImportedBone(b.Name, b.ParentIndex, b.Position, b.CanRotate, b.CanTranslate)).ToArray(),
            mesh.Morphs?.Select(static m => m is null
                ? throw new InvalidDataException("Imported mesh contains a null morph entry.")
                : new NeutralImportedMorph(m.Name, m.ControlPanel, m.MorphType, m.VertexOffsets)).ToArray());
    }

    private static NeutralImportedMotion ToNeutralMotion(ImportedMotionAsset motion)
        => new(
            motion.Name ?? string.Empty,
            (motion.BoneKeyframes ?? []).Select(static k => k is null
                ? throw new InvalidDataException("Imported motion contains a null bone keyframe.")
                : new NeutralImportedBoneKeyframe(k.BoneName, k.Frame, k.Translation, k.Rotation, k.Interpolation)).ToArray(),
            (motion.MorphKeyframes ?? []).Select(static k => k is null
                ? throw new InvalidDataException("Imported motion contains a null morph keyframe.")
                : new NeutralImportedMorphKeyframe(k.MorphName, k.Frame, k.Weight)).ToArray(),
            motion.IkKeyframes?.Select(static k => k is null
                ? throw new InvalidDataException("Imported motion contains a null IK keyframe.")
                : new NeutralImportedIkKeyframe(k.Frame, k.Visible, k.Switches)).ToArray(),
            motion.CameraKeyframes?.Select(static k => k is null
                ? throw new InvalidDataException("Imported motion contains a null camera keyframe.")
                : ToNeutralCameraKeyframe(k)).ToArray(),
            motion.LightKeyframes?.Select(static k => k is null
                ? throw new InvalidDataException("Imported motion contains a null light keyframe.")
                : new NeutralImportedLightKeyframe(k.Frame, k.Color, k.Direction)).ToArray(),
            motion.SelfShadowKeyframes?.Select(static k => k is null
                ? throw new InvalidDataException("Imported motion contains a null self-shadow keyframe.")
                : new NeutralImportedSelfShadowKeyframe(k.Frame, k.Mode, k.Distance)).ToArray());

    private static NeutralImportedCameraKeyframe ToNeutralCameraKeyframe(CameraKeyframeData k)
    {
        if (k.ViewOffset == System.Numerics.Vector2.Zero || k.ParentObjectId.HasValue)
            return new NeutralImportedCameraKeyframe(k.Frame, k.LookAt, k.AngleRadians, k.Distance, k.FovDegrees, k.Perspective, k.Interpolation);

        var folded = new PmmCameraPose(
            k.LookAt,
            k.AngleRadians,
            k.Distance,
            k.FovDegrees,
            k.Perspective,
            IgnoreParentRotation: k.IgnoreParentRotation,
            ViewOffset: k.ViewOffset).ToKeyframePose();
        return new NeutralImportedCameraKeyframe(k.Frame, folded.LookAt, folded.Angle, folded.Distance, folded.Fov, folded.Perspective, k.Interpolation);
    }

    private static NeutralImportedPose ToNeutralPose(ImportedPoseAsset pose)
        => new(
            pose.Name ?? string.Empty,
            (pose.Bones ?? []).Select(static b => b is null
                ? throw new InvalidDataException("Imported pose contains a null bone entry.")
                : new NeutralImportedBonePose(b.BoneName, b.Translation, b.Rotation)).ToArray(),
            (pose.Morphs ?? []).Select(static m => m is null
                ? throw new InvalidDataException("Imported pose contains a null morph entry.")
                : new NeutralImportedMorphPose(m.MorphName, m.Weight)).ToArray());

    private static NeutralImportedLightPack ToNeutralLightPack(ImportedLightPackAsset pack)
        => new(
            pack.Name ?? string.Empty,
            (pack.Lights ?? []).Select(static l => l is null
                ? throw new InvalidDataException("Imported light pack contains a null light entry.")
                : new NeutralImportedNativeLight(
                    l.Id,
                    l.Name,
                    (global::Yukiori.Core.SceneLightKind)l.Kind,
                    l.Position,
                    l.Rotation,
                    l.Color,
                    l.Intensity,
                    l.Range,
                    l.InnerConeRadians,
                    l.OuterConeRadians,
                    l.Enabled,
                    l.CastShadows,
                    l.GroupId,
                    l.ParentObjectId,
                    l.ParentBoneIndex,
                    (global::Yukiori.Core.SceneLightReceiverMode)l.ReceiverMode,
                    l.ReceiverObjectIds,
                    l.AreaSize,
                    l.AimDistance)).ToArray(),
            (pack.Groups ?? []).Select(static g => g is null
                ? throw new InvalidDataException("Imported light pack contains a null group entry.")
                : new NeutralImportedLightGroup(g.Id, g.Name, g.Enabled, g.Intensity)).ToArray(),
            pack.LightingSettings is null ? null : new global::Yukiori.Core.SceneLightingSettings(pack.LightingSettings.EnvironmentStrength, pack.LightingSettings.ExposureEv));
}
