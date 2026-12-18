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
public sealed class EditorModelBrowserStatusProjectionTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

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
            return true;
        }
        finally { shell.Dispose(); }
    }, Token);

    [Fact]
    public async Task StatusProjectionIsStrictlyReadOnlyAndNeverDirtiesWorkspace() => await session.Dispatch(() =>
    {
        var (shell, actor) = CreateShellWithFixture();
        try
        {
            var motionBefore = shell.Workspace.Motions.Single(item => item.ObjectId == actor).Motion;
            bool dirtyBefore = shell.Workspace.IsDirty;
            bool canUndoBefore = shell.Workspace.CanUndo;
            bool canRedoBefore = shell.Workspace.CanRedo;

            shell.CurrentFrame = 5;
            shell.Browser.SyncStatusProjection(shell.Animation);
            var locate = shell.Browser.LocateBone(1);

            Assert.True(locate.Found);
            Assert.Equal(dirtyBefore, shell.Workspace.IsDirty);
            Assert.Equal(canUndoBefore, shell.Workspace.CanUndo);
            Assert.Equal(canRedoBefore, shell.Workspace.CanRedo);
            Assert.Same(motionBefore, shell.Workspace.Motions.Single(item => item.ObjectId == actor).Motion);
            Assert.Empty(shell.Animation.DraftFrames);
            return true;
        }
        finally { shell.Dispose(); }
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

    private static (EditorShellViewModel Shell, Guid ActorId) CreateShellWithFixture()
    {
        var editableFlags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl;
        var model = new PmxModel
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

        var shell = new EditorShellViewModel();
        var path = "browser-status-fixture.pmx";
        var id = shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path, Token), ModelRole.Character);
        shell.Workspace.CommitMotion(id, new VmdMotion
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
        });
        shell.RefreshWorkspace(id);
        return (shell, id);
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
