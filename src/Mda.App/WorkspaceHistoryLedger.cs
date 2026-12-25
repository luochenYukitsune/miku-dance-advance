// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

/// <summary>
/// Minimal internal host contract bridging <see cref="WorkspaceHistoryLedger"/>
/// with <see cref="EditorProjectWorkspace"/> so replay phases execute in one place
/// without exposing private workspace fields or history stack internals.
/// </summary>
internal interface IWorkspaceHistoryHost
{
    void RequireNoActivePluginTransaction();
    bool TryReplaySessionEdit(SceneProjectSession session, bool undoing);
    SceneProjectSession? Session { set; }
    IEditorProjectMetadata? ProjectMetadata { set; }
    bool GuessMaterialRoles { set; }
    void RestoreMappings(Dictionary<Guid, D3D12MaterialBindingProfile> values);
    void RestoreStyleGlobals(IReadOnlyDictionary<string, StyleMaterialBindingData> values);
    void RestorePostProcessStack(IReadOnlyList<PostProcessEntryConfig> entries);
    void RestoreSkyEnvironment(SkyEnvironmentConfig config);
    void MarkChanged(bool preservePoseDrafts, bool preserveRenderBinding, bool suppressSelectionEvent);
    void NotifyNumberHistoryChanged();
    void PublishSceneChanged(bool undoing);
}

/// <summary>
/// Before/after delta for plugin-owned Modern rendering slots.
/// Each populated slot restores independently and increments the host's plugin render revision once.
/// </summary>
internal sealed record WorkspaceRenderPluginDelta(
    Dictionary<string, StyleMaterialBindingData>? BeforeStyleGlobals = null,
    Dictionary<string, StyleMaterialBindingData>? AfterStyleGlobals = null,
    IReadOnlyList<PostProcessEntryConfig>? BeforePostProcessStack = null,
    IReadOnlyList<PostProcessEntryConfig>? AfterPostProcessStack = null,
    SkyEnvironmentConfig? BeforeSkyEnvironment = null,
    SkyEnvironmentConfig? AfterSkyEnvironment = null)
{
    internal static WorkspaceRenderPluginDelta ForStyleGlobals(
        Dictionary<string, StyleMaterialBindingData> before,
        Dictionary<string, StyleMaterialBindingData> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return new(BeforeStyleGlobals: before, AfterStyleGlobals: after);
    }

    internal static WorkspaceRenderPluginDelta ForPostProcessStack(
        IReadOnlyList<PostProcessEntryConfig> before,
        IReadOnlyList<PostProcessEntryConfig> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return new(BeforePostProcessStack: before, AfterPostProcessStack: after);
    }

    internal static WorkspaceRenderPluginDelta ForSkyEnvironment(
        SkyEnvironmentConfig before,
        SkyEnvironmentConfig after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        return new(BeforeSkyEnvironment: before, AfterSkyEnvironment: after);
    }

    internal bool HasAnySlot =>
        BeforeStyleGlobals is not null || AfterStyleGlobals is not null
        || BeforePostProcessStack is not null || AfterPostProcessStack is not null
        || BeforeSkyEnvironment is not null || AfterSkyEnvironment is not null;

    internal void Replay(IWorkspaceHistoryHost host, bool undoing)
    {
        if ((undoing ? BeforeStyleGlobals : AfterStyleGlobals) is { } styleGlobals)
            host.RestoreStyleGlobals(styleGlobals);
        if ((undoing ? BeforePostProcessStack : AfterPostProcessStack) is { } postStack)
            host.RestorePostProcessStack(postStack);
        if ((undoing ? BeforeSkyEnvironment : AfterSkyEnvironment) is { } skyEnv)
            host.RestoreSkyEnvironment(skyEnv);
    }
}

