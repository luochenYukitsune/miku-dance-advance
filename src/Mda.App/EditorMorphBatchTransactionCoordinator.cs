// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;

namespace Mda.App;

/// <summary>Evaluated morph state at one global frame for batch registration or clearing.</summary>
public sealed record EditorMorphBatchEntry(int Index, string Name, byte ControlPanel, float Weight, bool FromDraft);

/// <summary>Outcome of a single-transaction batch morph registration.</summary>
public sealed record EditorMorphBatchResult(bool Applied, int MorphCount, IReadOnlyList<int> RegisteredIndices, string? Reason = null)
{
    public static EditorMorphBatchResult Empty(string? reason = null) => new(false, 0, Array.Empty<int>(), reason);
}

/// <summary>Outcome of a single-step morph draft clear or zero operation.</summary>
public sealed record EditorMorphDraftClearResult(bool Cleared, int ClearedCount, IReadOnlyList<int> ClearedIndices, bool RecordedUndoStep)
{
    public static EditorMorphDraftClearResult Empty => new(false, 0, Array.Empty<int>(), false);
}

/// <summary>
/// Stateless collaborator for batch morph evaluation, single-transaction VMD keyframe assembly,
/// and atomic multi-channel draft Undo/Redo history rules.
/// </summary>
public static class EditorMorphBatchTransactionCoordinator
{
    internal readonly record struct MorphDraftSlotState(bool Exists, decimal? Weight);

    internal sealed record PreparedMorphBatch(VmdMotion Records, KeyframeAddress[] Addresses, int[] Indices);

    public delegate bool TryGetMorphDraftDelegate(int morphIndex, out decimal? draftWeight);

    /// <summary>Evaluates all owned morphs at <paramref name="frame"/>, applying unregistered drafts over sampled VMD motion.</summary>
    public static IReadOnlyList<EditorMorphBatchEntry> EvaluateMorphWeights(
        PmxModel? model,
        VmdMotion? motion,
        int frame,
        TryGetMorphDraftDelegate tryGetDraft,
        Func<string, bool>? isOwnedMorph = null,
        bool includeBasePanel = false)
    {
        ArgumentNullException.ThrowIfNull(tryGetDraft);
        if (model is null || model.Morphs.Count == 0) return Array.Empty<EditorMorphBatchEntry>();
        frame = Math.Max(0, frame);

        var nameToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < model.Morphs.Count; index++)
        {
            var morph = model.Morphs[index];
            if (!IsPanelIncluded(morph.ControlPanel, includeBasePanel)) continue;
            if (isOwnedMorph is not null && !isOwnedMorph(morph.Name)) continue;
            nameToIndex.TryAdd(morph.Name, index);
        }

        IReadOnlyDictionary<int, float>? sampled = motion is not null && nameToIndex.Count > 0
            ? new MmdMorphMotionAdapter(nameToIndex, motion).Evaluate(frame)
            : null;

