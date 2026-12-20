// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats.Gltf;
using Yukiori.Formats.Vrm;

namespace Yukiori.Formats.Interchange;

/// <summary>In-memory candidate only. Inspect losses before writing with <see cref="VmdWriter"/>.</summary>
public sealed record GltfMotionConversionResult(VmdMotion Motion, ConversionDiagnosticReport Diagnostics);

/// <summary>Transfers linear glTF humanoid rotations and hips translation to MMD bone keys.</summary>
public static class GltfMotionRetargeter
{
    public const string SourcePayloadId = "gltf.source";
    private const int FramesPerSecond = 30;

    /// <summary>
    /// Reads one clip from self-contained glTF/GLB. VRM humanoid assignments take precedence over node names.
    /// Supply the source anatomical and accumulated node rest frames, MMD bind pose and native hips heights.
    /// Hips translation requires a root node. Rotation tracks require ancestors with positive uniform
    /// scale and no shear or reflection. Partial skeletons are allowed. Unmatched tracks are
    /// reported and never redirected to another bone. Keep the report to recover the original file.
    /// </summary>
    public static GltfMotionConversionResult ConvertToVmd(
        ReadOnlyMemory<byte> source, int animationIndex, IReadOnlyList<SkeletonBoneEntry> targetBones,
        SkeletonBindPose sourceBind, SkeletonBindPose targetBind, float sourceHipsHeight, float targetHipsHeight)
    {
        ArgumentNullException.ThrowIfNull(sourceBind);
        ArgumentNullException.ThrowIfNull(targetBind);
        var document = GltfReader.Read(source);
        if ((uint)animationIndex >= (uint)document.Animations.Count)
            throw new ArgumentOutOfRangeException(nameof(animationIndex));
        if (document.Buffers.Any(b => b.Data is null))
            throw new InvalidDataException("Motion conversion requires embedded buffers.");

        var clip = document.Animations[animationIndex];
        var plan = MapBones(document, targetBones, out var targetMap, out var axes);
        var report = new ConversionDiagnosticCollector();
        var tracks = ReadTracks(document, clip, plan, report);
        if (tracks.Count == 0)
            throw new InvalidDataException("No supported motion channel maps to a target bone.");

        var keys = new List<VmdBoneKeyframe>();
        var targetNames = targetBones.ToDictionary(b => b.Index, b => b.Name);
        foreach (var pair in plan.Pairs)
        {
            var name = targetNames[pair.TargetBoneIndex];
            if (string.IsNullOrWhiteSpace(name) || targetMap.Diagnostics.Any(d =>
                d.Kind == RetargetDiagnosticKind.DuplicateBoneName && d.InvolvedBoneIndices.Contains(pair.TargetBoneIndex)))
                throw new InvalidDataException($"Missing or duplicate MMD track name for {pair.BoneId}.");

            tracks.TryGetValue((pair.SourceBoneIndex, "rotation"), out var rotation);
            tracks.TryGetValue((pair.SourceBoneIndex, "translation"), out var translation);
            AppendKeys(pair.BoneId, name, document.Nodes[pair.SourceBoneIndex], rotation, translation);
        }

        var metadata = new ConversionSourceMetadata("glTF", "motion", document.Asset.Version,
            sourceByteLength: source.Length, proprietaryExtensions: [ProprietaryExtensionPayload.FromBytes(SourcePayloadId, source.Span)]);
        return new(new VmdMotion { BoneKeyframes = keys.AsReadOnly() },
            report.Build(string.IsNullOrWhiteSpace(clip.Name) ? $"Animation {animationIndex}" : clip.Name, "glTF", "VMD", metadata));

        void AppendKeys(HumanoidBoneId id, string name, GltfNode node, Track? rotation, Track? translation)
        {
            Quaternion rest = node.Rotation is { } q
                ? CoordinateSystemTransform.NormalizeFiniteQuaternion(new(q[0], q[1], q[2], q[3]), nameof(node.Rotation))
                : Quaternion.Identity;
            Vector3 origin = node.Translation is { } t ? new(t[0], t[1], t[2]) : Vector3.Zero;
            // glTF clamps each channel to its first value before the first key. Supply that pose
            // explicitly so a VMD reader cannot interpolate from an implicit rest key at frame zero.
            var frames = new SortedSet<uint> { 0 };
            if (rotation != null) frames.UnionWith(rotation.Frames);
            if (translation != null) frames.UnionWith(translation.Frames);

            foreach (uint frame in frames)
            {
                Quaternion delta = rotation is null ? Quaternion.Identity
                    : Quaternion.Conjugate(rest) * rotation.SampleRotation(frame);
                Quaternion adjusted = BindPoseNormalizer.RetargetBone(id, delta, sourceBind, targetBind, axes);
                if (rotation is null && translation is null && adjusted.X == 0 && adjusted.Y == 0 && adjusted.Z == 0)
                    continue;
                var offset = translation is null ? Vector3.Zero : BindPoseNormalizer.RetargetRootTranslation(
                    translation.SampleTranslation(frame) - origin, sourceHipsHeight, targetHipsHeight, axes);
                if (keys.Count >= VmdWriter.MaxElementCount)
                    throw new InvalidDataException("Retargeted motion exceeds the VMD bone key budget.");
                keys.Add(new VmdBoneKeyframe { BoneName = name, Frame = frame, Translation = offset, Rotation = adjusted });
            }
        }
    }

