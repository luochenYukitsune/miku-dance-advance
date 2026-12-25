// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Yukiori.Application;
using Yukiori.Formats;

namespace Mda.App;

/// <summary>
/// Pure headless ViewModel for the multi-slot morph dock: category/search/favorite filtering,
/// synchronized multi-slot preview and weight editing, active-character synchronization,
/// drag-across-zero protection, narrow-layout fallback, and single-step undoable batch actions.
/// </summary>
public sealed class EditorMorphDockViewModel : INotifyPropertyChanged, IDisposable
{
    private static readonly (EditorMorphCategory Category, byte Panel, string Key)[] CategorySpecs =
    [
        (EditorMorphCategory.Brow, 1, "Brow"),
        (EditorMorphCategory.Eye, 2, "Eye"),
        (EditorMorphCategory.Mouth, 3, "Mouth"),
        (EditorMorphCategory.Other, 4, "Other")
    ];

    private EditorShellViewModel? shell;
    private Action? requestRefresh;
    internal readonly record struct EditTarget(Guid? Document, Guid? Actor, PmxModel? Model, int Frame);
    internal EditTarget DisplayedTarget { get; private set; }
    private EditTarget CurrentTarget => new(shell?.Workspace.DocumentId, shell?.Browser.SelectedModel?.ObjectId,
        shell?.Browser.SelectedModel?.PmxModel, shell?.Animation.CurrentFrame ?? 0);
    private VmdMotion? lastMotion;
    private MmdMorphMotionAdapter? sampler;
    private readonly Dictionary<string, int> morphNameToIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<int, EditorMorphSlotViewModel> slotsByIndex = [];
    private readonly Dictionary<Guid, HashSet<string>> pinnedByActor = [];
    private EditorMorphCatalogEntry[] catalog = [];
    private EditorMorphCatalogEntry[][] panelCatalog = [[], [], [], []];

    private string activeModelName = string.Empty;
    private string searchText = string.Empty;
    private EditorMorphCategory selectedCategory = EditorMorphCategory.All;
    private bool nonZeroOnly;
    private bool pinnedOnly;
    private bool isMultiSlotExpanded;
    private bool isNarrowFallback;
    private int? editingMorphIndex;
    private int nonZeroMorphCount;
    private int morphDraftCount;
    private int pinnedMorphCount;
    private bool canRegisterNonZeroMorphs;
    private bool canClearMorphDrafts;
    private bool canZeroNonZeroMorphs;
    private bool refreshing;
    private bool disposed;

    private IReadOnlyList<EditorMorphSlotViewModel> filteredSlots = Array.Empty<EditorMorphSlotViewModel>();
    private IReadOnlyList<EditorMorphSlotViewModel> multiSlotItems = Array.Empty<EditorMorphSlotViewModel>();
    private IReadOnlyList<EditorMorphSlotViewModel> pinnedSlots = Array.Empty<EditorMorphSlotViewModel>();

    private readonly DockCommand registerNonZeroCommand;
    private readonly DockCommand clearDraftsCommand;
    private readonly DockCommand zeroNonZeroCommand;
    private readonly DockCommand toggleMultiSlotCommand;

