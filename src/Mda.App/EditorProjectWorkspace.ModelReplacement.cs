// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

public sealed partial class EditorProjectWorkspace
{
    public bool ReplacementKeepsMaterialMapping(SceneModelReplacementPlan plan, SceneAnimationModelAsset asset)
    {
        if (!MaterialBindings.TryGetValue(plan.ObjectId, out var profile)) return true;
        string requestedId = Session?.GetRenderingStyle(plan.ObjectId).StableId ?? ViewStyleConstants.DefaultStyleId;
        var resolvedPreset = StyleCatalog.FindPreset(requestedId);
        string pipelineId = resolvedPreset.IsAvailable && resolvedPreset.Definition is not null
            ? resolvedPreset.Definition.PipelineId
            : ViewStyleConstants.DefaultStyleId;
        try { _ = D3D12MaterialBindingProfileResolver.Resolve(profile, asset.Source, plan.ObjectId, pipelineId, StyleCatalog); return true; }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or InvalidDataException or NotSupportedException)
        { return false; }
    }

    public void ApplyModelReplacement(SceneModelReplacementPlan plan, bool restoreOrphans,
        bool removeIncompatibleMaterialMapping, CancellationToken token = default)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        var before = SnapshotMappings();
        var beforeMetadata = ProjectMetadata;
        var preparedMetadata = beforeMetadata;
        session.ApplyModelReplacement(plan, restoreOrphans, token,
            candidate => preparedMetadata = PrepareObjectEditMetadata(candidate, token));
        if (removeIncompatibleMaterialMapping) MaterialBindings.Remove(plan.ObjectId);
        ProjectMetadata = preparedMetadata;
        RecordHistory(new(session, session, true, before, SnapshotMappings(), beforeMetadata, preparedMetadata));
        MarkChanged();
    }

    public void ApplyOrphanRestoration(SceneOrphanRestorationPlan plan, CancellationToken token = default)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        if (plan.RecoverableCount == 0) return;
        var before = SnapshotMappings();
        session.ApplyOrphanRestoration(plan, confirmed: true, token);
        RecordHistory(new(session, session, true, before, SnapshotMappings(), ProjectMetadata, ProjectMetadata));
        MarkChanged();
    }
}
