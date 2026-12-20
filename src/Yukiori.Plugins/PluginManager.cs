// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Yukiori.Plugins.Isolation;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

/// <summary>Discovers disabled plugins and owns their serialized, explicit lifecycle.</summary>
/// <remarks>
/// Discovery reads manifests only from immediate child directories of the supplied roots.
/// Refresh normally requires disabled plugins. An explicit preserving refresh retains
/// unchanged active instances and rejects discovery changes that would replace them.
/// Plugins execute with the host process's permissions. This is not a security sandbox.
/// </remarks>
public sealed partial class PluginManager : IAsyncDisposable
{
    private static readonly HashSet<string> KnownCapabilities = new(PluginCapabilities.All, StringComparer.Ordinal);
    private readonly PluginHostInfo _host;
    private readonly IReadOnlyDictionary<string, PluginCapability> _capabilities;
    private readonly IReadOnlyDictionary<Type, PluginServiceRegistration> _serviceRegistrations;
    private readonly IReadOnlyDictionary<string, Assembly> _sharedAssemblies;
    private readonly Action<PluginLogEntry>? _logSink;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly PluginExtensionRegistry _registry = new();
    private readonly List<Entry> _activationOrder = [];
    private List<Entry> _entries = [];
    private Dictionary<string, Entry> _byId = new(StringComparer.Ordinal);
    private IReadOnlyList<PluginInfo> _snapshot = Array.Empty<PluginInfo>();
    private bool _disposed;

    public PluginManager(PluginHostInfo host, IEnumerable<PluginCapability> capabilities)
        : this(host, capabilities, services: null, logSink: null)
    {
    }

    public PluginManager(
        PluginHostInfo host,
        IEnumerable<PluginCapability> capabilities,
        IEnumerable<PluginServiceRegistration>? services,
        Action<PluginLogEntry>? logSink = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(host.ApplicationVersion);
        ArgumentNullException.ThrowIfNull(capabilities);
        if (host.ApiVersion != PluginHostInfo.CurrentApiVersion)
            throw new ArgumentOutOfRangeException(nameof(host), $"The host API version must be {PluginHostInfo.CurrentApiVersion}.");
        _host = host;
        _logSink = logSink;

        var (capabilityMap, sharedAssemblies) = PluginRuntimeActivator.BuildCapabilitiesAndSharedAssemblies(
            capabilities,
            nameof(capabilities));

        var serviceMap = new Dictionary<Type, PluginServiceRegistration>();
        if (services is not null)
        {
            foreach (var registration in services)
            {
                ArgumentNullException.ThrowIfNull(registration);
                ArgumentNullException.ThrowIfNull(registration.ServiceType);
                ArgumentNullException.ThrowIfNull(registration.RequiredCapabilities);
                ArgumentNullException.ThrowIfNull(registration.Factory);
                if (registration.ServiceType.IsValueType || registration.ServiceType.ContainsGenericParameters)
                    throw new ArgumentException("Service contracts must be closed reference types.", nameof(services));
                if (registration.RequiredCapabilities.Count == 0)
                    throw new ArgumentException($"Service '{registration.ServiceType.Name}' must require at least one capability.", nameof(services));
                foreach (var cap in registration.RequiredCapabilities)
                {
                    PluginManifest.RequireIdentifier(cap, "service capability id");
                    if (!KnownCapabilities.Contains(cap))
                        throw new ArgumentException($"Unknown plugin capability '{cap}' on service '{registration.ServiceType.Name}'.", nameof(services));
                }
                if (!serviceMap.TryAdd(registration.ServiceType, registration))
                    throw new ArgumentException($"Duplicate host service registration '{registration.ServiceType.FullName}'.", nameof(services));
                PluginRuntimeActivator.AddSharedAssembly(registration.ServiceType.Assembly, sharedAssemblies);
            }
        }

        _capabilities = capabilityMap;
        _serviceRegistrations = serviceMap;
        _sharedAssemblies = sharedAssemblies;
    }

    public IReadOnlyList<PluginInfo> Plugins => Volatile.Read(ref _snapshot);
    public IPluginExtensionRegistry Extensions => _registry;

    /// <summary>Raised after <see cref="Plugins"/> is updated outside the manager synchronization gate.</summary>
    public event EventHandler? PluginsChanged;

    public Task<PluginOperationResult> RefreshAsync(IEnumerable<string> roots, CancellationToken cancellationToken = default) =>
        RefreshAsync(roots, preserveActive: false, cancellationToken);

    /// <summary>Discovers plugins, optionally retaining unchanged active instances and registrations.</summary>
    /// <remarks>
    /// Preserving discovery never starts, stops or reloads a plugin. A missing, changed,
    /// invalid or ambiguous active plugin rejects the entire refresh without publishing it.
    /// </remarks>
    public Task<PluginOperationResult> RefreshAsync(IEnumerable<string> roots, bool preserveActive,
        CancellationToken cancellationToken = default) =>
        RunOperationAsync(() => RefreshCoreAsync(roots, preserveActive, cancellationToken),
            "Plugin refresh was canceled.", cancellationToken);

