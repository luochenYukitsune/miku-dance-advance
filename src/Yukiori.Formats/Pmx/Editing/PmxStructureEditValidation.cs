// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text;

namespace Yukiori.Formats.Pmx.Editing;

internal static class PmxStructureEditValidation
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static int ComputeMinimumSignedIndexSize(int count)
    {
        if (count <= sbyte.MaxValue + 1)
            return 1;
        if (count <= short.MaxValue + 1)
            return 2;
        return 4;
    }

    public static PmxHeader WidenHeaderIndexSizes(
        PmxHeader header,
        int? boneCount = null,
        int? morphCount = null,
        int? rigidBodyCount = null)
    {
        int boneWidth = boneCount.HasValue
            ? Math.Max(header.BoneIndexSize, ComputeMinimumSignedIndexSize(boneCount.Value))
            : header.BoneIndexSize;
        int morphWidth = morphCount.HasValue
            ? Math.Max(header.MorphIndexSize, ComputeMinimumSignedIndexSize(morphCount.Value))
            : header.MorphIndexSize;
        int rigidBodyWidth = rigidBodyCount.HasValue
            ? Math.Max(header.RigidBodyIndexSize, ComputeMinimumSignedIndexSize(rigidBodyCount.Value))
            : header.RigidBodyIndexSize;

        return new PmxHeader
        {
            Version = header.Version,
            HeaderDataSize = header.HeaderDataSize,
            TextEncoding = header.TextEncoding,
            AdditionalUvCount = header.AdditionalUvCount,
            VertexIndexSize = header.VertexIndexSize,
            TextureIndexSize = header.TextureIndexSize,
            MaterialIndexSize = header.MaterialIndexSize,
            BoneIndexSize = boneWidth,
            MorphIndexSize = morphWidth,
            RigidBodyIndexSize = rigidBodyWidth,
        };
    }

    public static void RequireValidText(string? value, string field, bool requireNonWhitespace = false)
    {
        if (value is null)
            throw new ArgumentException($"{field} must not be null.", field);
        if (requireNonWhitespace && string.IsNullOrWhiteSpace(value))
            throw new ArgumentException($"{field} must not be empty or whitespace.", field);
        if (value.Contains('\0'))
            throw new ArgumentException($"{field} must not contain NUL characters.", field);

        try
        {
            _ = StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException ex)
        {
            throw new ArgumentException($"{field} contains invalid Unicode scalar values.", field, ex);
        }
    }

    public static void RequireFinite(float value, string field)
    {
        if (!float.IsFinite(value))
            throw new ArgumentException($"{field} must be finite (got {value}).", field);
    }

    public static void RequireNonNegativeFinite(float value, string field)
    {
        if (!float.IsFinite(value) || value < 0f)
            throw new ArgumentException($"{field} must be finite and non-negative (got {value}).", field);
    }

    public static void RequirePositiveFinite(float value, string field)
    {
        if (!float.IsFinite(value) || value <= 0f)
            throw new ArgumentException($"{field} must be finite and positive (got {value}).", field);
    }

    public static bool IsFinite(Vector3 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    public static bool IsFinite(Vector4 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);

    public static bool IsFinite(Quaternion value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);

    public static void RequireFinite(Vector3 value, string field)
    {
        if (!IsFinite(value))
            throw new ArgumentException($"{field} must contain only finite components (got {value}).", field);
    }

    public static void RequireFinite(Vector4 value, string field)
    {
        if (!IsFinite(value))
            throw new ArgumentException($"{field} must contain only finite components (got {value}).", field);
    }

    public static void RequireFinite(Quaternion value, string field)
    {
        if (!IsFinite(value))
            throw new ArgumentException($"{field} must contain only finite components (got {value}).", field);
    }

    public static void RequireNonNegativeFinite(Vector3 value, string field)
    {
        RequireFinite(value, field);
        if (value.X < 0f || value.Y < 0f || value.Z < 0f)
            throw new ArgumentException($"{field} components must be non-negative (got {value}).", field);
    }

    public static void RequireRangeBounds(Vector3 lower, Vector3 upper, string field)
    {
        RequireFinite(lower, field + ".lower");
        RequireFinite(upper, field + ".upper");
        if (lower.X > upper.X || lower.Y > upper.Y || lower.Z > upper.Z)
            throw new ArgumentException($"{field} lower limit {lower} must not exceed upper limit {upper}.", field);
    }

    public static void RequireIndexInRange(int index, int count, string field, bool allowNone = false)
    {
        int min = allowNone ? -1 : 0;
        if (index < min || index >= count)
            throw new ArgumentOutOfRangeException(field, index, $"{field} index {index} is outside [{min}, {count}).");
    }

    public static void RequireNoDirectedCycle(
        int nodeCount,
        Func<int, IEnumerable<int>> neighbors,
        string graphName,
        Func<int, bool>? shouldStartAt = null)
    {
        // 0 = unvisited, 1 = visiting (on current recursion stack), 2 = visited
        var state = new byte[nodeCount];
        var stack = new Stack<(int Node, IEnumerator<int> Enumerator)>();

        for (int start = 0; start < nodeCount; start++)
        {
            if (state[start] != 0 || (shouldStartAt is not null && !shouldStartAt(start)))
                continue;

            state[start] = 1;
            stack.Push((start, neighbors(start).GetEnumerator()));

            try
            {
                while (stack.Count > 0)
                {
                    var (current, enumerator) = stack.Peek();
                    if (!enumerator.MoveNext())
                    {
                        enumerator.Dispose();
                        stack.Pop();
                        state[current] = 2;
                        continue;
                    }

                    int next = enumerator.Current;
                    if (next < 0 || next >= nodeCount)
                        continue;

                    if (state[next] == 1)
                        throw new ArgumentException($"Cycle detected in {graphName} involving index {current} -> {next}.", graphName);

                    if (state[next] == 0)
                    {
                        state[next] = 1;
                        stack.Push((next, neighbors(next).GetEnumerator()));
                    }
                }
            }
            finally
            {
                while (stack.Count > 0)
                    stack.Pop().Enumerator.Dispose();
            }
        }
    }

    public static PmxModel CloneModel(
        PmxModel source,
        PmxHeader? header = null,
        IReadOnlyList<PmxVertex>? vertices = null,
        IReadOnlyList<PmxTriangle>? faces = null,
        IReadOnlyList<string>? textures = null,
        IReadOnlyList<PmxMaterial>? materials = null,
        IReadOnlyList<PmxBone>? bones = null,
        IReadOnlyList<PmxMorph>? morphs = null,
        IReadOnlyList<PmxDisplayFrame>? displayFrames = null,
        IReadOnlyList<PmxRigidBody>? rigidBodies = null,
        IReadOnlyList<PmxJoint>? joints = null,
        IReadOnlyList<PmxSoftBody>? softBodies = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new PmxModel
        {
            Header = CloneHeader(header ?? source.Header),
            Name = source.Name,
            EnglishName = source.EnglishName,
            Comment = source.Comment,
            EnglishComment = source.EnglishComment,
            Vertices = CloneVertices(vertices ?? source.Vertices),
            Faces = (faces ?? source.Faces).ToArray(),
            Textures = (textures ?? source.Textures).ToArray(),
            Materials = CloneMaterials(materials ?? source.Materials),
            Bones = CloneBones(bones ?? source.Bones),
            Morphs = CloneMorphs(morphs ?? source.Morphs),
            DisplayFrames = CloneDisplayFrames(displayFrames ?? source.DisplayFrames),
            RigidBodies = CloneRigidBodies(rigidBodies ?? source.RigidBodies),
            Joints = CloneJoints(joints ?? source.Joints),
            SoftBodies = CloneSoftBodies(softBodies ?? source.SoftBodies),
        };
    }

    public static PmxHeader CloneHeader(PmxHeader header) => new()
    {
        Version = header.Version,
        HeaderDataSize = header.HeaderDataSize,
        TextEncoding = header.TextEncoding,
        AdditionalUvCount = header.AdditionalUvCount,
        VertexIndexSize = header.VertexIndexSize,
        TextureIndexSize = header.TextureIndexSize,
        MaterialIndexSize = header.MaterialIndexSize,
        BoneIndexSize = header.BoneIndexSize,
        MorphIndexSize = header.MorphIndexSize,
        RigidBodyIndexSize = header.RigidBodyIndexSize,
    };

    public static PmxVertex CloneVertex(PmxVertex vertex) => new()
    {
        Position = vertex.Position,
        Normal = vertex.Normal,
        Uv = vertex.Uv,
        AdditionalUvs = vertex.AdditionalUvs.ToArray(),
        WeightType = vertex.WeightType,
        BoneIndices = vertex.BoneIndices.ToArray(),
        BoneWeights = vertex.BoneWeights.ToArray(),
        SdefC = vertex.SdefC,
        SdefR0 = vertex.SdefR0,
        SdefR1 = vertex.SdefR1,
        EdgeScale = vertex.EdgeScale,
    };

    public static PmxMaterial CloneMaterial(PmxMaterial material) => new()
    {
        Name = material.Name,
        EnglishName = material.EnglishName,
        Diffuse = material.Diffuse,
        Specular = material.Specular,
        SpecularPower = material.SpecularPower,
        Ambient = material.Ambient,
        DrawMode = material.DrawMode,
        EdgeColor = material.EdgeColor,
        EdgeSize = material.EdgeSize,
        TextureIndex = material.TextureIndex,
        SphereTextureIndex = material.SphereTextureIndex,
        SphereMode = material.SphereMode,
        ToonMode = material.ToonMode,
        ToonTextureIndex = material.ToonTextureIndex,
        Memo = material.Memo,
        FaceVertexCount = material.FaceVertexCount,
    };

    public static PmxBone CloneBone(PmxBone bone) => new()
    {
        Name = bone.Name,
        EnglishName = bone.EnglishName,
        Position = bone.Position,
        ParentIndex = bone.ParentIndex,
        DeformDepth = bone.DeformDepth,
        Flags = bone.Flags,
        PositionOffset = bone.PositionOffset,
        LinkBoneIndex = bone.LinkBoneIndex,
        AppendBoneIndex = bone.AppendBoneIndex,
        AppendWeight = bone.AppendWeight,
        FixedAxis = bone.FixedAxis,
        LocalXAxis = bone.LocalXAxis,
        LocalZAxis = bone.LocalZAxis,
        ExternalParentKey = bone.ExternalParentKey,
        IkTargetBoneIndex = bone.IkTargetBoneIndex,
        IkIterationCount = bone.IkIterationCount,
        IkLimit = bone.IkLimit,
        IkLinks = bone.IkLinks.Count == 0 ? Array.Empty<PmxIkLink>() : bone.IkLinks.ToArray(),
    };

    public static PmxMorph CloneMorph(PmxMorph morph) => new()
    {
        Name = morph.Name,
        EnglishName = morph.EnglishName,
        ControlPanel = morph.ControlPanel,
        Type = morph.Type,
        GroupOffsets = morph.GroupOffsets.Count == 0 ? Array.Empty<PmxMorph.GroupOffset>() : morph.GroupOffsets.ToArray(),
        PositionOffsets = morph.PositionOffsets.Count == 0 ? Array.Empty<PmxMorph.PositionOffset>() : morph.PositionOffsets.ToArray(),
        BoneOffsets = morph.BoneOffsets.Count == 0 ? Array.Empty<PmxMorph.BoneOffset>() : morph.BoneOffsets.ToArray(),
        UvOffsets = morph.UvOffsets.Count == 0 ? Array.Empty<PmxMorph.UvOffset>() : morph.UvOffsets.ToArray(),
        MaterialOffsets = morph.MaterialOffsets.Count == 0 ? Array.Empty<PmxMorph.MaterialOffset>() : morph.MaterialOffsets.ToArray(),
        FlipOffsets = morph.FlipOffsets.Count == 0 ? Array.Empty<PmxMorph.GroupOffset>() : morph.FlipOffsets.ToArray(),
        ImpulseOffsets = morph.ImpulseOffsets.Count == 0 ? Array.Empty<PmxMorph.ImpulseOffset>() : morph.ImpulseOffsets.ToArray(),
    };

    public static PmxDisplayFrame CloneDisplayFrame(PmxDisplayFrame frame) => new()
    {
        Name = frame.Name,
        EnglishName = frame.EnglishName,
        Type = frame.Type,
        Targets = frame.Targets.Count == 0 ? Array.Empty<PmxDisplayTarget>() : frame.Targets.ToArray(),
    };

    public static PmxRigidBody CloneRigidBody(PmxRigidBody rigidBody) => new()
    {
        Name = rigidBody.Name,
        EnglishName = rigidBody.EnglishName,
        BoneIndex = rigidBody.BoneIndex,
        Group = rigidBody.Group,
        CollisionGroup = rigidBody.CollisionGroup,
        Shape = rigidBody.Shape,
        ShapeSize = rigidBody.ShapeSize,
        Translation = rigidBody.Translation,
        Rotation = rigidBody.Rotation,
        Mass = rigidBody.Mass,
        TranslationDamping = rigidBody.TranslationDamping,
        RotationDamping = rigidBody.RotationDamping,
        Repulsion = rigidBody.Repulsion,
        Friction = rigidBody.Friction,
        Operation = rigidBody.Operation,
    };

    public static PmxJoint CloneJoint(PmxJoint joint) => new()
    {
        Name = joint.Name,
        EnglishName = joint.EnglishName,
        Type = joint.Type,
        RigidBodyAIndex = joint.RigidBodyAIndex,
        RigidBodyBIndex = joint.RigidBodyBIndex,
        Translation = joint.Translation,
        Rotation = joint.Rotation,
        TranslationLowerLimit = joint.TranslationLowerLimit,
        TranslationUpperLimit = joint.TranslationUpperLimit,
        RotationLowerLimit = joint.RotationLowerLimit,
        RotationUpperLimit = joint.RotationUpperLimit,
        SpringTranslationFactor = joint.SpringTranslationFactor,
        SpringRotationFactor = joint.SpringRotationFactor,
    };

    public static PmxSoftBody CloneSoftBody(PmxSoftBody softBody) => new()
    {
        Name = softBody.Name,
        EnglishName = softBody.EnglishName,
        Type = softBody.Type,
        MaterialIndex = softBody.MaterialIndex,
        Group = softBody.Group,
        CollisionGroup = softBody.CollisionGroup,
        Flags = softBody.Flags,
        BLinkLength = softBody.BLinkLength,
        ClusterCount = softBody.ClusterCount,
        TotalMass = softBody.TotalMass,
        CollisionMargin = softBody.CollisionMargin,
        AeroModel = softBody.AeroModel,
        Config = softBody.Config,
        ClusterConfig = softBody.ClusterConfig,
        Iterations = softBody.Iterations,
        MaterialConfig = softBody.MaterialConfig,
        Anchors = softBody.Anchors.Count == 0 ? Array.Empty<PmxSoftBodyAnchor>() : softBody.Anchors.ToArray(),
        PinVertexIndices = softBody.PinVertexIndices.Count == 0 ? Array.Empty<int>() : softBody.PinVertexIndices.ToArray(),
    };

    private static PmxVertex[] CloneVertices(IReadOnlyList<PmxVertex> source)
    {
        var result = new PmxVertex[source.Count];
        for (int i = 0; i < source.Count; i++) result[i] = CloneVertex(source[i]);
        return result;
    }

    private static PmxMaterial[] CloneMaterials(IReadOnlyList<PmxMaterial> source)
    {
        var result = new PmxMaterial[source.Count];
        for (int i = 0; i < source.Count; i++) result[i] = CloneMaterial(source[i]);
        return result;
    }

    private static PmxBone[] CloneBones(IReadOnlyList<PmxBone> source)
    {
        var result = new PmxBone[source.Count];
        for (int i = 0; i < source.Count; i++) result[i] = CloneBone(source[i]);
        return result;
    }

    private static PmxMorph[] CloneMorphs(IReadOnlyList<PmxMorph> source)
    {
        var result = new PmxMorph[source.Count];
        for (int i = 0; i < source.Count; i++) result[i] = CloneMorph(source[i]);
        return result;
    }

    private static PmxDisplayFrame[] CloneDisplayFrames(IReadOnlyList<PmxDisplayFrame> source)
    {
        var result = new PmxDisplayFrame[source.Count];
        for (int i = 0; i < source.Count; i++) result[i] = CloneDisplayFrame(source[i]);
        return result;
    }

    private static PmxRigidBody[] CloneRigidBodies(IReadOnlyList<PmxRigidBody> source)
    {
        var result = new PmxRigidBody[source.Count];
        for (int i = 0; i < source.Count; i++) result[i] = CloneRigidBody(source[i]);
        return result;
    }

    private static PmxJoint[] CloneJoints(IReadOnlyList<PmxJoint> source)
    {
        var result = new PmxJoint[source.Count];
        for (int i = 0; i < source.Count; i++) result[i] = CloneJoint(source[i]);
        return result;
    }

    private static PmxSoftBody[] CloneSoftBodies(IReadOnlyList<PmxSoftBody> source)
    {
        var result = new PmxSoftBody[source.Count];
        for (int i = 0; i < source.Count; i++) result[i] = CloneSoftBody(source[i]);
        return result;
    }
}
