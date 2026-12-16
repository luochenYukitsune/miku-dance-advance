// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Plugins.Contracts;

/// <summary>Compact selection summary passed to commands, menus, panels, and selection events.</summary>
public sealed record WorkspaceSelectionSummary(
    Guid? SelectedObjectId,
    string? SelectedObjectName,
    IReadOnlyList<int> SelectedBoneIndices,
    int? SelectedMorphIndex,
    int? SelectedMaterialIndex,
    IReadOnlyList<Guid> SelectedLightIds,
    uint CurrentFrame)
{
    public static WorkspaceSelectionSummary Empty { get; } = new(
        null,
        null,
        Array.Empty<int>(),
        null,
        null,
        Array.Empty<Guid>(),
        0);
}

/// <summary>Execution context supplied by the host when invoking an <see cref="IPluginCommand"/>.</summary>
public sealed record PluginCommandContext(
    string Language,
    WorkspaceSelectionSummary Selection,
    IEditorUiService? Ui,
    IReadOnlyDictionary<string, string>? TargetMetadata = null);

/// <summary>The user-facing result of a completed plugin command.</summary>
public sealed record PluginCommandResult(string Message);

/// <summary>A host-invoked action exposed by a plugin declaring <see cref="PluginCapabilities.EditorCommands"/>.</summary>
public interface IPluginCommand
{
    LocalizedText Title { get; }

    LocalizedText? Description { get; }

    ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken);
}

/// <summary>Target menu or context-menu surface for plugin menu contributions.</summary>
public enum PluginMenuLocation
{
    PluginsMainMenu = 0,
    FileMenu = 1,
    EditMenu = 2,
    ModelMenu = 3,
    MotionMenu = 4,
    ViewMenu = 5,
    ExportMenu = 6,
    HelpMenu = 7,
    ModelContextMenu = 8,
    BoneContextMenu = 9,
    LightContextMenu = 10,
    ViewportContextMenu = 11,
    TimelineContextMenu = 12
}

/// <summary>Declarative menu item bound to a command registration ID.</summary>
public sealed record PluginMenuContribution(
    string ContributionId,
    PluginMenuLocation Location,
    LocalizedText Label,
    string CommandRegistrationId,
    string? GroupId = null,
    int Order = 0,
    string? InputGesture = null,
    Func<WorkspaceSelectionSummary, bool>? IsEnabled = null,
    Func<WorkspaceSelectionSummary, bool>? IsVisible = null,
    IReadOnlyList<PluginMenuContribution>? SubItems = null);

/// <summary>Extension entry point registered by plugins declaring <see cref="PluginCapabilities.EditorMenus"/>.</summary>
public interface IPluginMenuContributor
{
    IReadOnlyList<PluginMenuContribution> GetMenuContributions();
}

/// <summary>Context supplied when rendering or updating a declarative plugin panel.</summary>
public sealed record PluginPanelContext(
    string Language,
    WorkspaceSelectionSummary Selection,
    IEditorUiService? Ui);

/// <summary>Action payload emitted when the user interacts with a declarative UI node.</summary>
public sealed record PluginUiActionEvent(
    string NodeId,
    string ActionId,
    object? Value = null);

/// <summary>Declarative tool panel hosted in the right-rail Plugins tab or popped-out window.</summary>
public interface IPluginPanelDefinition
{
    string PanelId { get; }
    LocalizedText Title { get; }
    LocalizedText? Description { get; }
    int PreferredOrder { get; }
    bool CanPopOut { get; }

    event EventHandler? StateChanged;

    PluginUiNode BuildContent(PluginPanelContext context);

    ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken);
}

/// <summary>Extension entry point registered by plugins declaring <see cref="PluginCapabilities.EditorPanels"/>.</summary>
public interface IPluginPanelProvider
{
    IReadOnlyList<IPluginPanelDefinition> GetPanels();
}

public enum PluginUiTextStyle
{
    Heading = 0,
    Body = 1,
    Caption = 2,
    Muted = 3
}

public enum PluginUiButtonVariant
{
    Primary = 0,
    Secondary = 1,
    Danger = 2
}

public enum PluginNotificationSeverity
{
    Info = 0,
    Success = 1,
    Warning = 2,
    Error = 3
}

public sealed record PluginUiOption(string Value, LocalizedText Label);

public sealed record PluginUiListItem(
    string ItemId,
    LocalizedText Title,
    LocalizedText? Subtitle = null);

/// <summary>Base record for the 19 immutable declarative UI primitives rendered by the host.</summary>
public abstract record PluginUiNode(
    string NodeId,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null);

