// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Formats;
using static Mda.App.EditorMorphBatchTransactionCoordinator;

namespace Mda.App;

public sealed partial class EditorAnimationViewModel
{
    internal static decimal SampleMorphWeight(float value) => ToDecimal(value) ?? 0;
    internal bool OwnsMorph(string name) => detachment?.MorphNames.Contains(name) != true;

    private bool HasInvalidMorphDrafts => objectId is { } id
        && actorDrafts.TryGetValue((id, CurrentFrame), out var pending)
        && pending.Morphs.Any(pair => !pair.Value.HasValue
            || (uint)pair.Key >= (uint)pending.Model.Morphs.Count
            || detachment?.MorphNames.Contains(pending.Model.Morphs[pair.Key].Name) == true);

    public int CurrentFrameMorphDraftCount => !playing && objectId is { } id
        && actorDrafts.TryGetValue((id, CurrentFrame), out var pending)
        ? pending.Morphs.Count
        : 0;

    public bool CanClearMorphDrafts => HasActor && !playing && !IsProjectBusy && CurrentFrameMorphDraftCount > 0;

    private (VmdMotion Motion, PmxModel Model, SceneMotionDetachment? Detachment, MmdMorphMotionAdapter? Sampler)? batchMorphSampler;

    public bool CanRegisterNonZeroMorphs => HasActor && !playing && !IsProjectBusy && animationContextActive
        && CanMutateProject?.Invoke() != false && ValidateInput?.Invoke() != false
        && !HasInvalidMorphDrafts && HasOwnedNonZeroMorphAtCurrentFrame();

    private bool HasOwnedNonZeroMorphAtCurrentFrame()
    {
        if (model is not { } pmx || pmx.Morphs.Count == 0) return false;

        IReadOnlyDictionary<int, decimal?>? currentMorphDrafts = !playing && objectId is { } id
            && actorDrafts.TryGetValue((id, CurrentFrame), out var pending)
            ? pending.Morphs
            : null;
        if (currentMorphDrafts is not null)
        {
            foreach (var (index, draftWeight) in currentMorphDrafts)
            {
                if ((uint)index >= (uint)pmx.Morphs.Count || !draftWeight.HasValue) continue;
                var morph = pmx.Morphs[index];
                if (!IsPanelIncluded(morph.ControlPanel, includeBasePanel: false) || !OwnsMorph(morph.Name)) continue;
                float weight = (float)draftWeight.Value;
                if (float.IsFinite(weight) && weight != 0f) return true;
            }
        }

        var effective = EffectiveMotion;
        if (effective.MorphKeyframes.Count == 0) return false;

        var cached = batchMorphSampler;
        if (cached is null
            || !ReferenceEquals(cached.Value.Motion, effective)
            || !ReferenceEquals(cached.Value.Model, pmx)
            || !ReferenceEquals(cached.Value.Detachment, detachment))
        {
            var nameToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int index = 0; index < pmx.Morphs.Count; index++)
            {
                var morph = pmx.Morphs[index];
                if (!IsPanelIncluded(morph.ControlPanel, includeBasePanel: false) || !OwnsMorph(morph.Name)) continue;
                nameToIndex.TryAdd(morph.Name, index);
            }
            var nextSampler = nameToIndex.Count > 0 ? new MmdMorphMotionAdapter(nameToIndex, effective) : null;
            cached = batchMorphSampler = (effective, pmx, detachment, nextSampler);
        }