/// <summary>
/// Before/after workspace document state captured for a composite plugin transaction history step.
/// </summary>
internal sealed record WorkspaceSessionStateDelta
{
    internal WorkspaceSessionStateDelta(
        SceneProjectSession? beforeSession,
        SceneProjectSession? afterSession,
        bool sessionEdit,
        Dictionary<Guid, D3D12MaterialBindingProfile> beforeMappings,
        Dictionary<Guid, D3D12MaterialBindingProfile> afterMappings,
        IEditorProjectMetadata? beforeMetadata,
        IEditorProjectMetadata? afterMetadata,
        (bool Before, bool After)? guessMaterialRolesChange = null)
    {
        ArgumentNullException.ThrowIfNull(beforeMappings);
        ArgumentNullException.ThrowIfNull(afterMappings);
        BeforeSession = beforeSession;
        AfterSession = afterSession;
        SessionEdit = sessionEdit;
        BeforeMappings = beforeMappings;
        AfterMappings = afterMappings;
        BeforeMetadata = beforeMetadata;
        AfterMetadata = afterMetadata;
        GuessMaterialRolesChange = guessMaterialRolesChange;
    }

    internal SceneProjectSession? BeforeSession { get; }
    internal SceneProjectSession? AfterSession { get; }
    internal bool SessionEdit { get; }
    internal Dictionary<Guid, D3D12MaterialBindingProfile> BeforeMappings { get; }
    internal Dictionary<Guid, D3D12MaterialBindingProfile> AfterMappings { get; }
    internal IEditorProjectMetadata? BeforeMetadata { get; }
    internal IEditorProjectMetadata? AfterMetadata { get; }
    internal (bool Before, bool After)? GuessMaterialRolesChange { get; }
}

/// <summary>
/// Optional replay lifecycle hooks surrounding <see cref="IWorkspaceHistoryHost.MarkChanged"/>.
/// </summary>
internal sealed record WorkspaceHistoryLifecycleHooks(
    Action<bool>? BeforeMarkChanged = null,
    Action<bool>? AfterMarkChanged = null,
    Action? AfterRefreshUndo = null,
    Action? AfterRefreshRedo = null);

/// <summary>
/// Closed abstract base class for all undo/redo entries managed by <see cref="WorkspaceHistoryLedger"/>.
/// </summary>
internal abstract class WorkspaceHistoryEntry
{
    private static long nextEntryId;

    private protected WorkspaceHistoryEntry(string? undoDescription = null)
    {
        EntryId = Interlocked.Increment(ref nextEntryId);
        UndoDescription = undoDescription;
    }

    internal long EntryId { get; }
    internal string? CommandName { get; set; }
    internal bool ReplacedKey { get; set; }
    internal bool RegisteredKey { get; set; }
    internal string? UndoDescription { get; }

    private protected virtual bool PreservePoseDrafts => false;
    private protected virtual bool PreserveRenderBinding => false;
    private protected virtual bool SuppressSelectionEvent => false;
    private protected virtual bool ShouldPublishSceneChanged => false;

    private protected virtual bool TryReplaySessionBeforePop(IWorkspaceHistoryHost host, bool undoing) => true;
    private protected virtual void ApplyWorkspaceState(IWorkspaceHistoryHost host, bool undoing) { }
    private protected virtual void ApplyRenderPluginState(IWorkspaceHistoryHost host, bool undoing) { }
    private protected virtual void InvokeBeforeMarkChanged(bool undoing) { }
    private protected virtual void InvokeAfterMarkChanged(bool undoing) { }
    private protected virtual void InvokeAfterRefresh(bool undoing) { }

    internal bool ReplayBeforePop(IWorkspaceHistoryHost host, bool undoing)
        => TryReplaySessionBeforePop(host, undoing);

    internal void ReplayAfterPop(IWorkspaceHistoryHost host, bool undoing)
    {
        ApplyWorkspaceState(host, undoing);
        ApplyRenderPluginState(host, undoing);
        InvokeBeforeMarkChanged(undoing);
        host.MarkChanged(PreservePoseDrafts, PreserveRenderBinding, SuppressSelectionEvent);
        InvokeAfterMarkChanged(undoing);
        InvokeAfterRefresh(undoing);
        if (ShouldPublishSceneChanged)
            host.PublishSceneChanged(undoing);
    }
}

