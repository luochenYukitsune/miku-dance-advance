// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;

namespace Mda.App;

/// <summary>Binds a plugin frame processor extension to optional per-run parameters.</summary>
internal sealed record ExportFrameProcessorBinding(
    IPluginExportFrameProcessor Processor,
    StyleMaterialBindingData? Parameters = null);

/// <summary>Bridges a plugin <see cref="IPluginExportFrameProcessor"/> to ViewOutput's neutral <see cref="IExportFrameProcessor"/>.</summary>
internal sealed class PluginExportFrameProcessorAdapter(
    ExportFrameProcessorBinding binding,
    IReadOnlyDictionary<Guid, WorkspaceModelRole>? modelRoles = null) : IExportFrameProcessor
{
    private readonly ExportFrameProcessorBinding binding = binding ?? throw new ArgumentNullException(nameof(binding));
    private readonly IReadOnlyDictionary<Guid, WorkspaceModelRole>? modelRoles = modelRoles is null
        ? null
        : new Dictionary<Guid, WorkspaceModelRole>(modelRoles);

    public int Order => binding.Processor.Order;

    public ValueTask ProcessFrameAsync(ExportFrameContext context, CancellationToken cancellationToken = default)
    {
        var procContext = BuildProcessorContext(context);
        return binding.Processor.ProcessFrameAsync(procContext, cancellationToken);
    }

    private ExportFrameProcessorContext BuildProcessorContext(ExportFrameContext context)
    {
        var frame = context.Frame;
        var camera = BuildCameraSnapshot(frame);
        var mainLight = frame.Light is { } light
            ? new LightSnapshot(light.Color, light.Direction)
            : new LightSnapshot(Vector3.One, new Vector3(-0.5f, -1f, -0.5f));
        var selfShadow = frame.SelfShadow is { } ss
            ? new SelfShadowSnapshot(ss.Mode, ss.Distance)
            : new SelfShadowSnapshot(0, 0f);
        var nativeLights = BuildNativeLights(frame.Scene.Lighting);
        var models = BuildModels(frame.ExportModelPoses);

        return new ExportFrameProcessorContext(
            context.FrameIndex,
            context.TotalFrames,
            context.Sample.PresentationTime.Numerator,
            context.Sample.PresentationTime.Denominator,
            context.Sample.SampledSourceFrame.Numerator,
            context.Sample.SampledSourceFrame.Denominator,
            context.Width,
            context.Height,
            context.RgbaPixels,
            camera,
            mainLight,
            selfShadow,
            nativeLights,
            models,
            context.OutputDirectory,
            binding.Parameters);
    }

    private static CameraSnapshot BuildCameraSnapshot(OfflineFrame frame)
    {
        if (frame.Camera is { } cam)
        {
            return new CameraSnapshot(
                cam.LookAt,
                cam.Angle,
                cam.Distance,
                cam.Fov,
                cam.Perspective,
                frame.CameraParentObjectId,
                frame.CameraParentBoneIndex ?? (cam.ParentModelIndex >= 0 ? cam.ParentBoneIndex : null),
                cam.IgnoreParentRotation,
                cam.ViewOffset);
        }

        if (frame.ResolvedCamera is { } resolved)
        {
            float distance = Vector3.Distance(resolved.Eye, resolved.Target);
            return new CameraSnapshot(
                resolved.Target,
                Vector3.Zero,
                distance,
                resolved.VerticalFovDegrees ?? 30f,
                resolved.VerticalFovDegrees.HasValue);
        }

        return new CameraSnapshot(new Vector3(0f, 10f, 0f), Vector3.Zero, -45f, 30f, true);
    }

    private static IReadOnlyList<NativeLightSnapshot> BuildNativeLights(SceneLightingSnapshot? lighting)
    {
        if (lighting is null || lighting.EffectiveLights.Count == 0)
            return Array.Empty<NativeLightSnapshot>();

        var result = new NativeLightSnapshot[lighting.EffectiveLights.Count];
        for (int i = 0; i < result.Length; i++)
        {
            var l = lighting.EffectiveLights[i];
            result[i] = new NativeLightSnapshot(
                l.Id,
                l.Name,
                (NativeLightKind)l.Kind,
                l.Position,
                l.Rotation,
                l.Color,
                l.Intensity,
                l.Range,
                l.InnerConeRadians,
                l.OuterConeRadians,
                l.Enabled,
                l.CastShadows,
                l.GroupId,
                l.Parent?.ObjectId,
                l.Parent?.BoneIndex,
                l.Receivers is null ? NativeLightReceiverMode.All : (NativeLightReceiverMode)l.Receivers.Mode,
                l.Receivers?.ObjectIds,
                l.AreaSize,
                l.AimDistance);
        }
        return Array.AsReadOnly(result);
    }

    private IReadOnlyList<ExportModelPoseMetadata> BuildModels(IReadOnlyList<OfflineExportModelPose> poses)
    {
        if (poses.Count == 0)
            return Array.Empty<ExportModelPoseMetadata>();

        var result = new ExportModelPoseMetadata[poses.Count];
        for (int i = 0; i < result.Length; i++)
        {
            var pose = poses[i];
            var role = modelRoles is not null && modelRoles.TryGetValue(pose.ObjectId, out var explicitRole)
                ? explicitRole
                : (WorkspaceModelRole)pose.Role;
            result[i] = new ExportModelPoseMetadata(
                pose.ObjectId,
                pose.Name,
                role,
                pose.BoneWorldMatrices,
                pose.MorphWeights);
        }
        return Array.AsReadOnly(result);
    }
}

