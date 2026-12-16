// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Yukiori.Plugins.Contracts;

namespace Mda.ShowcasePlugin;

internal sealed class ShowcasePanelDefinition : IPluginPanelDefinition
{
    private readonly IWorkspaceService _workspace;
    private readonly IPluginSettingsStorage _settingsStorage;
    private readonly IPluginProjectStorage _projectStorage;
    private readonly IPluginLog _log;

    private readonly object _stateSync = new();
    private double _tintStrength;
    private double _vignetteStrength;
    private bool _enableSkyEnvironment;
    private Vector4 _tintColor = new(1.0f, 0.90f, 0.78f, 1.0f);
    private string _projectNote;
    private string _lastEventSummary = "Ready";
    private double _lastFrame;
    private string? _lastSelectedName;

    public ShowcasePanelDefinition(
        IWorkspaceService workspace,
        IPluginSettingsStorage settingsStorage,
        IPluginProjectStorage projectStorage,
        IPluginLog log,
        ShowcaseSettingsData initialSettings)
    {
        _workspace = workspace;
        _settingsStorage = settingsStorage;
        _projectStorage = projectStorage;
        _log = log;
        _tintStrength = Math.Clamp(initialSettings.TintStrength, 0.0, 1.0);
        _vignetteStrength = Math.Clamp(initialSettings.VignetteStrength, 0.0, 1.0);
        _enableSkyEnvironment = initialSettings.EnableSkyEnvironment;
        _projectNote = initialSettings.ProjectNote;
    }

    public string PanelId => "api2-showcase-panel";
    public LocalizedText Title { get; } = LocalizedText.From(
        "API 3 Showcase",
        zhCn: "API 3 全域展示",
        en: "API 3 Showcase",
        ja: "API 3 ショーケース");
    public LocalizedText Description { get; } = LocalizedText.From(
        "Dual-mode declarative panel controlling workspace lighting, post-process parameters, sky opt-in, and storage.",
        zhCn: "双形态声明式面板：支持调控工程灯光、后处理参数、程序化天空开关与持久化存储。",
        en: "Dual-mode declarative panel controlling workspace lighting, post-process parameters, sky opt-in, and storage.",
        ja: "ライト、ポストプロセス、プロシージャル空、永続化を操作するデュアルモードパネルです。");
    public int PreferredOrder => 10;
    public bool CanPopOut => true;

    internal double TintStrength
    {
        get { lock (_stateSync) return _tintStrength; }
    }

    internal double VignetteStrength
    {
        get { lock (_stateSync) return _vignetteStrength; }
    }

    internal bool EnableSkyEnvironment
    {
        get { lock (_stateSync) return _enableSkyEnvironment; }
    }

    internal string ProjectNote
    {
        get { lock (_stateSync) return _projectNote; }
    }

    public event EventHandler? StateChanged;