/// <summary>
/// Transient numeric menu/draft edit that replays in-place without mutating session state,
/// firing <see cref="IWorkspaceHistoryHost.MarkChanged"/>, or publishing scene events.
/// </summary>
internal sealed class NumberEditStep : WorkspaceHistoryEntry
{
    internal NumberEditStep(EditorNumberHistory edit, string? undoDescription = null)
        : base(undoDescription)
    {
        ArgumentNullException.ThrowIfNull(edit);
        Edit = edit;
    }

    internal EditorNumberHistory Edit { get; }
}

/// <summary>
/// Pure plugin rendering state edit (style globals, post-process stack, or sky environment)
/// that preserves pose drafts and render bindings.
/// </summary>
internal sealed class RenderPluginStep : WorkspaceHistoryEntry
{
    internal RenderPluginStep(
        WorkspaceRenderPluginDelta delta,
        bool publishSceneChanged,
        string? undoDescription = null)
        : base(undoDescription)
    {
        ArgumentNullException.ThrowIfNull(delta);
        if (!delta.HasAnySlot)
            throw new ArgumentException("A render-plugin history step requires at least one render state delta.", nameof(delta));
        Delta = delta;
        PublishSceneChanged = publishSceneChanged;
    }

    internal WorkspaceRenderPluginDelta Delta { get; }
    internal bool PublishSceneChanged { get; }

    internal static RenderPluginStep ForStyleGlobals(
        Dictionary<string, StyleMaterialBindingData> before,
        Dictionary<string, StyleMaterialBindingData> after,
        bool publishSceneChanged,
        string? undoDescription = null)
        => new(WorkspaceRenderPluginDelta.ForStyleGlobals(before, after), publishSceneChanged, undoDescription);

    internal static RenderPluginStep ForPostProcessStack(
        IReadOnlyList<PostProcessEntryConfig> before,
        IReadOnlyList<PostProcessEntryConfig> after,
        bool publishSceneChanged,
        string? undoDescription = null)
        => new(WorkspaceRenderPluginDelta.ForPostProcessStack(before, after), publishSceneChanged, undoDescription);

    internal static RenderPluginStep ForSkyEnvironment(
        SkyEnvironmentConfig before,
        SkyEnvironmentConfig after,
        bool publishSceneChanged,
        string? undoDescription = null)
        => new(WorkspaceRenderPluginDelta.ForSkyEnvironment(before, after), publishSceneChanged, undoDescription);

    private protected override bool PreservePoseDrafts => true;
    private protected override bool PreserveRenderBinding => true;
    private protected override bool ShouldPublishSceneChanged => PublishSceneChanged;

    private protected override void ApplyRenderPluginState(IWorkspaceHistoryHost host, bool undoing)
        => Delta.Replay(host, undoing);
}

