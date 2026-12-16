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

public sealed partial class EditorProjectWorkspace
{
    private sealed class ScopedWorkspaceService(EditorProjectWorkspace workspace, PluginServiceScope scope) : IWorkspaceService
    {
        private void RequireCapability(string capabilityId)
        {
            if (!scope.GrantedCapabilities.Contains(capabilityId))
                throw new UnauthorizedAccessException($"Plugin '{scope.PluginId}' does not declare capability '{capabilityId}'.");
        }

        public Task<WorkspaceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return workspace.CaptureWorkspaceSnapshotAsync(cancellationToken);
        }

        public Task<ActorMotionSnapshot> GetActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return workspace.CaptureActorMotionAsync(objectId, cancellationToken);
        }

        public Task<SceneTracksSnapshot> GetSceneTracksAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return workspace.CaptureSceneTracksAsync(cancellationToken);
        }

        public async Task SeekAsync(double frame, bool runPhysicsPreRoll = true, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            if (!double.IsFinite(frame) || frame < 0 || frame > uint.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(frame), "Seek frame must be finite and nonnegative.");

            await workspace.ExecuteOnUiOwnerAsync<object?>(async () =>
            {
                await workspace.editGate.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (workspace.HostBridge is { } bridge)
                    {
                        await bridge.SeekAsync(frame, runPhysicsPreRoll, cancellationToken);
                    }
                    else
                    {
                        double targetFrame = Math.Floor(frame);
                        double previousFrame = workspace.headlessCurrentFrame;
                        if (workspace.Session is { } session)
                        {
                            if (!runPhysicsPreRoll && session.RequiresPhysicsPreRoll)
                                session.SeekWithoutPhysicsPreRoll(targetFrame, cancellationToken);
                            else
                                session.Seek(targetFrame, cancellationToken);
                        }
                        double actualFrame = workspace.Session?.CurrentFrame ?? targetFrame;
                        workspace.headlessCurrentFrame = actualFrame;
                        if (Math.Abs(actualFrame - previousFrame) >= 1e-6)
                            workspace.ClearHeadlessSceneDrafts();
                        workspace.PluginService?.EventBus.Publish(new FrameChangedEvent(
                            DateTimeOffset.UtcNow,
                            actualFrame,
                            workspace.Session?.DurationFrames ?? 0,
                            workspace.headlessIsPlaying));
                    }
                    workspace.InvalidateWorkspaceSnapshot();
                    workspace.PluginService?.EventBus.Publish(new PlaybackStateChangedEvent(
                        DateTimeOffset.UtcNow,
                        workspace.HostBridge?.IsPlaying ?? workspace.headlessIsPlaying,
                        workspace.HostBridge?.CurrentFrame ?? workspace.headlessCurrentFrame));
                    return null;
                }
                finally
                {
                    workspace.editGate.Release();
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        public Task<WorkspaceEditResult> EditAsync(
            string undoDescription,
            Func<IWorkspaceTransaction, ValueTask> action,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            ArgumentException.ThrowIfNullOrWhiteSpace(undoDescription);
            ArgumentNullException.ThrowIfNull(action);

            if (workspace.inPluginTransaction.Value)
                throw new InvalidOperationException("Nested EditAsync transactions are not supported.");

            return workspace.ExecuteOnUiOwnerAsync(async () =>
            {
                await workspace.editGate.WaitAsync(cancellationToken);
                SceneProjectSession? candidateNewSession = null;
                bool pluginTransactionActive = false;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    workspace.inPluginTransaction.Value = true;
                    Interlocked.Increment(ref workspace.activePluginTransactions);
                    pluginTransactionActive = true;

                    var tx = new StagedTransaction(workspace, scope, cancellationToken);
                    await action(tx);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!tx.HasAnyMutation)
                        return new WorkspaceEditResult(true, null, workspace.pluginEditRevision);

                    // Pre-commit validation BEFORE mutating Session or creating candidateNewSession (F11-C2)
                    if (!tx.RemoveAllModels && tx.MappingsMutated)
                    {
                        var validationEdit = tx.HasSceneProjectEdits
                            ? tx.GetOrCreateStagedEdit()
                            : null;
                        var objects = validationEdit?.Composition.Objects ?? workspace.Session?.Objects;
                        if (objects is not null)
                        {
                            var styleMap = validationEdit is not null
                                ? (validationEdit.HasSupportedRenderingStyles ? validationEdit.RenderingStyles : SceneRenderingStyles.Default)
                                : (workspace.Session is { HasSupportedRenderingStyles: true } s ? s.RenderingStyles : SceneRenderingStyles.Default);
                            foreach (var obj in objects)
                            {
                                if (!tx.StagedMappings.TryGetValue(obj.Id, out var profile)) continue;
                                var activeStyle = styleMap.ModelOverrides.GetValueOrDefault(obj.Id, styleMap.DefaultStyle);
                                var selectedPreset = workspace.StyleCatalog.FindPreset(activeStyle.StableId);
                                if (selectedPreset.IsAvailable && selectedPreset.Definition is not null)
                                    _ = D3D12MaterialBindingProfileResolver.Resolve(profile, obj.Source, obj.Id, selectedPreset.Definition.PipelineId, workspace.StyleCatalog);
                            }
                        }
                    }

                    var beforeMappings = workspace.SnapshotMappings();
                    var beforeMetadata = workspace.ProjectMetadata;
                    bool beforeGuess = workspace.GuessMaterialRoles;
                    var beforeStyleGlobals = workspace.SnapshotStyleGlobals();
                    var beforePostProcess = workspace.postProcessStack.ToArray();
                    var beforeSky = workspace.skyEnvironment;
                    var beforeSelection = workspace.HostBridge?.CaptureSelection() ?? workspace.headlessSelection;
                    var beforeHeadlessDrafts = workspace.OpenedPoseDrafts;
                    var beforeHeadlessCam = workspace.headlessCameraDraft;
                    var beforeHeadlessLight = workspace.headlessMainLightDraft;
                    var beforeHeadlessShadow = workspace.headlessSelfShadowDraft;
                    var preparedHostDraftApplies = tx.HostDraftActions.Count > 0
                        ? tx.PrepareHostDraftApplies()
                        : null;
                    bool beforeDirty;
                    long beforeEditVersion;
                    lock (workspace.dirtySync)
                    {
                        beforeDirty = workspace.IsDirty;
                        beforeEditVersion = workspace.editVersion;
                    }

                    bool sessionWasNull = workspace.Session is null;
                    bool isLightingOnlySessionEdit = !sessionWasNull && tx.IsPureLightingSessionEdit;
                    bool preservePoseDrafts = (!sessionWasNull || !tx.HasSceneProjectEdits)
                        && !tx.RemoveAllModels
                        && !tx.HasNonLightingSessionOrAnimationEdits;
                    bool preserveRenderBinding = preservePoseDrafts
                        && !tx.MappingsMutated
                        && !tx.StyleChanged
                        && ReferenceEquals(workspace.RenderEngine, EditorModernRenderEngine.Instance);
                    IEditorProjectMetadata? nextMetadata = beforeMetadata;
                    SceneProjectSession? nextSession = workspace.Session;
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
                            workspace.PhysicsProviderFactory(),
                            edit.Settings,
                            edit.OutsideParents,
                            sceneMotion,
                            edit.Media,
                            workspace.HostBridge?.CurrentFrame ?? workspace.headlessCurrentFrame,
                            cancellationToken,
                            edit.PmmControls,
                            edit.Accessories);
                        if (ReferenceEquals(workspace.RenderEngine, EditorModernRenderEngine.Instance))
                            candidateNewSession.DeferVertexSkinningToRenderer = true;
                        if (edit.HasSupportedRenderingStyles)
                            candidateNewSession.EditRenderingStyles(s =>
                            {
                                s.DefaultStyle = edit.RenderingStyles.DefaultStyle;
                                s.ModelOverrides.Clear();
                                foreach (var kv in edit.RenderingStyles.ModelOverrides)
                                    s.ModelOverrides[kv.Key] = kv.Value;
                            }, cancellationToken);
                        nextMetadata = workspace.PrepareInitialModelMetadata(candidateNewSession);
                        nextSession = candidateNewSession;
                    }
                    else if (!sessionWasNull && tx.HasSceneProjectEdits)
                    {
                        sessionRollbackToken = workspace.Session!.CaptureEditRollbackToken();
                        workspace.Session!.Edit(liveEdit =>
                        {
                            tx.ApplyToLiveEdit(liveEdit);
                            nextMetadata = workspace.PrepareObjectEditMetadata(liveEdit);
                        }, cancellationToken);
                        sessionEdited = true;
                    }

                    var beforeSession = workspace.Session;
                    var beforeRedoSnapshot = workspace.redo.ToArray();
                    bool standaloneAdded = false;
                    bool liveFieldsMutated = false;
                    bool historyRecorded = false;
                    bool markChangedFired = false;
                    bool selectionApplied = false;
                    var executedDraftReplay = new List<Action<bool>>(tx.HostDraftActions.Count);
                    SelectionSnapshot? afterSelection = null;
                    Action<bool>? poseDraftHistory = null;

                    workspace.inPluginCommitOrRollback.Value = true;
                    try
                    {
                        if (candidateNewSession is not null)
                        {
                            workspace.standaloneSessions.Add(candidateNewSession);
                            standaloneAdded = true;
                            candidateNewSession = null;
                        }

                        liveFieldsMutated = true;
                        workspace.Session = nextSession;
                        workspace.ProjectMetadata = nextMetadata;
                        workspace.RestoreMappings(tx.StagedMappings);
                        workspace.GuessMaterialRoles = tx.StagedGuessMaterialRoles;
                        workspace.SetPluginRenderingState(tx.StagedStyleGlobals, tx.StagedPostProcess, tx.StagedSky);

                        if (tx.HeadlessDraftsMutated)
                        {
                            var afterHeadlessDrafts = tx.StagedHeadlessDrafts;
                            workspace.OpenedPoseDrafts = afterHeadlessDrafts;
                            poseDraftHistory = undoing => workspace.OpenedPoseDrafts = undoing ? beforeHeadlessDrafts : afterHeadlessDrafts;
                        }

                        if (workspace.HostBridge is null)
                        {
                            if (tx.CameraDraftOverrideSet)
                                workspace.headlessCameraDraft = tx.StagedCameraDraftOverride;
                            if (tx.MainLightDraftOverrideSet)
                                workspace.headlessMainLightDraft = tx.StagedMainLightDraftOverride;
                            if (tx.SelfShadowDraftOverrideSet)
                                workspace.headlessSelfShadowDraft = tx.StagedSelfShadowDraftOverride;
                            if (tx.RemoveAllModels)
                            {
                                if (!tx.CameraDraftOverrideSet) workspace.headlessCameraDraft = null;
                                if (!tx.MainLightDraftOverrideSet) workspace.headlessMainLightDraft = null;
                                if (!tx.SelfShadowDraftOverrideSet) workspace.headlessSelfShadowDraft = null;
                            }
                        }

                        var afterHeadlessCam = workspace.headlessCameraDraft;
                        var afterHeadlessLight = workspace.headlessMainLightDraft;
                        var afterHeadlessShadow = workspace.headlessSelfShadowDraft;
                        bool headlessSceneDraftsChanged = workspace.HostBridge is null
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
                                    workspace.headlessCameraDraft = undoing ? beforeHeadlessCam : afterHeadlessCam;
                                    workspace.headlessMainLightDraft = undoing ? beforeHeadlessLight : afterHeadlessLight;
                                    workspace.headlessSelfShadowDraft = undoing ? beforeHeadlessShadow : afterHeadlessShadow;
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
                            extraUndo = () => workspace.RestoreSelection(beforeSelection, publishEvent: true);
                            extraRedo = () => workspace.RestoreSelection(afterSelection ?? tx.StagedSelection, publishEvent: true);
                        }

                        if (preparedHostDraftApplies is { Count: > 0 })
                            tx.CommitPreparedHostDraftActions(preparedHostDraftApplies, executedDraftReplay);

                        workspace.RecordHistory(new HistoryStep(
                            beforeSession,
                            nextSession,
                            sessionEdited,
                            beforeMappings,
                            workspace.SnapshotMappings(),
                            beforeMetadata,
                            nextMetadata,
                            PreservePoseDrafts: preservePoseDrafts,
                            PreserveRenderBinding: preserveRenderBinding,
                            GuessMaterialRolesChange: beforeGuess == workspace.GuessMaterialRoles ? null : (beforeGuess, workspace.GuessMaterialRoles),
                            PoseDraftHistory: poseDraftHistory,
                            BeforeStyleGlobals: beforeStyleGlobals,
                            AfterStyleGlobals: workspace.SnapshotStyleGlobals(),
                            BeforePostProcessStack: beforePostProcess,
                            AfterPostProcessStack: workspace.postProcessStack.ToArray(),
                            BeforeSkyEnvironment: beforeSky,
                            AfterSkyEnvironment: workspace.skyEnvironment,
                            UndoDescription: undoDescription,
                            ExtraUndo: extraUndo,
                            ExtraRedo: extraRedo,
                            PostRefreshDraftHistory: postRefreshDraftHistory));
                        historyRecorded = true;

                        workspace.pluginEditRevision++;
                        markChangedFired = true;
                        workspace.MarkChanged(
                            preservePoseDrafts: preservePoseDrafts,
                            preserveRenderBinding: preserveRenderBinding,
                            suppressSelectionEvent: true);

                        if (tx.PendingSelectionUpdate is { } selUpdate)
                        {
                            selectionApplied = true;
                            if (workspace.HostBridge is { } bridge)
                                bridge.ApplySelection(selUpdate, publishEvent: false);
                            else
                                workspace.headlessSelection = tx.StagedSelection;
                            afterSelection = workspace.HostBridge?.CaptureSelection() ?? workspace.headlessSelection;
                        }

                        if (tx.StyleChanged)
                            workspace.StartShaderPrewarm();

                        bool selectionMutated = tx.PendingSelectionUpdate is not null
                            || (workspace.HostBridge is { } hostBridge
                                && !SelectionSnapshotsEqual(beforeSelection, hostBridge.CaptureSelection()));

                        workspace.PublishPluginEditEvents(
                            workspace.DocumentId,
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

                        return new WorkspaceEditResult(true, null, workspace.pluginEditRevision);
                    }
                    catch (Exception commitError)
                    {
                        Exception? rollbackError = null;
                        if (sessionEdited)
                        {
                            try { beforeSession!.RollbackLastEdit(sessionRollbackToken!, CancellationToken.None); }
                            catch (Exception rbEx) { rollbackError = rbEx; }
                        }
                        bool sessionRolledBack = !sessionEdited || rollbackError is null;

                        if (historyRecorded && sessionRolledBack)
                        {
                            workspace.pluginEditRevision--;
                            if (workspace.undo.Count > 0) workspace.undo.Pop();
                            workspace.redo.Clear();
                            for (int i = beforeRedoSnapshot.Length - 1; i >= 0; i--)
                                workspace.redo.Push(beforeRedoSnapshot[i]);
                        }
                        if (liveFieldsMutated && sessionRolledBack)
                        {
                            workspace.Session = beforeSession;
                            workspace.ProjectMetadata = beforeMetadata;
                            workspace.RestoreMappings(beforeMappings);
                            workspace.GuessMaterialRoles = beforeGuess;
                            workspace.SetPluginRenderingState(beforeStyleGlobals, beforePostProcess, beforeSky);
                            workspace.OpenedPoseDrafts = beforeHeadlessDrafts;
                            workspace.headlessCameraDraft = beforeHeadlessCam;
                            workspace.headlessMainLightDraft = beforeHeadlessLight;
                            workspace.headlessSelfShadowDraft = beforeHeadlessShadow;
                        }
                        if (standaloneAdded && nextSession is not null)
                        {
                            workspace.standaloneSessions.Remove(nextSession);
                            try { nextSession.Dispose(); } catch { }
                        }
                        if (markChangedFired || !sessionRolledBack)
                        {
                            if (!sessionRolledBack && !historyRecorded)
                            {
                                workspace.RecordHistory(new HistoryStep(
                                    beforeSession,
                                    nextSession,
                                    sessionEdited,
                                    beforeMappings,
                                    workspace.SnapshotMappings(),
                                    beforeMetadata,
                                    nextMetadata,
                                    PreservePoseDrafts: preservePoseDrafts,
                                    PreserveRenderBinding: preserveRenderBinding,
                                    GuessMaterialRolesChange: beforeGuess == workspace.GuessMaterialRoles ? null : (beforeGuess, workspace.GuessMaterialRoles),
                                    PoseDraftHistory: poseDraftHistory,
                                    BeforeStyleGlobals: beforeStyleGlobals,
                                    AfterStyleGlobals: workspace.SnapshotStyleGlobals(),
                                    BeforePostProcessStack: beforePostProcess,
                                    AfterPostProcessStack: workspace.postProcessStack.ToArray(),
                                    BeforeSkyEnvironment: beforeSky,
                                    AfterSkyEnvironment: workspace.skyEnvironment,
                                    UndoDescription: undoDescription));
                            }
                            try
                            {
                                workspace.MarkChanged(
                                    preservePoseDrafts: preservePoseDrafts,
                                    preserveRenderBinding: preserveRenderBinding,
                                    suppressSelectionEvent: true);
                            }
                            catch { }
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
                            try { workspace.RestoreSelection(beforeSelection, publishEvent: false); } catch { }
                        }
                        if (!sessionRolledBack)
                        {
                            lock (workspace.dirtySync)
                            {
                                workspace.IsDirty = true;
                                workspace.editVersion++;
                            }
                            workspace.InvalidateWorkspaceSnapshot();
                        }
                        else if (markChangedFired)
                        {
                            lock (workspace.dirtySync)
                            {
                                workspace.IsDirty = beforeDirty;
                                workspace.editVersion = beforeEditVersion;
                            }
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
                    return new WorkspaceEditResult(false, ex.Message, workspace.pluginEditRevision);
                }
                finally
                {
                    workspace.inPluginCommitOrRollback.Value = false;
                    if (pluginTransactionActive)
                        Interlocked.Decrement(ref workspace.activePluginTransactions);
                    workspace.inPluginTransaction.Value = false;
                    workspace.editGate.Release();
                }
            }, cancellationToken);
        }
    }
}
