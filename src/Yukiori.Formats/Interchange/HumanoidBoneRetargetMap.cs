// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Text;

namespace Yukiori.Formats.Interchange;

/// <summary>
/// VRM / glTF Humanoid bone naming standard.
/// </summary>
public enum HumanoidNamingStandard
{
    /// <summary>VRM 1.0 (<c>VRMC_vrm</c> humanoid specification; thumb uses metacarpal/proximal/distal).</summary>
    Vrm1 = 0,

    /// <summary>VRM 0.x (<c>VRM</c> humanoid specification; thumb uses proximal/intermediate/distal).</summary>
    Vrm0 = 1,
}

/// <summary>
/// Standard 55 VRM 1.0 / glTF Humanoid skeleton bones.
/// </summary>
public enum HumanoidBoneId
{
    Hips = 0,
    Spine,
    Chest,
    UpperChest,
    Neck,
    Head,
    LeftEye,
    RightEye,
    Jaw,

    LeftShoulder,
    LeftUpperArm,
    LeftLowerArm,
    LeftHand,

    RightShoulder,
    RightUpperArm,
    RightLowerArm,
    RightHand,

    LeftUpperLeg,
    LeftLowerLeg,
    LeftFoot,
    LeftToes,

    RightUpperLeg,
    RightLowerLeg,
    RightFoot,
    RightToes,

    LeftThumbMetacarpal,
    LeftThumbProximal,
    LeftThumbDistal,
    LeftIndexProximal,
    LeftIndexIntermediate,
    LeftIndexDistal,
    LeftMiddleProximal,
    LeftMiddleIntermediate,
    LeftMiddleDistal,
    LeftRingProximal,
    LeftRingIntermediate,
    LeftRingDistal,
    LeftLittleProximal,
    LeftLittleIntermediate,
    LeftLittleDistal,

    RightThumbMetacarpal,
    RightThumbProximal,
    RightThumbDistal,
    RightIndexProximal,
    RightIndexIntermediate,
    RightIndexDistal,
    RightMiddleProximal,
    RightMiddleIntermediate,
    RightMiddleDistal,
    RightRingProximal,
    RightRingIntermediate,
    RightRingDistal,
    RightLittleProximal,
    RightLittleIntermediate,
    RightLittleDistal,
}

/// <summary>Severity of a humanoid skeleton mapping or retargeting diagnostic.</summary>
public enum RetargetDiagnosticSeverity
{
    Info = 0,
    Warning = 1,
    Error = 2,
}

/// <summary>Category of a humanoid skeleton mapping or retargeting diagnostic.</summary>
public enum RetargetDiagnosticKind
{
    MissingRequiredBone = 0,
    MissingOptionalBone = 1,
    AmbiguousBoneMatch = 2,
    DuplicateBoneName = 3,
    ContradictoryBoneNames = 4,
    InvalidBoneName = 5,
    UnmappedSourceBone = 6,
    DuplicateBoneIndex = 7,
}

/// <summary>Canonical naming descriptor for a single humanoid bone across VRM 1.0, VRM 0.x, and MMD.</summary>
public sealed record HumanoidBoneDescriptor(
    HumanoidBoneId BoneId,
    string Vrm1Name,
    string Vrm0Name,
    string MmdJapaneseName,
    string MmdEnglishName,
    bool IsRequired,
    IReadOnlyList<string> MmdAliases);

/// <summary>Lightweight skeleton bone entry used for mapping MMD, VRM, or glTF skeletons.</summary>
public sealed record SkeletonBoneEntry(int Index, string Name, string? EnglishName = null);

/// <summary>Structured diagnostic emitted during skeleton bone mapping or retarget plan construction.</summary>
public sealed record RetargetDiagnostic(
    RetargetDiagnosticKind Kind,
    RetargetDiagnosticSeverity Severity,
    HumanoidBoneId? BoneId,
    string Message,
    IReadOnlyList<int> InvolvedBoneIndices);

/// <summary>Resolved binding between a <see cref="HumanoidBoneId"/> and a concrete skeleton bone.</summary>
public sealed record ResolvedHumanoidBone(
    HumanoidBoneId BoneId,
    int BoneIndex,
    string MatchedName,
    bool MatchedViaAlias);

/// <summary>Result of mapping a concrete skeleton's bones to standard humanoid bones.</summary>
public sealed record HumanoidSkeletonMapResult(
    IReadOnlyDictionary<HumanoidBoneId, ResolvedHumanoidBone> MappedBones,
    IReadOnlyList<HumanoidBoneId> MissingRequiredBones,
    IReadOnlyList<HumanoidBoneId> MissingOptionalBones,
    IReadOnlyList<HumanoidBoneId> AmbiguousBones,
    IReadOnlyList<RetargetDiagnostic> Diagnostics)
{
    /// <summary>True if any diagnostic has <see cref="RetargetDiagnosticSeverity.Error"/>.</summary>
    public bool HasBlockingDiagnostics => Diagnostics.Any(d => d.Severity == RetargetDiagnosticSeverity.Error);

    /// <summary>True if every required humanoid bone resolved cleanly without missing or ambiguous entries.</summary>
    public bool IsCompleteForRequiredBones => MissingRequiredBones.Count == 0 && !HasBlockingDiagnostics;
}