/// <summary>
/// In-session edit backed by <see cref="SceneProjectSession.Undo"/> / <see cref="SceneProjectSession.Redo"/>
/// along with its synchronized mappings, project metadata, and optional draft hooks.
/// </summary>
internal sealed class SessionStep : WorkspaceHistoryEntry
{
    internal SessionStep(
        SceneProjectSession session,
        Dictionary<Guid, D3D12MaterialBindingProfile> beforeMappings,
        Dictionary<Guid, D3D12MaterialBindingProfile> afterMappings,
        IEditorProjectMetadata? beforeMetadata,
        IEditorProjectMetadata? afterMetadata,
        bool preservePoseDrafts = false,
        bool preserveRenderBinding = false,
        Action<bool>? beforeMarkChanged = null,
        Action<bool>? afterMarkChanged = null,
        string? undoDescription = null)
        : base(undoDescription)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(beforeMappings);
        ArgumentNullException.ThrowIfNull(afterMappings);
        Session = session;
        BeforeMappings = beforeMappings;
        AfterMappings = afterMappings;
        BeforeMetadata = beforeMetadata;
        AfterMetadata = afterMetadata;
        preservePoseDraftsFlag = preservePoseDrafts;
        preserveRenderBindingFlag = preserveRenderBinding;
        BeforeMarkChanged = beforeMarkChanged;
        AfterMarkChanged = afterMarkChanged;
    }

    private readonly bool preservePoseDraftsFlag;
    private readonly bool preserveRenderBindingFlag;

    internal SceneProjectSession Session { get; }
    internal Dictionary<Guid, D3D12MaterialBindingProfile> BeforeMappings { get; }
    internal Dictionary<Guid, D3D12MaterialBindingProfile> AfterMappings { get; }
    internal IEditorProjectMetadata? BeforeMetadata { get; }
    internal IEditorProjectMetadata? AfterMetadata { get; }
    internal Action<bool>? BeforeMarkChanged { get; }
    internal Action<bool>? AfterMarkChanged { get; }

    private protected override bool PreservePoseDrafts => preservePoseDraftsFlag;
    private protected override bool PreserveRenderBinding => preserveRenderBindingFlag;
    private protected override bool ShouldPublishSceneChanged => true;

    private protected override bool TryReplaySessionBeforePop(IWorkspaceHistoryHost host, bool undoing)
        => host.TryReplaySessionEdit(Session, undoing);

    private protected override void ApplyWorkspaceState(IWorkspaceHistoryHost host, bool undoing)
    {
        host.Session = Session;
        host.ProjectMetadata = undoing ? BeforeMetadata : AfterMetadata;
        host.RestoreMappings(undoing ? BeforeMappings : AfterMappings);
    }

    private protected override void InvokeBeforeMarkChanged(bool undoing)
        => BeforeMarkChanged?.Invoke(undoing);

    private protected override void InvokeAfterMarkChanged(bool undoing)
        => AfterMarkChanged?.Invoke(undoing);
}

/// <summary>
/// Workspace-owned state edit within an active session (such as material role guessing
/// or Classic effect metadata assignments) that does not push onto <see cref="SceneProjectSession"/> undo history.
/// </summary>
internal sealed class WorkspaceStateStep : WorkspaceHistoryEntry
{
    internal WorkspaceStateStep(
        SceneProjectSession session,
        Dictionary<Guid, D3D12MaterialBindingProfile> beforeMappings,
        Dictionary<Guid, D3D12MaterialBindingProfile> afterMappings,
        IEditorProjectMetadata? beforeMetadata,
        IEditorProjectMetadata? afterMetadata,
        bool preservePoseDrafts = false,
        bool preserveRenderBinding = false,
        (bool Before, bool After)? guessMaterialRolesChange = null,
        string? undoDescription = null)
        : base(undoDescription)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(beforeMappings);
        ArgumentNullException.ThrowIfNull(afterMappings);
        Session = session;
        BeforeMappings = beforeMappings;
        AfterMappings = afterMappings;
        BeforeMetadata = beforeMetadata;
        AfterMetadata = afterMetadata;
        preservePoseDraftsFlag = preservePoseDrafts;
        preserveRenderBindingFlag = preserveRenderBinding;
        GuessMaterialRolesChange = guessMaterialRolesChange;
    }

    private readonly bool preservePoseDraftsFlag;
    private readonly bool preserveRenderBindingFlag;

    internal SceneProjectSession Session { get; }
    internal Dictionary<Guid, D3D12MaterialBindingProfile> BeforeMappings { get; }
    internal Dictionary<Guid, D3D12MaterialBindingProfile> AfterMappings { get; }
    internal IEditorProjectMetadata? BeforeMetadata { get; }
    internal IEditorProjectMetadata? AfterMetadata { get; }
    internal (bool Before, bool After)? GuessMaterialRolesChange { get; }

    private protected override bool PreservePoseDrafts => preservePoseDraftsFlag;
    private protected override bool PreserveRenderBinding => preserveRenderBindingFlag;
    private protected override bool ShouldPublishSceneChanged => true;

    private protected override void ApplyWorkspaceState(IWorkspaceHistoryHost host, bool undoing)
    {
        host.Session = Session;
        host.ProjectMetadata = undoing ? BeforeMetadata : AfterMetadata;
        if (GuessMaterialRolesChange is { } change)
            host.GuessMaterialRoles = undoing ? change.Before : change.After;
        host.RestoreMappings(undoing ? BeforeMappings : AfterMappings);
    }
}