    public EditorMorphDockViewModel()
    {
        Groups = CategorySpecs
            .Select(spec => new EditorMorphCategoryGroupViewModel(this, spec.Category, spec.Panel, spec.Key))
            .ToArray();
        registerNonZeroCommand = new(() => RegisterNonZeroMorphsAsync(), () => CanRegisterNonZeroMorphs);
        clearDraftsCommand = new(() => { ClearMorphDrafts(); return Task.CompletedTask; }, () => CanClearMorphDrafts);
        zeroNonZeroCommand = new(() => RegisterZeroNonZeroMorphsAsync(), () => CanZeroNonZeroMorphs);
        toggleMultiSlotCommand = new(() => { IsMultiSlotExpanded = !IsMultiSlotExpanded; return Task.CompletedTask; }, () => true);
        EditorLocalization.Observe(this, static vm => vm.RefreshLocalization());
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<EditorMorphCategoryGroupViewModel> Groups { get; }
    public IReadOnlyList<EditorMorphCatalogEntry> Catalog => catalog;
    public IReadOnlyList<EditorMorphSlotViewModel> FilteredSlots => filteredSlots;
    public IReadOnlyList<EditorMorphSlotViewModel> MultiSlotItems => multiSlotItems;
    public IReadOnlyList<EditorMorphSlotViewModel> PinnedSlots => pinnedSlots;

    public Guid? ActiveActorId => DisplayedTarget.Actor;
    public string ActiveModelName => activeModelName;
    public bool HasActiveModel => ActiveActorId.HasValue && DisplayedTarget.Model is not null;
    public int? EditingMorphIndex => editingMorphIndex;

    public string SearchText
    {
        get => searchText;
        set
        {
            value ??= string.Empty;
            if (StringComparer.Ordinal.Equals(searchText, value)) return;
            searchText = value;
            Changed();
            Refresh();
        }
    }

    public EditorMorphCategory SelectedCategory
    {
        get => selectedCategory;
        set
        {
            if (!Enum.IsDefined(value) || selectedCategory == value) return;
            selectedCategory = value;
            Changed();
            Refresh();
        }
    }

    public bool NonZeroOnly
    {
        get => nonZeroOnly;
        set
        {
            if (nonZeroOnly == value) return;
            nonZeroOnly = value;
            Changed();
            Refresh();
        }
    }

    public bool PinnedOnly
    {
        get => pinnedOnly;
        set
        {
            if (pinnedOnly == value) return;
            pinnedOnly = value;
            Changed();
            Refresh();
        }
    }

    public bool IsMultiSlotExpanded
    {
        get => isMultiSlotExpanded;
        set
        {
            if (isMultiSlotExpanded == value) return;
            isMultiSlotExpanded = value;
            Changed();
            Changed(nameof(EffectiveMultiSlotExpanded));
        }
    }

    /// <summary>When the dock width falls below the multi-slot threshold, automatically falls back to compact 4-column mode.</summary>
    public bool IsNarrowFallback
    {
        get => isNarrowFallback;
        set
        {
            if (isNarrowFallback == value) return;
            isNarrowFallback = value;
            Changed();
            Changed(nameof(EffectiveMultiSlotExpanded));
        }
    }

    public bool EffectiveMultiSlotExpanded => isMultiSlotExpanded && !isNarrowFallback;
    public int NonZeroMorphCount => nonZeroMorphCount;
    public int MorphDraftCount => morphDraftCount;
    public int PinnedMorphCount => pinnedMorphCount;
    public bool CanRegisterNonZeroMorphs => canRegisterNonZeroMorphs && CanEditActiveModel();
    public bool CanClearMorphDrafts => canClearMorphDrafts && CanEditActiveModel();
    public bool CanZeroNonZeroMorphs => canZeroNonZeroMorphs && CanEditActiveModel();

    public ICommand RegisterNonZeroMorphsCommand => registerNonZeroCommand;
    public ICommand ClearMorphDraftsCommand => clearDraftsCommand;
    public ICommand ZeroNonZeroMorphsCommand => zeroNonZeroCommand;
    public ICommand ToggleMultiSlotExpandedCommand => toggleMultiSlotCommand;

    public void Attach(EditorShellViewModel? value) => Attach(value, null);

    // A window can coalesce a burst of frame, selection and draft notifications on its UI dispatcher.
    internal void Attach(EditorShellViewModel? value, Action? scheduleRefresh)
    {
        if (disposed) throw new ObjectDisposedException(nameof(EditorMorphDockViewModel));
        if (ReferenceEquals(value, shell)) return;
        if (shell is not null)
        {
            shell.Animation.PropertyChanged -= OnAnimationPropertyChanged;
            shell.Animation.DraftContentEdited -= OnDraftContentEdited;
            shell.Animation.PoseDraftChanged -= OnPoseDraftChanged;
            shell.Browser.PropertyChanged -= OnBrowserPropertyChanged;
            shell.PropertyChanged -= OnShellPropertyChanged;
        }
        shell = value;
        requestRefresh = scheduleRefresh;
        if (shell is not null)
        {
            shell.Animation.PropertyChanged += OnAnimationPropertyChanged;
            shell.Animation.DraftContentEdited += OnDraftContentEdited;
            shell.Animation.PoseDraftChanged += OnPoseDraftChanged;
            shell.Browser.PropertyChanged += OnBrowserPropertyChanged;
            shell.PropertyChanged += OnShellPropertyChanged;
        }
        Refresh();
    }

    public void Detach() => Attach(null);

    public void Dispose()
    {
        if (disposed) return;
        Detach();
        pinnedByActor.Clear();
        disposed = true;
    }

    /// <summary>Protects the dragged morph from disappearing if its weight crosses 0 under <see cref="NonZeroOnly"/>.</summary>
    public void BeginEditing(int morphIndex)
    {
        if (!slotsByIndex.ContainsKey(morphIndex)) return;
        if (editingMorphIndex == morphIndex) return;
        editingMorphIndex = morphIndex;
        Changed(nameof(EditingMorphIndex));
        Refresh();
    }

    public void EndEditing()
    {
        if (editingMorphIndex is null) return;
        editingMorphIndex = null;
        Changed(nameof(EditingMorphIndex));
        Refresh();
    }

    public bool IsPinned(int morphIndex)
    {
        if (ActiveActorId is not { } actorId || !slotsByIndex.TryGetValue(morphIndex, out var slot)) return false;
        return pinnedByActor.TryGetValue(actorId, out var set) && set.Contains(slot.Name);
    }

    public bool PinMorph(int morphIndex)
    {
        if (ActiveActorId is not { } actorId || !slotsByIndex.TryGetValue(morphIndex, out var slot)) return false;
        if (!pinnedByActor.TryGetValue(actorId, out var set))
            pinnedByActor.Add(actorId, set = new HashSet<string>(StringComparer.Ordinal));
        if (!set.Add(slot.Name)) return false;
        Refresh();
        return true;
    }

    public bool UnpinMorph(int morphIndex)
    {
        if (ActiveActorId is not { } actorId || !slotsByIndex.TryGetValue(morphIndex, out var slot)) return false;
        if (!pinnedByActor.TryGetValue(actorId, out var set) || !set.Remove(slot.Name)) return false;
        Refresh();
        return true;
    }

    public bool TogglePin(int morphIndex) => IsPinned(morphIndex) ? !UnpinMorph(morphIndex) : PinMorph(morphIndex);

    public void ClearPins()
    {
        if (ActiveActorId is not { } actorId) return;
        if (!pinnedByActor.TryGetValue(actorId, out var set) || set.Count == 0) return;
        set.Clear();
        Refresh();
    }

    public EditorMorphSlotViewModel? FindSlot(int morphIndex)
        => slotsByIndex.TryGetValue(morphIndex, out var slot) ? slot : null;

    public async Task<EditorMorphBatchResult> RegisterNonZeroMorphsAsync()
    {
        if (shell is null || !CanRegisterNonZeroMorphs)
            return EditorMorphBatchResult.Empty("unavailable");
        var result = await shell.Animation.RegisterNonZeroMorphsAsync();
        Refresh();
        return result;
    }

    public async Task<EditorMorphBatchResult> RegisterZeroNonZeroMorphsAsync()
    {
        if (shell is null || !CanZeroNonZeroMorphs)
            return EditorMorphBatchResult.Empty("unavailable");
        var result = await shell.Animation.RegisterZeroNonZeroMorphsAsync();
        Refresh();
        return result;
    }

    public EditorMorphDraftClearResult ClearMorphDrafts()
    {
        if (shell is null || !CanClearMorphDrafts)
            return EditorMorphDraftClearResult.Empty;
        var result = shell.Animation.ClearMorphDrafts(shell.Workspace);
        Refresh();
        return result;
    }

    public EditorMorphDraftClearResult ZeroNonZeroMorphDrafts()
    {
        if (!CanEditActiveModel())
            return EditorMorphDraftClearResult.Empty;
        var result = shell!.Animation.ZeroNonZeroMorphDrafts(shell.Workspace);
        Refresh();
        return result;
    }

    public async Task<bool> RegisterMorphAsync(int morphIndex)
    {
        if (shell is null || !slotsByIndex.TryGetValue(morphIndex, out var slot) || !slot.CanRegister || !CanEdit(slot.Entry))
        {
            Refresh();
            return false;
        }
        bool activated;
        bool wasRefreshing = refreshing;
        refreshing = true;
        try { activated = Activate(morphIndex); }
        finally { refreshing = wasRefreshing; }
        if (!activated)
        {
            Refresh();
            return false;
        }
        bool applied = await shell.Animation.RegisterKeyframeWithResultAsync();
        Refresh();
        return applied;
    }

    /// <summary>Synchronously recomputes all group choices, multi-slot rows, weights, draft flags, and command states.</summary>
    public void Refresh()
    {
        if (refreshing) return;
        refreshing = true;
        try
        {
            var animation = shell?.Animation;
            var selectedModel = shell?.Browser.SelectedModel;
            var target = CurrentTarget;
            bool targetChanged = DisplayedTarget != target;
            bool changedModel = DisplayedTarget.Document != target.Document || ActiveActorId != target.Actor
                || !ReferenceEquals(DisplayedTarget.Model, target.Model);
            DisplayedTarget = target;
            var actorId = target.Actor;

            if (targetChanged) EndEditing();
            if (changedModel)
            {
                RebuildCatalog(target.Model);
                if (shell is not null && pinnedByActor.Count > 0)
                {
                    var liveActorIds = new HashSet<Guid>(shell.Browser.Models.Select(item => item.ObjectId));
                    foreach (var staleId in pinnedByActor.Keys.Where(id => !liveActorIds.Contains(id)).ToArray())
                        pinnedByActor.Remove(staleId);
                }
                Changed(nameof(ActiveActorId));
                Changed(nameof(HasActiveModel));
                Changed(nameof(Catalog));
            }
            UpdateProperty(ref activeModelName, selectedModel?.Name ?? string.Empty, nameof(ActiveModelName));

            var motion = animation?.CurrentEffectiveMotion;
            if (changedModel || !ReferenceEquals(motion, lastMotion))
            {
                lastMotion = motion;
                sampler = motion is null || morphNameToIndex.Count == 0
                    ? null
                    : new MmdMorphMotionAdapter(morphNameToIndex, motion);
            }

            int frame = target.Frame;
            IReadOnlyDictionary<int, float>? sampled = sampler?.Evaluate(frame);
            var keyedNames = CollectMorphKeyframesAtFrame(motion, (uint)frame);
            var pinnedSet = actorId is { } id && pinnedByActor.TryGetValue(id, out var pins) ? pins : null;

            bool canEditContext = CanEditActiveModel();
            bool canRegisterContext = canEditContext
                && shell!.IsAnimationInspector
                && animation!.IsAnimationContextActive
                && animation.ValidateInput?.Invoke() != false;

            string query = searchText.Trim();
            int nonZeroCount = 0;
            int draftCount = 0;
            int pinnedCount = 0;

            var nextFiltered = new List<EditorMorphSlotViewModel>();
            var nextPinned = new List<EditorMorphSlotViewModel>();
            var multiPinned = new List<EditorMorphSlotViewModel>();
            var multiActive = new List<EditorMorphSlotViewModel>();

            foreach (var entry in catalog)
            {
                var slot = slotsByIndex[entry.Index];
                decimal? draftWeight = null;
                bool hasDraft = animation is not null && animation.TryGetCurrentMorphDraft(entry.Index, out draftWeight);
                decimal? weight = hasDraft
                    ? draftWeight
                    : EditorAnimationViewModel.SampleMorphWeight(sampled?.GetValueOrDefault(entry.Index) ?? 0f);
                bool isNonZero = weight is { } value && value != 0m;
                bool isPinned = pinnedSet is not null && pinnedSet.Contains(entry.Name);
                bool hasKey = keyedNames.Contains(entry.Name);
                bool isSelected = animation?.SelectedMorphIndex == entry.Index;
                bool isOwned = animation?.OwnsMorph(entry.Name) ?? false;
                bool canEdit = canEditContext && isOwned;
                bool canRegister = canEdit && canRegisterContext && weight.HasValue;

                if (isNonZero && isOwned) nonZeroCount++;
                if (hasDraft) draftCount++;
                if (isPinned) pinnedCount++;

                slot.Update(weight, hasDraft, hasKey, isPinned, isSelected, canEdit, canRegister);

                bool matchesCategory = selectedCategory == EditorMorphCategory.All || entry.Category == selectedCategory;
                bool matchesSearch = MatchesSearch(entry, query);
                bool isEditing = editingMorphIndex == entry.Index;

                if (matchesCategory && matchesSearch)
                {
                    if (isPinned) nextPinned.Add(slot);

                    bool passesNonZero = !nonZeroOnly || isNonZero || isEditing;
                    bool passesPinned = !pinnedOnly || isPinned || isEditing;
                    if (passesNonZero && passesPinned) nextFiltered.Add(slot);

                    if (isPinned) multiPinned.Add(slot);
                    else if (isNonZero || hasDraft || isEditing) multiActive.Add(slot);
                }
            }

            for (int i = 0; i < Groups.Count; i++)
            {
                var panelEntries = panelCatalog[i];
                var items = FilterPanelChoices(panelEntries, query, nonZeroOnly, pinnedOnly, editingMorphIndex, pinnedSet);
                int groupNonZero = 0;
                int groupPinned = 0;
                foreach (var entry in panelEntries)
                {
                    var slot = slotsByIndex[entry.Index];
                    if (slot.IsNonZero) groupNonZero++;
                    if (slot.IsPinned) groupPinned++;
                }
                Groups[i].Refresh(items, changedModel, animation?.SelectedMorphIndex, GetSlotState, canRegisterContext, groupNonZero, groupPinned);
            }

            var nextMulti = new List<EditorMorphSlotViewModel>(multiPinned.Count + multiActive.Count);
            nextMulti.AddRange(multiPinned);
            nextMulti.AddRange(multiActive);

            UpdateSlotList(ref filteredSlots, nextFiltered, nameof(FilteredSlots));
            UpdateSlotList(ref multiSlotItems, nextMulti, nameof(MultiSlotItems));
            UpdateSlotList(ref pinnedSlots, nextPinned, nameof(PinnedSlots));

            UpdateProperty(ref nonZeroMorphCount, nonZeroCount, nameof(NonZeroMorphCount));
            UpdateProperty(ref morphDraftCount, draftCount, nameof(MorphDraftCount));
            UpdateProperty(ref pinnedMorphCount, pinnedCount, nameof(PinnedMorphCount));

            bool nextCanRegisterBatch = canRegisterContext && (animation?.CanRegisterNonZeroMorphs ?? false);
            bool nextCanClearDrafts = canEditContext && (animation?.CanClearMorphDrafts ?? false);
            bool nextCanZeroBatch = canRegisterContext && (animation?.CanRegisterNonZeroMorphs ?? false);

            bool commandStateChanged = targetChanged;
            commandStateChanged |= UpdateProperty(ref canRegisterNonZeroMorphs, nextCanRegisterBatch, nameof(CanRegisterNonZeroMorphs));
            commandStateChanged |= UpdateProperty(ref canClearMorphDrafts, nextCanClearDrafts, nameof(CanClearMorphDrafts));
            commandStateChanged |= UpdateProperty(ref canZeroNonZeroMorphs, nextCanZeroBatch, nameof(CanZeroNonZeroMorphs));
            if (commandStateChanged)
            {
                registerNonZeroCommand.RaiseCanExecuteChanged();
                clearDraftsCommand.RaiseCanExecuteChanged();
                zeroNonZeroCommand.RaiseCanExecuteChanged();
            }
        }
        finally
        {
            refreshing = false;
        }
    }

    private bool CanEditActiveModel()
        => HasActiveModel
            && shell is { IsPlaying: false, IsBusy: false, SceneSelectionIndex: < 0 }
            && shell.Animation is { IsBusy: false, HasActor: true }
            // The UI coalesces notifications. Never apply an action to a target it has not shown yet.
            && DisplayedTarget == CurrentTarget
            && shell.Animation.ObjectId == ActiveActorId
            && ReferenceEquals(shell.Animation.CurrentModel, DisplayedTarget.Model);

    internal bool CanEdit(EditorMorphCatalogEntry? entry)
        => entry is not null && CanEditActiveModel() && shell!.Animation.OwnsMorph(entry.Name);

    internal bool Activate(int morphIndex)
    {
        if (shell is null || !slotsByIndex.TryGetValue(morphIndex, out var slot) || !CanEdit(slot.Entry)) return false;
        shell.Browser.HierarchyTab = 1;
        shell.Browser.SelectedMorphIndex = morphIndex;
        return shell.Animation.SelectedMorphIndex == morphIndex && shell.Animation.CanEditMorph;
    }

    internal void ChangeWeight(int morphIndex, decimal? value)
    {
        if (shell is null || !slotsByIndex.TryGetValue(morphIndex, out var slot) || !CanEdit(slot.Entry))
        {
            Refresh();
            return;
        }
        bool wasRefreshing = refreshing;
        refreshing = true;
        try
        {
            if (Activate(morphIndex))
            {
                if (!shell.Animation.TrySetMorphDraftWeight(morphIndex, value) && shell.Animation.MorphWeight != value)
                    shell.Animation.MorphWeight = value;
            }
        }
        finally
        {
            refreshing = wasRefreshing;
        }
        if (!refreshing) Refresh();
    }

    internal void SelectFromGroup(EditorMorphCatalogEntry entry)
    {
        bool wasRefreshing = refreshing;
        refreshing = true;
        try { Activate(entry.Index); }
        finally { refreshing = wasRefreshing; }
        if (!refreshing) Refresh();
    }

    private (decimal? Weight, bool HasDraft, bool HasKeyframe, bool IsPinned, bool CanEdit) GetSlotState(EditorMorphCatalogEntry entry)
    {
        var slot = slotsByIndex[entry.Index];
        return (slot.Weight, slot.HasDraft, slot.HasKeyframeAtCurrentFrame, slot.IsPinned, slot.CanEdit);
    }

    private void RebuildCatalog(PmxModel? model)
    {
        morphNameToIndex.Clear();
        slotsByIndex.Clear();

        if (model is null || model.Morphs.Count == 0)
        {
            catalog = [];
            panelCatalog = [[], [], [], []];
            return;
        }

        var entries = new List<EditorMorphCatalogEntry>(model.Morphs.Count);
        var panels = new List<EditorMorphCatalogEntry>[] { [], [], [], [] };
        for (int index = 0; index < model.Morphs.Count; index++)
        {
            var morph = model.Morphs[index];
            if (morph.ControlPanel is < 1 or > 4) continue;
            var entry = new EditorMorphCatalogEntry(index, morph.Name, morph.EnglishName, morph.ControlPanel, morph.Type);
            entries.Add(entry);
            panels[morph.ControlPanel - 1].Add(entry);
            morphNameToIndex.TryAdd(entry.Name, entry.Index);
            slotsByIndex[entry.Index] = new EditorMorphSlotViewModel(this, entry);
        }
        catalog = entries.ToArray();
        panelCatalog = panels.Select(list => list.ToArray()).ToArray();
    }

    private EditorMorphCatalogEntry[] FilterPanelChoices(
        EditorMorphCatalogEntry[] panelEntries,
        string query,
        bool onlyNonZero,
        bool onlyPinned,
        int? activeEditingIndex,
        HashSet<string>? pinnedSet)
    {
        if (query.Length == 0 && !onlyNonZero && !onlyPinned) return panelEntries;
        var list = new List<EditorMorphCatalogEntry>(panelEntries.Length);
        foreach (var entry in panelEntries)
        {
            if (!MatchesSearch(entry, query)) continue;
            bool isEditing = activeEditingIndex == entry.Index;
            var slot = slotsByIndex[entry.Index];
            if (onlyNonZero && !slot.IsNonZero && !isEditing) continue;
            if (onlyPinned && !(pinnedSet?.Contains(entry.Name) == true) && !isEditing) continue;
            list.Add(entry);
        }
        return list.ToArray();
    }

    private static bool MatchesSearch(EditorMorphCatalogEntry entry, string query)
    {
        if (query.Length == 0) return true;
        return entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || entry.EnglishName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || entry.Index.ToString(CultureInfo.InvariantCulture) == query;
    }

    private static HashSet<string> CollectMorphKeyframesAtFrame(VmdMotion? motion, uint frame)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (motion is null) return names;
        foreach (var key in motion.MorphKeyframes)
        {
            if (key.Frame == frame) names.Add(key.MorphName);
        }
        return names;
    }

