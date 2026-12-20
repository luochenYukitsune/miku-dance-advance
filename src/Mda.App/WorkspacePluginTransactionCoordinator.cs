// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

/// <summary>
/// Headless fallback drafts for camera, main light, and self-shadow when no UI <see cref="IWorkspaceHostBridge"/> is attached.
/// </summary>
internal readonly record struct WorkspaceHeadlessSceneDrafts(
    CameraSnapshot? Camera,
    LightSnapshot? MainLight,
    SelfShadowSnapshot? SelfShadow);

/// <summary>
/// Minimal internal host contract bridging <see cref="WorkspacePluginTransactionCoordinator"/>
/// and <see cref="WorkspacePluginStagedTransaction"/> with <see cref="EditorProjectWorkspace"/>
/// without exposing private workspace fields or history stack internals.
/// </summary>
internal interface IEditorWorkspacePluginHost
{
    void ThrowIfDisposed();
    Func<Func<Task>, Task>? UiThreadMarshaler { get; }
    IWorkspaceHostBridge? HostBridge { get; }
    EditorPluginService? PluginService { get; }
    EditorProjectFormat ProjectFormat { get; }
    IEditorRenderEngine RenderEngine { get; }
    EditorPreferences Preferences { get; }
    D3D12ViewStyleCatalog StyleCatalog { get; }
    Func<IProjectPhysicsBackendProvider> PhysicsProviderFactory { get; }
    string? ProjectPath { get; }
    Guid DocumentId { get; }
    bool IsDirty { get; }
    SceneProjectSession? Session { get; set; }
    IEditorProjectMetadata? ProjectMetadata { get; set; }
    bool GuessMaterialRoles { get; set; }
    EditorPoseDraftPackage OpenedPoseDrafts { get; set; }
    IReadOnlyDictionary<Guid, D3D12MaterialBindingProfile> MaterialBindings { get; }
    IReadOnlyDictionary<string, StyleMaterialBindingData> StyleGlobalParameters { get; }
    IReadOnlyList<PostProcessEntryConfig> PostProcessStack { get; }
    SkyEnvironmentConfig SkyEnvironment { get; }

    (Guid DocumentId, bool IsDirty) CaptureDocumentState();
    (bool IsDirty, long EditVersion) CaptureDirtyVersion();
    void RestoreDirtyVersion(bool isDirty, long editVersion);
    void MarkDirtyAfterFailedRollback();

    Dictionary<Guid, D3D12MaterialBindingProfile> SnapshotMappings();
    void RestoreMappings(Dictionary<Guid, D3D12MaterialBindingProfile> values);
    Dictionary<string, StyleMaterialBindingData> SnapshotStyleGlobals();
    PostProcessEntryConfig[] SnapshotPostProcessStack();
    void SetPluginRenderingState(
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobals,
        IReadOnlyList<PostProcessEntryConfig>? postProcess,
        SkyEnvironmentConfig? sky);

    IEditorProjectMetadata? PrepareInitialModelMetadata(SceneProjectSession candidate);
    IEditorProjectMetadata? PrepareObjectEditMetadata(SceneProjectEdit liveEdit);
    SceneActorMotion CaptureActorMotion(SceneActorMotion actor, VmdMotion motion);
    void AddStandaloneSession(SceneProjectSession session);
    void RemoveStandaloneSession(SceneProjectSession session);
    void StartShaderPrewarm();

    WorkspaceHistoryCheckpoint CaptureHistoryCheckpoint();
    long HistoryVersion { get; }
    long TopUndoEntryId { get; }
    long TopRedoEntryId { get; }
    void RecordPluginHistory(PluginTransactionStep step);
    void RollbackRecordedPluginHistory(WorkspaceHistoryCheckpoint checkpoint);
    void MarkChanged(bool preservePoseDrafts, bool preserveRenderBinding, bool suppressSelectionEvent);
}

internal enum PluginEditRollbackStatus
{
    Applied = 0,
    SkippedDocumentChanged = 1,
    SkippedHistoryChanged = 2,
    Failed = 3
}

/// <summary>
/// Pre-command workspace, session, and history checkpoint captured atomically for a committed
/// plugin transaction so cancellation rollback can restore both state and exact pre-command
/// undo/redo stacks without polluting the redo stack.
/// </summary>
internal sealed class PluginEditRollbackCheckpoint
{
    internal PluginEditRollbackCheckpoint(
        WorkspacePluginTransactionCoordinator coordinator,
        Guid committedDocumentId,
        long committedHistoryVersion,
        long committedTopUndoEntryId,
        long committedTopRedoEntryId,
        SceneProjectSession? committedSession,
        SceneProjectSession? beforeSession,
        bool sessionEdited,
        SceneProjectSession.EditRollbackToken? sessionRollbackToken,
        bool standaloneAdded,
        WorkspaceHistoryCheckpoint historyCheckpoint,
        Dictionary<Guid, D3D12MaterialBindingProfile> beforeMappings,
        IEditorProjectMetadata? beforeMetadata,
        bool beforeGuessMaterialRoles,
        Dictionary<string, StyleMaterialBindingData> beforeStyleGlobals,
        PostProcessEntryConfig[] beforePostProcess,
        SkyEnvironmentConfig beforeSky,
        EditorPoseDraftPackage beforeHeadlessDrafts,
        CameraSnapshot? beforeHeadlessCameraDraft,
        LightSnapshot? beforeHeadlessMainLightDraft,
        SelfShadowSnapshot? beforeHeadlessSelfShadowDraft,
        List<Action<bool>> executedDraftReplay,
        bool selectionApplied,
        SelectionSnapshot beforeSelection,
        bool preservePoseDrafts,
        bool preserveRenderBinding,
        bool beforeDirty,
        long beforeEditVersion,
        bool afterDirty,
        long afterEditVersion)
    {
        Coordinator = coordinator;
        CommittedDocumentId = committedDocumentId;
        CommittedHistoryVersion = committedHistoryVersion;
        CommittedTopUndoEntryId = committedTopUndoEntryId;
        CommittedTopRedoEntryId = committedTopRedoEntryId;
        CommittedSession = committedSession;
        BeforeSession = beforeSession;
        SessionEdited = sessionEdited;
        SessionRollbackToken = sessionRollbackToken;
        StandaloneAdded = standaloneAdded;
        HistoryCheckpoint = historyCheckpoint;
        BeforeMappings = beforeMappings;
        BeforeMetadata = beforeMetadata;
        BeforeGuessMaterialRoles = beforeGuessMaterialRoles;
        BeforeStyleGlobals = beforeStyleGlobals;
        BeforePostProcess = beforePostProcess;
        BeforeSky = beforeSky;
        BeforeHeadlessDrafts = beforeHeadlessDrafts;
        BeforeHeadlessCameraDraft = beforeHeadlessCameraDraft;
        BeforeHeadlessMainLightDraft = beforeHeadlessMainLightDraft;
        BeforeHeadlessSelfShadowDraft = beforeHeadlessSelfShadowDraft;
        ExecutedDraftReplay = executedDraftReplay;
        SelectionApplied = selectionApplied;
        BeforeSelection = beforeSelection;
        PreservePoseDrafts = preservePoseDrafts;
        PreserveRenderBinding = preserveRenderBinding;
        BeforeDirty = beforeDirty;
        BeforeEditVersion = beforeEditVersion;
        AfterDirty = afterDirty;
        AfterEditVersion = afterEditVersion;
    }

