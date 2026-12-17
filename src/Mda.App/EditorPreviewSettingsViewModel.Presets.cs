// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using Yukiori.Core;
using Yukiori.ViewOutput;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public sealed partial class EditorPreviewSettingsViewModel
{
    // Presets & Export Sync Labels
    public string PresetsLabel => Text("Mda.Text.Preview.PresetsLabel");
    public string PresetPerformanceLabel => Text("Mda.Text.Preview.Preset.Performance");
    public string PresetBalancedLabel => Text("Mda.Text.Preview.Preset.Balanced");
    public string PresetHighLabel => Text("Mda.Text.Preview.Preset.High");
    public string PresetUltraRayTracedLabel => Text("Mda.Text.Preview.Preset.UltraRayTraced");
    public string PresetPerformanceDesc => Text("Mda.Text.Preview.Preset.PerformanceDesc");
    public string PresetBalancedDesc => Text("Mda.Text.Preview.Preset.BalancedDesc");
    public string PresetHighDesc => Text("Mda.Text.Preview.Preset.HighDesc");
    public string PresetUltraRayTracedDesc => Text("Mda.Text.Preview.Preset.UltraRayTracedDesc");
    public string CustomPresetLabel => Text("Mda.Text.Preview.CustomPresetLabel");
    public string CustomPresetPlaceholder => Text("Mda.Text.Preview.CustomPresetPlaceholder");
    public string CustomPresetNameWatermark => Text("Mda.Text.Preview.CustomPresetNameWatermark");
    public string CustomPresetSaveNewLabel => Text("Mda.Text.Preview.CustomPresetSaveNew");
    public string CustomPresetOverwriteLabel => Text("Mda.Text.Preview.CustomPresetOverwrite");
    public string CustomPresetRenameLabel => Text("Mda.Text.Preview.CustomPresetRename");
    public string CustomPresetDeleteLabel => Text("Mda.Text.Preview.CustomPresetDelete");
    public string CopyToExportLabel => Text("Mda.Text.Preview.CopyToExport");
    public string LoadFromExportLabel => Text("Mda.Text.Preview.LoadFromExport");
    public string OverviewTitle => Text("Mda.Text.Preview.OverviewTitle");
    public string ActivePresetLabel => Text("Mda.Text.Preview.ActivePresetLabel");
    public string BuiltInPresetsTitle => Text("Mda.Text.Preview.BuiltInPresetsTitle");
    public string ApplyPresetActionLabel => Text("Mda.Text.Preview.ApplyPresetAction");

    public ObservableCollection<EditorPreviewCustomPreset> CustomPresets => customPresets;
    public int CustomPresetIndex
    {
        get => customPresetIndex;
        set
        {
            if (refreshingLocalization || customPresetIndex == value) return;
            customPresetIndex = value;
            Changed(nameof(CustomPresetIndex));
            Changed(nameof(HasSelectedCustomPreset));
            Changed(nameof(CanOverwriteCustomPreset));
            Changed(nameof(CanRenameCustomPreset));
            Changed(nameof(CanDeleteCustomPreset));
            if (!suppressCustomPresetLoad && value >= 0 && value < customPresets.Count)
            {
                var chosen = customPresets[value];
                CustomPresetName = chosen.Name;
                pendingUltraGiFallback = false;
                pendingDlssMigration = null;
                LoadFromOptions(chosen.Quality, resetCustomSelection: false);
                ClearStatusAndValidation();
                NotifyAllChanged();
            }
        }
    }
    public string CustomPresetName
    {
        get => customPresetName;
        set
        {
            if (refreshingLocalization || customPresetName == value) return;
            customPresetName = value ?? "";
            Changed(nameof(CustomPresetName));
            Changed(nameof(CanSaveCustomPreset));
            Changed(nameof(CanRenameCustomPreset));
        }
    }
    public bool HasSelectedCustomPreset => customPresetIndex >= 0 && customPresetIndex < customPresets.Count;
    public bool CanSaveCustomPreset => IsModernEngine && !string.IsNullOrWhiteSpace(customPresetName);
    public bool CanOverwriteCustomPreset => IsModernEngine && HasSelectedCustomPreset;
    public bool CanRenameCustomPreset => IsModernEngine && HasSelectedCustomPreset && !string.IsNullOrWhiteSpace(customPresetName);
    public bool CanDeleteCustomPreset => IsModernEngine && HasSelectedCustomPreset;
    public bool CanCopyToExport => IsModernEngine && copyToExportQuality is not null;
    public bool CanLoadFromExport => IsModernEngine && getExportQuality is not null;

    public bool IsPerformancePresetActive => TryGetMatchedBuiltIn(out var kind) && kind == BuiltInPreviewPresetKind.Performance;
    public bool IsBalancedPresetActive => TryGetMatchedBuiltIn(out var kind) && kind == BuiltInPreviewPresetKind.Balanced;
    public bool IsHighPresetActive => TryGetMatchedBuiltIn(out var kind) && kind == BuiltInPreviewPresetKind.High;
    public bool IsUltraRayTracedPresetActive => TryGetMatchedBuiltIn(out var kind) && kind == BuiltInPreviewPresetKind.UltraRayTraced;

    public string ActivePresetSummary
    {
        get
        {
            if (TryGetMatchedBuiltIn(out var kind))
            {
                return kind switch
                {
                    BuiltInPreviewPresetKind.Performance => PresetPerformanceLabel,
                    BuiltInPreviewPresetKind.Balanced => PresetBalancedLabel,
                    BuiltInPreviewPresetKind.High => PresetHighLabel,
                    BuiltInPreviewPresetKind.UltraRayTraced => PresetUltraRayTracedLabel,
                    _ => Text("Mda.Text.Preview.Preset.CustomActive")
                };
            }
            if (HasSelectedCustomPreset && TryBuildDraft(out var draft, validateCompatibility: false) && draft is not null
                && ViewQualityPresets.AreEquivalent(draft, customPresets[customPresetIndex].Quality))
                return customPresets[customPresetIndex].Name;
            return Text("Mda.Text.Preview.Preset.CustomActive");
        }
    }

    public string OverviewConfigurationSummary
    {
        get
        {
            string pipeline = PipelineModeChoices[Math.Clamp(pipelineModeIndex, 0, PipelineModeChoices.Count - 1)];
            if (IsPathTracing)
            {
                string ptStyle = PtShadingModeChoices[Math.Clamp(ptShadingModeIndex, 0, PtShadingModeChoices.Count - 1)];
                string ptDenoise = PtDenoiserChoices[Math.Clamp(ptDenoiserIndex, 0, PtDenoiserChoices.Count - 1)];
                string ptBounces = Format("Mda.Text.Preview.OverviewPtBounces", ptMaxBounces ?? 4);
                return $"{pipeline} · {ptStyle} · {ptSamplesPerFrame ?? 1} SPP · {ptBounces} · {ptDenoise}";
            }
            string aa = CurrentTemporalMode != ViewTemporalUpscalingMode.Off
                ? TemporalModes[Math.Clamp(temporalIndex, 0, TemporalModes.Count - 1)]
                : IsFsr1
                    ? "FSR 1"
                    : CurrentAntialiasing == FrameAntialiasing.Smaa1X
                        ? $"SMAA ({SmaaQualities[Math.Clamp(smaaIndex, 0, SmaaQualities.Count - 1)]})"
                        : AntialiasingModes[Math.Clamp(antialiasingIndex, 0, AntialiasingModes.Count - 1)];
            string ssaa = SpatialSamples[Math.Clamp(spatialIndex, 0, SpatialSamples.Count - 1)];
            string shadow = ShadowResolutions[Math.Clamp(shadowResolutionIndex, 0, ShadowResolutions.Length - 1)] is int r && r > 0
                ? $"{r}×{r} ({ShadowFilterChoices[Math.Clamp(shadowFilterIndex, 0, ShadowFilterChoices.Count - 1)]})"
                : Text("Mda.Text.Context.OptionOff");
            string gi = GiModes[Math.Clamp(giIndex, 0, GiModes.Count - 1)];
            string ssao = SsaoEnabled ? $"SSAO {ssaoStrength ?? 0.4m:0.##}" : $"SSAO {Text("Mda.Text.Context.OptionOff")}";
            string diff = DiffusionEnabled ? Text("Mda.Text.1251a1baefb5") : Text("Mda.Text.Context.OptionOff");
            if (IsModernV2)
            {
                string tm = V2ToneMappingChoices[Math.Clamp(v2ToneMappingIndex, 0, V2ToneMappingChoices.Count - 1)];
                return $"{pipeline} ({tm}) · {aa} · SSAA {ssaa} · {RenderScaleLabel} {(renderScale ?? 1m):0.##}× · {ShadowResolutionLabel} {shadow} · {ssao} · GI {gi} · {DiffusionLabel} {diff}";
            }
            return $"{pipeline} · {aa} · SSAA {ssaa} · {RenderScaleLabel} {(renderScale ?? 1m):0.##}× · {ShadowResolutionLabel} {shadow} · {ssao} · GI {gi} · {DiffusionLabel} {diff}";
        }
    }

    private bool TryGetMatchedBuiltIn(out BuiltInPreviewPresetKind kind)
    {
        kind = default;
        return TryBuildDraft(out var draft, validateCompatibility: false) && draft is not null
            && ViewQualityPresets.TryMatchBuiltIn(draft, out kind);
    }

    public void ApplyBuiltInPreset(BuiltInPreviewPresetKind kind)
    {
        if (IsClassicEngine) return;
        pendingDlssMigration = null;
        ClearStatusAndValidation();
        if (kind == BuiltInPreviewPresetKind.UltraRayTraced)
        {
            bool hwAvailable = isProbingCapabilities || capabilities.Gi?.HardwareAvailable == true;
            bool swAvailable = isProbingCapabilities || capabilities.Gi?.SoftwareAvailable == true;
            pendingUltraGiFallback = isProbingCapabilities;
            var preset = ViewQualityPresets.Create(kind, hwAvailable, swAvailable);
            LoadFromOptions(preset, resetCustomSelection: true);
            NotifyAllChanged();
            if (!isProbingCapabilities)
            {
                if (!hwAvailable && swAvailable)
                    SetStatus("Mda.Text.Preview.Preset.UltraFallbackNotice");
                else if (!hwAvailable && !swAvailable)
                    SetStatus("Mda.Text.Preview.Preset.UltraUnavailableNotice");
            }
            return;
        }
        pendingUltraGiFallback = false;
        LoadFromOptions(ViewQualityPresets.Create(kind), resetCustomSelection: true);
        NotifyAllChanged();
    }

    public bool SaveNewCustomPreset()
    {
        if (IsClassicEngine) return false;
        if (!TryCreate(out var quality) || quality is null) return false;
        try
        {
            string name = EditorPreferences.ValidateCustomPresetName(customPresetName);
            EditorPreviewCustomPreset created = persistCustomPresets
                ? EditorPreferences.SaveCustomPreviewPreset(name, quality, existingId: null, path: customPresetsPath)
                : new("custom-" + Guid.NewGuid().ToString("N"), name, quality);
            bool prevRefreshing = refreshingLocalization;
            refreshingLocalization = true;
            suppressCustomPresetLoad = true;
            try
            {
                customPresets.Add(created);
                customPresetIndex = customPresets.Count - 1;
                customPresetName = created.Name;
            }
            finally { suppressCustomPresetLoad = false; refreshingLocalization = prevRefreshing; }
            SetValidationMessage("");
            SetStatus("Mda.Text.Preview.CustomPresetSaved", created.Name);
            NotifyAllChanged();
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            validationError = error;
            Changed(nameof(ValidationMessage));
            Changed(nameof(HasValidationMessage));
            return false;
        }
    }

    public bool OverwriteSelectedCustomPreset()
    {
        if (IsClassicEngine || !HasSelectedCustomPreset) return false;
        if (!TryCreate(out var quality) || quality is null) return false;
        try
        {
            var existing = customPresets[customPresetIndex];
            EditorPreviewCustomPreset updated = persistCustomPresets
                ? EditorPreferences.SaveCustomPreviewPreset(existing.Name, quality, existing.Id, customPresetsPath)
                : existing with { Quality = quality };
            bool prevRefreshing = refreshingLocalization;
            refreshingLocalization = true;
            suppressCustomPresetLoad = true;
            try
            {
                customPresets[customPresetIndex] = updated;
            }
            finally { suppressCustomPresetLoad = false; refreshingLocalization = prevRefreshing; }
            SetValidationMessage("");
            SetStatus("Mda.Text.Preview.CustomPresetOverwritten", updated.Name);
            NotifyAllChanged();
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
        {
            validationError = error;
            Changed(nameof(ValidationMessage));
            Changed(nameof(HasValidationMessage));
            return false;
        }
    }

    public bool RenameSelectedCustomPreset()
    {
        if (IsClassicEngine || !HasSelectedCustomPreset) return false;
        try
        {
            string newName = EditorPreferences.ValidateCustomPresetName(customPresetName);
            var existing = customPresets[customPresetIndex];
            if (persistCustomPresets)
                _ = EditorPreferences.RenameCustomPreviewPreset(existing.Id, newName, customPresetsPath);
            bool prevRefreshing = refreshingLocalization;
            refreshingLocalization = true;
            suppressCustomPresetLoad = true;
            try
            {
                customPresets[customPresetIndex] = existing with { Name = newName };
                customPresetName = newName;
            }
            finally { suppressCustomPresetLoad = false; refreshingLocalization = prevRefreshing; }
            SetValidationMessage("");
            SetStatus("Mda.Text.Preview.CustomPresetRenamed", newName);
            NotifyAllChanged();
            return true;
        }
        catch (Exception error) when (error is ArgumentException or KeyNotFoundException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            validationError = error;
            Changed(nameof(ValidationMessage));
            Changed(nameof(HasValidationMessage));
            return false;
        }
    }

    public bool DeleteSelectedCustomPreset()
    {
        if (IsClassicEngine || !HasSelectedCustomPreset) return false;
        try
        {
            int index = customPresetIndex;
            var existing = customPresets[index];
            if (persistCustomPresets)
                _ = EditorPreferences.DeleteCustomPreviewPreset(existing.Id, customPresetsPath);
            bool prevRefreshing = refreshingLocalization;
            refreshingLocalization = true;
            suppressCustomPresetLoad = true;
            try
            {
                customPresets.RemoveAt(index);
                customPresetIndex = -1;
            }
            finally { suppressCustomPresetLoad = false; refreshingLocalization = prevRefreshing; }
            SetValidationMessage("");
            SetStatus("Mda.Text.Preview.CustomPresetDeleted", existing.Name);
            NotifyAllChanged();
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            validationError = error;
            Changed(nameof(ValidationMessage));
            Changed(nameof(HasValidationMessage));
            return false;
        }
    }

    public bool CopyToExport()
    {
        if (!CanCopyToExport || copyToExportQuality is null) return false;
        if (!TryCreate(out var quality) || quality is null) return false;
        try
        {
            copyToExportQuality(quality);
            SetValidationMessage("");
            SetStatus("Mda.Text.Preview.CopiedToExport");
            return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            validationError = error;
            Changed(nameof(ValidationMessage));
            Changed(nameof(HasValidationMessage));
            return false;
        }
    }

    public bool LoadFromExport()
    {
        if (!CanLoadFromExport || getExportQuality is null) return false;
        var exportQuality = getExportQuality();
        if (exportQuality is null)
        {
            SetValidationMessage("Mda.Text.Preview.ExportLoadUnavailable");
            return false;
        }
        pendingUltraGiFallback = false;
        pendingDlssMigration = null;
        LoadFromOptions(exportQuality, resetCustomSelection: true);
        SetValidationMessage("");
        SetStatus("Mda.Text.Preview.LoadedFromExport");
        NotifyAllChanged();
        return true;
    }
}
