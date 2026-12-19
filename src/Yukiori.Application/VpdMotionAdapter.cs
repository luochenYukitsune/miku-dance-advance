// Pose name lookup reference: Saba MMDModel::LoadPose, MMDModel.cpp:172-218
// @29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332, MIT, Copyright (c) 2016-2017 benikabocha.
// This managed adapter keeps the project's native coordinates and delegates editing to MotionEditor.
// -----------------------------------------------------------------------------
// Local MDA/Yukiori original additions and adaptations:
// Copyright (c) 2026 luochen Yukitsune. SPDX-License-Identifier: MPL-2.0
// (Subject to the retained upstream license and copyright terms above.)
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Unicode;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>Identifies whether a VPD binding targets a PMX bone or morph.</summary>
public enum VpdBindingTargetKind
{
    Bone,
    Morph
}

/// <summary>Describes a single VPD source record bound to a PMX bone or morph in source order.</summary>
public sealed record VpdBindingReference(VpdBindingTargetKind Kind, int SourceIndex, string TargetName);

/// <summary>Result of preparing VPD bytes against a target PMX model, including a competing CP932 interpretation
/// when non-ASCII UTF-8 input without a BOM yields different source-order bindings.</summary>
public sealed record VpdPreparedMotion(
    VmdMotion? Automatic,
    VmdMotion? Alternative = null,
    VpdBindingReference? AutomaticDifference = null,
    VpdBindingReference? AlternativeDifference = null)
{
    /// <summary>True when UTF-8 and CP932 interpretations bind different records and caller disambiguation is required.</summary>
    public bool RequiresDisambiguation => Alternative is not null;
}

/// <summary>Converts a VPD snapshot or raw VPD bytes to named records for an explicit MotionEditor registration
/// or standalone headless runtime evaluation. Record indices never select PMX bones; registration conflict
/// confirmation and undo remain caller-controlled.</summary>
public static class VpdMotionAdapter
{
    /// <summary>Reads raw VPD bytes using explicit <see cref="VpdReadOptions"/> (without interactive encoding disambiguation)
    /// and converts matched bone and morph records against <paramref name="model"/>.</summary>
    public static VmdMotion Prepare(ReadOnlyMemory<byte> bytes, PmxModel model, uint frame = 0,
        VpdReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        var pose = ReadPose(bytes, options ?? new VpdReadOptions(), cancellationToken);
        return Convert(pose, model, frame);
    }

    /// <summary>Reads raw VPD bytes and resolves competing UTF-8 vs. CP932 source-order bindings against
    /// <paramref name="model"/> without requiring any editor UI or project session. When <paramref name="options"/>
    /// specifies an explicit encoding other than <see cref="VpdTextEncoding.Auto"/>, no disambiguation is performed.</summary>
    public static VpdPreparedMotion PrepareDisambiguated(ReadOnlyMemory<byte> bytes, PmxModel model, uint frame = 0,
        VpdReadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        var effective = options ?? new VpdReadOptions();
        if (effective.Encoding != VpdTextEncoding.Auto)
            return new(Prepare(bytes, model, frame, effective, cancellationToken));

        var primary = ReadPose(bytes, effective, cancellationToken);
        // Auto already chose CP932 for invalid UTF-8. A BOM is authoritative and ASCII is identical.
        ReadOnlySpan<byte> span = bytes.Span;
        if (span.StartsWith("\uFEFF"u8) || Ascii.IsValid(span) || !Utf8.IsValid(span))
            return new(Convert(primary, model, frame));

        var cp932Options = new VpdReadOptions
        {
            Encoding = VpdTextEncoding.Cp932,
            MaxInputBytes = effective.MaxInputBytes,
            MaxElementCount = effective.MaxElementCount
        };
        VpdPose alternate;
        VmdMotion cp932;
        try
        {
            alternate = ReadPose(bytes, cp932Options, cancellationToken);
            cp932 = Convert(alternate, model, frame);
        }
        catch (Exception error) when (error is VpdFormatException or NotSupportedException
            or ArgumentException { ParamName: "pose" or "model" })
        {
            // An invalid or unmatched alternative cannot replace the normal import or mask its errors.
            return new(Convert(primary, model, frame));
        }

        cancellationToken.ThrowIfCancellationRequested();
        VmdMotion? utf8;
        try { utf8 = Convert(primary, model, frame); }
        catch (NotSupportedException) { utf8 = null; } // No matching names. CP932 still needs explicit approval.

        cancellationToken.ThrowIfCancellationRequested();
        using var left = EnumerateBindings(primary, utf8).GetEnumerator();
        using var right = EnumerateBindings(alternate, cp932).GetEnumerator();
        while (true)
        {
            bool hasLeft = left.MoveNext(), hasRight = right.MoveNext();
            if (!hasLeft && !hasRight) return new(utf8);
            if (!hasLeft || !hasRight || left.Current != right.Current)
                return new(utf8, cp932, hasLeft ? left.Current : null, hasRight ? right.Current : null);
        }
    }

