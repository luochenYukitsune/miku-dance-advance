// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Windows.Input;
using Mda.App;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class AsyncCommandExceptionSafetyTests
{
    private const BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;

    [Theory]
    [InlineData(typeof(EditorAnimationViewModel), "AnimationCommand")]
    [InlineData(typeof(EditorSceneInspectorViewModel), "SceneCommand")]
    public async Task FaultedAsyncAndSyncActionsAreCaughtAndReportedWithoutEscaping(
        Type viewModelType, string commandTypeName)
    {
        var reported = new ConcurrentQueue<Exception>();
        var asyncCommand = CreateNestedCommand(
            viewModelType,
            commandTypeName,
            async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("async boom");
            },
            () => true,
            reported.Enqueue);

        var asyncUnhandled = await ExecuteAndWaitAsync(asyncCommand);
        Assert.Empty(asyncUnhandled);
        var asyncError = Assert.Single(reported);
        Assert.IsType<InvalidOperationException>(asyncError);
        Assert.Equal("async boom", asyncError.Message);

        reported.Clear();
        var syncCommand = CreateNestedCommand(
            viewModelType,
            commandTypeName,
            () => throw new InvalidOperationException("sync boom"),
            () => true,
            reported.Enqueue);

        var syncUnhandled = await ExecuteAndWaitAsync(syncCommand);
        Assert.Empty(syncUnhandled);
        var syncError = Assert.Single(reported);
        Assert.IsType<InvalidOperationException>(syncError);
        Assert.Equal("sync boom", syncError.Message);
    }

    [Theory]
    [InlineData(typeof(EditorAnimationViewModel), "AnimationCommand")]
    [InlineData(typeof(EditorSceneInspectorViewModel), "SceneCommand")]
    public async Task OperationCanceledAndTaskCanceledAreIgnoredWithoutReportingErrors(
        Type viewModelType, string commandTypeName)
    {
        var reported = new ConcurrentQueue<Exception>();

        var canceledAsync = CreateNestedCommand(
            viewModelType,
            commandTypeName,
            async () =>
            {
                await Task.Yield();
                throw new OperationCanceledException();
            },
            () => true,
            reported.Enqueue);
        Assert.Empty(await ExecuteAndWaitAsync(canceledAsync));
        Assert.Empty(reported);

        var taskCanceled = CreateNestedCommand(
            viewModelType,
            commandTypeName,
            async () =>
            {
                await Task.Yield();
                throw new TaskCanceledException();
            },
            () => true,
            reported.Enqueue);
        Assert.Empty(await ExecuteAndWaitAsync(taskCanceled));
        Assert.Empty(reported);

        var canceledSync = CreateNestedCommand(
            viewModelType,
            commandTypeName,
            () => throw new OperationCanceledException(),
            () => true,
            reported.Enqueue);
        Assert.Empty(await ExecuteAndWaitAsync(canceledSync));
        Assert.Empty(reported);
    }

    [Theory]
    [InlineData(typeof(EditorAnimationViewModel), "AnimationCommand")]
    [InlineData(typeof(EditorSceneInspectorViewModel), "SceneCommand")]
    public async Task NormalSucceedingActionsExecuteToCompletionAndRespectCanExecute(
        Type viewModelType, string commandTypeName)
    {
        var reported = new ConcurrentQueue<Exception>();
        int executions = 0;

        var disabled = CreateNestedCommand(
            viewModelType,
            commandTypeName,
            () =>
            {
                executions++;
                return Task.CompletedTask;
            },
            () => false,
            reported.Enqueue);
        Assert.False(disabled.CanExecute(null));
        Assert.Empty(await ExecuteAndWaitAsync(disabled));
        Assert.Equal(0, executions);
        Assert.Empty(reported);

        var enabled = CreateNestedCommand(
            viewModelType,
            commandTypeName,
            async () =>
            {
                await Task.Yield();
                Interlocked.Increment(ref executions);
            },
            () => true,
            reported.Enqueue);
        Assert.True(enabled.CanExecute(null));
        Assert.Empty(await ExecuteAndWaitAsync(enabled));
        Assert.Equal(1, executions);
        Assert.Empty(reported);
    }

    [Theory]
    [InlineData(typeof(EditorAnimationViewModel), "AnimationCommand")]
    [InlineData(typeof(EditorSceneInspectorViewModel), "SceneCommand")]
    public async Task ThrowingErrorHandlerDoesNotEscapeAsyncVoidExecute(
        Type viewModelType, string commandTypeName)
    {
        bool handlerInvoked = false;
        var command = CreateNestedCommand(
            viewModelType,
            commandTypeName,
            async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("action boom");
            },
            () => true,
            _ =>
            {
                handlerInvoked = true;
                throw new InvalidOperationException("handler boom");
            });

        var unhandled = await ExecuteAndWaitAsync(command);
        Assert.True(handlerInvoked);
        Assert.Empty(unhandled);
    }

    [Fact]
    public async Task ViewModelCommandsReportFailuresSafelyAndCommitNormalActions()
    {
        var anim = new EditorAnimationViewModel();
        var animStatuses = new List<string>();
        anim.ReportStatus = animStatuses.Add;

        var model = CreateMinimalModel();
        var actorId = Guid.NewGuid();
        anim.SetActor(actorId, model, new VmdMotion());
        anim.SelectBone(0);
        anim.PositionX = 1m;

        VmdMotion? committedAnim = null;
        anim.CommitMotion = (_, motion) => committedAnim = motion;
        Assert.True(anim.RegisterKeyframeCommand.CanExecute(null));
        Assert.Empty(await ExecuteAndWaitAsync(anim.RegisterKeyframeCommand));
        Assert.NotNull(committedAnim);
        Assert.Single(committedAnim.BoneKeyframes);

        anim.CurrentFrame = 1;
        anim.PositionX = 2m;
        anim.CommitMotion = (_, _) => throw new InvalidOperationException("anim commit boom");
        Assert.Empty(await ExecuteAndWaitAsync(anim.RegisterKeyframeCommand));
        Assert.Contains("anim commit boom", anim.Status);
        Assert.NotEmpty(animStatuses);

        var animReportMethod = typeof(EditorAnimationViewModel).GetMethod("ReportCommandFailure", NonPublicInstance)!;
        var animCommand = CreateNestedCommand(
            typeof(EditorAnimationViewModel),
            "AnimationCommand",
            async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("anim command boom");
            },
            () => true,
            error => animReportMethod.Invoke(anim, [error]));
        Assert.Empty(await ExecuteAndWaitAsync(animCommand));
        Assert.Contains("anim command boom", anim.Status);

        var scene = new EditorSceneInspectorViewModel();
        var sceneStatuses = new List<string>();
        scene.ReportStatus = sceneStatuses.Add;

        VmdMotion? committedScene = null;
        scene.CommitSceneMotion = motion => committedScene = motion;
        Assert.True(scene.RegisterCameraKeyframeCommand.CanExecute(null));
        Assert.Empty(await ExecuteAndWaitAsync(scene.RegisterCameraKeyframeCommand));
        Assert.NotNull(committedScene);
        Assert.Single(committedScene.CameraKeyframes);

        Assert.True(scene.RegisterLightKeyframeCommand.CanExecute(null));
        Assert.Empty(await ExecuteAndWaitAsync(scene.RegisterLightKeyframeCommand));
        Assert.Single(committedScene.LightKeyframes);

        scene.CurrentFrame = 1;
        scene.CommitSceneMotion = _ => throw new InvalidOperationException("scene commit boom");
        Assert.Empty(await ExecuteAndWaitAsync(scene.RegisterCameraKeyframeCommand));
        Assert.Contains("scene commit boom", scene.Status);
        Assert.NotEmpty(sceneStatuses);

        var sceneReportMethod = typeof(EditorSceneInspectorViewModel).GetMethod("ReportCommandFailure", NonPublicInstance)!;
        var sceneCommand = CreateNestedCommand(
            typeof(EditorSceneInspectorViewModel),
            "SceneCommand",
            async () =>
            {
                await Task.Yield();
                throw new InvalidOperationException("scene command boom");
            },
            () => true,
            error => sceneReportMethod.Invoke(scene, [error]));
        Assert.Empty(await ExecuteAndWaitAsync(sceneCommand));
        Assert.Contains("scene command boom", scene.Status);
    }

    private static ICommand CreateNestedCommand(
        Type viewModelType,
        string nestedTypeName,
        Func<Task> action,
        Func<bool> canExecute,
        Action<Exception>? onError)
    {
        var commandType = viewModelType.GetNestedType(nestedTypeName, BindingFlags.NonPublic);
        Assert.NotNull(commandType);
        var instance = Activator.CreateInstance(
            commandType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [action, canExecute, onError],
            culture: null);
        return Assert.IsAssignableFrom<ICommand>(instance);
    }

    private static async Task<IReadOnlyList<Exception>> ExecuteAndWaitAsync(ICommand command, object? parameter = null)
    {
        var context = new TrackingSynchronizationContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(context);
        try
        {
            command.Execute(parameter);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            context.OperationCompleted();
        }

        await context.Completed.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        return context.UnhandledExceptions.ToArray();
    }

    private static PmxModel CreateMinimalModel() => new()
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
        Name = "TestModel",
        EnglishName = "",
        Comment = "",
        EnglishComment = "",
        Vertices = [],
        Faces = [],
        Textures = [],
        Materials = [],
        RigidBodies = [],
        Joints = [],
        SoftBodies = [],
        Bones =
        [
            new PmxBone
            {
                Name = "Root",
                EnglishName = "",
                Position = Vector3.Zero,
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
            }
        ],
        Morphs =
        [
            new PmxMorph
            {
                Name = "Smile",
                EnglishName = "",
                Type = PmxMorphType.Position,
                ControlPanel = 0
            }
        ],
        DisplayFrames = []
    };

    private sealed class TrackingSynchronizationContext : SynchronizationContext
    {
        private int pendingOperations = 1;
        private readonly TaskCompletionSource completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ConcurrentQueue<Exception> UnhandledExceptions { get; } = new();
        public Task Completed => completed.Task;

        public override void OperationStarted() => Interlocked.Increment(ref pendingOperations);

        public override void OperationCompleted()
        {
            if (Interlocked.Decrement(ref pendingOperations) == 0)
                completed.TrySetResult();
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            OperationStarted();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    d(state);
                }
                catch (Exception ex)
                {
                    UnhandledExceptions.Enqueue(ex);
                }
                finally
                {
                    SetSynchronizationContext(previous);
                    OperationCompleted();
                }
            });
        }
    }
}
