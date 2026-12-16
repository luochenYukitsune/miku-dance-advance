// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using static Mda.App.EditorLocalization;

namespace Mda.App;

/// <summary>One detached host edit. The workspace commits this together with its mapping Undo state.</summary>
public sealed record EditorModelPropertiesDraft(Guid ObjectId, string Name, ModelRole Role,
    Vector3 Position, Quaternion Rotation, float Scale, bool IkEnabled, bool MorphsEnabled,
    bool PhysicsEnabled, RenderingPresetReference? StyleOverride, D3D12MaterialBindingProfile? MaterialProfile,
    bool? EnvironmentIndoor = null, bool? PhysicalStage = null);

public sealed class EditorModelStyleChoice : INotifyPropertyChanged
{
    private readonly Func<string> labelFactory;

    public EditorModelStyleChoice(string sourceLabel, RenderingPresetReference? reference,
        string? suffix = null, bool translateSuffix = false, Func<string>? dynamicLabel = null)
    {
        SourceLabel = sourceLabel;
        Reference = reference;
        Suffix = suffix;
        TranslateSuffix = translateSuffix;
        labelFactory = dynamicLabel ?? (() => Suffix is null ? Text(SourceLabel)
            : Format(SourceLabel, TranslateSuffix ? Text(Suffix) : Suffix));
    }

    public string SourceLabel { get; }
    public RenderingPresetReference? Reference { get; }
    public string? Suffix { get; }
    public bool TranslateSuffix { get; }
    public string Label => labelFactory();
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void RefreshLocalization() => PropertyChanged?.Invoke(this, new(nameof(Label)));
    public override string ToString() => Label;
}

public sealed record EditorSourceChoice(int Index, string SourceLabel, string? RawName = null) : INotifyPropertyChanged
{
    public string EffectiveName => RawName ?? SourceLabel;
    // Indexed texture/bone labels contain authored names; only the application-owned sentinel is translated.
    public string Label => Index < 0 ? Text("未选择") : SourceLabel;
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void RefreshLocalization() => PropertyChanged?.Invoke(this, new(nameof(Label)));
    public override string ToString() => Label;
}

/// <summary>Presentation-only copy of authored model properties. Opening/cancelling never edits a session.</summary>
public sealed partial class EditorModelPropertiesViewModel : INotifyPropertyChanged
{
    private readonly EditorProjectWorkspace workspace;
    private readonly EditableSceneObject source;
    private readonly SceneActorMotion actor;
    private readonly RenderingPresetReference defaultStyle;
    private readonly D3D12MaterialBindingLayout layout;
    private readonly IReadOnlyList<(int Width, int Height)> textureDimensions;
    private D3D12MaterialBindingProfile? profile;
    private readonly Vector3 initialDegrees;
    private string name, validationMessage = "";
    private Exception? validationError;
    private bool refreshingLocalization;
    private int roleIndex, styleIndex;
    private decimal? positionX, positionY, positionZ, rotationX, rotationY, rotationZ, scale;
    private bool ikEnabled, morphsEnabled, physicsEnabled;
    private bool? environmentIndoor;
    private bool physicalStage;
    private EditorMaterialPropertiesItem? selectedMaterial;
    private readonly ObservableCollection<EditorMaterialPropertiesItem> filteredMaterials = [];
    private string materialSearchText = "";
    private bool filteringMaterials;
    private readonly bool supportsOutlineScaling;