/// <summary>Adapts a plugin <see cref="IPluginExportSink"/> into a host <see cref="IFrameSink"/>.</summary>
internal sealed class PluginExportSinkAdapter : IFrameSink
{
    private readonly IPluginExportSink sink;
    private readonly string destinationPath;
    private readonly bool hasAudio;
    private readonly int audioSampleRate;
    private readonly int audioChannels;
    private readonly SemaphoreSlim gate = new(1, 1);
    private enum SinkState { Ready, Writing, Completed, Aborted, Disposed }
    private int state;
    private byte[]? packedBuffer;

    private SinkState CurrentState => (SinkState)Volatile.Read(ref state);

    public PluginExportSinkAdapter(
        IPluginExportSink sink,
        string destinationPath,
        bool hasAudio = false,
        int audioSampleRate = 0,
        int audioChannels = 0)
    {
        this.sink = sink ?? throw new ArgumentNullException(nameof(sink));
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        this.destinationPath = destinationPath;
        this.hasAudio = hasAudio;
        this.audioSampleRate = audioSampleRate;
        this.audioChannels = audioChannels;
    }

    public async ValueTask BeginAsync(ExportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(CurrentState == SinkState.Disposed, this);
        try { await gate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (ObjectDisposedException) { throw new ObjectDisposedException(nameof(PluginExportSinkAdapter)); }
        try
        {
            ObjectDisposedException.ThrowIf(CurrentState == SinkState.Disposed, this);
            if (CurrentState != SinkState.Ready)
                throw new InvalidOperationException("Plugin export sink can begin only once.");
            request.Validate();
            cancellationToken.ThrowIfCancellationRequested();

            var beginContext = new ExportSinkBeginContext(
                destinationPath,
                request.Plan.Width,
                request.Plan.Height,
                request.Plan.FrameRate.Numerator,
                request.Plan.FrameRate.Denominator,
                request.Plan.FrameCount,
                hasAudio,
                audioSampleRate,
                audioChannels);

            await sink.BeginAsync(beginContext, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref state, (int)SinkState.Writing);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask WriteAsync(OfflineFrameSample sample, FrameBufferLease frame, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sample);
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(CurrentState == SinkState.Disposed, this);
        try { await gate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (ObjectDisposedException) { throw new ObjectDisposedException(nameof(PluginExportSinkAdapter)); }
        try
        {
            ObjectDisposedException.ThrowIf(CurrentState == SinkState.Disposed, this);
            if (CurrentState != SinkState.Writing)
                throw new InvalidOperationException("Plugin export sink is not currently writing.");
            cancellationToken.ThrowIfCancellationRequested();

            ReadOnlyMemory<byte> rgbaPixels;
            int tightRowBytes = checked(frame.Width * 4);
            if (frame.Stride == tightRowBytes)
            {
                rgbaPixels = frame.Pixels;
            }
            else
            {
                int totalBytes = checked(tightRowBytes * frame.Height);
                if (packedBuffer is null || packedBuffer.Length < totalBytes)
                    packedBuffer = new byte[totalBytes];
                var src = frame.Pixels.Span;
                var dst = packedBuffer.AsSpan(0, totalBytes);
                for (int y = 0; y < frame.Height; y++)
                    src.Slice(y * frame.Stride, tightRowBytes).CopyTo(dst.Slice(y * tightRowBytes, tightRowBytes));
                rgbaPixels = packedBuffer.AsMemory(0, totalBytes);
            }

            var sinkFrame = new ExportSinkFrame(
                sample.Index,
                sample.PresentationTime.Numerator,
                sample.PresentationTime.Denominator,
                frame.Width,
                frame.Height,
                rgbaPixels);

            await sink.WriteFrameAsync(sinkFrame, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask CompleteAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(CurrentState == SinkState.Disposed, this);
        try { await gate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (ObjectDisposedException) { throw new ObjectDisposedException(nameof(PluginExportSinkAdapter)); }
        try
        {
            ObjectDisposedException.ThrowIf(CurrentState == SinkState.Disposed, this);
            if (CurrentState != SinkState.Writing)
                throw new InvalidOperationException("Plugin export sink cannot complete from its current state.");
            cancellationToken.ThrowIfCancellationRequested();
            await sink.CompleteAsync(cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref state, (int)SinkState.Completed);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask AbortAsync(Exception? error, CancellationToken cancellationToken = default)
    {
        if (CurrentState == SinkState.Disposed)
            return;
        try { await gate.WaitAsync(cancellationToken).ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        try
        {
            if (CurrentState is SinkState.Completed or SinkState.Aborted or SinkState.Disposed)
                return;
            Volatile.Write(ref state, (int)SinkState.Aborted);
            await sink.AbortAsync(error, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (CurrentState == SinkState.Disposed)
            return;
        try { await gate.WaitAsync().ConfigureAwait(false); }
        catch (ObjectDisposedException) { return; }
        bool shouldDisposeGate = false;
        try
        {
            if (CurrentState == SinkState.Disposed)
                return;
            Volatile.Write(ref state, (int)SinkState.Disposed);
            shouldDisposeGate = true;
            packedBuffer = null;
            await sink.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
            if (shouldDisposeGate)
                gate.Dispose();
        }
    }
}
