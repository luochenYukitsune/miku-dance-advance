// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public sealed partial class EditorMaterialPropertiesItem
{
    private (string StyleId, string ModeId) FixedBasisTarget => GetDynamicMode(ModeIndex) is { } extra
        ? (extra.StyleId, extra.Mode.ModeId)
        : (ModeIndex == 2 ? SelectedPipelineEntry()?.StyleId ?? effectiveStyleId : effectiveStyleId, "face-sdf");

    private EditorStyleModeItem? FindModeCard(string styleId, string modeId) =>
        editedModes.GetValueOrDefault((styleId, modeId)) ?? dynamicModes.FirstOrDefault(mode =>
            mode.StyleId == styleId && ModeMatches(mode.Mode, modeId));

    private StyleBoneAxisBinding FixedBasisFor(string styleId, string modeId)
    {
        if (FindModeCard(styleId, modeId) is { } card) return card.FixedWorldBasis;
        if (sampledBases.TryGetValue((styleId, modeId), out var basis)) return basis;
        var saved = original?.PluginBindings.FirstOrDefault(binding => binding.StyleId == styleId && binding.ModeId == modeId)?.BoneBinding;
        return new(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: saved?.FixedWorldForward ?? Vector3.UnitZ,
            FixedWorldRight: saved?.FixedWorldRight ?? Vector3.UnitX);
    }

    public string FixedBasisSummary
    {
        get
        {
            var (style, mode) = FixedBasisTarget;
            var basis = FixedBasisFor(style, mode);
            var forward = basis.FixedWorldForward!.Value;
            var right = basis.FixedWorldRight!.Value;
            return Format("固定世界方向  前 ({0:0.###}, {1:0.###}, {2:0.###})  右 ({3:0.###}, {4:0.###}, {5:0.###})",
                forward.X, forward.Y, forward.Z, right.X, right.Y, right.Z);
        }
    }

    public void SetFixedBasis(Vector3 forward, Vector3 right)
    {
        if (!float.IsFinite(forward.LengthSquared()) || !float.IsFinite(right.LengthSquared()) || forward.LengthSquared() < 1e-8f || right.LengthSquared() < 1e-8f)
            throw Error("所选骨骼的朝向无效。");
        var target = FixedBasisTarget;
        if (FindModeCard(target.StyleId, target.ModeId) is { } card)
        {
            card.BoneTrackingModeIndex = 0;
            card.SetFixedBasis(forward, right);
        }
        else
        {
            // The legacy picker can target a style whose mode card has never been opened.
            sampledBases[target] = new(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.Normalize(forward),
                FixedWorldRight: Vector3.Normalize(right));
        }
        Changed(nameof(FixedBasisSummary)); Changed(nameof(HasCustomization));
    }

    private void RebuildLegacyDynamicModes()
    {
        legacyDynamicModes.Clear();
        if (!string.IsNullOrWhiteSpace(effectiveStyleId) && styleCatalog.FindStyle(effectiveStyleId) is { } activeStyle)
        {
            foreach (var mode in activeStyle.MaterialModes)
            {
                if (IsCoveredByBuiltInModeRows(activeStyle.StyleId, mode.ModeId))
                    continue;
                if (mode.TextureInputs.Skip(2).Any(static input => input.Required))
                    continue;
                legacyDynamicModes.Add(new(activeStyle.StyleId, activeStyle, mode));
            }
        }
    }

    private void RebuildDynamicModes()
    {
        rebuildingDynamicModes = true;
        try
        {
            dynamicModes.Clear();
            var activeStyle = styleCatalog.FindStyle(effectiveStyleId);
            if (activeStyle is not null)
            {
                foreach (var mode in activeStyle.MaterialModes)
                {
                    if (string.Equals(mode.ModeId, "default", StringComparison.Ordinal)
                        && mode.Parameters.Count == 0
                        && mode.TextureInputs.Count == 0
                        && !mode.SupportsBoneTracking)
                        continue;

                    var key = (activeStyle.StyleId, mode.ModeId);
                    if (!editedModes.TryGetValue(key, out var card))
                    {
                        card = new EditorStyleModeItem(activeStyle, mode, Textures, Bones, FindPreviousBinding(activeStyle.StyleId, mode),
                            () => IsMapped ? D3D12ViewRendererHost.ToContractRole((ViewCharacterMaterialRole)(RoleIndex - 1)) : null,
                            () => OnDynamicModeChanged(card!));
                        if (sampledBases.Remove(key, out var basis))
                        {
                            card.BoneTrackingModeIndex = 0;
                            card.SetFixedBasis(basis.FixedWorldForward!.Value, basis.FixedWorldRight!.Value);
                            editedModes[key] = card;
                        }
                    }
                    dynamicModes.Add(card);
                }
            }
        }
        finally
        {
            rebuildingDynamicModes = false;
        }
        RefreshDynamicModePartitions();
    }

    private void RefreshDynamicModePartitions()
    {
        var nextVisible = dynamicModes
            .Where(static m => m.IsEnabled || m.IsRoleAllowed)
            .OrderByDescending(static m => m.IsEnabled)
            .ToArray();
        var nextIncompatible = dynamicModes
            .Where(static m => !m.IsEnabled && !m.IsRoleAllowed)
            .ToArray();

        if (!visibleDynamicModes.SequenceEqual(nextVisible))
        {
            visibleDynamicModes.Clear();
            foreach (var item in nextVisible)
                visibleDynamicModes.Add(item);
            Changed(nameof(HasVisibleDynamicModes));
        }

        if (!incompatibleDynamicModes.SequenceEqual(nextIncompatible))
        {
            incompatibleDynamicModes.Clear();
            foreach (var item in nextIncompatible)
                incompatibleDynamicModes.Add(item);
            Changed(nameof(HasIncompatibleDynamicModes));
            Changed(nameof(IncompatibleDynamicModesHeader));
        }
    }

    private bool TryGetEditedMode(StyleMaterialBindingData binding, out EditorStyleModeItem? mode)
    {
        if (editedModes.TryGetValue((binding.StyleId, binding.ModeId), out mode)) return true;
        mode = editedModes.Values.FirstOrDefault(item => item.StyleId == binding.StyleId && ModeMatches(item.Mode, binding.ModeId));
        return mode is not null;
    }

    private void OnDynamicModeChanged(EditorStyleModeItem mode)
    {
        if (rebuildingDynamicModes) return;
        pendingLegacyDynamicSelection = null;
        editedModes[(mode.StyleId, mode.ModeId)] = mode;
        if (mode.SupportsBoneTracking && FixedBasisTarget == (mode.StyleId, mode.ModeId)) Changed(nameof(FixedBasisSummary));
        RefreshPmxDefaults();
        RefreshDynamicModePartitions();
        ValidateLive();
        Changed(nameof(ExistingMapping));
        Changed(nameof(HasCustomization));
    }

    private void ValidateLive()
    {
        string nextMessage = "";
        if (legacyModeEdited && ModeIndex == 4 && styleCatalog.FindStyle("endfield") is null)
        {
            nextMessage = Format("Mda.Text.ModelProps.ValidationFailedBanner",
                Format("Mda.Text.ModelProps.PluginStyleUnavailableError", "endfield"));
        }
        else if (legacyModeEdited && ModeIndex is 2 or 3 && SelectedPipelineEntry() is { Definition: null } missingEntry)
        {
            nextMessage = Format("Mda.Text.ModelProps.ValidationFailedBanner",
                Format("Mda.Text.ModelProps.PluginStyleUnavailableError", missingEntry.StyleId));
        }
        else if (IsMapped && styleCatalog.FindStyle(effectiveStyleId) is { } activeStyle && (!legacyModeEdited || ModeIndex == 0))
        {
            var contractRole = D3D12ViewRendererHost.ToContractRole((ViewCharacterMaterialRole)(RoleIndex - 1));
            var enabledDrafts = dynamicModes
                .Where(static m => m.IsEnabled)
                .Select(m => m.BuildBindingData(Label, static ordinal => ordinal, strictValidation: false))
                .ToArray();
            if (enabledDrafts.Length > 0)
            {
                var validation = activeStyle.ValidateMaterial(new StyleMaterialValidationContext(
                    objectId,
                    LocalMaterialIndex,
                    rawMaterialName,
                    contractRole,
                    enabledDrafts,
                    textureDimensions.Count,
                    textureDimensions));
                if (!validation.IsValid)
                {
                    string? rawError = validation.LocalizedError?.Resolve(CurrentLanguage) ?? validation.ErrorMessage;
                    if (!string.IsNullOrWhiteSpace(rawError))
                        nextMessage = Format("Mda.Text.ModelProps.ValidationFailedBanner", rawError);
                }
            }
        }
        if (!string.Equals(styleValidationMessage, nextMessage, StringComparison.Ordinal))
        {
            styleValidationMessage = nextMessage;
            Changed(nameof(StyleValidationMessage));
            Changed(nameof(HasStyleValidationMessage));
            Changed(nameof(ValidationMessage));
            Changed(nameof(HasValidationMessage));
        }
    }
}
