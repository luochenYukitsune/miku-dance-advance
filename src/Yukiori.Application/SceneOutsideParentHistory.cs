// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Application;

/// <summary>
/// Lightweight editing-layer undo/redo collaborator for outside-parent bindings on a
/// <see cref="SceneAnimationSession"/>. Keeps editing history out of the runtime session,
/// pushes entries only after session edits succeed, and invalidates its stacks whenever
/// model bindings or outside-parent bindings diverge externally.
/// </summary>
public sealed class SceneOutsideParentHistory
{
    private readonly SceneAnimationSession session;
    private readonly Stack<SceneOutsideParentBinding[]> undo = new();
    private readonly Stack<SceneOutsideParentBinding[]> redo = new();
    private int trackedGeneration;
    private SceneOutsideParentBinding[] trackedBindings;

    public SceneOutsideParentHistory(SceneAnimationSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        this.session = session;
        trackedGeneration = session.ModelBindingGeneration;
        trackedBindings = session.OutsideParents.ToArray();
    }

    public SceneAnimationSession Session => session;

    public bool CanUndo
    {
        get
        {
            InvalidateIfSessionDiverged();
            return undo.Count != 0;
        }
    }

    public bool CanRedo
    {
        get
        {
            InvalidateIfSessionDiverged();
            return redo.Count != 0;
        }
    }

    public void SetOutsideParent(Guid objectId, int boneIndex, Guid parentObjectId, int parentBoneIndex,
        bool keepWorld = true, Matrix4x4? offset = null, CancellationToken token = default)
    {
        InvalidateIfSessionDiverged();
        var previous = trackedBindings;
        session.SetOutsideParent(objectId, boneIndex, parentObjectId, parentBoneIndex, keepWorld, offset, token);
        CommitEdit(previous);
    }

    public void RemoveOutsideParent(Guid objectId, int boneIndex, CancellationToken token = default)
    {
        InvalidateIfSessionDiverged();
        var previous = trackedBindings;
        session.RemoveOutsideParent(objectId, boneIndex, token);
        CommitEdit(previous);
    }

    public bool Undo(CancellationToken token = default)
    {
        EnsureSessionHealthy(token);
        InvalidateIfSessionDiverged();
        if (undo.Count == 0) return false;
        var next = undo.Peek();
        var previous = trackedBindings;
        session.ReplaceOutsideParents(next, token);
        undo.Pop();
        redo.Push(previous);
        trackedBindings = session.OutsideParents.ToArray();
        trackedGeneration = session.ModelBindingGeneration;
        return true;
    }

    public bool Redo(CancellationToken token = default)
    {
        EnsureSessionHealthy(token);
        InvalidateIfSessionDiverged();
        if (redo.Count == 0) return false;
        var next = redo.Peek();
        var previous = trackedBindings;
        session.ReplaceOutsideParents(next, token);
        redo.Pop();
        undo.Push(previous);
        trackedBindings = session.OutsideParents.ToArray();
        trackedGeneration = session.ModelBindingGeneration;
        return true;
    }

    public void Clear()
    {
        undo.Clear();
        redo.Clear();
        trackedGeneration = session.ModelBindingGeneration;
        trackedBindings = session.OutsideParents.ToArray();
    }

    private void CommitEdit(SceneOutsideParentBinding[] previous)
    {
        var current = session.OutsideParents.ToArray();
        trackedGeneration = session.ModelBindingGeneration;
        if (current.SequenceEqual(previous)) return;
        undo.Push(previous);
        redo.Clear();
        trackedBindings = current;
    }

    private void InvalidateIfSessionDiverged()
    {
        int generation = session.ModelBindingGeneration;
        var current = session.OutsideParents;
        if (generation == trackedGeneration && current.SequenceEqual(trackedBindings)) return;
        undo.Clear();
        redo.Clear();
        trackedGeneration = generation;
        trackedBindings = current.ToArray();
    }

    private void EnsureSessionHealthy(CancellationToken token)
    {
        _ = session.HasPendingPreviewLeaves;
        if (session.IsFaulted)
            throw new InvalidOperationException("The session failed during evaluation; perform a successful Seek before continuing.", session.FaultCause);
        token.ThrowIfCancellationRequested();
    }
}
