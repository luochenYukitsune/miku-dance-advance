// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Application.Commands;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.FFmpeg;

namespace Mda.App.Commands;

/// <summary>
/// Host command handler for the <c>export.*</c> domain:
/// validating and executing detached offline exports via <see cref="ICommandHostAdapter.RunExportAsync"/>
/// (backed by <see cref="EditorExportService"/> or an injected <see cref="IExportCommandRunner"/> stub).
/// Uses least-privilege <see cref="PluginCapabilities.WorkspaceRead"/> and never mutates the live workspace.
/// </summary>
public sealed class ExportCommandHandler : IHostCommandDomainHandler
{
    public const string ValidateCommand = "export.validate";
    public const string RunCommand = "export.run";

    public IReadOnlyList<HostCommandRegistration> GetRegistrations() =>
    [
        new(ValidateCommand, CommandDomainScopes.ExportRun, HandleValidateAsync) { PayloadType = typeof(ExportPayload) },
        new(RunCommand, CommandDomainScopes.ExportRun, HandleRunAsync) { PayloadType = typeof(ExportPayload) }
    ];

    private static async ValueTask<CommandTargetOutcome> HandleValidateAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        ExportPayload payload = HostCommandJson.Deserialize<ExportPayload>(context.CanonicalPayloadJson);
        OutputSettingsDraft draft = await BuildValidatedDraftAsync(
            context.Envelope.CallerId,
            execution,
            payload,
            cancellationToken).ConfigureAwait(false);

        OfflineFramePlan plan = draft.Request.Plan;
        string resultJson = HostCommandJson.Serialize(new
        {
            valid = true,
            mediaKind = draft.MediaKind,
            destination = draft.Destination,
            width = plan.Width,
            height = plan.Height,
            fpsNumerator = plan.FrameRate.Numerator,
            fpsDenominator = plan.FrameRate.Denominator,
            startFrame = plan.StartFrame,
            endFrame = plan.EndFrame,
            frameCount = plan.FrameCount,
            transparentBackground = draft.TransparentBackground
        });