    public EditorModelPropertiesViewModel(EditorProjectWorkspace workspace, Guid objectId)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        supportsOutlineScaling = EditorRenderEngineOptions.UsesModernQualityPreferences(workspace.RenderEngine);
        var session = workspace.Session ?? throw new InvalidOperationException(Text("请先载入模型。"));
        source = session.Objects.SingleOrDefault(item => item.Id == objectId)
            ?? throw new ArgumentException(Text("选中的模型已不存在。"), nameof(objectId));
        actor = workspace.Motions.Single(item => item.ObjectId == objectId);
        HasNegativeBepuSpring = session.Settings.Physics.EffectiveBackend == ProjectPhysicsBackend.BepuMmd
            && PmxCharacterPhysicsAdapter.HasNegativeSpringStiffness(actor.Model);
        defaultStyle = session.RenderingStyles.DefaultStyle;
        profile = workspace.MaterialBindings.GetValueOrDefault(objectId);
        layout = D3D12MaterialBindingLayout.Capture(source.Source);
        textureDimensions = source.Source.Surface.Snapshot.Textures.Select(static t => (t.Width, t.Height)).ToArray();
        name = source.Name; roleIndex = source.Role switch { ModelRole.Character => 0, ModelRole.Environment => 1, ModelRole.Prop => 2, _ => 3 };
        var purpose = session.GetModelPurpose(objectId);
        environmentIndoor = purpose.EnvironmentIndoor;
        physicalStage = purpose.PhysicalStage;
        positionX = Decimal(source.Position.X); positionY = Decimal(source.Position.Y); positionZ = Decimal(source.Position.Z);
        initialDegrees = ToDegrees(source.Rotation);
        rotationX = Decimal(initialDegrees.X); rotationY = Decimal(initialDegrees.Y); rotationZ = Decimal(initialDegrees.Z);
        scale = Decimal(source.Scale);
        ikEnabled = actor.IkEnabled; morphsEnabled = actor.MorphsEnabled; physicsEnabled = actor.PhysicsEnabled;

        var activeCatalog = workspace.StyleCatalog;
        List<EditorModelStyleChoice> styles =
        [
            new("继承工程默认 · {0}", null, dynamicLabel: () => Format("继承工程默认 · {0}", ResolveStyleDisplayName(defaultStyle.StableId, activeCatalog))),
            new("MMD 原版", RenderingPresetReference.BuiltIn(RenderingStyleId.Mmd))
        ];
        foreach (var def in EditorStyleCatalogOrdering.OrderStyles(activeCatalog.Styles))
        {
            var styleRef = new RenderingPresetReference(def.StyleId);
            styles.Add(new(def.StyleId, styleRef, dynamicLabel: () => ResolveStyleDisplayName(def.StyleId, activeCatalog)));
        }