/// <summary>A paired source-to-target bone mapping entry for retargeting.</summary>
public sealed record HumanoidBonePair(
    HumanoidBoneId BoneId,
    int SourceBoneIndex,
    string SourceBoneName,
    int TargetBoneIndex,
    string TargetBoneName);

/// <summary>Cross-skeleton retargeting plan built from a mapped source skeleton and target skeleton.</summary>
public sealed record HumanoidRetargetPlan(
    IReadOnlyList<HumanoidBonePair> Pairs,
    IReadOnlyList<HumanoidBoneId> MissingInSource,
    IReadOnlyList<HumanoidBoneId> MissingInTarget,
    IReadOnlyList<RetargetDiagnostic> Diagnostics)
{
    /// <summary>True if any diagnostic has <see cref="RetargetDiagnosticSeverity.Error"/>.</summary>
    public bool HasBlockingDiagnostics => Diagnostics.Any(d => d.Severity == RetargetDiagnosticSeverity.Error);
}

/// <summary>
/// Bidirectional mapping table between VRM / glTF Humanoid standard bones and MMD Japanese / English
/// standard and semi-standard bones, with explicit missing-bone and ambiguity diagnostics.
/// </summary>
public sealed class HumanoidBoneRetargetMap
{
    private readonly ReadOnlyCollection<HumanoidBoneDescriptor> _descriptors;
    private readonly ReadOnlyDictionary<HumanoidBoneId, HumanoidBoneDescriptor> _byId;
    private readonly Dictionary<string, HumanoidBoneId> _vrm1Lookup;
    private readonly Dictionary<string, HumanoidBoneId> _vrm0Lookup;
    private readonly Dictionary<string, (HumanoidBoneId BoneId, int Priority)> _mmdLookup;

    /// <summary>Default immutable mapping table covering all 55 standard VRM/glTF humanoid bones.</summary>
    public static HumanoidBoneRetargetMap Default { get; } = new(CreateDefaultDescriptors());

    private HumanoidBoneRetargetMap(IReadOnlyList<HumanoidBoneDescriptor> descriptors)
    {
        var list = descriptors.ToList();
        _descriptors = list.AsReadOnly();

        var byId = new Dictionary<HumanoidBoneId, HumanoidBoneDescriptor>(list.Count);
        _vrm1Lookup = new Dictionary<string, HumanoidBoneId>(list.Count, StringComparer.Ordinal);
        _vrm0Lookup = new Dictionary<string, HumanoidBoneId>(list.Count, StringComparer.Ordinal);
        _mmdLookup = new Dictionary<string, (HumanoidBoneId, int)>(StringComparer.Ordinal);

        foreach (var descriptor in list)
        {
            if (!byId.TryAdd(descriptor.BoneId, descriptor))
                throw new InvalidOperationException($"Duplicate humanoid bone descriptor for '{descriptor.BoneId}'.");

            RegisterUnique(_vrm1Lookup, descriptor.Vrm1Name, descriptor.BoneId, "VRM 1.0");
            RegisterUnique(_vrm0Lookup, descriptor.Vrm0Name, descriptor.BoneId, "VRM 0.x");
            RegisterUniqueMmd(_mmdLookup, descriptor.MmdJapaneseName, descriptor.BoneId, priority: 0);
            RegisterUniqueMmd(_mmdLookup, descriptor.MmdEnglishName, descriptor.BoneId, priority: 0);

            int aliasPriority = 1;
            foreach (string alias in descriptor.MmdAliases)
            {
                RegisterUniqueMmd(_mmdLookup, alias, descriptor.BoneId, aliasPriority);
                aliasPriority++;
            }
        }

        _byId = new ReadOnlyDictionary<HumanoidBoneId, HumanoidBoneDescriptor>(byId);
    }

    /// <summary>All standard humanoid bone descriptors in canonical order.</summary>
    public IReadOnlyList<HumanoidBoneDescriptor> Descriptors => _descriptors;

    /// <summary>Returns the canonical descriptor for <paramref name="boneId"/>.</summary>
    public HumanoidBoneDescriptor GetDescriptor(HumanoidBoneId boneId)
    {
        if (!_byId.TryGetValue(boneId, out var descriptor))
            throw new ArgumentOutOfRangeException(nameof(boneId), boneId, "Unknown humanoid bone identifier.");
        return descriptor;
    }

