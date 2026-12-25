// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

/// <summary>Immutable capability scope passed to a host service factory when resolving a plugin's scoped service.</summary>
public sealed record PluginServiceScope(
    string PluginId,
    PluginHostInfo Host,
    IReadOnlySet<string> GrantedCapabilities);

/// <summary>Registers a host service contract type, its required capabilities, and a per-plugin factory.</summary>
public sealed record PluginServiceRegistration(
    Type ServiceType,
    IReadOnlyList<string> RequiredCapabilities,
    Func<PluginServiceScope, object> Factory,
    bool RequireAllCapabilities = true);

/// <summary>Text-only log entry recorded by <see cref="PluginDiagnosticLog"/> without rooting plugin objects.</summary>
public sealed record PluginLogEntry(
    string PluginId,
    PluginLogLevel Level,
    string Message,
    string? ExceptionType,
    string? ExceptionMessage,
    DateTimeOffset TimestampUtc);

internal sealed class PluginDiagnosticLog(
    string pluginId,
    Action<PluginLogEntry>? sink = null) : IPluginLog
{
    private const int MaxEntries = 512;
    private readonly object _sync = new();
    private readonly Queue<PluginLogEntry> _entries = new();

    public void Write(PluginLogLevel level, string message, Exception? exception = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        var actual = exception?.GetBaseException();
        var boundedMessage = message.Length <= 2048 ? message : message[..2048];
        var exMessage = actual?.Message is { Length: > 2048 } m ? m[..2048] : actual?.Message;
        var entry = new PluginLogEntry(
            pluginId,
            level,
            boundedMessage,
            actual?.GetType().Name,
            exMessage,
            DateTimeOffset.UtcNow);
        lock (_sync)
        {
            if (_entries.Count >= MaxEntries)
                _entries.Dequeue();
            _entries.Enqueue(entry);
        }
        sink?.Invoke(entry);
    }

    internal IReadOnlyList<PluginLogEntry> Snapshot()
    {
        lock (_sync)
            return Array.AsReadOnly(_entries.ToArray());
    }
}

internal sealed class PluginServiceRegistry : IPluginServiceRegistry, IAsyncDisposable
{
    private static readonly IReadOnlyDictionary<Type, (IReadOnlyList<string> Capabilities, bool RequireAll)> CanonicalServiceRequirements =
        new Dictionary<Type, (IReadOnlyList<string> Capabilities, bool RequireAll)>
        {
            [typeof(IWorkspaceService)] = (
                [
                    PluginCapabilities.WorkspaceRead,
                    PluginCapabilities.WorkspaceScene,
                    PluginCapabilities.WorkspaceMaterials,
                    PluginCapabilities.WorkspaceAnimation,
                    PluginCapabilities.WorkspaceLighting,
                    PluginCapabilities.WorkspaceSettings
                ],
                false),
            [typeof(IPluginPngExportService)] = ([PluginCapabilities.RequestPng], true),
            [typeof(IEditorUiService)] = ([PluginCapabilities.EditorUi], true),
            [typeof(IPluginEventBus)] = ([PluginCapabilities.EditorEvents], true),
            [typeof(IPluginSettingsStorage)] = ([PluginCapabilities.StorageSettings], true),
            [typeof(IPluginProjectStorage)] = ([PluginCapabilities.StorageProject], true)
        };

    private readonly PluginServiceScope _scope;
    private readonly IReadOnlyDictionary<Type, PluginServiceRegistration> _registrations;
    private readonly object _sync = new();
    private readonly Dictionary<Type, object> _instances = new();
    private readonly List<object> _creationOrder = [];
    private bool _closed;

    internal PluginServiceRegistry(
        PluginServiceScope scope,
        IReadOnlyDictionary<Type, PluginServiceRegistration> registrations)
    {
        _scope = scope;
        _registrations = registrations;
    }

    public bool IsCapabilityGranted(string capabilityId)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        ArgumentNullException.ThrowIfNull(capabilityId);
        return _scope.GrantedCapabilities.Contains(capabilityId);
    }

    public T GetService<T>() where T : class
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var serviceType = typeof(T);

        if (CanonicalServiceRequirements.TryGetValue(serviceType, out var canonical) &&
            !HasCapabilities(canonical.Capabilities, canonical.RequireAll))
        {
            throw new UnauthorizedAccessException(
                $"Plugin '{_scope.PluginId}' does not declare the required capability ({string.Join(", ", canonical.Capabilities)}) for '{serviceType.Name}'.");
        }

        if (!_registrations.TryGetValue(serviceType, out var registration))
            throw new InvalidOperationException($"Host service '{serviceType.Name}' is not registered.");

        if (!HasCapabilities(registration.RequiredCapabilities, registration.RequireAllCapabilities))
        {
            throw new UnauthorizedAccessException(
                $"Plugin '{_scope.PluginId}' does not declare the required capability ({string.Join(", ", registration.RequiredCapabilities)}) for '{serviceType.Name}'.");
        }

        return (T)GetOrCreateInstance(serviceType, registration);
    }

    public bool TryGetService<T>([NotNullWhen(true)] out T? service) where T : class
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        var serviceType = typeof(T);

        if (CanonicalServiceRequirements.TryGetValue(serviceType, out var canonical) &&
            !HasCapabilities(canonical.Capabilities, canonical.RequireAll))
        {
            service = null;
            return false;
        }

        if (!_registrations.TryGetValue(serviceType, out var registration) ||
            !HasCapabilities(registration.RequiredCapabilities, registration.RequireAllCapabilities))
        {
            service = null;
            return false;
        }

        service = (T)GetOrCreateInstance(serviceType, registration);
        return true;
    }

    private object GetOrCreateInstance(Type serviceType, PluginServiceRegistration registration)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_instances.TryGetValue(serviceType, out var existing))
                return existing;

            var created = registration.Factory(_scope)
                ?? throw new InvalidOperationException($"Service factory for '{serviceType.Name}' returned null.");
            if (!serviceType.IsInstanceOfType(created))
                throw new InvalidOperationException($"Service factory for '{serviceType.Name}' returned incompatible type '{created.GetType().Name}'.");

            _instances.Add(serviceType, created);
            if (!_creationOrder.Any(instance => ReferenceEquals(instance, created)))
                _creationOrder.Add(created);
            return created;
        }
    }

    private bool HasCapabilities(IReadOnlyList<string> required, bool requireAll)
    {
        if (requireAll)
        {
            foreach (var cap in required)
                if (!_scope.GrantedCapabilities.Contains(cap))
                    return false;
            return true;
        }

        foreach (var cap in required)
            if (_scope.GrantedCapabilities.Contains(cap))
                return true;
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        object[] toDispose;
        lock (_sync)
        {
            if (_closed)
                return;
            _closed = true;
            toDispose = _creationOrder.ToArray();
            _creationOrder.Clear();
            _instances.Clear();
        }

        List<Exception>? exceptions = null;
        for (var i = toDispose.Length - 1; i >= 0; i--)
        {
            var instance = toDispose[i];
            try
            {
                if (instance is IAsyncDisposable asyncDisposable)
                    await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (instance is IDisposable disposable)
                    disposable.Dispose();
            }
            catch (Exception exception)
            {
                exceptions ??= [];
                exceptions.Add(exception);
            }
        }

        if (exceptions is not null)
        {
            if (exceptions.Count == 1)
                ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
            throw new AggregateException("One or more plugin services failed during disposal.", exceptions);
        }
    }
}
