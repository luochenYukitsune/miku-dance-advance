// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorWorkspaceLayoutTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WorkspaceSwitchPreservesSessionSelectionFrameDraftsUndoHistoryAndDirtyState() => await session.Dispatch(() =>
    {
        string previousLanguage = EditorLocalization.CurrentLanguage;
        EditorWindow? window = null;
        EditorShellViewModel? shell = null;
        try
        {
            Guid actorId;
            (window, shell, actorId) = CreateEditor();
            Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
            Assert.True(shell.IsAnimationWorkspace);
            Assert.True(window.FindControl<ToggleButton>("WorkspaceAnimationButton")!.IsChecked);
            Assert.True(window.FindControl<Border>("TimelinePanel")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Grid>("AnimationDock")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Border>("RightRailPanel")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Expander>("StyleMaterialSettings")!.IsExpanded);
            Assert.False(window.FindControl<Expander>("PostProcessStackExpander")!.IsExpanded);
            Assert.False(window.FindControl<Expander>("SkyEnvironmentExpander")!.IsExpanded);
            Assert.False(window.FindControl<Expander>("StyleGlobalParametersExpander")!.IsVisible);

            // Seed non-default frame, selection, undo/redo stack, dirty state, and an unregistered pose draft.
            shell.CurrentFrame = 7;
            shell.Browser.SelectedBoneIndex = 0;
            shell.Browser.SelectedMorphIndex = 1;
            shell.Animation.SelectBone(0);
            shell.Animation.PositionX = 1.75m;
            Flush(window);

            // Seed a redoable undo stack by committing one motion edit and undoing one newer edit.
            shell.Workspace.CommitMotion(actorId, new VmdMotion
            {
                BoneKeyframes = [new() { BoneName = "root", Frame = 3 }, new() { BoneName = "root", Frame = 9 }],
                MorphKeyframes = [MorphApplicationTests.Key("eyes", 0, 0), MorphApplicationTests.Key("eyes", 10, 1)]
            });
            shell.Workspace.CommitMotion(actorId, new VmdMotion
            {
                BoneKeyframes = [new() { BoneName = "root", Frame = 3 }, new() { BoneName = "root", Frame = 9 }, new() { BoneName = "root", Frame = 12 }],
                MorphKeyframes = [MorphApplicationTests.Key("eyes", 0, 0), MorphApplicationTests.Key("eyes", 10, 1)]
            });
            Assert.True(shell.Workspace.Undo());
            shell.Animation.SelectBone(0);
            shell.Animation.PositionX = 2.5m;
            Flush(window);

            var expectedSession = shell.Workspace.Session;
            var expectedModelId = shell.Browser.SelectedModel?.ObjectId;
            var expectedBone = shell.Browser.SelectedBoneIndex;
            var expectedMorph = shell.Browser.SelectedMorphIndex;
            var expectedFrame = shell.CurrentFrame;
            var expectedDraft = shell.Animation.SelectedHasDraft;
            var expectedPoseX = shell.Animation.PositionX;
            var expectedCanUndo = shell.Workspace.CanUndo;
            var expectedCanRedo = shell.Workspace.CanRedo;
            var expectedDirty = shell.Workspace.IsDirty;

            Assert.NotNull(expectedSession);
            Assert.Equal(actorId, expectedModelId);
            Assert.Equal(0, expectedBone);
            Assert.Equal(1, expectedMorph);
            Assert.Equal(7, expectedFrame);
            Assert.True(expectedDraft);
            Assert.Equal(2.5m, expectedPoseX);
            Assert.True(expectedCanUndo);
            Assert.True(expectedCanRedo);
            Assert.True(expectedDirty);

            // Switch to ModelEditing workspace.
            Click(window, window.FindControl<ToggleButton>("WorkspaceModelEditingButton")!);
            Assert.Equal(EditorWorkspaceMode.ModelEditing, shell.ActiveWorkspaceMode);
            Assert.True(window.FindControl<ScrollViewer>("ModelEditingWorkspaceHost")!.IsEffectivelyVisible);
            Assert.NotNull(window.FindControl<ContentControl>("ModelEditingDockSlot"));
            Assert.False(window.FindControl<TabControl>("InspectorPageTabs")!.IsVisible);
            Assert.False(window.FindControl<Border>("TimelinePanel")!.IsEffectivelyVisible);
            Assert.InRange(window.FindControl<Border>("RightRailPanel")!.Bounds.Width, 345, 375);
            AssertInvariants();

            // Quick toggle inside ModelEditing expands the timeline for pose verification.
            Click(window, window.FindControl<Button>("WorkspaceModelToggleTimelineButton")!);
            Assert.True(window.FindControl<Border>("TimelinePanel")!.IsEffectivelyVisible);
            AssertInvariants();

            // Switch to SceneAndRendering workspace.
            Click(window, window.FindControl<ToggleButton>("WorkspaceSceneRenderingButton")!);
            Assert.Equal(EditorWorkspaceMode.SceneAndRendering, shell.ActiveWorkspaceMode);
            Assert.True(window.FindControl<TabControl>("InspectorPageTabs")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<ScrollViewer>("ModelEditingWorkspaceHost")!.IsVisible);
            Assert.False(window.FindControl<Grid>("AnimationDock")!.IsVisible);
            AssertInvariants();

            // Return to Animation workspace and verify all state remains intact.
            Click(window, window.FindControl<ToggleButton>("WorkspaceAnimationButton")!);
            Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
            Assert.True(window.FindControl<Border>("TimelinePanel")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Grid>("AnimationDock")!.IsEffectivelyVisible);
            AssertInvariants();

            void AssertInvariants()
            {
                Assert.Same(expectedSession, shell.Workspace.Session);
                Assert.Equal(expectedModelId, shell.Browser.SelectedModel?.ObjectId);
                Assert.Equal(expectedBone, shell.Browser.SelectedBoneIndex);
                Assert.Equal(expectedMorph, shell.Browser.SelectedMorphIndex);
                Assert.Equal(expectedFrame, shell.CurrentFrame);
                Assert.Equal(expectedDraft, shell.Animation.SelectedHasDraft);
                Assert.Equal(expectedPoseX, shell.Animation.PositionX);
                Assert.Equal(expectedCanUndo, shell.Workspace.CanUndo);
                Assert.Equal(expectedCanRedo, shell.Workspace.CanRedo);
                Assert.Equal(expectedDirty, shell.Workspace.IsDirty);
            }
        }
        finally
        {
            CloseIfCreated(window, shell);
            EditorLocalization.SetLanguage(previousLanguage);
        }
        return true;
    }, Token);

    [Fact]
    public async Task ModelWorkspaceLightingButtonOpensVisibleInspectorBeforeActivatingLightTools() => await session.Dispatch(() =>
    {
        string previousLanguage = EditorLocalization.CurrentLanguage;
        var (window, shell, _) = CreateEditor();
        try
        {
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
            Flush(window);
            SetShellBusy(shell, true);
            try
            {
                shell.ShowInspectorPage(EditorInspectorPage.Lighting);
                Assert.Equal(EditorWorkspaceMode.ModelEditing, shell.ActiveWorkspaceMode);
                Assert.False(shell.IsLightingPage);
            }
            finally { SetShellBusy(shell, false); }
            var entry = window.FindControl<Button>("ViewportLightingButton")!;
            Assert.True(entry.IsEffectivelyVisible);
            Click(window, entry);
            Assert.Equal(EditorWorkspaceMode.SceneAndRendering, shell.ActiveWorkspaceMode);
            Assert.Equal(EditorInspectorPage.Lighting, shell.InspectorPage);
            Assert.Equal(2, shell.SceneSelectionIndex);
            Assert.True(window.FindControl<EditorLightInspector>("NativeLightInspector")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Control>("LightToolsBar")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Control>("BoneToolsContainer")!.IsEffectivelyVisible);
        }
        finally
        {
            Close(window, shell);
            EditorLocalization.SetLanguage(previousLanguage);
        }
        return true;
    }, Token);

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "WorkspaceModelEditingButton")]
    [InlineData(true, "WorkspaceModelEditingMenuItem")]
    public async Task ModelWorkspaceLightingSwitchRetainsSelectionDraftAndUndo(bool edit, string? entry) => await session.Dispatch(() =>
    {
        string previousLanguage = EditorLocalization.CurrentLanguage;
        var folder = Directory.CreateTempSubdirectory();
        EditorWindow? window = null;
        EditorShellViewModel? shell = null;
        try
        {
            (window, shell, _) = CreateEditor(modelDirectory: folder.FullName);
            var first = new NativeSceneLight(Guid.NewGuid(), "Key", SceneLightKind.Point, Vector3.One, Quaternion.Identity, Vector3.One);
            var second = first with { Id = Guid.NewGuid(), Name = "Fill" };
            var workspace = shell.Workspace;
            workspace.EditLighting(new(new SceneLightingSnapshot([first, second])));
            workspace.Save(Path.Combine(folder.FullName, "lights.pma"), Token);
            Assert.False(workspace.IsDirty);
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.SceneAndRendering));
            shell.ShowInspectorPage(EditorInspectorPage.Lighting);
            var controller = window.FindControl<EditorViewportHost>("SceneViewport")!.LightController!;
            controller.Select(second.Id);
            Flush(window);
            var inspector = window.FindControl<EditorLightInspector>("NativeLightInspector")!;
            AssertLightSelection();
            if (edit)
            {
                var input = inspector.GetVisualDescendants().OfType<EditorNumericUpDown>().Single(c => c.Name == "InlineLightIntensity");
                Assert.True(input.Focus());
                input.Text = "3";
                Flush(window);
                Assert.Equal(3m, inspector.ViewModel!.SelectedLight!.Intensity);
                Assert.Equal(3f, controller.PreviewLighting.Lights[1].Intensity);
                Assert.False(workspace.IsDirty);
            }

            if (entry is null)
                Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
            else if (window.FindControl<Control>(entry) is MenuItem menu)
            {
                Click(window, window.FindControl<MenuItem>("ViewMenuItem")!);
                menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            else Click(window, window.FindControl<ToggleButton>(entry)!);
            Flush(window);
            Assert.Equal(EditorWorkspaceMode.ModelEditing, shell.ActiveWorkspaceMode);
            Assert.False(inspector.IsEffectivelyVisible);
            Assert.False(window.FindControl<Control>("LightToolsBar")!.IsEffectivelyVisible);
            Assert.False(workspace.IsDirty);
            AssertLightSelection();
            Assert.Equal(second, controller.PreviewLighting.Lights[1]);
            var recovery = inspector.CaptureRecoveryState(workspace.Session!.Lighting, shell.InspectorPage, workspace.DocumentId);
            Assert.Equal(edit ? 3m : 1m, recovery.Lights.Single(light => light.Original.Id == second.Id).Intensity);

            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.SceneAndRendering));
            Flush(window);
            Assert.True(inspector.IsEffectivelyVisible);
            AssertLightSelection();
            Assert.Equal(edit ? 3m : 1m, inspector.ViewModel!.SelectedLight!.Intensity);
            Assert.Equal(second, workspace.Session!.Lighting.Lights[1]);
            Assert.False(workspace.IsDirty);

            if (edit)
            {
                Assert.True(inspector.TryCommit());
                Assert.Equal(second with { Intensity = 3 }, workspace.Session.Lighting.Lights[1]);
                Assert.True(workspace.Undo());
                Assert.Equal(second, workspace.Session.Lighting.Lights[1]);
            }
            Assert.True(workspace.Undo());
            Assert.Empty(workspace.Session.Lighting.Lights);
            Assert.True(workspace.Redo());
            Assert.Equal(new[] { first, second }, workspace.Session.Lighting.Lights);

            void AssertLightSelection()
            {
                Assert.Equal(2, shell.SceneSelectionIndex);
                Assert.Equal(second.Id, shell.ViewportPickedLightId);
                Assert.Equal(second.Id, controller.SelectedLightId);
                Assert.Equal(second.Id, inspector.ViewModel!.SelectedLight!.Id);
            }
        }
        finally
        {
            CloseIfCreated(window, shell);
            EditorLocalization.SetLanguage(previousLanguage);
            folder.Delete(recursive: true);
        }
        return true;
    }, Token);

    [Fact]
    public async Task LeavingSceneAndRenderingRejectsSwitchWhenInlineLightingInputIsInvalid() => await session.Dispatch(() =>
    {
        string previousLanguage = EditorLocalization.CurrentLanguage;
        EditorWindow? window = null;
        EditorShellViewModel? shell = null;
        try
        {
            (window, shell, _) = CreateEditor();
            var light = new NativeSceneLight(Guid.NewGuid(), "Key Light", SceneLightKind.Point,
                new Vector3(1, 2, 3), Quaternion.Identity, Vector3.One);
            shell.Workspace.EditLighting(new(new SceneLightingSnapshot([light])));
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.SceneAndRendering));
            shell.ShowInspectorPage(EditorInspectorPage.Lighting);
            Flush(window);

            var inspector = window.FindControl<EditorLightInspector>("NativeLightInspector")!;
            var lightList = window.FindControl<ListBox>("WorkspaceLightList")!;
            lightList.SelectedItem = inspector.ViewModel!.Lights.Single(item => item.Id == light.Id);
            Flush(window);

            var numericInput = inspector.GetVisualDescendants()
                .OfType<EditorNumericUpDown>()
                .First(control => control.IsEffectivelyVisible && control.IsEffectivelyEnabled);
            numericInput.Focus();
            numericInput.Text = "not-a-number";
            Flush(window);
            Assert.False(numericInput.IsInputValid);

            // Attempt to switch away to Animation and ModelEditing via both API and segmented button.
            Assert.False(shell.RequestWorkspaceMode(EditorWorkspaceMode.Animation));
            Assert.Equal(EditorWorkspaceMode.SceneAndRendering, shell.ActiveWorkspaceMode);
            Assert.Equal(EditorInspectorPage.Lighting, shell.InspectorPage);
            Assert.True(window.FindControl<ToggleButton>("WorkspaceSceneRenderingButton")!.IsChecked);
            Assert.False(window.FindControl<ToggleButton>("WorkspaceAnimationButton")!.IsChecked);

            Click(window, window.FindControl<ToggleButton>("WorkspaceModelEditingButton")!);
            Assert.Equal(EditorWorkspaceMode.SceneAndRendering, shell.ActiveWorkspaceMode);
            Assert.Equal(EditorInspectorPage.Lighting, shell.InspectorPage);
            Assert.True(window.FindControl<ToggleButton>("WorkspaceSceneRenderingButton")!.IsChecked);
            Assert.False(window.FindControl<ToggleButton>("WorkspaceModelEditingButton")!.IsChecked);
            Assert.False(numericInput.IsInputValid);

            // Once corrected, leaving SceneAndRendering succeeds cleanly.
            numericInput.Text = "1.5";
            Flush(window);
            Assert.True(numericInput.IsInputValid);
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.Animation));
            Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
        }
        finally
        {
            CloseIfCreated(window, shell);
            EditorLocalization.SetLanguage(previousLanguage);
        }
        return true;
    }, Token);

    [Fact]
    public async Task LayoutStatePersistsAcrossWindowRestartAndRecoversSafelyFromCorruptOrOutOfRangeFiles() => await session.Dispatch(() =>
    {
        string previousLanguage = EditorLocalization.CurrentLanguage;
        string tempDir = Path.Combine(Path.GetTempPath(), "mda-workspace-layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string layoutPath = Path.Combine(tempDir, "editor-layout.json");
        string prefsPath = Path.Combine(tempDir, "editor-preferences.json");

        try
        {
            // 1. Round-trip persistence across window close and reopen without touching editor-preferences.json.
            var (firstWindow, firstShell, _) = CreateEditor(workspaceLayoutPath: layoutPath);
            try
            {
                firstWindow.FindControl<Grid>("UpperStageColumnsGrid")!.ColumnDefinitions[0].Width = new GridLength(340);
                firstWindow.FindControl<Grid>("WorkspaceColumnsGrid")!.ColumnDefinitions[2].Width = new GridLength(380);
                firstWindow.FindControl<Grid>("RightDockRows")!.RowDefinitions[0].Height = new GridLength(160);
                firstWindow.FindControl<MenuItem>("ShowLeftRailMenuItem")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Flush(firstWindow);
                Assert.True(firstShell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
                firstWindow.FindControl<Grid>("WorkspaceColumnsGrid")!.ColumnDefinitions[2].Width = new GridLength(410);
                Flush(firstWindow);
            }
            finally { Close(firstWindow, firstShell); }

            Assert.True(File.Exists(layoutPath));
            Assert.False(File.Exists(prefsPath));

            var (secondWindow, secondShell, _) = CreateEditor(workspaceLayoutPath: layoutPath);
            try
            {
                Assert.Equal(EditorWorkspaceMode.ModelEditing, secondShell.ActiveWorkspaceMode);
                Assert.InRange(secondWindow.FindControl<Border>("RightRailPanel")!.Bounds.Width, 398, 422);
                Assert.False(secondWindow.FindControl<Border>("TimelinePanel")!.IsEffectivelyVisible);

                Assert.True(secondShell.RequestWorkspaceMode(EditorWorkspaceMode.Animation));
                Flush(secondWindow);
                Assert.InRange(secondWindow.FindControl<Border>("TimelinePanel")!.Bounds.Width, 328, 352);
                Assert.InRange(secondWindow.FindControl<Border>("RightRailPanel")!.Bounds.Width, 368, 392);
                Assert.InRange(secondWindow.FindControl<ScrollViewer>("OutlineScroll")!.Bounds.Height, 148, 172);
                Assert.False(secondWindow.FindControl<Grid>("AnimationDock")!.IsVisible);

                // Resetting the current workspace restores Animation defaults.
                secondWindow.FindControl<MenuItem>("ResetCurrentWorkspaceLayoutMenuItem")!
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Flush(secondWindow);
                Assert.InRange(secondWindow.FindControl<Border>("TimelinePanel")!.Bounds.Width, 284, 308);
                Assert.InRange(secondWindow.FindControl<Border>("RightRailPanel")!.Bounds.Width, 282, 306);
                Assert.True(secondWindow.FindControl<Grid>("AnimationDock")!.IsVisible);
            }
            finally { Close(secondWindow, secondShell); }

            // 2. Corrupt, oversized, unknown-field, duplicate-key, NaN, and unsupported-version JSON files fall back
            // safely to defaults without leaking raw exception messages or touching disk bytes.
            string expectedRecoveryMessage = EditorLocalization.Text("Mda.Text.Workspace.LayoutReadFailed");
            var rejectedPayloads = new (string Name, byte[] Bytes)[]
            {
                ("corrupt-layout.json", Encoding.UTF8.GetBytes("{ invalid-json")),
                ("oversized-layout.json", Encoding.UTF8.GetBytes(new string(' ', (256 * 1024) + 64))),
                ("future-schema-layout.json", Encoding.UTF8.GetBytes("""
                    {
                      "schemaVersion": 2,
                      "activeWorkspace": "modelEditing",
                      "workspaces": {}
                    }
                    """)),
                ("unknown-field-layout.json", Encoding.UTF8.GetBytes("""
                    {
                      "schemaVersion": 1,
                      "activeWorkspace": "animation",
                      "unexpectedField": 123
                    }
                    """)),
                ("duplicate-key-layout.json", Encoding.UTF8.GetBytes("""
                    {
                      "schemaVersion": 1,
                      "schemaVersion": 1,
                      "activeWorkspace": "animation"
                    }
                    """)),
                ("nan-width-layout.json", Encoding.UTF8.GetBytes("""
                    {
                      "schemaVersion": 1,
                      "activeWorkspace": "animation",
                      "workspaces": {
                        "animation": { "leftRailWidth": "NaN" }
                      }
                    }
                    """)),
                ("unknown-mode-layout.json", Encoding.UTF8.GetBytes("""
                    {
                      "schemaVersion": 1,
                      "activeWorkspace": "unknownMode"
                    }
                    """))
            };

            foreach (var (name, payload) in rejectedPayloads)
            {
                string badPath = Path.Combine(tempDir, name);
                File.WriteAllBytes(badPath, payload);
                byte[] hashBefore = SHA256.HashData(File.ReadAllBytes(badPath));

                var recovered = EditorWorkspaceLayoutState.Load(out string? diagnostic, badPath);
                Assert.Equal(expectedRecoveryMessage, diagnostic);
                Assert.Equal(EditorWorkspaceMode.Animation, recovered.ActiveWorkspace);
                Assert.Equal(EditorWorkspacePresets.Animation, recovered.GetLayout(EditorWorkspaceMode.Animation));
                Assert.Equal(hashBefore, SHA256.HashData(File.ReadAllBytes(badPath)));
            }

            // 3. Negative, tiny, and huge rail widths are normalized and clamped to safe bounds.
            string extremePath = Path.Combine(tempDir, "extreme-layout.json");
            File.WriteAllText(extremePath, """
                {
                  "schemaVersion": 1,
                  "activeWorkspace": "animation",
                  "workspaces": {
                    "animation": {
                      "leftRailWidth": -120,
                      "rightRailWidth": 99999,
                      "outlineHeight": 12,
                      "leftRailVisible": true,
                      "rightRailVisible": true,
                      "animationDockExpanded": true,
                      "outlineVisible": true
                    },
                    "modelEditing": {
                      "leftRailWidth": 20,
                      "rightRailWidth": -50,
                      "outlineHeight": 9999,
                      "leftRailVisible": true,
                      "rightRailVisible": true,
                      "animationDockExpanded": false,
                      "outlineVisible": true
                    }
                  }
                }
                """, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var normalized = EditorWorkspaceLayoutState.Load(out string? extremeDiag, extremePath);
            Assert.Null(extremeDiag);
            var animLayout = normalized.GetLayout(EditorWorkspaceMode.Animation);
            Assert.Equal(EditorWorkspacePresets.DefaultLeftRailWidth, animLayout.LeftRailWidth);
            Assert.Equal(EditorWorkspacePresets.MaxRightRailWidth, animLayout.RightRailWidth);
            Assert.Equal(EditorWorkspacePresets.MinOutlineHeight, animLayout.OutlineHeight);

            var modelLayout = normalized.GetLayout(EditorWorkspaceMode.ModelEditing);
            Assert.Equal(EditorWorkspacePresets.MinLeftRailWidth, modelLayout.LeftRailWidth);
            Assert.Equal(EditorWorkspacePresets.DefaultModelEditingRightRailWidth, modelLayout.RightRailWidth);
            Assert.Equal(EditorWorkspacePresets.MaxOutlineHeight, modelLayout.OutlineHeight);

            var (clampedWindow, clampedShell, _) = CreateEditor(width: 1100, height: 720, workspaceLayoutPath: extremePath);
            byte[] extremeHashBefore = SHA256.HashData(File.ReadAllBytes(extremePath));
            try
            {
                var viewport = clampedWindow.FindControl<Border>("ViewportPanel")!;
                var leftRail = clampedWindow.FindControl<Border>("TimelinePanel")!;
                var rightRail = clampedWindow.FindControl<Border>("RightRailPanel")!;
                Assert.True(viewport.Bounds.Width >= EditorWorkspacePresets.MinViewportWidth - 1,
                    $"Viewport collapsed to {viewport.Bounds.Width}");
                Assert.True(leftRail.Bounds.Width >= EditorWorkspacePresets.MinLeftRailWidth - 1);
                Assert.True(rightRail.Bounds.Width >= EditorWorkspacePresets.MinRightRailWidth - 1);
            }
            finally { Close(clampedWindow, clampedShell); }
            // Opening and closing without a user layout mutation must never overwrite the file on disk.
            Assert.Equal(extremeHashBefore, SHA256.HashData(File.ReadAllBytes(extremePath)));
        }
        finally
        {
            EditorLocalization.SetLanguage(previousLanguage);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
        }
        return true;
    }, Token);

    [Fact]
    public async Task ClosingUnmodifiedOrReadOnlyRecoveredWindowPreservesLayoutFileBytesUntilUserMutates() => await session.Dispatch(() =>
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "mda-workspace-ro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string previousLanguage = EditorLocalization.CurrentLanguage;
        EditorLocalization.SetLanguage("zh-CN");
        string expectedMessage = EditorLocalization.Text("Mda.Text.Workspace.LayoutReadFailed");
        try
        {
            // 1. Corrupt JSON, oversized (>256 KiB), and higher schemaVersion files remain byte-for-byte intact across window open/close.
            var readOnlyCases = new (string FileName, byte[] Content)[]
            {
                ("corrupt.json", Encoding.UTF8.GetBytes("{ broken-json")),
                ("oversized.json", Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"activeWorkspace\":\"animation\",\"pad\":\"" + new string('x', 256 * 1024) + "\"}")),
                ("future-v9.json", Encoding.UTF8.GetBytes("""{"schemaVersion":9,"activeWorkspace":"modelEditing","workspaces":{}}"""))
            };

            foreach (var (fileName, content) in readOnlyCases)
            {
                string path = Path.Combine(tempDir, fileName);
                File.WriteAllBytes(path, content);
                byte[] hashBefore = SHA256.HashData(content);

                var (window, shell, _) = CreateEditor(workspaceLayoutPath: path);
                try
                {
                    Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
                    Assert.Equal(expectedMessage, shell.OperationStatus);
                    Assert.DoesNotContain(path, shell.OperationStatus, StringComparison.OrdinalIgnoreCase);
                }
                finally { Close(window, shell); }

                byte[] hashAfter = SHA256.HashData(File.ReadAllBytes(path));
                Assert.Equal(hashBefore, hashAfter);
            }

            // 2. Unmodified valid layout file also remains byte-for-byte untouched across open/close.
            string validPath = Path.Combine(tempDir, "valid-unmodified.json");
            byte[] validBytes = Encoding.UTF8.GetBytes("""
                {
                  "schemaVersion": 1,
                  "activeWorkspace": "sceneAndRendering",
                  "workspaces": {
                    "animation": { "leftRailWidth": 340, "rightRailWidth": 310, "outlineHeight": 200, "leftRailVisible": true, "rightRailVisible": true, "animationDockExpanded": true, "outlineVisible": true },
                    "modelEditing": { "leftRailWidth": 296, "rightRailWidth": 360, "outlineHeight": 220, "leftRailVisible": false, "rightRailVisible": true, "animationDockExpanded": false, "outlineVisible": true },
                    "sceneAndRendering": { "leftRailWidth": 296, "rightRailWidth": 330, "outlineHeight": 220, "leftRailVisible": true, "rightRailVisible": true, "animationDockExpanded": false, "outlineVisible": true }
                  }
                }
                """);
            File.WriteAllBytes(validPath, validBytes);
            byte[] validHashBefore = SHA256.HashData(validBytes);
            var (validWindow, validShell, _) = CreateEditor(width: 1100, height: 720, workspaceLayoutPath: validPath);
            try
            {
                Assert.Equal(EditorWorkspaceMode.SceneAndRendering, validShell.ActiveWorkspaceMode);
            }
            finally { Close(validWindow, validShell); }
            Assert.Equal(validHashBefore, SHA256.HashData(File.ReadAllBytes(validPath)));

            // 3. Once the user actively mutates the layout after read-only recovery, closing persists the new valid layout.
            string recoverThenMutatePath = Path.Combine(tempDir, "future-then-mutate.json");
            byte[] originalFuture = Encoding.UTF8.GetBytes("""{"schemaVersion":2,"activeWorkspace":"animation","workspaces":{}}""");
            File.WriteAllBytes(recoverThenMutatePath, originalFuture);
            byte[] originalHash = SHA256.HashData(originalFuture);

            var (mutateWindow, mutateShell, _) = CreateEditor(workspaceLayoutPath: recoverThenMutatePath);
            try
            {
                Assert.Equal(expectedMessage, mutateShell.OperationStatus);
                Assert.True(mutateShell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
                Flush(mutateWindow);
            }
            finally { Close(mutateWindow, mutateShell); }

            Assert.NotEqual(originalHash, SHA256.HashData(File.ReadAllBytes(recoverThenMutatePath)));
            var persisted = EditorWorkspaceLayoutState.Load(out string? reloadDiag, recoverThenMutatePath);
            Assert.Null(reloadDiag);
            Assert.Equal(EditorWorkspaceMode.ModelEditing, persisted.ActiveWorkspace);
        }
        finally
        {
            EditorLocalization.SetLanguage(previousLanguage);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
        }
        return true;
    }, Token);

    [Fact]
    public async Task WorkspaceSwitchAndResetPreserveIndependentRailWidthsAndOutlineHeight() => await session.Dispatch(() =>
    {
        string previousLanguage = EditorLocalization.CurrentLanguage;
        string tempDir = Path.Combine(Path.GetTempPath(), "mda-workspace-iso-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string layoutPath = Path.Combine(tempDir, "editor-layout.json");
        try
        {
            var (window, shell, _) = CreateEditor(workspaceLayoutPath: layoutPath);
            try
            {
                var leftCol = window.FindControl<Grid>("UpperStageColumnsGrid")!.ColumnDefinitions[0];
                var rightCol = window.FindControl<Grid>("WorkspaceColumnsGrid")!.ColumnDefinitions[2];
                var outlineRow = window.FindControl<Grid>("RightDockRows")!.RowDefinitions[0];
                var leftSplitter = window.FindControl<GridSplitter>("LeftRailSplitter")!;
                var rightSplitter = window.FindControl<GridSplitter>("RightRailSplitter")!;
                var outlineSplitter = window.FindControl<GridSplitter>("OutlineSplitter")!;

                // 1. Customize Animation left rail (450), right rail (420), and outline height (340).
                leftCol.Width = new GridLength(450);
                leftSplitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent });
                rightCol.Width = new GridLength(420);
                rightSplitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent });
                outlineRow.Height = new GridLength(340);
                outlineSplitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent });
                Flush(window);

                // 2. Switch to ModelEditing (left rail hidden by default) and expand timeline:
                // ModelEditing must keep its own DefaultLeftRailWidth (296), never Animation's 450.
                Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
                Flush(window);
                Assert.False(window.FindControl<Border>("TimelinePanel")!.IsEffectivelyVisible);

                Click(window, window.FindControl<Button>("WorkspaceModelToggleTimelineButton")!);
                Assert.True(window.FindControl<Border>("TimelinePanel")!.IsEffectivelyVisible);
                Assert.InRange(window.FindControl<Border>("TimelinePanel")!.Bounds.Width,
                    EditorWorkspacePresets.DefaultLeftRailWidth - 12,
                    EditorWorkspacePresets.DefaultLeftRailWidth + 12);

                // 3. Widen ModelEditing left rail to 500 and right rail to 470, then reset current workspace layout:
                // Left rail must collapse and re-expanding it must restore DefaultLeftRailWidth (296), not 500.
                leftCol.Width = new GridLength(500);
                leftSplitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent });
                rightCol.Width = new GridLength(470);
                rightSplitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent });
                Flush(window);

                window.FindControl<MenuItem>("ResetCurrentWorkspaceLayoutMenuItem")!
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Flush(window);
                Assert.False(window.FindControl<Border>("TimelinePanel")!.IsEffectivelyVisible);
                Assert.InRange(window.FindControl<Border>("RightRailPanel")!.Bounds.Width,
                    EditorWorkspacePresets.DefaultModelEditingRightRailWidth - 12,
                    EditorWorkspacePresets.DefaultModelEditingRightRailWidth + 12);

                Click(window, window.FindControl<Button>("WorkspaceModelToggleTimelineButton")!);
                Assert.InRange(window.FindControl<Border>("TimelinePanel")!.Bounds.Width,
                    EditorWorkspacePresets.DefaultLeftRailWidth - 12,
                    EditorWorkspacePresets.DefaultLeftRailWidth + 12);

                // Also verify ResetPanelLayout behaves identically.
                leftCol.Width = new GridLength(480);
                leftSplitter.RaiseEvent(new VectorEventArgs { RoutedEvent = Thumb.DragCompletedEvent });
                Flush(window);
                window.FindControl<MenuItem>("ResetPanelLayoutMenuItem")!
                    .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Flush(window);
                Assert.False(window.FindControl<Border>("TimelinePanel")!.IsEffectivelyVisible);
                Click(window, window.FindControl<Button>("WorkspaceModelToggleTimelineButton")!);
                Assert.InRange(window.FindControl<Border>("TimelinePanel")!.Bounds.Width,
                    EditorWorkspacePresets.DefaultLeftRailWidth - 12,
                    EditorWorkspacePresets.DefaultLeftRailWidth + 12);

                // 4. Symmetric right rail & outline isolation: hide right rail & outline in SceneAndRendering,
                // then switch from Animation (right=420, outline=340) -> SceneAndRendering (hidden) and verify
                // SceneAndRendering keeps its own saved right rail width (312) and outline height (220).
                Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.SceneAndRendering));
                Flush(window);
                window.FindControl<ToggleButton>("OutlineToggle")!.IsChecked = false;
                window.FindControl<ToggleButton>("OutlineToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.FindControl<MenuItem>("ShowRightRailMenuItem")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Flush(window);
                Assert.False(window.FindControl<Border>("RightRailPanel")!.IsEffectivelyVisible);

                Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.Animation));
                Flush(window);
                Assert.InRange(window.FindControl<Border>("TimelinePanel")!.Bounds.Width, 438, 462);
                Assert.InRange(window.FindControl<Border>("RightRailPanel")!.Bounds.Width, 408, 432);
                Assert.InRange(window.FindControl<ScrollViewer>("OutlineScroll")!.Bounds.Height, 328, 352);

                Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.SceneAndRendering));
                Flush(window);
                window.FindControl<MenuItem>("ShowRightRailMenuItem")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                window.FindControl<ToggleButton>("OutlineToggle")!.IsChecked = true;
                window.FindControl<ToggleButton>("OutlineToggle")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Flush(window);
                Assert.InRange(window.FindControl<Border>("RightRailPanel")!.Bounds.Width,
                    EditorWorkspacePresets.DefaultSceneRightRailWidth - 12,
                    EditorWorkspacePresets.DefaultSceneRightRailWidth + 12);
                Assert.InRange(window.FindControl<ScrollViewer>("OutlineScroll")!.Bounds.Height,
                    EditorWorkspacePresets.DefaultOutlineHeight - 12,
                    EditorWorkspacePresets.DefaultOutlineHeight + 12);
            }
            finally { Close(window, shell); }

            // 5. Verify persisted file preserves Animation's 450/420/340 and ModelEditing's 296/360 independently.
            var persisted = EditorWorkspaceLayoutState.Load(out string? diag, layoutPath);
            Assert.Null(diag);
            var anim = persisted.GetLayout(EditorWorkspaceMode.Animation);
            var model = persisted.GetLayout(EditorWorkspaceMode.ModelEditing);
            Assert.InRange(anim.LeftRailWidth, 438, 462);
            Assert.InRange(anim.RightRailWidth, 408, 432);
            Assert.InRange(anim.OutlineHeight, 328, 352);
            Assert.InRange(model.LeftRailWidth, EditorWorkspacePresets.DefaultLeftRailWidth - 12, EditorWorkspacePresets.DefaultLeftRailWidth + 12);
            Assert.InRange(model.RightRailWidth, EditorWorkspacePresets.DefaultModelEditingRightRailWidth - 12, EditorWorkspacePresets.DefaultModelEditingRightRailWidth + 12);
        }
        finally
        {
            EditorLocalization.SetLanguage(previousLanguage);
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
        }
        return true;
    }, Token);

    [Fact]
    public async Task InvalidWorkspaceModeEnumNormalizesToAnimation() => await session.Dispatch(() =>
    {
        string previousLanguage = EditorLocalization.CurrentLanguage;
        EditorWindow? window = null;
        EditorShellViewModel? shell = null;
        try
        {
            (window, shell, _) = CreateEditor();
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
            Flush(window);
            Assert.Equal(EditorWorkspaceMode.ModelEditing, shell.ActiveWorkspaceMode);

            Assert.True(shell.RequestWorkspaceMode((EditorWorkspaceMode)99));
            Flush(window);
            Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
            Assert.True(shell.IsAnimationWorkspace);
            Assert.False(shell.IsModelEditingWorkspace);
            Assert.False(shell.IsSceneAndRenderingWorkspace);
            Assert.True(window.FindControl<ToggleButton>("WorkspaceAnimationButton")!.IsChecked);
            Assert.False(window.FindControl<ToggleButton>("WorkspaceModelEditingButton")!.IsChecked);
            Assert.False(window.FindControl<ToggleButton>("WorkspaceSceneRenderingButton")!.IsChecked);
        }
        finally
        {
            CloseIfCreated(window, shell);
            EditorLocalization.SetLanguage(previousLanguage);
        }
        return true;
    }, Token);

    [Fact]
    public async Task ClassicEngineSceneAndRenderingWorkspaceHidesModernLightingPostProcessAndSkyControls() => await session.Dispatch(() =>
    {
        string previousLanguage = EditorLocalization.CurrentLanguage;
        string scratch = Path.Combine(Path.GetTempPath(), "mda-classic-ws-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var (shell, classicModelId) = CreateClassicShell(scratch);
            EditorWindow? window = null;
            try
            {
                window = new EditorWindow(false, new EditorPreferences { Language = "zh-CN" }, null)
                {
                    Width = 1480,
                    Height = 940
                };
                window.FindControl<EditorViewportHost>("SceneViewport")!.IsVisible = false;
                window.DataContext = shell;
                window.Show();
                Flush(window);

                Assert.False(shell.SupportsModernLightingWorkspace);

                // Direct Material page navigation is rejected under Classic engine; even if Material page state
                // was already present (e.g. restored state), switching into SceneAndRendering exits Material cleanly.
                shell.ShowInspectorPage(EditorInspectorPage.Material);
                Assert.Equal(EditorInspectorPage.Style, shell.InspectorPage);
                SetInspectorPageField(shell, EditorInspectorPage.Material);
                Assert.Equal(EditorInspectorPage.Material, shell.InspectorPage);

                Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.SceneAndRendering));
                Flush(window);
                Assert.Equal(EditorInspectorPage.Style, shell.InspectorPage);

                // Style/MME page must hide Modern post-process, sky, style global params, and Modern light buttons.
                Assert.False(window.FindControl<Button>("AddViewportLightButton")!.IsEffectivelyVisible);
                Assert.False(window.FindControl<Button>("AddBrowserLightButton")!.IsEffectivelyVisible);
                Assert.False(window.FindControl<Border>("OutlineAdditionalLights")!.IsEffectivelyVisible);
                Assert.False(window.FindControl<Expander>("StyleGlobalParametersExpander")!.IsEffectivelyVisible);
                Assert.False(window.FindControl<Expander>("PostProcessStackExpander")!.IsEffectivelyVisible);
                Assert.False(window.FindControl<Expander>("SkyEnvironmentExpander")!.IsEffectivelyVisible);
                Assert.True(window.FindControl<Button>("StyleClassicEffectsButton")!.IsEffectivelyVisible);

                // Switching to Lighting page in Classic keeps only the main track light, never Modern additional lights.
                shell.ShowInspectorPage(EditorInspectorPage.Lighting);
                Flush(window);
                Assert.True(window.FindControl<Expander>("MainLightSection")!.IsEffectivelyVisible);
                Assert.False(window.FindControl<StackPanel>("NativeLightProperties")!.IsEffectivelyVisible);
                Assert.False(window.FindControl<Button>("DeleteLightButton")!.IsEffectivelyVisible);

                // Switching to ModelEditing in Classic exposes Classic MME/Toon actions and hides Modern material action and material list.
                Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
                Flush(window);
                Assert.False(window.FindControl<Button>("WorkspaceModelMaterialsButton")!.IsEffectivelyVisible);
                Assert.False(shell.ShowsModelEditingMaterialSummary);
                Assert.False(window.FindControl<ListBox>("WorkspaceModelMaterialList")!.IsEffectivelyVisible);
                shell.MaterialInspector.Refresh(shell.Workspace, classicModelId, true, true);
                Flush(window);
                Assert.False(shell.ShowsModelEditingMaterialSummary);
                Assert.False(window.FindControl<ListBox>("WorkspaceModelMaterialList")!.IsEffectivelyVisible);
                Assert.True(window.FindControl<Button>("WorkspaceClassicEffectsButton")!.IsEffectivelyVisible);
                Assert.True(window.FindControl<Button>("WorkspaceClassicToonButton")!.IsEffectivelyVisible);
            }
            finally { CloseIfCreated(window, shell); }
        }
        finally
        {
            EditorLocalization.SetLanguage(previousLanguage);
            try { if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true); }
            catch (IOException) { }
        }
        return true;
    }, Token);

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    [InlineData("ja")]
    public async Task MinimumWindowFitsAllThreeWorkspacesWithoutZeroWidthCollapseOrHeaderClipping(string language) => await session.Dispatch(() =>
    {
        string previous = EditorLocalization.CurrentLanguage;
        EditorWindow? window = null;
        EditorShellViewModel? shell = null;
        try
        {
            (window, shell, _) = CreateEditor(width: 1100, height: 720, language: language);
            Assert.Equal(language, EditorLocalization.CurrentLanguage);
            Flush(window);

            var headerBar = window.FindControl<Border>("ProjectHeaderBar")!;
            var animBtn = window.FindControl<ToggleButton>("WorkspaceAnimationButton")!;
            var modelBtn = window.FindControl<ToggleButton>("WorkspaceModelEditingButton")!;
            var sceneBtn = window.FindControl<ToggleButton>("WorkspaceSceneRenderingButton")!;
            var saveBtn = window.FindControl<Button>("SaveProjectButton")!;
            var exportBtn = window.FindControl<Button>("OutputSettingsButton")!;
            var viewport = window.FindControl<Border>("ViewportPanel")!;
            var rightRail = window.FindControl<Border>("RightRailPanel")!;
            var leftRail = window.FindControl<Border>("TimelinePanel")!;

            foreach (var mode in new[] { EditorWorkspaceMode.Animation, EditorWorkspaceMode.ModelEditing, EditorWorkspaceMode.SceneAndRendering })
            {
                Assert.True(shell.RequestWorkspaceMode(mode));
                Flush(window);

                AssertFitIn(headerBar, animBtn, modelBtn, sceneBtn, saveBtn, exportBtn);
                AssertNoHorizontalOverlap(headerBar, animBtn, modelBtn);
                AssertNoHorizontalOverlap(headerBar, modelBtn, sceneBtn);
                AssertNoHorizontalOverlap(headerBar, sceneBtn, saveBtn);
                AssertNoHorizontalOverlap(headerBar, saveBtn, exportBtn);

                Assert.True(viewport.IsEffectivelyVisible);
                Assert.True(viewport.Bounds.Width >= EditorWorkspacePresets.MinViewportWidth - 1,
                    $"{language} {mode}: viewport width {viewport.Bounds.Width}");
                Assert.True(rightRail.IsEffectivelyVisible);
                Assert.True(rightRail.Bounds.Width >= EditorWorkspacePresets.MinRightRailWidth - 1,
                    $"{language} {mode}: right rail width {rightRail.Bounds.Width}");
                if (leftRail.IsEffectivelyVisible)
                {
                    Assert.True(leftRail.Bounds.Width >= EditorWorkspacePresets.MinLeftRailWidth - 1,
                        $"{language} {mode}: left rail width {leftRail.Bounds.Width}");
                }
            }
        }
        finally
        {
            CloseIfCreated(window, shell);
            EditorLocalization.SetLanguage(previous);
        }
        Assert.Equal(previous, EditorLocalization.CurrentLanguage);
        return true;
    }, Token);

    [Fact]
    public void CoordinatorOwnsSwitchingRulesDebounceAndReadOnlyRecoveryWithoutAvaloniaWindow()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "mda-workspace-coord-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string layoutPath = Path.Combine(tempDir, "editor-layout.json");
        try
        {
            // Seed a corrupt file to exercise read-only recovery in pure coordinator tests.
            byte[] corruptPayload = Encoding.UTF8.GetBytes("{ not-valid-json");
            File.WriteAllBytes(layoutPath, corruptPayload);
            byte[] corruptHash = SHA256.HashData(corruptPayload);

            var host = new FakeWorkspaceLayoutHost();
            var coordinator = new EditorWorkspaceLayoutCoordinator(host, shouldPersist: true, layoutPath);
            coordinator.Initialize();

            Assert.True(coordinator.IsReadOnlyRecovery);
            Assert.False(coordinator.IsDirty);
            Assert.Equal(EditorWorkspaceMode.Animation, coordinator.ActiveWorkspace);

            using var shell = new EditorShellViewModel();
            coordinator.AttachShell(shell);
            Assert.Equal(EditorLocalization.Text("Mda.Text.Workspace.LayoutReadFailed"), shell.OperationStatus);

            // Attached coordinator wires both delegates dynamically; verify before detaching to prevent vacuous null checks.
            Assert.NotNull(shell.SwitchWorkspaceRequested);
            Assert.NotNull(shell.CanRefreshWorkspaceMaterialSummary);
            host.AllowMaterialSummaryRefresh = false;
            Assert.False(shell.CanRefreshWorkspaceMaterialSummary!());
            host.AllowMaterialSummaryRefresh = true;
            Assert.True(shell.CanRefreshWorkspaceMaterialSummary!());
            host.AllowMaterialSummaryRefresh = false;
            Assert.False(shell.CanRefreshWorkspaceMaterialSummary!());

            // Flushing without user mutation leaves the corrupt file byte-for-byte untouched.
            coordinator.FlushPendingSave(captureCurrent: true);
            Assert.Equal(corruptHash, SHA256.HashData(File.ReadAllBytes(layoutPath)));

            // Busy-state gate rejects workspace switches via shell and coordinator, re-syncs controls, and schedules no save.
            SetShellBusy(shell, true);
            try
            {
                Assert.True(shell.IsBusy);
                Assert.False(shell.CanEditWorkspace);
                Assert.False(shell.SwitchToModelEditingWorkspaceCommand.CanExecute(null));
                int syncCountBeforeBusy = host.SyncModeControlsCount;
                Assert.False(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
                Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
                Assert.Equal(0, host.ScheduledDebounceCount);

                Assert.False(coordinator.TrySwitchWorkspace(EditorWorkspaceMode.SceneAndRendering));
                Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
                Assert.Equal(EditorWorkspaceMode.Animation, host.LastSyncedMode);
                Assert.True(host.SyncModeControlsCount > syncCountBeforeBusy);
                Assert.Equal(0, host.ScheduledDebounceCount);

                int syncBeforeSelect = host.SyncModeControlsCount;
                coordinator.SelectWorkspace(EditorWorkspaceMode.ModelEditing);
                Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
                Assert.Equal(EditorWorkspaceMode.Animation, host.LastSyncedMode);
                Assert.True(host.SyncModeControlsCount > syncBeforeSelect);
                Assert.Equal(0, host.ScheduledDebounceCount);
            }
            finally
            {
                SetShellBusy(shell, false);
            }
            Assert.False(shell.IsBusy);
            Assert.True(shell.CanEditWorkspace);
            Assert.True(shell.SwitchToModelEditingWorkspaceCommand.CanExecute(null));

            // Inline lighting rejection blocks leaving Lighting page and re-syncs controls.
            shell.ShowInspectorPage(EditorInspectorPage.Lighting);
            host.InlineLightingIsValid = false;
            Assert.False(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
            Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
            Assert.Equal(EditorInspectorPage.Lighting, shell.InspectorPage);
            Assert.Equal(EditorWorkspaceMode.Animation, host.LastSyncedMode);
            Assert.Equal(0, host.ScheduledDebounceCount);

            // Once inline lighting validates, switching to ModelEditing exits Lighting to Style and schedules debounce.
            host.InlineLightingIsValid = true;
            host.CurrentLayout = EditorWorkspacePresets.Animation with { LeftRailWidth = 388 };
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
            Assert.Equal(EditorWorkspaceMode.ModelEditing, shell.ActiveWorkspaceMode);
            Assert.Equal(EditorInspectorPage.Style, shell.InspectorPage);
            Assert.False(coordinator.IsReadOnlyRecovery);
            Assert.True(coordinator.IsDirty);
            Assert.Equal(1, host.ScheduledDebounceCount);

            // Additional layout mutations coalesce onto the debounce timer until it elapses.
            host.CurrentLayout = EditorWorkspacePresets.ModelEditing with { RightRailWidth = 444 };
            coordinator.NotifyLayoutMutated();
            Assert.Equal(2, host.ScheduledDebounceCount);
            Assert.Equal(corruptHash, SHA256.HashData(File.ReadAllBytes(layoutPath)));

            // Firing the debounce callback persists the coalesced state cleanly.
            host.FirePendingDebounce();
            Assert.False(coordinator.IsDirty);
            var reloaded = EditorWorkspaceLayoutState.Load(out string? reloadDiag, layoutPath);
            Assert.Null(reloadDiag);
            Assert.Equal(EditorWorkspaceMode.ModelEditing, reloaded.ActiveWorkspace);
            Assert.Equal(388, reloaded.GetLayout(EditorWorkspaceMode.Animation).LeftRailWidth);
            Assert.Equal(444, reloaded.GetLayout(EditorWorkspaceMode.ModelEditing).RightRailWidth);

            // Reset restores ModelEditing defaults, resets outline filter, and schedules a save.
            coordinator.ResetCurrentWorkspace();
            Assert.Equal(1, host.ResetOutlineFilterCount);
            Assert.Equal(EditorWorkspacePresets.DefaultModelEditingRightRailWidth,
                coordinator.State.GetLayout(EditorWorkspaceMode.ModelEditing).RightRailWidth);
            host.FirePendingDebounce();

            var afterReset = EditorWorkspaceLayoutState.Load(out string? resetDiag, layoutPath);
            Assert.Null(resetDiag);
            Assert.Equal(EditorWorkspacePresets.DefaultModelEditingRightRailWidth,
                afterReset.GetLayout(EditorWorkspaceMode.ModelEditing).RightRailWidth);

            // Detaching the shell clears injected callbacks.
            coordinator.AttachShell(null);
            Assert.Null(shell.SwitchWorkspaceRequested);
            Assert.Null(shell.CanRefreshWorkspaceMaterialSummary);

            // Classic engine entering SceneAndRendering via coordinator exits Material inspector page to Style.
            string classicScratch = Path.Combine(tempDir, "classic-coord");
            Directory.CreateDirectory(classicScratch);
            var (classicShell, _) = CreateClassicShell(classicScratch);
            using (classicShell)
            {
                var classicHost = new FakeWorkspaceLayoutHost();
                var classicCoordinator = new EditorWorkspaceLayoutCoordinator(classicHost, shouldPersist: false);
                classicCoordinator.Initialize();
                classicCoordinator.AttachShell(classicShell);
                Assert.False(classicShell.SupportsModernLightingWorkspace);

                SetInspectorPageField(classicShell, EditorInspectorPage.Material);
                Assert.Equal(EditorInspectorPage.Material, classicShell.InspectorPage);

                Assert.True(classicShell.RequestWorkspaceMode(EditorWorkspaceMode.SceneAndRendering));
                Assert.Equal(EditorWorkspaceMode.SceneAndRendering, classicShell.ActiveWorkspaceMode);
                Assert.Equal(EditorInspectorPage.Style, classicShell.InspectorPage);
                classicCoordinator.AttachShell(null);
            }

            // FlushPendingSave catches the full IsStorageFailure family (e.g. ArgumentException from an invalid path)
            // after read-only recovery is unlocked by a user mutation.
            var invalidPathHost = new FakeWorkspaceLayoutHost();
            var invalidPathCoordinator = new EditorWorkspaceLayoutCoordinator(invalidPathHost, shouldPersist: true, "bad\0layout.json");
            invalidPathCoordinator.Initialize();
            Assert.True(invalidPathCoordinator.IsReadOnlyRecovery);
            using var invalidPathShell = new EditorShellViewModel();
            invalidPathCoordinator.AttachShell(invalidPathShell);
            Assert.True(invalidPathShell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
            Assert.False(invalidPathCoordinator.IsReadOnlyRecovery);
            Assert.True(invalidPathCoordinator.IsDirty);
            var flushException = Record.Exception(() => invalidPathCoordinator.FlushPendingSave(captureCurrent: true));
            Assert.Null(flushException);
            Assert.False(invalidPathCoordinator.IsDirty);
            invalidPathCoordinator.AttachShell(null);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void ShellViewModelUsesInjectedMaterialSummaryCallbackWithoutAvaloniaCoupling()
    {
        using var shell = new EditorShellViewModel();
        var model = MorphApplicationTests.Model([]);
        string path = Path.Combine(Path.GetTempPath(), "workspace-vm-callback-fixture.pmx");
        Guid id = shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path, Token), ModelRole.Character);
        shell.RefreshWorkspace(id);

        // Without an injected callback, switching to ModelEditing stays safe and does not materialize material drafts.
        Assert.Null(shell.CanRefreshWorkspaceMaterialSummary);
        Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
        Assert.Equal(EditorWorkspaceMode.ModelEditing, shell.ActiveWorkspaceMode);
        Assert.False(shell.MaterialInspector.HasMaterials);

        // With an explicit callback returning false, switching into ModelEditing suppresses refresh;
        // returning true invokes it exactly once.
        int callbackCount = 0;
        int materialRefreshCount = 0;
        bool allowRefresh = false;
        shell.MaterialInspector.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(EditorMaterialInspectorViewModel.Materials))
                materialRefreshCount++;
        };
        shell.CanRefreshWorkspaceMaterialSummary = () =>
        {
            callbackCount++;
            return allowRefresh;
        };

        Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.Animation));
        callbackCount = 0;
        materialRefreshCount = 0;

        Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
        Assert.Equal(1, callbackCount);
        Assert.Equal(0, materialRefreshCount);
        Assert.False(shell.MaterialInspector.HasMaterials);

        Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.Animation));
        callbackCount = 0;
        materialRefreshCount = 0;
        allowRefresh = true;

        Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
        Assert.Equal(1, callbackCount);
        Assert.Equal(1, materialRefreshCount);
        Assert.True(shell.MaterialInspector.HasMaterials);
        Assert.True(shell.ShowsModelEditingMaterialSummary);
    }

    [Fact]
    public async Task ModelEditingSwitchAndAttachDeduplicateMaterialInspectorRefreshAndHonorHostCallback() => await session.Dispatch(() =>
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "mda-workspace-dedup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string layoutPath = Path.Combine(tempDir, "editor-layout.json");
        try
        {
            var model = MorphApplicationTests.Model([]);
            string modelPath = Path.Combine(tempDir, "dedup-fixture.pmx");
            using var shell = new EditorShellViewModel();
            Guid id = shell.Workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(model, modelPath, Token), ModelRole.Character);
            shell.RefreshWorkspace(id);

            int materialRefreshCount = 0;
            shell.MaterialInspector.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorMaterialInspectorViewModel.Materials))
                    materialRefreshCount++;
            };

            var host = new FakeWorkspaceLayoutHost { AllowMaterialSummaryRefresh = false };
            var coordinator = new EditorWorkspaceLayoutCoordinator(host, shouldPersist: true, layoutPath);
            coordinator.Initialize();
            coordinator.AttachShell(shell);

            // Switching to ModelEditing while host opts out refreshes MaterialInspector once with buildMaterialDraft=false.
            materialRefreshCount = 0;
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
            Assert.Equal(1, materialRefreshCount);
            Assert.False(shell.MaterialInspector.HasMaterials);

            // Switching to ModelEditing while host allows refresh invokes MaterialInspector.Refresh once (not 3x).
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.Animation));
            host.AllowMaterialSummaryRefresh = true;
            materialRefreshCount = 0;
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
            Assert.Equal(1, materialRefreshCount);
            Assert.True(shell.MaterialInspector.HasMaterials);
            Assert.True(shell.ShowsModelEditingMaterialSummary);

            // Persist ModelEditing and verify AttachShell onto a fresh shell refreshes MaterialInspector once (not 2x).
            coordinator.FlushPendingSave(captureCurrent: true);
            coordinator.AttachShell(null);

            using var reopenedShell = new EditorShellViewModel();
            Guid reopenedId = reopenedShell.Workspace.AddModel(
                modelPath, EditorProjectWorkspace.CreateModelAsset(model, modelPath, Token), ModelRole.Character);
            reopenedShell.RefreshWorkspace(reopenedId);

            int attachRefreshCount = 0;
            reopenedShell.MaterialInspector.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(EditorMaterialInspectorViewModel.Materials))
                    attachRefreshCount++;
            };

            var reopenHost = new FakeWorkspaceLayoutHost { AllowMaterialSummaryRefresh = true };
            var reopenCoordinator = new EditorWorkspaceLayoutCoordinator(reopenHost, shouldPersist: true, layoutPath);
            reopenCoordinator.Initialize();
            reopenCoordinator.AttachShell(reopenedShell);
            Assert.Equal(EditorWorkspaceMode.ModelEditing, reopenedShell.ActiveWorkspaceMode);
            Assert.Equal(1, attachRefreshCount);
            Assert.True(reopenedShell.MaterialInspector.HasMaterials);
            reopenCoordinator.AttachShell(null);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
        }
        return true;
    }, Token);

    [Fact]
    public async Task BusyOperationRejectsWorkspaceSwitchInWindowAndRestoresAfterCompletion() => await session.Dispatch(async () =>
    {
        string previousLanguage = EditorLocalization.CurrentLanguage;
        EditorWindow? window = null;
        EditorShellViewModel? shell = null;
        try
        {
            (window, shell, _) = CreateEditor();
            var switcher = window.FindControl<Border>("WorkspaceModeSwitcher")!;
            var animBtn = window.FindControl<ToggleButton>("WorkspaceAnimationButton")!;
            var modelBtn = window.FindControl<ToggleButton>("WorkspaceModelEditingButton")!;

            await shell.RunOperationAsync("busy-workspace-test", () =>
            {
                Flush(window);
                Assert.True(shell.IsBusy);
                Assert.False(shell.CanEditWorkspace);
                Assert.False(switcher.IsEffectivelyEnabled);
                Assert.False(shell.SwitchToModelEditingWorkspaceCommand.CanExecute(null));
                Assert.False(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
                Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
                Assert.True(animBtn.IsChecked);
                Assert.False(modelBtn.IsChecked);
                return Task.CompletedTask;
            });

            Flush(window);
            Assert.False(shell.IsBusy);
            Assert.True(switcher.IsEffectivelyEnabled);
            Assert.True(shell.SwitchToModelEditingWorkspaceCommand.CanExecute(null));
            Assert.True(shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing));
            Assert.Equal(EditorWorkspaceMode.ModelEditing, shell.ActiveWorkspaceMode);
        }
        finally
        {
            CloseIfCreated(window, shell);
            EditorLocalization.SetLanguage(previousLanguage);
        }
        return true;
    }, Token);

    [Fact]
    public void SharedLocalJsonStorageServesPreferencesAndLayoutWithIndependentBounds()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "mda-local-json-storage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string prefsPath = Path.Combine(tempDir, "editor-preferences.json");
            string layoutPath = Path.Combine(tempDir, "editor-layout.json");

            var prefs = new EditorPreferences { ThemeIndex = 1, Language = "ja", ShowWorldGuides = false };
            prefs.Save(prefsPath);
            var loadedPrefs = EditorPreferences.Load(out string? prefsDiag, prefsPath);
            Assert.Null(prefsDiag);
            Assert.Equal(1, loadedPrefs.ThemeIndex);
            Assert.Equal("ja", loadedPrefs.Language);
            Assert.False(loadedPrefs.ShowWorldGuides);

            var layout = EditorWorkspaceLayoutState.Default
                .WithActiveWorkspace(EditorWorkspaceMode.SceneAndRendering)
                .WithWorkspaceLayout(EditorWorkspaceMode.SceneAndRendering,
                    EditorWorkspacePresets.SceneAndRendering with { RightRailWidth = 355 });
            layout.Save(layoutPath);
            var loadedLayout = EditorWorkspaceLayoutState.Load(out string? layoutDiag, layoutPath);
            Assert.Null(layoutDiag);
            Assert.Equal(EditorWorkspaceMode.SceneAndRendering, loadedLayout.ActiveWorkspace);
            Assert.Equal(355, loadedLayout.GetLayout(EditorWorkspaceMode.SceneAndRendering).RightRailWidth);

            // A 300 KiB payload exceeds layout's 256 KiB bound but stays within preferences' 512 KiB bound.
            string paddedLayoutPath = Path.Combine(tempDir, "300k-layout.json");
            byte[] paddedPayload = Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"activeWorkspace\":\"animation\",\"workspaces\":{}}" + new string(' ', 300 * 1024));
            File.WriteAllBytes(paddedLayoutPath, paddedPayload);
            var rejectedLayout = EditorWorkspaceLayoutState.Load(out string? oversizedDiag, paddedLayoutPath);
            Assert.NotNull(oversizedDiag);
            Assert.Equal(EditorWorkspaceMode.Animation, rejectedLayout.ActiveWorkspace);
            Assert.NotNull(EditorLocalJsonStorage.ReadBounded(paddedLayoutPath, 512 * 1024));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
        }
    }

    private static (EditorWindow Window, EditorShellViewModel Shell, Guid ActorId) CreateEditor(
        double width = 1480,
        double height = 940,
        string language = "zh-CN",
        string? workspaceLayoutPath = null,
        string? modelDirectory = null)
    {
        var model = MorphApplicationTests.Model(new[] { "brow", "eyes", "mouth", "other" }.Select((name, index) =>
            new PmxMorph
            {
                Name = name,
                EnglishName = "",
                Type = PmxMorphType.Position,
                ControlPanel = (byte)(index + 1),
                PositionOffsets = [new(0, Vector3.UnitY)]
            }).ToArray());
        var shell = new EditorShellViewModel();
        EditorWindow? window = null;
        try
        {
            string path = Path.Combine(modelDirectory ?? Path.GetTempPath(), "workspace-layout-fixture.pmx");
            if (modelDirectory is not null) File.WriteAllBytes(path, PmxWriter.ToBytes(model));
            Guid id = shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path, Token), ModelRole.Character);
            shell.Workspace.CommitMotion(id, new VmdMotion
            {
                BoneKeyframes = [new() { BoneName = "root", Frame = 3 }],
                MorphKeyframes = [MorphApplicationTests.Key("eyes", 0, 0), MorphApplicationTests.Key("eyes", 10, 1)]
            });
            shell.RefreshWorkspace(id);

            window = new EditorWindow(false, new EditorPreferences { Language = language }, workspaceLayoutPath)
            {
                Width = width,
                Height = height
            };
            window.FindControl<EditorViewportHost>("SceneViewport")!.IsVisible = false;
            window.DataContext = shell;
            window.Show();
            Flush(window);
            return (window, shell, id);
        }
        catch
        {
            CloseIfCreated(window, shell);
            throw;
        }
    }

    private static (EditorShellViewModel Shell, Guid ModelId) CreateClassicShell(string scratch)
    {
        string[] dllNames = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
        foreach (string dll in dllNames) File.WriteAllBytes(Path.Combine(scratch, dll), [1]);
        var classicEngine = new EditorClassicRenderEngine(
            new(Path.Combine(scratch, dllNames[0]), Path.Combine(scratch, dllNames[1]), Path.Combine(scratch, dllNames[2])),
            scratch);

        var shell = new EditorShellViewModel(new PmmCameraPose(new Vector3(0, 10, 0), Vector3.Zero, -45, 30, true), classicEngine);
        string classicModelPath = Path.Combine(scratch, "classic-fixture.pmx");
        var classicModel = EditorClassicToonPackageTests.Model();
        var classicComposition = new SceneCompositionEditor();
        var classicAsset = EditorProjectWorkspace.CreateModelAsset(classicModel, classicModelPath, Token);
        Guid classicModelId = classicComposition.Add("ClassicActor", classicModelPath, ModelRole.Character, classicAsset.Source).Id;
        var classicSession = new SceneProjectSession(
            classicComposition,
            new(),
            [new(classicModelId, classicModel, new VmdMotion(), PhysicsEnabled: false)],
            new NoPhysics());
        typeof(EditorProjectWorkspace).GetProperty("Session")!.SetValue(shell.Workspace, classicSession);
        shell.RefreshWorkspace(classicModelId);
        return (shell, classicModelId);
    }

    private static void SetInspectorPageField(EditorShellViewModel shell, EditorInspectorPage page)
        => typeof(EditorShellViewModel).GetField("inspectorPage", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(shell, page);

    private static void SetShellBusy(EditorShellViewModel shell, bool busy)
        => typeof(EditorShellViewModel).GetProperty(nameof(EditorShellViewModel.IsBusy))!.SetValue(shell, busy);

    private static void AssertFitIn(Control container, params Control[] children)
    {
        foreach (var control in children)
        {
            Assert.True(control.IsEffectivelyVisible, control.Name);
            Assert.True(control.Bounds.Width > 8 && control.Bounds.Height > 8, $"{control.Name} collapsed to {control.Bounds.Size}");
            var first = control.TranslatePoint(default, container)!.Value;
            var last = control.TranslatePoint(new Point(control.Bounds.Width, control.Bounds.Height), container)!.Value;
            Assert.True(first.X >= -1 && first.Y >= -1 && last.X <= container.Bounds.Width + 1 && last.Y <= container.Bounds.Height + 1,
                $"{control.Name}: {first}..{last} outside {container.Bounds.Size}");
        }
    }

    private static void AssertNoHorizontalOverlap(Control container, Control left, Control right)
    {
        var leftEdge = left.TranslatePoint(new Point(left.Bounds.Width, 0), container)!.Value.X;
        var rightEdge = right.TranslatePoint(default, container)!.Value.X;
        Assert.True(leftEdge <= rightEdge + 1, $"{left.Name} right edge {leftEdge} overlaps {right.Name} left edge {rightEdge}");
    }

    private static void Click(Window window, Control control)
    {
        Assert.True(control.IsEffectivelyEnabled);
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Flush(window);
    }

    private static void Flush(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static void CloseIfCreated(EditorWindow? window, EditorShellViewModel? shell)
    {
        if (window is not null && shell is not null)
            Close(window, shell);
        else
            shell?.Dispose();
    }

    private static void Close(EditorWindow window, EditorShellViewModel shell)
    {
        typeof(EditorWindow).GetField("_closingConfirmed", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, true);
        window.FindControl<EditorViewportHost>("SceneViewport")?.Dispose();
        window.Close();
        Dispatcher.UIThread.RunJobs();
        shell.Dispose();
    }

    private sealed class FakeWorkspaceLayoutHost : IEditorWorkspaceLayoutHost
    {
        private Action? _pendingDebounce;

        public double AvailableWidth { get; set; } = 1480;
        public EditorWorkspacePanelLayout CurrentLayout { get; set; } = EditorWorkspacePresets.Animation;
        public bool InlineLightingIsValid { get; set; } = true;
        public bool AllowMaterialSummaryRefresh { get; set; }
        public EditorWorkspaceMode LastSyncedMode { get; private set; }
        public int SyncModeControlsCount { get; private set; }
        public int ResetOutlineFilterCount { get; private set; }
        public int ScheduledDebounceCount { get; private set; }

        public double GetAvailableWindowWidth() => AvailableWidth;
        public EditorWorkspacePanelLayout CapturePanelLayout() => CurrentLayout;

        public void ApplyPanelLayout(EditorWorkspacePanelLayout layout, double fittedLeftWidth, double fittedRightWidth)
            => CurrentLayout = layout with { LeftRailWidth = fittedLeftWidth, RightRailWidth = fittedRightWidth };

        public void ApplyProgressiveDisclosure(EditorWorkspaceMode mode) { }
        public void SyncModeControls(EditorWorkspaceMode mode)
        {
            LastSyncedMode = mode;
            SyncModeControlsCount++;
        }
        public void ResetOutlineFilter(bool isLightingPage) => ResetOutlineFilterCount++;
        public bool TryValidateInlineLighting() => InlineLightingIsValid;
        public bool CanRefreshMaterialSummary() => AllowMaterialSummaryRefresh;
        public void RefreshPostSwitchPresentation(EditorShellViewModel shell) { }

        public void ScheduleDebouncedSave(TimeSpan delay, Action onElapsed)
        {
            ScheduledDebounceCount++;
            _pendingDebounce = onElapsed;
        }

        public void CancelDebouncedSave() => _pendingDebounce = null;

        public void FirePendingDebounce()
        {
            var action = _pendingDebounce;
            _pendingDebounce = null;
            action?.Invoke();
        }
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => throw new InvalidOperationException();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new InvalidOperationException();
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
