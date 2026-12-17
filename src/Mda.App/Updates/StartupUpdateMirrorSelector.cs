// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Net;
using System.Net.Http.Headers;

namespace Mda.App.Updates;

public sealed record MirrorSpeedProbeSample(
    Uri CandidateUri,
    bool Reachable,
    long BytesRead,
    TimeSpan Elapsed,
    double BytesPerSecond,
    bool CompletedSample);

public sealed record MirrorSelectionResult(
    IReadOnlyList<Uri> OrderedCandidates,
    IReadOnlyList<MirrorSpeedProbeSample> Samples);

/// <summary>
/// Measures candidate download URLs in parallel using bounded HTTP Range reads within a tight
/// time budget and orders reachable mirrors by observed throughput ahead of unreachable fallbacks.
/// </summary>
public sealed class StartupUpdateMirrorSelector
{
    private const int DefaultSampleBytes = 256 * 1024;
    private const int MinSampleBytes = 1024;
    private const int MaxSampleBytes = 2 * 1024 * 1024;

    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultEarlyExitGrace = TimeSpan.FromMilliseconds(450);

    private readonly HttpClient httpClient;
    private readonly TimeSpan probeTimeout;
    private readonly TimeSpan earlyExitGrace;
    private readonly int sampleBytes;
    private readonly TimeProvider timeProvider;

    public StartupUpdateMirrorSelector(HttpClient httpClient, StartupUpdateOptions? options = null)
        : this(httpClient, options, TimeProvider.System)
    {
    }

    internal StartupUpdateMirrorSelector(
        HttpClient httpClient,
        StartupUpdateOptions? options,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var resolved = options ?? StartupUpdateConfiguration.DefaultOptions;
        var timeout = resolved.MirrorProbeTimeout == default ? DefaultProbeTimeout : resolved.MirrorProbeTimeout;
        var grace = resolved.MirrorProbeEarlyExitGrace;
        var bytes = resolved.MirrorProbeSampleBytes == 0 ? DefaultSampleBytes : resolved.MirrorProbeSampleBytes;

        if (timeout <= TimeSpan.Zero || timeout > MaxProbeTimeout)
            throw new ArgumentOutOfRangeException(nameof(options), "Mirror probe timeout must be > 0 and <= 15 seconds.");
        if (grace < TimeSpan.Zero || grace > timeout)
            throw new ArgumentOutOfRangeException(nameof(options), "Mirror probe early-exit grace must be within [0, probeTimeout].");
        if (bytes < MinSampleBytes || bytes > MaxSampleBytes)
            throw new ArgumentOutOfRangeException(nameof(options), "Mirror probe sample size must be between 1 KiB and 2 MiB.");

        this.httpClient = httpClient;
        probeTimeout = timeout;
        earlyExitGrace = grace;
        sampleBytes = bytes;
        this.timeProvider = timeProvider;
    }

    public StartupUpdateMirrorSelector(
        HttpClient httpClient,
        TimeSpan probeTimeout,
        TimeSpan earlyExitGrace,
        int sampleBytes = DefaultSampleBytes)
        : this(httpClient, probeTimeout, earlyExitGrace, sampleBytes, TimeProvider.System)
    {
    }

    internal StartupUpdateMirrorSelector(
        HttpClient httpClient,
        TimeSpan probeTimeout,
        TimeSpan earlyExitGrace,
        int sampleBytes,
        TimeProvider timeProvider)
        : this(httpClient, new StartupUpdateOptions
        {
            MirrorProbeTimeout = probeTimeout,
            MirrorProbeEarlyExitGrace = earlyExitGrace,
            MirrorProbeSampleBytes = sampleBytes
        }, timeProvider)
    {
    }

    public async Task<MirrorSelectionResult> RankCandidatesAsync(
        IReadOnlyList<Uri> candidates,
        long? expectedPackageSize = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        cancellationToken.ThrowIfCancellationRequested();

        var valid = new List<Uri>(candidates.Count);
        foreach (var candidate in candidates)
        {
            if (StartupUpdateService.IsHttps(candidate) && !valid.Contains(candidate))
                valid.Add(candidate);
        }

        if (valid.Count <= 1)
            return new MirrorSelectionResult(valid, []);

        long targetBytes = expectedPackageSize is > 0 && expectedPackageSize.Value < sampleBytes
            ? expectedPackageSize.Value
            : sampleBytes;

        using var timerCts = new CancellationTokenSource(probeTimeout, timeProvider);
        using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timerCts.Token);
        long batchStartTick = timeProvider.GetTimestamp();
        int earlyExitTriggered = 0;