        return new CommandTargetOutcome(resultJson, AdvancesRevision: false, EmitEvent: false);
    }

    private static async ValueTask<CommandTargetOutcome> HandleRunAsync(
        CommandExecutionContext context,
        HostCommandExecution execution,
        CancellationToken cancellationToken)
    {
        ExportPayload payload = HostCommandJson.Deserialize<ExportPayload>(context.CanonicalPayloadJson);
        Guid expectedDocId = execution.RequireExpectedDocumentGuid();
        OutputSettingsDraft draft = await BuildValidatedDraftAsync(
            context.Envelope.CallerId,
            execution,
            payload,
            cancellationToken).ConfigureAwait(false);

        // Reject already-cancelled callers before crossing the irreversible offline file-write boundary.
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            ExportResult result = await execution.Host.RunExportAsync(
                expectedDocId,
                draft,
                payload.FfmpegPath,
                payload.FfprobePath,
                cancellationToken).ConfigureAwait(false);

            string resultJson = HostCommandJson.Serialize(new
            {
                completedFrames = result.CompletedFrames,
                simulationTicks = result.SimulationTicks,
                backendId = result.BackendId,
                mediaKind = draft.MediaKind,
                destination = draft.Destination,
                frameCount = draft.Request.Plan.FrameCount,
                outputPublished = true,
                cleanupFailed = false
            });

            // Once offline output has completed, commit the frozen receipt, idempotency entry, and event
            // atomically even if post-export cancellation arrived before coordinator commit.
            return new CommandTargetOutcome(
                resultJson,
                MutationKind: RevisionMutationKind.Apply,
                AdvancesRevision: false,
                EmitEvent: true,
                IrreversibleCommit: true);
        }
        catch (Exception ex) when (FindPublishedFailure(ex) is { } published)
        {
            // Output files have already been published on disk by the frame sink; a subsequent cleanup
            // exception must NOT be misreported as a rolled-back export failure that invites duplicate retries.
            string[] cleanupDiagnostics = CollectCleanupDiagnostics(ex);
            string resultJson = HostCommandJson.Serialize(new
            {
                completedFrames = draft.Request.Plan.FrameCount,
                mediaKind = draft.MediaKind,
                destination = draft.Destination,
                frameCount = draft.Request.Plan.FrameCount,
                outputPublished = true,
                cleanupFailed = true,
                cleanupError = published.Message,
                cleanupDiagnostics
            });

            return new CommandTargetOutcome(
                resultJson,
                MutationKind: RevisionMutationKind.Apply,
                AdvancesRevision: false,
                EmitEvent: true,
                IrreversibleCommit: true);
        }
    }

    private static IEnumerable<Exception> FailureChain(Exception exception)
    {
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(exception);
        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current)) continue;
            yield return current;
            if (current is AggregateException aggregate)
            {
                for (int i = aggregate.InnerExceptions.Count - 1; i >= 0; i--)
                    pending.Push(aggregate.InnerExceptions[i]);
            }
            else if (current.InnerException is { } inner)
                pending.Push(inner);
        }
    }

    private static object? Diagnostic(Exception error, string key)
    {
        try { return error.Data[key]; }
        catch (Exception) { return null; } // Custom exception data can be unavailable.
    }

    private static Exception? FindPublishedFailure(Exception exception) =>
        FailureChain(exception).FirstOrDefault(error => Diagnostic(error, ExportCoordinator.OutputPublishedDataKey) is true);

    private static string[] CollectCleanupDiagnostics(Exception exception)
    {
        var diagnostics = new List<string>();
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);

        void AddEntry(Exception error)
        {
            if (!seen.Add(error)) return;
            string? phase = Diagnostic(error, "MDA.ViewOutput.Phase") as string;
            string text = string.IsNullOrWhiteSpace(phase) ? error.Message : $"{phase}: {error.Message}";
            if (!string.IsNullOrWhiteSpace(text)) diagnostics.Add(text);
        }

        foreach (var error in FailureChain(exception))
        {
            AddEntry(error);
            if (Diagnostic(error, "ViewOutputCleanupErrors") is IEnumerable<Exception> cleanupErrors)
            {
                try
                {
                    foreach (var cleanup in cleanupErrors)
                        if (cleanup is not null) AddEntry(cleanup);
                }
                catch (Exception readError)
                {
                    diagnostics.Add($"Cannot enumerate export cleanup errors: {readError.GetType().Name}");
                }
            }
            if (Diagnostic(error, "EditorRenderCleanupRetryError") is Exception retry)
                AddEntry(retry);
        }
        return diagnostics.ToArray();
    }

    private static async ValueTask<OutputSettingsDraft> BuildValidatedDraftAsync(
        string callerId,
        HostCommandExecution execution,
        ExportPayload payload,
        CancellationToken cancellationToken)
    {
        if (!payload.MediaKind.HasValue || !Enum.IsDefined(payload.MediaKind.Value))
            throw HostCommandJson.RejectInvalidPayload("Field 'mediaKind' must be PngImage, PngSequence, or Video.");
        OutputMediaKind mediaKind = payload.MediaKind.Value;
        string destination = HostCommandJson.RequireNonBlank(payload.Destination, "destination");
        if (payload.Encoder.HasValue && !Enum.IsDefined(payload.Encoder.Value))
            throw HostCommandJson.RejectInvalidPayload($"Field 'encoder' has unsupported value '{payload.Encoder.Value}'.");

        WorkspaceSnapshot snapshot = await execution.CaptureVerifiedSnapshotAsync(
            callerId,
            cancellationToken).ConfigureAwait(false);

        if (!snapshot.HasProject)
            throw HostCommandJson.RejectInvalidPayload("Cannot export while no project model is loaded.");

        int width = payload.Width ?? snapshot.Settings.Width;
        int height = payload.Height ?? snapshot.Settings.Height;
        int fpsNum = payload.FpsNumerator ?? snapshot.Settings.FpsNumerator;
        int fpsDen = payload.FpsDenominator ?? snapshot.Settings.FpsDenominator;
        uint startFrame = payload.StartFrame ?? 0u;
        uint endFrame = payload.EndFrame ?? (mediaKind == OutputMediaKind.PngImage ? startFrame : snapshot.Playback.DurationFrames);
        uint preRoll = payload.PhysicsPreRollFrames ?? 0u;
        bool includeEndFrame = payload.IncludeEndFrame ?? true;
        bool transparentBackground = payload.TransparentBackground ?? false;

        if (endFrame > snapshot.Playback.DurationFrames)
        {
            throw HostCommandJson.RejectInvalidPayload(
                $"Field 'endFrame' ({endFrame}) exceeds project duration ({snapshot.Playback.DurationFrames}).");
        }

        Vector4 backgroundColor;
        if (payload.BackgroundColor is not null)
        {
            Vector4 color = HostCommandJson.RequireVector4(payload.BackgroundColor, "backgroundColor");
            if (color.X is < 0f or > 1f || color.Y is < 0f or > 1f || color.Z is < 0f or > 1f || color.W is < 0f or > 1f)
                throw HostCommandJson.RejectInvalidPayload("Field 'backgroundColor' components must be within [0, 1].");
            backgroundColor = color;
        }
        else
        {
            Vector4 snapBg = snapshot.Settings.BackgroundColor;
            backgroundColor = new Vector4(snapBg.X, snapBg.Y, snapBg.Z, transparentBackground ? 0f : 1f);
        }

        try
        {
            var frameRate = new OfflineFrameRate(fpsNum, fpsDen);
            var plan = new OfflineFramePlan(width, height, frameRate, startFrame, endFrame, preRoll, includeEndFrame);
            var preset = new ViewOutputPresetDefinition(
                "host.command.export",
                "Host Command Export",
                new ViewRenderRequest(width, height),
                new ViewExportPreset(width, height, frameRate));
            var request = new ExportRequest(plan);
            FfmpegOutputOptions? videoOptions = mediaKind == OutputMediaKind.Video
                ? new FfmpegOutputOptions(destination, payload.Encoder ?? VideoEncoder.HevcSoftware)
                : null;

            var draft = new OutputSettingsDraft(
                preset,
                request,
                mediaKind,
                destination,
                transparentBackground,
                backgroundColor,
                videoOptions) { AllowPngOverwrite = payload.AllowPngOverwrite ?? true };
            draft.Validate();
            return draft;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or OverflowException)
        {
            throw new CommandRejectedException(
                new CommandError(CommandErrorCode.InvalidPayload, "Export settings failed validation.", ex.Message),
                ex);
        }
    }

    private sealed record ExportPayload
    {
        public OutputMediaKind? MediaKind { get; init; }
        public string? Destination { get; init; }
        public bool? AllowPngOverwrite { get; init; }
        public int? Width { get; init; }
        public int? Height { get; init; }
        public int? FpsNumerator { get; init; }
        public int? FpsDenominator { get; init; }
        public uint? StartFrame { get; init; }
        public uint? EndFrame { get; init; }
        public uint? PhysicsPreRollFrames { get; init; }
        public bool? IncludeEndFrame { get; init; }
        public bool? TransparentBackground { get; init; }
        public float[]? BackgroundColor { get; init; }
        public VideoEncoder? Encoder { get; init; }
        public string? FfmpegPath { get; init; }
        public string? FfprobePath { get; init; }
    }
}