/// <summary>
/// Transition between an empty workspace (<c>Session == null</c>) and a populated standalone session
/// (adding the first model or removing the last model).
/// </summary>
internal sealed class EmptySceneTransitionStep : WorkspaceHistoryEntry
{
    internal EmptySceneTransitionStep(
        SceneProjectSession? beforeSession,
        SceneProjectSession? afterSession,
        Dictionary<Guid, D3D12MaterialBindingProfile> beforeMappings,
        Dictionary<Guid, D3D12MaterialBindingProfile> afterMappings,
        IEditorProjectMetadata? beforeMetadata,
        IEditorProjectMetadata? afterMetadata,
        (bool Before, bool After)? guessMaterialRolesChange = null,
        Action<bool>? beforeMarkChanged = null,
        Action<bool>? afterMarkChanged = null,
        string? undoDescription = null)
        : base(undoDescription)
    {
        if ((beforeSession is null) == (afterSession is null))
            throw new ArgumentException("An empty-scene transition requires exactly one null session and one non-null session.");
        ArgumentNullException.ThrowIfNull(beforeMappings);
        ArgumentNullException.ThrowIfNull(afterMappings);
        BeforeSession = beforeSession;
        AfterSession = afterSession;
        BeforeMappings = beforeMappings;
        AfterMappings = afterMappings;
        BeforeMetadata = beforeMetadata;
        AfterMetadata = afterMetadata;
        GuessMaterialRolesChange = guessMaterialRolesChange;
        BeforeMarkChanged = beforeMarkChanged;
        AfterMarkChanged = afterMarkChanged;
    }

    internal SceneProjectSession? BeforeSession { get; }
    internal SceneProjectSession? AfterSession { get; }
    internal Dictionary<Guid, D3D12MaterialBindingProfile> BeforeMappings { get; }
    internal Dictionary<Guid, D3D12MaterialBindingProfile> AfterMappings { get; }
    internal IEditorProjectMetadata? BeforeMetadata { get; }
    internal IEditorProjectMetadata? AfterMetadata { get; }
    internal (bool Before, bool After)? GuessMaterialRolesChange { get; }
    internal Action<bool>? BeforeMarkChanged { get; }
    internal Action<bool>? AfterMarkChanged { get; }

    private protected override bool ShouldPublishSceneChanged => true;

    private protected override void ApplyWorkspaceState(IWorkspaceHistoryHost host, bool undoing)
    {
        host.Session = undoing ? BeforeSession : AfterSession;
        host.ProjectMetadata = undoing ? BeforeMetadata : AfterMetadata;
        if (GuessMaterialRolesChange is { } change)
            host.GuessMaterialRoles = undoing ? change.Before : change.After;
        host.RestoreMappings(undoing ? BeforeMappings : AfterMappings);
    }

    private protected override void InvokeBeforeMarkChanged(bool undoing)
        => BeforeMarkChanged?.Invoke(undoing);

    private protected override void InvokeAfterMarkChanged(bool undoing)
        => AfterMarkChanged?.Invoke(undoing);
}

