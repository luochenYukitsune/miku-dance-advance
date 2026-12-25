// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.Commands;

/// <summary>A single command pinned to a document and revision, with an explicit scope request.</summary>
public sealed record CommandBatchItem(
    string CommandId,
    string CommandName,
    ProjectRevision Target,
    CommandScopeSet RequestedScopes,
    string PayloadJson = "{}");

public enum CommandBatchStatus
{
    NotSubmitted,
    Succeeded,
    Rejected,
    Indeterminate
}

/// <summary>
/// One result per input position. Target is the original precondition. Receipt, when available,
/// contains the host's actual revision and replay flag. Failure describes a missing receipt.
/// </summary>
public sealed record CommandBatchResult(
    string CommandId,
    ProjectRevision Target,
    CommandBatchStatus Status,
    CommandResultEnvelope? Receipt = null,
    Exception? Failure = null);

public static class CommandBatch
{
    /// <summary>
    /// Runs a fixed plan sequentially on an authenticated client, stopping at the first non-success.
    /// Earlier commits stand. Cancellation leaves unstarted items NotSubmitted. A cancelled wait,
    /// lost response or expired recovery window can leave a committed item Indeterminate.
    /// Check receipts and host state before continuing. Rejection of a retry says nothing about
    /// a previous attempt. Only SubmitAsync's configured idempotent retry policy applies.
    /// </summary>
    public static async Task<IReadOnlyList<CommandBatchResult>> SubmitBatchAsync(
        this YukioriCommandClient client,
        IReadOnlyList<CommandBatchItem> commands,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(commands);
        var plan = commands.ToArray();
        var results = new CommandBatchResult[plan.Length];
        for (int i = 0; i < plan.Length; i++)
        {
            // Do not let SubmitAsync generate an identity or fall back to all granted scopes.
            var item = plan[i];
            ArgumentNullException.ThrowIfNull(item);
            if (!ValidField(item.CommandId) || !ValidField(item.CommandName) || !ValidField(item.Target.DocumentId)
                || item.RequestedScopes is not { IsEmpty: false }
                || item.RequestedScopes.Scopes.Any(CommandEnvelope.ContainsUnpairedSurrogate))
                throw new ArgumentException($"Invalid batch identity, target or scopes at index {i}.", nameof(commands));

            results[i] = new(item.CommandId, item.Target, CommandBatchStatus.NotSubmitted);
        }

        for (int i = 0; i < plan.Length && !cancellationToken.IsCancellationRequested; i++)
        {
            results[i] = await SubmitItemAsync(client, plan[i], cancellationToken).ConfigureAwait(false);
            if (results[i].Status != CommandBatchStatus.Succeeded)
                break;
        }
        return Array.AsReadOnly(results);
    }

    private static bool ValidField(string value) =>
        !string.IsNullOrWhiteSpace(value) && !CommandEnvelope.ContainsUnpairedSurrogate(value);

    private static async Task<CommandBatchResult> SubmitItemAsync(
        YukioriCommandClient client, CommandBatchItem item, CancellationToken cancellationToken)
    {
        try
        {
            var receipt = await client.SubmitAsync(item.CommandName, item.PayloadJson, item.CommandId,
                item.Target.DocumentId, item.Target.Revision, item.RequestedScopes.Scopes, cancellationToken)
                .ConfigureAwait(false);
            var status = receipt.Error?.Code switch
            {
                null => CommandBatchStatus.Succeeded,
                // Finalization or rollback can fail after a host effect. Keep the full receipt.
                CommandErrorCode.SnapshotResyncRequired or CommandErrorCode.Cancelled or
                    CommandErrorCode.ExecutionFailed => CommandBatchStatus.Indeterminate,
                _ => CommandBatchStatus.Rejected
            };
            return new(item.CommandId, item.Target, status, receipt);
        }
        catch (YukioriCommandClientException ex) when (ex.ErrorCode is CommandWireErrorCodes.Unauthorized
            or CommandWireErrorCodes.InvalidEnvelope or CommandWireErrorCodes.InvalidPayload
            or CommandWireErrorCodes.HandshakeRequired)
        {
            return new(item.CommandId, item.Target, CommandBatchStatus.Rejected, Failure: ex);
        }
        catch (Exception ex) when (ex is YukioriCommandClientException or OperationCanceledException
            or TimeoutException or System.Net.Sockets.SocketException
            or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // A response frame limit or a failed reconnect can follow a committed command.
            return new(item.CommandId, item.Target, CommandBatchStatus.Indeterminate, Failure: ex);
        }
    }
}