        var entries = new List<EditorMorphBatchEntry>(model.Morphs.Count);
        for (int index = 0; index < model.Morphs.Count; index++)
        {
            var morph = model.Morphs[index];
            if (!IsPanelIncluded(morph.ControlPanel, includeBasePanel)) continue;
            if (isOwnedMorph is not null && !isOwnedMorph(morph.Name)) continue;

            if (tryGetDraft(index, out var draftWeight))
            {
                if (!draftWeight.HasValue) continue;
                float weight = (float)draftWeight.Value;
                if (!float.IsFinite(weight)) continue;
                if (weight == 0f) weight = 0f;
                entries.Add(new(index, morph.Name, morph.ControlPanel, weight, FromDraft: true));
            }
            else
            {
                float weight = sampled is not null && sampled.TryGetValue(index, out var value) && float.IsFinite(value)
                    ? value
                    : 0f;
                if (weight == 0f) weight = 0f;
                entries.Add(new(index, morph.Name, morph.ControlPanel, weight, FromDraft: false));
            }
        }
        return entries.AsReadOnly();
    }

    /// <summary>Evaluates all owned morphs whose effective weight at <paramref name="frame"/> is non-zero.</summary>
    public static IReadOnlyList<EditorMorphBatchEntry> EvaluateNonZeroMorphs(
        PmxModel? model,
        VmdMotion? motion,
        int frame,
        TryGetMorphDraftDelegate tryGetDraft,
        Func<string, bool>? isOwnedMorph = null,
        bool includeBasePanel = false)
    {
        var evaluated = EvaluateMorphWeights(model, motion, frame, tryGetDraft, isOwnedMorph, includeBasePanel);
        if (evaluated.Count == 0) return evaluated;
        var nonZero = new List<EditorMorphBatchEntry>();
        foreach (var entry in evaluated)
        {
            if (entry.Weight != 0f) nonZero.Add(entry);
        }
        return nonZero.AsReadOnly();
    }

    internal static PreparedMorphBatch? PrepareBatchKeyframes(
        PmxModel model,
        IReadOnlyList<(int Index, float Weight)> targets,
        uint frame,
        Func<string, bool>? isOwnedMorph = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(targets);
        if (targets.Count == 0) return null;

        var normalized = new SortedDictionary<int, float>();
        foreach (var (index, weight) in targets)
        {
            if ((uint)index >= (uint)model.Morphs.Count) return null;
            if (!float.IsFinite(weight)) return null;
            var morph = model.Morphs[index];
            if (isOwnedMorph is not null && !isOwnedMorph(morph.Name)) return null;
            normalized[index] = weight == 0f ? 0f : weight;
        }
        if (normalized.Count == 0) return null;

        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<VmdMorphKeyframe>(normalized.Count);
        var addresses = new List<KeyframeAddress>(normalized.Count);
        var indices = new List<int>(normalized.Count);
        foreach (var (index, weight) in normalized)
        {
            var name = model.Morphs[index].Name;
            if (!seenNames.Add(name)) continue;
            keys.Add(new VmdMorphKeyframe { MorphName = name, Frame = frame, Weight = weight });
            addresses.Add(KeyframeAddress.Morph(name, frame));
            indices.Add(index);
        }
        if (keys.Count == 0) return null;
        return new PreparedMorphBatch(new VmdMotion { MorphKeyframes = keys }, addresses.ToArray(), indices.ToArray());
    }

    /// <summary>
    /// Applies or reverts a batch registration's draft history against one actor-frame morph draft dictionary.
    /// Newer user edits on the same channel are preserved rather than overwritten.
    /// </summary>
    internal static void ApplyRegistrationDraftHistory(
        Dictionary<int, decimal?> targetMorphDrafts,
        IReadOnlyDictionary<int, decimal?> capturedDrafts,
        bool restore)
    {
        foreach (var (index, draft) in capturedDrafts)
        {
            if (restore) targetMorphDrafts.TryAdd(index, draft);
            else if (targetMorphDrafts.TryGetValue(index, out var current) && current == draft) targetMorphDrafts.Remove(index);
        }
    }

    internal static bool SnapshotsMatch(
        IReadOnlyDictionary<int, MorphDraftSlotState> expected,
        Func<int, MorphDraftSlotState> readActual)
    {
        foreach (var (index, state) in expected)
        {
            if (readActual(index) != state) return false;
        }
        return true;
    }

    internal static void ApplySlotStates(
        Dictionary<int, decimal?> targetMorphDrafts,
        IReadOnlyDictionary<int, MorphDraftSlotState> states)
    {
        foreach (var (index, state) in states)
        {
            if (state.Exists) targetMorphDrafts[index] = state.Weight;
            else targetMorphDrafts.Remove(index);
        }
    }

    internal static bool IsPanelIncluded(byte controlPanel, bool includeBasePanel)
        => includeBasePanel || controlPanel is >= 1 and <= 4;
}
