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
    public D3D12MaterialBindingProfileOutline? BuildOutline()
    {
        if (OutlinePercent is null or < 0 or > 400) throw Error("Mda.Text.OutlineScale.Invalid");
        if (!SupportsOutlineScaling && OutlinePercent != 100) throw Error("Mda.Text.OutlineScale.ModernOnly");
        return OutlinePercent == 100 ? null : new(LocalMaterialIndex, (float)(OutlinePercent.Value / 100m));
    }

    public D3D12MaterialBindingProfileRow? Build()
    {
        if (legacyModeEdited && ModeIndex == 4 && styleCatalog.FindStyle("endfield") is null)
            throw Error("Mda.Text.ModelProps.PluginStyleUnavailableError", "endfield");
        Vector3? nextEmission = null;
        if (!emissionEnabledEdited && !emissionREdited && !emissionGEdited && !emissionBEdited && original?.EmissionColor is { } preservedEmission)
        {
            nextEmission = preservedEmission;
        }
        else if (EmissionEnabled)
        {
            if (!SupportsEmission) throw Error("Mda.Text.OutlineScale.ModernOnly");
            Vector3? saved = original?.EmissionColor;
            float ResolveChannel(bool edited, decimal? value, float? origValue, string labelKey)
            {
                if (!edited && origValue is { } preserved)
                    return preserved;
                if (origValue is { } orig && SafeDecimal(orig) is { } origDec && value == origDec)
                    return orig;
                float parsed = EditorModelPropertiesViewModel.Number(value, labelKey);
                float maxComponent = D3D12MaterialBindingProfileRow.MaxUiEmissionComponent;
                if (parsed < 0f || parsed > maxComponent)
                    throw Error("Mda.Text.ModelProps.EmissionInvalid");
                return parsed;
            }
            float r = ResolveChannel(emissionREdited, EmissionR, saved?.X, "Mda.Text.ModelProps.EmissionRed");
            float g = ResolveChannel(emissionGEdited, EmissionG, saved?.Y, "Mda.Text.ModelProps.EmissionGreen");
            float b = ResolveChannel(emissionBEdited, EmissionB, saved?.Z, "Mda.Text.ModelProps.EmissionBlue");
            nextEmission = new Vector3(r, g, b);
        }
        if (RoleIndex == 0)
        {
            if (legacyModeEdited && ModeIndex > 1)
                throw Error("{0}：请选择有效材质角色与数据类型。", Label);
            if (original is { ExplicitRole: false } preserved
                && (preserved.PluginBindings.Count > 0 || preserved.ViewPmxMaterialTreatment is not null))
            {
                var preservedRow = preserved with { EmissionColor = nextEmission };
                preservedRow.Validate();
                return preservedRow == original ? original : preservedRow;
            }
            if (nextEmission is null)
                return null;
            var emissionOnlyRow = D3D12MaterialBindingProfileRow.Create(
                LocalMaterialIndex,
                ViewCharacterMaterialRole.Body,
                explicitRole: false,
                emissionColor: nextEmission);
            emissionOnlyRow.Validate();
            return emissionOnlyRow == original ? original : emissionOnlyRow;
        }
        int maxMode = 4 + legacyDynamicModes.Count;
        if (RoleIndex is < 1 or > 4 || ModeIndex < 0 || ModeIndex > maxMode)
            throw Error("{0}：请选择有效材质角色与数据类型。", Label);
        var role = (ViewCharacterMaterialRole)(RoleIndex - 1);

        var nextGuards = new Dictionary<int, D3D12MaterialBindingProfileTexture>();
        int CaptureSlot(EditorSourceChoice? choice, string slotLabel)
        {
            if (choice is not { Index: >= 0 })
                throw Error("{0}：请选择{1}。", Label, EditorLocalization.Label(slotLabel));
            return CaptureOrdinal(choice.Index);
        }
        int CaptureOrdinal(int ordinal)
        {
            var texture = layout.CaptureTexture(ordinal);
            nextGuards[texture.SourceSceneTextureOrdinal] = texture;
            return texture.SourceSceneTextureOrdinal;
        }

        IReadOnlyList<StyleMaterialBindingData> nextBindings;
        IReadOnlyList<D3D12MaterialBindingProfileTexture> resultGuards;
        ViewPmxMaterialTreatment? nextTreatment = BuildPmxTreatment(role);

        if (legacyModeEdited)
        {
            if (ModeIndex == 1)
            {
                nextBindings = [];
                resultGuards = [];
            }
            else
            {
                var binding = ModeIndex switch
                {
                    2 => BuildFaceSdfBinding(CaptureSlot),
                    3 => BuildHighlightShadowHairBinding(CaptureSlot),
                    4 => BuildEndfieldRadialHairBinding(CaptureSlot),
                    _ => BuildDynamicModeBinding(GetDynamicMode(ModeIndex)!, CaptureSlot, CaptureOrdinal)
                };
                nextBindings = [binding];
                resultGuards = nextGuards.Values.ToArray();
            }
        }
        else if (editedModes.Count == 0 && sampledBases.Count == 0)
        {
            nextBindings = original?.PluginBindings ?? [];
            resultGuards = original?.TextureGuards ?? [];
        }
        else
        {
            var combined = new List<StyleMaterialBindingData>();
            var replaced = new HashSet<EditorStyleModeItem>();
            foreach (var saved in original?.PluginBindings ?? [])
            {
                if (TryGetEditedMode(saved, out var mode))
                {
                    if (replaced.Add(mode!) && mode!.IsEnabled)
                        combined.Add(mode.BuildBindingData(Label, CaptureOrdinal, strictValidation: true));
                    continue;
                }
                var binding = sampledBases.TryGetValue((saved.StyleId, saved.ModeId), out var basis)
                    ? saved with { BoneBinding = basis } : saved;
                combined.Add(binding);
                if (binding.TextureSlots is not null)
                    foreach (int ordinal in binding.TextureSlots.Values)
                        if (ordinal >= 0) CaptureOrdinal(ordinal);
            }
            foreach (var mode in editedModes.Values)
                if (!replaced.Contains(mode) && mode.IsEnabled)
                    combined.Add(mode.BuildBindingData(Label, CaptureOrdinal, strictValidation: true));
            nextBindings = combined;
            resultGuards = nextGuards.Values.ToArray();
        }

        var row = D3D12MaterialBindingProfileRow.Create(
            LocalMaterialIndex,
            role,
            EditorModelPropertiesViewModel.Number(FaceNormal, "面部法线明暗"),
            EditorModelPropertiesViewModel.Number(FaceShadow, "面部投影强度"),
            EditorModelPropertiesViewModel.Number(EyeShadow, "眼睛投影强度"),
            pmxMaterialTreatment: nextTreatment,
            pluginBindings: nextBindings,
            textureGuards: resultGuards,
            explicitRole: roleEdited || original?.ExplicitRole != false,
            emissionColor: nextEmission);

        row.Validate();
        return row == original ? original : row;
    }

    private ViewPmxMaterialTreatment? BuildPmxTreatment(ViewCharacterMaterialRole role)
    {
        if (role is not (ViewCharacterMaterialRole.Body or ViewCharacterMaterialRole.Hair) || pmxOverrides.Count == 0)
            return null;
        if (!pmxEdited && original?.ViewPmxMaterialTreatment is { } saved && original.ViewRole == role)
            return saved;

        float sat = EditorModelPropertiesViewModel.Number(PmxSaturation, Text("Mda.Text.ModelProps.PmxTreatmentSaturation"));
        float transition = EditorModelPropertiesViewModel.Number(PmxTransitionWidthScale, Text("Mda.Text.ModelProps.PmxTreatmentTransition"));
        float contrast = EditorModelPropertiesViewModel.Number(PmxValueContrast, Text("Mda.Text.ModelProps.PmxTreatmentContrast"));
        float gamma = EditorModelPropertiesViewModel.Number(PmxShadeGamma, Text("Mda.Text.ModelProps.PmxTreatmentGamma"));
        float hairStrength = role == ViewCharacterMaterialRole.Hair
            ? EditorModelPropertiesViewModel.Number(PmxHairHighlightStrength, Text("Mda.Text.ModelProps.PmxTreatmentHairStrength"))
            : 0f;
        float hairWidth = EditorModelPropertiesViewModel.Number(PmxHairHighlightWidth, Text("Mda.Text.ModelProps.PmxTreatmentHairWidth"));

        var candidate = new ViewPmxMaterialTreatment(sat, transition, contrast, gamma, hairStrength, hairWidth);
        candidate.Validate();
        return candidate;
    }

    private StyleMaterialBindingData BuildFaceSdfBinding(Func<EditorSourceChoice?, string, int> captureSlot)
    {
        var entry = SelectedPipelineEntry() ?? throw Error("请选择专用数据的画风。");
        var style = entry.Definition ?? throw Error("Mda.Text.ModelProps.PluginStyleUnavailableError", entry.StyleId);
        var mode = FindMode(style, "face-sdf") ?? throw Error("Mda.Text.ModelProps.StyleNoFaceSdfError", ResolvePipelineChoiceLabel(entry));
        var slots = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["primary"] = captureSlot(PrimaryTexture, "FaceSDF 主图")
        };
        if (mode.TextureInputs.Count >= 2)
            slots["secondary"] = captureSlot(SecondaryTexture, "FaceSDF 副图");

        var boneBinding = FixedBasisFor(style.StyleId, mode.ModeId);
        var previous = FindModeCard(style.StyleId, mode.ModeId)?.BuildBindingData(Label, static ordinal => ordinal, strictValidation: false)
            ?? FindPreviousBinding(style.StyleId, mode);
        return BuildBindingFromDescriptor(style, mode, slots, boneBinding, previous);
    }

    private StyleMaterialBindingData BuildHighlightShadowHairBinding(Func<EditorSourceChoice?, string, int> captureSlot)
    {
        var entry = SelectedPipelineEntry() ?? throw Error("请选择专用数据的画风。");
        var style = entry.Definition ?? throw Error("Mda.Text.ModelProps.PluginStyleUnavailableError", entry.StyleId);
        var mode = FindMode(style, "hair");
        bool hasHighlightShadow = mode is not null
            && mode.TextureInputs.Any(slot => string.Equals(slot.SlotKey, "highlight", StringComparison.Ordinal))
            && mode.TextureInputs.Any(slot => string.Equals(slot.SlotKey, "shadow", StringComparison.Ordinal));
        if (!hasHighlightShadow || mode is null)
            throw Error("Mda.Text.ModelProps.HighlightShadowHairStyleError");

        var slots = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["highlight"] = captureSlot(PrimaryTexture, "头发高光图"),
            ["shadow"] = captureSlot(SecondaryTexture, "头发阴影图")
        };
        return BuildBindingFromDescriptor(style, mode, slots, null, FindPreviousBinding(style.StyleId, mode));
    }

    private StyleMaterialBindingData BuildEndfieldRadialHairBinding(Func<EditorSourceChoice?, string, int> captureSlot)
    {
        var style = styleCatalog.FindStyle("endfield") ?? throw Error("Mda.Text.ModelProps.PluginStyleUnavailableError", "endfield");
        var mode = FindMode(style, "hair") ?? throw Error("Mda.Text.ModelProps.StyleModeNotProvidedError", "endfield", "hair");
        var slots = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["texture"] = captureSlot(PrimaryTexture, "径向头发图")
        };
        return BuildBindingFromDescriptor(style, mode, slots, null, FindPreviousBinding(style.StyleId, mode));
    }

    private StyleMaterialBindingData BuildDynamicModeBinding(
        DynamicModeEntry entry,
        Func<EditorSourceChoice?, string, int> captureSlot,
        Func<int, int> captureOrdinal)
    {
        var previous = FindPreviousBinding(entry.StyleId, entry.Mode);
        var slots = new Dictionary<string, int>(StringComparer.Ordinal);
        if (entry.Mode.TextureInputs.Count >= 1)
        {
            var first = entry.Mode.TextureInputs[0];
            if (first.Required || PrimaryTexture is { Index: >= 0 })
                slots[first.SlotKey] = captureSlot(PrimaryTexture, ResolveLocalized(first.DisplayName, first.SlotKey));
        }
        if (entry.Mode.TextureInputs.Count >= 2)
        {
            var second = entry.Mode.TextureInputs[1];
            if (second.Required || SecondaryTexture is { Index: >= 0 })
                slots[second.SlotKey] = captureSlot(SecondaryTexture, ResolveLocalized(second.DisplayName, second.SlotKey));
        }
        if (previous?.TextureSlots is { Count: > 0 } prevSlots)
        {
            for (int i = 2; i < entry.Mode.TextureInputs.Count; i++)
            {
                string key = entry.Mode.TextureInputs[i].SlotKey;
                if (prevSlots.TryGetValue(key, out int prevOrdinal) && prevOrdinal >= 0)
                    slots[key] = captureOrdinal(prevOrdinal);
            }
        }
        StyleBoneAxisBinding? boneBinding = entry.Mode.SupportsBoneTracking
            ? FixedBasisFor(entry.StyleId, entry.Mode.ModeId)
            : null;
        return BuildBindingFromDescriptor(entry.Definition, entry.Mode, slots, boneBinding, previous);
    }

    private StyleMaterialBindingData? FindPreviousBinding(string styleId, StyleMaterialModeDescriptor mode)
        => original?.PluginBindings.FirstOrDefault(binding =>
            string.Equals(binding.StyleId, styleId, StringComparison.Ordinal) && ModeMatches(mode, binding.ModeId));

    private static StyleMaterialBindingData BuildBindingFromDescriptor(
        IRenderingStyleDefinition style,
        StyleMaterialModeDescriptor mode,
        Dictionary<string, int> slots,
        StyleBoneAxisBinding? boneBinding,
        StyleMaterialBindingData? previous)
    {
        Dictionary<string, double>? numbers = null;
        Dictionary<string, bool>? bools = null;
        Dictionary<string, float[]>? vectors = null;
        Dictionary<string, string>? strings = null;

        foreach (var param in mode.Parameters)
        {
            switch (param.Kind)
            {
                case StyleParameterKind.Float:
                case StyleParameterKind.Int:
                    numbers ??= new(StringComparer.Ordinal);
                    numbers[param.Key] = previous?.NumberValues is { } prevNums && prevNums.TryGetValue(param.Key, out double num)
                        ? num
                        : param.DefaultNumber;
                    break;
                case StyleParameterKind.Bool:
                    bools ??= new(StringComparer.Ordinal);
                    bools[param.Key] = previous?.BoolValues is { } prevBools && prevBools.TryGetValue(param.Key, out bool flag)
                        ? flag
                        : param.DefaultBool;
                    break;
                case StyleParameterKind.Vector2:
                case StyleParameterKind.Vector3:
                case StyleParameterKind.Vector4:
                case StyleParameterKind.Color3:
                case StyleParameterKind.Color4:
                    if (previous?.VectorValues is { } prevVecs && prevVecs.TryGetValue(param.Key, out var vec) && vec is not null)
                    {
                        vectors ??= new(StringComparer.Ordinal);
                        vectors[param.Key] = vec.ToArray();
                    }
                    else if (param.DefaultVector is not null)
                    {
                        vectors ??= new(StringComparer.Ordinal);
                        vectors[param.Key] = param.DefaultVector.ToArray();
                    }
                    break;
                case StyleParameterKind.Enum:
                case StyleParameterKind.BoneName:
                    if (previous?.StringValues is { } prevStrs && prevStrs.TryGetValue(param.Key, out var str) && str is not null)
                    {
                        strings ??= new(StringComparer.Ordinal);
                        strings[param.Key] = str;
                    }
                    else if (param.DefaultString is not null)
                    {
                        strings ??= new(StringComparer.Ordinal);
                        strings[param.Key] = param.DefaultString;
                    }
                    break;
            }
        }

        return new StyleMaterialBindingData(
            style.StyleId,
            mode.ModeId,
            slots.Count > 0 ? slots : null,
            numbers,
            bools,
            vectors,
            strings,
            boneBinding);
    }

    private string[] BuildModeChoices()
    {
        List<string> choices =
        [
            Text("保留当前专用数据"),
            Text("普通 PMX（清除专用数据）"),
            "FaceSDF",
            Text("星铁／鸣潮 · 头发"),
            Text("终末地 · 径向头发")
        ];
        foreach (var entry in legacyDynamicModes)
            choices.Add(ResolveLocalized(entry.Mode.DisplayName, entry.Mode.ModeId));
        return choices.ToArray();
    }

    private string BuildExistingMappingSummary()
    {
        string baseSummary;
        if (!IsMapped)
        {
            if (OutlinePercent is { } percent && percent != 100m)
                baseSummary = Format("Mda.Text.ModelProps.OutlineOnly", percent.ToString("0.##"));
            else if (EmissionEnabled)
                return Text("Mda.Text.ModelProps.EmissionOnly");
            else
                return Text("此材质尚无显式映射。");
        }
        else if (legacyModeEdited)
        {
            baseSummary = ModeIndex > 1 ? ModeChoices[ModeIndex] : Text("当前：显式材质角色与普通 PMX 参数");
        }
        else
        {
            var enabled = dynamicModes.Where(static m => m.IsEnabled).Select(static m => m.DisplayName).ToArray();
            baseSummary = enabled.Length > 0
                ? Format("Mda.Text.ModelProps.ExistingBindingsList", string.Join(" + ", enabled))
                : (DormantBindingCount > 0
                    ? Format("Mda.Text.ModelProps.DormantBindings", DormantBindingCount)
                    : Text("当前：显式材质角色与普通 PMX 参数"));
        }
        return EmissionEnabled ? $"{baseSummary} · {Text("Mda.Text.ModelProps.EmissionActiveTag")}" : baseSummary;
    }

    private PipelineEntry? SelectedPipelineEntry()
        => (uint)pipelineIndex < (uint)pipelineEntries.Count ? pipelineEntries[pipelineIndex] : null;

    private DynamicModeEntry? GetDynamicMode(int index)
        => index >= 5 && index - 5 < legacyDynamicModes.Count ? legacyDynamicModes[index - 5] : null;

    private string ResolvePipelineChoiceLabel(PipelineEntry entry)
        => entry.Definition is { } def
            ? ResolveLocalized(def.DisplayName, def.StyleId)
            : Format("Mda.Text.Context.Inspector.Style.RetainedOption", entry.StyleId);

    private static string ResolveLocalized(LocalizedText? text, string fallback)
    {
        string? resolved = text?.Resolve(CurrentLanguage);
        return string.IsNullOrWhiteSpace(resolved) ? fallback : resolved;
    }

    private static StyleMaterialModeDescriptor? FindMode(IRenderingStyleDefinition? style, string modeId)
        => style?.MaterialModes.FirstOrDefault(mode => ModeMatches(mode, modeId));

    private static bool ModeMatches(StyleMaterialModeDescriptor mode, string modeId)
        => string.Equals(mode.ModeId, modeId, StringComparison.Ordinal)
            || (mode.LegacyAliases?.Any(alias => string.Equals(alias, modeId, StringComparison.Ordinal)) ?? false);

    private static bool IsCoveredByBuiltInModeRows(string styleId, string modeId)
    {
        if (string.Equals(modeId, "default", StringComparison.Ordinal)
            || string.Equals(modeId, "face-sdf", StringComparison.Ordinal))
            return true;
        if (styleId is ("star-rail" or "wuthering-waves") && string.Equals(modeId, "hair", StringComparison.Ordinal))
            return true;
        if (string.Equals(styleId, "endfield", StringComparison.Ordinal) && string.Equals(modeId, "hair", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static StyleMaterialBindingData? FindPrimaryEditableBinding(D3D12MaterialBindingProfileRow? row)
    {
        if (row is null || row.PluginBindings.Count == 0)
            return null;
        return row.PluginBindings.FirstOrDefault(static b => string.Equals(b.ModeId, "face-sdf", StringComparison.Ordinal))
            ?? row.PluginBindings.FirstOrDefault(static b => b.ModeId is "hair" or "genshin-hair" or "hair-atlas")
            ?? row.PluginBindings[0];
    }

    private static int ExtractTextureOrdinal(StyleMaterialBindingData? binding, D3D12ViewStyleCatalog catalog, int slotIndex)
    {
        if (binding?.TextureSlots is not { Count: > 0 } slots)
            return -1;
        var mode = FindMode(catalog.FindStyle(binding.StyleId), binding.ModeId);
        if (mode is not null && slotIndex < mode.TextureInputs.Count)
        {
            if (slots.TryGetValue(mode.TextureInputs[slotIndex].SlotKey, out int mapped))
                return mapped;
        }

        string[] keys = slotIndex == 0
            ? ["primary", "texture", "lightmap", "highlight", "normal", "baseImage"]
            : ["secondary", "atlas", "shadow", "matcap", "detail", "p"];
        foreach (string key in keys)
        {
            if (slots.TryGetValue(key, out int ordinal))
                return ordinal;
        }
        return -1;
    }
}
