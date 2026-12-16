// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Mda.App;
using Yukiori.Application;
using Yukiori.Physics.Bepu;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ZeroBulletProjectTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void NewAndReopenedHostDefaultUseManagedOwnersThroughSeeks(bool cloth, bool coupled, bool shared)
        => ZeroBulletIsolationTests.ObserveManagedRun(() => VerifyProject(cloth, coupled, shared));

    private static void VerifyProject(bool cloth, bool coupled, bool shared)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("mda-managed-project-");
        try
        {
            using var source = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(folder.FullName, "save-cache") };
            ZeroBulletProjectFixture.Populate(source, folder.FullName, cloth, coupled, shared);
            string pma = Path.Combine(folder.FullName, "project.pma");
            source.Save(pma, token);

            int independentOwners = 0, sharedOwners = 0, standaloneClothOwners = 0;
            var product = EditorProjectWorkspace.CreatePhysicsProvider();
            var observed = new ProjectSettingsBackendProvider(
                (settings, item) =>
                {
                    ++independentOwners;
                    return Assert.IsType<MmdBepuPhysicsBackend>(product.CreateIndependent(settings, item));
                },
                settings =>
                {
                    ++sharedOwners;
                    return Assert.IsType<MmdBepuPhysicsBackend>(product.CreateShared(settings));
                },
                (settings, item) =>
                {
                    ++standaloneClothOwners;
                    return Assert.IsType<MmdBepuSoftBodyBackend>(product.CreateSoftBody(settings, item));
                }, product.PoseInitializationSubsteps);
            using var reopened = new EditorProjectWorkspace
            {
                PackageCacheDirectory = Path.Combine(folder.FullName, "open-cache"), PhysicsProviderFactory = () => observed
            };
            reopened.Open(pma, token);
            var saved = source.Session!;
            var loaded = reopened.Session!;
            Assert.Equal(ProjectPhysicsBackend.HostDefault, loaded.Settings.Physics.Backend);
            Assert.Equal(ProjectPhysicsBackend.BepuMmd, loaded.Settings.Physics.EffectiveBackend);
            Assert.Equal(saved.Settings.Physics, loaded.Settings.Physics);
            Assert.Equal(shared ? 2 : 1, loaded.Actors.Count);
            Assert.All(loaded.Actors, actor => Assert.True(actor.PhysicsEnabled));
            Assert.Equal(shared, sharedOwners > 0);
            Assert.Equal(!shared, independentOwners > 0);
            Assert.Equal(cloth && !coupled, standaloneClothOwners > 0);
            foreach (bool enabled in new[] { false, true })
            {
                reopened.Edit(edit =>
                {
                    for (int i = 0; i < edit.Motions.Count; i++)
                        edit.Motions[i] = edit.Motions[i] with { PhysicsEnabled = enabled };
                });
                loaded.Advance(1d / 30, token);
                Assert.All(loaded.Actors, actor => Assert.Equal(enabled, actor.PhysicsEnabled));
            }
            var requests = loaded.Actors.Select(actor => new SceneObjectRenderRequest(actor.ObjectId, boneIndices: [0, 1])).ToArray();
            foreach (int frame in new[] { 7, 2, 13, 7 })
            {
                saved.Seek(frame, token);
                loaded.Seek(frame, token);
                for (int tick = 0; tick < 4; tick++)
                {
                    saved.Advance(1d / 60, token);
                    loaded.Advance(1d / 60, token);
                    Assert.Equal(saved.CurrentFrame, loaded.CurrentFrame);
                    var before = saved.CaptureRenderSnapshot(requests);
                    var after = loaded.CaptureRenderSnapshot(requests);
                    foreach (var actor in loaded.Actors)
                        Assert.Equal(before.SceneInputs[actor.ObjectId].BoneWorldMatrices[1],
                            after.SceneInputs[actor.ObjectId].BoneWorldMatrices[1]);
                    var vertices = saved.Frame.Surface.Snapshot.Vertices;
                    var restored = loaded.Frame.Surface.Snapshot.Vertices;
                    Assert.Equal(vertices.Length, restored.Length);
                    for (int i = 0; i < vertices.Length; i++)
                        Assert.Equal(vertices[i].Position, restored[i].Position);
                }
            }
        }
        finally { folder.Delete(recursive: true); }
    }
}