    public Task<PluginOperationResult> EnableAsync(string id, CancellationToken cancellationToken = default) =>
        EnableApprovedAsync(id, plugin => DefaultWorker is null || RunsInWorker(plugin), cancellationToken);

    /// <summary>Apply an automatic activation policy to every member of the dependency plan before loading code.</summary>
    public Task<PluginOperationResult> EnableApprovedAsync(string id, Func<PluginInfo, bool> approved,
        CancellationToken cancellationToken = default) =>
        RunOperationAsync(() => EnableCoreAsync(id, approved, cancellationToken),
            "Plugin activation was canceled.", cancellationToken);

    public Task<PluginOperationResult> DisableAsync(string id, CancellationToken cancellationToken = default) =>
        RunOperationAsync(() => DisableCoreAsync(id, cancellationToken),
            "Plugin deactivation was canceled.", cancellationToken);

    private async Task<PluginOperationResult> RunOperationAsync(
        Func<Task<(PluginOperationResult Result, bool Changed)>> operation, string canceledMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Failure(canceledMessage);
        }

        (PluginOperationResult Result, bool Changed) outcome;
        try
        {
            if (_disposed)
                return Failure("The plugin manager is disposed.");
            outcome = await operation().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        if (outcome.Changed)
            OnPluginsChanged();
        return outcome.Result;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
                return;
            Volatile.Write(ref _disposed, true);
            PluginsChanged = null;
            foreach (var entry in _activationOrder.ToArray().Reverse())
                await StopAsync(entry).ConfigureAwait(false);
            Publish();
        }
        finally
        {
            // Keep the semaphore usable so already queued callers can observe disposal.
            _gate.Release();
        }
    }

    private async Task<(PluginOperationResult Result, bool Changed)> RefreshCoreAsync(
        IEnumerable<string> roots, bool preserveActive, CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await PluginCatalogDiscovery.DiscoverAndValidateAsync(
                roots,
                preserveActive,
                _activationOrder,
                static (directory, manifest) => new Entry(directory, manifest),
                ValidateHostCompatibility,
                cancellationToken).ConfigureAwait(false);
            if (!outcome.Succeeded)
                return (Failure(outcome.Diagnostic), false);

            _entries = outcome.Entries!;
            _byId = outcome.ById!;
            Publish();
            return (Success(), true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (Failure("Plugin refresh was canceled."), false);
        }
        catch (Exception exception)
        {
            return (Failure(PluginRuntimeActivator.Describe(exception)), false);
        }
    }

    private async Task<(PluginOperationResult Result, bool Changed)> EnableCoreAsync(
        string id, Func<PluginInfo, bool> approved, CancellationToken cancellationToken)
    {
        var newlyStarted = new List<Entry>();
        Entry? target = null;
        try
        {
            if (id is null || !_byId.TryGetValue(id, out target))
                return (Failure($"Plugin '{id}' was not found or its identifier is ambiguous."), false);
            var plan = new List<Entry>();
            var diagnostic = PluginDependencyValidator.ValidateGraph(
                target,
                _byId,
                new HashSet<string>(StringComparer.Ordinal),
                plan);
            if (diagnostic is not null)
                return (Failure(diagnostic), false);
            var approvalDiagnostic = PluginDependencyValidator.ValidateActivationPlan(plan, approved, cancellationToken);
            if (approvalDiagnostic is not null)
                return (Failure(approvalDiagnostic), false);
            foreach (var entry in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry.HasActiveRuntime)
                    continue;
                var result = await StartAsync(entry, cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    var rollback = await RollbackAsync(newlyStarted).ConfigureAwait(false);
                    if (target != entry)
                    {
                        target.State = PluginState.Failed;
                        target.Diagnostic = $"Dependency '{entry.Manifest!.Id}' failed: {result.Diagnostic}";
                    }
                    Publish();
                    return (Failure(PluginRuntimeActivator.Combine(result.Diagnostic, rollback)), true);
                }
                newlyStarted.Add(entry);
            }
            cancellationToken.ThrowIfCancellationRequested();
            // A worker can fault while a later plugin awaits startup. Its cleanup callback
            // waits for this gate, so the catalog alone cannot confirm the plan is still live.
            foreach (var entry in plan)
                if (entry.Worker is { CanPublish: false })
                    throw new InvalidOperationException($"Plugin '{entry.Id}' stopped during activation.");

            if (newlyStarted.Count == 0)
                return (Success(), false);
            Publish();
            return (Success(), true);
        }
        catch (Exception exception)
        {
            var diagnostic = exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? "Plugin activation was canceled." : PluginRuntimeActivator.Describe(exception);
            var rollback = await RollbackAsync(newlyStarted).ConfigureAwait(false);
            var changed = newlyStarted.Count > 0;
            if (target is not null && !target.HasActiveRuntime)
            {
                target.State = PluginState.Failed;
                target.Diagnostic = diagnostic;
                changed = true;
            }
            if (changed)
                Publish();
            return (Failure(PluginRuntimeActivator.Combine(diagnostic, rollback)), changed);
        }
    }

    private async Task<(PluginOperationResult Result, bool Changed)> DisableCoreAsync(
        string id, CancellationToken cancellationToken)
    {
        try
        {
            if (id is null || !_byId.TryGetValue(id, out var entry))
                return (Failure($"Plugin '{id}' was not found or its identifier is ambiguous."), false);
            if (!entry.HasActiveRuntime)
                return (Success(), false);
            var dependents = PluginDependencyValidator.FindActiveDependents(_activationOrder, id);
            if (dependents.Length != 0)
                return (Failure($"Plugin '{id}' is required by active plugins: {string.Join(", ", dependents)}."), false);
            cancellationToken.ThrowIfCancellationRequested();
            // Once stopping starts, cleanup finishes even if the caller cancels.
            var diagnostic = await StopAsync(entry).ConfigureAwait(false);
            Publish();
            return (diagnostic is null ? Success() : Failure(diagnostic), true);
        }
        catch (Exception exception)
        {
            return (Failure(exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? "Plugin deactivation was canceled." : PluginRuntimeActivator.Describe(exception)), false);
        }
    }

    private void OnPluginsChanged()
    {
        if (!Volatile.Read(ref _disposed))
            PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ValidateHostCompatibility(Entry entry) =>
        PluginDependencyValidator.ValidateHostCompatibility(
            entry,
            _host,
            _capabilities.ContainsKey,
            static unsupported => $"Unsupported plugin capability '{unsupported}'.");

    private async Task<PluginOperationResult> StartAsync(Entry entry, CancellationToken cancellationToken)
    {
        if (DefaultWorker is not null && RunsInWorker(entry.ToPluginInfo()))
            return await StartWorkerAsync(entry, cancellationToken).ConfigureAwait(false);

        var activation = await PluginRuntimeActivator.ActivateAsync(
            entry.Manifest!,
            entry.Directory,
            _host,
            _capabilities,
            _sharedAssemblies,
            _serviceRegistrations,
            _logSink,
            canceledDiagnostic: "Plugin activation was canceled.",
            cancellationToken).ConfigureAwait(false);
        if (!activation.Succeeded)
        {
            _registry.Remove(entry.Id);
            entry.State = PluginState.Failed;
            entry.Diagnostic = activation.Diagnostic;
            return Failure(entry.Diagnostic);
        }

        try
        {
            CommitActivation(entry, activation.Registrations!);
            entry.Runtime = activation.Runtime;
            return Success();
        }
        catch (Exception exception)
        {
            _registry.Remove(entry.Id);
            var cleanup = await PluginRuntimeActivator.CleanupAsync(activation.Runtime!).ConfigureAwait(false);
            entry.State = PluginState.Failed;
            entry.Diagnostic = PluginRuntimeActivator.Combine(PluginRuntimeActivator.Describe(exception), cleanup);
            return Failure(entry.Diagnostic);
        }
    }

    private void CommitActivation(Entry entry, IReadOnlyList<ExtensionRegistration> registrations)
    {
        _registry.Commit(registrations);
        entry.State = PluginState.Active;
        entry.Diagnostic = null;
        _activationOrder.Add(entry);
    }

    private async Task<string?> RollbackAsync(List<Entry> newlyStarted)
    {
        string? diagnostic = null;
        for (var index = newlyStarted.Count - 1; index >= 0; index--)
            diagnostic = PluginRuntimeActivator.Combine(diagnostic, await StopAsync(newlyStarted[index]).ConfigureAwait(false));
        return diagnostic;
    }

    private async Task<string?> StopAsync(Entry entry)
    {
        var worker = entry.Worker;
        entry.Worker = null;
        var runtime = entry.Runtime;
        entry.Runtime = null;
        _activationOrder.Remove(entry);
        _registry.Remove(entry.Id);
        string? diagnostic = null;
        if (worker is not null)
            diagnostic = (await worker.StopAndDisposeAsync().ConfigureAwait(false)).Diagnostic;
        else if (runtime is not null)
            diagnostic = await PluginRuntimeActivator.CleanupAsync(runtime).ConfigureAwait(false);
        entry.State = diagnostic is null ? PluginState.Disabled : PluginState.Failed;
        entry.Diagnostic = diagnostic;
        return diagnostic;
    }

    private void Publish() => Volatile.Write(ref _snapshot, PluginCatalogDiscovery.CreateSnapshot(_entries));

    private static PluginOperationResult Success() => new(true);
    private static PluginOperationResult Failure(string? diagnostic) => new(false, diagnostic);

    private sealed class Entry(string directory, PluginManifest? manifest) : PluginCatalogEntry(directory, manifest)
    {
        internal PluginRuntimeHandle? Runtime { get; set; }
        internal IsolatedPluginSession? Worker { get; set; }
        internal override bool HasActiveRuntime => Runtime is not null || Worker is not null;
    }
}
