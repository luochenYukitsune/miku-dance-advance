// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class ExportStatusIntegrationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly TimeSpan DispatchWaitTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ExportStageTimeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancel")]
    public async Task ProductionWindowRetainsEveryOutcomeAfterCleanupAndRestoresLivePreview(string outcome)
    {
        var engine = new TestEngine(outcome);
        var cleanup = new FixtureCleanup();
        await RunHeadlessAsync(() => CheckWindowAsync(outcome, engine, cleanup),
            engine.Renderer.Release, cleanup, Token);
    }

    [Fact]
    public async Task CancelledDispatchWaitKeepsSessionAliveThroughRendererDisposal()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var engine = new TestEngine("cancel");
        var renderer = engine.Renderer;
        bool returned = false;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunHeadlessAsync(async () =>
            {
                var camera = new PmmCameraPose(new(0, 10, 0), Vector3.Zero, -45, 30, true).CreateCamera();
                using var shell = new EditorShellViewModel(camera, null, engine);
                await using var lease = await shell.Workspace.RenderCleanup.EnterExportAsync(Token);
                var disposal = renderer.DisposeAsync();
                stop.Cancel();
                await disposal;
                Dispatcher.UIThread.VerifyAccess();
                returned = true;
            }, renderer.Release, new FixtureCleanup(), stop.Token));

        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.True(returned);
        Assert.True(renderer.ReleaseCapture.Task.IsCompletedSuccessfully);
        Assert.True(renderer.ReleaseDispose.Task.IsCompletedSuccessfully);
        Assert.Equal(1, renderer.Disposals);
        Assert.Empty(Assert.IsType<List<Exception>>(error.Data["FixtureCleanupErrors"]));
    }

    [Fact]
    public async Task PreCancelledDispatchNeverRunsTheBody()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        bool invoked = false;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RunHeadlessAsync(() => { invoked = true; return Task.CompletedTask; },
                () => invoked = true, new FixtureCleanup(), stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.False(invoked);
    }

    [Fact]
    public async Task CleanupPreservesFirstThrowSiteAndOrderedSecondaryFailures()
    {
        var cleanup = new FixtureCleanup();
        var original = new InvalidOperationException();
        var late = new IOException();
        var close = new IOException();
        static void Fail(Exception error) => throw error;
        try { Fail(original); }
        catch (Exception error) { cleanup.Record("body", error); }
        string? originalStack = original.StackTrace;
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            cleanup.FinishAsync(Task.FromException(late), () => throw close));
        Assert.Same(original, thrown);
        Assert.Contains(originalStack!, thrown.StackTrace!);
        Assert.Equal([late, close], Assert.IsType<List<Exception>>(thrown.Data["FixtureCleanupErrors"]));

        var only = new FixtureCleanup();
        Assert.Same(close, await Assert.ThrowsAsync<IOException>(() =>
            only.FinishAsync(Task.CompletedTask, () => throw close)));
    }

    private static async Task RunHeadlessAsync(Func<Task> body, Action release, FixtureCleanup cleanup,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
        Task? dispatch = null;
        Task? wait = null;
        try
        {
            // Only cancel the observer. Dispatch owns the UI callback until it has actually returned.
            dispatch = session.Dispatch(async () =>
            {
                token.ThrowIfCancellationRequested();
                await body();
                return true;
            }, CancellationToken.None);
            wait = dispatch.WaitAsync(DispatchWaitTimeout, token);
            await wait;
        }
        catch (Exception error)
        {
            cleanup.Record($"dispatch wait {wait?.Status}, dispatch {dispatch?.Status}", error);
            cleanup.Attempt("release renderer", release);
        }
        await cleanup.FinishAsync(dispatch, () => Task.Run(session.Dispose, CancellationToken.None));
    }

    private static async Task CheckWindowAsync(string outcome, TestEngine engine, FixtureCleanup cleanup)
    {
        string directory = Path.Combine(Path.GetTempPath(), "mda-export-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        EditorShellViewModel? shell = null;
        EditorWindow? window = null;
        ExportRenderStatusWindow? statusWindow = null;
        Task? export = null;
        Task? wait = null;
        string phase = "setup";
        try
        {
            var camera = new PmmCameraPose(new(0, 10, 0), Vector3.Zero, -45, 30, true).CreateCamera();
            shell = new EditorShellViewModel(camera, null, engine);
            var model = MorphApplicationTests.Model([]);
            string modelPath = Path.Combine(directory, "fixture.pmx");
            var id = shell.Workspace.AddModel(modelPath, EditorProjectWorkspace.CreateModelAsset(model, modelPath, Token), ModelRole.Prop);
            shell.Workspace.CommitMotion(id, new VmdMotion
            {
                ModelName = model.Name,
                BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = 6, Translation = new(6, 0, 0) }]
            });
            shell.RefreshWorkspace();
            shell.Workspace.Session!.Seek(2, Token);
            var live = shell.Workspace.Session;
            var pose = live.Frame;
            var power = new RecordingPowerPlatform();
            window = new EditorWindow(false) { ExportDiagnosticLogRoot = Path.Combine(directory, "diagnostics"), ExportPowerPlatform = power };
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsVisible = false;
            window.DataContext = shell;
            window.Show();
            // Flush initial headless layout and Skia rendering before timing export stages.
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            string output = Path.Combine(directory, "result.png");
            var quality = new ViewQualityOptions();
            var request = new ExportRequest(new OfflineFramePlan(4, 3, new(30), 3, 3), quality);
            var preset = new ViewOutputPresetDefinition("test.export-status", "Export status", new(4, 3), new(4, 3, new(30), quality));
            var draft = new OutputSettingsDraft(preset, request, OutputMediaKind.PngImage, output, false, Vector4.One, null);
            export = (Task)typeof(EditorWindow).GetMethod("RunExportWithStatusAsync", Instance)!.Invoke(window, [shell, draft])!;
            statusWindow = Assert.Single(window.OwnedWindows.OfType<ExportRenderStatusWindow>());
            phase = "capture";
            wait = WaitStageAsync(engine.Renderer.Entered.Task, phase, statusWindow, Token);
            await wait;
            phase = "capture assertions";
            Assert.True(shell.IsBusy);
            Assert.True(viewport.IsSuspended);
            Assert.True(power.IsExportPolicyActive);
            Assert.False(shell.IsPlaying);
            Assert.False(shell.CanEditWorkspace);
            Assert.Same(live, shell.Workspace.Session);
            Assert.Same(pose, live.Frame);
            Assert.Equal(2, live.CurrentFrame);
            if (outcome == "cancel")
            {
                statusWindow.Close(); // This must request cancellation, not detach a running task.
                Assert.True(statusWindow.IsVisible);
                Assert.True(statusWindow.ViewModel.IsCancellationRequested);
            }
            else engine.Renderer.ReleaseCapture.TrySetResult();
            phase = "renderer disposal";
            wait = WaitStageAsync(engine.Renderer.DisposeEntered.Task, phase, statusWindow, Token);
            await wait;
            phase = "renderer disposal assertions";
            Assert.True(statusWindow.ViewModel.IsRunning);
            Assert.False(statusWindow.ViewModel.CanClose);
            Assert.False(export.IsCompleted);
            bool heartbeat = false;
            await Dispatcher.UIThread.InvokeAsync(() => heartbeat = true, DispatcherPriority.Background);
            Assert.True(heartbeat);
            engine.Renderer.ReleaseDispose.TrySetResult();
            phase = "export";
            wait = WaitStageAsync(export, phase, statusWindow, Token);
            await wait;
            phase = "export assertions";
            Assert.True(statusWindow.IsVisible);
            Assert.True(statusWindow.ViewModel.CanClose);
            Assert.False(statusWindow.ViewModel.IsRunning);
            Assert.Equal(outcome switch
            {
                "success" => ExportTaskState.Completed,
                "cancel" => ExportTaskState.Cancelled,
                _ => ExportTaskState.Failed
            }, statusWindow.ViewModel.State);
            Assert.Equal(outcome == "success", File.Exists(output));
            Assert.Equal(outcome == "failure", statusWindow.ViewModel.HasError);
            Assert.True(statusWindow.ViewModel.HasDiagnostics);
            string summary = statusWindow.ViewModel.DiagnosticLogPath;
            Assert.True(File.Exists(summary));
            Assert.Equal(File.ReadAllText(summary), statusWindow.ViewModel.CopyableDetails);
            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(summary)!, "final.json")));
            Assert.Equal(statusWindow.ViewModel.State.ToString(), report.RootElement.GetProperty("state").GetString());
            var metadata = report.RootElement.GetProperty("metadata");
            Assert.Equal(engine.Id, metadata.GetProperty("rendererBackendId").GetString());
            Assert.Equal(2, metadata.GetProperty("projectSourceFrameAtStart").GetDouble());
            Assert.Equal(JsonValueKind.Null, metadata.GetProperty("device").ValueKind);
            Assert.Equal(120, metadata.GetProperty("plan").GetProperty("simulationTicksPerSecond").GetInt32());
            Assert.NotEmpty(File.ReadAllLines(Path.Combine(Path.GetDirectoryName(summary)!, "events.jsonl")));
            if (outcome == "failure")
            {
                Assert.Contains("Test capture failure", statusWindow.ViewModel.CopyableDetails);
                var failed = report.RootElement.GetProperty("failureContext");
                Assert.Equal(0, failed.GetProperty("outputIndex").GetInt64());
                Assert.Equal("3", failed.GetProperty("sampledSourceFrame").GetProperty("numerator").GetString());
                Assert.Equal("renderer.capture", report.RootElement.GetProperty("phase").GetString());
            }
            Assert.Equal(1, engine.Renderer.Disposals);
            Assert.False(power.IsExportPolicyActive);
            Assert.Equal((0u, 0u, EditorExportPowerScope.Continuous), (power.Control, power.State, power.ExecutionState));
            Assert.False(shell.IsBusy);
            Assert.False(viewport.IsSuspended);
            Assert.Same(live, shell.Workspace.Session);
            Assert.Same(pose, live.Frame);
            Assert.Equal(2, live.CurrentFrame);
            Assert.DoesNotContain(window.OwnedWindows, child => child != statusWindow && child.IsVisible);
            statusWindow.Close();
            Assert.False(statusWindow.IsVisible);
        }
        catch (Exception error)
        {
            string? stageText = statusWindow?.ViewModel.StageText
                ?? window?.OwnedWindows.OfType<ExportRenderStatusWindow>().SingleOrDefault()?.ViewModel.StageText;
            cleanup.Record($"{phase}, stage '{stageText}', wait {wait?.Status}, export {export?.Status}", error);
            if (window is not null && export is { IsCompleted: false })
                cleanup.Attempt("request cancellation", () =>
                    (statusWindow ?? window.OwnedWindows.OfType<ExportRenderStatusWindow>().SingleOrDefault())?.ViewModel.RequestCancellation());
        }
        finally
        {
            engine.Renderer.Release();
            // This continuation stays inside Dispatch, including when the outer wait has failed.
            await cleanup.ObserveAsync("export", export);
            if (window is not null)
            {
                cleanup.Attempt("children", () =>
                {
                    foreach (var child in window.OwnedWindows.ToArray())
                        cleanup.Attempt("close child", child.Close);
                });
                cleanup.Attempt("detach", () => window.DataContext = null);
                cleanup.Attempt("close window", window.Close);
                cleanup.Attempt("dispatcher", () => Dispatcher.UIThread.RunJobs());
            }
            if (shell is not null) cleanup.Attempt("shell", shell.Dispose);
            cleanup.Attempt("directory", () => DeleteFixtureDirectory(directory));
        }
    }

    private static async Task WaitStageAsync(
        Task task,
        string phase,
        ExportRenderStatusWindow statusWindow,
        CancellationToken token)
    {
        try
        {
            await task.WaitAsync(ExportStageTimeout, token);
        }
        catch (TimeoutException error)
        {
            string stageText = statusWindow.ViewModel.StageText;
            throw new TimeoutException(
                $"Timed out waiting for export phase '{phase}' after {ExportStageTimeout.TotalSeconds:0.#}s (StageText='{stageText}', State={statusWindow.ViewModel.State}).",
                error);
        }
    }

    private static void DeleteFixtureDirectory(string directory)
    {
        string target = Path.GetFullPath(directory);
        string temporary = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!target.StartsWith(temporary, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(target).StartsWith("mda-export-status-", StringComparison.Ordinal)
            || (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Unexpected export status fixture cleanup path.");
        Directory.Delete(target, recursive: true);
    }

    private sealed class TestEngine(string outcome) : IEditorRenderEngine, IEditorRenderBinding
    {
        public string Id => "test.export-status";
        public IEditorProjectPersistence Persistence => new EditorModernProjectPersistence(this);
        public IEditorRenderEngine Engine => this;
        public IEditorRenderBinding EmptyBinding => this;
        internal TestRenderer Renderer { get; } = new(outcome);
        public IEditorRenderBinding Bind(EditorProjectWorkspace workspace) => this;
        public ExportRequest PrepareExport(ExportRequest request) => request;
        public IViewRenderer CreateCapture(ViewRenderRequest request, Vector4 background) => Renderer;
        public IEditorViewportRenderer CreatePreview(nint window, ViewRenderRequest request)
            => throw new InvalidOperationException("The hidden fixture must not create preview GPU resources.");
    }

    private sealed class TestRenderer(string outcome) : IViewRenderer
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseCapture { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DisposeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseDispose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Release()
        {
            ReleaseCapture.TrySetResult();
            ReleaseDispose.TrySetResult();
        }

        internal int Disposals;
        public ViewRendererCapabilities Capabilities => new("test.export-status", 4096, 4096, true, false);
        public async ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await ReleaseCapture.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (outcome == "failure") throw new IOException("Test capture failure");
            byte[] pixels = new byte[checked(frame.Width * frame.Height * 4)];
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return new(frame.Width, frame.Height, frame.Width * 4, pixels);
        }
        public async ValueTask DisposeAsync()
        {
            Disposals++;
            DisposeEntered.TrySetResult();
            await ReleaseDispose.Task.ConfigureAwait(false);
        }
    }
}