    /// <summary>
    /// Creates a derived map that appends custom MMD bone aliases for specific humanoid bones
    /// without mutating <see cref="Default"/>.
    /// </summary>
    public HumanoidBoneRetargetMap WithAdditionalMmdAliases(
        IReadOnlyDictionary<HumanoidBoneId, IReadOnlyList<string>> additionalMmdAliases)
    {
        ArgumentNullException.ThrowIfNull(additionalMmdAliases);
        if (additionalMmdAliases.Count == 0) return this;

        foreach (var (boneId, extras) in additionalMmdAliases)
        {
            if (!_byId.ContainsKey(boneId))
                throw new ArgumentOutOfRangeException(nameof(additionalMmdAliases), boneId, $"Unknown humanoid bone identifier '{boneId}'.");
            if (extras is null)
                throw new ArgumentException($"Custom MMD bone alias list for '{boneId}' must not be null.", nameof(additionalMmdAliases));
        }

        var updated = new List<HumanoidBoneDescriptor>(_descriptors.Count);
        foreach (var descriptor in _descriptors)
        {
            if (additionalMmdAliases.TryGetValue(descriptor.BoneId, out var extras) && extras is { Count: > 0 })
            {
                var merged = new List<string>(descriptor.MmdAliases.Count + extras.Count);
                merged.AddRange(descriptor.MmdAliases);
                foreach (string extra in extras)
                {
                    if (string.IsNullOrWhiteSpace(extra))
                        throw new ArgumentException("Custom MMD bone alias must not be null or whitespace.", nameof(additionalMmdAliases));
                    merged.Add(extra);
                }

                updated.Add(descriptor with { MmdAliases = merged.AsReadOnly() });
            }
            else
            {
                updated.Add(descriptor);
            }
        }

        return new HumanoidBoneRetargetMap(updated);
    }

    /// <summary>Resolves a VRM/glTF humanoid bone name to its <see cref="HumanoidBoneId"/>.</summary>
    public bool TryFromVrmName(
        string? vrmBoneName,
        out HumanoidBoneId boneId,
        HumanoidNamingStandard standard = HumanoidNamingStandard.Vrm1)
    {
        string key = NormalizeBoneName(vrmBoneName);
        if (key.Length == 0)
        {
            boneId = default;
            return false;
        }

        var lookup = standard switch
        {
            HumanoidNamingStandard.Vrm1 => _vrm1Lookup,
            HumanoidNamingStandard.Vrm0 => _vrm0Lookup,
            _ => throw new ArgumentOutOfRangeException(nameof(standard), standard, "Unsupported humanoid naming standard."),
        };

        return lookup.TryGetValue(key, out boneId);
    }

    /// <summary>Returns the canonical VRM/glTF humanoid bone name for <paramref name="boneId"/>.</summary>
    public string ToVrmName(HumanoidBoneId boneId, HumanoidNamingStandard standard = HumanoidNamingStandard.Vrm1)
    {
        var descriptor = GetDescriptor(boneId);
        return standard switch
        {
            HumanoidNamingStandard.Vrm1 => descriptor.Vrm1Name,
            HumanoidNamingStandard.Vrm0 => descriptor.Vrm0Name,
            _ => throw new ArgumentOutOfRangeException(nameof(standard), standard, "Unsupported humanoid naming standard."),
        };
    }

    /// <summary>Resolves an MMD Japanese, English, or known semi-standard alias bone name to its <see cref="HumanoidBoneId"/>.</summary>
    public bool TryFromMmdName(string? mmdBoneName, out HumanoidBoneId boneId)
    {
        string key = NormalizeBoneName(mmdBoneName);
        if (key.Length == 0)
        {
            boneId = default;
            return false;
        }

        if (_mmdLookup.TryGetValue(key, out var match))
        {
            boneId = match.BoneId;
            return true;
        }

        boneId = default;
        return false;
    }

    /// <summary>Returns the canonical MMD Japanese bone name for <paramref name="boneId"/>.</summary>
    public string ToMmdJapaneseName(HumanoidBoneId boneId) => GetDescriptor(boneId).MmdJapaneseName;

    /// <summary>Returns the canonical MMD English bone name for <paramref name="boneId"/>.</summary>
    public string ToMmdEnglishName(HumanoidBoneId boneId) => GetDescriptor(boneId).MmdEnglishName;

    /// <summary>Maps a PMX model's bone table to standard humanoid bones with full missing/ambiguity diagnostics.</summary>
    public HumanoidSkeletonMapResult MapMmdSkeleton(IReadOnlyList<PmxBone> bones)
    {
        ArgumentNullException.ThrowIfNull(bones);
        var entries = new SkeletonBoneEntry[bones.Count];
        for (int i = 0; i < bones.Count; i++)
        {
            var bone = bones[i] ?? throw new ArgumentException($"PMX bone at index {i} is null.", nameof(bones));
            entries[i] = new SkeletonBoneEntry(i, bone.Name, bone.EnglishName);
        }

        return MapMmdSkeleton(entries);
    }

