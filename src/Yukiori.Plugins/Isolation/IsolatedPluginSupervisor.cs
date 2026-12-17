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
    private const int MaximumPlugins = 1024;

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

            if (!preserveActive && activeSnapshot.Length != 0)
                return (Failure("Disable all active plugins before refreshing the plugin list."), false);

            ArgumentNullException.ThrowIfNull(roots);
            var discovered = new List<Entry>();
            var seenDirectories = new HashSet<string>(PluginPaths.Comparer);

            foreach (var root in roots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string[] directories;
                try
                {
                    string fullRoot = Path.GetFullPath(root);
                    if (!Directory.Exists(fullRoot) && !File.Exists(fullRoot))
                        continue;
                    directories = Directory.GetDirectories(fullRoot, "*", SearchOption.TopDirectoryOnly);
                    Array.Sort(directories, PluginPaths.Comparer);
                }
                catch (Exception ex)
                {
                    discovered.Add(InvalidEntry(root ?? string.Empty, Describe(ex)));
                    continue;
                }

                foreach (var directory in directories)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!seenDirectories.Add(directory))
                        continue;
                    if (discovered.Count >= MaximumPlugins)
                        return (Failure($"Plugin discovery exceeds the limit of {MaximumPlugins} directories."), false);

                    try
                    {
                        var manifest = await PluginManifest.ReadAsync(directory, cancellationToken).ConfigureAwait(false);
                        discovered.Add(new Entry(directory, manifest));
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        discovered.Add(InvalidEntry(directory, Describe(ex)));
                    }
                }
            }

            if (preserveActive && activeSnapshot.Length != 0)
            {
                var byDirectory = discovered.Where(e => e.Manifest is not null)
                    .ToDictionary(e => e.Directory, PluginPaths.Comparer);
                foreach (var active in activeSnapshot)
                {
                    if (!byDirectory.TryGetValue(active.Directory, out var candidate)
                        || candidate.Manifest is null
                        || active.Manifest!.Package.Digest != candidate.Manifest.Package.Digest)
                    {
                        return (Failure($"Active plugin '{active.Id}' is missing or its manifest changed. Disable it before refreshing."), false);
                    }
                }

                var activeByDirectory = activeSnapshot.ToDictionary(e => e.Directory, PluginPaths.Comparer);
                for (int i = 0; i < discovered.Count; i++)
                {
                    if (activeByDirectory.TryGetValue(discovered[i].Directory, out var active))
                        discovered[i] = active;
                }
            }

            var byId = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var group in discovered.Where(e => e.Manifest is not null).GroupBy(e => e.Manifest!.Id, StringComparer.Ordinal))
            {
                var matches = group.ToArray();
                if (matches.Length > 1)
                {
                    if (matches.Any(e => e.Session is not null))
                        return (Failure($"Duplicate plugin id '{group.Key}' conflicts with an active plugin. Disable it before refreshing."), false);
                    foreach (var duplicate in matches)
                        duplicate.Reject($"Duplicate plugin id '{group.Key}'.");
                    continue;
                }

                var entry = matches[0];
                byId.Add(group.Key, entry);
                if (entry.Session is null)
                    ValidateCompatibility(entry);
            }

            var validated = new HashSet<string>(StringComparer.Ordinal);
            foreach (var active in activeSnapshot)
            {
                string? diag = ValidateGraph(active, byId, new HashSet<string>(StringComparer.Ordinal), null, validated);
                if (diag is not null)
                    return (Failure(diag), false);
            }

            foreach (var entry in discovered.Where(e => e.Manifest is not null && e.Session is null && e.State != PluginState.Incompatible))
            {
                string? diag = ValidateGraph(entry, byId, new HashSet<string>(StringComparer.Ordinal), null, validated);
                if (diag is not null)
                    entry.Reject(diag);
            }

            cancellationToken.ThrowIfCancellationRequested();
            lock (_stateSync)
            {
                _entries = discovered;
                _byId = byId;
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
            return (Failure(Describe(ex)), false);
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
            string? diagnostic = ValidateGraph(target, byIdSnapshot, new HashSet<string>(StringComparer.Ordinal), plan);
            if (diagnostic is not null)
                return (Failure(diagnostic), false);

            foreach (var entry in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!approved(DescribePlugin(entry)))
                    return (Failure($"Plugin '{entry.Id}' needs explicit approval for this package."), false);
                entry.Manifest!.Package.Verify(entry.Directory, cancellationToken);
            }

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

                    return (Failure(Combine(startResult.Diagnostic, rollback)), true);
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
                : Describe(ex);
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

            return (Failure(Combine(diagnostic, rollback)), changed);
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
                dependents = _activationOrder
                    .Where(e => e != entry && e.Manifest!.Dependencies.Any(d => d.Id == id))
                    .Select(e => e.Manifest!.Id)
                    .ToArray();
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
                : Describe(ex)), false);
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
            diagnostic = Combine(diagnostic, await StopEntryAsync(newlyStarted[i]).ConfigureAwait(false));
        return diagnostic;
    }

    private void HandleSessionFaulted(Entry entry, IsolatedPluginSession faultedSession, string diagnostic, int? exitCode)
    {
        int? workerPid = faultedSession.WorkerProcessId;
        string stderr = faultedSession.GetStderrText();

        bool applied = false;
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
            applied = true;
        }

        if (applied)
        {
            OnPluginsChanged();
            if (!Volatile.Read(ref _disposed))
                PluginFaulted?.Invoke(this, new IsolatedPluginFaultEventArgs(entry.Id, workerPid, exitCode, diagnostic, stderr));
        }

        _ = Task.Run(async () =>
        {
            try { await faultedSession.DisposeAsync().ConfigureAwait(false); }
            catch { }
        });
    }

    private void ValidateCompatibility(Entry entry)
    {
        var manifest = entry.Manifest!;
        if (manifest.ApiVersion != _host.ApiVersion)
        {
            entry.Reject($"Plugin API version {manifest.ApiVersion} is incompatible with host API version {_host.ApiVersion}.");
        }
        else if (_host.ApplicationVersion < manifest.MinimumHostVersion)
        {
            entry.Reject($"Plugin requires host version {manifest.MinimumHostVersion} or newer.");
        }
        else if (!_policy.CanIsolate(manifest.Capabilities, out string? unsupported))
        {
            entry.Reject($"Capability '{unsupported}' is not supported by the current out-of-process execution policy.");
        }
    }

    private static string? ValidateGraph(
        Entry entry,
        IReadOnlyDictionary<string, Entry> byId,
        HashSet<string> visiting,
        List<Entry>? plan,
        HashSet<string>? completed = null)
    {
        completed ??= new HashSet<string>(StringComparer.Ordinal);
        if (entry.State == PluginState.Incompatible)
            return Limit($"Plugin '{entry.Id}' is incompatible: {entry.Diagnostic}");

        var manifest = entry.Manifest!;
        if (completed.Contains(manifest.Id))
            return null;
        if (!visiting.Add(manifest.Id))
            return $"Plugin dependency cycle detected at '{manifest.Id}'.";

        foreach (var dep in manifest.Dependencies)
        {
            if (!byId.TryGetValue(dep.Id, out var required))
                return $"Plugin '{manifest.Id}' requires missing or ambiguous dependency '{dep.Id}'.";

            var version = required.Manifest!.Version;
            if (version < dep.MinimumVersion || (dep.MaximumVersion is not null && version > dep.MaximumVersion))
                return $"Dependency '{dep.Id}' version {version} is outside the range required by '{manifest.Id}'.";

            string? diag = ValidateGraph(required, byId, visiting, plan, completed);
            if (diag is not null)
                return diag;
        }

        visiting.Remove(manifest.Id);
        completed.Add(manifest.Id);
        plan?.Add(entry);
        return null;
    }

    private void OnPluginsChanged()
    {
        if (!Volatile.Read(ref _disposed))
            PluginsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void PublishLocked() =>
        Volatile.Write(ref _snapshot, Array.AsReadOnly(_entries.Select(DescribePlugin).ToArray()));

    private static PluginInfo DescribePlugin(Entry e) => new(
        e.Id,
        e.Name,
        e.Version,
        e.Directory,
        e.State,
        e.Diagnostic,
        e.Capabilities,
        e.Manifest?.Description,
        e.Manifest?.Author,
        e.Manifest?.ProvidedStyles,
        e.Manifest?.LocalizedNames,
        e.Manifest?.LocalizedDescriptions)
    {
        Package = e.Manifest?.Package
    };

    private static Entry InvalidEntry(string directory, string diagnostic) => new(directory, null)
    {
        State = PluginState.Incompatible,
        Diagnostic = diagnostic
    };

    private static string Describe(Exception exception)
    {
        var actual = exception.GetBaseException();
        return Limit($"{actual.GetType().Name}: {actual.Message}");
    }

    private static string? Combine(string? first, string? second) =>
        string.IsNullOrEmpty(first) ? second : string.IsNullOrEmpty(second) ? first : Limit(first + " " + second);

    private static string Limit(string value) => value.Length <= 2048 ? value : value[..2048];
    private static PluginOperationResult Success() => new(true);
    private static PluginOperationResult Failure(string? diagnostic) => new(false, diagnostic);

    private sealed class Entry(string directory, PluginManifest? manifest)
    {
        internal string Directory { get; } = directory;
        internal PluginManifest? Manifest { get; } = manifest;
        internal IReadOnlyList<string>? Capabilities { get; } = manifest is null
            ? null
            : Array.AsReadOnly(manifest.Capabilities.ToArray());
        internal string Id => Manifest?.Id ?? "invalid:" + Directory;
        internal string Name => Manifest?.Name ?? Path.GetFileName(Directory);
        internal Version Version => Manifest?.Version ?? new Version(0, 0);
        internal PluginState State { get; set; } = PluginState.Disabled;
        internal string? Diagnostic { get; set; }
        internal string? LastStderr { get; set; }
        internal IsolatedPluginSession? Session { get; set; }

        internal void Reject(string diagnostic)
        {
            State = PluginState.Incompatible;
            Diagnostic = diagnostic;
        }
    }
}
