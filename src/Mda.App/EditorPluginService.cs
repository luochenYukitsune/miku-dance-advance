// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Plugins.Isolation;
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
        new(PluginCapabilities.RequestPng),
        new(PluginCapabilities.ExportSinks, typeof(IPluginExportSinkProvider)),
        new(PluginCapabilities.EditorEvents),
        new(PluginCapabilities.StorageSettings),
        new(PluginCapabilities.StorageProject)
    ];

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object unloadTokenSync = new();
    private readonly Dictionary<string, CancellationTokenSource> pluginUnloadTokens = new(StringComparer.Ordinal);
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
    private ProjectStorageBinding? storageBinding;
    private int gateDepth;
    private bool pendingPluginsChanged;
    private bool preferencesBlocked;
    private bool lastDiagnosticFromPreferences;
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
            if (Volatile.Read(ref disposed))
                return D3D12ViewStyleCatalog.Empty;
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
            if (Volatile.Read(ref disposed))
                return D3D12ViewPostProcessCatalog.Empty;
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
            if (Volatile.Read(ref disposed))
                return D3D12ViewSkyCatalog.Empty;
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
        Func<PluginServiceScope, IEditorUiService>? uiServiceFactory = null,
        IsolatedPluginWorkerLaunchSpec? defaultWorker = null)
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
                typeof(IPluginPngExportService),
                [PluginCapabilities.RequestPng],
                scope => new PngRequests(this, scope.PluginId, GetPluginUnloadToken(scope.PluginId))),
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
                scope => new HostProjectStorage(this, scope.PluginId))
        };

        Manager = new PluginManager(
            host,
            HostCapabilities,
            serviceRegistrations,
            logSink: entry =>
            {
                if (entry.Level >= PluginLogLevel.Error)
                    Diagnostic ??= $"{entry.PluginId}: {entry.Message}";
            }) { DefaultWorker = defaultWorker };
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
            settingsDirectory: Path.Combine(directory, "settings"),
            defaultWorker: IsolatedPluginWorkerLaunchSpec.ForAppDirectory(AppContext.BaseDirectory, "Mda.App"));

    internal void AttachWorkspace(EditorProjectWorkspace? workspace)
    {
        lock (workspaceSync)
        {
            if (!ReferenceEquals(attachedWorkspace, workspace))
            {
                storageBinding = null;
                attachedWorkspace = workspace;
            }
        }
    }

    internal void DetachWorkspace(EditorProjectWorkspace workspace)
    {
        lock (workspaceSync)
        {
            if (ReferenceEquals(attachedWorkspace, workspace))
            {
                storageBinding = null;
                attachedWorkspace = null;
            }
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
        if (Volatile.Read(ref disposed))
            return D3D12ViewStyleCatalog.Empty;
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
                if (Volatile.Read(ref disposed))
                    return D3D12ViewStyleCatalog.Empty;
                cachedStyleCatalog = catalog;
                cachedCatalogLanguage = effectiveLanguage;
            }
        }
        return Volatile.Read(ref disposed) ? D3D12ViewStyleCatalog.Empty : catalog;
    }

    public D3D12ViewPostProcessCatalog BuildActivePostProcessCatalog(string? language = null)
    {
        if (Volatile.Read(ref disposed))
            return D3D12ViewPostProcessCatalog.Empty;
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
                if (Volatile.Read(ref disposed))
                    return D3D12ViewPostProcessCatalog.Empty;
                cachedPostProcessCatalog = catalog;
                cachedPostProcessCatalogLanguage = effectiveLanguage;
            }
        }
        return Volatile.Read(ref disposed) ? D3D12ViewPostProcessCatalog.Empty : catalog;
    }

    public D3D12ViewSkyCatalog BuildActiveSkyCatalog(string? language = null)
    {
        if (Volatile.Read(ref disposed))
            return D3D12ViewSkyCatalog.Empty;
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
                if (Volatile.Read(ref disposed))
                    return D3D12ViewSkyCatalog.Empty;
                cachedSkyCatalog = catalog;
                cachedSkyCatalogLanguage = effectiveLanguage;
            }
        }
        return Volatile.Read(ref disposed) ? D3D12ViewSkyCatalog.Empty : catalog;
    }

    private void BuildAllActiveCatalogs()
    {
        BuildActiveStyleCatalog();
        BuildActivePostProcessCatalog();
        BuildActiveSkyCatalog();
    }

    private void ClearCachedCatalogs()
    {
        lock (catalogLock)
        {
            cachedStyleCatalog = D3D12ViewStyleCatalog.Empty;
            cachedCatalogLanguage = null;
            cachedPostProcessCatalog = D3D12ViewPostProcessCatalog.Empty;
            cachedPostProcessCatalogLanguage = null;
            cachedSkyCatalog = D3D12ViewSkyCatalog.Empty;
            cachedSkyCatalogLanguage = null;
        }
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

    private bool RequiresInProcessConsent(PluginInfo plugin) =>
        Manager.DefaultWorker is not null && !IsBundled(plugin) && !Manager.RunsInWorker(plugin);

    private string GrantIdentity(PluginInfo plugin) =>
        EditorPluginAuthorization.Grant(plugin, RequiresInProcessConsent(plugin));

    internal async Task<PluginOperationResult> EnableFromWindowAsync(
        PluginInfo selected, Func<PluginInfo, Task<bool>> confirmInProcess, CancellationToken token = default)
    {
        if (selected.Package is null || selected.State == PluginState.Incompatible)
            return new(false, selected.Diagnostic);

        // Prompt outside the lifecycle gate. Revalidate the selected bytes when entering it.
        string approval = GrantIdentity(selected);
        if (RequiresInProcessConsent(selected) && !await confirmInProcess(selected))
            return new(false, EditorLocalization.Text("Mda.Text.Plugins.ApprovalDeclined"));

        return await SetEnabledAsync(selected.Id, true, token, approval);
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
                lastDiagnosticFromPreferences = true;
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
                grant.Identity == GrantIdentity(plugin);
        }

        foreach (var plugin in Manager.Plugins)
        {
            if (plugin.State != PluginState.Disabled || !MayStart(plugin)) continue;
            token.ThrowIfCancellationRequested();
            EnsureActivePluginUnloadToken(plugin.Id);
            try
            {
                var result = await Task.Run(() => Manager.EnableApprovedAsync(plugin.Id, MayStart, token), token);
                if (!result.Succeeded)
                {
                    Diagnostic = result.Diagnostic;
                    SyncPluginUnloadTokensAfterChange();
                }
            }
            catch
            {
                SyncPluginUnloadTokensAfterChange();
                throw;
            }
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

            bool committed = false;
            try
            {
                var discovery = await Task.Run(() => Manager.RefreshAsync(roots, preserveActive: true, token), token);
                if (!discovery.Succeeded)
                {
                    var rollbackDiagnostic = await RollbackImportAndRefreshAsync(installed.Directory);
                    return new(false, CombineDiagnostics(discovery.Diagnostic, rollbackDiagnostic));
                }

                var plugin = Manager.Plugins.SingleOrDefault(value => value.Id == installed.PluginId);
                if (plugin is null || plugin.State == PluginState.Incompatible)
                {
                    var reason = plugin?.Diagnostic
                        ?? $"Imported plugin '{installed.PluginId}' could not be discovered after installation.";
                    var rollbackDiagnostic = await RollbackImportAndRefreshAsync(installed.Directory);
                    return new(false, CombineDiagnostics(reason, rollbackDiagnostic));
                }

                committed = true;
                BuildAllActiveCatalogs();
                return new(true);
            }
            catch
            {
                if (!committed)
                {
                    try { await RollbackImportAndRefreshAsync(installed.Directory); }
                    catch { }
                }
                throw;
            }
        }
        finally
        {
            gate.Release();
            ExitGateScopeAndDispatch();
        }
    }

    private async Task<string?> RollbackImportAndRefreshAsync(string? installedDirectory)
    {
        var cleanupDiagnostic = TryRollbackImportedDirectory(installedDirectory);
        var refresh = await Task.Run(() => Manager.RefreshAsync(roots, preserveActive: true, CancellationToken.None));
        SyncPluginUnloadTokensAfterChange();
        BuildAllActiveCatalogs();
        return CombineDiagnostics(cleanupDiagnostic, refresh.Succeeded ? null : refresh.Diagnostic);
    }

    private string? TryRollbackImportedDirectory(string? installedDirectory)
    {
        if (string.IsNullOrWhiteSpace(installedDirectory))
            return null;
        try
        {
            var verified = Path.TrimEndingDirectorySeparator(
                PluginPaths.RequireContainedFile(InstallationDirectory, installedDirectory));
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(InstallationDirectory));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.GetDirectoryName(verified), root, comparison))
                throw new InvalidDataException("Imported plugin cleanup path must be a direct child of the installation directory.");
            if (!Directory.Exists(verified))
                return null;

            var pending = new Stack<string>();
            pending.Push(verified);
            while (pending.TryPop(out var current))
            {
                foreach (var child in Directory.EnumerateFileSystemEntries(current))
                {
                    var checkedChild = PluginPaths.RequireContainedFile(verified, child);
                    if ((File.GetAttributes(checkedChild) & FileAttributes.Directory) != 0)
                        pending.Push(checkedChild);
                }
            }

            Directory.Delete(verified, recursive: true);
            return null;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return $"Import rollback cleanup failed: {error.Message}";
        }
    }

    private static string? CombineDiagnostics(string? first, string? second) =>
        string.IsNullOrWhiteSpace(first) ? second
        : string.IsNullOrWhiteSpace(second) ? first
        : $"{first} {second}";

    internal Task<PluginOperationResult> SetEnabledAsync(string id, bool enabled, CancellationToken token = default)
        => SetEnabledAsync(id, enabled, token, null);

    private async Task<PluginOperationResult> ActivateAsync(string id, string? approval, CancellationToken token)
    {
        if (Manager.DefaultWorker is null)
            return await Manager.EnableAsync(id, token).ConfigureAwait(false);

        string? blocked = null;
        bool Approved(PluginInfo plugin)
        {
            if (plugin.Id == id && approval is not null)
                return GrantIdentity(plugin) == approval;
            // Never let a dependency acquire in-process permission via its consumer.
            if (plugin.State == PluginState.Active || !RequiresInProcessConsent(plugin))
                return true;
            blocked = plugin.Id;
            return false;
        }

        var result = await Manager.EnableApprovedAsync(id, Approved, token).ConfigureAwait(false);
        return blocked is null ? result : new(false, EditorLocalization.Format("Mda.Text.Plugins.ApprovalNeeded", blocked));
    }

    private async Task<PluginOperationResult> SetEnabledAsync(
        string id, bool enabled, CancellationToken token, string? approval)
    {
        await gate.WaitAsync(token);
        EnterGateScope();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bool wasActive = Manager.Plugins.Any(plugin => plugin.Id == id && plugin.State == PluginState.Active);
            if (enabled)
                EnsureActivePluginUnloadToken(id);
            // Defer unload token cancellation until Manager.DisableAsync completes so an
            // active-dependent rejection never cancels in-flight tokens of a still-active plugin.
            // Contract: plugin StopAsync implementations must not block waiting on this host
            // unload token; it fires immediately after Manager.DisableAsync removes the plugin.
            PluginOperationResult result;
            try
            {
                result = await Task.Run(() => enabled ? ActivateAsync(id, approval, token) : Manager.DisableAsync(id, token), token);
            }
            catch
            {
                SyncPluginUnloadTokensAfterChange();
                throw;
            }
            // Explicit enablement includes dependencies. Only reconcile defaults after the
            // entire activation succeeds, so rollback cannot erase a user's opt-out.
            bool isActiveAfter = Manager.Plugins.Any(plugin => plugin.Id == id && plugin.State == PluginState.Active);
            if (enabled && result.Succeeded && disabledDefaults.Count != 0)
            {
                foreach (var plugin in Manager.Plugins)
                    if (plugin.State == PluginState.Active && IsBundled(plugin))
                        disabledDefaults.Remove(plugin.Id);
            }
            else if (!enabled && IsBundledDefaultPlugin(id) && !isActiveAfter)
            {
                disabledDefaults.Add(id);
            }
            SyncPluginUnloadTokensAfterChange();
            BuildAllActiveCatalogs();
            // Never overwrite grants.json or clear preferencesBlocked when an operation failed
            // under a blocked preference state, and avoid pointless writes on failed enables or
            // rejected disables. Even a failed Stop can withdraw registrations when !preferencesBlocked;
            // persist the remaining active set only when deactivation actually removed the active plugin.
            bool shouldSave = result.Succeeded || (!preferencesBlocked && !enabled && wasActive && !isActiveAfter);
            if (shouldSave)
            {
                bool wasBlocked = preferencesBlocked;
                try
                {
                    SaveEnabled();
                    if (result.Succeeded && (wasBlocked || lastDiagnosticFromPreferences))
                    {
                        Diagnostic = null;
                        lastDiagnosticFromPreferences = false;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    var combined = CombineDiagnostics(result.Succeeded ? null : result.Diagnostic, error.Message);
                    Diagnostic = combined;
                    lastDiagnosticFromPreferences = true;
                    return new(false, combined);
                }
            }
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
        if (string.IsNullOrWhiteSpace(pluginId))
            return new CancellationToken(canceled: true);
        lock (unloadTokenSync)
        {
            if (Volatile.Read(ref disposed))
                return new CancellationToken(canceled: true);
            return pluginUnloadTokens.TryGetValue(pluginId, out var cts)
                ? cts.Token
                : new CancellationToken(canceled: true);
        }
    }

    private void EnsureActivePluginUnloadToken(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return;
        CancellationTokenSource? replaced = null;
        lock (unloadTokenSync)
        {
            if (Volatile.Read(ref disposed))
                return;
            if (!pluginUnloadTokens.TryGetValue(pluginId, out var existing))
            {
                pluginUnloadTokens[pluginId] = new CancellationTokenSource();
            }
            else if (existing.IsCancellationRequested)
            {
                pluginUnloadTokens[pluginId] = new CancellationTokenSource();
                replaced = existing;
            }
        }
        if (replaced is not null)
        {
            try { replaced.Dispose(); } catch { }
        }
    }

    private void SyncPluginUnloadTokensAfterChange()
    {
        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plugin in Manager.Plugins)
        {
            if (plugin.State == PluginState.Active)
                activeIds.Add(plugin.Id);
        }

        List<CancellationTokenSource>? toCancelAndDispose = null;
        List<CancellationTokenSource>? toDisposeOnly = null;
        lock (unloadTokenSync)
        {
            if (Volatile.Read(ref disposed))
                return;

            foreach (var activeId in activeIds)
            {
                if (!pluginUnloadTokens.TryGetValue(activeId, out var existing))
                {
                    pluginUnloadTokens[activeId] = new CancellationTokenSource();
                }
                else if (existing.IsCancellationRequested)
                {
                    pluginUnloadTokens[activeId] = new CancellationTokenSource();
                    (toDisposeOnly ??= []).Add(existing);
                }
            }

            List<string>? inactiveKeys = null;
            foreach (var (pluginId, cts) in pluginUnloadTokens)
            {
                if (!activeIds.Contains(pluginId))
                {
                    (inactiveKeys ??= []).Add(pluginId);
                    (toCancelAndDispose ??= []).Add(cts);
                }
            }

            if (inactiveKeys is not null)
            {
                foreach (var pluginId in inactiveKeys)
                    pluginUnloadTokens.Remove(pluginId);
            }
        }

        if (toCancelAndDispose is not null)
        {
            foreach (var cts in toCancelAndDispose)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
        }

        if (toDisposeOnly is not null)
        {
            foreach (var cts in toDisposeOnly)
            {
                try { cts.Dispose(); } catch { }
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
        CancellationTokenSource linkedCts;
        await gate.WaitAsync(token);
        EnterGateScope();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            command = Commands.SingleOrDefault(value => value.PluginId == pluginId && value.RegistrationId == registrationId)
                ?? throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Plugins.CommandUnavailable"));
            var unloadToken = GetPluginUnloadToken(pluginId);
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token, unloadToken);
        }
        finally
        {
            gate.Release();
            ExitGateScopeAndDispatch();
        }

        using (linkedCts)
            return await Task.Run(async () => await command.Value.ExecuteAsync(context, linkedCts.Token), linkedCts.Token);
    }

    private void OnManagerPluginsChanged(object? sender, EventArgs e)
    {
        SyncPluginUnloadTokensAfterChange();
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
        PluginPaths.RequireNoReparsePoints(preferencesPath);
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
                .Select(plugin => new Grant(plugin.Id, GrantIdentity(plugin), IsBundled(plugin))).ToArray(),
            disabled), JsonOptions);
        string directory = Path.GetDirectoryName(preferencesPath)
            ?? throw new InvalidDataException("Plugin preferences path must include a parent directory.");
        PluginPaths.RequireNoReparsePoints(preferencesPath);
        Directory.CreateDirectory(directory);
        PluginPaths.RequireContainedFile(directory, preferencesPath);
        string? temporary = PluginPaths.RequireContainedFile(
            directory,
            Path.Combine(directory, ".enabled-" + Guid.NewGuid().ToString("N") + ".tmp"));
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { output.Write(bytes); output.Flush(true); }
            File.Move(temporary, preferencesPath, true);
            temporary = null;
            preferencesBlocked = false;
        }
        finally
        {
            if (temporary is not null && File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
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
            if (Volatile.Read(ref disposed)) return;
            Volatile.Write(ref disposed, true);
            List<CancellationTokenSource> toDispose;
            lock (unloadTokenSync)
            {
                toDispose = [.. pluginUnloadTokens.Values];
                pluginUnloadTokens.Clear();
            }
            foreach (var cts in toDispose)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }
            Manager.PluginsChanged -= OnManagerPluginsChanged;
            try
            {
                await Task.Run(async () => await Manager.DisposeAsync());
            }
            finally
            {
                ClearCachedCatalogs();
                try { await EventBus.DisposeAsync(); }
                finally
                {
                    lock (notifySync)
                    {
                        pendingPluginsChanged = false;
                    }
                }
            }
        }
        finally
        {
            gate.Release();
            ExitGateScopeAndDispatch();
        }
    }

    private sealed class PngRequests(EditorPluginService owner, string id, CancellationToken unloaded)
        : IPluginPngExportService
    {
        public async ValueTask<PluginPngResult> RequestAsync(Guid requestId, uint frame, CancellationToken cancellationToken)
        {
            if (requestId == Guid.Empty || unloaded.IsCancellationRequested ||
                owner.CurrentWorkspace is not { PluginPngHost: { } host } workspace ||
                !ReferenceEquals(workspace.PluginService, owner))
                return PluginPngResult.Denied;

            var plugin = owner.Manager.Plugins.SingleOrDefault(p => p.Id == id && p.State == PluginState.Active);
            if (plugin?.Package is not { } package) return PluginPngResult.Denied;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, unloaded);
            return await host.RequestAsync(id, package.Digest, requestId, frame,
                () => ReferenceEquals(workspace.PluginService, owner) && ReferenceEquals(owner.CurrentWorkspace, workspace) &&
                      owner.Manager.Plugins.Any(p => p.Id == id && p.State == PluginState.Active &&
                          p.Package?.Digest == package.Digest), linked.Token).ConfigureAwait(false);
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

    // Resolve once at the public call boundary, before the scoped store can queue for its manifest gate.
    // Each attachment shares one binding across plugins. Never hold workspaceSync across storage or callbacks.
    private ProjectStorageBinding CaptureStorage()
    {
        lock (workspaceSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
            var backend = attachedWorkspace?.PluginStorageBackend ?? throw StorageChanged();
            if (!ReferenceEquals(storageBinding?.Backend, backend))
                storageBinding = new ProjectStorageBinding(this, backend);
            return storageBinding;
        }
    }

    private static InvalidOperationException StorageChanged() =>
        new(EditorLocalization.Text("Mda.Text.Plugins.StorageChanged"));

    internal sealed class HostProjectStorage(EditorPluginService host, string pluginId) : IPluginProjectStorage, IDisposable
    {
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProjectStorageBinding, ScopedPluginProjectStorage> scopes = new();
        private volatile bool disposed;

        internal ScopedPluginProjectStorage Capture()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return scopes.GetValue(host.CaptureStorage(), binding => new ScopedPluginProjectStorage(binding, pluginId));
        }

        public Task<string?> ReadExtensionJsonAsync(string key, CancellationToken cancellationToken = default)
            => Capture().ReadExtensionJsonAsync(key, cancellationToken);

        public Task WriteExtensionJsonAsync(string key, string json, bool isModernExclusive = false, CancellationToken cancellationToken = default)
            => Capture().WriteExtensionJsonAsync(key, json, isModernExclusive, cancellationToken);

        public Task<bool> RemoveExtensionAsync(string key, CancellationToken cancellationToken = default)
            => Capture().RemoveExtensionAsync(key, cancellationToken);

        public Task<IReadOnlyList<string>> ListExtensionKeysAsync(CancellationToken cancellationToken = default)
            => Capture().ListExtensionKeysAsync(cancellationToken);

        public Task<byte[]?> ReadResourceAsync(string relativePath, CancellationToken cancellationToken = default)
            => Capture().ReadResourceAsync(relativePath, cancellationToken);

        public Task WriteResourceAsync(string relativePath, ReadOnlyMemory<byte> data, bool isModernExclusive = false, CancellationToken cancellationToken = default)
            => Capture().WriteResourceAsync(relativePath, data, isModernExclusive, cancellationToken);

        public Task<bool> RemoveResourceAsync(string relativePath, CancellationToken cancellationToken = default)
            => Capture().RemoveResourceAsync(relativePath, cancellationToken);

        public Task<IReadOnlyList<string>> ListResourcePathsAsync(CancellationToken cancellationToken = default)
            => Capture().ListResourcePathsAsync(cancellationToken);

        public void Dispose() => disposed = true;
    }

    private sealed class ProjectStorageBinding(EditorPluginService host, WorkspacePluginStorageBackend backend)
        : ITransactionalPluginProjectStorageBackend
    {
        internal WorkspacePluginStorageBackend Backend { get; } = backend;

        private void RequireCurrent()
        {
            lock (host.workspaceSync)
            {
                if (!ReferenceEquals(host.storageBinding, this) || Volatile.Read(ref host.disposed))
                    throw StorageChanged();
            }
        }

        private WorkspacePluginStorageBackend Current
        {
            get
            {
                RequireCurrent();
                return Backend;
            }
        }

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

        public Task ApplyBatchAsync(PluginProjectStorageBatch batch, CancellationToken cancellationToken = default)
            => Backend.ApplyBatchAsync(batch, RequireCurrent, cancellationToken);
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
