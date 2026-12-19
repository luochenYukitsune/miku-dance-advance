// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;

namespace Mda.App;

internal enum EditorFileOpenKind { Project, Pmm, Model, Motion, Pose }

/// <summary>One OS/command-line request. Native identity is checked before any renderer or editor is created.</summary>
internal sealed record EditorFileOpenRequest(string FullPath, EditorFileOpenKind Kind, EditorProjectFormat? ProjectFormat)
{
    internal static EditorFileOpenRequest? Prepare(IReadOnlyList<string> args, EditorPreferences preferences,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(preferences);
        token.ThrowIfCancellationRequested();
        if (args.Count == 0) return null;
        string raw = args.Count switch
        {
            1 when !args[0].StartsWith("--", StringComparison.Ordinal) => args[0],
            2 when args[0] == "--open" => args[1],
            _ => throw new ArgumentException(EditorLocalization.Text("Mda.Text.FileOpen.OneFile"))
        };
        string full = Path.GetFullPath(raw);
        if (!File.Exists(full)) throw new FileNotFoundException(EditorLocalization.Text("Mda.Text.FileOpen.NotFound"), full);
        var kind = Path.GetExtension(full).ToLowerInvariant() switch
        {
            ".pma" or ".pmc" => EditorFileOpenKind.Project,
            ".pmm" => EditorFileOpenKind.Pmm,
            ".pmx" or ".pmd" => EditorFileOpenKind.Model,
            ".vmd" => EditorFileOpenKind.Motion,
            ".vpd" => EditorFileOpenKind.Pose,
            _ => throw new NotSupportedException(EditorLocalization.Text("Mda.Text.FileOpen.Unsupported"))
        };
        var format = kind == EditorFileOpenKind.Project
            ? EditorProjectFormat.FromPackageFormat(PmaProjectStore.InspectPackageFormat(full, new()
            {
                MaxPackageBytes = preferences.PmaPackageMaxBytes,
                MaxExpandedBytes = preferences.PmaExpandedMaxBytes,
                MaxEntryBytes = preferences.PmaEntryMaxBytes
            }, token)) : null;
        return new(full, kind, format);
    }

    internal static EditorFileOpenRequest PrepareProject(string path, EditorPreferences preferences,
        EditorProjectFormat currentFormat, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(currentFormat);
        var request = Prepare(["--open", path], preferences, token)!;
        if (request.Kind is not (EditorFileOpenKind.Project or EditorFileOpenKind.Pmm))
            throw new NotSupportedException(EditorLocalization.Text("Mda.Text.FileOpen.Unsupported"));
        if (request.Kind == EditorFileOpenKind.Project && request.ProjectFormat != currentFormat)
            throw EditorLocalization.NotSupported("Mda.Text.FileOpen.EngineMismatch");
        return request;
    }
}
