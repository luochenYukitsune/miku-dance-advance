// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

/// <summary>Application composition and local enablement preferences. The loader and its contracts
/// remain independent of the editor, scene clock, physics and rendering engines.</summary>
internal sealed class EditorPluginService : IAsyncDisposable
{
    internal const string CommandsCapability = PluginCapabilities.EditorCommands;
    internal const string StylesCapability = PluginCapabilities.RenderingStyles;
    internal static IReadOnlyList<string> BundledDefaultPluginIds { get; } =
    [
        "mda.style.star-rail",
        "mda.style.wuthering-waves",
        "mda.style.endfield"
    ];

    private static readonly PluginCapability[] HostCapabilities =
    [
        new(PluginCapabilities.WorkspaceRead),
        new(PluginCapabilities.WorkspaceScene),
        new(PluginCapabilities.WorkspaceMaterials),
        new(PluginCapabilities.WorkspaceAnimation),
        new(PluginCapabilities.WorkspaceLighting),
        new(PluginCapabilities.WorkspaceSettings),
        new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
        new(PluginCapabilities.EditorMenus, typeof(IPluginMenuContributor)),
        new(PluginCapabilities.EditorPanels, typeof(IPluginPanelProvider)),
        new(PluginCapabilities.EditorUi),
        new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider)),
        new(PluginCapabilities.RenderingPostProcess, typeof(IPostProcessEffectProvider)),
        new(PluginCapabilities.RenderingEnvironment, typeof(ISkyEnvironmentProvider)),
        new(PluginCapabilities.IoImporters, typeof(IPluginAssetImporter)),
        new(PluginCapabilities.IoExporters, typeof(IPluginAssetExporter)),
        new(PluginCapabilities.ExportFrameProcessors, typeof(IPluginExportFrameProcessor)),
        new(PluginCapabilities.ExportSinks, typeof(IPluginExportSinkProvider)),
        new(PluginCapabilities.EditorEvents),
        new(PluginCapabilities.StorageSettings),
        new(PluginCapabilities.StorageProject)
    ];

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> pluginUnloadTokens = new(StringComparer.Ordinal);
    private readonly object notifySync = new();
    private readonly object catalogLock = new();
    private readonly object workspaceSync = new();
    private readonly string preferencesPath;
    private readonly string[] roots;
    private readonly Func<PluginInfo, bool>? isDefaultPlugin;
    private readonly HashSet<string> disabledDefaults = new(StringComparer.Ordinal);
    private readonly PluginHostInfo hostInfo;
    private readonly string hostLanguage;
    private readonly bool tracksAppLanguage;
    private Func<PluginServiceScope, IEditorUiService>? uiServiceFactory;
    private EditorProjectWorkspace? attachedWorkspace;
    private int gateDepth;
    private bool pendingPluginsChanged;
    private bool preferencesBlocked;
    private bool initialized, disposed;
    private D3D12ViewStyleCatalog cachedStyleCatalog = D3D12ViewStyleCatalog.Empty;
    private string? cachedCatalogLanguage;
    private D3D12ViewPostProcessCatalog cachedPostProcessCatalog = D3D12ViewPostProcessCatalog.Empty;
    private string? cachedPostProcessCatalogLanguage;
    private D3D12ViewSkyCatalog cachedSkyCatalog = D3D12ViewSkyCatalog.Empty;
    private string? cachedSkyCatalogLanguage;

    internal PluginManager Manager { get; }
    internal PluginSettingsStore SettingsStore { get; }
    internal PluginEventBus EventBus { get; }
    internal string InstallationDirectory { get; }
    internal string SettingsDirectory { get; }
    internal string? Diagnostic { get; private set; }

    internal IReadOnlyList<PluginExtension<IPluginCommand>> Commands => Manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands);
    internal IReadOnlyList<PluginExtension<IPluginMenuContributor>> MenuContributors => Manager.Extensions.GetExtensions<IPluginMenuContributor>(PluginCapabilities.EditorMenus);
    internal IReadOnlyList<PluginExtension<IPluginPanelProvider>> PanelProviders => Manager.Extensions.GetExtensions<IPluginPanelProvider>(PluginCapabilities.EditorPanels);
    internal IReadOnlyList<PluginExtension<IRenderingStyleProvider>> Styles => Manager.Extensions.GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles);
    internal IReadOnlyList<PluginExtension<IPostProcessEffectProvider>> PostProcessEffects => Manager.Extensions.GetExtensions<IPostProcessEffectProvider>(PluginCapabilities.RenderingPostProcess);
    internal IReadOnlyList<PluginExtension<ISkyEnvironmentProvider>> SkyEnvironments => Manager.Extensions.GetExtensions<ISkyEnvironmentProvider>(PluginCapabilities.RenderingEnvironment);
    internal IReadOnlyList<PluginExtension<IPluginAssetImporter>> Importers => Manager.Extensions.GetExtensions<IPluginAssetImporter>(PluginCapabilities.IoImporters);
    internal IReadOnlyList<PluginExtension<IPluginAssetExporter>> Exporters => Manager.Extensions.GetExtensions<IPluginAssetExporter>(PluginCapabilities.IoExporters);
    internal IReadOnlyList<PluginExtension<IPluginExportFrameProcessor>> ExportFrameProcessors => Manager.Extensions.GetExtensions<IPluginExportFrameProcessor>(PluginCapabilities.ExportFrameProcessors);
    internal IReadOnlyList<PluginExtension<IPluginExportSinkProvider>> ExportSinkProviders => Manager.Extensions.GetExtensions<IPluginExportSinkProvider>(PluginCapabilities.ExportSinks);

    public event EventHandler? PluginsChanged;
    public string CurrentLanguage => tracksAppLanguage ? EditorLocalization.CurrentLanguage : hostLanguage;

    public D3D12ViewStyleCatalog CurrentStyleCatalog
    {
        get
        {
            string language = CurrentLanguage;
            lock (catalogLock)
            {
                if (string.Equals(cachedCatalogLanguage, language, StringComparison.Ordinal))
                    return cachedStyleCatalog;
            }
            return BuildActiveStyleCatalog(language);
        }
    }

    public D3D12ViewPostProcessCatalog CurrentPostProcessCatalog
    {
        get
        {
            string language = CurrentLanguage;
            lock (catalogLock)
            {
                if (string.Equals(cachedPostProcessCatalogLanguage, language, StringComparison.Ordinal))
                    return cachedPostProcessCatalog;
            }
            return BuildActivePostProcessCatalog(language);
        }
    }

    public D3D12ViewSkyCatalog CurrentSkyCatalog
    {
        get
        {
            string language = CurrentLanguage;
            lock (catalogLock)
            {
                if (string.Equals(cachedSkyCatalogLanguage, language, StringComparison.Ordinal))
                    return cachedSkyCatalog;
            }
            return BuildActiveSkyCatalog(language);
        }
    }

    internal EditorPluginService(
        string installationDirectory,
        string preferencesPath,
        PluginHostInfo host,
        IEnumerable<string>? additionalRoots = null,
        Func<PluginInfo, bool>? isDefaultPlugin = null,
        bool tracksAppLanguage = false,
        EditorProjectWorkspace? workspace = null,
        string? settingsDirectory = null,
        Func<PluginServiceScope, IEditorUiService>? uiServiceFactory = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        hostInfo = host;
        InstallationDirectory = Path.GetFullPath(installationDirectory);
        this.preferencesPath = Path.GetFullPath(preferencesPath);
        SettingsDirectory = string.IsNullOrWhiteSpace(settingsDirectory)
            ? Path.Combine(InstallationDirectory, "settings")
            : Path.GetFullPath(settingsDirectory);
        roots = new[] { InstallationDirectory }.Concat(additionalRoots ?? []).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        this.isDefaultPlugin = isDefaultPlugin;
        hostLanguage = string.IsNullOrWhiteSpace(host.Language) ? "zh-CN" : host.Language;
        this.tracksAppLanguage = tracksAppLanguage;
        this.uiServiceFactory = uiServiceFactory;
        attachedWorkspace = workspace;
        cachedCatalogLanguage = CurrentLanguage;
        cachedPostProcessCatalogLanguage = CurrentLanguage;
        cachedSkyCatalogLanguage = CurrentLanguage;

        SettingsStore = new PluginSettingsStore(SettingsDirectory);
        EventBus = new PluginEventBus(error => Diagnostic ??= $"{error.PluginId}: {error.Message}");
        var projectBackendProxy = new HostProjectStorageBackendProxy(this);

        var serviceRegistrations = new PluginServiceRegistration[]
        {
            new(
                typeof(IWorkspaceService),
                [
                    PluginCapabilities.WorkspaceRead,
                    PluginCapabilities.WorkspaceScene,
                    PluginCapabilities.WorkspaceMaterials,
                    PluginCapabilities.WorkspaceAnimation,
                    PluginCapabilities.WorkspaceLighting,
                    PluginCapabilities.WorkspaceSettings
                ],
                scope => new HostWorkspaceServiceProxy(this, scope),
                RequireAllCapabilities: false),
            new(
                typeof(IEditorUiService),
                [PluginCapabilities.EditorUi],
                scope => ResolveUiService(scope)),
            new(
                typeof(IPluginEventBus),
                [PluginCapabilities.EditorEvents],
                scope => EventBus.CreateScope(scope.PluginId)),
            new(
                typeof(IPluginSettingsStorage),
                [PluginCapabilities.StorageSettings],
                scope => SettingsStore.CreateScopedStorage(scope.PluginId)),
            new(
                typeof(IPluginProjectStorage),
                [PluginCapabilities.StorageProject],
                scope => new ScopedPluginProjectStorage(projectBackendProxy, scope.PluginId))
        };

        Manager = new PluginManager(
            host,
            HostCapabilities,
            serviceRegistrations,
            logSink: entry =>
            {
                if (entry.Level >= PluginLogLevel.Error)
                    Diagnostic ??= $"{entry.PluginId}: {entry.Message}";
            });
        Manager.PluginsChanged += OnManagerPluginsChanged;
    }

    internal static EditorPluginService CreateDefault()
    {
        Version version = Version.TryParse(EditorAboutInfo.Current.Version.Split('-', 2)[0], out var parsed) ? parsed : new(0, 1, 0);
        return CreateForDataDirectory(EditorUserDataPaths.Current.PluginDirectory, version, EditorLocalization.CurrentLanguage,
            tracksAppLanguage: true);
    }

    internal static EditorPluginService CreateForDataDirectory(string directory, Version version, string language,
        bool tracksAppLanguage = false) => new(
            Path.Combine(directory, "packages"),
            Path.Combine(directory, "grants.json"),
            new(version, PluginHostInfo.CurrentApiVersion, language),
            [Path.Combine(AppContext.BaseDirectory, "plugins")],
            EditorPluginAuthorization.IsBundled,
            tracksAppLanguage: tracksAppLanguage,
            settingsDirectory: Path.Combine(directory, "settings"));

    internal void AttachWorkspace(EditorProjectWorkspace? workspace)
    {
        lock (workspaceSync)
        {
            attachedWorkspace = workspace;
        }
    }

    internal void DetachWorkspace(EditorProjectWorkspace workspace)
    {
        lock (workspaceSync)
        {
            if (ReferenceEquals(attachedWorkspace, workspace))
                attachedWorkspace = null;
        }
    }

    internal void SetUiServiceFactory(Func<PluginServiceScope, IEditorUiService>? factory)
    {
        lock (workspaceSync)
            uiServiceFactory = factory;
    }

    private EditorProjectWorkspace? CurrentWorkspace
    {
        get
        {
            lock (workspaceSync) return attachedWorkspace;
        }
    }

    private IEditorUiService ResolveUiService(PluginServiceScope scope)
    {
        Func<PluginServiceScope, IEditorUiService>? factory;
        lock (workspaceSync) factory = uiServiceFactory;
        return factory?.Invoke(scope) ?? new HeadlessEditorUiService();
    }

    internal bool HasPostProcessEffect(string effectId)
    {
        if (string.IsNullOrWhiteSpace(effectId)) return false;
        foreach (var ext in PostProcessEffects)
        {
            IReadOnlyList<IPostProcessEffectDefinition>? effects;
            try { effects = ext.Value.GetEffects(); }
            catch { continue; }
            if (effects is null) continue;
            foreach (var effect in effects)
            {
                if (effect is not null && string.Equals(effect.EffectId, effectId, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    internal bool HasSkyEnvironment(string environmentId)
    {
        if (string.IsNullOrWhiteSpace(environmentId)) return false;
        foreach (var ext in SkyEnvironments)
        {
            IReadOnlyList<ISkyEnvironmentDefinition>? envs;
            try { envs = ext.Value.GetEnvironments(); }
            catch { continue; }
            if (envs is null) continue;
            foreach (var env in envs)
            {
                if (env is not null && string.Equals(env.EnvironmentId, environmentId, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private bool IsBundled(PluginInfo plugin) => isDefaultPlugin?.Invoke(plugin) == true;

    public bool IsBundledDefaultPlugin(string pluginId)
        => Manager.Plugins.Any(p => p.Id == pluginId && IsBundled(p));

    public D3D12ViewStyleCatalog BuildActiveStyleCatalog(string? language = null)
    {
        string effectiveLanguage = string.IsNullOrWhiteSpace(language) ? CurrentLanguage : language;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var definitions = new List<IRenderingStyleDefinition>();
        foreach (var provider in Styles)
        {
            IEnumerable<IRenderingStyleDefinition>? provided;
            try { provided = provider.Value.GetStyles(); }
            catch (Exception error)
            {
                Diagnostic ??= error.Message;
                continue;
            }
            if (provided is null) continue;
            foreach (var style in provided)
            {
                if (style is null) continue;
                try
                {
                    _ = new D3D12ViewStyleCatalog([style], effectiveLanguage);
                    if (seen.Add(style.StyleId))
                        definitions.Add(style);
                }
                catch (Exception error)
                {
                    Diagnostic ??= error.Message;
                }
            }
        }

        var catalog = new D3D12ViewStyleCatalog(definitions, effectiveLanguage);
        if (language is null || string.Equals(effectiveLanguage, CurrentLanguage, StringComparison.Ordinal))
        {
            lock (catalogLock)
            {
                cachedStyleCatalog = catalog;
                cachedCatalogLanguage = effectiveLanguage;
            }
        }
        return catalog;
    }

    public D3D12ViewPostProcessCatalog BuildActivePostProcessCatalog(string? language = null)
    {
        string effectiveLanguage = string.IsNullOrWhiteSpace(language) ? CurrentLanguage : language;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var definitions = new List<IPostProcessEffectDefinition>();
        foreach (var provider in PostProcessEffects)
        {
            IEnumerable<IPostProcessEffectDefinition>? provided;
            try { provided = provider.Value.GetEffects(); }
            catch (Exception error)
            {
                Diagnostic ??= error.Message;
                continue;
            }
            if (provided is null) continue;
            foreach (var effect in provided)
            {
                if (effect is null) continue;
                try
                {
                    _ = new D3D12ViewPostProcessCatalog([effect], effectiveLanguage);
                    if (seen.Add(effect.EffectId))
                        definitions.Add(effect);
                }
                catch (Exception error)
                {
                    Diagnostic ??= error.Message;
                }
            }
        }

        var catalog = new D3D12ViewPostProcessCatalog(definitions, effectiveLanguage);
        if (language is null || string.Equals(effectiveLanguage, CurrentLanguage, StringComparison.Ordinal))
        {
            lock (catalogLock)
            {
                cachedPostProcessCatalog = catalog;
                cachedPostProcessCatalogLanguage = effectiveLanguage;
            }
        }
        return catalog;
    }

    public D3D12ViewSkyCatalog BuildActiveSkyCatalog(string? language = null)
    {
        string effectiveLanguage = string.IsNullOrWhiteSpace(language) ? CurrentLanguage : language;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var definitions = new List<ISkyEnvironmentDefinition>();
        foreach (var provider in SkyEnvironments)
        {
            IEnumerable<ISkyEnvironmentDefinition>? provided;
            try { provided = provider.Value.GetEnvironments(); }
            catch (Exception error)
            {
                Diagnostic ??= error.Message;
                continue;
            }
            if (provided is null) continue;
            foreach (var env in provided)
            {
                if (env is null) continue;
                try
                {
                    _ = new D3D12ViewSkyCatalog([env], effectiveLanguage);
                    if (seen.Add(env.EnvironmentId))
                        definitions.Add(env);
                }
                catch (Exception error)
                {
                    Diagnostic ??= error.Message;
                }
            }
        }

        var catalog = new D3D12ViewSkyCatalog(definitions, effectiveLanguage);
        if (language is null || string.Equals(effectiveLanguage, CurrentLanguage, StringComparison.Ordinal))
        {
            lock (catalogLock)
            {
                cachedSkyCatalog = catalog;
                cachedSkyCatalogLanguage = effectiveLanguage;
            }
        }
        return catalog;
    }

    private void BuildAllActiveCatalogs()
    {
        BuildActiveStyleCatalog();
        BuildActivePostProcessCatalog();
        BuildActiveSkyCatalog();
    }

    public PluginInfo? FindPluginForStyle(string styleId)
    {
        if (string.IsNullOrWhiteSpace(styleId) || string.Equals(styleId, ViewStyleConstants.DefaultStyleId, StringComparison.Ordinal))
            return null;

        var byId = Manager.Plugins.ToDictionary(plugin => plugin.Id, StringComparer.Ordinal);
        foreach (var provider in Styles)
        {
            IEnumerable<IRenderingStyleDefinition>? provided;
            try { provided = provider.Value.GetStyles(); }
            catch { continue; }
            if (provided is null) continue;
            if (provided.Any(style => style is not null && string.Equals(style.StyleId, styleId, StringComparison.Ordinal))
                && byId.TryGetValue(provider.PluginId, out var activeMatch))
            {
                return activeMatch;
            }
        }

        return Manager.Plugins
            .Where(plugin => plugin.ProvidedStyles?.Any(provided => string.Equals(provided, styleId, StringComparison.Ordinal)) == true)
            .OrderBy(plugin => plugin.State switch
            {
                PluginState.Active => 0,
                PluginState.Disabled => 1,
                PluginState.Failed => 2,
                PluginState.Incompatible => 3,
                _ => 4
            })
            .ThenBy(plugin => plugin.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public Task<PluginOperationResult> EnablePluginAsync(string id, CancellationToken cancellationToken = default)
        => SetEnabledAsync(id, true, cancellationToken);

    public Task<PluginOperationResult> DisablePluginAsync(string id, CancellationToken cancellationToken = default)
        => SetEnabledAsync(id, false, cancellationToken);

    public async Task<PluginOperationResult> EnablePluginForStyleAsync(string styleId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(styleId) || string.Equals(styleId, ViewStyleConstants.DefaultStyleId, StringComparison.Ordinal))
            return new(true);

        var plugin = FindPluginForStyle(styleId);
        if (plugin is null)
            return new(false, EditorLocalization.Format("Mda.Text.Plugins.StyleProviderNotFound", styleId));

        if (plugin.State == PluginState.Active)
        {
            return BuildActiveStyleCatalog().FindStyle(styleId) is not null
                ? new(true)
                : new(false, plugin.Diagnostic ?? EditorLocalization.Format("Mda.Text.Plugins.StyleNotActivated", plugin.GetDisplayName(CurrentLanguage), styleId));
        }

        if (plugin.State == PluginState.Incompatible)
            return new(false, plugin.Diagnostic);

        return await EnablePluginAsync(plugin.Id, cancellationToken);
    }

    internal async Task InitializeAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        EnterGateScope();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (initialized) return;
            var discovery = await Task.Run(() => Manager.RefreshAsync(roots, token), token);
            if (!discovery.Succeeded) Diagnostic = discovery.Diagnostic;
            Enablement preferences;
            try { preferences = ReadPreferences(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                preferencesBlocked = true;
                Diagnostic = error.Message;
                initialized = true;
                return;
            }

            disabledDefaults.UnionWith(preferences.DisabledDefaults ?? []);
            await RestoreAsync(preferences.Enabled, token);
            SyncPluginUnloadTokensAfterChange();
            BuildAllActiveCatalogs();
            initialized = true;
        }
        finally
        {
            gate.Release();
            ExitGateScopeAndDispatch();
        }
    }

    private async Task RestoreAsync(Grant[] grants, CancellationToken token)
    {
        var approved = grants.ToDictionary(grant => grant.Id, StringComparer.Ordinal);
        bool MayStart(PluginInfo plugin)
        {
            if (plugin.Package is null) return false;
            // A default opt-out and a grant for another package with the same ID can coexist.
            if (IsBundled(plugin)) return !disabledDefaults.Contains(plugin.Id);
            return approved.TryGetValue(plugin.Id, out var grant) && !grant.FromBundle &&
                grant.Identity == EditorPluginAuthorization.Grant(plugin);
        }

        foreach (var plugin in Manager.Plugins)
        {
            if (plugin.State != PluginState.Disabled || !MayStart(plugin)) continue;
            token.ThrowIfCancellationRequested();
            ResetPluginUnloadToken(plugin.Id);
            var result = await Task.Run(() => Manager.EnableApprovedAsync(plugin.Id, MayStart, token), token);
            if (!result.Succeeded) Diagnostic = result.Diagnostic;
        }
    }

    internal async Task<PluginOperationResult> RefreshAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        EnterGateScope();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var discovery = await Task.Run(() => Manager.RefreshAsync(roots, preserveActive: true, token), token);
            if (discovery.Succeeded && !preferencesBlocked)
                await RestoreAsync([], token);
            SyncPluginUnloadTokensAfterChange();
            BuildAllActiveCatalogs();
            return discovery;
        }
        finally
        {
            gate.Release();
            ExitGateScopeAndDispatch();
        }
    }

    internal async Task<PluginOperationResult> ImportAsync(string archivePath, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        EnterGateScope();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // Include all roots: a bundled or manually installed plugin must not acquire
            // a second copy with the same identity through the import button.
            var reservedIds = Manager.Plugins.Select(plugin => plugin.Id).ToArray();
            var installed = await Task.Run(() => PluginPackageInstaller.InstallAsync(
                archivePath, InstallationDirectory, reservedIds, token), token);
            if (!installed.Succeeded) return new(false, installed.Diagnostic);
            var discovery = await Task.Run(() => Manager.RefreshAsync(roots, preserveActive: true, token), token);
            if (!discovery.Succeeded) return discovery;
            var plugin = Manager.Plugins.SingleOrDefault(value => value.Id == installed.PluginId);
            if (plugin?.State == PluginState.Incompatible)
                return new(false, plugin.Diagnostic);
            BuildAllActiveCatalogs();
            return new(true);
        }
        finally
        {
            gate.Release();
            ExitGateScopeAndDispatch();
        }
    }

    internal async Task<PluginOperationResult> SetEnabledAsync(string id, bool enabled, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        EnterGateScope();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (enabled)
                ResetPluginUnloadToken(id);
            else
                CancelPluginUnloadToken(id);
            var result = await Task.Run(() => enabled ? Manager.EnableAsync(id, token) : Manager.DisableAsync(id, token), token);
            // Explicit enablement includes dependencies. Only reconcile defaults after the
            // entire activation succeeds, so rollback cannot erase a user's opt-out.
            if (enabled && result.Succeeded && disabledDefaults.Count != 0)
            {
                foreach (var plugin in Manager.Plugins)
                    if (plugin.State == PluginState.Active && IsBundled(plugin))
                        disabledDefaults.Remove(plugin.Id);
            }
            else if (!enabled && IsBundledDefaultPlugin(id) &&
                !Manager.Plugins.Any(plugin => plugin.Id == id && plugin.State == PluginState.Active))
            {
                disabledDefaults.Add(id);
            }
            SyncPluginUnloadTokensAfterChange();
            BuildAllActiveCatalogs();
            // Even a failed Stop can withdraw registrations. Persist the actual remaining
            // active set, so a failed plugin is not silently reactivated at next startup.
            try { SaveEnabled(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Diagnostic = error.Message; return new(false, error.Message); }
            return result;
        }
        finally
        {
            gate.Release();
            ExitGateScopeAndDispatch();
        }
    }

    internal IEditorUiService? CreateUiServiceForPlugin(string pluginId)
    {
        var pluginInfo = Manager.Plugins.FirstOrDefault(p => string.Equals(p.Id, pluginId, StringComparison.Ordinal));
        if (pluginInfo?.Capabilities is { } caps && caps.Contains(PluginCapabilities.EditorUi, StringComparer.Ordinal))
        {
            Func<PluginServiceScope, IEditorUiService>? factory;
            lock (workspaceSync) factory = uiServiceFactory;
            var granted = caps as IReadOnlySet<string> ?? new HashSet<string>(caps, StringComparer.Ordinal);
            return factory?.Invoke(new PluginServiceScope(pluginId, hostInfo, granted)) ?? new HeadlessEditorUiService();
        }
        return null;
    }

    internal PluginCommandContext CreateCommandContext(
        string pluginId,
        EditorProjectWorkspace? workspaceOverride = null,
        IReadOnlyDictionary<string, string>? targetMetadata = null)
    {
        var selection = (workspaceOverride ?? CurrentWorkspace)?.CaptureSelectionSummary() ?? WorkspaceSelectionSummary.Empty;
        var ui = CreateUiServiceForPlugin(pluginId);
        return new PluginCommandContext(CurrentLanguage, selection, ui, targetMetadata);
    }

    internal Task<PluginCommandResult> RunCommandAsync(string pluginId, string registrationId, CancellationToken token = default)
        => RunCommandAsync(pluginId, registrationId, CreateCommandContext(pluginId), token);

    internal CancellationToken GetPluginUnloadToken(string pluginId)
    {
        if (disposed || string.IsNullOrWhiteSpace(pluginId))
            return new CancellationToken(canceled: true);
        return pluginUnloadTokens.GetOrAdd(pluginId, static _ => new CancellationTokenSource()).Token;
    }

    private void ResetPluginUnloadToken(string pluginId)
    {
        if (!string.IsNullOrWhiteSpace(pluginId))
            pluginUnloadTokens[pluginId] = new CancellationTokenSource();
    }

    private void CancelPluginUnloadToken(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return;
        var cts = pluginUnloadTokens.GetOrAdd(pluginId, static _ => new CancellationTokenSource());
        try { cts.Cancel(); } catch { }
    }

    private void SyncPluginUnloadTokensAfterChange()
    {
        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plugin in Manager.Plugins)
        {
            if (plugin.State == PluginState.Active)
            {
                activeIds.Add(plugin.Id);
                if (pluginUnloadTokens.TryGetValue(plugin.Id, out var existing) && existing.IsCancellationRequested)
                    pluginUnloadTokens.TryUpdate(plugin.Id, new CancellationTokenSource(), existing);
            }
            else if (pluginUnloadTokens.TryGetValue(plugin.Id, out var stale) && !stale.IsCancellationRequested)
            {
                try { stale.Cancel(); } catch { }
            }
        }
    }

    internal async Task<PluginCommandResult> RunCommandAsync(
        string pluginId,
        string registrationId,
        PluginCommandContext context,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        PluginExtension<IPluginCommand> command;
        CancellationToken unloadToken;
        await gate.WaitAsync(token);
        EnterGateScope();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            command = Commands.SingleOrDefault(value => value.PluginId == pluginId && value.RegistrationId == registrationId)
                ?? throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Plugins.CommandUnavailable"));
            unloadToken = GetPluginUnloadToken(pluginId);
        }
        finally
        {
            gate.Release();
            ExitGateScopeAndDispatch();
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, unloadToken);
        return await Task.Run(async () => await command.Value.ExecuteAsync(context, linkedCts.Token), linkedCts.Token);
    }

    private void OnManagerPluginsChanged(object? sender, EventArgs e)
    {
        BuildAllActiveCatalogs();
        CurrentWorkspace?.InvalidateWorkspaceSnapshot();
        lock (notifySync)
        {
            if (gateDepth > 0)
            {
                pendingPluginsChanged = true;
                return;
            }
        }
        PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void EnterGateScope()
    {
        lock (notifySync) gateDepth++;
    }

    private void ExitGateScopeAndDispatch()
    {
        bool raise;
        lock (notifySync)
        {
            gateDepth--;
            raise = gateDepth == 0 && pendingPluginsChanged;
            if (raise) pendingPluginsChanged = false;
        }
        if (raise) PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private const int PreferenceSchema = 2;
    private const int MaximumPreferenceBytes = 512 * 1024;
    // Keep the full active list without turning a build's defaults into portable user consent.
    private sealed record Grant(string Id, string Identity,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool FromBundle = false);

    private Enablement ReadPreferences()
    {
        if (!File.Exists(preferencesPath)) return new(PreferenceSchema, [], null);
        using var input = File.OpenRead(preferencesPath);
        if (input.Length > MaximumPreferenceBytes) throw new InvalidDataException("Plugin preferences exceed the supported size.");
        var data = JsonSerializer.Deserialize<Enablement>(input, JsonOptions) ?? throw new InvalidDataException("Plugin preferences are empty.");
        if (data.SchemaVersion != PreferenceSchema || data.Enabled is null || data.Enabled.Length > 1024
            || data.Enabled.Any(grant => grant is null || string.IsNullOrWhiteSpace(grant.Id) || grant.Id.Length > 128
                || grant.Identity is not { Length: 64 } || !grant.Identity.All(char.IsAsciiHexDigit))
            || data.Enabled.DistinctBy(grant => grant.Id, StringComparer.Ordinal).Count() != data.Enabled.Length)
            throw new InvalidDataException("Plugin enablement preferences are invalid.");
        if (data.DisabledDefaults is not null && (data.DisabledDefaults.Length > 1024
            || data.DisabledDefaults.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 128)
            || data.DisabledDefaults.Distinct(StringComparer.Ordinal).Count() != data.DisabledDefaults.Length))
            throw new InvalidDataException("Plugin enablement preferences are invalid.");
        return data;
    }

    private void SaveEnabled()
    {
        string[]? disabled = disabledDefaults.Count == 0
            ? null
            : disabledDefaults.Order(StringComparer.Ordinal).ToArray();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Enablement(PreferenceSchema,
            Manager.Plugins.Where(plugin => plugin.State == PluginState.Active)
                .OrderBy(plugin => plugin.Id, StringComparer.Ordinal)
                .Select(plugin => new Grant(plugin.Id, EditorPluginAuthorization.Grant(plugin), IsBundled(plugin))).ToArray(),
            disabled), JsonOptions);
        string directory = Path.GetDirectoryName(preferencesPath)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, ".enabled-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { output.Write(bytes); output.Flush(true); }
            File.Move(temporary, preferencesPath, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed record Enablement(
        int SchemaVersion,
        Grant[] Enabled,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? DisabledDefaults = null);

    private static readonly JsonSerializerOptions JsonOptions = new()
    { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, WriteIndented = true };

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        EnterGateScope();
        try
        {
            if (disposed) return;
            disposed = true;
            foreach (var cts in pluginUnloadTokens.Values)
            {
                try { cts.Cancel(); } catch { }
            }
            Manager.PluginsChanged -= OnManagerPluginsChanged;
            await Task.Run(async () => await Manager.DisposeAsync());
            await EventBus.DisposeAsync();
        }
        finally
        {
            gate.Release();
            ExitGateScopeAndDispatch();
        }
    }

    private sealed class HostWorkspaceServiceProxy(EditorPluginService host, PluginServiceScope scope) : IWorkspaceService
    {
        private IWorkspaceService ResolveTarget()
        {
            var workspace = host.CurrentWorkspace
                ?? throw new InvalidOperationException("No editor workspace is currently attached to the plugin host.");
            return workspace.CreateScopedWorkspaceService(scope);
        }

        public Task<WorkspaceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
            => ResolveTarget().GetSnapshotAsync(cancellationToken);

        public Task<ActorMotionSnapshot> GetActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default)
            => ResolveTarget().GetActorMotionAsync(objectId, cancellationToken);

        public Task<SceneTracksSnapshot> GetSceneTracksAsync(CancellationToken cancellationToken = default)
            => ResolveTarget().GetSceneTracksAsync(cancellationToken);

        public Task<WorkspaceEditResult> EditAsync(string undoDescription, Func<IWorkspaceTransaction, ValueTask> action, CancellationToken cancellationToken = default)
            => ResolveTarget().EditAsync(undoDescription, action, cancellationToken);

        public Task SeekAsync(double frame, bool runPhysicsPreRoll = true, CancellationToken cancellationToken = default)
            => ResolveTarget().SeekAsync(frame, runPhysicsPreRoll, cancellationToken);
    }

    private sealed class HostProjectStorageBackendProxy(EditorPluginService host) : IPluginProjectStorageBackend
    {
        private readonly EditorProjectWorkspace.WorkspacePluginStorageBackend detachedFallback = new();

        private IPluginProjectStorageBackend Current => host.CurrentWorkspace?.PluginStorageBackend ?? detachedFallback;

        public Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default)
            => Current.ReadOptionalExtensionJsonAsync(fullKey, cancellationToken);

        public Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default)
            => Current.WriteOptionalExtensionJsonAsync(fullKey, json, cancellationToken);

        public Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default)
            => Current.RemoveOptionalExtensionAsync(fullKey, cancellationToken);

        public Task<IReadOnlyList<string>> ListOptionalExtensionKeysAsync(CancellationToken cancellationToken = default)
            => Current.ListOptionalExtensionKeysAsync(cancellationToken);

        public Task<byte[]?> ReadAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
            => Current.ReadAdditionalResourceAsync(fullPath, cancellationToken);

        public Task WriteAdditionalResourceAsync(string fullPath, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
            => Current.WriteAdditionalResourceAsync(fullPath, data, cancellationToken);

        public Task<bool> RemoveAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
            => Current.RemoveAdditionalResourceAsync(fullPath, cancellationToken);

        public Task<IReadOnlyList<string>> ListAdditionalResourcePathsAsync(CancellationToken cancellationToken = default)
            => Current.ListAdditionalResourcePathsAsync(cancellationToken);
    }

    private sealed class HeadlessEditorUiService : IEditorUiService
    {
        public Task<PluginFormResult?> ShowFormAsync(PluginFormRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<PluginFormResult?>(null);

        public Task<IReadOnlyList<string>?> PickOpenFilesAsync(PluginFilePickerOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>?>(null);

        public Task<string?> PickSaveFileAsync(PluginSaveFilePickerOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task<string?> PickFolderAsync(PluginFolderPickerOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>(null);

        public Task<T> RunWithProgressAsync<T>(LocalizedText title, Func<IPluginProgressReporter, CancellationToken, Task<T>> work, bool isCancellable = true, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            return work(NoopProgressReporter.Instance, cancellationToken);
        }

        public void NotifyStatus(LocalizedText message, PluginNotificationSeverity severity = PluginNotificationSeverity.Info)
        { }

        private sealed class NoopProgressReporter : IPluginProgressReporter
        {
            public static readonly NoopProgressReporter Instance = new();
            public void Report(double? progress, LocalizedText? statusMessage = null) { }
        }
    }
}
