// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using static Mda.App.EditorLocalization;

namespace Mda.App;

/// <summary>Each material owns its own draft, so switching rows never discards unfinished values.</summary>
public sealed partial class EditorMaterialPropertiesItem : INotifyPropertyChanged
{
    private readonly D3D12MaterialBindingProfileRow? original;
    private readonly D3D12MaterialBindingLayout layout;
    private readonly D3D12ViewStyleCatalog styleCatalog;
    private readonly Guid objectId;
    private readonly string rawMaterialName;
    private readonly IReadOnlyList<(int Width, int Height)> textureDimensions;
    private readonly List<PipelineEntry> pipelineEntries = [];
    private readonly List<DynamicModeEntry> legacyDynamicModes = [];
    // Retain edited cards across model-style switches, including incomplete input until the user applies the draft.
    private readonly Dictionary<(string StyleId, string ModeId), EditorStyleModeItem> editedModes = [];
    private readonly ObservableCollection<EditorStyleModeItem> dynamicModes = [];
    private readonly ObservableCollection<EditorStyleModeItem> visibleDynamicModes = [];
    private readonly ObservableCollection<EditorStyleModeItem> incompatibleDynamicModes = [];
    private string effectiveStyleId;
    private int roleIndex, modeIndex, pipelineIndex;
    private EditorSourceChoice? primaryTexture, secondaryTexture;
    private readonly Dictionary<(string StyleId, string ModeId), StyleBoneAxisBinding> sampledBases = [];
    private (string StyleId, string ModeId)? pendingLegacyDynamicSelection;
    private bool legacyModeEdited, showIncompatibleModes, roleEdited;
    private bool refreshingLocalization, rebuildingDynamicModes;
    private decimal? faceNormal, faceShadow, eyeShadow;
    private decimal? outlinePercent;
    private bool emissionEnabled;
    private bool emissionEnabledEdited, emissionREdited, emissionGEdited, emissionBEdited;
    private decimal? emissionR, emissionG, emissionB;
    private readonly string? savedLegacyEmissionR, savedLegacyEmissionG, savedLegacyEmissionB;
    private static readonly ViewPmxMaterialTreatment NeutralTreatment = new();
    // An absent field follows the active style. A present null is an unfinished numeric entry.
    private readonly Dictionary<string, decimal?> pmxOverrides = new(StringComparer.Ordinal);
    private bool pmxEdited;
    public ViewPmxMaterialTreatment PmxDefaults { get; private set; } = NeutralTreatment;
    public bool CanEditOrdinaryPmxTreatment { get; private set; }
    private string styleValidationMessage = "";

    private sealed record PipelineEntry(string StyleId, IRenderingStyleDefinition? Definition);
    private sealed record DynamicModeEntry(string StyleId, IRenderingStyleDefinition Definition, StyleMaterialModeDescriptor Mode);

