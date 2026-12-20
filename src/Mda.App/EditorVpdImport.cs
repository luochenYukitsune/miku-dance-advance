// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Formats;

namespace Mda.App;

/// <summary>Thin editor UI wrapper that freezes bounded VPD bytes through <see cref="EditorProjectInterchange"/>
/// and formats bounded dialog preview examples from <see cref="VpdMotionAdapter.PrepareDisambiguated"/>.</summary>
internal sealed record EditorVpdImport(VmdMotion? Automatic, VmdMotion? Alternative = null,
    string? Utf8Example = null, string? Cp932Example = null)
{
    public static EditorVpdImport Prepare(string path, PmxModel model, uint frame, CancellationToken token)
        => FromPrepared(EditorProjectInterchange.PrepareVpdDisambiguated(path, model, frame, token: token));

    internal static EditorVpdImport FromPrepared(VpdPreparedMotion prepared)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        return new(
            prepared.Automatic,
            prepared.Alternative,
            FormatExample(prepared.AutomaticDifference),
            FormatExample(prepared.AlternativeDifference));
    }

    private static string? FormatExample(VpdBindingReference? binding)
    {
        if (binding is null) return null;
        // Dialog examples are bounded; comparison in VpdMotionAdapter always uses the full ordinal name.
        const int previewLength = 48;
        string name = binding.TargetName;
        if (name.Length > previewLength)
        {
            int end = char.IsHighSurrogate(name[previewLength - 1]) ? previewLength - 1 : previewLength;
            name = name[..end] + "…";
        }
        return $"{(binding.Kind == VpdBindingTargetKind.Morph ? "Morph" : "Bone")}{binding.SourceIndex} → {name}";
    }
}