        void TriggerEarlyExit()
        {
            if (Interlocked.Exchange(ref earlyExitTriggered, 1) != 0)
                return;

            var remaining = probeTimeout - timeProvider.GetElapsedTime(batchStartTick);
            if (remaining <= TimeSpan.Zero)
                return;

            try
            {
                if (earlyExitGrace == TimeSpan.Zero)
                {
                    timerCts.Cancel();
                }
                else if (remaining > earlyExitGrace)
                {
                    timerCts.CancelAfter(earlyExitGrace);
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        var tasks = new Task<(int Index, MirrorSpeedProbeSample Sample)>[valid.Count];
        for (int i = 0; i < valid.Count; i++)
        {
            tasks[i] = ProbeCandidateAsync(
                valid[i],
                i,
                targetBytes,
                expectedPackageSize,
                probeCts.Token,
                cancellationToken,
                TriggerEarlyExit);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var ranked = results
            .OrderByDescending(static item => item.Sample.Reachable)
            .ThenByDescending(static item => item.Sample.Reachable ? item.Sample.BytesPerSecond : 0d)
            .ThenByDescending(static item => item.Sample.Reachable && item.Sample.CompletedSample)
            .ThenBy(static item => item.Sample.Reachable ? item.Sample.Elapsed : TimeSpan.MaxValue)
            .ThenBy(static item => item.Index)
            .ToArray();

        var orderedUris = ranked.Select(static item => item.Sample.CandidateUri).ToArray();
        var samples = ranked.Select(static item => item.Sample).ToArray();
        return new MirrorSelectionResult(orderedUris, samples);
    }

    private async Task<(int Index, MirrorSpeedProbeSample Sample)> ProbeCandidateAsync(
        Uri candidateUri,
        int index,
        long targetBytes,
        long? expectedPackageSize,
        CancellationToken probeToken,
        CancellationToken callerToken,
        Action onCompletedSample)
    {
        long startTick = timeProvider.GetTimestamp();
        long bytesRead = 0;
        bool truncated = false;
        bool completedSample = false;
        TimeSpan? completedElapsed = null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, candidateUri);
            request.Headers.Range = new RangeHeaderValue(0, targetBytes - 1);

            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, probeToken)
                .ConfigureAwait(false);

            if (response.StatusCode is not (HttpStatusCode.PartialContent or HttpStatusCode.OK))
                return (index, FailedSample(candidateUri, startTick));

            if (response.RequestMessage?.RequestUri is { } finalUri && !StartupUpdateService.IsHttps(finalUri))
                return (index, FailedSample(candidateUri, startTick));

            if (IsDisallowedContentType(response.Content.Headers.ContentType?.MediaType))
                return (index, FailedSample(candidateUri, startTick));

            if (!IsExpectedSizeConsistent(response, targetBytes, expectedPackageSize))
                return (index, FailedSample(candidateUri, startTick));

            await using var stream = await response.Content.ReadAsStreamAsync(probeToken).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];
            bool eofReached = false;

            while (bytesRead < targetBytes)
            {
                int remaining = (int)Math.Min(buffer.Length, targetBytes - bytesRead);
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(0, remaining), probeToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && probeToken.IsCancellationRequested && bytesRead > 0)
                {
                    break;
                }

                if (read == 0)
                {
                    eofReached = true;
                    break;
                }

                bytesRead += read;
            }

            if (eofReached && bytesRead < targetBytes)
            {
                if (expectedPackageSize is > 0)
                    truncated = true;
                else
                    completedSample = bytesRead > 0;
            }
            else if (bytesRead >= targetBytes)
            {
                completedSample = true;
                completedElapsed = timeProvider.GetElapsedTime(startTick);
                onCompletedSample();
            }
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            return (index, FailedSample(candidateUri, startTick));
        }
        catch (OperationCanceledException) when (probeToken.IsCancellationRequested && bytesRead > 0)
        {
        }
        catch (Exception error) when (IsRecoverableProbeFailure(error))
        {
            return (index, FailedSample(candidateUri, startTick));
        }

        var elapsed = completedElapsed ?? timeProvider.GetElapsedTime(startTick);
        bool reachable = bytesRead > 0 && !truncated;
        double bytesPerSecond = reachable
            ? bytesRead / Math.Max(elapsed.TotalSeconds, 0.0001)
            : 0d;

        return (index, new MirrorSpeedProbeSample(
            candidateUri,
            reachable,
            bytesRead,
            elapsed,
            bytesPerSecond,
            completedSample));
    }

    private MirrorSpeedProbeSample FailedSample(Uri candidateUri, long startTick) =>
        new(candidateUri, false, 0, timeProvider.GetElapsedTime(startTick), 0d, false);

    private static bool IsDisallowedContentType(string? mediaType) =>
        string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, "text/xml", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);

    private static bool IsExpectedSizeConsistent(HttpResponseMessage response, long targetBytes, long? expectedPackageSize)
    {
        if (response.StatusCode == HttpStatusCode.PartialContent)
        {
            if (response.Content.Headers.ContentRange is not { } range)
                return false;
            if (!string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase))
                return false;
            if (range.From is not 0 || range.To is not long to || to < 0)
                return false;

            if (range.Length is long totalLength)
            {
                if (totalLength <= 0)
                    return false;
                if (expectedPackageSize is > 0 && totalLength != expectedPackageSize.Value)
                    return false;
                return to == Math.Min(targetBytes, totalLength) - 1;
            }

            long expectedEnd = expectedPackageSize is > 0
                ? Math.Min(targetBytes, expectedPackageSize.Value) - 1
                : targetBytes - 1;
            return to == expectedEnd;
        }

        if (expectedPackageSize is > 0
            && response.Content.Headers.ContentLength is { } fullLength
            && fullLength != expectedPackageSize.Value)
        {
            return false;
        }

        return true;
    }

    private static bool IsRecoverableProbeFailure(Exception error) => error is
        HttpRequestException or
        TaskCanceledException or
        TimeoutException or
        IOException;
}
