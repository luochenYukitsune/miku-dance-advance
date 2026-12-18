// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Xunit;
using Yukiori.Application.Commands;
using Yukiori.Application.Mcp;

namespace Yukiori.Application.Tests.Mcp;

public sealed class McpConfirmationTokenStoreTests
{
    private static McpConfirmationRequestBinding CreateBinding(
        string sessionId = "mcp-sess-1",
        string callerId = "agent-1",
        string toolName = "scene.delete_model",
        McpToolVersion? version = null,
        string argsHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
        string? documentId = "doc-1",
        long? expectedRevision = 3,
        CommandScopeSet? scopes = null) =>
        new(
            sessionId,
            callerId,
            toolName,
            version ?? McpToolVersion.V1,
            argsHash,
            documentId,
            expectedRevision,
            scopes ?? CommandScopeSet.Of(McpScopes.SceneDelete));

    [Fact]
    public void ClientGateIsStrictlySeparatedFromHostApprovalAuthority()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var store = new McpConfirmationTokenStore(clock);

        IMcpConfirmationChallengeGate clientGate = store.AsClientGate();
        IMcpConfirmationHostAuthority hostAuthority = store.AsHostAuthority();

        Assert.False(clientGate is IMcpConfirmationHostAuthority);
        MethodInfo[] clientMethods = clientGate.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance);
        Assert.DoesNotContain(clientMethods, m => m.Name is "Approve" or "Deny" or "Cancel" or "CancelForSession");

        McpConfirmationRequestBinding binding = CreateBinding();
        McpConfirmationChallenge pending = clientGate.CreateChallenge(binding);

        Assert.Equal(McpConfirmationState.Pending, pending.State);
        Assert.StartsWith("chl_", pending.ChallengeId, StringComparison.Ordinal);

        // Unapproved challenge cannot be consumed.
        Assert.False(clientGate.TryConsumeApprovedToken(pending.ChallengeId, "0000", binding, out _, out McpError? pendingErr));
        Assert.Equal(McpErrorCode.ConfirmationPending, pendingErr!.Code);

        // Host approves and receives a 256-bit (64 lowercase hex chars) CSPRNG token.
        McpConfirmationApprovalResult approval = hostAuthority.Approve(pending.ChallengeId, "host-operator");
        Assert.True(approval.Succeeded);
        Assert.NotNull(approval.PlaintextToken);
        Assert.Equal(64, approval.PlaintextToken!.Length);
        Assert.All(approval.PlaintextToken, c => Assert.True(c is (>= '0' and <= '9') or (>= 'a' and <= 'f')));
        Assert.Equal(McpConfirmationState.Approved, approval.Challenge!.State);

        // Double approval is rejected.
        McpConfirmationApprovalResult secondApproval = hostAuthority.Approve(pending.ChallengeId, "host-operator");
        Assert.False(secondApproval.Succeeded);
        Assert.Equal(McpErrorCode.ConfirmationInvalid, secondApproval.Error!.Code);

        // Valid one-time consumption succeeds.
        Assert.True(clientGate.TryConsumeApprovedToken(pending.ChallengeId, approval.PlaintextToken, binding, out McpConfirmationChallenge? consumed, out McpError? consumeErr));
        Assert.Null(consumeErr);
        Assert.Equal(McpConfirmationState.Consumed, consumed!.State);

        // Replay of the same token fails with ConfirmationAlreadyConsumed.
        Assert.False(clientGate.TryConsumeApprovedToken(pending.ChallengeId, approval.PlaintextToken, binding, out _, out McpError? replayErr));
        Assert.Equal(McpErrorCode.ConfirmationAlreadyConsumed, replayErr!.Code);
    }

    [Fact]
    public async Task ConcurrentConsumeRaceAllowsExactlyOneWinner()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var store = new McpConfirmationTokenStore(clock);
        McpConfirmationRequestBinding binding = CreateBinding();

        McpConfirmationChallenge challenge = store.CreateChallenge(binding);
        McpConfirmationApprovalResult approval = store.Approve(challenge.ChallengeId, "host-operator");
        Assert.True(approval.Succeeded);

        const int racers = 16;
        using var gate = new ManualResetEventSlim(false);
        Task<(bool ok, McpErrorCode? code)>[] tasks = Enumerable.Range(0, racers).Select(racerIndex => Task.Run(() =>
        {
            _ = racerIndex;
            gate.Wait(ct);
            bool ok = store.TryConsumeApprovedToken(challenge.ChallengeId, approval.PlaintextToken!, binding, out _, out McpError? err);
            return (ok, err?.Code);
        }, ct)).ToArray();

        gate.Set();
        (bool ok, McpErrorCode? code)[] outcomes = await Task.WhenAll(tasks);

        Assert.Equal(1, outcomes.Count(o => o.ok));
        Assert.Equal(racers - 1, outcomes.Count(o => !o.ok && o.code == McpErrorCode.ConfirmationAlreadyConsumed));
    }

    [Fact]
    public void DenyAndCancelTransitionToTerminalStatesAndRejectConsumption()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var store = new McpConfirmationTokenStore(clock);
        McpConfirmationRequestBinding binding = CreateBinding();

        // Deny while Pending
        McpConfirmationChallenge pending = store.CreateChallenge(binding);
        McpConfirmationDecisionResult denyPending = store.Deny(pending.ChallengeId, "host-operator", "User declined.");
        Assert.True(denyPending.Succeeded);
        Assert.Equal(McpConfirmationState.Denied, denyPending.Challenge!.State);
        Assert.False(store.TryConsumeApprovedToken(pending.ChallengeId, "any-token", binding, out _, out McpError? deniedErr));
        Assert.Equal(McpErrorCode.ConfirmationDenied, deniedErr!.Code);

        // Deny even after Approve (before consumption) revokes token
        McpConfirmationChallenge approvedToDeny = store.CreateChallenge(binding);
        McpConfirmationApprovalResult approval = store.Approve(approvedToDeny.ChallengeId, "host-operator");
        Assert.True(approval.Succeeded);
        McpConfirmationDecisionResult revoke = store.Deny(approvedToDeny.ChallengeId, "host-operator", "Revoked.");
        Assert.True(revoke.Succeeded);
        Assert.False(store.TryConsumeApprovedToken(approvedToDeny.ChallengeId, approval.PlaintextToken!, binding, out _, out McpError? revokedErr));
        Assert.Equal(McpErrorCode.ConfirmationDenied, revokedErr!.Code);

        // CancelForSession cancels all pending and approved unconsumed challenges for that session only.
        McpConfirmationChallenge sess1Challenge = store.CreateChallenge(CreateBinding(sessionId: "sess-a"));
        McpConfirmationApprovalResult sess1Approved = store.Approve(sess1Challenge.ChallengeId, "host-operator");
        McpConfirmationChallenge sess2Challenge = store.CreateChallenge(CreateBinding(sessionId: "sess-b"));
        McpConfirmationApprovalResult sess2Approved = store.Approve(sess2Challenge.ChallengeId, "host-operator");

        int cancelled = store.CancelForSession("sess-a");
        Assert.Equal(1, cancelled);

        Assert.False(store.TryConsumeApprovedToken(sess1Challenge.ChallengeId, sess1Approved.PlaintextToken!, CreateBinding(sessionId: "sess-a"), out _, out McpError? cancelErr));
        Assert.Equal(McpErrorCode.ConfirmationCancelled, cancelErr!.Code);

        Assert.True(store.TryConsumeApprovedToken(sess2Challenge.ChallengeId, sess2Approved.PlaintextToken!, CreateBinding(sessionId: "sess-b"), out _, out _));
    }

    [Fact]
    public void ExpirationEnforcedDeterministicallyAtExactDeadlineForBothApproveAndConsume()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var store = new McpConfirmationTokenStore(clock, defaultTtl: TimeSpan.FromSeconds(30));
        McpConfirmationRequestBinding binding = CreateBinding();

        // Expires before approval
        McpConfirmationChallenge ch1 = store.CreateChallenge(binding);
        clock.Advance(TimeSpan.FromSeconds(30));
        McpConfirmationApprovalResult expiredApprove = store.Approve(ch1.ChallengeId, "host-operator");
        Assert.False(expiredApprove.Succeeded);
        Assert.Equal(McpErrorCode.ConfirmationExpired, expiredApprove.Error!.Code);

        // Approved before deadline, expires before consume
        McpConfirmationChallenge ch2 = store.CreateChallenge(binding);
        clock.Advance(TimeSpan.FromSeconds(29));
        McpConfirmationApprovalResult okApprove = store.Approve(ch2.ChallengeId, "host-operator");
        Assert.True(okApprove.Succeeded);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(store.TryConsumeApprovedToken(ch2.ChallengeId, okApprove.PlaintextToken!, binding, out _, out McpError? expiredConsume));
        Assert.Equal(McpErrorCode.ConfirmationExpired, expiredConsume!.Code);
    }

    [Fact]
    public void RejectsTokenTamperingAndAnyContextBindingTampering()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var store = new McpConfirmationTokenStore(clock);
        McpConfirmationRequestBinding binding = CreateBinding();

        McpConfirmationChallenge challenge = store.CreateChallenge(binding);
        McpConfirmationApprovalResult approval = store.Approve(challenge.ChallengeId, "host-operator");
        string token = approval.PlaintextToken!;

        // Flip last hex nibble of the token
        char flipped = token[^1] == 'a' ? 'b' : 'a';
        string tamperedToken = token[..^1] + flipped;

        Assert.False(store.TryConsumeApprovedToken(challenge.ChallengeId, tamperedToken, binding, out _, out McpError? badTokenErr));
        Assert.Equal(McpErrorCode.ConfirmationInvalid, badTokenErr!.Code);

        // Tamper every binding dimension individually
        Assert.False(store.TryConsumeApprovedToken(challenge.ChallengeId, token, binding with { SessionId = "mcp-sess-2" }, out _, out McpError? e1));
        Assert.Equal(McpErrorCode.ConfirmationInvalid, e1!.Code);

        Assert.False(store.TryConsumeApprovedToken(challenge.ChallengeId, token, binding with { CallerId = "agent-2" }, out _, out McpError? e2));
        Assert.Equal(McpErrorCode.ConfirmationInvalid, e2!.Code);

        Assert.False(store.TryConsumeApprovedToken(challenge.ChallengeId, token, binding with { ToolName = "scene.other" }, out _, out McpError? e3));
        Assert.Equal(McpErrorCode.ConfirmationInvalid, e3!.Code);

        Assert.False(store.TryConsumeApprovedToken(challenge.ChallengeId, token, binding with { ToolVersion = new McpToolVersion(2, 0, 0) }, out _, out McpError? e4));
        Assert.Equal(McpErrorCode.ConfirmationInvalid, e4!.Code);

        Assert.False(store.TryConsumeApprovedToken(challenge.ChallengeId, token, binding with { CanonicalArgumentsHash = "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff" }, out _, out McpError? e5));
        Assert.Equal(McpErrorCode.ConfirmationInvalid, e5!.Code);

        Assert.False(store.TryConsumeApprovedToken(challenge.ChallengeId, token, binding with { DocumentId = "doc-2" }, out _, out McpError? e6));
        Assert.Equal(McpErrorCode.ConfirmationInvalid, e6!.Code);

        Assert.False(store.TryConsumeApprovedToken(challenge.ChallengeId, token, binding with { ExpectedRevision = 4 }, out _, out McpError? e7));
        Assert.Equal(McpErrorCode.ConfirmationInvalid, e7!.Code);

        // Original intact binding + token still works once
        Assert.True(store.TryConsumeApprovedToken(challenge.ChallengeId, token, binding, out _, out _));
    }

    [Fact]
    public void TerminalEvictionBoundsMemoryWithoutEvictingActiveChallenges()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero));
        var store = new McpConfirmationTokenStore(clock, maxTerminalEntries: 2);
        McpConfirmationRequestBinding binding = CreateBinding();

        McpConfirmationChallenge active = store.CreateChallenge(binding);
        McpConfirmationChallenge t1 = store.CreateChallenge(binding);
        McpConfirmationChallenge t2 = store.CreateChallenge(binding);
        McpConfirmationChallenge t3 = store.CreateChallenge(binding);

        store.Deny(t1.ChallengeId, "host");
        store.Deny(t2.ChallengeId, "host");
        store.Deny(t3.ChallengeId, "host");

        Assert.False(store.TryGetChallenge(t1.ChallengeId, out _));
        Assert.True(store.TryGetChallenge(t2.ChallengeId, out _));
        Assert.True(store.TryGetChallenge(t3.ChallengeId, out _));
        Assert.True(store.TryGetChallenge(active.ChallengeId, out McpConfirmationChallenge? stillActive));
        Assert.Equal(McpConfirmationState.Pending, stillActive!.State);
    }

    internal sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = startUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
