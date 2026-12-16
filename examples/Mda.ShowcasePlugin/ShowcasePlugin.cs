// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Plugins.Contracts;

namespace Mda.ShowcasePlugin;

internal sealed record ShowcaseSettingsData(
    double TintStrength = 0.22,
    double VignetteStrength = 0.25,
    bool EnableSkyEnvironment = false,
    string ProjectNote = "API 3 Showcase");

/// <summary>
/// Multi-domain API 3 showcase plugin built exclusively against <c>Yukiori.Plugins.Contracts</c>.
/// Demonstrates Domains 1–5: workspace undo transactions, menus/commands/panels/UI services,
/// D3D12 post-process and procedural sky, IO/export frame processor &amp; sink, and event bus + storage.
/// </summary>
public sealed class ShowcasePlugin : IMdaPlugin
{
    internal const string MoodGroupName = "API2 Showcase Rig";
    internal const string MoodLightName = "API2 Showcase Key";
    internal const string ProjectNoteExtensionKey = "mood-note";

    private readonly List<IDisposable> _subscriptions = [];
    private IPluginContext? _context;
    private ShowcasePanelDefinition? _panel;

    public async ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();
        if (_context is not null)
            throw new InvalidOperationException("The API 3 showcase plugin is already running.");

        _context = context;

        var workspace = context.Services.GetService<IWorkspaceService>();
        var eventBus = context.Services.GetService<IPluginEventBus>();
        var settingsStorage = context.Services.GetService<IPluginSettingsStorage>();
        var projectStorage = context.Services.GetService<IPluginProjectStorage>();
        context.Services.TryGetService<IEditorUiService>(out _);

        var initialSettings = await settingsStorage.ReadAsync<ShowcaseSettingsData>(cancellationToken)
            ?? new ShowcaseSettingsData();

        var panel = new ShowcasePanelDefinition(workspace, settingsStorage, projectStorage, context.Log, initialSettings);
        _panel = panel;

        _subscriptions.Add(eventBus.Subscribe<PluginEvent>(evt =>
        {
            switch (evt)
            {
                case ProjectOpenedEvent opened:
                    panel.RecordEvent($"Opened {opened.EngineMode} ({opened.DocumentId:N})");
                    break;
                case SelectionChangedEvent selection:
                    panel.RecordSelection(selection.Selection);
                    break;
                case FrameChangedEvent frame:
                    panel.RecordFrame(frame.CurrentFrame);
                    break;
                case ExportLifecycleEvent export:
                    panel.RecordEvent($"Export {export.Stage}");
                    break;
            }
        }));

        context.RegisterExtension(
            PluginCapabilities.EditorCommands,
            "showcase.apply-mood-rig",
            new ApplyMoodRigCommand(projectStorage, panel));
        context.RegisterExtension(
            PluginCapabilities.EditorCommands,
            "showcase.inspect-selection",
            new InspectWorkspaceCommand(workspace));
        context.RegisterExtension(
            PluginCapabilities.EditorMenus,
            "showcase.menus",
            new ShowcaseMenuContributor());
        context.RegisterExtension(
            PluginCapabilities.EditorPanels,
            "showcase.panel-provider",
            new ShowcasePanelProvider(panel));
        context.RegisterExtension(
            PluginCapabilities.RenderingPostProcess,
            "showcase.postprocess",
            new ShowcasePostProcessProvider());
        context.RegisterExtension(
            PluginCapabilities.RenderingEnvironment,
            "showcase.sky",
            new ShowcaseSkyEnvironmentProvider());
        context.RegisterExtension(
            PluginCapabilities.IoImporters,
            "showcase.lightpack-importer",
            new ShowcaseLightPackImporter());
        context.RegisterExtension(
            PluginCapabilities.IoExporters,
            "showcase.scene-manifest-exporter",
            new ShowcaseSceneManifestExporter());
        context.RegisterExtension(
            PluginCapabilities.ExportFrameProcessors,
            "showcase.frame-metadata-processor",
            new ShowcaseFrameMetadataProcessor());
        context.RegisterExtension(
            PluginCapabilities.ExportSinks,
            "showcase.frame-archive-sink",
            new ShowcaseRawSequenceSinkProvider());