    /// <summary>Maps an MMD skeleton (Japanese and optional English names) to standard humanoid bones.</summary>
    public HumanoidSkeletonMapResult MapMmdSkeleton(IReadOnlyList<SkeletonBoneEntry> bones)
    {
        ArgumentNullException.ThrowIfNull(bones);
        var diagnostics = new List<RetargetDiagnostic>();
        var candidates = new Dictionary<HumanoidBoneId, List<BoneMatchCandidate>>();
        var seenPrimaryNames = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        HashSet<int> duplicateIndices = ValidateBoneEntriesAndCollectDuplicateIndices(bones, diagnostics);

        for (int i = 0; i < bones.Count; i++)
        {
            var entry = bones[i];
            if (duplicateIndices.Contains(entry.Index))
                continue;

            string primaryKey = NormalizeBoneName(entry.Name);
            string englishKey = NormalizeBoneName(entry.EnglishName);

            if (primaryKey.Length == 0 && englishKey.Length == 0)
            {
                diagnostics.Add(new RetargetDiagnostic(
                    RetargetDiagnosticKind.InvalidBoneName,
                    RetargetDiagnosticSeverity.Warning,
                    null,
                    $"Bone at index {entry.Index} has an empty primary and English name.",
                    [entry.Index]));
                continue;
            }

            string duplicateCheckKey = primaryKey.Length > 0 ? primaryKey : englishKey;
            if (duplicateCheckKey.Length > 0)
            {
                if (!seenPrimaryNames.TryGetValue(duplicateCheckKey, out var indices))
                {
                    indices = [];
                    seenPrimaryNames.Add(duplicateCheckKey, indices);
                }

                indices.Add(entry.Index);
            }

            (HumanoidBoneId BoneId, int Priority) primaryMatch = default;
            (HumanoidBoneId BoneId, int Priority) englishMatch = default;
            bool primaryMatched = primaryKey.Length > 0 && _mmdLookup.TryGetValue(primaryKey, out primaryMatch);
            bool englishMatched = englishKey.Length > 0 && _mmdLookup.TryGetValue(englishKey, out englishMatch);

            if (primaryMatched && englishMatched && primaryMatch.BoneId != englishMatch.BoneId)
            {
                bool eitherRequired = GetDescriptor(primaryMatch.BoneId).IsRequired
                    || GetDescriptor(englishMatch.BoneId).IsRequired;
                diagnostics.Add(new RetargetDiagnostic(
                    RetargetDiagnosticKind.ContradictoryBoneNames,
                    eitherRequired ? RetargetDiagnosticSeverity.Error : RetargetDiagnosticSeverity.Warning,
                    primaryMatch.BoneId,
                    $"Bone at index {entry.Index} has contradictory names: '{entry.Name}' maps to {primaryMatch.BoneId}, while '{entry.EnglishName}' maps to {englishMatch.BoneId}.",
                    [entry.Index]));
                continue;
            }

            if (primaryMatched && englishMatched)
            {
                bool usePrimary = primaryMatch.Priority <= englishMatch.Priority;
                int bestPriority = usePrimary ? primaryMatch.Priority : englishMatch.Priority;
                string matchedText = usePrimary ? entry.Name : entry.EnglishName!;
                AddCandidate(candidates, primaryMatch.BoneId, new BoneMatchCandidate(entry.Index, matchedText, bestPriority));
            }
            else if (primaryMatched)
            {
                AddCandidate(candidates, primaryMatch.BoneId, new BoneMatchCandidate(entry.Index, entry.Name, primaryMatch.Priority));
            }
            else if (englishMatched)
            {
                AddCandidate(candidates, englishMatch.BoneId, new BoneMatchCandidate(entry.Index, entry.EnglishName!, englishMatch.Priority));
            }
        }

        EmitDuplicateNameDiagnostics(seenPrimaryNames, diagnostics);
        return FinalizeSkeletonMap(candidates, diagnostics);
    }

    /// <summary>Maps a VRM / glTF humanoid skeleton to standard humanoid bones with explicit missing/ambiguity diagnostics.</summary>
    public HumanoidSkeletonMapResult MapVrmSkeleton(
        IReadOnlyList<SkeletonBoneEntry> bones,
        HumanoidNamingStandard standard = HumanoidNamingStandard.Vrm1)
    {
        ArgumentNullException.ThrowIfNull(bones);
        if (standard is not (HumanoidNamingStandard.Vrm1 or HumanoidNamingStandard.Vrm0))
            throw new ArgumentOutOfRangeException(nameof(standard), standard, "Unsupported humanoid naming standard.");
        var diagnostics = new List<RetargetDiagnostic>();
        var candidates = new Dictionary<HumanoidBoneId, List<BoneMatchCandidate>>();
        var seenNames = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        HashSet<int> duplicateIndices = ValidateBoneEntriesAndCollectDuplicateIndices(bones, diagnostics);

        for (int i = 0; i < bones.Count; i++)
        {
            var entry = bones[i];
            if (duplicateIndices.Contains(entry.Index))
                continue;

            string key = NormalizeBoneName(entry.Name);
            if (key.Length == 0)
            {
                diagnostics.Add(new RetargetDiagnostic(
                    RetargetDiagnosticKind.InvalidBoneName,
                    RetargetDiagnosticSeverity.Warning,
                    null,
                    $"Bone at index {entry.Index} has an empty name.",
                    [entry.Index]));
                continue;
            }

            if (!seenNames.TryGetValue(key, out var indices))
            {
                indices = [];
                seenNames.Add(key, indices);
            }

            indices.Add(entry.Index);

            if (TryFromVrmName(entry.Name, out var boneId, standard))
            {
                AddCandidate(candidates, boneId, new BoneMatchCandidate(entry.Index, entry.Name, Priority: 0));
            }
        }

        EmitDuplicateNameDiagnostics(seenNames, diagnostics);
        return FinalizeSkeletonMap(candidates, diagnostics);
    }

