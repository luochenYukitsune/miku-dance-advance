// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Formats.Pmx.Editing;

/// <summary>Controls how <see cref="PmxWeightRepairPatch"/> handles invalid bone indices or degenerate weights.</summary>
public enum PmxInvalidBonePolicy : byte
{
    /// <summary>Drops invalid slots and renormalizes surviving valid weights; falls back to <see cref="PmxWeightRepairPatch.FallbackBoneIndex"/> if none survive.</summary>
    FallbackToBone = 0,

    /// <summary>Rejects the patch with an exception when any targeted vertex contains invalid bone indices, non-finite/negative weights, or degenerate zero weight sum.</summary>
    Reject = 1,
}

/// <summary>Explicit skinning weight edit targeting a single PMX vertex index.</summary>
public sealed record PmxVertexWeightChange
{
    public required int VertexIndex { get; init; }

    public required PmxVertexWeightType WeightType { get; init; }

    public required IReadOnlyList<int> BoneIndices { get; init; }

    public required IReadOnlyList<float> BoneWeights { get; init; }

    public Vector3 SdefC { get; init; }

    public Vector3 SdefR0 { get; init; }

    public Vector3 SdefR1 { get; init; }
}

/// <summary>Deterministic repair counts returned alongside a repaired <see cref="PmxModel"/>.</summary>
public sealed record PmxWeightRepairSummary
{
    public int InspectedVertices { get; init; }

    public int ModifiedVertices { get; init; }

    public int NormalizedVertices { get; init; }

    public int FallbackVertices { get; init; }

    public int DowngradedSdefVertices { get; init; }
}

/// <summary>
/// Immutable structural patch for PMX vertex skinning weights (BDEF1/BDEF2/BDEF4/SDEF, plus PMX 2.1 QDEF):
/// normalizes weights to sum to 1, enforces PMX conditional slot invariants, validates bone indices,
/// downgrades geometrically degenerate SDEF vertices (non-finite SDEF vectors or duplicate bone indices
/// <c>b0 == b1</c>) with zeroed SDEF vectors, and optionally falls back invalid/degenerate vertices to a
/// valid fallback bone.
/// </summary>
public sealed record PmxWeightRepairPatch : IPmxStructurePatch
{
    public bool RepairAllVertices { get; init; } = true;

    /// <summary>
    /// Optional explicit subset of vertex indices to inspect. When non-<see langword="null"/>,
    /// takes precedence over <see cref="RepairAllVertices"/>.
    /// </summary>
    public IReadOnlyList<int>? TargetVertexIndices { get; init; }

    public IReadOnlyList<PmxVertexWeightChange> VertexWeightEdits { get; init; } = Array.Empty<PmxVertexWeightChange>();

    public PmxInvalidBonePolicy InvalidBonePolicy { get; init; } = PmxInvalidBonePolicy.FallbackToBone;

    public int FallbackBoneIndex { get; init; }

    public float WeightZeroTolerance { get; init; } = 1e-6f;

    public bool IsEmpty => (TargetVertexIndices is not null ? TargetVertexIndices.Count == 0 : !RepairAllVertices)
        && VertexWeightEdits.Count == 0;

    public void Validate(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        _ = Execute(source);
    }

    public PmxModel Apply(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Execute(source).Model;
    }

    public (PmxModel Model, PmxWeightRepairSummary Summary) ApplyWithSummary(PmxModel source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return Execute(source);
    }