        context.Log.Write(PluginLogLevel.Info, "API 3 showcase plugin started across Domains 1–5.");
    }

    public ValueTask StopAsync(CancellationToken cancellationToken)
    {
        Cleanup();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Cleanup();
        return ValueTask.CompletedTask;
    }

    private void Cleanup()
    {
        foreach (var subscription in _subscriptions)
            subscription.Dispose();
        _subscriptions.Clear();
        _panel = null;
        _context = null;
    }

    private sealed class ShowcaseMenuContributor : IPluginMenuContributor
    {
        public IReadOnlyList<PluginMenuContribution> GetMenuContributions() =>
        [
            new(
                ContributionId: "showcase.menu.mood-rig",
                Location: PluginMenuLocation.PluginsMainMenu,
                Label: LocalizedText.From("Apply Showcase Mood Rig", zhCn: "应用展示光影布光", en: "Apply Showcase Mood Rig", ja: "ショーケース照明リグを適用"),
                CommandRegistrationId: "showcase.apply-mood-rig",
                GroupId: "api2-showcase",
                Order: 10),
            new(
                ContributionId: "showcase.menu.inspect",
                Location: PluginMenuLocation.PluginsMainMenu,
                Label: LocalizedText.From("Inspect Workspace Snapshot", zhCn: "检查工程只读快照", en: "Inspect Workspace Snapshot", ja: "ワークスペーススナップショットを確認"),
                CommandRegistrationId: "showcase.inspect-selection",
                GroupId: "api2-showcase",
                Order: 20),
            new(
                ContributionId: "showcase.ctx.viewport",
                Location: PluginMenuLocation.ViewportContextMenu,
                Label: LocalizedText.From("Showcase: Apply Mood Rig", zhCn: "展示插件：应用光影布光", en: "Showcase: Apply Mood Rig", ja: "ショーケース：照明リグを適用"),
                CommandRegistrationId: "showcase.apply-mood-rig",
                GroupId: "api2-showcase",
                Order: 10),
            new(
                ContributionId: "showcase.ctx.model",
                Location: PluginMenuLocation.ModelContextMenu,
                Label: LocalizedText.From("Showcase: Inspect Model & Scene", zhCn: "展示插件：检查模型与场景", en: "Showcase: Inspect Model & Scene", ja: "ショーケース：モデルとシーンを確認"),
                CommandRegistrationId: "showcase.inspect-selection",
                GroupId: "api2-showcase",
                Order: 20)
        ];
    }

    private sealed class ShowcasePanelProvider(ShowcasePanelDefinition panel) : IPluginPanelProvider
    {
        public IReadOnlyList<IPluginPanelDefinition> GetPanels() => [panel];
    }

    private sealed class ApplyMoodRigCommand(
        IPluginProjectStorage projectStorage,
        ShowcasePanelDefinition panel) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From(
            "Apply Showcase Mood Rig",
            zhCn: "应用展示光影布光",
            en: "Apply Showcase Mood Rig",
            ja: "ショーケース照明リグを適用");

        public LocalizedText Description { get; } = LocalizedText.From(
            "Creates or updates a modern light group, directional key light, and warm vignette post-process in one undo step.",
            zhCn: "在单个撤销事务中创建/更新现代灯光分组、主光与暖色暗角后处理。",
            en: "Creates or updates a modern light group, directional key light, and warm vignette post-process in one undo step.",
            ja: "1つの取り消しステップでライトグループ、キーライト、暖色ビネットポストプロセスを更新します。");

        public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            cancellationToken.ThrowIfCancellationRequested();

            double tintStrength = panel.TintStrength;
            double vignetteStrength = panel.VignetteStrength;
            bool enableSky = panel.EnableSkyEnvironment;
            string note = panel.ProjectNote;

            if (context.Ui is not null)
            {
                var form = await context.Ui.ShowFormAsync(
                    new PluginFormRequest(
                        Title: Title,
                        Description: Description,
                        Fields:
                        [
                            new PluginUiSlider("tintStrength", LocalizedText.From("Warm Tint Strength", zhCn: "暖色强度", en: "Warm Tint Strength", ja: "暖色ティント強度"), tintStrength, 0.0, 1.0, 0.05),
                            new PluginUiSlider("vignetteStrength", LocalizedText.From("Vignette Strength", zhCn: "暗角强度", en: "Vignette Strength", ja: "ビネット強度"), vignetteStrength, 0.0, 1.0, 0.05),
                            new PluginUiToggle("enableSky", LocalizedText.From("Enable Studio Procedural Sky", zhCn: "启用程序化棚拍天空", en: "Enable Studio Procedural Sky", ja: "プロシージャル空を有効化"), enableSky),
                            new PluginUiTextInput("note", LocalizedText.From("Project Note", zhCn: "工程备注", en: "Project Note", ja: "プロジェクトメモ"), note)
                        ]),
                    cancellationToken);

                if (form is null || !form.Confirmed)
                    return new PluginCommandResult("Cancelled.");

                if (form.Values.TryGetValue("tintStrength", out object? rawTint) && rawTint is double dTint)
                    tintStrength = Math.Clamp(dTint, 0.0, 1.0);
                if (form.Values.TryGetValue("vignetteStrength", out object? rawVig) && rawVig is double dVig)
                    vignetteStrength = Math.Clamp(dVig, 0.0, 1.0);
                if (form.Values.TryGetValue("enableSky", out object? rawSky) && rawSky is bool bSky)
                    enableSky = bSky;
                if (form.Values.TryGetValue("note", out object? rawNote) && rawNote is string sNote)
                    note = sNote;
            }

            var edit = await panel.ApplyMoodRigEditAsync(tintStrength, vignetteStrength, enableSky, note, cancellationToken);
            if (!edit.Succeeded)
                return new PluginCommandResult(edit.ErrorMessage ?? "Mood rig edit failed.");

            await projectStorage.WriteExtensionJsonAsync(
                ProjectNoteExtensionKey,
                System.Text.Json.JsonSerializer.Serialize(new { note, tintStrength, vignetteStrength, enableSky }),
                isModernExclusive: true,
                cancellationToken);

            var msg = LocalizedText.From(
                $"Applied showcase rig (rev {edit.Revision}).",
                zhCn: $"已应用展示光影布光（修订 #{edit.Revision}）。",
                en: $"Applied showcase rig (rev {edit.Revision}).",
                ja: $"ショーケース照明リグを適用しました（リビジョン {edit.Revision}）。");
            context.Ui?.NotifyStatus(msg, PluginNotificationSeverity.Success);
            return new PluginCommandResult(msg.Resolve(context.Language));
        }
    }

    private sealed class InspectWorkspaceCommand(IWorkspaceService workspace) : IPluginCommand
    {
        public LocalizedText Title { get; } = LocalizedText.From(
            "Inspect Workspace Snapshot",
            zhCn: "检查工程只读快照",
            en: "Inspect Workspace Snapshot",
            ja: "ワークスペーススナップショットを確認");

        public LocalizedText Description { get; } = LocalizedText.From(
            "Reads the immutable WorkspaceSnapshot and summarizes models, lights, post-processing, and sky state.",
            zhCn: "读取不可变 WorkspaceSnapshot 并汇总模型、灯光、后处理与天空环境状态。",
            en: "Reads the immutable WorkspaceSnapshot and summarizes models, lights, post-processing, and sky state.",
            ja: "不変 WorkspaceSnapshot を読み取り、モデル・ライト・ポストプロセス・空環境を要約します。");

        public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(context);
            var snapshot = await workspace.GetSnapshotAsync(cancellationToken);
            string summary = $"Models={snapshot.Scene.Models.Count}, NativeLights={snapshot.Scene.NativeLights.Count}, " +
                $"PostProcess={snapshot.Scene.PostProcessStack.Count}, SkyEnabled={snapshot.Scene.SkyEnvironment.Enabled}, " +
                $"Frame={snapshot.Playback.CurrentFrame:0.##}, Selected={context.Selection.SelectedObjectName ?? "(none)"}";
            context.Ui?.NotifyStatus(LocalizedText.From(summary), PluginNotificationSeverity.Info);
            return new PluginCommandResult(summary);
        }
    }
}