    /// <summary>
    /// Builds a source-to-target retargeting bone pairing plan from two mapped skeletons,
    /// propagating blocking diagnostics and reporting any bone missing on either side.
    /// </summary>
    public static HumanoidRetargetPlan BuildRetargetPlan(
        HumanoidSkeletonMapResult source,
        HumanoidSkeletonMapResult target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        var pairs = new List<HumanoidBonePair>();
        var missingInSource = new List<HumanoidBoneId>();
        var missingInTarget = new List<HumanoidBoneId>();
        var diagnostics = new List<RetargetDiagnostic>();

        foreach (var d in source.Diagnostics)
        {
            if (d.Severity != RetargetDiagnosticSeverity.Info)
                diagnostics.Add(d with { Message = "[Source] " + d.Message });
        }

        foreach (var d in target.Diagnostics)
        {
            if (d.Severity != RetargetDiagnosticSeverity.Info)
                diagnostics.Add(d with { Message = "[Target] " + d.Message });
        }

        foreach (var descriptor in Default.Descriptors)
        {
            HumanoidBoneId boneId = descriptor.BoneId;
            bool hasSource = source.MappedBones.TryGetValue(boneId, out var srcBone);
            bool hasTarget = target.MappedBones.TryGetValue(boneId, out var tgtBone);

            if (hasSource && hasTarget)
            {
                pairs.Add(new HumanoidBonePair(
                    boneId,
                    srcBone!.BoneIndex,
                    srcBone.MatchedName,
                    tgtBone!.BoneIndex,
                    tgtBone.MatchedName));
            }
            else if (hasSource && !hasTarget)
            {
                missingInTarget.Add(boneId);
                diagnostics.Add(new RetargetDiagnostic(
                    RetargetDiagnosticKind.UnmappedSourceBone,
                    descriptor.IsRequired ? RetargetDiagnosticSeverity.Error : RetargetDiagnosticSeverity.Warning,
                    boneId,
                    $"Source bone '{srcBone!.MatchedName}' ({boneId}) has no matching target bone.",
                    [srcBone.BoneIndex]));
            }
            else if (!hasSource && hasTarget)
            {
                missingInSource.Add(boneId);
            }
        }

        return new HumanoidRetargetPlan(
            pairs.AsReadOnly(),
            missingInSource.AsReadOnly(),
            missingInTarget.AsReadOnly(),
            diagnostics.AsReadOnly());
    }

    private HumanoidSkeletonMapResult FinalizeSkeletonMap(
        Dictionary<HumanoidBoneId, List<BoneMatchCandidate>> candidates,
        List<RetargetDiagnostic> diagnostics)
    {
        var mapped = new Dictionary<HumanoidBoneId, ResolvedHumanoidBone>();
        var missingRequired = new List<HumanoidBoneId>();
        var missingOptional = new List<HumanoidBoneId>();
        var ambiguous = new List<HumanoidBoneId>();

        foreach (var descriptor in _descriptors)
        {
            HumanoidBoneId boneId = descriptor.BoneId;
            if (!candidates.TryGetValue(boneId, out var list) || list.Count == 0)
            {
                if (descriptor.IsRequired)
                {
                    missingRequired.Add(boneId);
                    diagnostics.Add(new RetargetDiagnostic(
                        RetargetDiagnosticKind.MissingRequiredBone,
                        RetargetDiagnosticSeverity.Error,
                        boneId,
                        $"Required humanoid bone '{boneId}' (VRM: '{descriptor.Vrm1Name}', MMD: '{descriptor.MmdJapaneseName}' / '{descriptor.MmdEnglishName}') was not found.",
                        Array.Empty<int>()));
                }
                else
                {
                    missingOptional.Add(boneId);
                    diagnostics.Add(new RetargetDiagnostic(
                        RetargetDiagnosticKind.MissingOptionalBone,
                        RetargetDiagnosticSeverity.Info,
                        boneId,
                        $"Optional humanoid bone '{boneId}' was not found.",
                        Array.Empty<int>()));
                }

                continue;
            }

            int bestPriority = list.Min(c => c.Priority);
            var topMatches = list.Where(c => c.Priority == bestPriority).ToList();
            if (topMatches.Count > 1)
            {
                ambiguous.Add(boneId);
                int[] involved = topMatches.Select(m => m.BoneIndex).Distinct().OrderBy(x => x).ToArray();
                diagnostics.Add(new RetargetDiagnostic(
                    RetargetDiagnosticKind.AmbiguousBoneMatch,
                    descriptor.IsRequired ? RetargetDiagnosticSeverity.Error : RetargetDiagnosticSeverity.Warning,
                    boneId,
                    $"Ambiguous match for humanoid bone '{boneId}': multiple skeleton bones ({string.Join(", ", involved)}) matched at equal priority.",
                    involved));
                continue;
            }

            BoneMatchCandidate winner = topMatches[0];
            mapped.Add(boneId, new ResolvedHumanoidBone(
                boneId,
                winner.BoneIndex,
                winner.MatchedName,
                MatchedViaAlias: winner.Priority > 0));
        }

        return new HumanoidSkeletonMapResult(
            new ReadOnlyDictionary<HumanoidBoneId, ResolvedHumanoidBone>(mapped),
            missingRequired.AsReadOnly(),
            missingOptional.AsReadOnly(),
            ambiguous.AsReadOnly(),
            diagnostics.AsReadOnly());
    }

