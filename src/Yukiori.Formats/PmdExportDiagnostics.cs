// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text;

namespace Yukiori.Formats;

/// <summary>Severity classification for a pre-write PMX-to-PMD compatibility diagnostic.</summary>
public enum PmdExportDiagnosticSeverity
{
    /// <summary>Feature can be downgraded into PMD 1.0 with numerical quantization or visual approximation.</summary>
    Approximation = 0,

    /// <summary>PMX feature or encoding cannot be represented in PMD 1.0 and would be dropped or truncated.</summary>
    DataLoss = 1,

    /// <summary>Model exceeds a hard PMD 1.0 binary capacity limit or contains invalid numeric/enum values rejected by PmdWriter/PmdTailReader.</summary>
    LimitExceeded = 2,
}

/// <summary>Stable machine-readable diagnostic codes for PMX-to-PMD pre-write analysis.</summary>
public enum PmdExportDiagnosticCode
{
    VertexCountExceeded,
    IndexCountExceeded,
    MaterialCountExceeded,
    BoneCountExceeded,
    IkChainCountExceeded,
    IkLinkCountExceeded,
    MorphCountExceeded,
    MorphDisplayCountExceeded,
    BoneDisplayFrameCountExceeded,
    DisplayBoneCountExceeded,
    RigidBodyCountExceeded,
    RigidBodyGroupExceeded,
    JointCountExceeded,
    AdditionalUvChannelsUnsupported,
    UnsupportedVertexWeightType,
    VertexWeightOutOfRange,
    VertexWeightQuantization,
    VertexEdgeScaleQuantization,
    UnsupportedMorphType,
    UnsupportedMorphControlPanel,
    UnsupportedBoneFlags,
    BoneAppendWeightOutOfRange,
    UnsupportedIkLinkLimits,
    UnsupportedSphereMode,
    UnsupportedDrawModeFlags,
    MaterialToonSlotsExceeded,
    MaterialTextureFormatIncompatible,
    MaterialEdgeStyleApproximated,
    UnsupportedJointType,
    SoftBodiesUnsupported,
    TextByteLengthExceeded,
    TextNotCp932Encodable,
    TextContainsNul,
    NonFiniteNumericValue,
    DegenerateVertexNormal,
    InvalidRigidBodyParameters,
    InvalidIkParameters,
    MissingBonesForVertices,
}

/// <summary>Structured diagnostic entry describing a single PMX-to-PMD downgrade issue or capacity overflow.</summary>
public sealed record PmdExportDiagnostic(
    PmdExportDiagnosticCode Code,
    PmdExportDiagnosticSeverity Severity,
    string Section,
    string Subject,
    int AffectedCount,
    long? Limit,
    long? Actual,
    IReadOnlyList<int> SampleIndices,
    string Message);

/// <summary>Immutable pre-write report summarizing all PMX-to-PMD downgrade losses and capacity overflows.</summary>
public sealed class PmdExportDiagnosticReport
{
    public PmdExportDiagnosticReport(IReadOnlyList<PmdExportDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        var copy = new PmdExportDiagnostic[diagnostics.Count];
        int limitExceeded = 0, dataLoss = 0, approximation = 0;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            var entry = diagnostics[i]
                ?? throw new ArgumentException("Diagnostics list cannot contain null entries.", nameof(diagnostics));
            copy[i] = entry;
            switch (entry.Severity)
            {
                case PmdExportDiagnosticSeverity.LimitExceeded:
                    limitExceeded++;
                    break;
                case PmdExportDiagnosticSeverity.DataLoss:
                    dataLoss++;
                    break;
                case PmdExportDiagnosticSeverity.Approximation:
                    approximation++;
                    break;
            }
        }
        Diagnostics = Array.AsReadOnly(copy);
        LimitExceededCount = limitExceeded;
        DataLossCount = dataLoss;
        ApproximationCount = approximation;
    }

    public IReadOnlyList<PmdExportDiagnostic> Diagnostics { get; }

    public int LimitExceededCount { get; }

    public int DataLossCount { get; }

    public int ApproximationCount { get; }

    public bool HasLimitExceeded => LimitExceededCount > 0;

    public bool HasDataLoss => DataLossCount > 0;

    public bool HasApproximation => ApproximationCount > 0;

    /// <summary>True when no capacity overflows, data losses, or approximations were detected.</summary>
    public bool CanExportLosslessly => Diagnostics.Count == 0;

    /// <summary>True when all hard PMD 1.0 capacity limits are satisfied (downgrade/truncation may still apply).</summary>
    public bool CanExportWithDowngrade => !HasLimitExceeded;

    public bool HasCode(PmdExportDiagnosticCode code)
    {
        for (int i = 0; i < Diagnostics.Count; i++)
        {
            if (Diagnostics[i].Code == code)
                return true;
        }
        return false;
    }
}

/// <summary>Pre-write diagnostic analyzer that inspects a <see cref="PmxModel"/> against PMD 1.0 format limits
/// and capability boundaries (aligned with <c>Yukiori.Core.PmdWriter</c>).</summary>
public static class PmdExportDiagnostics
{
    public const int MaxVertexCount = 65_535;
    public const int MaxIndexCount = 20_000_000;
    public const int MaxMaterialCount = 100_000;
    public const int MaxBoneCount = 65_535;
    public const int MaxIkChainCount = 65_535;
    public const int MaxIkLinkCount = 255;
    public const int MaxIkIterationCount = ushort.MaxValue;
    public const int MaxMorphCount = 65_535;
    /// <summary>PMD reserves morph slot 0 for the mandatory base morph, leaving at most 65,534 expression morphs.</summary>
    public const int MaxExpressionMorphCount = 65_534;
    public const int MaxMorphDisplayCount = 255;
    /// <summary>PMD reserves display frame slot 0 for the implicit center frame, leaving at most 255 custom frames.</summary>
    public const int MaxBoneDisplayFrameCount = 255;
    public const int MaxDisplayBoneCount = 20_000_000;
    public const int MaxToonTextureCount = 10;
    public const int MaxRigidBodyCount = 100_000;
    public const int MaxRigidBodyGroup = 15;
    public const int MaxJointCount = 100_000;

    public const int MaxNameBytes = 20;
    public const int MaxCommentBytes = 256;
    public const int MaxMaterialTextureBytes = 20;
    public const int MaxDisplayFrameNameBytes = 50;
    public const int MaxToonTextureBytes = 100;

    private const int MaxSampleIndices = 8;

    private static readonly Encoding StrictCp932 = CodePagesEncodingProvider.Instance.GetEncoding(
        932,
        EncoderFallback.ExceptionFallback,
        DecoderFallback.ExceptionFallback)!;

