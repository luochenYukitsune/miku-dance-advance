using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.Formats;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput.D3D12;
using Mmd.Modern.ViewOutput.D3D9.Compatibility;

namespace Mmd.Modern.App;

public sealed record EditorMaterialReloadResult(int ReloadedModelCount, int ReloadedAccessoryCount, string? SingleModelName);

public sealed partial class EditorProjectWorkspace
{
    public Task<EditorMaterialReloadResult> ReloadModelMaterialsAsync(Guid objectId, CancellationToken token = default)
        => ReloadMaterialsCoreAsync(objectId, includeAccessories: false, token);

    public Task<EditorMaterialReloadResult> ReloadAllMaterialsAsync(CancellationToken token = default)
        => ReloadMaterialsCoreAsync(singleObjectId: null, includeAccessories: true, token);

    private sealed record PreparedModelMaterialReload(
        Guid ObjectId,
        OriginalFrameScene PreviousSource,
        OriginalFrameScene ReloadedSource,
        PmxModel OriginalModel,
        PmxModel EffectiveModel,
        D3D12MaterialBindingProfile? RefreshedProfile);

    private async Task<EditorMaterialReloadResult> ReloadMaterialsCoreAsync(
        Guid? singleObjectId,
        bool includeAccessories,
        CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        token.ThrowIfCancellationRequested();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));

        var beforeMetadata = ProjectMetadata;
        var beforeMappings = SnapshotMappings();
        var styleCatalog = StyleCatalog;
        var presetCatalog = PresetCatalog;
        var maxBytes = Preferences.PmxMaxBytes;
        var packageLimits = PackageLimits;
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

        var classicEngine = RenderEngine as EditorClassicRenderEngine;
        var classicState = beforeMetadata as EditorClassicDocumentState;
        var accessories = session.Accessories.ToArray();
        var targetStyleIds = targets.ToDictionary(
            t => t.Id,
            t => session.GetRenderingStyle(t.Id).StableId);

        var (preparedModels, reloadedAccessories, reloadedAccessoryAssets) = await Task.Run(() =>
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
                var diskModel = ReadModel(obj.SourcePath, maxBytes, token);
                ValidateModelTopologyCompatible(obj.Name, actorModel, diskModel);
                var effectiveModel = MergeReloadedMaterials(actorModel, diskModel);

                string fullPath = Path.GetFullPath(obj.SourcePath);
                string root = Path.GetDirectoryName(fullPath)!;
                EditorAssetPrefetch.PrefetchTextures(textureCache, effectiveModel, root, token);
                var adapted = PmxOriginalStyleAdapter.FromRestPose(
                    effectiveModel,
                    relative => EditorAssetPrefetch.LoadTexture(textureCache, root, relative, token),
                    profile: obj.Source.Surface.Profile);

                var before = obj.Source.Surface.Snapshot;
                var reloadedTextures = adapted.Scene.Snapshot.Textures.ToArray();
                if (classicEngine is null)
                {
                    int maxAuthoredOrdinal = MaxAuthoredTextureOrdinal(obj.Source);
                    int suffixStart = maxAuthoredOrdinal + 1;
                    if (suffixStart < before.Textures.Count && reloadedTextures.Length == suffixStart)
                        reloadedTextures = [.. reloadedTextures, .. before.Textures.Skip(suffixStart)];
                }

                var reloadedSnapshot = new Mmd.Modern.Core.SceneSnapshot(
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
                            asset = classicEngine.PrepareModelAsset(asset, fullPath, token);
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
                    if (beforeMappings.TryGetValue(obj.Id, out var existingProfile))
                    {
                        refreshedProfile = RefreshModernProfile(
                            existingProfile,
                            reloadedSource,
                            obj.Id,
                            targetStyleIds[obj.Id],
                            styleCatalog,
                            presetCatalog);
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
            D3D9ClassicAccessoryAssetsState? nextAccessoryAssets = null;
            if (includeAccessories
                && classicEngine is not null
                && classicState?.AccessoryAssets is not null
                && accessories.Length > 0
                && accessories.All(a => a.Asset.SourceSnapshot?.OriginalPath is { } p
                    && Path.IsPathFullyQualified(p)
                    && File.Exists(p)))
            {
                var readOptions = new XTextReadOptions();
                var rebuilt = new SceneProjectAccessory[accessories.Length];
                for (int i = 0; i < accessories.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var current = accessories[i];
                    string origPath = current.Asset.SourceSnapshot!.OriginalPath;
                    var bytes = EditorProjectInterchange.ReadPmmImportBytes(origPath, readOptions.MaxInputBytes, token);
                    var prepared = PreparedPmmAccessory.FromOriginalBytes(
                        current.Asset.Index,
                        origPath,
                        bytes,
                        readOptions: readOptions,
                        diagnostics: current.Asset.Diagnostics,
                        cancellationToken: token);
                    if (current.Asset.Document is { } prevDoc
                        && prepared.Document is { } nextDoc
                        && prevDoc.Materials.Count != nextDoc.Materials.Count)
                    {
                        throw new InvalidOperationException(
                            EditorLocalization.Format("Mda.Text.Materials.ReloadAccessoryTopologyChanged", Path.GetFileName(origPath)));
                    }
                    rebuilt[i] = new SceneProjectAccessory(current.ObjectId, prepared);
                }

                nextAccessoryAssets = D3D9ClassicAccessoryAssets.Capture(
                    rebuilt,
                    (bytes, authoredToken) => EditorTextureLoader.Decode(bytes, authoredToken, token),
                    packageLimits,
                    token);
                nextAccessories = nextAccessoryAssets.Accessories.ToArray();
            }

            return (modelResults, nextAccessories, nextAccessoryAssets);
        }, token);

        token.ThrowIfCancellationRequested();
        if (disposed
            || !ReferenceEquals(Session, session)
            || !ReferenceEquals(ProjectMetadata, beforeMetadata))
        {
            throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"));
        }

        foreach (var item in preparedModels)
        {
            var currentObj = session.Objects.SingleOrDefault(o => o.Id == item.ObjectId);
            if (currentObj is null
                || !ReferenceEquals(currentObj.Source, item.PreviousSource)
                || !Equals(MaterialBindings.GetValueOrDefault(item.ObjectId), beforeMappings.GetValueOrDefault(item.ObjectId)))
            {
                throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"));
            }
        }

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

        var candidateMetadata = beforeMetadata;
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

        foreach (var item in preparedModels)
        {
            if (item.RefreshedProfile is { } profile)
                MaterialBindings[item.ObjectId] = profile;
        }

        ProjectMetadata = candidateMetadata;
        RecordHistory(new(
            session,
            session,
            true,
            beforeMappings,
            SnapshotMappings(),
            beforeMetadata,
            candidateMetadata,
            PreservePoseDrafts: true,
            PreserveRenderBinding: false));
        MarkChanged(preservePoseDrafts: true, preserveRenderBinding: false);
        if (RenderEngine is EditorModernRenderEngine)
            StartShaderPrewarm();
        PluginService?.EventBus.Publish(new MaterialChangedEvent(
            DateTimeOffset.UtcNow,
            DocumentId,
            singleObjectId ?? Guid.Empty,
            null,
            null));

        int reloadedAccessoryCount = reloadedAccessories?.Length ?? 0;
        return new EditorMaterialReloadResult(
            preparedModels.Count,
            reloadedAccessoryCount,
            singleObjectId.HasValue ? targets[0].Name : null);
    }

    private static void ValidateModelTopologyCompatible(string modelName, PmxModel current, PmxModel disk)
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
    }

    private static PmxModel MergeReloadedMaterials(PmxModel current, PmxModel disk)
    {
        if (current.Textures.SequenceEqual(disk.Textures, StringComparer.Ordinal)
            && MaterialsEqual(current.Materials, disk.Materials))
        {
            return current;
        }

        return new PmxModel
        {
            Header = current.Header,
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

    private static bool MaterialsEqual(IReadOnlyList<PmxMaterial> first, IReadOnlyList<PmxMaterial> second)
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

    private static bool OutlinesEqual(OriginalOutlineData first, OriginalOutlineData second)
        => first.Materials.SequenceEqual(second.Materials) && first.Vertices.SequenceEqual(second.Vertices);

    private static int MaxAuthoredTextureOrdinal(OriginalFrameScene source)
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

    private static D3D12MaterialBindingProfile RefreshModernProfile(
        D3D12MaterialBindingProfile existingProfile,
        OriginalFrameScene reloadedSource,
        Guid objectId,
        string styleStableId,
        D3D12ViewStyleCatalog styleCatalog,
        D3D12StylePresetCatalog presetCatalog)
    {
        var newLayout = D3D12MaterialBindingLayout.Capture(reloadedSource);
        var refreshedRows = new List<D3D12MaterialBindingProfileRow>(existingProfile.Materials.Count);
        foreach (var row in existingProfile.Materials)
        {
            D3D12MaterialBindingProfileTexture[]? refreshedGuards = null;
            if (row.TextureGuards.Count > 0)
            {
                refreshedGuards = new D3D12MaterialBindingProfileTexture[row.TextureGuards.Count];
                for (int i = 0; i < row.TextureGuards.Count; i++)
                {
                    int ordinal = row.TextureGuards[i].SourceSceneTextureOrdinal;
                    if ((uint)ordinal >= (uint)newLayout.TextureCount)
                        throw new InvalidOperationException(
                            $"Reloaded material texture ordinal {ordinal} is out of range for the {newLayout.TextureCount}-texture source layout.");
                    refreshedGuards[i] = newLayout.CaptureTexture(ordinal);
                }
            }

            refreshedRows.Add(row with { TextureGuards = refreshedGuards ?? [] });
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

        var effectivePresets = D3D12ViewRenderingStyles.MergePresetCatalog(presetCatalog, styleCatalog);
        var resolvedPreset = effectivePresets.Find(styleStableId);
        string pipelineId = resolvedPreset.IsAvailable && resolvedPreset.Definition is not null
            ? resolvedPreset.Definition.PipelineId
            : D3D12SurfaceStyleMap.DefaultStyleId;

        _ = D3D12MaterialBindingProfileResolver.Resolve(
            refreshedProfile,
            reloadedSource,
            objectId,
            pipelineId,
            styleCatalog);

        return refreshedProfile;
    }
}
