// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json.Nodes;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Bullet;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class HeadlessPhysicsProviderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string ManagedName = "MMD BEPU 2.4.0";

    [Fact]
    public void DisabledProviderHasNoWorldAndRejectsBackendRequests()
    {
        var physics = CharacterPhysicsProvider.Disabled;
        Assert.False(physics.IsEnabled);
        Assert.Null(physics.CreateSharedWorld());
        Assert.Throws<InvalidOperationException>(() => physics.CreateRigid());
        Assert.Throws<InvalidOperationException>(() => physics.CreateSoftBody());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SceneAdvancesRigidAndSoftContentWithOrWithoutASharedSolver(bool enabled)
    {
        var physics = enabled ? CharacterPhysicsProvider.BepuMmd() : CharacterPhysicsProvider.Disabled;
        var model = BepuWorkflowFixture.Model(cloth: true);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add(model.Name, "dancer.pmx", ModelRole.Character, Rest(model));
        var motion = BepuWorkflowFixture.TurnJumpAndCrouch();
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(actor.Id, model, motion.Motion, PhysicsEnabled: physics.IsEnabled)],
            _ => physics.CreateRigid(), cancellationToken: Token,
            sharedPhysicsFactory: physics.IsEnabled ? physics.CreateRigid : null,
            softPhysicsFactory: _ => physics.CreateSoftBody());

        scene.Advance(1d / 30, Token);
        var state = Assert.Single(scene.Actors);
        Assert.True(state.SupportsPhysics);
        Assert.Equal(enabled, state.PhysicsEnabled);
        Assert.Equal(enabled ? ManagedName + " (shared world)" : null, state.PhysicsBackend);
        Assert.Equal(enabled, scene.UsesSharedPhysicsWorld);
        Assert.Equal(enabled ? 4 : 0, scene.SharedPhysicsStepCount);
        Assert.Equal(1, state.LocalFrame);
        scene.Seek(0, Token);
        Assert.Equal(0, scene.SharedPhysicsStepCount);
    }

    [Fact]
    public void ExplicitSolversSupplyFreshOwnersWithoutInitializingNativeWorlds()
    {
        var managed = CharacterPhysicsProvider.BepuMmd(coupledSoftBodies: true);
        using var first = managed.CreateRigid();
        using var second = managed.CreateRigid();
        using var soft = managed.CreateSoftBody();
        Assert.NotSame(first, second);
        Assert.True(Assert.IsType<MmdBepuPhysicsBackend>(first).SupportsCoupledSoftBodies);
        Assert.IsType<MmdBepuSoftBodyBackend>(soft);

        var bullet = CharacterPhysicsProvider.Bullet(coupledSoftBodies: true);
        using var compatible = bullet.CreateRigid();
        using var compatibleSoft = bullet.CreateSoftBody();
        Assert.True(Assert.IsType<BulletCharacterPhysicsBackend>(compatible).SupportsCoupledSoftBodies);
        Assert.IsType<SoftBodyBulletBackend>(compatibleSoft);

        var legacy = CharacterPhysicsProvider.Bepu();
        using var rigid = legacy.CreateRigid();
        using var legacySoft = legacy.CreateSoftBody();
        Assert.IsType<BepuCharacterPhysicsBackend>(rigid);
        Assert.IsType<SoftBodyBulletBackend>(legacySoft);
    }

    [Fact]
    public void SharedWorldRecoversAfterPartialActorCreationAndReleasesOnlyItsOwnBackend()
    {
        var physics = CharacterPhysicsProvider.BepuMmd(Vector3.Zero, groundY: null);
        var owner = physics.CreateRigid();
        using var world = new SharedCharacterPhysicsSession(owner);
        using var other = physics.CreateSharedWorld();
        Assert.NotNull(other);
        Assert.False(other.UsesBackend(owner));
        var id = Guid.NewGuid();
        var sphere = new PhysicsBodyDefinition("ball", 0, PhysicsShapeKind.Sphere, new(.5f),
            Vector3.Zero, Vector3.Zero, 1, 0, 0, 0, 0, 0, ushort.MaxValue, PhysicsBodyMode.Dynamic);
        var definition = new CharacterPhysicsDefinition([new(-1, Matrix4x4.Identity)], [sphere], []);
        var pose = Matrix4x4.CreateTranslation(0, -2, 0);
        world.AddActor(id, definition, Matrix4x4.Identity, [pose]);
        world.Step([new(id, [pose]) { Impulses = [new(0, false, Vector3.UnitX, Vector3.Zero)] }]);
        Assert.True(world.GetBodyWorldTransform(id, 0).M41 > 0);
        Assert.Equal(1, world.StepCount);
        Assert.Throws<ArgumentOutOfRangeException>(() => CharacterPhysicsProvider.BepuMmd(groundY: float.NaN).CreateSharedWorld());
        Assert.False(world.IsFaulted);

        // Both bodies are allocated before the solver rejects the unsupported joint.
        var invalid = new CharacterPhysicsDefinition(definition.Bones, [sphere, sphere with { Position = Vector3.UnitY }],
            [new("unsupported", 0, 1, byte.MaxValue, Vector3.Zero, Vector3.Zero,
                Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero)]);
        Assert.Throws<NotSupportedException>(() => world.AddActor(Guid.NewGuid(), invalid, Matrix4x4.Identity, [pose]));
        Assert.True(world.IsFaulted);
        Assert.Equal(id, Assert.Single(world.ActorIds));
        Assert.Throws<InvalidOperationException>(() => world.Step([new(id, [pose])]));

        var reset = Matrix4x4.CreateTranslation(3, -2, 1);
        world.ResetAll([new(id, [reset])]);
        Assert.False(world.IsFaulted);
        Assert.Equal(0, world.StepCount);
        Assert.Equal(reset, world.GetBodyWorldTransform(id, 0));
        Assert.Equal(reset, world.Step([new(id, [reset])])[id][0]);
        world.Dispose();
        Assert.Throws<ObjectDisposedException>(() => world.ResetAll([]));
        Assert.Throws<ObjectDisposedException>(() => owner.Initialize(new([], [], []), []));
        other.Step([]);
        Assert.Equal(1, other.StepCount);
    }

    [Fact]
    public void PmmImportSelectsBulletAndAnExplicitChangeTakesPrecedence()
    {
        using var playback = ResolvedOutputCameraFixture.Playback();
        var plan = playback.Plan.ConfirmRoles(new Dictionary<int, ModelPurpose> { [0] = new(ModelRole.Character) });
        using var imported = EditorProjectInterchange.CreatePmmCandidate(plan, (item, _) => new(item.Model, Rest(item.Model)),
            ProjectPhysicsRuntime.CreateProjectProvider(0), token: Token);
        var settings = imported.Session.Settings.Physics;
        Assert.Equal(ProjectPhysicsBackend.Bullet, settings.Backend);
        using var original = ProjectPhysicsRuntime.CreateRigid(settings);
        using var changed = ProjectPhysicsRuntime.CreateRigid(settings with { Backend = ProjectPhysicsBackend.BepuMmd });
        Assert.IsType<BulletCharacterPhysicsBackend>(original);
        Assert.IsType<MmdBepuPhysicsBackend>(changed);
    }

    [Fact]
    public void ProjectVersionsSelectTheActualSolverForNewInheritedAndExplicitSettings()
    {
        var folder = Directory.CreateTempSubdirectory("mmd-physics-");
        try
        {
            var provider = ProjectPhysicsRuntime.CreateProjectProvider(0);
            var model = BepuWorkflowFixture.Model();
            var pmx = Path.Combine(folder.FullName, "dancer.pmx");
            File.WriteAllBytes(pmx, PmxWriter.ToBytes(model));
            var layout = new SceneCompositionEditor();
            var actor = layout.Add(model.Name, pmx, ModelRole.Character, Rest(model));
            var motion = BepuWorkflowFixture.TurnJumpAndCrouch();
            using var project = new SceneProjectSession(layout, new(), [new(actor.Id, model, motion.Motion, Asset: motion)],
                provider, cancellationToken: Token);
            Assert.Equal(ManagedName, Assert.Single(project.Actors).PhysicsBackend);

            string path = Path.Combine(folder.FullName, "scene.mmdscene");
            project.Save(path, new() { CopyModelAssets = false }, Token);
            var document = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.Equal(10, document["version"]!.GetValue<int>());
            void Verify(ProjectPhysicsBackend selection, string expected)
            {
                using var loaded = SceneAnimationProjectStore.Prepare(document.ToJsonString(), path,
                    EditorProjectWorkspace.LoadModelAsset, provider, Token);
                Assert.Equal(selection, loaded.Settings.Physics.Backend);
                Assert.Equal(expected, Assert.Single(loaded.Animation.Actors).PhysicsBackend);
            }

            const string bullet = "Bullet 2.75 Compatibility (float32)";
            Verify(ProjectPhysicsBackend.HostDefault, ManagedName);
            var physics = document["settings"]!["physics"]!.AsObject();
            physics["defaultRigidBackend"] = (int)ProjectPhysicsBackend.Bullet;
            Verify(ProjectPhysicsBackend.HostDefault, bullet);

            document["version"] = 9;
            physics.Remove("defaultRigidBackend");
            Verify(ProjectPhysicsBackend.HostDefault, bullet);
            physics["backend"] = (int)ProjectPhysicsBackend.BepuMmd;
            Verify(ProjectPhysicsBackend.BepuMmd, ManagedName);

            document["version"] = 7;
            physics["backend"] = (int)ProjectPhysicsBackend.HostDefault;
            Verify(ProjectPhysicsBackend.HostDefault, bullet);
            document.Remove("settings");
            document.Remove("media");
            for (int version = 2; version <= 6; version++)
            {
                document["version"] = version;
                Verify(ProjectPhysicsBackend.HostDefault, bullet);
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static OriginalFrameScene Rest(PmxModel model) => new(PmxOriginalStyleAdapter.FromRestPose(model).Scene,
        PmxOriginalOutlineAdapter.FromRestPose(model), new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1),
        materials: PmxOriginalFrameAdapter.FromMaterials(model));
}
