// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

internal sealed record PreparedModelMaterialReload(
    Guid ObjectId,
    OriginalFrameScene PreviousSource,
    OriginalFrameScene ReloadedSource,
    PmxModel OriginalModel,
    PmxModel EffectiveModel,
    D3D12MaterialBindingProfile? RefreshedProfile);

internal interface IWorkspaceMaterialReloadHost
{
    bool IsDisposed { get; }
    SceneProjectSession? Session { get; }
    IEditorRenderEngine RenderEngine { get; }
    IEditorProjectMetadata? ProjectMetadata { get; }
    IReadOnlyDictionary<Guid, D3D12MaterialBindingProfile> MaterialBindings { get; }
    D3D12ViewStyleCatalog StyleCatalog { get; }
    long PmxMaxBytes { get; }
    PmaLoadOptions PackageLimits { get; }
    Func<Task>? BeforeMaterialReloadCommitHook { get; }

    void ThrowIfDisposed();
    HashSet<Guid> SnapshotPortableUnbackedAccessories();
    Task WaitEditGateAsync(CancellationToken token);
    void ReleaseEditGate();
    Dictionary<Guid, D3D12MaterialBindingProfile> SnapshotMappings();
    PmxModel ReadModel(string path, long maxBytes, CancellationToken token);
    void CompleteReloadCommit(
        SceneProjectSession session,
        IReadOnlyList<PreparedModelMaterialReload> preparedModels,
        HashSet<Guid>? reloadedAccessoryIds,
        Dictionary<Guid, D3D12MaterialBindingProfile> commitBeforeMappings,
        IEditorProjectMetadata? beforeMetadata,
        IEditorProjectMetadata? candidateMetadata,
        Guid? singleObjectId);
}

/// <summary>
/// Two-phase material and accessory reloader owned by <see cref="EditorProjectWorkspace"/>.
/// Runs disk reads, topology checks, texture budget checks, Classic toon/accessory preparation
/// and Modern binding profile remapping off-lock, then validates all stale guards under the
/// workspace edit gate before committing atomically.
/// </summary>
internal sealed class WorkspaceMaterialReloader(IWorkspaceMaterialReloadHost host)
{
    private readonly IWorkspaceMaterialReloadHost host = host ?? throw new ArgumentNullException(nameof(host));

    internal Task<EditorMaterialReloadResult> ReloadModelMaterialsAsync(Guid objectId, CancellationToken token)
        => ReloadMaterialsCoreAsync(objectId, includeAccessories: false, token);

    internal Task<EditorMaterialReloadResult> ReloadAllMaterialsAsync(CancellationToken token)
        => ReloadMaterialsCoreAsync(singleObjectId: null, includeAccessories: true, token);

    private sealed record CharacterEdit(PmxMaterialPropertyChange Change, Func<bool> TargetIsCurrent);

    internal Task ApplyCharacterMaterialAsync(Guid objectId, PmxMaterialPropertyChange change,
        Func<bool> targetIsCurrent, CancellationToken token)
        => ReloadMaterialsCoreAsync(objectId, includeAccessories: false, token, new(change, targetIsCurrent));

