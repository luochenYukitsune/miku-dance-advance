// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application.Commands;
using Yukiori.Plugins.Contracts;

namespace Mda.App.Commands;

/// <summary>
/// Explicit opt-in configuration for <see cref="HostCommandIpcService"/>.
/// The host application does not start IPC listeners during default GUI startup.
/// </summary>
public sealed class HostCommandIpcServiceOptions
{
    public string DefaultCallerId { get; init; } = "host-ipc-client";
    public CommandScopeSet? DefaultGrantedScopes { get; init; }
    public string? PrimarySessionToken { get; init; }
    public IReadOnlyList<(string Token, CommandSessionPrincipal Principal)>? AdditionalPrincipals { get; init; }
    public CommandIpcServerOptions? ServerOptions { get; init; }
    public CommandIdempotencyLedger? Ledger { get; init; }
    public CommandEventStream? EventStream { get; init; }
    public CanonicalJsonOptions? JsonOptions { get; init; }
    public TimeProvider? TimeProvider { get; init; }
    public PluginHostInfo? PluginHostInfo { get; init; }
    /// <summary>Absent by default. The trusted host approves each request and selects its target.</summary>
    public Func<PluginPngRequest, CancellationToken, ValueTask<PluginPngApproval?>>? ApprovePluginPngAsync { get; init; }
    public IExportCommandRunner? ExportRunner { get; init; }
}

/// <summary>
/// Thin host-side lifecycle wrapper wiring <see cref="EditorWorkspaceCommandHostAdapter"/>,
/// <see cref="HostCommandDispatcher"/>, <see cref="UnifiedCommandCoordinator"/>, and
/// <see cref="CommandIpcServer"/> into a single explicitly started and deterministically stopped service.
/// </summary>
/// <remarks>
/// Security boundary notice: local IPC (NamedPipe with <c>CurrentUserOnly</c> ACL or
/// user-only Unix domain socket) plus session token authentication provides cross-process
/// isolation, current-user ACLs, and least-privilege scope clamping, but does NOT establish
/// an OS-level sandbox against other processes running under the same OS user account.
/// Disposal requests orderly shutdown and releases transport/subscription handles; it does
/// not force immediate garbage collection of host workspace objects.
/// </remarks>
public sealed class HostCommandIpcService : IAsyncDisposable
{
    private readonly bool _ownsCoordinator;
    private EditorProjectWorkspace? _workspace;
    private object? _editOrigin;
    private int _disposed;

    private HostCommandIpcService(
        UnifiedCommandCoordinator coordinator,
        CommandIpcServer server,
        string primarySessionToken,
        bool ownsCoordinator)
    {
        Coordinator = coordinator;
        Server = server;
        PrimarySessionToken = primarySessionToken;
        _ownsCoordinator = ownsCoordinator;
    }

    public UnifiedCommandCoordinator Coordinator { get; }
    public CommandIpcServer Server { get; }

    /// <summary>
    /// Session token bound to the default principal for the caller that created this service.
    /// Callers must pass this token securely to authorized clients and must never log it.
    /// </summary>
    public string PrimarySessionToken { get; }

    public string TransportKind => Server.TransportKind;
    public string EndpointDescription => Server.EndpointDescription;
    public bool IsRunning => Server.IsRunning;

    public static HostCommandIpcService CreateForWorkspace(
        EditorProjectWorkspace workspace,
        ICommandTransportListener listener,
        HostCommandIpcServiceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(listener);

        HostCommandIpcServiceOptions effective = options ?? new HostCommandIpcServiceOptions();
        var hostAdapter = new EditorWorkspaceCommandHostAdapter(
            workspace,
            effective.PluginHostInfo,
            effective.ExportRunner);
        UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(
            hostAdapter,
            effective.Ledger,
            effective.EventStream,
            effective.JsonOptions,
            effective.TimeProvider);

        try
        {
            var service = CreateBoundService(coordinator, listener, effective, hostAdapter);
            service._workspace = workspace;
            service._editOrigin = hostAdapter.EditOrigin;
            if (effective.ApprovePluginPngAsync is { } approve)
                workspace.PluginPngHost = new PluginPngHost(service, workspace, approve);
            workspace.Changed += service.OnWorkspaceChanged;
            return service;
        }
        catch
        {
            coordinator.Dispose();
            throw;
        }
    }