    public EditorMaterialPropertiesItem(
        int index,
        string name,
        D3D12MaterialBindingProfileRow? row,
        D3D12MaterialBindingLayout layout,
        IReadOnlyList<EditorSourceChoice> textures,
        IReadOnlyList<EditorSourceChoice> bones,
        float outlineScale = 1f,
        bool supportsOutlineScaling = true,
        D3D12ViewStyleCatalog? styleCatalog = null,
        string? effectiveStyleId = null,
        Guid objectId = default,
        IReadOnlyList<(int Width, int Height)>? textureDimensions = null,
        string englishName = "")
    {
        LocalMaterialIndex = index;
        rawMaterialName = name;
        EnglishName = englishName ?? "";
        Label = $"{index} · {name}";
        original = row;
        this.layout = layout;
        this.styleCatalog = styleCatalog ?? D3D12ViewStyleCatalog.Empty;
        this.objectId = objectId;
        this.textureDimensions = textureDimensions ?? [];
        this.effectiveStyleId = effectiveStyleId ?? ViewStyleConstants.DefaultStyleId;
        SupportsOutlineScaling = supportsOutlineScaling;
        outlinePercent = (decimal)outlineScale * 100m;
        Textures = textures;
        Bones = bones;
        roleIndex = row is null || !row.ExplicitRole ? 0 : (int)row.ViewRole + 1;
        faceNormal = (decimal)(row?.FaceNormalShadeStrength ?? .35f);
        faceShadow = (decimal)(row?.FaceGeometricShadowStrength ?? 1f);
        eyeShadow = (decimal)(row?.EyeGeometricShadowStrength ?? .2f);
        if (row?.EmissionColor is { } savedEmission)
        {
            emissionEnabled = true;
            emissionR = ReadEmissionChannel(savedEmission.X, out savedLegacyEmissionR);
            emissionG = ReadEmissionChannel(savedEmission.Y, out savedLegacyEmissionG);
            emissionB = ReadEmissionChannel(savedEmission.Z, out savedLegacyEmissionB);
        }
        else
        {
            emissionEnabled = false;
            emissionR = 0m;
            emissionG = 0m;
            emissionB = 0m;
        }

        // The package schema stores whole explicit groups, including intentionally neutral values.
        if (row?.ViewPmxMaterialTreatment is { } savedTreatment)
        {
            pmxOverrides[nameof(PmxSaturation)] = (decimal)savedTreatment.Saturation;
            pmxOverrides[nameof(PmxTransitionWidthScale)] = (decimal)savedTreatment.TransitionWidthScale;
            pmxOverrides[nameof(PmxValueContrast)] = (decimal)savedTreatment.ValueContrast;
            pmxOverrides[nameof(PmxShadeGamma)] = (decimal)savedTreatment.ShadeGamma;
            pmxOverrides[nameof(PmxHairHighlightStrength)] = (decimal)savedTreatment.HairHighlightStrength;
            pmxOverrides[nameof(PmxHairHighlightWidth)] = (decimal)savedTreatment.HairHighlightWidth;
        }

        foreach (var def in EditorStyleCatalogOrdering.OrderStyles(this.styleCatalog.Styles))
            pipelineEntries.Add(new(def.StyleId, def));

        var primaryBinding = FindPrimaryEditableBinding(row);
        if (primaryBinding is not null && !pipelineEntries.Any(entry => string.Equals(entry.StyleId, primaryBinding.StyleId, StringComparison.Ordinal)))
            pipelineEntries.Add(new(primaryBinding.StyleId, null));

        string? preferredPipeline = primaryBinding?.StyleId ?? effectiveStyleId;
        pipelineIndex = !string.IsNullOrWhiteSpace(preferredPipeline)
            ? pipelineEntries.FindIndex(entry => string.Equals(entry.StyleId, preferredPipeline, StringComparison.Ordinal))
            : -1;
        if (pipelineIndex < 0 && pipelineEntries.Count > 0)
            pipelineIndex = 0;

        var faceBinding = row?.PluginBindings.FirstOrDefault(binding => binding.StyleId == this.effectiveStyleId && binding.ModeId == "face-sdf");
        if (faceBinding?.BoneBinding is { Mode: StyleBoneTrackingMode.SelectedBone, BoneName: { } boneName } && !string.IsNullOrEmpty(boneName))
            SelectedBone = bones.FirstOrDefault(bone => string.Equals(bone.EffectiveName, boneName, StringComparison.Ordinal));

        RebuildLegacyDynamicModes();

        int first = ExtractTextureOrdinal(primaryBinding, this.styleCatalog, slotIndex: 0);
        int second = ExtractTextureOrdinal(primaryBinding, this.styleCatalog, slotIndex: 1);
        primaryTexture = textures.FirstOrDefault(item => item.Index == first);
        secondaryTexture = textures.FirstOrDefault(item => item.Index == second);

        RebuildDynamicModes();
        RefreshPmxDefaults();
        ValidateLive();
        Observe(this, static model => model.RefreshLocalization());
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public int LocalMaterialIndex { get; }
    public string Name => rawMaterialName;
    public string EnglishName { get; }
    public string Label { get; }
    public string ToolTipText => string.IsNullOrWhiteSpace(EnglishName)
        || string.Equals(EnglishName, rawMaterialName, StringComparison.Ordinal)
        ? Label
        : $"{Label} ({EnglishName})";
    public string[] RoleChoices => [Text("沿用原材质（不映射）"), Text("Mda.Text.6f93b2ca1bb0"), Text("Mda.Text.68fa14a6d0cf"), Text("Mda.Text.4f550cf482e7"), Text("Mda.Text.982acfe3cb07")];
    public string[] ModeChoices => BuildModeChoices();
    public string[] PipelineChoices => pipelineEntries.Select(ResolvePipelineChoiceLabel).ToArray();
    public IReadOnlyList<EditorSourceChoice> Textures { get; }
    public IReadOnlyList<EditorSourceChoice> Bones { get; }
    public ObservableCollection<EditorStyleModeItem> DynamicModes => dynamicModes;
    public ObservableCollection<EditorStyleModeItem> VisibleDynamicModes => visibleDynamicModes;
    public ObservableCollection<EditorStyleModeItem> IncompatibleDynamicModes => incompatibleDynamicModes;
    public bool HasDynamicModes => dynamicModes.Count > 0;
    public bool HasNoDynamicModes => !HasDynamicModes;
    public bool HasVisibleDynamicModes => visibleDynamicModes.Count > 0;
    public bool HasIncompatibleDynamicModes => incompatibleDynamicModes.Count > 0;
    public string IncompatibleDynamicModesHeader => Format("Mda.Text.Ux.ModelProps.IncompatibleModesHeader", incompatibleDynamicModes.Count);
    public bool ShowIncompatibleModes
    {
        get => showIncompatibleModes;
        set
        {
            if (showIncompatibleModes == value) return;
            showIncompatibleModes = value;
            Changed();
        }
    }
    public bool ShowMapRoleHint => !IsMapped && HasDynamicModes;
    public string EffectiveStyleDisplayName => styleCatalog.FindStyle(effectiveStyleId) is { } def
        ? ResolveLocalized(def.DisplayName, def.StyleId)
        : (string.Equals(effectiveStyleId, ViewStyleConstants.DefaultStyleId, StringComparison.Ordinal)
            ? Text("Mda.Text.Context.Inspector.Style.Option.Mmd")
            : effectiveStyleId);
    public string DynamicModesHeaderHint => Format("Mda.Text.ModelProps.DynamicModesHint", EffectiveStyleDisplayName);
    public string NoDynamicModesNotice => styleCatalog.FindStyle(effectiveStyleId) is not null
        ? Text("Mda.Text.ModelProps.NoDynamicModes")
        : Format("Mda.Text.ModelProps.ModelStyleNoPluginNotice", EffectiveStyleDisplayName);
    public string StyleValidationMessage => styleValidationMessage;
    public bool HasStyleValidationMessage => !string.IsNullOrWhiteSpace(styleValidationMessage);
    public string ValidationMessage => StyleValidationMessage;
    public bool HasValidationMessage => HasStyleValidationMessage;
    public bool HasCustomization =>
        IsMapped
        || OutlinePercent != 100m
        || EmissionEnabled
        || dynamicModes.Any(static m => m.IsEnabled)
        || HasDormantPluginBindings
        || (legacyModeEdited && ModeIndex > 1)
        || sampledBases.Count != 0
        || faceNormal != (decimal).35f
        || faceShadow != 1m
        || eyeShadow != (decimal).2f
        || pmxOverrides.Count != 0;
    private int DormantBindingCount => (original?.PluginBindings.Count(binding => binding.StyleId != effectiveStyleId
            && !TryGetEditedMode(binding, out _)) ?? 0)
        + editedModes.Values.Count(mode => mode.IsEnabled && mode.StyleId != effectiveStyleId);
    private bool HasDormantPluginBindings => DormantBindingCount > 0;

    public EditorSourceChoice? SelectedBone { get; set; }
    public int RoleIndex
    {
        get => roleIndex;
        set
        {
            if (refreshingLocalization || roleIndex == value) return;
            roleIndex = value;
            roleEdited = true;
            RefreshPmxDefaults();
            Changed();
            Changed(nameof(IsFaceRole));
            Changed(nameof(IsEyeRole));
            Changed(nameof(ExistingMapping));
            Changed(nameof(IsMapped));
            Changed(nameof(ShowMapRoleHint));
            Changed(nameof(IsBodyOrHair));
            Changed(nameof(IsNotBodyOrHair));
            Changed(nameof(IsHairRole));
            Changed(nameof(IsMappedAndNotHair));
            foreach (var mode in dynamicModes)
                mode.NotifyRoleChanged();
            RefreshDynamicModePartitions();
            ValidateLive();
            Changed(nameof(HasCustomization));
        }
    }
    public int ModeIndex
    {
        get => modeIndex;
        set
        {
            if (refreshingLocalization) return;
            modeIndex = value;
            legacyModeEdited = value > 0;
            pendingLegacyDynamicSelection = value >= 5 && GetDynamicMode(value) is { } selectedDynamic
                ? (selectedDynamic.StyleId, selectedDynamic.Mode.ModeId)
                : null;
            Changed(nameof(FixedBasisSummary));
            RefreshPmxDefaults();
            ValidateLive();
            Changed();
            Changed(nameof(NeedsPrimary));
            Changed(nameof(NeedsSecondary));
            Changed(nameof(NeedsPipeline));
            Changed(nameof(IsFace));
            Changed(nameof(PrimaryLabel));
            Changed(nameof(SecondaryLabel));
            Changed(nameof(ExistingMapping));
            Changed(nameof(HasCustomization));
        }
    }
    public int PipelineIndex
    {
        get => pipelineIndex;
        set
        {
            if (refreshingLocalization) return;
            pipelineIndex = value;
            Changed(nameof(FixedBasisSummary));
            RefreshPmxDefaults();
            ValidateLive();
            Changed();
            Changed(nameof(NeedsSecondary));
            Changed(nameof(PrimaryLabel));
            Changed(nameof(SecondaryLabel));
        }
    }
    public EditorSourceChoice? PrimaryTexture { get => primaryTexture; set { primaryTexture = value; Changed(); } }
    public EditorSourceChoice? SecondaryTexture { get => secondaryTexture; set { secondaryTexture = value; Changed(); } }
    public decimal? FaceNormal { get => faceNormal; set { faceNormal = value; Changed(); Changed(nameof(HasCustomization)); } }
    public decimal? FaceShadow { get => faceShadow; set { faceShadow = value; Changed(); Changed(nameof(HasCustomization)); } }
    public decimal? EyeShadow { get => eyeShadow; set { eyeShadow = value; Changed(); Changed(nameof(HasCustomization)); } }
    public decimal? PmxSaturation { get => ReadPmx(PmxDefaults.Saturation); set => SetPmx(value, PmxDefaults.Saturation); }
    public decimal? PmxTransitionWidthScale { get => ReadPmx(PmxDefaults.TransitionWidthScale); set => SetPmx(value, PmxDefaults.TransitionWidthScale); }
    public decimal? PmxValueContrast { get => ReadPmx(PmxDefaults.ValueContrast); set => SetPmx(value, PmxDefaults.ValueContrast); }
    public decimal? PmxShadeGamma { get => ReadPmx(PmxDefaults.ShadeGamma); set => SetPmx(value, PmxDefaults.ShadeGamma); }
    public decimal? PmxHairHighlightStrength { get => ReadPmx(PmxDefaults.HairHighlightStrength); set => SetPmx(value, PmxDefaults.HairHighlightStrength); }
    public decimal? PmxHairHighlightWidth { get => ReadPmx(PmxDefaults.HairHighlightWidth); set => SetPmx(value, PmxDefaults.HairHighlightWidth); }
    public bool IsMapped => RoleIndex > 0;
    public bool IsFaceRole => RoleIndex == 2;
    public bool IsEyeRole => RoleIndex == 3;
    public bool HasActiveStylePlugin => styleCatalog.FindStyle(effectiveStyleId) is not null;
    public bool IsBodyOrHair => RoleIndex is 1 or 4;
    public bool IsNotBodyOrHair => IsMapped && !IsBodyOrHair;
    public bool IsHairRole => RoleIndex == 4;
    public bool IsMappedAndNotHair => IsMapped && IsBodyOrHair && !IsHairRole;
    public bool SupportsOutlineScaling { get; }
    public bool OutlineScalingUnavailable => !SupportsOutlineScaling;
    public decimal? OutlinePercent { get => outlinePercent; set { outlinePercent = value; Changed(); Changed(nameof(HasCustomization)); Changed(nameof(ExistingMapping)); } }
    public bool SupportsEmission => SupportsOutlineScaling;
    public decimal EmissionRMaximum => ResolveEmissionChannelMaximum(original?.EmissionColor?.X);
    public decimal EmissionGMaximum => ResolveEmissionChannelMaximum(original?.EmissionColor?.Y);
    public decimal EmissionBMaximum => ResolveEmissionChannelMaximum(original?.EmissionColor?.Z);
    public decimal EmissionUiMaximum
    {
        get
        {
            decimal uiMax = (decimal)D3D12MaterialBindingProfileRow.MaxUiEmissionComponent;
            if (original?.EmissionColor is not { } saved)
                return uiMax;
            if (SafeDecimal(saved.X) is { } x) uiMax = Math.Max(uiMax, x);
            if (SafeDecimal(saved.Y) is { } y) uiMax = Math.Max(uiMax, y);
            if (SafeDecimal(saved.Z) is { } z) uiMax = Math.Max(uiMax, z);
            return uiMax;
        }
    }
    private static decimal ResolveEmissionChannelMaximum(float? savedValue)
    {
        decimal uiMax = (decimal)D3D12MaterialBindingProfileRow.MaxUiEmissionComponent;
        return savedValue is { } value && SafeDecimal(value) is { } dec
            ? Math.Max(uiMax, dec)
            : uiMax;
    }
    private static decimal? SafeDecimal(float value)
    {
        try { return (decimal)value; }
        catch (OverflowException) { return null; }
    }

    private static decimal? ReadEmissionChannel(float value, out string? legacyText)
    {
        decimal? editable = SafeDecimal(value);
        // Overflow uses a separate read-only display, never an active empty numeric input.
        // Build still reads the untouched float from the original profile.
        legacyText = editable is null ? value.ToString("R", CultureInfo.InvariantCulture) : null;
        return editable;
    }

    public string? LegacyEmissionR => emissionREdited ? null : savedLegacyEmissionR;
    public string? LegacyEmissionG => emissionGEdited ? null : savedLegacyEmissionG;
    public string? LegacyEmissionB => emissionBEdited ? null : savedLegacyEmissionB;

    public bool EmissionEnabled
    {
        get => emissionEnabled;
        set
        {
            if (refreshingLocalization || emissionEnabled == value) return;
            emissionEnabled = value;
            emissionEnabledEdited = true;
            Changed();
            Changed(nameof(HasCustomization));
            Changed(nameof(ExistingMapping));
        }
    }
    public decimal? EmissionR
    {
        get => emissionR;
        set => SetEmissionChannel(ref emissionR, ref emissionREdited, value, nameof(LegacyEmissionR));
    }
    public decimal? EmissionG
    {
        get => emissionG;
        set => SetEmissionChannel(ref emissionG, ref emissionGEdited, value, nameof(LegacyEmissionG));
    }
    public decimal? EmissionB
    {
        get => emissionB;
        set => SetEmissionChannel(ref emissionB, ref emissionBEdited, value, nameof(LegacyEmissionB));
    }

    private void SetEmissionChannel(ref decimal? field, ref bool edited, decimal? value,
        string legacyProperty, [CallerMemberName] string property = "")
    {
        if (refreshingLocalization || field == value) return;
        bool firstEdit = !edited;
        field = value;
        edited = true;
        Changed(property);
        if (firstEdit) Changed(legacyProperty);
        Changed(nameof(HasCustomization));
    }

    public void ResetEmission()
    {
        emissionEnabled = false;
        emissionR = 0m;
        emissionG = 0m;
        emissionB = 0m;
        emissionEnabledEdited = true;
        emissionREdited = true;
        emissionGEdited = true;
        emissionBEdited = true;
        Changed(nameof(EmissionEnabled));
        Changed(nameof(EmissionR));
        Changed(nameof(EmissionG));
        Changed(nameof(EmissionB));
        Changed(nameof(LegacyEmissionR));
        Changed(nameof(LegacyEmissionG));
        Changed(nameof(LegacyEmissionB));
        Changed(nameof(HasCustomization));
        Changed(nameof(ExistingMapping));
    }

    private decimal? ReadPmx(float inherited, [CallerMemberName] string property = "") =>
        pmxOverrides.GetValueOrDefault(property, (decimal)inherited);

    private void SetPmx(decimal? value, float inherited, [CallerMemberName] string property = "")
    {
        if (refreshingLocalization || value == ReadPmx(inherited, property)) return;
        pmxEdited = true;
        if (value == (decimal)inherited) pmxOverrides.Remove(property);
        else pmxOverrides[property] = value;
        Changed(property);
        Changed(nameof(HasCustomization));
    }

    public void ResetPmxTreatment()
    {
        pmxEdited = true;
        pmxOverrides.Clear();
        NotifyPmxValues();
        Changed(nameof(HasCustomization));
    }

    private void NotifyPmxValues()
    {
        Changed(nameof(PmxSaturation));
        Changed(nameof(PmxTransitionWidthScale));
        Changed(nameof(PmxValueContrast));
        Changed(nameof(PmxShadeGamma));
        Changed(nameof(PmxHairHighlightStrength));
        Changed(nameof(PmxHairHighlightWidth));
    }

    private void RefreshPmxDefaults()
    {
        var next = NeutralTreatment;
        bool editable = false;
        if (IsBodyOrHair && styleCatalog.FindStyle(effectiveStyleId) is { } style)
        {
            var role = D3D12ViewRendererHost.ToContractRole((ViewCharacterMaterialRole)(RoleIndex - 1));
            var modes = ActivePmxModes().Where(id => id != "default").Select(id => FindMode(style, id))
                .Where(mode => mode is null || mode.AllowedRoles.Count == 0 || mode.AllowedRoles.Contains(role)).ToArray();
            bool dedicated = modes.Length != 0;
            bool replaces = modes.Any(mode => mode is { ReplacesOrdinaryPmxTreatment: true });
            editable = !replaces;
            // Keep dormant ordinary settings available for a later return from a dedicated mode.
            next = D3D12ViewRenderingStyles.ResolveDefaultViewRoleTreatment(style, role, dedicated && !replaces) ?? NeutralTreatment;
        }
        if (CanEditOrdinaryPmxTreatment != editable)
        { CanEditOrdinaryPmxTreatment = editable; Changed(nameof(CanEditOrdinaryPmxTreatment)); }
        if (PmxDefaults == next) return;
        PmxDefaults = next;
        Changed(nameof(PmxDefaults));
        NotifyPmxValues();
    }

    private IEnumerable<string> ActivePmxModes()
    {
        if (legacyModeEdited)
        {
            var (style, mode) = ModeIndex switch
            {
                2 => (SelectedPipelineEntry()?.StyleId, "face-sdf"),
                3 => (SelectedPipelineEntry()?.StyleId, "hair"),
                4 => ("endfield", "hair"),
                _ => (GetDynamicMode(ModeIndex)?.StyleId, GetDynamicMode(ModeIndex)?.Mode.ModeId)
            };
            if (style == effectiveStyleId && mode is not null) yield return mode;
            yield break;
        }
        foreach (var mode in dynamicModes)
            if (mode.IsEnabled) yield return mode.ModeId;
        foreach (var saved in original?.PluginBindings ?? [])
            if (saved.StyleId == effectiveStyleId && !dynamicModes.Any(mode => ModeMatches(mode.Mode, saved.ModeId)))
                yield return saved.ModeId;
    }

    internal void UpdateEffectiveStyle(string styleId)
    {
        if (string.Equals(effectiveStyleId, styleId, StringComparison.Ordinal))
            return;
        effectiveStyleId = styleId;
        bool pipelineChanged = false;
        if (SelectedPipelineEntry() is { Definition: null } && styleCatalog.FindStyle(styleId) is not null)
        {
            int activePipelineIndex = pipelineEntries.FindIndex(entry => string.Equals(entry.StyleId, styleId, StringComparison.Ordinal));
            if (activePipelineIndex >= 0 && pipelineIndex != activePipelineIndex)
            {
                pipelineIndex = activePipelineIndex;
                pipelineChanged = true;
            }
        }
        if (legacyModeEdited && modeIndex >= 5 && GetDynamicMode(modeIndex) is { } currentDynamic)
            pendingLegacyDynamicSelection = (currentDynamic.StyleId, currentDynamic.Mode.ModeId);
        RebuildLegacyDynamicModes();
        bool modeReset = false;
        if (pendingLegacyDynamicSelection is { } pending
            && string.Equals(pending.StyleId, effectiveStyleId, StringComparison.Ordinal))
        {
            int restoredIdx = legacyDynamicModes.FindIndex(entry =>
                string.Equals(entry.Mode.ModeId, pending.ModeId, StringComparison.Ordinal));
            if (restoredIdx >= 0)
            {
                int nextModeIndex = 5 + restoredIdx;
                modeReset = modeIndex != nextModeIndex || !legacyModeEdited;
                modeIndex = nextModeIndex;
                legacyModeEdited = true;
            }
            else if (modeIndex >= 5)
            {
                modeIndex = 0;
                legacyModeEdited = false;
                modeReset = true;
            }
        }
        else if (modeIndex >= 5)
        {
            modeIndex = 0;
            legacyModeEdited = false;
            modeReset = true;
        }
        Changed(nameof(FixedBasisSummary));
        RebuildDynamicModes();
        RefreshPmxDefaults();
        ValidateLive();
        if (pipelineChanged)
            Changed(nameof(PipelineIndex));
        if (modeReset)
            Changed(nameof(ModeIndex));
        Changed(nameof(ModeChoices));
        Changed(nameof(NeedsPrimary));
        Changed(nameof(NeedsSecondary));
        Changed(nameof(NeedsPipeline));
        Changed(nameof(IsFace));
        Changed(nameof(PrimaryLabel));
        Changed(nameof(SecondaryLabel));
        Changed(nameof(EffectiveStyleDisplayName));
        Changed(nameof(HasActiveStylePlugin));
        Changed(nameof(ExistingMapping));
        Changed(nameof(DynamicModesHeaderHint));
        Changed(nameof(NoDynamicModesNotice));
        Changed(nameof(HasDynamicModes));
        Changed(nameof(HasNoDynamicModes));
        Changed(nameof(ShowMapRoleHint));
        Changed(nameof(HasCustomization));
    }

    public bool NeedsPrimary => ModeIndex is >= 2 and <= 4 || (GetDynamicMode(ModeIndex) is { } extra && extra.Mode.TextureInputs.Count >= 1);
    public bool NeedsSecondary
    {
        get
        {
            if (ModeIndex == 3) return true;
            if (ModeIndex == 2)
            {
                var entry = SelectedPipelineEntry();
                var mode = FindMode(entry?.Definition, "face-sdf");
                if (mode is not null)
                    return mode.TextureInputs.Count >= 2;
                return original?.PluginBindings.Any(static b => string.Equals(b.ModeId, "face-sdf", StringComparison.Ordinal)
                    && (b.TextureSlots?.ContainsKey("secondary") ?? false)) == true;
            }
            return GetDynamicMode(ModeIndex) is { } extra && extra.Mode.TextureInputs.Count >= 2;
        }
    }
    public bool NeedsPipeline => ModeIndex is 2 or 3;
    public bool IsFace => ModeIndex == 2 || (GetDynamicMode(ModeIndex)?.Mode.SupportsBoneTracking == true);

    public string PrimaryLabel
    {
        get
        {
            if (GetDynamicMode(ModeIndex) is { } extra && extra.Mode.TextureInputs.Count >= 1)
                return ResolveLocalized(extra.Mode.TextureInputs[0].DisplayName, extra.Mode.TextureInputs[0].SlotKey);
            return Text(ModeIndex switch
            {
                2 => "FaceSDF 主图",
                3 => "头发高光图",
                4 => "径向头发图",
                _ => "主图"
            });
        }
    }

    public string SecondaryLabel
    {
        get
        {
            if (GetDynamicMode(ModeIndex) is { } extra && extra.Mode.TextureInputs.Count >= 2)
                return ResolveLocalized(extra.Mode.TextureInputs[1].DisplayName, extra.Mode.TextureInputs[1].SlotKey);
            return Text(ModeIndex switch
            {
                2 => "FaceSDF 副图",
                3 => "头发阴影图",
                _ => "副图"
            });
        }
    }

    public string ExistingMapping => BuildExistingMappingSummary();

    internal bool MatchesSearch(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        string trimmed = query.Trim();
        string indexText = LocalMaterialIndex.ToString(CultureInfo.InvariantCulture);
        if (indexText.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) return true;
        if (trimmed.StartsWith('#') && trimmed.Length > 1
            && indexText.Contains(trimmed[1..], StringComparison.OrdinalIgnoreCase))
            return true;
        if (Label.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) return true;
        if (Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.IsNullOrEmpty(EnglishName)
            && EnglishName.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private void RefreshLocalization()
    {
        refreshingLocalization = true;
        try
        {
            foreach (var mode in dynamicModes)
                mode.RefreshLocalization();
            Changed(null);
        }
        finally { refreshingLocalization = false; }
        Changed(nameof(RoleIndex)); Changed(nameof(ModeIndex)); Changed(nameof(PipelineIndex));
        ValidateLive();
    }

    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
    public override string ToString() => Label;
}
