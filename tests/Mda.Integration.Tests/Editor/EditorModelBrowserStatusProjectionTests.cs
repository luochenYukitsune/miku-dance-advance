// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorModelBrowserStatusProjectionTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WindowProjectsBoneAndMorphBadgesAfterFrameAndTabChanges() => await session.Dispatch(() =>
    {
        var (shell, _) = CreateShellWithFixture();
        var window = new EditorWindow(false) { Width = 1480, Height = 940 };
        window.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true;
        try
        {
            window.DataContext = shell;
            window.Show();
            shell.Browser.IsHierarchyExpanded = true;
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 1;
            shell.CurrentFrame = 4;
            Flush();
            var left = FindLeaf(shell.Browser.BoneGroups, 1);
            Assert.Contains("ikEnabled", Badge(left, "IkBadge").Classes);
            shell.CurrentFrame = 5;
            shell.Animation.PositionX = 1.25m;
            Flush();
            Assert.DoesNotContain("ikEnabled", Badge(left, "IkBadge").Classes);
            Assert.Contains("ikEnabled", Badge(FindLeaf(shell.Browser.BoneGroups, 2), "IkBadge").Classes);
            Assert.True(Badge(left, "DraftBadge").IsEffectivelyVisible);
            Assert.False(Badge(left, "KeyframeBadge").IsEffectivelyVisible);

            shell.Browser.HierarchyTab = 1;
            shell.Browser.SelectedMorphIndex = 1;
            shell.Animation.MorphWeight = .65m;
            Flush();
            var blink = FindLeaf(shell.Browser.MorphGroups, 0);
            var smile = FindLeaf(shell.Browser.MorphGroups, 1);
            Assert.True(Badge(blink, "KeyframeBadge").IsEffectivelyVisible);
            Assert.False(Badge(blink, "DraftBadge").IsEffectivelyVisible);
            Assert.True(Badge(smile, "DraftBadge").IsEffectivelyVisible);
            Assert.Equal("笑い", shell.MorphDock.Groups[1].Selected!.DisplayName);
            if (Environment.GetEnvironmentVariable("MDA_WORKBENCH_LAYOUT_EVIDENCE") is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
                foreach (int width in new[] { 1480, 1100 })
                {
                    window.Width = width;
                    window.Height = width == 1480 ? 940 : 720;
                    Flush();
                    using var frame = HeadlessTestHost.CaptureLayoutFrame(window);
                    Assert.NotNull(frame);
                    frame.Save(Path.Combine(directory, $"animation-badges-{width}.png"));
                }
            }

            shell.CurrentFrame = 6;
            Flush();
            Assert.False(Badge(blink, "KeyframeBadge").IsEffectivelyVisible);
            Assert.False(Badge(smile, "DraftBadge").IsEffectivelyVisible);
        }
        finally
        {
            window.DataContext = null;
            window.Close();
            shell.Dispose();
            Dispatcher.UIThread.RunJobs();
        }
        return true;

        Control Badge(EditorElementNode node, string name) => window.GetVisualDescendants().OfType<Control>()
            .Single(control => control.Name == name && ReferenceEquals(control.DataContext, node));

        void Flush()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }, Token);

    [Fact]
    public async Task ProjectsHandCalculatedDraftKeyframeAndIkIndicatorsWithGroupRollups() => await session.Dispatch(() =>
    {
        var (shell, _) = CreateShellWithFixture();
        try
        {
            // Frame 4: before frame-5 bone/morph/IK keyframes; both IK bones default enabled.
            shell.CurrentFrame = 4;
            shell.Browser.SyncStatusProjection(shell.Animation);

            var centerAt4 = FindLeaf(shell.Browser.BoneGroups, 0);
            var leftIkAt4 = FindLeaf(shell.Browser.BoneGroups, 1);
            var rightIkAt4 = FindLeaf(shell.Browser.BoneGroups, 2);
            var hairAt4 = FindLeaf(shell.Browser.BoneGroups, 3);
            Assert.False(centerAt4.HasKeyframeAtCurrentFrame);
            Assert.False(centerAt4.HasDraft);
            Assert.False(centerAt4.IsIkBone);
            Assert.Null(centerAt4.IsIkEnabledAtCurrentFrame);
            Assert.True(leftIkAt4.IsIkBone);
            Assert.True(leftIkAt4.IsIkEnabledAtCurrentFrame);
            Assert.False(leftIkAt4.HasDraft);
            Assert.True(rightIkAt4.IsIkBone);
            Assert.True(rightIkAt4.IsIkEnabledAtCurrentFrame);
            Assert.False(hairAt4.HasStatusIndicator);

            // Frame 5: bone "センター" & morph "まばたき" keyed; "左足ＩＫ" disabled by IK keyframe.
            // Add unregistered bone draft on "左足ＩＫ" (index 1) and morph draft on "笑い" (index 1).
            shell.CurrentFrame = 5;
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 1;
            shell.Animation.PositionX = 1.25m;
            shell.Browser.HierarchyTab = 1;
            shell.Browser.SelectedMorphIndex = 1;
            shell.Animation.MorphWeight = 0.65m;

            shell.Browser.SyncStatusProjection(shell.Animation);

            var center = FindLeaf(shell.Browser.BoneGroups, 0);
            var leftIk = FindLeaf(shell.Browser.BoneGroups, 1);
            var rightIk = FindLeaf(shell.Browser.BoneGroups, 2);
            var hair = FindLeaf(shell.Browser.BoneGroups, 3);

            Assert.True(center.HasKeyframeAtCurrentFrame);
            Assert.False(center.HasDraft);
            Assert.False(center.IsIkBone);
            Assert.Equal(EditorElementStatusFlags.HasKeyframeAtCurrentFrame, center.StatusFlags);

            Assert.True(leftIk.HasDraft);
            Assert.False(leftIk.HasKeyframeAtCurrentFrame);
            Assert.True(leftIk.IsIkBone);
            Assert.False(leftIk.IsIkEnabledAtCurrentFrame);
            Assert.Equal(
                EditorElementStatusFlags.HasDraft | EditorElementStatusFlags.IsIkBone | EditorElementStatusFlags.IkDisabledAtCurrentFrame,
                leftIk.StatusFlags);

            Assert.False(rightIk.HasDraft);
            Assert.False(rightIk.HasKeyframeAtCurrentFrame);
            Assert.True(rightIk.IsIkBone);
            Assert.True(rightIk.IsIkEnabledAtCurrentFrame);
            Assert.Equal(EditorElementStatusFlags.IsIkBone, rightIk.StatusFlags);

            Assert.False(hair.HasStatusIndicator);

            var legsGroup = shell.Browser.BoneGroups.Single(group => group.DisplayName == "足");
            Assert.Equal(1, legsGroup.DraftChildCount);
            Assert.Equal(0, legsGroup.KeyframeChildCount);
            Assert.Equal(2, legsGroup.IkChildCount);
            Assert.True(legsGroup.HasDraft);
            Assert.False(legsGroup.HasKeyframeAtCurrentFrame);
            Assert.False(legsGroup.IsIkBone);
            Assert.True(legsGroup.HasStatusIndicator);

            var blink = FindLeaf(shell.Browser.MorphGroups, 0);
            var smile = FindLeaf(shell.Browser.MorphGroups, 1);
            var blush = FindLeaf(shell.Browser.MorphGroups, 2);
            Assert.True(blink.HasKeyframeAtCurrentFrame);
            Assert.False(blink.HasDraft);
            Assert.False(blink.IsIkBone);
            Assert.True(smile.HasDraft);
            Assert.False(smile.HasKeyframeAtCurrentFrame);
            Assert.False(blush.HasStatusIndicator);

            var exprGroup = shell.Browser.MorphGroups.Single(group => group.DisplayName == "表情");
            Assert.Equal(1, exprGroup.DraftChildCount);
            Assert.Equal(1, exprGroup.KeyframeChildCount);
            Assert.Equal(0, exprGroup.IkChildCount);
            Assert.True(exprGroup.HasDraft);
            Assert.True(exprGroup.HasKeyframeAtCurrentFrame);

            // Frame 6: IK switch at frame 5 stays held (step continuation) while frame-5 bone/morph keyframes are no longer current.
            shell.CurrentFrame = 6;
            shell.Browser.SyncStatusProjection(shell.Animation);
            var centerAt6 = FindLeaf(shell.Browser.BoneGroups, 0);
            var leftIkAt6 = FindLeaf(shell.Browser.BoneGroups, 1);
            var rightIkAt6 = FindLeaf(shell.Browser.BoneGroups, 2);
            Assert.False(centerAt6.HasKeyframeAtCurrentFrame);
            Assert.True(leftIkAt6.IsIkBone);
            Assert.False(leftIkAt6.IsIkEnabledAtCurrentFrame);
            Assert.Equal(EditorElementStatusFlags.IsIkBone | EditorElementStatusFlags.IkDisabledAtCurrentFrame, leftIkAt6.StatusFlags);
            Assert.True(rightIkAt6.IsIkBone);
            Assert.True(rightIkAt6.IsIkEnabledAtCurrentFrame);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task StatusProjectionIsStrictlyReadOnlyAndNeverDirtiesWorkspace() => await session.Dispatch(() =>
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "mda-browser-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var shell = new EditorShellViewModel();
        try
        {
            shell.Workspace.PackageCacheDirectory = Path.Combine(tempDir, "cache");
            var model = CreateFixtureModel();
            string modelPath = Path.Combine(tempDir, "browser-status-fixture.pmx");
            File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));
            var actor = shell.Workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(model, modelPath, Token), ModelRole.Character);
            shell.Workspace.CommitMotion(actor, CreateFixtureMotion());

            // Save and reopen so the workspace starts strictly clean with empty Undo/Redo history.
            string projectPath = Path.Combine(tempDir, "browser-status-fixture.pma");
            shell.Workspace.Save(projectPath, Token);
            shell.Workspace.New();
            shell.Workspace.Open(projectPath, Token);
            shell.RefreshWorkspace();
            actor = shell.Browser.SelectedModel!.ObjectId;

            var motionBefore = shell.Workspace.Motions.Single(item => item.ObjectId == actor).Motion;
            bool dirtyBefore = shell.Workspace.IsDirty;
            Assert.False(dirtyBefore);
            Assert.False(shell.Workspace.CanUndo);
            Assert.False(shell.Workspace.CanRedo);

            shell.CurrentFrame = 5;
            shell.Browser.SyncStatusProjection(shell.Animation);

            shell.Browser.BoneSearchText = "Center";
            var locateBone = shell.Browser.LocateBone(1, clearSearchIfHidden: true);
            Assert.True(locateBone.Found);
            Assert.True(locateBone.ClearedSearch);

            shell.Browser.MorphSearchText = "Blush";
            var locateMorph = shell.Browser.LocateMorph(1, clearSearchIfHidden: true);
            Assert.True(locateMorph.Found);
            Assert.True(locateMorph.ClearedSearch);

            var locateSelected = shell.Browser.LocateSelectedTarget(clearSearchIfHidden: true);
            Assert.True(locateSelected.Found);

            shell.Browser.BoneSearchText = "IK";
            shell.Browser.BoneSearchText = string.Empty;
            shell.Browser.MorphSearchText = "Smile";
            shell.Browser.MorphSearchText = string.Empty;
            shell.Browser.SyncStatusProjection(shell.Animation);

            Assert.False(shell.Workspace.IsDirty);
            Assert.False(shell.Workspace.CanUndo);
            Assert.False(shell.Workspace.CanRedo);
            Assert.Same(motionBefore, shell.Workspace.Motions.Single(item => item.ObjectId == actor).Motion);
            Assert.Empty(shell.Animation.DraftFrames);
            return true;
        }
        finally
        {
            shell.Dispose();
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }, Token);

    [Fact]
    public async Task LocateSelectedTargetExpandsCollapsedGroupAndClearsObstructingSearch() => await session.Dispatch(() =>
    {
        var (shell, _) = CreateShellWithFixture();
        try
        {
            var legsGroup = shell.Browser.BoneGroups.Single(group => group.DisplayName == "足");
            legsGroup.IsExpanded = false;
            shell.Browser.IsHierarchyExpanded = false;
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 1;
            shell.Browser.BoneSearchText = "Center";
            Assert.DoesNotContain(shell.Browser.BoneGroups.SelectMany(g => g.Children), node => node.Index == 1);

            var boneLocate = shell.Browser.LocateSelectedTarget(clearSearchIfHidden: true);
            Assert.True(boneLocate.Found);
            Assert.True(boneLocate.ClearedSearch);
            Assert.Equal(0, boneLocate.HierarchyTab);
            Assert.Equal(string.Empty, shell.Browser.BoneSearchText);
            Assert.True(shell.Browser.IsHierarchyExpanded);
            Assert.NotNull(boneLocate.Group);
            Assert.True(boneLocate.Group!.IsExpanded);
            Assert.Equal(1, boneLocate.Target!.Index);

            var exprGroup = shell.Browser.MorphGroups.Single(group => group.DisplayName == "表情");
            exprGroup.IsExpanded = false;
            shell.Browser.MorphSearchText = "Blush";
            var morphLocate = shell.Browser.LocateMorph(1, clearSearchIfHidden: true);
            Assert.True(morphLocate.Found);
            Assert.True(morphLocate.ClearedSearch);
            Assert.Equal(1, morphLocate.HierarchyTab);
            Assert.Equal(string.Empty, shell.Browser.MorphSearchText);
            Assert.True(morphLocate.Group!.IsExpanded);
            Assert.Equal("笑い", morphLocate.Target!.DisplayName);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task LanguageSwitchPreservesAuthoredNamesAndStatusIndicators() => await session.Dispatch(() =>
    {
        var (shell, _) = CreateShellWithFixture();
        string previousLanguage = EditorLocalization.CurrentLanguage;
        try
        {
            shell.CurrentFrame = 5;
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 1;
            shell.Animation.PositionX = 0.5m;
            shell.Browser.HierarchyTab = 1;
            shell.Browser.SelectedMorphIndex = 1;
            shell.Animation.MorphWeight = 0.8m;
            shell.Browser.SyncStatusProjection(shell.Animation);

            foreach (string language in new[] { "en", "ja", "zh-CN" })
            {
                EditorLocalization.SetLanguage(language);

                var center = FindLeaf(shell.Browser.BoneGroups, 0);
                var leftIk = FindLeaf(shell.Browser.BoneGroups, 1);
                var blink = FindLeaf(shell.Browser.MorphGroups, 0);
                var smile = FindLeaf(shell.Browser.MorphGroups, 1);

                // Authored PMX bone/morph names must remain untranslated across language switches.
                Assert.Equal("センター", center.DisplayName);
                Assert.Equal("Center", center.EnglishName);
                Assert.Equal("左足ＩＫ", leftIk.DisplayName);
                Assert.Equal("LeftLegIK", leftIk.EnglishName);
                Assert.Equal("まばたき", blink.DisplayName);
                Assert.Equal("笑い", smile.DisplayName);

                // Read-only status indicators must survive localization rebuilds intact.
                Assert.True(center.HasKeyframeAtCurrentFrame);
                Assert.True(leftIk.IsIkBone);
                Assert.False(leftIk.IsIkEnabledAtCurrentFrame);
                Assert.True(leftIk.HasDraft);
                Assert.True(blink.HasKeyframeAtCurrentFrame);
                Assert.True(smile.HasDraft);

                // Filtered search groups also preserve rollup counts.
                shell.Browser.BoneSearchText = "IK";
                var filteredLegs = Assert.Single(shell.Browser.BoneGroups);
                Assert.Equal(1, filteredLegs.DraftChildCount);
                Assert.Equal(2, filteredLegs.IkChildCount);
                shell.Browser.BoneSearchText = string.Empty;
            }
            return true;
        }
        finally
        {
            EditorLocalization.SetLanguage(previousLanguage);
            shell.Dispose();
        }
    }, Token);

    [Fact]
    public async Task BoneEditingSpaceToggleUpdatesControllerWithoutDirtyingWorkspace() => await session.Dispatch(() =>
    {
        var shell = new EditorShellViewModel();
        try
        {
            int changedCount = 0;
            var controller = new EditorBoneViewportController(shell, () => { });
            controller.Changed += (_, _) => changedCount++;

            Assert.Equal(BoneEditingSpace.Local, controller.EditingSpace);
            Assert.False(shell.Workspace.IsDirty);
            Assert.False(shell.Workspace.CanUndo);

            controller.EditingSpace = BoneEditingSpace.Global;
            Assert.Equal(BoneEditingSpace.Global, controller.EditingSpace);
            Assert.Equal(1, changedCount);
            Assert.False(shell.Workspace.IsDirty);
            Assert.False(shell.Workspace.CanUndo);

            controller.EditingSpace = BoneEditingSpace.Local;
            Assert.Equal(BoneEditingSpace.Local, controller.EditingSpace);
            Assert.Equal(2, changedCount);
            Assert.False(shell.Workspace.IsDirty);
            Assert.False(shell.Workspace.CanUndo);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task ReplacingModelWithSameObjectIdResetsStatusSnapshotAndNotifiesPropertyChanged() => await session.Dispatch(() =>
    {
        var (shell, actor) = CreateShellWithFixture();
        try
        {
            shell.CurrentFrame = 5;
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 1;
            shell.Animation.PositionX = 1.0m;
            shell.Browser.HierarchyTab = 1;
            shell.Browser.SelectedMorphIndex = 1;
            shell.Animation.MorphWeight = 0.6m;
            shell.Browser.SyncStatusProjection(shell.Animation);

            Assert.True(FindLeaf(shell.Browser.BoneGroups, 1).IsIkBone);
            Assert.True(FindLeaf(shell.Browser.BoneGroups, 1).HasDraft);
            Assert.False(FindLeaf(shell.Browser.BoneGroups, 1).IsIkEnabledAtCurrentFrame);
            Assert.True(FindLeaf(shell.Browser.MorphGroups, 1).HasDraft);

            int statusSnapshotNotifications = 0;
            shell.Browser.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorModelBrowserViewModel.StatusSnapshot))
                    statusSnapshotNotifications++;
            };

            // Replace the PmxModel instance under the EXACT SAME ObjectId (index 1 is now a regular non-IK bone).
            var editableFlags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl;
            var replacementModel = CreateSimpleModel(
                "ReplacedModel",
                [
                    new PmxBone { Name = "Root", EnglishName = "Root", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = editableFlags },
                    new PmxBone { Name = "UpperBody", EnglishName = "UpperBody", Position = Vector3.UnitY, ParentIndex = 0, DeformDepth = 0, Flags = editableFlags }
                ],
                [
                    new PmxMorph { Name = "NewMorph", EnglishName = "NewMorph", ControlPanel = 2, Type = PmxMorphType.Position, PositionOffsets = [new(0, Vector3.UnitY)] }
                ]);

            var existingObject = shell.Workspace.Session!.Objects.Single(item => item.Id == actor);
            shell.Browser.Refresh(
                [new SceneActorMotion(actor, replacementModel, new VmdMotion())],
                [existingObject with { Name = "ReplacedModel", SourcePath = "replaced.pmx" }],
                preferredId: actor);

            Assert.Equal(1, statusSnapshotNotifications);
            Assert.Equal(actor, shell.Browser.StatusSnapshot.ObjectId);
            Assert.Equal(0, shell.Browser.StatusSnapshot.Frame);

            var replacedBone1 = FindLeaf(shell.Browser.BoneGroups, 1);
            Assert.Equal("UpperBody", replacedBone1.DisplayName);
            Assert.False(replacedBone1.IsIkBone);
            Assert.Null(replacedBone1.IsIkEnabledAtCurrentFrame);
            Assert.False(replacedBone1.HasDraft);
            Assert.False(replacedBone1.HasKeyframeAtCurrentFrame);
            Assert.False(replacedBone1.HasStatusIndicator);

            var replacedMorph0 = FindLeaf(shell.Browser.MorphGroups, 0);
            Assert.Equal("NewMorph", replacedMorph0.DisplayName);
            Assert.False(replacedMorph0.HasDraft);
            Assert.False(replacedMorph0.HasKeyframeAtCurrentFrame);
            Assert.False(replacedMorph0.HasStatusIndicator);

            // Clearing SelectedModel must also reset StatusSnapshot to Empty and fire PropertyChanged.
            shell.Browser.SelectedModel = null;
            Assert.Equal(2, statusSnapshotNotifications);
            Assert.Equal(EditorModelBrowserStatusSnapshot.Empty, shell.Browser.StatusSnapshot);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task CrossActorStatusProjectionIsolatesCharactersAndPreservesFrameAcrossLocalization() => await session.Dispatch(() =>
    {
        var modelA = CreateFixtureModel();
        var modelB = CreateFixtureModel();
        var shell = new EditorShellViewModel();
        string previousLanguage = EditorLocalization.CurrentLanguage;
        try
        {
            var actorA = shell.Workspace.AddModel("a.pmx", EditorProjectWorkspace.CreateModelAsset(modelA, "a.pmx", Token), ModelRole.Character);
            var actorB = shell.Workspace.AddModel("b.pmx", EditorProjectWorkspace.CreateModelAsset(modelB, "b.pmx", Token), ModelRole.Character);
            shell.Workspace.CommitMotion(actorA, CreateFixtureMotion());
            shell.RefreshWorkspace(actorA);

            var animation = new EditorAnimationViewModel();
            var motionA = shell.Workspace.Motions.Single(item => item.ObjectId == actorA).Motion;
            animation.SetActor(actorA, modelA, motionA, "ActorA");
            animation.CurrentFrame = 5;
            animation.SelectBone(1);
            animation.PositionX = 1.5m;
            animation.SelectMorph(1);
            animation.MorphWeight = 0.8m;

            // Even if another actor shares the EXACT same PmxModel reference with a different ObjectId,
            // drafts and keyframes must not bleed across characters.
            var sharedRefSnapshot = EditorModelBrowserStatusProjector.Project(animation, modelA, actorB);
            Assert.Equal(actorB, sharedRefSnapshot.ObjectId);
            Assert.Equal(5, sharedRefSnapshot.Frame);
            Assert.False(sharedRefSnapshot.GetBoneStatus(0).HasKeyframeAtCurrentFrame);
            Assert.False(sharedRefSnapshot.GetBoneStatus(1).HasDraft);
            Assert.True(sharedRefSnapshot.GetBoneStatus(1).IsIkBone);
            Assert.True(sharedRefSnapshot.GetBoneStatus(1).IsIkEnabledAtCurrentFrame);
            Assert.False(sharedRefSnapshot.GetMorphStatus(0).HasKeyframeAtCurrentFrame);
            Assert.False(sharedRefSnapshot.GetMorphStatus(1).HasDraft);

            var browser = shell.Browser;
            browser.SelectedModel = browser.Models.Single(item => item.ObjectId == actorB);
            browser.SyncStatusProjection(animation);
            Assert.Equal(actorB, browser.StatusSnapshot.ObjectId);
            Assert.Equal(5, browser.StatusSnapshot.Frame);
            Assert.False(FindLeaf(browser.BoneGroups, 0).HasKeyframeAtCurrentFrame);
            Assert.False(FindLeaf(browser.BoneGroups, 1).HasDraft);
            Assert.True(FindLeaf(browser.BoneGroups, 1).IsIkEnabledAtCurrentFrame);
            Assert.False(FindLeaf(browser.MorphGroups, 1).HasDraft);

            // Localization switch must preserve StatusSnapshot.Frame for the inspected non-active actor.
            foreach (string language in new[] { "en", "ja", "zh-CN" })
            {
                EditorLocalization.SetLanguage(language);
                Assert.Equal(actorB, browser.StatusSnapshot.ObjectId);
                Assert.Equal(5, browser.StatusSnapshot.Frame);
            }
            return true;
        }
        finally
        {
            EditorLocalization.SetLanguage(previousLanguage);
            shell.Dispose();
        }
    }, Token);

    [Fact]
    public async Task LocateTargetHandlesBoundaryCasesAndFiresSingleSelectionChangedAcrossTabs() => await session.Dispatch(() =>
    {
        // Empty browser (no model selected) returns Found=false with zero events.
        var emptyBrowser = new EditorModelBrowserViewModel();
        int emptySelectionEvents = 0;
        emptyBrowser.SelectionChanged += (_, _) => emptySelectionEvents++;
        Assert.False(emptyBrowser.LocateBone(0).Found);
        Assert.False(emptyBrowser.LocateMorph(0).Found);
        Assert.False(emptyBrowser.LocateSelectedTarget().Found);
        Assert.Equal(0, emptySelectionEvents);

        var (shell, _) = CreateShellWithFixture();
        try
        {
            var browser = shell.Browser;
            int selectionEvents = 0;
            browser.SelectionChanged += (_, _) => selectionEvents++;

            // Out-of-range / negative indices return Found=false with zero mutations or events.
            Assert.False(browser.LocateBone(-1).Found);
            Assert.False(browser.LocateBone(99).Found);
            Assert.False(browser.LocateMorph(-1).Found);
            Assert.False(browser.LocateMorph(99).Found);
            Assert.Equal(0, selectionEvents);

            // LocateSelectedTarget when nothing is selected returns Found=false.
            browser.SelectedBoneIndex = null;
            browser.SelectedMorphIndex = null;
            selectionEvents = 0;
            Assert.False(browser.LocateSelectedTarget().Found);
            Assert.Equal(0, selectionEvents);

            // clearSearchIfHidden=false when hidden must not mutate expansion, tab, selection, or fire SelectionChanged.
            browser.IsHierarchyExpanded = false;
            browser.HierarchyTab = 1;
            browser.SelectedMorphIndex = 0;
            browser.BoneSearchText = "Center";
            selectionEvents = 0;
            var hiddenBone = browser.LocateBone(1, clearSearchIfHidden: false);
            Assert.False(hiddenBone.Found);
            Assert.False(hiddenBone.ClearedSearch);
            Assert.False(browser.IsHierarchyExpanded);
            Assert.Equal(1, browser.HierarchyTab);
            Assert.Null(browser.SelectedBoneIndex);
            Assert.Equal("Center", browser.BoneSearchText);
            Assert.Equal(0, selectionEvents);

            // Same non-mutating guarantee for hidden morph with clearSearchIfHidden=false.
            browser.MorphSearchText = "Blush";
            var hiddenMorph = browser.LocateMorph(1, clearSearchIfHidden: false);
            Assert.False(hiddenMorph.Found);
            Assert.False(hiddenMorph.ClearedSearch);
            Assert.False(browser.IsHierarchyExpanded);
            Assert.Equal(0, browser.SelectedMorphIndex);
            Assert.Equal("Blush", browser.MorphSearchText);
            Assert.Equal(0, selectionEvents);

            // Target already visible under active search must keep search text intact (ClearedSearch == false).
            browser.BoneSearchText = "LeftLegIK";
            selectionEvents = 0;
            var visibleBone = browser.LocateBone(1, clearSearchIfHidden: true);
            Assert.True(visibleBone.Found);
            Assert.False(visibleBone.ClearedSearch);
            Assert.Equal("LeftLegIK", browser.BoneSearchText);
            Assert.Equal(0, browser.HierarchyTab);
            Assert.Equal(1, browser.SelectedBoneIndex);
            // Cross-tab locate (tab 1 -> tab 0 AND bone null -> 1) must fire SelectionChanged EXACTLY ONCE.
            Assert.Equal(1, selectionEvents);

            // Cross-tab locate from bone tab (0) -> morph tab (1) with obstructing search clears search and fires SelectionChanged once.
            selectionEvents = 0;
            var crossTabMorph = browser.LocateMorph(1, clearSearchIfHidden: true);
            Assert.True(crossTabMorph.Found);
            Assert.True(crossTabMorph.ClearedSearch);
            Assert.Equal(1, browser.HierarchyTab);
            Assert.Equal(1, browser.SelectedMorphIndex);
            Assert.Equal(1, selectionEvents);

            // LocateSelectedTarget fallback: on bone tab with no bone selected, falls back to SelectedMorphIndex.
            browser.SelectedBoneIndex = null;
            browser.HierarchyTab = 0;
            selectionEvents = 0;
            var fallback = browser.LocateSelectedTarget(clearSearchIfHidden: true);
            Assert.True(fallback.Found);
            Assert.Equal(1, fallback.HierarchyTab);
            Assert.Equal(1, fallback.Target!.Index);
            Assert.Equal(1, selectionEvents);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task EmptySelectionSyncAndApplyStatusProjectionStayEmptyWithoutRedundantNotifications() => await session.Dispatch(() =>
    {
        var (shell, actorId) = CreateShellWithFixture();
        try
        {
            var actorModel = shell.Browser.SelectedModel!.PmxModel;
            var actorMotion = shell.Workspace.Motions.Single(item => item.ObjectId == actorId).Motion;

            shell.CurrentFrame = 5;
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 1;
            shell.Animation.PositionX = 1.25m;
            shell.Browser.HierarchyTab = 1;
            shell.Browser.SelectedMorphIndex = 1;
            shell.Animation.MorphWeight = 0.65m;
            shell.Browser.SyncStatusProjection(shell.Animation);

            var activeSnapshot = shell.Browser.StatusSnapshot;
            Assert.NotEqual(EditorModelBrowserStatusSnapshot.Empty, activeSnapshot);
            Assert.Equal(5, activeSnapshot.Frame);
            Assert.NotEmpty(activeSnapshot.BoneStatuses);
            Assert.NotEmpty(activeSnapshot.MorphStatuses);

            // Build an independent animation VM bound to an active model/frame/drafts so clearing
            // shell.Browser.SelectedModel cannot clear detachedAnimation.CurrentModel via shell coupling.
            var detachedAnimation = new EditorAnimationViewModel();
            detachedAnimation.SetActor(actorId, actorModel, actorMotion, "DetachedActor");
            detachedAnimation.CurrentFrame = 5;
            detachedAnimation.SelectBone(1);
            detachedAnimation.PositionX = 1.25m;
            detachedAnimation.SelectMorph(1);
            detachedAnimation.MorphWeight = 0.65m;
            Assert.NotNull(detachedAnimation.CurrentModel);
            Assert.Equal(actorId, detachedAnimation.ObjectId);
            Assert.NotEmpty(detachedAnimation.SnapshotCurrentFrameBoneDraftIndices());
            Assert.NotEmpty(detachedAnimation.SnapshotCurrentFrameMorphDraftIndices());
            Assert.NotEqual(EditorModelBrowserStatusSnapshot.Empty, EditorModelBrowserStatusProjector.Project(detachedAnimation));

            int statusNotifications = 0;
            shell.Browser.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorModelBrowserViewModel.StatusSnapshot))
                    statusNotifications++;
            };

            // Clearing SelectedModel resets StatusSnapshot to Empty with exactly one notification.
            shell.Browser.SelectedModel = null;
            Assert.Equal(1, statusNotifications);
            Assert.Equal(EditorModelBrowserStatusSnapshot.Empty, shell.Browser.StatusSnapshot);
            Assert.NotNull(detachedAnimation.CurrentModel);

            // SyncStatusProjection(animation) must NOT fall back to animation.CurrentModel when SelectedModel is null.
            shell.Browser.SyncStatusProjection(detachedAnimation);
            Assert.Equal(EditorModelBrowserStatusSnapshot.Empty, shell.Browser.StatusSnapshot);
            Assert.Equal(1, statusNotifications);

            shell.Browser.SyncStatusProjection(shell.Animation);
            Assert.Equal(EditorModelBrowserStatusSnapshot.Empty, shell.Browser.StatusSnapshot);
            Assert.Equal(1, statusNotifications);

            shell.Browser.SyncStatusProjection(null);
            Assert.Equal(EditorModelBrowserStatusSnapshot.Empty, shell.Browser.StatusSnapshot);
            Assert.Equal(1, statusNotifications);

            // ApplyStatusProjection must also enforce Empty when SelectedModel is null and suppress Empty->Empty noise.
            shell.Browser.ApplyStatusProjection(activeSnapshot);
            Assert.Equal(EditorModelBrowserStatusSnapshot.Empty, shell.Browser.StatusSnapshot);
            Assert.Equal(1, statusNotifications);

            shell.Browser.ApplyStatusProjection(null);
            shell.Browser.ApplyStatusProjection(EditorModelBrowserStatusSnapshot.Empty);
            Assert.Equal(EditorModelBrowserStatusSnapshot.Empty, shell.Browser.StatusSnapshot);
            Assert.Equal(1, statusNotifications);

            // A freshly constructed browser with no model selected must also ignore animation/non-empty snapshots silently.
            var emptyBrowser = new EditorModelBrowserViewModel();
            int emptyNotifications = 0;
            emptyBrowser.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorModelBrowserViewModel.StatusSnapshot))
                    emptyNotifications++;
            };
            Assert.NotNull(detachedAnimation.CurrentModel);
            emptyBrowser.SyncStatusProjection(detachedAnimation);
            emptyBrowser.SyncStatusProjection(shell.Animation);
            emptyBrowser.ApplyStatusProjection(activeSnapshot);
            Assert.Equal(EditorModelBrowserStatusSnapshot.Empty, emptyBrowser.StatusSnapshot);
            Assert.Equal(0, emptyNotifications);
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task ApplyStatusProjectionRejectsForeignActorAndOutOfRangeIndicesAndNormalizesNullObjectId() => await session.Dispatch(() =>
    {
        var (shell, actorA) = CreateShellWithFixture();
        string previousLanguage = EditorLocalization.CurrentLanguage;
        try
        {
            var browser = shell.Browser;
            var modelA = browser.SelectedModel!.PmxModel;
            var motionA = shell.Workspace.Motions.Single(item => item.ObjectId == actorA).Motion;

            shell.CurrentFrame = 5;
            browser.HierarchyTab = 0;
            browser.SelectedBoneIndex = 1;
            shell.Animation.PositionX = 1.0m;
            browser.HierarchyTab = 1;
            browser.SelectedMorphIndex = 1;
            shell.Animation.MorphWeight = 0.7m;
            browser.SyncStatusProjection(shell.Animation);

            var baselineSnapshot = browser.StatusSnapshot;
            Assert.Equal(actorA, baselineSnapshot.ObjectId);
            Assert.Equal(5, baselineSnapshot.Frame);
            Assert.True(FindLeaf(browser.BoneGroups, 0).HasKeyframeAtCurrentFrame);
            Assert.False(FindLeaf(browser.BoneGroups, 0).HasDraft);
            Assert.True(FindLeaf(browser.BoneGroups, 1).HasDraft);
            Assert.False(FindLeaf(browser.BoneGroups, 1).IsIkEnabledAtCurrentFrame);
            Assert.False(FindLeaf(browser.BoneGroups, 3).HasStatusIndicator);
            Assert.True(FindLeaf(browser.MorphGroups, 1).HasDraft);
            Assert.False(FindLeaf(browser.MorphGroups, 2).HasStatusIndicator);

            int statusNotifications = 0;
            browser.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorModelBrowserViewModel.StatusSnapshot))
                    statusNotifications++;
            };

            // 1. Foreign ObjectId snapshot must be rejected completely without painting any node on actorA.
            var foreignSnapshot = new EditorModelBrowserStatusSnapshot(
                Guid.NewGuid(),
                Frame: 12,
                BoneStatuses: new Dictionary<int, EditorElementStatus>
                {
                    [0] = new(HasDraft: true, HasKeyframeAtCurrentFrame: false, IsIkBone: false, IsIkEnabledAtCurrentFrame: null),
                    [3] = new(HasDraft: true, HasKeyframeAtCurrentFrame: true, IsIkBone: true, IsIkEnabledAtCurrentFrame: false)
                },
                MorphStatuses: new Dictionary<int, EditorElementStatus>
                {
                    [2] = new(HasDraft: true, HasKeyframeAtCurrentFrame: true, IsIkBone: false, IsIkEnabledAtCurrentFrame: null)
                });
            browser.ApplyStatusProjection(foreignSnapshot);

            Assert.Equal(0, statusNotifications);
            Assert.Same(baselineSnapshot, browser.StatusSnapshot);
            Assert.True(FindLeaf(browser.BoneGroups, 0).HasKeyframeAtCurrentFrame);
            Assert.False(FindLeaf(browser.BoneGroups, 0).HasDraft);
            Assert.True(FindLeaf(browser.BoneGroups, 1).HasDraft);
            Assert.False(FindLeaf(browser.BoneGroups, 1).IsIkEnabledAtCurrentFrame);
            Assert.False(FindLeaf(browser.BoneGroups, 3).HasStatusIndicator);
            Assert.False(FindLeaf(browser.MorphGroups, 2).HasStatusIndicator);
            var legsGroup = browser.BoneGroups.Single(group => group.DisplayName == "足");
            Assert.Equal(1, legsGroup.DraftChildCount);
            Assert.Equal(0, legsGroup.KeyframeChildCount);
            Assert.Equal(2, legsGroup.IkChildCount);

            // 2. Out-of-range bone indices (high and negative) must be rejected atomically without partial pollution.
            var highBoneSnapshot = new EditorModelBrowserStatusSnapshot(
                actorA,
                Frame: 9,
                BoneStatuses: new Dictionary<int, EditorElementStatus>
                {
                    [3] = new(HasDraft: true, HasKeyframeAtCurrentFrame: false, IsIkBone: false, IsIkEnabledAtCurrentFrame: null),
                    [modelA.Bones.Count] = new(HasDraft: true, HasKeyframeAtCurrentFrame: false, IsIkBone: false, IsIkEnabledAtCurrentFrame: null)
                },
                MorphStatuses: new Dictionary<int, EditorElementStatus>());
            browser.ApplyStatusProjection(highBoneSnapshot);

            var negativeBoneSnapshot = new EditorModelBrowserStatusSnapshot(
                actorA,
                Frame: 9,
                BoneStatuses: new Dictionary<int, EditorElementStatus>
                {
                    [3] = new(HasDraft: true, HasKeyframeAtCurrentFrame: false, IsIkBone: false, IsIkEnabledAtCurrentFrame: null),
                    [-1] = new(HasDraft: true, HasKeyframeAtCurrentFrame: false, IsIkBone: false, IsIkEnabledAtCurrentFrame: null)
                },
                MorphStatuses: new Dictionary<int, EditorElementStatus>());
            browser.ApplyStatusProjection(negativeBoneSnapshot);

            Assert.Equal(0, statusNotifications);
            Assert.Same(baselineSnapshot, browser.StatusSnapshot);
            Assert.False(FindLeaf(browser.BoneGroups, 3).HasStatusIndicator);

            // 3. Out-of-range morph indices (high and negative, even with null ObjectId) must also be rejected atomically.
            var highMorphSnapshot = new EditorModelBrowserStatusSnapshot(
                ObjectId: null,
                Frame: 9,
                BoneStatuses: new Dictionary<int, EditorElementStatus>(),
                MorphStatuses: new Dictionary<int, EditorElementStatus>
                {
                    [2] = new(HasDraft: true, HasKeyframeAtCurrentFrame: false, IsIkBone: false, IsIkEnabledAtCurrentFrame: null),
                    [modelA.Morphs.Count] = new(HasDraft: true, HasKeyframeAtCurrentFrame: false, IsIkBone: false, IsIkEnabledAtCurrentFrame: null)
                });
            browser.ApplyStatusProjection(highMorphSnapshot);

            var negativeMorphSnapshot = new EditorModelBrowserStatusSnapshot(
                ObjectId: null,
                Frame: 9,
                BoneStatuses: new Dictionary<int, EditorElementStatus>(),
                MorphStatuses: new Dictionary<int, EditorElementStatus>
                {
                    [2] = new(HasDraft: true, HasKeyframeAtCurrentFrame: false, IsIkBone: false, IsIkEnabledAtCurrentFrame: null),
                    [-1] = new(HasDraft: true, HasKeyframeAtCurrentFrame: false, IsIkBone: false, IsIkEnabledAtCurrentFrame: null)
                });
            browser.ApplyStatusProjection(negativeMorphSnapshot);

            Assert.Equal(0, statusNotifications);
            Assert.Same(baselineSnapshot, browser.StatusSnapshot);
            Assert.False(FindLeaf(browser.MorphGroups, 2).HasStatusIndicator);

            // 4. Valid snapshot with null ObjectId is normalized to SelectedModel.ObjectId and survives localization switches.
            var untaggedSnapshot = EditorModelBrowserStatusProjector.Project(
                modelA,
                motionA,
                currentFrame: 5,
                boneDraftIndices: new HashSet<int> { 3 },
                morphDraftIndices: new HashSet<int> { 2 });
            Assert.Null(untaggedSnapshot.ObjectId);

            browser.ApplyStatusProjection(untaggedSnapshot);
            Assert.Equal(1, statusNotifications);
            Assert.Equal(actorA, browser.StatusSnapshot.ObjectId);
            Assert.Equal(5, browser.StatusSnapshot.Frame);
            Assert.True(FindLeaf(browser.BoneGroups, 3).HasDraft);
            Assert.True(FindLeaf(browser.MorphGroups, 2).HasDraft);

            foreach (string language in new[] { "en", "ja", "zh-CN" })
            {
                EditorLocalization.SetLanguage(language);
                Assert.Equal(actorA, browser.StatusSnapshot.ObjectId);
                Assert.Equal(5, browser.StatusSnapshot.Frame);
                Assert.True(FindLeaf(browser.BoneGroups, 3).HasDraft);
                Assert.True(FindLeaf(browser.MorphGroups, 2).HasDraft);
            }

            // 5. Passing null or Empty with a selected model restores static PMX flags consistently across localization switches.
            browser.ApplyStatusProjection(null);
            Assert.Equal(actorA, browser.StatusSnapshot.ObjectId);
            Assert.Equal(0, browser.StatusSnapshot.Frame);
            Assert.False(FindLeaf(browser.BoneGroups, 0).HasKeyframeAtCurrentFrame);
            Assert.False(FindLeaf(browser.BoneGroups, 3).HasDraft);
            Assert.True(FindLeaf(browser.BoneGroups, 1).IsIkBone);
            Assert.True(FindLeaf(browser.BoneGroups, 1).IsIkEnabledAtCurrentFrame);
            Assert.False(FindLeaf(browser.MorphGroups, 2).HasDraft);

            EditorLocalization.SetLanguage("en");
            Assert.Equal(actorA, browser.StatusSnapshot.ObjectId);
            Assert.Equal(0, browser.StatusSnapshot.Frame);
            Assert.True(FindLeaf(browser.BoneGroups, 1).IsIkBone);
            Assert.True(FindLeaf(browser.BoneGroups, 1).IsIkEnabledAtCurrentFrame);

            browser.ApplyStatusProjection(untaggedSnapshot);
            Assert.Equal(5, browser.StatusSnapshot.Frame);
            Assert.True(FindLeaf(browser.BoneGroups, 3).HasDraft);

            browser.ApplyStatusProjection(EditorModelBrowserStatusSnapshot.Empty);
            Assert.Equal(actorA, browser.StatusSnapshot.ObjectId);
            Assert.Equal(0, browser.StatusSnapshot.Frame);
            Assert.False(FindLeaf(browser.BoneGroups, 3).HasDraft);
            Assert.True(FindLeaf(browser.BoneGroups, 1).IsIkBone);
            Assert.True(FindLeaf(browser.BoneGroups, 1).IsIkEnabledAtCurrentFrame);
            return true;
        }
        finally
        {
            EditorLocalization.SetLanguage(previousLanguage);
            shell.Dispose();
        }
    }, Token);

    private static EditorElementNode FindLeaf(IReadOnlyList<EditorElementNode> groups, int index)
        => groups.SelectMany(group => group.Children).Single(node => node.Index == index);

    private static PmxVertex Vertex(Vector3 position) => new()
    {
        Position = position,
        Normal = Vector3.UnitZ,
        Uv = Vector2.Zero,
        AdditionalUvs = [],
        WeightType = PmxVertexWeightType.Bdef1,
        BoneIndices = [0, -1, -1, -1],
        BoneWeights = [1, 0, 0, 0],
        EdgeScale = 1
    };

    private static PmxModel CreateFixtureModel()
    {
        var editableFlags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl;
        return new PmxModel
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
                RigidBodyIndexSize = 1
            },
            Name = "BrowserFixture",
            EnglishName = "BrowserFixtureEn",
            Comment = string.Empty,
            EnglishComment = string.Empty,
            Vertices = [Vertex(Vector3.Zero), Vertex(Vector3.UnitX), Vertex(Vector3.UnitY)],
            Faces = [new(0, 1, 2)],
            Textures = [],
            Materials =
            [
                new()
                {
                    Name = "surface",
                    EnglishName = "",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.DrawEdge,
                    EdgeColor = Vector4.One,
                    EdgeSize = 1,
                    TextureIndex = -1,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones =
            [
                new PmxBone { Name = "センター", EnglishName = "Center", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = editableFlags },
                new PmxBone { Name = "左足ＩＫ", EnglishName = "LeftLegIK", Position = new(-1, 0, 0), ParentIndex = 0, DeformDepth = 0, Flags = editableFlags | PmxBoneFlags.Ik, IkTargetBoneIndex = 0, IkIterationCount = 1, IkLimit = 1f },
                new PmxBone { Name = "右足ＩＫ", EnglishName = "RightLegIK", Position = new(1, 0, 0), ParentIndex = 0, DeformDepth = 0, Flags = editableFlags | PmxBoneFlags.Ik, IkTargetBoneIndex = 0, IkIterationCount = 1, IkLimit = 1f },
                new PmxBone { Name = "髪", EnglishName = "Hair", Position = new(0, 2, 0), ParentIndex = 0, DeformDepth = 0, Flags = editableFlags }
            ],
            Morphs =
            [
                new PmxMorph { Name = "まばたき", EnglishName = "Blink", ControlPanel = 2, Type = PmxMorphType.Position, PositionOffsets = [new(0, Vector3.UnitY)] },
                new PmxMorph { Name = "笑い", EnglishName = "Smile", ControlPanel = 2, Type = PmxMorphType.Position, PositionOffsets = [new(0, Vector3.UnitY)] },
                new PmxMorph { Name = "赤面", EnglishName = "Blush", ControlPanel = 4, Type = PmxMorphType.Position, PositionOffsets = [new(0, Vector3.UnitY)] }
            ],
            DisplayFrames =
            [
                new PmxDisplayFrame
                {
                    Name = "体",
                    EnglishName = "Body",
                    Type = PmxDisplayFrameType.Default,
                    Targets = [new PmxDisplayTarget(PmxDisplayTargetType.Bone, 0)]
                },
                new PmxDisplayFrame
                {
                    Name = "足",
                    EnglishName = "Legs",
                    Type = PmxDisplayFrameType.Default,
                    Targets =
                    [
                        new PmxDisplayTarget(PmxDisplayTargetType.Bone, 1),
                        new PmxDisplayTarget(PmxDisplayTargetType.Bone, 2)
                    ]
                },
                new PmxDisplayFrame
                {
                    Name = "表情",
                    EnglishName = "Expressions",
                    Type = PmxDisplayFrameType.Special,
                    Targets =
                    [
                        new PmxDisplayTarget(PmxDisplayTargetType.Morph, 0),
                        new PmxDisplayTarget(PmxDisplayTargetType.Morph, 1)
                    ]
                }
            ],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    private static PmxModel CreateSimpleModel(string name, PmxBone[] bones, PmxMorph[] morphs)
    {
        var template = CreateFixtureModel();
        return new PmxModel
        {
            Header = template.Header,
            Name = name,
            EnglishName = name,
            Comment = string.Empty,
            EnglishComment = string.Empty,
            Vertices = template.Vertices,
            Faces = template.Faces,
            Textures = [],
            Materials = template.Materials,
            Bones = bones,
            Morphs = morphs,
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    private static VmdMotion CreateFixtureMotion() => new()
    {
        BoneKeyframes = [new() { BoneName = "センター", Frame = 5 }],
        MorphKeyframes = [new() { MorphName = "まばたき", Frame = 5, Weight = 0.75f }],
        IkKeyframes =
        [
            new()
            {
                Frame = 5,
                Visible = true,
                Switches =
                [
                    new VmdIkSwitch("左足ＩＫ", false),
                    new VmdIkSwitch("右足ＩＫ", true)
                ]
            }
        ]
    };

    private static (EditorShellViewModel Shell, Guid ActorId) CreateShellWithFixture()
    {
        var model = CreateFixtureModel();
        var shell = new EditorShellViewModel();
        var path = "browser-status-fixture.pmx";
        var id = shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path, Token), ModelRole.Character);
        shell.Workspace.CommitMotion(id, CreateFixtureMotion());
        shell.RefreshWorkspace(id);
        return (shell, id);
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
