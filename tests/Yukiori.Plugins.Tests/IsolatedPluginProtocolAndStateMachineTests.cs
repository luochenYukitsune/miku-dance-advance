// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Yukiori.Plugins.Contracts;
using Yukiori.Plugins.Isolation;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class IsolatedPluginProtocolAndStateMachineTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact(Timeout = 15_000)]
    public async Task Protocol_roundtrips_all_v1_envelopes_and_localized_payloads()
    {
        var selection = new WorkspaceSelectionSummary(
            Guid.Parse("11111111-2222-3333-4444-555555555555"),
            "ModelA",
            [1, 5, 9],
            3,
            2,
            [Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee")],
            42);

        var startResp = new StartPluginResponsePayload(
            true,
            null,
            [
                new PluginCommandDescriptorDto(
                    "probe",
                    PluginLocalizedTextDto.FromLocalizedText(LocalizedText.From("Probe", zhCn: "探针", en: "Probe", ja: "プローブ")),
                    PluginLocalizedTextDto.FromLocalizedText(LocalizedText.From("Desc", zhCn: "说明")))
            ]);

        var envelopes = new[]
        {
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.HelloRequest, "req-1", new HelloRequestPayload("secret-token", 1234)),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.HelloResponse, "req-1", new HelloResponsePayload(true, 5678, 1, null)),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.StartPluginRequest, "req-2", new StartPluginRequestPayload("demo.cmd", "/tmp/demo", new string('A', 64), "1.0.0", 3, "zh-CN", [PluginCapabilities.EditorCommands])),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.StartPluginResponse, "req-2", startResp),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.ExecuteCommandRequest, "req-3", new ExecuteCommandRequestPayload("probe", "zh-CN", WorkspaceSelectionDto.FromSummary(selection), new Dictionary<string, string> { ["k"] = "v" })),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.ExecuteCommandResponse, "req-3", new ExecuteCommandResponsePayload(true, "ok-msg")),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.CancelRequest, "req-4", new CancelRequestPayload("req-3")),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.StopPluginRequest, "req-5", new StopPluginRequestPayload("demo.cmd")),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.StopPluginResponse, "req-5", new StopPluginResponsePayload(true, null)),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.ShutdownRequest, "req-6", new ShutdownRequestPayload("done")),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.ShutdownResponse, "req-6", new ShutdownResponsePayload(true)),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.LogNotification, "log-1", LogNotificationPayload.FromLogEntry(new PluginLogEntry("demo.cmd", PluginLogLevel.Warning, "hello", null, null, DateTimeOffset.UtcNow))),
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.ErrorResponse, "req-7", new ErrorResponsePayload("bad", "invalid"))
        };

        using var ms = new MemoryStream();
        foreach (var env in envelopes)
            await PluginIpcProtocol.WriteFrameAsync(ms, env, Token);

        ms.Position = 0;
        using var singleByteStream = new SingleByteReadStream(ms);
        for (int i = 0; i < envelopes.Length; i++)
        {
            var decoded = await PluginIpcProtocol.ReadFrameAsync(singleByteStream, Token);
            Assert.NotNull(decoded);
            Assert.Equal(PluginIpcProtocol.ProtocolVersion, decoded!.Version);
            Assert.Equal(envelopes[i].RequestId, decoded.RequestId);
            Assert.Equal(envelopes[i].Kind, decoded.Kind);

            if (decoded.Kind == PluginIpcMessageKind.StartPluginResponse)
            {
                var payload = PluginIpcProtocol.DeserializePayload<StartPluginResponsePayload>(decoded);
                var cmd = Assert.Single(payload.Commands);
                Assert.Equal("探针", cmd.Title.ToLocalizedText().Resolve("zh-CN"));
                Assert.Equal("プローブ", cmd.Title.ToLocalizedText().Resolve("ja"));
            }
            else if (decoded.Kind == PluginIpcMessageKind.ExecuteCommandRequest)
            {
                var payload = PluginIpcProtocol.DeserializePayload<ExecuteCommandRequestPayload>(decoded);
                var roundTripped = payload.Selection.ToSummary();
                Assert.Equal(selection.SelectedObjectId, roundTripped.SelectedObjectId);
                Assert.Equal(selection.CurrentFrame, roundTripped.CurrentFrame);
                Assert.Equal(selection.SelectedBoneIndices, roundTripped.SelectedBoneIndices);
            }
        }

        // Clean EOF at frame boundary returns null.
        Assert.Null(await PluginIpcProtocol.ReadFrameAsync(singleByteStream, Token));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(PluginIpcProtocol.MaxFrameBytes + 1)]
    public async Task Protocol_rejects_non_positive_or_oversized_length_prefix_without_overallocating(int declaredLength)
    {
        byte[] headerOnly = new byte[PluginIpcProtocol.LengthPrefixBytes];
        BinaryPrimitives.WriteInt32LittleEndian(headerOnly, declaredLength);

        using var ms = new MemoryStream(headerOnly);
        await Assert.ThrowsAsync<InvalidDataException>(() => PluginIpcProtocol.ReadFrameAsync(ms, Token));
    }

    [Fact(Timeout = 15_000)]
    public async Task Protocol_rejects_oversized_write_mismatched_version_and_truncated_stream()
    {
        var oversized = PluginIpcProtocol.CreateEnvelope(
            PluginIpcMessageKind.ExecuteCommandResponse,
            "req-big",
            new ExecuteCommandResponsePayload(true, new string('x', 8192)));

        using var writeStream = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PluginIpcProtocol.WriteFrameAsync(writeStream, oversized, Token, maxFrameBytes: 4096));

        byte[] badVersionPayload = Encoding.UTF8.GetBytes("""{"version":2,"requestId":"r1","kind":"shutdownResponse"}""");
        byte[] badVersionFrame = new byte[4 + badVersionPayload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(badVersionFrame, badVersionPayload.Length);
        badVersionPayload.CopyTo(badVersionFrame.AsSpan(4));
        Assert.Throws<InvalidDataException>(() => PluginIpcProtocol.DecodeFrame(badVersionFrame));

        byte[] truncated = new byte[4 + 5];
        BinaryPrimitives.WriteInt32LittleEndian(truncated, 32);
        using var truncatedStream = new MemoryStream(truncated);
        await Assert.ThrowsAsync<EndOfStreamException>(() => PluginIpcProtocol.ReadFrameAsync(truncatedStream, Token));
    }

    [Fact(Timeout = 15_000)]
    public void Policy_declares_honest_non_os_security_boundary_and_uses_no_sandbox_naming()
    {
        var policy = PluginExecutionPolicy.OutOfProcessDefault;
        policy.Validate();

        Assert.Equal(PluginExecutionMode.OutOfProcess, policy.Mode);
        Assert.True(policy.SecurityBoundary.ProvidesProcessFaultIsolation);
        Assert.False(policy.SecurityBoundary.ProvidesOsSecurityBoundary);
        Assert.True(policy.SecurityBoundary.SharesHostUserIdentity);
        Assert.False(policy.SecurityBoundary.EnforcesFilesystemRestriction);
        Assert.False(policy.SecurityBoundary.EnforcesNetworkRestriction);
        Assert.True(policy.SecurityBoundary.UsesCurrentUserPipeAcl);
        Assert.True(policy.IsCapabilitySupported(PluginCapabilities.EditorCommands));
        Assert.False(policy.IsCapabilitySupported(PluginCapabilities.RenderingStyles));

        var dishonest = policy with
        {
            SecurityBoundary = policy.SecurityBoundary with { ProvidesOsSecurityBoundary = true }
        };
        Assert.Throws<InvalidOperationException>(() => dishonest.Validate());

        var badTimeout = policy with { CommandTimeout = TimeSpan.Zero };
        Assert.Throws<ArgumentOutOfRangeException>(() => badTimeout.Validate());

        var isolationTypes = typeof(PluginExecutionPolicy).Assembly
            .GetTypes()
            .Where(t => string.Equals(t.Namespace, "Yukiori.Plugins.Isolation", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(isolationTypes);

        foreach (var type in isolationTypes)
        {
            Assert.DoesNotContain("Sandbox", type.Name, StringComparison.OrdinalIgnoreCase);
            foreach (var member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                Assert.DoesNotContain("Sandbox", member.Name, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact(Timeout = 15_000)]
    public void Session_state_machine_enforces_valid_and_invalid_transitions()
    {
        var happy = new IsolatedPluginSessionStateMachine();
        Assert.Equal(IsolatedPluginSessionState.Created, happy.Current);
        happy.TransitionTo(IsolatedPluginSessionState.Starting);
        happy.TransitionTo(IsolatedPluginSessionState.Running);
        happy.TransitionTo(IsolatedPluginSessionState.Stopping);
        happy.TransitionTo(IsolatedPluginSessionState.Stopped);
        happy.TransitionTo(IsolatedPluginSessionState.Disposed);
        Assert.Throws<InvalidOperationException>(() => happy.TransitionTo(IsolatedPluginSessionState.Starting));

        var faultPath = new IsolatedPluginSessionStateMachine();
        Assert.Throws<InvalidOperationException>(() => faultPath.TransitionTo(IsolatedPluginSessionState.Running));
        faultPath.TransitionTo(IsolatedPluginSessionState.Starting);
        faultPath.TransitionTo(IsolatedPluginSessionState.Faulted);
        Assert.Throws<InvalidOperationException>(() => faultPath.TransitionTo(IsolatedPluginSessionState.Running));
        faultPath.TransitionTo(IsolatedPluginSessionState.Disposed);
    }

    [Fact(Timeout = 15_000)]
    public void Bounded_stderr_buffer_caps_at_16KiB_and_preserves_valid_utf8()
    {
        var buffer = new BoundedStderrBuffer(PluginExecutionPolicy.DefaultMaxStderrBytes);
        Assert.Equal(16 * 1024, buffer.MaxBytes);

        // Append > 32 KiB of 3-byte UTF-8 CJK characters to verify cap and multi-byte boundary safety.
        string chunk = new('界', 4000); // 12,000 bytes per chunk
        buffer.AppendText(chunk);
        buffer.AppendText(chunk);
        buffer.AppendText(chunk);

        Assert.True(buffer.WasTruncated);
        Assert.Equal(36_000, buffer.TotalBytesReceived);
        Assert.Equal(16 * 1024, buffer.StoredBytes);

        string text = buffer.GetText();
        int utf8Bytes = Encoding.UTF8.GetByteCount(text);
        Assert.True(utf8Bytes <= 16 * 1024, $"Expected <= 16384 UTF-8 bytes, got {utf8Bytes}.");
        Assert.DoesNotContain('\uFFFD', text);
    }

    [Fact(Timeout = 15_000)]
    public async Task CurrentUserOnly_named_pipe_channel_and_worker_auth_rejection()
    {
        string pipeName = PluginIpcChannel.CreateUniquePipeName("test-auth");
        await using var server = PluginIpcChannel.CreateServer(pipeName);
        Assert.True(server.UsesCurrentUserOnlyAcl);

        var workerTask = IsolatedPluginWorkerHost.RunNamedPipeAsync(
            pipeName,
            expectedAuthToken: "expected-secret-token",
            expectedEnvDigest: null,
            Token);

        await server.WaitForConnectionAsync(TimeSpan.FromSeconds(5), Token);

        // Send a wrong token and confirm rejection with non-zero exit code.
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.HelloRequest,
                "hello-1",
                new HelloRequestPayload("wrong-token", Environment.ProcessId)),
            Token);

        var reply = await server.ReceiveAsync(Token);
        Assert.NotNull(reply);
        Assert.Equal(PluginIpcMessageKind.HelloResponse, reply!.Kind);
        var helloResp = PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(reply);
        Assert.False(helloResp.Accepted);
        Assert.Contains("mismatch", helloResp.Error, StringComparison.OrdinalIgnoreCase);

        int workerExitCode = await workerTask;
        Assert.Equal(IsolatedPluginWorkerHost.ExitCodeAuthenticationFailed, workerExitCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-42)]
    public async Task Worker_rejects_non_positive_host_process_id_in_handshake(int invalidHostPid)
    {
        string pipeName = PluginIpcChannel.CreateUniquePipeName("test-bad-pid");
        await using var server = PluginIpcChannel.CreateServer(pipeName);

        var workerTask = IsolatedPluginWorkerHost.RunNamedPipeAsync(
            pipeName,
            expectedAuthToken: "valid-secret-token",
            expectedEnvDigest: null,
            Token);

        await server.WaitForConnectionAsync(TimeSpan.FromSeconds(5), Token);

        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.HelloRequest,
                "hello-bad-pid",
                new HelloRequestPayload("valid-secret-token", invalidHostPid)),
            Token);

        var reply = await server.ReceiveAsync(Token);
        Assert.NotNull(reply);
        Assert.Equal(PluginIpcMessageKind.HelloResponse, reply!.Kind);
        var helloResp = PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(reply);
        Assert.False(helloResp.Accepted);
        Assert.Contains("HostProcessId", helloResp.Error, StringComparison.OrdinalIgnoreCase);

        int workerExitCode = await workerTask;
        Assert.Equal(IsolatedPluginWorkerHost.ExitCodeAuthenticationFailed, workerExitCode);
    }

    [Fact(Timeout = 20_000)]
    public async Task Worker_self_exits_when_monitored_host_pid_exits_or_is_already_gone_without_job_object()
    {
        // 1. Already-exited host PID triggers immediate worker self-exit even while pipe stays open.
        int deadHostPid;
        using (var shortLived = Process.Start(new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            Arguments = OperatingSystem.IsWindows() ? "/c exit 0" : "-c \"exit 0\"",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start short-lived dummy process."))
        {
            deadHostPid = shortLived.Id;
            await shortLived.WaitForExitAsync(Token);
        }

        {
            string pipeName = PluginIpcChannel.CreateUniquePipeName("test-dead-host");
            await using var server = PluginIpcChannel.CreateServer(pipeName);

            var workerTask = IsolatedPluginWorkerHost.RunNamedPipeAsync(
                pipeName,
                expectedAuthToken: "host-monitor-token",
                expectedEnvDigest: null,
                Token);

            await server.WaitForConnectionAsync(TimeSpan.FromSeconds(5), Token);
            await server.SendAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.HelloRequest,
                    "hello-dead-host",
                    new HelloRequestPayload("host-monitor-token", deadHostPid)),
                Token);

            var reply = await server.ReceiveAsync(Token);
            Assert.NotNull(reply);
            Assert.True(PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(reply!).Accepted);

            // Keep server pipe open; worker must exit solely because deadHostPid is no longer running.
            int workerExitCode = await workerTask.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(IsolatedPluginWorkerHost.ExitCodeHostExited, workerExitCode);
        }

        // 2. Live host process exits while pipe stays open -> worker exits promptly with ExitCodeHostExited.
        using var liveHost = Process.Start(new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            Arguments = OperatingSystem.IsWindows() ? "/c ping -n 30 127.0.0.1 >nul" : "-c \"sleep 30\"",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Failed to start dummy live host process.");

        try
        {
            string pipeName = PluginIpcChannel.CreateUniquePipeName("test-live-host");
            await using var server = PluginIpcChannel.CreateServer(pipeName);

            var workerTask = IsolatedPluginWorkerHost.RunNamedPipeAsync(
                pipeName,
                expectedAuthToken: "host-monitor-token-2",
                expectedEnvDigest: null,
                Token);

            await server.WaitForConnectionAsync(TimeSpan.FromSeconds(5), Token);
            await server.SendAsync(
                PluginIpcProtocol.CreateEnvelope(
                    PluginIpcMessageKind.HelloRequest,
                    "hello-live-host",
                    new HelloRequestPayload("host-monitor-token-2", liveHost.Id)),
                Token);

            var reply = await server.ReceiveAsync(Token);
            Assert.NotNull(reply);
            Assert.True(PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(reply!).Accepted);

            await Task.Delay(150, Token);
            Assert.False(workerTask.IsCompleted);

            liveHost.Kill(entireProcessTree: true);
            await liveHost.WaitForExitAsync(Token);

            int workerExitCode = await workerTask.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(IsolatedPluginWorkerHost.ExitCodeHostExited, workerExitCode);
        }
        finally
        {
            if (!liveHost.HasExited)
                liveHost.Kill(entireProcessTree: true);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task Supervisor_restart_fails_when_plugin_is_not_discovered()
    {
        await using var supervisor = new IsolatedPluginSupervisor(
            new PluginHostInfo(new Version(1, 0, 0), PluginHostInfo.CurrentApiVersion, "en"),
            new IsolatedPluginWorkerLaunchSpec("nonexistent-worker-host", []));

        var result = await supervisor.RestartAsync("missing.plugin", Token);
        Assert.False(result.Succeeded);
        Assert.Contains("missing.plugin", result.Diagnostic, StringComparison.Ordinal);
    }

    [Fact(Timeout = 15_000)]
    public void Windows_job_object_guard_initializes_with_kill_on_job_close_and_terminates_assigned_process()
    {
        if (!WindowsJobObjectGuard.IsSupported)
            return;

        using var guard = WindowsJobObjectGuard.TryCreate(out string? createDiag);
        Assert.Null(createDiag);
        Assert.NotNull(guard);
        Assert.True(guard!.IsActive);

        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c ping -n 30 127.0.0.1 >nul",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        Assert.NotNull(proc);
        try
        {
            Assert.True(guard.TryAssignProcess(proc!, out string? assignDiag), assignDiag);
            guard.Dispose();
            Assert.False(guard.IsActive);
            Assert.True(proc!.WaitForExit(5000), "Expected KILL_ON_JOB_CLOSE to terminate assigned process when job handle closed.");
        }
        finally
        {
            if (!proc!.HasExited)
                proc.Kill(entireProcessTree: true);
        }
    }

    [Fact(Timeout = 15_000)]
    public void Worker_cli_rejects_duplicate_pipe_and_invalid_pipe_names_with_exit_code_2()
    {
        // Duplicate --pipe must fail argument parsing with ExitCodeInvalidArguments (2).
        string[] duplicateArgs = [PluginIpcProtocol.WorkerSwitch, PluginIpcProtocol.PipeNameArg, "pipe-a", PluginIpcProtocol.PipeNameArg, "pipe-b"];
        Assert.False(IsolatedPluginWorkerHost.TryParsePipeArgument(duplicateArgs, out _, out string? dupErr));
        Assert.Contains("Duplicate", dupErr, StringComparison.OrdinalIgnoreCase);
        Assert.True(IsolatedPluginWorkerHost.TryRunFromArgs(duplicateArgs, out int dupExitCode));
        Assert.Equal(IsolatedPluginWorkerHost.ExitCodeInvalidArguments, dupExitCode);

        // Invalid pipe names (path traversal, whitespace, slashes, >128 chars) must fail with ExitCodeInvalidArguments (2).
        string[] invalidPipes = ["../escape", "bad pipe", "bad/pipe", @"bad\pipe", new string('a', 129)];
        foreach (string badPipe in invalidPipes)
        {
            string[] badArgs = [PluginIpcProtocol.WorkerSwitch, PluginIpcProtocol.PipeNameArg, badPipe];
            Assert.False(IsolatedPluginWorkerHost.TryParsePipeArgument(badArgs, out _, out string? badErr));
            Assert.Contains("Invalid", badErr, StringComparison.OrdinalIgnoreCase);
            Assert.True(IsolatedPluginWorkerHost.TryRunFromArgs(badArgs, out int badExitCode));
            Assert.Equal(IsolatedPluginWorkerHost.ExitCodeInvalidArguments, badExitCode);
        }

        // Valid ASCII pipe name succeeds parsing.
        string[] validArgs = [PluginIpcProtocol.WorkerSwitch, PluginIpcProtocol.PipeNameArg, "valid_pipe-1.0"];
        Assert.True(IsolatedPluginWorkerHost.TryParsePipeArgument(validArgs, out string? parsedPipe, out string? validErr));
        Assert.Null(validErr);
        Assert.Equal("valid_pipe-1.0", parsedPipe);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(PluginExecutionPolicy.MinIpcFrameBytes - 1)]
    [InlineData(PluginIpcProtocol.MaxFrameBytes + 1)]
    public async Task Channel_factories_fail_fast_on_invalid_max_frame_bytes(int invalidMaxFrameBytes)
    {
        string pipeName = PluginIpcChannel.CreateUniquePipeName("test-frame-cap");
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PluginIpcChannel.CreateServer(pipeName, invalidMaxFrameBytes));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            PluginIpcChannel.ConnectClientAsync(pipeName, TimeSpan.FromSeconds(1), Token, invalidMaxFrameBytes));

        using var ms = new MemoryStream();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PluginIpcChannel.FromStream(ms, maxFrameBytes: invalidMaxFrameBytes));
    }

    [Fact(Timeout = 15_000)]
    public async Task Worker_returns_invalid_data_response_when_execute_command_registration_id_is_null_or_blank()
    {
        string pipeName = PluginIpcChannel.CreateUniquePipeName("test-null-regid");
        await using var server = PluginIpcChannel.CreateServer(pipeName);

        var workerTask = IsolatedPluginWorkerHost.RunNamedPipeAsync(
            pipeName,
            expectedAuthToken: "null-regid-token",
            expectedEnvDigest: null,
            Token);

        await server.WaitForConnectionAsync(TimeSpan.FromSeconds(5), Token);
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.HelloRequest,
                "h1",
                new HelloRequestPayload("null-regid-token", Environment.ProcessId)),
            Token);

        var helloReply = await server.ReceiveAsync(Token);
        Assert.NotNull(helloReply);
        Assert.True(PluginIpcProtocol.DeserializePayload<HelloResponsePayload>(helloReply!).Accepted);

        // 1. Null RegistrationId must return InvalidDataException response promptly instead of hanging.
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.ExecuteCommandRequest,
                "cmd-null",
                new ExecuteCommandRequestPayload(null!, "en", WorkspaceSelectionDto.FromSummary(WorkspaceSelectionSummary.Empty))),
            Token);

        var nullReply = await server.ReceiveAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.NotNull(nullReply);
        Assert.Equal(PluginIpcMessageKind.ExecuteCommandResponse, nullReply!.Kind);
        Assert.Equal("cmd-null", nullReply.RequestId);
        var nullResp = PluginIpcProtocol.DeserializePayload<ExecuteCommandResponsePayload>(nullReply);
        Assert.False(nullResp.Succeeded);
        Assert.Equal(nameof(InvalidDataException), nullResp.ErrorType);
        Assert.Contains("registrationId", nullResp.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 2. Whitespace RegistrationId must likewise return InvalidDataException response promptly.
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(
                PluginIpcMessageKind.ExecuteCommandRequest,
                "cmd-blank",
                new ExecuteCommandRequestPayload("   ", "en", WorkspaceSelectionDto.FromSummary(WorkspaceSelectionSummary.Empty))),
            Token);

        var blankReply = await server.ReceiveAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.NotNull(blankReply);
        Assert.Equal("cmd-blank", blankReply!.RequestId);
        var blankResp = PluginIpcProtocol.DeserializePayload<ExecuteCommandResponsePayload>(blankReply);
        Assert.False(blankResp.Succeeded);
        Assert.Equal(nameof(InvalidDataException), blankResp.ErrorType);

        // Clean shutdown still returns ExitCodeSuccess (0).
        await server.SendAsync(
            PluginIpcProtocol.CreateEnvelope(PluginIpcMessageKind.ShutdownRequest, "q1", new ShutdownRequestPayload("done")),
            Token);
        _ = await server.ReceiveAsync(Token);
        Assert.Equal(IsolatedPluginWorkerHost.ExitCodeSuccess, await workerTask.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    [Fact(Timeout = 15_000)]
    public void LaunchSpec_requires_explicit_host_name_and_uses_yukiori_dotnet_env_var()
    {
        Assert.Equal("YUKIORI_DOTNET_EXE", IsolatedPluginWorkerLaunchSpec.DotnetExecutableEnvVar);

        var forAppDir = typeof(IsolatedPluginWorkerLaunchSpec).GetMethod(
            nameof(IsolatedPluginWorkerLaunchSpec.ForAppDirectory),
            BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(forAppDir);
        var parameters = forAppDir!.GetParameters();
        Assert.Equal("appBaseName", parameters[1].Name);
        Assert.False(parameters[1].HasDefaultValue);

        string tempRoot = Path.Combine(Path.GetTempPath(), "yukiori-launch-spec-" + Guid.NewGuid().ToString("N"));
        string envDotnetDir = Path.Combine(tempRoot, "env-dotnet");
        string rootDotnetDir = Path.Combine(tempRoot, "root-dotnet");
        string legacyDotnetDir = Path.Combine(tempRoot, "legacy-dotnet");
        Directory.CreateDirectory(envDotnetDir);
        Directory.CreateDirectory(rootDotnetDir);
        Directory.CreateDirectory(legacyDotnetDir);
        try
        {
            string exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
            string dllPath = Path.Combine(tempRoot, "CustomHost.dll");
            string explicitDotnet = Path.Combine(tempRoot, exeName);
            string envDotnet = Path.Combine(envDotnetDir, exeName);
            string rootDotnet = Path.Combine(rootDotnetDir, exeName);
            string legacyDotnet = Path.Combine(legacyDotnetDir, exeName);
            File.WriteAllText(dllPath, string.Empty);
            File.WriteAllText(explicitDotnet, string.Empty);
            File.WriteAllText(envDotnet, string.Empty);
            File.WriteAllText(rootDotnet, string.Empty);
            File.WriteAllText(legacyDotnet, string.Empty);

            // 1. Explicit dotnetExecutable overrides all environment variables without mutating process env.
            var explicitSpec = IsolatedPluginWorkerLaunchSpec.ForAppDirectory(
                tempRoot,
                "CustomHost",
                explicitDotnet,
                name => name switch
                {
                    IsolatedPluginWorkerLaunchSpec.DotnetExecutableEnvVar => envDotnet,
                    "DOTNET_ROOT" => rootDotnetDir,
                    "MDA_DOTNET_EXE" => legacyDotnet,
                    _ => null
                });
            Assert.Equal(Path.GetFullPath(explicitDotnet), explicitSpec.FileName);
            Assert.Equal(["exec", Path.GetFullPath(dllPath)], explicitSpec.BaseArguments);
            Assert.Equal(Path.GetFullPath(tempRoot), explicitSpec.WorkingDirectory);

            // 2. YUKIORI_DOTNET_EXE takes precedence over DOTNET_ROOT and legacy MDA_DOTNET_EXE.
            var yukioriEnvSpec = IsolatedPluginWorkerLaunchSpec.ForAppDirectory(
                tempRoot,
                "CustomHost",
                dotnetExecutable: null,
                name => name switch
                {
                    IsolatedPluginWorkerLaunchSpec.DotnetExecutableEnvVar => envDotnet,
                    "DOTNET_ROOT" => rootDotnetDir,
                    "MDA_DOTNET_EXE" => legacyDotnet,
                    _ => null
                });
            Assert.Equal(Path.GetFullPath(envDotnet), yukioriEnvSpec.FileName);
            Assert.Equal(["exec", Path.GetFullPath(dllPath)], yukioriEnvSpec.BaseArguments);

            // 3. When YUKIORI_DOTNET_EXE is unset, DOTNET_ROOT fallback is selected (still ignoring MDA_DOTNET_EXE).
            var dotnetRootSpec = IsolatedPluginWorkerLaunchSpec.ForAppDirectory(
                tempRoot,
                "CustomHost",
                dotnetExecutable: null,
                name => name switch
                {
                    "DOTNET_ROOT" => rootDotnetDir,
                    "MDA_DOTNET_EXE" => legacyDotnet,
                    _ => null
                });
            Assert.Equal(Path.GetFullPath(rootDotnet), dotnetRootSpec.FileName);
            Assert.Equal(["exec", Path.GetFullPath(dllPath)], dotnetRootSpec.BaseArguments);

            // 4. Legacy MDA_DOTNET_EXE alone is ignored and never selected as the worker host runtime.
            var legacyOnlySpec = IsolatedPluginWorkerLaunchSpec.ForAppDirectory(
                tempRoot,
                "CustomHost",
                dotnetExecutable: null,
                name => string.Equals(name, "MDA_DOTNET_EXE", StringComparison.Ordinal) ? legacyDotnet : null);
            Assert.NotEqual(Path.GetFullPath(legacyDotnet), legacyOnlySpec.FileName);
            Assert.Equal(["exec", Path.GetFullPath(dllPath)], legacyOnlySpec.BaseArguments);

            Assert.Throws<ArgumentException>(() => IsolatedPluginWorkerLaunchSpec.ForAppDirectory(tempRoot, "   "));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); }
            catch { }
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task Manager_and_supervisor_produce_identical_discovery_dedup_and_dependency_diagnostics()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "yukiori-catalog-parity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            string fixtureSource = Path.Combine(AppContext.BaseDirectory, "PluginFixtures", "Yukiori.PluginFixture.dll");
            Assert.True(File.Exists(fixtureSource), "The compiled plugin fixture assembly is missing.");

            void WritePluginDir(
                string parent,
                string folder,
                string id,
                string version,
                string dependenciesJson = "[]",
                int apiVersion = PluginHostInfo.CurrentApiVersion,
                string minimumHostVersion = "1.0.0")
            {
                string dir = Path.Combine(parent, folder);
                Directory.CreateDirectory(dir);
                File.Copy(fixtureSource, Path.Combine(dir, "Yukiori.PluginFixture.dll"));
                string manifest = $$"""
                {
                  "schemaVersion": 1,
                  "id": "{{id}}",
                  "name": "{{id}}",
                  "version": "{{version}}",
                  "apiVersion": {{apiVersion}},
                  "minimumHostVersion": "{{minimumHostVersion}}",
                  "entryAssembly": "Yukiori.PluginFixture.dll",
                  "entryType": "Yukiori.PluginFixture.CommandPlugin",
                  "capabilities": ["{{PluginCapabilities.EditorCommands}}"],
                  "dependencies": {{dependenciesJson}}
                }
                """;
                File.WriteAllText(Path.Combine(dir, PluginManifest.FileName), manifest, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            WritePluginDir(tempRoot, "01-base", "demo.base", "1.0.0");
            WritePluginDir(tempRoot, "02-dup-a", "demo.dup", "1.0.0");
            WritePluginDir(tempRoot, "03-dup-b", "demo.dup", "1.1.0");
            WritePluginDir(tempRoot, "04-bad-range", "demo.badrange", "1.0.0", """[{"id":"demo.base","minimumVersion":"2.0.0"}]""");
            WritePluginDir(tempRoot, "05-cycle-a", "demo.cycle.a", "1.0.0", """[{"id":"demo.cycle.b","minimumVersion":"1.0.0"}]""");
            WritePluginDir(tempRoot, "06-cycle-b", "demo.cycle.b", "1.0.0", """[{"id":"demo.cycle.a","minimumVersion":"1.0.0"}]""");
            WritePluginDir(tempRoot, "07-missing-dep", "demo.missing", "1.0.0", """[{"id":"demo.absent","minimumVersion":"1.0.0"}]""");
            WritePluginDir(tempRoot, "08-bad-api", "demo.badapi", "1.0.0", "[]", apiVersion: PluginHostInfo.CurrentApiVersion + 1);
            WritePluginDir(tempRoot, "09-bad-max", "demo.badmax", "1.0.0", """[{"id":"demo.base","minimumVersion":"0.5.0","maximumVersion":"0.9.9"}]""");
            WritePluginDir(tempRoot, "10-bad-host", "demo.badhost", "1.0.0", "[]", minimumHostVersion: "9.0.0");

            var host = new PluginHostInfo(new Version(1, 0, 0), PluginHostInfo.CurrentApiVersion, "en");
            await using var manager = new PluginManager(
                host,
                [new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand))]);
            await using var supervisor = new IsolatedPluginSupervisor(
                host,
                new IsolatedPluginWorkerLaunchSpec("unused-worker", []),
                PluginExecutionPolicy.OutOfProcessDefault);

            static void AssertCatalogGroundTruthAndParity(IReadOnlyList<PluginInfo> leftList, IReadOnlyList<PluginInfo> rightList)
            {
                Assert.Equal(10, leftList.Count);
                Assert.Equal(10, rightList.Count);

                for (int i = 0; i < leftList.Count; i++)
                {
                    var left = leftList[i];
                    var right = rightList[i];
                    Assert.Equal(left.Directory, right.Directory);
                    Assert.Equal(left.Id, right.Id);
                    Assert.Equal(left.Version, right.Version);
                    Assert.Equal(left.State, right.State);
                    Assert.Equal(left.Diagnostic, right.Diagnostic);
                }

                var byFolder = leftList.ToDictionary(p => Path.GetFileName(p.Directory), StringComparer.Ordinal);

                var basePlugin = byFolder["01-base"];
                Assert.Equal("demo.base", basePlugin.Id);
                Assert.Equal(PluginState.Disabled, basePlugin.State);
                Assert.Null(basePlugin.Diagnostic);

                foreach (string dupFolder in new[] { "02-dup-a", "03-dup-b" })
                {
                    var dup = byFolder[dupFolder];
                    Assert.Equal("demo.dup", dup.Id);
                    Assert.Equal(PluginState.Incompatible, dup.State);
                    Assert.Contains("Duplicate plugin id 'demo.dup'", dup.Diagnostic, StringComparison.Ordinal);
                }

                var badRange = byFolder["04-bad-range"];
                Assert.Equal("demo.badrange", badRange.Id);
                Assert.Equal(PluginState.Incompatible, badRange.State);
                Assert.Contains("demo.base", badRange.Diagnostic, StringComparison.Ordinal);
                Assert.Contains("outside the range", badRange.Diagnostic, StringComparison.Ordinal);

                foreach (string cycleFolder in new[] { "05-cycle-a", "06-cycle-b" })
                {
                    var cycle = byFolder[cycleFolder];
                    Assert.Equal(PluginState.Incompatible, cycle.State);
                    Assert.Contains("cycle", cycle.Diagnostic, StringComparison.OrdinalIgnoreCase);
                }

                var missingDep = byFolder["07-missing-dep"];
                Assert.Equal("demo.missing", missingDep.Id);
                Assert.Equal(PluginState.Incompatible, missingDep.State);
                Assert.Contains("demo.absent", missingDep.Diagnostic, StringComparison.Ordinal);
                Assert.Contains("missing", missingDep.Diagnostic, StringComparison.OrdinalIgnoreCase);

                var badApi = byFolder["08-bad-api"];
                Assert.StartsWith("invalid:", badApi.Id, StringComparison.Ordinal);
                Assert.Equal(PluginState.Incompatible, badApi.State);
                Assert.Contains("Unsupported plugin apiVersion", badApi.Diagnostic, StringComparison.Ordinal);

                var badMax = byFolder["09-bad-max"];
                Assert.Equal("demo.badmax", badMax.Id);
                Assert.Equal(PluginState.Incompatible, badMax.State);
                Assert.Contains("demo.base", badMax.Diagnostic, StringComparison.Ordinal);
                Assert.Contains("outside the range", badMax.Diagnostic, StringComparison.Ordinal);

                var badHost = byFolder["10-bad-host"];
                Assert.Equal("demo.badhost", badHost.Id);
                Assert.Equal(PluginState.Incompatible, badHost.State);
                Assert.Contains("requires host version 9.0.0", badHost.Diagnostic, StringComparison.Ordinal);
            }

            var managerRefresh = await manager.RefreshAsync([tempRoot], Token);
            var supervisorRefresh = await supervisor.RefreshAsync([tempRoot], Token);
            Assert.True(managerRefresh.Succeeded, managerRefresh.Diagnostic);
            Assert.True(supervisorRefresh.Succeeded, supervisorRefresh.Diagnostic);
            AssertCatalogGroundTruthAndParity(manager.Plugins, supervisor.Plugins);

            // Verify preserveActive: true retains identical catalog state on both manager and supervisor,
            // and verify shared discovery preserves unchanged active entries while rejecting active tampering.
            var managerPreserve = await manager.RefreshAsync([tempRoot], preserveActive: true, Token);
            var supervisorPreserve = await supervisor.RefreshAsync([tempRoot], preserveActive: true, Token);
            Assert.True(managerPreserve.Succeeded, managerPreserve.Diagnostic);
            Assert.True(supervisorPreserve.Succeeded, supervisorPreserve.Diagnostic);
            AssertCatalogGroundTruthAndParity(manager.Plugins, supervisor.Plugins);

            string baseDir = Path.Combine(tempRoot, "01-base");
            var baseManifest = await PluginManifest.ReadAsync(baseDir, Token);
            var activeEntry = new TestCatalogEntry(baseDir, baseManifest, isActive: true);
            activeEntry.State = PluginState.Active;

            var preserveOk = await PluginCatalogDiscovery.DiscoverAndValidateAsync(
                [tempRoot],
                preserveActive: true,
                [activeEntry],
                static (dir, manifest) => new TestCatalogEntry(dir, manifest, isActive: false),
                entry => PluginDependencyValidator.ValidateHostCompatibility(
                    entry,
                    host,
                    static cap => string.Equals(cap, PluginCapabilities.EditorCommands, StringComparison.Ordinal),
                    static cap => $"Unsupported plugin capability '{cap}'."),
                Token);
            Assert.True(preserveOk.Succeeded, preserveOk.Diagnostic);
            Assert.Same(activeEntry, preserveOk.ById!["demo.base"]);

            // Non-preserving refresh must fail when an active entry exists.
            var nonPreserveBlocked = await PluginCatalogDiscovery.DiscoverAndValidateAsync(
                [tempRoot],
                preserveActive: false,
                [activeEntry],
                static (dir, manifest) => new TestCatalogEntry(dir, manifest, isActive: false),
                static _ => { },
                Token);
            Assert.False(nonPreserveBlocked.Succeeded);
            Assert.Contains("Disable all active plugins", nonPreserveBlocked.Diagnostic, StringComparison.Ordinal);

            // Preserving refresh must reject when an active plugin's package digest changes on disk.
            File.WriteAllText(Path.Combine(baseDir, "tamper.txt"), "changed", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var preserveTampered = await PluginCatalogDiscovery.DiscoverAndValidateAsync(
                [tempRoot],
                preserveActive: true,
                [activeEntry],
                static (dir, manifest) => new TestCatalogEntry(dir, manifest, isActive: false),
                static _ => { },
                Token);
            Assert.False(preserveTampered.Succeeded);
            Assert.Contains("demo.base", preserveTampered.Diagnostic, StringComparison.Ordinal);
            Assert.Contains("changed", preserveTampered.Diagnostic, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); }
            catch { }
        }
    }

    private sealed class TestCatalogEntry(string directory, PluginManifest? manifest, bool isActive)
        : PluginCatalogEntry(directory, manifest)
    {
        internal override bool HasActiveRuntime => isActive;
    }

    private sealed class SingleByteReadStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            inner.Read(buffer, offset, Math.Min(count, 1));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer.Length > 1 ? buffer[..1] : buffer, cancellationToken);
    }
}
