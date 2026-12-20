// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Runtime;
using static SeekCpu;

internal static class Open
{
    private const uint ExpectedFirstYBits = 0xC2D2E001u;
    private const uint ExpectedAdvanceYBits = 0xC2E23001u;

    private static readonly ProjectSettings Settings = new()
    {
        Physics = new()
        {
            Backend = ProjectPhysicsBackend.BepuMmd,
            SharedWorld = true,
            GroundEnabled = false,
            GravityY = -225
        }
    };

    private static bool IsUnder(string candidate, string directory)
    {
        string prefix = Path.GetFullPath(directory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return Path.GetFullPath(candidate).StartsWith(prefix, comparison);
    }

    private static string CreateIsolatedRoot()
    {
        string? cacheRoot = Environment.GetEnvironmentVariable("ModernCacheRoot");
        if (string.IsNullOrWhiteSpace(cacheRoot) || !Path.IsPathFullyQualified(cacheRoot))
            throw new InvalidOperationException("Set ModernCacheRoot to an absolute, dedicated build cache.");
        string seekCpuDir = Path.Combine(Path.GetFullPath(cacheRoot), "seek-cpu");
        string root = Path.Combine(seekCpuDir, "tmp-open-" + Guid.NewGuid().ToString("N"));
        Require(IsUnder(root, seekCpuDir), "Isolated temp root");
        Directory.CreateDirectory(root);
        return root;
    }

    private static object CheckFrame(string stage, OriginalFrameScene scene, Matrix4x4 bone, int steps, uint expectedBits)
    {
        float height = Height(steps);
        uint bits = BitConverter.SingleToUInt32Bits(height);
        Require(bits == expectedBits, $"{stage} expected bits={expectedBits:X8}, actual={bits:X8}");
        Require(bone == Matrix4x4.CreateTranslation(0, height, 0), $"{stage} bone={bone.Translation}");
        float offset = height - 8f;
        var vertices = scene.Surface.Snapshot.Vertices.ToArray();
        Require(vertices.Length == 3 &&
                vertices[0] == BallVertex(0, 8, offset) &&
                vertices[1] == BallVertex(1, 8, offset) &&
                vertices[2] == BallVertex(0, 9, offset), stage + " vertices");
        Require(scene.Surface.Snapshot.Vertices.SequenceEqual(vertices), stage + " repeat read");
        return new
        {
            steps,
            boneY = HexBits(bone.M42),
            vertexY = vertices.Select(v => HexBits(v.Position.Y)).ToArray()
        };
    }

    private static object LoadAndVerify(string pmaPath, string loadCache, Guid expectedActorId, bool tracked)
    {
        string route = tracked ? "tracked" : "direct";
        var owners = tracked ? new List<Observed>() : null;
        IProjectPhysicsBackendProvider provider = tracked
            ? new ProjectSettingsBackendProvider(
                (_, _) => throw new InvalidOperationException("Independent backend unexpected"),
                physics =>
                {
                    Require(physics == Settings.Physics, "Unexpected physics settings on open");
                    var real = (MmdBepuPhysicsBackend)ProjectPhysicsRuntime.CreateRigid(physics);
                    var observed = new Observed(real);
                    owners!.Add(observed);
                    return observed;
                },
                poseInitializationSubsteps: Warm)
            : ProjectPhysicsRuntime.CreateProjectProvider(Warm);

        int modelLoads = 0;
        SceneAnimationModelAsset LoadModel(string extractedPath, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Require(IsUnder(extractedPath, loadCache), route + " extracted model path escaped cache");
            modelLoads++;
            using var stream = File.OpenRead(extractedPath);
            var pmx = PmxReader.Read(stream);
            var rest = PmxCharacterLoader.PrepareRestPose(pmx);
            return new(pmx, new OriginalFrameScene(rest.Surface, rest.Outline,
                new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1)));
        }

        string extractedDir;
        SceneProjectSession session;
        OriginalFrameScene firstScene;
        Matrix4x4 firstBone;
        object firstSummary;
        object advanceSummary;
        using (var loaded = PmaProjectStore.Load(pmaPath, loadCache, LoadModel, provider))
        {
            extractedDir = loaded.CacheDirectory;
            session = loaded.Session;
            Require(loaded.Format == PmaProjectStore.Format && loaded.ProjectId != Guid.Empty &&
                    loaded.UpgradeSource is null && loaded.Models.Count == 1 &&
                    loaded.Diagnostics.Count == 0 && modelLoads == 1 &&
                    IsUnder(extractedDir, loadCache), route + " loaded metadata");
            Require(session.CurrentFrame == 0 && session.Settings.Physics == Settings.Physics &&
                    session.Objects.Count == 1 && session.Actors.Count == 1 &&
                    !session.CanUndo && !session.CanRedo, route + " session state");
            var actor = session.Actors.Single();
            Require(actor.ObjectId == expectedActorId && actor.HasMotion && actor.Visible &&
                    actor.SupportsPhysics && actor.PhysicsEnabled && actor.LocalFrame == 0,
                    route + " actor state");

            firstScene = session.Frame;
            var firstSnap = session.CaptureRenderSnapshot([new(actor.ObjectId, [0])]);
            Require(firstSnap.SourceFrame == 0 && ReferenceEquals(firstSnap.Scene, firstScene),
                    route + " first snapshot");
            firstBone = firstSnap.SceneInputs[actor.ObjectId].BoneWorldMatrices[0];
            firstSummary = CheckFrame(route + " first", firstScene, firstBone, Warm, ExpectedFirstYBits);

            if (owners != null)
            {
                Require(owners.Count == 1 &&
                        owners[0].Calls == new Observed.Counts(1, 1, 0, Warm, 0) &&
                        owners[0].Body == firstBone, route + " init calls");
            }

            var nextScene = session.Advance(1d / 30);
            Require(!ReferenceEquals(firstScene, nextScene) && session.CurrentFrame == 1,
                    route + " advance publication");
            var nextSnap = session.CaptureRenderSnapshot([new(actor.ObjectId, [0])]);
            Require(nextSnap.SourceFrame == 1 && ReferenceEquals(nextSnap.Scene, nextScene),
                    route + " advance snapshot");
            var nextBone = nextSnap.SceneInputs[actor.ObjectId].BoneWorldMatrices[0];
            advanceSummary = CheckFrame(route + " advance", nextScene, nextBone, Warm + 4, ExpectedAdvanceYBits);

            if (owners != null)
            {
                Require(owners.Count == 1 &&
                        owners[0].Calls == new Observed.Counts(1, 1, 0, Warm + 4, 0) &&
                        owners[0].Body == nextBone, route + " advance calls");
            }

            // First-frame snapshot must remain intact after advancing.
            _ = CheckFrame(route + " retained first", firstScene, firstBone, Warm, ExpectedFirstYBits);
        }

        Require(!Directory.Exists(extractedDir), route + " extracted cache cleanup");
        Require(session.CleanupDiagnostics.Count == 0, route + " cleanup diagnostics");
        RequireClosed(() => _ = session.Frame, route + " session frame");
        _ = CheckFrame(route + " post-close first", firstScene, firstBone, Warm, ExpectedFirstYBits);
        if (owners != null)
        {
            foreach (var owner in owners) owner.CheckReleased();
            Require(owners.Single().Calls == new Observed.Counts(1, 1, 0, Warm + 4, 1), route + " release calls");
        }

        return new
        {
            route,
            modelLoads,
            first = firstSummary,
            advance = advanceSummary,
            calls = owners?.Single().Calls
        };
    }