    private static readonly string[] CommonToons = Enumerable.Range(1, MaxToonTextureCount)
        .Select(i => $"toon{i:00}.bmp")
        .ToArray();

    private static readonly PmxBoneFlags[] UnsupportedBoneFlagList =
    [
        PmxBoneFlags.AppendTranslate,
        PmxBoneFlags.AppendLocal,
        PmxBoneFlags.LocalAxis,
        PmxBoneFlags.DeformAfterPhysics,
        PmxBoneFlags.DeformOuterParent,
    ];

    /// <summary>Analyzes <paramref name="model"/> and returns every capacity overflow, data loss, and approximation
    /// that would occur when downgrading to PMD 1.0.</summary>
    public static PmdExportDiagnosticReport Analyze(PmxModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var diagnostics = new List<PmdExportDiagnostic>();

        AnalyzeModelText(model, diagnostics);
        AnalyzeVertices(model, diagnostics);
        AnalyzeFaces(model, diagnostics);
        AnalyzeMaterials(model, diagnostics);
        AnalyzeBones(model, diagnostics);
        AnalyzeMorphs(model, diagnostics);
        AnalyzeDisplayFrames(model, diagnostics);
        AnalyzePhysics(model, diagnostics);

        return new PmdExportDiagnosticReport(diagnostics);
    }

    private static void AnalyzeModelText(PmxModel model, List<PmdExportDiagnostic> diagnostics)
    {
        CheckSingletonText(model.Name, MaxNameBytes, "Header", "Model.Name", diagnostics);
        CheckSingletonText(model.EnglishName, MaxNameBytes, "Header", "Model.EnglishName", diagnostics);
        CheckSingletonText(model.Comment, MaxCommentBytes, "Header", "Model.Comment", diagnostics);
        CheckSingletonText(model.EnglishComment, MaxCommentBytes, "Header", "Model.EnglishComment", diagnostics);
    }

