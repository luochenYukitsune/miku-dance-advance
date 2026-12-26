// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using Yukiori.Formats;

namespace Yukiori.Formats.Interchange;

/// <summary>Pixel layout for neutral uncompressed texture inputs consumed by format interchange converters.</summary>
public enum NeutralPixelFormat
{
    Rgba8Unorm = 0,
    Rgba8UnormSrgb = 1,
    Rgba16Float = 2,
    Rgba32Float = 3,
    R8Unorm = 4
}

/// <summary>Neutral uncompressed texture payload converted to PNG during PMX interchange export.</summary>
public sealed record NeutralMeshTexture(
    string Name,
    int Width,
    int Height,
    NeutralPixelFormat Format,
    ReadOnlyMemory<byte> Pixels);

/// <summary>Converted PMX model together with its generated PNG texture payloads.</summary>
public sealed record ConvertedPmxPackage(
    PmxModel Model,
    IReadOnlyList<(string FileName, byte[] PngBytes)> Textures);

/// <summary>Controls target PMX header version selection during neutral mesh conversion.</summary>
public enum PmxTargetVersionPolicy
{
    /// <summary>Emit PMX 2.0 by default, automatically selecting PMX 2.1 when PMX 2.1 features are present.</summary>
    Auto = 0,

    /// <summary>Pin target output to PMX 2.0; PMX 2.1-only features are omitted or downgraded with diagnostics.</summary>
    Pmx20 = 1,

    /// <summary>Always emit PMX 2.1 header.</summary>
    Pmx21 = 2
}

/// <summary>Optional vertex skinning representation hint for PMX output.</summary>
public enum NeutralVertexWeightHint
{
    Auto = 0,
    Sdef = 1,
    Qdef = 2
}

/// <summary>Contiguous index range binding triangles to a specific material slot.</summary>
public readonly record struct SubmeshMaterialRange(
    int MaterialIndex,
    int IndexStart,
    int IndexCount);

/// <summary>Rich neutral vertex payload supporting up to N weights, additional UV channels, and SDEF/QDEF hints.</summary>
public sealed record NeutralMeshVertex(
    Vector3 Position,
    Vector3 Normal,
    Vector2 Uv,
    IReadOnlyList<int>? BoneIndices = null,
    IReadOnlyList<float>? BoneWeights = null,
    float EdgeScale = 1f,
    IReadOnlyList<Vector4>? AdditionalUvs = null,
    NeutralVertexWeightHint WeightHint = NeutralVertexWeightHint.Auto,
    Vector3 SdefC = default,
    Vector3 SdefR0 = default,
    Vector3 SdefR1 = default);

/// <summary>Rich neutral material payload supporting diffuse, sphere, toon textures, and PMX draw flags.</summary>
public sealed record NeutralMeshMaterial(
    string Name,
    Vector4 Diffuse,
    Vector3 Specular,
    float SpecularPower,
    Vector3 Ambient,
    int DiffuseTextureIndex = -1,
    bool BothFaces = false,
    bool EdgeEnabled = true,
    Vector4? EdgeColor = null,
    float EdgeSize = 1f,
    string EnglishName = "",
    PmxDrawModeFlags? DrawModeOverride = null,
    int SphereTextureIndex = -1,
    PmxSphereMode SphereMode = PmxSphereMode.None,
    PmxToonMode ToonMode = PmxToonMode.Separate,
    int ToonTextureIndex = -1,
    string Memo = "");

/// <summary>Bone append (inherit rotate/translate) descriptor.</summary>
public sealed record NeutralBoneAppend(
    int ParentBoneIndex,
    float Weight,
    bool AppendRotate = true,
    bool AppendTranslate = false,
    bool AppendLocal = false);

/// <summary>Single IK chain link descriptor.</summary>
public readonly record struct NeutralBoneIkLink(
    int BoneIndex,
    bool EnableLimit = false,
    Vector3 LimitMin = default,
    Vector3 LimitMax = default);

/// <summary>Bone IK solver descriptor.</summary>
public sealed record NeutralBoneIk(
    int TargetBoneIndex,
    int IterationCount,
    float AngleLimitRadians,
    IReadOnlyList<NeutralBoneIkLink> Links);

/// <summary>Explicit local X/Z axes for a PMX bone.</summary>
public readonly record struct NeutralBoneLocalAxes(Vector3 AxisX, Vector3 AxisZ);

/// <summary>Rich neutral bone descriptor supporting IK, append deform, local/fixed axes, and display connection.</summary>
public sealed record NeutralMeshBone(
    string Name,
    int ParentIndex,
    Vector3 Position,
    bool CanRotate = true,
    bool CanTranslate = false,
    string EnglishName = "",
    int DeformDepth = 0,
    bool Visible = true,
    bool AllowControl = true,
    bool DeformAfterPhysics = false,
    Vector3 PositionOffset = default,
    int LinkBoneIndex = -1,
    NeutralBoneAppend? Append = null,
    NeutralBoneIk? Ik = null,
    Vector3? FixedAxis = null,
    NeutralBoneLocalAxes? LocalAxes = null,
    int? ExternalParentKey = null);

/// <summary>Multi-type neutral morph payload supporting all PMX morph categories and unmapped-payload signaling.</summary>
public sealed record NeutralMeshMorph(
    string Name,
    byte ControlPanel,
    byte MorphTypeCode,
    string EnglishName = "",
    IReadOnlyList<PmxMorph.GroupOffset>? GroupOffsets = null,
    IReadOnlyList<PmxMorph.PositionOffset>? PositionOffsets = null,
    IReadOnlyList<PmxMorph.BoneOffset>? BoneOffsets = null,
    IReadOnlyList<PmxMorph.UvOffset>? UvOffsets = null,
    IReadOnlyList<PmxMorph.MaterialOffset>? MaterialOffsets = null,
    IReadOnlyList<PmxMorph.ImpulseOffset>? ImpulseOffsets = null,
    bool HasUnmappedSourcePayload = false)
{
    public static NeutralMeshMorph CreatePosition(
        string name,
        byte controlPanel,
        IReadOnlyList<PmxMorph.PositionOffset> offsets,
        string englishName = "")
        => new(name, controlPanel, (byte)PmxMorphType.Position, englishName, PositionOffsets: offsets);

    public static NeutralMeshMorph CreateBone(
        string name,
        byte controlPanel,
        IReadOnlyList<PmxMorph.BoneOffset> offsets,
        string englishName = "")
        => new(name, controlPanel, (byte)PmxMorphType.Bone, englishName, BoneOffsets: offsets);

    public static NeutralMeshMorph CreateUv(
        string name,
        byte controlPanel,
        PmxMorphType uvMorphType,
        IReadOnlyList<PmxMorph.UvOffset> offsets,
        string englishName = "")
    {
        if (uvMorphType is < PmxMorphType.Uv or > PmxMorphType.AdditionalUv4)
            throw new ArgumentOutOfRangeException(nameof(uvMorphType), "UV morph type must be Uv or AdditionalUv1..AdditionalUv4.");
        return new(name, controlPanel, (byte)uvMorphType, englishName, UvOffsets: offsets);
    }

    public static NeutralMeshMorph CreateMaterial(
        string name,
        byte controlPanel,
        IReadOnlyList<PmxMorph.MaterialOffset> offsets,
        string englishName = "")
        => new(name, controlPanel, (byte)PmxMorphType.Material, englishName, MaterialOffsets: offsets);

    public static NeutralMeshMorph CreateGroup(
        string name,
        byte controlPanel,
        IReadOnlyList<PmxMorph.GroupOffset> offsets,
        bool isFlip = false,
        string englishName = "")
        => new(name, controlPanel, (byte)(isFlip ? PmxMorphType.Flip : PmxMorphType.Group), englishName, GroupOffsets: offsets);

    public static NeutralMeshMorph CreateImpulse(
        string name,
        byte controlPanel,
        IReadOnlyList<PmxMorph.ImpulseOffset> offsets,
        string englishName = "")
        => new(name, controlPanel, (byte)PmxMorphType.Impulse, englishName, ImpulseOffsets: offsets);
}

/// <summary>Declares an upstream feature that has no direct PMX equivalent so pre-write diagnostics stay complete.</summary>
/// <remarks>
/// Fidelity describes the PMX output and cannot be Preserved for an unmapped feature.
/// When RetainedInExtensions is true, FeatureId must identify the retained, nonempty extension payload.
/// </remarks>
public sealed record UnmappedFeatureDescriptor(
    ConversionDiagnosticCategory Category,
    string FeatureId,
    string Description,
    ConversionFidelity Fidelity = ConversionFidelity.Lost,
    bool RetainedInExtensions = false);

/// <summary>Complete neutral mesh input for high-fidelity PMX conversion and pre-write diagnostics.</summary>
public sealed record NeutralMeshConversionInput(
    string Name,
    IReadOnlyList<NeutralMeshVertex> Vertices,
    IReadOnlyList<int> Indices,
    IReadOnlyList<NeutralMeshMaterial> Materials,
    IReadOnlyList<NeutralMeshTexture> Textures,
    IReadOnlyList<SubmeshMaterialRange>? Submeshes = null,
    IReadOnlyList<NeutralMeshBone>? Bones = null,
    IReadOnlyList<NeutralMeshMorph>? Morphs = null,
    IReadOnlyList<PmxDisplayFrame>? DisplayFrames = null,
    IReadOnlyList<PmxRigidBody>? RigidBodies = null,
    IReadOnlyList<PmxJoint>? Joints = null,
    IReadOnlyList<PmxSoftBody>? SoftBodies = null,
    IReadOnlyList<UnmappedFeatureDescriptor>? UnmappedFeatures = null,
    ConversionSourceMetadata? SourceMetadata = null,
    string? EnglishName = null,
    string? Comment = null,
    string? EnglishComment = null);

/// <summary>Options controlling PMX version selection and diagnostic behavior during mesh conversion.</summary>
public sealed record NeutralMeshPmxConversionOptions
{
    public static NeutralMeshPmxConversionOptions Default { get; } = new();

    public PmxTargetVersionPolicy TargetVersionPolicy { get; init; } = PmxTargetVersionPolicy.Auto;

    public PmxTextEncoding TextEncoding { get; init; } = PmxTextEncoding.Utf8;

    /// <summary>Dropped weight fraction threshold highlighted in truncation summaries; all >4 truncations still emit Truncated.</summary>
    public float WeightTruncationNoticeThreshold { get; init; } = 0.01f;

    /// <summary>Maximum sample vertex indices included in weight truncation diagnostic text.</summary>
    public int MaxSampledVerticesInDiagnostics { get; init; } = 16;

    /// <summary>When false, multi-material inputs without <see cref="SubmeshMaterialRange"/> throw instead of falling back to material 0.</summary>
    public bool AllowImplicitSingleMaterialFallback { get; init; } = true;
}

/// <summary>Combined output of neutral mesh to PMX conversion including pre-write fidelity diagnostics.</summary>
public sealed record NeutralMeshConversionResult(
    ConvertedPmxPackage Package,
    ConversionDiagnosticReport Diagnostics);

/// <summary>
/// High-fidelity neutral mesh to PMX converter with per-face material partitioning, >4 bone weight
/// truncation/renormalization diagnostics, multi-type PMX morph routing, IK/physics/additional-UV
/// preservation, and lossless source-metadata/extension retention.
/// </summary>
public static class NeutralMeshConversionCore
{
    private const int MaxPmxBoneInfluences = 4;
    private const int MaxPmxAdditionalUvChannels = 4;
    private const PmxDrawModeFlags Pmx21OnlyDrawFlags = PmxDrawModeFlags.VertexColor | PmxDrawModeFlags.DrawPoint | PmxDrawModeFlags.DrawLine;
    private const string DefaultSourceFormat = "neutral-mesh";
    private const string DefaultComment = "Imported via neutral asset converter";

    /// <summary>Runs full validation and produces a pre-write diagnostic report without PNG texture encoding.</summary>
    public static ConversionDiagnosticReport InspectForPmx(
        NeutralMeshConversionInput input,
        NeutralMeshPmxConversionOptions? options = null)
        => ExecuteConversion(input, options ?? NeutralMeshPmxConversionOptions.Default, encodeTextures: false).Diagnostics;

    /// <summary>Converts a neutral mesh into a PMX model package and structured pre-write diagnostic report.</summary>
    public static NeutralMeshConversionResult ConvertToPmx(
        NeutralMeshConversionInput input,
        NeutralMeshPmxConversionOptions? options = null)
        => ExecuteConversion(input, options ?? NeutralMeshPmxConversionOptions.Default, encodeTextures: true);

