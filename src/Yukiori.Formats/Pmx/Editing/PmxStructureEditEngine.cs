// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Formats.Pmx.Editing;

/// <summary>
/// Pure-functional structural edit patch targeting a <see cref="PmxModel"/>.
/// Implementations never mutate the input model and reject invalid edits before producing output.
/// </summary>
public interface IPmxStructurePatch
{
    bool IsEmpty { get; }

    void Validate(PmxModel source);

    PmxModel Apply(PmxModel source);
}

/// <summary>
/// Immutable reversible snapshot pairing deep-cloned pre-edit and post-edit <see cref="PmxModel"/> states.
/// </summary>
public sealed class PmxStructureEditSnapshot
{
    private readonly PmxModel _before;
    private readonly PmxModel _after;

    internal PmxStructureEditSnapshot(
        PmxModel before,
        PmxModel after,
        IReadOnlyList<IPmxStructurePatch> appliedPatches,
        bool alreadyCloned = false)
    {
        _before = alreadyCloned ? before : PmxStructureEditValidation.CloneModel(before);
        _after = alreadyCloned ? after : PmxStructureEditValidation.CloneModel(after);
        AppliedPatches = Array.AsReadOnly(appliedPatches.ToArray());
    }

    internal PmxModel InternalBefore => _before;

    internal PmxModel InternalAfter => _after;

    public PmxModel Before => PmxStructureEditValidation.CloneModel(_before);

    public PmxModel After => PmxStructureEditValidation.CloneModel(_after);

    public IReadOnlyList<IPmxStructurePatch> AppliedPatches { get; }
}

/// <summary>
/// Pure-CPU execution engine for reversible PMX structural edits with atomic batching,
/// snapshot-backed Undo/Redo, and PMX binary round-trip verification.
/// </summary>
public static class PmxStructureEditEngine
{
    public static PmxStructureEditSnapshot Apply(PmxModel source, IPmxStructurePatch patch)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(patch);

        // Keep snapshot.Before isolated from both caller mutations and any misbehaving external patch
        // that mutates its input argument in place.
        PmxModel beforeSnapshot = PmxStructureEditValidation.CloneModel(source);
        return ApplyOwned(beforeSnapshot, patch);
    }

    public static PmxStructureEditSnapshot ApplyBatch(
        PmxModel source,
        IReadOnlyList<IPmxStructurePatch> patches)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(patches);

        ValidateBatch(patches);

        PmxModel beforeSnapshot = PmxStructureEditValidation.CloneModel(source);
        return ApplyBatchOwned(beforeSnapshot, patches);
    }

    internal static PmxStructureEditSnapshot ApplyOwned(PmxModel ownedBefore, IPmxStructurePatch patch)
    {
        PmxModel patchInput = PmxStructureEditValidation.CloneModel(ownedBefore);
        PmxModel rawAfter = patch.Apply(patchInput);
        PmxModel afterSnapshot = PmxStructureEditValidation.CloneModel(rawAfter);
        return new PmxStructureEditSnapshot(ownedBefore, afterSnapshot, [patch], alreadyCloned: true);
    }

    internal static PmxStructureEditSnapshot ApplyBatchOwned(
        PmxModel ownedBefore,
        IReadOnlyList<IPmxStructurePatch> patches)
    {
        ValidateBatch(patches);

        PmxModel current = PmxStructureEditValidation.CloneModel(ownedBefore);
        for (int i = 0; i < patches.Count; i++)
            current = patches[i].Apply(current);

        PmxModel afterSnapshot = PmxStructureEditValidation.CloneModel(current);
        return new PmxStructureEditSnapshot(ownedBefore, afterSnapshot, patches, alreadyCloned: true);
    }

    private static void ValidateBatch(IReadOnlyList<IPmxStructurePatch> patches)
    {
        for (int i = 0; i < patches.Count; i++)
        {
            if (patches[i] is null)
                throw new ArgumentException($"patches[{i}] must not be null.", nameof(patches));
        }
    }

    public static PmxModel Undo(PmxStructureEditSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.Before;
    }

    public static PmxModel Redo(PmxStructureEditSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return snapshot.After;
    }

    /// <summary>
    /// Serializes <paramref name="model"/> via <see cref="PmxWriter.ToBytes(PmxModel)"/> and
    /// reloads it via <see cref="PmxReader.Read(Stream)"/> to prove full PMX binary round-trip validity.
    /// </summary>
    public static PmxModel RoundTripPmx(PmxModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        byte[] bytes = PmxWriter.ToBytes(model);
        using var stream = new MemoryStream(bytes, writable: false);
        return PmxReader.Read(stream);
    }
}

