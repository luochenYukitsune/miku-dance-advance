// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class MultiResourceDisposalAggregationTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly string directory = Path.Combine(Path.GetTempPath(), "yukiori-dispose-agg-" + Guid.NewGuid().ToString("N"));

    public MultiResourceDisposalAggregationTests() => Directory.CreateDirectory(directory);

    [Fact]
    public void PmmControlledWorlds_DisposeContinuesAcrossAllWorldsAndPreservesPrimaryAndSecondaryFailures()
    {
        var fixture = CreateThreeActorPmmFixture();
        var worlds = new List<FaultyMutableBackend>();
        var disposeOrder = new List<int>();
        using var session = new SceneAnimationSession(
            fixture.Layout.Objects,
            fixture.Motions,
            _ =>
            {
                int id = worlds.Count;
                var backend = new FaultyMutableBackend(id, disposeOrder);
                worlds.Add(backend);
                return backend;
            },
            cancellationToken: Token,
            pmmControls: fixture.Controls);

        Assert.Equal(3, worlds.Count);
        var ex0 = new IOException("pmm-world-0-dispose-failed");
        var ex1 = new InvalidOperationException("pmm-world-1-dispose-failed");
        worlds[0].DisposeException = ex0;
        worlds[1].DisposeException = ex1;

        var thrown = Assert.Throws<IOException>(() => session.Dispose());

        Assert.Same(ex0, thrown);
        Assert.Same(ex1, thrown.Data["Physics.CleanupException"]);
        Assert.Equal([0, 1, 2], disposeOrder);
        Assert.All(worlds, world =>
        {
            Assert.Equal(1, world.DisposeCount);
            Assert.True(world.HandleReleased);
        });

        // Second disposal must be idempotent and must not re-dispose any backend.
        session.Dispose();
        Assert.All(worlds, world => Assert.Equal(1, world.DisposeCount));
    }

    [Fact]
    public void PmmControlledWorlds_CreateFailureRollbackDisposesAllPriorWorldsWithoutOverwritingPrimaryException()
    {
        var fixture = CreateThreeActorPmmFixture();
        var worlds = new List<FaultyMutableBackend>();
        var disposeOrder = new List<int>();
        var primaryError = new InvalidDataException("third-world-factory-primary-failure");
        var cleanup0 = new IOException("rollback-world-0-dispose-failure");
        var cleanup1 = new InvalidOperationException("rollback-world-1-dispose-failure");

        var thrown = Assert.Throws<InvalidDataException>(() => new SceneAnimationSession(
            fixture.Layout.Objects,
            fixture.Motions,
            _ =>
            {
                int id = worlds.Count;
                if (id == 2) throw primaryError;
                var backend = new FaultyMutableBackend(id, disposeOrder)
                {
                    DisposeException = id == 0 ? cleanup0 : cleanup1
                };
                worlds.Add(backend);
                return backend;
            },
            cancellationToken: Token,
            pmmControls: fixture.Controls));

        Assert.Same(primaryError, thrown);
        Assert.Equal(2, worlds.Count);
        Assert.Equal([0, 1], disposeOrder);
        Assert.All(worlds, world =>
        {
            Assert.Equal(1, world.DisposeCount);
            Assert.True(world.HandleReleased);
        });
        Assert.Same(cleanup0, thrown.Data["Physics.CleanupException"]);
        Assert.Same(cleanup1, thrown.Data["Physics.CleanupException.1"]);
    }

    [Fact]
    public void PmmControlledWorlds_NonMutableRejectionPreservesNotSupportedExceptionAndReleasesAllResources()
    {
        var fixture = CreateThreeActorPmmFixture();
        var mutableWorlds = new List<FaultyMutableBackend>();
        var disposeOrder = new List<int>();
        var cleanup0 = new IOException("prior-world-0-cleanup");
        var cleanup1 = new IOException("prior-world-1-cleanup");
        var nonMutableCleanup = new InvalidOperationException("non-mutable-dispose-failure");
        FaultyNonMutableBackend? rejected = null;

        var thrown = Assert.Throws<NotSupportedException>(() => new SceneAnimationSession(
            fixture.Layout.Objects,
            fixture.Motions,
            _ =>
            {
                int id = mutableWorlds.Count;
                if (id == 2)
                {
                    rejected = new FaultyNonMutableBackend(2, disposeOrder) { DisposeException = nonMutableCleanup };
                    return rejected;
                }
                var backend = new FaultyMutableBackend(id, disposeOrder)
                {
                    DisposeException = id == 0 ? cleanup0 : cleanup1
                };
                mutableWorlds.Add(backend);
                return backend;
            },
            cancellationToken: Token,
            pmmControls: fixture.Controls));

        Assert.NotNull(rejected);
        Assert.Equal(1, rejected!.DisposeCount);
        Assert.True(rejected.HandleReleased);
        Assert.Equal(2, mutableWorlds.Count);
        Assert.Equal([2, 0, 1], disposeOrder);
        Assert.All(mutableWorlds, world =>
        {
            Assert.Equal(1, world.DisposeCount);
            Assert.True(world.HandleReleased);
        });
        Assert.Same(nonMutableCleanup, thrown.Data["Physics.CleanupException"]);
        Assert.Same(cleanup0, thrown.Data["Physics.CleanupException.1"]);
        Assert.Same(cleanup1, thrown.Data["Physics.CleanupException.2"]);
    }

    [Fact]
    public void CharacterPhysicsSession_DisposeReleasesAllSoftBindingsAndBackendWithoutFinallyOverwritingPrimaryError()
    {
        var model = RigidModel("actor", ["root"], 0, kinematic: false);
        var definition = PmxCharacterPhysicsAdapter.Convert(model).Definition;
        var disposeOrder = new List<int>();
        var soft0Error = new IOException("soft-binding-0-dispose-failed");
        var soft1Error = new InvalidOperationException("soft-binding-1-dispose-failed");
        var backendError = new ApplicationException("backend-finally-dispose-failed");
        var backend = new FaultyCoupledBackend(disposeOrder)
        {
            BackendDisposeException = backendError,
            BindingDisposeExceptions = [soft0Error, soft1Error, null]
        };

        var session = new CharacterPhysicsSession(definition, backend);
        _ = session.CreateSoftBodyBinding();
        _ = session.CreateSoftBodyBinding();
        _ = session.CreateSoftBodyBinding();

        var thrown = Assert.Throws<IOException>(() => session.Dispose());

        Assert.Same(soft0Error, thrown);
        Assert.Same(soft1Error, thrown.Data["Physics.CleanupException"]);
        Assert.Same(backendError, thrown.Data["Physics.CleanupException.1"]);
        Assert.Equal(3, backend.Bindings.Count);
        Assert.All(backend.Bindings, binding =>
        {
            Assert.Equal(1, binding.DisposeCount);
            Assert.True(binding.HandleReleased);
        });
        Assert.Equal(1, backend.DisposeCount);
        Assert.True(backend.HandleReleased);
        Assert.Equal([0, 1, 2, 99], disposeOrder);

        // Second disposal must be idempotent and must not re-dispose any binding or backend.
        session.Dispose();
        Assert.Equal(1, backend.DisposeCount);
        Assert.All(backend.Bindings, binding => Assert.Equal(1, binding.DisposeCount));
    }

    [Fact]
    public void SceneOutsideParentReplaceGraph_FailedCandidateWorldCleanupDoesNotOverwritePrimaryOrLeakCandidates()
    {
        var model = PmxSoftBodyTests.MaterialFixture();
        var layout = new SceneCompositionEditor();
        var actorA = layout.Add("a", Path.Combine(directory, "a.pmx"), ModelRole.Character, Rest(model));
        var actorB = layout.Add("b", Path.Combine(directory, "b.pmx"), ModelRole.Character, Rest(model));
        var motion = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 0 }, new() { BoneName = "root", Frame = 30 }] };
        var sharedWorlds = new List<FaultyMutableBackend>();
        var softBackends = new List<ProbeSoftBackend>();
        using var cts = new CancellationTokenSource();
        var candidateCleanupError = new IOException("candidate-shared-world-dispose-failed");

        using var session = new SceneAnimationSession(
            layout.Objects,
            [new(actorA.Id, model, motion), new(actorB.Id, model, motion)],
            _ => throw new InvalidOperationException("Shared world mode should not use independent factory."),
            cancellationToken: Token,
            sharedPhysicsFactory: () =>
            {
                int id = sharedWorlds.Count;
                var world = new FaultyMutableBackend(id, []);
                if (id == 1)
                {
                    world.DisposeException = candidateCleanupError;
                    cts.Cancel();
                }
                sharedWorlds.Add(world);
                return world;
            },
            softPhysicsFactory: _ =>
            {
                var soft = new ProbeSoftBackend();
                softBackends.Add(soft);
                return soft;
            });

        Assert.Single(sharedWorlds);
        Assert.Equal(2, softBackends.Count);

        var thrown = Assert.Throws<OperationCanceledException>(() => session.SetOutsideParent(
            actorB.Id, 0, actorA.Id, 0, keepWorld: false, offset: Matrix4x4.Identity, token: cts.Token));

        Assert.Same(candidateCleanupError, thrown.Data["Physics.CleanupException"]);
        Assert.Equal(2, sharedWorlds.Count);
        Assert.Equal(0, sharedWorlds[0].DisposeCount);
        Assert.Equal(1, sharedWorlds[1].DisposeCount);
        Assert.True(sharedWorlds[1].HandleReleased);
        // Both candidate soft backends created during ReplaceGraph must be released instead of leaked.
        Assert.Equal(4, softBackends.Count);
        Assert.Equal(0, softBackends[0].DisposeCount);
        Assert.Equal(0, softBackends[1].DisposeCount);
        Assert.Equal(1, softBackends[2].DisposeCount);
        Assert.Equal(1, softBackends[3].DisposeCount);
        // Original session must remain healthy and advanceable.
        session.Advance(1d / 30, Token);
        Assert.False(session.IsFaulted);
    }

    [Fact]
    public void PmmProjectPlayback_DisposeReleasesAllControllersAndIndependentWorldsWithoutInterruption()
    {
        var disposeOrder = new List<string>();
        var rigidBackends = new List<FaultyMutableBackend>();
        var softBackends = new List<ProbeSoftBackend>();
        var soft0Error = new IOException("pmm-playback-soft-0-dispose");
        var world0Error = new InvalidOperationException("pmm-playback-world-0-dispose");

        using var playback = CreateMultiActorPmmPlayback(
            actorCount: 2,
            rigidFactory: () =>
            {
                int id = rigidBackends.Count;
                var backend = new FaultyMutableBackend(id, [])
                {
                    DisposeException = id == 0 ? world0Error : null,
                    OnDispose = () => disposeOrder.Add($"world-{id}")
                };
                rigidBackends.Add(backend);
                return backend;
            },
            softFactory: () =>
            {
                int id = softBackends.Count;
                var soft = new ProbeSoftBackend
                {
                    DisposeException = id == 0 ? soft0Error : null,
                    OnDispose = () => disposeOrder.Add($"soft-{id}")
                };
                softBackends.Add(soft);
                return soft;
            });

        Assert.Equal(2, rigidBackends.Count);
        Assert.Equal(2, softBackends.Count);

        var thrown = Assert.Throws<IOException>(() => playback.Dispose());

        Assert.Same(soft0Error, thrown);
        Assert.Same(world0Error, thrown.Data["Physics.CleanupException"]);
        Assert.All(softBackends, soft => Assert.Equal(1, soft.DisposeCount));
        Assert.All(rigidBackends, world =>
        {
            Assert.Equal(1, world.DisposeCount);
            Assert.True(world.HandleReleased);
        });
        Assert.Equal(["soft-0", "soft-1", "world-0", "world-1"], disposeOrder);
    }

    [Fact]
    public void PmmProjectPlayback_FailedWorldCreationRollbackReleasesPriorWorldsAndPreservesPrimaryException()
    {
        var rigidBackends = new List<FaultyMutableBackend>();
        var primaryError = new InvalidDataException("pmm-playback-third-world-primary");
        var cleanup0 = new IOException("pmm-playback-rollback-0");
        var cleanup1 = new InvalidOperationException("pmm-playback-rollback-1");

        var thrown = Assert.Throws<InvalidDataException>(() => CreateMultiActorPmmPlayback(
            actorCount: 3,
            rigidFactory: () =>
            {
                int id = rigidBackends.Count;
                if (id == 2) throw primaryError;
                var backend = new FaultyMutableBackend(id, [])
                {
                    DisposeException = id == 0 ? cleanup0 : cleanup1
                };
                rigidBackends.Add(backend);
                return backend;
            },
            softFactory: null));

        Assert.Same(primaryError, thrown);
        Assert.Equal(2, rigidBackends.Count);
        Assert.All(rigidBackends, world =>
        {
            Assert.Equal(1, world.DisposeCount);
            Assert.True(world.HandleReleased);
        });
        Assert.Same(cleanup0, thrown.Data["Physics.CleanupException"]);
        Assert.Same(cleanup1, thrown.Data["Physics.CleanupException.1"]);
    }

    [Fact]
    public void PmmProjectPlayback_SetPhysicsFalseDetachesAllControllersAndDisablesSoftBodiesEvenWhenWorldDisposeThrows()
    {
        var disposeOrder = new List<string>();
        var rigidBackends = new List<FaultyMutableBackend>();
        var softBackends = new List<ProbeSoftBackend>();
        var world0Error = new IOException("pmm-setphysics-world-0-dispose");
        var world1Error = new InvalidOperationException("pmm-setphysics-world-1-dispose");

        using var playback = CreateMultiActorPmmPlayback(
            actorCount: 2,
            rigidFactory: () =>
            {
                int id = rigidBackends.Count;
                var backend = new FaultyMutableBackend(id, [])
                {
                    Diagnostics = [$"faulty-world-{id}-diag"],
                    OnDispose = () => disposeOrder.Add($"world-{id}")
                };
                rigidBackends.Add(backend);
                return backend;
            },
            softFactory: () =>
            {
                int id = softBackends.Count;
                var soft = new ProbeSoftBackend
                {
                    OnDispose = () => disposeOrder.Add($"soft-{id}")
                };
                softBackends.Add(soft);
                return soft;
            });

        Assert.True(playback.PhysicsEnabled);
        Assert.Equal(2, rigidBackends.Count);
        Assert.Equal(2, softBackends.Count);

        playback.Advance(1, 1d / 30);
        Assert.True(playback.PhysicsLastStepCount > 0);
        Assert.Contains("faulty-world-0-diag", playback.Diagnostics);
        Assert.Contains("faulty-world-1-diag", playback.Diagnostics);

        disposeOrder.Clear();
        rigidBackends[0].DisposeException = world0Error;
        rigidBackends[1].DisposeException = world1Error;

        var thrown = Assert.Throws<IOException>(() => playback.SetPhysics(false));

        Assert.Same(world0Error, thrown);
        Assert.Same(world1Error, thrown.Data["Physics.CleanupException"]);
        Assert.False(playback.PhysicsEnabled);
        // Every controller must have detached its shared physics status instead of holding a dangling world status.
        Assert.Equal(0, playback.PhysicsLastStepCount);
        Assert.DoesNotContain("faulty-world-0-diag", playback.Diagnostics);
        Assert.DoesNotContain("faulty-world-1-diag", playback.Diagnostics);
        Assert.All(rigidBackends, world =>
        {
            Assert.Equal(1, world.DisposeCount);
            Assert.True(world.HandleReleased);
        });
        Assert.All(softBackends, soft => Assert.Equal(1, soft.DisposeCount));
        Assert.Equal(["soft-2", "soft-3", "world-0", "world-1"], disposeOrder);

        // Subsequent non-physics evaluation and final disposal must stay healthy and not re-dispose worlds.
        playback.Seek(1);
        playback.Advance(2, 1d / 30);
        Assert.Equal(0, playback.PhysicsLastStepCount);
        playback.Dispose();
        Assert.All(rigidBackends, world => Assert.Equal(1, world.DisposeCount));
        Assert.All(softBackends, soft => Assert.Equal(1, soft.DisposeCount));
    }

    private (SceneCompositionEditor Layout, SceneActorMotion[] Motions, ScenePmmControlState Controls) CreateThreeActorPmmFixture()
    {
        var layout = new SceneCompositionEditor();
        var models = new[]
        {
            RigidModel("actorA", ["root"], 0, kinematic: false),
            RigidModel("actorB", ["root"], 0, kinematic: false),
            RigidModel("actorC", ["root"], 0, kinematic: false)
        };
        var raw = Document([
            ModelTrack(1, "actorA", ["root"]),
            ModelTrack(2, "actorB", ["root"]),
            ModelTrack(3, "actorC", ["root"])
        ]);
        var doc = PmmReader.Read(new MemoryStream(PmmWriter.ToBytes(raw)), new() { AnsiCodePage = 932 });
        var motions = models.Select((model, i) =>
        {
            string path = Path.Combine(directory, model.Name + ".pmx");
            File.WriteAllBytes(path, PmxWriter.ToBytes(model));
            var actor = layout.Add(model.Name, path, ModelRole.Character, Rest(model));
            var motion = PmmMotionAdapter.Convert(doc.Models[i], model);
            var asset = SceneMotionAsset.FromMotion(motion);
            return new SceneActorMotion(actor.Id, model, asset.Motion, Asset: asset);
        }).ToArray();
        var controls = ScenePmmControlState.Create(doc, motions.Select((m, i) => new ScenePmmActorSource(m.ObjectId, doc.Models[i].Index, m.Model)));
        return (layout, motions, controls);
    }

    private static PmmProjectPlayback CreateMultiActorPmmPlayback(
        int actorCount,
        Func<ICharacterPhysicsBackend> rigidFactory,
        Func<ISoftBodyBackend>? softFactory,
        bool includeRigid = true)
    {
        var baseModel = PmxSoftBodyTests.MaterialFixture();
        var model = !includeRigid ? baseModel : new PmxModel
        {
            Header = baseModel.Header,
            Name = baseModel.Name,
            EnglishName = baseModel.EnglishName,
            Comment = baseModel.Comment,
            EnglishComment = baseModel.EnglishComment,
            Vertices = baseModel.Vertices,
            Faces = baseModel.Faces,
            Textures = baseModel.Textures,
            Materials = baseModel.Materials,
            Bones = baseModel.Bones,
            Morphs = baseModel.Morphs,
            DisplayFrames = baseModel.DisplayFrames,
            SoftBodies = baseModel.SoftBodies,
            Joints = baseModel.Joints,
            RigidBodies =
            [
                new()
                {
                    Name = "body",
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
        byte[] curves = Enumerable.Range(0, 4).SelectMany(_ => new byte[] { 20, 20, 107, 107 }).ToArray();
        PmmModel Actor(byte index) => new()
        {
            Index = index,
            DrawOrderIndex = index,
            TransformOrderIndex = index,
            Visible = true,
            LastFrame = 4,
            BoneNames = [new(0, "root", [])],
            BoneStates = [new(0, Vector3.Zero, Quaternion.Identity, false, false, 0)],
            InitialBoneKeyframes = [new() { NextIndex = 1, Rotation = Quaternion.Identity, Interpolation = curves }],
            BoneKeyframes = [new() { RecordIndex = 1, ObjectIndex = 1, Frame = 4, Rotation = Quaternion.Identity, Interpolation = curves }],
            InitialModelKeyframe = new() { Visible = true }
        };

        var models = Enumerable.Range(0, actorCount).Select(i => Actor((byte)i)).ToArray();
        var document = new PmmDocument
        {
            Models = models,
            OutputWidth = 1280,
            OutputHeight = 720,
            CameraFov = 30,
            Settings = new() { PhysicsSimulationMode = 1, CameraLookAtModelIndex = -1 },
            Gravity = new()
            {
                Acceleration = 1,
                Direction = -Vector3.UnitY,
                InitialKeyframe = new() { Acceleration = 1, Direction = -Vector3.UnitY, NoiseEnabled = true, Noise = 1 }
            },
            Camera = new()
            {
                Position = new(0, 0, -10),
                Perspective = true,
                InitialKeyframe = new()
                {
                    Distance = -10,
                    Fov = 30,
                    Perspective = true,
                    ParentModelIndex = -1,
                    Interpolation = Enumerable.Range(0, 6).SelectMany(_ => new byte[] { 20, 20, 107, 107 }).ToArray()
                }
            },
            Light = new() { Color = Vector3.One, Direction = -Vector3.UnitY, InitialKeyframe = new() { Color = Vector3.One, Direction = -Vector3.UnitY } }
        };
        var prepared = document.Models.Select(actor => new PreparedPmmModel(actor, "synthetic.pmx", model,
            PmmMotionAdapter.Convert(actor, model), PmmMotionAdapter.ConvertSavedPose(actor, model))).ToList();
        var plan = (PmmProjectImportPlan)Activator.CreateInstance(typeof(PmmProjectImportPlan), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [document, "synthetic.pmm", prepared, new List<PmmUnresolvedAsset>(), new List<string>()], null)!;
        var rest = new OriginalFrameScene(PmxOriginalStyleAdapter.FromRestPose(model).Scene, PmxOriginalOutlineAdapter.FromRestPose(model),
            new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1));
        var frames = Enumerable.Range(0, actorCount).ToDictionary(i => i, _ => rest);
        return new PmmProjectPlayback(
            plan,
            frames,
            (_, _) => rigidFactory(),
            sharedPhysicsWorld: false,
            softPhysicsFactory: softFactory is null ? null : _ => softFactory());
    }

    private static PmmDocument Document(PmmModel[] models) => new()
    {
        AnsiCodePage = 932,
        PanelStates = new byte[7],
        Models = models,
        OutputWidth = 640,
        OutputHeight = 480,
        CameraFov = 30,
        Camera = new() { InitialKeyframe = new() { Interpolation = new byte[24], Fov = 30, ParentModelIndex = -1, ParentBoneIndex = -1 } },
        Settings = new()
        {
            PhysicsSimulationMode = 1,
            EdgeColorRgb = [0, 0, 0],
            UnknownMatrix = new byte[64],
            SelectionTrailerFlag = 0,
            CameraLookAtModelIndex = -1,
            CameraLookAtBoneIndex = -1
        },
        Gravity = new() { InitialKeyframe = new() { Acceleration = 1, Direction = -Vector3.UnitY, NoiseEnabled = true, Noise = 2 } }
    };

    private static PmmModel ModelTrack(byte id, string name, string[] bones)
    {
        PmmString S(string value) => new(0, value, []);
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(b => b).ToArray();
        int count = bones.Length;
        return new()
        {
            Index = id,
            Name = S(name),
            Path = S(name + ".pmx"),
            BoneNames = bones.Select(S).ToArray(),
            SelectedMorphIndices = [-1, -1, -1, -1],
            Visible = true,
            LastFrame = 60,
            OutsideParentSubjectBoneIndices = [],
            InitialBoneKeyframes = bones.Select((_, i) => new PmmBoneKeyframe
            {
                ObjectIndex = i,
                NextIndex = count + i,
                Rotation = Quaternion.Identity,
                Interpolation = linear
            }).ToArray(),
            BoneKeyframes = bones.Select((_, i) => new PmmBoneKeyframe
            {
                ObjectIndex = count + i,
                PreviousIndex = i,
                Frame = 60,
                Rotation = Quaternion.Identity,
                Interpolation = linear
            }).ToArray(),
            InitialModelKeyframe = new() { NextIndex = 0, Visible = true, OutsideParents = [] },
            ModelKeyframes = [],
            BoneStates = bones.Select(_ => new PmmBoneState(0, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
            OutsideParentStates = []
        };
    }

    private static PmxModel RigidModel(string name, string[] bones, int driven, bool kinematic)
    {
        var skeleton = PmmMotionAdapterTests.Pmx(bones);
        return new()
        {
            Header = skeleton.Header,
            Name = name,
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Bones = skeleton.Bones,
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(p => new PmxVertex
            {
                Position = p,
                Normal = Vector3.UnitZ,
                Uv = Vector2.Zero,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [driven, -1, -1, -1],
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
                    BoneIndex = driven,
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
                    Operation = kinematic ? PmxRigidBodyOperation.Static : PmxRigidBodyOperation.Dynamic
                }
            ]
        };
    }

    private static OriginalFrameScene Rest(PmxModel model) => new(
        PmxOriginalStyleAdapter.FromRestPose(model).Scene,
        PmxOriginalOutlineAdapter.FromRestPose(model),
        new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
        materials: PmxOriginalFrameAdapter.FromMaterials(model));

    private sealed class FaultyMutableBackend(int id, List<int> disposeOrder) : ICharacterPhysicsMutableBackend
    {
        private readonly TrackingSharedBackend inner = new();
        public Exception? DisposeException { get; set; }
        public Action? OnDispose { get; set; }
        public int DisposeCount { get; private set; }
        public bool HandleReleased { get; private set; }
        public string Name => inner.Name;
        public IReadOnlyList<string> Diagnostics { get; init; } = [];
        public void Initialize(CharacterPhysicsDefinition d, ReadOnlySpan<Matrix4x4> w) => inner.Initialize(d, w);
        public int AddBody(PhysicsBodyDefinition d, Matrix4x4 w) => inner.AddBody(d, w);
        public int AddJoint(PhysicsJointDefinition d, Matrix4x4 a, Matrix4x4 b) => inner.AddJoint(d, a, b);
        public void RemoveBody(int i) => inner.RemoveBody(i);
        public void RemoveJoint(int i) => inner.RemoveJoint(i);
        public void ResetBody(int i, Matrix4x4 w) => inner.ResetBody(i, w);
        public void SetBodyKinematic(int i, bool k) => inner.SetBodyKinematic(i, k);
        public void SetKinematicTarget(int i, Matrix4x4 w, float dt) => inner.SetKinematicTarget(i, w, dt);
        public Matrix4x4 GetBodyWorldTransform(int i) => inner.GetBodyWorldTransform(i);
        public void SetGravity(Vector3 g) => inner.SetGravity(g);
        public void ApplyImpulse(int i, Vector3 l, Vector3 a) => inner.ApplyImpulse(i, l, a);
        public void Step(float dt) => inner.Step(dt);
        public void Dispose()
        {
            DisposeCount++;
            HandleReleased = true;
            disposeOrder.Add(id);
            OnDispose?.Invoke();
            inner.Dispose();
            if (DisposeException is not null) throw DisposeException;
        }
    }

    private sealed class FaultyNonMutableBackend(int id, List<int> disposeOrder) : ICharacterPhysicsBackend
    {
        public Exception? DisposeException { get; set; }
        public int DisposeCount { get; private set; }
        public bool HandleReleased { get; private set; }
        public string Name => "non-mutable";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition d, ReadOnlySpan<Matrix4x4> w) { }
        public void ResetBody(int i, Matrix4x4 w) { }
        public void SetKinematicTarget(int i, Matrix4x4 w, float dt) { }
        public Matrix4x4 GetBodyWorldTransform(int i) => Matrix4x4.Identity;
        public void Step(float dt) { }
        public void Dispose()
        {
            DisposeCount++;
            HandleReleased = true;
            disposeOrder.Add(id);
            if (DisposeException is not null) throw DisposeException;
        }
    }

    private sealed class FaultyCoupledBackend(List<int> disposeOrder) : ICharacterPhysicsBackend, ICharacterSoftBodyProvider
    {
        public Exception? BackendDisposeException { get; set; }
        public Exception?[] BindingDisposeExceptions { get; set; } = [];
        public List<FaultySoftBinding> Bindings { get; } = [];
        public int DisposeCount { get; private set; }
        public bool HandleReleased { get; private set; }
        public string Name => "faulty-coupled";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition d, ReadOnlySpan<Matrix4x4> w) { }
        public void ResetBody(int i, Matrix4x4 w) { }
        public void SetKinematicTarget(int i, Matrix4x4 w, float dt) { }
        public Matrix4x4 GetBodyWorldTransform(int i) => Matrix4x4.Identity;
        public void Step(float dt) { }

        public ICharacterSoftBodyBinding CreateSoftBodyBinding(IReadOnlyList<int> rigidSlots)
        {
            int index = Bindings.Count;
            var error = index < BindingDisposeExceptions.Length ? BindingDisposeExceptions[index] : null;
            var binding = new FaultySoftBinding(index, disposeOrder, error);
            Bindings.Add(binding);
            return binding;
        }

        public void Dispose()
        {
            DisposeCount++;
            HandleReleased = true;
            disposeOrder.Add(99);
            if (BackendDisposeException is not null) throw BackendDisposeException;
        }
    }

    private sealed class FaultySoftBinding(int id, List<int> disposeOrder, Exception? disposeException) : ICharacterSoftBodyBinding
    {
        public int DisposeCount { get; private set; }
        public bool HandleReleased { get; private set; }
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, ReadOnlySpan<Vector3> worldSkinnedPositions) { }
        public void SetTargets(ReadOnlySpan<Vector3> worldSkinnedPositions) { }
        public IReadOnlyList<SoftBodySample> Sample() => [];
        public void SetFrozen(bool frozen) { }
        public void Rebase(Matrix4x4 worldDelta) { }
        public void Dispose()
        {
            DisposeCount++;
            HandleReleased = true;
            disposeOrder.Add(id);
            if (disposeException is not null) throw disposeException;
        }
    }

    private sealed class ProbeSoftBackend : ISoftBodyBackend
    {
        private SoftBodyDefinition[] definitions = [];
        private Vector3[] targets = [];
        public Exception? DisposeException { get; set; }
        public Action? OnDispose { get; set; }
        public int DisposeCount { get; private set; }
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(IReadOnlyList<SoftBodyDefinition> value, IReadOnlyList<PhysicsBodyDefinition> colliders) => definitions = value.ToArray();
        public void Reset(ReadOnlySpan<Vector3> positions, ReadOnlySpan<Matrix4x4> rigids) => targets = positions.ToArray();
        public void Step(float seconds, ReadOnlySpan<Vector3> positions, ReadOnlySpan<Matrix4x4> rigids) => targets = positions.ToArray();
        public IReadOnlyList<SoftBodySample> Sample() => definitions.Select(definition => new SoftBodySample(
            definition.VertexIndices.ToArray(),
            definition.VertexIndices.Select(index => targets[index]).ToArray(),
            new Vector3[definition.VertexIndices.Count])).ToArray();
        public void SetGravity(Vector3 gravity) { }
        public void Dispose()
        {
            DisposeCount++;
            OnDispose?.Invoke();
            if (DisposeException is not null) throw DisposeException;
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
}
