// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Mda.App;
using Mda.App.Commands;
using Xunit;
using Yukiori.Application;
using Yukiori.Application.Commands;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.ViewOutput;

namespace Mda.Integration.Tests.Commands;

/// <summary>
/// Zero-network, headless end-to-end integration tests exercising the full 5C stack:
/// <see cref="YukioriCommandClient"/> -> NDJSON IPC (in-memory &amp; CurrentUserOnly NamedPipe) ->
/// <see cref="HostCommandIpcService"/> -> <see cref="CommandIpcServer"/> ->
/// <see cref="UnifiedCommandCoordinator"/> -> <see cref="HostCommandDispatcher"/> ->
/// <see cref="EditorWorkspaceCommandHostAdapter"/> -> live <see cref="EditorProjectWorkspace"/>.
/// </summary>
public sealed partial class HostCommandIpcEndToEndTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "mda-p5c-ipc-e2e-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public HostCommandIpcEndToEndTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore best-effort temp cleanup errors.
        }
    }

    [Fact]
    public async Task InMemoryIpc_FullSixDomainWorkflow_SubscribesReplaysAndCleansUpOnDisconnect()
    {
        using EditorProjectWorkspace workspace = CreateWorkspace();
        var exportStub = new StubExportRunner();
        await using var listener = new InMemoryCommandTransportListener("memory://e2e-6dom");
        await using var service = HostCommandIpcService.CreateForWorkspace(
            workspace,
            listener,
            new HostCommandIpcServiceOptions
            {
                ExportRunner = exportStub
            });

        Assert.DoesNotContain(service.PrimarySessionToken, service.ToString(), StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", service.ToString(), StringComparison.Ordinal);

        await service.StartAsync(Ct);
        Assert.True(service.IsRunning);

        string pmxPath = WriteMinimalRiggedPmx("ipc-hero.pmx");
        string initialDocId;

        await using (var client = new YukioriCommandClient(listener.ConnectClient()))
        {
            YukioriSessionInfo session = await client.ConnectAsync(service.PrimarySessionToken, Ct);
            initialDocId = session.DocumentId;
            Assert.Equal(workspace.DocumentId.ToString("D"), initialDocId);
            Assert.Equal(0, session.Revision);

            await using YukioriEventSubscription sub = await client.SubscribeEventsAsync(lastSeenSequence: 0, cancellationToken: Ct);
            Assert.Equal(1, service.Server.ActiveSubscriptionCount);

            // Domain 1: Character add + list + transform + rename + visibility
            CommandResultEnvelope addRes = await client.AddCharacterAsync(
                pmxPath,
                name: "IpcHero",
                role: "Character",
                position: [1f, 2f, -3f],
                scale: 1.25f,
                cancellationToken: Ct);
            Assert.True(addRes.Succeeded, addRes.Error?.ToString());
            Guid objectId;
            using (JsonDocument doc = JsonDocument.Parse(addRes.ResultJson!))
                objectId = doc.RootElement.GetProperty("objectId").GetGuid();

            CommandResultEnvelope listRes = await client.ListCharactersAsync(cancellationToken: Ct);
            Assert.True(listRes.Succeeded, listRes.Error?.ToString());
            using (JsonDocument doc = JsonDocument.Parse(listRes.ResultJson!))
                Assert.Equal(1, doc.RootElement.GetProperty("models").GetArrayLength());

            CommandResultEnvelope renameRes = await client.RenameCharacterAsync(objectId, "IpcHeroRenamed", cancellationToken: Ct);
            Assert.True(renameRes.Succeeded, renameRes.Error?.ToString());

            // Domain 2: Motion bone + morph + seek + get
            CommandResultEnvelope boneRes = await client.SetBoneKeyframesAsync(
                objectId,
                [new BoneKeyframeCommandInput("root", 15, [0.5f, 1.5f, -0.5f])],
                cancellationToken: Ct);
            Assert.True(boneRes.Succeeded, boneRes.Error?.ToString());

            CommandResultEnvelope morphRes = await client.SetMorphKeyframesAsync(
                objectId,
                [new MorphKeyframeCommandInput("smile", 15, 0.8f)],
                cancellationToken: Ct);
            Assert.True(morphRes.Succeeded, morphRes.Error?.ToString());

            CommandResultEnvelope motionGetRes = await client.GetMotionAsync(objectId, cancellationToken: Ct);
            Assert.True(motionGetRes.Succeeded, motionGetRes.Error?.ToString());
            using (JsonDocument doc = JsonDocument.Parse(motionGetRes.ResultJson!))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("boneKeyframeCount").GetInt32());
                Assert.Equal(1, doc.RootElement.GetProperty("morphKeyframeCount").GetInt32());
            }

            // Domain 3: Camera set + get
            CommandResultEnvelope camSetRes = await client.SetCameraAsync(
                lookAt: [0f, 12f, 0f],
                angleRadians: [0.1f, 0.2f, 0f],
                distance: 38f,
                fovDegrees: 35f,
                cancellationToken: Ct);
            Assert.True(camSetRes.Succeeded, camSetRes.Error?.ToString());

            CommandResultEnvelope camGetRes = await client.GetCameraAsync(cancellationToken: Ct);
            Assert.True(camGetRes.Succeeded, camGetRes.Error?.ToString());
            using (JsonDocument doc = JsonDocument.Parse(camGetRes.ResultJson!))
                Assert.Equal(35f, doc.RootElement.GetProperty("fovDegrees").GetSingle(), 1e-4f);

            // Domain 4: Lighting main + native add + settings + get
            CommandResultEnvelope mainLightRes = await client.SetMainLightAsync([0.9f, 0.85f, 0.8f], [-0.5f, -1f, 0.5f], cancellationToken: Ct);
            Assert.True(mainLightRes.Succeeded, mainLightRes.Error?.ToString());

            CommandResultEnvelope nativeLightRes = await client.AddNativeLightAsync(
                "RimLight",
                "Point",
                [2f, 4f, -2f],
                [1f, 0.9f, 0.8f],
                intensity: 2.5f,
                cancellationToken: Ct);
            Assert.True(nativeLightRes.Succeeded, nativeLightRes.Error?.ToString());

            CommandResultEnvelope lightSettingsRes = await client.SetLightingSettingsAsync(1.4f, 0.3f, cancellationToken: Ct);
            Assert.True(lightSettingsRes.Succeeded, lightSettingsRes.Error?.ToString());

            // Domain 5: Scene settings + undo + redo + snapshot
            CommandResultEnvelope sceneSettingsRes = await client.UpdateSceneSettingsAsync(width: 1280, height: 720, cancellationToken: Ct);
            Assert.True(sceneSettingsRes.Succeeded, sceneSettingsRes.Error?.ToString());

            CommandResultEnvelope undoRes = await client.UndoSceneAsync(cancellationToken: Ct);
            Assert.True(undoRes.Succeeded, undoRes.Error?.ToString());
            CommandResultEnvelope redoRes = await client.RedoSceneAsync(cancellationToken: Ct);
            Assert.True(redoRes.Succeeded, redoRes.Error?.ToString());

            // Domain 6: Export validate + run (CPU stub runner)
            string outFile = Path.Combine(_tempDir, "frame.png");
            CommandResultEnvelope valRes = await client.ValidateExportAsync("PngImage", outFile, startFrame: 0, endFrame: 0, cancellationToken: Ct);
            Assert.True(valRes.Succeeded, valRes.Error?.ToString());

            CommandResultEnvelope runRes = await client.RunExportAsync("PngImage", outFile, startFrame: 0, endFrame: 0, cancellationToken: Ct);
            Assert.True(runRes.Succeeded, runRes.Error?.ToString());
            Assert.Equal(1, exportStub.CallCount);

            // Replay all emitted events and verify strict monotonicity.
            CommandEventReplayPage replay = await client.ReplayEventsSinceAsync(0, cancellationToken: Ct);
            Assert.False(replay.SnapshotResyncRequired);
            Assert.True(replay.Events.Count >= 11);
            for (int i = 1; i < replay.Events.Count; i++)
                Assert.True(replay.Events[i].Sequence > replay.Events[i - 1].Sequence);

            // Verify live subscription received monotonic notifications up to the latest sequence.
            long latestExpected = replay.LatestSequence;
            long lastSeenLive = 0;
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(5));
            await foreach (YukioriEventNotification note in sub.ReadAllAsync(readCts.Token))
            {
                Assert.False(note.IsResyncRequired);
                lastSeenLive = note.Event!.Sequence;
                if (lastSeenLive >= latestExpected)
                    break;
            }

            Assert.Equal(latestExpected, lastSeenLive);
        }

        // After client disconnect, server must deterministically clean up session and subscriptions.
        await WaitUntilAsync(() => service.Server.ActiveSessionCount == 0 && service.Server.ActiveSubscriptionCount == 0, Ct);
        Assert.Equal(0, service.Coordinator.EventStream.ActiveSubscriberCount);

        await service.StopAsync(Ct);
        Assert.False(service.IsRunning);
    }

    [Fact]
    public async Task NamedPipeCurrentUserOnlyIpc_EnforcesCasRetryIdempotencyAndLeastPrivilegeRole()
    {
        using EditorProjectWorkspace workspace = CreateWorkspace();
        string readOnlyToken = CommandSessionToken.Generate();
        string pipeName = "yukiori-e2e-pipe-" + Guid.NewGuid().ToString("N");

        await using var service = HostCommandIpcService.CreateNamedPipeForWorkspace(
            workspace,
            pipeName,
            new HostCommandIpcServiceOptions
            {
                AdditionalPrincipals =
                [
                    (
                        readOnlyToken,
                        new CommandSessionPrincipal(
                            "readonly-observer",
                            CommandScopeSet.Of(
                                CommandDomainScopes.CharacterRead,
                                CommandDomainScopes.CameraRead,
                                CommandDomainScopes.LightingRead,
                                CommandDomainScopes.SceneRead))
                    )
                ]
            });

        await service.StartAsync(Ct);

        // 1. Read-only role over local NamedPipe can read snapshots, cannot write, and cannot escalate scopes.
        StreamCommandTransportChannel roChannel = await NamedPipeCommandTransportClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(5), Ct);
        await using (var roClient = new YukioriCommandClient(roChannel))
        {
            YukioriSessionInfo roSession = await roClient.ConnectAsync(readOnlyToken, Ct);
            Assert.Equal("readonly-observer", roSession.CallerId);

            CommandResultEnvelope snap = await roClient.GetSceneSnapshotAsync(cancellationToken: Ct);
            Assert.True(snap.Succeeded, snap.Error?.ToString());

            // Calling a write command without scene.write fails with Unauthorized from HostCommandDispatcher.
            CommandResultEnvelope deniedWrite = await roClient.UpdateSceneSettingsAsync(width: 800, height: 600, cancellationToken: Ct);
            Assert.False(deniedWrite.Succeeded);
            Assert.Equal(CommandErrorCode.Unauthorized, deniedWrite.Error!.Code);

            // Attempting wire scope escalation is rejected at the IPC security boundary before coordinator execution.
            YukioriCommandClientException escEx = await Assert.ThrowsAsync<YukioriCommandClientException>(() =>
                roClient.UpdateSceneSettingsAsync(
                    width: 800,
                    height: 600,
                    options: new CommandCallOptions(RequestedScopes: [CommandDomainScopes.SceneWrite]),
                    cancellationToken: Ct));
            Assert.Equal(CommandWireErrorCodes.Unauthorized, escEx.ErrorCode);
        }

        // 2. Full-privilege client opens a project via character.add, then verifies CAS RevisionConflict + retry,
        //    idempotent replay, IdempotencyConflict, and atomic scene.new document switch.
        string pmxPath = WriteMinimalRiggedPmx("pipe-hero.pmx");
        StreamCommandTransportChannel rwChannel = await NamedPipeCommandTransportClient.ConnectAsync(pipeName, TimeSpan.FromSeconds(5), Ct);
        await using (var rwClient = new YukioriCommandClient(rwChannel))
        {
            YukioriSessionInfo rwSession = await rwClient.ConnectAsync(service.PrimarySessionToken, Ct);
            string docId = rwSession.DocumentId;

            CommandResultEnvelope openProject = await rwClient.AddCharacterAsync(
                pmxPath,
                name: "PipeHero",
                options: new CommandCallOptions(CommandId: "pipe-cmd-open", DocumentId: docId, ExpectedRevision: 0),
                cancellationToken: Ct);
            Assert.True(openProject.Succeeded, openProject.Error?.ToString());
            Assert.Equal(1, openProject.Revision!.Value.Revision);

            CommandResultEnvelope first = await rwClient.UpdateSceneSettingsAsync(
                width: 1920,
                height: 1080,
                options: new CommandCallOptions(CommandId: "pipe-cmd-1", DocumentId: docId, ExpectedRevision: 1),
                cancellationToken: Ct);
            Assert.True(first.Succeeded, first.Error?.ToString());
            Assert.Equal(2, first.Revision!.Value.Revision);

            // Exact same commandId + payload replays from ledger without re-executing.
            CommandResultEnvelope replay = await rwClient.UpdateSceneSettingsAsync(
                width: 1920,
                height: 1080,
                options: new CommandCallOptions(CommandId: "pipe-cmd-1", DocumentId: docId, ExpectedRevision: 1),
                cancellationToken: Ct);
            Assert.True(replay.Succeeded);
            Assert.True(replay.ReplayedFromLedger);
            Assert.Equal(2, replay.Revision!.Value.Revision);

            // Same commandId with different payload triggers IdempotencyConflict.
            CommandResultEnvelope idempConflict = await rwClient.UpdateSceneSettingsAsync(
                width: 1280,
                height: 720,
                options: new CommandCallOptions(CommandId: "pipe-cmd-1", DocumentId: docId, ExpectedRevision: 1),
                cancellationToken: Ct);
            Assert.False(idempConflict.Succeeded);
            Assert.Equal(CommandErrorCode.IdempotencyConflict, idempConflict.Error!.Code);

            // Stale expectedRevision=1 with new commandId triggers CAS RevisionConflict; retrying with rev=2 succeeds.
            CommandResultEnvelope staleCas = await rwClient.UpdateSceneSettingsAsync(
                width: 1600,
                height: 900,
                options: new CommandCallOptions(CommandId: "pipe-cmd-cas-stale", DocumentId: docId, ExpectedRevision: 1),
                cancellationToken: Ct);
            Assert.False(staleCas.Succeeded);
            Assert.Equal(CommandErrorCode.RevisionConflict, staleCas.Error!.Code);
            Assert.Equal(2, staleCas.Revision!.Value.Revision);

            CommandResultEnvelope retriedCas = await rwClient.UpdateSceneSettingsAsync(
                width: 1600,
                height: 900,
                options: new CommandCallOptions(CommandId: "pipe-cmd-cas-ok", DocumentId: docId, ExpectedRevision: staleCas.Revision.Value.Revision),
                cancellationToken: Ct);
            Assert.True(retriedCas.Succeeded, retriedCas.Error?.ToString());
            Assert.Equal(3, retriedCas.Revision!.Value.Revision);

            // Scene new switches document atomically over NamedPipe.
            CommandResultEnvelope newScene = await rwClient.NewSceneAsync(cancellationToken: Ct);
            Assert.True(newScene.Succeeded, newScene.Error?.ToString());
            Assert.NotEqual(docId, newScene.Revision!.Value.DocumentId);
            Assert.Equal(0, newScene.Revision.Value.Revision);
        }

        await WaitUntilAsync(() => service.Server.ActiveSessionCount == 0, Ct);
        await service.StopAsync(Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryingNewScenePreservesAuthoredActorHistoryAndCurrentProjection(bool evict)
    {
        using var workspace = CreateWorkspace();
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var client = new YukioriCommandClient(listener.ConnectClient());
        var first = await client.ConnectAsync(service.PrimarySessionToken, Ct);
        var options = new CommandCallOptions(CommandId: "new");
        var created = await client.NewSceneAsync(options, Ct);
        Assert.True(created.Succeeded);
        string document = workspace.DocumentId.ToString("D");
        Assert.NotEqual(first.DocumentId, document);
        Assert.Equal(new ProjectRevision(document, 0), created.Revision);
        var added = await client.AddCharacterAsync(WriteMinimalRiggedPmx("retained.pmx"), name: "Retained",
            role: "Character", cancellationToken: Ct);
        Assert.True(added.Succeeded);
        var actor = Assert.Single(workspace.Session!.Objects);
        long undoId = workspace.TopUndoEntryId;
        Assert.True(workspace.CanUndo);
        if (evict)
        {
            for (int i = 0; i < CommandIdempotencyLedger.DefaultMaxCompletedEntries - 1; i++)
                Assert.True((await client.ListCharactersAsync(new CommandCallOptions($"list-{i}"), Ct)).Succeeded);
        }

        Assert.Equal(evict, (await client.GetReceiptAsync("new", Ct)).Pruned);
        var retry = await client.NewSceneAsync(options, Ct);
        Assert.Equal(!evict, retry.Succeeded);
        Assert.Equal(!evict, retry.ReplayedFromLedger);
        if (evict)
            Assert.Equal(CommandErrorCode.IdempotencyConflict, retry.Error!.Code);
        else
            Assert.Equal(created.Revision, retry.Revision);
        var conflict = await client.SubmitAsync("scene.new", "{\"unexpected\":true}", commandId: "new", cancellationToken: Ct);
        Assert.Equal(CommandErrorCode.IdempotencyConflict, conflict.Error!.Code);
        Assert.Equal(document, workspace.DocumentId.ToString("D"));
        Assert.Equal(new ProjectRevision(document, 1), client.RevisionGuard.LastApplied);
        Assert.Equal(client.RevisionGuard.LastApplied, service.Coordinator.RevisionState.Current);
        Assert.Equal(2, service.Coordinator.EventStream.LatestSequence);
        Assert.Equal(actor.Id, Assert.Single(workspace.Session.Objects).Id);
        Assert.Equal(undoId, workspace.TopUndoEntryId);
        Assert.True(workspace.CanUndo);
        Assert.True((await client.UndoSceneAsync(cancellationToken: Ct)).Succeeded);
        Assert.True(workspace.CanRedo);
        Assert.Equal(3, service.Coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task OldReceiptReturnsHistoryWhileSnapshotAndExternalReplacementFollowCurrentDocument()
    {
        using var workspace = CreateWorkspace();
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        await using var writer = new YukioriCommandClient(listener.ConnectClient());
        await using var observer = new YukioriCommandClient(listener.ConnectClient());
        await writer.ConnectAsync(service.PrimarySessionToken, Ct);
        await observer.ConnectAsync(service.PrimarySessionToken, Ct);
        var options = new CommandCallOptions("first");
        var first = await writer.NewSceneAsync(options, Ct);
        var second = await writer.NewSceneAsync(cancellationToken: Ct);
        Assert.True(first.Succeeded && second.Succeeded);
        Assert.NotEqual(first.Revision, second.Revision);
        var replay = await writer.NewSceneAsync(options, Ct);
        Assert.True(replay.ReplayedFromLedger);
        Assert.Equal(first.Revision, replay.Revision);
        Assert.Equal(second.Revision, writer.RevisionGuard.LastApplied);
        Assert.True((await observer.GetSceneSnapshotAsync(cancellationToken: Ct)).Succeeded);
        Assert.Equal(second.Revision, observer.RevisionGuard.LastApplied);

        workspace.New();
        var external = new ProjectRevision(workspace.DocumentId.ToString("D"), 0);
        Assert.NotEqual(second.Revision, external);
        await using var caughtUp = await observer.SubscribeEventsAsync(lastSeenSequence: 0, cancellationToken: Ct);
        Assert.Equal(external, observer.RevisionGuard.LastApplied);
        Assert.Equal(external, (await writer.PingAsync(Ct)).Revision);
        Assert.Equal(external, writer.RevisionGuard.LastApplied);
        var snapshot = await observer.GetSceneSnapshotAsync(new CommandCallOptions(DocumentId: external.DocumentId), Ct);
        Assert.True(snapshot.Succeeded);
        Assert.Equal(external, snapshot.Revision);
        await using var fresh = new YukioriCommandClient(listener.ConnectClient());
        Assert.Equal(external.DocumentId, (await fresh.ConnectAsync(service.PrimarySessionToken, Ct)).DocumentId);
        var events = (await fresh.ReplayEventsSinceAsync(0, cancellationToken: Ct)).Events;
        Assert.Equal(3, events.Count);
        Assert.Equal(external, events[^1].Revision);
        Assert.All(events, evt => Assert.Equal(RevisionMutationKind.SwitchDocument, evt.MutationKind));
    }

    [Fact]
    public async Task DisconnectedWriterCannotApplyUnboundNewToAnotherDocument()
    {
        using var workspace = CreateWorkspace();
        await using var listener = new InMemoryCommandTransportListener();
        await using var service = HostCommandIpcService.CreateForWorkspace(workspace, listener);
        await service.StartAsync(Ct);
        StreamCommandTransportChannel? initial = null;
        await using var writer = new YukioriCommandClient(_ =>
        {
            var channel = listener.ConnectClient();
            initial ??= channel;
            return ValueTask.FromResult<ICommandTransportChannel>(channel);
        }, new YukioriCommandClientOptions { MaxIdempotentRetryAttempts = 1 });
        await writer.ConnectAsync(service.PrimarySessionToken, Ct);
        await initial!.DisposeAsync();
        await WaitUntilAsync(() => !writer.IsConnected, Ct);
        await using var other = new YukioriCommandClient(listener.ConnectClient());
        await other.ConnectAsync(service.PrimarySessionToken, Ct);
        Assert.True((await other.NewSceneAsync(cancellationToken: Ct)).Succeeded);
        var current = workspace.DocumentId;
        Assert.True((await other.AddCharacterAsync(WriteMinimalRiggedPmx("other.pmx"),
            name: "Other", role: "Character", cancellationToken: Ct)).Succeeded);
        var retry = await writer.NewSceneAsync(new CommandCallOptions("uncertain"), Ct);
        Assert.Equal(CommandErrorCode.RevisionConflict, retry.Error!.Code);
        Assert.Equal(current, workspace.DocumentId);
        Assert.Single(workspace.Session!.Objects);
        Assert.True(workspace.CanUndo);
        Assert.Equal(new ProjectRevision(current.ToString("D"), 1), writer.RevisionGuard.LastApplied);
        Assert.Equal(2, service.Coordinator.EventStream.LatestSequence);
    }

    private EditorProjectWorkspace CreateWorkspace() =>
        new(EditorModernRenderEngine.Instance)
        {
            PackageCacheDirectory = Path.Combine(_tempDir, "cache-" + Guid.NewGuid().ToString("N")),
            PhysicsProviderFactory = () => new NoPhysicsProvider()
        };

    private string WriteMinimalRiggedPmx(string fileName)
    {
        var model = new PmxModel
        {
            Header = new()
            {
                Version = 2,
                HeaderDataSize = 8,
                TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0,
                VertexIndexSize = 1,
                TextureIndexSize = 1,
                MaterialIndexSize = 1,
                BoneIndexSize = 1,
                MorphIndexSize = 1,
                RigidBodyIndexSize = 1
            },
            Name = Path.GetFileNameWithoutExtension(fileName),
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Textures = [],
            Faces = [new(0, 1, 2)],
            Materials =
            [
                new()
                {
                    Name = "mat",
                    EnglishName = "",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.None,
                    EdgeColor = Vector4.Zero,
                    EdgeSize = 1,
                    TextureIndex = -1,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones =
            [
                new()
                {
                    Name = "root",
                    EnglishName = "",
                    Position = Vector3.Zero,
                    ParentIndex = -1,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible
                }
            ],
            Morphs =
            [
                new()
                {
                    Name = "smile",
                    EnglishName = "",
                    ControlPanel = 1,
                    Type = PmxMorphType.Position,
                    PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))]
                }
            ],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position,
                Normal = Vector3.UnitZ,
                Uv = Vector2.Zero,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0],
                EdgeScale = 1
            }).ToArray()
        };

        string path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Condition was not satisfied within timeout.");
            await Task.Delay(10, ct);
        }
    }

    private sealed class StubExportRunner : IExportCommandRunner
    {
        public int CallCount { get; private set; }

        public Task<ExportResult> ExportAsync(
            Guid expectedDocumentId,
            OutputSettingsDraft draft,
            string? ffmpegPath,
            string? ffprobePath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            long frames = draft.Request.Plan.FrameCount;
            long ticks = (draft.Request.Plan.EndFrame - draft.Request.Plan.StartFrame) * 4 + 1;
            return Task.FromResult(new ExportResult(frames, ticks, "cpu-stub"));
        }
    }

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => new StubPhysics();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new NotSupportedException();
    }

    private sealed class StubPhysics : ICharacterPhysicsBackend
    {
        public string Name => "Stub";
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();
        public bool SupportsConcurrentIndependentWorlds => true;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms) { }
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds) { }
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => Matrix4x4.Identity;
        public void Step(float stepSeconds) { }
        public void Dispose() { }
    }
}