    internal void RecordEvent(string summary)
    {
        lock (_stateSync)
            _lastEventSummary = summary;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void RecordSelection(WorkspaceSelectionSummary selection)
    {
        lock (_stateSync)
        {
            _lastSelectedName = selection.SelectedObjectName;
            _lastFrame = selection.CurrentFrame;
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    internal void RecordFrame(double frame)
    {
        bool changed;
        lock (_stateSync)
        {
            changed = BitConverter.DoubleToInt64Bits(_lastFrame) != BitConverter.DoubleToInt64Bits(frame);
            _lastFrame = frame;
        }
        if (changed)
            StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public PluginUiNode BuildContent(PluginPanelContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        double tintStrength;
        bool enableSkyEnvironment;
        Vector4 tintColor;
        string projectNote;
        string lastEventSummary;
        double lastFrame;
        string? lastSelectedName;
        lock (_stateSync)
        {
            tintStrength = _tintStrength;
            enableSkyEnvironment = _enableSkyEnvironment;
            tintColor = _tintColor;
            projectNote = _projectNote;
            lastEventSummary = _lastEventSummary;
            lastFrame = _lastFrame;
            lastSelectedName = _lastSelectedName;
        }

        string selectedLabel = lastSelectedName ?? context.Selection.SelectedObjectName ?? "-";
        double frame = context.Selection.CurrentFrame > 0 ? context.Selection.CurrentFrame : lastFrame;

        return new PluginUiColumn(
            NodeId: "root",
            Spacing: 8,
            Children:
            [
                // Keep the primary slider early in the tree so host UI tests and users reach it immediately.
                new PluginUiSlider(
                    NodeId: "tint-strength",
                    Label: LocalizedText.From("Warm Tint Strength", zhCn: "暖色滤镜强度", en: "Warm Tint Strength", ja: "暖色ティント強度"),
                    Value: tintStrength,
                    Min: 0.0,
                    Max: 1.0,
                    Step: 0.05),
                new PluginUiStatusCard(
                    NodeId: "status-card",
                    Title: LocalizedText.From("Live Workspace Status", zhCn: "实时工程状态", en: "Live Workspace Status", ja: "ライブ状態"),
                    Message: LocalizedText.From(
                        $"Sel: {selectedLabel} | Frame: {frame:0.##} | {lastEventSummary}",
                        zhCn: $"选中: {selectedLabel} | 帧: {frame:0.##} | {lastEventSummary}",
                        en: $"Sel: {selectedLabel} | Frame: {frame:0.##} | {lastEventSummary}",
                        ja: $"選択: {selectedLabel} | フレーム: {frame:0.##} | {lastEventSummary}"),
                    Severity: PluginNotificationSeverity.Info),
                new PluginUiSection(
                    NodeId: "controls-section",
                    Header: LocalizedText.From("Rig & Pipeline Controls", zhCn: "布光与管线参数", en: "Rig & Pipeline Controls", ja: "リグとパイプライン設定"),
                    IsExpanded: true,
                    IsCollapsible: true,
                    Children:
                    [
                        new PluginUiToggle(
                            NodeId: "sky-opt-in",
                            Label: LocalizedText.From("Enable Studio Procedural Sky", zhCn: "启用程序化棚拍天空", en: "Enable Studio Procedural Sky", ja: "プロシージャル空を有効化"),
                            Value: enableSkyEnvironment),
                        new PluginUiColorPicker(
                            NodeId: "tint-color",
                            Label: LocalizedText.From("Warm Tint Color", zhCn: "暖色色调", en: "Warm Tint Color", ja: "暖色カラー"),
                            Color: tintColor,
                            IncludeAlpha: false),
                        new PluginUiTextInput(
                            NodeId: "project-note",
                            Label: LocalizedText.From("Project Extension Note", zhCn: "工程扩展备注", en: "Project Extension Note", ja: "プロジェクト拡張メモ"),
                            Value: projectNote,
                            Placeholder: LocalizedText.From("Optional note...", zhCn: "输入可选备注…", en: "Optional note...", ja: "任意のメモ…")),
                        new PluginUiRow(
                            NodeId: "actions-row",
                            Spacing: 6,
                            Children:
                            [
                                new PluginUiButton(
                                    NodeId: "btn-apply-edit",
                                    Label: LocalizedText.From("Apply Edit", zhCn: "应用到工程", en: "Apply Edit", ja: "編集を適用"),
                                    ActionId: "apply-edit",
                                    Variant: PluginUiButtonVariant.Primary),
                                new PluginUiButton(
                                    NodeId: "btn-save-settings",
                                    Label: LocalizedText.From("Save Settings", zhCn: "保存全局设置", en: "Save Settings", ja: "設定を保存"),
                                    ActionId: "save-settings",
                                    Variant: PluginUiButtonVariant.Secondary),
                                new PluginUiButton(
                                    NodeId: "btn-save-note",
                                    Label: LocalizedText.From("Save Project Note", zhCn: "写入工程扩展", en: "Save Project Note", ja: "拡張を保存"),
                                    ActionId: "save-project-note",
                                    Variant: PluginUiButtonVariant.Secondary)
                            ])
                    ])
            ]);
    }

    public async ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);
        cancellationToken.ThrowIfCancellationRequested();

        switch (action.NodeId)
        {
            case "tint-strength":
                if (TryToDouble(action.Value, out double tint))
                {
                    lock (_stateSync)
                        _tintStrength = Math.Clamp(tint, 0.0, 1.0);
                }
                return;
            case "sky-opt-in":
                if (action.Value is bool b)
                {
                    lock (_stateSync)
                        _enableSkyEnvironment = b;
                }
                return;
            case "tint-color":
                if (action.Value is Vector4 vec)
                {
                    lock (_stateSync)
                        _tintColor = vec;
                }
                return;
            case "project-note":
                if (action.Value is string s)
                {
                    lock (_stateSync)
                        _projectNote = s;
                }
                return;
        }

        try
        {
            switch (action.ActionId)
            {
                case "apply-edit":
                {
                    double tintStrength;
                    double vignetteStrength;
                    bool enableSky;
                    string note;
                    lock (_stateSync)
                    {
                        tintStrength = _tintStrength;
                        vignetteStrength = _vignetteStrength;
                        enableSky = _enableSkyEnvironment;
                        note = _projectNote;
                    }
                    var result = await ApplyMoodRigEditAsync(tintStrength, vignetteStrength, enableSky, note, cancellationToken);
                    lock (_stateSync)
                        _lastEventSummary = result.Succeeded ? $"Applied rev {result.Revision}" : (result.ErrorMessage ?? "Edit failed");
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    break;
                }
                case "save-settings":
                {
                    ShowcaseSettingsData settings;
                    lock (_stateSync)
                        settings = new ShowcaseSettingsData(_tintStrength, _vignetteStrength, _enableSkyEnvironment, _projectNote);
                    await _settingsStorage.WriteAsync(settings, cancellationToken);
                    lock (_stateSync)
                        _lastEventSummary = "Settings saved";
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    break;
                }
                case "save-project-note":
                {
                    string note;
                    double tintStrength;
                    lock (_stateSync)
                    {
                        note = _projectNote;
                        tintStrength = _tintStrength;
                    }
                    await _projectStorage.WriteExtensionJsonAsync(
                        ShowcasePlugin.ProjectNoteExtensionKey,
                        JsonSerializer.Serialize(new { note, tintStrength }),
                        isModernExclusive: true,
                        cancellationToken);
                    lock (_stateSync)
                        _lastEventSummary = "Project extension saved";
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Write(PluginLogLevel.Warning, $"Panel action '{action.ActionId}' failed: {ex.Message}", ex);
            lock (_stateSync)
                _lastEventSummary = $"Error: {ex.Message}";
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    internal async Task<WorkspaceEditResult> ApplyMoodRigEditAsync(
        double tintStrength,
        double vignetteStrength,
        bool enableSky,
        string note,
        CancellationToken cancellationToken)
    {
        double clampedTint = Math.Clamp(tintStrength, 0.0, 1.0);
        double clampedVignette = Math.Clamp(vignetteStrength, 0.0, 1.0);
        Vector4 tintColor;
        lock (_stateSync)
        {
            _tintStrength = clampedTint;
            _vignetteStrength = clampedVignette;
            _enableSkyEnvironment = enableSky;
            _projectNote = note;
            tintColor = _tintColor;
        }

        return await _workspace.EditAsync(
            "API 3 Showcase Mood Rig",
            tx =>
            {
                var snap = tx.Snapshot;
                var existingGroup = snap.Scene.LightGroups.FirstOrDefault(
                    g => string.Equals(g.Name, ShowcasePlugin.MoodGroupName, StringComparison.Ordinal));
                Guid groupId = existingGroup?.Id ?? tx.AddLightGroup(ShowcasePlugin.MoodGroupName, enabled: true, intensity: 1.0f);

                var existingLight = snap.Scene.NativeLights.FirstOrDefault(
                    l => string.Equals(l.Name, ShowcasePlugin.MoodLightName, StringComparison.Ordinal));
                var keyColor = new Vector3(tintColor.X, tintColor.Y, tintColor.Z);
                if (existingLight is null)
                {
                    tx.AddNativeLight(new NativeLightSnapshot(
                        Id: Guid.NewGuid(),
                        Name: ShowcasePlugin.MoodLightName,
                        Kind: NativeLightKind.Directional,
                        Position: new Vector3(2f, 4f, -3f),
                        Rotation: Quaternion.Identity,
                        Color: keyColor,
                        Intensity: 1.15f,
                        Enabled: true,
                        CastShadows: true,
                        GroupId: groupId));
                }
                else
                {
                    tx.UpdateNativeLight(existingLight with { Color = keyColor, GroupId = groupId, Enabled = true });
                }

                var ppParams = new StyleMaterialBindingData(
                    ShowcaseWarmVignetteEffect.CanonicalEffectId,
                    ShowcaseWarmVignetteEffect.CanonicalEffectId,
                    NumberValues: new Dictionary<string, double>
                    {
                        [ShowcaseWarmVignetteEffect.TintStrengthKey] = clampedTint,
                        [ShowcaseWarmVignetteEffect.VignetteStrengthKey] = clampedVignette
                    },
                    VectorValues: new Dictionary<string, float[]>
                    {
                        [ShowcaseWarmVignetteEffect.TintColorKey] = [tintColor.X, tintColor.Y, tintColor.Z]
                    });

                var stack = snap.Scene.PostProcessStack
                    .Where(e => !string.Equals(e.EffectId, ShowcaseWarmVignetteEffect.CanonicalEffectId, StringComparison.Ordinal))
                    .Select(e => new PostProcessEntryConfig(e.EffectId, e.Enabled, e.Parameters))
                    .Append(new PostProcessEntryConfig(ShowcaseWarmVignetteEffect.CanonicalEffectId, Enabled: true, Parameters: ppParams))
                    .ToArray();
                tx.SetPostProcessStack(stack);

                tx.SetSkyEnvironment(enableSky
                    ? new SkyEnvironmentConfig(Enabled: true, EnvironmentId: ShowcaseStudioSkyDefinition.CanonicalEnvironmentId)
                    : new SkyEnvironmentConfig(Enabled: false, EnvironmentId: null));

                return ValueTask.CompletedTask;
            },
            cancellationToken);
    }

    private static bool TryToDouble(object? value, out double result)
    {
        switch (value)
        {
            case double d when double.IsFinite(d):
                result = d;
                return true;
            case float f when float.IsFinite(f):
                result = f;
                return true;
            case decimal m:
                result = (double)m;
                return true;
            case int i:
                result = i;
                return true;
            case string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed):
                result = parsed;
                return true;
            default:
                result = 0;
                return false;
        }
    }
}
