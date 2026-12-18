// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Mda.App;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class WorkspaceHistoryLedgerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void WorkspaceHistoryEntry_IsClosedAbstractHierarchy_WithExactlySixSealedSubtypes()
    {
        var baseType = typeof(WorkspaceHistoryEntry);
        Assert.True(baseType.IsAbstract);

        var ctors = baseType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.Single(ctors);
        Assert.True(ctors[0].IsFamilyAndAssembly, "WorkspaceHistoryEntry constructor must be private protected.");

        var subtypes = baseType.Assembly
            .GetTypes()
            .Where(t => t.IsSubclassOf(baseType))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                nameof(EmptySceneTransitionStep),
                nameof(NumberEditStep),
                nameof(PluginTransactionStep),
                nameof(RenderPluginStep),
                nameof(SessionStep),
                nameof(WorkspaceStateStep),
            ],
            subtypes.Select(t => t.Name).ToArray());
        Assert.All(subtypes, t => Assert.True(t.IsSealed, $"{t.Name} must be sealed."));
    }

    [Fact]
    public void Replay_ExecutesExactTwelvePhaseSequence_ForUndoAndRedo()
    {
        using var beforeSession = CreateMinimalSession("phase-before");
        using var afterSession = CreateMinimalSession("phase-after");
        var host = new RecordingHistoryHost { SessionReplayResult = true };
        var ledger = new WorkspaceHistoryLedger(host);

        var mappingKey = Guid.NewGuid();
        var beforeMappings = new Dictionary<Guid, D3D12MaterialBindingProfile>
        {
            [mappingKey] = new D3D12MaterialBindingProfile("before-map", "Before Map", new string('a', 64), []),
        };
        var afterMappings = new Dictionary<Guid, D3D12MaterialBindingProfile>
        {
            [mappingKey] = new D3D12MaterialBindingProfile("after-map", "After Map", new string('b', 64), []),
        };
        var beforeMetadata = new StubProjectMetadata("before-meta");
        var afterMetadata = new StubProjectMetadata("after-meta");
        var beforeStyle = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["style.before"] = new StyleMaterialBindingData("style.before", "default"),
        };
        var afterStyle = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["style.after"] = new StyleMaterialBindingData("style.after", "custom"),
        };
        PostProcessEntryConfig[] beforePost = [];
        PostProcessEntryConfig[] afterPost = [new PostProcessEntryConfig("fx.bloom", true)];
        var beforeSky = new SkyEnvironmentConfig(false);
        var afterSky = new SkyEnvironmentConfig(true, "sky.day");

        var step = new PluginTransactionStep(
            state: new WorkspaceSessionStateDelta(
                beforeSession: beforeSession,
                afterSession: afterSession,
                sessionEdit: true,
                beforeMappings: beforeMappings,
                afterMappings: afterMappings,
                beforeMetadata: beforeMetadata,
                afterMetadata: afterMetadata,
                guessMaterialRolesChange: (true, false)),
            renderPlugin: new WorkspaceRenderPluginDelta(
                BeforeStyleGlobals: beforeStyle,
                AfterStyleGlobals: afterStyle,
                BeforePostProcessStack: beforePost,
                AfterPostProcessStack: afterPost,
                BeforeSkyEnvironment: beforeSky,
                AfterSkyEnvironment: afterSky),
            preservePoseDrafts: true,
            preserveRenderBinding: false,
            hooks: new WorkspaceHistoryLifecycleHooks(
                BeforeMarkChanged: undoing => host.Trace.Add($"BeforeMarkChanged:{undoing}:undo={ledger.UndoCount}:redo={ledger.RedoCount}"),
                AfterMarkChanged: undoing => host.Trace.Add($"AfterMarkChanged:{undoing}"),
                AfterRefreshUndo: () => host.Trace.Add("AfterRefreshUndo"),
                AfterRefreshRedo: () => host.Trace.Add("AfterRefreshRedo")),
            undoDescription: "plugin-composite");

        ledger.Record(step);
        // Push an obsolete numeric edit on top to confirm Phase 2 pruning happens between Phase 1 and Phase 4.
        ledger.Record(new NumberEditStep(new EditorNumberHistory(
            CanReplay: undoing =>
            {
                host.Trace.Add($"PruneCheck:{undoing}");
                return false;
            },
            Replay: _ => host.Trace.Add("UnexpectedNumberReplay"))));

        Assert.True(ledger.Undo());
        Assert.Equal(3, host.PluginRenderRevision);
        Assert.Equal(0, ledger.UndoCount);
        Assert.Equal(1, ledger.RedoCount);
        Assert.Same(afterSession, host.LastReplaySession);
        Assert.Same(beforeSession, host.LastSession);
        Assert.Same(beforeMetadata, host.LastProjectMetadata);
        Assert.True(host.LastGuessMaterialRoles);
        Assert.Same(beforeMappings, host.LastMappings);
        Assert.Same(beforeStyle, host.LastStyleGlobals);
        Assert.Same(beforePost, host.LastPostProcessStack);
        Assert.Same(beforeSky, host.LastSkyEnvironment);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "PruneCheck:True",
                "TryReplaySessionEdit:True",
                "SetSession:non-null",
                "SetMetadata:non-null",
                "SetGuessMaterialRoles:True",
                "RestoreMappings",
                "RestoreStyleGlobals:rev=1",
                "RestorePostProcessStack:rev=2",
                "RestoreSkyEnvironment:rev=3",
                "BeforeMarkChanged:True:undo=0:redo=1",
                "MarkChanged:pose=True:binding=False:suppressSel=True",
                "AfterMarkChanged:True",
                "AfterRefreshUndo",
                "PublishSceneChanged:undo",
            ],
            host.Trace);

        host.Trace.Clear();
        Assert.True(ledger.Redo());
        Assert.Equal(6, host.PluginRenderRevision);
        Assert.Equal(1, ledger.UndoCount);
        Assert.Equal(0, ledger.RedoCount);
        Assert.Same(afterSession, host.LastReplaySession);
        Assert.Same(afterSession, host.LastSession);
        Assert.Same(afterMetadata, host.LastProjectMetadata);
        Assert.False(host.LastGuessMaterialRoles);
        Assert.Same(afterMappings, host.LastMappings);
        Assert.Same(afterStyle, host.LastStyleGlobals);
        Assert.Same(afterPost, host.LastPostProcessStack);
        Assert.Same(afterSky, host.LastSkyEnvironment);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "TryReplaySessionEdit:False",
                "SetSession:non-null",
                "SetMetadata:non-null",
                "SetGuessMaterialRoles:False",
                "RestoreMappings",
                "RestoreStyleGlobals:rev=4",
                "RestorePostProcessStack:rev=5",
                "RestoreSkyEnvironment:rev=6",
                "BeforeMarkChanged:False:undo=1:redo=0",
                "MarkChanged:pose=True:binding=False:suppressSel=True",
                "AfterMarkChanged:False",
                "AfterRefreshRedo",
                "PublishSceneChanged:redo",
            ],
            host.Trace);
    }

    [Fact]
    public void Replay_GuardThrowsDuringActivePluginTransaction_BeforePruningObsoleteNumberEdits()
    {
        var host = new RecordingHistoryHost { ThrowOnActivePluginTransaction = true };
        var ledger = new WorkspaceHistoryLedger(host);
        ledger.Record(new NumberEditStep(new EditorNumberHistory(_ => false, _ => { })));

        Assert.Throws<InvalidOperationException>(() => ledger.Undo());
        Assert.Equal(1, ledger.UndoCount);
        Assert.Equal(["RequireNoActivePluginTransaction"], host.Trace);

        // Move a valid entry onto the redo stack, then mark it obsolete and verify the Redo guard still fires before pruning.
        bool redoEntryValid = true;
        ledger.Clear();
        ledger.Record(new NumberEditStep(new EditorNumberHistory(_ => redoEntryValid, _ => { })));
        host.ThrowOnActivePluginTransaction = false;
        Assert.True(ledger.Undo());
        Assert.Equal(1, ledger.RedoCount);

        redoEntryValid = false;
        host.ThrowOnActivePluginTransaction = true;
        host.Trace.Clear();
        Assert.Throws<InvalidOperationException>(() => ledger.Redo());
        Assert.Equal(1, ledger.RedoCount);
        Assert.Equal(["RequireNoActivePluginTransaction"], host.Trace);
    }

    [Fact]
    public void SessionReplayFailure_DoesNotPopStack_OrRunLaterPhases()
    {
        using var session = CreateMinimalSession("fail-session");
        var host = new RecordingHistoryHost { SessionReplayResult = false };
        var ledger = new WorkspaceHistoryLedger(host);

        bool hookCalled = false;
        ledger.Record(new SessionStep(
            session,
            [],
            [],
            null,
            null,
            beforeMarkChanged: _ => hookCalled = true,
            afterMarkChanged: _ => hookCalled = true));

        // Phase 4 returns false on Undo: stack remains intact and no later phase runs.
        Assert.False(ledger.Undo());
        Assert.Equal(1, ledger.UndoCount);
        Assert.Equal(0, ledger.RedoCount);
        Assert.True(ledger.CanUndo);
        Assert.False(hookCalled);
        Assert.Same(session, host.LastReplaySession);
        Assert.Equal(["RequireNoActivePluginTransaction", "TryReplaySessionEdit:True"], host.Trace);

        // Phase 4 throws on Undo: stack remains intact and no later phase runs.
        host.ThrowOnSessionReplay = true;
        host.Trace.Clear();
        Assert.Throws<InvalidOperationException>(() => ledger.Undo());
        Assert.Equal(1, ledger.UndoCount);
        Assert.Equal(0, ledger.RedoCount);
        Assert.True(ledger.CanUndo);
        Assert.False(hookCalled);
        Assert.Same(session, host.LastReplaySession);
        Assert.Equal(["RequireNoActivePluginTransaction", "TryReplaySessionEdit:True"], host.Trace);

        // Allow undo to move step to redo, then verify both false and throwing Redo failures leave redo stack intact.
        host.ThrowOnSessionReplay = false;
        host.SessionReplayResult = true;
        host.Trace.Clear();
        Assert.True(ledger.Undo());
        Assert.Equal(0, ledger.UndoCount);
        Assert.Equal(1, ledger.RedoCount);
        Assert.True(hookCalled);

        hookCalled = false;
        host.SessionReplayResult = false;
        host.Trace.Clear();
        Assert.False(ledger.Redo());
        Assert.Equal(0, ledger.UndoCount);
        Assert.Equal(1, ledger.RedoCount);
        Assert.True(ledger.CanRedo);
        Assert.False(hookCalled);
        Assert.Same(session, host.LastReplaySession);
        Assert.Equal(["RequireNoActivePluginTransaction", "TryReplaySessionEdit:False"], host.Trace);

        hookCalled = false;
        host.ThrowOnSessionReplay = true;
        host.Trace.Clear();
        Assert.Throws<InvalidOperationException>(() => ledger.Redo());
        Assert.Equal(0, ledger.UndoCount);
        Assert.Equal(1, ledger.RedoCount);
        Assert.True(ledger.CanRedo);
        Assert.False(hookCalled);
        Assert.Same(session, host.LastReplaySession);
        Assert.Equal(["RequireNoActivePluginTransaction", "TryReplaySessionEdit:False"], host.Trace);
    }

    [Fact]
    public void PluginTransactionStep_WithSessionEditAndNullAfterSession_DoesNotPopStack()
    {
        var host = new RecordingHistoryHost { SessionReplayResult = true };
        var ledger = new WorkspaceHistoryLedger(host);

        ledger.Record(new PluginTransactionStep(
            state: new WorkspaceSessionStateDelta(
                beforeSession: null,
                afterSession: null,
                sessionEdit: true,
                beforeMappings: [],
                afterMappings: [],
                beforeMetadata: null,
                afterMetadata: null)));

        Assert.False(ledger.Undo());
        Assert.Equal(1, ledger.UndoCount);
        Assert.Equal(0, ledger.RedoCount);
        Assert.Equal(["RequireNoActivePluginTransaction"], host.Trace);
    }

    [Fact]
    public void NumberEditStep_PrunesObsoleteEntries_AndEarlyReturnsWithoutMarkChanged()
    {
        var host = new RecordingHistoryHost();
        var ledger = new WorkspaceHistoryLedger(host);

        int replayedValue = 10;
        bool firstValid = true;
        bool secondValid = false;
        bool thirdValid = false;

        ledger.Record(new NumberEditStep(new EditorNumberHistory(
            CanReplay: _ => firstValid,
            Replay: undoing => replayedValue = undoing ? 5 : 10)));
        ledger.Record(new NumberEditStep(new EditorNumberHistory(
            CanReplay: _ => secondValid,
            Replay: _ => replayedValue = -1)));
        ledger.Record(new NumberEditStep(new EditorNumberHistory(
            CanReplay: _ => thirdValid,
            Replay: _ => replayedValue = -2)));

        Assert.True(ledger.CanUndo);
        Assert.True(ledger.HasNumberHistory);
        Assert.Equal(3, ledger.UndoCount);

        Assert.True(ledger.Undo());
        Assert.Equal(5, replayedValue);
        Assert.Equal(0, ledger.UndoCount);
        Assert.Equal(1, ledger.RedoCount);
        Assert.True(ledger.HasNumberHistory);
        Assert.Equal(["RequireNoActivePluginTransaction", "NotifyNumberHistoryChanged"], host.Trace);

        // When all remaining entries become obsolete, CanRedo is false and Redo prunes without notifying.
        firstValid = false;
        Assert.False(ledger.CanRedo);
        host.Trace.Clear();
        Assert.False(ledger.Redo());
        Assert.Equal(0, ledger.RedoCount);
        Assert.False(ledger.HasNumberHistory);
        Assert.Equal(["RequireNoActivePluginTransaction"], host.Trace);

        // Redo side: obsolete entries above a valid entry are pruned while passing undoing=false to CanReplay.
        var canReplayCalls = new List<string>();
        bool redoTopValid = true;
        bool redoMidValid = true;
        bool redoBottomValid = true;

        ledger.Record(new NumberEditStep(new EditorNumberHistory(
            CanReplay: undoing =>
            {
                canReplayCalls.Add($"r1:{undoing}");
                return redoTopValid;
            },
            Replay: _ => replayedValue = -10)));
        ledger.Record(new NumberEditStep(new EditorNumberHistory(
            CanReplay: undoing =>
            {
                canReplayCalls.Add($"r2:{undoing}");
                return redoMidValid;
            },
            Replay: _ => replayedValue = -20)));
        ledger.Record(new NumberEditStep(new EditorNumberHistory(
            CanReplay: undoing =>
            {
                canReplayCalls.Add($"r3:{undoing}");
                return redoBottomValid;
            },
            Replay: undoing => replayedValue = undoing ? 15 : 30)));

        // Undo all three so the redo stack holds [r1 (top), r2, r3 (bottom)].
        Assert.True(ledger.Undo());
        Assert.True(ledger.Undo());
        Assert.True(ledger.Undo());
        Assert.Equal(0, ledger.UndoCount);
        Assert.Equal(3, ledger.RedoCount);

        redoTopValid = false;
        redoMidValid = false;
        Assert.True(ledger.CanRedo);

        canReplayCalls.Clear();
        host.Trace.Clear();
        Assert.True(ledger.Redo());
        Assert.Equal(["r1:False", "r2:False", "r3:False"], canReplayCalls);
        Assert.Equal(30, replayedValue);
        Assert.Equal(1, ledger.UndoCount);
        Assert.Equal(0, ledger.RedoCount);
        Assert.Equal(["RequireNoActivePluginTransaction", "NotifyNumberHistoryChanged"], host.Trace);
    }

    [Fact]
    public void RenderPluginStep_IncrementsRevisionPerSlot_AndHonorsSceneEventFlag()
    {
        var host = new RecordingHistoryHost();
        var ledger = new WorkspaceHistoryLedger(host);

        Assert.Throws<ArgumentException>(() => new RenderPluginStep(new WorkspaceRenderPluginDelta(), publishSceneChanged: false));

        var beforeStyle = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["style.empty"] = new StyleMaterialBindingData("style.empty", "before"),
        };
        var afterStyle = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["style.empty"] = new StyleMaterialBindingData("style.empty", "after"),
        };
        PostProcessEntryConfig[] beforePost = [];
        PostProcessEntryConfig[] afterPost = [new PostProcessEntryConfig("fx.tonemap", true)];
        var beforeSky = new SkyEnvironmentConfig(false);
        var afterSky = new SkyEnvironmentConfig(true, "sky.sunset");

        var styleStep = RenderPluginStep.ForStyleGlobals(
            beforeStyle,
            afterStyle,
            publishSceneChanged: false,
            undoDescription: "style-empty");
        var postStep = RenderPluginStep.ForPostProcessStack(
            beforePost,
            afterPost,
            publishSceneChanged: true,
            undoDescription: "post-active");
        var skyStep = RenderPluginStep.ForSkyEnvironment(
            beforeSky,
            afterSky,
            publishSceneChanged: true,
            undoDescription: "sky-active");

        ledger.Record(styleStep);
        ledger.Record(postStep);
        ledger.Record(skyStep);

        Assert.True(ledger.Undo());
        Assert.Equal(1, host.PluginRenderRevision);
        Assert.Same(beforeSky, host.LastSkyEnvironment);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "RestoreSkyEnvironment:rev=1",
                "MarkChanged:pose=True:binding=True:suppressSel=False",
                "PublishSceneChanged:undo",
            ],
            host.Trace);

        host.Trace.Clear();
        Assert.True(ledger.Undo());
        Assert.Equal(2, host.PluginRenderRevision);
        Assert.Same(beforePost, host.LastPostProcessStack);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "RestorePostProcessStack:rev=2",
                "MarkChanged:pose=True:binding=True:suppressSel=False",
                "PublishSceneChanged:undo",
            ],
            host.Trace);

        host.Trace.Clear();
        Assert.True(ledger.Undo());
        Assert.Equal(3, host.PluginRenderRevision);
        Assert.Same(beforeStyle, host.LastStyleGlobals);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "RestoreStyleGlobals:rev=3",
                "MarkChanged:pose=True:binding=True:suppressSel=False",
            ],
            host.Trace);

        host.Trace.Clear();
        Assert.True(ledger.Redo());
        Assert.Equal(4, host.PluginRenderRevision);
        Assert.Same(afterStyle, host.LastStyleGlobals);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "RestoreStyleGlobals:rev=4",
                "MarkChanged:pose=True:binding=True:suppressSel=False",
            ],
            host.Trace);

        host.Trace.Clear();
        Assert.True(ledger.Redo());
        Assert.Equal(5, host.PluginRenderRevision);
        Assert.Same(afterPost, host.LastPostProcessStack);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "RestorePostProcessStack:rev=5",
                "MarkChanged:pose=True:binding=True:suppressSel=False",
                "PublishSceneChanged:redo",
            ],
            host.Trace);

        host.Trace.Clear();
        Assert.True(ledger.Redo());
        Assert.Equal(6, host.PluginRenderRevision);
        Assert.Same(afterSky, host.LastSkyEnvironment);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "RestoreSkyEnvironment:rev=6",
                "MarkChanged:pose=True:binding=True:suppressSel=False",
                "PublishSceneChanged:redo",
            ],
            host.Trace);
    }

    [Fact]
    public void PluginCheckpointRollback_RestoresUndoDepthAndExactRedoOrder_AndRejectsForeignLedger()
    {
        var host = new RecordingHistoryHost();
        var ledger = new WorkspaceHistoryLedger(host);
        var foreignLedger = new WorkspaceHistoryLedger(host);

        var order = new List<string>();
        var stepA = new NumberEditStep(new EditorNumberHistory(_ => true, undoing => order.Add($"A:{undoing}")));
        var stepB = new NumberEditStep(new EditorNumberHistory(_ => true, undoing => order.Add($"B:{undoing}")));
        var stepC = new NumberEditStep(new EditorNumberHistory(_ => true, undoing => order.Add($"C:{undoing}")));

        ledger.Record(stepA);
        ledger.Record(stepB);
        ledger.Record(stepC);
        Assert.True(ledger.Undo()); // redo top: C
        Assert.True(ledger.Undo()); // redo top: B, underneath: C; undo top: A
        Assert.Equal(1, ledger.UndoCount);
        Assert.Equal(2, ledger.RedoCount);

        var checkpoint = ledger.CaptureCheckpoint();
        Assert.Throws<InvalidOperationException>(() => foreignLedger.Rollback(checkpoint));

        // Simulate plugin transaction recording multiple entries then failing and rolling back to checkpoint depth.
        for (int i = 0; i < 3; i++)
        {
            ledger.Record(new PluginTransactionStep(new WorkspaceSessionStateDelta(
                beforeSession: null,
                afterSession: null,
                sessionEdit: false,
                beforeMappings: [],
                afterMappings: [],
                beforeMetadata: null,
                afterMetadata: null)));
        }
        Assert.Equal(4, ledger.UndoCount);
        Assert.Equal(0, ledger.RedoCount);

        ledger.Rollback(checkpoint);
        Assert.Equal(1, ledger.UndoCount);
        Assert.Equal(2, ledger.RedoCount);

        // Verify exact redo stack order: B first, then C.
        order.Clear();
        Assert.True(ledger.Redo());
        Assert.True(ledger.Redo());
        Assert.Equal(["B:False", "C:False"], order);

        // Rolling back when nothing was recorded after CaptureCheckpoint must not pop existing undo entries.
        var noRecordCheckpoint = ledger.CaptureCheckpoint();
        ledger.Rollback(noRecordCheckpoint);
        Assert.Equal(3, ledger.UndoCount);
        Assert.Equal(0, ledger.RedoCount);
    }

    [Fact]
    public void EmptySceneTransitionStep_EnforcesNullXorNonNullGuard_AndReplaysTransitions()
    {
        using var sessionA = CreateMinimalSession("a");
        using var sessionB = CreateMinimalSession("b");

        Assert.Throws<ArgumentException>(() => new EmptySceneTransitionStep(
            beforeSession: null,
            afterSession: null,
            beforeMappings: [],
            afterMappings: [],
            beforeMetadata: null,
            afterMetadata: null));

        Assert.Throws<ArgumentException>(() => new EmptySceneTransitionStep(
            beforeSession: sessionA,
            afterSession: sessionB,
            beforeMappings: [],
            afterMappings: [],
            beforeMetadata: null,
            afterMetadata: null));

        var host = new RecordingHistoryHost();
        var ledger = new WorkspaceHistoryLedger(host);
        var populatedMappings = new Dictionary<Guid, D3D12MaterialBindingProfile>
        {
            [Guid.NewGuid()] = new D3D12MaterialBindingProfile("populated-map", "Populated Map", new string('c', 64), []),
        };
        var emptyMappings = new Dictionary<Guid, D3D12MaterialBindingProfile>();
        var populatedMetadata = new StubProjectMetadata("populated-meta");

        // Direction 1: populated -> empty (removing the last model).
        ledger.Record(new EmptySceneTransitionStep(
            beforeSession: sessionA,
            afterSession: null,
            beforeMappings: populatedMappings,
            afterMappings: emptyMappings,
            beforeMetadata: populatedMetadata,
            afterMetadata: null,
            guessMaterialRolesChange: (false, true),
            beforeMarkChanged: undoing => host.Trace.Add($"Before:{undoing}"),
            afterMarkChanged: undoing => host.Trace.Add($"After:{undoing}")));

        Assert.True(ledger.Undo());
        Assert.Same(sessionA, host.LastSession);
        Assert.Same(populatedMetadata, host.LastProjectMetadata);
        Assert.Same(populatedMappings, host.LastMappings);
        Assert.False(host.LastGuessMaterialRoles);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "SetSession:non-null",
                "SetMetadata:non-null",
                "SetGuessMaterialRoles:False",
                "RestoreMappings",
                "Before:True",
                "MarkChanged:pose=False:binding=False:suppressSel=False",
                "After:True",
                "PublishSceneChanged:undo",
            ],
            host.Trace);

        host.Trace.Clear();
        Assert.True(ledger.Redo());
        Assert.Null(host.LastSession);
        Assert.Null(host.LastProjectMetadata);
        Assert.Same(emptyMappings, host.LastMappings);
        Assert.True(host.LastGuessMaterialRoles);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "SetSession:null",
                "SetMetadata:null",
                "SetGuessMaterialRoles:True",
                "RestoreMappings",
                "Before:False",
                "MarkChanged:pose=False:binding=False:suppressSel=False",
                "After:False",
                "PublishSceneChanged:redo",
            ],
            host.Trace);

        // Direction 2: empty -> populated (adding the first model).
        ledger.Clear();
        host.Trace.Clear();
        ledger.Record(new EmptySceneTransitionStep(
            beforeSession: null,
            afterSession: sessionA,
            beforeMappings: emptyMappings,
            afterMappings: populatedMappings,
            beforeMetadata: null,
            afterMetadata: populatedMetadata,
            guessMaterialRolesChange: (true, false),
            beforeMarkChanged: undoing => host.Trace.Add($"Before:{undoing}"),
            afterMarkChanged: undoing => host.Trace.Add($"After:{undoing}")));

        Assert.True(ledger.Undo());
        Assert.Null(host.LastSession);
        Assert.Null(host.LastProjectMetadata);
        Assert.Same(emptyMappings, host.LastMappings);
        Assert.True(host.LastGuessMaterialRoles);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "SetSession:null",
                "SetMetadata:null",
                "SetGuessMaterialRoles:True",
                "RestoreMappings",
                "Before:True",
                "MarkChanged:pose=False:binding=False:suppressSel=False",
                "After:True",
                "PublishSceneChanged:undo",
            ],
            host.Trace);

        host.Trace.Clear();
        Assert.True(ledger.Redo());
        Assert.Same(sessionA, host.LastSession);
        Assert.Same(populatedMetadata, host.LastProjectMetadata);
        Assert.Same(populatedMappings, host.LastMappings);
        Assert.False(host.LastGuessMaterialRoles);
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "SetSession:non-null",
                "SetMetadata:non-null",
                "SetGuessMaterialRoles:False",
                "RestoreMappings",
                "Before:False",
                "MarkChanged:pose=False:binding=False:suppressSel=False",
                "After:False",
                "PublishSceneChanged:redo",
            ],
            host.Trace);
    }

    [Fact]
    public void WorkspaceStateStep_SkipsSessionUndoRedo_AndRestoresWorkspaceState()
    {
        using var session = CreateMinimalSession("state-only");
        var host = new RecordingHistoryHost { SessionReplayResult = false };
        var ledger = new WorkspaceHistoryLedger(host);
        var beforeMappings = new Dictionary<Guid, D3D12MaterialBindingProfile>
        {
            [Guid.NewGuid()] = new D3D12MaterialBindingProfile("ws-before", "WS Before", new string('d', 64), []),
        };
        var afterMappings = new Dictionary<Guid, D3D12MaterialBindingProfile>
        {
            [Guid.NewGuid()] = new D3D12MaterialBindingProfile("ws-after", "WS After", new string('e', 64), []),
        };
        var beforeMetadata = new StubProjectMetadata("ws-before-meta");
        var afterMetadata = new StubProjectMetadata("ws-after-meta");

        ledger.Record(new WorkspaceStateStep(
            session,
            beforeMappings: beforeMappings,
            afterMappings: afterMappings,
            beforeMetadata: beforeMetadata,
            afterMetadata: afterMetadata,
            preservePoseDrafts: true,
            preserveRenderBinding: false,
            guessMaterialRolesChange: (true, false)));

        Assert.True(ledger.Undo());
        Assert.Same(session, host.LastSession);
        Assert.Same(beforeMetadata, host.LastProjectMetadata);
        Assert.Same(beforeMappings, host.LastMappings);
        Assert.True(host.LastGuessMaterialRoles);
        Assert.DoesNotContain(host.Trace, entry => entry.StartsWith("TryReplaySessionEdit", StringComparison.Ordinal));
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "SetSession:non-null",
                "SetMetadata:non-null",
                "SetGuessMaterialRoles:True",
                "RestoreMappings",
                "MarkChanged:pose=True:binding=False:suppressSel=False",
                "PublishSceneChanged:undo",
            ],
            host.Trace);

        host.Trace.Clear();
        Assert.True(ledger.Redo());
        Assert.Same(session, host.LastSession);
        Assert.Same(afterMetadata, host.LastProjectMetadata);
        Assert.Same(afterMappings, host.LastMappings);
        Assert.False(host.LastGuessMaterialRoles);
        Assert.DoesNotContain(host.Trace, entry => entry.StartsWith("TryReplaySessionEdit", StringComparison.Ordinal));
        Assert.Equal(
            [
                "RequireNoActivePluginTransaction",
                "SetSession:non-null",
                "SetMetadata:non-null",
                "SetGuessMaterialRoles:False",
                "RestoreMappings",
                "MarkChanged:pose=True:binding=False:suppressSel=False",
                "PublishSceneChanged:redo",
            ],
            host.Trace);
    }

    [Fact]
    public void EditorProjectWorkspace_New_DisposesDetachedStandaloneSessionAndClearsHistory()
    {
        using var workspace = new EditorProjectWorkspace { PhysicsProviderFactory = () => new NoPhysics() };
        var model = BuildMinimalPmx("hero");
        var asset = EditorProjectWorkspace.CreateModelAsset(model, "hero.pmx", _ => null, Token);

        var id = workspace.AddModel("hero.pmx", asset, ModelRole.Character);
        var standalone = workspace.Session!;
        Assert.True(workspace.CanUndo);

        // Remove the last model so the standalone session is detached and retained only for undo/disposal.
        workspace.RemoveModel(id);
        Assert.Null(workspace.Session);
        Assert.True(workspace.CanUndo);

        // New() disposes detached standalone sessions and clears both undo and redo history stacks.
        workspace.New();
        Assert.False(workspace.CanUndo);
        Assert.False(workspace.CanRedo);
        Assert.Throws<ObjectDisposedException>(() => standalone.CaptureAuthoredContent());
    }

    [Fact]
    public void EditorProjectWorkspace_Dispose_DisposesDetachedStandaloneSessionAndClearsHistory()
    {
        var workspace = new EditorProjectWorkspace { PhysicsProviderFactory = () => new NoPhysics() };
        SceneProjectSession standalone;
        try
        {
            var model = BuildMinimalPmx("dispose-hero");
            var asset = EditorProjectWorkspace.CreateModelAsset(model, "dispose-hero.pmx", _ => null, Token);

            var id = workspace.AddModel("dispose-hero.pmx", asset, ModelRole.Character);
            standalone = workspace.Session!;
            Assert.True(workspace.CanUndo);

            // Remove the last model so the standalone session is detached and retained only for undo/disposal.
            workspace.RemoveModel(id);
            Assert.Null(workspace.Session);
            Assert.True(workspace.CanUndo);
        }
        finally
        {
            workspace.Dispose();
        }

        Assert.False(workspace.CanUndo);
        Assert.False(workspace.CanRedo);
        Assert.Throws<ObjectDisposedException>(() => standalone.CaptureAuthoredContent());
    }

    [Fact]
    public async Task EditorProjectWorkspace_PluginTransaction_PreservesDeferredAfterSelectionClosureOnRedo()
    {
        using var workspace = new EditorProjectWorkspace { PhysicsProviderFactory = () => new NoPhysics() };
        var model = BuildMinimalPmx("sel-hero");
        var asset = EditorProjectWorkspace.CreateModelAsset(model, "sel-hero.pmx", _ => null, Token);
        var modelId = workspace.AddModel("sel-hero.pmx", asset, ModelRole.Character);

        var bridge = new DeferredSelectionBridge(modelId);
        workspace.HostBridge = bridge;

        var scope = new PluginServiceScope(
            "com.example.selection-redo",
            new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
            new HashSet<string>(PluginCapabilities.All, StringComparer.Ordinal));
        var service = workspace.CreateScopedWorkspaceService(scope);

        var result = await service.EditAsync(
            "select-with-bridge-normalization",
            tx =>
            {
                tx.SetSelection(new SelectionUpdate(
                    SelectedObjectId: modelId,
                    SelectedMaterialIndex: 0,
                    ActiveInspectorPage: "Materials"));
                return ValueTask.CompletedTask;
            },
            Token);
        Assert.True(result.Succeeded);
        // The bridge receives "Materials" on commit and normalizes Current to "BridgeNormalized" after RecordPluginHistory.
        Assert.Equal<string?>(["Materials"], bridge.AppliedPages);
        Assert.Equal("BridgeNormalized", bridge.Current.ActiveInspectorPage);

        Assert.True(workspace.Undo());
        Assert.Equal<string?>(["Materials", "Style"], bridge.AppliedPages);
        Assert.Equal("Style", bridge.Current.ActiveInspectorPage);

        // Redo must invoke the deferred afterSelection closure passing "BridgeNormalized", not stale StagedSelection ("Materials").
        Assert.True(workspace.Redo());
        Assert.Equal<string?>(["Materials", "Style", "BridgeNormalized"], bridge.AppliedPages);
        Assert.Equal("BridgeNormalized", bridge.Current.ActiveInspectorPage);
    }

    [Fact]
    public void EditorProjectWorkspace_RenderPluginEdits_IncrementRevisionPerSlot_AndRoundTripUndoRedo()
    {
        using var workspace = new EditorProjectWorkspace { PhysicsProviderFactory = () => new NoPhysics() };
        var changedFlags = new List<(bool PreservePoseDrafts, bool PreserveRenderBinding, bool SuppressSelectionEvent)>();
        workspace.Changed += (_, args) =>
        {
            if (args is EditorWorkspaceChangedEventArgs e)
                changedFlags.Add((e.PreservePoseDrafts, e.PreserveRenderBinding, e.SuppressSelectionEvent));
        };

        long rev0 = workspace.PluginRenderRevision;
        workspace.SetStyleGlobalParameters(
            "style.test",
            new StyleMaterialBindingData(
                "style.test",
                "default",
                NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["exposure"] = 1.5 }),
            undoDescription: "set-style");
        Assert.Equal(rev0 + 1, workspace.PluginRenderRevision);

        workspace.SetPostProcessStack(
            [new PostProcessEntryConfig("fx.bloom", true)],
            undoDescription: "set-post");
        Assert.Equal(rev0 + 2, workspace.PluginRenderRevision);

        workspace.SetSkyEnvironment(
            new SkyEnvironmentConfig(true, "sky.clear"),
            undoDescription: "set-sky");
        Assert.Equal(rev0 + 3, workspace.PluginRenderRevision);

        changedFlags.Clear();
        Assert.True(workspace.Undo());
        Assert.Equal(rev0 + 4, workspace.PluginRenderRevision);
        Assert.False(workspace.SkyEnvironment.Enabled);
        Assert.Equal((true, true, false), Assert.Single(changedFlags));

        Assert.True(workspace.Undo());
        Assert.Equal(rev0 + 5, workspace.PluginRenderRevision);
        Assert.Empty(workspace.PostProcessStack);

        Assert.True(workspace.Undo());
        Assert.Equal(rev0 + 6, workspace.PluginRenderRevision);
        Assert.Empty(workspace.StyleGlobalParameters);

        Assert.True(workspace.Redo());
        Assert.Equal(rev0 + 7, workspace.PluginRenderRevision);
        Assert.True(workspace.StyleGlobalParameters.ContainsKey("style.test"));

        Assert.True(workspace.Redo());
        Assert.Equal(rev0 + 8, workspace.PluginRenderRevision);
        Assert.Single(workspace.PostProcessStack);

        Assert.True(workspace.Redo());
        Assert.Equal(rev0 + 9, workspace.PluginRenderRevision);
        Assert.True(workspace.SkyEnvironment.Enabled);
        Assert.Equal("sky.clear", workspace.SkyEnvironment.EnvironmentId);
    }

    private static SceneProjectSession CreateMinimalSession(string name)
    {
        var model = BuildMinimalPmx(name);
        var asset = EditorProjectWorkspace.CreateModelAsset(model, $"{name}.pmx", _ => null, Token);
        var composition = new SceneCompositionEditor();
        var item = composition.Add(name, $"{name}.pmx", ModelRole.Character, asset.Source, nameFollowsSource: true);
        var motion = new VmdMotion { ModelName = name };
        return new SceneProjectSession(
            composition,
            new SceneLightingEditor(),
            [new SceneActorMotion(item.Id, model, motion)],
            new NoPhysics(),
            cancellationToken: Token);
    }

    private static PmxModel BuildMinimalPmx(string name) => new()
    {
        Header = new()
        {
            Version = 2,
            HeaderDataSize = 8,
            TextEncoding = PmxTextEncoding.Utf8,
            AdditionalUvCount = 0,
            VertexIndexSize = 1,
            TextureIndexSize = 1,
            MaterialIndexSize = 1,
            BoneIndexSize = 1,
            MorphIndexSize = 1,
            RigidBodyIndexSize = 1,
        },
        Name = name,
        EnglishName = "",
        Comment = "",
        EnglishComment = "",
        Textures = [],
        Faces = [new(0, 2, 1)],
        Materials =
        [
            new()
            {
                Name = "mat0",
                EnglishName = "",
                Diffuse = Vector4.One,
                Specular = Vector3.Zero,
                SpecularPower = 1,
                Ambient = Vector3.Zero,
                DrawMode = PmxDrawModeFlags.BothFaces,
                EdgeColor = Vector4.Zero,
                EdgeSize = 0,
                TextureIndex = -1,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Separate,
                ToonTextureIndex = -1,
                Memo = "",
                FaceVertexCount = 3,
            },
        ],
        Bones =
        [
            new()
            {
                Name = "root",
                EnglishName = "",
                Position = Vector3.Zero,
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.None,
            },
        ],
        Morphs = [],
        DisplayFrames = [],
        RigidBodies = [],
        Joints = [],
        SoftBodies = [],
        Vertices = new[] { new Vector3(-.5f, -.5f, 0), new Vector3(.5f, -.5f, 0), new Vector3(0, .5f, 0) }
            .Select(position => new PmxVertex
            {
                Position = position,
                Normal = -Vector3.UnitZ,
                Uv = Vector2.Zero,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0],
                EdgeScale = 1,
            })
            .ToArray(),
    };

    private sealed record StubProjectMetadata(string Tag) : IEditorProjectMetadata;

    private sealed class RecordingHistoryHost : IWorkspaceHistoryHost
    {
        public List<string> Trace { get; } = [];
        public bool ThrowOnActivePluginTransaction { get; set; }
        public bool ThrowOnSessionReplay { get; set; }
        public bool SessionReplayResult { get; set; } = true;
        public long PluginRenderRevision { get; private set; }
        public SceneProjectSession? LastReplaySession { get; private set; }
        public SceneProjectSession? LastSession { get; private set; }
        public IEditorProjectMetadata? LastProjectMetadata { get; private set; }
        public bool LastGuessMaterialRoles { get; private set; }
        public Dictionary<Guid, D3D12MaterialBindingProfile>? LastMappings { get; private set; }
        public IReadOnlyDictionary<string, StyleMaterialBindingData>? LastStyleGlobals { get; private set; }
        public IReadOnlyList<PostProcessEntryConfig>? LastPostProcessStack { get; private set; }
        public SkyEnvironmentConfig? LastSkyEnvironment { get; private set; }

        public void RequireNoActivePluginTransaction()
        {
            Trace.Add("RequireNoActivePluginTransaction");
            if (ThrowOnActivePluginTransaction)
                throw new InvalidOperationException("Active plugin transaction.");
        }

        public bool TryReplaySessionEdit(SceneProjectSession session, bool undoing)
        {
            LastReplaySession = session;
            Trace.Add($"TryReplaySessionEdit:{undoing}");
            if (ThrowOnSessionReplay)
                throw new InvalidOperationException("Session replay threw.");
            return SessionReplayResult;
        }

        public SceneProjectSession? Session
        {
            set
            {
                LastSession = value;
                Trace.Add(value is null ? "SetSession:null" : "SetSession:non-null");
            }
        }

        public IEditorProjectMetadata? ProjectMetadata
        {
            set
            {
                LastProjectMetadata = value;
                Trace.Add(value is null ? "SetMetadata:null" : "SetMetadata:non-null");
            }
        }

        public bool GuessMaterialRoles
        {
            set
            {
                LastGuessMaterialRoles = value;
                Trace.Add($"SetGuessMaterialRoles:{value}");
            }
        }

        public void RestoreMappings(Dictionary<Guid, D3D12MaterialBindingProfile> values)
        {
            LastMappings = values;
            Trace.Add("RestoreMappings");
        }

        public void RestoreStyleGlobals(IReadOnlyDictionary<string, StyleMaterialBindingData> values)
        {
            LastStyleGlobals = values;
            PluginRenderRevision++;
            Trace.Add($"RestoreStyleGlobals:rev={PluginRenderRevision}");
        }

        public void RestorePostProcessStack(IReadOnlyList<PostProcessEntryConfig> entries)
        {
            LastPostProcessStack = entries;
            PluginRenderRevision++;
            Trace.Add($"RestorePostProcessStack:rev={PluginRenderRevision}");
        }

        public void RestoreSkyEnvironment(SkyEnvironmentConfig config)
        {
            LastSkyEnvironment = config;
            PluginRenderRevision++;
            Trace.Add($"RestoreSkyEnvironment:rev={PluginRenderRevision}");
        }

        public void MarkChanged(bool preservePoseDrafts, bool preserveRenderBinding, bool suppressSelectionEvent)
            => Trace.Add($"MarkChanged:pose={preservePoseDrafts}:binding={preserveRenderBinding}:suppressSel={suppressSelectionEvent}");

        public void NotifyNumberHistoryChanged()
            => Trace.Add("NotifyNumberHistoryChanged");

        public void PublishSceneChanged(bool undoing)
            => Trace.Add($"PublishSceneChanged:{(undoing ? "undo" : "redo")}");
    }

    private sealed class DeferredSelectionBridge(Guid modelId) : IWorkspaceHostBridge
    {
        public List<string?> AppliedPages { get; } = [];

        public SelectionSnapshot Current { get; private set; } = new(
            modelId,
            Array.Empty<int>(),
            null,
            null,
            Array.Empty<Guid>(),
            Array.Empty<Guid>(),
            "Style");

        public double CurrentFrame => 0;
        public bool IsPlaying => false;
        public SelectionSnapshot CaptureSelection() => Current;

        public void ApplySelection(SelectionUpdate update, bool publishEvent = false)
        {
            AppliedPages.Add(update.ActiveInspectorPage);
            var next = EditorProjectWorkspace.ApplySelectionUpdate(Current, update);
            Current = next.ActiveInspectorPage == "Materials"
                ? next with { ActiveInspectorPage = "BridgeNormalized" }
                : next;
        }

        public IReadOnlyList<PoseDraftSnapshot> CapturePoseDrafts(IReadOnlyList<SceneActorMotion> actors, int frame) => [];
        public Action<bool> ApplyBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation) => _ => { };
        public Action<bool> ClearBonePoseDraft(Guid objectId, int boneIndex) => _ => { };
        public Action<bool> ApplyMorphPoseDraft(Guid objectId, int morphIndex, float weight) => _ => { };
        public Action<bool> ClearMorphPoseDraft(Guid objectId, int morphIndex) => _ => { };
        public CameraSnapshot? CaptureCameraDraft() => null;
        public LightSnapshot? CaptureMainLightDraft() => null;
        public SelfShadowSnapshot? CaptureSelfShadowDraft() => null;
        public Action<bool> ApplyCameraDraft(CameraSnapshot pose, bool clearDraft) => _ => { };
        public Action<bool> ApplyMainLightDraft(LightSnapshot pose, bool clearDraft) => _ => { };
        public Action<bool> ApplySelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft) => _ => { };
        public Task SeekAsync(double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject item)
            => throw new InvalidOperationException("The fixture has no physics bodies.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException("The fixture has no physics bodies.");
    }
}
