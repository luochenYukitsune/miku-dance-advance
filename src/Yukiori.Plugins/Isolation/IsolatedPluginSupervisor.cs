// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins.Isolation;

/// <summary>Event data emitted when an out-of-process worker faults or is terminated unexpectedly.</summary>
public sealed class IsolatedPluginFaultEventArgs(
    string pluginId,
    int? workerProcessId,
    int? exitCode,
    string diagnostic,
    string stderr) : EventArgs
{
    public string PluginId { get; } = pluginId;
    public int? WorkerProcessId { get; } = workerProcessId;
    public int? ExitCode { get; } = exitCode;
    public string Diagnostic { get; } = diagnostic;
    public string Stderr { get; } = stderr;
}

/// <summary>
/// Supervises out-of-process plugin sessions with zero-execution manifest discovery,
/// serialized start/stop lifecycle, immediate proxy withdrawal on worker crash, and fresh-PID recovery.
/// </summary>
public sealed class IsolatedPluginSupervisor : IAsyncDisposable
{
    private readonly PluginHostInfo _host;
    private readonly IsolatedPluginWorkerLaunchSpec _launchSpec;
    private readonly PluginExecutionPolicy _policy;
    private readonly Action<PluginLogEntry>? _logSink;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _stateSync = new();
    private readonly PluginExtensionRegistry _registry = new();
    private readonly List<Entry> _activationOrder = [];
    private List<Entry> _entries = [];
    private Dictionary<string, Entry> _byId = new(StringComparer.Ordinal);
    private IReadOnlyList<PluginInfo> _snapshot = Array.Empty<PluginInfo>();
    private bool _disposed;

    public IsolatedPluginSupervisor(
        PluginHostInfo host,
        IsolatedPluginWorkerLaunchSpec launchSpec,
        PluginExecutionPolicy? policy = null,
        Action<PluginLogEntry>? logSink = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(host.ApplicationVersion);
        ArgumentNullException.ThrowIfNull(launchSpec);
        if (host.ApiVersion != PluginHostInfo.CurrentApiVersion)
            throw new ArgumentOutOfRangeException(nameof(host), $"The host API version must be {PluginHostInfo.CurrentApiVersion}.");

        _policy = policy ?? PluginExecutionPolicy.OutOfProcessDefault;
        _policy.Validate();
        if (_policy.Mode != PluginExecutionMode.OutOfProcess)
            throw new ArgumentException("IsolatedPluginSupervisor requires an OutOfProcess execution policy.", nameof(policy));

        _host = host;
        _launchSpec = launchSpec;
        _logSink = logSink;
    }

    public IReadOnlyList<PluginInfo> Plugins => Volatile.Read(ref _snapshot);
    public IPluginExtensionRegistry Extensions => _registry;
    public PluginExecutionPolicy Policy => _policy;
    public PluginSecurityBoundaryInfo SecurityBoundary => _policy.SecurityBoundary;

    public event EventHandler? PluginsChanged;
    public event EventHandler<IsolatedPluginFaultEventArgs>? PluginFaulted;

    public int? GetWorkerProcessId(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        lock (_stateSync)
            return _byId.TryGetValue(pluginId, out var entry) ? entry.Session?.WorkerProcessId : null;
    }

    public IsolatedPluginSessionState? GetSessionState(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        lock (_stateSync)
            return _byId.TryGetValue(pluginId, out var entry) ? entry.Session?.State : null;
    }

    public string? GetLastStderr(string pluginId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        lock (_stateSync)
        {
            if (!_byId.TryGetValue(pluginId, out var entry))
                return null;
            return entry.Session?.GetStderrText() ?? entry.LastStderr;
        }
    }

    /// <summary>Discovers plugins by reading manifests and hashing packages without launching any worker or running plugin code.</summary>
    public Task<PluginOperationResult> RefreshAsync(IEnumerable<string> roots, CancellationToken cancellationToken = default) =>
        RefreshAsync(roots, preserveActive: false, cancellationToken);

    public Task<PluginOperationResult> RefreshAsync(
        IEnumerable<string> roots,
        bool preserveActive,
        CancellationToken cancellationToken = default) =>
        RunOperationAsync(
            () => RefreshCoreAsync(roots, preserveActive, cancellationToken),
            "Isolated plugin refresh was canceled.",
            cancellationToken);