    private static void AnalyzeVertices(PmxModel model, List<PmdExportDiagnostic> diagnostics)
    {
        var vertices = model.Vertices ?? [];
        var bones = model.Bones ?? [];
        int vertexCount = vertices.Count;
        if (vertexCount > MaxVertexCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.VertexCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Vertices",
                "Vertices.Count",
                vertexCount,
                MaxVertexCount,
                vertexCount,
                Array.Empty<int>(),
                $"Vertex count {vertexCount} exceeds PMD 1.0 limit {MaxVertexCount}."));
        }

        if (vertexCount > 0 && bones.Count == 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.MissingBonesForVertices,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Vertices",
                "Vertices.BoneReferences",
                vertexCount,
                1,
                0,
                Array.Empty<int>(),
                $"Model has {vertexCount} vertex(es) but zero bones; PMD 1.0 requires valid bone indices [0, Bones.Length - 1] for every vertex."));
        }

        int maxAdditionalUvs = Math.Max(0, model.Header?.AdditionalUvCount ?? 0);
        var additionalUvSamples = new List<int>();
        int additionalUvAffected = 0;

        var bdef4 = new IssueBucket();
        var sdef = new IssueBucket();
        var qdef = new IssueBucket();
        var unknownWeight = new IssueBucket();
        var weightOutOfRange = new IssueBucket();
        var weightQuant = new IssueBucket();
        var edgeScaleQuant = new IssueBucket();
        var nonFiniteVertices = new IssueBucket();
        var degenerateNormals = new IssueBucket();

        for (int i = 0; i < vertexCount; i++)
        {
            var vertex = vertices[i];
            if (vertex is null)
                continue;

            bool finitePosNormalUv = IsFinite(vertex.Position) && IsFinite(vertex.Normal) && IsFinite(vertex.Uv);
            bool finiteEdgeScale = float.IsFinite(vertex.EdgeScale);
            if (!finitePosNormalUv || !finiteEdgeScale)
            {
                nonFiniteVertices.Record(i);
            }

            if (IsFinite(vertex.Normal))
            {
                float normalLenSq = vertex.Normal.LengthSquared();
                if (!float.IsFinite(normalLenSq) || normalLenSq < 1e-12f)
                    degenerateNormals.Record(i);
            }

            int vertexAdditionalUvs = vertex.AdditionalUvs?.Count ?? 0;
            if (vertexAdditionalUvs > 0)
            {
                if (vertexAdditionalUvs > maxAdditionalUvs)
                    maxAdditionalUvs = vertexAdditionalUvs;
                additionalUvAffected++;
                if (additionalUvSamples.Count < MaxSampleIndices)
                    additionalUvSamples.Add(i);
            }

            switch (vertex.WeightType)
            {
                case PmxVertexWeightType.Bdef1:
                    break;
                case PmxVertexWeightType.Bdef2:
                    if (vertex.BoneWeights is not { Count: > 0 } weights)
                    {
                        weightOutOfRange.Record(i);
                    }
                    else
                    {
                        float w0 = weights[0];
                        if (!float.IsFinite(w0) || w0 < 0f || w0 > 1f)
                            weightOutOfRange.Record(i);
                        else if (!IsExactPmdPercent(w0))
                            weightQuant.Record(i);
                    }
                    break;
                case PmxVertexWeightType.Bdef4:
                    bdef4.Record(i);
                    break;
                case PmxVertexWeightType.Sdef:
                    sdef.Record(i);
                    break;
                case PmxVertexWeightType.Qdef:
                    qdef.Record(i);
                    break;
                default:
                    unknownWeight.Record(i);
                    break;
            }

            if (finiteEdgeScale
                && MathF.Abs(vertex.EdgeScale) > 1e-6f
                && MathF.Abs(vertex.EdgeScale - 1f) > 1e-6f)
            {
                edgeScaleQuant.Record(i);
            }
        }

        if (nonFiniteVertices.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.NonFiniteNumericValue,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Vertices",
                "Vertices.NumericFields",
                nonFiniteVertices.Count,
                null,
                null,
                nonFiniteVertices.Samples,
                $"{nonFiniteVertices.Count} vertex(es) contain non-finite floating-point values (Position/Normal/Uv/EdgeScale) rejected by PMD 1.0 writer."));
        }

        if (degenerateNormals.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.DegenerateVertexNormal,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Vertices",
                "Vertices.Normal",
                degenerateNormals.Count,
                null,
                null,
                degenerateNormals.Samples,
                $"{degenerateNormals.Count} vertex(es) have degenerate or overflowing normals (LengthSquared < 1e-12 or non-finite) rejected by PMD 1.0 writer."));
        }

        if (maxAdditionalUvs > 0)
        {
            int affected = additionalUvAffected > 0 ? additionalUvAffected : vertexCount;
            diagnostics.Add(new(
                PmdExportDiagnosticCode.AdditionalUvChannelsUnsupported,
                PmdExportDiagnosticSeverity.DataLoss,
                "Vertices",
                "Vertices.AdditionalUvs",
                affected,
                0,
                maxAdditionalUvs,
                Array.AsReadOnly(additionalUvSamples.ToArray()),
                $"PMD 1.0 supports only one UV channel; {maxAdditionalUvs} additional UV channel(s) would be dropped."));
        }

        EmitVertexWeightBucket(bdef4, "Bdef4", "4-bone BDEF4 skinning exceeds PMD 2-bone limit", diagnostics);
        EmitVertexWeightBucket(sdef, "Sdef", "SDEF spherical deform parameters are unsupported in PMD 1.0", diagnostics);
        EmitVertexWeightBucket(qdef, "Qdef", "QDEF dual-quaternion skinning is unsupported in PMD 1.0", diagnostics);
        EmitVertexWeightBucket(unknownWeight, "UnknownWeightType", "unrecognized vertex weight type is unsupported in PMD 1.0", diagnostics);

        if (weightOutOfRange.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.VertexWeightOutOfRange,
                PmdExportDiagnosticSeverity.DataLoss,
                "Vertices",
                "Vertices.Bdef2Weight.OutOfRange",
                weightOutOfRange.Count,
                100,
                null,
                weightOutOfRange.Samples,
                $"{weightOutOfRange.Count} BDEF2 vertex weight(s) are missing, non-finite, or outside [0, 1] and cannot be represented in PMD 1.0."));
        }

        if (weightQuant.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.VertexWeightQuantization,
                PmdExportDiagnosticSeverity.Approximation,
                "Vertices",
                "Vertices.Bdef2Weight",
                weightQuant.Count,
                100,
                null,
                weightQuant.Samples,
                $"{weightQuant.Count} BDEF2 vertex weight(s) are not exact PMD integer percentages [0, 100] and require quantization."));
        }

        if (edgeScaleQuant.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.VertexEdgeScaleQuantization,
                PmdExportDiagnosticSeverity.Approximation,
                "Vertices",
                "Vertices.EdgeScale",
                edgeScaleQuant.Count,
                1,
                null,
                edgeScaleQuant.Samples,
                $"{edgeScaleQuant.Count} vertex edge scale value(s) are not binary (0 or 1) and would be quantized to PMD EdgeFlag."));
        }
    }

    private static void EmitVertexWeightBucket(
        IssueBucket bucket,
        string weightName,
        string detail,
        List<PmdExportDiagnostic> diagnostics)
    {
        if (bucket.Count == 0)
            return;

        diagnostics.Add(new(
            PmdExportDiagnosticCode.UnsupportedVertexWeightType,
            PmdExportDiagnosticSeverity.DataLoss,
            "Vertices",
            $"Vertices.{weightName}",
            bucket.Count,
            2,
            null,
            bucket.Samples,
            $"{bucket.Count} vertex(es) use {weightName}: {detail}."));
    }

    private static void AnalyzeFaces(PmxModel model, List<PmdExportDiagnostic> diagnostics)
    {
        var faces = model.Faces ?? [];
        long indexCount = (long)faces.Count * 3L;
        if (indexCount > MaxIndexCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.IndexCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Faces",
                "Faces.IndexCount",
                faces.Count,
                MaxIndexCount,
                indexCount,
                Array.Empty<int>(),
                $"Triangle index count {indexCount} exceeds PMD 1.0 limit {MaxIndexCount}."));
        }
    }

    private static void AnalyzeMaterials(PmxModel model, List<PmdExportDiagnostic> diagnostics)
    {
        var materials = model.Materials ?? [];
        var textures = model.Textures ?? [];
        int materialCount = materials.Count;
        if (materialCount > MaxMaterialCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.MaterialCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Materials",
                "Materials.Count",
                materialCount,
                MaxMaterialCount,
                materialCount,
                Array.Empty<int>(),
                $"Material count {materialCount} exceeds PMD 1.0 limit {MaxMaterialCount}."));
        }

        var subTextureSphere = new IssueBucket();
        var invalidSphereMode = new IssueBucket();
        var unsupportedDrawFlags = new IssueBucket();
        var edgeStyleApprox = new IssueBucket();
        var textureIncompatible = new IssueBucket();
        var invalidCommonToon = new IssueBucket();
        var nonFiniteMaterials = new IssueBucket();
        var textureText = new TextIssueGroup("Materials", "Materials.Texture", MaxMaterialTextureBytes);
        var toonText = new TextIssueGroup("Materials", "ToonTextures", MaxToonTextureBytes);

        var commonSlotsUsed = new HashSet<int>();
        var customSeparateToons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < materialCount; i++)
        {
            var material = materials[i];
            if (material is null)
                continue;

            if (!IsFinite(material.Diffuse)
                || !IsFinite(material.Specular)
                || !float.IsFinite(material.SpecularPower)
                || !IsFinite(material.Ambient))
            {
                nonFiniteMaterials.Record(i);
            }

            if (material.SphereMode == PmxSphereMode.SubTexture)
                subTextureSphere.Record(i);
            else if (!Enum.IsDefined(material.SphereMode))
                invalidSphereMode.Record(i);

            if ((material.DrawMode & (PmxDrawModeFlags.VertexColor | PmxDrawModeFlags.DrawPoint | PmxDrawModeFlags.DrawLine)) != 0)
                unsupportedDrawFlags.Record(i);

            if (material.DrawMode.HasFlag(PmxDrawModeFlags.DrawEdge))
            {
                bool defaultEdgeColor = Vector4.Distance(material.EdgeColor, new Vector4(0f, 0f, 0f, 1f)) <= 1e-4f;
                bool defaultEdgeSize = MathF.Abs(material.EdgeSize - 1f) <= 1e-4f;
                if (!defaultEdgeColor || !defaultEdgeSize)
                    edgeStyleApprox.Record(i);
            }

            string diffusePath = ResolveTexturePath(textures, material.TextureIndex);
            string spherePath = material.SphereMode is PmxSphereMode.Multiply or PmxSphereMode.Add
                ? ResolveTexturePath(textures, material.SphereTextureIndex)
                : string.Empty;

            if (!ValidateCombinedPmdTexture(diffusePath, spherePath, material.SphereMode))
            {
                textureIncompatible.Record(i);
                if (diffusePath.Length > 0)
                    textureText.Check(diffusePath, i);
                if (spherePath.Length > 0)
                    textureText.Check(spherePath, i);
            }
            else
            {
                string combined = CombinePmdTexture(diffusePath, spherePath);
                if (combined.Length > 0)
                    textureText.Check(combined, i);
            }

            if (material.ToonMode == PmxToonMode.Common)
            {
                if (material.ToonTextureIndex is >= 0 and < MaxToonTextureCount)
                    commonSlotsUsed.Add(material.ToonTextureIndex);
                else if (material.ToonTextureIndex is not (-1 or 255))
                    invalidCommonToon.Record(i);
            }
            else
            {
                string toonPath = ResolveTexturePath(textures, material.ToonTextureIndex);
                if (!string.IsNullOrWhiteSpace(toonPath))
                {
                    int commonSlot = Array.FindIndex(CommonToons, candidate => candidate.Equals(toonPath, StringComparison.OrdinalIgnoreCase));
                    if (commonSlot >= 0)
                    {
                        commonSlotsUsed.Add(commonSlot);
                    }
                    else if (customSeparateToons.Add(toonPath))
                    {
                        toonText.Check(toonPath, i);
                    }
                }
            }
        }

        if (nonFiniteMaterials.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.NonFiniteNumericValue,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Materials",
                "Materials.Lighting",
                nonFiniteMaterials.Count,
                null,
                null,
                nonFiniteMaterials.Samples,
                $"{nonFiniteMaterials.Count} material(s) contain non-finite lighting values (Diffuse/Specular/SpecularPower/Ambient) rejected by PMD 1.0 writer."));
        }

        if (subTextureSphere.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.UnsupportedSphereMode,
                PmdExportDiagnosticSeverity.DataLoss,
                "Materials",
                "Materials.SphereMode.SubTexture",
                subTextureSphere.Count,
                null,
                null,
                subTextureSphere.Samples,
                $"{subTextureSphere.Count} material(s) use SubTexture sphere mode, which is unsupported in PMD 1.0."));
        }

        if (invalidSphereMode.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.UnsupportedSphereMode,
                PmdExportDiagnosticSeverity.DataLoss,
                "Materials",
                "Materials.SphereMode.Invalid",
                invalidSphereMode.Count,
                null,
                null,
                invalidSphereMode.Samples,
                $"{invalidSphereMode.Count} material(s) use an undefined PMX SphereMode value unsupported in PMD 1.0."));
        }

        if (unsupportedDrawFlags.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.UnsupportedDrawModeFlags,
                PmdExportDiagnosticSeverity.DataLoss,
                "Materials",
                "Materials.DrawMode",
                unsupportedDrawFlags.Count,
                null,
                null,
                unsupportedDrawFlags.Samples,
                $"{unsupportedDrawFlags.Count} material(s) use PMX 2.1 draw flags (VertexColor/DrawPoint/DrawLine) unsupported in PMD 1.0."));
        }

        if (edgeStyleApprox.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.MaterialEdgeStyleApproximated,
                PmdExportDiagnosticSeverity.Approximation,
                "Materials",
                "Materials.EdgeStyle",
                edgeStyleApprox.Count,
                null,
                null,
                edgeStyleApprox.Samples,
                $"{edgeStyleApprox.Count} material(s) customize edge color or edge size; PMD 1.0 only supports a binary edge toggle."));
        }

        if (textureIncompatible.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.MaterialTextureFormatIncompatible,
                PmdExportDiagnosticSeverity.DataLoss,
                "Materials",
                "Materials.TexturePacking",
                textureIncompatible.Count,
                null,
                null,
                textureIncompatible.Samples,
                $"{textureIncompatible.Count} material(s) have texture paths incompatible with PMD 'diffuse*sphere' (.sph/.spa) packing."));
        }

        if (invalidCommonToon.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.MaterialTextureFormatIncompatible,
                PmdExportDiagnosticSeverity.DataLoss,
                "Materials",
                "Materials.CommonToonIndex",
                invalidCommonToon.Count,
                MaxToonTextureCount - 1,
                null,
                invalidCommonToon.Samples,
                $"{invalidCommonToon.Count} material(s) reference a Common toon index outside PMD 1.0 range [0, 9] (or -1/255 for none)."));
        }

        int totalToonSlotsRequired = commonSlotsUsed.Count + customSeparateToons.Count;
        if (totalToonSlotsRequired > MaxToonTextureCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.MaterialToonSlotsExceeded,
                PmdExportDiagnosticSeverity.DataLoss,
                "Materials",
                "Materials.ToonSlots",
                totalToonSlotsRequired,
                MaxToonTextureCount,
                totalToonSlotsRequired,
                Array.Empty<int>(),
                $"Model requires {totalToonSlotsRequired} distinct toon slot(s), exceeding PMD 1.0 limit {MaxToonTextureCount}."));
        }

        textureText.EmitTo(diagnostics);
        toonText.EmitTo(diagnostics);
    }

    private static void AnalyzeBones(PmxModel model, List<PmdExportDiagnostic> diagnostics)
    {
        var bones = model.Bones ?? [];
        int boneCount = bones.Count;
        if (boneCount > MaxBoneCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.BoneCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Bones",
                "Bones.Count",
                boneCount,
                MaxBoneCount,
                boneCount,
                Array.Empty<int>(),
                $"Bone count {boneCount} exceeds PMD 1.0 limit {MaxBoneCount}."));
        }

        int ikChainCount = 0;
        var ikLinksExceeded = new IssueBucket();
        int maxIkLinksObserved = 0;
        var unsupportedIkLimits = new IssueBucket();
        var appendWeightLoss = new IssueBucket();
        var appendWeightQuant = new IssueBucket();
        var nonFiniteBonePos = new IssueBucket();
        var nonFiniteIkLimit = new IssueBucket();
        var negativeIkLimit = new IssueBucket();
        var invalidIkIterations = new IssueBucket();
        long extremeIkIterations = 0;
        bool hasExtremeIkIterations = false;

        var flagBuckets = new IssueBucket[UnsupportedBoneFlagList.Length];
        for (int f = 0; f < flagBuckets.Length; f++)
            flagBuckets[f] = new IssueBucket();

        var boneNameText = new TextIssueGroup("Bones", "Bones.Name", MaxNameBytes);
        var boneEnglishNameText = new TextIssueGroup("Bones", "Bones.EnglishName", MaxNameBytes);

        for (int i = 0; i < boneCount; i++)
        {
            var bone = bones[i];
            if (bone is null)
                continue;

            boneNameText.Check(bone.Name, i);
            boneEnglishNameText.Check(bone.EnglishName, i);

            if (!IsFinite(bone.Position))
                nonFiniteBonePos.Record(i);

            for (int f = 0; f < UnsupportedBoneFlagList.Length; f++)
            {
                if (bone.Flags.HasFlag(UnsupportedBoneFlagList[f]))
                    flagBuckets[f].Record(i);
            }

            if (bone.Flags.HasFlag(PmxBoneFlags.AppendRotate))
            {
                float weight = bone.AppendWeight;
                if (!float.IsFinite(weight) || weight < 0f || weight > 1f)
                    appendWeightLoss.Record(i);
                else if (!IsExactPmdPercent(weight))
                    appendWeightQuant.Record(i);
            }

            if (bone.Flags.HasFlag(PmxBoneFlags.Ik))
            {
                ikChainCount++;
                if (!float.IsFinite(bone.IkLimit))
                    nonFiniteIkLimit.Record(i);
                else if (bone.IkLimit < 0f)
                    negativeIkLimit.Record(i);

                if (bone.IkIterationCount < 0 || bone.IkIterationCount > MaxIkIterationCount)
                {
                    invalidIkIterations.Record(i);
                    if (!hasExtremeIkIterations || Math.Abs((long)bone.IkIterationCount) > Math.Abs(extremeIkIterations))
                    {
                        extremeIkIterations = bone.IkIterationCount;
                        hasExtremeIkIterations = true;
                    }
                }

                int linkCount = bone.IkLinks?.Count ?? 0;
                if (linkCount > MaxIkLinkCount)
                {
                    ikLinksExceeded.Record(i);
                    if (linkCount > maxIkLinksObserved)
                        maxIkLinksObserved = linkCount;
                }

                if (bone.IkLinks is not null)
                {
                    for (int linkIdx = 0; linkIdx < bone.IkLinks.Count; linkIdx++)
                    {
                        var link = bone.IkLinks[linkIdx];
                        if ((link.EnableLimit && !IsDefaultPmdKneeLimit(bones, link))
                            || (!link.EnableLimit && IsPmdKneeBone(bones, link.BoneIndex)))
                        {
                            unsupportedIkLimits.Record(i);
                            break;
                        }
                    }
                }
            }
        }

        if (nonFiniteBonePos.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.NonFiniteNumericValue,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Bones",
                "Bones.Position",
                nonFiniteBonePos.Count,
                null,
                null,
                nonFiniteBonePos.Samples,
                $"{nonFiniteBonePos.Count} bone(s) have non-finite Position coordinates rejected by PMD 1.0 writer."));
        }

        if (nonFiniteIkLimit.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.NonFiniteNumericValue,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Bones",
                "Bones.IkLimit",
                nonFiniteIkLimit.Count,
                null,
                null,
                nonFiniteIkLimit.Samples,
                $"{nonFiniteIkLimit.Count} IK chain(s) have non-finite IkLimit rejected by PMD 1.0 writer."));
        }

        if (negativeIkLimit.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.InvalidIkParameters,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Bones",
                "Bones.IkLimit",
                negativeIkLimit.Count,
                0,
                null,
                negativeIkLimit.Samples,
                $"{negativeIkLimit.Count} IK chain(s) have negative IkLimit (< 0) rejected by PMD 1.0 writer."));
        }

        if (invalidIkIterations.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.InvalidIkParameters,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Bones",
                "Bones.IkIterationCount",
                invalidIkIterations.Count,
                MaxIkIterationCount,
                extremeIkIterations,
                invalidIkIterations.Samples,
                $"{invalidIkIterations.Count} IK chain(s) have IkIterationCount outside PMD 1.0 uint16 range [0, {MaxIkIterationCount}]."));
        }

        if (ikChainCount > MaxIkChainCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.IkChainCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Bones",
                "Bones.IkChains",
                ikChainCount,
                MaxIkChainCount,
                ikChainCount,
                Array.Empty<int>(),
                $"IK chain count {ikChainCount} exceeds PMD 1.0 limit {MaxIkChainCount}."));
        }

        if (ikLinksExceeded.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.IkLinkCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Bones",
                "Bones.IkLinks",
                ikLinksExceeded.Count,
                MaxIkLinkCount,
                maxIkLinksObserved,
                ikLinksExceeded.Samples,
                $"{ikLinksExceeded.Count} IK chain(s) exceed PMD 1.0 per-chain link limit {MaxIkLinkCount} (max {maxIkLinksObserved})."));
        }

        for (int f = 0; f < UnsupportedBoneFlagList.Length; f++)
        {
            if (flagBuckets[f].Count > 0)
            {
                var flag = UnsupportedBoneFlagList[f];
                diagnostics.Add(new(
                    PmdExportDiagnosticCode.UnsupportedBoneFlags,
                    PmdExportDiagnosticSeverity.DataLoss,
                    "Bones",
                    $"Bones.Flags.{flag}",
                    flagBuckets[f].Count,
                    null,
                    null,
                    flagBuckets[f].Samples,
                    $"{flagBuckets[f].Count} bone(s) use PMX flag {flag}, which has no equivalent in PMD 1.0."));
            }
        }

        if (appendWeightLoss.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.BoneAppendWeightOutOfRange,
                PmdExportDiagnosticSeverity.DataLoss,
                "Bones",
                "Bones.AppendWeight.OutOfRange",
                appendWeightLoss.Count,
                100,
                null,
                appendWeightLoss.Samples,
                $"{appendWeightLoss.Count} bone(s) have AppendRotate weight outside [0, 1], which cannot be represented in PMD 1.0."));
        }

        if (appendWeightQuant.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.BoneAppendWeightOutOfRange,
                PmdExportDiagnosticSeverity.Approximation,
                "Bones",
                "Bones.AppendWeight.Quantization",
                appendWeightQuant.Count,
                100,
                null,
                appendWeightQuant.Samples,
                $"{appendWeightQuant.Count} bone(s) have AppendRotate weight not representable as an exact PMD integer percentage [0, 100]."));
        }

        if (unsupportedIkLimits.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.UnsupportedIkLinkLimits,
                PmdExportDiagnosticSeverity.DataLoss,
                "Bones",
                "Bones.IkLinkLimits",
                unsupportedIkLimits.Count,
                null,
                null,
                unsupportedIkLimits.Samples,
                $"{unsupportedIkLimits.Count} IK chain(s) specify custom per-link angle limits; PMD 1.0 only implies fixed knee limits for bones named 'ひざ'."));
        }

        boneNameText.EmitTo(diagnostics);
        boneEnglishNameText.EmitTo(diagnostics);
    }

    private static void AnalyzeMorphs(PmxModel model, List<PmdExportDiagnostic> diagnostics)
    {
        var morphs = model.Morphs ?? [];
        var unsupportedByType = new Dictionary<PmxMorphType, IssueBucket>();
        var invalidControlPanel = new IssueBucket();
        var nonFiniteMorphOffsets = new IssueBucket();
        var morphNameText = new TextIssueGroup("Morphs", "Morphs.Name", MaxNameBytes);
        var morphEnglishNameText = new TextIssueGroup("Morphs", "Morphs.EnglishName", MaxNameBytes);
        int positionMorphCount = 0;

        for (int i = 0; i < morphs.Count; i++)
        {
            var morph = morphs[i];
            if (morph is null)
                continue;

            if (morph.Type == PmxMorphType.Position)
            {
                positionMorphCount++;
                if (morph.ControlPanel is < 1 or > 4)
                    invalidControlPanel.Record(i);
                morphNameText.Check(morph.Name, i);
                morphEnglishNameText.Check(morph.EnglishName, i);

                if (morph.PositionOffsets is not null)
                {
                    for (int o = 0; o < morph.PositionOffsets.Count; o++)
                    {
                        if (!IsFinite(morph.PositionOffsets[o].Position))
                        {
                            nonFiniteMorphOffsets.Record(i);
                            break;
                        }
                    }
                }
            }
            else
            {
                if (!unsupportedByType.TryGetValue(morph.Type, out var bucket))
                {
                    bucket = new IssueBucket();
                    unsupportedByType[morph.Type] = bucket;
                }
                bucket.Record(i);
            }
        }

        if (nonFiniteMorphOffsets.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.NonFiniteNumericValue,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Morphs",
                "Morphs.PositionOffsets",
                nonFiniteMorphOffsets.Count,
                null,
                null,
                nonFiniteMorphOffsets.Samples,
                $"{nonFiniteMorphOffsets.Count} Position morph(s) contain non-finite vertex offset coordinates rejected by PMD 1.0 writer."));
        }

        if (positionMorphCount > MaxExpressionMorphCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.MorphCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Morphs",
                "Morphs.PositionCount",
                positionMorphCount,
                MaxExpressionMorphCount,
                positionMorphCount,
                Array.Empty<int>(),
                $"Vertex morph count {positionMorphCount} exceeds PMD 1.0 expression morph limit {MaxExpressionMorphCount} (slot 0 is reserved for base morph)."));
        }

        foreach (var type in unsupportedByType.Keys.OrderBy(static t => (byte)t))
        {
            var bucket = unsupportedByType[type];
            diagnostics.Add(new(
                PmdExportDiagnosticCode.UnsupportedMorphType,
                PmdExportDiagnosticSeverity.DataLoss,
                "Morphs",
                $"Morphs.{type}",
                bucket.Count,
                null,
                null,
                bucket.Samples,
                $"{bucket.Count} morph(s) use type {type}; PMD 1.0 only supports vertex Position morphs."));
        }

        if (invalidControlPanel.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.UnsupportedMorphControlPanel,
                PmdExportDiagnosticSeverity.Approximation,
                "Morphs",
                "Morphs.ControlPanel",
                invalidControlPanel.Count,
                4,
                null,
                invalidControlPanel.Samples,
                $"{invalidControlPanel.Count} Position morph(s) have ControlPanel outside PMD expression categories [1, 4]."));
        }

        morphNameText.EmitTo(diagnostics);
        morphEnglishNameText.EmitTo(diagnostics);
    }

    private static void AnalyzeDisplayFrames(PmxModel model, List<PmdExportDiagnostic> diagnostics)
    {
        var displayFrames = model.DisplayFrames ?? [];
        long morphDisplayCount = 0;
        long displayBoneCount = 0;
        int customBoneFrameCount = 0;
        bool consumedImplicitCenterFrame = false;

        var frameNameText = new TextIssueGroup("DisplayFrames", "DisplayFrames.Name", MaxDisplayFrameNameBytes);
        var frameEnglishNameText = new TextIssueGroup("DisplayFrames", "DisplayFrames.EnglishName", MaxDisplayFrameNameBytes);

        for (int i = 0; i < displayFrames.Count; i++)
        {
            var frame = displayFrames[i];
            if (frame is null)
                continue;

            bool hasMorphTarget = false;
            bool hasBoneTarget = false;

            if (frame.Targets is not null)
            {
                for (int t = 0; t < frame.Targets.Count; t++)
                {
                    if (frame.Targets[t].Type == PmxDisplayTargetType.Morph)
                    {
                        morphDisplayCount++;
                        hasMorphTarget = true;
                    }
                    else
                    {
                        displayBoneCount++;
                        hasBoneTarget = true;
                    }
                }
            }

            bool isSpecialExpressionFrame = frame.Type == PmxDisplayFrameType.Special
                && ((hasMorphTarget && !hasBoneTarget)
                    || (!hasBoneTarget && (string.Equals(frame.Name, "表情", StringComparison.Ordinal)
                        || string.Equals(frame.EnglishName, "Expression", StringComparison.OrdinalIgnoreCase))));

            if (isSpecialExpressionFrame)
                continue;

            bool isImplicitCenterFrame = !consumedImplicitCenterFrame
                && frame.Type == PmxDisplayFrameType.Special
                && !hasMorphTarget;

            if (isImplicitCenterFrame)
            {
                consumedImplicitCenterFrame = true;
                continue;
            }

            customBoneFrameCount++;
            frameNameText.Check(frame.Name, i);
            frameEnglishNameText.Check(frame.EnglishName, i);
        }

        if (morphDisplayCount > MaxMorphDisplayCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.MorphDisplayCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "DisplayFrames",
                "DisplayFrames.MorphDisplay",
                (int)Math.Min(int.MaxValue, morphDisplayCount),
                MaxMorphDisplayCount,
                morphDisplayCount,
                Array.Empty<int>(),
                $"Morph display entry count {morphDisplayCount} exceeds PMD 1.0 limit {MaxMorphDisplayCount}."));
        }

        if (customBoneFrameCount > MaxBoneDisplayFrameCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.BoneDisplayFrameCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "DisplayFrames",
                "DisplayFrames.BoneFrames",
                customBoneFrameCount,
                MaxBoneDisplayFrameCount,
                customBoneFrameCount,
                Array.Empty<int>(),
                $"Custom bone display frame count {customBoneFrameCount} exceeds PMD 1.0 limit {MaxBoneDisplayFrameCount}."));
        }

        if (displayBoneCount > MaxDisplayBoneCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.DisplayBoneCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "DisplayFrames",
                "DisplayFrames.BoneEntries",
                (int)Math.Min(int.MaxValue, displayBoneCount),
                MaxDisplayBoneCount,
                displayBoneCount,
                Array.Empty<int>(),
                $"Display bone entry count {displayBoneCount} exceeds PMD 1.0 limit {MaxDisplayBoneCount}."));
        }

        frameNameText.EmitTo(diagnostics);
        frameEnglishNameText.EmitTo(diagnostics);
    }

    private static void AnalyzePhysics(PmxModel model, List<PmdExportDiagnostic> diagnostics)
    {
        var rigidBodies = model.RigidBodies ?? [];
        int rigidBodyCount = rigidBodies.Count;
        if (rigidBodyCount > MaxRigidBodyCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.RigidBodyCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Physics",
                "RigidBodies.Count",
                rigidBodyCount,
                MaxRigidBodyCount,
                rigidBodyCount,
                Array.Empty<int>(),
                $"Rigid body count {rigidBodyCount} exceeds PMD 1.0 limit {MaxRigidBodyCount}."));
        }

        var groupExceeded = new IssueBucket();
        byte maxGroup = 0;
        var nonFiniteBodies = new IssueBucket();
        var invalidBodyParams = new IssueBucket();
        var rigidBodyNameText = new TextIssueGroup("Physics", "RigidBodies.Name", MaxNameBytes);

        for (int i = 0; i < rigidBodyCount; i++)
        {
            var body = rigidBodies[i];
            if (body is null)
                continue;

            if (body.Group > MaxRigidBodyGroup)
            {
                groupExceeded.Record(i);
                if (body.Group > maxGroup)
                    maxGroup = body.Group;
            }

            bool finiteBody = IsFinite(body.ShapeSize)
                && IsFinite(body.Translation)
                && IsFinite(body.Rotation)
                && float.IsFinite(body.Mass)
                && float.IsFinite(body.TranslationDamping)
                && float.IsFinite(body.RotationDamping)
                && float.IsFinite(body.Repulsion)
                && float.IsFinite(body.Friction);
            if (!finiteBody)
                nonFiniteBodies.Record(i);

            if ((byte)body.Shape > 2
                || (byte)body.Operation > 2
                || body.ShapeSize.X < 0f
                || body.ShapeSize.Y < 0f
                || body.ShapeSize.Z < 0f
                || body.Mass < 0f
                || body.TranslationDamping < 0f
                || body.RotationDamping < 0f
                || body.Repulsion < 0f
                || body.Friction < 0f)
            {
                invalidBodyParams.Record(i);
            }

            rigidBodyNameText.Check(body.Name, i);
        }

        if (groupExceeded.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.RigidBodyGroupExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Physics",
                "RigidBodies.Group",
                groupExceeded.Count,
                MaxRigidBodyGroup,
                maxGroup,
                groupExceeded.Samples,
                $"{groupExceeded.Count} rigid body(ies) have Group > {MaxRigidBodyGroup} (max {maxGroup})."));
        }

        if (nonFiniteBodies.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.NonFiniteNumericValue,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Physics",
                "RigidBodies.NumericFields",
                nonFiniteBodies.Count,
                null,
                null,
                nonFiniteBodies.Samples,
                $"{nonFiniteBodies.Count} rigid body(ies) contain non-finite floating-point parameters rejected by PMD 1.0 writer."));
        }

        if (invalidBodyParams.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.InvalidRigidBodyParameters,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Physics",
                "RigidBodies.Parameters",
                invalidBodyParams.Count,
                null,
                null,
                invalidBodyParams.Samples,
                $"{invalidBodyParams.Count} rigid body(ies) have negative physical parameters or out-of-range Shape/Operation enum values rejected by PMD 1.0 reader/writer."));
        }

        rigidBodyNameText.EmitTo(diagnostics);

        var joints = model.Joints ?? [];
        int jointCount = joints.Count;
        if (jointCount > MaxJointCount)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.JointCountExceeded,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Physics",
                "Joints.Count",
                jointCount,
                MaxJointCount,
                jointCount,
                Array.Empty<int>(),
                $"Joint count {jointCount} exceeds PMD 1.0 limit {MaxJointCount}."));
        }

        var unsupportedJointsByType = new Dictionary<PmxJointType, IssueBucket>();
        var nonFiniteJoints = new IssueBucket();
        var jointNameText = new TextIssueGroup("Physics", "Joints.Name", MaxNameBytes);

        for (int i = 0; i < jointCount; i++)
        {
            var joint = joints[i];
            if (joint is null)
                continue;

            if (!IsFinite(joint.Translation)
                || !IsFinite(joint.Rotation)
                || !IsFinite(joint.TranslationLowerLimit)
                || !IsFinite(joint.TranslationUpperLimit)
                || !IsFinite(joint.RotationLowerLimit)
                || !IsFinite(joint.RotationUpperLimit)
                || !IsFinite(joint.SpringTranslationFactor)
                || !IsFinite(joint.SpringRotationFactor))
            {
                nonFiniteJoints.Record(i);
            }

            if (joint.Type != PmxJointType.SpringDof6)
            {
                if (!unsupportedJointsByType.TryGetValue(joint.Type, out var bucket))
                {
                    bucket = new IssueBucket();
                    unsupportedJointsByType[joint.Type] = bucket;
                }
                bucket.Record(i);
            }
            jointNameText.Check(joint.Name, i);
        }

        if (nonFiniteJoints.Count > 0)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.NonFiniteNumericValue,
                PmdExportDiagnosticSeverity.LimitExceeded,
                "Physics",
                "Joints.NumericFields",
                nonFiniteJoints.Count,
                null,
                null,
                nonFiniteJoints.Samples,
                $"{nonFiniteJoints.Count} joint(s) contain non-finite floating-point parameters rejected by PMD 1.0 writer."));
        }

        foreach (var type in unsupportedJointsByType.Keys.OrderBy(static t => (byte)t))
        {
            var bucket = unsupportedJointsByType[type];
            diagnostics.Add(new(
                PmdExportDiagnosticCode.UnsupportedJointType,
                PmdExportDiagnosticSeverity.DataLoss,
                "Physics",
                $"Joints.{type}",
                bucket.Count,
                null,
                null,
                bucket.Samples,
                $"{bucket.Count} joint(s) use PMX 2.1 type {type}; PMD 1.0 only supports SpringDof6 joints."));
        }

        jointNameText.EmitTo(diagnostics);

        var softBodies = model.SoftBodies ?? [];
        if (softBodies.Count > 0)
        {
            var samples = Array.AsReadOnly(Enumerable.Range(0, Math.Min(MaxSampleIndices, softBodies.Count)).ToArray());
            diagnostics.Add(new(
                PmdExportDiagnosticCode.SoftBodiesUnsupported,
                PmdExportDiagnosticSeverity.DataLoss,
                "Physics",
                "SoftBodies",
                softBodies.Count,
                0,
                softBodies.Count,
                samples,
                $"{softBodies.Count} soft body(ies) cannot be exported because PMD 1.0 has no soft body section."));
        }
    }

    private static bool IsFinite(Vector2 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y);

    private static bool IsFinite(Vector3 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Vector4 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z) && float.IsFinite(value.W);

    private static bool IsExactPmdPercent(float weight)
    {
        if (!float.IsFinite(weight))
            return false;
        float scaled = weight * 100f;
        return scaled >= 0f && scaled <= 100f && MathF.Abs(scaled - MathF.Round(scaled)) <= 1e-4f;
    }

    private static bool IsPmdKneeBone(IReadOnlyList<PmxBone> bones, int boneIndex)
    {
        if ((uint)boneIndex >= (uint)bones.Count)
            return false;
        var bone = bones[boneIndex];
        return bone?.Name is { } name && name.Contains("ひざ", StringComparison.Ordinal);
    }

    private static bool IsDefaultPmdKneeLimit(IReadOnlyList<PmxBone> bones, PmxIkLink link)
    {
        if (!IsPmdKneeBone(bones, link.BoneIndex))
            return false;
        var expectedMin = new Vector3(-MathF.PI, 0f, 0f);
        var expectedMax = new Vector3(-MathF.PI / 360f, 0f, 0f);
        return Vector3.Distance(link.LimitMin, expectedMin) <= 1e-4f
            && Vector3.Distance(link.LimitMax, expectedMax) <= 1e-4f;
    }

    private static string ResolveTexturePath(IReadOnlyList<string> textures, int index)
        => (uint)index < (uint)textures.Count ? textures[index] ?? string.Empty : string.Empty;

    private static string GetNormalizedExtension(string path)
        => Path.GetExtension(path.Replace('\\', '/'));

    private static bool ValidateCombinedPmdTexture(string diffusePath, string spherePath, PmxSphereMode sphereMode)
    {
        if (diffusePath.Contains('*') || spherePath.Contains('*'))
            return false;

        if (diffusePath.Length > 0)
        {
            string ext = GetNormalizedExtension(diffusePath);
            if (ext.Equals(".sph", StringComparison.OrdinalIgnoreCase) || ext.Equals(".spa", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (spherePath.Length > 0)
        {
            string ext = GetNormalizedExtension(spherePath);
            if (sphereMode == PmxSphereMode.Multiply && !ext.Equals(".sph", StringComparison.OrdinalIgnoreCase))
                return false;
            if (sphereMode == PmxSphereMode.Add && !ext.Equals(".spa", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static string CombinePmdTexture(string diffusePath, string spherePath)
    {
        if (diffusePath.Length == 0)
            return spherePath;
        if (spherePath.Length == 0)
            return diffusePath;
        return $"{diffusePath}*{spherePath}";
    }

    private static void CheckSingletonText(
        string? value,
        int maxBytes,
        string section,
        string subject,
        List<PmdExportDiagnostic> diagnostics)
    {
        if (string.IsNullOrEmpty(value))
            return;

        if (value.Contains('\0'))
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.TextContainsNul,
                PmdExportDiagnosticSeverity.DataLoss,
                section,
                subject,
                1,
                null,
                null,
                Array.Empty<int>(),
                $"{subject} contains an embedded NUL character forbidden by PMD 1.0 fixed-width strings."));
        }

        int byteCount;
        try
        {
            byteCount = StrictCp932.GetByteCount(value);
        }
        catch (EncoderFallbackException)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.TextNotCp932Encodable,
                PmdExportDiagnosticSeverity.DataLoss,
                section,
                subject,
                1,
                null,
                null,
                Array.Empty<int>(),
                $"{subject} contains character(s) that cannot be encoded in CP932 (Shift-JIS)."));
            return;
        }

        if (byteCount > maxBytes)
        {
            diagnostics.Add(new(
                PmdExportDiagnosticCode.TextByteLengthExceeded,
                PmdExportDiagnosticSeverity.DataLoss,
                section,
                subject,
                1,
                maxBytes,
                byteCount,
                Array.Empty<int>(),
                $"{subject} encodes to {byteCount} CP932 bytes, exceeding PMD 1.0 field width {maxBytes}."));
        }
    }

    private sealed class IssueBucket
    {
        private readonly List<int> samples = [];

        public int Count { get; private set; }

        public IReadOnlyList<int> Samples => Array.AsReadOnly(samples.ToArray());

        public void Record(int index)
        {
            Count++;
            if (samples.Count < MaxSampleIndices)
                samples.Add(index);
        }
    }

    private sealed class TextIssueGroup(string section, string subject, int maxBytes)
    {
        private readonly IssueBucket containsNul = new();
        private readonly IssueBucket nonCp932 = new();
        private readonly IssueBucket overlong = new();
        private int maxObservedBytes;

        public void Check(string? value, int index)
        {
            if (string.IsNullOrEmpty(value))
                return;

            if (value.Contains('\0'))
            {
                containsNul.Record(index);
            }

            int byteCount;
            try
            {
                byteCount = StrictCp932.GetByteCount(value);
            }
            catch (EncoderFallbackException)
            {
                nonCp932.Record(index);
                return;
            }

            if (byteCount > maxBytes)
            {
                overlong.Record(index);
                if (byteCount > maxObservedBytes)
                    maxObservedBytes = byteCount;
            }
        }

        public void EmitTo(List<PmdExportDiagnostic> diagnostics)
        {
            if (containsNul.Count > 0)
            {
                diagnostics.Add(new(
                    PmdExportDiagnosticCode.TextContainsNul,
                    PmdExportDiagnosticSeverity.DataLoss,
                    section,
                    subject,
                    containsNul.Count,
                    null,
                    null,
                    containsNul.Samples,
                    $"{containsNul.Count} {subject} entry(ies) contain embedded NUL characters forbidden by PMD 1.0."));
            }

            if (nonCp932.Count > 0)
            {
                diagnostics.Add(new(
                    PmdExportDiagnosticCode.TextNotCp932Encodable,
                    PmdExportDiagnosticSeverity.DataLoss,
                    section,
                    subject,
                    nonCp932.Count,
                    null,
                    null,
                    nonCp932.Samples,
                    $"{nonCp932.Count} {subject} entry(ies) contain characters not encodable in CP932 (Shift-JIS)."));
            }

            if (overlong.Count > 0)
            {
                diagnostics.Add(new(
                    PmdExportDiagnosticCode.TextByteLengthExceeded,
                    PmdExportDiagnosticSeverity.DataLoss,
                    section,
                    subject,
                    overlong.Count,
                    maxBytes,
                    maxObservedBytes,
                    overlong.Samples,
                    $"{overlong.Count} {subject} entry(ies) exceed PMD 1.0 CP932 limit of {maxBytes} bytes (max {maxObservedBytes} bytes)."));
            }
        }
    }
}