    private static HashSet<int> ValidateBoneEntriesAndCollectDuplicateIndices(
        IReadOnlyList<SkeletonBoneEntry> bones,
        List<RetargetDiagnostic> diagnostics)
    {
        var indexCounts = new Dictionary<int, int>(bones.Count);
        for (int i = 0; i < bones.Count; i++)
        {
            var entry = bones[i] ?? throw new ArgumentException($"Skeleton bone entry at index {i} is null.", nameof(bones));
            if (entry.Index < 0)
                throw new ArgumentOutOfRangeException(nameof(bones), entry.Index, $"Skeleton bone entry at position {i} has a negative physical bone index ({entry.Index}).");

            indexCounts[entry.Index] = indexCounts.TryGetValue(entry.Index, out int count) ? count + 1 : 1;
        }

        var duplicateIndices = new HashSet<int>();
        foreach (var (boneIndex, count) in indexCounts.OrderBy(kv => kv.Key))
        {
            if (count <= 1) continue;
            duplicateIndices.Add(boneIndex);
            diagnostics.Add(new RetargetDiagnostic(
                RetargetDiagnosticKind.DuplicateBoneIndex,
                RetargetDiagnosticSeverity.Error,
                null,
                $"Duplicate physical bone index {boneIndex} appears {count} times in skeleton entries and was excluded from mapping.",
                [boneIndex]));
        }

        return duplicateIndices;
    }

    private static void EmitDuplicateNameDiagnostics(
        Dictionary<string, List<int>> seenNames,
        List<RetargetDiagnostic> diagnostics)
    {
        foreach (var (name, indices) in seenNames)
        {
            if (indices.Count <= 1) continue;
            int[] sorted = indices.OrderBy(x => x).ToArray();
            diagnostics.Add(new RetargetDiagnostic(
                RetargetDiagnosticKind.DuplicateBoneName,
                RetargetDiagnosticSeverity.Warning,
                null,
                $"Duplicate normalized bone name '{name}' appears at bone indices [{string.Join(", ", sorted)}].",
                sorted));
        }
    }

    private static void AddCandidate(
        Dictionary<HumanoidBoneId, List<BoneMatchCandidate>> map,
        HumanoidBoneId boneId,
        BoneMatchCandidate candidate)
    {
        if (!map.TryGetValue(boneId, out var list))
        {
            list = [];
            map.Add(boneId, list);
        }

        list.Add(candidate);
    }

    private static void RegisterUnique(
        Dictionary<string, HumanoidBoneId> lookup,
        string rawName,
        HumanoidBoneId boneId,
        string standardLabel)
    {
        string key = NormalizeBoneName(rawName);
        if (key.Length == 0)
            throw new InvalidOperationException($"Empty {standardLabel} bone name for '{boneId}'.");
        if (!lookup.TryAdd(key, boneId))
            throw new InvalidOperationException($"Duplicate {standardLabel} bone name '{rawName}' for '{boneId}'.");
    }

    private static void RegisterUniqueMmd(
        Dictionary<string, (HumanoidBoneId BoneId, int Priority)> lookup,
        string rawName,
        HumanoidBoneId boneId,
        int priority)
    {
        string key = NormalizeBoneName(rawName);
        if (key.Length == 0)
            throw new InvalidOperationException($"Empty MMD bone name for '{boneId}'.");
        if (lookup.TryGetValue(key, out var existing))
        {
            if (existing.BoneId == boneId)
                return;
            throw new InvalidOperationException(
                $"MMD bone name '{rawName}' collides between '{existing.BoneId}' and '{boneId}'.");
        }

        lookup.Add(key, (boneId, priority));
    }

    internal static string NormalizeBoneName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        string trimmed = name.Trim();
        if (!trimmed.IsNormalized(NormalizationForm.FormC))
            trimmed = trimmed.Normalize(NormalizationForm.FormC);
        var sb = new StringBuilder(trimmed.Length);
        bool previousSpace = false;

        foreach (char raw in trimmed)
        {
            char c = raw switch
            {
                '\u3000' => ' ',
                >= '\uFF01' and <= '\uFF5E' => (char)(raw - 0xFEE0),
                _ => raw,
            };

            if (char.IsWhiteSpace(c))
            {
                if (!previousSpace)
                {
                    sb.Append(' ');
                    previousSpace = true;
                }
            }
            else
            {
                sb.Append(char.ToLowerInvariant(c));
                previousSpace = false;
            }
        }