    private void OnWorkspaceChanged(object? sender, EventArgs args)
    {
        if (!Server.IsRunning || sender is not EditorProjectWorkspace workspace)
            return;

        Server.RefreshHostDocument();
        // Save and document replacement use plain EventArgs. Command edits and their compensation
        // already belong to the coordinator, even while their UI notifications are synchronous.
        if (args is not EditorWorkspaceChangedEventArgs)
            return;

        var mutation = workspace.ActiveHistoryReplay?.Undoing switch
        {
            true => RevisionMutationKind.Undo,
            false => RevisionMutationKind.Redo,
            null => RevisionMutationKind.Apply
        };
        Server.RecordHostEdit(workspace.DocumentId.ToString("D"), mutation,
            fromCommand: ReferenceEquals(workspace.ActiveEditOrigin, _editOrigin));
    }

    public static HostCommandIpcService CreateForAdapter(
        ICommandHostAdapter hostAdapter,
        ICommandTransportListener listener,
        HostCommandIpcServiceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(hostAdapter);
        ArgumentNullException.ThrowIfNull(listener);

        HostCommandIpcServiceOptions effective = options ?? new HostCommandIpcServiceOptions();
        UnifiedCommandCoordinator coordinator = HostCommandDispatcher.CreateCoordinator(
            hostAdapter,
            effective.Ledger,
            effective.EventStream,
            effective.JsonOptions,
            effective.TimeProvider);

        try
        {
            return CreateBoundService(coordinator, listener, effective, hostAdapter);
        }
        catch
        {
            coordinator.Dispose();
            throw;
        }
    }

    public static HostCommandIpcService CreateNamedPipeForWorkspace(
        EditorProjectWorkspace workspace,
        string? pipeName = null,
        HostCommandIpcServiceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        string resolvedPipeName = string.IsNullOrWhiteSpace(pipeName)
            ? "yukiori-cmd-" + Guid.NewGuid().ToString("N")
            : pipeName;
        var listener = new NamedPipeCommandTransportListener(resolvedPipeName);
        try
        {
            return CreateForWorkspace(workspace, listener, options);
        }
        catch
        {
            _ = listener.DisposeAsync();
            throw;
        }
    }

    public static HostCommandIpcService CreateUnixSocketForWorkspace(
        EditorProjectWorkspace workspace,
        string socketPath,
        HostCommandIpcServiceOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var listener = new UnixDomainSocketCommandTransportListener(socketPath);
        try
        {
            return CreateForWorkspace(workspace, listener, options);
        }
        catch
        {
            _ = listener.DisposeAsync();
            throw;
        }
    }

    public static HostCommandIpcService CreateForCoordinator(
        UnifiedCommandCoordinator coordinator,
        ICommandTransportListener listener,
        HostCommandIpcServiceOptions? options = null,
        bool ownsCoordinator = false) =>
        CreateBoundService(coordinator, listener, options, null, ownsCoordinator);

    private static HostCommandIpcService CreateBoundService(
        UnifiedCommandCoordinator coordinator, ICommandTransportListener listener,
        HostCommandIpcServiceOptions? options, ICommandHostAdapter? host, bool ownsCoordinator = true)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(listener);

        HostCommandIpcServiceOptions effective = options ?? new HostCommandIpcServiceOptions();
        string primaryToken = string.IsNullOrWhiteSpace(effective.PrimarySessionToken)
            ? CommandSessionToken.Generate()
            : effective.PrimarySessionToken;

        var bindings = new List<(string Token, CommandSessionPrincipal Principal)>
        {
            (
                primaryToken,
                new CommandSessionPrincipal(
                    effective.DefaultCallerId,
                    effective.DefaultGrantedScopes ?? CommandDomainScopes.All)
            )
        };

        if (effective.AdditionalPrincipals is not null)
            bindings.AddRange(effective.AdditionalPrincipals);

        var authenticator = new TokenCommandSessionAuthenticator(bindings);
        CommandIpcServerOptions serverOptions = effective.ServerOptions ?? new CommandIpcServerOptions
        {
            TimeProvider = effective.TimeProvider
        };

        var server = new CommandIpcServer(coordinator, listener, authenticator, serverOptions)
        {
            HostDocumentId = host is null ? null : () => host.DocumentId.ToString("D")
        };
        return new HostCommandIpcService(coordinator, server, primaryToken, ownsCoordinator);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return Server.StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        Server.StopAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_workspace is not null)
        {
            _workspace.Changed -= OnWorkspaceChanged;
            if (_workspace.PluginPngHost?.Owner == this)
                _workspace.PluginPngHost = null;
        }
        await Server.DisposeAsync().ConfigureAwait(false);
        if (_ownsCoordinator)
            Coordinator.Dispose();
    }

    public override string ToString() =>
        $"HostCommandIpcService(Transport={TransportKind}, Endpoint={EndpointDescription}, Running={IsRunning}, Token=[REDACTED])";
}
