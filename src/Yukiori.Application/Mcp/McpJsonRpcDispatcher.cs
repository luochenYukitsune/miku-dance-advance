// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Mcp;

/// <summary>
/// Pure-BCL JSON-RPC 2.0 MCP protocol dispatcher bridging <see cref="McpSession"/>,
/// <see cref="McpToolCatalog"/>, <see cref="IMcpConfirmationChallengeGate"/>, and 5C
/// <see cref="UnifiedCommandCoordinator"/>.
/// </summary>
/// <remarks>
/// Strips protocol <c>_meta</c> prior to canonical argument hashing and forwards
/// <c>Scopes = tool.RequiredScopes</c> on every <see cref="CommandEnvelope"/> so downgraded sessions
/// can safely replay previously authorized receipts whose scopes remain covered while blocking
/// replay of higher-privilege receipts.
/// </remarks>
public sealed class McpJsonRpcDispatcher
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonWriterOptions CompactRelaxedJsonWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Func<CommandEnvelope, CancellationToken, Task<CommandResultEnvelope>> _submit;
    private readonly McpToolCatalog _catalog;
    private readonly IMcpConfirmationChallengeGate _confirmationGate;
    private readonly CanonicalJsonOptions _jsonOptions;
    private readonly TimeProvider _timeProvider;

    public McpJsonRpcDispatcher(
        UnifiedCommandCoordinator coordinator,
        McpToolCatalog catalog,
        IMcpConfirmationChallengeGate confirmationGate,
        CanonicalJsonOptions? jsonOptions = null,
        TimeProvider? timeProvider = null)
        : this((coordinator ?? throw new ArgumentNullException(nameof(coordinator))).SubmitAsync,
            catalog, confirmationGate, jsonOptions, timeProvider)
    {
    }

    private McpJsonRpcDispatcher(
        Func<CommandEnvelope, CancellationToken, Task<CommandResultEnvelope>> submit,
        McpToolCatalog catalog,
        IMcpConfirmationChallengeGate confirmationGate,
        CanonicalJsonOptions? jsonOptions,
        TimeProvider? timeProvider)
    {
        _submit = submit;
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _confirmationGate = confirmationGate ?? throw new ArgumentNullException(nameof(confirmationGate));
        _jsonOptions = jsonOptions ?? CanonicalJsonOptions.Default;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Shares the active host's document tracking, command ledger and event stream.</summary>
    public static McpJsonRpcDispatcher ForCommandServer(
        CommandIpcServer server,
        McpToolCatalog catalog,
        IMcpConfirmationChallengeGate confirmationGate,
        CanonicalJsonOptions? jsonOptions = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        return new McpJsonRpcDispatcher(server.SubmitHostCommandAsync, catalog, confirmationGate, jsonOptions, timeProvider);
    }

    public Task<string?> DispatchAsync(
        McpSession session,
        string requestJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (requestJson is null)
        {
            return Task.FromResult<string?>(FormatErrorResponse(
                JsonRpcId.Null,
                new McpError(McpErrorCode.ParseError, "JSON-RPC request payload must not be null.")));
        }

        byte[] utf8Bytes;
        try
        {
            utf8Bytes = StrictUtf8.GetBytes(requestJson);
        }
        catch (EncoderFallbackException)
        {
            return Task.FromResult<string?>(FormatErrorResponse(
                JsonRpcId.Null,
                new McpError(McpErrorCode.ParseError, "JSON-RPC request contains invalid UTF-16 surrogate data.")));
        }

        return DispatchAsync(session, utf8Bytes.AsMemory(), cancellationToken);
    }

    public async Task<string?> DispatchAsync(
        McpSession session,
        ReadOnlyMemory<byte> requestUtf8,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!CanonicalJsonHasher.TryCanonicalizeAndHash(
            requestUtf8.Span,
            out CanonicalJsonDigest requestDigest,
            out CommandError? parseError,
            _jsonOptions))
        {
            McpError mappedParseError = MapRequestParseError(parseError!);
            return FormatErrorResponse(JsonRpcId.Null, mappedParseError);
        }

        using JsonDocument doc = JsonDocument.Parse(requestDigest.CanonicalJson);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return FormatErrorResponse(
                JsonRpcId.Null,
                new McpError(McpErrorCode.InvalidRequest, "JSON-RPC 2.0 message root must be a JSON object."));
        }

        if (!TryParseRequestId(root, out bool hasId, out JsonRpcId id, out McpError? idError))
            return FormatErrorResponse(JsonRpcId.Null, idError!);

        JsonRpcId errorId = hasId ? id : JsonRpcId.Null;

        if (!root.TryGetProperty("jsonrpc", out JsonElement jsonRpcEl) ||
            jsonRpcEl.ValueKind != JsonValueKind.String ||
            !string.Equals(jsonRpcEl.GetString(), "2.0", StringComparison.Ordinal))
        {
            return FormatErrorResponse(
                errorId,
                new McpError(McpErrorCode.InvalidRequest, "JSON-RPC 2.0 request requires 'jsonrpc' set to '2.0'."));
        }

        if (!root.TryGetProperty("method", out JsonElement methodEl) ||
            methodEl.ValueKind != JsonValueKind.String)
        {
            return FormatErrorResponse(
                errorId,
                new McpError(McpErrorCode.InvalidRequest, "JSON-RPC 2.0 request requires a string 'method'."));
        }

        string method = methodEl.GetString()!;
        if (string.IsNullOrWhiteSpace(method))
        {
            return FormatErrorResponse(
                errorId,
                new McpError(McpErrorCode.InvalidRequest, "JSON-RPC 2.0 'method' must not be empty."));
        }

        bool hasParams = root.TryGetProperty("params", out JsonElement paramsEl) &&
                         paramsEl.ValueKind != JsonValueKind.Null;
        if (hasParams && paramsEl.ValueKind != JsonValueKind.Object)
        {
            return hasId
                ? FormatErrorResponse(id, new McpError(McpErrorCode.InvalidParams, "MCP request 'params' must be a JSON object."))
                : null;
        }

        try
        {
            return method switch
            {
                "initialize" => HandleInitialize(session, hasId, id, hasParams, paramsEl),
                "notifications/initialized" => HandleInitializedNotification(session, hasId, id),
                "ping" => HandlePing(session, hasId, id),
                "tools/list" => HandleToolsList(session, hasId, id),
                "tools/call" => await HandleToolsCallAsync(session, hasId, id, hasParams, paramsEl, cancellationToken).ConfigureAwait(false),
                _ => hasId
                    ? FormatErrorResponse(id, new McpError(McpErrorCode.MethodNotFound, $"MCP method '{method}' is not supported."))
                    : null
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return hasId
                ? FormatErrorResponse(id, new McpError(McpErrorCode.InternalError, "An internal error occurred while processing the MCP request."))
                : null;
        }
    }

    private static string? HandleInitialize(
        McpSession session,
        bool hasId,
        JsonRpcId id,
        bool hasParams,
        JsonElement paramsEl)
    {
        if (!hasId)
            return null;

        if (!hasParams ||
            !paramsEl.TryGetProperty("protocolVersion", out JsonElement versionEl) ||
            versionEl.ValueKind != JsonValueKind.String)
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.InvalidParams, "'initialize' requires a string 'protocolVersion' parameter."));
        }

        string requestedVersion = versionEl.GetString()!;
        McpPeerInfo? clientInfo = null;
        if (paramsEl.TryGetProperty("clientInfo", out JsonElement clientInfoEl))
        {
            if (clientInfoEl.ValueKind != JsonValueKind.Object)
            {
                return FormatErrorResponse(
                    id,
                    new McpError(McpErrorCode.InvalidParams, "'initialize' parameter 'clientInfo' must be an object."));
            }

            string? rawClientName = clientInfoEl.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString()
                : null;
            string clientName = string.IsNullOrWhiteSpace(rawClientName) ? "unknown" : rawClientName.Trim();

            string? rawClientVersion = clientInfoEl.TryGetProperty("version", out JsonElement cVerEl) && cVerEl.ValueKind == JsonValueKind.String
                ? cVerEl.GetString()
                : null;
            string clientVersion = string.IsNullOrWhiteSpace(rawClientVersion) ? "0.0.0" : rawClientVersion.Trim();

            clientInfo = new McpPeerInfo(clientName, clientVersion);
        }

        if (!session.TryBeginInitialize(requestedVersion, clientInfo, out McpError? initError))
            return FormatErrorResponse(id, initError!);

        return FormatSuccessResponse(id, writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("protocolVersion", session.NegotiatedProtocolVersion);
            writer.WriteStartObject("capabilities");
            writer.WriteStartObject("tools");
            writer.WriteBoolean("listChanged", false);
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteStartObject("serverInfo");
            writer.WriteString("name", session.ServerInfo.Name);
            writer.WriteString("version", session.ServerInfo.Version);
            writer.WriteEndObject();
            writer.WriteEndObject();
        });
    }

    private static string? HandleInitializedNotification(McpSession session, bool hasId, JsonRpcId id)
    {
        if (hasId)
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.InvalidRequest, "'notifications/initialized' must be sent as a JSON-RPC notification without 'id'."));
        }

        session.TryMarkInitialized(out _);
        return null;
    }

    private static string? HandlePing(McpSession session, bool hasId, JsonRpcId id)
    {
        if (!hasId)
            return null;

        if (session.State == McpSessionState.Closed)
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.SessionClosed, $"MCP session '{session.SessionId}' is closed."));
        }

        return FormatSuccessResponse(id, writer =>
        {
            writer.WriteStartObject();
            writer.WriteEndObject();
        });
    }

    private string? HandleToolsList(McpSession session, bool hasId, JsonRpcId id)
    {
        if (!hasId)
            return null;

        if (!session.TryEnsureReady(out McpError? stateError))
            return FormatErrorResponse(id, stateError!);

        McpAuthorizationPolicy activePolicy = session.Policy;
        IReadOnlyList<McpToolDescriptor> visibleTools = _catalog.ListVisible(activePolicy);
        long catalogVersion = _catalog.CatalogVersion;

        return FormatSuccessResponse(id, writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("catalogVersion", catalogVersion);
            writer.WriteStartArray("tools");

            foreach (McpToolDescriptor tool in visibleTools)
            {
                McpAuthorizationDecision decision = activePolicy.Evaluate(tool);
                writer.WriteStartObject();
                writer.WriteString("name", tool.Name);
                writer.WriteString("description", tool.Description);
                writer.WritePropertyName("inputSchema");
                writer.WriteRawValue(tool.InputSchemaJson, skipInputValidation: true);

                writer.WriteStartObject("annotations");
                writer.WriteBoolean("readOnlyHint", tool.RiskLevel == McpToolRiskLevel.ReadOnly);
                writer.WriteBoolean("destructiveHint", tool.RiskLevel == McpToolRiskLevel.Sensitive);
                writer.WriteBoolean("idempotentHint", tool.SupportsIdempotency);
                writer.WriteBoolean("requiresConfirmation", decision.Kind == McpAuthorizationDecisionKind.RequiresConfirmation);
                writer.WriteString("version", tool.Version.WireFormat);
                writer.WriteString("riskLevel", tool.RiskLevel.ToString());
                writer.WriteStartArray("requiredScopes");
                foreach (string scope in tool.RequiredScopes.Scopes)
                    writer.WriteStringValue(scope);
                writer.WriteEndArray();
                writer.WriteEndObject();

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    private static readonly CommandError NeedsEffectConfirmation =
        new(CommandErrorCode.Unauthorized, "The resolved edit requires confirmation.");

    private void AuthorizeEffect(McpSession session, McpToolDescriptor requested, CommandEditEffect effect, bool confirmed)
    {
        if (!effect.TargetBound)
            throw new CommandRejectedException(new CommandError(CommandErrorCode.InvalidPayload,
                "Overwriting a key requires an explicit target frame."));

        var policy = session.Policy;
        if (session.State != McpSessionState.Ready ||
            (effect.Sensitive && policy.MaxRiskLevel < McpToolRiskLevel.Sensitive))
            throw new UnauthorizedAccessException("The current session cannot perform this edit.");

        // Evaluate every affected tool before offering a challenge. Granting confirmation
        // can never supply a missing permission for another part of the same transaction.
        bool needsConfirmation = effect.Sensitive;
        Check(requested);
        if (effect.CommandName != requested.CommandName)
            Check(Resolve(effect.CommandName));
        if (effect.AdditionalCommandName is { } additional)
            Check(Resolve(additional));

        if (!confirmed && needsConfirmation)
            throw new CommandRejectedException(NeedsEffectConfirmation);

        McpToolDescriptor Resolve(string? command) =>
            _catalog.ListAll().FirstOrDefault(candidate => candidate.CommandName == command)
            ?? throw new UnauthorizedAccessException("The edit is not bound to a known tool.");

        void Check(McpToolDescriptor tool)
        {
            var decision = policy.Evaluate(tool);
            if (decision.Kind == McpAuthorizationDecisionKind.Denied)
                throw new UnauthorizedAccessException(decision.Reason);
            needsConfirmation |= decision.Kind == McpAuthorizationDecisionKind.RequiresConfirmation;
        }
    }

    private string Challenge(JsonRpcId id, McpToolDescriptor tool,
        McpConfirmationRequestBinding binding, McpToolRiskLevel risk)
    {
        if (!_confirmationGate.TryCreateChallenge(binding, out McpConfirmationChallenge? challenge, out McpError? createError))
            return FormatErrorResponse(id, createError!);

        string challengeData = McpError.BuildJsonObject(writer =>
        {
            writer.WriteString("challengeId", challenge!.ChallengeId);
            writer.WriteString("toolName", challenge.ToolName);
            writer.WriteString("toolVersion", challenge.ToolVersion.WireFormat);
            writer.WriteString("riskLevel", risk.ToString());
            writer.WriteString("argumentsHash", challenge.CanonicalArgumentsHash);
            if (challenge.DocumentId is not null)
                writer.WriteString("documentId", challenge.DocumentId);
            if (challenge.ExpectedRevision.HasValue)
                writer.WriteNumber("expectedRevision", challenge.ExpectedRevision.Value);
            writer.WriteString("expiresAtUtc", challenge.ExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteStartArray("requiredScopes");
            foreach (string scope in challenge.RequiredScopes.Scopes)
                writer.WriteStringValue(scope);
            writer.WriteEndArray();
        });

        return FormatErrorResponse(
            id,
            new McpError(
                McpErrorCode.ConfirmationRequired,
                $"Tool '{tool.Name}' requires explicit host confirmation before execution.",
                challengeData));
    }

    private async Task<string?> HandleToolsCallAsync(
        McpSession session,
        bool hasId,
        JsonRpcId id,
        bool hasParams,
        JsonElement paramsEl,
        CancellationToken cancellationToken)
    {
        if (!hasId)
            return null;

        if (!session.TryEnsureReady(out McpError? stateError))
            return FormatErrorResponse(id, stateError!);

        if (!hasParams ||
            !paramsEl.TryGetProperty("name", out JsonElement nameEl) ||
            nameEl.ValueKind != JsonValueKind.String)
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.InvalidParams, "'tools/call' requires a string 'name' parameter."));
        }

        string toolName = nameEl.GetString()!;
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.InvalidParams, "'tools/call' parameter 'name' must not be empty."));
        }

        bool hasArguments = paramsEl.TryGetProperty("arguments", out JsonElement argumentsEl) &&
                            argumentsEl.ValueKind != JsonValueKind.Null;
        if (hasArguments && argumentsEl.ValueKind != JsonValueKind.Object)
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.InvalidParams, "'tools/call' parameter 'arguments' must be a JSON object."));
        }

        bool hasParamsMeta = paramsEl.TryGetProperty("_meta", out JsonElement paramsMetaEl);
        JsonElement argsMetaEl = default;
        bool hasArgsMeta = hasArguments && argumentsEl.TryGetProperty("_meta", out argsMetaEl);
        if (hasParamsMeta && hasArgsMeta)
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.InvalidParams, "Ambiguous '_meta' provided in both 'params' and 'arguments'."));
        }

        JsonElement? metaElement = null;
        if (hasParamsMeta)
            metaElement = paramsMetaEl;
        else if (hasArgsMeta)
            metaElement = argsMetaEl;

        if (!TryParseCallMetadata(metaElement, out CallMetadata metadata, out McpError? metaError))
            return FormatErrorResponse(id, metaError!);

        // Strip top-level '_meta' from arguments BEFORE canonicalization and SHA-256 hashing.
        if (!TryStripMetaAndCanonicalizeArguments(hasArguments, argumentsEl, out CanonicalJsonDigest argsDigest, out McpError? argsError))
            return FormatErrorResponse(id, argsError!);

        if (!_catalog.TryGet(toolName, out McpToolDescriptor? tool))
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.ToolNotFound, $"MCP tool '{toolName}' is not registered."));
        }

        if (metadata.RequestedToolVersion.HasValue && metadata.RequestedToolVersion.Value != tool!.Version)
        {
            string versionData = McpError.BuildJsonObject(writer =>
            {
                writer.WriteString("toolName", tool.Name);
                writer.WriteString("requestedVersion", metadata.RequestedToolVersion.Value.WireFormat);
                writer.WriteString("registeredVersion", tool.Version.WireFormat);
            });
            return FormatErrorResponse(
                id,
                new McpError(
                    McpErrorCode.UnsupportedProtocolVersion,
                    $"Tool '{tool.Name}' version '{metadata.RequestedToolVersion.Value}' does not match registered version '{tool.Version}'.",
                    versionData));
        }

        McpAuthorizationDecision decision = session.AuthorizeTool(tool!);
        if (decision.Kind == McpAuthorizationDecisionKind.Denied)
        {
            string authData = McpError.BuildJsonObject(writer =>
            {
                writer.WriteString("toolName", tool!.Name);
                writer.WriteString("policyPreset", session.Policy.Preset.ToString());
                if (decision.DeniedScopes is { IsEmpty: false })
                {
                    writer.WriteStartArray("deniedScopes");
                    foreach (string scope in decision.DeniedScopes.Scopes)
                        writer.WriteStringValue(scope);
                    writer.WriteEndArray();
                }
                if (decision.MissingScopes is { IsEmpty: false })
                {
                    writer.WriteStartArray("missingScopes");
                    foreach (string scope in decision.MissingScopes.Scopes)
                        writer.WriteStringValue(scope);
                    writer.WriteEndArray();
                }
            });
            return FormatErrorResponse(id, new McpError(McpErrorCode.Unauthorized, decision.Reason, authData));
        }

        if (!tool!.TryValidateArguments(argsDigest.CanonicalJson, out McpError? schemaError))
            return FormatErrorResponse(id, schemaError!);

        if (session.Options.RequireWriteTarget && tool.MutatesState &&
            (metadata.CommandId is null || metadata.DocumentId is null || metadata.ExpectedRevision is null))
        {
            return FormatErrorResponse(id, new McpError(McpErrorCode.InvalidParams,
                "Writes require _meta.commandId, _meta.documentId and _meta.expectedRevision."));
        }

        var binding = new McpConfirmationRequestBinding(
            session.SessionId,
            session.CallerId,
            tool.Name,
            tool.Version,
            argsDigest.Sha256Hex,
            metadata.DocumentId,
            metadata.ExpectedRevision,
            tool.RequiredScopes);

        if (metadata.Confirmation is { } credential)
        {
            if (!_confirmationGate.TryConsumeApprovedToken(
                credential.ChallengeId, credential.Token, binding, out _, out McpError? confirmationError))
                return FormatErrorResponse(id, confirmationError!);
        }
        else if (decision.Kind == McpAuthorizationDecisionKind.RequiresConfirmation)
        {
            return Challenge(id, tool, binding, tool.RiskLevel);
        }

        if (session.State == McpSessionState.Closed)
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.SessionClosed, $"MCP session '{session.SessionId}' is closed."));
        }

        string effectiveCommandId = metadata.CommandId ?? $"mcp-{session.SessionId}-{Guid.NewGuid():N}";
        var envelope = new CommandEnvelope(
            protocolVersion: metadata.CommandProtocolVersion,
            commandId: effectiveCommandId,
            commandName: tool.CommandName,
            callerId: session.CallerId,
            scopes: tool.RequiredScopes,
            documentId: metadata.DocumentId,
            expectedRevision: metadata.ExpectedRevision,
            payloadJson: argsDigest.CanonicalJson,
            issuedAtUtc: _timeProvider.GetUtcNow())
        {
            EffectGuard = effect => AuthorizeEffect(session, tool, effect, metadata.Confirmation.HasValue)
        };

        CommandResultEnvelope commandResult;
        try
        {
            commandResult = await _submit(envelope, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return FormatErrorResponse(
                id,
                new McpError(McpErrorCode.SessionClosed, "Command coordinator has been disposed."));
        }

        if (!commandResult.Succeeded)
        {
            if (ReferenceEquals(commandResult.Error, NeedsEffectConfirmation))
                return Challenge(id, tool, binding, McpToolRiskLevel.Sensitive);
            McpError mapped = McpError.FromCommandError(commandResult.Error!, commandResult.Revision);
            return FormatErrorResponse(id, mapped);
        }

        string rawResultText = string.IsNullOrWhiteSpace(commandResult.ResultJson) ? "{}" : commandResult.ResultJson;
        using JsonDocument? resultDoc = TryParseJsonDocument(rawResultText);
        string contentText = resultDoc is not null
            ? SerializeCompactJson(resultDoc.RootElement)
            : rawResultText;

        return FormatSuccessResponse(id, writer =>
        {
            writer.WriteStartObject();

            writer.WriteStartArray("content");
            writer.WriteStartObject();
            writer.WriteString("type", "text");
            writer.WriteString("text", contentText);
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WritePropertyName("structuredContent");
            if (resultDoc is not null && resultDoc.RootElement.ValueKind == JsonValueKind.Object)
            {
                resultDoc.RootElement.WriteTo(writer);
            }
            else if (resultDoc is not null)
            {
                writer.WriteStartObject();
                writer.WritePropertyName("value");
                resultDoc.RootElement.WriteTo(writer);
                writer.WriteEndObject();
            }
            else
            {
                writer.WriteStartObject();
                writer.WriteString("text", rawResultText);
                writer.WriteEndObject();
            }

            // Failed command executions are mapped to JSON-RPC error responses above; successful tool responses report isError=false.
            writer.WriteBoolean("isError", false);

            writer.WriteStartObject("_meta");
            writer.WriteString("commandId", commandResult.CommandId);
            writer.WriteString("protocolVersion", commandResult.ProtocolVersion.WireFormat);
            writer.WriteBoolean("replayedFromLedger", commandResult.ReplayedFromLedger);
            if (commandResult.Revision.HasValue)
            {
                writer.WriteStartObject("revision");
                writer.WriteString("documentId", commandResult.Revision.Value.DocumentId);
                writer.WriteNumber("revision", commandResult.Revision.Value.Revision);
                writer.WriteEndObject();
            }
            writer.WriteString("completedAtUtc", commandResult.CompletedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            writer.WriteEndObject();

            writer.WriteEndObject();
        });
    }

    private bool TryStripMetaAndCanonicalizeArguments(
        bool hasArguments,
        JsonElement argumentsEl,
        out CanonicalJsonDigest digest,
        out McpError? error)
    {
        byte[] strippedUtf8;
        if (!hasArguments)
        {
            strippedUtf8 = "{}"u8.ToArray();
        }
        else
        {
            using var buffer = new MemoryStream(128);
            using (var writer = new Utf8JsonWriter(buffer, CompactRelaxedJsonWriterOptions))
            {
                writer.WriteStartObject();
                foreach (JsonProperty property in argumentsEl.EnumerateObject())
                {
                    if (string.Equals(property.Name, "_meta", StringComparison.Ordinal))
                        continue;

                    property.WriteTo(writer);
                }
                writer.WriteEndObject();
            }

            strippedUtf8 = buffer.ToArray();
        }

        if (!CanonicalJsonHasher.TryCanonicalizeAndHash(
            strippedUtf8,
            out digest,
            out CommandError? cmdError,
            _jsonOptions))
        {
            error = McpError.FromCommandError(cmdError!);
            return false;
        }

        error = null;
        return true;
    }

    private static bool TryParseCallMetadata(
        JsonElement? metaElement,
        out CallMetadata metadata,
        out McpError? error)
    {
        string? commandId = null;
        string? documentId = null;
        long? expectedRevision = null;
        CommandProtocolVersion protocolVersion = CommandProtocolVersion.V1;
        McpToolVersion? toolVersion = null;
        ConfirmationCredential? confirmation = null;

        if (!metaElement.HasValue || metaElement.Value.ValueKind == JsonValueKind.Null)
        {
            metadata = new CallMetadata(commandId, documentId, expectedRevision, protocolVersion, toolVersion, confirmation);
            error = null;
            return true;
        }

        JsonElement meta = metaElement.Value;
        if (meta.ValueKind != JsonValueKind.Object)
        {
            metadata = default;
            error = new McpError(McpErrorCode.InvalidParams, "'_meta' must be a JSON object.");
            return false;
        }

        if (meta.TryGetProperty("commandId", out JsonElement cmdIdEl) && cmdIdEl.ValueKind != JsonValueKind.Null)
        {
            if (cmdIdEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(cmdIdEl.GetString()))
            {
                metadata = default;
                error = new McpError(McpErrorCode.InvalidParams, "'_meta.commandId' must be a non-empty string.");
                return false;
            }
            commandId = cmdIdEl.GetString()!;
        }

        if (meta.TryGetProperty("documentId", out JsonElement docIdEl) && docIdEl.ValueKind != JsonValueKind.Null)
        {
            if (docIdEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(docIdEl.GetString()))
            {
                metadata = default;
                error = new McpError(McpErrorCode.InvalidParams, "'_meta.documentId' must be a non-empty string.");
                return false;
            }
            documentId = docIdEl.GetString()!;
        }

        if (meta.TryGetProperty("expectedRevision", out JsonElement revEl) && revEl.ValueKind != JsonValueKind.Null)
        {
            if (revEl.ValueKind != JsonValueKind.Number || !revEl.TryGetInt64(out long rev) || rev < 0)
            {
                metadata = default;
                error = new McpError(McpErrorCode.InvalidParams, "'_meta.expectedRevision' must be a non-negative integer.");
                return false;
            }
            expectedRevision = rev;
        }

        if (meta.TryGetProperty("protocolVersion", out JsonElement protoEl) && protoEl.ValueKind != JsonValueKind.Null)
        {
            if (protoEl.ValueKind != JsonValueKind.String ||
                !CommandProtocolVersion.TryParse(protoEl.GetString(), out CommandProtocolVersion parsedProto))
            {
                metadata = default;
                error = new McpError(McpErrorCode.InvalidParams, "'_meta.protocolVersion' must be a valid '<major>.<minor>' version.");
                return false;
            }

            if (!parsedProto.IsSupported)
            {
                metadata = default;
                error = new McpError(
                    McpErrorCode.UnsupportedProtocolVersion,
                    $"Command protocol version '{parsedProto.WireFormat}' is not supported. Supported version is '{CommandProtocolVersion.V1WireFormat}'.");
                return false;
            }

            protocolVersion = parsedProto;
        }

        if (meta.TryGetProperty("toolVersion", out JsonElement toolVerEl) && toolVerEl.ValueKind != JsonValueKind.Null)
        {
            if (toolVerEl.ValueKind != JsonValueKind.String ||
                !McpToolVersion.TryParse(toolVerEl.GetString(), out McpToolVersion parsedToolVer))
            {
                metadata = default;
                error = new McpError(McpErrorCode.InvalidParams, "'_meta.toolVersion' must be a valid '<major>.<minor>.<patch>' version.");
                return false;
            }

            toolVersion = parsedToolVer;
        }

        if (meta.TryGetProperty("confirmation", out JsonElement confirmEl) && confirmEl.ValueKind != JsonValueKind.Null)
        {
            if (confirmEl.ValueKind != JsonValueKind.Object)
            {
                metadata = default;
                error = new McpError(McpErrorCode.ConfirmationInvalid, "'_meta.confirmation' must be a JSON object.");
                return false;
            }

            string? challengeId = confirmEl.TryGetProperty("challengeId", out JsonElement cidEl) && cidEl.ValueKind == JsonValueKind.String
                ? cidEl.GetString()
                : null;
            string? token = confirmEl.TryGetProperty("token", out JsonElement tokEl) && tokEl.ValueKind == JsonValueKind.String
                ? tokEl.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(challengeId) || string.IsNullOrWhiteSpace(token))
            {
                metadata = default;
                error = new McpError(McpErrorCode.ConfirmationInvalid, "'_meta.confirmation' requires non-empty string 'challengeId' and 'token'.");
                return false;
            }

            confirmation = new ConfirmationCredential(challengeId, token);
        }

        metadata = new CallMetadata(commandId, documentId, expectedRevision, protocolVersion, toolVersion, confirmation);
        error = null;
        return true;
    }

    private static bool TryParseRequestId(
        JsonElement root,
        out bool hasId,
        out JsonRpcId id,
        out McpError? error)
    {
        if (!root.TryGetProperty("id", out JsonElement idEl))
        {
            hasId = false;
            id = JsonRpcId.Null;
            error = null;
            return true;
        }

        hasId = true;
        switch (idEl.ValueKind)
        {
            case JsonValueKind.Null:
                id = JsonRpcId.Null;
                error = null;
                return true;

            case JsonValueKind.String:
                id = JsonRpcId.FromString(idEl.GetString()!);
                error = null;
                return true;

            case JsonValueKind.Number:
                id = JsonRpcId.FromNumberRaw(idEl.GetRawText());
                error = null;
                return true;

            default:
                id = JsonRpcId.Null;
                error = new McpError(McpErrorCode.InvalidRequest, "JSON-RPC 2.0 'id' must be a string, number, or null.");
                return false;
        }
    }

    private static McpError MapRequestParseError(CommandError parseError) =>
        parseError.Code switch
        {
            CommandErrorCode.PayloadSizeLimitExceeded => new McpError(McpErrorCode.PayloadTooLarge, parseError.Message),
            CommandErrorCode.PayloadDepthLimitExceeded => new McpError(McpErrorCode.PayloadDepthExceeded, parseError.Message),
            CommandErrorCode.DuplicateJsonKey => new McpError(McpErrorCode.DuplicateJsonKey, parseError.Message),
            _ => new McpError(McpErrorCode.ParseError, parseError.Message)
        };

    private static JsonDocument? TryParseJsonDocument(string text)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string SerializeCompactJson(JsonElement element)
    {
        using var stream = new MemoryStream(128);
        using (var writer = new Utf8JsonWriter(stream, CompactRelaxedJsonWriterOptions))
        {
            element.WriteTo(writer);
        }

        return StrictUtf8.GetString(stream.ToArray());
    }

    internal static string FormatErrorResponseJson(McpError error) => FormatErrorResponse(JsonRpcId.Null, error);

    private static string FormatSuccessResponse(JsonRpcId id, Action<Utf8JsonWriter> writeResult)
    {
        using var stream = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            id.WriteTo(writer);
            writer.WritePropertyName("result");
            writeResult(writer);
            writer.WriteEndObject();
        }

        return StrictUtf8.GetString(stream.ToArray());
    }

    private static string FormatErrorResponse(JsonRpcId id, McpError error)
    {
        using var stream = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            id.WriteTo(writer);
            writer.WritePropertyName("error");
            error.WriteJsonRpcErrorObject(writer);
            writer.WriteEndObject();
        }

        return StrictUtf8.GetString(stream.ToArray());
    }

    private readonly record struct ConfirmationCredential(string ChallengeId, string Token);

    private readonly record struct CallMetadata(
        string? CommandId,
        string? DocumentId,
        long? ExpectedRevision,
        CommandProtocolVersion CommandProtocolVersion,
        McpToolVersion? RequestedToolVersion,
        ConfirmationCredential? Confirmation);

    private readonly record struct JsonRpcId(JsonRpcIdKind Kind, string? Value)
    {
        public static JsonRpcId Null { get; } = new(JsonRpcIdKind.Null, null);

        public static JsonRpcId FromString(string value) => new(JsonRpcIdKind.String, value);
        public static JsonRpcId FromNumberRaw(string rawNumber) => new(JsonRpcIdKind.Number, rawNumber);

        public void WriteTo(Utf8JsonWriter writer)
        {
            switch (Kind)
            {
                case JsonRpcIdKind.Null:
                    writer.WriteNullValue();
                    break;
                case JsonRpcIdKind.String:
                    writer.WriteStringValue(Value);
                    break;
                case JsonRpcIdKind.Number:
                    writer.WriteRawValue(Value!, skipInputValidation: true);
                    break;
            }
        }
    }

    private enum JsonRpcIdKind
    {
        Null = 0,
        String = 1,
        Number = 2
    }
}