    /// <summary>Writes a converted PMX model and its encoded PNG textures to <paramref name="directory"/>.</summary>
    public static string StagePackageToDirectory(ConvertedPmxPackage package, string directory)
    {
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(package.Model, nameof(package));
        ArgumentNullException.ThrowIfNull(package.Textures, nameof(package));
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        string fullDir = Path.GetFullPath(directory);
        string fullDirWithSep = Path.EndsInDirectorySeparator(fullDir)
            ? fullDir
            : fullDir + Path.DirectorySeparatorChar;
        StringComparison pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string pmxPath = Path.GetFullPath(Path.Combine(fullDir, "model.pmx"));

        var validatedTextures = new List<(string FullPath, byte[] PngBytes)>(package.Textures.Count);
        for (int i = 0; i < package.Textures.Count; i++)
        {
            var (fileName, pngBytes) = package.Textures[i];
            ArgumentNullException.ThrowIfNull(pngBytes, nameof(package));
            string fullTexturePath = ValidateStagedTexturePath(fileName, i, fullDir, fullDirWithSep, pmxPath, pathComparison);
            validatedTextures.Add((fullTexturePath, pngBytes));
        }

        Directory.CreateDirectory(fullDir);
        foreach (var (fullTexturePath, pngBytes) in validatedTextures)
            File.WriteAllBytes(fullTexturePath, pngBytes);

        using var stream = new FileStream(pmxPath, FileMode.Create, FileAccess.Write, FileShare.None);
        PmxWriter.Write(stream, package.Model, new PmxWriteOptions());
        return pmxPath;
    }

    private static string ValidateStagedTexturePath(
        string? fileName,
        int textureIndex,
        string fullDir,
        string fullDirWithSep,
        string pmxPath,
        StringComparison pathComparison)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException($"Texture at index {textureIndex} requires a non-empty file name.", "package");

        for (int c = 0; c < fileName.Length; c++)
        {
            if (char.IsControl(fileName[c]))
                throw new ArgumentException($"Texture file name at index {textureIndex} contains control characters.", "package");
        }