    internal WorkspacePluginTransactionCoordinator Coordinator { get; }
    internal Guid CommittedDocumentId { get; }
    internal long CommittedHistoryVersion { get; }
    internal long CommittedTopUndoEntryId { get; }
    internal long CommittedTopRedoEntryId { get; }
    internal SceneProjectSession? CommittedSession { get; }
    internal SceneProjectSession? BeforeSession { get; }
    internal bool SessionEdited { get; }
    internal SceneProjectSession.EditRollbackToken? SessionRollbackToken { get; }
    internal bool StandaloneAdded { get; }
    internal WorkspaceHistoryCheckpoint HistoryCheckpoint { get; }
    internal Dictionary<Guid, D3D12MaterialBindingProfile> BeforeMappings { get; }
    internal IEditorProjectMetadata? BeforeMetadata { get; }
    internal bool BeforeGuessMaterialRoles { get; }
    internal Dictionary<string, StyleMaterialBindingData> BeforeStyleGlobals { get; }
    internal PostProcessEntryConfig[] BeforePostProcess { get; }
    internal SkyEnvironmentConfig BeforeSky { get; }
    internal EditorPoseDraftPackage BeforeHeadlessDrafts { get; }
    internal CameraSnapshot? BeforeHeadlessCameraDraft { get; }
    internal LightSnapshot? BeforeHeadlessMainLightDraft { get; }
    internal SelfShadowSnapshot? BeforeHeadlessSelfShadowDraft { get; }
    internal List<Action<bool>> ExecutedDraftReplay { get; }
    internal bool SelectionApplied { get; }
    internal SelectionSnapshot BeforeSelection { get; }
    internal bool PreservePoseDrafts { get; }
    internal bool PreserveRenderBinding { get; }
    internal bool BeforeDirty { get; }
    internal long BeforeEditVersion { get; }
    internal bool AfterDirty { get; }
    internal long AfterEditVersion { get; }
    internal bool Consumed { get; private set; }

    internal void MarkConsumed() => Consumed = true;
}

internal readonly record struct PluginEditCommitSnapshot(
    Guid DocumentId,
    int PluginEditRevision,
    long HistoryVersion,
    long TopUndoEntryId,
    long TopRedoEntryId,
    PluginEditRollbackCheckpoint? RollbackCheckpoint = null);

internal readonly record struct WorkspaceSeekResult(
    double CurrentFrame,
    uint DurationFrames,
    bool IsPlaying);

/// <summary>
/// Independent coordinator for plugin workspace access, UI-owner marshaling, snapshot caching,
/// headless fallback state, and serialized asynchronous <see cref="IWorkspaceTransaction"/> commit/rollback.
/// </summary>
/// <remarks>
/// Lock and reentrancy ordering invariants:
/// <list type="number">
/// <item><see cref="editGate"/> is always the outermost async serialization gate.</item>
/// <item>Workspace <c>dirtySync</c> (via <see cref="IEditorWorkspacePluginHost"/>) and <see cref="snapshotSync"/>
/// are independent leaf locks and are never nested inside each other.</item>
/// <item><see cref="activePluginTransactions"/> and <see cref="inPluginCommitOrRollback"/> prevent synchronous
/// UI edits from interleaving with an in-flight <c>EditAsync</c>, while permitting the commit/rollback itself
/// to call <see cref="IEditorWorkspacePluginHost.MarkChanged"/> and re-arming the guard during <c>Changed</c> callbacks.</item>
/// </list>
/// </remarks>
internal sealed class WorkspacePluginTransactionCoordinator : IDisposable
{
    private static readonly SelectionSnapshot DefaultHeadlessSelection = new(
        null,
        Array.Empty<int>(),
        null,
        null,
        Array.Empty<Guid>(),
        Array.Empty<Guid>(),
        "Style");

    private readonly IEditorWorkspacePluginHost host;
    private readonly SemaphoreSlim editGate = new(1, 1);
    private readonly AsyncLocal<bool> inPluginTransaction = new();
    private readonly AsyncLocal<bool> inPluginCommitOrRollback = new();
    private readonly object snapshotSync = new();

    private int activePluginTransactions;
    private WorkspaceSnapshot? cachedWorkspaceSnapshot;
    private long snapshotGeneration;
    private int pluginEditRevision;
    private Action<PluginEditCommitSnapshot>? activeEditCommitObserver;

    private SelectionSnapshot headlessSelection = DefaultHeadlessSelection;
    private double headlessCurrentFrame;
    private bool headlessIsPlaying;
    private CameraSnapshot? headlessCameraDraft;
    private LightSnapshot? headlessMainLightDraft;
    private SelfShadowSnapshot? headlessSelfShadowDraft;

    internal WorkspacePluginTransactionCoordinator(IEditorWorkspacePluginHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        this.host = host;
    }

    internal bool HasActivePluginTransaction =>
        Volatile.Read(ref activePluginTransactions) > 0 && !inPluginCommitOrRollback.Value;

    internal int PluginEditRevision => pluginEditRevision;

    // The origin belongs to the transaction holding editGate, not to all concurrent submissions.
    internal object? ActiveEditOrigin { get; private set; }

    internal void AttachActiveEditCommitObserver(object origin, Action<PluginEditCommitSnapshot> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        if (!inPluginTransaction.Value)
            throw new InvalidOperationException("Edit commit observer can only be attached inside an active EditAsync transaction.");
        ActiveEditOrigin = origin;
        activeEditCommitObserver = observer;
    }

