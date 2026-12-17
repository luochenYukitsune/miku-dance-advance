// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F11")]
public sealed class T2_F11_WorkspaceTxNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F11_01_ThrowingInsideEditAsyncPerformsCompleteAtomicRollback()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out string pmxPath, scope, Token);
        string cleanPma = scope.FilePath("clean.pma");
        workspace.Save(cleanPma, Token);
        workspace.Open(cleanPma, Token);
        Assert.False(workspace.IsDirty);
        Assert.False(workspace.CanUndo);

        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All);
        var before = await wsService.GetSnapshotAsync(Token);

        var failResult = await wsService.EditAsync("ShouldRollback", async tx =>
        {
            await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, "TempActor"), Token);
            tx.SetPostProcessStack([new PostProcessEntryConfig("e2e.should-revert", Enabled: true)]);
            tx.AddNativeLight(new NativeLightSnapshot(Guid.Empty, "TempLight", NativeLightKind.Point, Vector3.UnitY, Quaternion.Identity, Vector3.One));
            throw new InvalidOperationException("Mid-transaction failure");
        }, Token);

        Assert.False(failResult.Succeeded);
        Assert.Contains("Mid-transaction failure", failResult.ErrorMessage);

        var after = await wsService.GetSnapshotAsync(Token);
        Assert.Single(after.Scene.Models);
        Assert.Equal(before.Scene.Styles.DefaultStyleId, after.Scene.Styles.DefaultStyleId);
        Assert.Empty(after.Scene.PostProcessStack);
        Assert.Equal(before.Scene.NativeLights.Select(light => light.Id), after.Scene.NativeLights.Select(light => light.Id));
        Assert.False(workspace.IsDirty);
        Assert.False(workspace.CanUndo);
    }

    [Fact]
    public async Task T2_F11_02_ConcurrentBackgroundEditAsyncCallsSerializeCleanlyOnUiThread()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(
            workspace,
            PluginCapabilities.WorkspaceRead,
            PluginCapabilities.WorkspaceScene);
        Guid actorId = (await wsService.GetSnapshotAsync(Token)).Scene.Models[0].ObjectId;

        var tasks = Enumerable.Range(0, 5)
            .Select(i => Task.Run(() => wsService.EditAsync($"Rename-{i}", tx =>
            {
                tx.RenameModel(actorId, $"Actor-{i}");
                return ValueTask.CompletedTask;
            }, Token), Token))
            .ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.True(r.Succeeded, r.ErrorMessage));
        Assert.True(workspace.CanUndo);
        for (int i = 0; i < 5; i++)
            Assert.True(workspace.Undo());
        Assert.True(workspace.Undo()); // Initial AddModel step from CreateModernEditorWorkspace
        Assert.False(workspace.CanUndo);
    }

    [Fact]
    public async Task T2_F11_03_UnauthorizedLightMutationInsideSceneEditRollsBackPriorSceneMutation()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out string pmxPath, scope, Token);
        var sceneOnlyService = HeadlessUiHarness.CreateScopedWorkspaceService(
            workspace,
            PluginCapabilities.WorkspaceRead,
            PluginCapabilities.WorkspaceScene);

        var before = await sceneOnlyService.GetSnapshotAsync(Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => sceneOnlyService.EditAsync("UnauthorizedMix", async tx =>
        {
            await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, "MustRollback"), Token);
            tx.AddNativeLight(new NativeLightSnapshot(Guid.Empty, "ForbiddenLight", NativeLightKind.Point, Vector3.Zero, Quaternion.Identity, Vector3.One));
        }, Token));

        var snap = await sceneOnlyService.GetSnapshotAsync(Token);
        Assert.Single(snap.Scene.Models);
        Assert.Equal(before.Scene.NativeLights.Select(light => light.Id), snap.Scene.NativeLights.Select(light => light.Id));
    }

    [Fact]
    public async Task T2_F11_04_InvalidTransactionArgumentsThrowOrFailAndRollBackAtomically()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All);

        await Assert.ThrowsAnyAsync<ArgumentException>(() => wsService.EditAsync("", _ => ValueTask.CompletedTask, Token));

        var unknownResult = await wsService.EditAsync("UnknownGuid", tx =>
        {
            tx.RenameModel(Guid.NewGuid(), "Missing");
            return ValueTask.CompletedTask;
        }, Token);
        Assert.False(unknownResult.Succeeded);

        var nanResult = await wsService.EditAsync("NanTransform", tx =>
        {
            var id = tx.Snapshot.Scene.Models[0].ObjectId;
            tx.SetModelTransform(id, new Vector3(float.NaN, 0f, 0f), Quaternion.Identity, 1f);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.False(nanResult.Succeeded);

        await Assert.ThrowsAnyAsync<ArgumentOutOfRangeException>(() => wsService.SeekAsync(-5, cancellationToken: Token));
    }

    [Fact]
    public async Task T2_F11_05_PreEditSnapshotRemainsImmutableAndReentrantEditAsyncFailsWithoutDeadlock()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(
            workspace,
            PluginCapabilities.WorkspaceRead,
            PluginCapabilities.WorkspaceScene);

        var pre = await wsService.GetSnapshotAsync(Token);
        string oldName = pre.Scene.Models[0].Name;

        bool nestedThrewInvalidOp = false;
        var outerResult = await wsService.EditAsync("Outer", async tx =>
        {
            tx.RenameModel(pre.Scene.Models[0].ObjectId, "OuterMutated");
            try
            {
                await wsService.EditAsync("NestedReentrant", _ => ValueTask.CompletedTask, Token);
            }
            catch (InvalidOperationException)
            {
                nestedThrewInvalidOp = true;
                throw;
            }
        }, Token);

        Assert.True(nestedThrewInvalidOp);
        Assert.False(outerResult.Succeeded);
        Assert.Equal(oldName, pre.Scene.Models[0].Name);
        var current = await wsService.GetSnapshotAsync(Token);
        Assert.Equal(oldName, current.Scene.Models[0].Name);
    }

    [Fact]
    public async Task T2_F11_06_CanceledTokenAbortsAndRollsBackEditAsyncCleanly()
    {
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        var wsService = HeadlessUiHarness.CreateScopedWorkspaceService(
            workspace,
            PluginCapabilities.WorkspaceRead,
            PluginCapabilities.WorkspaceScene);

        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wsService.GetSnapshotAsync(preCanceled.Token));

        using var midCts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        Guid actorId = (await wsService.GetSnapshotAsync(Token)).Scene.Models[0].ObjectId;
        string origName = (await wsService.GetSnapshotAsync(Token)).Scene.Models[0].Name;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wsService.EditAsync("CancelMid", tx =>
        {
            tx.RenameModel(actorId, "ShouldNotStick");
            midCts.Cancel();
            midCts.Token.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }, midCts.Token));

        Assert.Equal(origName, (await wsService.GetSnapshotAsync(Token)).Scene.Models[0].Name);
    }
}