    private (PmxModel Model, PmxWeightRepairSummary Summary) Execute(PmxModel source)
    {
        if (VertexWeightEdits is null)
            throw new ArgumentException("VertexWeightEdits must not be null.", nameof(VertexWeightEdits));
        if (InvalidBonePolicy is not (PmxInvalidBonePolicy.FallbackToBone or PmxInvalidBonePolicy.Reject))
            throw new ArgumentOutOfRangeException(nameof(InvalidBonePolicy), InvalidBonePolicy, "Unknown invalid-bone policy.");
        PmxStructureEditValidation.RequireNonNegativeFinite(WeightZeroTolerance, nameof(WeightZeroTolerance));

        int vertexCount = source.Vertices.Count;
        int boneCount = source.Bones.Count;

        if (InvalidBonePolicy == PmxInvalidBonePolicy.FallbackToBone && boneCount > 0)
            PmxStructureEditValidation.RequireIndexInRange(FallbackBoneIndex, boneCount, nameof(FallbackBoneIndex));
        else if (InvalidBonePolicy == PmxInvalidBonePolicy.FallbackToBone && FallbackBoneIndex < 0)
            throw new ArgumentOutOfRangeException(nameof(FallbackBoneIndex), FallbackBoneIndex, "FallbackBoneIndex must be non-negative.");

        var editsByVertex = new Dictionary<int, PmxVertexWeightChange>(VertexWeightEdits.Count);
        for (int i = 0; i < VertexWeightEdits.Count; i++)
        {
            PmxVertexWeightChange edit = VertexWeightEdits[i]
                ?? throw new ArgumentException($"VertexWeightEdits[{i}] must not be null.", nameof(VertexWeightEdits));
            PmxStructureEditValidation.RequireIndexInRange(edit.VertexIndex, vertexCount, $"VertexWeightEdits[{i}].VertexIndex");
            if (!editsByVertex.TryAdd(edit.VertexIndex, edit))
                throw new ArgumentException($"Duplicate weight edit targeting vertex index {edit.VertexIndex}.", nameof(VertexWeightEdits));

            ValidateEditShape(edit, source.Header.IsVersion21, $"VertexWeightEdits[{i}]");
        }

        HashSet<int>? targetSet = null;
        if (TargetVertexIndices is not null)
        {
            targetSet = new HashSet<int>(TargetVertexIndices.Count);
            for (int i = 0; i < TargetVertexIndices.Count; i++)
            {
                int idx = TargetVertexIndices[i];
                PmxStructureEditValidation.RequireIndexInRange(idx, vertexCount, $"TargetVertexIndices[{i}]");
                if (!targetSet.Add(idx))
                    throw new ArgumentException($"Duplicate target vertex index {idx}.", nameof(TargetVertexIndices));
            }
        }

        var repairedVertices = new PmxVertex[vertexCount];
        int inspected = 0;
        int modified = 0;
        int normalized = 0;
        int fallbacks = 0;
        int downgradedSdef = 0;

        for (int i = 0; i < vertexCount; i++)
        {
            PmxVertex original = source.Vertices[i];
            bool hasEdit = editsByVertex.TryGetValue(i, out PmxVertexWeightChange? edit);
            bool shouldInspect = hasEdit || (targetSet is not null ? targetSet.Contains(i) : RepairAllVertices);

            if (!shouldInspect)
            {
                repairedVertices[i] = PmxStructureEditValidation.CloneVertex(original);
                continue;
            }

            inspected++;
            VertexWeightInput input = hasEdit
                ? new VertexWeightInput(
                    edit!.WeightType,
                    edit.BoneIndices,
                    edit.BoneWeights,
                    edit.SdefC,
                    edit.SdefR0,
                    edit.SdefR1)
                : new VertexWeightInput(
                    original.WeightType,
                    original.BoneIndices,
                    original.BoneWeights,
                    original.SdefC,
                    original.SdefR0,
                    original.SdefR1);

            RepairedWeight repaired = RepairSingleVertex(input, i, boneCount, source.Header.IsVersion21);

            var nextVertex = new PmxVertex
            {
                Position = original.Position,
                Normal = original.Normal,
                Uv = original.Uv,
                AdditionalUvs = original.AdditionalUvs.ToArray(),
                WeightType = repaired.WeightType,
                BoneIndices = repaired.BoneIndices,
                BoneWeights = repaired.BoneWeights,
                SdefC = repaired.SdefC,
                SdefR0 = repaired.SdefR0,
                SdefR1 = repaired.SdefR1,
                EdgeScale = original.EdgeScale,
            };

            repairedVertices[i] = nextVertex;

            if (repaired.WasNormalized) normalized++;
            if (repaired.UsedFallback) fallbacks++;
            if (repaired.DowngradedSdef) downgradedSdef++;
            if (!AreWeightsIdentical(original, nextVertex)) modified++;
        }

        PmxModel model = PmxStructureEditValidation.CloneModel(source, vertices: repairedVertices);
        var summary = new PmxWeightRepairSummary
        {
            InspectedVertices = inspected,
            ModifiedVertices = modified,
            NormalizedVertices = normalized,
            FallbackVertices = fallbacks,
            DowngradedSdefVertices = downgradedSdef,
        };
        return (model, summary);
    }