    internal SelectionSnapshot HeadlessSelection => headlessSelection;
    internal double HeadlessCurrentFrame => headlessCurrentFrame;
    internal bool HeadlessIsPlaying => headlessIsPlaying;

    internal double ResolveCurrentFrame()
        => host.HostBridge?.CurrentFrame ?? (host.Session?.CurrentFrame ?? headlessCurrentFrame);

    internal WorkspaceHeadlessSceneDrafts CaptureHeadlessSceneDrafts()
        => new(headlessCameraDraft, headlessMainLightDraft, headlessSelfShadowDraft);

    internal void ClearHeadlessSceneDrafts()
    {
        headlessCameraDraft = null;
        headlessMainLightDraft = null;
        headlessSelfShadowDraft = null;
    }

    internal void RestoreHeadlessSceneDrafts(WorkspaceHeadlessSceneDrafts drafts)
    {
        headlessCameraDraft = drafts.Camera;
        headlessMainLightDraft = drafts.MainLight;
        headlessSelfShadowDraft = drafts.SelfShadow;
    }

    internal void ResetHeadlessState()
    {
        headlessCurrentFrame = 0;
        headlessIsPlaying = false;
        ClearHeadlessSceneDrafts();
        headlessSelection = DefaultHeadlessSelection;
    }

    /// <summary>
    /// Temporarily suspends the commit/rollback bypass while synchronous workspace <c>Changed</c>
    /// event handlers execute, preventing re-entrant synchronous mutations from UI listeners.
    /// </summary>
    internal void InvokeWithCommitReentrancyGuard(Action callback)
    {
        bool wasInPluginCommit = inPluginCommitOrRollback.Value;
        if (wasInPluginCommit)
            inPluginCommitOrRollback.Value = false;
        try
        {
            callback();
        }
        finally
        {
            if (wasInPluginCommit)
                inPluginCommitOrRollback.Value = true;
        }
    }

    internal IWorkspaceService CreateScopedWorkspaceService(PluginServiceScope scope, Action? onSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new ScopedWorkspaceService(this, scope, onSnapshot);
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
            if (cachedWorkspaceSnapshot is not null && host.HostBridge is null)
                return cachedWorkspaceSnapshot;
            observedGeneration = snapshotGeneration;
        }

        var built = BuildWorkspaceSnapshotFromLive();

        lock (snapshotSync)
        {
            if (snapshotGeneration == observedGeneration && host.HostBridge is null)
                cachedWorkspaceSnapshot = built;
        }