    private async Task<EditorMaterialReloadResult> ReloadMaterialsCoreAsync(
        Guid? singleObjectId,
        bool includeAccessories,
        CancellationToken token,
        CharacterEdit? characterEdit = null)
    {
        host.ThrowIfDisposed();
        token.ThrowIfCancellationRequested();
        var session = host.Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));

        var beforeMetadata = host.ProjectMetadata;
        var initialMappings = host.SnapshotMappings();
        var styleCatalog = host.StyleCatalog;
        var maxBytes = host.PmxMaxBytes;
        var packageLimits = host.PackageLimits;
        var authoredMotions = session.CaptureAuthoredContent().Motions.ToDictionary(m => m.ObjectId, m => m.Model);

        EditableSceneObject[] targets;
        if (singleObjectId is { } targetId)
        {
            var match = session.Objects.SingleOrDefault(o => o.Id == targetId)
                ?? throw new ArgumentException(EditorLocalization.Text("选中的模型已不存在。"), nameof(singleObjectId));
            targets = [match];
        }
        else
        {
            targets = session.Objects.ToArray();
        }

        var classicEngine = host.RenderEngine as EditorClassicRenderEngine;
        var classicState = beforeMetadata as EditorClassicDocumentState;
        var accessories = session.Accessories.ToArray();
        var unbackedAccessoryIds = host.SnapshotPortableUnbackedAccessories();
        var targetStyleIds = targets.ToDictionary(
            t => t.Id,
            t => session.GetRenderingStyle(t.Id).StableId);

        var (preparedModels, reloadedAccessories, reloadedAccessoryAssets, reloadedAccessoryIds) = await Task.Run(() =>
        {
            using var textureCache = new SceneTextureCache();
            var modelResults = new List<PreparedModelMaterialReload>(targets.Length);

            foreach (var obj in targets)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(obj.SourcePath) || !File.Exists(obj.SourcePath))
                    throw new FileNotFoundException(
                        EditorLocalization.Format("Mda.Text.Materials.ReloadSourceMissing", obj.Name, obj.SourcePath),
                        obj.SourcePath);

                var actorModel = authoredMotions[obj.Id];
                var effectiveModel = PrepareModel(obj, actorModel, characterEdit, maxBytes, token);

                string fullPath = Path.GetFullPath(obj.SourcePath);
                string root = Path.GetDirectoryName(fullPath)!;
                EditorAssetPrefetch.PrefetchTextures(textureCache, effectiveModel, root, token);
                SceneTexture? LoadTexture(string relative)
                {
                    var texture = EditorAssetPrefetch.LoadTexture(textureCache, root, relative, token);
                    if (texture is null && characterEdit is not null)
                        throw new FileNotFoundException(EditorLocalization.Format("Mda.Text.CharEdit.Missing", relative));
                    return texture;
                }
                var adapted = PmxOriginalStyleAdapter.FromRestPose(effectiveModel, LoadTexture,
                    profile: obj.Source.Surface.Profile);

                var before = obj.Source.Surface.Snapshot;
                var reloadedTextures = adapted.Scene.Snapshot.Textures.ToArray();
                int oldSuffixStart = MaxAuthoredTextureOrdinal(obj.Source) + 1;
                int newAuthoredCount = reloadedTextures.Length;
                if (classicEngine is null)
                    reloadedTextures = CombineAuthoredAndSuffixTextures(reloadedTextures, before.Textures, oldSuffixStart);

                var reloadedSnapshot = new Yukiori.Core.SceneSnapshot(
                    before.Vertices,
                    before.Indices,
                    adapted.Scene.Snapshot.Materials,
                    reloadedTextures,
                    before.World,
                    before.Camera,
                    before.LightDirection,
                    before.AdditionalUvs,
                    before.RawRadialSeeds);
                if (before.HasDynamicVertices)
                    reloadedSnapshot = reloadedSnapshot.WithDeformedVertices(before.Vertices.ToArray());

                OriginalOutlineData? effectiveOutline = null;
                if (obj.Source.Outline is { } existingOutline)
                {
                    var candidateOutline = PmxOriginalOutlineAdapter.FromRestPose(effectiveModel);
                    effectiveOutline = OutlinesEqual(existingOutline, candidateOutline) ? existingOutline : candidateOutline;
                }

                var candidateFlags = PmxOriginalFrameAdapter.FromMaterials(effectiveModel);
                var effectiveFlags = obj.Source.Materials.SequenceEqual(candidateFlags)
                    ? obj.Source.Materials
                    : candidateFlags;

                var candidateSource = new OriginalFrameScene(
                    new OriginalStyleScene(reloadedSnapshot, adapted.Scene.Materials, obj.Source.Surface.Profile),
                    effectiveOutline,
                    obj.Source.OutlineOptions,
                    obj.Source.Options,
                    effectiveFlags,
                    obj.Source.Lighting,
                    obj.Source.EditorOverlay);

                OriginalFrameScene reloadedSource;
                D3D12MaterialBindingProfile? refreshedProfile = null;

                if (classicEngine is not null)
                {
                    var asset = new SceneAnimationModelAsset(effectiveModel, candidateSource);
                    if (classicState?.Toons is { } existingToons)
                    {
                        try
                        {
                            asset = existingToons.Apply(obj.Id, asset, fullPath, token);
                        }
                        catch (InvalidDataException) when (!ReferenceEquals(effectiveModel, actorModel))
                        {
                            asset = existingToons.ApplyForMaterialReload(
                                obj.Id,
                                asset,
                                fullPath,
                                classicEngine.ToonResources is null ? null : classicEngine.ToonResources.LoadCommon,
                                classicEngine.ToonResources is null ? null : classicEngine.ToonResources.LoadDefault,
                                token);
                        }
                    }
                    else
                    {
                        asset = classicEngine.PrepareModelAsset(asset, fullPath, token);
                    }
                    reloadedSource = asset.Source;
                }
                else
                {
                    reloadedSource = candidateSource;
                    if (initialMappings.TryGetValue(obj.Id, out var existingProfile))
                    {
                        var ordinalMap = BuildTextureOrdinalMap(
                            root,
                            actorModel,
                            obj.Source,
                            effectiveModel,
                            reloadedSource,
                            oldSuffixStart,
                            newAuthoredCount,
                            before.Textures.Count);
                        refreshedProfile = RefreshModernProfile(
                            existingProfile,
                            reloadedSource,
                            obj.Id,
                            obj.Name,
                            targetStyleIds[obj.Id],
                            ordinalMap,
                            styleCatalog);
                    }
                }

                modelResults.Add(new PreparedModelMaterialReload(
                    obj.Id,
                    obj.Source,
                    reloadedSource,
                    actorModel,
                    effectiveModel,
                    refreshedProfile));
            }

            SceneProjectAccessory[]? nextAccessories = null;
            IClassicCompatAccessoryAssets? nextAccessoryAssets = null;
            HashSet<Guid>? reloadedIds = null;
            if (includeAccessories
                && classicEngine is not null
                && classicState?.AccessoryAssets is not null
                && accessories.Length > 0)
            {
                var withRootedPath = accessories
                    .Where(a => a.Asset.SourceSnapshot?.OriginalPath is { } p && Path.IsPathFullyQualified(p))
                    .ToArray();
                if (withRootedPath.Length > 0)
                {
                    // Portable .pmc accessories whose original .x never existed on this machine at open time are skipped.
                    // Any accessory that existed at import/open time (or exists now) must fail atomically if missing on disk.
                    var missingRequired = withRootedPath
                        .Where(a => !File.Exists(a.Asset.SourceSnapshot!.OriginalPath)
                            && !unbackedAccessoryIds.Contains(a.ObjectId))
                        .ToArray();
                    if (missingRequired.Length > 0)
                    {
                        string missingPath = missingRequired[0].Asset.SourceSnapshot!.OriginalPath;
                        throw new FileNotFoundException(
                            EditorLocalization.Format("Mda.Text.Materials.ReloadAccessorySourceMissing", Path.GetFileName(missingPath), missingPath),
                            missingPath);
                    }

                    var presentIds = withRootedPath
                        .Where(a => File.Exists(a.Asset.SourceSnapshot!.OriginalPath))
                        .Select(a => a.ObjectId)
                        .ToHashSet();
                    if (presentIds.Count > 0)
                    {
                        reloadedIds = presentIds;
                        var reloadedList = new List<SceneProjectAccessory>(presentIds.Count);
                        for (int i = 0; i < accessories.Length; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            var current = accessories[i];
                            if (!presentIds.Contains(current.ObjectId)
                                || current.Asset.SourceSnapshot is not { } snap)
                            {
                                continue;
                            }

                            var readOptions = snap.ReadOptions;
                            float unitScale = snap.UnitScale;
                            string origPath = snap.OriginalPath;
                            var bytes = EditorProjectInterchange.ReadPmmImportBytes(origPath, readOptions.MaxInputBytes, token);
                            var prepared = PreparedPmmAccessory.FromOriginalBytes(
                                current.Asset.Index,
                                origPath,
                                bytes,
                                readOptions: readOptions,
                                unitScale: unitScale,
                                diagnostics: current.Asset.Diagnostics,
                                cancellationToken: token);
                            ValidateAccessoryGeometryCompatible(Path.GetFileName(origPath), current.Asset, prepared);
                            reloadedList.Add(new SceneProjectAccessory(current.ObjectId, prepared));
                        }

                        nextAccessoryAssets = classicState.AccessoryAssets.CaptureIncremental(
                            reloadedList,
                            (bytes, authoredToken) => EditorTextureLoader.Decode(bytes, authoredToken, token),
                            packageLimits,
                            token);
                        nextAccessories = nextAccessoryAssets.Accessories.ToArray();
                    }
                }
            }

            return (modelResults, nextAccessories, nextAccessoryAssets, reloadedIds);
        }, token);

        if (host.BeforeMaterialReloadCommitHook is { } beforeCommitHook)
            await beforeCommitHook();

        await host.WaitEditGateAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (host.IsDisposed
                || !ReferenceEquals(host.Session, session)
                || characterEdit is not null && !characterEdit.TargetIsCurrent())
            {
                throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"));
            }

            var commitMetadata = host.ProjectMetadata;
            if (!ReferenceEquals(commitMetadata, beforeMetadata))
            {
                // A concurrent in-place edit can rebind another actor while retaining all Classic inputs.
                if (classicState is null || commitMetadata is not EditorClassicDocumentState current
                    || !ReferenceEquals(current.PreparedProject, classicState.PreparedProject)
                    || !ReferenceEquals(current.Effects, classicState.Effects)
                    || !ReferenceEquals(current.Toons, classicState.Toons)
                    || !ReferenceEquals(current.AccessoryAssets, classicState.AccessoryAssets))
                    throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"));
                classicState = current;
            }
            var currentModels = session.CaptureAuthoredContent().Motions.ToDictionary(m => m.ObjectId, m => m.Model);
            foreach (var item in preparedModels)
            {
                var currentObj = session.Objects.SingleOrDefault(o => o.Id == item.ObjectId);
                if (currentObj is null
                    || !ReferenceEquals(currentModels.GetValueOrDefault(item.ObjectId), item.OriginalModel)
                    || !ReferenceEquals(currentObj.Source, item.PreviousSource)
                    || !Equals(host.MaterialBindings.GetValueOrDefault(item.ObjectId), initialMappings.GetValueOrDefault(item.ObjectId))
                    || (classicEngine is null
                        && !string.Equals(session.GetRenderingStyle(item.ObjectId).StableId, targetStyleIds[item.ObjectId], StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"));
                }
            }

            if (singleObjectId is null && session.Objects.Count != targets.Length)
                throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"));

            if (reloadedAccessories is not null)
            {
                if (session.Accessories.Count != accessories.Length)
                    throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"));
                for (int i = 0; i < accessories.Length; i++)
                {
                    if (!ReferenceEquals(session.Accessories[i], accessories[i]))
                        throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"));
                }
            }

            // Capture full workspace mappings right before committing so concurrent reloads on other
            // models do not lose their updated profiles if this edit is later undone.
            var commitBeforeMappings = host.SnapshotMappings();
            var candidateMetadata = commitMetadata;
            session.Edit(edit =>
            {
                foreach (var item in preparedModels)
                {
                    edit.Composition.ReloadMaterialSource(item.ObjectId, item.ReloadedSource);
                    if (!ReferenceEquals(item.EffectiveModel, item.OriginalModel))
                    {
                        int motionIndex = edit.Motions.FindIndex(m => m.ObjectId == item.ObjectId);
                        if (motionIndex >= 0)
                            edit.Motions[motionIndex] = edit.Motions[motionIndex] with { Model = item.EffectiveModel };
                    }
                }

                if (reloadedAccessories is not null)
                {
                    for (int i = 0; i < reloadedAccessories.Length; i++)
                        edit.Accessories[i] = reloadedAccessories[i];
                }

                if (classicState is not null)
                {
                    candidateMetadata = classicState.PrepareMaterialReload(
                        edit,
                        classicEngine?.ToonResources,
                        reloadedAccessoryAssets,
                        token);
                }
            }, token);

            host.CompleteReloadCommit(
                session,
                preparedModels,
                reloadedAccessoryIds,
                commitBeforeMappings,
                commitMetadata,
                candidateMetadata,
                singleObjectId);
        }
        finally
        {
            host.ReleaseEditGate();
        }

        int reloadedAccessoryCount = reloadedAccessoryIds?.Count ?? 0;
        return new EditorMaterialReloadResult(
            preparedModels.Count,
            reloadedAccessoryCount,
            singleObjectId.HasValue ? targets[0].Name : null);
    }

    private PmxModel PrepareModel(EditableSceneObject obj, PmxModel actorModel, CharacterEdit? edit,
        long maxBytes, CancellationToken token)
    {
        // Panel edits start from the live PMX so other unsaved edits survive.
        if (edit is not null)
            return new PmxMaterialEditPatch { MaterialChanges = [edit.Change] }.Apply(actorModel);

        var diskModel = host.ReadModel(obj.SourcePath, maxBytes, token);
        ValidateModelTopologyCompatible(obj.Name, actorModel, diskModel);
        return MergeReloadedMaterials(actorModel, diskModel);
    }

    internal static SceneTexture[] CombineAuthoredAndSuffixTextures(
        IReadOnlyList<SceneTexture> authoredTextures,
        IReadOnlyList<SceneTexture> previousTextures,
        int oldSuffixStart)
    {
        int newAuthoredCount = authoredTextures.Count;
        int suffixCount = Math.Max(0, previousTextures.Count - oldSuffixStart);
        if (newAuthoredCount + suffixCount > D3D12MaterialBindingPma.MaxTexturesPerObject)
            throw new InvalidDataException("Reloaded texture table exceeds the portable material texture budget.");
        if (suffixCount > 0)
            return [.. authoredTextures, .. previousTextures.Skip(oldSuffixStart)];
        return authoredTextures is SceneTexture[] array ? array : authoredTextures.ToArray();
    }

    internal static void ValidateModelTopologyCompatible(string modelName, PmxModel current, PmxModel disk)
    {
        if (disk.Vertices.Count != current.Vertices.Count
            || disk.Faces.Count != current.Faces.Count
            || disk.Materials.Count != current.Materials.Count
            || disk.Header.AdditionalUvCount != current.Header.AdditionalUvCount)
        {
            throw new InvalidOperationException(
                EditorLocalization.Format("Mda.Text.Materials.ReloadTopologyChanged", modelName));
        }

        for (int i = 0; i < current.Materials.Count; i++)
        {
            if (disk.Materials[i].FaceVertexCount != current.Materials[i].FaceVertexCount)
            {
                throw new InvalidOperationException(
                    EditorLocalization.Format("Mda.Text.Materials.ReloadTopologyChanged", modelName));
            }
        }

        for (int i = 0; i < current.Faces.Count; i++)
        {
            if (disk.Faces[i] != current.Faces[i])
            {
                throw new InvalidOperationException(
                    EditorLocalization.Format("Mda.Text.Materials.ReloadTopologyChanged", modelName));
            }
        }
    }

    internal static void ValidateAccessoryGeometryCompatible(string accessoryName, PreparedPmmAccessory current, PreparedPmmAccessory candidate)
    {
        if (current.Document is { } prevDoc
            && candidate.Document is { } nextDoc
            && prevDoc.Materials.Count != nextDoc.Materials.Count)
        {
            throw new InvalidOperationException(
                EditorLocalization.Format("Mda.Text.Materials.ReloadAccessoryTopologyChanged", accessoryName));
        }

        var prevSnap = current.Source.Surface.Snapshot;
        var nextSnap = candidate.Source.Surface.Snapshot;
        if (!prevSnap.Vertices.SequenceEqual(nextSnap.Vertices)
            || !prevSnap.Indices.SequenceEqual(nextSnap.Indices)
            || prevSnap.Materials.Count != nextSnap.Materials.Count)
        {
            throw new InvalidOperationException(
                EditorLocalization.Format("Mda.Text.Materials.ReloadAccessoryTopologyChanged", accessoryName));
        }

        for (int i = 0; i < prevSnap.Materials.Count; i++)
        {
            if (prevSnap.Materials[i].StartIndex != nextSnap.Materials[i].StartIndex
                || prevSnap.Materials[i].IndexCount != nextSnap.Materials[i].IndexCount)
            {
                throw new InvalidOperationException(
                    EditorLocalization.Format("Mda.Text.Materials.ReloadAccessoryTopologyChanged", accessoryName));
            }
        }
    }

    internal static PmxModel MergeReloadedMaterials(PmxModel current, PmxModel disk)
    {
        int nextTextureIndexSize = Math.Max(current.Header.TextureIndexSize, disk.Header.TextureIndexSize);
        if (current.Textures.SequenceEqual(disk.Textures, StringComparer.Ordinal)
            && MaterialsEqual(current.Materials, disk.Materials)
            && current.Header.TextureIndexSize == nextTextureIndexSize)
        {
            return current;
        }

        var nextHeader = current.Header.TextureIndexSize == nextTextureIndexSize
            ? current.Header
            : new PmxHeader
            {
                Version = current.Header.Version,
                HeaderDataSize = current.Header.HeaderDataSize,
                TextEncoding = current.Header.TextEncoding,
                AdditionalUvCount = current.Header.AdditionalUvCount,
                VertexIndexSize = current.Header.VertexIndexSize,
                TextureIndexSize = nextTextureIndexSize,
                MaterialIndexSize = current.Header.MaterialIndexSize,
                BoneIndexSize = current.Header.BoneIndexSize,
                MorphIndexSize = current.Header.MorphIndexSize,
                RigidBodyIndexSize = current.Header.RigidBodyIndexSize
            };

        return new PmxModel
        {
            Header = nextHeader,
            Name = current.Name,
            EnglishName = current.EnglishName,
            Comment = current.Comment,
            EnglishComment = current.EnglishComment,
            Vertices = current.Vertices,
            Faces = current.Faces,
            Textures = disk.Textures,
            Materials = disk.Materials,
            Bones = current.Bones,
            Morphs = current.Morphs,
            DisplayFrames = current.DisplayFrames,
            RigidBodies = current.RigidBodies,
            Joints = current.Joints,
            SoftBodies = current.SoftBodies
        };
    }

    internal static bool MaterialsEqual(IReadOnlyList<PmxMaterial> first, IReadOnlyList<PmxMaterial> second)
    {
        if (first.Count != second.Count)
            return false;
        for (int i = 0; i < first.Count; i++)
        {
            var a = first[i];
            var b = second[i];
            if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)
                || !string.Equals(a.EnglishName, b.EnglishName, StringComparison.Ordinal)
                || a.Diffuse != b.Diffuse
                || a.Specular != b.Specular
                || !a.SpecularPower.Equals(b.SpecularPower)
                || a.Ambient != b.Ambient
                || a.DrawMode != b.DrawMode
                || a.EdgeColor != b.EdgeColor
                || !a.EdgeSize.Equals(b.EdgeSize)
                || a.TextureIndex != b.TextureIndex
                || a.SphereTextureIndex != b.SphereTextureIndex
                || a.SphereMode != b.SphereMode
                || a.ToonMode != b.ToonMode
                || a.ToonTextureIndex != b.ToonTextureIndex
                || !string.Equals(a.Memo, b.Memo, StringComparison.Ordinal)
                || a.FaceVertexCount != b.FaceVertexCount)
            {
                return false;
            }
        }
        return true;
    }

    internal static bool OutlinesEqual(OriginalOutlineData first, OriginalOutlineData second)
        => first.Materials.SequenceEqual(second.Materials) && first.Vertices.SequenceEqual(second.Vertices);

    internal static int MaxAuthoredTextureOrdinal(OriginalFrameScene source)
    {
        int maxOrdinal = -1;
        var snapshot = source.Surface.Snapshot;
        for (int i = 0; i < snapshot.Materials.Count; i++)
        {
            var mat = snapshot.Materials[i];
            if (mat.DiffuseTexture > maxOrdinal) maxOrdinal = mat.DiffuseTexture;
            if (mat.ToonTexture > maxOrdinal) maxOrdinal = mat.ToonTexture;
            var binding = source.Surface.Materials[i];
            if (binding.SphereTexture > maxOrdinal) maxOrdinal = binding.SphereTexture;
        }
        return maxOrdinal;
    }

    internal static IReadOnlyDictionary<int, int> BuildTextureOrdinalMap(
        string modelDirectory,
        PmxModel oldModel,
        OriginalFrameScene oldSource,
        PmxModel newModel,
        OriginalFrameScene newSource,
        int oldSuffixStart,
        int newAuthoredCount,
        int oldTotalTextures)
    {
        var tokenComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string NormalizeToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
                return string.Empty;
            try
            {
                return EditorTextureLoader.ResolveLocalPath(modelDirectory, token);
            }
            catch (InvalidDataException)
            {
                return token.Replace('\\', '/');
            }
        }

        Dictionary<int, (string Token, int PmxIndex)> CollectAuthoredTokens(
            PmxModel model, OriginalFrameScene source, int limit)
        {
            var result = new Dictionary<int, (string Token, int PmxIndex)>();
            var mats = source.Surface.Snapshot.Materials;
            var bindings = source.Surface.Materials;
            for (int i = 0; i < mats.Count && i < model.Materials.Count; i++)
            {
                var pmxMat = model.Materials[i];
                int d = mats[i].DiffuseTexture;
                if (d >= 0 && d < limit && pmxMat.TextureIndex >= 0 && pmxMat.TextureIndex < model.Textures.Count)
                    result.TryAdd(d, (NormalizeToken(model.Textures[pmxMat.TextureIndex]), pmxMat.TextureIndex));

                int s = bindings[i].SphereTexture;
                if (s >= 0 && s < limit && pmxMat.SphereTextureIndex >= 0 && pmxMat.SphereTextureIndex < model.Textures.Count)
                    result.TryAdd(s, (NormalizeToken(model.Textures[pmxMat.SphereTextureIndex]), pmxMat.SphereTextureIndex));

                int t = mats[i].ToonTexture;
                if (t >= 0 && t < limit && pmxMat.ToonMode == PmxToonMode.Separate
                    && pmxMat.ToonTextureIndex >= 0 && pmxMat.ToonTextureIndex < model.Textures.Count)
                    result.TryAdd(t, (NormalizeToken(model.Textures[pmxMat.ToonTextureIndex]), pmxMat.ToonTextureIndex));
            }
            return result;
        }

        var oldAuthored = CollectAuthoredTokens(oldModel, oldSource, oldSuffixStart);
        var newAuthored = CollectAuthoredTokens(newModel, newSource, newAuthoredCount);

        var newByToken = new Dictionary<string, List<(int Ordinal, int PmxIndex)>>(tokenComparer);
        foreach (var (newOrd, info) in newAuthored)
        {
            if (!newByToken.TryGetValue(info.Token, out var list))
            {
                list = [];
                newByToken[info.Token] = list;
            }
            list.Add((newOrd, info.PmxIndex));
        }

        var map = new Dictionary<int, int>();
        foreach (var (oldOrd, info) in oldAuthored)
        {
            if (!newByToken.TryGetValue(info.Token, out var candidates))
                continue;
            if (candidates.Count == 1)
            {
                map[oldOrd] = candidates[0].Ordinal;
            }
            else
            {
                var exactPmxMatches = candidates.Where(c => c.PmxIndex == info.PmxIndex).ToArray();
                if (exactPmxMatches.Length == 1)
                    map[oldOrd] = exactPmxMatches[0].Ordinal;
            }
        }

        for (int oldOrd = oldSuffixStart; oldOrd < oldTotalTextures; oldOrd++)
            map[oldOrd] = newAuthoredCount + (oldOrd - oldSuffixStart);

        return map;
    }

    internal static D3D12MaterialBindingProfile RefreshModernProfile(
        D3D12MaterialBindingProfile existingProfile,
        OriginalFrameScene reloadedSource,
        Guid objectId,
        string modelName,
        string styleStableId,
        IReadOnlyDictionary<int, int> textureOrdinalMap,
        D3D12ViewStyleCatalog styleCatalog)
    {
        var newLayout = D3D12MaterialBindingLayout.Capture(reloadedSource);
        var refreshedRows = new List<D3D12MaterialBindingProfileRow>(existingProfile.Materials.Count);
        foreach (var row in existingProfile.Materials)
        {
            List<StyleMaterialBindingData>? remappedBindings = null;
            if (row.PluginBindings.Count > 0)
            {
                remappedBindings = new List<StyleMaterialBindingData>(row.PluginBindings.Count);
                foreach (var binding in row.PluginBindings)
                {
                    if (binding.TextureSlots is { Count: > 0 } slots)
                    {
                        var nextSlots = new Dictionary<string, int>(slots.Count, StringComparer.Ordinal);
                        foreach (var (slotName, oldOrdinal) in slots)
                        {
                            if (oldOrdinal < 0)
                            {
                                nextSlots[slotName] = oldOrdinal;
                                continue;
                            }
                            if (!textureOrdinalMap.TryGetValue(oldOrdinal, out int mappedOrdinal)
                                || (uint)mappedOrdinal >= (uint)newLayout.TextureCount)
                            {
                                throw new InvalidOperationException(
                                    EditorLocalization.Format("Mda.Text.Materials.ReloadProfileTextureConflict", modelName));
                            }
                            nextSlots[slotName] = mappedOrdinal;
                        }
                        remappedBindings.Add(binding with { TextureSlots = nextSlots });
                    }
                    else
                    {
                        remappedBindings.Add(binding);
                    }
                }
            }

            D3D12MaterialBindingProfileTexture[]? refreshedGuards = null;
            if (row.TextureGuards.Count > 0)
            {
                refreshedGuards = new D3D12MaterialBindingProfileTexture[row.TextureGuards.Count];
                for (int i = 0; i < row.TextureGuards.Count; i++)
                {
                    int oldOrdinal = row.TextureGuards[i].SourceSceneTextureOrdinal;
                    if (!textureOrdinalMap.TryGetValue(oldOrdinal, out int mappedOrdinal)
                        || (uint)mappedOrdinal >= (uint)newLayout.TextureCount)
                    {
                        throw new InvalidOperationException(
                            EditorLocalization.Format("Mda.Text.Materials.ReloadProfileTextureConflict", modelName));
                    }
                    refreshedGuards[i] = newLayout.CaptureTexture(mappedOrdinal);
                }
            }

            refreshedRows.Add(row with
            {
                PluginBindings = remappedBindings ?? (IReadOnlyList<StyleMaterialBindingData>)[],
                TextureGuards = refreshedGuards ?? []
            });
        }

        var refreshedProfile = new D3D12MaterialBindingProfile(
            existingProfile.StableId,
            existingProfile.Name,
            newLayout.Fingerprint,
            refreshedRows,
            newLayout.Version,
            existingProfile.OutlineWidths,
            existingProfile.PipelineId,
            existingProfile.GuessMaterialRoles);

        var resolvedPreset = styleCatalog.FindPreset(styleStableId);
        string pipelineId = resolvedPreset.IsAvailable && resolvedPreset.Definition is not null
            ? resolvedPreset.Definition.PipelineId
            : ViewStyleConstants.DefaultStyleId;

        _ = D3D12MaterialBindingProfileResolver.Resolve(
            refreshedProfile,
            reloadedSource,
            objectId,
            pipelineId,
            styleCatalog);

        return refreshedProfile;
    }
}