        if (session.RenderingStyles.ModelOverrides.TryGetValue(objectId, out var selected))
        {
            styleIndex = styles.FindIndex(choice => choice.Reference == selected);
            if (styleIndex < 0)
            {
                styleIndex = styles.Count;
                styles.Add(new("保留当前引用 · {0}", selected, selected.StableId));
            }
        }
        StyleChoices = styles.AsReadOnly();
        Textures = new[] { new EditorSourceChoice(-1, "未选择") }.Concat(source.Source.Surface.Snapshot.Textures.Select((texture, index) =>
            new EditorSourceChoice(index, $"{index} · {texture.Name} ({texture.Width}×{texture.Height})", texture.Name))).ToArray();
        Bones = actor.Model.Bones.Select((bone, index) => new EditorSourceChoice(index, $"{index} · {bone.Name}", bone.Name)).ToArray();
        RebuildMaterials();
        Observe(this, static model => model.RefreshLocalization());
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public Guid ObjectId => source.Id;
    public string SourcePath => source.SourcePath;
    public bool HasSourcePath => !string.IsNullOrWhiteSpace(SourcePath);
    public string[] RoleChoices => [Text("角色"), Text("场景"), Text("道具"), Text("Mda.Text.7409a608060f")];
    public bool SupportsModernStyles => supportsOutlineScaling;
    public IReadOnlyList<EditorModelStyleChoice> StyleChoices { get; }
    public IReadOnlyList<EditorSourceChoice> Textures { get; }
    public IReadOnlyList<EditorSourceChoice> Bones { get; }
    public ObservableCollection<EditorMaterialPropertiesItem> Materials { get; } = [];
    public ObservableCollection<EditorMaterialPropertiesItem> FilteredMaterials => IsMaterialSearchActive ? filteredMaterials : Materials;
    public bool IsMaterialSearchActive => !string.IsNullOrWhiteSpace(materialSearchText);
    public bool HasFilteredMaterials => FilteredMaterials.Count > 0;
    public bool ShowNoMatchingMaterials => HasMaterials && FilteredMaterials.Count == 0;
    public string MaterialFilterSummary => IsMaterialSearchActive
        ? Format("Mda.Text.Ux.ModelProps.FilteredMaterialsSummary", FilteredMaterials.Count, Materials.Count)
        : "";
    public string MaterialSearchText
    {
        get => materialSearchText;
        set
        {
            string next = value ?? "";
            if (Set(ref materialSearchText, next))
                ApplyMaterialFilter();
        }
    }
    public bool HasMaterials => Materials.Count != 0;
    public bool HasSelectedMaterial => SelectedMaterial is not null;
    public string ProfileSummary => profile is null ? Text("未设置显式映射；沿用原始材质。")
        : profile.OutlineWidths.Count == 0 ? Format("Mda.Text.1269413e2df4", profile.Name, profile.SchemaVersion, profile.Materials.Count)
        : Format("Mda.Text.OutlineScale.ProfileSummary", profile.Name, profile.Materials.Count, profile.OutlineWidths.Count);
    public string Fingerprint => layout.Fingerprint;
    public string Name { get => name; set => Set(ref name, value ?? ""); }
    public int RoleIndex { get => roleIndex; set { if (Set(ref roleIndex, value)) { Changed(nameof(IsEnvironment)); Changed(nameof(SupportsPhysicalStage)); } } }
    public bool IsEnvironment => RoleIndex == 1;
    public bool SupportsPhysicalStage => IsEnvironment && SupportsModernStyles;
    public bool IsIndoorEnvironment
    {
        get => environmentIndoor == true;
        set
        {
            // Reading an old project's unchecked control must retain its nullable compatibility choice.
            if (IsIndoorEnvironment == value || refreshingLocalization) return;
            environmentIndoor = value;
            if (value && physicalStage)
            {
                physicalStage = false;
                Changed(nameof(IsPhysicalStage));
            }
            Changed();
        }
    }
    public bool IsPhysicalStage
    {
        get => physicalStage;
        set
        {
            if (refreshingLocalization || physicalStage == value) return;
            physicalStage = value;
            if (value && environmentIndoor == true)
            {
                environmentIndoor = null;
                Changed(nameof(IsIndoorEnvironment));
            }
            Changed();
        }
    }
    public int StyleIndex
    {
        get => styleIndex;
        set
        {
            if (!Set(ref styleIndex, value)) return;
            string nextStyleId = SelectedEffectiveStyleId();
            foreach (var material in Materials)
                material.UpdateEffectiveStyle(nextStyleId);
        }
    }
    public decimal? PositionX { get => positionX; set => Set(ref positionX, value); }
    public decimal? PositionY { get => positionY; set => Set(ref positionY, value); }
    public decimal? PositionZ { get => positionZ; set => Set(ref positionZ, value); }
    public decimal? RotationX { get => rotationX; set => Set(ref rotationX, value); }
    public decimal? RotationY { get => rotationY; set => Set(ref rotationY, value); }
    public decimal? RotationZ { get => rotationZ; set => Set(ref rotationZ, value); }
    public decimal? Scale { get => scale; set => Set(ref scale, value); }
    public bool IkEnabled { get => ikEnabled; set => Set(ref ikEnabled, value); }
    public bool MorphsEnabled { get => morphsEnabled; set => Set(ref morphsEnabled, value); }
    public bool HasNegativeBepuSpring { get; }
    public bool PhysicsEnabled { get => physicsEnabled; set => Set(ref physicsEnabled, value); }
    public string ValidationMessage
    { get => validationError?.Message ?? Text(validationMessage); private set { validationError = null; validationMessage = value; Changed(); Changed(nameof(HasValidationMessage)); } }
    public bool HasValidationMessage => ValidationMessage.Length > 0;
    public EditorMaterialPropertiesItem? SelectedMaterial
    {
        get => selectedMaterial;
        set
        {
            if (filteringMaterials || (value is not null && !FilteredMaterials.Contains(value))) return;
            if (Set(ref selectedMaterial, value)) Changed(nameof(HasSelectedMaterial));
        }
    }
    public void SetValidationMessage(string message) => ValidationMessage = message;