    public static VmdMotion Convert(VpdPose pose, PmxModel model, uint frame = 0)
    {
        ArgumentNullException.ThrowIfNull(pose);
        ArgumentNullException.ThrowIfNull(model);
        var sourceBones = pose.Bones.ToArray(); var sourceMorphs = pose.Morphs.ToArray();
        var indices = new HashSet<int>(); var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bone in sourceBones)
        {
            if (bone is null || bone.Index < 0 || !indices.Add(bone.Index))
                throw new ArgumentException("VPD bone records need distinct nonnegative indices.", nameof(pose));
            ValidateName(bone.BoneName, names, "bone");
            var t = bone.Translation; var q = bone.Rotation;
            if (!float.IsFinite(t.X) || !float.IsFinite(t.Y) || !float.IsFinite(t.Z)
                || !float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W)
                || (q.X == 0 && q.Y == 0 && q.Z == 0 && q.W == 0))
                throw new ArgumentException($"VPD bone '{bone.BoneName}' requires finite values and a nonzero quaternion.", nameof(pose));
        }
        indices.Clear(); names.Clear();
        foreach (var morph in sourceMorphs)
        {
            if (morph is null || morph.Index < 0 || !indices.Add(morph.Index) || !float.IsFinite(morph.Weight))
                throw new ArgumentException("VPD morph records need distinct nonnegative indices and finite weights.", nameof(pose));
            ValidateName(morph.MorphName, names, "morph");
        }
        if (model.Bones is null || model.Morphs is null)
            throw new ArgumentException("Target model requires bone and morph collections.", nameof(model));
        var boneCounts = Counts(model.Bones.Select(b => b?.Name), "bone");
        var morphCounts = Counts(model.Morphs.Select(m => m?.Name), "morph");
        var diagnostics = new List<string>();
        bool Matched(string name, Dictionary<string, int> counts, string kind)
        {
            if (!counts.TryGetValue(name, out int count))
            {
                diagnostics.Add($"VPD {kind} '{name}' has no exact PMX name match and was not registered.");
                return false;
            }
            if (count != 1) throw new ArgumentException($"VPD {kind} '{name}' matches multiple PMX records; index fallback is forbidden.", nameof(model));
            return true;
        }
        byte[] linear = PmmMotionAdapter.ConvertBoneInterpolation(
            [20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107]);
        var bones = sourceBones.Where(b => Matched(b.BoneName, boneCounts, "bone")).Select(b => new VmdBoneKeyframe
        { BoneName = b.BoneName, Frame = frame, Translation = b.Translation, Rotation = b.Rotation, Interpolation = linear }).ToArray();
        var morphs = sourceMorphs.Where(m => Matched(m.MorphName, morphCounts, "morph")).Select(m => new VmdMorphKeyframe
        { MorphName = m.MorphName, Frame = frame, Weight = m.Weight }).ToArray();
        if (bones.Length == 0 && morphs.Length == 0)
            throw new NotSupportedException("VPD has no exact bone or morph names matching the PMX model.");
        return new()
        {
            ModelName = model.Name, BoneKeyframes = Array.AsReadOnly(bones), MorphKeyframes = Array.AsReadOnly(morphs),
            Diagnostics = diagnostics.AsReadOnly()
        };
    }

    private static void ValidateName(string name, HashSet<string> names, string kind)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('\0') || !names.Add(name))
            throw new ArgumentException($"VPD {kind} names must be nonempty, NUL-free and distinct.", nameof(name));
    }

    private static Dictionary<string, int> Counts(IEnumerable<string?> names, string kind)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string? name in names)
        {
            if (name is null || name.Contains('\0'))
                throw new ArgumentException($"Target PMX {kind} records need valid names.", nameof(names));
            counts[name] = counts.GetValueOrDefault(name) + 1;
        }
        return counts;
    }

    private static VpdPose ReadPose(ReadOnlyMemory<byte> bytes, VpdReadOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = MemoryMarshal.TryGetArray(bytes, out var segment) && segment.Array is not null
            ? new MemoryStream(segment.Array, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(bytes.ToArray(), writable: false);
        var pose = VpdReader.Read(input, options);
        cancellationToken.ThrowIfCancellationRequested();
        return pose;
    }

    // The adapter emits unique matches in source order, skipping unmatched records. Keep the source
    // index for comparison only: equal key counts or equal sets of target names do not identify a binding.
    private static IEnumerable<VpdBindingReference> EnumerateBindings(VpdPose source, VmdMotion? motion)
    {
        if (motion is null) yield break;
        int key = 0;
        foreach (var bone in source.Bones)
        {
            if (key < motion.BoneKeyframes.Count && motion.BoneKeyframes[key].BoneName == bone.BoneName)
            {
                yield return new(VpdBindingTargetKind.Bone, bone.Index, bone.BoneName);
                key++;
            }
        }
        key = 0;
        foreach (var morph in source.Morphs)
        {
            if (key < motion.MorphKeyframes.Count && motion.MorphKeyframes[key].MorphName == morph.MorphName)
            {
                yield return new(VpdBindingTargetKind.Morph, morph.Index, morph.MorphName);
                key++;
            }
        }
    }
}
