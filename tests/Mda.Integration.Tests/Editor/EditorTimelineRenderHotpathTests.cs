// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Mda.App.Controls;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EditorTimelineSelectionIndexTests
{
    [Fact]
    public void SelectedKeyframeIndexMatchesNaiveChannelAndGroupProjectionForLargeSelection()
    {
        var tracks = new List<EditorTimelineTrack>();
        var bones = new List<PmxBone>();
        var morphs = new List<PmxMorph>();
        var frames = Enumerable.Range(0, 100).Select(i => (uint)(i * 3)).ToArray();

        for (int i = 0; i < 60; i++)
        {
            string name = i == 0 ? "Shared" : $"Bone{i:D2}";
            bones.Add(new PmxBone
            {
                Name = name, EnglishName = string.Empty, Position = Vector3.Zero,
                ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate
            });
            tracks.Add(new EditorTimelineTrack(KeyframeTrackKind.Bone, name, frames));
        }

        for (int i = 0; i < 20; i++)
        {
            string name = i == 0 ? "Shared" : $"Morph{i:D2}";
            morphs.Add(new PmxMorph
            {
                Name = name, EnglishName = string.Empty, Type = PmxMorphType.Position, ControlPanel = 0
            });
            tracks.Add(new EditorTimelineTrack(KeyframeTrackKind.Morph, name, frames));
        }

        tracks.Add(new EditorTimelineTrack(KeyframeTrackKind.Ik, string.Empty, frames));

        var model = new PmxModel
        {
            Header = null!, Name = "LargeModel", EnglishName = string.Empty, Comment = string.Empty, EnglishComment = string.Empty,
            Vertices = [], Faces = [], Textures = [], Materials = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Bones = bones,
            Morphs = morphs,
            DisplayFrames =
            [
                // Group 0: mixed Bone+Morph with colliding channel name "Shared" + multiple bones (multi-selected group)
                Display("MixedMulti",
                    new(PmxDisplayTargetType.Bone, 0),
                    new(PmxDisplayTargetType.Morph, 0),
                    new(PmxDisplayTargetType.Bone, 1),
                    new(PmxDisplayTargetType.Bone, 2)),
                // Group 1: single selected channel + unselected sibling (tests single-channel fast path)
                Display("SingleSelected",
                    new(PmxDisplayTargetType.Bone, 3),
                    new(PmxDisplayTargetType.Bone, 4)),
                // Group 2: multi-selected group immediately after Group 0/1 (tests scratch buffer isolation)
                Display("SecondMulti",
                    new(PmxDisplayTargetType.Bone, 5),
                    new(PmxDisplayTargetType.Bone, 6),
                    new(PmxDisplayTargetType.Morph, 1)),
                // Group 3: duplicate member from Group 0 (tests repeated membership across groups)
                Display("DuplicateMember",
                    new PmxDisplayTarget(PmxDisplayTargetType.Bone, 0)),
                // Group 4: completely unselected group
                Display("Unselected",
                    new(PmxDisplayTargetType.Bone, 58),
                    new(PmxDisplayTargetType.Bone, 59))
            ]
        };

        var groups = EditorTimelineGrouping.Build(model, tracks, "large");
        var rows = new List<EditorTimelineRow>();
        foreach (var group in groups)
        {
            rows.Add(group.Summary);
            rows.AddRange(group.Children);
        }
        foreach (var track in tracks)
            rows.Add(new EditorTimelineRow(track));

        // Build a large selection (>5000 keys) with intentional partial selection at shared frame 30,
        // full selection at shared frame 60, and duplicate addresses.
        var selection = new List<KeyframeAddress>(5500);
        for (int i = 0; i < 55; i++)
        {
            if (i == 4) continue; // Keep Bone04 unselected for SingleSelected group fast-path test.
            string name = i == 0 ? "Shared" : $"Bone{i:D2}";
            for (int f = 0; f < frames.Length; f++)
            {
                if (i == 0 && frames[f] == 30) continue; // Only Morph("Shared", 30) + Bone01/02 selected at frame 30.
                selection.Add(KeyframeAddress.Bone(name, frames[f]));
            }
        }
        for (int i = 0; i < 10; i++)
        {
            string name = i == 0 ? "Shared" : $"Morph{i:D2}";
            for (int f = 0; f < frames.Length; f += 2)
                selection.Add(KeyframeAddress.Morph(name, frames[f]));
        }
        selection.Add(KeyframeAddress.Ik(30));
        selection.Add(KeyframeAddress.Ik(30)); // Duplicate entry

        var naiveSet = selection.ToHashSet();
        var index = new EditorTimeline.SelectedKeyframeIndex();
        index.Rebuild(selection);

        foreach (var row in rows)
        {
            var expected = naiveSet.Where(row.ContainsChannel).Select(k => k.Frame).ToHashSet();
            var actual = index.GetSelectedFramesForRow(row);
            if (expected.Count == 0)
            {
                Assert.Null(actual);
            }
            else
            {
                Assert.NotNull(actual);
                Assert.True(expected.SetEquals(actual!), $"Selected frames mismatch for row '{row.Label}'.");
            }
        }

        // Verify partial vs full selection at shared frames on the mixed group summary row.
        var mixedSummary = groups[0].Summary;
        Assert.True(index.HasUnselectedAddressAt(mixedSummary, 30)); // Bone("Shared", 30) is unselected while Morph("Shared", 30) is selected.
        Assert.False(index.HasUnselectedAddressAt(mixedSummary, 60)); // All 4 members of MixedMulti are selected at frame 60.

        // Verify reuse across rebuilds (including empty and null selections) never leaks prior state.
        index.Rebuild([]);
        foreach (var row in rows)
            Assert.Null(index.GetSelectedFramesForRow(row));
        Assert.True(index.HasUnselectedAddressAt(mixedSummary, 30)); // No address selected => unselected addresses exist at frame 30.
        Assert.False(index.HasUnselectedAddressAt(mixedSummary, 999999)); // No authored address at this frame.

        index.Rebuild([KeyframeAddress.Morph("Shared", 9)]);
        Assert.Equal(new uint[] { 9 }, index.GetSelectedFramesForRow(mixedSummary)!.Order().ToArray());
        Assert.Null(index.GetSelectedFramesForRow(groups[3].Summary)); // DuplicateMember has only Bone("Shared"), not Morph("Shared").
        Assert.True(index.HasUnselectedAddressAt(mixedSummary, 9));

        index.Rebuild(null);
        Assert.Null(index.GetSelectedFramesForRow(mixedSummary));
    }

    private static PmxDisplayFrame Display(string label, params PmxDisplayTarget[] targets) =>
        new() { Name = label, EnglishName = string.Empty, Type = PmxDisplayFrameType.Default, Targets = targets };
}

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorTimelineRenderHotpathTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);

    [Fact]
    public async Task PlayheadSweepHitsRulerCacheAndReusesPensAndMarkerGeometryWithExactPixels() => await session.Dispatch(() =>
    {
        var (window, timeline) = CreateWindow();
        try
        {
            RenderStep(window);
            int tracksBefore = timeline.TrackLayerRenderCount;
            int playheadBefore = timeline.PlayheadLayerRenderCount;
            int rebuildsBefore = timeline.RulerCacheRebuildCount;
            int hitsBefore = timeline.RulerCacheHitCount;
            int markerBuildsBefore = timeline.PlayheadMarkerGeometryBuildCount;
            int playheadPensBefore = timeline.PlayheadPenRebuildCount;
            int gridPensBefore = timeline.GridPenRebuildCount;

            Assert.True(rebuildsBefore >= 1);
            Assert.Equal(1, markerBuildsBefore);
            Assert.Equal(1, playheadPensBefore);
            Assert.Equal(1, gridPensBefore);

            // Simulate 60 consecutive playback frames inside the visible viewport,
            // crossing major tick labels (e.g., 10, 20, 30, 40, 50, 60).
            for (int frame = 1; frame <= 60; frame++)
            {
                timeline.CurrentFrame = frame;
                RenderStep(window);
            }

            Assert.Equal(0, timeline.TrackLayerRenderCount - tracksBefore);
            Assert.Equal(60, timeline.PlayheadLayerRenderCount - playheadBefore);
            Assert.Equal(0, timeline.RulerCacheRebuildCount - rebuildsBefore);
            Assert.Equal(60, timeline.RulerCacheHitCount - hitsBefore);
            Assert.Equal(0, timeline.PlayheadMarkerGeometryBuildCount - markerBuildsBefore);
            Assert.Equal(0, timeline.PlayheadPenRebuildCount - playheadPensBefore);
            Assert.Equal(0, timeline.GridPenRebuildCount - gridPensBefore);

            // Verify pixel parity on both a frame colliding with a major label and a clear frame.
            foreach (int checkFrame in new[] { 40, 37 })
            {
                timeline.CurrentFrame = checkFrame;
                AssertMatchesFresh(window, fresh => fresh.CurrentFrame = checkFrame, $"playback-frame-{checkFrame}");
            }

            return true;
        }
        finally { window.Close(); }
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task ZoomScrollResizeFontAndThemeChangesInvalidateCachesAndRenderBitExact() => await session.Dispatch(() =>
    {
        var (window, timeline) = CreateWindow();
        try
        {
            RenderStep(window);
            int rebuilds = timeline.RulerCacheRebuildCount;
            int gridPens = timeline.GridPenRebuildCount;
            int playheadPens = timeline.PlayheadPenRebuildCount;

            // 1. Zoom change
            timeline.PixelsPerFrame = 3.5;
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);
            rebuilds = timeline.RulerCacheRebuildCount;
            AssertMatchesFresh(window, t => t.PixelsPerFrame = 3.5, "zoom");

            // 2. Horizontal scroll change (keep CurrentFrame inside the scrolled viewport so resize does not auto-scroll)
            timeline.FirstVisibleFrame = 42.5;
            timeline.CurrentFrame = 60;
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);
            rebuilds = timeline.RulerCacheRebuildCount;
            AssertMatchesFresh(window, t => { t.PixelsPerFrame = 3.5; t.FirstVisibleFrame = 42.5; t.CurrentFrame = 60; }, "scroll");

            // 3. Header width change
            timeline.TrackHeaderWidth = 160;
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);
            rebuilds = timeline.RulerCacheRebuildCount;
            AssertMatchesFresh(window, t => { t.PixelsPerFrame = 3.5; t.FirstVisibleFrame = 42.5; t.CurrentFrame = 60; t.TrackHeaderWidth = 160; }, "header");

            // 4. Control/window width resize
            window.Width = 720;
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);
            rebuilds = timeline.RulerCacheRebuildCount;
            AssertMatchesFresh(window, t => { t.PixelsPerFrame = 3.5; t.FirstVisibleFrame = 42.5; t.CurrentFrame = 60; t.TrackHeaderWidth = 160; }, "resize", width: 720);

            // 5. Font size change
            timeline.FontSize = 15;
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);
            rebuilds = timeline.RulerCacheRebuildCount;
            AssertMatchesFresh(window, t => { t.PixelsPerFrame = 3.5; t.FirstVisibleFrame = 42.5; t.CurrentFrame = 60; t.TrackHeaderWidth = 160; t.FontSize = 15; }, "font-size", width: 720);

            // 6. Font weight change
            timeline.FontWeight = FontWeight.Bold;
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);
            rebuilds = timeline.RulerCacheRebuildCount;
            AssertMatchesFresh(window, t =>
            {
                t.PixelsPerFrame = 3.5; t.FirstVisibleFrame = 42.5; t.CurrentFrame = 60; t.TrackHeaderWidth = 160;
                t.FontSize = 15; t.FontWeight = FontWeight.Bold;
            }, "font-weight", width: 720);

            // 7. Theme brush replacement (Foreground + GridBrush + PlayheadBrush)
            var lightForeground = new SolidColorBrush(Color.Parse("#24292F"));
            var lightGrid = new SolidColorBrush(Color.Parse("#D0D7DE"));
            var lightPlayhead = new SolidColorBrush(Color.Parse("#0969DA"));
            var lightBackground = new SolidColorBrush(Color.Parse("#FFFFFF"));
            timeline.Background = lightBackground;
            timeline.Foreground = lightForeground;
            timeline.GridBrush = lightGrid;
            timeline.PlayheadBrush = lightPlayhead;
            timeline.CurrentFrame = 60;
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);
            Assert.Equal(gridPens + 1, timeline.GridPenRebuildCount);
            Assert.Equal(playheadPens + 1, timeline.PlayheadPenRebuildCount);
            rebuilds = timeline.RulerCacheRebuildCount;
            AssertMatchesFresh(window, t =>
            {
                t.PixelsPerFrame = 3.5; t.FirstVisibleFrame = 42.5; t.TrackHeaderWidth = 160;
                t.FontSize = 15; t.FontWeight = FontWeight.Bold;
                t.Background = new SolidColorBrush(Color.Parse("#FFFFFF"));
                t.Foreground = new SolidColorBrush(Color.Parse("#24292F"));
                t.GridBrush = new SolidColorBrush(Color.Parse("#D0D7DE"));
                t.PlayheadBrush = new SolidColorBrush(Color.Parse("#0969DA"));
                t.CurrentFrame = 60;
            }, "theme-switch", width: 720);

            // 8. In-place SolidColorBrush color mutation invalidates ruler label cache on next playhead render
            lightForeground.Color = Color.Parse("#8250DF");
            timeline.CurrentFrame = 61;
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);
            rebuilds = timeline.RulerCacheRebuildCount;
            AssertMatchesFresh(window, t =>
            {
                t.PixelsPerFrame = 3.5; t.FirstVisibleFrame = 42.5; t.TrackHeaderWidth = 160;
                t.FontSize = 15; t.FontWeight = FontWeight.Bold;
                t.Background = new SolidColorBrush(Color.Parse("#FFFFFF"));
                t.Foreground = new SolidColorBrush(Color.Parse("#8250DF"));
                t.GridBrush = new SolidColorBrush(Color.Parse("#D0D7DE"));
                t.PlayheadBrush = new SolidColorBrush(Color.Parse("#0969DA"));
                t.CurrentFrame = 61;
            }, "brush-color-mutation", width: 720);

            // 9. Focus pen reused across playback frames once focused
            Assert.True(timeline.Focus());
            RenderStep(window);
            int focusPens = timeline.FocusPenRebuildCount;
            Assert.Equal(1, focusPens);
            for (int frame = 62; frame <= 66; frame++)
            {
                timeline.CurrentFrame = frame;
                RenderStep(window);
            }
            Assert.Equal(focusPens, timeline.FocusPenRebuildCount);
            Assert.Equal(rebuilds, timeline.RulerCacheRebuildCount);

            // 10. Foreground cleared to null and restored
            timeline.Foreground = null;
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);
            rebuilds = timeline.RulerCacheRebuildCount;
            timeline.Foreground = new SolidColorBrush(Color.Parse("#8B96A3"));
            RenderStep(window);
            Assert.Equal(rebuilds + 1, timeline.RulerCacheRebuildCount);

            return true;
        }
        finally { window.Close(); }
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task LargeSelectionGroupedExpandCollapsePartialDragAndBoxSelectRenderBitExact() => await session.Dispatch(() =>
    {
        var (tracks, groups, largeSelection) = BuildLargeGroupedScenario();
        var (window, timeline) = CreateWindow(tracks);
        try
        {
            timeline.Groups = groups;
            timeline.SelectedKeyframes = largeSelection;
            timeline.CurrentFrame = 15;
            AssertMatchesFreshScenario(window, tracks, t =>
            {
                t.Groups = groups;
                t.SelectedKeyframes = largeSelection;
                t.CurrentFrame = 15;
            }, "collapsed-large-selection");

            // Expand first group so summary row and child rows render together under large selection.
            timeline.SetGroupExpanded(groups[0].Key, true);
            AssertMatchesFreshScenario(window, tracks, t =>
            {
                t.Groups = groups;
                t.SelectedKeyframes = largeSelection;
                t.CurrentFrame = 15;
                t.SetGroupExpanded(groups[0].Key, true);
            }, "expanded-large-selection");

            // Collapse back and drag a partially-selected frame (frame 30: Bone00 selected, Morph00 unselected)
            // so the group summary must draw both the unmoved source diamond and the moved preview diamond.
            timeline.SetGroupExpanded(groups[0].Key, false);
            var partialSelection = largeSelection.Where(k => k != KeyframeAddress.Morph("Shared", 30)).ToArray();
            timeline.SelectedKeyframes = partialSelection;
            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var start = KeyPoint(30, 0);
            var dragged = KeyPoint(36, 0);
            Press(window, timeline, pointer, start);
            Move(window, timeline, pointer, dragged);
            Assert.Equal(6, timeline.PreviewFrameDelta);

            AssertMatchesFreshScenario(window, tracks, (freshWindow, fresh) =>
            {
                fresh.Groups = groups;
                fresh.SelectedKeyframes = partialSelection;
                fresh.CurrentFrame = 15;
                var freshPointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
                Press(freshWindow, fresh, freshPointer, start);
                Move(freshWindow, fresh, freshPointer, dragged);
            }, "partial-group-drag-preview");

            Release(window, timeline, pointer, dragged);

            // Box-select across grouped rows (reset frame and focus from the prior key-drag gesture).
            window.FocusManager?.ClearFocus();
            timeline.CurrentFrame = 15;
            timeline.SelectedKeyframes = [];
            var boxStart = new Point(220 + 12 * 8, EditorTimeline.RulerHeight + 4);
            var boxEnd = new Point(220 + 48 * 8, EditorTimeline.RulerHeight + EditorTimeline.TrackRowHeight * 3 - 4);
            Press(window, timeline, pointer, boxStart);
            Move(window, timeline, pointer, boxEnd);
            Assert.NotEmpty(timeline.SelectedKeyframes);
            AssertMatchesFreshScenario(window, tracks, (freshWindow, fresh) =>
            {
                fresh.Groups = groups;
                fresh.CurrentFrame = 15;
                var freshPointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
                Press(freshWindow, fresh, freshPointer, boxStart);
                Move(freshWindow, fresh, freshPointer, boxEnd);
            }, "grouped-box-selection");

            Release(window, timeline, pointer, boxEnd);
            return true;
        }
        finally { window.Close(); }
    }, TestContext.Current.CancellationToken);

    private static (IReadOnlyList<EditorTimelineTrack> Tracks, IReadOnlyList<EditorTimelineGroup> Groups, IReadOnlyList<KeyframeAddress> Selection) BuildLargeGroupedScenario()
    {
        var tracks = new List<EditorTimelineTrack>();
        var bones = new List<PmxBone>();
        var morphs = new List<PmxMorph>();
        var frames = Enumerable.Range(0, 60).Select(i => (uint)(i * 5)).ToArray();

        for (int i = 0; i < 30; i++)
        {
            string name = i == 0 ? "Shared" : $"Bone{i:D2}";
            bones.Add(new PmxBone
            {
                Name = name, EnglishName = string.Empty, Position = Vector3.Zero,
                ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate
            });
            tracks.Add(new EditorTimelineTrack(KeyframeTrackKind.Bone, name, frames));
        }

        for (int i = 0; i < 10; i++)
        {
            string name = i == 0 ? "Shared" : $"Morph{i:D2}";
            morphs.Add(new PmxMorph
            {
                Name = name, EnglishName = string.Empty, Type = PmxMorphType.Position, ControlPanel = 0
            });
            tracks.Add(new EditorTimelineTrack(KeyframeTrackKind.Morph, name, frames));
        }

        var model = new PmxModel
        {
            Header = null!, Name = "GroupedHotpath", EnglishName = string.Empty, Comment = string.Empty, EnglishComment = string.Empty,
            Vertices = [], Faces = [], Textures = [], Materials = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Bones = bones,
            Morphs = morphs,
            DisplayFrames =
            [
                new()
                {
                    Name = "MixedPrimary", EnglishName = string.Empty, Type = PmxDisplayFrameType.Default,
                    Targets = [new(PmxDisplayTargetType.Bone, 0), new(PmxDisplayTargetType.Morph, 0), new(PmxDisplayTargetType.Bone, 1)]
                },
                new()
                {
                    Name = "SingleChannel", EnglishName = string.Empty, Type = PmxDisplayFrameType.Default,
                    Targets = [new(PmxDisplayTargetType.Bone, 2), new(PmxDisplayTargetType.Bone, 3)]
                },
                new()
                {
                    Name = "UpperBody", EnglishName = string.Empty, Type = PmxDisplayFrameType.Default,
                    Targets = Enumerable.Range(4, 12).Select(i => new PmxDisplayTarget(PmxDisplayTargetType.Bone, i)).ToArray()
                },
                new()
                {
                    Name = "Expressions", EnglishName = string.Empty, Type = PmxDisplayFrameType.Default,
                    Targets = Enumerable.Range(1, 8).Select(i => new PmxDisplayTarget(PmxDisplayTargetType.Morph, i)).ToArray()
                },
                new()
                {
                    Name = "UnselectedGroup", EnglishName = string.Empty, Type = PmxDisplayFrameType.Default,
                    Targets = [new(PmxDisplayTargetType.Bone, 28), new(PmxDisplayTargetType.Bone, 29)]
                }
            ]
        };

        var groups = EditorTimelineGrouping.Build(model, tracks, "hotpath");
        var selection = new List<KeyframeAddress>(2400);
        for (int i = 0; i < 25; i++)
        {
            if (i == 3) continue; // Keep Bone03 unselected inside SingleChannel.
            string name = i == 0 ? "Shared" : $"Bone{i:D2}";
            for (int f = 0; f < frames.Length; f++)
                selection.Add(KeyframeAddress.Bone(name, frames[f]));
        }
        for (int i = 0; i < 8; i++)
        {
            string name = i == 0 ? "Shared" : $"Morph{i:D2}";
            for (int f = 0; f < frames.Length; f += 2)
                selection.Add(KeyframeAddress.Morph(name, frames[f]));
        }

        return (tracks, groups, selection);
    }

    private static void AssertMatchesFresh(Window incrementalWindow, Action<EditorTimeline> configureFresh, string label, double width = 900)
    {
        var incremental = CapturePixels(incrementalWindow);
        var (freshWindow, freshTimeline) = CreateWindow(width: width);
        try
        {
            configureFresh(freshTimeline);
            var reference = CapturePixels(freshWindow);
            Assert.True(reference.AsSpan().SequenceEqual(incremental), $"Hotpath state '{label}' differs from a fresh timeline render.");
        }
        finally { freshWindow.Close(); }
    }

    private static void AssertMatchesFreshScenario(Window incrementalWindow, IReadOnlyList<EditorTimelineTrack> tracks,
        Action<EditorTimeline> configureFresh, string label) =>
        AssertMatchesFreshScenario(incrementalWindow, tracks, (_, t) => configureFresh(t), label);

    private static void AssertMatchesFreshScenario(Window incrementalWindow, IReadOnlyList<EditorTimelineTrack> tracks,
        Action<Window, EditorTimeline> configureFresh, string label)
    {
        var incremental = CapturePixels(incrementalWindow);
        var (freshWindow, freshTimeline) = CreateWindow(tracks);
        try
        {
            configureFresh(freshWindow, freshTimeline);
            var reference = CapturePixels(freshWindow);
            Assert.True(reference.AsSpan().SequenceEqual(incremental), $"Scenario '{label}' differs from a fresh timeline render.");
        }
        finally { freshWindow.Close(); }
    }

    private static (Window Window, EditorTimeline Timeline) CreateWindow(IReadOnlyList<EditorTimelineTrack>? customTracks = null, double width = 900)
    {
        var tracks = customTracks ?? CreateDefaultTracks();
        var timeline = new EditorTimeline
        {
            Tracks = tracks, FullTracks = tracks, TrackHeaderWidth = 220, PixelsPerFrame = 8, FontSize = 12, HasTracks = true,
            Background = new SolidColorBrush(Color.Parse("#151A20")), Foreground = new SolidColorBrush(Color.Parse("#8B96A3")),
            GridBrush = new SolidColorBrush(Color.Parse("#2A323C")), PlayheadBrush = new SolidColorBrush(Color.Parse("#4FC08D"))
        };
        var window = new Window { Width = width, Height = 300, Content = timeline };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, timeline);
    }

    private static IReadOnlyList<EditorTimelineTrack> CreateDefaultTracks()
    {
        var tracks = new List<EditorTimelineTrack>();
        for (int i = 0; i < 6; i++)
            tracks.Add(new(KeyframeTrackKind.Bone, "Bone" + i, Enumerable.Range(0, 40).Select(k => (uint)(k * 15 + i * 3))));
        tracks.Add(new(KeyframeTrackKind.Morph, "Morph1", [0, 60, 61, 62, 400]));
        return tracks;
    }

    private static Point KeyPoint(int frame, int row) =>
        new(220 + frame * 8, EditorTimeline.RulerHeight + (row + .5) * EditorTimeline.TrackRowHeight);

    private static void Press(Window window, EditorTimeline timeline, Pointer pointer, Point position) =>
        timeline.RaiseEvent(new PointerPressedEventArgs(timeline, pointer, window, timeline.TranslatePoint(position, window)!.Value, 1,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));

    private static void Move(Window window, EditorTimeline timeline, Pointer pointer, Point position) =>
        timeline.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, timeline, pointer, window, timeline.TranslatePoint(position, window)!.Value, 2,
            new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));

    private static void Release(Window window, EditorTimeline timeline, Pointer pointer, Point position) =>
        timeline.RaiseEvent(new PointerReleasedEventArgs(timeline, pointer, window, timeline.TranslatePoint(position, window)!.Value, 3,
            new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased), KeyModifiers.None, MouseButton.Left));

    private static void RenderStep(Window window) => _ = CapturePixels(window);

    private static byte[] CapturePixels(Window window)
    {
        window.UpdateLayout();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
        using var bitmap = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No headless frame was rendered.");
        using var locked = bitmap.Lock();
        Assert.Equal(32, locked.Format.BitsPerPixel);
        var bytes = new byte[locked.RowBytes * locked.Size.Height];
        System.Runtime.InteropServices.Marshal.Copy(locked.Address, bytes, 0, bytes.Length);
        return bytes;
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