        if (cached.Value.Sampler is not { } adapter) return false;
        var sampled = adapter.Evaluate(CurrentFrame);
        foreach (var (index, value) in sampled)
        {
            if (currentMorphDrafts is not null && currentMorphDrafts.ContainsKey(index)) continue;
            if (float.IsFinite(value) && value != 0f) return true;
        }
        return false;
    }

    internal PmxModel? CurrentModel => model;
    internal VmdMotion CurrentEffectiveMotion => EffectiveMotion;
    internal bool IsPlaybackActive => playing;

    internal bool TryGetCurrentMorphDraft(int index, out decimal? weight)
    {
        if (!playing && objectId is { } id
            && actorDrafts.TryGetValue((id, CurrentFrame), out var pending)
            && pending.Morphs.TryGetValue(index, out weight))
            return true;
        weight = null;
        return false;
    }

    internal bool TrySetMorphDraftWeight(int index, decimal? weight)
    {
        if (!HasActor || playing || IsProjectBusy || objectId is not { } id || model is not { } pmx) return false;
        if ((uint)index >= (uint)pmx.Morphs.Count || !OwnsMorph(pmx.Morphs[index].Name)) return false;

        if (!actorDrafts.TryGetValue((id, CurrentFrame), out var pending))
            actorDrafts.Add((id, CurrentFrame), pending = new(pmx, sourceMotion));
        if (pending.Morphs.TryGetValue(index, out var existing) && existing == weight)
            return false;

        pending.Morphs[index] = weight;
        if (morphIndex == index && boneIndex is null)
        {
            morphWeight = weight;
            hasDraft = true;
            Changed(nameof(MorphWeight));
            Changed(nameof(HasDraft));
            Changed(nameof(SelectedHasDraft));
        }
        Changed(nameof(HasAnyDraft));
        Changed(nameof(HasInvalidDrafts));
        Changed(nameof(FrameSummary));
        Changed(nameof(ModelContextLabel));
        Changed(nameof(CurrentFrameMorphDraftCount));
        NotifyDraftContentEdited();
        RefreshCommands();
        PoseDraftChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal IReadOnlySet<int> SnapshotCurrentFrameBoneDraftIndices()
    {
        if (playing || objectId is not { } id || !actorDrafts.TryGetValue((id, CurrentFrame), out var pending) || pending.Bones.Count == 0)
            return EmptyIndexSet;
        return new HashSet<int>(pending.Bones.Keys);
    }

    internal IReadOnlySet<int> SnapshotCurrentFrameMorphDraftIndices()
    {
        if (playing || objectId is not { } id || !actorDrafts.TryGetValue((id, CurrentFrame), out var pending) || pending.Morphs.Count == 0)
            return EmptyIndexSet;
        return new HashSet<int>(pending.Morphs.Keys);
    }

    private static readonly IReadOnlySet<int> EmptyIndexSet = new HashSet<int>();

    /// <summary>Evaluates all owned non-zero morphs for the active actor at <see cref="CurrentFrame"/>.</summary>
    public IReadOnlyList<EditorMorphBatchEntry> EvaluateNonZeroMorphs(bool includeBasePanel = false)
        => HasActor
            ? EditorMorphBatchTransactionCoordinator.EvaluateNonZeroMorphs(
                model, EffectiveMotion, CurrentFrame, TryGetCurrentMorphDraft, OwnsMorph, includeBasePanel)
            : Array.Empty<EditorMorphBatchEntry>();

    /// <summary>Registers all currently non-zero owned morphs at <see cref="CurrentFrame"/> in one undoable transaction.</summary>
    public Task<EditorMorphBatchResult> RegisterNonZeroMorphsAsync(bool includeBasePanel = false)
    {
        if (!animationContextActive)
        {
            SetStatus("Mda.Text.Context.Timeline.RegisterBlocked");
            return Task.FromResult(EditorMorphBatchResult.Empty("context-inactive"));
        }
        if (!HasActor || playing || IsProjectBusy || HasInvalidMorphDrafts)
            return Task.FromResult(EditorMorphBatchResult.Empty("unavailable"));

        var entries = EvaluateNonZeroMorphs(includeBasePanel);
        if (entries.Count == 0)
            return Task.FromResult(EditorMorphBatchResult.Empty("no-nonzero-morphs"));

        var targets = new (int Index, float Weight)[entries.Count];
        for (int i = 0; i < entries.Count; i++) targets[i] = (entries[i].Index, entries[i].Weight);
        return RegisterMorphBatchAsync(targets);
    }

    /// <summary>Registers zero-weight keyframes for all currently non-zero owned morphs at <see cref="CurrentFrame"/> in one undoable transaction.</summary>
    public Task<EditorMorphBatchResult> RegisterZeroNonZeroMorphsAsync(bool includeBasePanel = false)
    {
        if (!animationContextActive)
        {
            SetStatus("Mda.Text.Context.Timeline.RegisterBlocked");
            return Task.FromResult(EditorMorphBatchResult.Empty("context-inactive"));
        }
        if (!HasActor || playing || IsProjectBusy || HasInvalidMorphDrafts)
            return Task.FromResult(EditorMorphBatchResult.Empty("unavailable"));

        var entries = EvaluateNonZeroMorphs(includeBasePanel);
        if (entries.Count == 0)
            return Task.FromResult(EditorMorphBatchResult.Empty("no-nonzero-morphs"));

        var targets = new (int Index, float Weight)[entries.Count];
        for (int i = 0; i < entries.Count; i++) targets[i] = (entries[i].Index, 0f);
        return RegisterMorphBatchAsync(targets);
    }

    /// <summary>Registers an explicit set of morph weights at <see cref="CurrentFrame"/> as a single undoable transaction.</summary>
    public async Task<EditorMorphBatchResult> RegisterMorphBatchAsync(IReadOnlyList<(int Index, float Weight)> targets)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (!animationContextActive)
        {
            SetStatus("Mda.Text.Context.Timeline.RegisterBlocked");
            return EditorMorphBatchResult.Empty("context-inactive");
        }
        if (!HasActor || playing || IsProjectBusy || model is not { } pmx
            || CanMutateProject?.Invoke() == false || ValidateInput?.Invoke() == false)
            return EditorMorphBatchResult.Empty("unavailable");

        var prepared = PrepareBatchKeyframes(pmx, targets, (uint)CurrentFrame, OwnsMorph);
        if (prepared is null)
            return EditorMorphBatchResult.Empty("invalid-targets");

        try
        {
            bool applied = await ApplyAsync(
                editor => editor.PrepareRegister(prepared.Records),
                "已登记关键帧",
                prepared.Addresses,
                registerBones: null,
                customRegistrationHistory: actor => CreateMorphBatchRegistrationHistory(actor, prepared.Indices));
            return applied
                ? new EditorMorphBatchResult(true, prepared.Indices.Length, Array.AsReadOnly(prepared.Indices))
                : EditorMorphBatchResult.Empty("not-committed");
        }
        catch (Exception ex)
        {
            SetFailure("登记关键帧失败：", ex);
            return EditorMorphBatchResult.Empty("error");
        }
    }

    /// <summary>
    /// Clears all unregistered morph drafts at <see cref="CurrentFrame"/> for the active actor without
    /// touching bone drafts or other frames. When <paramref name="workspace"/> is provided, records one
    /// atomic Undo/Redo step on the workspace history stack.
    /// </summary>
    public EditorMorphDraftClearResult ClearMorphDrafts(EditorProjectWorkspace? workspace = null)
    {
        if (!HasActor || playing || IsProjectBusy || objectId is not { } actor || model is not { } pmx)
            return EditorMorphDraftClearResult.Empty;
        if (workspace is { HasActivePluginTransaction: true })
            return EditorMorphDraftClearResult.Empty;

        var key = (Actor: actor, Frame: CurrentFrame);
        if (!actorDrafts.TryGetValue(key, out var pending) || pending.Morphs.Count == 0)
            return EditorMorphDraftClearResult.Empty;

        var indices = pending.Morphs.Keys.Order().ToArray();
        var before = new Dictionary<int, MorphDraftSlotState>(indices.Length);
        var after = new Dictionary<int, MorphDraftSlotState>(indices.Length);
        foreach (int index in indices)
        {
            before[index] = new(true, pending.Morphs[index]);
            after[index] = default;
        }

        var motionSource = sourceMotion;
        ApplyMorphDraftStates(key, pmx, motionSource, after);
        bool recorded = TryRecordMorphDraftBatchHistory(workspace, key, pmx, motionSource, before, after);
        return new(true, indices.Length, Array.AsReadOnly(indices), recorded);
    }

    /// <summary>
    /// Sets unregistered morph draft weights to 0 for all currently non-zero owned morphs at <see cref="CurrentFrame"/>.
    /// When <paramref name="workspace"/> is provided, records one atomic Undo/Redo step on the workspace history stack.
    /// </summary>
    public EditorMorphDraftClearResult ZeroNonZeroMorphDrafts(EditorProjectWorkspace? workspace = null, bool includeBasePanel = false)
    {
        if (!HasActor || playing || IsProjectBusy || objectId is not { } actor || model is not { } pmx)
            return EditorMorphDraftClearResult.Empty;
        if (workspace is { HasActivePluginTransaction: true })
            return EditorMorphDraftClearResult.Empty;

        var entries = EvaluateNonZeroMorphs(includeBasePanel);
        if (entries.Count == 0)
            return EditorMorphDraftClearResult.Empty;

        var key = (Actor: actor, Frame: CurrentFrame);
        actorDrafts.TryGetValue(key, out var existing);
        var indices = entries.Select(entry => entry.Index).ToArray();
        var before = new Dictionary<int, MorphDraftSlotState>(indices.Length);
        var after = new Dictionary<int, MorphDraftSlotState>(indices.Length);
        foreach (int index in indices)
        {
            before[index] = existing is not null && existing.Morphs.TryGetValue(index, out var previous)
                ? new(true, previous)
                : default;
            after[index] = new(true, 0m);
        }

        var motionSource = sourceMotion;
        ApplyMorphDraftStates(key, pmx, motionSource, after);
        bool recorded = TryRecordMorphDraftBatchHistory(workspace, key, pmx, motionSource, before, after);
        return new(true, indices.Length, Array.AsReadOnly(indices), recorded);
    }

    private Action<bool>? CreateMorphBatchRegistrationHistory(Guid actor, IReadOnlyList<int> registeredIndices)
    {
        var key = (actor, CurrentFrame);
        if (!actorDrafts.TryGetValue(key, out var source) || source.Morphs.Count == 0) return null;

        var captured = new Dictionary<int, decimal?>();
        foreach (int index in registeredIndices)
        {
            if (source.Morphs.TryGetValue(index, out var weight)) captured.TryAdd(index, weight);
        }
        if (captured.Count == 0) return null;

        return restore =>
        {
            if (!actorDrafts.TryGetValue(key, out var pending))
            {
                if (!restore) return;
                actorDrafts.Add(key, pending = new(source.Model, source.Source));
            }
            if (!ReferenceEquals(pending.Model, source.Model)) return;

            ApplyRegistrationDraftHistory(pending.Morphs, captured, restore);
            if (pending.IsEmpty) actorDrafts.Remove(key);

            Changed(nameof(CurrentFrameMorphDraftCount));
            NotifyDraftContentEdited();
            LoadPose();
            Changed(nameof(HasInvalidDrafts));
            PoseDraftChanged?.Invoke(this, EventArgs.Empty);
        };
    }

    private void ApplyMorphDraftStates(
        (Guid Actor, int Frame) key,
        PmxModel pmx,
        VmdMotion? motionSource,
        IReadOnlyDictionary<int, MorphDraftSlotState> states)
    {
        bool needsBucket = states.Values.Any(state => state.Exists);
        if (needsBucket)
        {
            if (!actorDrafts.TryGetValue(key, out var pending))
                actorDrafts.Add(key, pending = new(pmx, motionSource));
            ApplySlotStates(pending.Morphs, states);
            if (pending.IsEmpty) actorDrafts.Remove(key);
        }
        else if (actorDrafts.TryGetValue(key, out var pending))
        {
            ApplySlotStates(pending.Morphs, states);
            if (pending.IsEmpty) actorDrafts.Remove(key);
        }

        if (objectId == key.Actor && CurrentFrame == key.Frame) LoadPose();
        else RefreshCommands();
        Changed(nameof(HasAnyDraft));
        Changed(nameof(HasInvalidDrafts));
        Changed(nameof(CurrentFrameMorphDraftCount));
        Changed(nameof(FrameSummary));
        Changed(nameof(ModelContextLabel));
        NotifyDraftContentEdited();
        PoseDraftChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool TryRecordMorphDraftBatchHistory(
        EditorProjectWorkspace? workspace,
        (Guid Actor, int Frame) key,
        PmxModel pmx,
        VmdMotion? motionSource,
        IReadOnlyDictionary<int, MorphDraftSlotState> before,
        IReadOnlyDictionary<int, MorphDraftSlotState> after)
    {
        if (workspace is null || workspace.HasActivePluginTransaction) return false;
        var document = workspace.DocumentId;
        var session = workspace.Session;

        bool ValidTarget() => !playing
            && !IsProjectBusy
            && !workspace.HasActivePluginTransaction
            && workspace.DocumentId == document
            && ReferenceEquals(workspace.Session, session)
            && (objectId != key.Actor || ReferenceEquals(model, pmx))
            && (!actorDrafts.TryGetValue(key, out var pending) || ReferenceEquals(pending.Model, pmx));

        MorphDraftSlotState ReadSlot(int index) =>
            actorDrafts.TryGetValue(key, out var pending) && pending.Morphs.TryGetValue(index, out var value)
                ? new(true, value)
                : default;

        workspace.RecordNumberEdit(new EditorNumberHistory(
            undo => ValidTarget() && SnapshotsMatch(undo ? after : before, ReadSlot),
            undo => ApplyMorphDraftStates(key, pmx, motionSource, undo ? before : after)));
        return true;
    }
}
