using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Mmd.Modern.App;

public partial class EditorWindow
{
    private bool _topBarMenusInitialized;
    internal EditorPluginService? Plugins { get; private set; }

    internal void AttachPlugins(EditorPluginService plugins)
    {
        if (Plugins is not null) throw new InvalidOperationException("A plugin host is already attached to this editor.");
        Plugins = plugins;
        plugins.SetUiServiceFactory(scope => new EditorHostUiService(
            this,
            () => _shell,
            scope,
            () => plugins.GetPluginUnloadToken(scope.PluginId)));
        plugins.PluginsChanged += OnPluginsChanged;
        _shell?.AttachPluginService(plugins);
        this.FindControl<Avalonia.Controls.MenuItem>("PluginsMenuItem")!.IsEnabled = true;
        if (this.FindControl<Avalonia.Controls.MenuItem>("PluginsTopMenuItem") is { } topMenu)
            topMenu.IsEnabled = true;
        EnsureTopBarMenuHooks();
        RefreshPluginUiSurfaces();
    }

    private async void OpenPlugins(object? sender, RoutedEventArgs args)
    {
        if (_shell?.IsBusy == true) return;
        if (Plugins is null && !_persistPreferences) return;
        _shell?.StopPlayback();
        try
        {
            var host = Plugins;
            if (host is null)
            {
                host = EditorPluginService.CreateDefault();
                try { await host.InitializeAsync(); }
                catch { await host.DisposeAsync(); throw; }
                AttachPlugins(host);
            }
            await new EditorPluginsWindow(this, host, _shell?.Workspace).ShowDialog(this);
        }
        catch (Exception error) { await ShowErrorAsync(error); }
    }

    private void OnPluginsChanged(object? sender, EventArgs args)
    {
        void Apply()
        {
            _shell?.OnPluginsChanged();
            RefreshPluginUiSurfaces();
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    internal void RefreshPluginUiSurfaces()
    {
        EditorPluginMenuBuilder.SyncTopBarMenus(this, Plugins, _shell, error => ShowErrorAsync(error));
        RefreshPluginInterchangeMenus();
        RefreshDockedPluginPanelHost();
    }

    private void EnsureTopBarMenuHooks()
    {
        if (_topBarMenusInitialized)
            return;
        _topBarMenusInitialized = true;
        EditorLocalization.Observe(this, static window => window.RefreshPluginUiSurfaces());

        var menuMap = new (string Name, Mmd.Modern.Plugins.Contracts.PluginMenuLocation Location)[]
        {
            ("PluginsTopMenuItem", Mmd.Modern.Plugins.Contracts.PluginMenuLocation.PluginsMainMenu),
            ("FileMenuItem", Mmd.Modern.Plugins.Contracts.PluginMenuLocation.FileMenu),
            ("EditMenuItem", Mmd.Modern.Plugins.Contracts.PluginMenuLocation.EditMenu),
            ("ModelMenuItem", Mmd.Modern.Plugins.Contracts.PluginMenuLocation.ModelMenu),
            ("MotionMenuItem", Mmd.Modern.Plugins.Contracts.PluginMenuLocation.MotionMenu),
            ("ViewMenuItem", Mmd.Modern.Plugins.Contracts.PluginMenuLocation.ViewMenu),
            ("ExportMenuItem", Mmd.Modern.Plugins.Contracts.PluginMenuLocation.ExportMenu),
            ("HelpMenuItem", Mmd.Modern.Plugins.Contracts.PluginMenuLocation.HelpMenu)
        };
        foreach (var (name, location) in menuMap)
        {
            if (this.FindControl<MenuItem>(name) is { } menu)
            {
                menu.SubmenuOpened += (_, _) =>
                    EditorPluginMenuBuilder.SyncSingleTopMenu(menu, location, this, Plugins, _shell, error => ShowErrorAsync(error));
            }
        }
    }

    internal async ValueTask ReleasePluginsAsync()
    {
        if (Plugins is not { } service) return;
        service.PluginsChanged -= OnPluginsChanged;
        service.SetUiServiceFactory(null);
        _shell?.PluginPanels.CloseAllFloatingWindows();
        _shell?.AttachPluginService(null);
        Plugins = null;
        RefreshPluginUiSurfaces();
        await service.DisposeAsync();
    }
}
