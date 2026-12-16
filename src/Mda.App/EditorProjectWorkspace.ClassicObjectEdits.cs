// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Formats;

namespace Mda.App;

public sealed partial class EditorProjectWorkspace
{
    private IEditorProjectMetadata? PrepareObjectEditMetadata(SceneProjectEdit edit, CancellationToken token = default)
    {
        if (RenderEngine is not EditorClassicRenderEngine classic) return ProjectMetadata;
        var previous = ProjectMetadata as EditorClassicDocumentState ?? throw new NotSupportedException(
            "Classic model edits require prepared document metadata.");
        return previous.PrepareModelEdit(edit, classic, token);
    }

    private IEditorProjectMetadata? PrepareInitialModelMetadata(SceneProjectSession candidate, CancellationToken token = default)
    {
        if (RenderEngine is not EditorClassicRenderEngine classic) return ProjectMetadata;
        var source = candidate.Objects[0].SourcePath;
        string directory = Path.GetDirectoryName(Path.GetFullPath(source))!;
        var document = EmmReader.Read("[Info]\nVersion=3\n[Object]\n[Effect]\nDefault=none\n"u8);
        var bindings = candidate.Objects.Select((value, index) => new EmmObjectBinding(value.Id, true, value.SourcePath, index));
        var plan = EmmImportPlan.Create(document, Path.Combine(directory, "__mda_classic__.emm"), bindings, directory);
        return classic.CaptureDocument(candidate, classic.PrepareEffects(plan, token), token: token);
    }
}
