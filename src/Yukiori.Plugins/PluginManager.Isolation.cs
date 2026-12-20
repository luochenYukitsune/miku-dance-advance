// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;
using Yukiori.Plugins.Isolation;

namespace Yukiori.Plugins;

public sealed partial class PluginManager
{
    /// <summary>Configure a worker to isolate supported plugins. Unsupported capabilities
    /// require an explicit activation policy. Workers share the host user's OS permissions.</summary>
    public IsolatedPluginWorkerLaunchSpec? DefaultWorker { get; init; }

    public bool RunsInWorker(PluginInfo plugin) =>
        DefaultWorker is not null && plugin.Capabilities is { } capabilities &&
        PluginExecutionPolicy.OutOfProcessDefault.CanIsolate(capabilities, out _);

    private async Task<PluginOperationResult> StartWorkerAsync(Entry entry, CancellationToken token)
    {
        var session = IsolatedPluginSession.ForEntry(entry, _host, DefaultWorker!,
            PluginExecutionPolicy.OutOfProcessDefault, _logSink,
            (worker, diagnostic, exitCode) => { _ = Task.Run(() => HandleWorkerFaultAsync(entry, worker, diagnostic)); });
        try
        {
            var result = await session.StartAsync(token).ConfigureAwait(false);
            if (!result.Succeeded || !session.CanPublish)
            {
                entry.State = PluginState.Failed;
                entry.Diagnostic = result.Diagnostic ?? "Worker faulted immediately after startup.";
                return Failure(entry.Diagnostic);
            }

            CommitActivation(entry, session.CommandRegistrations);
            entry.Worker = session;
            return Success();
        }
        finally
        {
            if (entry.Worker is null)
                await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The callback may be on the worker read loop. Never block it waiting for its own shutdown.
    private async Task HandleWorkerFaultAsync(Entry entry, IsolatedPluginSession worker, string diagnostic)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !ReferenceEquals(entry.Worker, worker))
                return;

            // Activation order is topological. Stop dependents before their providers.
            var affected = new HashSet<string>(StringComparer.Ordinal) { entry.Id };
            foreach (var active in _activationOrder)
                if (active.Manifest!.Dependencies.Any(dependency => affected.Contains(dependency.Id)))
                    affected.Add(active.Id);

            foreach (var active in _activationOrder.Where(item => affected.Contains(item.Id)).Reverse().ToArray())
                await StopAsync(active).ConfigureAwait(false);
            entry.State = PluginState.Failed;
            entry.Diagnostic = diagnostic;
            Publish();
        }
        finally
        {
            _gate.Release();
        }
        try { OnPluginsChanged(); }
        catch (Exception error)
        {
            new PluginDiagnosticLog(entry.Id, _logSink).Write(PluginLogLevel.Error, "A worker fault observer failed.", error);
        }
    }
}
