// Copyright (c) 2027 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed partial class SceneSessionPreviewContractTests
{
    private static readonly JsonSerializerOptions ContactJson = new() { IncludeFields = true };

    private static string ContactValues(PanelCorrectionStep step) => JsonSerializer.Serialize(step, ContactJson);

    private sealed class Reader : IPanelContactConsumer
    {
        public bool RequiresCpuVertices { get; set; }
        public List<PanelContactFrame> Frames { get; } = [];
        public List<SceneVertex[]> Skins { get; } = [];

        public void Consume(PanelContactFrame frame, ReadOnlySpan<SceneVertex> vertices)
        {
            Frames.Add(frame);
            Skins.Add(vertices.ToArray());
        }
    }

    private static SceneAnimationSession ContactScene(bool allow, bool shared, bool realtime,
        out Guid id, out PmxModel model, out TrackingSharedBackend backend)
    {
        var (layout, actor) = ContactActor(allow);
        model = actor.Model;
        id = actor.ObjectId;
        var world = backend = new();
        return new(layout.Objects, [actor], _ => world, cancellationToken: Token,
            sharedPhysicsFactory: shared ? () => world : null) { ContinueAfterMotionEnd = realtime };
    }

    private static (SceneCompositionEditor Layout, SceneActorMotion Actor) ContactActor(bool allow)
    {
        var grid = PmxPanelRecognitionTests.Grid(allow: allow, seam: "sewn");
        var target = grid.Vertices.Select(v => new Vector3(v.Position.Z, v.Position.Y, -v.Position.X)).ToArray();
        target[^3] = new(-.57f, 5.9f, -.2f);
        target[^2] = new(-.70f, 5.5f, 0);
        target[^1] = new(-.70f, 5.9f, .2f);
        var bones = grid.Bones.Select((bone, i) => bone.Name.Length == 0
            ? PmxLimbAdapterTests.Bone($"link{i}", bone.Position, bone.ParentIndex) : bone).ToArray();
        var model = PmxModelCloner.CloneWith(grid, bones: bones, morphs:
        [
            new() { Name = "contact", EnglishName = "", ControlPanel = 4, Type = PmxMorphType.Position,
                PositionOffsets = grid.Vertices.Select((v, i) => new PmxMorph.PositionOffset(i, target[i] - v.Position)).ToArray() },
            new() { Name = "release", EnglishName = "", ControlPanel = 4, Type = PmxMorphType.Position,
                PositionOffsets = Enumerable.Range(target.Length - 3, 3).Select(i => new PmxMorph.PositionOffset(i, 20 * Vector3.UnitY)).ToArray() },
            // Moving the support alone leaves the thigh capsule beside the sheet.
            // Separate the cloth from both the support and the swept volume.
            new() { Name = "clear", EnglishName = "", ControlPanel = 4, Type = PmxMorphType.Position,
                PositionOffsets = Enumerable.Range(0, target.Length - 3).Select(i => new PmxMorph.PositionOffset(i, 20 * Vector3.UnitZ)).ToArray() }
        ]);
        var motion = new VmdMotion { MorphKeyframes = [
            new() { MorphName = "contact", Weight = 1 }, new() { MorphName = "contact", Frame = 32, Weight = 1 },
            new() { MorphName = "release", Frame = 1 }, new() { MorphName = "release", Frame = 2, Weight = 1 },
            new() { MorphName = "release", Frame = 30, Weight = 1 }, new() { MorphName = "release", Frame = 31 },
            new() { MorphName = "clear", Frame = 9 }, new() { MorphName = "clear", Frame = 10, Weight = 1 },
            new() { MorphName = "clear", Frame = 30, Weight = 1 },
            new() { MorphName = "clear", Frame = 31 }] };
        var layout = new SceneCompositionEditor();
        var id = layout.Add("sheet", Path.GetFullPath("sheet.pmx"), ModelRole.Character, SharedPhysicsFixture.Rest(model)).Id;
        return (layout, new(id, model, motion));
    }

    [Theory]
    [InlineData(false, false, ContactMode.Off, true, false)]
    [InlineData(false, true, ContactMode.Standard, false, false)]
    [InlineData(true, false, ContactMode.Standard, true, true)]
    [InlineData(true, true, ContactMode.Enhanced, false, true)]
    [InlineData(false, false, ContactMode.Enhanced, false, true)]
    public void PausedDraftRefreshesBothReadersWithoutConsumingThePendingHalfStep(
        bool shared, bool realtime, ContactMode mode, bool allow, bool active)
    {
        using var scene = ContactScene(allow, shared, realtime, out var id, out var model, out var world);
        using var control = ContactScene(allow, shared, realtime, out var other, out _, out var baseline);
        var reader = new Reader();
        var cpu = new Reader { RequiresCpuVertices = true };
        var reference = new Reader { RequiresCpuVertices = true };
        scene.DeferVertexSkinningToRenderer = true;
        scene.SetPanelContactConsumers(id, [reader, cpu], mode);
        control.SetPanelContactConsumers(other, [reference], mode);
        const double half = .5 / 120;
        scene.Advance(3 * half, Token);
        control.Advance(3 * half, Token);
        var retained = scene.Frame;
        var original = retained.Surface.Snapshot.Vertices.ToArray();
        var transforms = world.Bodies.Select(b => b.Transform).ToArray();
        Assert.Equal(1, world.Steps);
        Assert.Equal(active, reader.Frames[^1].Right.Positions.Count != 0);
        Assert.Same(retained, scene.Advance(0, Token));
        AdvancePreview(scene, 0);
        Assert.Same(retained, scene.Frame);
        Assert.Equal(2, reader.Frames.Count);

        var draft = new Dictionary<int, BoneLocalTransform> { [4] = new(10 * Vector3.UnitY, Quaternion.Identity) };
        var calls = ObserveSkin(scene);
        void Edit()
        {
            InvokeInternal(scene, "PreviewInteractiveBones", [id, draft, 0d, Token]);
            Assert.Equal(.375, scene.CurrentFrame);
            Assert.Equal(1, world.Steps);
            Assert.Equal(transforms, world.Bodies.Select(b => b.Transform));
            Assert.Same(reader.Frames[^1], cpu.Frames[^1]);
            Assert.Same(scene.Frame.Surface.Snapshot.WholeDeformation, reader.Frames[^1].Deformation);
            Assert.Equal(scene.Frame.Surface.Snapshot.Vertices.ToArray(), cpu.Skins[^1]);
        }
        Edit();
        Assert.Equal(3, reader.Frames.Count);
        Assert.Equal(model.Vertices.Count, calls.Sum());
        Assert.NotEqual(original[^1].Position, cpu.Skins[^1][^1].Position);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        Assert.Empty(reader.Frames[^1].Left.Positions);
        Assert.True(reader.Frames[^1].IsPreview);
        var edited = reader.Frames[^1];
        calls.Clear();
        Edit();
        Assert.Empty(calls);
        Assert.Equal(ContactValues(edited.Right), ContactValues(reader.Frames[^1].Right));
        Assert.Same(scene.Frame, scene.Advance(0, Token));
        draft.Clear();
        Edit();
        Assert.Equal(original, cpu.Skins[^1]);
        Assert.Equal(original, retained.Surface.Snapshot.Vertices.ToArray());
        Assert.Equal(active, reader.Frames[^1].Right.Positions.Count != 0);

        foreach (double seconds in new[] { half, 1d / 120, 1d / 120, 1d / 120 })
        {
            int prior = reader.Frames.Count;
            scene.Advance(seconds, Token);
            control.Advance(seconds, Token);
            Assert.Equal(prior + 1, reader.Frames.Count);
            Assert.False(reader.Frames[^1].IsPreview);
            Assert.Equal(baseline.Steps, world.Steps);
            Assert.Equal(reference.Skins[^1], cpu.Skins[^1]);
            Assert.Equal(ContactValues(reference.Frames[^1].Right), ContactValues(reader.Frames[^1].Right));
            Assert.Equal(ContactValues(reference.Frames[^1].Left), ContactValues(reader.Frames[^1].Left));
        }
        Assert.Equal(5, world.Steps);
        if (active) Assert.True(Assert.Single(reader.Frames[^1].Right.Panels).Releasing);
    }

    private static SceneProjectSession ContactProject(bool allow, bool shared, out Guid id, int warmup = 0)
    {
        var (layout, actor) = ContactActor(allow);
        id = actor.ObjectId;
        return new SceneProjectSession(layout, new(), [actor],
            new ProjectSettingsBackendProvider((_, _) => new TrackingSharedBackend(), _ => new TrackingSharedBackend(),
                poseInitializationSubsteps: warmup),
            new() { Physics = new() { SharedWorld = shared, GroundEnabled = false } }, cancellationToken: Token) { DeferVertexSkinningToRenderer = true };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void DetachedOwnerSwitchesModesOnTheDisplayedDraftAndResumesFromAuthoredInput(bool shared, bool allow)
    {
        using var source = ContactProject(allow, shared, out var id);
        var request = source.CapturePosePreviewRequest(new Dictionary<Guid, VmdMotion>());
        var world = new TrackingSharedBackend();
        using var owner = request.CreateSession(new ProjectSettingsBackendProvider((_, _) => world, _ => world), Token);
        var reader = new Reader();
        owner.SetPanelContactConsumers(id, [reader]);
        Assert.Empty(reader.Frames[^1].Right.Panels);
        owner.Advance(1d / 120, Token);
        var raw = owner.Frame.Surface.Snapshot.Vertices.ToArray();
        var draft = new Dictionary<int, BoneLocalTransform> { [4] = new(10 * Vector3.UnitY, Quaternion.Identity) };
        var edited = owner.PreviewInteractiveBones(id, draft, 0, Token);
        Assert.NotEqual(raw[^1].Position, edited.Surface.Snapshot.Vertices[^1].Position);
        foreach (var mode in new[] { ContactMode.Enhanced, ContactMode.Standard, ContactMode.Off, ContactMode.Enhanced })
        {
            owner.SetPanelContactConsumers(id, [reader], mode);
            Assert.True(reader.Frames[^1].IsPreview);
            Assert.Empty(reader.Frames[^1].Right.Positions);
            int before = reader.Frames.Count;
            var restored = owner.PreviewInteractiveBones(id, new Dictionary<int, BoneLocalTransform>(), 0, Token);
            Assert.Equal(before + 1, reader.Frames.Count);
            var frame = reader.Frames[^1];
            Assert.True(frame.IsPreview);
            Assert.Same(frame.Deformation, restored.Surface.Snapshot.WholeDeformation);
            Assert.False(frame.Deformation!.IsMaterialized);
            Assert.Empty(reader.Skins[^1]);
            Assert.Equal(raw, restored.Surface.Snapshot.Vertices.ToArray());
            Assert.Equal(mode == ContactMode.Enhanced || mode == ContactMode.Standard && allow,
                frame.Right.Positions.Count > 0);
            Assert.Empty(frame.Left.Positions);
            owner.PreviewInteractiveBones(id, draft, 0, Token);
            Assert.Empty(reader.Frames[^1].Right.Positions);
            Assert.Equal(1, world.Steps);
        }
        int count = reader.Frames.Count;
        reader.RequiresCpuVertices = true;
        var resumed = owner.Advance(.5 / 120, Token);
        Assert.Equal(count + 1, reader.Frames.Count);
        Assert.Equal(1, world.Steps);
        Assert.True(reader.Frames[^1].IsPreview);
        Assert.Equal(resumed.Surface.Snapshot.Vertices.ToArray(), reader.Skins[^1]);
        Assert.NotEmpty(reader.Frames[^1].Right.Positions);
        owner.Advance(.5 / 120, Token);
        Assert.Equal(2, world.Steps);
        Assert.False(reader.Frames[^1].IsPreview);
        Assert.NotEmpty(reader.Frames[^1].Right.Positions);
        count = reader.Frames.Count;
        owner.PreviewInteractiveBones(id, draft, 3d / 120, Token);
        Assert.Equal(5, world.Steps);
        Assert.Equal(count + 3, reader.Frames.Count);
        Assert.All(reader.Frames.Skip(count), frame => Assert.False(frame.IsPreview));
        Assert.True(request.IsCurrent(source));
        Assert.Equal(0, source.CurrentFrame);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CancellingDraftRestoresReleaseAtItsExactAgeAcrossSkinningChanges(bool shared, bool deferred)
    {
        using var scene = ContactScene(false, shared, false, out var id, out _, out var world);
        using var control = ContactScene(false, shared, false, out var other, out _, out _);
        var reader = new Reader();
        var reference = new Reader();
        scene.DeferVertexSkinningToRenderer = deferred;
        scene.SetPanelContactConsumers(id, [reader], ContactMode.Enhanced);
        control.SetPanelContactConsumers(other, [reference], ContactMode.Enhanced);
        for (int tick = 1; tick <= 5; tick++)
        {
            scene.Advance(1d / 120, Token);
            control.Advance(1d / 120, Token);
        }
        var release = reference.Frames[^1];
        Assert.True(Assert.Single(release.Right.Panels).Releasing);
        Assert.NotEmpty(release.Right.Positions);
        Assert.Equal(ContactValues(release.Right), ContactValues(reader.Frames[^1].Right));
        var draft = new Dictionary<int, BoneLocalTransform> { [4] = new(10 * Vector3.UnitY, Quaternion.Identity) };
        InvokeInternal(scene, "PreviewInteractiveBones", [id, draft, 0d, Token]);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        draft.Clear();
        scene.DeferVertexSkinningToRenderer = !deferred;
        InvokeInternal(scene, "PreviewInteractiveBones", [id, draft, 0d, Token]);
        Assert.Equal(5, world.Steps);
        Assert.Equal(8, reader.Frames.Count);
        Assert.Equal(Enumerable.Range(1, 8).Select(i => (long)i), reader.Frames.Select(f => f.Version));
        Assert.Equal(ContactValues(release.Right), ContactValues(reader.Frames[^1].Right));
        Assert.Equal(control.Frame.Surface.Snapshot.Vertices.ToArray(), scene.Frame.Surface.Snapshot.Vertices.ToArray());
        for (int tick = 6; tick <= 80; tick++)
        {
            scene.Advance(1d / 120, Token);
            control.Advance(1d / 120, Token);
            Assert.Equal(tick, world.Steps);
            Assert.Equal(tick + 3, reader.Frames.Count);
            Assert.Equal(ContactValues(reference.Frames[^1].Right), ContactValues(reader.Frames[^1].Right));
        }
        Assert.Empty(reader.Frames[^1].Right.Positions);
    }

    [Theory]
    [InlineData(false, true, ContactMode.Standard)]
    [InlineData(true, true, ContactMode.Standard)]
    [InlineData(true, false, ContactMode.Standard)]
    [InlineData(true, false, ContactMode.Enhanced)]
    [InlineData(false, false, ContactMode.Enhanced)]
    public void BindingDuringDraftSeedsTheSameTrajectoryAsBindingBeforeTheEdit(bool shared, bool allow, ContactMode mode)
    {
        using var source = ContactProject(allow, shared, out var id);
        var request = source.CapturePosePreviewRequest(new Dictionary<Guid, VmdMotion>());
        var world = new TrackingSharedBackend();
        var baseline = new TrackingSharedBackend();
        using var scene = request.CreateSession(new ProjectSettingsBackendProvider((_, _) => world, _ => world), Token);
        using var control = request.CreateSession(new ProjectSettingsBackendProvider((_, _) => baseline, _ => baseline), Token);
        var reader = new Reader();
        var reference = new Reader { RequiresCpuVertices = true };
        scene.Advance(1d / 120, Token);
        control.Advance(1d / 120, Token);
        control.SetPanelContactConsumers(id, [reference], mode);

        var draft = new Dictionary<int, BoneLocalTransform> { [4] = new(8 * Vector3.UnitY, Quaternion.Identity) };
        scene.PreviewInteractiveBones(id, draft, 0, Token);
        scene.SetPanelContactConsumers(id, [reader], ContactMode.Off);
        scene.SetPanelContactConsumers(id, [reader], mode);
        Assert.Equal(2, reader.Frames.Count);
        Assert.All(reader.Frames, frame =>
        {
            Assert.True(frame.IsPreview);
            Assert.Empty(frame.Right.Positions);
            Assert.False(frame.Deformation!.IsMaterialized);
        });
        Assert.Equal(1, world.Steps);
        for (int tick = 2; tick <= 80; tick++)
        {
            scene.Advance(1d / 120, Token);
            control.Advance(1d / 120, Token);
            Assert.Equal(tick, world.Steps);
            Assert.Equal(baseline.Steps, world.Steps);
            Assert.Equal(tick + 1, reader.Frames.Count);
            Assert.Equal(ContactValues(reference.Frames[^1].Right), ContactValues(reader.Frames[^1].Right));
            Assert.Equal(ContactValues(reference.Frames[^1].Left), ContactValues(reader.Frames[^1].Left));
        }
        Assert.Empty(reader.Frames[^1].Right.Positions);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void FractionalPauseRetainsReleaseOnTheCurrentSheetWithoutAgeingIt(bool shared, bool realtime, bool editOther)
    {
        var (layout, actor) = ContactActor(false);
        var actors = new List<SceneActorMotion> { actor };
        if (editOther)
        {
            var other = layout.Add("other", "other.pmx", ModelRole.Character, SharedPhysicsFixture.Rest(actor.Model));
            actors.Add(actor with { ObjectId = other.Id });
        }
        var world = new TrackingSharedBackend();
        using var scene = new SceneAnimationSession(layout.Objects, actors, _ => world, cancellationToken: Token,
            sharedPhysicsFactory: shared ? () => world : null)
            { ContinueAfterMotionEnd = realtime, DeferVertexSkinningToRenderer = true };
        var reader = new Reader { RequiresCpuVertices = true };
        scene.SetPanelContactConsumers(actor.ObjectId, [reader], ContactMode.Enhanced);
        for (int i = 0; i < 5; i++) scene.Advance(1d / 120, Token);
        var released = reader.Frames[^1].Right;
        var raw = reader.Skins[^1];
        Assert.True(Assert.Single(released.Panels).Releasing);
        scene.Advance(.5 / 120, Token);
        var paused = scene.Frame.Surface.Snapshot.Vertices.ToArray();
        Assert.NotEqual(raw[^1].Position, paused[raw.Length - 1].Position);
        var draft = new Dictionary<int, BoneLocalTransform> { [4] = new(8 * Vector3.UnitY, Quaternion.Identity) };
        InvokeInternal(scene, "PreviewInteractiveBones", [actors[^1].ObjectId, draft, 0d, Token]);
        if (!editOther) Assert.Empty(reader.Frames[^1].Right.Positions);
        else Assert.Equal(ContactValues(released), ContactValues(reader.Frames[^1].Right));
        draft.Clear();
        InvokeInternal(scene, "PreviewInteractiveBones", [actors[^1].ObjectId, draft, 0d, Token]);
        Assert.Equal(5, world.Steps);
        Assert.Equal(paused.Take(raw.Length), reader.Skins[^1]);
        Assert.Equal(ContactValues(released), ContactValues(reader.Frames[^1].Right));
        scene.Advance(.25 / 120, Token);
        Assert.Equal(5, world.Steps);
        Assert.Equal(ContactValues(released), ContactValues(reader.Frames[^1].Right));
        scene.Advance(.25 / 120, Token);
        Assert.Equal(6, world.Steps);
        Assert.False(reader.Frames[^1].IsPreview);
    }

    [Fact]
    public void FractionalUndoReprojectsHeldOffsetsOnTheMovingSheet()
    {
        var (layout, actor) = ContactActor(false);
        var keys = actor.Motion.MorphKeyframes.Where(k => k.MorphName != "clear");
        var moving = actor with { Motion = new VmdMotion { MorphKeyframes = [
            .. keys, new() { MorphName = "clear", Frame = 1 },
            new() { MorphName = "clear", Frame = 2, Weight = .01f }] } };
        var world = new TrackingSharedBackend();
        using var scene = new SceneAnimationSession(layout.Objects, [moving], _ => world, cancellationToken: Token)
            { ContinueAfterMotionEnd = true, DeferVertexSkinningToRenderer = true };
        var reader = new Reader { RequiresCpuVertices = true };
        scene.SetPanelContactConsumers(actor.ObjectId, [reader], ContactMode.Enhanced);
        scene.Advance(5d / 120, Token);
        var released = reader.Frames[^1].Right;
        Assert.True(Assert.Single(released.Panels).Releasing);
        scene.Advance(.5 / 120, Token);
        var draft = new Dictionary<int, BoneLocalTransform> { [4] = new(8 * Vector3.UnitY, Quaternion.Identity) };
        InvokeInternal(scene, "PreviewInteractiveBones", [actor.ObjectId, draft, 0d, Token]);
        draft.Clear();
        InvokeInternal(scene, "PreviewInteractiveBones", [actor.ObjectId, draft, 0d, Token]);
        var restored = reader.Frames[^1].Right;
        Assert.True(Assert.Single(restored.Panels).Releasing);
        Assert.NotEmpty(restored.Positions);
        foreach (var (i, point) in restored.Positions)
        {
            Assert.NotEqual(released.Positions[i].Z, point.Z);
            Assert.Equal(reader.Skins[^1][i].Position.Z, point.Z);
            Assert.Equal(released.Positions[i].X, point.X);
        }
        Assert.Equal(5, world.Steps);
    }

    private static SceneAnimationSession ClockPair(bool allow, out Guid first, out Guid second, out TrackingSharedBackend backend)
    {
        var (layout, actor) = ContactActor(allow);
        first = actor.ObjectId;
        second = layout.Add("other", "other.pmx", ModelRole.Character, SharedPhysicsFixture.Rest(actor.Model)).Id;
        var world = backend = new();
        return new(layout.Objects, [actor, actor with { ObjectId = second }], _ => world,
            cancellationToken: Token, sharedPhysicsFactory: () => world)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true, DeferVertexSkinningToRenderer = true };
    }

    [Theory]
    [InlineData(ContactMode.Off, true, false)]
    [InlineData(ContactMode.Standard, false, false)]
    [InlineData(ContactMode.Standard, true, true)]
    [InlineData(ContactMode.Enhanced, false, true)]
    [InlineData(ContactMode.Enhanced, true, true)]
    public void ClockJumpSeedsOnlyTheMovedActorAndKeepsThePendingHalfTick(ContactMode mode, bool allow, bool active)
    {
        using var scene = ClockPair(allow, out var a, out var b, out var world);
        var reader = new Reader { RequiresCpuVertices = true };
        var other = new Reader();
        scene.SetPanelContactConsumers(a, [reader], mode);
        scene.SetPanelContactConsumers(b, [other], mode);
        var initial = reader.Frames.Single().Right;
        Assert.Equal(active, initial.Positions.Count != 0);
        foreach (var (i, position) in initial.Positions)
        {
            Assert.InRange(i, 7, 34);
            Assert.InRange(Vector3.Distance(position, reader.Skins[0][i].Position), 0, i < 14 ? .03f : .06f);
        }
        scene.Advance(5.5 / 120, Token);
        Assert.Equal(5, world.Steps);
        Assert.Equal(active, reader.Frames[^1].Right.Panels.Any(p => p.Releasing));
        scene.SetActorClock(a, 0, cancellationToken: Token);
        Assert.Equal(6, reader.Frames.Count);
        scene.SetActorClock(a, 0, 10, Token);
        Assert.Equal(7, reader.Frames.Count);
        Assert.False(reader.Frames[^1].IsPreview);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        Assert.Empty(reader.Frames[^1].Left.Positions);
        Assert.Equal(6, other.Frames.Count);
        scene.Advance(.5 / 120, Token);
        Assert.Equal(6, world.Steps);
        Assert.Equal(8, reader.Frames.Count);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        Assert.Equal(active, other.Frames[^1].Right.Panels.Any(p => p.Releasing));
        scene.SetPairedActorClock(b, 0, 10, Token);
        Assert.Equal(8, other.Frames.Count);
        Assert.Empty(other.Frames[^1].Right.Positions);
        scene.SetPairedActorClock(a, 0, 0, Token);
        Assert.Equal(active, reader.Frames[^1].Right.Positions.Count != 0);
        scene.ClearActorClock(a, Token);
        Assert.Equal(10, reader.Frames.Count);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        Assert.Equal(6, world.Steps);
        scene.MarkPanelContactTeleport(a);
        scene.Seek(0, Token);
        Assert.Equal(ContactValues(initial), ContactValues(reader.Frames[^1].Right));
        scene.Seek(10, Token);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        Assert.Equal(6, world.Steps);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(124)]
    public void LoopSeamStartsCleanEvenInTheMiddleOfCatchUp(double speed)
    {
        using var scene = ClockPair(false, out var id, out _, out var world);
        scene.SetActorLoop(id, 2, 32, speed, 31, Token);
        var reader = new Reader();
        scene.SetPanelContactConsumers(id, [reader], ContactMode.Enhanced);
        Assert.NotEmpty(reader.Frames.Single().Right.Positions);
        AdvancePreview(scene, 3d / 120);
        Assert.Equal(3, world.Steps);
        Assert.Equal(4, reader.Frames.Count);
        Assert.All(reader.Frames.Skip(1), frame =>
        {
            Assert.Empty(frame.Right.Positions);
            Assert.False(Assert.Single(frame.Right.Panels).Releasing);
            Assert.False(frame.Deformation!.IsMaterialized);
        });
    }

    [Theory]
    [InlineData(ContactMode.Off, true, false)]
    [InlineData(ContactMode.Standard, false, false)]
    [InlineData(ContactMode.Standard, true, true)]
    [InlineData(ContactMode.Enhanced, false, true)]
    public void OnlyTheMarkedCrossingDiscardsItsSweepIncludingDuringCatchUp(ContactMode mode, bool allow, bool active)
    {
        // Both endpoints clear the capsule. Only the path between them intersects it.
        var grid = ContactActor(allow).Actor.Model;
        var model = PmxModelCloner.CloneWith(grid, morphs:
        [
            new() { Name = "start", EnglishName = "", ControlPanel = 4, Type = PmxMorphType.Position,
                PositionOffsets = grid.Vertices.Select((v, i) => new PmxMorph.PositionOffset(i,
                    i < 35 ? new Vector3(-1.1f, v.Position.Y, -v.Position.X) - v.Position : 20 * Vector3.UnitY)).ToArray() },
            new() { Name = "cross", EnglishName = "", ControlPanel = 4, Type = PmxMorphType.Position,
                PositionOffsets = Enumerable.Range(0, 35).Select(i => new PmxMorph.PositionOffset(i, Vector3.UnitX)).ToArray() }
        ]);
        var motion = new VmdMotion { MorphKeyframes = [
            new() { MorphName = "start", Weight = 1 }, new() { MorphName = "start", Frame = 3, Weight = 1 },
            new() { MorphName = "cross" }, new() { MorphName = "cross", Frame = 1, Weight = 1 },
            new() { MorphName = "cross", Frame = 2 }, new() { MorphName = "cross", Frame = 3, Weight = 1 }] };
        var layout = new SceneCompositionEditor();
        var id = layout.Add("sheet", "sheet.pmx", ModelRole.Character, SharedPhysicsFixture.Rest(model)).Id;
        var world = new TrackingSharedBackend();
        using var scene = new SceneAnimationSession(layout.Objects, [new(id, model, motion)], _ => world,
            cancellationToken: Token) { DeferVertexSkinningToRenderer = true };
        var reader = new Reader();
        scene.SetPanelContactConsumers(id, [reader], mode);
        Assert.Empty(reader.Frames.Single().Right.Positions);
        scene.MarkPanelContactTeleport(id);
        scene.Advance(1d / 30, Token);
        Assert.Equal(4, world.Steps);
        Assert.Equal(5, reader.Frames.Count);
        Assert.All(reader.Frames, f => Assert.Empty(f.Right.Positions));
        scene.Advance(1d / 30, Token);
        Assert.Equal(active, reader.Frames[5].Right.Positions.Count != 0);
        Assert.Equal(active, reader.Frames[8].Right.Panels.Any(p => p.Releasing));
        scene.MarkPanelContactTeleport(id);
        scene.Advance(1d / 30, Token);
        Assert.Equal(12, world.Steps);
        Assert.Equal(13, reader.Frames.Count);
        Assert.All(reader.Frames.Skip(9), f => Assert.Empty(f.Right.Positions));
        scene.MarkPanelContactTeleport(id);
        scene.Seek(0, Token);
        scene.Advance(1d / 30, Token);
        Assert.Equal(active, reader.Frames[14].Right.Positions.Count != 0);
        Assert.Equal(16, world.Steps);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PendingTeleportSurvivesDraftRebindingAndFractionalResume(bool shared, bool allow)
    {
        using var source = ContactProject(allow, shared, out var id);
        var request = source.CapturePosePreviewRequest(new Dictionary<Guid, VmdMotion>());
        var world = new TrackingSharedBackend();
        using var owner = request.CreateSession(new ProjectSettingsBackendProvider((_, _) => world, _ => world), Token);
        var reader = new Reader();
        owner.SetPanelContactConsumers(id, [reader], ContactMode.Enhanced);
        owner.Advance(4d / 120, Token);
        Assert.NotEmpty(reader.Frames[^1].Right.Positions);
        owner.MarkPanelContactTeleport(id);
        owner.MarkPanelContactTeleport(id);
        var draft = new Dictionary<int, BoneLocalTransform> { [4] = new(8 * Vector3.UnitY, Quaternion.Identity) };
        owner.PreviewInteractiveBones(id, draft, 0, Token);
        foreach (var mode in new[] { ContactMode.Off, ContactMode.Standard, ContactMode.Enhanced })
            owner.SetPanelContactConsumers(id, [reader], mode);
        draft.Clear();
        owner.PreviewInteractiveBones(id, draft, 0, Token);
        Assert.NotEmpty(reader.Frames[^1].Right.Positions);
        owner.Advance(0, Token);
        owner.Advance(.5 / 120, Token);
        Assert.Equal(4, world.Steps);
        owner.Advance(.5 / 120, Token);
        Assert.Equal(5, world.Steps);
        Assert.False(reader.Frames[^1].IsPreview);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        Assert.False(Assert.Single(reader.Frames[^1].Right.Panels).Releasing);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FractionalLoopDisplayCannotSeedAReleaseBetweenTicks(bool preview)
    {
        SharedRigidPlaybackTests.WithPhysicalPreview(() =>
        {
            using var scene = ClockPair(true, out var id, out _, out var world);
            scene.SetActorLoop(id, 0, 4, 12, 3, Token);
            var reader = new Reader();
            scene.SetPanelContactConsumers(id, [reader], ContactMode.Standard);
            Assert.Empty(reader.Frames.Single().Right.Positions);
            // Cross the seam at the display sample. Frame zero overlaps, but neither
            // fixed sample touches. The extra display must not change the first tick.
            if (preview)
            {
                AdvancePreview(scene, .5 / 120);
                scene.FlushPendingPreviewLeaves(Token);
            }
            else scene.Advance(.5 / 120, Token);
            Assert.Equal(0, world.Steps);
            Assert.True(reader.Frames[^1].IsPreview);
            Assert.NotEmpty(reader.Frames[^1].Right.Positions);
            scene.Advance(.5 / 120, Token);
            Assert.Equal(1, world.Steps);
            Assert.Equal(2, scene.Actors[0].LocalFrame);
            Assert.Empty(reader.Frames[^1].Right.Positions);
        });
    }

    [Theory]
    [InlineData(false, false, ContactMode.Off, true, false)]
    [InlineData(true, false, ContactMode.Standard, false, false)]
    [InlineData(false, true, ContactMode.Standard, true, true)]
    [InlineData(true, true, ContactMode.Enhanced, false, true)]
    [InlineData(false, false, ContactMode.Enhanced, false, true)]
    [InlineData(true, false, ContactMode.Standard, true, true)]
    public void ReplayRebuildsEveryContactAndReleaseFromTheCurrentMode(
        bool shared, bool realtime, ContactMode mode, bool allow, bool active)
    {
        using var scene = ContactScene(allow, shared, realtime, out var id, out _, out var world);
        using var control = ContactScene(allow, shared, realtime, out var other, out _, out var baseline);
        var reader = new Reader();
        var reference = new Reader { RequiresCpuVertices = true };
        scene.DeferVertexSkinningToRenderer = true;
        scene.SetPanelContactConsumers(id, [reader], ContactMode.Enhanced);
        for (int i = 0; i < 80; i++) scene.Advance(1d / 120, Token);
        scene.Advance(.5 / 120, Token);
        scene.SetPanelContactConsumers(id, [reader], mode);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        scene.MarkPanelContactTeleport(id);
        int start = reader.Frames.Count;
        long version = reader.Frames[^1].Version;
        control.SetPanelContactConsumers(other, [reference], mode);
        for (int i = 0; i < 8; i++) control.Advance(1d / 120, Token);
        Assert.Equal(active, reference.Frames[^1].Right.Panels.Any(p => p.Releasing));

        scene.ReplayTo(2, Token);
        Assert.Equal(88, world.Steps);
        Assert.Equal(9, reader.Frames.Count - start);
        Assert.Equal(active, reader.Frames[^1].Right.Positions.Count != 0);
        for (int i = 8; i < 80; i++)
        {
            control.Advance(1d / 120, Token);
            scene.Advance(1d / 120, Token);
        }
        Assert.Equal(80, baseline.Steps);
        Assert.Equal(160, world.Steps);
        Assert.Equal(control.CurrentFrame, scene.CurrentFrame);
        Assert.Equal(baseline.Bodies.Select(b => (b.Transform, b.Velocity)), world.Bodies.Select(b => (b.Transform, b.Velocity)));
        var replay = reader.Frames.Skip(start).ToArray();
        Assert.Equal(Enumerable.Range(1, 81).Select(i => version + i), replay.Select(f => f.Version));
        Assert.Equal(reference.Frames.Select(f => ContactValues(f.Right)), replay.Select(f => ContactValues(f.Right)));
        Assert.Equal(reference.Frames.Select(f => ContactValues(f.Left)), replay.Select(f => ContactValues(f.Left)));
        Assert.Empty(replay[^1].Right.Positions);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    public void ProjectReplaySeedsOnceAfterWarmupAndResumesOnTheOriginalGrid(bool shared, int warmup)
    {
        using var project = ContactProject(false, shared, out var id, warmup);
        using var control = ContactProject(false, shared, out var other, warmup);
        var reader = new Reader();
        var reference = new Reader();
        project.SetPanelContactConsumers(id, [reader], ContactMode.Standard);
        project.Seek(10, Token);
        project.SetPanelContactConsumers(id, [reader], ContactMode.Enhanced);
        control.SetPanelContactConsumers(other, [reference], ContactMode.Enhanced);
        var stale = project.TryCaptureSeekRequest(10);
        Assert.Same(project.ReplayTo(3.375, Token), project.Frame);
        Assert.Equal(3.375, project.CurrentFrame);
        Assert.Equal(17, reader.Frames.Count);
        Assert.Equal(15, reader.Frames[^1].Version);
        if (warmup > 0) Assert.False(Assert.IsType<SceneSeekRequest>(stale).IsCurrent(project));
        for (int tick = 0; tick < 13; tick++) control.Advance(1d / 120, Token);
        control.Advance(.5 / 120, Token);
        Assert.True(Assert.Single(reference.Frames[^1].Right.Panels).Releasing);
        project.Advance(.5 / 120, Token);
        control.Advance(.5 / 120, Token);
        Assert.Equal(3.5, project.CurrentFrame);
        Assert.Equal(reference.Frames.Select(f => ContactValues(f.Right)), reader.Frames.Skip(3).Select(f => ContactValues(f.Right)));
        Assert.Equal(reference.Frames.Select(f => ContactValues(f.Left)), reader.Frames.Skip(3).Select(f => ContactValues(f.Left)));
        Assert.Equal(control.Frame.Surface.Snapshot.Vertices.ToArray(), project.Frame.Surface.Snapshot.Vertices.ToArray());

        project.MarkPanelContactTeleport(id);
        project.Seek(10, Token);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        project.ReplayTo(0, Token);
        Assert.Equal(ContactValues(reference.Frames[0].Right), ContactValues(reader.Frames[^1].Right));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparedSeekOnlySeedsLiveReadersOnSuccessfulPublication(bool shared)
    {
        using var project = ContactProject(true, shared, out var id, warmup: 3);
        var reader = new Reader();
        project.SetPanelContactConsumers(id, [reader], ContactMode.Standard);
        using var stale = project.TryCaptureSeekRequest(10)!.Prepare(Token);
        project.ReplayTo(1.25, Token);
        Assert.False(project.TryPublishSeek(stale));
        using var prepared = project.TryCaptureSeekRequest(10)!.Prepare(Token);
        Assert.Equal(7, reader.Frames.Count);
        Assert.True(Assert.Single(reader.Frames[^1].Right.Panels).Releasing);
        Assert.True(project.TryPublishSeek(prepared));
        Assert.Equal(8, reader.Frames.Count);
        Assert.Empty(reader.Frames[^1].Right.Positions);
        project.Advance(1d / 120, Token);
        Assert.Equal(9, reader.Frames.Count);
        Assert.Empty(reader.Frames[^1].Right.Positions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectedReplayKeepsTheDraftAndPendingTimeUntilAValidReplay(bool shared)
    {
        using var scene = ContactScene(false, shared, false, out var id, out _, out var world);
        var reader = new Reader();
        scene.SetPanelContactConsumers(id, [reader], ContactMode.Enhanced);
        scene.Advance(5.5 / 120, Token);
        var draft = new Dictionary<int, BoneLocalTransform> { [4] = new(10 * Vector3.UnitY, Quaternion.Identity) };
        InvokeInternal(scene, "PreviewInteractiveBones", [id, draft, 0d, Token]);
        var before = scene.Frame;
        foreach (double invalid in new[] { -1, double.NaN, double.PositiveInfinity, scene.DurationFrames + 1d })
            Assert.Throws<ArgumentOutOfRangeException>(() => scene.ReplayTo(invalid, Token));
        Assert.Throws<OperationCanceledException>(() => scene.ReplayTo(0, new CancellationToken(true)));
        Assert.Same(before, scene.Frame);
        Assert.True(reader.Frames[^1].IsPreview);
        scene.Advance(.5 / 120, Token);
        Assert.Equal(6, world.Steps);
        scene.ReplayTo(1.25, Token);
        Assert.Equal(11, world.Steps);
        Assert.False(reader.Frames[^1].IsPreview);
        Assert.True(Assert.Single(reader.Frames[^1].Right.Panels).Releasing);
    }

    private sealed class RejectSeed : IPanelContactConsumer
    {
        public bool RequiresCpuVertices => false;
        public bool Reject { get; set; }
        public void Consume(PanelContactFrame frame, ReadOnlySpan<SceneVertex> vertices)
        {
            if (Reject) throw new InvalidOperationException("Rejected contact seed.");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedWarmSeedRetiresOnlyTheCandidateAndPreservesTheLiveRelease(bool prepared)
    {
        var (layout, actor) = ContactActor(true);
        var worlds = new List<TrackingSharedBackend>();
        using var project = new SceneProjectSession(layout, new(), [actor],
            new ProjectSettingsBackendProvider((_, _) => throw new NotSupportedException(),
                _ => { worlds.Add(new()); return worlds[^1]; }, poseInitializationSubsteps: 3),
            new() { Physics = new() { SharedWorld = true, GroundEnabled = false } }, cancellationToken: Token);
        var reader = new Reader();
        var gate = new RejectSeed();
        project.SetPanelContactConsumers(actor.ObjectId, [gate, reader], ContactMode.Standard);
        for (int tick = 0; tick < 5; tick++) project.Advance(1d / 120, Token);
        var before = project.Frame;
        gate.Reject = true;
        if (prepared)
        {
            using var pending = project.TryCaptureSeekRequest(10)!.Prepare(Token);
            Assert.Throws<InvalidOperationException>(() => project.TryPublishSeek(pending));
        }
        else Assert.Throws<InvalidOperationException>(() => project.ReplayTo(0, Token));
        Assert.Same(before, project.Frame);
        Assert.Equal(new[] { 0, 1 }, worlds.Select(w => w.Disposals));
        gate.Reject = false;
        project.Advance(1d / 120, Token);
        Assert.Equal(1.5, project.CurrentFrame);
        Assert.Equal(7, reader.Frames[^1].Version);
        Assert.True(Assert.Single(reader.Frames[^1].Right.Panels).Releasing);
    }

    private static List<int> ObserveSkin(SceneAnimationSession session)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var animator = typeof(CharacterAnimationController).GetField("animator", flags)!.GetValue(ControllerAt(session, 0));
        var lengths = new List<int>();
        Action<int, int, int> observe = (_, start, end) => lengths.Add(end - start);
        typeof(CharacterAnimator).GetField("skinningRangeObserverForTesting", flags)!.SetValue(animator, observe);
        return lengths;
    }

    [Theory]
    [InlineData(ContactMode.Off, true, false)]
    [InlineData(ContactMode.Standard, false, false)]
    [InlineData(ContactMode.Standard, true, true)]
    [InlineData(ContactMode.Enhanced, false, true)]
    public void ContactDemandIsResolvedOnceBeforeEitherSideAndTracksEveryPose(ContactMode mode, bool allow, bool enabled)
    {
        using var scene = ContactScene(allow, false, true, out var id, out var model, out var world);
        using var reference = ContactScene(allow, false, true, out _, out _, out _);
        var pass = PmxContacts.PrepareAutomatic(model, LimbSide.Right, mode);
        var sparse = new Reader(); var cpu = new Reader(); var second = new Reader();
        var calls = ObserveSkin(scene);
        scene.SetPanelContactConsumers(id, [sparse, cpu, second], mode);
        Assert.Empty(calls); // Already skinned at construction.
        Assert.Equal(reference.Frame.Surface.Snapshot.Vertices.ToArray(), cpu.Skins[0]);
        for (int tick = 0; tick <= 124; tick++)
        {
            calls.Clear();
            scene.DeferVertexSkinningToRenderer = tick % 7 != 0;
            cpu.RequiresCpuVertices = tick % 3 == 0;
            second.RequiresCpuVertices = tick % 6 == 0;
            if (tick > 0)
            {
                scene.Advance(1d / 120, Token);
                reference.Advance(1d / 120, Token);
            }
            var frame = sparse.Frames[tick];
            Assert.Equal(tick + 1L, frame.Version);
            Assert.Same(frame, cpu.Frames[tick]);
            Assert.Same(frame, second.Frames[tick]);
            var raw = reference.Frame.Surface.Snapshot.Vertices.ToArray();
            var expected = pass.Step(Array.ConvertAll(raw, v => v.Position),
                ControllerAt(reference, 0).BoneWorldMatrices.Select(m => m.Translation).ToArray());
            Assert.Equal(ContactValues(expected), ContactValues(frame.Right));
            Assert.Empty(frame.Left.Positions);
            if (tick == 1) Assert.Equal(enabled, frame.Right.Positions.Count != 0);
            if (tick == 5 && enabled) Assert.True(Assert.Single(frame.Right.Panels).Releasing);
            if (!scene.DeferVertexSkinningToRenderer || cpu.RequiresCpuVertices)
            {
                if (tick > 0) Assert.Equal([raw.Length], calls);
                Assert.Equal(raw, cpu.Skins[tick]);
                Assert.Equal(raw, second.Skins[tick]);
                Assert.Equal(raw, scene.Frame.Surface.Snapshot.Vertices.ToArray());
                if (tick > 0) Assert.Equal([raw.Length], calls);
            }
            else
            {
                Assert.Empty(sparse.Skins[tick]);
                Assert.False(frame.Deformation!.IsMaterialized);
                Assert.All(calls, length => Assert.Equal(1, length));
                // After the last possible capsule sweep (frame 10), allow the full
                // 32-step decay before checking every stationary, separated sample.
                if (!enabled || tick is > 72 and <= 120)
                {
                    Assert.Empty(expected.Positions);
                    Assert.Empty(pass.QueryCurrentCandidates());
                    Assert.Empty(calls);
                }
                if (tick == 1 && enabled) Assert.InRange(calls.Count, 35, raw.Length - 1);
            }
        }
        Assert.Equal(124, world.Steps);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ContactCatchUpVisitsUnpublishedStepsButNotDisplayReflections(bool shared, bool realtime)
    {
        using var scene = ContactScene(true, shared, realtime, out var id, out _, out var backend);
        using var control = ContactScene(true, shared, realtime, out _, out _, out var baseline);
        scene.DeferVertexSkinningToRenderer = true;
        var reader = new Reader();
        scene.SetPanelContactConsumers(id, [reader], ContactMode.Standard);
        scene.StabilizePhysicsAtCurrentFrame(3, Token);
        control.StabilizePhysicsAtCurrentFrame(3, Token);
        foreach (double interval in new[] { .5, 4.5, 3.5, 1.5 })
        {
            AdvancePreview(scene, interval / 120);
            control.Advance(interval / 120, Token);
            Assert.Equal(backend.Steps + 1, reader.Frames.Count);
            Assert.Equal(baseline.Steps, backend.Steps);
            Assert.Equal(baseline.Bodies.Select(b => b.Transform), backend.Bodies.Select(b => b.Transform));
            Assert.Equal(ControllerAt(control, 0).BoneWorldMatrices, ControllerAt(scene, 0).BoneWorldMatrices);
        }
        Assert.Equal(13, backend.Steps);
        Assert.All(reader.Frames.Skip(1), f => Assert.False(f.Deformation!.IsMaterialized));
    }

    [Fact]
    public async Task SharedPreviewAndOfflineFramesMatchThroughContactAndRelease()
    {
        using var preview = ContactScene(false, true, false, out var a, out _, out _);
        using var export = ContactScene(false, true, false, out var b, out _, out _);
        var sparse = new Reader(); var full = new Reader { RequiresCpuVertices = true };
        preview.DeferVertexSkinningToRenderer = true;
        preview.SetPanelContactConsumers(a, [sparse], ContactMode.Enhanced);
        export.SetPanelContactConsumers(b, [full], ContactMode.Enhanced);
        full.Frames.Clear();
        var result = await OfflineFrameRunner.RunAsync(export, new(16, 16, new(30), 0, 31), (output, _) =>
        {
            if (full.Frames.Count > 1) AdvancePreview(preview, 1d / 30);
            Assert.Equal(full.Frames.Count, sparse.Frames.Count);
            Assert.Equal(output.Scene.Surface.Snapshot.Vertices.ToArray(), preview.Frame.Surface.Snapshot.Vertices.ToArray());
            return ValueTask.CompletedTask;
        }, cancellationToken: Token);
        Assert.Equal(result.SimulationTicks + 1, sparse.Frames.Count);
        Assert.Contains(sparse.Frames, f => f.Right.Panels.Any(p => p.Releasing));
        Assert.Equal(full.Frames.Select(f => ContactValues(f.Right)), sparse.Frames.Select(f => ContactValues(f.Right)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PhysicalPreviewLeafRetainsItsContactSampleUntilPublication(bool full)
    {
        SharedRigidPlaybackTests.WithPhysicalPreview(() =>
        {
            using var scene = ContactScene(true, true, false, out var id, out var model, out _);
            scene.DeferVertexSkinningToRenderer = true;
            var reader = new Reader { RequiresCpuVertices = full };
            scene.SetPanelContactConsumers(id, [reader], ContactMode.Standard);
            var calls = ObserveSkin(scene);
            AdvancePreview(scene, 1d / 30);
            Assert.True(scene.HasPendingPreviewLeaves);
            Assert.Equal(5, reader.Frames.Count);
            Assert.NotEmpty(reader.Frames[^1].Right.Positions);
            int count = calls.Sum();
            if (full) Assert.Equal(4 * model.Vertices.Count, count);
            else Assert.InRange(count, 1, 4 * model.Vertices.Count - 1);
            scene.FlushPendingPreviewLeaves(Token);
            Assert.Same(reader.Frames[^1].Deformation, scene.Frame.Surface.Snapshot.WholeDeformation);
            Assert.Equal(count, calls.Sum());
            Assert.Equal(5, reader.Frames.Count);
        });
    }

    [Fact]
    public void LateCpuReadOnlyFillsUnevaluatedRangesOfTheRetainedPose()
    {
        using var scene = ContactScene(true, false, true, out var id, out var model, out _);
        using var control = ContactScene(true, false, true, out _, out _, out _);
        scene.DeferVertexSkinningToRenderer = true;
        scene.SetPanelContactConsumers(id, [new Reader()], ContactMode.Standard);
        var calls = ObserveSkin(scene);
        var retained = scene.Advance(1d / 120, Token).Surface.Snapshot;
        Assert.InRange(calls.Sum(), 35, model.Vertices.Count - 1);
        var original = control.Advance(1d / 120, Token).Surface.Snapshot;
        Assert.Equal(original.Vertices.ToArray(), retained.Vertices.ToArray());
        Assert.Equal(model.Vertices.Count, calls.Sum());
    }
}
