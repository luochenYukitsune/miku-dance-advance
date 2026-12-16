// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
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
    Func<Action<bool>> PrepareClearSceneDrafts(bool clearCamera, bool clearLight)
        => () => _ => { };
    Action<bool> ApplyCameraDraft(CameraSnapshot pose, bool clearDraft);
    Action<bool> ApplyMainLightDraft(LightSnapshot pose, bool clearDraft);
    Action<bool> ApplySelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft);
    Task SeekAsync(double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken);
}

public sealed partial class EditorProjectWorkspace
{
    private static readonly IReadOnlyDictionary<int, float> EmptyPluginMorphWeights = new Dictionary<int, float>();
    private static readonly IReadOnlyDictionary<int, bool> EmptyPluginIkOverrides = new Dictionary<int, bool>();
    private readonly SemaphoreSlim editGate = new(1, 1);
    private readonly AsyncLocal<bool> inPluginTransaction = new();
    private readonly List<PostProcessEntryConfig> postProcessStack = [];
    private SkyEnvironmentConfig skyEnvironment = new(Enabled: false);
    private SelectionSnapshot headlessSelection = new(
        null,
        Array.Empty<int>(),
        null,
        null,
        Array.Empty<Guid>(),
        Array.Empty<Guid>(),
        "Style");
    private double headlessCurrentFrame;
    private bool headlessIsPlaying;
    private CameraSnapshot? headlessCameraDraft;
    private LightSnapshot? headlessMainLightDraft;
    private SelfShadowSnapshot? headlessSelfShadowDraft;
    private readonly object snapshotSync = new();
    private WorkspaceSnapshot? cachedWorkspaceSnapshot;
    private long snapshotGeneration;
    private int pluginEditRevision;

    private void ClearHeadlessSceneDrafts()
    {
        headlessCameraDraft = null;
        headlessMainLightDraft = null;
        headlessSelfShadowDraft = null;
    }

    internal IReadOnlyList<PostProcessEntryConfig> PostProcessStack => Array.AsReadOnly(postProcessStack.ToArray());
    internal SkyEnvironmentConfig SkyEnvironment => skyEnvironment;
    internal WorkspacePluginStorageBackend PluginStorageBackend { get; } = new();
    internal Func<Func<Task>, Task>? UiThreadMarshaler { get; set; }
    internal IWorkspaceHostBridge? HostBridge { get; set; }

    internal void SetPluginRenderingState(
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobals,
        IReadOnlyList<PostProcessEntryConfig>? postProcess,
        SkyEnvironmentConfig? sky)
    {
        StyleGlobalParameters.Clear();
        if (styleGlobals is not null)
        {
            foreach (var pair in styleGlobals)
                StyleGlobalParameters[pair.Key] = D3D12ViewRendererHost.DetachBindingData(pair.Value);
        }

        postProcessStack.Clear();
        if (postProcess is not null)
        {
            foreach (var entry in postProcess)
                postProcessStack.Add(DetachPostProcessEntry(entry));
        }

        skyEnvironment = sky is null
            ? new SkyEnvironmentConfig(Enabled: false)
            : DetachSkyEnvironment(sky);

        pluginRenderRevision++;
        InvalidateWorkspaceSnapshot();
    }

    internal IWorkspaceService CreateScopedWorkspaceService(PluginServiceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new ScopedWorkspaceService(this, scope);
    }

    internal WorkspaceSelectionSummary CaptureSelectionSummary()
    {
        var snap = GetOrBuildWorkspaceSnapshot();
        var selectedName = snap.Selection.SelectedObjectId is { } id
            ? snap.Scene.Models.FirstOrDefault(m => m.ObjectId == id)?.Name
            : null;
        return new WorkspaceSelectionSummary(
            snap.Selection.SelectedObjectId,
            selectedName,
            snap.Selection.SelectedBoneIndices,
            snap.Selection.SelectedMorphIndex,
            snap.Selection.SelectedMaterialIndex,
            snap.Selection.SelectedLightIds,
            (uint)Math.Max(0, (long)Math.Floor(snap.Playback.CurrentFrame)));
    }

    internal void InvalidateWorkspaceSnapshot()
    {
        lock (snapshotSync)
        {
            snapshotGeneration++;
            cachedWorkspaceSnapshot = null;
        }
    }

    internal WorkspaceSnapshot GetOrBuildWorkspaceSnapshot()
    {
        long observedGeneration;
        lock (snapshotSync)
        {
            if (cachedWorkspaceSnapshot is not null && HostBridge is null)
                return cachedWorkspaceSnapshot;
            observedGeneration = snapshotGeneration;
        }

        var built = BuildWorkspaceSnapshotFromLive();

        lock (snapshotSync)
        {
            if (snapshotGeneration == observedGeneration && HostBridge is null)
                cachedWorkspaceSnapshot = built;
        }

        return built;
    }

