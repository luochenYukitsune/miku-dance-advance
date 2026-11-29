using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using static Mmd.Modern.App.EditorLocalization;

namespace Mmd.Modern.App;

/// <summary>Right-rail page navigation is explicit user intent. Selection, frame, theme, language and
/// workspace refreshes only update page content; they never change the page the user chose.</summary>
public partial class EditorWindow
{
    private EditorInspectorPage? _observedInspectorPage;
    private bool _committingStyle, _adjustingInspectorPage, _syncingInspectorTabs, _restoringLightContext;

    private void InitializeInspectorPages(EditorShellViewModel shell)
    {
        _observedInspectorPage = shell.InspectorPage;
        _lightingOutlineActive = false;
        _nonLightingOutlineFilter = 0;
        if (dockReady && OutlineFilter.SelectedIndex != 0) OutlineFilter.SelectedIndex = 0;
        ApplyInspectorPagePresentation(shell);
    }

    /// <summary>One explicit transition for every entry point. Leaving the lighting page commits a focused
    /// inline-light edit (never an empty transaction) and is refused while its input is invalid, so page
    /// navigation cannot silently lose or bypass input validation.</summary>
    private bool NavigateInspectorPage(EditorInspectorPage page)
    {
        if (_shell is not { } shell) return false;
        if (shell.InspectorPage == page) return true;
        if (shell.InspectorPage == EditorInspectorPage.Lighting && !TryCommitInlineLighting()) return false;
        shell.ShowInspectorPage(page);
        return true;
    }

    /// <summary>Tab entry. The control is bound one-way: validation runs while the current page is still
    /// visible, and a refused transition restores the actual page tab.</summary>
    private void SelectInspectorPage(object? sender, SelectionChangedEventArgs args)
    {
        if (_syncingInspectorTabs || sender is not TabControl tabs || _shell is not { } shell) return;
        int index = tabs.SelectedIndex;
        if (index < 0 || index > (int)EditorInspectorPage.Plugins || index == shell.RightInspectorPageIndex) return;
        _syncingInspectorTabs = true;
        try
        {
            if (!NavigateInspectorPage((EditorInspectorPage)index))
                tabs.SelectedIndex = shell.RightInspectorPageIndex;
        }
        finally { _syncingInspectorTabs = false; }
    }

    private void OnDockedPluginPanelInvalidated(object? sender, EventArgs args)
        => RefreshDockedPluginPanelHost();

    private void PopOutSelectedPluginPanel(object? sender, RoutedEventArgs args)
    {
        if (_shell?.PluginPanels.SelectedDockedPanel is { } entry)
            _shell.PluginPanels.PopOut(entry, this);
    }

    internal void RefreshDockedPluginPanelHost()
    {
        var host = this.FindControl<ContentControl>("DockedPluginPanelHost");
        if (host is null) return;
        if (_shell is not { } shell || shell.PluginPanels.SelectedDockedPanel is not { } entry)
        {
            host.Content = null;
            return;
        }
        var context = shell.PluginPanels.BuildPanelContext(entry.PluginId);
        try
        {
            var unloadToken = Plugins?.GetPluginUnloadToken(entry.PluginId) ?? CancellationToken.None;
            host.Content = EditorPluginUiRenderer.BuildPanel(
                entry.Definition,
                context,
                shell.Workspace,
                action => entry.Definition.OnActionAsync(action, unloadToken).AsTask(),
                error => shell.ReportActivityFailure(error));
        }
        catch (Exception error)
        {
        var tool = new TextBlock
        {
            Text = error.Message,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };
        host.Content = tool;
        }
    }

    private void OnStyleRenderingSectionsInvalidated(object? sender, EventArgs args)
        => RefreshStyleRenderingHosts();

