// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Formats.Pmx.Editing;

/// <summary>
/// Single source of truth for producing deeply cloned, immutable snapshots of <see cref="PmxModel"/>
/// instances and sections so non-destructive editing never mutates source models or aliases
/// caller-owned collections.
/// </summary>
public static class PmxModelCloner
{
    public static PmxModel Clone(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CloneWith(source);
    }

    public static PmxModel CloneWith(
        PmxModel source,
        PmxHeader? header = null,
        string? name = null,
        string? englishName = null,
        string? comment = null,
        string? englishComment = null,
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

        PmxHeader effectiveHeader = header ?? source.Header
            ?? throw new ArgumentException("PMX model header cannot be null.", nameof(source));

        return new PmxModel
        {
            Header = CloneHeader(effectiveHeader),
            Name = RequireString(name ?? source.Name, nameof(source), "model.name"),
            EnglishName = RequireString(englishName ?? source.EnglishName, nameof(source), "model.englishName"),
            Comment = RequireString(comment ?? source.Comment, nameof(source), "model.comment"),
            EnglishComment = RequireString(englishComment ?? source.EnglishComment, nameof(source), "model.englishComment"),
            Vertices = CloneList(vertices ?? source.Vertices, CloneVertex, nameof(vertices), "vertices"),
            Faces = CopyValueList(faces ?? source.Faces, nameof(faces), "faces"),
            Textures = CopyStringList(textures ?? source.Textures, nameof(textures), "textures"),
            Materials = CloneList(materials ?? source.Materials, CloneMaterial, nameof(materials), "materials"),
            Bones = CloneList(bones ?? source.Bones, CloneBone, nameof(bones), "bones"),
            Morphs = CloneList(morphs ?? source.Morphs, CloneMorph, nameof(morphs), "morphs"),
            DisplayFrames = CloneList(displayFrames ?? source.DisplayFrames, CloneDisplayFrame, nameof(displayFrames), "displayFrames"),
            RigidBodies = CloneList(rigidBodies ?? source.RigidBodies, CloneRigidBody, nameof(rigidBodies), "rigidBodies"),
            Joints = CloneList(joints ?? source.Joints, CloneJoint, nameof(joints), "joints"),
            SoftBodies = CloneList(softBodies ?? source.SoftBodies, CloneSoftBody, nameof(softBodies), "softBodies"),
        };
    }

    public static PmxHeader CloneHeader(PmxHeader header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return new PmxHeader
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
    }

    public static PmxVertex CloneVertex(PmxVertex vertex)
    {
        ArgumentNullException.ThrowIfNull(vertex);
        return new PmxVertex
        {
            Position = vertex.Position,
            Normal = vertex.Normal,
            Uv = vertex.Uv,
            AdditionalUvs = CopyValueList(vertex.AdditionalUvs, nameof(vertex), "vertex.additionalUvs"),
            WeightType = vertex.WeightType,
            BoneIndices = CopyValueList(vertex.BoneIndices, nameof(vertex), "vertex.boneIndices"),
            BoneWeights = CopyValueList(vertex.BoneWeights, nameof(vertex), "vertex.boneWeights"),
            SdefC = vertex.SdefC,
            SdefR0 = vertex.SdefR0,
            SdefR1 = vertex.SdefR1,
            EdgeScale = vertex.EdgeScale,
        };
    }

    public static PmxMaterial CloneMaterial(PmxMaterial material)
    {
        ArgumentNullException.ThrowIfNull(material);
        return new PmxMaterial
        {
            Name = RequireString(material.Name, nameof(material), "material.name"),
            EnglishName = RequireString(material.EnglishName, nameof(material), "material.englishName"),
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
            Memo = RequireString(material.Memo, nameof(material), "material.memo"),
            FaceVertexCount = material.FaceVertexCount,
        };
    }

    public static PmxBone CloneBone(PmxBone bone)
    {
        ArgumentNullException.ThrowIfNull(bone);
        return new PmxBone
        {
            Name = RequireString(bone.Name, nameof(bone), "bone.name"),
            EnglishName = RequireString(bone.EnglishName, nameof(bone), "bone.englishName"),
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
            IkLinks = CopyValueList(bone.IkLinks, nameof(bone), "bone.ikLinks"),
        };
    }