    public bool TryCreate(out EditorModelPropertiesDraft? draft)
    {
        draft = null;
        try
        {
            string validatedName = Name == source.Name ? source.Name : Name.Trim();
            if (string.IsNullOrWhiteSpace(validatedName) || validatedName != source.Name && validatedName.Any(char.IsControl))
                throw Error("请填写模型名称，且不要包含控制字符。");
            if (RoleIndex is < 0 or > 3) throw Error("请选择模型用途。");
            if ((uint)StyleIndex >= (uint)StyleChoices.Count) throw Error("请选择此模型的画风。");
            var position = new Vector3(OriginalOrNumber(PositionX, source.Position.X, "位置 X"), OriginalOrNumber(PositionY, source.Position.Y, "位置 Y"), OriginalOrNumber(PositionZ, source.Position.Z, "位置 Z"));
            float chosenScale = OriginalOrNumber(Scale, source.Scale, "缩放");
            if (chosenScale <= 0) throw Error("缩放必须大于 0。");
            var rotation = RotationX == Decimal(initialDegrees.X) && RotationY == Decimal(initialDegrees.Y) && RotationZ == Decimal(initialDegrees.Z)
                ? source.Rotation : Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(Radians(RotationY, "旋转 Y"), Radians(RotationX, "旋转 X"), Radians(RotationZ, "旋转 Z")));
            var mapping = BuildProfile();
            draft = new(source.Id, validatedName, RoleIndex switch { 0 => ModelRole.Character, 1 => ModelRole.Environment, 2 => ModelRole.Prop, _ => ModelRole.Unspecified },
                position, rotation, chosenScale, IkEnabled, MorphsEnabled, PhysicsEnabled, StyleChoices[StyleIndex].Reference, mapping,
                IsEnvironment ? (physicalStage ? null : environmentIndoor) : null,
                IsEnvironment ? (SupportsModernStyles ? physicalStage : (bool?)null) : false);
            ValidationMessage = ""; return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException or NotSupportedException or OverflowException)
        { validationError = error; Changed(nameof(ValidationMessage)); Changed(nameof(HasValidationMessage)); return false; }
    }

    /// <summary>Full renderer schema codec, including all advanced fields. Input is bounded and layout/image guards are checked.</summary>
    public void ImportProfile(ReadOnlyMemory<byte> bytes)
    {
        var imported = D3D12MaterialBindingProfileJson.Decode(bytes);
        _ = D3D12MaterialBindingProfileResolver.Resolve(imported, source.Source, source.Id, EffectiveValidationPipelineId(), workspace.StyleCatalog);
        profile = imported; RebuildMaterials(); Changed(nameof(ProfileSummary)); ValidationMessage = Text("Mda.Text.ModelProps.ProfileImportedDraft");
    }

    public byte[] ExportProfile() => D3D12MaterialBindingProfileJson.Encode(BuildProfile()
        ?? new D3D12MaterialBindingProfile("custom-" + Guid.NewGuid().ToString("N"), SafeProfileName(), layout.Fingerprint, [], layout.Version,
            guessMaterialRoles: profile?.GuessMaterialRoles ?? workspace.GuessMaterialRoles));

    public void CaptureBoneBasis(SceneProjectSession session, EditorStyleModeItem? targetMode = null)
    {
        var material = SelectedMaterial ?? throw new InvalidOperationException(Text("请先选择材质。"));
        if (targetMode is not null && (!targetMode.SupportsBoneTracking || !material.DynamicModes.Contains(targetMode)))
            throw Error("请先选择材质。");
        var chosenBone = targetMode is null ? material.SelectedBone : targetMode.SelectedBone;
        if (chosenBone is not { Index: >= 0 } bone || bone.Index >= actor.Model.Bones.Count)
            throw Error("Mda.Text.ModelProps.SelectBoneError");
        // The exact authored actor and source identity must still be present; never reuse an index across models.
        var currentActor = session.CaptureAuthoredContent().Motions.SingleOrDefault(item => item.ObjectId == source.Id);
        if (currentActor is null || !ReferenceEquals(currentActor.Model, actor.Model)
            || !ReferenceEquals(session.Objects.SingleOrDefault(item => item.Id == source.Id)?.Source, source.Source))
            throw new InvalidOperationException(Text("模型已改变，请重新打开属性窗口。"));
        var snapshot = session.CaptureRenderSnapshot([new SceneObjectRenderRequest(source.Id, [bone.Index])]);
        if (!snapshot.SceneInputs.TryGetValue(source.Id, out var inputs) || !inputs.Visible
            || !inputs.BoneWorldMatrices.TryGetValue(bone.Index, out var world))
            throw new InvalidOperationException(Text("此帧无法读取所选骨骼，请先显示模型再采样。"));
        var forward = Vector3.TransformNormal(Vector3.UnitZ, world);
        var right = Vector3.TransformNormal(Vector3.UnitX, world);
        if (targetMode is not null)
            targetMode.SetFixedBasis(forward, right);
        else
            material.SetFixedBasis(forward, right);
        ValidationMessage = Text("Mda.Text.ModelProps.CapturedFixedBasisStatus");
    }

    private D3D12MaterialBindingProfile? BuildProfile()
    {
        var rows = Materials.Select(item => item.Build()).Where(row => row is not null).Cast<D3D12MaterialBindingProfileRow>().ToArray();
        var outlines = Materials.Select(item => item.BuildOutline()).OfType<D3D12MaterialBindingProfileOutline>().ToArray();
        bool effectiveGuess = profile?.GuessMaterialRoles ?? workspace.GuessMaterialRoles;
        string? nextPipelineId = ResolveNextProfilePipelineId(rows);
        if (rows.Length == 0 && outlines.Length == 0 && effectiveGuess && nextPipelineId is null
            && (profile is null || profile.Materials.Count > 0 || profile.OutlineWidths.Count > 0)) return null;
        if (profile is not null && profile.Materials.OrderBy(row => row.LocalMaterialIndex).SequenceEqual(rows)
            && profile.OutlineWidths.OrderBy(row => row.LocalMaterialIndex).SequenceEqual(outlines)
            && profile.GuessMaterialRoles == effectiveGuess
            && string.Equals(profile.PipelineId, nextPipelineId, StringComparison.Ordinal)) return profile;
        var result = new D3D12MaterialBindingProfile("custom-" + Guid.NewGuid().ToString("N"), SafeProfileName(), layout.Fingerprint,
            rows, layout.Version, outlineWidths: outlines, pipelineId: nextPipelineId, guessMaterialRoles: effectiveGuess);
        _ = D3D12MaterialBindingProfileResolver.Resolve(result, source.Source, source.Id, EffectiveValidationPipelineId(), workspace.StyleCatalog);
        return result;
    }

    private string? ResolveNextProfilePipelineId(D3D12MaterialBindingProfileRow[] rows)
    {
        if (profile?.PipelineId is not { } existingPipeline)
            return null;
        if (workspace.StyleCatalog.FindStyle(existingPipeline) is null
            && !rows.Any(row => row.PluginBindings.Any(binding => string.Equals(binding.StyleId, existingPipeline, StringComparison.Ordinal))))
            return null;
        return existingPipeline;
    }

    private string EffectiveValidationPipelineId()
    {
        string styleId = SelectedEffectiveStyleId();
        var resolved = workspace.StyleCatalog.FindPreset(styleId);
        return resolved.IsAvailable && resolved.Definition is not null
            ? resolved.Definition.PipelineId
            : ViewStyleConstants.DefaultStyleId;
    }

    private string SelectedEffectiveStyleId()
        => (uint)StyleIndex < (uint)StyleChoices.Count
            ? (StyleChoices[StyleIndex].Reference ?? defaultStyle).StableId
            : defaultStyle.StableId;

    private static string ResolveStyleDisplayName(string styleId, D3D12ViewStyleCatalog catalog)
    {
        if (string.Equals(styleId, ViewStyleConstants.DefaultStyleId, StringComparison.Ordinal))
            return Text("Mda.Text.Context.Inspector.Style.Option.Mmd");
        if (catalog.FindStyle(styleId) is { } def)
        {
            string? resolved = def.DisplayName?.Resolve(EditorLocalization.CurrentLanguage);
            if (!string.IsNullOrWhiteSpace(resolved))
                return resolved;
        }
        return styleId;
    }

    private string SafeProfileName() { string value = Name.Trim(); if (value.Length == 0) value = Text("模型材质映射"); return value[..Math.Min(value.Length, 128)]; }
    private void RebuildMaterials()
    {
        int oldIndex = SelectedMaterial?.LocalMaterialIndex ?? 0;
        Materials.Clear();
        var existing = profile?.Materials.ToDictionary(row => row.LocalMaterialIndex) ?? [];
        var outlines = profile?.OutlineWidths.ToDictionary(row => row.LocalMaterialIndex) ?? [];
        for (int index = 0; index < source.Source.Materials.Count; index++)
            Materials.Add(CreateMaterial(index, existing.GetValueOrDefault(index), outlines.GetValueOrDefault(index)?.Scale ?? 1f));
        selectedMaterial = Materials.FirstOrDefault(item => item.LocalMaterialIndex == oldIndex) ?? Materials.FirstOrDefault();
        ApplyMaterialFilter();
        Changed(nameof(SelectedMaterial));
        Changed(nameof(HasSelectedMaterial));
        Changed(nameof(HasMaterials));
    }

    private EditorMaterialPropertiesItem CreateMaterial(int index, D3D12MaterialBindingProfileRow? row, float outlineScale)
    {
        var pmxMaterial = index < actor.Model.Materials.Count ? actor.Model.Materials[index] : null;
        string materialName = pmxMaterial?.Name ?? source.Source.Surface.Snapshot.Materials[index].Name;
        return new(index, materialName, row, layout, Textures, Bones, outlineScale, supportsOutlineScaling,
            workspace.StyleCatalog, SelectedEffectiveStyleId(), source.Id, textureDimensions, pmxMaterial?.EnglishName ?? "");
    }

    public void ClearSelectedMaterialMapping()
    {
        if (SelectedMaterial is not { HasCustomization: true } selected || !FilteredMaterials.Contains(selected)) return;
        int index = selected.LocalMaterialIndex;
        var replacement = CreateMaterial(index, null, 1f);
        Materials[index] = replacement;
        selectedMaterial = replacement;
        ApplyMaterialFilter();
    }

    private void ApplyMaterialFilter()
    {
        var previousSelected = selectedMaterial;
        filteringMaterials = true;
        try
        {
            string query = materialSearchText.Trim();
            if (query.Length == 0)
            {
                filteredMaterials.Clear();
            }
            else
            {
                var matches = Materials.Where(item => item.MatchesSearch(query)).ToArray();
                filteredMaterials.Clear();
                foreach (var item in matches)
                    filteredMaterials.Add(item);
            }
            Changed(nameof(IsMaterialSearchActive));
            Changed(nameof(FilteredMaterials));
            Changed(nameof(HasFilteredMaterials));
            Changed(nameof(ShowNoMatchingMaterials));
            Changed(nameof(MaterialFilterSummary));
        }
        finally
        {
            filteringMaterials = false;
        }
        selectedMaterial = previousSelected is not null && FilteredMaterials.Contains(previousSelected)
            ? previousSelected : FilteredMaterials.FirstOrDefault();
        Changed(nameof(SelectedMaterial));
        Changed(nameof(HasSelectedMaterial));
    }

    internal static float Number(decimal? value, string name)
    { if (value is null) throw Error("请填写{0}。", EditorLocalization.Label(name)); float result = (float)value.Value; if (!float.IsFinite(result)) throw Error("{0}超出支持范围。", EditorLocalization.Label(name)); return result; }
    private static float OriginalOrNumber(decimal? value, float original, string name) => value == Decimal(original) ? original : Number(value, name);
    private static decimal? Decimal(float value) { try { return (decimal)value; } catch (OverflowException) { return null; } }
    private static float Radians(decimal? value, string name) => Number(value, name) * (MathF.PI / 180);
    private static Vector3 ToDegrees(Quaternion q)
    {
        double pitch = Math.Asin(Math.Clamp(2d * (q.W * q.X - q.Y * q.Z), -1, 1));
        double yaw = Math.Abs(Math.Cos(pitch)) < 1e-6 ? 2 * Math.Atan2(q.Y, q.W) : Math.Atan2(2d * (q.W * q.Y + q.X * q.Z), 1 - 2d * (q.X * q.X + q.Y * q.Y));
        double roll = Math.Abs(Math.Cos(pitch)) < 1e-6 ? 0 : Math.Atan2(2d * (q.W * q.Z + q.X * q.Y), 1 - 2d * (q.X * q.X + q.Z * q.Z));
        return new((float)(pitch * 180 / Math.PI), (float)(yaw * 180 / Math.PI), (float)(roll * 180 / Math.PI));
    }
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    { if (refreshingLocalization || EqualityComparer<T>.Default.Equals(field, value)) return false; field = value; Changed(property); return true; }
    private void RefreshLocalization()
    {
        refreshingLocalization = true;
        try
        {
            foreach (var choice in StyleChoices) choice.RefreshLocalization();
            foreach (var choice in Textures) choice.RefreshLocalization();
            Changed(null);
        }
        finally { refreshingLocalization = false; }
        Changed(nameof(RoleIndex)); Changed(nameof(StyleIndex));
    }
    private void Changed([CallerMemberName] string? property = null) => PropertyChanged?.Invoke(this, new(property));
}
