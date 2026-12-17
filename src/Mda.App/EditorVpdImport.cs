// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Formats;

namespace Mda.App;

/// <summary>Only the built-in file importer resolves competing bindings against the selected model.</summary>
internal sealed record EditorVpdImport(VmdMotion? Automatic, VmdMotion? Alternative = null,
    string? Utf8Example = null, string? Cp932Example = null)
{
    public static EditorVpdImport Prepare(string path, PmxModel model, uint frame, CancellationToken token)
    {
        var bytes = EditorProjectInterchange.ReadImportBytes(path, new VpdReadOptions().MaxInputBytes, token, "VPD");
        VpdPose Read(VpdTextEncoding encoding)
        {
            token.ThrowIfCancellationRequested();
            using var input = new MemoryStream(bytes, writable: false);
            var pose = VpdReader.Read(input, new() { Encoding = encoding });
            token.ThrowIfCancellationRequested();
            return pose;
        }

        var primary = Read(VpdTextEncoding.Auto);
        // Auto already chose CP932 for invalid UTF-8. A BOM is authoritative and ASCII is identical.
        if (bytes.AsSpan().StartsWith("\uFEFF"u8) || System.Text.Ascii.IsValid(bytes) || !System.Text.Unicode.Utf8.IsValid(bytes))
            return new(VpdMotionAdapter.Convert(primary, model, frame));

        VpdPose alternate;
        VmdMotion cp932;
        try
        {
            alternate = Read(VpdTextEncoding.Cp932);
            cp932 = VpdMotionAdapter.Convert(alternate, model, frame);
        }
        catch (Exception error) when (error is VpdFormatException or NotSupportedException
            or ArgumentException { ParamName: "pose" or "model" })
        {
            // An invalid or unmatched alternative cannot replace the normal import or mask its errors.
            return new(VpdMotionAdapter.Convert(primary, model, frame));
        }

        token.ThrowIfCancellationRequested();
        VmdMotion? utf8;
        try { utf8 = VpdMotionAdapter.Convert(primary, model, frame); }
        catch (NotSupportedException) { utf8 = null; } // No matching names. CP932 still needs explicit approval.

        token.ThrowIfCancellationRequested();
        using var left = Bindings(primary, utf8).GetEnumerator();
        using var right = Bindings(alternate, cp932).GetEnumerator();
        while (true)
        {
            bool hasLeft = left.MoveNext(), hasRight = right.MoveNext();
            if (!hasLeft && !hasRight) return new(utf8);
            if (!hasLeft || !hasRight || left.Current != right.Current)
                return new(utf8, cp932, hasLeft ? Describe(left.Current) : null, hasRight ? Describe(right.Current) : null);
        }
    }

    // The adapter emits unique matches in source order, skipping unmatched records. Keep the source
    // index for comparison only: equal key counts or equal sets of target names do not identify a binding.
    private static IEnumerable<(bool Morph, int Index, string Name)> Bindings(VpdPose source, VmdMotion? motion)
    {
        if (motion is null) yield break;
        int key = 0;
        foreach (var bone in source.Bones)
            if (key < motion.BoneKeyframes.Count && motion.BoneKeyframes[key].BoneName == bone.BoneName)
            {
                yield return (false, bone.Index, bone.BoneName);
                key++;
            }
        key = 0;
        foreach (var morph in source.Morphs)
            if (key < motion.MorphKeyframes.Count && motion.MorphKeyframes[key].MorphName == morph.MorphName)
            {
                yield return (true, morph.Index, morph.MorphName);
                key++;
            }
    }

    private static string Describe((bool Morph, int Index, string Name) binding)
    {
        // Dialog examples are bounded, comparison above always uses the full ordinal name.
        const int previewLength = 48;
        string name = binding.Name;
        if (name.Length > previewLength)
        {
            int end = char.IsHighSurrogate(name[previewLength - 1]) ? previewLength - 1 : previewLength;
            name = name[..end] + "…";
        }
        return $"{(binding.Morph ? "Morph" : "Bone")}{binding.Index} → {name}";
    }
}