    private static void ValidateEditShape(PmxVertexWeightChange edit, bool isVersion21, string prefix)
    {
        if (edit.WeightType is < PmxVertexWeightType.Bdef1 or > PmxVertexWeightType.Qdef)
            throw new ArgumentOutOfRangeException(prefix + ".WeightType", edit.WeightType, "Unknown PMX vertex weight type.");
        if (edit.WeightType == PmxVertexWeightType.Qdef && !isVersion21)
            throw new ArgumentException($"{prefix}.WeightType QDEF requires PMX 2.1.", prefix + ".WeightType");
        if (edit.BoneIndices is null || edit.BoneIndices.Count != 4)
            throw new ArgumentException($"{prefix}.BoneIndices must contain exactly 4 elements.", prefix + ".BoneIndices");
        if (edit.BoneWeights is null || edit.BoneWeights.Count != 4)
            throw new ArgumentException($"{prefix}.BoneWeights must contain exactly 4 elements.", prefix + ".BoneWeights");
    }

    private RepairedWeight RepairSingleVertex(
        VertexWeightInput input,
        int vertexIndex,
        int boneCount,
        bool isVersion21)
    {
        string prefix = $"vertices[{vertexIndex}]";
        if (input.WeightType is < PmxVertexWeightType.Bdef1 or > PmxVertexWeightType.Qdef)
            throw new ArgumentOutOfRangeException(prefix + ".WeightType", input.WeightType, "Unknown PMX vertex weight type.");
        if (input.WeightType == PmxVertexWeightType.Qdef && !isVersion21)
            throw new ArgumentException($"{prefix}.WeightType QDEF requires PMX 2.1.", prefix + ".WeightType");
        if (input.BoneIndices.Count != 4 || input.BoneWeights.Count != 4)
            throw new ArgumentException($"{prefix} must contain exactly 4 bone indices and 4 weights.", prefix);

        return input.WeightType switch
        {
            PmxVertexWeightType.Bdef1 => RepairBdef1(input, prefix, boneCount),
            PmxVertexWeightType.Bdef2 => RepairTwoBone(input, prefix, boneCount, isSdef: false),
            PmxVertexWeightType.Sdef => RepairTwoBone(input, prefix, boneCount, isSdef: true),
            PmxVertexWeightType.Bdef4 or PmxVertexWeightType.Qdef => RepairFourBone(input, prefix, boneCount),
            _ => throw new ArgumentOutOfRangeException(prefix + ".WeightType", input.WeightType, "Unsupported weight type."),
        };
    }

    private RepairedWeight RepairBdef1(VertexWeightInput input, string prefix, int boneCount)
    {
        int bone0 = input.BoneIndices[0];
        float weight0 = input.BoneWeights[0];
        bool boneValid = IsValidBone(bone0, boneCount);
        bool weightValid = float.IsFinite(weight0) && weight0 > WeightZeroTolerance;

        if (!boneValid)
        {
            if (InvalidBonePolicy == PmxInvalidBonePolicy.Reject)
                throw new ArgumentOutOfRangeException(prefix + ".BoneIndices[0]", bone0, $"{prefix} references invalid bone index {bone0} (boneCount={boneCount}).");
            return CreateFallbackBdef1(prefix, boneCount, downgradedSdef: false);
        }

        if (!weightValid)
        {
            if (InvalidBonePolicy == PmxInvalidBonePolicy.Reject)
                throw new ArgumentException($"{prefix}.BoneWeights[0] must be finite and positive (got {weight0}).", prefix);
            return CreateFallbackBdef1(prefix, boneCount, downgradedSdef: false);
        }

        bool changedWeight = MathF.Abs(weight0 - 1f) > 1e-6f;
        return new RepairedWeight(
            PmxVertexWeightType.Bdef1,
            [bone0, -1, -1, -1],
            [1f, 0f, 0f, 0f],
            default,
            default,
            default,
            WasNormalized: changedWeight,
            UsedFallback: false,
            DowngradedSdef: false);
    }

