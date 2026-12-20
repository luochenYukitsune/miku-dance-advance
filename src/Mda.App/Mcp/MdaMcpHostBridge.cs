// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using System.Text.Json.Schema;
using Mda.App.Commands;
using Yukiori.Application.Commands;
using Yukiori.Application.Mcp;

namespace Mda.App.Mcp;

/// <summary>
/// A trusted host binds one authenticated peer's NDJSON streams to its running command service.
/// The host chooses the caller and policy out of band and keeps approval authority off the wire.
/// Dispose this session before stopping the service. The bridge never owns the shared coordinator.
/// </summary>
public sealed class MdaMcpHostBridge : IAsyncDisposable
{
    private readonly McpNdjsonTransport _transport;

    public McpSession Session { get; }
    public IMcpConfirmationHostAuthority Confirmations { get; }

    public MdaMcpHostBridge(
        HostCommandIpcService host,
        Stream input,
        Stream output,
        string callerId,
        McpAuthorizationPolicy? policy = null,
        TimeProvider? timeProvider = null,
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (!host.IsRunning)
            throw new InvalidOperationException("Start the command service before attaching an MCP peer.");

        var store = new McpConfirmationTokenStore(timeProvider);
        Confirmations = store.AsHostAuthority();
        var dispatcher = McpJsonRpcDispatcher.ForCommandServer(
            host.Server, CreateCatalog(), store.AsClientGate(), timeProvider: timeProvider);
        Session = new McpSession(callerId, policy,
            options: new McpSessionOptions { RequireWriteTarget = true },
            confirmationAuthority: Confirmations, timeProvider: timeProvider);
        _transport = new McpNdjsonTransport(input, output, dispatcher, Session, leaveOpen: leaveOpen);
    }

    public Task<bool> PumpNextMessageAsync(CancellationToken cancellationToken = default) =>
        _transport.PumpNextMessageAsync(cancellationToken);

    /// <summary>Run one peer to EOF, failure or cancellation and revoke its outstanding approvals.</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _transport.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Session.Close();
        }
    }

    public ValueTask DisposeAsync() => _transport.DisposeAsync();

    private static McpToolCatalog CreateCatalog()
    {
        var catalog = new McpToolCatalog();
        var options = new JsonSerializerOptions(HostCommandJson.ReadOptions);
        options.MakeReadOnly(populateMissingResolver: true);
        foreach (var registration in HostCommandDispatcher.CreateDefaultHandlers().SelectMany(h => h.GetRegistrations()))
        {
            string name = registration.CommandName;
            var schema = options.GetJsonSchemaAsNode(registration.PayloadType);
            schema["type"] = "object";
            schema["additionalProperties"] = false;
            McpToolRiskLevel risk = Classify(name);
            string description = risk == McpToolRiskLevel.ReadOnly
                ? $"Read {name} from the active MDA project."
                : $"Run {name} on the active MDA project. Supply commandId, documentId and expectedRevision in params._meta.";
            catalog.Register(new McpToolDescriptor(
                "mda." + name, McpToolVersion.V1, description,
                CommandScopeSet.Of(registration.RequiredScope), risk, schema.ToJsonString(), name));
        }
        return catalog;
    }

    // New commands must be classified explicitly before the host can advertise them.
    private static McpToolRiskLevel Classify(string name) => name switch
    {
        CharacterCommandHandler.ListCommand or MotionCommandHandler.GetCommand or
        CameraCommandHandler.GetCommand or LightingCommandHandler.GetCommand or
        SceneCommandHandler.SnapshotCommand or ExportCommandHandler.ValidateCommand => McpToolRiskLevel.ReadOnly,

        CharacterCommandHandler.RemoveCommand or MotionCommandHandler.BoneRemoveCommand or
        MotionCommandHandler.MorphRemoveCommand or LightingCommandHandler.NativeRemoveCommand or
        LightingCommandHandler.GroupRemoveCommand or SceneCommandHandler.NewCommand or
        ExportCommandHandler.RunCommand => McpToolRiskLevel.Sensitive,

        CharacterCommandHandler.AddCommand or CharacterCommandHandler.TransformCommand or
        CharacterCommandHandler.RenameCommand or CharacterCommandHandler.VisibilityCommand or
        CharacterCommandHandler.PurposeCommand or MotionCommandHandler.SeekCommand or
        MotionCommandHandler.BoneSetCommand or MotionCommandHandler.MorphSetCommand or
        MotionCommandHandler.IkSetCommand or MotionCommandHandler.FlagsSetCommand or
        CameraCommandHandler.SetCommand or LightingCommandHandler.MainSetCommand or
        LightingCommandHandler.SelfShadowSetCommand or LightingCommandHandler.NativeAddCommand or
        LightingCommandHandler.NativeUpdateCommand or LightingCommandHandler.GroupAddCommand or
        LightingCommandHandler.SettingsSetCommand or SceneCommandHandler.SettingsUpdateCommand or
        SceneCommandHandler.SelectionSetCommand or SceneCommandHandler.UndoCommand or
        SceneCommandHandler.RedoCommand => McpToolRiskLevel.Authoring,

        _ => throw new InvalidOperationException($"No MCP risk classification for command '{name}'.")
    };
}
