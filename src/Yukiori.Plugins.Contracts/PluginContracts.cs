// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics.CodeAnalysis;

namespace Yukiori.Plugins.Contracts;

/// <summary>Standard capability identifiers defined by the API 3 host contracts.</summary>
public static class PluginCapabilities
{
    // Domain 1: Workspace & Project (6)
    public const string WorkspaceRead = "workspace.read";
    public const string WorkspaceScene = "workspace.scene";
    public const string WorkspaceMaterials = "workspace.materials";
    public const string WorkspaceAnimation = "workspace.animation";
    public const string WorkspaceLighting = "workspace.lighting";
    public const string WorkspaceSettings = "workspace.settings";

    // Domain 2: Editor UI & Commands (4)
    public const string EditorCommands = "editor.commands";
    public const string EditorMenus = "editor.menus";
    public const string EditorPanels = "editor.panels";
    public const string EditorUi = "editor.ui";

    // Domain 3: D3D12 Rendering (3)
    public const string RenderingStyles = "rendering.styles";
    public const string RenderingPostProcess = "rendering.postprocess";
    public const string RenderingEnvironment = "rendering.environment";

    // Domain 4: IO & Offline Export (5)
    public const string IoImporters = "io.importers";
    public const string IoExporters = "io.exporters";
    public const string ExportFrameProcessors = "export.frame_processors";
    public const string ExportSinks = "export.sinks";
    public const string RequestPng = "export.request_png";

    // Domain 5: Events & Persistence (3)
    public const string EditorEvents = "editor.events";
    public const string StorageSettings = "storage.settings";
    public const string StorageProject = "storage.project";

    /// <summary>All 21 standard API 3 capabilities across Domains 1–5.</summary>
    public static IReadOnlyList<string> All { get; } = Array.AsReadOnly([
        WorkspaceRead,
        WorkspaceScene,
        WorkspaceMaterials,
        WorkspaceAnimation,
        WorkspaceLighting,
        WorkspaceSettings,
        EditorCommands,
        EditorMenus,
        EditorPanels,
        EditorUi,
        RenderingStyles,
        RenderingPostProcess,
        RenderingEnvironment,
        IoImporters,
        IoExporters,
        ExportFrameProcessors,
        ExportSinks,
        RequestPng,
        EditorEvents,
        StorageSettings,
        StorageProject
    ]);
}

/// <summary>Immutable information about the host supplied when a plugin starts.</summary>
/// <param name="ApplicationVersion">The running application's version.</param>
/// <param name="ApiVersion">The plugin contract API version supported by the host.</param>
/// <param name="Language">The host language at startup.</param>
public sealed record PluginHostInfo(Version ApplicationVersion, int ApiVersion, string Language)
{
    public const int CurrentApiVersion = 3;
}

/// <summary>Severity levels for host-managed plugin diagnostics.</summary>
public enum PluginLogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warning = 3,
    Error = 4
}

/// <summary>Host-managed diagnostic sink that never retains plugin exception objects.</summary>
public interface IPluginLog
{
    void Write(PluginLogLevel level, string message, Exception? exception = null);
}

/// <summary>Capability-gated host service locator scoped to a single plugin instance.</summary>
public interface IPluginServiceRegistry
{
    /// <summary>Returns whether the running plugin declared the given capability in its manifest.</summary>
    bool IsCapabilityGranted(string capabilityId);

    /// <summary>Returns the capability-gated host service, throwing <see cref="UnauthorizedAccessException"/> if undeclared.</summary>
    T GetService<T>() where T : class;

    /// <summary>Attempts to resolve the capability-gated host service, returning <c>false</c> when unavailable or undeclared.</summary>
    bool TryGetService<T>([NotNullWhen(true)] out T? service) where T : class;
}

/// <summary>The lifecycle of a plugin instance owned by the host.</summary>
/// <remarks>
/// Plugins run in the host process with its permissions. These contracts do not provide
/// a security sandbox or guarantee that a plugin assembly can be unloaded immediately.
/// </remarks>
public interface IMdaPlugin : IAsyncDisposable
{
    /// <summary>Starts the instance and registers the extensions it provides.</summary>
    ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken);

    /// <summary>Stops work and releases activity before the instance is disposed.</summary>
    ValueTask StopAsync(CancellationToken cancellationToken);
}

/// <summary>Host services and immutable startup information available to a plugin.</summary>
public interface IPluginContext
{
    /// <summary>The identifier from the validated plugin manifest.</summary>
    string PluginId { get; }

    /// <summary>The host information captured for this instance.</summary>
    PluginHostInfo Host { get; }

    /// <summary>Capability-gated host services scoped to this plugin instance.</summary>
    IPluginServiceRegistry Services { get; }

    /// <summary>Host-managed diagnostic log sink scoped to this plugin instance.</summary>
    IPluginLog Log { get; }

    /// <summary>Registers an extension during <see cref="IMdaPlugin.StartAsync"/>.</summary>
    /// <remarks>
    /// The host validates the declared capability and registration identifier and owns
    /// the registration's lifetime. Registrations are withdrawn when the plugin stops
    /// or fails to start. Capability-specific interfaces define the extension's behavior.
    /// </remarks>
    void RegisterExtension(string capabilityId, string registrationId, object extension);
}

/// <summary>Read access to extensions currently registered by running plugins.</summary>
public interface IPluginExtensionRegistry
{
    /// <summary>Returns a snapshot of compatible registrations for a capability.</summary>
    /// <remarks>
    /// A snapshot does not keep a plugin running. Consumers must not invoke retained
    /// extensions after their plugin has stopped or retain them when unloading it.
    /// </remarks>
    IReadOnlyList<PluginExtension<T>> GetExtensions<T>(string capabilityId) where T : class;
}

/// <summary>An extension and its stable identity within a plugin.</summary>
public sealed record PluginExtension<T>(string PluginId, string RegistrationId, T Value) where T : class;