        return built;
    }

    internal Task<T> CaptureReadOnlyOnUiOwnerAsync<T>(
        Func<T> capture,
        CancellationToken cancellationToken = default,
        string? reentrancyErrorMessage = null)
    {
        ArgumentNullException.ThrowIfNull(capture);
        host.ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (inPluginTransaction.Value)
            throw new InvalidOperationException(reentrancyErrorMessage ?? "Cannot perform a read-only workspace capture inside an active EditAsync transaction.");

        return ExecuteOnUiOwnerAsync(async () =>
        {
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
        }, cancellationToken);
    }

    internal Task<WorkspaceSnapshot> CaptureWorkspaceSnapshotAsync(
        CancellationToken cancellationToken = default, Action? onSnapshot = null)
        => CaptureReadOnlyOnUiOwnerAsync(
            () =>
            {
                // Observe the revision under the same owner and edit gate as the data, including cache hits.
                onSnapshot?.Invoke();
                return GetOrBuildWorkspaceSnapshot();
            },
            cancellationToken,
            "Cannot call GetSnapshotAsync inside an active EditAsync transaction; read tx.Snapshot instead.");

    internal Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default)
        => CaptureReadOnlyOnUiOwnerAsync(
            () =>
            {
                var session = host.Session ?? throw new InvalidOperationException("No project is currently open.");
                var authored = session.CaptureAuthoredContent();
                var actor = authored.Motions.FirstOrDefault(m => m.ObjectId == objectId)
                    ?? throw new KeyNotFoundException($"Model '{objectId:D}' was not found in the active project.");
                return WorkspaceSnapshotBuilder.BuildActorMotionSnapshot(actor);
            },
            cancellationToken,
            "Cannot call GetActorMotionAsync inside an active EditAsync transaction.");

    internal Task<SceneTracksSnapshot> CaptureSceneTracksAsync(CancellationToken cancellationToken = default)
        => CaptureReadOnlyOnUiOwnerAsync(
            () =>
            {
                var session = host.Session ?? throw new InvalidOperationException("No project is currently open.");
                var authored = session.CaptureAuthoredContent();
                return WorkspaceSnapshotBuilder.BuildSceneTracksSnapshot(authored.SceneMotion?.Motion, session.PmmControls);
            },
            cancellationToken,
            "Cannot call GetSceneTracksAsync inside an active EditAsync transaction.");

    internal Task<WorkspaceSeekResult> SeekPlaybackAsync(
        double frame,
        bool runPhysicsPreRoll = true,
        Action<Guid>? validateDocumentId = null,
        CancellationToken cancellationToken = default)
    {
        host.ThrowIfDisposed();
        if (!double.IsFinite(frame) || frame < 0 || frame > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(frame), "Seek frame must be finite and nonnegative.");

        return ExecuteOnUiOwnerAsync(async () =>
        {
            await editGate.WaitAsync(cancellationToken);
            try
            {
                // Last cancellation and target-document checks before mutating the live playhead.
                cancellationToken.ThrowIfCancellationRequested();
                validateDocumentId?.Invoke(host.DocumentId);

                double frameBefore = ResolveCurrentFrame();
                bool seekApplied = false;
                try
                {
                    if (host.HostBridge is { } bridge)
                    {
                        await bridge.SeekAsync(frame, runPhysicsPreRoll, cancellationToken);
                        seekApplied = true;
                    }
                    else
                    {
                        double targetFrame = Math.Floor(frame);
                        double previousFrame = headlessCurrentFrame;
                        if (host.Session is { } session)
                        {
                            if (!runPhysicsPreRoll && session.RequiresPhysicsPreRoll)
                                session.SeekWithoutPhysicsPreRoll(targetFrame, cancellationToken);
                            else
                                session.Seek(targetFrame, cancellationToken);
                        }

                        double actualFrame = host.Session?.CurrentFrame ?? targetFrame;
                        headlessCurrentFrame = actualFrame;
                        seekApplied = true;
                        if (Math.Abs(actualFrame - previousFrame) >= 1e-6)
                            ClearHeadlessSceneDrafts();

                        host.PluginService?.EventBus.Publish(new FrameChangedEvent(
                            DateTimeOffset.UtcNow,
                            actualFrame,
                            host.Session?.DurationFrames ?? 0,
                            headlessIsPlaying));
                    }
                }
                catch (OperationCanceledException) when (seekApplied || Math.Abs(ResolveCurrentFrame() - frameBefore) >= 1e-6)
                {
                    // The live playhead already moved (for example cancellation arrived inside a post-seek
                    // event subscriber); finish publication atomically so host state and command receipt align.
                    if (host.HostBridge is null)
                    {
                        double actualFrame = host.Session?.CurrentFrame ?? headlessCurrentFrame;
                        headlessCurrentFrame = actualFrame;
                        if (Math.Abs(actualFrame - frameBefore) >= 1e-6)
                            ClearHeadlessSceneDrafts();
                    }
                }

                InvalidateWorkspaceSnapshot();
                double committedFrame = ResolveCurrentFrame();
                bool isPlaying = host.HostBridge?.IsPlaying ?? headlessIsPlaying;
                uint durationFrames = host.Session?.DurationFrames ?? 0;
                host.PluginService?.EventBus.Publish(new PlaybackStateChangedEvent(
                    DateTimeOffset.UtcNow,
                    isPlaying,
                    committedFrame));
                return new WorkspaceSeekResult(committedFrame, durationFrames, isPlaying);
            }
            finally
            {
                editGate.Release();
            }
        }, cancellationToken);
    }

    internal async Task<T> CaptureExportInputsAsync<T>(Func<T> capture, CancellationToken cancellationToken)
    {
        host.ThrowIfDisposed();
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

        if (host.UiThreadMarshaler is { } marshaler)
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

    internal Task EnsureOnUiOwnerThreadAsync()
    {
        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => Task.CompletedTask);
        if (SynchronizationContext.Current is null && host.UiThreadMarshaler is { } marshaler)
            return marshaler(() => Task.CompletedTask);
        return Task.CompletedTask;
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

    internal Task<PluginEditRollbackStatus> TryRollbackCommittedEditAsync(
        PluginEditRollbackCheckpoint checkpoint,
        object origin,
        Guid expectedDocumentId,
        long expectedHistoryVersion,
        long expectedTopUndoEntryId,
        long expectedTopRedoEntryId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        host.ThrowIfDisposed();

        return ExecuteOnUiOwnerAsync(async () =>
        {
            await editGate.WaitAsync(cancellationToken);
            bool rollbackTransactionActive = false;
            try
            {
                host.ThrowIfDisposed();

                if (!ReferenceEquals(checkpoint.Coordinator, this))
                    return PluginEditRollbackStatus.Failed;

                if (host.DocumentId != expectedDocumentId
                    || checkpoint.CommittedDocumentId != expectedDocumentId)
                {
                    return PluginEditRollbackStatus.SkippedDocumentChanged;
                }

                if (checkpoint.Consumed
                    || host.HistoryVersion != expectedHistoryVersion
                    || checkpoint.CommittedHistoryVersion != expectedHistoryVersion
                    || expectedTopUndoEntryId == 0
                    || host.TopUndoEntryId != expectedTopUndoEntryId
                    || checkpoint.CommittedTopUndoEntryId != expectedTopUndoEntryId
                    || host.TopRedoEntryId != expectedTopRedoEntryId
                    || checkpoint.CommittedTopRedoEntryId != expectedTopRedoEntryId
                    || !ReferenceEquals(host.Session, checkpoint.CommittedSession)
                    || (checkpoint.SessionEdited
                        && (checkpoint.BeforeSession is null
                            || !checkpoint.BeforeSession.CanUndo
                            || checkpoint.BeforeSession.CanRedo)))
                {
                    return PluginEditRollbackStatus.SkippedHistoryChanged;
                }

                inPluginCommitOrRollback.Value = true;
                Interlocked.Increment(ref activePluginTransactions);
                rollbackTransactionActive = true;
                ActiveEditOrigin = origin;

                // Roll back SceneProjectSession FIRST so any preparation failure leaves
                // workspace fields and history stacks untouched and consistent.
                if (checkpoint.SessionEdited)
                    checkpoint.BeforeSession!.RollbackLastEdit(checkpoint.SessionRollbackToken!, CancellationToken.None);

                var (currentDirty, currentEditVersion) = host.CaptureDirtyVersion();
                bool canRestoreDirtyVersion = currentDirty == checkpoint.AfterDirty
                    && currentEditVersion == checkpoint.AfterEditVersion;

                // Atomically restore WorkspaceHistoryLedger (popping the cancelled step
                // and restoring the exact pre-command redo stack).
                host.RollbackRecordedPluginHistory(checkpoint.HistoryCheckpoint);
                checkpoint.MarkConsumed();

                host.Session = checkpoint.BeforeSession;
                host.ProjectMetadata = checkpoint.BeforeMetadata;
                host.RestoreMappings(checkpoint.BeforeMappings);
                host.GuessMaterialRoles = checkpoint.BeforeGuessMaterialRoles;
                host.SetPluginRenderingState(
                    checkpoint.BeforeStyleGlobals,
                    checkpoint.BeforePostProcess,
                    checkpoint.BeforeSky);
                host.OpenedPoseDrafts = checkpoint.BeforeHeadlessDrafts;
                headlessCameraDraft = checkpoint.BeforeHeadlessCameraDraft;
                headlessMainLightDraft = checkpoint.BeforeHeadlessMainLightDraft;
                headlessSelfShadowDraft = checkpoint.BeforeHeadlessSelfShadowDraft;
                if (checkpoint.SelectionApplied && host.HostBridge is null)
                    headlessSelection = checkpoint.BeforeSelection;

                if (checkpoint.StandaloneAdded && checkpoint.CommittedSession is not null)
                {
                    host.RemoveStandaloneSession(checkpoint.CommittedSession);
                    try { checkpoint.CommittedSession.Dispose(); } catch { }
                }

                host.MarkChanged(
                    preservePoseDrafts: checkpoint.PreservePoseDrafts,
                    preserveRenderBinding: checkpoint.PreserveRenderBinding,
                    suppressSelectionEvent: true);

                for (int i = checkpoint.ExecutedDraftReplay.Count - 1; i >= 0; i--)
                    checkpoint.ExecutedDraftReplay[i](true);

                if (checkpoint.SelectionApplied)
                    RestoreSelection(checkpoint.BeforeSelection, publishEvent: true);

                if (canRestoreDirtyVersion)
                {
                    host.RestoreDirtyVersion(checkpoint.BeforeDirty, checkpoint.BeforeEditVersion);
                    InvalidateWorkspaceSnapshot();
                }

                if (checkpoint.BeforeSession is not null || checkpoint.CommittedSession is not null)
                {
                    host.PluginService?.EventBus.Publish(new SceneChangedEvent(
                        DateTimeOffset.UtcNow,
                        host.DocumentId,
                        "undo"));
                }

                return PluginEditRollbackStatus.Applied;
            }
            finally
            {
                inPluginCommitOrRollback.Value = false;
                if (rollbackTransactionActive)
                {
                    ActiveEditOrigin = null;
                    Interlocked.Decrement(ref activePluginTransactions);
                }
                editGate.Release();
            }
        }, cancellationToken);
    }

    internal Task WaitEditGateAsync(CancellationToken cancellationToken)
        => editGate.WaitAsync(cancellationToken);

    internal void ReleaseEditGate()
        => editGate.Release();

    public void Dispose()
    {
        editGate.Dispose();
    }

    private WorkspaceSnapshot BuildWorkspaceSnapshotFromLive()
    {
        var (docId, dirty) = host.CaptureDocumentState();
        string engineMode = host.ProjectFormat == EditorProjectFormat.Modern ? "Modern" : "Classic";
        var bridge = host.HostBridge;
        var selection = bridge?.CaptureSelection() ?? headlessSelection;
        double currentFrame = bridge?.CurrentFrame ?? (host.Session?.CurrentFrame ?? headlessCurrentFrame);
        bool isPlaying = bridge?.IsPlaying ?? headlessIsPlaying;

        var input = new WorkspaceSnapshotInput(
            DocumentId: docId,
            ProjectPath: host.ProjectPath,
            IsDirty: dirty,
            Session: host.Session,
            EngineMode: engineMode,
            MaterialBindings: host.MaterialBindings,
            GuessMaterialRoles: host.GuessMaterialRoles,
            StyleGlobals: host.StyleGlobalParameters,
            PostProcessStack: host.PostProcessStack,
            SkyEnvironment: host.SkyEnvironment,
            Selection: selection,
            CurrentFrame: currentFrame,
            IsPlaying: isPlaying,
            HeadlessDrafts: host.OpenedPoseDrafts,
            HostBridge: bridge,
            PluginService: host.PluginService,
            CameraDraft: WorkspaceDraftOverride<CameraSnapshot>.From(
                bridge is not null ? bridge.CaptureCameraDraft() : headlessCameraDraft),
            MainLightDraft: WorkspaceDraftOverride<LightSnapshot>.From(
                bridge is not null ? bridge.CaptureMainLightDraft() : headlessMainLightDraft),
            SelfShadowDraft: WorkspaceDraftOverride<SelfShadowSnapshot>.From(
                bridge is not null ? bridge.CaptureSelfShadowDraft() : headlessSelfShadowDraft));

        return WorkspaceSnapshotBuilder.Build(input);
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
        var bus = host.PluginService?.EventBus;
        if (bus is null)
            return;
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
        if (host.HostBridge is { } bridge)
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
                host.PluginService?.EventBus.Publish(new SelectionChangedEvent(DateTimeOffset.UtcNow, CaptureSelectionSummary()));
        }

        InvalidateWorkspaceSnapshot();
    }

    private sealed class ScopedWorkspaceService(
        WorkspacePluginTransactionCoordinator coordinator,
        PluginServiceScope scope,
        Action? onSnapshot) : IWorkspaceService
    {
        private IEditorWorkspacePluginHost Host => coordinator.host;

        private void RequireCapability(string capabilityId)
        {
            if (!scope.GrantedCapabilities.Contains(capabilityId))
                throw new UnauthorizedAccessException($"Plugin '{scope.PluginId}' does not declare capability '{capabilityId}'.");
        }

        public Task<WorkspaceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
        {
            Host.ThrowIfDisposed();
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return coordinator.CaptureWorkspaceSnapshotAsync(cancellationToken, onSnapshot);
        }

        public Task<ActorMotionSnapshot> GetActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default)
        {
            Host.ThrowIfDisposed();
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return coordinator.CaptureActorMotionAsync(objectId, cancellationToken);
        }

        public Task<SceneTracksSnapshot> GetSceneTracksAsync(CancellationToken cancellationToken = default)
        {
            Host.ThrowIfDisposed();
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return coordinator.CaptureSceneTracksAsync(cancellationToken);
        }

        public async Task SeekAsync(double frame, bool runPhysicsPreRoll = true, CancellationToken cancellationToken = default)
        {
            Host.ThrowIfDisposed();
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            _ = await coordinator.SeekPlaybackAsync(frame, runPhysicsPreRoll, validateDocumentId: null, cancellationToken)
                .ConfigureAwait(false);
        }

        public Task<WorkspaceEditResult> EditAsync(
            string undoDescription,
            Func<IWorkspaceTransaction, ValueTask> action,
            CancellationToken cancellationToken = default)
        {
            Host.ThrowIfDisposed();
            ArgumentException.ThrowIfNullOrWhiteSpace(undoDescription);
            ArgumentNullException.ThrowIfNull(action);

            if (coordinator.inPluginTransaction.Value)
                throw new InvalidOperationException("Nested EditAsync transactions are not supported.");

            return coordinator.ExecuteOnUiOwnerAsync(async () =>
            {
                await coordinator.editGate.WaitAsync(cancellationToken);
                SceneProjectSession? candidateNewSession = null;
                bool pluginTransactionActive = false;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    coordinator.inPluginTransaction.Value = true;
                    coordinator.activeEditCommitObserver = null;
                    coordinator.ActiveEditOrigin = null;
                    Interlocked.Increment(ref coordinator.activePluginTransactions);
                    pluginTransactionActive = true;

                    var tx = new WorkspacePluginStagedTransaction(coordinator, Host, scope, cancellationToken);
                    await action(tx);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!tx.HasAnyMutation)
                        return new WorkspaceEditResult(true, null, coordinator.pluginEditRevision);

                    // Pre-commit validation BEFORE mutating Session or creating candidateNewSession (F11-C2)
                    if (!tx.RemoveAllModels && tx.MappingsMutated)
                    {
                        var validationEdit = tx.HasSceneProjectEdits
                            ? tx.GetOrCreateStagedEdit()
                            : null;
                        var objects = validationEdit?.Composition.Objects ?? Host.Session?.Objects;
                        if (objects is not null)
                        {
                            var styleMap = validationEdit is not null
                                ? (validationEdit.HasSupportedRenderingStyles ? validationEdit.RenderingStyles : SceneRenderingStyles.Default)
                                : (Host.Session is { HasSupportedRenderingStyles: true } s ? s.RenderingStyles : SceneRenderingStyles.Default);
                            foreach (var obj in objects)
                            {
                                if (!tx.StagedMappings.TryGetValue(obj.Id, out var profile))
                                    continue;
                                var activeStyle = styleMap.ModelOverrides.GetValueOrDefault(obj.Id, styleMap.DefaultStyle);
                                var selectedPreset = Host.StyleCatalog.FindPreset(activeStyle.StableId);
                                if (selectedPreset.IsAvailable && selectedPreset.Definition is not null)
                                    _ = D3D12MaterialBindingProfileResolver.Resolve(profile, obj.Source, obj.Id, selectedPreset.Definition.PipelineId, Host.StyleCatalog);
                            }
                        }
                    }

                    var beforeMappings = Host.SnapshotMappings();
                    var beforeMetadata = Host.ProjectMetadata;
                    bool beforeGuess = Host.GuessMaterialRoles;
                    var beforeStyleGlobals = Host.SnapshotStyleGlobals();
                    var beforePostProcess = Host.SnapshotPostProcessStack();
                    var beforeSky = Host.SkyEnvironment;
                    var beforeSelection = Host.HostBridge?.CaptureSelection() ?? coordinator.headlessSelection;
                    var beforeHeadlessDrafts = Host.OpenedPoseDrafts;
                    var beforeHeadlessCam = coordinator.headlessCameraDraft;
                    var beforeHeadlessLight = coordinator.headlessMainLightDraft;
                    var beforeHeadlessShadow = coordinator.headlessSelfShadowDraft;
                    var preparedHostDraftApplies = tx.HostDraftActions.Count > 0
                        ? tx.PrepareHostDraftApplies()
                        : null;
                    var (beforeDirty, beforeEditVersion) = Host.CaptureDirtyVersion();

                    bool sessionWasNull = Host.Session is null;
                    bool preservePoseDrafts = (!sessionWasNull || !tx.HasSceneProjectEdits)
                        && !tx.RemoveAllModels
                        && !tx.HasNonLightingSessionOrAnimationEdits;
                    bool preserveRenderBinding = preservePoseDrafts
                        && !tx.MappingsMutated
                        && !tx.StyleChanged
                        && ReferenceEquals(Host.RenderEngine, EditorModernRenderEngine.Instance);
                    IEditorProjectMetadata? nextMetadata = beforeMetadata;
                    SceneProjectSession? nextSession = Host.Session;
                    SceneProjectSession.EditRollbackToken? sessionRollbackToken = null;
                    bool sessionEdited = false;

                    // Project-level StyleGlobalParameters, postProcessStack, and skyEnvironment intentionally
                    // persist across empty-scene transitions (matching EditorProjectWorkspace.RemoveModel).
                    if (tx.RemoveAllModels)
                    {
                        nextSession = null;
                        nextMetadata = null;
                    }
                    else if (sessionWasNull && tx.HasSceneProjectEdits)
                    {
                        var edit = tx.GetOrCreateStagedEdit();
                        if (edit.Composition.Objects.Count == 0)
                            throw new InvalidOperationException("Cannot commit a project session with zero models.");
                        var sceneMotion = edit.SceneMotion ?? SceneMotionAsset.FromMotion(new VmdMotion
                        {
                            CameraKeyframes = [new() { Frame = 0, Interest = new(0, 10, 0), Distance = -45, ViewAngle = 30 }]
                        }, "scene.vmd");
                        candidateNewSession = new SceneProjectSession(
                            edit.Composition,
                            edit.Lighting,
                            edit.Motions,
                            Host.PhysicsProviderFactory(),
                            edit.Settings,
                            edit.OutsideParents,
                            sceneMotion,
                            edit.Media,
                            Host.HostBridge?.CurrentFrame ?? coordinator.headlessCurrentFrame,
                            cancellationToken,
                            edit.PmmControls,
                            edit.Accessories);
                        if (ReferenceEquals(Host.RenderEngine, EditorModernRenderEngine.Instance))
                            candidateNewSession.DeferVertexSkinningToRenderer = true;
                        if (edit.HasSupportedRenderingStyles)
                            candidateNewSession.EditRenderingStyles(s =>
                            {
                                s.DefaultStyle = edit.RenderingStyles.DefaultStyle;
                                s.ModelOverrides.Clear();
                                foreach (var kv in edit.RenderingStyles.ModelOverrides)
                                    s.ModelOverrides[kv.Key] = kv.Value;
                            }, cancellationToken);
                        nextMetadata = Host.PrepareInitialModelMetadata(candidateNewSession);
                        nextSession = candidateNewSession;
                    }
                    else if (!sessionWasNull && tx.HasSceneProjectEdits)
                    {
                        sessionRollbackToken = Host.Session!.CaptureEditRollbackToken();
                        Host.Session!.Edit(liveEdit =>
                        {
                            tx.ApplyToLiveEdit(liveEdit);
                            nextMetadata = Host.PrepareObjectEditMetadata(liveEdit);
                        }, cancellationToken);
                        sessionEdited = true;
                    }

                    var beforeSession = Host.Session;
                    var historyCheckpoint = Host.CaptureHistoryCheckpoint();
                    bool standaloneAdded = false;
                    bool liveFieldsMutated = false;
                    bool historyRecorded = false;
                    bool markChangedFired = false;
                    bool selectionApplied = false;
                    var executedDraftReplay = new List<Action<bool>>(tx.HostDraftActions.Count);
                    SelectionSnapshot? afterSelection = null;
                    Action<bool>? poseDraftHistory = null;

                    PluginTransactionStep CreatePluginHistoryStep(WorkspaceHistoryLifecycleHooks? hooks) => new(
                        state: new WorkspaceSessionStateDelta(
                            beforeSession: beforeSession,
                            afterSession: nextSession,
                            sessionEdit: sessionEdited,
                            beforeMappings: beforeMappings,
                            afterMappings: Host.SnapshotMappings(),
                            beforeMetadata: beforeMetadata,
                            afterMetadata: nextMetadata,
                            guessMaterialRolesChange: beforeGuess == Host.GuessMaterialRoles ? null : (beforeGuess, Host.GuessMaterialRoles)),
                        renderPlugin: new WorkspaceRenderPluginDelta(
                            BeforeStyleGlobals: beforeStyleGlobals,
                            AfterStyleGlobals: Host.SnapshotStyleGlobals(),
                            BeforePostProcessStack: beforePostProcess,
                            AfterPostProcessStack: Host.SnapshotPostProcessStack(),
                            BeforeSkyEnvironment: beforeSky,
                            AfterSkyEnvironment: Host.SkyEnvironment),
                        preservePoseDrafts: preservePoseDrafts,
                        preserveRenderBinding: preserveRenderBinding,
                        hooks: hooks,
                        undoDescription: undoDescription);

                    coordinator.inPluginCommitOrRollback.Value = true;
                    try
                    {
                        if (candidateNewSession is not null)
                        {
                            Host.AddStandaloneSession(candidateNewSession);
                            standaloneAdded = true;
                            candidateNewSession = null;
                        }

                        liveFieldsMutated = true;
                        Host.Session = nextSession;
                        Host.ProjectMetadata = nextMetadata;
                        Host.RestoreMappings(tx.StagedMappings);
                        Host.GuessMaterialRoles = tx.StagedGuessMaterialRoles;
                        Host.SetPluginRenderingState(tx.StagedStyleGlobals, tx.StagedPostProcess, tx.StagedSky);

                        if (tx.HeadlessDraftsMutated)
                        {
                            var afterHeadlessDrafts = tx.StagedHeadlessDrafts;
                            Host.OpenedPoseDrafts = afterHeadlessDrafts;
                            poseDraftHistory = undoing => Host.OpenedPoseDrafts = undoing ? beforeHeadlessDrafts : afterHeadlessDrafts;
                        }

                        if (Host.HostBridge is null)
                        {
                            if (tx.CameraDraftOverrideSet)
                                coordinator.headlessCameraDraft = tx.StagedCameraDraftOverride;
                            if (tx.MainLightDraftOverrideSet)
                                coordinator.headlessMainLightDraft = tx.StagedMainLightDraftOverride;
                            if (tx.SelfShadowDraftOverrideSet)
                                coordinator.headlessSelfShadowDraft = tx.StagedSelfShadowDraftOverride;
                            if (tx.RemoveAllModels)
                            {
                                if (!tx.CameraDraftOverrideSet)
                                    coordinator.headlessCameraDraft = null;
                                if (!tx.MainLightDraftOverrideSet)
                                    coordinator.headlessMainLightDraft = null;
                                if (!tx.SelfShadowDraftOverrideSet)
                                    coordinator.headlessSelfShadowDraft = null;
                            }
                        }

                        var afterHeadlessCam = coordinator.headlessCameraDraft;
                        var afterHeadlessLight = coordinator.headlessMainLightDraft;
                        var afterHeadlessShadow = coordinator.headlessSelfShadowDraft;
                        bool headlessSceneDraftsChanged = Host.HostBridge is null
                            && (!Equals(beforeHeadlessCam, afterHeadlessCam)
                                || !Equals(beforeHeadlessLight, afterHeadlessLight)
                                || !Equals(beforeHeadlessShadow, afterHeadlessShadow));

                        Action<bool>? postRefreshDraftHistory = null;
                        if (tx.HostDraftActions.Count > 0 || headlessSceneDraftsChanged)
                        {
                            postRefreshDraftHistory = undoing =>
                            {
                                if (headlessSceneDraftsChanged)
                                {
                                    coordinator.headlessCameraDraft = undoing ? beforeHeadlessCam : afterHeadlessCam;
                                    coordinator.headlessMainLightDraft = undoing ? beforeHeadlessLight : afterHeadlessLight;
                                    coordinator.headlessSelfShadowDraft = undoing ? beforeHeadlessShadow : afterHeadlessShadow;
                                }

                                if (executedDraftReplay.Count > 0)
                                {
                                    if (undoing)
                                    {
                                        for (int i = executedDraftReplay.Count - 1; i >= 0; i--)
                                            executedDraftReplay[i](true);
                                    }
                                    else
                                    {
                                        for (int i = 0; i < executedDraftReplay.Count; i++)
                                            executedDraftReplay[i](false);
                                    }
                                }
                            };
                        }

                        Action? extraUndo = null;
                        Action? extraRedo = null;
                        if (tx.PendingSelectionUpdate is not null)
                        {
                            extraUndo = () => coordinator.RestoreSelection(beforeSelection, publishEvent: true);
                            extraRedo = () => coordinator.RestoreSelection(afterSelection ?? tx.StagedSelection, publishEvent: true);
                        }

                        if (preparedHostDraftApplies is { Count: > 0 })
                            tx.CommitPreparedHostDraftActions(preparedHostDraftApplies, executedDraftReplay);

                        Host.RecordPluginHistory(CreatePluginHistoryStep(new WorkspaceHistoryLifecycleHooks(
                            BeforeMarkChanged: poseDraftHistory,
                            AfterMarkChanged: postRefreshDraftHistory,
                            AfterRefreshUndo: extraUndo,
                            AfterRefreshRedo: extraRedo)));
                        historyRecorded = true;

                        coordinator.pluginEditRevision++;
                        Guid committedDocumentId = Host.DocumentId;
                        long committedHistoryVersion = Host.HistoryVersion;
                        long committedTopUndoEntryId = Host.TopUndoEntryId;
                        long committedTopRedoEntryId = Host.TopRedoEntryId;
                        markChangedFired = true;
                        Host.MarkChanged(
                            preservePoseDrafts: preservePoseDrafts,
                            preserveRenderBinding: preserveRenderBinding,
                            suppressSelectionEvent: true);

                        if (tx.PendingSelectionUpdate is { } selUpdate)
                        {
                            selectionApplied = true;
                            if (Host.HostBridge is { } bridge)
                                bridge.ApplySelection(selUpdate, publishEvent: false);
                            else
                                coordinator.headlessSelection = tx.StagedSelection;
                            afterSelection = Host.HostBridge?.CaptureSelection() ?? coordinator.headlessSelection;
                        }

                        if (tx.StyleChanged)
                            Host.StartShaderPrewarm();

                        bool selectionMutated = tx.PendingSelectionUpdate is not null
                            || (Host.HostBridge is { } hostBridge
                                && !SelectionSnapshotsEqual(beforeSelection, hostBridge.CaptureSelection()));

                        coordinator.PublishPluginEditEvents(
                            Host.DocumentId,
                            tx.SceneMutated,
                            tx.LastSceneObjectId,
                            tx.LastSceneChangeKind,
                            tx.MaterialMutated,
                            tx.LastMaterialObjectId,
                            tx.LastMaterialIndex,
                            tx.LastStyleId,
                            tx.LightingMutated,
                            tx.LastLightId,
                            tx.LastGroupId,
                            tx.AnimationMutated,
                            tx.LastAnimationObjectId,
                            tx.LastAnimationChangeKind,
                            selectionMutated);

                        if (coordinator.activeEditCommitObserver is { } commitObserver)
                        {
                            var (afterDirty, afterEditVersion) = Host.CaptureDirtyVersion();
                            var rollbackCheckpoint = new PluginEditRollbackCheckpoint(
                                coordinator: coordinator,
                                committedDocumentId: committedDocumentId,
                                committedHistoryVersion: committedHistoryVersion,
                                committedTopUndoEntryId: committedTopUndoEntryId,
                                committedTopRedoEntryId: committedTopRedoEntryId,
                                committedSession: nextSession,
                                beforeSession: beforeSession,
                                sessionEdited: sessionEdited,
                                sessionRollbackToken: sessionRollbackToken,
                                standaloneAdded: standaloneAdded,
                                historyCheckpoint: historyCheckpoint,
                                beforeMappings: beforeMappings,
                                beforeMetadata: beforeMetadata,
                                beforeGuessMaterialRoles: beforeGuess,
                                beforeStyleGlobals: beforeStyleGlobals,
                                beforePostProcess: beforePostProcess,
                                beforeSky: beforeSky,
                                beforeHeadlessDrafts: beforeHeadlessDrafts,
                                beforeHeadlessCameraDraft: beforeHeadlessCam,
                                beforeHeadlessMainLightDraft: beforeHeadlessLight,
                                beforeHeadlessSelfShadowDraft: beforeHeadlessShadow,
                                executedDraftReplay: executedDraftReplay,
                                selectionApplied: selectionApplied,
                                beforeSelection: beforeSelection,
                                preservePoseDrafts: preservePoseDrafts,
                                preserveRenderBinding: preserveRenderBinding,
                                beforeDirty: beforeDirty,
                                beforeEditVersion: beforeEditVersion,
                                afterDirty: afterDirty,
                                afterEditVersion: afterEditVersion);

                            commitObserver(new PluginEditCommitSnapshot(
                                committedDocumentId,
                                coordinator.pluginEditRevision,
                                committedHistoryVersion,
                                committedTopUndoEntryId,
                                committedTopRedoEntryId,
                                rollbackCheckpoint));
                        }
                        return new WorkspaceEditResult(true, null, coordinator.pluginEditRevision);
                    }
                    catch (Exception commitError)
                    {
                        Exception? rollbackError = null;
                        if (sessionEdited)
                        {
                            try
                            {
                                beforeSession!.RollbackLastEdit(sessionRollbackToken!, CancellationToken.None);
                            }
                            catch (Exception rbEx)
                            {
                                rollbackError = rbEx;
                            }
                        }

                        bool sessionRolledBack = !sessionEdited || rollbackError is null;

                        if (historyRecorded && sessionRolledBack)
                        {
                            coordinator.pluginEditRevision--;
                            Host.RollbackRecordedPluginHistory(historyCheckpoint);
                        }

                        if (liveFieldsMutated && sessionRolledBack)
                        {
                            Host.Session = beforeSession;
                            Host.ProjectMetadata = beforeMetadata;
                            Host.RestoreMappings(beforeMappings);
                            Host.GuessMaterialRoles = beforeGuess;
                            Host.SetPluginRenderingState(beforeStyleGlobals, beforePostProcess, beforeSky);
                            Host.OpenedPoseDrafts = beforeHeadlessDrafts;
                            coordinator.headlessCameraDraft = beforeHeadlessCam;
                            coordinator.headlessMainLightDraft = beforeHeadlessLight;
                            coordinator.headlessSelfShadowDraft = beforeHeadlessShadow;
                        }

                        if (standaloneAdded && nextSession is not null)
                        {
                            Host.RemoveStandaloneSession(nextSession);
                            try { nextSession.Dispose(); } catch { }
                        }

                        if (markChangedFired || !sessionRolledBack)
                        {
                            if (!sessionRolledBack && !historyRecorded)
                            {
                                Host.RecordPluginHistory(CreatePluginHistoryStep(
                                    poseDraftHistory is null ? null : new WorkspaceHistoryLifecycleHooks(BeforeMarkChanged: poseDraftHistory)));
                            }

                            try
                            {
                                Host.MarkChanged(
                                    preservePoseDrafts: preservePoseDrafts,
                                    preserveRenderBinding: preserveRenderBinding,
                                    suppressSelectionEvent: true);
                            }
                            catch
                            {
                            }
                        }

                        if (sessionRolledBack || !historyRecorded)
                        {
                            for (int i = executedDraftReplay.Count - 1; i >= 0; i--)
                            {
                                try { executedDraftReplay[i](true); } catch { }
                            }
                        }

                        if (selectionApplied && sessionRolledBack)
                        {
                            try { coordinator.RestoreSelection(beforeSelection, publishEvent: false); } catch { }
                        }

                        if (!sessionRolledBack)
                        {
                            Host.MarkDirtyAfterFailedRollback();
                            coordinator.InvalidateWorkspaceSnapshot();
                        }
                        else if (markChangedFired)
                        {
                            Host.RestoreDirtyVersion(beforeDirty, beforeEditVersion);
                        }

                        if (rollbackError is not null)
                        {
                            throw new AggregateException(
                                $"{commitError.Message} (Rollback also failed: {rollbackError.Message})",
                                commitError,
                                rollbackError);
                        }

                        throw;
                    }
                }
                catch (OperationCanceledException)
                {
                    candidateNewSession?.Dispose();
                    throw;
                }
                catch (UnauthorizedAccessException)
                {
                    candidateNewSession?.Dispose();
                    throw;
                }
                catch (ObjectDisposedException)
                {
                    candidateNewSession?.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    candidateNewSession?.Dispose();
                    return new WorkspaceEditResult(false, ex.Message, coordinator.pluginEditRevision);
                }
                finally
                {
                    coordinator.activeEditCommitObserver = null;
                    coordinator.ActiveEditOrigin = null;
                    coordinator.inPluginCommitOrRollback.Value = false;
                    if (pluginTransactionActive)
                        Interlocked.Decrement(ref coordinator.activePluginTransactions);
                    coordinator.inPluginTransaction.Value = false;
                    coordinator.editGate.Release();
                }
            }, cancellationToken);
        }
    }
}
