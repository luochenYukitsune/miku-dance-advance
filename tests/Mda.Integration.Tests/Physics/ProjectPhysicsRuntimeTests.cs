// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Bullet;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ProjectPhysicsRuntimeTests
{
    [Fact]
    public void NewProjectUsesTheManagedMmdSolverWithCouplingOptIn()
    {
        using var backend = ProjectPhysicsRuntime.CreateRigid(new ProjectPhysicsSettings());
        var managed = Assert.IsType<MmdBepuPhysicsBackend>(backend);
        Assert.False(managed.SupportsCoupledSoftBodies);
        Assert.Equal("MMD BEPU 2.4.0", managed.Name);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.HostDefault, false, typeof(MmdBepuPhysicsBackend))]
    [InlineData(ProjectPhysicsBackend.HostDefault, true, typeof(MmdBepuPhysicsBackend))]
    [InlineData(ProjectPhysicsBackend.Bullet, false, typeof(BulletCharacterPhysicsBackend))]
    [InlineData(ProjectPhysicsBackend.Bullet, true, typeof(BulletCharacterPhysicsBackend))]
    [InlineData(ProjectPhysicsBackend.Bepu, false, typeof(BepuCharacterPhysicsBackend))]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, typeof(MmdBepuPhysicsBackend))]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, typeof(MmdBepuPhysicsBackend))]
    public void RigidFactoryPreservesBackendSelectionAndCoupledCapability(
        ProjectPhysicsBackend selected, bool coupled, Type expectedType)
    {
        using var explicitBackend = ProjectPhysicsRuntime.CreateRigid(selected, coupledSoftBodies: coupled);
        using var settingsBackend = ProjectPhysicsRuntime.CreateRigid(new ProjectPhysicsSettings
        { Backend = selected, CoupledSoftBodies = coupled });

        foreach (var backend in new[] { explicitBackend, settingsBackend })
        {
            Assert.Equal(expectedType, backend.GetType());
            if (backend is BulletCharacterPhysicsBackend bullet)
                Assert.Equal(coupled, bullet.SupportsCoupledSoftBodies);
            else if (backend is MmdBepuPhysicsBackend managed)
                Assert.Equal(coupled, managed.SupportsCoupledSoftBodies);
            else
                Assert.False(backend is ICharacterSoftBodyProvider);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.HostDefault, typeof(MmdBepuPhysicsBackend))]
    [InlineData(ProjectPhysicsBackend.Bullet, typeof(BulletCharacterPhysicsBackend))]
    [InlineData(ProjectPhysicsBackend.Bepu, typeof(BepuCharacterPhysicsBackend))]
    [InlineData(ProjectPhysicsBackend.BepuMmd, typeof(MmdBepuPhysicsBackend))]
    public void ProjectProviderCreatesFreshIndependentAndSharedOwners(ProjectPhysicsBackend selected, Type expectedType)
    {
        var provider = ProjectPhysicsRuntime.CreateProjectProvider();
        var settings = new ProjectPhysicsSettings { Backend = selected };
        var item = SceneObject();
        using var independent = provider.CreateIndependent(settings, item);
        using var nextIndependent = provider.CreateIndependent(settings, item);
        using var shared = provider.CreateShared(settings with { SharedWorld = true });
        using var nextShared = provider.CreateShared(settings with { SharedWorld = true });

        ICharacterPhysicsBackend[] owners = [independent, nextIndependent, shared, nextShared];
        for (int i = 0; i < owners.Length; i++)
        {
            Assert.Equal(expectedType, owners[i].GetType());
            for (int j = 0; j < i; j++) Assert.NotSame(owners[j], owners[i]);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.HostDefault, typeof(MmdBepuSoftBodyBackend))]
    [InlineData(ProjectPhysicsBackend.Bullet, typeof(SoftBodyBulletBackend))]
    [InlineData(ProjectPhysicsBackend.Bepu, typeof(SoftBodyBulletBackend))]
    [InlineData(ProjectPhysicsBackend.BepuMmd, typeof(MmdBepuSoftBodyBackend))]
    public void IndependentSoftBodyFactoryHonorsTheRigidSelection(ProjectPhysicsBackend selected, Type expected)
    {
        var provider = ProjectPhysicsRuntime.CreateProjectProvider();
        var settings = new ProjectPhysicsSettings { Backend = selected, GroundEnabled = false };
        var item = SceneObject();
        using var first = provider.CreateSoftBody(settings, item);
        using var second = provider.CreateSoftBody(settings, item);

        Assert.Equal(expected, first.GetType());
        Assert.Equal(expected, second.GetType());
        Assert.NotSame(first, second);
        first.Dispose();
        Assert.Throws<ObjectDisposedException>(() => first.Initialize([], []));
    }

    [Fact]
    public void PoseInitializationPolicyKeepsDefaultAndValidatesCustomSubsteps()
    {
        Assert.Equal(120, ProjectPhysicsRuntime.CreateProjectProvider().PoseInitializationSubsteps);
        foreach (int substeps in new[] { 0, 45, 240 })
            Assert.Equal(substeps, ProjectPhysicsRuntime.CreateProjectProvider(substeps).PoseInitializationSubsteps);
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectPhysicsRuntime.CreateProjectProvider(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectPhysicsRuntime.CreateProjectProvider(241));
    }

    [Fact]
    public void LegacyBepuRejectsCoupledSoftBodiesInFactoryAndProvider()
    {
        const ProjectPhysicsBackend selected = ProjectPhysicsBackend.Bepu;
        var settings = new ProjectPhysicsSettings { Backend = selected, CoupledSoftBodies = true };
        var provider = ProjectPhysicsRuntime.CreateProjectProvider();
        var error = Assert.Throws<ProjectPhysicsCapabilityException>(() => ProjectPhysicsRuntime.CreateRigid(selected, coupledSoftBodies: true));
        Assert.Equal(selected, error.Backend);
        Assert.Equal("coupledSoftBodies", error.Capability);
        Assert.Throws<ProjectPhysicsCapabilityException>(() => ProjectPhysicsRuntime.CreateRigid(settings));
        Assert.Throws<ProjectPhysicsCapabilityException>(() => provider.CreateIndependent(settings, SceneObject()));
        Assert.Throws<ProjectPhysicsCapabilityException>(() => provider.CreateShared(settings with { SharedWorld = true }));
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.Bullet, typeof(BulletCharacterPhysicsBackend), typeof(SoftBodyBulletBackend))]
    [InlineData(ProjectPhysicsBackend.Bepu, typeof(BepuCharacterPhysicsBackend), typeof(SoftBodyBulletBackend))]
    [InlineData(ProjectPhysicsBackend.BepuMmd, typeof(MmdBepuPhysicsBackend), typeof(MmdBepuSoftBodyBackend))]
    public void SavedHostChoiceDrivesBothRealSolvers(ProjectPhysicsBackend saved, Type rigidType, Type softType)
    {
        var settings = new ProjectPhysicsSettings { DefaultRigidBackend = saved, GroundEnabled = false };
        var provider = ProjectPhysicsRuntime.CreateProjectProvider();
        var item = SceneObject();
        using var rigid = provider.CreateIndependent(settings, item);
        using var soft = provider.CreateSoftBody(settings, item);
        Assert.Equal(rigidType, rigid.GetType()); Assert.Equal(softType, soft.GetType());
        rigid.Initialize(new([], [], []), []); rigid.Step(1f / 120);
        Vector3[] rest = [Vector3.UnitY, Vector3.One];
        var rope = new SoftBodyDefinition("free rope", SoftBodyShape.Rope, [0, 1], rest, [], [], [], new());
        soft.Initialize([rope], []); soft.Reset(rest, []); soft.Step(1f / 120, rest, []);
        Assert.All(Assert.Single(soft.Sample()).Positions, point => Assert.True(point.Y < 1));

        var coupled = settings with { CoupledSoftBodies = true };
        if (saved == ProjectPhysicsBackend.Bepu)
        {
            var failure = Assert.Throws<ProjectPhysicsCapabilityException>(() => provider.CreateShared(coupled));
            Assert.Equal(saved, failure.Backend);
            Assert.Throws<ProjectPhysicsCapabilityException>(() => provider.CreateSoftBody(coupled, item));
            return;
        }
        using var shared = provider.CreateShared(coupled with { SharedWorld = true });
        Assert.Equal(rigidType, shared.GetType());
        shared.Initialize(new([], [], []), []);
        using var binding = Assert.IsAssignableFrom<ICharacterSoftBodyProvider>(shared).CreateSoftBodyBinding([]);
        binding.Initialize([rope], rest); shared.Step(1f / 120);
        Assert.All(Assert.Single(binding.Sample()).Positions, point => Assert.True(point.Y < 1));
    }

    [Fact]
    public void UnknownBackendIsRejectedWithoutFallingBackToBullet()
    {
        var unknown = (ProjectPhysicsBackend)int.MaxValue;
        var settings = new ProjectPhysicsSettings { Backend = unknown };
        var provider = ProjectPhysicsRuntime.CreateProjectProvider();
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectPhysicsRuntime.CreateRigid(unknown));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectPhysicsRuntime.CreateRigid(settings));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.CreateIndependent(settings, SceneObject()));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.CreateShared(settings));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.CreateSoftBody(settings, SceneObject()));
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.HostDefault)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    [InlineData(ProjectPhysicsBackend.Bepu)]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    public void UninitializedRigidOwnersDisposeBeforeAnySolverInitialization(ProjectPhysicsBackend selected)
    {
        var backend = ProjectPhysicsRuntime.CreateRigid(selected);
        backend.Dispose();
        backend.Dispose();
        // The disposed guard precedes native ABI calls and Bepu Simulation allocation.
        Assert.Throws<ObjectDisposedException>(() => backend.Initialize(new([], [], []), []));
    }

    [Fact]
    public void ResolveProviderReturnsNeutralFreshOwnersWithoutEditableSceneObjects()
    {
        Assert.Throws<ArgumentNullException>(() => ProjectPhysicsRuntime.ResolveProvider(null!));

        var defaultProvider = ProjectPhysicsRuntime.ResolveProvider(new ProjectPhysicsSettings());
        Assert.True(defaultProvider.IsEnabled);
        using var defaultRigid1 = defaultProvider.CreateRigid();
        using var defaultRigid2 = defaultProvider.CreateRigid();
        using var defaultSoft1 = defaultProvider.CreateSoftBody();
        using var defaultSoft2 = defaultProvider.CreateSoftBody();
        Assert.IsType<MmdBepuPhysicsBackend>(defaultRigid1);
        Assert.IsType<MmdBepuPhysicsBackend>(defaultRigid2);
        Assert.NotSame(defaultRigid1, defaultRigid2);
        Assert.IsType<MmdBepuSoftBodyBackend>(defaultSoft1);
        Assert.IsType<MmdBepuSoftBodyBackend>(defaultSoft2);
        Assert.NotSame(defaultSoft1, defaultSoft2);

        var coupledBepuMmd = ProjectPhysicsRuntime.ResolveProvider(new ProjectPhysicsSettings { CoupledSoftBodies = true });
        using var coupledRigid = coupledBepuMmd.CreateRigid();
        var managedCoupled = Assert.IsType<MmdBepuPhysicsBackend>(coupledRigid);
        Assert.True(managedCoupled.SupportsCoupledSoftBodies);

        var inheritedBullet = ProjectPhysicsRuntime.ResolveProvider(new ProjectPhysicsSettings
        {
            Backend = ProjectPhysicsBackend.HostDefault,
            DefaultRigidBackend = ProjectPhysicsBackend.Bullet,
            GroundEnabled = false
        });
        using var bulletRigid = inheritedBullet.CreateRigid();
        using var bulletSoft = inheritedBullet.CreateSoftBody();
        Assert.IsType<BulletCharacterPhysicsBackend>(bulletRigid);
        Assert.IsType<SoftBodyBulletBackend>(bulletSoft);

        var coupledBullet = ProjectPhysicsRuntime.ResolveProvider(new ProjectPhysicsSettings
        {
            Backend = ProjectPhysicsBackend.Bullet,
            CoupledSoftBodies = true
        });
        using var coupledBulletRigid = coupledBullet.CreateRigid();
        var bulletCoupled = Assert.IsType<BulletCharacterPhysicsBackend>(coupledBulletRigid);
        Assert.True(bulletCoupled.SupportsCoupledSoftBodies);

        var legacyCoupled = new ProjectPhysicsSettings
        {
            Backend = ProjectPhysicsBackend.Bepu,
            CoupledSoftBodies = true
        };
        var capability = Assert.Throws<ProjectPhysicsCapabilityException>(() => ProjectPhysicsRuntime.ResolveProvider(legacyCoupled));
        Assert.Equal(ProjectPhysicsBackend.Bepu, capability.Backend);
        Assert.Equal("coupledSoftBodies", capability.Capability);

        var invalidInherited = new ProjectPhysicsSettings
        {
            Backend = ProjectPhysicsBackend.HostDefault,
            DefaultRigidBackend = null
        };
        Assert.Throws<ArgumentException>(() => ProjectPhysicsRuntime.ResolveProvider(invalidInherited));
    }

    private static EditableSceneObject SceneObject()
    {
        var frame = new OriginalFrameScene(new(SceneSnapshot.CreateEmpty(), []), OriginalOutlineData.Empty,
            new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1));
        return new SceneCompositionEditor().Add("factory fixture", "factory-fixture.pmx", ModelRole.Character, frame);
    }
}
