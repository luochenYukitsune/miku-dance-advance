// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

internal interface IWorkspaceHostBridge
{
    double CurrentFrame { get; }
    bool IsPlaying { get; }
    SelectionSnapshot CaptureSelection();
    void ApplySelection(SelectionUpdate update, bool publishEvent = false);
    IReadOnlyList<PoseDraftSnapshot> CapturePoseDrafts(IReadOnlyList<SceneActorMotion> actors, int frame);
    Func<Action<bool>> PrepareBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation)
        => () => ApplyBonePoseDraft(objectId, boneIndex, translation, rotation);
    Func<Action<bool>> PrepareClearBonePoseDraft(Guid objectId, int boneIndex)
        => () => ClearBonePoseDraft(objectId, boneIndex);
    Func<Action<bool>> PrepareMorphPoseDraft(Guid objectId, int morphIndex, float weight)
        => () => ApplyMorphPoseDraft(objectId, morphIndex, weight);
    Func<Action<bool>> PrepareClearMorphPoseDraft(Guid objectId, int morphIndex)
        => () => ClearMorphPoseDraft(objectId, morphIndex);
    Action<bool> ApplyBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation);
    Action<bool> ClearBonePoseDraft(Guid objectId, int boneIndex);
    Action<bool> ApplyMorphPoseDraft(Guid objectId, int morphIndex, float weight);
    Action<bool> ClearMorphPoseDraft(Guid objectId, int morphIndex);
    CameraSnapshot? CaptureCameraDraft();
    LightSnapshot? CaptureMainLightDraft();
    SelfShadowSnapshot? CaptureSelfShadowDraft();
    Func<Action<bool>> PrepareCameraDraft(CameraSnapshot pose, bool clearDraft)
        => () => ApplyCameraDraft(pose, clearDraft);
    Func<Action<bool>> PrepareMainLightDraft(LightSnapshot pose, bool clearDraft)
        => () => ApplyMainLightDraft(pose, clearDraft);
    Func<Action<bool>> PrepareSelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft)
        => () => ApplySelfShadowDraft(pose, clearDraft);
    Func<Action<bool>>? PrepareClearSelfShadowDrafts()
        => CaptureSelfShadowDraft() is { } shadow ? PrepareSelfShadowDraft(shadow, clearDraft: true) : null;
    Func<Action<bool>> PrepareClearSceneDrafts(bool clearCamera, bool clearLight)
        => () => _ => { };
    Action<bool> ApplyCameraDraft(CameraSnapshot pose, bool clearDraft);
    Action<bool> ApplyMainLightDraft(LightSnapshot pose, bool clearDraft);
    Action<bool> ApplySelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft);
    Task SeekAsync(double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken);
}

public sealed partial class EditorProjectWorkspace
{
    private readonly List<PostProcessEntryConfig> postProcessStack = [];
    private SkyEnvironmentConfig skyEnvironment = new(Enabled: false);

    internal IReadOnlyList<PostProcessEntryConfig> PostProcessStack => Array.AsReadOnly(postProcessStack.ToArray());
    internal SkyEnvironmentConfig SkyEnvironment => skyEnvironment;
    private volatile WorkspacePluginStorageBackend pluginStorageBackend;
    internal WorkspacePluginStorageBackend PluginStorageBackend => pluginStorageBackend;

    private WorkspacePluginStorageBackend CreateStorage(PmaLoadedProject? package = null)
    {
        var owner = documentId;
        var store = new WorkspacePluginStorageBackend(package);
        store.OnMutated = () =>
        {
            lock (dirtySync)
            {
                // Notification runs outside the backend lock and may arrive after document replacement.
                if (documentId != owner) return;
                editVersion++;
                IsDirty = true;
            }
        };
        return store;
    }

    internal Func<Func<Task>, Task>? UiThreadMarshaler { get; set; }
    internal Commands.PluginPngHost? PluginPngHost { get; set; }
    internal IWorkspaceHostBridge? HostBridge { get; set; }

    internal void SetPluginRenderingState(
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobals,
        IReadOnlyList<PostProcessEntryConfig>? postProcess,
        SkyEnvironmentConfig? sky)
    {
        var detachedGlobals = styleGlobals is null
            ? null
            : styleGlobals.Select(static pair => new KeyValuePair<string, StyleMaterialBindingData>(
                pair.Key,
                D3D12ViewRendererHost.DetachBindingData(pair.Value))).ToList();
        var detachedPostProcess = postProcess is null
            ? null
            : postProcess.Select(WorkspaceSnapshotBuilder.DetachPostProcessEntry).ToList();
        var detachedSky = sky is null
            ? new SkyEnvironmentConfig(Enabled: false)
            : WorkspaceSnapshotBuilder.DetachSkyEnvironment(sky);

        StyleGlobalParameters.Clear();
        if (detachedGlobals is not null)
        {
            foreach (var pair in detachedGlobals)
                StyleGlobalParameters[pair.Key] = pair.Value;
        }

        postProcessStack.Clear();
        if (detachedPostProcess is not null)
            postProcessStack.AddRange(detachedPostProcess);

        skyEnvironment = detachedSky;

        pluginRenderRevision++;
        InvalidateWorkspaceSnapshot();
    }