    public static object Check()
    {
        Require(Height(Warm) != Ideal, "Lost binary32 rounding check");
        var model = Ball.Create();
        var motion = new VmdMotion
        {
            ModelName = model.Name,
            BoneKeyframes = new uint[] { 0, 15, 16, 90 }
                .Select(f => new VmdBoneKeyframe { BoneName = "root", Frame = f, Translation = new(f, 0, 0) })
                .ToArray()
        };
        byte[] pmxBytes = PmxWriter.ToBytes(model);
        byte[] vmdBytes = VmdWriter.ToBytes(motion);

        string root = CreateIsolatedRoot();
        string pmaFormat;
        long pmaBytes;
        string pmaSha256;
        object direct;
        object tracked;
        bool completed = false;
        try
        {
            string srcDir = Path.Combine(root, "src");
            string saveCache = Path.Combine(root, "save-cache");
            string loadCache = Path.Combine(root, "load-cache");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(saveCache);
            Directory.CreateDirectory(loadCache);

            string sourcePmx = Path.Combine(srcDir, "ball.pmx");
            File.WriteAllBytes(sourcePmx, pmxBytes);
            string pmaPath = Path.Combine(root, "project.pma");

            var rest = PmxCharacterLoader.PrepareRestPose(model);
            var layout = new SceneCompositionEditor();
            var item = layout.Add("ball", sourcePmx, ModelRole.Character,
                new OriginalFrameScene(rest.Surface, rest.Outline,
                    new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1)));
            var motionAsset = SceneMotionAsset.FromBytes(vmdBytes, "ball.vmd");
            var track = new SceneActorMotion(item.Id, model, motionAsset.Motion, Asset: motionAsset);

            var sourceSession = new SceneProjectSession(layout, new(), [track],
                ProjectPhysicsRuntime.CreateProjectProvider(Warm), Settings, initialFrame: 0);
            using (sourceSession)
            {
                PmaProjectStore.Save(pmaPath, sourceSession, new PmaSaveOptions { CacheDirectory = saveCache });
            }
            Require(sourceSession.CleanupDiagnostics.Count == 0, "Source session cleanup");
            RequireClosed(() => _ = sourceSession.Frame, "Source session frame");
            Require(Directory.GetFileSystemEntries(saveCache).Length == 0, "PMA save stage left files behind");

            byte[] archiveBytes = File.ReadAllBytes(pmaPath);
            pmaBytes = archiveBytes.LongLength;
            pmaSha256 = Convert.ToHexString(SHA256.HashData(archiveBytes));

            pmaFormat = PmaProjectStore.InspectPackageFormat(pmaPath);
            Require(pmaFormat == PmaProjectStore.Format, "Unexpected PMA package format");

            direct = LoadAndVerify(pmaPath, loadCache, item.Id, tracked: false);
            tracked = LoadAndVerify(pmaPath, loadCache, item.Id, tracked: true);
            Require(Directory.GetFileSystemEntries(loadCache).Length == 0, "PMA load cache left files behind");
            completed = true;
        }
        finally
        {
            if (Directory.Exists(root))
            {
                if (completed)
                {
                    Directory.Delete(root, recursive: true);
                }
                else
                {
                    try { Directory.Delete(root, recursive: true); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        Require(!Directory.Exists(root), "Isolated temp root was not removed");
        return new
        {
            mode = "open",
            format = pmaFormat,
            warmSteps = Warm,
            model = Convert.ToHexString(SHA256.HashData(pmxBytes)),
            motion = Convert.ToHexString(SHA256.HashData(vmdBytes)),
            pmaBytes,
            pmaSha256,
            isolatedCache = true,
            tempCleaned = !Directory.Exists(root),
            direct,
            tracked
        };
    }
}
