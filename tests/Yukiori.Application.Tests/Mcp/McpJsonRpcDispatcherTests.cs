// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Json;
using Xunit;
using Yukiori.Application.Commands;
using Yukiori.Application.Mcp;

namespace Yukiori.Application.Tests.Mcp;

public sealed class McpJsonRpcDispatcherTests
{
    [Fact]
    public async Task DowngradedSessionSafelyReplaysReadReceiptViaRequiredScopesAndBlocksWriteReceiptReplay()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new DispatcherHarness(McpAuthorizationPolicy.FullControl);
        await harness.HandshakeAsync(ct);

        // Execute a read tool and a write tool while under FullControl.
        string? readResp1 = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"scene.inspect","arguments":{"includeBones":true},"_meta":{"commandId":"cmd-read-1","documentId":"doc-1","expectedRevision":0}}}
            """,
            ct);
        using (JsonDocument doc1 = JsonDocument.Parse(readResp1!))
        {
            JsonElement result = doc1.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("isError").GetBoolean());
            Assert.False(result.GetProperty("_meta").GetProperty("replayedFromLedger").GetBoolean());
        }

        // Verify the 5C CommandEnvelope received minimal tool.RequiredScopes (scene.read), NOT FullControl's entire scope set.
        Assert.Equal(CommandScopeSet.Of(McpScopes.SceneRead), harness.Target.RecordedEnvelopes[0].Scopes);

        string? writeResp1 = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"scene.move_model","arguments":{"modelId":"miku","x":2.5},"_meta":{"commandId":"cmd-write-1","documentId":"doc-1","expectedRevision":0}}}
            """,
            ct);
        using (JsonDocument doc2 = JsonDocument.Parse(writeResp1!))
        {
            Assert.Equal(1, doc2.RootElement.GetProperty("result").GetProperty("_meta").GetProperty("revision").GetProperty("revision").GetInt64());
        }
        Assert.Equal(CommandScopeSet.Of(McpScopes.SceneWrite), harness.Target.RecordedEnvelopes[1].Scopes);
        Assert.Equal(2, harness.Target.ExecutionCount);

        // Host downgrades the session from FullControl -> ReadOnly.
        harness.Session.UpdatePolicy(McpAuthorizationPolicy.ReadOnly);

        // Replaying cmd-read-1 under ReadOnly MUST succeed with replayedFromLedger=true and ZERO new target execution,
        // even when _meta is placed inside arguments (stripped before canonical hashing).
        string? readReplay = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"scene.inspect","arguments":{"_meta":{"commandId":"cmd-read-1","documentId":"doc-1","expectedRevision":0},"includeBones":true}}}
            """,
            ct);
        using (JsonDocument doc3 = JsonDocument.Parse(readReplay!))
        {
            JsonElement meta = doc3.RootElement.GetProperty("result").GetProperty("_meta");
            Assert.True(meta.GetProperty("replayedFromLedger").GetBoolean());
            Assert.Equal("cmd-read-1", meta.GetProperty("commandId").GetString());
        }
        Assert.Equal(2, harness.Target.ExecutionCount);

        // Direct 5C ledger receipt lookup with downgraded ReadOnly scopes succeeds for cmd-read-1 and denies cmd-write-1.
        Assert.True(harness.Coordinator.TryGetCompletedReceipt("cmd-read-1", harness.Session.CallerId, McpScopes.ReadOnlySet, out CommandResultEnvelope? readReceipt, out CommandError? readReceiptErr));
        Assert.NotNull(readReceipt);
        Assert.Null(readReceiptErr);

        Assert.False(harness.Coordinator.TryGetCompletedReceipt("cmd-write-1", harness.Session.CallerId, McpScopes.ReadOnlySet, out CommandResultEnvelope? writeReceipt, out CommandError? writeReceiptErr));
        Assert.Null(writeReceipt);
        Assert.Equal(CommandErrorCode.Unauthorized, writeReceiptErr!.Code);

        // Replaying cmd-write-1 via MCP under downgraded ReadOnly session is denied with Unauthorized.
        string? writeReplay = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"scene.move_model","arguments":{"modelId":"miku","x":2.5},"_meta":{"commandId":"cmd-write-1","documentId":"doc-1","expectedRevision":0}}}
            """,
            ct);
        AssertErrorCode(writeReplay, McpErrorCode.Unauthorized);

        // A different caller session cannot replay cmd-read-1 even with ReadOnly permission.
        using var otherSession = new McpSession("other-caller", McpAuthorizationPolicy.ReadOnly, options: new McpSessionOptions(RequireInitializedNotification: false));
        Assert.True(otherSession.TryBeginInitialize(McpProtocolVersions.Latest, null, out _));
        string? crossCallerReplay = await harness.Dispatcher.DispatchAsync(
            otherSession,
            """
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"scene.inspect","arguments":{"includeBones":true},"_meta":{"commandId":"cmd-read-1","documentId":"doc-1","expectedRevision":0}}}
            """,
            ct);
        AssertErrorCode(crossCallerReplay, McpErrorCode.Unauthorized);
    }

    [Fact]
    public async Task SensitiveToolStripsMetaBeforeHashingEnforcesHostConfirmationSingleUseAndBlocksTampering()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new DispatcherHarness(McpAuthorizationPolicy.FullControl);
        await harness.HandshakeAsync(ct);

        // 1. Initial call without confirmation creates pending challenge and does NOT invoke target.
        string? challengeResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":"del-1","method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku-01","force":true},"_meta":{"documentId":"doc-1","expectedRevision":0}}}
            """,
            ct);

        string challengeId;
        string expectedArgsHash;
        using (JsonDocument doc = JsonDocument.Parse(challengeResp!))
        {
            Assert.Equal("del-1", doc.RootElement.GetProperty("id").GetString());
            JsonElement error = doc.RootElement.GetProperty("error");
            Assert.Equal((int)McpErrorCode.ConfirmationRequired, error.GetProperty("code").GetInt32());
            JsonElement data = error.GetProperty("data");
            challengeId = data.GetProperty("challengeId").GetString()!;
            expectedArgsHash = data.GetProperty("argumentsHash").GetString()!;
            Assert.False(data.TryGetProperty("token", out _));
        }
        Assert.Equal(0, harness.Target.ExecutionCount);

        // 2. Host approves challenge out-of-band.
        McpConfirmationApprovalResult approval = harness.HostAuthority.Approve(challengeId, "host-user");
        Assert.True(approval.Succeeded);
        string token = approval.PlaintextToken!;

        // 3. Tampered argument payload with valid token MUST be rejected and NOT invoke target.
        string? tamperedResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            $$"""
            {"jsonrpc":"2.0","id":"del-tamper","method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"rin-02","force":true},"_meta":{"documentId":"doc-1","expectedRevision":0,"confirmation":{"challengeId":"{{challengeId}}","token":"{{token}}"} } } }
            """,
            ct);
        AssertErrorCode(tamperedResp, McpErrorCode.ConfirmationInvalid);
        Assert.Equal(0, harness.Target.ExecutionCount);

        // 4. Ambiguous _meta in BOTH params and arguments MUST be rejected.
        string? ambiguousResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":"del-ambig","method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku-01","force":true,"_meta":{"commandId":"a"}},"_meta":{"commandId":"b"}}}
            """,
            ct);
        AssertErrorCode(ambiguousResp, McpErrorCode.InvalidParams);

        // 5. Retry with reordered arguments AND _meta embedded inside arguments succeeds because _meta is stripped before hashing.
        string? approvedResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            $$"""
            {"jsonrpc":"2.0","id":"del-2","method":"tools/call","params":{"name":"scene.delete_model","arguments":{"force":true,"_meta":{"commandId":"cmd-del-1","documentId":"doc-1","expectedRevision":0,"confirmation":{"challengeId":"{{challengeId}}","token":"{{token}}"} },"modelId":"miku-01"} } }
            """,
            ct);
        using (JsonDocument doc = JsonDocument.Parse(approvedResp!))
        {
            Assert.False(doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        }

        Assert.Equal(1, harness.Target.ExecutionCount);
        Assert.Equal("{\"force\":true,\"modelId\":\"miku-01\"}", harness.Target.LastCanonicalPayload);
        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(harness.Target.LastCanonicalPayload, out CanonicalJsonDigest checkDigest, out _));
        Assert.Equal(expectedArgsHash, checkDigest.Sha256Hex);

        // 6. Reusing the already-consumed token is rejected with ConfirmationAlreadyConsumed.
        string? reuseResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            $$"""
            {"jsonrpc":"2.0","id":"del-3","method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku-01","force":true},"_meta":{"commandId":"cmd-del-2","documentId":"doc-1","expectedRevision":0,"confirmation":{"challengeId":"{{challengeId}}","token":"{{token}}"} } } }
            """,
            ct);
        AssertErrorCode(reuseResp, McpErrorCode.ConfirmationAlreadyConsumed);
        Assert.Equal(1, harness.Target.ExecutionCount);
    }

    [Fact]
    public async Task PolicyDowngradeCancelsUnconsumedConfirmationChallenge()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new DispatcherHarness(McpAuthorizationPolicy.FullControl);
        await harness.HandshakeAsync(ct);

        string? challengeResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku-01","force":true}}}
            """,
            ct);
        using JsonDocument chDoc = JsonDocument.Parse(challengeResp!);
        string challengeId = chDoc.RootElement.GetProperty("error").GetProperty("data").GetProperty("challengeId").GetString()!;

        McpConfirmationApprovalResult approval = harness.HostAuthority.Approve(challengeId, "host-user");
        Assert.True(approval.Succeeded);

        // Downgrade cancels pending/approved challenges bound to this session, then restore FullControl.
        harness.Session.UpdatePolicy(McpAuthorizationPolicy.ReadOnly);
        harness.Session.UpdatePolicy(McpAuthorizationPolicy.FullControl);

        string? replayAfterDowngrade = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            $$"""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku-01","force":true},"_meta":{"confirmation":{"challengeId":"{{challengeId}}","token":"{{approval.PlaintextToken}}"} } } }
            """,
            ct);
        AssertErrorCode(replayAfterDowngrade, McpErrorCode.ConfirmationCancelled);
        Assert.Equal(0, harness.Target.ExecutionCount);
    }

    [Fact]
    public async Task HandlesStaleRevisionUnsupportedVersionsPrivilegeEscalationAndPartialFailureRecovery()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new DispatcherHarness(McpAuthorizationPolicy.AssistedAuthoring);
        await harness.HandshakeAsync(ct);

        // Unsupported 5C command protocol version
        string? badCmdProto = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"scene.inspect","arguments":{},"_meta":{"protocolVersion":"2.0"}}}
            """,
            ct);
        AssertErrorCode(badCmdProto, McpErrorCode.UnsupportedProtocolVersion);

        // Mismatched tool version
        string? badToolVer = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"scene.inspect","arguments":{},"_meta":{"toolVersion":"9.9.9"}}}
            """,
            ct);
        AssertErrorCode(badToolVer, McpErrorCode.UnsupportedProtocolVersion);

        // Unauthorized sensitive tool (AssistedAuthoring lacks scene.delete) & non-existent host RPC methods
        string? unauth = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":true}}}
            """,
            ct);
        AssertErrorCode(unauth, McpErrorCode.Unauthorized);

        string? noApproveRpc = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":4,"method":"yukiori/approveConfirmation","params":{"challengeId":"chl_1"}}
            """,
            ct);
        AssertErrorCode(noApproveRpc, McpErrorCode.MethodNotFound);

        // Step 1: Succeed write at revision 0 -> advances to revision 1
        string? ok1 = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"scene.move_model","arguments":{"modelId":"miku","x":1},"_meta":{"commandId":"cmd-1","documentId":"doc-1","expectedRevision":0}}}
            """,
            ct);
        using (JsonDocument d1 = JsonDocument.Parse(ok1!))
        {
            Assert.Equal(1, d1.RootElement.GetProperty("result").GetProperty("_meta").GetProperty("revision").GetProperty("revision").GetInt64());
        }

        // Step 2: Stale expectedRevision (0 instead of 1) returns RevisionConflict with currentRevision=1
        string? stale = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"scene.move_model","arguments":{"modelId":"miku","x":2},"_meta":{"commandId":"cmd-stale","documentId":"doc-1","expectedRevision":0}}}
            """,
            ct);
        using (JsonDocument staleDoc = JsonDocument.Parse(stale!))
        {
            JsonElement err = staleDoc.RootElement.GetProperty("error");
            Assert.Equal((int)McpErrorCode.RevisionConflict, err.GetProperty("code").GetInt32());
            Assert.Equal(1, err.GetProperty("data").GetProperty("currentRevision").GetProperty("revision").GetInt64());
        }

        // Step 3: IdempotencyConflict when reusing cmd-1 with modified arguments
        string? idemConflict = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"scene.move_model","arguments":{"modelId":"miku","x":999},"_meta":{"commandId":"cmd-1","documentId":"doc-1","expectedRevision":0}}}
            """,
            ct);
        AssertErrorCode(idemConflict, McpErrorCode.IdempotencyConflict);

        // Step 4: Partial failure -> target throws, RollbackAsync runs, revision remains 1, zero new events, subsequent recovery succeeds.
        int eventsBeforeFail = harness.ObservedEvents.Count;
        harness.Target.FailNextExecution = true;
        string? failed = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"scene.move_model","arguments":{"modelId":"miku","x":3},"_meta":{"commandId":"cmd-fail-1","documentId":"doc-1","expectedRevision":1}}}
            """,
            ct);
        AssertErrorCode(failed, McpErrorCode.ExecutionFailed);
        Assert.Equal(1, harness.Target.RollbackCount);
        Assert.Equal(1, harness.RevisionState.Revision);
        Assert.Equal(eventsBeforeFail, harness.ObservedEvents.Count);
        Assert.Equal(0, harness.Coordinator.Ledger.InFlightCount);

        // Recovery call at expectedRevision=1 (even reusing cmd-fail-1 after abandoned in-flight) succeeds cleanly!
        string? recovered = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"scene.move_model","arguments":{"modelId":"miku","x":3},"_meta":{"commandId":"cmd-fail-1","documentId":"doc-1","expectedRevision":1}}}
            """,
            ct);
        using (JsonDocument recDoc = JsonDocument.Parse(recovered!))
        {
            Assert.Equal(2, recDoc.RootElement.GetProperty("result").GetProperty("_meta").GetProperty("revision").GetProperty("revision").GetInt64());
        }
        Assert.Equal(eventsBeforeFail + 1, harness.ObservedEvents.Count);
    }

    [Fact]
    public async Task EnforcesJsonRpcProtocolErrorsAndSessionLifecycleGates()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new DispatcherHarness(
            McpAuthorizationPolicy.ReadOnly,
            jsonOptions: new CanonicalJsonOptions(maxDepth: 6, maxPayloadBytes: 512));

        // ParseError, DuplicateJsonKey, PayloadDepthExceeded, PayloadTooLarge
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{bad json", ct), McpErrorCode.ParseError);
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}", ct), McpErrorCode.DuplicateJsonKey);
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":{\"a\":[[[[[1]]]]]}}", ct), McpErrorCode.PayloadDepthExceeded);
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":{\"pad\":\"" + new string('x', 600) + "\"}}", ct), McpErrorCode.PayloadTooLarge);

        // InvalidRequest cases (non-object root, bad jsonrpc version, invalid id type, missing method)
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "[1,2,3]", ct), McpErrorCode.InvalidRequest);
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"1.0\",\"id\":1,\"method\":\"ping\"}", ct), McpErrorCode.InvalidRequest);
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":true,\"method\":\"ping\"}", ct), McpErrorCode.InvalidRequest);
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":1}", ct), McpErrorCode.InvalidRequest);

        // InvalidParams when params is not an object
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":[1]}", ct), McpErrorCode.InvalidParams);

        // Unknown notification produces NO response
        Assert.Null(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/unknown\"}", ct));

        // Lifecycle gate: tools/list before initialize -> NotInitialized
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":10,\"method\":\"tools/list\"}", ct), McpErrorCode.NotInitialized);

        // Unsupported MCP protocol version rejected during initialize
        AssertErrorCode(
            await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"1999-01-01\"}}", ct),
            McpErrorCode.UnsupportedProtocolVersion);

        // Ping works before initialize and preserves exact null/number/string ids
        string? pingNullId = await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":null,\"method\":\"ping\"}", ct);
        using (JsonDocument pDoc = JsonDocument.Parse(pingNullId!))
            Assert.Equal(JsonValueKind.Null, pDoc.RootElement.GetProperty("id").ValueKind);

        // Initialize -> Initializing (tools/list still blocked until notifications/initialized)
        string? initResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":12,"method":"initialize","params":{"protocolVersion":"2025-03-26","clientInfo":{"name":"test-client","version":"1.0"}}}
            """,
            ct);
        using (JsonDocument initDoc = JsonDocument.Parse(initResp!))
            Assert.Equal("2025-03-26", initDoc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal(McpSessionState.Initializing, harness.Session.State);

        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":13,\"method\":\"tools/list\"}", ct), McpErrorCode.NotInitialized);

        // notifications/initialized with an id is rejected as InvalidRequest
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":14,\"method\":\"notifications/initialized\"}", ct), McpErrorCode.InvalidRequest);

        // Proper notification transitions to Ready and returns null
        Assert.Null(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", ct));
        Assert.Equal(McpSessionState.Ready, harness.Session.State);

        // Duplicate initialize is rejected
        AssertErrorCode(
            await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":15,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\"}}", ct),
            McpErrorCode.InvalidRequest);

        // Closing session is idempotent and rejects late calls with SessionClosed
        Assert.True(harness.Session.Close());
        Assert.False(harness.Session.Close());
        Assert.Equal(McpSessionState.Closed, harness.Session.State);
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":16,\"method\":\"ping\"}", ct), McpErrorCode.SessionClosed);
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":17,\"method\":\"tools/list\"}", ct), McpErrorCode.SessionClosed);
        AssertErrorCode(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"id\":18,\"method\":\"tools/call\",\"params\":{\"name\":\"scene.inspect\",\"arguments\":{}}}", ct), McpErrorCode.SessionClosed);
    }

    [Fact]
    public async Task EndToEndConfirmationRejectsPendingDeniedExpiredTamperedTokenAndIgnoresMetaNoise()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new DispatcherHarness(McpAuthorizationPolicy.FullControl);
        await harness.HandshakeAsync(ct);

        // 1. Challenge 1: pending rejection -> deny -> denied rejection
        string? ch1Resp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":false},"_meta":{"progressToken":"p-1"}}}
            """,
            ct);
        string ch1Id;
        using (JsonDocument ch1Doc = JsonDocument.Parse(ch1Resp!))
            ch1Id = ch1Doc.RootElement.GetProperty("error").GetProperty("data").GetProperty("challengeId").GetString()!;

        string? pendingResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            $$"""
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":false},"_meta":{"progressToken":"p-2","confirmation":{"challengeId":"{{ch1Id}}","token":"0000000000000000000000000000000000000000000000000000000000000000"} } } }
            """,
            ct);
        AssertErrorCode(pendingResp, McpErrorCode.ConfirmationPending);

        Assert.True(harness.HostAuthority.Deny(ch1Id, "host-operator", "No").Succeeded);
        string? deniedResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            $$"""
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":false},"_meta":{"confirmation":{"challengeId":"{{ch1Id}}","token":"0000000000000000000000000000000000000000000000000000000000000000"} } } }
            """,
            ct);
        AssertErrorCode(deniedResp, McpErrorCode.ConfirmationDenied);

        // 2. Challenge 2: approve -> advance fake clock past TTL -> expired rejection
        string? ch2Resp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":false}}}
            """,
            ct);
        string ch2Id;
        using (JsonDocument ch2Doc = JsonDocument.Parse(ch2Resp!))
            ch2Id = ch2Doc.RootElement.GetProperty("error").GetProperty("data").GetProperty("challengeId").GetString()!;
        McpConfirmationApprovalResult ch2Approved = harness.HostAuthority.Approve(ch2Id, "host-operator");
        Assert.True(ch2Approved.Succeeded);

        harness.Clock.Advance(McpConfirmationTokenStore.DefaultChallengeTtl);
        string? expiredResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            $$"""
            {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":false},"_meta":{"confirmation":{"challengeId":"{{ch2Id}}","token":"{{ch2Approved.PlaintextToken}}"} } } }
            """,
            ct);
        AssertErrorCode(expiredResp, McpErrorCode.ConfirmationExpired);

        // 3. Challenge 3: approve -> tampered token rejected -> valid token with different progressToken succeeds
        string? ch3Resp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":false},"_meta":{"progressToken":"alpha"}}}
            """,
            ct);
        string ch3Id;
        using (JsonDocument ch3Doc = JsonDocument.Parse(ch3Resp!))
            ch3Id = ch3Doc.RootElement.GetProperty("error").GetProperty("data").GetProperty("challengeId").GetString()!;
        McpConfirmationApprovalResult ch3Approved = harness.HostAuthority.Approve(ch3Id, "host-operator");
        string token3 = ch3Approved.PlaintextToken!;
        string flippedToken = token3[..^1] + (token3[^1] == '0' ? '1' : '0');

        string? badTokResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            $$"""
            {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":false},"_meta":{"progressToken":"beta","confirmation":{"challengeId":"{{ch3Id}}","token":"{{flippedToken}}"} } } }
            """,
            ct);
        AssertErrorCode(badTokResp, McpErrorCode.ConfirmationInvalid);
        Assert.Equal(0, harness.Target.ExecutionCount);

        string? okResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            $$"""
            {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":false},"_meta":{"progressToken":"gamma","confirmation":{"challengeId":"{{ch3Id}}","token":"{{token3}}"} } } }
            """,
            ct);
        using (JsonDocument okDoc = JsonDocument.Parse(okResp!))
            Assert.False(okDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(1, harness.Target.ExecutionCount);

        // 4. Disposing underlying coordinator causes subsequent tool calls to return SessionClosed cleanly.
        harness.Coordinator.Dispose();
        string? afterCoordDispose = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":9,"method":"tools/call","params":{"name":"scene.inspect","arguments":{}}}
            """,
            ct);
        AssertErrorCode(afterCoordDispose, McpErrorCode.SessionClosed);
    }

    [Fact]
    public async Task ToolsCallCompactSerializesMultilineAndNonObjectResultsAndEnforcesStructuredContentObject()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new DispatcherHarness(McpAuthorizationPolicy.ReadOnly);
        await harness.HandshakeAsync(ct);

        // 1. Multiline / indented JSON object result -> compact single-line NDJSON frame + exact JSON Object structuredContent.
        harness.Target.ResultJsonOverride = _ => "{\r\n  \"ok\": true,\n  \"nested\": {\n    \"count\": 3\n  }\r\n}";
        string? objResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"scene.inspect","arguments":{"includeBones":true}}}
            """,
            ct);
        Assert.NotNull(objResp);
        Assert.DoesNotContain('\r', objResp!);
        Assert.DoesNotContain('\n', objResp!);
        using (JsonDocument doc = JsonDocument.Parse(objResp!))
        {
            JsonElement res = doc.RootElement.GetProperty("result");
            JsonElement structured = res.GetProperty("structuredContent");
            Assert.Equal(JsonValueKind.Object, structured.ValueKind);
            Assert.True(structured.GetProperty("ok").GetBoolean());
            Assert.Equal(3, structured.GetProperty("nested").GetProperty("count").GetInt32());
            Assert.Equal("{\"ok\":true,\"nested\":{\"count\":3}}", res.GetProperty("content")[0].GetProperty("text").GetString());
        }

        // 2. JSON array result -> single-line NDJSON + wrapped JSON Object structuredContent.
        harness.Target.ResultJsonOverride = _ => "[\n  1,\n  2,\n  3\n]";
        string? arrResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"scene.inspect","arguments":{}}}
            """,
            ct);
        Assert.DoesNotContain('\r', arrResp!);
        Assert.DoesNotContain('\n', arrResp!);
        using (JsonDocument doc = JsonDocument.Parse(arrResp!))
        {
            JsonElement res = doc.RootElement.GetProperty("result");
            JsonElement structured = res.GetProperty("structuredContent");
            Assert.Equal(JsonValueKind.Object, structured.ValueKind);
            Assert.Equal(JsonValueKind.Array, structured.GetProperty("value").ValueKind);
            Assert.Equal(3, structured.GetProperty("value").GetArrayLength());
            Assert.Equal("[1,2,3]", res.GetProperty("content")[0].GetProperty("text").GetString());
        }

        // 3. JSON scalar result -> single-line NDJSON + wrapped JSON Object structuredContent.
        harness.Target.ResultJsonOverride = _ => "42";
        string? scalarResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"scene.inspect","arguments":{}}}
            """,
            ct);
        Assert.DoesNotContain('\r', scalarResp!);
        Assert.DoesNotContain('\n', scalarResp!);
        using (JsonDocument doc = JsonDocument.Parse(scalarResp!))
        {
            JsonElement structured = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.Equal(JsonValueKind.Object, structured.ValueKind);
            Assert.Equal(42, structured.GetProperty("value").GetInt32());
        }

        // 4. Plain non-JSON multiline text result -> single-line NDJSON + {"text": ...} Object structuredContent.
        harness.Target.ResultJsonOverride = _ => "line1\r\nline2";
        string? textResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"scene.inspect","arguments":{}}}
            """,
            ct);
        Assert.DoesNotContain('\r', textResp!);
        Assert.DoesNotContain('\n', textResp!);
        using (JsonDocument doc = JsonDocument.Parse(textResp!))
        {
            JsonElement structured = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.Equal(JsonValueKind.Object, structured.ValueKind);
            Assert.Equal("line1\r\nline2", structured.GetProperty("text").GetString());
        }

        // 5. Null/whitespace result -> empty JSON Object structuredContent and clean NDJSON roundtrip over transport.
        harness.Target.ResultJsonOverride = _ => "   ";
        using var inStream = new MemoryStream(Encoding.UTF8.GetBytes(
            "{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"scene.inspect\",\"arguments\":{}}}\n"));
        using var outStream = new MemoryStream();
        await using (var transport = new McpNdjsonTransport(inStream, outStream, harness.Dispatcher, harness.Session, new McpNdjsonTransportOptions(closeSessionOnEof: false), leaveOpen: true))
        {
            await transport.RunAsync(ct);
        }

        string[] transportLines = Encoding.UTF8.GetString(outStream.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(transportLines);
        Assert.DoesNotContain('\r', transportLines[0]);
        using (JsonDocument doc = JsonDocument.Parse(transportLines[0]))
        {
            JsonElement structured = doc.RootElement.GetProperty("result").GetProperty("structuredContent");
            Assert.Equal(JsonValueKind.Object, structured.ValueKind);
            Assert.Empty(structured.EnumerateObject());
        }
    }

    [Fact]
    public async Task ToolsListReadyPayloadActiveChallengeLimitNonAsciiArgumentsAndExceptionIsolation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new DispatcherHarness(
            McpAuthorizationPolicy.FullControl,
            jsonOptions: new CanonicalJsonOptions(maxDepth: 16, maxPayloadBytes: 256),
            maxActiveChallenges: 1,
            maxActiveChallengesPerSession: 1);

        // Blank clientInfo fields fall back to "unknown" / "0.0.0".
        string? initResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":"init-blank","method":"initialize","params":{"protocolVersion":"2025-03-26","clientInfo":{"name":"   ","version":""}}}
            """,
            ct);
        Assert.NotNull(initResp);
        Assert.Equal(new McpPeerInfo("unknown", "0.0.0"), harness.Session.ClientInfo);
        Assert.Null(await harness.Dispatcher.DispatchAsync(harness.Session, "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", ct));

        // Ready-state tools/list returns structured catalogVersion, inputSchema, and annotations.
        string? listResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":"list-1","method":"tools/list"}
            """,
            ct);
        Assert.NotNull(listResp);
        using (JsonDocument listDoc = JsonDocument.Parse(listResp!))
        {
            JsonElement result = listDoc.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("catalogVersion").GetInt64() >= 3);
            JsonElement tools = result.GetProperty("tools");
            Assert.Equal(3, tools.GetArrayLength());
            JsonElement deleteTool = tools.EnumerateArray().Single(t => t.GetProperty("name").GetString() == "scene.delete_model");
            Assert.Equal(JsonValueKind.Object, deleteTool.GetProperty("inputSchema").ValueKind);
            JsonElement annotations = deleteTool.GetProperty("annotations");
            Assert.True(annotations.GetProperty("destructiveHint").GetBoolean());
            Assert.True(annotations.GetProperty("requiresConfirmation").GetBoolean());
            Assert.Equal("1.0.0", annotations.GetProperty("version").GetString());
        }

        // Non-ASCII CJK payload near maxPayloadBytes (256) must NOT inflate via \uXXXX escaping into PayloadTooLarge.
        string cjkName = new('雪', 40); // 120 UTF-8 bytes; \uXXXX escaping would inflate to 240 bytes + JSON wrapper > 256 bytes.
        string cjkReq = $$"""{"jsonrpc":"2.0","id":"cjk-1","method":"tools/call","params":{"name":"scene.move_model","arguments":{"modelId":"{{cjkName}}","x":1} } }""";
        Assert.True(Encoding.UTF8.GetByteCount(cjkReq) < 256);
        string? cjkResp = await harness.Dispatcher.DispatchAsync(harness.Session, cjkReq, ct);
        using (JsonDocument cjkDoc = JsonDocument.Parse(cjkResp!))
            Assert.False(cjkDoc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());

        // Active challenge limit exhaustion returns structured ConfirmationLimitExceeded JSON-RPC error cleanly.
        string? firstChallenge = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":"lim-1","method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":true}}}
            """,
            ct);
        AssertErrorCode(firstChallenge, McpErrorCode.ConfirmationRequired);

        string? secondChallenge = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":"lim-2","method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"rin","force":true}}}
            """,
            ct);
        AssertErrorCode(secondChallenge, McpErrorCode.ConfirmationLimitExceeded);
        using (JsonDocument limDoc = JsonDocument.Parse(secondChallenge!))
            Assert.Equal("lim-2", limDoc.RootElement.GetProperty("id").GetString());

        // Unexpected non-cancellation exception inside a collaborator is isolated and preserves request id.
        var throwingDispatcher = new McpJsonRpcDispatcher(
            harness.Coordinator,
            harness.Catalog,
            new ThrowingConfirmationGate(),
            timeProvider: harness.Clock);
        string? isolatedResp = await throwingDispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":"iso-42","method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":true}}}
            """,
            ct);
        AssertErrorCode(isolatedResp, McpErrorCode.InternalError);
        using (JsonDocument isoDoc = JsonDocument.Parse(isolatedResp!))
        {
            Assert.Equal("iso-42", isoDoc.RootElement.GetProperty("id").GetString());
            Assert.DoesNotContain("boom-secret", isolatedResp!, StringComparison.Ordinal);
        }
    }

    private static void AssertErrorCode(string? responseJson, McpErrorCode expected)
    {
        Assert.NotNull(responseJson);
        using JsonDocument doc = JsonDocument.Parse(responseJson!);
        Assert.True(doc.RootElement.TryGetProperty("error", out JsonElement errorEl), $"Expected error {expected} but got: {responseJson}");
        Assert.Equal((int)expected, errorEl.GetProperty("code").GetInt32());
    }

    internal sealed class DispatcherHarness : IDisposable
    {
        private readonly IDisposable _eventSubscription;

        public McpConfirmationTokenStoreTests.ManualTimeProvider Clock { get; }
        public RecordingTarget Target { get; }
        public ProjectRevisionState RevisionState { get; }
        public UnifiedCommandCoordinator Coordinator { get; }
        public McpToolCatalog Catalog { get; }
        public McpConfirmationTokenStore ConfirmationStore { get; }
        public IMcpConfirmationHostAuthority HostAuthority { get; }
        public McpSession Session { get; }
        public McpJsonRpcDispatcher Dispatcher { get; }
        public List<CommandEvent> ObservedEvents { get; } = [];

        public DispatcherHarness(
            McpAuthorizationPolicy initialPolicy,
            CanonicalJsonOptions? jsonOptions = null,
            int maxActiveChallenges = McpConfirmationTokenStore.DefaultMaxActiveChallenges,
            int maxActiveChallengesPerSession = McpConfirmationTokenStore.DefaultMaxActiveChallengesPerSession)
        {
            Clock = new McpConfirmationTokenStoreTests.ManualTimeProvider(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
            Target = new RecordingTarget();
            RevisionState = new ProjectRevisionState("doc-1", 0);
            Coordinator = new UnifiedCommandCoordinator(
                Target,
                RevisionState,
                jsonOptions: jsonOptions,
                timeProvider: Clock);
            _eventSubscription = Coordinator.EventStream.Subscribe(evt => ObservedEvents.Add(evt));

            Catalog = new McpToolCatalog();
            Catalog.Register(new McpToolDescriptor(
                "scene.inspect",
                McpToolVersion.V1,
                "Inspect scene state.",
                CommandScopeSet.Of(McpScopes.SceneRead),
                McpToolRiskLevel.ReadOnly,
                inputSchemaJson: "{\"type\":\"object\",\"properties\":{\"includeBones\":{\"type\":\"boolean\"}},\"additionalProperties\":false}"));
            Catalog.Register(new McpToolDescriptor(
                "scene.move_model",
                McpToolVersion.V1,
                "Move model coordinates.",
                CommandScopeSet.Of(McpScopes.SceneWrite),
                McpToolRiskLevel.Authoring,
                inputSchemaJson: "{\"type\":\"object\",\"required\":[\"modelId\"],\"properties\":{\"modelId\":{\"type\":\"string\"},\"x\":{\"type\":\"number\"}},\"additionalProperties\":false}"));
            Catalog.Register(new McpToolDescriptor(
                "scene.delete_model",
                McpToolVersion.V1,
                "Delete model from project.",
                CommandScopeSet.Of(McpScopes.SceneDelete),
                McpToolRiskLevel.Sensitive,
                inputSchemaJson: "{\"type\":\"object\",\"required\":[\"modelId\",\"force\"],\"properties\":{\"modelId\":{\"type\":\"string\"},\"force\":{\"type\":\"boolean\"}},\"additionalProperties\":false}"));

            ConfirmationStore = new McpConfirmationTokenStore(
                Clock,
                maxActiveChallenges: maxActiveChallenges,
                maxActiveChallengesPerSession: maxActiveChallengesPerSession);
            HostAuthority = ConfirmationStore.AsHostAuthority();
            Session = new McpSession(
                callerId: "mcp-agent-1",
                initialPolicy: initialPolicy,
                sessionId: "sess-1",
                confirmationAuthority: HostAuthority,
                timeProvider: Clock);
            Dispatcher = new McpJsonRpcDispatcher(
                Coordinator,
                Catalog,
                ConfirmationStore.AsClientGate(),
                jsonOptions: jsonOptions,
                timeProvider: Clock);
        }

        public async Task HandshakeAsync(CancellationToken cancellationToken)
        {
            string? initResp = await Dispatcher.DispatchAsync(
                Session,
                """
                {"jsonrpc":"2.0","id":"init","method":"initialize","params":{"protocolVersion":"2025-03-26","clientInfo":{"name":"unit-test","version":"1.0"}}}
                """,
                cancellationToken);
            Assert.NotNull(initResp);

            string? notifResp = await Dispatcher.DispatchAsync(
                Session,
                """
                {"jsonrpc":"2.0","method":"notifications/initialized"}
                """,
                cancellationToken);
            Assert.Null(notifResp);
            Assert.Equal(McpSessionState.Ready, Session.State);
        }

        public void Dispose()
        {
            _eventSubscription.Dispose();
            Session.Dispose();
            Coordinator.Dispose();
        }
    }

    internal sealed class RecordingTarget : ICommandExecutionTarget
    {
        public int ExecutionCount { get; private set; }
        public int RollbackCount { get; private set; }
        public string? LastCanonicalPayload { get; private set; }
        public bool FailNextExecution { get; set; }
        public Func<CommandExecutionContext, string?>? ResultJsonOverride { get; set; }
        public List<CommandEnvelope> RecordedEnvelopes { get; } = [];

        public ValueTask<CommandTargetOutcome> ExecuteAsync(CommandExecutionContext context, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            RecordedEnvelopes.Add(context.Envelope);
            LastCanonicalPayload = context.CanonicalPayloadJson;

            if (FailNextExecution)
            {
                FailNextExecution = false;
                throw new InvalidOperationException("Simulated partial failure inside execution target.");
            }

            bool advancesRevision = !string.Equals(context.Envelope.CommandName, "scene.inspect", StringComparison.Ordinal);
            string? resultJson = ResultJsonOverride is not null ? ResultJsonOverride(context) : context.CanonicalPayloadJson;
            return ValueTask.FromResult(new CommandTargetOutcome(
                ResultJson: resultJson,
                AdvancesRevision: advancesRevision,
                EmitEvent: advancesRevision));
        }

        public ValueTask RollbackAsync(CommandExecutionContext context, Exception? failure, CancellationToken cancellationToken)
        {
            RollbackCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingConfirmationGate : IMcpConfirmationChallengeGate
    {
        public McpConfirmationChallenge CreateChallenge(McpConfirmationRequestBinding binding, TimeSpan? ttl = null) =>
            throw new InvalidOperationException("boom-secret-detail");

        public bool TryCreateChallenge(
            McpConfirmationRequestBinding binding,
            out McpConfirmationChallenge? challenge,
            out McpError? error,
            TimeSpan? ttl = null) =>
            throw new InvalidOperationException("boom-secret-detail");

        public bool TryConsumeApprovedToken(
            string challengeId,
            string plaintextToken,
            McpConfirmationRequestBinding expectedBinding,
            out McpConfirmationChallenge? consumedChallenge,
            out McpError? error) =>
            throw new InvalidOperationException("boom-secret-detail");

        public bool TryGetChallenge(string challengeId, out McpConfirmationChallenge? challenge) =>
            throw new InvalidOperationException("boom-secret-detail");
    }
}