public sealed record PluginUiColumn(
    string NodeId,
    IReadOnlyList<PluginUiNode> Children,
    double Spacing = 8,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiRow(
    string NodeId,
    IReadOnlyList<PluginUiNode> Children,
    double Spacing = 8,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiSection(
    string NodeId,
    LocalizedText Header,
    IReadOnlyList<PluginUiNode> Children,
    bool IsExpanded = true,
    bool IsCollapsible = true,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiText(
    string NodeId,
    LocalizedText Text,
    PluginUiTextStyle Style = PluginUiTextStyle.Body,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiSeparator(
    string NodeId,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiButton(
    string NodeId,
    LocalizedText Label,
    string ActionId,
    PluginUiButtonVariant Variant = PluginUiButtonVariant.Secondary,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiToggle(
    string NodeId,
    LocalizedText Label,
    bool Value,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiSlider(
    string NodeId,
    LocalizedText Label,
    double Value,
    double Min,
    double Max,
    double Step = 0.01,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiNumberBox(
    string NodeId,
    LocalizedText Label,
    double Value,
    double Min,
    double Max,
    double Step = 0.1,
    int Decimals = 2,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiDropdown(
    string NodeId,
    LocalizedText Label,
    IReadOnlyList<PluginUiOption> Options,
    string? SelectedValue,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiColorPicker(
    string NodeId,
    LocalizedText Label,
    Vector4 Color,
    bool IncludeAlpha = false,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiVectorInput(
    string NodeId,
    LocalizedText Label,
    float[] Components,
    int Dimension,
    double? Min = null,
    double? Max = null,
    double Step = 0.01,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiTextInput(
    string NodeId,
    LocalizedText Label,
    string Value,
    bool IsMultiline = false,
    LocalizedText? Placeholder = null,
    int? MaxLength = null,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiTextureSlotPicker(
    string NodeId,
    LocalizedText Label,
    Guid? ObjectId,
    int? SelectedTextureIndex,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiModelPicker(
    string NodeId,
    LocalizedText Label,
    Guid? SelectedObjectId,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiMaterialPicker(
    string NodeId,
    LocalizedText Label,
    Guid? ObjectId,
    int? SelectedMaterialIndex,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiBonePicker(
    string NodeId,
    LocalizedText Label,
    Guid? ObjectId,
    int? SelectedBoneIndex,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiList(
    string NodeId,
    LocalizedText? Label,
    IReadOnlyList<PluginUiListItem> Items,
    string? SelectedItemId,
    double MaxHeight = 200,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginUiStatusCard(
    string NodeId,
    LocalizedText Title,
    LocalizedText Message,
    PluginNotificationSeverity Severity = PluginNotificationSeverity.Info,
    bool IsEnabled = true,
    bool IsVisible = true,
    LocalizedText? Tooltip = null) : PluginUiNode(NodeId, IsEnabled, IsVisible, Tooltip);

public sealed record PluginFormRequest(
    LocalizedText Title,
    IReadOnlyList<PluginUiNode> Fields,
    LocalizedText? Description = null,
    LocalizedText? ConfirmLabel = null,
    LocalizedText? CancelLabel = null);

public sealed record PluginFormResult(
    bool Confirmed,
    IReadOnlyDictionary<string, object?> Values);

public sealed record PluginFileFilter(
    LocalizedText Name,
    IReadOnlyList<string> Extensions);

public sealed record PluginFilePickerOptions(
    LocalizedText? Title = null,
    bool AllowMultiple = false,
    IReadOnlyList<PluginFileFilter>? Filters = null,
    string? SuggestedStartDirectory = null);

public sealed record PluginSaveFilePickerOptions(
    LocalizedText? Title = null,
    string? SuggestedFileName = null,
    string? DefaultExtension = null,
    IReadOnlyList<PluginFileFilter>? Filters = null,
    string? SuggestedStartDirectory = null);

public sealed record PluginFolderPickerOptions(
    LocalizedText? Title = null,
    string? SuggestedStartDirectory = null);

public interface IPluginProgressReporter
{
    void Report(double? progress, LocalizedText? statusMessage = null);
}

/// <summary>Host-managed modal forms, file/folder pickers, progress dialogs, and status notifications (<see cref="PluginCapabilities.EditorUi"/>).</summary>
public interface IEditorUiService
{
    Task<PluginFormResult?> ShowFormAsync(PluginFormRequest request, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>?> PickOpenFilesAsync(PluginFilePickerOptions options, CancellationToken cancellationToken = default);

    Task<string?> PickSaveFileAsync(PluginSaveFilePickerOptions options, CancellationToken cancellationToken = default);

    Task<string?> PickFolderAsync(PluginFolderPickerOptions options, CancellationToken cancellationToken = default);

    Task<T> RunWithProgressAsync<T>(
        LocalizedText title,
        Func<IPluginProgressReporter, CancellationToken, Task<T>> work,
        bool isCancellable = true,
        CancellationToken cancellationToken = default);

    void NotifyStatus(LocalizedText message, PluginNotificationSeverity severity = PluginNotificationSeverity.Info);
}