/// <summary>
/// Immutable multi-step Undo/Redo history over pure <see cref="IPmxStructurePatch"/> edits.
/// </summary>
public sealed class PmxStructureEditHistory
{
    private readonly PmxModel _current;
    private readonly PmxStructureEditSnapshot[] _undoStack;
    private readonly PmxStructureEditSnapshot[] _redoStack;

    private PmxStructureEditHistory(
        PmxModel current,
        PmxStructureEditSnapshot[] undoStack,
        PmxStructureEditSnapshot[] redoStack,
        bool alreadyCloned = false)
    {
        _current = alreadyCloned ? current : PmxStructureEditValidation.CloneModel(current);
        _undoStack = undoStack;
        _redoStack = redoStack;
    }

    public static PmxStructureEditHistory Create(PmxModel initialModel)
    {
        ArgumentNullException.ThrowIfNull(initialModel);
        return new PmxStructureEditHistory(initialModel, Array.Empty<PmxStructureEditSnapshot>(), Array.Empty<PmxStructureEditSnapshot>());
    }

    public PmxModel Current => PmxStructureEditValidation.CloneModel(_current);

    public int UndoCount => _undoStack.Length;

    public int RedoCount => _redoStack.Length;

    public bool CanUndo => _undoStack.Length > 0;

    public bool CanRedo => _redoStack.Length > 0;

    public PmxStructureEditHistory Apply(IPmxStructurePatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);
        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.ApplyOwned(_current, patch);
        var nextUndo = new PmxStructureEditSnapshot[_undoStack.Length + 1];
        Array.Copy(_undoStack, nextUndo, _undoStack.Length);
        nextUndo[^1] = snapshot;
        return new PmxStructureEditHistory(snapshot.InternalAfter, nextUndo, Array.Empty<PmxStructureEditSnapshot>(), alreadyCloned: true);
    }

    public PmxStructureEditHistory ApplyBatch(IReadOnlyList<IPmxStructurePatch> patches)
    {
        ArgumentNullException.ThrowIfNull(patches);
        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.ApplyBatchOwned(_current, patches);
        var nextUndo = new PmxStructureEditSnapshot[_undoStack.Length + 1];
        Array.Copy(_undoStack, nextUndo, _undoStack.Length);
        nextUndo[^1] = snapshot;
        return new PmxStructureEditHistory(snapshot.InternalAfter, nextUndo, Array.Empty<PmxStructureEditSnapshot>(), alreadyCloned: true);
    }

    public PmxStructureEditHistory Undo()
    {
        if (!CanUndo)
            throw new InvalidOperationException("No edit snapshot is available to undo.");

        PmxStructureEditSnapshot last = _undoStack[^1];
        var nextUndo = new PmxStructureEditSnapshot[_undoStack.Length - 1];
        Array.Copy(_undoStack, nextUndo, nextUndo.Length);

        var nextRedo = new PmxStructureEditSnapshot[_redoStack.Length + 1];
        Array.Copy(_redoStack, nextRedo, _redoStack.Length);
        nextRedo[^1] = last;

        return new PmxStructureEditHistory(last.InternalBefore, nextUndo, nextRedo, alreadyCloned: true);
    }

    public PmxStructureEditHistory Redo()
    {
        if (!CanRedo)
            throw new InvalidOperationException("No undone snapshot is available to redo.");

        PmxStructureEditSnapshot next = _redoStack[^1];
        var nextRedo = new PmxStructureEditSnapshot[_redoStack.Length - 1];
        Array.Copy(_redoStack, nextRedo, nextRedo.Length);

        var nextUndo = new PmxStructureEditSnapshot[_undoStack.Length + 1];
        Array.Copy(_undoStack, nextUndo, _undoStack.Length);
        nextUndo[^1] = next;

        return new PmxStructureEditHistory(next.InternalAfter, nextUndo, nextRedo, alreadyCloned: true);
    }
}
