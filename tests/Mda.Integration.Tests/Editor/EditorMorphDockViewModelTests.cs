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
    public async Task DetachedMorphsCannotBeEditedOrBatchRegistered() => await session.Dispatch(() =>
    {
        var model = CreateModel(
            ("まゆ上げ", "BrowUp", 1),
            ("笑い", "SmileEye", 2));
        var animation = new EditorAnimationViewModel();
        var detachment = new SceneMotionDetachment([], ["笑い"], [], []);
        var motion = new VmdMotion
        {
            MorphKeyframes =
            [
                new() { MorphName = "まゆ上げ", Frame = 0, Weight = 0.5f },
                new() { MorphName = "笑い", Frame = 0, Weight = 0.8f }
            ]
        };
        animation.SetActor(Guid.NewGuid(), model, motion, "Fixture", detachment);

        var nonZero = animation.EvaluateNonZeroMorphs();
        var only = Assert.Single(nonZero);
        Assert.Equal("まゆ上げ", only.Name);
        Assert.Equal(0.5f, only.Weight, 5);
        Assert.False(animation.TrySetMorphDraftWeight(1, 0.25m));
        return true;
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
            foreach (string language in new[] { "en", "ja", "zh-CN" })
            {
                EditorLocalization.SetLanguage(language);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.Morph.Brow"), dock.Groups[0].Label);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.Morph.Eye"), dock.Groups[1].Label);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.Morph.Mouth"), dock.Groups[2].Label);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.Morph.Other"), dock.Groups[3].Label);
                Assert.Equal("まゆ上げ", dock.FindSlot(0)!.Name);
                Assert.Equal("BrowUp", dock.FindSlot(0)!.EnglishName);
            }
            return true;
        }
        finally
        {
            EditorLocalization.SetLanguage(previousLanguage);
            shell.Dispose();
        }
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
