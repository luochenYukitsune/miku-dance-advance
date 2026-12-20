// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EditorWorkspaceDisposalAggregationTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "mda-workspace-dispose-" + Guid.NewGuid().ToString("N"));

    public EditorWorkspaceDisposalAggregationTests() => Directory.CreateDirectory(directory);

    [Fact]
    public void CloseAndDisposeWorkspace_ReleasesAllRetainedStandaloneSessionsAndResetsStateWhenDisposalsThrow()
    {
        var model = CreateRigidModel("actor");
        string modelPath = Path.Combine(directory, "actor.pmx");
        File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));
        var rest = new OriginalFrameScene(
            PmxOriginalStyleAdapter.FromRestPose(model).Scene,
            PmxOriginalOutlineAdapter.FromRestPose(model),
            new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));
        var asset = new SceneAnimationModelAsset(model, rest);

        var sharedWorlds = new List<FaultySharedBackend>();
        var workspace = new EditorProjectWorkspace
        {
            PhysicsProviderFactory = () => new CustomPhysicsProvider(() =>
            {
                var backend = new FaultySharedBackend();
                sharedWorlds.Add(backend);
                return backend;
            })
        };

        // Create 3 distinct standalone sessions retained in workspace history / standaloneSessions,
        // each owning a live shared physics world.
        var id1 = workspace.AddModel(modelPath, asset, ModelRole.Character);
        workspace.Edit(edit => edit.Settings = edit.Settings with { Physics = edit.Settings.Physics with { SharedWorld = true } });
        workspace.RemoveModel(id1);

        var id2 = workspace.AddModel(modelPath, asset, ModelRole.Character);
        workspace.Edit(edit => edit.Settings = edit.Settings with { Physics = edit.Settings.Physics with { SharedWorld = true } });
        workspace.RemoveModel(id2);

        workspace.AddModel(modelPath, asset, ModelRole.Character);
        workspace.Edit(edit => edit.Settings = edit.Settings with { Physics = edit.Settings.Physics with { SharedWorld = true } });

        Assert.Equal(3, sharedWorlds.Count);
        var ex0 = new IOException("retained-session-0-dispose-failed");
        var ex1 = new InvalidOperationException("retained-session-1-dispose-failed");
        sharedWorlds[0].DisposeException = ex0;
        sharedWorlds[1].DisposeException = ex1;

        var thrown = Assert.Throws<AggregateException>(() => workspace.Dispose());

        Assert.Equal(2, thrown.InnerExceptions.Count);
        Assert.Contains(ex0, thrown.InnerExceptions);
        Assert.Contains(ex1, thrown.InnerExceptions);
        Assert.All(sharedWorlds, world =>
        {
            Assert.Equal(1, world.DisposeCount);
            Assert.True(world.HandleReleased);
        });
        Assert.Null(workspace.Session);
        Assert.False(workspace.CanUndo);
        Assert.False(workspace.CanRedo);

        // Second disposal must be idempotent and must not re-dispose any backend.
        workspace.Dispose();
        Assert.All(sharedWorlds, world => Assert.Equal(1, world.DisposeCount));
    }

    [Fact]
    public void DisposeWorkspace_InsideEditTransactionIsRejectedWithoutOrphaningSession()
    {
        var model = CreateRigidModel("actor");
        string modelPath = Path.Combine(directory, "actor-reentrant.pmx");
        File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));
        var rest = new OriginalFrameScene(
            PmxOriginalStyleAdapter.FromRestPose(model).Scene,
            PmxOriginalOutlineAdapter.FromRestPose(model),
            new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));
        var asset = new SceneAnimationModelAsset(model, rest);

        var sharedWorlds = new List<FaultySharedBackend>();
        var workspace = new EditorProjectWorkspace
        {
            PhysicsProviderFactory = () => new CustomPhysicsProvider(() =>
            {
                var backend = new FaultySharedBackend();
                sharedWorlds.Add(backend);
                return backend;
            })
        };

        workspace.AddModel(modelPath, asset, ModelRole.Character);
        workspace.Edit(edit => edit.Settings = edit.Settings with { Physics = edit.Settings.Physics with { SharedWorld = true } });
        var activeSession = workspace.Session;
        Assert.NotNull(activeSession);
        Assert.Single(sharedWorlds);

        workspace.Edit(_ =>
        {
            Assert.Throws<InvalidOperationException>(() => workspace.Dispose());
            Assert.Same(activeSession, workspace.Session);
            Assert.False(activeSession!.IsDisposed);
            Assert.Equal(0, sharedWorlds[0].DisposeCount);
        });

        Assert.Same(activeSession, workspace.Session);
        Assert.False(activeSession!.IsDisposed);
        Assert.Equal(2, sharedWorlds.Count);
        Assert.Equal(0, sharedWorlds[1].DisposeCount);

        // After the edit transaction completes, workspace.Dispose() must cleanly release the session.
        workspace.Dispose();
        Assert.Null(workspace.Session);
        Assert.True(activeSession.IsDisposed);
        Assert.All(sharedWorlds, world =>
        {
            Assert.Equal(1, world.DisposeCount);
            Assert.True(world.HandleReleased);
        });
    }

    [Fact]
    public void EditorDisposalCleanup_DisposeAfterFailureIgnoresSameExceptionInstanceToAvoidSelfReferenceCycle()
    {
        var primary = new IOException("same-exception-instance");
        var owner = new ThrowingDisposable(primary);

        EditorDisposalCleanup.DisposeAfterFailure(owner, primary, "EditorCleanupError");

        Assert.Equal(1, owner.DisposeCount);
        Assert.False(primary.Data.Contains("EditorCleanupError"));
    }

    private static PmxModel CreateRigidModel(string name) => new()
    {
        Header = new()
        {
            Version = 2.0f,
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
        Name = name,
        EnglishName = "",
        Comment = "",
        EnglishComment = "",
        Bones =
        [
            new()
            {
                Name = "root",
                EnglishName = "root",
                Position = Vector3.Zero,
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl,
                IkLinks = []
            }
        ],
        Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(p => new PmxVertex
        {
            Position = p,
            Normal = Vector3.UnitZ,
            Uv = Vector2.Zero,
            AdditionalUvs = [],
            WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [0, -1, -1, -1],
            BoneWeights = [1, 0, 0, 0],
            EdgeScale = 1
        }).ToArray(),
        Faces = [new(0, 1, 2)],
        Textures = [],
        Materials =
        [
            new()
            {
                Name = "mat",
                EnglishName = "",
                Diffuse = Vector4.One,
                Specular = Vector3.Zero,
                SpecularPower = 1,
                Ambient = Vector3.Zero,
                DrawMode = PmxDrawModeFlags.None,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Separate,
                EdgeColor = Vector4.One,
                EdgeSize = 1,
                TextureIndex = -1,
                SphereTextureIndex = -1,
                ToonTextureIndex = -1,
                Memo = "",
                FaceVertexCount = 3
            }
        ],
        Morphs = [],
        DisplayFrames = [],
        SoftBodies = [],
        Joints = [],
        RigidBodies =
        [
            new()
            {
                Name = name,
                EnglishName = "",
                BoneIndex = 0,
                Group = 0,
                CollisionGroup = ushort.MaxValue,
                Shape = PmxRigidBodyShape.Sphere,
                ShapeSize = new(.1f),
                Mass = 1,
                Translation = Vector3.Zero,
                Rotation = Vector3.Zero,
                TranslationDamping = 0,
                RotationDamping = 0,
                Repulsion = 0,
                Friction = .5f,
                Operation = PmxRigidBodyOperation.Dynamic
            }
        ]
    };

    private sealed class CustomPhysicsProvider(Func<ICharacterPhysicsMutableBackend> sharedFactory) : IProjectPhysicsBackendProvider
    {
        public ProjectPhysicsBackend DefaultRigidBackend => ProjectPhysicsBackend.Bullet;
        public int PoseInitializationSubsteps => 0;
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject item) => new SimpleIndependentBackend();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => sharedFactory();
        public ISoftBodyBackend CreateSoftBody(ProjectPhysicsSettings settings, EditableSceneObject item)
            => throw new NotSupportedException("Soft bodies not used in this test.");
    }

    private sealed class SimpleIndependentBackend : ICharacterPhysicsBackend
    {
        public string Name => "simple-independent";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms) { }
        public void ResetBody(int bodyIndex, Matrix4x4 worldTransform) { }
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float deltaSeconds) { }
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => Matrix4x4.Identity;
        public void Step(float deltaSeconds) { }
        public void Dispose() { }
    }

    private sealed class FaultySharedBackend : ICharacterPhysicsMutableBackend
    {
        private readonly List<Matrix4x4> bodies = [];
        public Exception? DisposeException { get; set; }
        public int DisposeCount { get; private set; }
        public bool HandleReleased { get; private set; }
        public string Name => "faulty-shared";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms) => bodies.Clear();
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 worldTransform) { bodies.Add(worldTransform); return bodies.Count - 1; }
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 localFrameA, Matrix4x4 localFrameB) => 0;
        public void RemoveBody(int bodyIndex) { }
        public void RemoveJoint(int jointIndex) { }
        public void ResetBody(int bodyIndex, Matrix4x4 worldTransform) => bodies[bodyIndex] = worldTransform;
        public void SetBodyKinematic(int bodyIndex, bool kinematic) { }
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float deltaSeconds) => bodies[bodyIndex] = worldTransform;
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => bodies[bodyIndex];
        public void SetGravity(Vector3 gravity) { }
        public void ApplyImpulse(int bodyIndex, Vector3 linearImpulse, Vector3 angularImpulse) { }
        public void Step(float deltaSeconds) { }
        public void Dispose()
        {
            DisposeCount++;
            HandleReleased = true;
            if (DisposeException is not null) throw DisposeException;
        }
    }

    private sealed class ThrowingDisposable(Exception error) : IDisposable
    {
        public int DisposeCount { get; private set; }
        public void Dispose()
        {
            DisposeCount++;
            throw error;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