    public static PmxMorph CloneMorph(PmxMorph morph)
    {
        ArgumentNullException.ThrowIfNull(morph);
        return new PmxMorph
        {
            Name = RequireString(morph.Name, nameof(morph), "morph.name"),
            EnglishName = RequireString(morph.EnglishName, nameof(morph), "morph.englishName"),
            ControlPanel = morph.ControlPanel,
            Type = morph.Type,
            GroupOffsets = CopyValueList(morph.GroupOffsets, nameof(morph), "morph.groupOffsets"),
            PositionOffsets = CopyValueList(morph.PositionOffsets, nameof(morph), "morph.positionOffsets"),
            BoneOffsets = CopyValueList(morph.BoneOffsets, nameof(morph), "morph.boneOffsets"),
            UvOffsets = CopyValueList(morph.UvOffsets, nameof(morph), "morph.uvOffsets"),
            MaterialOffsets = CopyValueList(morph.MaterialOffsets, nameof(morph), "morph.materialOffsets"),
            FlipOffsets = CopyValueList(morph.FlipOffsets, nameof(morph), "morph.flipOffsets"),
            ImpulseOffsets = CopyValueList(morph.ImpulseOffsets, nameof(morph), "morph.impulseOffsets"),
        };
    }

    public static PmxDisplayFrame CloneDisplayFrame(PmxDisplayFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new PmxDisplayFrame
        {
            Name = RequireString(frame.Name, nameof(frame), "displayFrame.name"),
            EnglishName = RequireString(frame.EnglishName, nameof(frame), "displayFrame.englishName"),
            Type = frame.Type,
            Targets = CopyValueList(frame.Targets, nameof(frame), "displayFrame.targets"),
        };
    }

    public static PmxRigidBody CloneRigidBody(PmxRigidBody rigidBody)
    {
        ArgumentNullException.ThrowIfNull(rigidBody);
        return new PmxRigidBody
        {
            Name = RequireString(rigidBody.Name, nameof(rigidBody), "rigidBody.name"),
            EnglishName = RequireString(rigidBody.EnglishName, nameof(rigidBody), "rigidBody.englishName"),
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
    }

    public static PmxJoint CloneJoint(PmxJoint joint)
    {
        ArgumentNullException.ThrowIfNull(joint);
        return new PmxJoint
        {
            Name = RequireString(joint.Name, nameof(joint), "joint.name"),
            EnglishName = RequireString(joint.EnglishName, nameof(joint), "joint.englishName"),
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
    }

    public static PmxSoftBody CloneSoftBody(PmxSoftBody softBody)
    {
        ArgumentNullException.ThrowIfNull(softBody);
        return new PmxSoftBody
        {
            Name = RequireString(softBody.Name, nameof(softBody), "softBody.name"),
            EnglishName = RequireString(softBody.EnglishName, nameof(softBody), "softBody.englishName"),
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
            Anchors = CopyValueList(softBody.Anchors, nameof(softBody), "softBody.anchors"),
            PinVertexIndices = CopyValueList(softBody.PinVertexIndices, nameof(softBody), "softBody.pinVertexIndices"),
        };
    }

    private static string RequireString(string? value, string paramName, string field)
        => value ?? throw new ArgumentException($"PMX field '{field}' cannot be null.", paramName);

    private static IReadOnlyList<T> CloneList<T>(
        IReadOnlyList<T>? source,
        Func<T, T> cloner,
        string paramName,
        string field)
        where T : class
    {
        if (source is null)
            throw new ArgumentException($"PMX section '{field}' cannot be null.", paramName);
        if (source.Count == 0)
            return Array.Empty<T>();

        var copy = new T[source.Count];
        for (int i = 0; i < source.Count; i++)
        {
            T item = source[i] ?? throw new ArgumentException($"PMX section '{field}[{i}]' cannot be null.", paramName);
            copy[i] = cloner(item);
        }

        return Array.AsReadOnly(copy);
    }

    private static IReadOnlyList<string> CopyStringList(
        IReadOnlyList<string>? source,
        string paramName,
        string field)
    {
        if (source is null)
            throw new ArgumentException($"PMX section '{field}' cannot be null.", paramName);
        if (source.Count == 0)
            return Array.Empty<string>();

        var copy = new string[source.Count];
        for (int i = 0; i < source.Count; i++)
            copy[i] = source[i] ?? throw new ArgumentException($"PMX section '{field}[{i}]' cannot be null.", paramName);

        return Array.AsReadOnly(copy);
    }

    private static IReadOnlyList<T> CopyValueList<T>(
        IReadOnlyList<T>? source,
        string paramName,
        string field)
        where T : struct
    {
        if (source is null)
            throw new ArgumentException($"PMX section '{field}' cannot be null.", paramName);
        if (source.Count == 0)
            return Array.Empty<T>();

        var copy = new T[source.Count];
        for (int i = 0; i < source.Count; i++)
            copy[i] = source[i];

        return Array.AsReadOnly(copy);
    }
}
