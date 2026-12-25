// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Yukiori.Formats;

namespace Mda.App;

/// <summary>PMX morph control panel filter category.</summary>
public enum EditorMorphCategory : byte
{
    All = 0,
    Brow = 1,
    Eye = 2,
    Mouth = 3,
    Other = 4
}

/// <summary>Immutable descriptor for one panel-visible morph on the active character.</summary>
public sealed record EditorMorphCatalogEntry(
    int Index,
    string Name,
    string EnglishName,
    byte ControlPanel,
    PmxMorphType MorphType)
{
    public EditorMorphCategory Category => ControlPanel is >= 1 and <= 4 ? (EditorMorphCategory)ControlPanel : EditorMorphCategory.All;
    public string DisplayName => !string.IsNullOrWhiteSpace(Name) ? Name : !string.IsNullOrWhiteSpace(EnglishName) ? EnglishName : $"#{Index}";
}

/// <summary>One parallel morph slot row in <see cref="EditorMorphDockViewModel"/>.</summary>
public sealed class EditorMorphSlotViewModel : INotifyPropertyChanged
{
    private readonly EditorMorphDockViewModel owner;
    private readonly string categoryKey;
    private readonly EditorMorphDockViewModel.DockCommand registerCommand;
    private readonly EditorMorphDockViewModel.DockCommand togglePinCommand;
    private readonly EditorMorphDockViewModel.DockCommand zeroWeightCommand;

    private decimal? weight;
    private bool hasDraft;
    private bool hasKeyframeAtCurrentFrame;
    private bool isPinned;
    private bool isSelected;
    private bool canEdit;
    private bool canRegister;
    private bool updating;

