// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

public sealed record EditorMaterialReloadResult(int ReloadedModelCount, int ReloadedAccessoryCount, string? SingleModelName);

public sealed partial class EditorProjectWorkspace
{
    internal Func<Task>? BeforeMaterialReloadCommitHook { get; set; }

    public Task<EditorMaterialReloadResult> ReloadModelMaterialsAsync(Guid objectId, CancellationToken token = default)
        => materialReloader.ReloadModelMaterialsAsync(objectId, token);

    public Task<EditorMaterialReloadResult> ReloadAllMaterialsAsync(CancellationToken token = default)
        => materialReloader.ReloadAllMaterialsAsync(token);

    private sealed class MaterialReloadHostAdapter(EditorProjectWorkspace workspace) : IWorkspaceMaterialReloadHost
    {
        public bool IsDisposed => workspace.disposed;
        public SceneProjectSession? Session => workspace.Session;
        public IEditorRenderEngine RenderEngine => workspace.RenderEngine;
        public IEditorProjectMetadata? ProjectMetadata => workspace.ProjectMetadata;
        public IReadOnlyDictionary<Guid, D3D12MaterialBindingProfile> MaterialBindings => workspace.MaterialBindings;
        public D3D12ViewStyleCatalog StyleCatalog => workspace.StyleCatalog;
        public long PmxMaxBytes => workspace.Preferences.PmxMaxBytes;
        public PmaLoadOptions PackageLimits => workspace.PackageLimits;
        public Func<Task>? BeforeMaterialReloadCommitHook => workspace.BeforeMaterialReloadCommitHook;

        public void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(workspace.disposed, workspace);

        public HashSet<Guid> SnapshotPortableUnbackedAccessories() => workspace.portableUnbackedAccessories.ToHashSet();

        public Task WaitEditGateAsync(CancellationToken token) => workspace.pluginCoordinator.WaitEditGateAsync(token);

        public void ReleaseEditGate() => workspace.pluginCoordinator.ReleaseEditGate();

        public Dictionary<Guid, D3D12MaterialBindingProfile> SnapshotMappings() => workspace.SnapshotMappings();

        public PmxModel ReadModel(string path, long maxBytes, CancellationToken token)
            => EditorProjectWorkspace.ReadModel(path, maxBytes, token);

        public void CompleteReloadCommit(
            SceneProjectSession session,
            IReadOnlyList<PreparedModelMaterialReload> preparedModels,
            HashSet<Guid>? reloadedAccessoryIds,
            Dictionary<Guid, D3D12MaterialBindingProfile> commitBeforeMappings,
            IEditorProjectMetadata? beforeMetadata,
            IEditorProjectMetadata? candidateMetadata,
            Guid? singleObjectId)
        {
            foreach (var item in preparedModels)
            {
                if (item.RefreshedProfile is { } profile)
                    workspace.MaterialBindings[item.ObjectId] = profile;
            }

            if (reloadedAccessoryIds is not null)
                workspace.portableUnbackedAccessories.ExceptWith(reloadedAccessoryIds);

            void Rebind(bool undoing)
            {
                foreach (var item in preparedModels)
                    workspace.RebindDrafts(item.ObjectId, item.OriginalModel, item.EffectiveModel, undoing);
            }
            Rebind(undoing: false);
            workspace.ProjectMetadata = candidateMetadata;
            workspace.history.Record(new SessionStep(
                session,
                commitBeforeMappings,
                workspace.SnapshotMappings(),
                beforeMetadata,
                candidateMetadata,
                preservePoseDrafts: true,
                preserveRenderBinding: false,
                beforeMarkChanged: Rebind));
            workspace.MarkChanged(preservePoseDrafts: true, preserveRenderBinding: false);
            if (workspace.RenderEngine is EditorModernRenderEngine)
                workspace.StartShaderPrewarm();
            workspace.PluginService?.EventBus.Publish(new MaterialChangedEvent(
                DateTimeOffset.UtcNow,
                workspace.DocumentId,
                singleObjectId ?? Guid.Empty,
                null,
                null));
        }
    }
}