    private static HumanoidRetargetPlan MapBones(
        GltfDocument document, IReadOnlyList<SkeletonBoneEntry> targetBones,
        out HumanoidSkeletonMapResult targetMap, out CoordinateSystemTransform axes)
    {
        var map = HumanoidBoneRetargetMap.Default;
        targetMap = map.MapMmdSkeleton(targetBones);
        VrmMetadataReader.TryRead(document, out var vrm);
        bool legacy = vrm?.SpecVersion == VrmSpecVersion.Vrm0;
        axes = legacy ? CoordinateSystemTransform.Vrm0ToMmdDefault : CoordinateSystemTransform.GltfToMmdDefault;
        var nodes = vrm is null
            ? document.Nodes.Select((n, i) => new SkeletonBoneEntry(i, n.Name ?? "")).ToArray()
            : vrm.Humanoid?.HumanBones.Values.Select(b => new SkeletonBoneEntry(b.NodeIndex, b.BoneName)).ToArray()
                ?? throw new InvalidDataException("Missing VRM humanoid assignments.");
        var sourceMap = map.MapVrmSkeleton(nodes, legacy ? HumanoidNamingStandard.Vrm0 : HumanoidNamingStandard.Vrm1);
        var plan = HumanoidBoneRetargetMap.BuildRetargetPlan(sourceMap, targetMap);
        if (plan.Diagnostics.Any(d => d.Kind is RetargetDiagnosticKind.AmbiguousBoneMatch
            or RetargetDiagnosticKind.ContradictoryBoneNames or RetargetDiagnosticKind.DuplicateBoneIndex))
            throw new InvalidDataException("Ambiguous humanoid mapping. Resolve bone identities before conversion.");
        return plan;
    }

    private static Dictionary<(int Node, string Path), Track> ReadTracks(
        GltfDocument document, GltfAnimation clip, HumanoidRetargetPlan plan, ConversionDiagnosticCollector report)
    {
        // GltfReader already verified that every node has at most one parent and there are no cycles.
        var parents = new int[document.Nodes.Count];
        Array.Fill(parents, -1);
        for (int i = 0; i < document.Nodes.Count; i++)
            foreach (int child in document.Nodes[i].Children)
                parents[child] = i;

        var pairs = plan.Pairs.ToDictionary(p => p.SourceBoneIndex);
        var tracks = new Dictionary<(int, string), Track>();
        int total = 0;
        for (int i = 0; i < clip.Channels.Count; i++)
        {
            var channel = clip.Channels[i];
            var sampler = clip.Samplers[channel.Sampler];
            string path = channel.Target.Path;
            string target = $"Channels[{i}].{path}";
            if (channel.Target.Node is not int node || !pairs.TryGetValue(node, out var pair) ||
                !(path == "rotation" || (path == "translation" && pair.BoneId == HumanoidBoneId.Hips)) ||
                sampler.Interpolation is not (null or "LINEAR"))
            {
                report.Add(ConversionFidelity.Lost,
                    path == "weights" ? ConversionDiagnosticCategory.Morph : ConversionDiagnosticCategory.SkeletonAndIk,
                    ConversionDiagnosticCodes.MotionChannelLost, target,
                    $"No supported mapped track for node {channel.Target.Node}, path {path}, interpolation {sampler.Interpolation ?? "LINEAR"}.",
                    recoverableFromSourceMetadata: true);
                continue;
            }

            if (path == "translation" && parents[node] >= 0)
                throw new InvalidDataException("Hips translation requires a root node.");
            if (document.Nodes[node].Matrix != null)
                throw new InvalidDataException($"Animated node {node} must use TRS.");
            if (path == "rotation")
            {
                for (int ancestor = parents[node]; ancestor >= 0; ancestor = parents[ancestor])
                    if (!SupportsChildRotation(document.Nodes[ancestor]))
                        throw new InvalidDataException(
                            $"{target} cannot be retargeted to VMD. Expected uniform positive scale and no shear or reflection at nodes[{ancestor}].");
            }
            var input = document.Accessors[sampler.Input];
            var output = document.Accessors[sampler.Output];
            string type = path == "rotation" ? GltfConstants.AccessorTypeVec4 : GltfConstants.AccessorTypeVec3;
            if (input.Type != GltfConstants.AccessorTypeScalar || input.ComponentType != GltfComponentType.Float ||
                output.Type != type || output.ComponentType != GltfComponentType.Float || input.Count != output.Count)
                throw new InvalidDataException($"Invalid {target} sampler shape.");
            if (input.Count > VmdWriter.MaxElementCount - total)
                throw new InvalidDataException("Motion input exceeds the VMD bone key budget.");
            total += input.Count;

            var frames = ReadFrames(document.ReadAccessorAsFloatArray(sampler.Input), report, target);
            var values = document.ReadAccessorAsFloatArray(sampler.Output);
            if (!tracks.TryAdd((node, path), new Track(frames, values)))
                throw new InvalidDataException($"Multiple channels drive node {node} path {path}.");
        }
        return tracks;
    }

