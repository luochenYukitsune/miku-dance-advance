// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Headless;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorMorphDockViewModelTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CategoryGroupingSearchAndHandCalculatedLinearWeightsSyncAcrossGroupsAndSlots() => await session.Dispatch(() =>
    {
        var (shell, actor) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            dock.Attach(shell);
            Assert.True(dock.HasActiveModel);
            Assert.Equal(actor, dock.ActiveActorId);
            // Panel 0 ("base_hidden") is excluded from the 4 editable morph panels.
            Assert.Equal(5, dock.Catalog.Count);
            Assert.Equal([EditorMorphCategory.Brow, EditorMorphCategory.Eye, EditorMorphCategory.Mouth, EditorMorphCategory.Other],
                dock.Groups.Select(group => group.Category));
            Assert.Equal([1, 2, 1, 1], dock.Groups.Select(group => group.Choices.Count));

            // Hand-calculated linear interpolation at frame 4:
            // "まばたき" (index 1): key(0)=0.0, key(10)=1.0 => 0.0 + (4/10)*1.0 = 0.4
            // "あ" (index 3):       key(0)=0.2, key(8)=1.0  => 0.2 + (4/8)*0.8 = 0.6
            shell.CurrentFrame = 4;
            Assert.Equal(0.4m, dock.FindSlot(1)!.Weight);
            Assert.Equal(0.6m, dock.FindSlot(3)!.Weight);
            Assert.Equal(0m, dock.FindSlot(0)!.Weight);
            Assert.Equal(2, dock.NonZeroMorphCount);
            Assert.Equal(0, dock.MorphDraftCount);
            Assert.True(dock.CanRegisterNonZeroMorphs);
            Assert.False(dock.CanClearMorphDrafts);

            dock.NonZeroOnly = true;
            Assert.Equal([1, 3], dock.FilteredSlots.Select(slot => slot.Index));
            Assert.Empty(dock.Groups[0].Choices);
            Assert.Equal([1], dock.Groups[1].Choices.Select(choice => choice.Index));
            Assert.Equal([3], dock.Groups[2].Choices.Select(choice => choice.Index));
            Assert.Empty(dock.Groups[3].Choices);

            dock.NonZeroOnly = false;
            dock.SearchText = "smile";
            Assert.Equal([2], dock.FilteredSlots.Select(slot => slot.Index));
            dock.SearchText = "まゆ";
            Assert.Equal([0], dock.FilteredSlots.Select(slot => slot.Index));
            dock.SearchText = "4";
            Assert.Equal([4], dock.FilteredSlots.Select(slot => slot.Index));

            dock.SearchText = string.Empty;
            dock.SelectedCategory = EditorMorphCategory.Eye;
            Assert.Equal([1, 2], dock.FilteredSlots.Select(slot => slot.Index));
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task MultiSlotParallelEditingAndNarrowFallbackStaySynchronized() => await session.Dispatch(() =>
    {
        var (shell, _) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            dock.Attach(shell);
            shell.CurrentFrame = 4;

            Assert.True(dock.PinMorph(0));
            Assert.True(dock.PinMorph(4));
            Assert.Equal(2, dock.PinnedMorphCount);
            Assert.Equal([0, 4], dock.PinnedSlots.Select(slot => slot.Index));

            dock.IsMultiSlotExpanded = true;
            Assert.True(dock.EffectiveMultiSlotExpanded);
            dock.IsNarrowFallback = true;
            Assert.False(dock.EffectiveMultiSlotExpanded);
            dock.IsNarrowFallback = false;
            Assert.True(dock.EffectiveMultiSlotExpanded);

            // MultiSlotItems lists pinned favorites first, then active non-zero/draft morphs.
            Assert.Equal([0, 4, 1, 3], dock.MultiSlotItems.Select(slot => slot.Index));

            // Edit multiple slots in parallel and verify live draft + group synchronization.
            dock.FindSlot(0)!.Weight = 0.35m;
            dock.FindSlot(2)!.Weight = 0.80m;
            dock.FindSlot(3)!.Weight = 0.25m;

            Assert.Equal(3, dock.MorphDraftCount);
            Assert.Equal(4, dock.NonZeroMorphCount); // indices 0, 1(0.4 curve), 2, 3
            Assert.Equal(0.35m, dock.Groups[0].Weight);
            Assert.Equal(0.80m, dock.Groups[1].Weight);
            Assert.Equal(0.25m, dock.Groups[2].Weight);
            Assert.True(dock.FindSlot(0)!.HasDraft);
            Assert.True(dock.FindSlot(2)!.HasDraft);
            Assert.True(dock.FindSlot(3)!.HasDraft);
            Assert.False(dock.FindSlot(1)!.HasDraft);

            var drafts = shell.Animation.SnapshotDrafts()
                .Where(draft => draft.MorphIndex.HasValue)
                .OrderBy(draft => draft.MorphIndex!.Value)
                .ToArray();
            Assert.Equal([0, 2, 3], drafts.Select(draft => draft.MorphIndex!.Value));
            Assert.Equal(0.35f, drafts[0].MorphWeight!.Value, 5);
            Assert.Equal(0.80f, drafts[1].MorphWeight!.Value, 5);
            Assert.Equal(0.25f, drafts[2].MorphWeight!.Value, 5);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task DragProtectionKeepsEditingMorphVisibleAcrossZeroUnderNonZeroFilter() => await session.Dispatch(() =>
    {
        var (shell, _) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            dock.Attach(shell);
            shell.CurrentFrame = 5;
            dock.FindSlot(2)!.Weight = 0.25m;
            dock.NonZeroOnly = true;

            Assert.Equal([1, 2], dock.Groups[1].Choices.Select(choice => choice.Index));

            dock.BeginEditing(1);
            dock.FindSlot(1)!.Weight = 0m;
            Assert.Equal(0m, dock.FindSlot(1)!.Weight);
            Assert.Contains(dock.Groups[1].Choices, choice => choice.Index == 1);
            Assert.Contains(dock.FilteredSlots, slot => slot.Index == 1);
            Assert.Contains(dock.MultiSlotItems, slot => slot.Index == 1);

            dock.EndEditing();
            Assert.DoesNotContain(dock.Groups[1].Choices, choice => choice.Index == 1);
            Assert.DoesNotContain(dock.FilteredSlots, slot => slot.Index == 1);
            Assert.Contains(dock.Groups[1].Choices, choice => choice.Index == 2);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task ActiveCharacterSwitchSynchronizesCatalogAndPreservesPerActorPins() => await session.Dispatch(() =>
    {
        var shell = new EditorShellViewModel();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            var modelA = CreateModel(
                ("A_Brow", "ABrow", 1),
                ("A_Eye", "AEye", 2));
            var modelB = CreateModel(
                ("B_Mouth", "BMouth", 3),
                ("B_Other", "BOther", 4));
            var idA = shell.Workspace.AddModel("actor-a.pmx", EditorProjectWorkspace.CreateModelAsset(modelA, "actor-a.pmx", Token), ModelRole.Character);
            var idB = shell.Workspace.AddModel("actor-b.pmx", EditorProjectWorkspace.CreateModelAsset(modelB, "actor-b.pmx", Token), ModelRole.Character);
            shell.RefreshWorkspace(idA);

            dock.Attach(shell);
            Assert.Equal(idA, dock.ActiveActorId);
            Assert.Equal(["A_Brow", "A_Eye"], dock.Catalog.Select(entry => entry.Name));
            Assert.True(dock.PinMorph(0));
            Assert.Equal(1, dock.PinnedMorphCount);

            shell.Browser.SelectedModel = shell.Browser.Models.Single(item => item.ObjectId == idB);
            Assert.Equal(idB, dock.ActiveActorId);
            Assert.Equal(["B_Mouth", "B_Other"], dock.Catalog.Select(entry => entry.Name));
            Assert.Equal(0, dock.PinnedMorphCount);
            Assert.True(dock.PinMorph(1));
            Assert.Equal(["B_Other"], dock.PinnedSlots.Select(slot => slot.Name));

            shell.Browser.SelectedModel = shell.Browser.Models.Single(item => item.ObjectId == idA);
            Assert.Equal(idA, dock.ActiveActorId);
            Assert.Equal(["A_Brow"], dock.PinnedSlots.Select(slot => slot.Name));
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task BatchRegisterNonZeroMorphsIsSingleUndoTransactionAndPreservesBoneDrafts() => await session.Dispatch(async () =>
    {
        var (shell, actor) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            dock.Attach(shell);
            shell.CurrentFrame = 4;

            // Leave a bone draft at frame 4 to prove batch morph registration never clobbers bone drafts.
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 0;
            shell.Animation.PositionX = 1.5m;

            // 3 drafted morphs + 2 curve-driven non-zero morphs (index 1 = 0.4, index 3 = 0.6) => 5 total.
            dock.FindSlot(0)!.Weight = 0.30m;
            dock.FindSlot(2)!.Weight = 0.75m;
            dock.FindSlot(4)!.Weight = 0.50m;
            Assert.Equal(3, dock.MorphDraftCount);
            Assert.Equal(5, dock.NonZeroMorphCount);

            var result = await dock.RegisterNonZeroMorphsAsync();
            Assert.True(result.Applied);
            Assert.Equal(5, result.MorphCount);
            Assert.Equal([0, 1, 2, 3, 4], result.RegisteredIndices);

            var keysAtFrame4 = shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion.MorphKeyframes
                .Where(key => key.Frame == 4)
                .ToDictionary(key => key.MorphName, key => key.Weight, StringComparer.Ordinal);
            Assert.Equal(5, keysAtFrame4.Count);
            Assert.Equal(0.30f, keysAtFrame4["まゆ上げ"], 5);
            Assert.Equal(0.40f, keysAtFrame4["まばたき"], 5);
            Assert.Equal(0.75f, keysAtFrame4["笑い"], 5);
            Assert.Equal(0.60f, keysAtFrame4["あ"], 5);
            Assert.Equal(0.50f, keysAtFrame4["赤面"], 5);

            Assert.Equal(0, dock.MorphDraftCount);
            var remainingBoneDraft = Assert.Single(shell.Animation.SnapshotDrafts(), draft => draft.BoneIndex == 0);
            Assert.Equal(1.5f, remainingBoneDraft.Translation.X, 5);

            // Single-step Undo reverts ALL 5 keyframes AND restores ALL 3 morph drafts atomically.
            Assert.True(shell.Workspace.Undo());
            var afterUndo = shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion.MorphKeyframes
                .Where(key => key.Frame == 4).ToArray();
            Assert.Empty(afterUndo);
            Assert.Equal(3, dock.MorphDraftCount);
            Assert.Equal(0.30m, dock.FindSlot(0)!.Weight);
            Assert.Equal(0.75m, dock.FindSlot(2)!.Weight);
            Assert.Equal(0.50m, dock.FindSlot(4)!.Weight);
            Assert.True(dock.FindSlot(0)!.HasDraft);
            Assert.True(dock.FindSlot(2)!.HasDraft);
            Assert.True(dock.FindSlot(4)!.HasDraft);
            Assert.Equal(1.5f, Assert.Single(shell.Animation.SnapshotDrafts(), draft => draft.BoneIndex == 0).Translation.X, 5);

            // Single-step Redo restores ALL 5 keyframes and clears the 3 morph drafts again.
            Assert.True(shell.Workspace.Redo());
            var afterRedo = shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion.MorphKeyframes
                .Where(key => key.Frame == 4).ToArray();
            Assert.Equal(5, afterRedo.Length);
            Assert.Equal(0, dock.MorphDraftCount);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task ClearMorphDraftsAndBatchZeroAreSingleStepUndoableAndLeaveBoneAndOtherFrameDraftsIntact() => await session.Dispatch(async () =>
    {
        var (shell, actor) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            dock.Attach(shell);
            shell.CurrentFrame = 5;

            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 0;
            shell.Animation.PositionY = 2.0m;

            dock.FindSlot(0)!.Weight = 0.40m;
            dock.FindSlot(2)!.Weight = 0.90m;

            // Add a draft on another frame (frame 12) that must never be touched by frame 5 clear.
            shell.CurrentFrame = 12;
            dock.FindSlot(4)!.Weight = 0.60m;

            shell.CurrentFrame = 5;
            Assert.Equal(2, dock.MorphDraftCount);

            var cleared = dock.ClearMorphDrafts();
            Assert.True(cleared.Cleared);
            Assert.Equal(2, cleared.ClearedCount);
            Assert.Equal([0, 2], cleared.ClearedIndices);
            Assert.True(cleared.RecordedUndoStep);
            Assert.Equal(0, dock.MorphDraftCount);
            Assert.Equal(0m, dock.FindSlot(0)!.Weight);
            Assert.Equal(0m, dock.FindSlot(2)!.Weight);
            Assert.Equal(2.0f, Assert.Single(shell.Animation.SnapshotDrafts(), draft => draft.BoneIndex == 0).Translation.Y, 5);
            Assert.Contains(12, shell.Animation.DraftFrames);

            // 1-step Undo restores BOTH cleared morph drafts at frame 5.
            Assert.True(shell.Workspace.Undo());
            Assert.Equal(2, dock.MorphDraftCount);
            Assert.Equal(0.40m, dock.FindSlot(0)!.Weight);
            Assert.Equal(0.90m, dock.FindSlot(2)!.Weight);

            // 1-step Redo clears both morph drafts again.
            Assert.True(shell.Workspace.Redo());
            Assert.Equal(0, dock.MorphDraftCount);

            // Batch zeroing non-zero morphs at frame 5 (curve-driven "まばたき"=0.5, "あ"=0.7 + drafted index 0=0.4) -> 1 undoable motion step.
            dock.FindSlot(0)!.Weight = 0.40m;
            var zeroed = await dock.RegisterZeroNonZeroMorphsAsync();
            Assert.True(zeroed.Applied);
            Assert.Equal([0, 1, 3], zeroed.RegisteredIndices);
            var zeroKeys = shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion.MorphKeyframes
                .Where(key => key.Frame == 5).ToArray();
            Assert.Equal(3, zeroKeys.Length);
            Assert.All(zeroKeys, key => Assert.Equal(0f, key.Weight));
            Assert.Equal(0, dock.MorphDraftCount);

            Assert.True(shell.Workspace.Undo());
            Assert.DoesNotContain(shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion.MorphKeyframes, key => key.Frame == 5);
            Assert.Equal(0.40m, dock.FindSlot(0)!.Weight);
            Assert.True(dock.FindSlot(0)!.HasDraft);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task DetachedMorphsCannotBeEditedOrBatchRegistered() => await session.Dispatch(async () =>
    {
        // Part 1: standalone EditorAnimationViewModel with CommitMotion that does NOT call SetActor back.
        // Verifies Part A B1: detachment must survive the ApplyAsync fallback SetActor call.
        var model = CreateModel(
            ("まゆ上げ", "BrowUp", 1),
            ("笑い", "SmileEye", 2));
        var animation = new EditorAnimationViewModel();
        var committed = new List<(Guid ActorId, VmdMotion Motion)>();
        animation.CommitMotion = (id, next) => committed.Add((id, next));
        var actorId = Guid.NewGuid();
        var detachment = new SceneMotionDetachment([], ["笑い"], [], []);
        var motion = new VmdMotion
        {
            MorphKeyframes =
            [
                new() { MorphName = "まゆ上げ", Frame = 0, Weight = 0.5f },
                new() { MorphName = "笑い", Frame = 0, Weight = 0.8f }
            ]
        };
        animation.SetActor(actorId, model, motion, "Fixture", detachment);

        var nonZero = animation.EvaluateNonZeroMorphs();
        var only = Assert.Single(nonZero);
        Assert.Equal("まゆ上げ", only.Name);
        Assert.Equal(0.5f, only.Weight, 5);
        Assert.False(animation.TrySetMorphDraftWeight(1, 0.25m));

        // Direct batch registration of detached index (alone or mixed with owned index) must be rejected.
        var detachedOnly = await animation.RegisterMorphBatchAsync([(1, 0.5f)]);
        Assert.False(detachedOnly.Applied);
        Assert.Equal("invalid-targets", detachedOnly.Reason);
        Assert.Empty(committed);

        var mixedBatch = await animation.RegisterMorphBatchAsync([(0, 0.5f), (1, 0.8f)]);
        Assert.False(mixedBatch.Applied);
        Assert.Equal("invalid-targets", mixedBatch.Reason);
        Assert.Empty(committed);

        // Registering owned non-zero morphs at frame 1 commits ONLY the owned morph and preserves detachment.
        animation.CurrentFrame = 1;
        var ownedCommit = await animation.RegisterNonZeroMorphsAsync();
        Assert.True(ownedCommit.Applied);
        Assert.Equal([0], ownedCommit.RegisteredIndices);
        Assert.Single(committed);
        Assert.Single(committed[0].Motion.MorphKeyframes, key => key.Frame == 1 && key.MorphName == "まゆ上げ");
        Assert.DoesNotContain(committed[0].Motion.MorphKeyframes, key => key.Frame == 1 && key.MorphName == "笑い");

        // Post-commit: detachment must STILL block edits, batch registration, and evaluation of "笑い".
        Assert.False(animation.TrySetMorphDraftWeight(1, 0.35m));
        var detachedAfterCommit = await animation.RegisterMorphBatchAsync([(1, 0.6f)]);
        Assert.False(detachedAfterCommit.Applied);
        Assert.Equal("invalid-targets", detachedAfterCommit.Reason);
        Assert.Single(committed);
        Assert.Equal("まゆ上げ", Assert.Single(animation.EvaluateNonZeroMorphs()).Name);

        // Part 2: real EditorMorphDockViewModel attached to EditorShellViewModel with detached morph.
        var shell = new EditorShellViewModel();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            var dockModel = CreateModel(
                ("まゆ上げ", "BrowUp", 1),
                ("笑い", "SmileEye", 2));
            var shellActor = shell.Workspace.AddModel(
                "detached-dock-fixture.pmx",
                EditorProjectWorkspace.CreateModelAsset(dockModel, "detached-dock-fixture.pmx", Token),
                ModelRole.Character);
            shell.Workspace.CommitMotion(shellActor, motion);
            shell.RefreshWorkspace(shellActor);

            dock.Attach(shell);
            shell.Animation.SetActor(
                shellActor,
                shell.Browser.SelectedModel!.PmxModel,
                shell.Workspace.Motions.Single(item => item.ObjectId == shellActor).Motion,
                shell.Browser.SelectedModel.Name,
                detachment);
            dock.Refresh();

            var ownedSlot = dock.FindSlot(0)!;
            var detachedSlot = dock.FindSlot(1)!;
            Assert.True(ownedSlot.CanEdit);
            Assert.True(ownedSlot.CanRegister);
            Assert.False(detachedSlot.CanEdit);
            Assert.False(detachedSlot.CanRegister);
            Assert.Equal(0m, detachedSlot.Weight);
            Assert.Equal(1, dock.NonZeroMorphCount);

            // Attempted weight write and single-slot register on detached slot must be rejected cleanly.
            detachedSlot.Weight = 0.45m;
            Assert.Equal(0m, detachedSlot.Weight);
            Assert.False(detachedSlot.HasDraft);
            Assert.Equal(0, dock.MorphDraftCount);
            Assert.False(await dock.RegisterMorphAsync(1));

            // Group weight on Eye column (containing only detached "笑い") must also stay rejected.
            Assert.False(dock.Groups[1].CanEdit);
            Assert.False(dock.Groups[1].CanRegister);
            dock.Groups[1].Weight = 0.65m;
            Assert.Equal(0m, dock.Groups[1].Weight);
            Assert.Equal(0, dock.MorphDraftCount);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task LocalizationSwitchUpdatesCategoryLabelsAndPreservesAuthoredMorphNames() => await session.Dispatch(() =>
    {
        var (shell, _) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        string previousLanguage = EditorLocalization.CurrentLanguage;
        try
        {
            dock.Attach(shell);
            int groupLabelNotifications = 0;
            int slotCategoryNotifications = 0;
            var browGroup = dock.Groups[0];
            var browSlot = dock.FindSlot(0)!;
            browGroup.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorMorphCategoryGroupViewModel.Label))
                    groupLabelNotifications++;
            };
            browSlot.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorMorphSlotViewModel.CategoryLabel))
                    slotCategoryNotifications++;
            };

            var observedBrowLabels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string language in new[] { "en", "ja", "zh-CN" })
            {
                EditorLocalization.SetLanguage(language);
                Assert.False(string.IsNullOrWhiteSpace(browGroup.Label));
                Assert.Equal(browGroup.Label, browSlot.CategoryLabel);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.Morph.Brow"), dock.Groups[0].Label);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.Morph.Eye"), dock.Groups[1].Label);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.Morph.Mouth"), dock.Groups[2].Label);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.Morph.Other"), dock.Groups[3].Label);
                Assert.Equal(dock.Groups[1].Label, dock.FindSlot(1)!.CategoryLabel);
                Assert.Equal(dock.Groups[2].Label, dock.FindSlot(3)!.CategoryLabel);
                Assert.Equal(dock.Groups[3].Label, dock.FindSlot(4)!.CategoryLabel);
                Assert.Equal("まゆ上げ", browSlot.Name);
                Assert.Equal("BrowUp", browSlot.EnglishName);
                observedBrowLabels[language] = browGroup.Label;
            }

            Assert.True(groupLabelNotifications >= 2);
            Assert.True(slotCategoryNotifications >= 2);
            Assert.NotEqual(observedBrowLabels["en"], observedBrowLabels["zh-CN"]);
            Assert.NotEqual(observedBrowLabels["en"], observedBrowLabels["ja"]);
            return true;
        }
        finally
        {
            EditorLocalization.SetLanguage(previousLanguage);
            shell.Dispose();
        }
    }, Token);

    [Fact]
    public async Task BatchRegistrationRejectsOutOfRangeNonFiniteAndHandlesNegativeZeroAndDuplicateNames() => await session.Dispatch(async () =>
    {
        var model = CreateModel(
            ("DupMorph", "DupA", 1),
            ("DupMorph", "DupB", 2),
            ("UniqueMorph", "Unique", 3));
        var animation = new EditorAnimationViewModel();
        var committed = new List<VmdMotion>();
        animation.CommitMotion = (_, next) => committed.Add(next);
        animation.SetActor(Guid.NewGuid(), model, new VmdMotion(), "BoundaryFixture");

        // Negative frame passed directly to public static evaluator clamps safely to frame 0.
        var clamped = EditorMorphBatchTransactionCoordinator.EvaluateMorphWeights(
            model,
            new VmdMotion { MorphKeyframes = [new() { MorphName = "UniqueMorph", Frame = 0, Weight = 0.4f }] },
            frame: -5,
            (int _, out decimal? w) => { w = null; return false; });
        Assert.Equal(0.4f, clamped.Single(entry => entry.Index == 2).Weight, 5);

        // Empty, negative, out-of-range, NaN, +Infinity, and -Infinity targets must all be rejected.
        foreach (var invalid in new (int Index, float Weight)[][]
        {
            [],
            [(-1, 0.5f)],
            [(3, 0.5f)],
            [(0, float.NaN)],
            [(0, float.PositiveInfinity)],
            [(0, float.NegativeInfinity)]
        })
        {
            var rejected = await animation.RegisterMorphBatchAsync(invalid);
            Assert.False(rejected.Applied);
            Assert.Equal("invalid-targets", rejected.Reason);
        }
        Assert.Empty(committed);

        // -0.0f must normalize to +0.0f (positive zero).
        var negZero = await animation.RegisterMorphBatchAsync([(2, -0.0f)]);
        Assert.True(negZero.Applied);
        Assert.Single(committed);
        var zeroKey = Assert.Single(committed[0].MorphKeyframes);
        Assert.Equal(0f, zeroKey.Weight);
        Assert.False(float.IsNegative(zeroKey.Weight));

        // Duplicate PMX morph names in one batch must deduplicate to a single (MorphName, Frame) keyframe.
        animation.CurrentFrame = 2;
        var dedup = await animation.RegisterMorphBatchAsync([(0, 0.3f), (1, 0.7f)]);
        Assert.True(dedup.Applied);
        Assert.Equal([0], dedup.RegisteredIndices);
        Assert.Equal(2, committed.Count);
        var dupKeys = committed[1].MorphKeyframes.Where(key => key.Frame == 2 && key.MorphName == "DupMorph").ToArray();
        var singleDup = Assert.Single(dupKeys);
        Assert.Equal(0.3f, singleDup.Weight, 5);
        return true;
    }, Token);

    [Fact]
    public async Task BatchRegistrationHandlesOverwriteCancelSuspendedContextSwitchAndCommitException() => await session.Dispatch(async () =>
    {
        var modelA = CreateModel(("まゆ上げ", "BrowUp", 1), ("笑い", "Smile", 2));
        var modelB = CreateModel(("別モデル", "Other", 1));
        var actorA = Guid.NewGuid();
        var actorB = Guid.NewGuid();
        var initialMotion = new VmdMotion
        {
            MorphKeyframes = [new() { MorphName = "まゆ上げ", Frame = 0, Weight = 0.25f }]
        };

        var animation = new EditorAnimationViewModel();
        var committed = new List<VmdMotion>();
        animation.CommitMotion = (_, next) => committed.Add(next);
        animation.SetActor(actorA, modelA, initialMotion, "ActorA");

        // 1. Overwrite confirmation canceled -> not committed, draft & existing keyframe intact.
        Assert.True(animation.TrySetMorphDraftWeight(0, 0.90m));
        animation.ConfirmOverwriteAsync = _ => Task.FromResult(false);
        var canceled = await animation.RegisterMorphBatchAsync([(0, 0.90f)]);
        Assert.False(canceled.Applied);
        Assert.Equal("not-committed", canceled.Reason);
        Assert.Empty(committed);
        Assert.Equal(1, animation.CurrentFrameMorphDraftCount);
        Assert.False(animation.IsBusy);

        // 2. Frame change while awaiting overwrite confirmation -> aborted cleanly, zero commits.
        var frameGate = new TaskCompletionSource<bool>();
        animation.ConfirmOverwriteAsync = _ => frameGate.Task;
        var frameTask = animation.RegisterMorphBatchAsync([(0, 0.90f)]);
        Assert.True(animation.IsBusy);
        animation.CurrentFrame = 4;
        frameGate.SetResult(true);
        var frameSwitched = await frameTask;
        Assert.False(frameSwitched.Applied);
        Assert.Equal("not-committed", frameSwitched.Reason);
        Assert.Empty(committed);
        Assert.False(animation.IsBusy);

        // 3. Actor switch while awaiting overwrite confirmation -> aborted cleanly, zero commits.
        animation.CurrentFrame = 0;
        var actorGate = new TaskCompletionSource<bool>();
        animation.ConfirmOverwriteAsync = _ => actorGate.Task;
        var actorTask = animation.RegisterMorphBatchAsync([(0, 0.90f)]);
        Assert.True(animation.IsBusy);
        animation.SetActor(actorB, modelB, new VmdMotion(), "ActorB");
        actorGate.SetResult(true);
        var actorSwitched = await actorTask;
        Assert.False(actorSwitched.Applied);
        Assert.Equal("not-committed", actorSwitched.Reason);
        Assert.Empty(committed);
        Assert.False(animation.IsBusy);

        // 4. CommitMotion throws exception -> rollback, IsBusy reset, drafts preserved, and preservingRegisterDrafts reset.
        animation.SetActor(actorA, modelA, initialMotion, "ActorA");
        animation.CurrentFrame = 3;
        Assert.True(animation.TrySetMorphDraftWeight(1, 0.65m));
        animation.ConfirmOverwriteAsync = _ => Task.FromResult(true);
        animation.CommitMotion = (_, _) => throw new InvalidOperationException("commit failed");
        var failed = await animation.RegisterMorphBatchAsync([(1, 0.65f)]);
        Assert.False(failed.Applied);
        Assert.Equal("not-committed", failed.Reason);
        Assert.False(animation.IsBusy);
        Assert.Equal(1, animation.CurrentFrameMorphDraftCount);
        Assert.True(animation.HasAnyDraft);

        // Verify preservingRegisterDrafts was properly reset in finally by confirming InvalidateDrafts works.
        animation.InvalidateDrafts();
        Assert.Equal(0, animation.CurrentFrameMorphDraftCount);
        Assert.False(animation.HasAnyDraft);
        return true;
    }, Token);

    [Fact]
    public async Task ZeroNonZeroMorphDraftsSupportsSingleStepUndoRedoAndRespectsSceneSelectionGate() => await session.Dispatch(() =>
    {
        var (shell, _) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            dock.Attach(shell);
            shell.CurrentFrame = 4;

            // Leave a bone draft at frame 4 and a morph draft at frame 12 that must remain untouched.
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 0;
            shell.Animation.PositionX = 1.25m;
            dock.FindSlot(0)!.Weight = 0.35m;

            shell.CurrentFrame = 12;
            dock.FindSlot(4)!.Weight = 0.60m;

            shell.CurrentFrame = 4;
            Assert.Equal(1, dock.MorphDraftCount);
            Assert.Equal(3, dock.NonZeroMorphCount); // slot 0 (0.35 draft), slot 1 (0.4 curve), slot 3 (0.6 curve)

            // Scene selection mode must block both ClearMorphDrafts and ZeroNonZeroMorphDrafts.
            shell.SceneSelectionIndex = 1;
            Assert.False(dock.CanClearMorphDrafts);
            Assert.False(dock.CanRegisterNonZeroMorphs);
            Assert.False(dock.CanZeroNonZeroMorphs);
            Assert.False(dock.ZeroNonZeroMorphDrafts().Cleared);
            Assert.False(dock.ClearMorphDrafts().Cleared);
            Assert.Equal(1, dock.MorphDraftCount);
            Assert.Equal(0.35m, dock.FindSlot(0)!.Weight);

            // Return to animation inspector and zero all non-zero morph drafts in one undoable step.
            shell.SceneSelectionIndex = -1;
            Assert.True(dock.CanClearMorphDrafts);
            var zeroed = dock.ZeroNonZeroMorphDrafts();
            Assert.True(zeroed.Cleared);
            Assert.Equal(3, zeroed.ClearedCount);
            Assert.Equal([0, 1, 3], zeroed.ClearedIndices);
            Assert.True(zeroed.RecordedUndoStep);
            Assert.Equal(3, dock.MorphDraftCount);
            Assert.Equal(0, dock.NonZeroMorphCount);
            Assert.Equal(0m, dock.FindSlot(0)!.Weight);
            Assert.Equal(0m, dock.FindSlot(1)!.Weight);
            Assert.Equal(0m, dock.FindSlot(3)!.Weight);
            Assert.True(dock.FindSlot(0)!.HasDraft);
            Assert.True(dock.FindSlot(1)!.HasDraft);
            Assert.True(dock.FindSlot(3)!.HasDraft);
            Assert.Equal(1.25f, Assert.Single(shell.Animation.SnapshotDrafts(), draft => draft.BoneIndex == 0).Translation.X, 5);
            Assert.Contains(12, shell.Animation.DraftFrames);

            // Single-step Undo restores slot 0's prior draft (0.35m) and removes draft slots for curve-only morphs 1 and 3.
            Assert.True(shell.Workspace.Undo());
            Assert.Equal(1, dock.MorphDraftCount);
            Assert.Equal(0.35m, dock.FindSlot(0)!.Weight);
            Assert.True(dock.FindSlot(0)!.HasDraft);
            Assert.Equal(0.4m, dock.FindSlot(1)!.Weight);
            Assert.False(dock.FindSlot(1)!.HasDraft);
            Assert.Equal(0.6m, dock.FindSlot(3)!.Weight);
            Assert.False(dock.FindSlot(3)!.HasDraft);

            // Single-step Redo re-applies 0m drafts on slots 0, 1, 3.
            Assert.True(shell.Workspace.Redo());
            Assert.Equal(3, dock.MorphDraftCount);
            Assert.Equal(0m, dock.FindSlot(0)!.Weight);
            Assert.Equal(0m, dock.FindSlot(1)!.Weight);
            Assert.Equal(0m, dock.FindSlot(3)!.Weight);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task RegisterMorphAsyncReturnsAccurateCommitResultForSuccessAndFailurePaths() => await session.Dispatch(async () =>
    {
        var (shell, actor) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            dock.Attach(shell);
            shell.CurrentFrame = 4;

            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 0;
            shell.Animation.PositionZ = 0.75m;

            dock.FindSlot(0)!.Weight = 0.55m;
            dock.FindSlot(2)!.Weight = 0.80m;

            // Success path: returns true, commits only slot 0, preserves slot 2 and bone 0 drafts.
            Assert.True(await dock.RegisterMorphAsync(0));
            var frame4Keys = shell.Workspace.Motions.Single(item => item.ObjectId == actor).Motion.MorphKeyframes
                .Where(key => key.Frame == 4).ToArray();
            var committedKey = Assert.Single(frame4Keys);
            Assert.Equal("まゆ上げ", committedKey.MorphName);
            Assert.Equal(0.55f, committedKey.Weight, 5);
            Assert.False(dock.FindSlot(0)!.HasDraft);
            Assert.True(dock.FindSlot(0)!.HasKeyframeAtCurrentFrame);
            Assert.True(dock.FindSlot(2)!.HasDraft);
            Assert.Equal(0.75f, Assert.Single(shell.Animation.SnapshotDrafts(), draft => draft.BoneIndex == 0).Translation.Z, 5);

            // Failure path 1: overwrite confirmation canceled -> MUST return false.
            dock.FindSlot(0)!.Weight = 0.90m;
            shell.Animation.ConfirmOverwriteAsync = _ => Task.FromResult(false);
            Assert.False(await dock.RegisterMorphAsync(0));
            Assert.Equal(0.55f, shell.Workspace.Motions.Single(item => item.ObjectId == actor).Motion.MorphKeyframes
                .Single(key => key.Frame == 4 && key.MorphName == "まゆ上げ").Weight, 5);
            Assert.Equal(0.90m, dock.FindSlot(0)!.Weight);
            Assert.True(dock.FindSlot(0)!.HasDraft);

            // Failure path 2: ValidateInput returns false -> MUST return false.
            shell.Animation.ConfirmOverwriteAsync = _ => Task.FromResult(true);
            shell.Animation.ValidateInput = () => false;
            Assert.False(await dock.RegisterMorphAsync(2));
            shell.Animation.ValidateInput = null;
            dock.Refresh();

            // Failure path 3: CommitMotion throws -> MUST return false and reset IsBusy.
            var originalCommit = shell.Animation.CommitMotion;
            shell.Animation.CommitMotion = (_, _) => throw new InvalidOperationException("commit error");
            Assert.False(await dock.RegisterMorphAsync(2));
            Assert.False(shell.Animation.IsBusy);
            shell.Animation.CommitMotion = originalCommit;

            // Failure path 4: SceneSelectionIndex >= 0 -> MUST return false.
            shell.SceneSelectionIndex = 0;
            Assert.False(await dock.RegisterMorphAsync(2));
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task CrossSlotWeightEditAvoidsIntermediateBounceAndRejectedEditsStaySyncedWithSourceOfTruth() => await session.Dispatch(() =>
    {
        var (shell, _) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            dock.Attach(shell);
            shell.CurrentFrame = 4;

            // Start with slot 0 selected.
            dock.FindSlot(0)!.Weight = 0.20m;
            Assert.Equal(0, shell.Animation.SelectedMorphIndex);

            var slot2 = dock.FindSlot(2)!;
            var eyeGroup = dock.Groups[1];
            var observedSlot2Weights = new List<decimal?>();
            var observedEyeGroupWeights = new List<decimal?>();
            slot2.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorMorphSlotViewModel.Weight))
                    observedSlot2Weights.Add(slot2.Weight);
            };
            eyeGroup.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorMorphCategoryGroupViewModel.Weight))
                    observedEyeGroupWeights.Add(eyeGroup.Weight);
            };

            // Cross-slot edit from slot 0 -> slot 2 must transition directly 0 -> 0.75 with zero bounce.
            slot2.Weight = 0.75m;
            Assert.Equal([0.75m], observedSlot2Weights);
            Assert.Equal([0.75m], observedEyeGroupWeights);
            Assert.Equal(2, shell.Animation.SelectedMorphIndex);
            Assert.True(slot2.HasDraft);

            // Cross-group edit via group.Weight must also avoid bounce.
            var mouthGroup = dock.Groups[2];
            var slot3 = dock.FindSlot(3)!;
            var observedSlot3Weights = new List<decimal?>();
            slot3.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorMorphSlotViewModel.Weight))
                    observedSlot3Weights.Add(slot3.Weight);
            };
            mouthGroup.Weight = 0.85m;
            Assert.Equal([0.85m], observedSlot3Weights);
            Assert.Equal(0.85m, mouthGroup.Weight);
            Assert.Equal(0.85m, slot3.Weight);

            // Rejected edit under scene selection must keep slot/group weight synced to source of truth.
            shell.SceneSelectionIndex = 0;
            Assert.False(slot2.CanEdit);
            slot2.Weight = 0.11m;
            eyeGroup.Weight = 0.11m;
            Assert.Equal(0.75m, slot2.Weight);
            Assert.Equal(0.75m, eyeGroup.Weight);

            // Rejected edit when animation loses its actor must refresh CanEdit to false and never retain dirty weight.
            shell.SceneSelectionIndex = -1;
            Assert.True(slot2.CanEdit);
            shell.Animation.SetActor(null, null, null);
            slot2.Weight = 0.22m;
            Assert.False(slot2.CanEdit);
            Assert.NotEqual(0.22m, slot2.Weight);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task InspectorBusyInvalidDraftEmptyModelAndDisposeLifecycleStaySynchronized() => await session.Dispatch(async () =>
    {
        var (shell, actor) = CreateShellWithFixture();
        using var dock = new EditorMorphDockViewModel();
        try
        {
            dock.Attach(shell);
            shell.CurrentFrame = 4;

            var slot1 = dock.FindSlot(1)!;
            Assert.True(dock.CanRegisterNonZeroMorphs);
            Assert.True(dock.RegisterNonZeroMorphsCommand.CanExecute(null));
            Assert.True(slot1.CanRegister);

            // 1. IsAnimationInspector toggle (SceneSelectionIndex) synchronizes batch & slot registration states.
            shell.SceneSelectionIndex = 2;
            Assert.False(shell.IsAnimationInspector);
            Assert.False(dock.CanRegisterNonZeroMorphs);
            Assert.False(dock.CanZeroNonZeroMorphs);
            Assert.False(dock.RegisterNonZeroMorphsCommand.CanExecute(null));
            Assert.False(slot1.CanEdit);
            Assert.False(slot1.CanRegister);

            shell.SceneSelectionIndex = -1;
            Assert.True(shell.IsAnimationInspector);
            Assert.True(dock.CanRegisterNonZeroMorphs);
            Assert.True(slot1.CanEdit);
            Assert.True(slot1.CanRegister);

            // 2. Animation.HasInvalidDrafts synchronization (null incomplete morph draft blocks batch registration).
            shell.Browser.HierarchyTab = 1;
            shell.Browser.SelectedMorphIndex = 0;
            shell.Animation.MorphWeight = null;
            Assert.True(shell.Animation.HasInvalidDrafts);
            Assert.False(dock.CanRegisterNonZeroMorphs);
            Assert.False(dock.FindSlot(0)!.CanRegister);

            shell.Animation.MorphWeight = 0.45m;
            Assert.False(shell.Animation.HasInvalidDrafts);
            Assert.True(dock.CanRegisterNonZeroMorphs);
            Assert.True(dock.FindSlot(0)!.CanRegister);

            // 3. Animation.IsBusy synchronization while awaiting overwrite confirmation.
            shell.CurrentFrame = 0; // frame 0 has existing "まばたき" key -> triggers ConfirmOverwriteAsync
            var busyGate = new TaskCompletionSource<bool>();
            shell.Animation.ConfirmOverwriteAsync = _ => busyGate.Task;
            var pendingReg = shell.Animation.RegisterMorphBatchAsync([(1, 0.5f)]);
            Assert.True(shell.Animation.IsBusy);
            Assert.False(dock.CanRegisterNonZeroMorphs);
            Assert.False(dock.FindSlot(1)!.CanEdit);
            busyGate.SetResult(false);
            await pendingReg;
            Assert.False(shell.Animation.IsBusy);
            Assert.True(dock.CanRegisterNonZeroMorphs);
            Assert.True(dock.FindSlot(1)!.CanEdit);

            // 4. Empty actor and zero-morph model transitions.
            shell.Workspace.RemoveModel(actor);
            shell.RefreshWorkspace();
            Assert.False(dock.HasActiveModel);
            Assert.Null(dock.ActiveActorId);
            Assert.Equal(string.Empty, dock.ActiveModelName);
            Assert.Empty(dock.Catalog);
            Assert.Empty(dock.FilteredSlots);
            Assert.False(dock.CanRegisterNonZeroMorphs);
            Assert.False(dock.CanClearMorphDrafts);

            var zeroMorphModel = CreateModel();
            var zeroMorphId = shell.Workspace.AddModel(
                "no-morphs.pmx",
                EditorProjectWorkspace.CreateModelAsset(zeroMorphModel, "no-morphs.pmx", Token),
                ModelRole.Character);
            shell.RefreshWorkspace(zeroMorphId);
            Assert.True(dock.HasActiveModel);
            Assert.Equal(zeroMorphId, dock.ActiveActorId);
            Assert.Empty(dock.Catalog);
            Assert.False(dock.CanRegisterNonZeroMorphs);

            // 5. Detach & Dispose prevent ghost notifications and reject re-Attach with ObjectDisposedException.
            int dockEventsAfterDetach = 0;
            dock.PropertyChanged += (_, _) => dockEventsAfterDetach++;
            dock.Detach();
            dockEventsAfterDetach = 0;

            shell.CurrentFrame = 9;
            shell.SceneSelectionIndex = 1;
            shell.Browser.SelectedModel = null;
            Assert.Equal(0, dockEventsAfterDetach);

            dock.Dispose();
            dock.Dispose(); // idempotent
            Assert.Throws<ObjectDisposedException>(() => dock.Attach(shell));
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    private static (EditorShellViewModel Shell, Guid ActorId) CreateShellWithFixture()
    {
        var model = CreateModel(
            ("まゆ上げ", "BrowUp", 1),
            ("まばたき", "Blink", 2),
            ("笑い", "SmileEye", 2),
            ("あ", "VowelA", 3),
            ("赤面", "Blush", 4),
            ("base_hidden", "BaseHidden", 0));

        var shell = new EditorShellViewModel();
        var path = "morph-dock-fixture.pmx";
        var id = shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path, Token), ModelRole.Character);
        shell.Workspace.CommitMotion(id, new VmdMotion
        {
            MorphKeyframes =
            [
                new() { MorphName = "まばたき", Frame = 0, Weight = 0.0f },
                new() { MorphName = "まばたき", Frame = 10, Weight = 1.0f },
                new() { MorphName = "あ", Frame = 0, Weight = 0.2f },
                new() { MorphName = "あ", Frame = 8, Weight = 1.0f }
            ]
        });
        shell.RefreshWorkspace(id);
        return (shell, id);
    }

    private static PmxModel CreateModel(params (string Name, string EnglishName, byte Panel)[] morphSpecs)
    {
        var morphs = morphSpecs.Select(spec => new PmxMorph
        {
            Name = spec.Name,
            EnglishName = spec.EnglishName,
            ControlPanel = spec.Panel,
            Type = PmxMorphType.Position,
            PositionOffsets = [new(0, Vector3.UnitY)]
        }).ToArray();

        return MorphApplicationTests.Model(morphs);
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
