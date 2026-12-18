// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Mda.App;

internal enum EditorFileDropIssue
{
    None,
    BlockedByDialogOrBusy,
    Empty,
    ContainsFolder,
    TooManyFiles,
    UnsupportedExtension,
    ProjectMustBeAlone
}

internal readonly record struct EditorFileDropInspection(
    bool CanAccept,
    EditorFileDropIssue Issue,
    string MessageKey,
    int AcceptedCount,
    bool HasProject,
    bool HasModel,
    bool HasMotionOrPose,
    string? RejectedExample = null)
{
    internal string FormatMessage() => Issue switch
    {
        EditorFileDropIssue.UnsupportedExtension when !string.IsNullOrEmpty(RejectedExample)
            => EditorLocalization.Format(MessageKey, RejectedExample),
        EditorFileDropIssue.None when !HasProject
            => EditorLocalization.Format(MessageKey, AcceptedCount),
        _ => EditorLocalization.Text(MessageKey)
    };
}

/// <summary>Preflights one bounded file drop before any editor operation can change the workspace.</summary>
internal sealed record EditorFileDropPlan
{
    internal const int MaximumPaths = 32;

    private EditorFileDropPlan(EditorFileOpenRequest[] requests) => Requests = Array.AsReadOnly(requests);

    internal IReadOnlyList<EditorFileOpenRequest> Requests { get; }

    /// <summary>Read-only drag diagnostics; checks host state, count, and extensions without reading files.</summary>
    internal static EditorFileDropInspection InspectSelection(
        IReadOnlyList<string>? paths,
        bool containsFolder = false,
        bool exceedsLimit = false,
        bool blockedByDialogOrBusy = false)
    {
        if (blockedByDialogOrBusy)
            return new(false, EditorFileDropIssue.BlockedByDialogOrBusy, "Mda.Text.FileDrop.BlockedByDialog", 0, false, false, false);
        if (containsFolder)
            return new(false, EditorFileDropIssue.ContainsFolder, "Mda.Text.FileDrop.FolderNotSupported", 0, false, false, false);
        if (exceedsLimit || (paths is not null && paths.Count > MaximumPaths))
            return new(false, EditorFileDropIssue.TooManyFiles, "Mda.Text.FileDrop.TooManyFiles", 0, false, false, false);
        if (paths is null || paths.Count == 0)
            return new(false, EditorFileDropIssue.Empty, "Mda.Text.FileDrop.InvalidSelection", 0, false, false, false);

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var unique = new HashSet<string>(comparer);
        bool hasProject = false, hasModel = false, hasMotionOrPose = false;
        foreach (string path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
                return new(false, EditorFileDropIssue.UnsupportedExtension, "Mda.Text.FileDrop.InvalidSelection", 0, false, false, false);
            string extension = Path.GetExtension(path).ToLowerInvariant();
            switch (extension)
            {
                case ".pma" or ".pmc" or ".pmm": hasProject = true; break;
                case ".pmx" or ".pmd": hasModel = true; break;
                case ".vmd" or ".vpd": hasMotionOrPose = true; break;
                default:
                    string sample = string.IsNullOrEmpty(extension) ? Path.GetFileName(path) : extension;
                    string key = string.IsNullOrEmpty(sample) ? "Mda.Text.FileDrop.InvalidSelection" : "Mda.Text.FileDrop.UnsupportedExtension";
                    return new(false, EditorFileDropIssue.UnsupportedExtension, key, 0, false, false, false, sample);
            }
            string normalized;
            try { normalized = Path.GetFullPath(path); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return new(false, EditorFileDropIssue.UnsupportedExtension, "Mda.Text.FileDrop.InvalidSelection", 0, false, false, false);
            }
            unique.Add(normalized);
        }

        if (hasProject && unique.Count > 1)
            return new(false, EditorFileDropIssue.ProjectMustBeAlone, "Mda.Text.FileDrop.ProjectAlone", 0, true, hasModel, hasMotionOrPose);

        string hintKey = hasProject ? "Mda.Text.FileDrop.Hint.OpenProject"
            : hasModel && hasMotionOrPose ? "Mda.Text.FileDrop.Hint.ImportModelsAndMotions"
            : hasModel ? "Mda.Text.FileDrop.Hint.ImportModels"
            : "Mda.Text.FileDrop.Hint.ImportMotions";
        return new(true, EditorFileDropIssue.None, hintKey, unique.Count, hasProject, hasModel, hasMotionOrPose);
    }

    /// <summary>Drag feedback checks names only; package inspection and file reads belong to Prepare.</summary>
    internal static bool CanAcceptPaths(IReadOnlyList<string> paths) => InspectSelection(paths).CanAccept;

    internal static EditorFileDropPlan Prepare(IReadOnlyList<string> paths, EditorPreferences preferences,
        EditorProjectFormat currentFormat, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(currentFormat);
        token.ThrowIfCancellationRequested();
        var inspection = InspectSelection(paths);
        if (!inspection.CanAccept)
        {
            if (inspection.Issue == EditorFileDropIssue.ProjectMustBeAlone)
                throw EditorLocalization.Error("Mda.Text.FileDrop.ProjectAlone");
            throw EditorLocalization.Error("Mda.Text.FileDrop.InvalidSelection");
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var unique = new List<string>(paths.Count);
        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            string full = Path.GetFullPath(path);
            if (seen.Add(full)) unique.Add(full);
        }

        var requests = new List<EditorFileOpenRequest>(unique.Count);
        foreach (string path in unique)
        {
            token.ThrowIfCancellationRequested();
            var request = EditorFileOpenRequest.Prepare([path], preferences, token)!;
            if (request.Kind == EditorFileOpenKind.Project && request.ProjectFormat != currentFormat)
                throw new NotSupportedException(EditorLocalization.Text("Mda.Text.FileOpen.EngineMismatch"));
            requests.Add(request);
        }
        token.ThrowIfCancellationRequested();
        return new(requests.Where(request => request.Kind == EditorFileOpenKind.Model)
            .Concat(requests.Where(request => request.Kind != EditorFileOpenKind.Model)).ToArray());
    }
}