        if (fileName.Contains('/')
            || fileName.Contains('\\')
            || fileName.Contains(Path.DirectorySeparatorChar)
            || fileName.Contains(Path.AltDirectorySeparatorChar)
            || Path.IsPathRooted(fileName)
            || (fileName.Length >= 2 && char.IsAsciiLetter(fileName[0]) && fileName[1] == ':')
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Texture file name '{fileName}' at index {textureIndex} must be a plain file name without directory separators, roots, or invalid path characters.",
                "package");
        }

        string trimmed = fileName.Trim();
        string normalizedName = trimmed.TrimEnd(' ', '.');
        if (trimmed is "." or ".."
            || normalizedName is "" or "." or ".."
            || string.Equals(trimmed, "model.pmx", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedName, "model.pmx", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Texture file name '{fileName}' at index {textureIndex} is a reserved or relative navigation name.",
                "package");
        }

        string candidatePath = Path.GetFullPath(Path.Combine(fullDir, fileName));
        if (!candidatePath.StartsWith(fullDirWithSep, pathComparison)
            || string.Equals(candidatePath, fullDir, pathComparison)
            || string.Equals(candidatePath, pmxPath, pathComparison))
        {
            throw new ArgumentException(
                $"Texture file name '{fileName}' at index {textureIndex} resolves outside the staging directory or collides with model.pmx.",
                "package");
        }

        return candidatePath;
    }

    private static NeutralMeshConversionResult ExecuteConversion(
        NeutralMeshConversionInput input,
        NeutralMeshPmxConversionOptions options,
        bool encodeTextures)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(options);
        ValidateOptions(options);

        ValidateRequiredText(input.Name, nameof(input), "Imported mesh requires a non-empty name without NUL characters.");
        if (input.EnglishName is not null) ValidateOptionalText(input.EnglishName, nameof(input.EnglishName));
        if (input.Comment is not null) ValidateOptionalText(input.Comment, nameof(input.Comment));
        if (input.EnglishComment is not null) ValidateOptionalText(input.EnglishComment, nameof(input.EnglishComment));

        if (input.Vertices is null || input.Vertices.Count == 0)
            throw new ArgumentException("Imported mesh requires at least one vertex.", nameof(input));
        if (input.Indices is null || input.Indices.Count == 0 || input.Indices.Count % 3 != 0)
            throw new ArgumentException("Imported mesh requires a non-empty triangle index list (multiple of 3).", nameof(input));

        int vertexCount = input.Vertices.Count;
        for (int i = 0; i < input.Indices.Count; i++)
        {
            int idx = input.Indices[i];
            if ((uint)idx >= (uint)vertexCount)
                throw new ArgumentOutOfRangeException(nameof(input), $"Triangle index {idx} at position {i} is out of range [0, {vertexCount}).");
        }

        var collector = new ConversionDiagnosticCollector();
        bool isPmx21 = ResolveTargetIsPmx21(input, options.TargetVersionPolicy);
        float pmxVersion = isPmx21 ? 2.1f : 2.0f;
        string targetFormat = isPmx21 ? "pmx-2.1" : "pmx-2.0";

        // 1. Bones (IK, append deform, local/fixed axes, display links)
        var pmxBones = ConvertBones(input.Bones, collector);
        int boneCount = pmxBones.Count;

        // 2. Textures
        var (textureFiles, textureNames) = ConvertTextures(input.Textures, encodeTextures, collector);

        // 3. Vertices (additional UVs, >4 weight truncation + renormalization, SDEF/QDEF)
        var (pmxVertices, additionalUvCount) = ConvertVertices(input.Vertices, boneCount, isPmx21, options, collector);

        // 4. Per-face material partitioning & Materials
        var (pmxFaces, pmxMaterials) = ConvertFacesAndMaterials(
            input.Indices,
            input.Materials,
            input.Submeshes,
            textureNames.Count,
            isPmx21,
            options,
            collector);

        // 5. Physics (RigidBodies, Joints, SoftBodies) before Morphs so Impulse morphs validate rigid body indices
        var pmxRigidBodies = ConvertRigidBodies(input.RigidBodies, boneCount, collector);
        var pmxJoints = ConvertJoints(input.Joints, pmxRigidBodies.Count, isPmx21, collector);
        var pmxSoftBodies = ConvertSoftBodies(input.SoftBodies, pmxMaterials.Count, pmxRigidBodies.Count, vertexCount, isPmx21, collector);

        // 6. Morphs (all PMX morph types + index remap for Group/Flip)
        var (pmxMorphs, oldToNewMorphIndex) = ConvertMorphs(
            input.Morphs,
            vertexCount,
            boneCount,
            pmxMaterials.Count,
            pmxRigidBodies.Count,
            additionalUvCount,
            isPmx21,
            collector);

        // 7. DisplayFrames (remap morph targets if any morph was omitted)
        var pmxDisplayFrames = ConvertDisplayFrames(input.DisplayFrames, boneCount, oldToNewMorphIndex, collector);

        // 8. Unmapped features & recoverable source metadata / proprietary extensions
        RecordUnmappedFeatures(input.UnmappedFeatures, input.SourceMetadata, collector);
        var retainedMetadata = RecordAndCloneSourceMetadata(input.SourceMetadata, collector);

        var header = new PmxHeader
        {
            Version = pmxVersion,
            HeaderDataSize = 8,
            TextEncoding = options.TextEncoding,
            AdditionalUvCount = additionalUvCount,
            VertexIndexSize = UnsignedIndexWidth(vertexCount),
            TextureIndexSize = SignedIndexWidth(textureNames.Count),
            MaterialIndexSize = SignedIndexWidth(pmxMaterials.Count),
            BoneIndexSize = SignedIndexWidth(pmxBones.Count),
            MorphIndexSize = SignedIndexWidth(pmxMorphs.Count),
            RigidBodyIndexSize = SignedIndexWidth(pmxRigidBodies.Count)
        };

        var model = new PmxModel
        {
            Header = header,
            Name = input.Name,
            EnglishName = input.EnglishName ?? input.Name,
            Comment = input.Comment ?? DefaultComment,
            EnglishComment = input.EnglishComment ?? string.Empty,
            Vertices = pmxVertices,
            Faces = pmxFaces,
            Textures = textureNames,
            Materials = pmxMaterials,
            Bones = pmxBones,
            Morphs = pmxMorphs,
            DisplayFrames = pmxDisplayFrames,
            RigidBodies = pmxRigidBodies,
            Joints = pmxJoints,
            SoftBodies = pmxSoftBodies
        };

        string sourceFormat = retainedMetadata?.SourceFormat ?? DefaultSourceFormat;
        var report = collector.Build(input.Name, sourceFormat, targetFormat, retainedMetadata);
        var package = new ConvertedPmxPackage(model, textureFiles);
        return new NeutralMeshConversionResult(package, report);
    }

    private static bool ResolveTargetIsPmx21(NeutralMeshConversionInput input, PmxTargetVersionPolicy policy)
    {
        if (policy == PmxTargetVersionPolicy.Pmx20) return false;
        if (policy == PmxTargetVersionPolicy.Pmx21) return true;

        if (input.SoftBodies is { Count: > 0 })
            return true;

        if (input.Joints is not null)
        {
            foreach (var joint in input.Joints)
            {
                if (joint is not null && joint.Type != PmxJointType.SpringDof6)
                    return true;
            }
        }

        if (input.Morphs is not null)
        {
            foreach (var morph in input.Morphs)
            {
                if (morph is not null
                    && !morph.HasUnmappedSourcePayload
                    && morph.MorphTypeCode is (byte)PmxMorphType.Flip or (byte)PmxMorphType.Impulse
                    && HasCompatiblePayload(morph, (PmxMorphType)morph.MorphTypeCode, out _))
                    return true;
            }
        }

        if (input.Materials is not null)
        {
            foreach (var material in input.Materials)
            {
                if (material?.DrawModeOverride is { } drawMode && (drawMode & Pmx21OnlyDrawFlags) != 0)
                    return true;
            }
        }

        foreach (var vertex in input.Vertices)
        {
            if (vertex is not null
                && vertex.WeightHint == NeutralVertexWeightHint.Qdef
                && HasAtLeastTwoPositiveDistinctBones(vertex))
                return true;
        }

        return false;
    }

    private static bool HasAtLeastTwoPositiveDistinctBones(NeutralMeshVertex vertex)
    {
        if (vertex.BoneIndices is null || vertex.BoneWeights is null)
            return false;

        int count = Math.Min(vertex.BoneIndices.Count, vertex.BoneWeights.Count);
        int firstBone = -1;
        for (int s = 0; s < count; s++)
        {
            int bIdx = vertex.BoneIndices[s];
            float w = vertex.BoneWeights[s];
            if (bIdx < 0 || !float.IsFinite(w) || w <= 0f)
                continue;
            if (firstBone < 0)
                firstBone = bIdx;
            else if (bIdx != firstBone)
                return true;
        }

        return false;
    }

    private static List<PmxBone> ConvertBones(
        IReadOnlyList<NeutralMeshBone>? sourceBones,
        ConversionDiagnosticCollector collector)
    {
        var pmxBones = new List<PmxBone>();
        if (sourceBones is not { Count: > 0 })
        {
            pmxBones.Add(new PmxBone
            {
                Name = "センター",
                EnglishName = "center",
                Position = Vector3.Zero,
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl
            });
            collector.Add(
                ConversionFidelity.Approximated,
                ConversionDiagnosticCategory.SkeletonAndIk,
                ConversionDiagnosticCodes.DefaultRootBoneSynthesized,
                "Skeleton",
                "Source mesh had no bones; synthesized default PMX root bone 'センター'.");
            return pmxBones;
        }

        int boneCount = sourceBones.Count;
        int ikCount = 0;
        int appendCount = 0;

        for (int i = 0; i < boneCount; i++)
        {
            var b = sourceBones[i] ?? throw new ArgumentException($"Bone at index {i} is null.", nameof(sourceBones));
            ValidateRequiredText(b.Name, $"bones[{i}].Name", $"Bone at index {i} requires a non-empty name without NUL characters.");
            ValidateOptionalText(b.EnglishName, $"bones[{i}].EnglishName");
            if (b.ParentIndex < -1 || b.ParentIndex >= boneCount || b.ParentIndex == i)
                throw new ArgumentOutOfRangeException(nameof(sourceBones), $"Bone '{b.Name}' has invalid parent index {b.ParentIndex}.");
            ValidateFinite(b.Position, $"bones[{i}].Position");
            ValidateFinite(b.PositionOffset, $"bones[{i}].PositionOffset");

            var flags = PmxBoneFlags.None;
            if (b.CanRotate) flags |= PmxBoneFlags.AllowRotate;
            if (b.CanTranslate) flags |= PmxBoneFlags.AllowTranslate;
            if (b.Visible) flags |= PmxBoneFlags.Visible;
            if (b.AllowControl) flags |= PmxBoneFlags.AllowControl;
            if (b.DeformAfterPhysics) flags |= PmxBoneFlags.DeformAfterPhysics;

            int linkBoneIndex = -1;
            Vector3 positionOffset = b.PositionOffset;
            if (b.LinkBoneIndex >= 0)
            {
                if (b.LinkBoneIndex >= boneCount)
                    throw new ArgumentOutOfRangeException(nameof(sourceBones), $"Bone '{b.Name}' has out-of-range LinkBoneIndex {b.LinkBoneIndex}.");
                flags |= PmxBoneFlags.TargetShowMode;
                linkBoneIndex = b.LinkBoneIndex;
                positionOffset = default;
            }
            else if (b.LinkBoneIndex < -1)
            {
                throw new ArgumentOutOfRangeException(nameof(sourceBones), $"Bone '{b.Name}' has invalid LinkBoneIndex {b.LinkBoneIndex}.");
            }

            int appendBoneIndex = -1;
            float appendWeight = 0f;
            if (b.Append is { } append && (append.AppendRotate || append.AppendTranslate))
            {
                if (append.ParentBoneIndex < -1 || append.ParentBoneIndex >= boneCount)
                    throw new ArgumentOutOfRangeException(nameof(sourceBones), $"Bone '{b.Name}' has out-of-range append parent {append.ParentBoneIndex}.");
                ValidateFinite(append.Weight, $"bones[{i}].Append.Weight");
                if (append.AppendRotate) flags |= PmxBoneFlags.AppendRotate;
                if (append.AppendTranslate) flags |= PmxBoneFlags.AppendTranslate;
                if (append.AppendLocal) flags |= PmxBoneFlags.AppendLocal;
                appendBoneIndex = append.ParentBoneIndex;
                appendWeight = append.Weight;
                appendCount++;
            }

            Vector3 fixedAxis = default;
            if (b.FixedAxis is { } fa)
            {
                ValidateFinite(fa, $"bones[{i}].FixedAxis");
                flags |= PmxBoneFlags.FixedAxis;
                fixedAxis = fa;
            }

            Vector3 localX = default;
            Vector3 localZ = default;
            if (b.LocalAxes is { } axes)
            {
                ValidateFinite(axes.AxisX, $"bones[{i}].LocalAxes.AxisX");
                ValidateFinite(axes.AxisZ, $"bones[{i}].LocalAxes.AxisZ");
                flags |= PmxBoneFlags.LocalAxis;
                localX = axes.AxisX;
                localZ = axes.AxisZ;
            }

            int externalParentKey = 0;
            if (b.ExternalParentKey is { } extKey)
            {
                flags |= PmxBoneFlags.DeformOuterParent;
                externalParentKey = extKey;
            }

            int ikTargetBoneIndex = -1;
            int ikIterations = 0;
            float ikLimit = 0f;
            PmxIkLink[] ikLinks = Array.Empty<PmxIkLink>();
            if (b.Ik is { } ik)
            {
                if (ik.TargetBoneIndex < -1 || ik.TargetBoneIndex >= boneCount)
                    throw new ArgumentOutOfRangeException(nameof(sourceBones), $"Bone '{b.Name}' has out-of-range IK target {ik.TargetBoneIndex}.");
                if (ik.IterationCount < 0)
                    throw new ArgumentOutOfRangeException(nameof(sourceBones), $"Bone '{b.Name}' has negative IK iteration count {ik.IterationCount}.");
                ValidateFinite(ik.AngleLimitRadians, $"bones[{i}].Ik.AngleLimitRadians");
                ArgumentNullException.ThrowIfNull(ik.Links, $"bones[{i}].Ik.Links");

                ikLinks = new PmxIkLink[ik.Links.Count];
                for (int j = 0; j < ik.Links.Count; j++)
                {
                    var link = ik.Links[j];
                    if (link.BoneIndex < -1 || link.BoneIndex >= boneCount)
                        throw new ArgumentOutOfRangeException(nameof(sourceBones), $"Bone '{b.Name}' IK link[{j}] has out-of-range bone index {link.BoneIndex}.");
                    if (link.EnableLimit)
                    {
                        ValidateFinite(link.LimitMin, $"bones[{i}].Ik.Links[{j}].LimitMin");
                        ValidateFinite(link.LimitMax, $"bones[{i}].Ik.Links[{j}].LimitMax");
                        ikLinks[j] = new PmxIkLink(link.BoneIndex, true, link.LimitMin, link.LimitMax);
                    }
                    else
                    {
                        ikLinks[j] = new PmxIkLink(link.BoneIndex, false, default, default);
                    }
                }

                flags |= PmxBoneFlags.Ik;
                ikTargetBoneIndex = ik.TargetBoneIndex;
                ikIterations = ik.IterationCount;
                ikLimit = ik.AngleLimitRadians;
                ikCount++;
            }

            pmxBones.Add(new PmxBone
            {
                Name = b.Name,
                EnglishName = b.EnglishName,
                Position = b.Position,
                ParentIndex = b.ParentIndex,
                DeformDepth = b.DeformDepth,
                Flags = flags,
                PositionOffset = positionOffset,
                LinkBoneIndex = linkBoneIndex,
                AppendBoneIndex = appendBoneIndex,
                AppendWeight = appendWeight,
                FixedAxis = fixedAxis,
                LocalXAxis = localX,
                LocalZAxis = localZ,
                ExternalParentKey = externalParentKey,
                IkTargetBoneIndex = ikTargetBoneIndex,
                IkIterationCount = ikIterations,
                IkLimit = ikLimit,
                IkLinks = ikLinks
            });
        }

        ValidateBoneHierarchyAcyclic(pmxBones);

        if (ikCount > 0)
        {
            collector.Add(
                ConversionFidelity.Preserved,
                ConversionDiagnosticCategory.SkeletonAndIk,
                ConversionDiagnosticCodes.SkeletonIkPreserved,
                "Skeleton.IK",
                $"Preserved {ikCount} IK bone solver(s).",
                affectedCount: ikCount);
        }

        if (appendCount > 0)
        {
            collector.Add(
                ConversionFidelity.Preserved,
                ConversionDiagnosticCategory.SkeletonAndIk,
                ConversionDiagnosticCodes.SkeletonAppendPreserved,
                "Skeleton.Append",
                $"Preserved {appendCount} append-deform bone(s).",
                affectedCount: appendCount);
        }

        return pmxBones;
    }

    private static void ValidateBoneHierarchyAcyclic(List<PmxBone> bones)
    {
        int count = bones.Count;
        byte[] state = new byte[count]; // 0 = unvisited, 1 = visiting, 2 = verified acyclic
        var path = new List<int>(16);

        for (int i = 0; i < count; i++)
        {
            if (state[i] != 0)
                continue;

            path.Clear();
            int current = i;
            while (current >= 0 && state[current] == 0)
            {
                state[current] = 1;
                path.Add(current);
                current = bones[current].ParentIndex;
            }

            if (current >= 0 && state[current] == 1)
            {
                throw new ArgumentException(
                    $"Bone hierarchy contains a parent cycle involving bone '{bones[current].Name}' (index {current}).",
                    "sourceBones");
            }

            for (int k = 0; k < path.Count; k++)
                state[path[k]] = 2;
        }
    }

    private static (List<(string FileName, byte[] PngBytes)> Files, List<string> Names) ConvertTextures(
        IReadOnlyList<NeutralMeshTexture>? textures,
        bool encodeTextures,
        ConversionDiagnosticCollector collector)
    {
        var files = new List<(string FileName, byte[] PngBytes)>(textures?.Count ?? 0);
        var names = new List<string>(textures?.Count ?? 0);
        if (textures is null)
            return (files, names);

        int quantizedFloatTextures = 0;
        for (int i = 0; i < textures.Count; i++)
        {
            var tex = textures[i] ?? throw new ArgumentException($"Texture at index {i} is null.", nameof(textures));
            byte[] rgba8 = ConvertTextureToRgba8(tex, out bool isFloatFormat);
            if (isFloatFormat)
                quantizedFloatTextures++;

            string fileName = $"tex_{i.ToString("D4", CultureInfo.InvariantCulture)}.png";
            names.Add(fileName);
            if (encodeTextures)
            {
                byte[] png = NeutralRgba8PngEncoder.Encode(tex.Width, tex.Height, rgba8);
                files.Add((fileName, png));
            }
        }

        if (quantizedFloatTextures > 0)
        {
            collector.Add(
                ConversionFidelity.Approximated,
                ConversionDiagnosticCategory.TextureAndMaterial,
                ConversionDiagnosticCodes.TexturePrecisionApproximated,
                "Textures",
                $"Quantized {quantizedFloatTextures} floating-point texture(s) to 8-bit RGBA PNG.",
                affectedCount: quantizedFloatTextures);
        }

        return (files, names);
    }

    private static (PmxVertex[] Vertices, int AdditionalUvCount) ConvertVertices(
        IReadOnlyList<NeutralMeshVertex> sourceVertices,
        int boneCount,
        bool isPmx21,
        NeutralMeshPmxConversionOptions options,
        ConversionDiagnosticCollector collector)
    {
        int vertexCount = sourceVertices.Count;
        int maxSourceAdditionalUvs = 0;
        int verticesWithAdditionalUvs = 0;
        int truncatedAdditionalUvVertices = 0;

        for (int i = 0; i < vertexCount; i++)
        {
            var v = sourceVertices[i] ?? throw new ArgumentException($"Vertex at index {i} is null.", nameof(sourceVertices));
            int uvCount = v.AdditionalUvs?.Count ?? 0;
            if (uvCount > 0)
            {
                verticesWithAdditionalUvs++;
                if (uvCount > maxSourceAdditionalUvs)
                    maxSourceAdditionalUvs = uvCount;
                if (uvCount > MaxPmxAdditionalUvChannels)
                    truncatedAdditionalUvVertices++;
            }
        }

        int headerAdditionalUvCount = Math.Min(MaxPmxAdditionalUvChannels, maxSourceAdditionalUvs);
        if (truncatedAdditionalUvVertices > 0)
        {
            collector.Add(
                ConversionFidelity.Truncated,
                ConversionDiagnosticCategory.AdditionalUv,
                ConversionDiagnosticCodes.AdditionalUvTruncated,
                "Vertices.AdditionalUvs",
                $"Truncated additional UV channels from {maxSourceAdditionalUvs} to PMX maximum {MaxPmxAdditionalUvChannels} on {truncatedAdditionalUvVertices} vertex/vertices.",
                affectedCount: truncatedAdditionalUvVertices,
                maxDeviation: maxSourceAdditionalUvs - MaxPmxAdditionalUvChannels);
        }
        else if (headerAdditionalUvCount > 0)
        {
            collector.Add(
                ConversionFidelity.Preserved,
                ConversionDiagnosticCategory.AdditionalUv,
                ConversionDiagnosticCodes.AdditionalUvPreserved,
                "Vertices.AdditionalUvs",
                $"Preserved {headerAdditionalUvCount} additional UV channel(s) across {verticesWithAdditionalUvs} vertex/vertices.",
                affectedCount: verticesWithAdditionalUvs);
        }

        var pmxVertices = new PmxVertex[vertexCount];
        int truncatedWeightVertices = 0;
        int thresholdExceededVertices = 0;
        double maxDroppedWeightRatio = 0d;
        var sampledTruncatedVertices = new List<int>(Math.Min(options.MaxSampledVerticesInDiagnostics, 32));
        int zeroWeightFallbacks = 0;
        int downgradedHints = 0;
        var combined = new List<(int BoneIndex, double Weight, int Order)>(8);

        for (int i = 0; i < vertexCount; i++)
        {
            var v = sourceVertices[i]!;
            ValidateFinite(v.Position, $"vertices[{i}].Position");
            ValidateFinite(v.Normal, $"vertices[{i}].Normal");
            ValidateFinite(v.Uv, $"vertices[{i}].Uv");
            float edgeScale = float.IsFinite(v.EdgeScale) && v.EdgeScale >= 0f ? v.EdgeScale : 1f;

            Vector4[] additionalUvs = headerAdditionalUvCount == 0
                ? Array.Empty<Vector4>()
                : new Vector4[headerAdditionalUvCount];
            if (v.AdditionalUvs is not null)
            {
                for (int u = 0; u < v.AdditionalUvs.Count; u++)
                {
                    Vector4 uv4 = v.AdditionalUvs[u];
                    ValidateFinite(uv4, $"vertices[{i}].AdditionalUvs[{u}]");
                    if (u < headerAdditionalUvCount)
                        additionalUvs[u] = uv4;
                }
            }

            Span<int> slots = [-1, -1, -1, -1];
            Span<float> weights = [0f, 0f, 0f, 0f];
            PmxVertexWeightType weightType;
            Vector3 sdefC = default, sdefR0 = default, sdefR1 = default;

            if ((v.BoneIndices is null) != (v.BoneWeights is null))
            {
                throw new ArgumentException(
                    $"Vertex {i} must provide both BoneIndices and BoneWeights or leave both null.",
                    nameof(sourceVertices));
            }

            if (v.BoneIndices is not null && v.BoneWeights is not null)
            {
                if (v.BoneIndices.Count != v.BoneWeights.Count)
                {
                    throw new ArgumentException(
                        $"Vertex {i} BoneIndices count ({v.BoneIndices.Count}) does not match BoneWeights count ({v.BoneWeights.Count}).",
                        nameof(sourceVertices));
                }

                combined.Clear();
                int pairCount = v.BoneIndices.Count;
                int order = 0;
                for (int s = 0; s < pairCount; s++)
                {
                    int bIdx = v.BoneIndices[s];
                    float w = v.BoneWeights[s];
                    if (!float.IsFinite(w) || w < 0f)
                        throw new ArgumentException($"Vertex {i} bone weight at slot {s} must be finite and non-negative (got {w}).", nameof(sourceVertices));
                    if (bIdx < -1)
                        throw new ArgumentOutOfRangeException(nameof(sourceVertices), $"Vertex {i} has invalid bone index {bIdx} at slot {s}.");
                    if (bIdx == -1 || w == 0f)
                        continue;
                    if (bIdx >= boneCount)
                        throw new ArgumentOutOfRangeException(nameof(sourceVertices), $"Vertex {i} references out-of-range bone index {bIdx}.");

                    int existingIdx = -1;
                    for (int k = 0; k < combined.Count; k++)
                    {
                        if (combined[k].BoneIndex == bIdx)
                        {
                            existingIdx = k;
                            break;
                        }
                    }

                    if (existingIdx >= 0)
                    {
                        var cur = combined[existingIdx];
                        combined[existingIdx] = (cur.BoneIndex, cur.Weight + w, cur.Order);
                    }
                    else
                    {
                        combined.Add((bIdx, w, order++));
                    }
                }

                if (combined.Count > MaxPmxBoneInfluences)
                {
                    combined.Sort(static (a, b) =>
                    {
                        int cmp = b.Weight.CompareTo(a.Weight);
                        return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
                    });

                    double totalWeight = 0d;
                    double droppedWeight = 0d;
                    for (int k = 0; k < combined.Count; k++)
                    {
                        totalWeight += combined[k].Weight;
                        if (k >= MaxPmxBoneInfluences)
                            droppedWeight += combined[k].Weight;
                    }

                    double droppedRatio = totalWeight > 0d && double.IsFinite(totalWeight)
                        ? droppedWeight / totalWeight
                        : 0d;

                    truncatedWeightVertices++;
                    if (droppedRatio > maxDroppedWeightRatio)
                        maxDroppedWeightRatio = droppedRatio;
                    if (droppedRatio >= options.WeightTruncationNoticeThreshold)
                        thresholdExceededVertices++;
                    if (sampledTruncatedVertices.Count < options.MaxSampledVerticesInDiagnostics)
                        sampledTruncatedVertices.Add(i);
                }

                int used = Math.Min(MaxPmxBoneInfluences, combined.Count);
                for (int s = 0; s < used; s++)
                    slots[s] = combined[s].BoneIndex;

                if (used == 0)
                {
                    weightType = PmxVertexWeightType.Bdef1;
                    slots[0] = 0;
                    weights[0] = 1f;
                    zeroWeightFallbacks++;
                    if (v.WeightHint != NeutralVertexWeightHint.Auto)
                        downgradedHints++;
                }
                else if (used == 1)
                {
                    weightType = PmxVertexWeightType.Bdef1;
                    weights[0] = 1f;
                    if (v.WeightHint != NeutralVertexWeightHint.Auto)
                        downgradedHints++;
                }
                else if (used == 2)
                {
                    double sum = combined[0].Weight + combined[1].Weight;
                    float w0 = sum > 0d && double.IsFinite(sum) ? Math.Clamp((float)(combined[0].Weight / sum), 0f, 1f) : 0.5f;
                    weights[0] = w0;
                    weights[1] = 1f - w0;

                    if (v.WeightHint == NeutralVertexWeightHint.Sdef)
                    {
                        ValidateFinite(v.SdefC, $"vertices[{i}].SdefC");
                        ValidateFinite(v.SdefR0, $"vertices[{i}].SdefR0");
                        ValidateFinite(v.SdefR1, $"vertices[{i}].SdefR1");
                        weightType = PmxVertexWeightType.Sdef;
                        sdefC = v.SdefC;
                        sdefR0 = v.SdefR0;
                        sdefR1 = v.SdefR1;
                    }
                    else if (v.WeightHint == NeutralVertexWeightHint.Qdef)
                    {
                        if (isPmx21)
                        {
                            weightType = PmxVertexWeightType.Qdef;
                        }
                        else
                        {
                            weightType = PmxVertexWeightType.Bdef2;
                            downgradedHints++;
                        }
                    }
                    else
                    {
                        weightType = PmxVertexWeightType.Bdef2;
                    }
                }
                else
                {
                    NormalizeTopWeights(combined, used, weights);
                    if (v.WeightHint == NeutralVertexWeightHint.Qdef)
                    {
                        if (isPmx21)
                        {
                            weightType = PmxVertexWeightType.Qdef;
                        }
                        else
                        {
                            weightType = PmxVertexWeightType.Bdef4;
                            downgradedHints++;
                        }
                    }
                    else
                    {
                        weightType = PmxVertexWeightType.Bdef4;
                        if (v.WeightHint == NeutralVertexWeightHint.Sdef)
                            downgradedHints++;
                    }
                }
            }
            else
            {
                weightType = PmxVertexWeightType.Bdef1;
                slots[0] = 0;
                weights[0] = 1f;
                if (v.WeightHint != NeutralVertexWeightHint.Auto)
                    downgradedHints++;
            }

            pmxVertices[i] = new PmxVertex
            {
                Position = v.Position,
                Normal = v.Normal.LengthSquared() > 1e-12f ? Vector3.Normalize(v.Normal) : Vector3.UnitY,
                Uv = v.Uv,
                AdditionalUvs = additionalUvs,
                WeightType = weightType,
                BoneIndices = [slots[0], slots[1], slots[2], slots[3]],
                BoneWeights = [weights[0], weights[1], weights[2], weights[3]],
                SdefC = sdefC,
                SdefR0 = sdefR0,
                SdefR1 = sdefR1,
                EdgeScale = edgeScale
            };
        }

        if (truncatedWeightVertices > 0)
        {
            string sampleText = sampledTruncatedVertices.Count > 0
                ? $" Sample vertices: [{string.Join(", ", sampledTruncatedVertices)}]."
                : string.Empty;
            collector.Add(
                ConversionFidelity.Truncated,
                ConversionDiagnosticCategory.SkinningWeights,
                ConversionDiagnosticCodes.SkinningWeightsTruncated,
                "Vertices.SkinningWeights",
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Truncated >{0} bone influences to top-{0} and renormalized on {1} vertex/vertices (max dropped weight ratio={2:F6}, exceeding threshold {3:F4}: {4}).{5}",
                    MaxPmxBoneInfluences,
                    truncatedWeightVertices,
                    maxDroppedWeightRatio,
                    options.WeightTruncationNoticeThreshold,
                    thresholdExceededVertices,
                    sampleText),
                affectedCount: truncatedWeightVertices,
                maxDeviation: maxDroppedWeightRatio);
        }
        else if (zeroWeightFallbacks == 0)
        {
            collector.Add(
                ConversionFidelity.Preserved,
                ConversionDiagnosticCategory.SkinningWeights,
                ConversionDiagnosticCodes.SkinningWeightsPreserved,
                "Vertices.SkinningWeights",
                $"All {vertexCount} vertices fit within PMX {MaxPmxBoneInfluences}-bone skinning limit without weight truncation.",
                affectedCount: vertexCount);
        }

        if (zeroWeightFallbacks > 0)
        {
            collector.Add(
                ConversionFidelity.Approximated,
                ConversionDiagnosticCategory.SkinningWeights,
                ConversionDiagnosticCodes.SkinningWeightsZeroFallback,
                "Vertices.SkinningWeights",
                $"Assigned {zeroWeightFallbacks} vertex/vertices with zero positive weights to root bone 0 (BDEF1).",
                affectedCount: zeroWeightFallbacks);
        }

        if (downgradedHints > 0)
        {
            collector.Add(
                ConversionFidelity.Approximated,
                ConversionDiagnosticCategory.SkinningWeights,
                ConversionDiagnosticCodes.SkinningWeightHintDowngraded,
                "Vertices.WeightHint",
                $"Downgraded SDEF/QDEF skinning hint to BDEF on {downgradedHints} vertex/vertices due to bone count or PMX 2.0 version limit.",
                affectedCount: downgradedHints);
        }

        return (pmxVertices, headerAdditionalUvCount);
    }

    private static void NormalizeTopWeights(
        List<(int BoneIndex, double Weight, int Order)> combined,
        int used,
        Span<float> weights)
    {
        double sum = 0d;
        for (int s = 0; s < used; s++)
            sum += combined[s].Weight;

        if (sum <= 0d || !double.IsFinite(sum))
        {
            weights[0] = 1f;
            for (int s = 1; s < used; s++)
                weights[s] = 0f;
            return;
        }

        double inv = 1d / sum;
        int dominantSlot = 0;
        float maxWeight = -1f;
        for (int s = 0; s < used; s++)
        {
            float normalized = (float)(combined[s].Weight * inv);
            weights[s] = normalized;
            if (normalized > maxWeight)
            {
                maxWeight = normalized;
                dominantSlot = s;
            }
        }

        float otherSum = 0f;
        for (int s = 0; s < used; s++)
        {
            if (s != dominantSlot)
                otherSum += weights[s];
        }

        if (otherSum <= 1f)
            weights[dominantSlot] = 1f - otherSum;
    }

    private static (PmxTriangle[] Faces, List<PmxMaterial> Materials) ConvertFacesAndMaterials(
        IReadOnlyList<int> indices,
        IReadOnlyList<NeutralMeshMaterial>? sourceMaterials,
        IReadOnlyList<SubmeshMaterialRange>? submeshes,
        int textureCount,
        bool isPmx21,
        NeutralMeshPmxConversionOptions options,
        ConversionDiagnosticCollector collector)
    {
        int totalIndices = indices.Count;
        int totalTriangles = totalIndices / 3;

        if (sourceMaterials is not { Count: > 0 })
        {
            if (submeshes is { Count: > 0 })
                throw new ArgumentException("SubmeshMaterialRanges cannot be supplied when Materials is empty.", nameof(submeshes));

            var defaultFaces = BuildLinearFaces(indices);
            var defaultMat = new PmxMaterial
            {
                Name = "Default",
                EnglishName = "Default",
                Diffuse = Vector4.One,
                Specular = Vector3.Zero,
                SpecularPower = 5f,
                Ambient = new Vector3(0.5f, 0.5f, 0.5f),
                DrawMode = PmxDrawModeFlags.GroundShadow | PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow | PmxDrawModeFlags.DrawEdge,
                EdgeColor = new Vector4(0f, 0f, 0f, 1f),
                EdgeSize = 1f,
                TextureIndex = textureCount > 0 ? 0 : -1,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Separate,
                ToonTextureIndex = -1,
                Memo = string.Empty,
                FaceVertexCount = totalIndices
            };

            collector.Add(
                ConversionFidelity.Approximated,
                ConversionDiagnosticCategory.MaterialPartition,
                ConversionDiagnosticCodes.DefaultMaterialSynthesized,
                "Materials",
                $"Source mesh had no materials; synthesized 1 default material covering all {totalIndices} face indices.",
                affectedCount: totalTriangles);
            return (defaultFaces, [defaultMat]);
        }

        int materialCount = sourceMaterials.Count;
        int[] faceVertexCounts = new int[materialCount];
        PmxTriangle[] pmxFaces;

        if (submeshes is { Count: > 0 })
        {
            var orderedRanges = ValidateAndOrderSubmeshes(submeshes, materialCount, totalIndices);
            bool alreadyMaterialOrdered = true;
            int prevMaterial = -1;
            for (int r = 0; r < orderedRanges.Length; r++)
            {
                var range = orderedRanges[r];
                faceVertexCounts[range.MaterialIndex] = checked(faceVertexCounts[range.MaterialIndex] + range.IndexCount);
                if (range.IndexCount > 0)
                {
                    if (range.MaterialIndex < prevMaterial)
                        alreadyMaterialOrdered = false;
                    prevMaterial = range.MaterialIndex;
                }
            }

            if (alreadyMaterialOrdered)
            {
                pmxFaces = BuildLinearFaces(indices);
                collector.Add(
                    ConversionFidelity.Preserved,
                    ConversionDiagnosticCategory.MaterialPartition,
                    ConversionDiagnosticCodes.MaterialPartitionPreserved,
                    "Materials.FacePartition",
                    $"Preserved per-face material partitioning across {orderedRanges.Length} submesh range(s) and {materialCount} material(s) ({totalIndices} face indices).",
                    affectedCount: materialCount);
            }
            else
            {
                pmxFaces = BuildMaterialGroupedFaces(indices, orderedRanges, materialCount, totalTriangles);
                collector.Add(
                    ConversionFidelity.Preserved,
                    ConversionDiagnosticCategory.MaterialPartition,
                    ConversionDiagnosticCodes.MaterialPartitionReordered,
                    "Materials.FacePartition",
                    $"Stably grouped non-contiguous submesh triangles by material index across {orderedRanges.Length} range(s) and {materialCount} material(s) while conserving all {totalTriangles} triangles and winding.",
                    affectedCount: materialCount);
            }
        }
        else if (materialCount == 1)
        {
            faceVertexCounts[0] = totalIndices;
            pmxFaces = BuildLinearFaces(indices);
            collector.Add(
                ConversionFidelity.Preserved,
                ConversionDiagnosticCategory.MaterialPartition,
                ConversionDiagnosticCodes.MaterialPartitionPreserved,
                "Materials.FacePartition",
                $"Assigned all {totalIndices} face indices to single material '{sourceMaterials[0]?.Name ?? "Material_0"}'.",
                affectedCount: 1);
        }
        else
        {
            if (!options.AllowImplicitSingleMaterialFallback)
            {
                throw new ArgumentException(
                    $"Multi-material mesh ({materialCount} materials) requires explicit SubmeshMaterialRanges when implicit fallback is disabled.",
                    nameof(submeshes));
            }

            faceVertexCounts[0] = totalIndices;
            pmxFaces = BuildLinearFaces(indices);
            collector.Add(
                ConversionFidelity.Lost,
                ConversionDiagnosticCategory.MaterialPartition,
                ConversionDiagnosticCodes.MaterialPartitionFallbackFirst,
                "Materials.FacePartition",
                $"Source mesh provided {materialCount} materials without SubmeshMaterialRanges; assigned all {totalIndices} face indices to material 0 and 0 faces to {materialCount - 1} remaining material(s).",
                affectedCount: materialCount - 1);
        }

        var pmxMaterials = new List<PmxMaterial>(materialCount);
        int pmx21DrawFlagsLostCount = 0;
        int sphereOrToonPreservedCount = 0;

        for (int i = 0; i < materialCount; i++)
        {
            var m = sourceMaterials[i] ?? throw new ArgumentException($"Material at index {i} is null.", nameof(sourceMaterials));
            string name = string.IsNullOrWhiteSpace(m.Name) ? $"Material_{i}" : m.Name;
            ValidateRequiredText(name, $"materials[{i}].Name", $"Material[{i}] name contains NUL characters.");
            ValidateOptionalText(m.EnglishName, $"materials[{i}].EnglishName");
            ValidateOptionalText(m.Memo, $"materials[{i}].Memo");
            ValidateFinite(m.Diffuse, $"materials[{i}].Diffuse");
            ValidateFinite(m.Specular, $"materials[{i}].Specular");
            ValidateFinite(m.Ambient, $"materials[{i}].Ambient");
            if (m.EdgeColor is { } ec) ValidateFinite(ec, $"materials[{i}].EdgeColor");

            if (m.DiffuseTextureIndex < -1 || m.DiffuseTextureIndex >= textureCount)
                throw new ArgumentOutOfRangeException(nameof(sourceMaterials), $"Material '{name}' references invalid diffuse texture index {m.DiffuseTextureIndex}.");
            if (m.SphereTextureIndex < -1 || m.SphereTextureIndex >= textureCount)
                throw new ArgumentOutOfRangeException(nameof(sourceMaterials), $"Material '{name}' references invalid sphere texture index {m.SphereTextureIndex}.");
            if (m.SphereMode is < PmxSphereMode.None or > PmxSphereMode.SubTexture)
                throw new ArgumentOutOfRangeException(nameof(sourceMaterials), $"Material '{name}' has unknown sphere mode {m.SphereMode}.");
            if (m.ToonMode is not (PmxToonMode.Separate or PmxToonMode.Common))
                throw new ArgumentOutOfRangeException(nameof(sourceMaterials), $"Material '{name}' has unknown toon mode {m.ToonMode}.");

            if (m.ToonMode == PmxToonMode.Common)
            {
                if (m.ToonTextureIndex is < 0 or > 9)
                    throw new ArgumentOutOfRangeException(nameof(sourceMaterials), $"Material '{name}' common toon index {m.ToonTextureIndex} must be in [0, 9].");
            }
            else if (m.ToonTextureIndex < -1 || m.ToonTextureIndex >= textureCount)
            {
                throw new ArgumentOutOfRangeException(nameof(sourceMaterials), $"Material '{name}' references invalid toon texture index {m.ToonTextureIndex}.");
            }

            PmxDrawModeFlags drawMode;
            if (m.DrawModeOverride is { } overrideFlags)
            {
                drawMode = overrideFlags;
            }
            else
            {
                drawMode = PmxDrawModeFlags.GroundShadow | PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow;
                if (m.BothFaces) drawMode |= PmxDrawModeFlags.BothFaces;
                if (m.EdgeEnabled) drawMode |= PmxDrawModeFlags.DrawEdge;
            }

            if (!isPmx21 && (drawMode & Pmx21OnlyDrawFlags) != 0)
            {
                drawMode &= ~Pmx21OnlyDrawFlags;
                pmx21DrawFlagsLostCount++;
            }

            if (m.SphereTextureIndex >= 0 || m.SphereMode != PmxSphereMode.None || m.ToonMode == PmxToonMode.Common || m.ToonTextureIndex >= 0)
                sphereOrToonPreservedCount++;

            pmxMaterials.Add(new PmxMaterial
            {
                Name = name,
                EnglishName = m.EnglishName,
                Diffuse = m.Diffuse,
                Specular = m.Specular,
                SpecularPower = MaterialScalar(m.SpecularPower, 5f, nameof(m.SpecularPower), i, collector),
                Ambient = m.Ambient,
                DrawMode = drawMode,
                EdgeColor = m.EdgeColor ?? new Vector4(0f, 0f, 0f, 1f),
                EdgeSize = MaterialScalar(m.EdgeSize, 1f, nameof(m.EdgeSize), i, collector),
                TextureIndex = m.DiffuseTextureIndex,
                SphereTextureIndex = m.SphereTextureIndex,
                SphereMode = m.SphereMode,
                ToonMode = m.ToonMode,
                ToonTextureIndex = m.ToonTextureIndex,
                Memo = m.Memo,
                FaceVertexCount = faceVertexCounts[i]
            });
        }

        if (pmx21DrawFlagsLostCount > 0)
        {
            collector.Add(
                ConversionFidelity.Lost,
                ConversionDiagnosticCategory.TextureAndMaterial,
                ConversionDiagnosticCodes.MaterialDrawFlagsVersionLost,
                "Materials.DrawMode",
                $"Cleared PMX 2.1 draw flags (VertexColor/DrawPoint/DrawLine) on {pmx21DrawFlagsLostCount} material(s) because target is pinned to PMX 2.0.",
                affectedCount: pmx21DrawFlagsLostCount);
        }

        if (sphereOrToonPreservedCount > 0)
        {
            collector.Add(
                ConversionFidelity.Preserved,
                ConversionDiagnosticCategory.TextureAndMaterial,
                ConversionDiagnosticCodes.MaterialTexturesPreserved,
                "Materials.SphereAndToon",
                $"Preserved sphere/toon texture settings on {sphereOrToonPreservedCount} material(s).",
                affectedCount: sphereOrToonPreservedCount);
        }

        return (pmxFaces, pmxMaterials);
    }

    private static float MaterialScalar(
        float value, float fallback, string field, int index, ConversionDiagnosticCollector collector)
    {
        if (float.IsFinite(value) && value >= 0f)
            return value;

        float adjusted = float.IsFinite(value) ? 0f : fallback;
        collector.Add(
            ConversionFidelity.Approximated,
            ConversionDiagnosticCategory.TextureAndMaterial,
            ConversionDiagnosticCodes.MaterialScalarAdjusted,
            $"Materials[{index}].{field}",
            FormattableString.Invariant($"Adjusted {field} from {value:R} to {adjusted:R} for PMX."));
        return adjusted;
    }

    internal static SubmeshMaterialRange[] ValidateAndOrderSubmeshes(
        IReadOnlyList<SubmeshMaterialRange> submeshes,
        int materialCount,
        int totalIndices)
    {
        var ranges = new SubmeshMaterialRange[submeshes.Count];
        for (int i = 0; i < submeshes.Count; i++)
        {
            var r = submeshes[i];
            if ((uint)r.MaterialIndex >= (uint)materialCount)
                throw new ArgumentOutOfRangeException(nameof(submeshes), $"Submesh[{i}] references out-of-range MaterialIndex {r.MaterialIndex} (material count={materialCount}).");
            if (r.IndexStart < 0 || r.IndexStart % 3 != 0)
                throw new ArgumentException($"Submesh[{i}] IndexStart {r.IndexStart} must be a non-negative multiple of 3.", nameof(submeshes));
            if (r.IndexCount < 0 || r.IndexCount % 3 != 0)
                throw new ArgumentException($"Submesh[{i}] IndexCount {r.IndexCount} must be a non-negative multiple of 3.", nameof(submeshes));
            if ((long)r.IndexStart + r.IndexCount > totalIndices)
                throw new ArgumentOutOfRangeException(nameof(submeshes), $"Submesh[{i}] range [{r.IndexStart}, {(long)r.IndexStart + r.IndexCount}) exceeds total index count {totalIndices}.");
            ranges[i] = r;
        }

        Array.Sort(ranges, static (a, b) =>
        {
            int cmp = a.IndexStart.CompareTo(b.IndexStart);
            return cmp != 0 ? cmp : a.IndexCount.CompareTo(b.IndexCount);
        });

        long cursor = 0;
        for (int i = 0; i < ranges.Length; i++)
        {
            var r = ranges[i];
            if (r.IndexCount == 0)
                continue;
            if (r.IndexStart < cursor)
                throw new ArgumentException($"Submesh ranges overlap at index {r.IndexStart} (previous range ended at {cursor}).", nameof(submeshes));
            if (r.IndexStart > cursor)
                throw new ArgumentException($"Submesh ranges have an uncovered gap [{cursor}, {r.IndexStart}).", nameof(submeshes));
            cursor += r.IndexCount;
        }

        if (cursor != totalIndices)
            throw new ArgumentException($"Submesh ranges cover {cursor} indices, expected exact coverage of all {totalIndices} indices.", nameof(submeshes));

        return ranges;
    }

    private static PmxTriangle[] BuildLinearFaces(IReadOnlyList<int> indices)
    {
        var faces = new PmxTriangle[indices.Count / 3];
        for (int i = 0; i < faces.Length; i++)
            faces[i] = new PmxTriangle(indices[i * 3], indices[i * 3 + 1], indices[i * 3 + 2]);
        return faces;
    }

    private static PmxTriangle[] BuildMaterialGroupedFaces(
        IReadOnlyList<int> indices,
        SubmeshMaterialRange[] orderedRanges,
        int materialCount,
        int totalTriangles)
    {
        var faces = new PmxTriangle[totalTriangles];
        int writeCursor = 0;
        for (int matIdx = 0; matIdx < materialCount; matIdx++)
        {
            for (int r = 0; r < orderedRanges.Length; r++)
            {
                var range = orderedRanges[r];
                if (range.MaterialIndex != matIdx || range.IndexCount == 0)
                    continue;
                int end = range.IndexStart + range.IndexCount;
                for (int idx = range.IndexStart; idx < end; idx += 3)
                    faces[writeCursor++] = new PmxTriangle(indices[idx], indices[idx + 1], indices[idx + 2]);
            }
        }
        return faces;
    }

    private static List<PmxRigidBody> ConvertRigidBodies(
        IReadOnlyList<PmxRigidBody>? sourceRigidBodies,
        int boneCount,
        ConversionDiagnosticCollector collector)
    {
        var result = new List<PmxRigidBody>(sourceRigidBodies?.Count ?? 0);
        if (sourceRigidBodies is not { Count: > 0 })
            return result;

        for (int i = 0; i < sourceRigidBodies.Count; i++)
        {
            var rb = sourceRigidBodies[i] ?? throw new ArgumentException($"RigidBody at index {i} is null.", nameof(sourceRigidBodies));
            ValidateOptionalText(rb.Name, $"rigidBodies[{i}].Name");
            ValidateOptionalText(rb.EnglishName, $"rigidBodies[{i}].EnglishName");
            if (rb.BoneIndex < -1 || rb.BoneIndex >= boneCount)
                throw new ArgumentOutOfRangeException(nameof(sourceRigidBodies), $"RigidBody[{i}] references out-of-range BoneIndex {rb.BoneIndex}.");
            if (rb.Group > 15)
                throw new ArgumentOutOfRangeException(nameof(sourceRigidBodies), $"RigidBody[{i}] Group {rb.Group} must be in [0, 15].");
            if (rb.Shape is < PmxRigidBodyShape.Sphere or > PmxRigidBodyShape.Capsule)
                throw new ArgumentOutOfRangeException(nameof(sourceRigidBodies), $"RigidBody[{i}] has unknown shape {rb.Shape}.");
            if (rb.Operation is < PmxRigidBodyOperation.Static or > PmxRigidBodyOperation.DynamicAndBoneMerge)
                throw new ArgumentOutOfRangeException(nameof(sourceRigidBodies), $"RigidBody[{i}] has unknown operation {rb.Operation}.");
            ValidateFinite(rb.ShapeSize, $"rigidBodies[{i}].ShapeSize");
            ValidateFinite(rb.Translation, $"rigidBodies[{i}].Translation");
            ValidateFinite(rb.Rotation, $"rigidBodies[{i}].Rotation");
            ValidateFinite(rb.Mass, $"rigidBodies[{i}].Mass");
            ValidateFinite(rb.TranslationDamping, $"rigidBodies[{i}].TranslationDamping");
            ValidateFinite(rb.RotationDamping, $"rigidBodies[{i}].RotationDamping");
            ValidateFinite(rb.Repulsion, $"rigidBodies[{i}].Repulsion");
            ValidateFinite(rb.Friction, $"rigidBodies[{i}].Friction");
            result.Add(rb);
        }

        collector.Add(
            ConversionFidelity.Preserved,
            ConversionDiagnosticCategory.Physics,
            ConversionDiagnosticCodes.PhysicsRigidBodiesPreserved,
            "Physics.RigidBodies",
            $"Preserved {result.Count} rigid body/bodies.",
            affectedCount: result.Count);
        return result;
    }

    private static List<PmxJoint> ConvertJoints(
        IReadOnlyList<PmxJoint>? sourceJoints,
        int rigidBodyCount,
        bool isPmx21,
        ConversionDiagnosticCollector collector)
    {
        var result = new List<PmxJoint>(sourceJoints?.Count ?? 0);
        if (sourceJoints is not { Count: > 0 })
            return result;

        int droppedForVersion = 0;
        for (int i = 0; i < sourceJoints.Count; i++)
        {
            var j = sourceJoints[i] ?? throw new ArgumentException($"Joint at index {i} is null.", nameof(sourceJoints));
            ValidateOptionalText(j.Name, $"joints[{i}].Name");
            ValidateOptionalText(j.EnglishName, $"joints[{i}].EnglishName");
            if (j.Type is < PmxJointType.SpringDof6 or > PmxJointType.Hinge)
                throw new ArgumentOutOfRangeException(nameof(sourceJoints), $"Joint[{i}] has unknown type {j.Type}.");
            if (j.RigidBodyAIndex < -1 || j.RigidBodyAIndex >= rigidBodyCount)
                throw new ArgumentOutOfRangeException(nameof(sourceJoints), $"Joint[{i}] references out-of-range RigidBodyAIndex {j.RigidBodyAIndex}.");
            if (j.RigidBodyBIndex < -1 || j.RigidBodyBIndex >= rigidBodyCount)
                throw new ArgumentOutOfRangeException(nameof(sourceJoints), $"Joint[{i}] references out-of-range RigidBodyBIndex {j.RigidBodyBIndex}.");
            ValidateFinite(j.Translation, $"joints[{i}].Translation");
            ValidateFinite(j.Rotation, $"joints[{i}].Rotation");
            ValidateFinite(j.TranslationLowerLimit, $"joints[{i}].TranslationLowerLimit");
            ValidateFinite(j.TranslationUpperLimit, $"joints[{i}].TranslationUpperLimit");
            ValidateFinite(j.RotationLowerLimit, $"joints[{i}].RotationLowerLimit");
            ValidateFinite(j.RotationUpperLimit, $"joints[{i}].RotationUpperLimit");
            ValidateFinite(j.SpringTranslationFactor, $"joints[{i}].SpringTranslationFactor");
            ValidateFinite(j.SpringRotationFactor, $"joints[{i}].SpringRotationFactor");

            if (!isPmx21 && j.Type != PmxJointType.SpringDof6)
            {
                droppedForVersion++;
                continue;
            }

            result.Add(j);
        }

        if (droppedForVersion > 0)
        {
            collector.Add(
                ConversionFidelity.Lost,
                ConversionDiagnosticCategory.Physics,
                ConversionDiagnosticCodes.PhysicsJointVersionLost,
                "Physics.Joints",
                $"Omitted {droppedForVersion} extended PMX 2.1 joint(s) because target is pinned to PMX 2.0.",
                affectedCount: droppedForVersion);
        }

        if (result.Count > 0)
        {
            collector.Add(
                ConversionFidelity.Preserved,
                ConversionDiagnosticCategory.Physics,
                ConversionDiagnosticCodes.PhysicsJointsPreserved,
                "Physics.Joints",
                $"Preserved {result.Count} physics joint(s).",
                affectedCount: result.Count);
        }

        return result;
    }

    private static List<PmxSoftBody> ConvertSoftBodies(
        IReadOnlyList<PmxSoftBody>? sourceSoftBodies,
        int materialCount,
        int rigidBodyCount,
        int vertexCount,
        bool isPmx21,
        ConversionDiagnosticCollector collector)
    {
        var result = new List<PmxSoftBody>(sourceSoftBodies?.Count ?? 0);
        if (sourceSoftBodies is not { Count: > 0 })
            return result;

        for (int i = 0; i < sourceSoftBodies.Count; i++)
        {
            var sb = sourceSoftBodies[i] ?? throw new ArgumentException($"SoftBody at index {i} is null.", nameof(sourceSoftBodies));
            ValidateOptionalText(sb.Name, $"softBodies[{i}].Name");
            ValidateOptionalText(sb.EnglishName, $"softBodies[{i}].EnglishName");
            if (sb.Type is not (PmxSoftBodyType.TriMesh or PmxSoftBodyType.Rope))
                throw new ArgumentOutOfRangeException(nameof(sourceSoftBodies), $"SoftBody[{i}] has unknown type {sb.Type}.");
            if (sb.MaterialIndex < -1 || sb.MaterialIndex >= materialCount)
                throw new ArgumentOutOfRangeException(nameof(sourceSoftBodies), $"SoftBody[{i}] references out-of-range MaterialIndex {sb.MaterialIndex}.");
            if (sb.Group > 15)
                throw new ArgumentOutOfRangeException(nameof(sourceSoftBodies), $"SoftBody[{i}] Group {sb.Group} must be in [0, 15].");
            ValidateFinite(sb.TotalMass, $"softBodies[{i}].TotalMass");
            ValidateFinite(sb.CollisionMargin, $"softBodies[{i}].CollisionMargin");
            ValidateSoftBodyConfig(sb, i);
            ArgumentNullException.ThrowIfNull(sb.Anchors, $"softBodies[{i}].Anchors");
            ArgumentNullException.ThrowIfNull(sb.PinVertexIndices, $"softBodies[{i}].PinVertexIndices");

            foreach (var anchor in sb.Anchors)
            {
                if (anchor.RigidBodyIndex < -1 || anchor.RigidBodyIndex >= rigidBodyCount)
                    throw new ArgumentOutOfRangeException(nameof(sourceSoftBodies), $"SoftBody[{i}] anchor references out-of-range RigidBodyIndex {anchor.RigidBodyIndex}.");
                if ((uint)anchor.VertexIndex >= (uint)vertexCount)
                    throw new ArgumentOutOfRangeException(nameof(sourceSoftBodies), $"SoftBody[{i}] anchor references out-of-range VertexIndex {anchor.VertexIndex}.");
            }

            foreach (int pin in sb.PinVertexIndices)
            {
                if ((uint)pin >= (uint)vertexCount)
                    throw new ArgumentOutOfRangeException(nameof(sourceSoftBodies), $"SoftBody[{i}] pin references out-of-range VertexIndex {pin}.");
            }
        }

        if (!isPmx21)
        {
            collector.Add(
                ConversionFidelity.Lost,
                ConversionDiagnosticCategory.Physics,
                ConversionDiagnosticCodes.PhysicsSoftBodyVersionLost,
                "Physics.SoftBodies",
                $"Omitted {sourceSoftBodies.Count} soft body/bodies because PMX 2.0 does not support soft bodies.",
                affectedCount: sourceSoftBodies.Count);
            return result;
        }

        result.AddRange(sourceSoftBodies);
        collector.Add(
            ConversionFidelity.Preserved,
            ConversionDiagnosticCategory.Physics,
            ConversionDiagnosticCodes.PhysicsSoftBodiesPreserved,
            "Physics.SoftBodies",
            $"Preserved {result.Count} soft body/bodies (PMX 2.1).",
            affectedCount: result.Count);
        return result;
    }

    private static (List<PmxMorph> Morphs, int[] OldToNewMorphIndex) ConvertMorphs(
        IReadOnlyList<NeutralMeshMorph>? sourceMorphs,
        int vertexCount,
        int boneCount,
        int materialCount,
        int rigidBodyCount,
        int additionalUvCount,
        bool isPmx21,
        ConversionDiagnosticCollector collector)
    {
        if (sourceMorphs is not { Count: > 0 })
            return ([], Array.Empty<int>());

        int sourceCount = sourceMorphs.Count;
        int[] oldToNew = new int[sourceCount];
        Array.Fill(oldToNew, -1);

        var keptIndices = new List<int>(sourceCount);
        var keptTypes = new List<PmxMorphType>(sourceCount);
        var keptHasExtraInactivePayload = new List<bool>(sourceCount);

        // Pass 1: classify morphs into kept vs lost and assign contiguous target indices.
        for (int i = 0; i < sourceCount; i++)
        {
            var m = sourceMorphs[i] ?? throw new ArgumentException($"Morph at index {i} is null.", nameof(sourceMorphs));
            ValidateRequiredText(m.Name, $"morphs[{i}].Name", $"Morph at index {i} requires a non-empty name without NUL characters.");
            ValidateOptionalText(m.EnglishName, $"morphs[{i}].EnglishName");
            string target = $"Morph[{m.Name}]";

            if (m.MorphTypeCode > (byte)PmxMorphType.Impulse)
            {
                collector.Add(
                    ConversionFidelity.Lost,
                    ConversionDiagnosticCategory.Morph,
                    ConversionDiagnosticCodes.MorphUnsupportedTypeLost,
                    target,
                    $"Morph '{m.Name}' has unsupported morph type code {m.MorphTypeCode} and was omitted.");
                continue;
            }

            var morphType = (PmxMorphType)m.MorphTypeCode;
            if (!isPmx21 && morphType is PmxMorphType.Flip or PmxMorphType.Impulse)
            {
                collector.Add(
                    ConversionFidelity.Lost,
                    ConversionDiagnosticCategory.Morph,
                    ConversionDiagnosticCodes.MorphVersionIncompatibleLost,
                    target,
                    $"Morph '{m.Name}' ({morphType}) requires PMX 2.1 and was omitted because target is pinned to PMX 2.0.");
                continue;
            }

            if (m.HasUnmappedSourcePayload || !HasCompatiblePayload(m, morphType, out bool hasExtraInactivePayload))
            {
                collector.Add(
                    ConversionFidelity.Lost,
                    ConversionDiagnosticCategory.Morph,
                    ConversionDiagnosticCodes.MorphPayloadMismatchLost,
                    target,
                    $"Morph '{m.Name}' declares type '{morphType}' but lacks a compatible typed payload; omitted instead of coercing to Position.");
                continue;
            }

            if (hasExtraInactivePayload)
            {
                collector.Add(
                    ConversionFidelity.Lost,
                    ConversionDiagnosticCategory.Morph,
                    ConversionDiagnosticCodes.MorphPayloadMismatchLost,
                    target,
                    $"Morph '{m.Name}' ({morphType}) also contained inactive offsets for other morph categories that PMX cannot store simultaneously.");
            }

            oldToNew[i] = keptIndices.Count;
            keptIndices.Add(i);
            keptTypes.Add(morphType);
            keptHasExtraInactivePayload.Add(hasExtraInactivePayload);
        }

        // Pass 2: validate offsets, remap Group/Flip indices, and emit PmxMorph instances.
        var pmxMorphs = new List<PmxMorph>(keptIndices.Count);
        for (int k = 0; k < keptIndices.Count; k++)
        {
            int srcIdx = keptIndices[k];
            var m = sourceMorphs[srcIdx]!;
            var morphType = keptTypes[k];
            bool degraded = keptHasExtraInactivePayload[k];
            string target = $"Morph[{m.Name}]";

            switch (morphType)
            {
                case PmxMorphType.Position:
                {
                    var offsets = new List<PmxMorph.PositionOffset>(m.PositionOffsets?.Count ?? 0);
                    if (m.PositionOffsets is not null)
                    {
                        for (int j = 0; j < m.PositionOffsets.Count; j++)
                        {
                            var o = m.PositionOffsets[j];
                            if ((uint)o.VertexIndex >= (uint)vertexCount)
                                throw new ArgumentOutOfRangeException(nameof(sourceMorphs), $"Morph '{m.Name}' references out-of-range vertex {o.VertexIndex}.");
                            ValidateFinite(o.Position, $"morphs[{srcIdx}].PositionOffsets[{j}]");
                            offsets.Add(o);
                        }
                    }

                    pmxMorphs.Add(new PmxMorph
                    {
                        Name = m.Name,
                        EnglishName = m.EnglishName,
                        ControlPanel = m.ControlPanel,
                        Type = PmxMorphType.Position,
                        PositionOffsets = offsets
                    });
                    break;
                }

                case PmxMorphType.Bone:
                {
                    var offsets = new List<PmxMorph.BoneOffset>(m.BoneOffsets?.Count ?? 0);
                    if (m.BoneOffsets is not null)
                    {
                        for (int j = 0; j < m.BoneOffsets.Count; j++)
                        {
                            var o = m.BoneOffsets[j];
                            if (o.BoneIndex < -1 || o.BoneIndex >= boneCount)
                                throw new ArgumentOutOfRangeException(nameof(sourceMorphs), $"Morph '{m.Name}' references out-of-range bone {o.BoneIndex}.");
                            ValidateFinite(o.Position, $"morphs[{srcIdx}].BoneOffsets[{j}].Position");
                            ValidateFinite(o.Rotation, $"morphs[{srcIdx}].BoneOffsets[{j}].Rotation");
                            offsets.Add(o);
                        }
                    }

                    pmxMorphs.Add(new PmxMorph
                    {
                        Name = m.Name,
                        EnglishName = m.EnglishName,
                        ControlPanel = m.ControlPanel,
                        Type = PmxMorphType.Bone,
                        BoneOffsets = offsets
                    });
                    break;
                }

                case >= PmxMorphType.Uv and <= PmxMorphType.AdditionalUv4:
                {
                    var offsets = new List<PmxMorph.UvOffset>(m.UvOffsets?.Count ?? 0);
                    if (m.UvOffsets is not null)
                    {
                        for (int j = 0; j < m.UvOffsets.Count; j++)
                        {
                            var o = m.UvOffsets[j];
                            if ((uint)o.VertexIndex >= (uint)vertexCount)
                                throw new ArgumentOutOfRangeException(nameof(sourceMorphs), $"Morph '{m.Name}' references out-of-range vertex {o.VertexIndex}.");
                            ValidateFinite(o.Uv, $"morphs[{srcIdx}].UvOffsets[{j}].Uv");
                            offsets.Add(o);
                        }
                    }

                    int requiredAdditionalChannel = morphType - PmxMorphType.Uv;
                    if (requiredAdditionalChannel > additionalUvCount)
                    {
                        degraded = true;
                        collector.Add(
                            ConversionFidelity.Approximated,
                            ConversionDiagnosticCategory.Morph,
                            ConversionDiagnosticCodes.MorphAdditionalUvChannelMissing,
                            target,
                            $"Morph '{m.Name}' targets {morphType} while vertices define only {additionalUvCount} additional UV channel(s).");
                    }

                    pmxMorphs.Add(new PmxMorph
                    {
                        Name = m.Name,
                        EnglishName = m.EnglishName,
                        ControlPanel = m.ControlPanel,
                        Type = morphType,
                        UvOffsets = offsets
                    });
                    break;
                }

                case PmxMorphType.Material:
                {
                    var offsets = new List<PmxMorph.MaterialOffset>(m.MaterialOffsets?.Count ?? 0);
                    if (m.MaterialOffsets is not null)
                    {
                        for (int j = 0; j < m.MaterialOffsets.Count; j++)
                        {
                            var o = m.MaterialOffsets[j];
                            if (o.MaterialIndex < -1 || o.MaterialIndex >= materialCount)
                                throw new ArgumentOutOfRangeException(nameof(sourceMorphs), $"Morph '{m.Name}' references out-of-range material {o.MaterialIndex}.");
                            if (o.Operation is not (PmxMaterialMorphOperation.Multiply or PmxMaterialMorphOperation.Add))
                                throw new ArgumentOutOfRangeException(nameof(sourceMorphs), $"Morph '{m.Name}' has unknown material morph operation {o.Operation}.");
                            ValidateFinite(o.Diffuse, $"morphs[{srcIdx}].MaterialOffsets[{j}].Diffuse");
                            ValidateFinite(o.Specular, $"morphs[{srcIdx}].MaterialOffsets[{j}].Specular");
                            ValidateFinite(o.SpecularPower, $"morphs[{srcIdx}].MaterialOffsets[{j}].SpecularPower");
                            ValidateFinite(o.Ambient, $"morphs[{srcIdx}].MaterialOffsets[{j}].Ambient");
                            ValidateFinite(o.EdgeColor, $"morphs[{srcIdx}].MaterialOffsets[{j}].EdgeColor");
                            ValidateFinite(o.EdgeSize, $"morphs[{srcIdx}].MaterialOffsets[{j}].EdgeSize");
                            ValidateFinite(o.TextureFactor, $"morphs[{srcIdx}].MaterialOffsets[{j}].TextureFactor");
                            ValidateFinite(o.SphereTextureFactor, $"morphs[{srcIdx}].MaterialOffsets[{j}].SphereTextureFactor");
                            ValidateFinite(o.ToonTextureFactor, $"morphs[{srcIdx}].MaterialOffsets[{j}].ToonTextureFactor");
                            offsets.Add(o);
                        }
                    }

                    pmxMorphs.Add(new PmxMorph
                    {
                        Name = m.Name,
                        EnglishName = m.EnglishName,
                        ControlPanel = m.ControlPanel,
                        Type = PmxMorphType.Material,
                        MaterialOffsets = offsets
                    });
                    break;
                }

                case PmxMorphType.Group:
                case PmxMorphType.Flip:
                {
                    var remapped = new List<PmxMorph.GroupOffset>(m.GroupOffsets?.Count ?? 0);
                    int droppedRefs = 0;
                    if (m.GroupOffsets is not null)
                    {
                        for (int j = 0; j < m.GroupOffsets.Count; j++)
                        {
                            var o = m.GroupOffsets[j];
                            if ((uint)o.MorphIndex >= (uint)sourceCount)
                                throw new ArgumentOutOfRangeException(nameof(sourceMorphs), $"Morph '{m.Name}' references out-of-range target morph {o.MorphIndex}.");
                            if (o.MorphIndex == srcIdx)
                                throw new ArgumentException($"Morph '{m.Name}' ({morphType}) cannot reference itself (morph index {srcIdx}).", nameof(sourceMorphs));
                            ValidateFinite(o.Weight, $"morphs[{srcIdx}].GroupOffsets[{j}].Weight");
                            int mapped = oldToNew[o.MorphIndex];
                            if (mapped < 0)
                            {
                                droppedRefs++;
                                continue;
                            }
                            remapped.Add(new PmxMorph.GroupOffset(mapped, o.Weight));
                        }
                    }

                    if (droppedRefs > 0)
                    {
                        degraded = true;
                        collector.Add(
                            ConversionFidelity.Truncated,
                            ConversionDiagnosticCategory.Morph,
                            ConversionDiagnosticCodes.MorphTargetRemapTruncated,
                            target,
                            $"Morph '{m.Name}' ({morphType}) dropped {droppedRefs} reference(s) to omitted child morph(s).",
                            affectedCount: droppedRefs);
                    }

                    pmxMorphs.Add(morphType == PmxMorphType.Group
                        ? new PmxMorph
                        {
                            Name = m.Name,
                            EnglishName = m.EnglishName,
                            ControlPanel = m.ControlPanel,
                            Type = PmxMorphType.Group,
                            GroupOffsets = remapped
                        }
                        : new PmxMorph
                        {
                            Name = m.Name,
                            EnglishName = m.EnglishName,
                            ControlPanel = m.ControlPanel,
                            Type = PmxMorphType.Flip,
                            FlipOffsets = remapped
                        });
                    break;
                }

                case PmxMorphType.Impulse:
                {
                    var offsets = new List<PmxMorph.ImpulseOffset>(m.ImpulseOffsets?.Count ?? 0);
                    if (m.ImpulseOffsets is not null)
                    {
                        for (int j = 0; j < m.ImpulseOffsets.Count; j++)
                        {
                            var o = m.ImpulseOffsets[j];
                            if ((uint)o.RigidBodyIndex >= (uint)rigidBodyCount)
                                throw new ArgumentOutOfRangeException(nameof(sourceMorphs), $"Morph '{m.Name}' references out-of-range rigid body {o.RigidBodyIndex}.");
                            ValidateFinite(o.TranslationVelocity, $"morphs[{srcIdx}].ImpulseOffsets[{j}].TranslationVelocity");
                            ValidateFinite(o.RotationTorque, $"morphs[{srcIdx}].ImpulseOffsets[{j}].RotationTorque");
                            offsets.Add(o);
                        }
                    }

                    pmxMorphs.Add(new PmxMorph
                    {
                        Name = m.Name,
                        EnglishName = m.EnglishName,
                        ControlPanel = m.ControlPanel,
                        Type = PmxMorphType.Impulse,
                        ImpulseOffsets = offsets
                    });
                    break;
                }
            }

            if (!degraded)
            {
                collector.Add(
                    ConversionFidelity.Preserved,
                    ConversionDiagnosticCategory.Morph,
                    ConversionDiagnosticCodes.MorphPreserved,
                    target,
                    $"Preserved morph '{m.Name}' as {morphType}.");
            }
        }

        ValidateMorphReferenceGraphAcyclic(pmxMorphs);

        return (pmxMorphs, oldToNew);
    }

    private static void ValidateMorphReferenceGraphAcyclic(List<PmxMorph> pmxMorphs)
    {
        int count = pmxMorphs.Count;
        if (count == 0)
            return;

        byte[] state = new byte[count]; // 0 = unvisited, 1 = visiting, 2 = visited
        var stack = new Stack<(int NodeIndex, int EdgeIndex)>();

        for (int start = 0; start < count; start++)
        {
            if (state[start] != 0)
                continue;

            var startOffsets = GetChildMorphOffsets(pmxMorphs[start]);
            if (startOffsets is not { Count: > 0 })
            {
                state[start] = 2;
                continue;
            }

            state[start] = 1;
            stack.Push((start, 0));

            while (stack.Count > 0)
            {
                var (node, edgeIdx) = stack.Pop();
                var offsets = GetChildMorphOffsets(pmxMorphs[node]);
                if (offsets is null || edgeIdx >= offsets.Count)
                {
                    state[node] = 2;
                    continue;
                }

                stack.Push((node, edgeIdx + 1));
                int child = offsets[edgeIdx].MorphIndex;
                if (state[child] == 1)
                {
                    throw new ArgumentException(
                        $"Morph '{pmxMorphs[node].Name}' ({pmxMorphs[node].Type}) introduces a circular morph reference cycle involving morph '{pmxMorphs[child].Name}' ({pmxMorphs[child].Type}).",
                        "sourceMorphs");
                }

                if (state[child] == 0)
                {
                    var childOffsets = GetChildMorphOffsets(pmxMorphs[child]);
                    if (childOffsets is { Count: > 0 })
                    {
                        state[child] = 1;
                        stack.Push((child, 0));
                    }
                    else
                    {
                        state[child] = 2;
                    }
                }
            }
        }
    }

    private static IReadOnlyList<PmxMorph.GroupOffset>? GetChildMorphOffsets(PmxMorph morph)
        => morph.Type switch
        {
            PmxMorphType.Group => morph.GroupOffsets,
            PmxMorphType.Flip => morph.FlipOffsets,
            _ => null
        };

    private static bool HasCompatiblePayload(
        NeutralMeshMorph morph,
        PmxMorphType morphType,
        out bool hasExtraInactivePayload)
    {
        bool hasGroup = morph.GroupOffsets is { Count: > 0 };
        bool hasPosition = morph.PositionOffsets is { Count: > 0 };
        bool hasBone = morph.BoneOffsets is { Count: > 0 };
        bool hasUv = morph.UvOffsets is { Count: > 0 };
        bool hasMaterial = morph.MaterialOffsets is { Count: > 0 };
        bool hasImpulse = morph.ImpulseOffsets is { Count: > 0 };

        bool activeSupplied = morphType switch
        {
            PmxMorphType.Group or PmxMorphType.Flip => morph.GroupOffsets is not null,
            PmxMorphType.Position => morph.PositionOffsets is not null,
            PmxMorphType.Bone => morph.BoneOffsets is not null,
            >= PmxMorphType.Uv and <= PmxMorphType.AdditionalUv4 => morph.UvOffsets is not null,
            PmxMorphType.Material => morph.MaterialOffsets is not null,
            PmxMorphType.Impulse => morph.ImpulseOffsets is not null,
            _ => false
        };

        hasExtraInactivePayload = morphType switch
        {
            PmxMorphType.Group or PmxMorphType.Flip => hasPosition || hasBone || hasUv || hasMaterial || hasImpulse,
            PmxMorphType.Position => hasGroup || hasBone || hasUv || hasMaterial || hasImpulse,
            PmxMorphType.Bone => hasGroup || hasPosition || hasUv || hasMaterial || hasImpulse,
            >= PmxMorphType.Uv and <= PmxMorphType.AdditionalUv4 => hasGroup || hasPosition || hasBone || hasMaterial || hasImpulse,
            PmxMorphType.Material => hasGroup || hasPosition || hasBone || hasUv || hasImpulse,
            PmxMorphType.Impulse => hasGroup || hasPosition || hasBone || hasUv || hasMaterial,
            _ => true
        };

        // If the expected typed payload was not provided at all, reject whenever a different payload was supplied.
        if (!activeSupplied && hasExtraInactivePayload)
            return false;

        return true;
    }

    private static List<PmxDisplayFrame> ConvertDisplayFrames(
        IReadOnlyList<PmxDisplayFrame>? sourceFrames,
        int boneCount,
        int[] oldToNewMorphIndex,
        ConversionDiagnosticCollector collector)
    {
        var result = new List<PmxDisplayFrame>(sourceFrames?.Count ?? 0);
        if (sourceFrames is not { Count: > 0 })
            return result;

        int droppedMorphTargets = 0;
        for (int i = 0; i < sourceFrames.Count; i++)
        {
            var frame = sourceFrames[i] ?? throw new ArgumentException($"DisplayFrame at index {i} is null.", nameof(sourceFrames));
            ValidateOptionalText(frame.Name, $"displayFrames[{i}].Name");
            ValidateOptionalText(frame.EnglishName, $"displayFrames[{i}].EnglishName");
            if (frame.Type is not (PmxDisplayFrameType.Default or PmxDisplayFrameType.Special))
                throw new ArgumentOutOfRangeException(nameof(sourceFrames), $"DisplayFrame[{i}] has unknown type {frame.Type}.");
            ArgumentNullException.ThrowIfNull(frame.Targets, $"displayFrames[{i}].Targets");

            var targets = new List<PmxDisplayTarget>(frame.Targets.Count);
            foreach (var t in frame.Targets)
            {
                if (t.Type == PmxDisplayTargetType.Bone)
                {
                    if (t.Index < -1 || t.Index >= boneCount)
                        throw new ArgumentOutOfRangeException(nameof(sourceFrames), $"DisplayFrame[{i}] references out-of-range bone {t.Index}.");
                    targets.Add(t);
                }
                else if (t.Type == PmxDisplayTargetType.Morph)
                {
                    if (t.Index < -1 || t.Index >= oldToNewMorphIndex.Length)
                        throw new ArgumentOutOfRangeException(nameof(sourceFrames), $"DisplayFrame[{i}] references out-of-range morph {t.Index}.");
                    if (t.Index == -1)
                    {
                        targets.Add(t);
                    }
                    else
                    {
                        int mapped = oldToNewMorphIndex[t.Index];
                        if (mapped >= 0)
                            targets.Add(new PmxDisplayTarget(PmxDisplayTargetType.Morph, mapped));
                        else
                            droppedMorphTargets++;
                    }
                }
                else
                {
                    throw new ArgumentOutOfRangeException(nameof(sourceFrames), $"DisplayFrame[{i}] has unknown target type {t.Type}.");
                }
            }

            result.Add(new PmxDisplayFrame
            {
                Name = frame.Name,
                EnglishName = frame.EnglishName,
                Type = frame.Type,
                Targets = targets
            });
        }

        if (droppedMorphTargets > 0)
        {
            collector.Add(
                ConversionFidelity.Truncated,
                ConversionDiagnosticCategory.Morph,
                ConversionDiagnosticCodes.DisplayFrameTargetDropped,
                "DisplayFrames",
                $"Removed {droppedMorphTargets} display-frame morph target(s) referencing omitted morph(s).",
                affectedCount: droppedMorphTargets);
        }
        else
        {
            collector.Add(
                ConversionFidelity.Preserved,
                ConversionDiagnosticCategory.SkeletonAndIk,
                ConversionDiagnosticCodes.DisplayFramesPreserved,
                "DisplayFrames",
                $"Preserved {result.Count} display frame(s).",
                affectedCount: result.Count);
        }
        return result;
    }

    private static void RecordUnmappedFeatures(
        IReadOnlyList<UnmappedFeatureDescriptor>? unmappedFeatures,
        ConversionSourceMetadata? sourceMetadata,
        ConversionDiagnosticCollector collector)
    {
        if (unmappedFeatures is not { Count: > 0 })
            return;

        for (int i = 0; i < unmappedFeatures.Count; i++)
        {
            var feature = unmappedFeatures[i] ?? throw new ArgumentException($"UnmappedFeature at index {i} is null.", nameof(unmappedFeatures));
            ValidateRequiredText(feature.FeatureId, $"unmappedFeatures[{i}].FeatureId", "FeatureId must be non-empty.");
            ValidateRequiredText(feature.Description, $"unmappedFeatures[{i}].Description", "Description must be non-empty.");
            if (feature.Category is < ConversionDiagnosticCategory.Topology or > ConversionDiagnosticCategory.SourceMetadata)
                throw new ArgumentOutOfRangeException(nameof(unmappedFeatures), $"UnmappedFeature[{i}] has unknown category {feature.Category}.");
            if (feature.Fidelity is < ConversionFidelity.Preserved or > ConversionFidelity.Lost)
                throw new ArgumentOutOfRangeException(nameof(unmappedFeatures), $"UnmappedFeature[{i}] has unknown fidelity {feature.Fidelity}.");
            if (feature.Fidelity == ConversionFidelity.Preserved)
                throw new ArgumentException(
                    $"UnmappedFeature '{feature.FeatureId}' cannot be preserved in PMX, even when its source extension is retained.",
                    nameof(unmappedFeatures));
            if (feature.RetainedInExtensions &&
                (sourceMetadata is null || !sourceMetadata.TryGetExtension(feature.FeatureId, out var payload) || payload is not { ByteLength: > 0 }))
            {
                throw new ArgumentException(
                    $"UnmappedFeature '{feature.FeatureId}' marks RetainedInExtensions=true, but SourceMetadata has no nonempty extension with that ID.",
                    nameof(unmappedFeatures));
            }

            string code = feature.Category switch
            {
                ConversionDiagnosticCategory.Physics => ConversionDiagnosticCodes.PhysicsExternalFeatureLost,
                ConversionDiagnosticCategory.SkeletonAndIk => ConversionDiagnosticCodes.SkeletonFeatureLost,
                _ => ConversionDiagnosticCodes.UnmappedFeatureLost
            };

            collector.Add(
                feature.Fidelity,
                feature.Category,
                code,
                feature.FeatureId,
                feature.Description,
                recoverableFromSourceMetadata: feature.RetainedInExtensions);
        }
    }

    private static ConversionSourceMetadata? RecordAndCloneSourceMetadata(
        ConversionSourceMetadata? metadata,
        ConversionDiagnosticCollector collector)
    {
        if (metadata is null)
            return null;

        var cloned = new ConversionSourceMetadata(
            metadata.SourceFormat,
            metadata.LogicalAssetName,
            metadata.SourceFormatVersion,
            metadata.SourceContentSha256,
            metadata.SourceByteLength,
            metadata.Attributes,
            metadata.ProprietaryExtensions);

        collector.Add(
            ConversionFidelity.Preserved,
            ConversionDiagnosticCategory.SourceMetadata,
            ConversionDiagnosticCodes.SourceMetadataRetained,
            cloned.LogicalAssetName,
            $"Retained source metadata for '{cloned.LogicalAssetName}' ({cloned.SourceFormat}).",
            recoverableFromSourceMetadata: true);

        foreach (var ext in cloned.ProprietaryExtensions)
        {
            collector.Add(
                ConversionFidelity.Preserved,
                ConversionDiagnosticCategory.ProprietaryExtension,
                ConversionDiagnosticCodes.ProprietaryExtensionRetained,
                $"Extension[{ext.ExtensionId}]",
                $"Retained proprietary extension '{ext.ExtensionId}' ({ext.ByteLength} byte(s), {ext.MediaType}) for lossless recovery.",
                recoverableFromSourceMetadata: true);
        }

        return cloned;
    }

    private static byte[] ConvertTextureToRgba8(NeutralMeshTexture tex, out bool isFloatFormat)
    {
        if (tex.Width is < 1 or > 4096 || tex.Height is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(tex), $"Texture '{tex.Name}' dimensions must be in [1, 4096].");
        int pixelCount = checked(tex.Width * tex.Height);
        var src = tex.Pixels.Span;
        byte[] rgba = new byte[checked(pixelCount * 4)];
        isFloatFormat = false;

        switch (tex.Format)
        {
            case NeutralPixelFormat.Rgba8Unorm:
            case NeutralPixelFormat.Rgba8UnormSrgb:
                if (src.Length != rgba.Length)
                    throw new ArgumentException($"Texture '{tex.Name}' RGBA8 byte length {src.Length} does not match {rgba.Length}.", nameof(tex));
                src.CopyTo(rgba);
                break;

            case NeutralPixelFormat.R8Unorm:
                if (src.Length != pixelCount)
                    throw new ArgumentException($"Texture '{tex.Name}' R8 byte length {src.Length} does not match {pixelCount}.", nameof(tex));
                for (int i = 0; i < pixelCount; i++)
                {
                    byte v = src[i];
                    int dst = i * 4;
                    rgba[dst] = v;
                    rgba[dst + 1] = v;
                    rgba[dst + 2] = v;
                    rgba[dst + 3] = 255;
                }
                break;

            case NeutralPixelFormat.Rgba16Float:
                if (src.Length != checked(pixelCount * 8))
                    throw new ArgumentException($"Texture '{tex.Name}' RGBA16F byte length {src.Length} does not match {pixelCount * 8}.", nameof(tex));
                isFloatFormat = true;
                for (int i = 0; i < pixelCount * 4; i++)
                {
                    float f = (float)BinaryPrimitives.ReadHalfLittleEndian(src.Slice(i * 2, 2));
                    rgba[i] = FloatToByte(f);
                }
                break;

            case NeutralPixelFormat.Rgba32Float:
                if (src.Length != checked(pixelCount * 16))
                    throw new ArgumentException($"Texture '{tex.Name}' RGBA32F byte length {src.Length} does not match {pixelCount * 16}.", nameof(tex));
                isFloatFormat = true;
                for (int i = 0; i < pixelCount * 4; i++)
                {
                    float f = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(i * 4, 4));
                    rgba[i] = FloatToByte(f);
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(tex), $"Unsupported pixel format {tex.Format}.");
        }

        return rgba;
    }

    private static byte FloatToByte(float value)
    {
        if (!float.IsFinite(value)) return 0;
        return (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);
    }

    private static void ValidateOptions(NeutralMeshPmxConversionOptions options)
    {
        if (options.TargetVersionPolicy is < PmxTargetVersionPolicy.Auto or > PmxTargetVersionPolicy.Pmx21)
            throw new ArgumentOutOfRangeException(nameof(options), $"Unknown TargetVersionPolicy {options.TargetVersionPolicy}.");
        if (options.TextEncoding is not (PmxTextEncoding.Utf8 or PmxTextEncoding.Utf16LittleEndian))
            throw new ArgumentOutOfRangeException(nameof(options), $"Unsupported TextEncoding {options.TextEncoding}.");
        if (!float.IsFinite(options.WeightTruncationNoticeThreshold) || options.WeightTruncationNoticeThreshold is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(options), "WeightTruncationNoticeThreshold must be finite and in [0, 1].");
        if (options.MaxSampledVerticesInDiagnostics < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxSampledVerticesInDiagnostics must be non-negative.");
    }

    private static void ValidateSoftBodyConfig(PmxSoftBody sb, int index)
    {
        var c = sb.Config;
        ValidateFinite(c.Vcf, $"softBodies[{index}].Config.Vcf");
        ValidateFinite(c.Dp, $"softBodies[{index}].Config.Dp");
        ValidateFinite(c.Dg, $"softBodies[{index}].Config.Dg");
        ValidateFinite(c.Lf, $"softBodies[{index}].Config.Lf");
        ValidateFinite(c.Pr, $"softBodies[{index}].Config.Pr");
        ValidateFinite(c.Vc, $"softBodies[{index}].Config.Vc");
        ValidateFinite(c.Df, $"softBodies[{index}].Config.Df");
        ValidateFinite(c.Mt, $"softBodies[{index}].Config.Mt");
        ValidateFinite(c.Chr, $"softBodies[{index}].Config.Chr");
        ValidateFinite(c.Khr, $"softBodies[{index}].Config.Khr");
        ValidateFinite(c.Shr, $"softBodies[{index}].Config.Shr");
        ValidateFinite(c.Ahr, $"softBodies[{index}].Config.Ahr");
        var cl = sb.ClusterConfig;
        ValidateFinite(cl.SrhrCl, $"softBodies[{index}].ClusterConfig.SrhrCl");
        ValidateFinite(cl.SkhrCl, $"softBodies[{index}].ClusterConfig.SkhrCl");
        ValidateFinite(cl.SshrCl, $"softBodies[{index}].ClusterConfig.SshrCl");
        ValidateFinite(cl.SrSpltCl, $"softBodies[{index}].ClusterConfig.SrSpltCl");
        ValidateFinite(cl.SkSpltCl, $"softBodies[{index}].ClusterConfig.SkSpltCl");
        ValidateFinite(cl.SsSpltCl, $"softBodies[{index}].ClusterConfig.SsSpltCl");
        var m = sb.MaterialConfig;
        ValidateFinite(m.Lst, $"softBodies[{index}].MaterialConfig.Lst");
        ValidateFinite(m.Ast, $"softBodies[{index}].MaterialConfig.Ast");
        ValidateFinite(m.Vst, $"softBodies[{index}].MaterialConfig.Vst");
    }

    private static int UnsignedIndexWidth(int count) => count <= 255 ? 1 : count <= 65535 ? 2 : 4;

    private static int SignedIndexWidth(int count) => count <= 127 ? 1 : count <= 32767 ? 2 : 4;

    private static void ValidateRequiredText(string? text, string paramName, string message)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0'))
            throw new ArgumentException(message, paramName);
    }

    private static void ValidateOptionalText(string? text, string paramName)
    {
        if (text is null || text.Contains('\0'))
            throw new ArgumentException($"{paramName} cannot be null or contain NUL characters.", paramName);
    }

    private static void ValidateFinite(float v, string name)
    {
        if (!float.IsFinite(v))
            throw new ArgumentException($"{name} must be finite.", name);
    }

    private static void ValidateFinite(Vector2 v, string name)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y))
            throw new ArgumentException($"{name} must have finite components.", name);
    }

    private static void ValidateFinite(Vector3 v, string name)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
            throw new ArgumentException($"{name} must have finite components.", name);
    }

    private static void ValidateFinite(Vector4 v, string name)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z) || !float.IsFinite(v.W))
            throw new ArgumentException($"{name} must have finite components.", name);
    }

    private static void ValidateFinite(Quaternion q, string name)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W))
            throw new ArgumentException($"{name} must have finite components.", name);
    }
}
