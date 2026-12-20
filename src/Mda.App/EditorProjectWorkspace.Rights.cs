// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Yukiori.Application;
using Yukiori.Application.Rights;
using Yukiori.Formats.Rights;

namespace Mda.App;

public sealed partial class EditorProjectWorkspace
{
    private ProjectRightsInspection? appliedRights;

    internal readonly record struct RightsRevision(Guid DocumentId, long EditVersion, string? Path, bool PendingUpgrade);

    internal RightsRevision CaptureRightsRevision()
    {
        lock (dirtySync) return new(documentId, editVersion, ProjectPath, pendingUpgrade);
    }

    // The regular Save As path owns source validation and adoption of an upgraded project.
    internal string? RightsCopyRestriction => NeedsUpgradeCopy
        ? EditorLocalization.Text("Mda.Text.Rights.UpgradeFirst") : null;

    internal bool CanScanReadmes => package is null && appliedRights is null;

    internal RightsArchiveDocument? ReadRightsArchive()
        => package is null ? null : PmaAssetRightsExtension.Read(package);

    internal ProjectRightsInspection InspectRights(bool readCompanions = false, CancellationToken token = default)
    {
        var fresh = SceneProjectRightsInspector.Inspect(RequireRightsSession(), readCompanions, token);
        return appliedRights is null ? fresh : fresh.WithCreditsFrom(appliedRights);
    }

    private SceneProjectSession RequireRightsSession()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RequireNoActivePluginTransaction();
        if (ProjectFormat != EditorProjectFormat.Modern || Session is null)
            throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Rights.Modern"));
        return Session;
    }

    internal void ApplyRights(ProjectRightsInspection review)
    {
        review.RequireCurrent(RequireRightsSession(), default);
        appliedRights = review;
        MarkChanged(preservePoseDrafts: true, preserveRenderBinding: true, suppressSelectionEvent: true);
    }

    internal void IncludeAppliedRights(Dictionary<string, JsonElement> extensions, CancellationToken token)
    {
        const string key = PmaAssetRightsExtension.ExtensionName;
        if (appliedRights is null || extensions.ContainsKey(key)) return;
        extensions.Add(key, PmaSharePackageExporter.PreparePrivateArchive(RequireRightsSession(),
            InspectRights(token: token), RightsLanguage, token));
    }

    internal static CreditLanguage RightsLanguage => EditorLocalization.CurrentLanguage switch
    {
        "en" => CreditLanguage.En,
        "ja" => CreditLanguage.Ja,
        _ => CreditLanguage.ZhCn
    };

    internal void SaveRightsCopy(string path, ProjectRightsInspection review, SaveAudienceMode mode,
        IReadOnlySet<string> excluded)
    {
        var session = RequireRightsSession();
        if (RightsCopyRestriction is { } reason)
            throw new InvalidOperationException(reason);
        path = ProjectFormat.RequirePath(path);
        if (StringComparer.OrdinalIgnoreCase.Equals(path, UpgradeSourcePath)
            || StringComparer.OrdinalIgnoreCase.Equals(path, ProjectPath))
            throw new IOException(EditorLocalization.Text("Mda.Text.Project.ChooseAnotherName"));
        if (mode == SaveAudienceMode.PublicSharePackage)
        {
            PmaSharePackageExporter.SaveSharePackage(path, session, review, excluded, new(Language: RightsLanguage));
            return;
        }

        if (mode != SaveAudienceMode.PrivateComplete) throw new ArgumentOutOfRangeException(nameof(mode));
        var options = saveCoordinator.CreateSaveOptions(default);
        var extensions = new Dictionary<string, JsonElement>(options.OptionalExtensions, StringComparer.Ordinal);
        extensions.Add(PmaAssetRightsExtension.ExtensionName,
            PmaSharePackageExporter.PreparePrivateArchive(session, review, RightsLanguage));
        using var snapshot = persistence.CaptureSnapshot(this, options with { OptionalExtensions = extensions }, default);
        snapshot.SaveNewCopy(path);
    }
}