/// <summary>
/// Composite undo/redo entry committed by <see cref="WorkspacePluginTransactionCoordinator"/>.
/// Encapsulates session transitions/edits, plugin render deltas, and post-refresh selection/draft hooks.
/// </summary>
internal sealed class PluginTransactionStep : WorkspaceHistoryEntry
{
    internal PluginTransactionStep(
        WorkspaceSessionStateDelta state,
        WorkspaceRenderPluginDelta? renderPlugin = null,
        bool preservePoseDrafts = false,
        bool preserveRenderBinding = false,
        WorkspaceHistoryLifecycleHooks? hooks = null,
        string? undoDescription = null)
        : base(undoDescription)
    {
        ArgumentNullException.ThrowIfNull(state);
        State = state;
        RenderPlugin = renderPlugin;
        preservePoseDraftsFlag = preservePoseDrafts;
        preserveRenderBindingFlag = preserveRenderBinding;
        Hooks = hooks;
    }

    private readonly bool preservePoseDraftsFlag;
    private readonly bool preserveRenderBindingFlag;

    internal WorkspaceSessionStateDelta State { get; }
    internal WorkspaceRenderPluginDelta? RenderPlugin { get; }
    internal WorkspaceHistoryLifecycleHooks? Hooks { get; }

    private protected override bool PreservePoseDrafts => preservePoseDraftsFlag;
    private protected override bool PreserveRenderBinding => preserveRenderBindingFlag;
    private protected override bool SuppressSelectionEvent => Hooks?.AfterRefreshUndo is not null;
    private protected override bool ShouldPublishSceneChanged => State.BeforeSession is not null || State.AfterSession is not null;

    private protected override bool TryReplaySessionBeforePop(IWorkspaceHistoryHost host, bool undoing)
        => !State.SessionEdit || (State.AfterSession is not null && host.TryReplaySessionEdit(State.AfterSession, undoing));

    private protected override void ApplyWorkspaceState(IWorkspaceHistoryHost host, bool undoing)
    {
        host.Session = undoing ? State.BeforeSession : State.AfterSession;
        host.ProjectMetadata = undoing ? State.BeforeMetadata : State.AfterMetadata;
        if (State.GuessMaterialRolesChange is { } change)
            host.GuessMaterialRoles = undoing ? change.Before : change.After;
        host.RestoreMappings(undoing ? State.BeforeMappings : State.AfterMappings);
    }

    private protected override void ApplyRenderPluginState(IWorkspaceHistoryHost host, bool undoing)
        => RenderPlugin?.Replay(host, undoing);

    private protected override void InvokeBeforeMarkChanged(bool undoing)
        => Hooks?.BeforeMarkChanged?.Invoke(undoing);

    private protected override void InvokeAfterMarkChanged(bool undoing)
        => Hooks?.AfterMarkChanged?.Invoke(undoing);

    private protected override void InvokeAfterRefresh(bool undoing)
    {
        if (undoing)
            Hooks?.AfterRefreshUndo?.Invoke();
        else
            Hooks?.AfterRefreshRedo?.Invoke();
    }
}

/// <summary>
/// Opaque checkpoint capturing redo-stack state and undo depth before a plugin transaction records history,
/// allowing exact stack restoration if commit fails after recording.
/// </summary>
internal sealed class WorkspaceHistoryCheckpoint
{
    internal WorkspaceHistoryCheckpoint(
        WorkspaceHistoryLedger owner,
        int undoDepth,
        WorkspaceHistoryEntry[] redoSnapshot)
    {
        Owner = owner;
        UndoDepth = undoDepth;
        RedoSnapshot = redoSnapshot;
    }

    internal WorkspaceHistoryLedger Owner { get; }
    internal int UndoDepth { get; }
    internal WorkspaceHistoryEntry[] RedoSnapshot { get; }
}

/// <summary>
/// Single-owner undo/redo history ledger for <see cref="EditorProjectWorkspace"/>.
/// Enforces the 12-phase replay sequence across all closed <see cref="WorkspaceHistoryEntry"/> subtypes.
/// </summary>
internal sealed class WorkspaceHistoryLedger
{
    private readonly IWorkspaceHistoryHost host;
    private readonly Stack<WorkspaceHistoryEntry> undo = [];
    private readonly Stack<WorkspaceHistoryEntry> redo = [];
    private long version;

