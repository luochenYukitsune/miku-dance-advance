// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.ViewOutput;

namespace Mda.App;

internal sealed class EditorClassicProjectPersistence(
    IEditorRenderEngine engine,
    IClassicCompatRuntimeFactory? compatFactory = null) : IEditorProjectPersistence
{
    private IClassicCompatRuntimeFactory Factory => compatFactory ?? EditorClassicCompatHost.LoadFactory();
    public IEditorRenderEngine Engine => engine;
    public EditorProjectFormat Format => EditorProjectFormat.Classic;

    public void Save(string path, EditorProjectWorkspace workspace, PmaSaveOptions options, CancellationToken token)
        => Factory.SaveProject(Format.RequirePath(path), EditorProjectPersistence.RequireSession(this, workspace), options, token);

    public PmaSaveSnapshot CaptureSnapshot(EditorProjectWorkspace workspace, PmaSaveOptions options, CancellationToken token)
        => Factory.CaptureProjectSnapshot(EditorProjectPersistence.RequireSession(this, workspace), options, token);

    public EditorProjectLoadedCandidate Load(string path, string cacheDirectory,
        Func<string, CancellationToken, SceneAnimationModelAsset> loadModel, IProjectPhysicsBackendProvider physics,
        PmaLoadOptions options, CancellationToken token)
    {
        var prepared = Factory.LoadPreparedProject(Format.RequirePath(path), cacheDirectory, loadModel, physics, null, options, token);
        var package = prepared.Package;
        try
        {
            // Adopt the exact detached metadata frozen before any host loading. Retained package ownership
            // preserves the resources on subsequent saves; this ordinary-surface experiment cannot execute them.
            token.ThrowIfCancellationRequested();
            return new(package, [], new ClassicMetadata(prepared));
        }
        catch (Exception error) { EditorProjectPersistence.DisposeFailedCandidate(package, error); throw; }
    }

    public EditorRecoverySessionState ProjectRecoveryState(EditorRecoverySessionState state)
        => state with { NativeLighting = null };

    public void ValidateRenderContent(EditorProjectWorkspace workspace)
    {
        _ = EditorProjectPersistence.RequireSession(this, workspace);
        if (workspace.ProjectMetadata is ClassicMetadata { HasConfiguredEffects: true })
            throw new NotSupportedException("Configured MME/EMM effects cannot enter the isolated ordinary-surface engine.");
    }

    private sealed record ClassicMetadata(IClassicCompatPreparedProject Prepared) : IEditorProjectMetadata
    {
        internal bool HasConfiguredEffects => Prepared.HasEmm || Prepared.HasTree;
    }
}
