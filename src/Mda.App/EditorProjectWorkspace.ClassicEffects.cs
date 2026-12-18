// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Formats;
using Yukiori.ViewOutput;

namespace Mda.App;

public sealed partial class EditorProjectWorkspace
{
    /// <param name="removeEditedPages">用户确认后，被替换 FX 留下的有内容的命名页也一并删除。</param>
    internal async Task ApplyClassicAssignmentsAsync(EmmDocument document, bool reloadAll,
        CancellationToken token = default, bool removeEditedPages = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var session = Session ?? throw new InvalidOperationException("Open a Classic project first.");
        var before = ProjectMetadata as EditorClassicDocumentState
            ?? throw new InvalidOperationException("The project has no Classic effect metadata.");
        var engine = RenderEngine as EditorClassicRenderEngine
            ?? throw new InvalidOperationException("Effect assignment is available only in Classic mode.");
        var effects = before.RequireEffects(session);
        var counts = session.CaptureAuthoredContent().Motions.ToDictionary(value => value.ObjectId, value => value.Model.Materials.Count);
        foreach (var accessory in session.Accessories) counts.Add(accessory.ObjectId, accessory.Asset.Source.Materials.Count);
        var prepared = await Task.Run(() => engine.PrepareAssignments(effects, document, reloadAll, counts, token, removeEditedPages), token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(Session, session) || !ReferenceEquals(ProjectMetadata, before))
            throw new InvalidOperationException("The project changed while effect dependencies were being prepared. Reopen the assignment window.");
        var candidate = before.WithEffects(session, prepared);
        var mappings = SnapshotMappings();
        history.Record(new WorkspaceStateStep(session, mappings, SnapshotMappings(), before, candidate, preservePoseDrafts: true));
        ProjectMetadata = candidate; MarkChanged(true);
    }
}

internal sealed partial class EditorClassicDocumentState
{
    internal EditorClassicDocumentState WithEffects(Yukiori.Application.SceneProjectSession session,
        IClassicCompatEffectsPreparation effects)
    {
        ValidateSession(session);
        return CreateWithEffects(session, effects);
    }
}

internal sealed partial class EditorClassicRenderEngine
{
    internal IClassicCompatEffectsPreparation PrepareAssignments(IClassicCompatEffectsPreparation previous,
        EmmDocument document, bool reloadAll, IReadOnlyDictionary<Guid, int> materialCounts, CancellationToken token,
        bool removeEditedPages = false)
    {
        token.ThrowIfCancellationRequested(); runtime.ValidateFiles();
        var nativePaths = new ClassicCompatNativePaths(runtime.NativeLibraryPath, runtime.D3dxLibraryPath, runtime.CompilerLibraryPath);
        var result = previous.PrepareAssignments(document, nativePaths, reloadAll, materialCounts, token, removeEditedPages);
        if (result.Preparation is { } prepared) return prepared;
        var error = new InvalidDataException(string.Join(Environment.NewLine,
            result.Diagnostics.Select(value => value.Message).Distinct().Take(12)));
        error.Data["ClassicEffectDiagnostics"] = result.Diagnostics;
        throw error;
    }
}