    private RepairedWeight RepairTwoBone(VertexWeightInput input, string prefix, int boneCount, bool isSdef)
    {
        int b0 = input.BoneIndices[0];
        int b1 = input.BoneIndices[1];
        float w0 = input.BoneWeights[0];
        float w1 = input.BoneWeights[1];

        bool b0Valid = IsValidBone(b0, boneCount);
        bool b1Valid = IsValidBone(b1, boneCount);
        bool w0FiniteNonNeg = float.IsFinite(w0) && w0 >= 0f;
        bool w1FiniteNonNeg = float.IsFinite(w1) && w1 >= 0f;
        bool sdefFinite = !isSdef
            || (PmxStructureEditValidation.IsFinite(input.SdefC)
                && PmxStructureEditValidation.IsFinite(input.SdefR0)
                && PmxStructureEditValidation.IsFinite(input.SdefR1));

        if (InvalidBonePolicy == PmxInvalidBonePolicy.Reject)
        {
            if (!b0Valid)
                throw new ArgumentOutOfRangeException(prefix + ".BoneIndices[0]", b0, $"{prefix} references invalid bone index {b0} (boneCount={boneCount}).");
            if (!b1Valid)
                throw new ArgumentOutOfRangeException(prefix + ".BoneIndices[1]", b1, $"{prefix} references invalid bone index {b1} (boneCount={boneCount}).");
            if (!w0FiniteNonNeg)
                throw new ArgumentException($"{prefix}.BoneWeights[0] must be finite and non-negative (got {w0}).", prefix);
            if (!w1FiniteNonNeg)
                throw new ArgumentException($"{prefix}.BoneWeights[1] must be finite and non-negative (got {w1}).", prefix);
            if (!sdefFinite)
                throw new ArgumentException($"{prefix} contains non-finite SDEF vectors.", prefix);
            if ((double)w0 + w1 <= WeightZeroTolerance)
                throw new ArgumentException($"{prefix} total weight sum is zero/degenerate.", prefix);
        }

        if (b0Valid && b1Valid && w0FiniteNonNeg && w1FiniteNonNeg && (double)w0 + w1 > WeightZeroTolerance)
        {
            double sum = (double)w0 + w1;
            if (isSdef && b0 == b1)
            {
                // Geometrically degenerate SDEF (same bone on both slots): collapse cleanly to BDEF1 with zeroed SDEF vectors.
                return new RepairedWeight(
                    PmxVertexWeightType.Bdef1,
                    [b0, -1, -1, -1],
                    [1f, 0f, 0f, 0f],
                    default,
                    default,
                    default,
                    WasNormalized: MathF.Abs((float)sum - 1f) > 1e-6f,
                    UsedFallback: false,
                    DowngradedSdef: true);
            }

            float nw0 = Math.Clamp((float)(w0 / sum), 0f, 1f);
            float nw1 = 1f - nw0;
            bool wasNormalized = MathF.Abs(nw0 - w0) > 1e-6f || MathF.Abs(nw1 - w1) > 1e-6f;

            if (isSdef && sdefFinite)
            {
                return new RepairedWeight(
                    PmxVertexWeightType.Sdef,
                    [b0, b1, -1, -1],
                    [nw0, nw1, 0f, 0f],
                    input.SdefC,
                    input.SdefR0,
                    input.SdefR1,
                    WasNormalized: wasNormalized,
                    UsedFallback: false,
                    DowngradedSdef: false);
            }

            return new RepairedWeight(
                PmxVertexWeightType.Bdef2,
                [b0, b1, -1, -1],
                [nw0, nw1, 0f, 0f],
                default,
                default,
                default,
                WasNormalized: wasNormalized,
                UsedFallback: false,
                DowngradedSdef: isSdef && !sdefFinite);
        }

        bool slot0Survives = b0Valid && w0FiniteNonNeg && w0 > WeightZeroTolerance;
        bool slot1Survives = b1Valid && w1FiniteNonNeg && w1 > WeightZeroTolerance;

        if (slot0Survives && !slot1Survives)
        {
            return new RepairedWeight(
                PmxVertexWeightType.Bdef1,
                [b0, -1, -1, -1],
                [1f, 0f, 0f, 0f],
                default,
                default,
                default,
                WasNormalized: true,
                UsedFallback: !b1Valid || !w1FiniteNonNeg,
                DowngradedSdef: isSdef);
        }

        if (slot1Survives && !slot0Survives)
        {
            return new RepairedWeight(
                PmxVertexWeightType.Bdef1,
                [b1, -1, -1, -1],
                [1f, 0f, 0f, 0f],
                default,
                default,
                default,
                WasNormalized: true,
                UsedFallback: !b0Valid || !w0FiniteNonNeg,
                DowngradedSdef: isSdef);
        }

        return CreateFallbackBdef1(prefix, boneCount, downgradedSdef: isSdef);
    }

