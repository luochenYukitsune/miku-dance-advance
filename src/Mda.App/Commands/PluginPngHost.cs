// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Yukiori.Application.Commands;
using Yukiori.Plugins.Contracts;

namespace Mda.App.Commands;

/// <summary>Presented only to the trusted host, never to plugin code.</summary>
public sealed record PluginPngRequest(
    string PluginId, string PackageDigest, ProjectRevision Project, Guid RequestId, uint Frame);

/// <summary>The host chooses the path and dimensions. Replacing a file requires express consent.</summary>
public sealed record PluginPngApproval(string Destination, int Width, int Height, bool AllowOverwrite = false);

internal sealed class PluginPngHost(
    HostCommandIpcService owner,
    EditorProjectWorkspace workspace,
    Func<PluginPngRequest, CancellationToken, ValueTask<PluginPngApproval?>> approve)
{
    internal HostCommandIpcService Owner => owner;

    internal async ValueTask<PluginPngResult> RequestAsync(string pluginId, string digest, Guid id, uint frame,
        Func<bool> active, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!owner.IsRunning) return PluginPngResult.Denied;
        owner.Server.RefreshHostDocument();
        var target = owner.Coordinator.RevisionState.Current;
        bool Current() => owner.IsRunning && workspace.PluginPngHost == this && active() &&
            target.DocumentId == workspace.DocumentId.ToString("D") && target == owner.Coordinator.RevisionState.Current;
        if (!Current()) return PluginPngResult.Denied;

        var approval = await approve(new(pluginId, digest, target, id, frame), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (approval is null || !Current() || string.IsNullOrWhiteSpace(approval.Destination) ||
            !Path.IsPathFullyQualified(approval.Destination) ||
            !string.Equals(Path.GetExtension(approval.Destination), ".png", StringComparison.OrdinalIgnoreCase))
            return PluginPngResult.Denied;

        // Construct a closed payload here. Neither a program path nor an arbitrary command can enter from the plugin.
        var payload = JsonSerializer.Serialize(new
        {
            mediaKind = "PngImage", destination = approval.Destination,
            startFrame = frame, endFrame = frame, width = approval.Width, height = approval.Height,
            allowPngOverwrite = approval.AllowOverwrite
        });
        string caller = $"plugin:{pluginId}:{digest}";
        async Task<CommandResultEnvelope> Submit(string name, Guid key)
        {
            var envelope = new CommandEnvelope(CommandProtocolVersion.V1, $"{caller}:{key:N}",
                name, caller, CommandScopeSet.Of(CommandScopes.ExportRun), target.DocumentId, target.Revision, payload);
            try
            {
                return await owner.Coordinator.SubmitAsync(envelope, token).ConfigureAwait(false);
            }
            finally
            {
                // A local project switch during a submission defers reconciliation until the ledger settles.
                if (owner.IsRunning) owner.Server.RefreshHostDocument();
            }
        }

        var validation = await Submit(ExportCommandHandler.ValidateCommand, Guid.NewGuid()).ConfigureAwait(false);
        if (!validation.Succeeded || !Current()) return PluginPngResult.Denied;
        var result = await Submit(ExportCommandHandler.RunCommand, id).ConfigureAwait(false);
        if (!result.Succeeded) return PluginPngResult.Failed;
        return result.ReplayedFromLedger ? PluginPngResult.Replayed : PluginPngResult.Published;
    }
}