    internal IWorkspaceService CreateScopedWorkspaceService(PluginServiceScope scope, Action? onSnapshot = null)
        => pluginCoordinator.CreateScopedWorkspaceService(scope, onSnapshot);

    internal WorkspaceSelectionSummary CaptureSelectionSummary()
        => pluginCoordinator.CaptureSelectionSummary();

    internal void InvalidateWorkspaceSnapshot()
        => pluginCoordinator.InvalidateWorkspaceSnapshot();

    internal WorkspaceSnapshot GetOrBuildWorkspaceSnapshot()
        => pluginCoordinator.GetOrBuildWorkspaceSnapshot();

    internal Task<T> CaptureReadOnlyOnUiOwnerAsync<T>(Func<T> capture, CancellationToken cancellationToken = default)
        => pluginCoordinator.CaptureReadOnlyOnUiOwnerAsync(capture, cancellationToken);

    internal Task<WorkspaceSnapshot> CaptureWorkspaceSnapshotAsync(CancellationToken cancellationToken = default)
        => pluginCoordinator.CaptureWorkspaceSnapshotAsync(cancellationToken);

    internal Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default)
        => pluginCoordinator.CaptureActorMotionAsync(objectId, cancellationToken);

    internal Task<SceneTracksSnapshot> CaptureSceneTracksAsync(CancellationToken cancellationToken = default)
        => pluginCoordinator.CaptureSceneTracksAsync(cancellationToken);

    internal Task<WorkspaceSeekResult> SeekPlaybackAsync(
        double frame,
        bool runPhysicsPreRoll = true,
        Action<Guid>? validateDocumentId = null,
        CancellationToken cancellationToken = default)
        => pluginCoordinator.SeekPlaybackAsync(frame, runPhysicsPreRoll, validateDocumentId, cancellationToken);

    internal Task<T> CaptureExportInputsAsync<T>(Func<T> capture, CancellationToken cancellationToken)
        => pluginCoordinator.CaptureExportInputsAsync(capture, cancellationToken);

    internal Task<T> ExecuteOnUiOwnerAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
        => pluginCoordinator.ExecuteOnUiOwnerAsync(work, cancellationToken);

    internal int PluginEditRevision => pluginCoordinator.PluginEditRevision;
    internal long HistoryVersion => history.Version;
    internal WorkspaceHistoryEntry? PeekHistory(bool undoing) => history.Peek(undoing);
    internal long TopUndoEntryId => history.TopUndoEntryId;
    internal long TopRedoEntryId => history.TopRedoEntryId;
    internal void AttachActivePluginEditCommitObserver(object origin, Action<PluginEditCommitSnapshot> observer)
        => pluginCoordinator.AttachActiveEditCommitObserver(origin, observer);

    internal Task<PluginEditRollbackStatus> TryRollbackCommittedPluginEditAsync(
        PluginEditRollbackCheckpoint checkpoint,
        object origin,
        Guid expectedDocumentId,
        long expectedHistoryVersion,
        long expectedTopUndoEntryId,
        long expectedTopRedoEntryId,
        CancellationToken cancellationToken = default)
        => pluginCoordinator.TryRollbackCommittedEditAsync(
            checkpoint,
            origin,
            expectedDocumentId,
            expectedHistoryVersion,
            expectedTopUndoEntryId,
            expectedTopRedoEntryId,
            cancellationToken);

    internal static SelectionSnapshot ApplySelectionUpdate(SelectionSnapshot current, SelectionUpdate update)
        => WorkspacePluginTransactionCoordinator.ApplySelectionUpdate(current, update);

    private Dictionary<string, StyleMaterialBindingData> SnapshotStyleGlobals()
        => StyleGlobalParameters.ToDictionary(
            static p => p.Key,
            static p => D3D12ViewRendererHost.DetachBindingData(p.Value),
            StringComparer.Ordinal);

    private void RestoreStyleGlobals(IReadOnlyDictionary<string, StyleMaterialBindingData>? values)
    {
        var detached = values is null
            ? null
            : values.Select(static pair => new KeyValuePair<string, StyleMaterialBindingData>(
                pair.Key,
                D3D12ViewRendererHost.DetachBindingData(pair.Value))).ToList();

        StyleGlobalParameters.Clear();
        if (detached is null)
            return;
        foreach (var pair in detached)
            StyleGlobalParameters[pair.Key] = pair.Value;
    }

    private void RestorePostProcessStack(IReadOnlyList<PostProcessEntryConfig>? entries)
    {
        var detached = entries is null
            ? null
            : entries.Select(WorkspaceSnapshotBuilder.DetachPostProcessEntry).ToList();

        postProcessStack.Clear();
        if (detached is not null)
            postProcessStack.AddRange(detached);
    }

    private sealed class PluginHostAdapter(EditorProjectWorkspace workspace) : IEditorWorkspacePluginHost
    {
        public void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
        public Func<Func<Task>, Task>? UiThreadMarshaler => workspace.UiThreadMarshaler;
        public IWorkspaceHostBridge? HostBridge => workspace.HostBridge;
        public EditorPluginService? PluginService => workspace.PluginService;
        public EditorProjectFormat ProjectFormat => workspace.ProjectFormat;
        public IEditorRenderEngine RenderEngine => workspace.RenderEngine;
        public EditorPreferences Preferences => workspace.Preferences;
        public D3D12ViewStyleCatalog StyleCatalog => workspace.StyleCatalog;
        public Func<IProjectPhysicsBackendProvider> PhysicsProviderFactory => workspace.PhysicsProviderFactory;
        public string? ProjectPath => workspace.ProjectPath;
        public Guid DocumentId => workspace.DocumentId;
        public bool IsDirty => workspace.IsDirty;

        public SceneProjectSession? Session
        {
            get => workspace.Session;
            set => workspace.Session = value;
        }

        public IEditorProjectMetadata? ProjectMetadata
        {
            get => workspace.ProjectMetadata;
            set => workspace.ProjectMetadata = value;
        }

        public bool GuessMaterialRoles
        {
            get => workspace.GuessMaterialRoles;
            set => workspace.GuessMaterialRoles = value;
        }

        public EditorPoseDraftPackage OpenedPoseDrafts
        {
            get => workspace.OpenedPoseDrafts;
            set => workspace.OpenedPoseDrafts = value;
        }

        public IReadOnlyDictionary<Guid, D3D12MaterialBindingProfile> MaterialBindings => workspace.MaterialBindings;
        public IReadOnlyDictionary<string, StyleMaterialBindingData> StyleGlobalParameters => workspace.StyleGlobalParameters;
        public IReadOnlyList<PostProcessEntryConfig> PostProcessStack => workspace.postProcessStack;
        public SkyEnvironmentConfig SkyEnvironment => workspace.skyEnvironment;

        public (Guid DocumentId, bool IsDirty) CaptureDocumentState()
        {
            lock (workspace.dirtySync)
                return (workspace.documentId, workspace.IsDirty);
        }

        public (bool IsDirty, long EditVersion) CaptureDirtyVersion()
        {
            lock (workspace.dirtySync)
                return (workspace.IsDirty, workspace.editVersion);
        }

        public void RestoreDirtyVersion(bool isDirty, long editVersion)
        {
            lock (workspace.dirtySync)
            {
                workspace.IsDirty = isDirty;
                workspace.editVersion = editVersion;
            }
        }

        public void MarkDirtyAfterFailedRollback()
        {
            lock (workspace.dirtySync)
            {
                workspace.IsDirty = true;
                workspace.editVersion++;
            }
        }

        public Dictionary<Guid, D3D12MaterialBindingProfile> SnapshotMappings()
            => workspace.SnapshotMappings();

        public void RestoreMappings(Dictionary<Guid, D3D12MaterialBindingProfile> values)
            => workspace.RestoreMappings(values);

        public Dictionary<string, StyleMaterialBindingData> SnapshotStyleGlobals()
            => workspace.SnapshotStyleGlobals();

        public PostProcessEntryConfig[] SnapshotPostProcessStack()
            => workspace.postProcessStack.ToArray();

        public void SetPluginRenderingState(
            IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobals,
            IReadOnlyList<PostProcessEntryConfig>? postProcess,
            SkyEnvironmentConfig? sky)
            => workspace.SetPluginRenderingState(styleGlobals, postProcess, sky);

        public IEditorProjectMetadata? PrepareInitialModelMetadata(SceneProjectSession candidate)
            => workspace.PrepareInitialModelMetadata(candidate);

        public IEditorProjectMetadata? PrepareObjectEditMetadata(SceneProjectEdit liveEdit)
            => workspace.PrepareObjectEditMetadata(liveEdit);

        public SceneActorMotion CaptureActorMotion(SceneActorMotion actor, VmdMotion motion)
            => workspace.CaptureActorMotion(actor, motion);

        public void AddStandaloneSession(SceneProjectSession session)
            => workspace.standaloneSessions.Add(session);

        public void RemoveStandaloneSession(SceneProjectSession session)
            => workspace.standaloneSessions.Remove(session);

        public void StartShaderPrewarm()
            => workspace.StartShaderPrewarm();

        public WorkspaceHistoryCheckpoint CaptureHistoryCheckpoint()
            => workspace.history.CaptureCheckpoint();

        public long HistoryVersion => workspace.history.Version;
        public long TopUndoEntryId => workspace.history.TopUndoEntryId;
        public long TopRedoEntryId => workspace.history.TopRedoEntryId;

        public void RecordPluginHistory(PluginTransactionStep step)
            => workspace.history.Record(step);

        public void RollbackRecordedPluginHistory(WorkspaceHistoryCheckpoint checkpoint)
            => workspace.history.Rollback(checkpoint);

        public void MarkChanged(bool preservePoseDrafts, bool preserveRenderBinding, bool suppressSelectionEvent)
            => workspace.MarkChanged(preservePoseDrafts, preserveRenderBinding, suppressSelectionEvent);
    }
}