        return sb.ToString();
    }

    private static HumanoidBoneDescriptor[] CreateDefaultDescriptors() =>
    [
        // Torso & Head
        Bone(HumanoidBoneId.Hips, "hips", "hips", "下半身", "lower body", true, "腰", "waist", "センター", "center"),
        Bone(HumanoidBoneId.Spine, "spine", "spine", "上半身", "upper body", true, "upperbody"),
        Bone(HumanoidBoneId.Chest, "chest", "chest", "上半身2", "upper body2", false, "upper body 2", "upperbody2", "胸"),
        Bone(HumanoidBoneId.UpperChest, "upperChest", "upperChest", "上半身3", "upper body3", false, "upper body 3", "upperbody3"),
        Bone(HumanoidBoneId.Neck, "neck", "neck", "首", "neck", false),
        Bone(HumanoidBoneId.Head, "head", "head", "頭", "head", true),
        Bone(HumanoidBoneId.LeftEye, "leftEye", "leftEye", "左目", "eye_L", false, "left eye"),
        Bone(HumanoidBoneId.RightEye, "rightEye", "rightEye", "右目", "eye_R", false, "right eye"),
        Bone(HumanoidBoneId.Jaw, "jaw", "jaw", "顎", "jaw", false, "あご"),

        // Left Arm
        Bone(HumanoidBoneId.LeftShoulder, "leftShoulder", "leftShoulder", "左肩", "shoulder_L", false, "left shoulder"),
        Bone(HumanoidBoneId.LeftUpperArm, "leftUpperArm", "leftUpperArm", "左腕", "arm_L", true, "left arm", "left upper arm"),
        Bone(HumanoidBoneId.LeftLowerArm, "leftLowerArm", "leftLowerArm", "左ひじ", "elbow_L", true, "左肘", "left elbow", "left lower arm"),
        Bone(HumanoidBoneId.LeftHand, "leftHand", "leftHand", "左手首", "wrist_L", true, "左手", "left wrist", "left hand"),

        // Right Arm
        Bone(HumanoidBoneId.RightShoulder, "rightShoulder", "rightShoulder", "右肩", "shoulder_R", false, "right shoulder"),
        Bone(HumanoidBoneId.RightUpperArm, "rightUpperArm", "rightUpperArm", "右腕", "arm_R", true, "right arm", "right upper arm"),
        Bone(HumanoidBoneId.RightLowerArm, "rightLowerArm", "rightLowerArm", "右ひじ", "elbow_R", true, "右肘", "right elbow", "right lower arm"),
        Bone(HumanoidBoneId.RightHand, "rightHand", "rightHand", "右手首", "wrist_R", true, "右手", "right wrist", "right hand"),

        // Left Leg
        Bone(HumanoidBoneId.LeftUpperLeg, "leftUpperLeg", "leftUpperLeg", "左足", "leg_L", true, "左足D", "left leg", "left upper leg"),
        Bone(HumanoidBoneId.LeftLowerLeg, "leftLowerLeg", "leftLowerLeg", "左ひざ", "knee_L", true, "左ひざD", "左膝", "left knee", "left lower leg"),
        Bone(HumanoidBoneId.LeftFoot, "leftFoot", "leftFoot", "左足首", "ankle_L", true, "左足首D", "left ankle", "left foot"),
        Bone(HumanoidBoneId.LeftToes, "leftToes", "leftToes", "左つま先", "toe_L", false, "左足先EX", "left toe", "left toes"),

        // Right Leg
        Bone(HumanoidBoneId.RightUpperLeg, "rightUpperLeg", "rightUpperLeg", "右足", "leg_R", true, "右足D", "right leg", "right upper leg"),
        Bone(HumanoidBoneId.RightLowerLeg, "rightLowerLeg", "rightLowerLeg", "右ひざ", "knee_R", true, "右ひざD", "右膝", "right knee", "right lower leg"),
        Bone(HumanoidBoneId.RightFoot, "rightFoot", "rightFoot", "右足首", "ankle_R", true, "右足首D", "right ankle", "right foot"),
        Bone(HumanoidBoneId.RightToes, "rightToes", "rightToes", "右つま先", "toe_R", false, "右足先EX", "right toe", "right toes"),

        // Left Hand Fingers (VRM 1.0 thumb: metacarpal/proximal/distal; VRM 0.x thumb: proximal/intermediate/distal)
        Bone(HumanoidBoneId.LeftThumbMetacarpal, "leftThumbMetacarpal", "leftThumbProximal", "左親指０", "thumb0_L", false, "left thumb 0"),
        Bone(HumanoidBoneId.LeftThumbProximal, "leftThumbProximal", "leftThumbIntermediate", "左親指１", "thumb1_L", false, "left thumb 1"),
        Bone(HumanoidBoneId.LeftThumbDistal, "leftThumbDistal", "leftThumbDistal", "左親指２", "thumb2_L", false, "left thumb 2"),
        Bone(HumanoidBoneId.LeftIndexProximal, "leftIndexProximal", "leftIndexProximal", "左人指１", "fore1_L", false, "左人差指１", "index1_L"),
        Bone(HumanoidBoneId.LeftIndexIntermediate, "leftIndexIntermediate", "leftIndexIntermediate", "左人指２", "fore2_L", false, "左人差指２", "index2_L"),
        Bone(HumanoidBoneId.LeftIndexDistal, "leftIndexDistal", "leftIndexDistal", "左人指３", "fore3_L", false, "左人差指３", "index3_L"),
        Bone(HumanoidBoneId.LeftMiddleProximal, "leftMiddleProximal", "leftMiddleProximal", "左中指１", "middle1_L", false),
        Bone(HumanoidBoneId.LeftMiddleIntermediate, "leftMiddleIntermediate", "leftMiddleIntermediate", "左中指２", "middle2_L", false),
        Bone(HumanoidBoneId.LeftMiddleDistal, "leftMiddleDistal", "leftMiddleDistal", "左中指３", "middle3_L", false),
        Bone(HumanoidBoneId.LeftRingProximal, "leftRingProximal", "leftRingProximal", "左薬指１", "third1_L", false, "ring1_L"),
        Bone(HumanoidBoneId.LeftRingIntermediate, "leftRingIntermediate", "leftRingIntermediate", "左薬指２", "third2_L", false, "ring2_L"),
        Bone(HumanoidBoneId.LeftRingDistal, "leftRingDistal", "leftRingDistal", "左薬指３", "third3_L", false, "ring3_L"),
        Bone(HumanoidBoneId.LeftLittleProximal, "leftLittleProximal", "leftLittleProximal", "左小指１", "little1_L", false, "pinky1_L"),
        Bone(HumanoidBoneId.LeftLittleIntermediate, "leftLittleIntermediate", "leftLittleIntermediate", "左小指２", "little2_L", false, "pinky2_L"),
        Bone(HumanoidBoneId.LeftLittleDistal, "leftLittleDistal", "leftLittleDistal", "左小指３", "little3_L", false, "pinky3_L"),

        // Right Hand Fingers
        Bone(HumanoidBoneId.RightThumbMetacarpal, "rightThumbMetacarpal", "rightThumbProximal", "右親指０", "thumb0_R", false, "right thumb 0"),
        Bone(HumanoidBoneId.RightThumbProximal, "rightThumbProximal", "rightThumbIntermediate", "右親指１", "thumb1_R", false, "right thumb 1"),
        Bone(HumanoidBoneId.RightThumbDistal, "rightThumbDistal", "rightThumbDistal", "右親指２", "thumb2_R", false, "right thumb 2"),
        Bone(HumanoidBoneId.RightIndexProximal, "rightIndexProximal", "rightIndexProximal", "右人指１", "fore1_R", false, "右人差指１", "index1_R"),
        Bone(HumanoidBoneId.RightIndexIntermediate, "rightIndexIntermediate", "rightIndexIntermediate", "右人指２", "fore2_R", false, "右人差指２", "index2_R"),
        Bone(HumanoidBoneId.RightIndexDistal, "rightIndexDistal", "rightIndexDistal", "右人指３", "fore3_R", false, "右人差指３", "index3_R"),
        Bone(HumanoidBoneId.RightMiddleProximal, "rightMiddleProximal", "rightMiddleProximal", "右中指１", "middle1_R", false),
        Bone(HumanoidBoneId.RightMiddleIntermediate, "rightMiddleIntermediate", "rightMiddleIntermediate", "右中指２", "middle2_R", false),
        Bone(HumanoidBoneId.RightMiddleDistal, "rightMiddleDistal", "rightMiddleDistal", "右中指３", "middle3_R", false),
        Bone(HumanoidBoneId.RightRingProximal, "rightRingProximal", "rightRingProximal", "右薬指１", "third1_R", false, "ring1_R"),
        Bone(HumanoidBoneId.RightRingIntermediate, "rightRingIntermediate", "rightRingIntermediate", "右薬指２", "third2_R", false, "ring2_R"),
        Bone(HumanoidBoneId.RightRingDistal, "rightRingDistal", "rightRingDistal", "右薬指３", "third3_R", false, "ring3_R"),
        Bone(HumanoidBoneId.RightLittleProximal, "rightLittleProximal", "rightLittleProximal", "右小指１", "little1_R", false, "pinky1_R"),
        Bone(HumanoidBoneId.RightLittleIntermediate, "rightLittleIntermediate", "rightLittleIntermediate", "右小指２", "little2_R", false, "pinky2_R"),
        Bone(HumanoidBoneId.RightLittleDistal, "rightLittleDistal", "rightLittleDistal", "右小指３", "little3_R", false, "pinky3_R"),
    ];

    private static HumanoidBoneDescriptor Bone(
        HumanoidBoneId id,
        string vrm1Name,
        string vrm0Name,
        string mmdJapanese,
        string mmdEnglish,
        bool isRequired,
        params string[] aliases) =>
        new(id, vrm1Name, vrm0Name, mmdJapanese, mmdEnglish, isRequired, Array.AsReadOnly(aliases));

    private readonly record struct BoneMatchCandidate(int BoneIndex, string MatchedName, int Priority);
}