    private static bool SupportsChildRotation(GltfNode node)
    {
        if (node.Matrix is not { } m)
            return node.Scale is not { } s || (s[0] > 0 && s[0] == s[1] && s[0] == s[2]);

        // glTF stores columns. A scaled rotation has orthogonal, equal-length axes and positive
        // orientation. Compare relative to squared axis length to allow float matrix roundoff.
        if (m[3] != 0 || m[7] != 0 || m[11] != 0 || m[15] != 1) return false;
        var x = new Vector3(m[0], m[1], m[2]);
        var y = new Vector3(m[4], m[5], m[6]);
        var z = new Vector3(m[8], m[9], m[10]);
        // Rescale all columns together before squaring so tiny or large uniform scales stay valid.
        float magnitude = MathF.Max(MathF.Abs(x.X), MathF.Max(MathF.Abs(x.Y), MathF.Abs(x.Z)));
        if (magnitude == 0) return false;
        x /= magnitude;
        y /= magnitude;
        z /= magnitude;
        float squared = x.LengthSquared();
        const float relativeTolerance = 1e-6f;
        float tolerance = squared * relativeTolerance;
        return MathF.Abs(y.LengthSquared() - squared) <= tolerance
            && MathF.Abs(z.LengthSquared() - squared) <= tolerance
            && MathF.Abs(Vector3.Dot(x, y)) <= tolerance
            && MathF.Abs(Vector3.Dot(y, z)) <= tolerance
            && MathF.Abs(Vector3.Dot(z, x)) <= tolerance
            && Vector3.Dot(Vector3.Cross(x, y), z) > 0;
    }

    private static uint[] ReadFrames(float[] times, ConversionDiagnosticCollector report, string target)
    {
        var frames = new uint[times.Length];
        int shifted = 0;
        for (int i = 0; i < times.Length; i++)
        {
            double frame = Math.Round((double)times[i] * FramesPerSecond, MidpointRounding.AwayFromZero);
            if (!float.IsFinite(times[i]) || times[i] < 0 || frame > uint.MaxValue ||
                (i > 0 && frame <= frames[i - 1]))
                throw new InvalidDataException($"Invalid or colliding VMD time at {target} key {i}.");
            frames[i] = (uint)frame;
            if ((float)(frame / FramesPerSecond) != times[i]) shifted++;
        }
        if (shifted > 0)
            report.Add(ConversionFidelity.Approximated, ConversionDiagnosticCategory.SkeletonAndIk,
                ConversionDiagnosticCodes.MotionTimeRounded, target,
                "Rounded key times to the nearest VMD frame.", shifted, recoverableFromSourceMetadata: true);
        return frames;
    }

    // VMD combines translation and rotation on each bone key. Evaluate the other component
    // on the union of the two frame grids, holding the nearest endpoint outside each track.
    private sealed record Track(uint[] Frames, float[] Values)
    {
        public Quaternion SampleRotation(uint frame)
        {
            var (a, b, t) = Segment(frame);
            return a == b ? Read(a) : Quaternion.Slerp(Read(a), Read(b), t);

            Quaternion Read(int i) => CoordinateSystemTransform.NormalizeFiniteQuaternion(
                new(Values[i * 4], Values[i * 4 + 1], Values[i * 4 + 2], Values[i * 4 + 3]), "rotation");
        }

        public Vector3 SampleTranslation(uint frame)
        {
            var (a, b, t) = Segment(frame);
            return a == b ? Read(a) : Vector3.Lerp(Read(a), Read(b), t);

            Vector3 Read(int i) => new(Values[i * 3], Values[i * 3 + 1], Values[i * 3 + 2]);
        }

        private (int A, int B, float Amount) Segment(uint frame)
        {
            int i = Array.BinarySearch(Frames, frame);
            if (i >= 0) return (i, i, 0);
            int next = ~i;
            if (next == 0) return (0, 0, 0);
            int last = Frames.Length - 1;
            if (next > last) return (last, last, 0);
            int prev = next - 1;
            return (prev, next, (frame - Frames[prev]) / (float)(Frames[next] - Frames[prev]));
        }
    }
}