    internal Task<WorkspaceSnapshot> CaptureWorkspaceSnapshotAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (inPluginTransaction.Value)
            throw new InvalidOperationException("Cannot call GetSnapshotAsync inside an active EditAsync transaction; read tx.Snapshot instead.");
        return ExecuteOnUiOwnerAsync(async () =>
        {
            await editGate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return GetOrBuildWorkspaceSnapshot();
            }
            finally
            {
                editGate.Release();
            }
        }, cancellationToken);
    }

    internal Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (inPluginTransaction.Value)
            throw new InvalidOperationException("Cannot call GetActorMotionAsync inside an active EditAsync transaction.");
        return ExecuteOnUiOwnerAsync(async () =>
        {
            await editGate.WaitAsync(cancellationToken);
            try
            {
                var session = Session ?? throw new InvalidOperationException("No project is currently open.");
                var authored = session.CaptureAuthoredContent();
                var actor = authored.Motions.FirstOrDefault(m => m.ObjectId == objectId)
                    ?? throw new KeyNotFoundException($"Model '{objectId:D}' was not found in the active project.");
                return BuildActorMotionSnapshot(actor);
            }
            finally
            {
                editGate.Release();
            }
        }, cancellationToken);
    }

    internal Task<SceneTracksSnapshot> CaptureSceneTracksAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (inPluginTransaction.Value)
            throw new InvalidOperationException("Cannot call GetSceneTracksAsync inside an active EditAsync transaction.");
        return ExecuteOnUiOwnerAsync(async () =>
        {
            await editGate.WaitAsync(cancellationToken);
            try
            {
                var session = Session ?? throw new InvalidOperationException("No project is currently open.");
                var authored = session.CaptureAuthoredContent();
                return BuildSceneTracksSnapshot(authored.SceneMotion?.Motion, session.PmmControls);
            }
            finally
            {
                editGate.Release();
            }
        }, cancellationToken);
    }

    internal async Task<T> CaptureExportInputsAsync<T>(Func<T> capture, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(capture);
        await editGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return capture();
        }
        finally
        {
            editGate.Release();
        }
    }

    internal Task<T> ExecuteOnUiOwnerAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        cancellationToken.ThrowIfCancellationRequested();

        if (UiThreadMarshaler is { } marshaler)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task marshalerTask;
            try
            {
                marshalerTask = marshaler(async () =>
                {
                    try
                    {
                        var value = await work();
                        tcs.TrySetResult(value);
                    }
                    catch (OperationCanceledException oce)
                    {
                        tcs.TrySetCanceled(oce.CancellationToken);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                });
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
                return tcs.Task;
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
                return tcs.Task;
            }

            _ = marshalerTask.ContinueWith(
                t =>
                {
                    if (t.IsCanceled)
                        tcs.TrySetCanceled();
                    else if (t.IsFaulted)
                        tcs.TrySetException(t.Exception!.InnerExceptions.Count == 1 ? t.Exception.InnerExceptions[0] : t.Exception);
                },
                CancellationToken.None,
                TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return tcs.Task;
        }

        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(work);
        }

        return work();
    }

    private Task EnsureOnUiOwnerThreadAsync()
    {
        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => Task.CompletedTask);
        if (SynchronizationContext.Current is null && UiThreadMarshaler is { } marshaler)
            return marshaler(() => Task.CompletedTask);
        return Task.CompletedTask;
    }

    private WorkspaceSnapshot BuildWorkspaceSnapshotFromLive()
    {
        Guid docId;
        bool dirty;
        lock (dirtySync)
        {
            docId = documentId;
            dirty = IsDirty;
        }

        string engineMode = ProjectFormat == EditorProjectFormat.Modern ? "Modern" : "Classic";
        var selection = HostBridge?.CaptureSelection() ?? headlessSelection;
        double currentFrame = HostBridge?.CurrentFrame ?? (Session?.CurrentFrame ?? headlessCurrentFrame);
        bool isPlaying = HostBridge?.IsPlaying ?? headlessIsPlaying;

        return BuildWorkspaceSnapshotCore(
            docId,
            ProjectPath,
            dirty,
            Session,
            engineMode,
            MaterialBindings,
            GuessMaterialRoles,
            StyleGlobalParameters,
            postProcessStack,
            skyEnvironment,
            selection,
            currentFrame,
            isPlaying,
            OpenedPoseDrafts,
            HostBridge,
            PluginService,
            cameraDraftOverride: HostBridge is not null ? HostBridge.CaptureCameraDraft() : headlessCameraDraft,
            hasCameraDraftOverride: true,
            lightDraftOverride: HostBridge is not null ? HostBridge.CaptureMainLightDraft() : headlessMainLightDraft,
            hasLightDraftOverride: true,
            shadowDraftOverride: HostBridge is not null ? HostBridge.CaptureSelfShadowDraft() : headlessSelfShadowDraft,
            hasShadowDraftOverride: true);
    }

    private void PublishPluginEditEvents(
        Guid docId,
        bool sceneMutated,
        Guid? sceneObjectId,
        string sceneChangeKind,
        bool materialMutated,
        Guid? materialObjectId,
        int? materialIndex,
        string? styleId,
        bool lightingMutated,
        Guid? lightId,
        Guid? groupId,
        bool animationMutated,
        Guid? animObjectId,
        string animChangeKind,
        bool selectionMutated)
    {
        var bus = PluginService?.EventBus;
        if (bus is null) return;
        var now = DateTimeOffset.UtcNow;

        if (sceneMutated)
            bus.Publish(new SceneChangedEvent(now, docId, sceneChangeKind, sceneObjectId));
        if (materialMutated)
            bus.Publish(new MaterialChangedEvent(now, docId, materialObjectId ?? Guid.Empty, materialIndex, styleId));
        if (lightingMutated)
            bus.Publish(new LightingChangedEvent(now, docId, lightId, groupId));
        if (animationMutated)
            bus.Publish(new AnimationChangedEvent(now, docId, animObjectId, animChangeKind));
        if (selectionMutated)
            bus.Publish(new SelectionChangedEvent(now, CaptureSelectionSummary()));
    }

    internal static SelectionSnapshot ApplySelectionUpdate(SelectionSnapshot current, SelectionUpdate update)
    {
        Guid? objId = update.ClearSelectedObject ? null : (update.SelectedObjectId ?? current.SelectedObjectId);
        var bones = update.SelectedBoneIndices is not null
            ? Array.AsReadOnly(update.SelectedBoneIndices.ToArray())
            : current.SelectedBoneIndices;
        int? morph = update.ClearSelectedMorph ? null : (update.SelectedMorphIndex ?? current.SelectedMorphIndex);
        int? material = update.ClearSelectedMaterial ? null : (update.SelectedMaterialIndex ?? current.SelectedMaterialIndex);
        var lights = update.SelectedLightIds is not null
            ? Array.AsReadOnly(update.SelectedLightIds.ToArray())
            : current.SelectedLightIds;
        var groups = update.SelectedLightGroupIds is not null
            ? Array.AsReadOnly(update.SelectedLightGroupIds.ToArray())
            : current.SelectedLightGroupIds;
        string page = update.ActiveInspectorPage ?? current.ActiveInspectorPage;

        return new SelectionSnapshot(objId, bones, morph, material, lights, groups, page);
    }

    private static bool SelectionSnapshotsEqual(SelectionSnapshot a, SelectionSnapshot b)
        => a.SelectedObjectId == b.SelectedObjectId
        && a.SelectedMorphIndex == b.SelectedMorphIndex
        && a.SelectedMaterialIndex == b.SelectedMaterialIndex
        && string.Equals(a.ActiveInspectorPage, b.ActiveInspectorPage, StringComparison.Ordinal)
        && a.SelectedBoneIndices.SequenceEqual(b.SelectedBoneIndices)
        && a.SelectedLightIds.SequenceEqual(b.SelectedLightIds)
        && a.SelectedLightGroupIds.SequenceEqual(b.SelectedLightGroupIds);

    private void RestoreSelection(SelectionSnapshot selection, bool publishEvent = false)
    {
        if (HostBridge is { } bridge)
        {
            bridge.ApplySelection(new SelectionUpdate(
                SelectedObjectId: selection.SelectedObjectId,
                ClearSelectedObject: selection.SelectedObjectId is null,
                SelectedBoneIndices: selection.SelectedBoneIndices,
                SelectedMorphIndex: selection.SelectedMorphIndex,
                ClearSelectedMorph: selection.SelectedMorphIndex is null,
                SelectedMaterialIndex: selection.SelectedMaterialIndex,
                ClearSelectedMaterial: selection.SelectedMaterialIndex is null,
                SelectedLightIds: selection.SelectedLightIds,
                SelectedLightGroupIds: selection.SelectedLightGroupIds,
                ActiveInspectorPage: selection.ActiveInspectorPage),
                publishEvent: publishEvent);
        }
        else
        {
            headlessSelection = selection;
            InvalidateWorkspaceSnapshot();
            if (publishEvent)
                PluginService?.EventBus.Publish(new SelectionChangedEvent(DateTimeOffset.UtcNow, CaptureSelectionSummary()));
        }
        InvalidateWorkspaceSnapshot();
    }

    private Dictionary<string, StyleMaterialBindingData> SnapshotStyleGlobals()
        => StyleGlobalParameters.ToDictionary(
            static p => p.Key,
            static p => D3D12ViewRendererHost.DetachBindingData(p.Value),
            StringComparer.Ordinal);

    private void RestoreStyleGlobals(Dictionary<string, StyleMaterialBindingData>? values)
    {
        StyleGlobalParameters.Clear();
        if (values is null) return;
        foreach (var pair in values)
            StyleGlobalParameters[pair.Key] = D3D12ViewRendererHost.DetachBindingData(pair.Value);
    }

    private void RestorePostProcessStack(IReadOnlyList<PostProcessEntryConfig>? entries)
    {
        postProcessStack.Clear();
        if (entries is null) return;
        foreach (var entry in entries)
            postProcessStack.Add(DetachPostProcessEntry(entry));
    }
}