    private void OnSourceChanged()
    {
        if (requestRefresh is null) Refresh();
        else requestRefresh();
    }

    private void OnDraftContentEdited(object? sender, EventArgs args) => OnSourceChanged();
    private void OnPoseDraftChanged(object? sender, EventArgs args) => OnSourceChanged();

    private void OnAnimationPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null
            or nameof(EditorAnimationViewModel.FrameSummary)
            or nameof(EditorAnimationViewModel.CurrentFrame)
            or nameof(EditorAnimationViewModel.ObjectId)
            or nameof(EditorAnimationViewModel.SelectedMorphIndex)
            or nameof(EditorAnimationViewModel.MorphWeight)
            or nameof(EditorAnimationViewModel.CanRegister)
            or nameof(EditorAnimationViewModel.IsBusy)
            or nameof(EditorAnimationViewModel.HasActor)
            or nameof(EditorAnimationViewModel.HasInvalidDrafts)
            or nameof(EditorAnimationViewModel.CurrentFrameMorphDraftCount)
            or nameof(EditorAnimationViewModel.CanClearMorphDrafts)
            or nameof(EditorAnimationViewModel.CanRegisterNonZeroMorphs)
            or nameof(EditorAnimationViewModel.Tracks))
            OnSourceChanged();
    }

    private void OnBrowserPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null
            or nameof(EditorModelBrowserViewModel.SelectedModel)
            or nameof(EditorModelBrowserViewModel.SelectedMorphIndex))
            OnSourceChanged();
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null
            or nameof(EditorShellViewModel.IsPlaying)
            or nameof(EditorShellViewModel.IsBusy)
            or nameof(EditorShellViewModel.SceneSelectionIndex)
            or nameof(EditorShellViewModel.IsAnimationInspector)
            or nameof(EditorShellViewModel.CurrentFrame))
            OnSourceChanged();
    }

    private void RefreshLocalization()
    {
        foreach (var group in Groups) group.UpdateLabel();
        foreach (var slot in slotsByIndex.Values) slot.UpdateCategoryLabel();
    }

    private void UpdateSlotList(
        ref IReadOnlyList<EditorMorphSlotViewModel> field,
        List<EditorMorphSlotViewModel> next,
        string propertyName)
    {
        if (field.Count == next.Count && field.SequenceEqual(next)) return;
        field = next.AsReadOnly();
        Changed(propertyName);
    }

    private bool UpdateProperty<T>(ref T field, T value, string propertyName)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Changed(propertyName);
        return true;
    }

    private void Changed([CallerMemberName] string? property = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

    internal sealed class DockCommand(Func<Task> action, Func<bool> canExecute) : ICommand
    {
        private bool executing;
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => !executing && canExecute();
        public async void Execute(object? parameter)
        {
            if (!CanExecute(parameter)) return;
            executing = true;
            RaiseCanExecuteChanged();
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { System.Diagnostics.Trace.TraceError("EditorMorphDockViewModel command failed: {0}", ex); }
            finally
            {
                executing = false;
                RaiseCanExecuteChanged();
            }
        }
        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
