// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Runtime.Loader;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

internal sealed record PluginRuntimeHandle(
    IMdaPlugin Plugin,
    PluginLoadContext LoadContext,
    PluginServiceRegistry Services);

internal readonly record struct PluginActivationResult(
    bool Succeeded,
    PluginRuntimeHandle? Runtime,
    IReadOnlyList<ExtensionRegistration>? Registrations,
    string? Diagnostic);

internal static class PluginRuntimeActivator
{
    internal const int MaxDiagnosticLength = 2048;

    internal static (Dictionary<string, PluginCapability> Capabilities, Dictionary<string, Assembly> SharedAssemblies)
        BuildCapabilitiesAndSharedAssemblies(IEnumerable<PluginCapability> capabilities, string paramName)
    {
        var capabilityMap = new Dictionary<string, PluginCapability>(StringComparer.Ordinal);
        var sharedAssemblies = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        AddSharedAssembly(typeof(IMdaPlugin).Assembly, sharedAssemblies);

        foreach (var capability in capabilities)
        {
            ArgumentNullException.ThrowIfNull(capability);
            PluginManifest.RequireIdentifier(capability.Id, "host capability id");
            if (capability.ContractType is not null)
            {
                if (capability.ContractType.IsValueType || capability.ContractType.ContainsGenericParameters)
                    throw new ArgumentException("Capability contracts must be closed reference types.", paramName);
                AddSharedAssembly(capability.ContractType.Assembly, sharedAssemblies);
            }

            if (!capabilityMap.TryAdd(capability.Id, capability))
                throw new ArgumentException($"Duplicate host capability '{capability.Id}'.", paramName);
        }

        return (capabilityMap, sharedAssemblies);
    }

    internal static void AddSharedAssembly(Assembly assembly, Dictionary<string, Assembly> shared)
    {
        if (AssemblyLoadContext.GetLoadContext(assembly) != AssemblyLoadContext.Default)
            throw new ArgumentException("Shared plugin contracts must belong to the default assembly load context.");
        var name = assembly.GetName().Name ?? throw new ArgumentException("A shared contract assembly must be named.");
        if (shared.TryGetValue(name, out var existing) && existing != assembly)
            throw new ArgumentException($"Shared contract assembly '{name}' is ambiguous.");
        shared[name] = assembly;
    }

    internal static async Task<PluginActivationResult> ActivateAsync(
        PluginManifest manifest,
        string pluginDirectory,
        PluginHostInfo host,
        IReadOnlyDictionary<string, PluginCapability> capabilities,
        IReadOnlyDictionary<string, Assembly> sharedAssemblies,
        IReadOnlyDictionary<Type, PluginServiceRegistration> serviceRegistrations,
        Action<PluginLogEntry>? logSink,
        string canceledDiagnostic,
        CancellationToken cancellationToken)
    {
        PluginLoadContext? loadContext = null;
        IMdaPlugin? plugin = null;
        PluginStartContext? context = null;
        PluginServiceRegistry? services = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            loadContext = new PluginLoadContext(
                manifest.Id,
                pluginDirectory,
                manifest.EntryAssembly,
                sharedAssemblies,
                manifest.Package);
            var assembly = loadContext.LoadVerified(manifest.EntryAssembly);
            var type = assembly.GetType(manifest.EntryType, throwOnError: true, ignoreCase: false)!;
            if (!type.IsVisible || type.IsAbstract || !typeof(IMdaPlugin).IsAssignableFrom(type))
                throw new InvalidDataException("entryType must be a public, concrete IMdaPlugin implementation.");

            plugin = Activator.CreateInstance(type) as IMdaPlugin
                ?? throw new InvalidDataException("entryType requires a public parameterless constructor.");

            services = new PluginServiceRegistry(
                new PluginServiceScope(manifest.Id, host, manifest.Capabilities),
                serviceRegistrations);
            var log = new PluginDiagnosticLog(manifest.Id, logSink);
            context = new PluginStartContext(manifest, host, capabilities, services, log);

            await plugin.StartAsync(context, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var registrations = context.Close(keepRegistrations: true);
            return new PluginActivationResult(
                Succeeded: true,
                Runtime: new PluginRuntimeHandle(plugin, loadContext, services),
                Registrations: registrations,
                Diagnostic: null);
        }
        catch (Exception exception)
        {
            context?.Close(keepRegistrations: false);
            var diagnostic = exception is OperationCanceledException && cancellationToken.IsCancellationRequested
                ? canceledDiagnostic
                : Describe(exception);
            var cleanup = await CleanupAsync(plugin, loadContext, services).ConfigureAwait(false);
            return new PluginActivationResult(
                Succeeded: false,
                Runtime: null,
                Registrations: null,
                Diagnostic: Combine(diagnostic, cleanup));
        }
    }

    internal static Task<string?> CleanupAsync(PluginRuntimeHandle runtime) =>
        CleanupAsync(runtime.Plugin, runtime.LoadContext, runtime.Services);

    internal static async Task<string?> CleanupAsync(
        IMdaPlugin? plugin,
        PluginLoadContext? loadContext,
        PluginServiceRegistry? services)
    {
        string? diagnostic = null;
        if (plugin is not null)
        {
            try { await plugin.StopAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception) { diagnostic = $"StopAsync failed: {Describe(exception)}"; }
            try { await plugin.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { diagnostic = Combine(diagnostic, $"DisposeAsync failed: {Describe(exception)}"); }
        }

        if (services is not null)
        {
            try { await services.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { diagnostic = Combine(diagnostic, $"Service cleanup failed: {Describe(exception)}"); }
        }

        try { loadContext?.Unload(); }
        catch (Exception exception) { diagnostic = Combine(diagnostic, $"Unload request failed: {Describe(exception)}"); }
        return diagnostic;
    }

    internal static string Describe(Exception exception)
    {
        // Retain text only: exceptions and reflection metadata can root a collectible context.
        var actual = exception.GetBaseException();
        var description = $"{actual.GetType().Name}: {actual.Message}";
        return Limit(description);
    }

    internal static string? Combine(string? first, string? second) =>
        string.IsNullOrEmpty(first) ? second : string.IsNullOrEmpty(second) ? first : Limit(first + " " + second);

    internal static string Limit(string value) =>
        value.Length <= MaxDiagnosticLength ? value : value[..MaxDiagnosticLength];
}