    private RepairedWeight RepairFourBone(VertexWeightInput input, string prefix, int boneCount)
    {
        var outIndices = new[] { -1, -1, -1, -1 };
        var rawWeights = new double[4];
        double sum = 0.0;
        bool droppedInvalidBone = false;

        for (int s = 0; s < 4; s++)
        {
            int b = input.BoneIndices[s];
            float w = input.BoneWeights[s];
            bool wFiniteNonNeg = float.IsFinite(w) && w >= 0f;

            if (InvalidBonePolicy == PmxInvalidBonePolicy.Reject)
            {
                if (!wFiniteNonNeg)
                    throw new ArgumentException($"{prefix}.BoneWeights[{s}] must be finite and non-negative (got {w}).", prefix);
                if (b < -1 || b >= boneCount)
                    throw new ArgumentOutOfRangeException($"{prefix}.BoneIndices[{s}]", b, $"{prefix} references invalid bone index {b} (boneCount={boneCount}).");
                if (b == -1 && w > WeightZeroTolerance)
                    throw new ArgumentException($"{prefix}.BoneIndices[{s}] is -1 with positive weight {w}.", prefix);
            }

            if (IsValidBone(b, boneCount) && wFiniteNonNeg)
            {
                outIndices[s] = b;
                if (w > WeightZeroTolerance)
                {
                    rawWeights[s] = w;
                    sum += w;
                }
            }
            else if (b != -1 || !wFiniteNonNeg)
            {
                droppedInvalidBone = true;
            }
        }

        if (sum <= WeightZeroTolerance)
        {
            if (InvalidBonePolicy == PmxInvalidBonePolicy.Reject)
                throw new ArgumentException($"{prefix} total weight sum is zero/degenerate.", prefix);
            return CreateFallbackBdef1(prefix, boneCount, downgradedSdef: false);
        }

        var outWeights = new float[4];
        bool wasNormalized = false;
        for (int s = 0; s < 4; s++)
        {
            if (rawWeights[s] > 0.0)
            {
                float normalizedWeight = (float)(rawWeights[s] / sum);
                outWeights[s] = normalizedWeight;
                if (MathF.Abs(normalizedWeight - input.BoneWeights[s]) > 1e-6f)
                    wasNormalized = true;
            }
            else
            {
                outWeights[s] = 0f;
                if (input.BoneWeights[s] != 0f)
                    wasNormalized = true;
            }
        }

        return new RepairedWeight(
            input.WeightType,
            outIndices,
            outWeights,
            default,
            default,
            default,
            WasNormalized: wasNormalized,
            UsedFallback: droppedInvalidBone,
            DowngradedSdef: false);
    }

    private RepairedWeight CreateFallbackBdef1(string prefix, int boneCount, bool downgradedSdef)
    {
        if (boneCount <= 0)
            throw new InvalidOperationException($"{prefix} requires fallback to a bone, but the model has no bones.");
        PmxStructureEditValidation.RequireIndexInRange(FallbackBoneIndex, boneCount, nameof(FallbackBoneIndex));

        return new RepairedWeight(
            PmxVertexWeightType.Bdef1,
            [FallbackBoneIndex, -1, -1, -1],
            [1f, 0f, 0f, 0f],
            default,
            default,
            default,
            WasNormalized: true,
            UsedFallback: true,
            DowngradedSdef: downgradedSdef);
    }

    private static bool IsValidBone(int boneIndex, int boneCount)
        => boneIndex >= 0 && boneIndex < boneCount;

    private static bool AreWeightsIdentical(PmxVertex a, PmxVertex b)
    {
        if (a.WeightType != b.WeightType
            || a.SdefC != b.SdefC
            || a.SdefR0 != b.SdefR0
            || a.SdefR1 != b.SdefR1)
        {
            return false;
        }

        for (int i = 0; i < 4; i++)
        {
            if (a.BoneIndices[i] != b.BoneIndices[i] || a.BoneWeights[i] != b.BoneWeights[i])
                return false;
        }

        return true;
    }

    private readonly record struct VertexWeightInput(
        PmxVertexWeightType WeightType,
        IReadOnlyList<int> BoneIndices,
        IReadOnlyList<float> BoneWeights,
        Vector3 SdefC,
        Vector3 SdefR0,
        Vector3 SdefR1);

    private readonly record struct RepairedWeight(
        PmxVertexWeightType WeightType,
        int[] BoneIndices,
        float[] BoneWeights,
        Vector3 SdefC,
        Vector3 SdefR0,
        Vector3 SdefR1,
        bool WasNormalized,
        bool UsedFallback,
        bool DowngradedSdef);
}