    private void ResetStyleGlobalParameters(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false, HasProject: true } shell) return;
        shell.StopPlayback();
        shell.SynchronizePendingScrub();
        shell.StyleInspector.ResetStyleGlobalParameters();
    }

    private void AddPostProcessEffect(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false, HasProject: true } shell) return;
        shell.StopPlayback();
        shell.SynchronizePendingScrub();
        shell.StyleInspector.AddPostProcessEffect();
    }

    internal void RefreshStyleRenderingHosts()
    {
        RefreshStyleGlobalParametersHost();
        RefreshPostProcessStackHost();
        RefreshSkyEnvironmentHost();
    }

    private void RefreshStyleGlobalParametersHost()
    {
        var host = this.FindControl<ContentControl>("StyleGlobalParametersHost");
        if (host is null) return;
        if (_shell is not { } shell || !shell.StyleInspector.HasStyleGlobalParameters)
        {
            host.Content = null;
            return;
        }
        var styleInspector = shell.StyleInspector;
        string styleId = styleInspector.ActiveDefaultStylePipelineId;
        host.Content = EditorPluginUiRenderer.BuildStyleParametersEditor(
            styleInspector.ActiveStyleParameterDescriptors,
            styleInspector.CurrentStyleGlobalParameters,
            styleId,
            "global",
            shell.Workspace,
            updated => styleInspector.UpdateStyleGlobalParametersFromInline(updated),
            isEnabled: styleInspector.CanEditStyleGlobalParameters);
    }

    private void RefreshPostProcessStackHost()
    {
        var host = this.FindControl<StackPanel>("PostProcessStackHost");
        if (host is null) return;
        host.Children.Clear();
        if (_shell is not { } shell) return;

        var styleInspector = shell.StyleInspector;
        var entries = styleInspector.PostProcessEntries;
        for (int i = 0; i < entries.Count; i++)
        {
            int entryIndex = i;
            var entry = entries[i];

            var toggle = new CheckBox
            {
                IsChecked = entry.Enabled,
                IsEnabled = styleInspector.CanEditPostProcessStack,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Content = new TextBlock
                {
                    Text = entry.DisplayName,
                    FontWeight = Avalonia.Media.FontWeight.SemiBold,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Opacity = entry.IsPluginMissing ? 0.55 : 1.0
                }
            };
            toggle.IsCheckedChanged += (_, _) =>
            {
                if (_shell?.StyleInspector is { } si)
                    si.SetPostProcessEntryEnabled(entryIndex, toggle.IsChecked == true);
            };

            var badge = new Border
            {
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1),
                BorderThickness = new Thickness(1),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Child = new TextBlock { Text = entry.HookPointLabel, FontSize = 10 }
            };
            badge.Bind(Border.BackgroundProperty, this.GetResourceObservable("EditorPanelSurface"));
            badge.Bind(Border.BorderBrushProperty, this.GetResourceObservable(entry.IsPluginMissing ? "MdaDanger" : "EditorBorder"));

            var upBtn = new Button
            {
                Content = "↑",
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                IsEnabled = styleInspector.CanEditPostProcessStack && entry.CanMoveUp
            };
            upBtn.Classes.Add("action");
            ToolTip.SetTip(upBtn, Text("Mda.Text.Plugins.Stack.MoveUp"));
            upBtn.Click += (_, _) => _shell?.StyleInspector.MovePostProcessEntry(entryIndex, -1);

            var downBtn = new Button
            {
                Content = "↓",
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                IsEnabled = styleInspector.CanEditPostProcessStack && entry.CanMoveDown
            };
            downBtn.Classes.Add("action");
            ToolTip.SetTip(downBtn, Text("Mda.Text.Plugins.Stack.MoveDown"));
            downBtn.Click += (_, _) => _shell?.StyleInspector.MovePostProcessEntry(entryIndex, +1);

            var removeBtn = new Button
            {
                Content = "×",
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                IsEnabled = styleInspector.CanEditPostProcessStack
            };
            removeBtn.Classes.Add("action");
            ToolTip.SetTip(removeBtn, Text("Mda.Text.Plugins.Stack.Remove"));
            removeBtn.Click += (_, _) => _shell?.StyleInspector.RemovePostProcessEntry(entryIndex);

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto"),
                ColumnSpacing = 4
            };
            headerGrid.Children.Add(toggle);
            headerGrid.Children.Add(badge); Grid.SetColumn(badge, 1);
            headerGrid.Children.Add(upBtn); Grid.SetColumn(upBtn, 2);
            headerGrid.Children.Add(downBtn); Grid.SetColumn(downBtn, 3);
            headerGrid.Children.Add(removeBtn); Grid.SetColumn(removeBtn, 4);

            var cardBody = new StackPanel { Spacing = 8 };
            cardBody.Children.Add(headerGrid);

            if (entry.IsPluginMissing)
            {
                var missingNotice = new TextBlock
                {
                    Text = Format("Mda.Text.Context.Inspector.Style.PostProcessMissingNotice", entry.EffectId),
                    FontSize = 11,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Opacity = 0.75
                };
                missingNotice.Classes.Add("caption");
                cardBody.Children.Add(missingNotice);
            }
            else if (entry.HasParameters)
            {
                var paramEditor = EditorPluginUiRenderer.BuildStyleParametersEditor(
                    entry.Parameters,
                    entry.ParameterData,
                    entry.EffectId,
                    "postprocess",
                    shell.Workspace,
                    updated => styleInspector.UpdatePostProcessEntryParametersFromInline(entryIndex, updated),
                    isEnabled: styleInspector.CanEditPostProcessStack && entry.Enabled);
                cardBody.Children.Add(paramEditor);
            }

            var card = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8),
                BorderThickness = new Thickness(1),
                Opacity = entry.IsPluginMissing ? 0.7 : 1.0,
                Child = cardBody
            };
            card.Bind(Border.BackgroundProperty, this.GetResourceObservable("EditorInputSurface"));
            card.Bind(Border.BorderBrushProperty, this.GetResourceObservable(entry.IsPluginMissing ? "MdaDanger" : "EditorBorder"));
            host.Children.Add(card);
        }
    }

    private void RefreshSkyEnvironmentHost()
    {
        var host = this.FindControl<ContentControl>("SkyEnvironmentParametersHost");
        if (host is null) return;
        if (_shell is not { } shell || !shell.StyleInspector.HasSkyParameters || shell.StyleInspector.ActiveSkyDefinition is not { } def)
        {
            host.Content = null;
            return;
        }
        var styleInspector = shell.StyleInspector;
        host.Content = EditorPluginUiRenderer.BuildStyleParametersEditor(
            def.Parameters,
            shell.Workspace.SkyEnvironment.Parameters,
            def.EnvironmentId,
            "sky",
            shell.Workspace,
            updated => styleInspector.UpdateSkyParametersFromInline(updated),
            isEnabled: styleInspector.CanEditSky && styleInspector.SkyEnabled);
    }

    private void OnInspectorPageChanged(EditorShellViewModel shell)
    {
        if (_adjustingInspectorPage) return;
        var page = shell.InspectorPage;
        if (_observedInspectorPage == page) return;
        _adjustingInspectorPage = true;
        try
        {
            bool leavingLighting = _observedInspectorPage == EditorInspectorPage.Lighting
                && page != EditorInspectorPage.Lighting;
            _observedInspectorPage = page;
            if (page == EditorInspectorPage.Lighting)
            {
                shell.StopPlayback();
                if (shell.HasProject)
                {
                    // Main-light context also drives the existing scene-registration guards.
                    if (shell.SceneSelectionIndex != 2)
                    {
                        shell.SceneSelectionIndex = 2;
                        if (shell.SupportsModernLightingWorkspace && !_trackLightActive && lightController?.SelectedLightId is null
                            && shell.Workspace.Session?.Lighting.Lights.FirstOrDefault() is { } first)
                            lightController?.Select(first.Id);
                    }
                }
            }
            else if (leavingLighting)
            {
                shell.ViewportPickedLightId = null;
                lightController?.CancelDrag();
                lightController?.SetParameterPreview(null);
                if (shell.SceneSelectionIndex == 2) shell.SceneSelectionIndex = -1;
            }
            shell.RefreshInspectorPages();
            ApplyInspectorPagePresentation(shell);
            RefreshLightingInspector();
        }
        finally { _adjustingInspectorPage = false; }
    }

    /// <summary>Only explicit scene-target selection navigates: the main light opens the lighting page,
    /// world/camera open the animation page. Ordinary object/selection refreshes stay on the page.</summary>
    private void OnSceneSelectionIndexChanged()
    {
        if (_shell is not { } shell || _adjustingInspectorPage || _restoringLightContext) return;
        if (shell.InspectorPage == EditorInspectorPage.Lighting)
        {
            if (shell.SceneSelectionIndex == -1)
            {
                // Ordinary model/bone selection refreshes shared selection while the manually chosen
                // light page keeps its main-light context (and therefore its registration/draft gates).
                RestoreLightContext(shell);
            }
            else if (shell.SceneSelectionIndex is 0 or 1)
            {
                // World/camera rows are explicit scene-context entries; they leave the light page.
                if (!NavigateInspectorPage(EditorInspectorPage.Animation)) RestoreLightContext(shell);
            }
            return;
        }
        if (shell.SceneSelectionIndex == 2)
        {
            if (NavigateInspectorPage(EditorInspectorPage.Lighting)) lightController?.Select(null);
        }
        else if (shell.SceneSelectionIndex is 0 or 1)
            _ = NavigateInspectorPage(EditorInspectorPage.Animation);
    }

    /// <summary>The chosen lighting page keeps its main-light context after an ordinary selection.</summary>
    private void RestoreLightContext(EditorShellViewModel shell)
    {
        _restoringLightContext = true;
        try { shell.SceneSelectionIndex = 2; } finally { _restoringLightContext = false; }
    }

    private void ApplyInspectorPagePresentation(EditorShellViewModel shell)
    {
        bool lighting = shell.InspectorPage == EditorInspectorPage.Lighting;
        this.FindControl<EditorViewportHost>("SceneViewport")!.SetBoneToolsEnabled(!lighting && lightController?.IsDragging != true);
        this.FindControl<Control>("BoneToolsContainer")!.IsVisible = !lighting;
        this.FindControl<Control>("LightToolsBar")!.IsVisible = lighting;
        SyncOutlineFilterForInspectorPage(lighting);
    }

    /// <summary>One explicit validated workspace transaction for the project-default style. The candidate's
    /// inherited-model mapping compatibility is checked inside the workspace before anything is committed.</summary>
    private async void CommitProjectDefaultStyle(object? sender, SelectionChangedEventArgs args)
    {
        if (_committingStyle || _shell is not { IsBusy: false, HasProject: true } shell || shell.StyleInspector.IsRefreshing) return;
        if (!shell.StyleInspector.CanEdit || sender is not ComboBox { SelectedItem: EditorStyleInspectorChoice { IsRetained: false } choice }) return;
        var session = shell.Workspace.Session;
        // Binding/refresh initialization and a failed/reverted candidate must not rewrite the project.
        if (session is null || !session.HasSupportedRenderingStyles
            || choice.Reference == session.RenderingStyles.DefaultStyle) return;
        _committingStyle = true;
        try
        {
            shell.StopPlayback();
            shell.SynchronizePendingScrub();
            if (!CommitPendingInlineLighting()) return;
            if (!ReferenceEquals(session, shell.Workspace.Session) || !shell.StyleInspector.CanEdit) return;
            try
            {
                bool changed = shell.Workspace.SetDefaultRenderingStyle(choice.Reference);
                string message = Text(changed
                    ? "Mda.Text.Context.Inspector.Style.StatusApplied"
                    : "Mda.Text.Context.Inspector.Style.StatusUnchanged");
                shell.StyleInspector.ReportStatus(message);
                shell.OperationStatus = message;
            }
            catch (Exception error)
            {
                shell.StyleInspector.ReportStatus(error.Message);
                await ShowErrorAsync(error);
            }
        }
        finally
        {
            _committingStyle = false;
            shell.RefreshInspectorPages();
        }
    }

    private async void CommitModelStyleOverride(object? sender, SelectionChangedEventArgs args)
    {
        if (_committingStyle || _shell is not { IsBusy: false } shell || shell.StyleInspector.IsRefreshing
            || !shell.StyleInspector.CanEditSelectedModelStyle || shell.Browser.SelectedModel is not { } model
            || sender is not ComboBox { SelectedItem: EditorStyleInspectorChoice { IsRetained: false } choice }) return;
        _committingStyle = true;
        try
        {
            shell.StopPlayback();
            shell.SynchronizePendingScrub();
            if (CommitPendingInlineLighting()) shell.Workspace.SetModelStyle(model.ObjectId, choice.Reference);
        }
        catch (Exception error) { await ShowErrorAsync(error); }
        finally
        {
            shell.RefreshInspectorPages();
            ((ComboBox)sender).SelectedItem = shell.StyleInspector.ModelOverrideChoice;
            _committingStyle = false;
        }
    }

    private async void InheritSelectedModelStyle(object? sender, RoutedEventArgs args)
    {
        if (_committingStyle || _shell is not { IsBusy: false } shell || !shell.StyleInspector.CanInheritSelectedModelStyle
            || shell.Browser.SelectedModel is not { } model) return;
        _committingStyle = true;
        try
        {
            shell.StopPlayback();
            shell.SynchronizePendingScrub();
            if (!CommitPendingInlineLighting()) return;
            shell.Workspace.InheritModelStyle(model.ObjectId);
        }
        catch (Exception error)
        {
            shell.StyleInspector.ReportStatus(error.Message);
            await ShowErrorAsync(error);
        }
        finally { _committingStyle = false; }
    }

    private async void EnableMissingStylePlugin(object? sender, RoutedEventArgs args)
    {
        if (_committingStyle || _shell is not { IsBusy: false, HasProject: true } shell) return;
        if (!shell.StyleInspector.CanEnableMissingStylePlugin || shell.StyleInspector.MissingStyleId is not { } missingId) return;
        var owner = shell.Workspace.Session;
        _committingStyle = true;
        try
        {
            shell.StopPlayback();
            shell.SynchronizePendingScrub();
            if (!CommitPendingInlineLighting()) return;
            var outcome = await shell.StyleInspector.EnablePluginForStyleAsync(missingId);
            if (!ReferenceEquals(owner, shell.Workspace.Session)) return;
            if (!outcome.Succeeded)
            {
                string diag = outcome.Diagnostic ?? Text("Mda.Text.Plugins.Failed");
                shell.StyleInspector.ReportStatus(diag);
                shell.OperationStatus = diag;
                return;
            }

            string applied = Format("Mda.Text.Context.Inspector.Style.PluginEnabledApplied", missingId);
            shell.StyleInspector.ReportStatus(applied);
            shell.OperationStatus = applied;
        }
        catch (Exception error)
        {
            shell.StyleInspector.ReportStatus(error.Message);
            await ShowErrorAsync(error);
        }
        finally
        {
            _committingStyle = false;
        }
    }

    private async void OpenStyleReplacementDialog(object? sender, RoutedEventArgs args)
    {
        if (_committingStyle || _shell is not { IsBusy: false, HasProject: true } shell) return;
        _committingStyle = true;
        try
        {
            shell.StopPlayback();
            shell.SynchronizePendingScrub();
            if (!CommitPendingInlineLighting()) return;
            if (!await CheckPoseDraftsAsync(preserveModelDrafts: true)) return;
            bool applied = await EditorStyleReplacementDialog.ShowAsync(this, shell.Workspace, shell.PluginService);
            if (applied)
            {
                string message = Text("Mda.Text.StyleReplacement.AppliedStatus");
                shell.StyleInspector.ReportStatus(message);
                shell.OperationStatus = message;
            }
        }
        catch (Exception error)
        {
            shell.StyleInspector.ReportStatus(error.Message);
            await ShowErrorAsync(error);
        }
        finally
        {
            _committingStyle = false;
        }
    }

    private async void ToggleGuessMaterialRoles(object? sender, RoutedEventArgs args)
    {
        if (_committingStyle || _shell is not { IsBusy: false, HasProject: true } shell) return;
        bool nextValue = (sender as CheckBox)?.IsChecked ?? !shell.Workspace.GuessMaterialRoles;
        if (nextValue == shell.Workspace.GuessMaterialRoles) return;
        _committingStyle = true;
        try
        {
            shell.StopPlayback();
            shell.SynchronizePendingScrub();
            if (!CommitPendingInlineLighting()) return;
            if (!await CheckPoseDraftsAsync(preserveModelDrafts: true)) return;
            if (shell.Workspace.SetGuessMaterialRoles(nextValue))
            {
                string message = Text("Mda.Text.Context.Inspector.Style.GuessRolesUpdated");
                shell.RefreshInspectorPages();
                shell.StyleInspector.ReportStatus(message);
                shell.OperationStatus = message;
            }
        }
        catch (Exception error)
        {
            shell.StyleInspector.ReportStatus(error.Message);
            await ShowErrorAsync(error);
        }
        finally
        {
            _committingStyle = false;
            shell.RefreshInspectorPages();
            if (sender is CheckBox box)
                box.IsChecked = shell.Workspace.GuessMaterialRoles;
        }
    }

    private void MaterialListDoubleTapped(object? sender, TappedEventArgs args)
    {
        if (_shell is not { IsBusy: false } shell || !shell.MaterialInspector.CanEdit) return;
        if (args.Source is Visual source
            && (source.FindAncestorOfType<Button>() is not null
                || source.FindAncestorOfType<ScrollBar>() is not null))
            return;
        if ((args.Source as Visual)?.FindAncestorOfType<ListBoxItem>()?.DataContext is EditorMaterialPropertiesItem item)
            shell.MaterialInspector.SelectedMaterial = item;
        else if (shell.MaterialInspector.SelectedMaterial is null)
            return;
        args.Handled = true;
        EditSelectedMaterial(sender, args);
    }

    /// <summary>Opens the existing model-properties window on its material tab, focused on the page's row.</summary>
    private async void EditSelectedMaterial(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false } shell || shell.MaterialInspector.ModelObjectId is not { } objectId) return;
        if (!await CheckPoseDraftsAsync()) return;
        try
        {
            var draft = await new EditorModelPropertiesWindow(shell.Workspace, objectId, 1,
                shell.MaterialInspector.SelectedMaterialIndex).ShowDialog<EditorModelPropertiesDraft?>(this);
            if (draft is null || !ReferenceEquals(shell, _shell)) return;
            shell.StopPlayback();
            shell.SynchronizePendingScrub();
            shell.Workspace.ApplyModelProperties(draft);
            shell.OperationStatus = Text("模型属性已应用。");
            shell.RefreshInspectorPages();
        }
        catch (Exception error) { await ShowErrorAsync(error); }
    }
}
