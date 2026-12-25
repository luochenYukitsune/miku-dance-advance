// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.Json;
using Yukiori.Application;
using Yukiori.Application.Rights;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

internal sealed class EditorModernProjectMetadata(
    IReadOnlyDictionary<string, StyleMaterialBindingData> styleGlobalParameters,
    IReadOnlyList<PostProcessEntryConfig> postProcessStack,
    SkyEnvironmentConfig skyEnvironment) : IEditorPreparedProjectMetadata
{
    public EditorProjectFormat Format => EditorProjectFormat.Modern;
    public IReadOnlyDictionary<string, StyleMaterialBindingData> StyleGlobalParameters { get; } = styleGlobalParameters;
    public IReadOnlyList<PostProcessEntryConfig> PostProcessStack { get; } = postProcessStack;
    public SkyEnvironmentConfig SkyEnvironment { get; } = skyEnvironment;

    public void ValidateSession(SceneProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
    }
}

internal sealed class EditorModernProjectPersistence(IEditorRenderEngine engine) : IEditorProjectPersistence
{
    public IEditorRenderEngine Engine => engine;
    public EditorProjectFormat Format => EditorProjectFormat.Modern;

    private PmaSaveOptions Prepare(EditorProjectWorkspace workspace, PmaSaveOptions options, CancellationToken token)
    {
        var session = EditorProjectPersistence.RequireSession(this, workspace);
        var prepared = workspace.MaterialBindings.Count == 0
            ? options
            : D3D12MaterialBindingPma.CreateSaveOptions(
                session,
                workspace.MaterialBindings.Select(pair => new D3D12MaterialBindingPmaEntry(
                    pair.Key,
                    pair.Value,
                    session.Objects.Single(item => item.Id == pair.Key).Source)),
                options);

        var extensions = prepared.OptionalExtensions.ToDictionary(
            static p => p.Key,
            static p => p.Value.Clone(),
            StringComparer.Ordinal);
        var removed = prepared.RemovedOptionalExtensions is not null
            ? new HashSet<string>(prepared.RemovedOptionalExtensions, StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var removedResources = prepared.RemovedAdditionalResources is not null
            ? new HashSet<string>(prepared.RemovedAdditionalResources, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // When all material mappings are cleared (or the mapped model was deleted), explicitly omit any
        // retained mapping index from the opened package so stale mappings cannot reappear or break reopen.
        // Also omit any retained material-binding payloads not re-supplied by the active mappings so
        // orphaned RGBA8 textures / seeds / metadata do not bloat the saved package or budget.
        if (workspace.MaterialBindings.Count > 0)
        {
            removed.Remove(D3D12MaterialBindingPma.ExtensionName);
        }
        else
        {
            extensions.Remove(D3D12MaterialBindingPma.ExtensionName);
            removed.Add(D3D12MaterialBindingPma.ExtensionName);
        }
        var activeResources = new HashSet<string>(prepared.AdditionalResources.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (string retainedPath in workspace.RetainedResourcePaths)
        {
            if (retainedPath.StartsWith(D3D12MaterialBindingPma.ResourcePrefix, StringComparison.OrdinalIgnoreCase)
                && !activeResources.Contains(retainedPath))
            {
                removedResources.Add(retainedPath);
            }
        }

        const string autoAa = PmaProjectStore.AutomaticExportAaExtensionName;
        if (workspace.UsesAutomaticExportAaDefaults && !removed.Contains(autoAa)
            && prepared.ContentSelection?.ExcludesExtension(autoAa) != true)
            extensions.TryAdd(autoAa, JsonSerializer.SerializeToElement(true));

        const string guessRoles = PmaProjectStore.GuessMaterialRolesExtensionName;
        if (!workspace.GuessMaterialRoles && !removed.Contains(guessRoles)
            && prepared.ContentSelection?.ExcludesExtension(guessRoles) != true)
        {
            extensions[guessRoles] = JsonSerializer.SerializeToElement(false);
        }
        else if (workspace.GuessMaterialRoles)
        {
            extensions.Remove(guessRoles);
            removed.Add(guessRoles);
        }

        if (workspace.StyleGlobalParameters.Count > 0)
        {
            var doc = new PmaStyleGlobalParametersDocument(
                workspace.StyleGlobalParameters.ToDictionary(
                    static p => p.Key,
                    static p => ToBag(p.Value),
                    StringComparer.Ordinal));
            if (PmaPluginExtensionCodecs.EncodeStyleGlobalParameters(doc) is { } json)
            {
                extensions[PmaProjectStore.StyleGlobalParametersExtensionName] = json;
                removed.Remove(PmaProjectStore.StyleGlobalParametersExtensionName);
            }
        }
        else
        {
            extensions.Remove(PmaProjectStore.StyleGlobalParametersExtensionName);
            removed.Add(PmaProjectStore.StyleGlobalParametersExtensionName);
        }

        if (workspace.PostProcessStack.Count > 0)
        {
            var doc = new PmaPostProcessStackDocument(
                workspace.PostProcessStack.Select(static e => new PmaPostProcessStackEntry(
                    e.EffectId,
                    e.Enabled,
                    e.Parameters is null ? null : ToBag(e.Parameters))).ToArray());
            if (PmaPluginExtensionCodecs.EncodePostProcessStack(doc) is { } json)
            {
                extensions[PmaProjectStore.PostProcessStackExtensionName] = json;
                removed.Remove(PmaProjectStore.PostProcessStackExtensionName);
            }
        }
        else
        {
            extensions.Remove(PmaProjectStore.PostProcessStackExtensionName);
            removed.Add(PmaProjectStore.PostProcessStackExtensionName);
        }

        var sky = workspace.SkyEnvironment;
        if (sky.Enabled || !string.IsNullOrWhiteSpace(sky.EnvironmentId) || sky.Parameters is not null)
        {
            var doc = new PmaSkyEnvironmentDocument(
                sky.Enabled,
                sky.EnvironmentId,
                sky.Parameters is null ? null : ToBag(sky.Parameters));
            if (PmaPluginExtensionCodecs.EncodeSkyEnvironment(doc) is { } json)
            {
                extensions[PmaProjectStore.SkyEnvironmentExtensionName] = json;
                removed.Remove(PmaProjectStore.SkyEnvironmentExtensionName);
            }
        }
        else
        {
            extensions.Remove(PmaProjectStore.SkyEnvironmentExtensionName);
            removed.Add(PmaProjectStore.SkyEnvironmentExtensionName);
        }

        if (!removed.Contains(PmaAssetRightsExtension.ExtensionName))
            workspace.IncludeAppliedRights(extensions, token);

        return prepared with
        {
            OptionalExtensions = new ReadOnlyDictionary<string, JsonElement>(extensions),
            RemovedOptionalExtensions = removed.Count == 0 ? null : removed,
            RemovedAdditionalResources = removedResources.Count == 0 ? null : removedResources
        };
    }

    public void Save(string path, EditorProjectWorkspace workspace, PmaSaveOptions options, CancellationToken token)
        => PmaProjectStore.Save(Format.RequirePath(path), EditorProjectPersistence.RequireSession(this, workspace),
            Prepare(workspace, options, token), token);

    public PmaSaveSnapshot CaptureSnapshot(EditorProjectWorkspace workspace, PmaSaveOptions options, CancellationToken token)
        => PmaProjectStore.CaptureSnapshot(EditorProjectPersistence.RequireSession(this, workspace), Prepare(workspace, options, token), token);

    public EditorProjectLoadedCandidate Load(string path, string cacheDirectory,
        Func<string, CancellationToken, SceneAnimationModelAsset> loadModel, IProjectPhysicsBackendProvider physics,
        PmaLoadOptions options, CancellationToken token)
    {
        var package = D3D12MaterialBindingPma.Load(Format.RequirePath(path), cacheDirectory, loadModel, physics,
            out var profiles, options, token);
        try
        {
            token.ThrowIfCancellationRequested();

            var styleGlobals = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal);
            if (package.OptionalExtensions.TryGetValue(PmaProjectStore.StyleGlobalParametersExtensionName, out var styleGlobalsJson))
            {
                var decoded = PmaPluginExtensionCodecs.DecodeStyleGlobalParameters(styleGlobalsJson);
                foreach (var (styleId, bag) in decoded.Styles)
                    styleGlobals[styleId] = FromBag(bag);
            }

            var postProcess = new List<PostProcessEntryConfig>();
            if (package.OptionalExtensions.TryGetValue(PmaProjectStore.PostProcessStackExtensionName, out var postJson))
            {
                var decoded = PmaPluginExtensionCodecs.DecodePostProcessStack(postJson);
                foreach (var entry in decoded.Entries)
                {
                    postProcess.Add(new PostProcessEntryConfig(
                        entry.EffectId,
                        entry.Enabled,
                        entry.Parameters is null ? null : FromBag(entry.Parameters)));
                }
            }

            var sky = new SkyEnvironmentConfig(Enabled: false);
            if (package.OptionalExtensions.TryGetValue(PmaProjectStore.SkyEnvironmentExtensionName, out var skyJson))
            {
                var decoded = PmaPluginExtensionCodecs.DecodeSkyEnvironment(skyJson);
                sky = new SkyEnvironmentConfig(
                    decoded.Enabled,
                    decoded.EnvironmentId,
                    decoded.Parameters is null ? null : FromBag(decoded.Parameters));
            }

            var metadata = new EditorModernProjectMetadata(
                new ReadOnlyDictionary<string, StyleMaterialBindingData>(styleGlobals),
                Array.AsReadOnly(postProcess.ToArray()),
                sky);

            return new(package, profiles, metadata);
        }
        catch (Exception error)
        {
            EditorProjectPersistence.DisposeFailedCandidate(package, error);
            throw;
        }
    }

    public EditorRecoverySessionState ProjectRecoveryState(EditorRecoverySessionState state) => state;
    public void ValidateRenderContent(EditorProjectWorkspace workspace) { }

    private static PmaPluginParameterBag ToBag(StyleMaterialBindingData data)
    {
        PmaPluginBoneBinding? bb = null;
        if (data.BoneBinding is { } b)
        {
            bb = new PmaPluginBoneBinding(
                (int)b.Mode,
                b.BoneName,
                b.LocalForward is { } lf ? [lf.X, lf.Y, lf.Z] : null,
                b.LocalUp is { } lu ? [lu.X, lu.Y, lu.Z] : null,
                b.FixedWorldForward is { } wf ? [wf.X, wf.Y, wf.Z] : null,
                b.FixedWorldRight is { } wr ? [wr.X, wr.Y, wr.Z] : null);
        }

        return new PmaPluginParameterBag(
            data.StyleId,
            data.ModeId,
            data.TextureSlots,
            data.NumberValues,
            data.BoolValues,
            data.VectorValues,
            data.StringValues,
            bb);
    }

    private static StyleMaterialBindingData FromBag(PmaPluginParameterBag bag)
    {
        StyleBoneAxisBinding? bb = null;
        if (bag.BoneBinding is { } b)
        {
            bb = new StyleBoneAxisBinding(
                (StyleBoneTrackingMode)b.Mode,
                b.BoneName,
                b.LocalForward is { Length: 3 } lf ? new Vector3(lf[0], lf[1], lf[2]) : null,
                b.LocalUp is { Length: 3 } lu ? new Vector3(lu[0], lu[1], lu[2]) : null,
                b.FixedWorldForward is { Length: 3 } wf ? new Vector3(wf[0], wf[1], wf[2]) : null,
                b.FixedWorldRight is { Length: 3 } wr ? new Vector3(wr[0], wr[1], wr[2]) : null);
        }

        return D3D12StylePluginAdapter.DetachBindingData(new StyleMaterialBindingData(
            bag.StyleId,
            bag.ModeId,
            bag.TextureSlots,
            bag.NumberValues,
            bag.BoolValues,
            bag.VectorValues,
            bag.StringValues,
            bb));
    }
}