    internal WorkspaceHistoryLedger(IWorkspaceHistoryHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        this.host = host;
    }

    internal bool CanUndo => undo.Any(static step => step is not NumberEditStep numberStep || numberStep.Edit.CanReplay(true));
    internal bool CanRedo => redo.Any(static step => step is not NumberEditStep numberStep || numberStep.Edit.CanReplay(false));
    internal bool HasNumberHistory => (undo.TryPeek(out var previous) && previous is NumberEditStep)
        || (redo.TryPeek(out var next) && next is NumberEditStep);
    internal int UndoCount => undo.Count;
    internal int RedoCount => redo.Count;
    internal long Version => version;
    internal WorkspaceHistoryEntry? Peek(bool undoing) => (undoing ? undo : redo).TryPeek(out var entry) ? entry : null;
    internal long TopUndoEntryId => Peek(true)?.EntryId ?? 0;
    internal long TopRedoEntryId => Peek(false)?.EntryId ?? 0;

    internal void Record(WorkspaceHistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        undo.Push(entry);
        redo.Clear();
        version++;
    }

    internal WorkspaceHistoryCheckpoint CaptureCheckpoint()
        => new(this, undo.Count, redo.ToArray());

    internal void Rollback(WorkspaceHistoryCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (!ReferenceEquals(checkpoint.Owner, this))
            throw new InvalidOperationException("The history checkpoint belongs to another workspace history ledger.");

        while (undo.Count > checkpoint.UndoDepth)
            undo.Pop();

        redo.Clear();
        var beforeRedoSnapshot = checkpoint.RedoSnapshot;
        for (int i = beforeRedoSnapshot.Length - 1; i >= 0; i--)
            redo.Push(beforeRedoSnapshot[i]);
        version++;
    }

    internal bool Undo() => Replay(undo, redo, undoing: true);
    internal bool Redo() => Replay(redo, undo, undoing: false);

    internal void Clear()
    {
        undo.Clear();
        redo.Clear();
        version++;
    }

    private bool Replay(Stack<WorkspaceHistoryEntry> from, Stack<WorkspaceHistoryEntry> to, bool undoing)
    {
        // Phase 1: Synchronous mutation guard during active asynchronous plugin EditAsync transactions.
        host.RequireNoActivePluginTransaction();

        // Phase 2: Prune obsolete numeric draft entries from the top of the source stack.
        // A scene seek can discard its transient draft. Never replay that old field into the new frame.
        while (from.TryPeek(out var obsolete) && obsolete is NumberEditStep numberEdit && !numberEdit.Edit.CanReplay(undoing))
        {
            from.Pop();
            version++;
        }

        // Phase 3: Peek the top replayable entry.
        if (!from.TryPeek(out var entry))
            return false;

        // Phase 4: For session-backed steps, replay SceneProjectSession.Undo/Redo BEFORE popping
        // so a failed session replay leaves workspace undo/redo stacks untouched.
        if (!entry.ReplayBeforePop(host, undoing))
            return false;

        // Phase 5: Commit stack transition.
        from.Pop();
        to.Push(entry);
        version++;

        // Phase 6: Numeric draft edits replay in-place and notify without triggering MarkChanged or SceneChangedEvent.
        if (entry is NumberEditStep numberStep)
        {
            numberStep.Edit.Replay(undoing);
            host.NotifyNumberHistoryChanged();
            return true;
        }

        // Phases 7–12: Workspace state -> per-slot plugin render state -> BeforeMarkChanged ->
        // MarkChanged -> AfterMarkChanged -> AfterRefreshUndo/Redo -> SceneChangedEvent.
        entry.ReplayAfterPop(host, undoing);
        return true;
    }
}