    internal EditorMorphSlotViewModel(EditorMorphDockViewModel owner, EditorMorphCatalogEntry entry)
    {
        this.owner = owner;
        Entry = entry;
        categoryKey = entry.ControlPanel switch
        {
            1 => "Brow",
            2 => "Eye",
            3 => "Mouth",
            _ => "Other"
        };
        registerCommand = new(() => owner.RegisterMorphAsync(entry.Index), () => CanRegister);
        togglePinCommand = new(() => { owner.TogglePin(entry.Index); return Task.CompletedTask; }, () => IsCurrent);
        zeroWeightCommand = new(() => { Weight = 0m; return Task.CompletedTask; }, () => CanEdit && Weight != 0m);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public EditorMorphCatalogEntry Entry { get; }
    public int Index => Entry.Index;
    public string Name => Entry.Name;
    public string EnglishName => Entry.EnglishName;
    public string DisplayName => Entry.DisplayName;
    public byte ControlPanel => Entry.ControlPanel;
    public EditorMorphCategory Category => Entry.Category;
    public PmxMorphType MorphType => Entry.MorphType;
    public string CategoryLabel => EditorLocalization.Text("Mda.Text.Layout.Morph." + categoryKey);

    public decimal? Weight
    {
        get => weight;
        set
        {
            if (updating || value == weight || !IsCurrent) return;
            owner.ChangeWeight(Entry.Index, value);
        }
    }

    public bool IsNonZero => weight is { } value && value != 0m;
    public bool HasDraft => hasDraft;
    public bool HasKeyframeAtCurrentFrame => hasKeyframeAtCurrentFrame;

    public bool IsPinned
    {
        get => isPinned;
        set
        {
            if (updating || value == isPinned || !IsCurrent) return;
            if (value) owner.PinMorph(Entry.Index);
            else owner.UnpinMorph(Entry.Index);
        }
    }

    public bool IsSelected => isSelected;
    private bool IsCurrent => ReferenceEquals(owner.FindSlot(Index), this);
    public bool CanEdit => canEdit && IsCurrent;
    public bool CanRegister => canRegister && IsCurrent;

    public ICommand RegisterCommand => registerCommand;
    public ICommand TogglePinCommand => togglePinCommand;
    public ICommand ZeroWeightCommand => zeroWeightCommand;

    internal void Update(
        decimal? nextWeight,
        bool nextHasDraft,
        bool nextHasKey,
        bool nextIsPinned,
        bool nextIsSelected,
        bool nextCanEdit,
        bool nextCanRegister)
    {
        updating = true;
        try
        {
            bool weightChanged = weight != nextWeight;
            if (weightChanged)
            {
                weight = nextWeight;
                Changed(nameof(Weight));
                Changed(nameof(IsNonZero));
            }
            if (hasDraft != nextHasDraft) { hasDraft = nextHasDraft; Changed(nameof(HasDraft)); }
            if (hasKeyframeAtCurrentFrame != nextHasKey) { hasKeyframeAtCurrentFrame = nextHasKey; Changed(nameof(HasKeyframeAtCurrentFrame)); }
            if (isPinned != nextIsPinned) { isPinned = nextIsPinned; Changed(nameof(IsPinned)); }
            if (isSelected != nextIsSelected) { isSelected = nextIsSelected; Changed(nameof(IsSelected)); }
            bool editChanged = canEdit != nextCanEdit;
            if (editChanged) { canEdit = nextCanEdit; Changed(nameof(CanEdit)); }
            bool registerChanged = canRegister != nextCanRegister;
            if (registerChanged) { canRegister = nextCanRegister; Changed(nameof(CanRegister)); }
            if (registerChanged) registerCommand.RaiseCanExecuteChanged();
            if (editChanged || weightChanged) zeroWeightCommand.RaiseCanExecuteChanged();
        }
        finally
        {
            updating = false;
        }
    }

    internal void UpdateCategoryLabel() => Changed(nameof(CategoryLabel));
    private void Changed([CallerMemberName] string? property = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

/// <summary>One of the 4 standard PMX morph category columns (Brow/Eye/Mouth/Other) in <see cref="EditorMorphDockViewModel"/>.</summary>
public sealed class EditorMorphCategoryGroupViewModel(
    EditorMorphDockViewModel owner,
    EditorMorphCategory category,
    byte controlPanel,
    string key) : INotifyPropertyChanged
{
    private EditorMorphCatalogEntry? selected;
    private decimal? weight;
    private bool hasDraft;
    private bool hasKeyframeAtCurrentFrame;
    private bool isPinned;
    private bool editable;
    private bool canRegister;
    private int nonZeroCount;
    private int pinnedCount;
    private bool updating;

    public event PropertyChangedEventHandler? PropertyChanged;

    public EditorMorphCategory Category => category;
    public byte ControlPanel => controlPanel;
    public string Key => key;
    public string Label => EditorLocalization.Text("Mda.Text.Layout.Morph." + key);
    public IReadOnlyList<EditorMorphCatalogEntry> Choices { get; private set; } = Array.Empty<EditorMorphCatalogEntry>();

    public EditorMorphSlotViewModel? SelectedSlot => selected is null ? null : owner.FindSlot(selected.Index);

    public EditorMorphCatalogEntry? Selected
    {
        get => selected;
        set
        {
            if (updating || value is null || value == selected || !Choices.Contains(value)) return;
            selected = value;
            Changed();
            Changed(nameof(SelectedSlot));
            owner.SelectFromGroup(value);
        }
    }

    public decimal? Weight
    {
        get => weight;
        set
        {
            if (updating || value == weight || selected is null) return;
            owner.ChangeWeight(selected.Index, value);
        }
    }

    public bool HasDraft => hasDraft;
    public bool HasKeyframeAtCurrentFrame => hasKeyframeAtCurrentFrame;
    public bool IsPinned => isPinned;
    public bool CanEdit => editable;
    public bool CanRegister => canRegister;
    public int NonZeroCount => nonZeroCount;
    public int PinnedCount => pinnedCount;

    internal void Refresh(
        EditorMorphCatalogEntry[] items,
        bool newModel,
        int? activeMorphIndex,
        Func<EditorMorphCatalogEntry, (decimal? Weight, bool HasDraft, bool HasKeyframe, bool IsPinned, bool CanEdit)> getSlotState,
        bool validRegistration,
        int nextNonZeroCount,
        int nextPinnedCount)
    {
        updating = true;
        try
        {
            var next = items.FirstOrDefault(item => item.Index == activeMorphIndex)
                ?? (newModel ? null : items.FirstOrDefault(item => item == selected))
                ?? items.FirstOrDefault();
            bool replaced = !ReferenceEquals(Choices, items) && !Choices.SequenceEqual(items);
            if (replaced) { Choices = items; Changed(nameof(Choices)); }
            if (newModel || replaced || next != selected)
            {
                selected = next;
                Changed(nameof(Selected));
                Changed(nameof(SelectedSlot));
            }

            var state = selected is null ? default : getSlotState(selected);
            if (weight != state.Weight) { weight = state.Weight; Changed(nameof(Weight)); }
            if (hasDraft != state.HasDraft) { hasDraft = state.HasDraft; Changed(nameof(HasDraft)); }
            if (hasKeyframeAtCurrentFrame != state.HasKeyframe) { hasKeyframeAtCurrentFrame = state.HasKeyframe; Changed(nameof(HasKeyframeAtCurrentFrame)); }
            if (isPinned != state.IsPinned) { isPinned = state.IsPinned; Changed(nameof(IsPinned)); }
            if (editable != state.CanEdit) { editable = state.CanEdit; Changed(nameof(CanEdit)); }
            bool nextCanRegister = state.CanEdit && validRegistration && state.Weight.HasValue;
            if (canRegister != nextCanRegister) { canRegister = nextCanRegister; Changed(nameof(CanRegister)); }
            if (nonZeroCount != nextNonZeroCount) { nonZeroCount = nextNonZeroCount; Changed(nameof(NonZeroCount)); }
            if (pinnedCount != nextPinnedCount) { pinnedCount = nextPinnedCount; Changed(nameof(PinnedCount)); }
        }
        finally
        {
            updating = false;
        }
    }

    internal void UpdateLabel() => Changed(nameof(Label));
    private void Changed([CallerMemberName] string? property = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}