    public Task<PluginOperationResult> EnableAsync(string id, CancellationToken cancellationToken = default) =>
        EnableApprovedAsync(id, static _ => true, cancellationToken);

    public Task<PluginOperationResult> EnableApprovedAsync(
        string id,
        Func<PluginInfo, bool> approved,
        CancellationToken cancellationToken = default) =>
        RunOperationAsync(
            () => EnableCoreAsync(id, approved, cancellationToken),
            "Isolated plugin activation was canceled.",
            cancellationToken);

    public Task<PluginOperationResult> DisableAsync(string id, CancellationToken cancellationToken = default) =>
        RunOperationAsync(
            () => DisableCoreAsync(id, cancellationToken),
            "Isolated plugin deactivation was canceled.",
            cancellationToken);

    /// <summary>Stops any existing worker (or cleans up a faulted session) and starts a fresh worker process with a new PID.</summary>
    public Task<PluginOperationResult> RestartAsync(string id, CancellationToken cancellationToken = default) =>
        RunOperationAsync(
            () => RestartCoreAsync(id, cancellationToken),
            "Isolated plugin restart was canceled.",
            cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Entry[] active;
            lock (_stateSync)
            {
                if (_disposed)
                    return;
                Volatile.Write(ref _disposed, true);
                PluginsChanged = null;
                PluginFaulted = null;
                active = _activationOrder.ToArray();
            }

            foreach (var entry in active.Reverse())
                await StopEntryAsync(entry).ConfigureAwait(false);

            lock (_stateSync)
                PublishLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<PluginOperationResult> RunOperationAsync(
        Func<Task<(PluginOperationResult Result, bool Changed)>> operation,
        string canceledMessage,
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
            if (Volatile.Read(ref _disposed))
                return Failure("The isolated plugin supervisor is disposed.");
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

    private async Task<(PluginOperationResult Result, bool Changed)> RefreshCoreAsync(
        IEnumerable<string> roots,
        bool preserveActive,
        CancellationToken cancellationToken)
    {
        try
        {
            Entry[] activeSnapshot;
            lock (_stateSync)
                activeSnapshot = _activationOrder.ToArray();

            var outcome = await PluginCatalogDiscovery.DiscoverAndValidateAsync(
                roots,
                preserveActive,
                activeSnapshot,
                static (directory, manifest) => new Entry(directory, manifest),
                ValidateCompatibility,
                cancellationToken).ConfigureAwait(false);
            if (!outcome.Succeeded)
                return (Failure(outcome.Diagnostic), false);

            lock (_stateSync)
            {
                _entries = outcome.Entries!;
                _byId = outcome.ById!;
                PublishLocked();
            }

            return (Success(), true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (Failure("Isolated plugin refresh was canceled."), false);
        }
        catch (Exception ex)
        {
            return (Failure(PluginRuntimeActivator.Describe(ex)), false);
        }
    }

    private async Task<(PluginOperationResult Result, bool Changed)> EnableCoreAsync(
        string id,
        Func<PluginInfo, bool> approved,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(approved);
        var newlyStarted = new List<Entry>();
        Entry? target = null;

        try
        {
            Dictionary<string, Entry> byIdSnapshot;
            lock (_stateSync)
            {
                byIdSnapshot = new Dictionary<string, Entry>(_byId, StringComparer.Ordinal);
                if (id is null || !byIdSnapshot.TryGetValue(id, out target))
                    return (Failure($"Plugin '{id}' was not found or its identifier is ambiguous."), false);
            }

            var plan = new List<Entry>();
            string? diagnostic = PluginDependencyValidator.ValidateGraph(
                target,
                byIdSnapshot,
                new HashSet<string>(StringComparer.Ordinal),
                plan);
            if (diagnostic is not null)
                return (Failure(diagnostic), false);

            string? approvalDiagnostic = PluginDependencyValidator.ValidateActivationPlan(plan, approved, cancellationToken);
            if (approvalDiagnostic is not null)
                return (Failure(approvalDiagnostic), false);

            foreach (var entry in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool alreadyActive;
                lock (_stateSync)
                    alreadyActive = entry.Session is { State: IsolatedPluginSessionState.Running };
                if (alreadyActive)
                    continue;

                var startResult = await StartEntryAsync(entry, cancellationToken).ConfigureAwait(false);
                if (!startResult.Succeeded)
                {
                    string? rollback = await RollbackAsync(newlyStarted).ConfigureAwait(false);
                    lock (_stateSync)
                    {
                        if (target != entry)
                        {
                            target.State = PluginState.Failed;
                            target.Diagnostic = $"Dependency '{entry.Manifest!.Id}' failed: {startResult.Diagnostic}";
                        }
                        PublishLocked();
                    }

                    return (Failure(PluginRuntimeActivator.Combine(startResult.Diagnostic, rollback)), true);
                }

                newlyStarted.Add(entry);
            }

            if (newlyStarted.Count == 0)
                return (Success(), false);

            lock (_stateSync)
                PublishLocked();
            return (Success(), true);
        }
        catch (Exception ex)
        {
            string diagnostic = ex is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? "Isolated plugin activation was canceled."
                : PluginRuntimeActivator.Describe(ex);
            string? rollback = await RollbackAsync(newlyStarted).ConfigureAwait(false);
            bool changed = newlyStarted.Count > 0;
            lock (_stateSync)
            {
                if (target is not null && target.Session is null)
                {
                    target.State = PluginState.Failed;
                    target.Diagnostic = diagnostic;
                    changed = true;
                }
                if (changed)
                    PublishLocked();
            }

            return (Failure(PluginRuntimeActivator.Combine(diagnostic, rollback)), changed);
        }
    }

    private async Task<(PluginOperationResult Result, bool Changed)> DisableCoreAsync(
        string id,
        CancellationToken cancellationToken)
    {
        try
        {
            Entry? entry;
            string[] dependents;
            bool hasSession;
            lock (_stateSync)
            {
                if (id is null || !_byId.TryGetValue(id, out entry))
                    return (Failure($"Plugin '{id}' was not found or its identifier is ambiguous."), false);

                hasSession = entry.Session is not null;
                dependents = PluginDependencyValidator.FindActiveDependents(_activationOrder, id);
            }

            if (!hasSession)
                return (Success(), false);

            if (dependents.Length != 0)
                return (Failure($"Plugin '{id}' is required by active plugins: {string.Join(", ", dependents)}."), false);

            cancellationToken.ThrowIfCancellationRequested();
            string? diagnostic = await StopEntryAsync(entry).ConfigureAwait(false);
            lock (_stateSync)
                PublishLocked();
            return (diagnostic is null ? Success() : Failure(diagnostic), true);
        }
        catch (Exception ex)
        {
            return (Failure(ex is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? "Isolated plugin deactivation was canceled."
                : PluginRuntimeActivator.Describe(ex)), false);
        }
    }

    private async Task<(PluginOperationResult Result, bool Changed)> RestartCoreAsync(
        string id,
        CancellationToken cancellationToken)
    {
        var disableOutcome = await DisableCoreAsync(id, cancellationToken).ConfigureAwait(false);
        if (!disableOutcome.Result.Succeeded)
        {
            if (id is null || cancellationToken.IsCancellationRequested)
                return disableOutcome;

            bool sessionClearedAndEntryExists;
            lock (_stateSync)
                sessionClearedAndEntryExists = _byId.TryGetValue(id, out var entry) && entry.Session is null;

            if (!sessionClearedAndEntryExists)
                return disableOutcome;
        }

        var enableOutcome = await EnableCoreAsync(id, static _ => true, cancellationToken).ConfigureAwait(false);
        return (enableOutcome.Result, disableOutcome.Changed || enableOutcome.Changed);
    }

    private async Task<PluginOperationResult> StartEntryAsync(Entry entry, CancellationToken cancellationToken)
    {
        // Dispose any leftover faulted session cleanly before launching a new PID.
        IsolatedPluginSession? staleSession;
        lock (_stateSync)
        {
            staleSession = entry.Session;
            entry.Session = null;
            _activationOrder.Remove(entry);
            _registry.Remove(entry.Id);
        }

        if (staleSession is not null)
            await staleSession.DisposeAsync().ConfigureAwait(false);

        var manifest = entry.Manifest!;
        var session = new IsolatedPluginSession(
            manifest.Id,
            entry.Directory,
            manifest.Package.Digest,
            _host,
            manifest.Capabilities.ToArray(),
            _launchSpec,
            _policy,
            _logSink,
            (faultedSession, diag, exitCode) => HandleSessionFaulted(entry, faultedSession, diag, exitCode));

        var result = await session.StartAsync(cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            string stderr = session.GetStderrText();
            await session.DisposeAsync().ConfigureAwait(false);
            lock (_stateSync)
            {
                entry.LastStderr = stderr;
                entry.State = PluginState.Failed;
                entry.Diagnostic = result.Diagnostic;
            }

            return result;
        }

        bool faultedDuringCommit = false;
        lock (_stateSync)
        {
            if (session.State != IsolatedPluginSessionState.Running || session.ProxiesWithdrawn)
            {
                entry.LastStderr = session.GetStderrText();
                entry.State = PluginState.Failed;
                entry.Diagnostic = "Worker faulted immediately after startup.";
                faultedDuringCommit = true;
            }
            else
            {
                entry.Session = session;
                entry.State = PluginState.Active;
                entry.Diagnostic = null;
                entry.LastStderr = null;
                _activationOrder.Add(entry);
                _registry.Commit(session.CommandRegistrations);
            }
        }

        if (faultedDuringCommit)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            return Failure("Worker faulted immediately after startup.");
        }

        return Success();
    }

    private async Task<string?> StopEntryAsync(Entry entry)
    {
        IsolatedPluginSession? session;
        lock (_stateSync)
        {
            session = entry.Session;
            entry.Session = null;
            _activationOrder.Remove(entry);
            _registry.Remove(entry.Id);
        }

        if (session is null)
            return null;

        var stopResult = await session.StopAsync(CancellationToken.None).ConfigureAwait(false);
        string stderr = session.GetStderrText();
        await session.DisposeAsync().ConfigureAwait(false);

        lock (_stateSync)
        {
            entry.LastStderr = stderr;
            entry.State = stopResult.Succeeded ? PluginState.Disabled : PluginState.Failed;
            entry.Diagnostic = stopResult.Diagnostic;
        }

        return stopResult.Diagnostic;
    }

    private async Task<string?> RollbackAsync(List<Entry> newlyStarted)
    {
        string? diagnostic = null;
        for (int i = newlyStarted.Count - 1; i >= 0; i--)
            diagnostic = PluginRuntimeActivator.Combine(diagnostic, await StopEntryAsync(newlyStarted[i]).ConfigureAwait(false));
        return diagnostic;
    }

    private void HandleSessionFaulted(Entry entry, IsolatedPluginSession faultedSession, string diagnostic, int? exitCode)
    {
        int? workerPid = faultedSession.WorkerProcessId;
        string stderr = faultedSession.GetStderrText();

        lock (_stateSync)
        {
            // Ignore late fault callbacks from superseded or already stopped sessions.
            if (_disposed || !ReferenceEquals(entry.Session, faultedSession))
                return;

            entry.Session = null;
            entry.LastStderr = stderr;
            entry.State = PluginState.Failed;
            entry.Diagnostic = diagnostic;
            _activationOrder.Remove(entry);
            _registry.Remove(entry.Id);
            PublishLocked();
        }

        try
        {
            OnPluginsChanged();
            if (!Volatile.Read(ref _disposed))
                PluginFaulted?.Invoke(this, new IsolatedPluginFaultEventArgs(entry.Id, workerPid, exitCode, diagnostic, stderr));
        }
        finally
        {
            // The detached session has no other owner, even when a subscriber throws.
            // Its read loop may be invoking this callback, so never wait for it here.
            _ = Task.Run(async () =>
            {
                try { await faultedSession.DisposeAsync().ConfigureAwait(false); }
                catch { }
            });
        }
    }

    private void ValidateCompatibility(Entry entry) =>
        PluginDependencyValidator.ValidateHostCompatibility(
            entry,
            _host,
            _policy.IsCapabilitySupported,
            static unsupported => $"Capability '{unsupported}' is not supported by the current out-of-process execution policy.");

    private void OnPluginsChanged()
    {
        if (!Volatile.Read(ref _disposed))
            PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PublishLocked() =>
        Volatile.Write(ref _snapshot, PluginCatalogDiscovery.CreateSnapshot(_entries));

    private static PluginOperationResult Success() => new(true);
    private static PluginOperationResult Failure(string? diagnostic) => new(false, diagnostic);

    private sealed class Entry(string directory, PluginManifest? manifest) : PluginCatalogEntry(directory, manifest)
    {
        internal string? LastStderr { get; set; }
        internal IsolatedPluginSession? Session { get; set; }
        internal override bool HasActiveRuntime => Session is not null;
    }
}
