// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Mda.App.Updates;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class StartupUpdateMirrorSelectorTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RankCandidatesAsync_OrdersReachableMirrorsByThroughputAndKeepsUnreachableFallbacks()
    {
        var fast = new Uri("https://fast.mirror.invalid/setup.exe");
        var medium = new Uri("https://medium.mirror.invalid/setup.exe");
        var dead = new Uri("https://dead.mirror.invalid/setup.exe");
        const int sampleBytes = 4096;
        byte[] samplePayload = Enumerable.Repeat((byte)0x5A, sampleBytes).ToArray();

        var clock = new ManualTimeProvider();
        var mediumStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowMedium = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new AsyncRoutingHandler(async (req, ct) =>
        {
            if (req.RequestUri == dead)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            if (req.RequestUri == medium)
            {
                mediumStarted.TrySetResult();
                await allowMedium.Task.WaitAsync(ct);
                return PartialBytesResponse(samplePayload, 1024 * 1024);
            }

            if (req.RequestUri == fast)
                return PartialBytesResponse(samplePayload, 1024 * 1024);

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var selector = new StartupUpdateMirrorSelector(
            client,
            probeTimeout: TimeSpan.FromSeconds(4),
            earlyExitGrace: TimeSpan.FromSeconds(1),
            sampleBytes: sampleBytes,
            timeProvider: clock);

        var rankTask = selector.RankCandidatesAsync([dead, medium, fast], 1024 * 1024, TestToken);
        await mediumStarted.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        await clock.WaitForTimerAsync(delay => delay == TimeSpan.FromSeconds(1), TestToken)
            .WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        clock.Advance(TimeSpan.FromMilliseconds(80));
        allowMedium.TrySetResult();

        var result = await rankTask.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);

        Assert.Equal([fast, medium, dead], result.OrderedCandidates);
        Assert.Equal(3, result.Samples.Count);
        Assert.True(result.Samples[0].Reachable);
        Assert.True(result.Samples[0].CompletedSample);
        Assert.Equal(fast, result.Samples[0].CandidateUri);
        Assert.True(result.Samples[1].Reachable);
        Assert.True(result.Samples[1].BytesPerSecond < result.Samples[0].BytesPerSecond);
        Assert.False(result.Samples[2].Reachable);
        Assert.Equal(dead, result.Samples[2].CandidateUri);
    }

    [Fact]
    public async Task RankCandidatesAsync_TriggersEarlyExitGraceAndDoesNotWaitForFullTimeoutOnHungMirror()
    {
        var fast = new Uri("https://fast.mirror.invalid/setup.exe");
        var hung = new Uri("https://hung.mirror.invalid/setup.exe");
        const int sampleBytes = 2048;
        byte[] samplePayload = new byte[sampleBytes];

        var clock = new ManualTimeProvider();
        var hungStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hungCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new AsyncRoutingHandler(async (req, ct) =>
        {
            if (req.RequestUri == fast)
                return PartialBytesResponse(samplePayload, 100_000);

            hungStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                hungCanceled.TrySetResult();
                throw;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var selector = new StartupUpdateMirrorSelector(
            client,
            probeTimeout: TimeSpan.FromSeconds(5),
            earlyExitGrace: TimeSpan.FromMilliseconds(40),
            sampleBytes: sampleBytes,
            timeProvider: clock);

        var rankTask = selector.RankCandidatesAsync([hung, fast], 100_000, TestToken);
        await hungStarted.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        await clock.WaitForTimerAsync(delay => delay == TimeSpan.FromMilliseconds(40), TestToken)
            .WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.False(rankTask.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(40));
        await hungCanceled.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        var result = await rankTask.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Expected early exit before full 5s timeout, took {clock.Elapsed}.");
        Assert.Equal([fast, hung], result.OrderedCandidates);
        Assert.True(result.Samples[0].Reachable);
        Assert.False(result.Samples[1].Reachable);
    }

    [Fact]
    public async Task RankCandidatesAsync_EnforcesOverallTimeoutAndRanksPartialReadsByObservedThroughput()
    {
        var fasterPartial = new Uri("https://partial-fast.mirror.invalid/setup.exe");
        var slowerPartial = new Uri("https://partial-slow.mirror.invalid/setup.exe");
        const int sampleBytes = 32 * 1024;

        var clock = new ManualTimeProvider();
        var fasterBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowerBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new AsyncRoutingHandler((req, _) =>
        {
            var resp = req.RequestUri == fasterPartial
                ? new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new PartialThenBlockStream([.. Enumerable.Repeat((byte)1, 8192)], fasterBlocked))
                }
                : new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new PartialThenBlockStream([.. Enumerable.Repeat((byte)2, 1024)], slowerBlocked))
                };
            resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, sampleBytes - 1);
            return Task.FromResult(resp);
        }));

        var selector = new StartupUpdateMirrorSelector(
            client,
            probeTimeout: TimeSpan.FromMilliseconds(180),
            earlyExitGrace: TimeSpan.FromMilliseconds(50),
            sampleBytes: sampleBytes,
            timeProvider: clock);

        var rankTask = selector.RankCandidatesAsync([slowerPartial, fasterPartial], null, TestToken);
        await Task.WhenAll(fasterBlocked.Task, slowerBlocked.Task).WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.False(rankTask.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(180));
        var result = await rankTask.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);

        Assert.Equal([fasterPartial, slowerPartial], result.OrderedCandidates);
        Assert.All(result.Samples, s =>
        {
            Assert.True(s.Reachable);
            Assert.False(s.CompletedSample);
        });
        Assert.True(result.Samples[0].BytesRead > result.Samples[1].BytesRead);
    }

    [Fact]
    public async Task RankCandidatesAsync_RejectsHtmlErrorPagesMismatchedMetadataAndTruncatedStreams()
    {
        var htmlChallenge = new Uri("https://html.mirror.invalid/setup.exe");
        var wrongLength = new Uri("https://wrong-len.mirror.invalid/setup.exe");
        var wrongRange = new Uri("https://wrong-range.mirror.invalid/setup.exe");
        var truncated = new Uri("https://truncated.mirror.invalid/setup.exe");
        var healthy = new Uri("https://healthy.mirror.invalid/setup.exe");

        const int sampleBytes = 2048;
        const long expectedTotal = 16384;
        byte[] samplePayload = new byte[sampleBytes];

        using var client = new HttpClient(new AsyncRoutingHandler((req, _) =>
        {
            if (req.RequestUri == htmlChallenge)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>Blocked</body></html>", Encoding.UTF8, "text/html")
                });
            }

            if (req.RequestUri == wrongLength)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(samplePayload) // Length 2048 != expected 16384
                });
            }

            if (req.RequestUri == wrongRange)
            {
                var msg = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(samplePayload)
                };
                msg.Content.Headers.ContentRange = new ContentRangeHeaderValue(10, 10 + sampleBytes - 1, expectedTotal);
                return Task.FromResult(msg);
            }

            if (req.RequestUri == truncated)
            {
                var msg = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(new byte[512])
                };
                msg.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, sampleBytes - 1, expectedTotal);
                return Task.FromResult(msg);
            }

            return Task.FromResult(PartialBytesResponse(samplePayload, expectedTotal));
        }));

        var selector = new StartupUpdateMirrorSelector(
            client,
            probeTimeout: TimeSpan.FromSeconds(2),
            earlyExitGrace: TimeSpan.FromMilliseconds(200),
            sampleBytes: sampleBytes,
            timeProvider: new ManualTimeProvider());

        var result = await selector.RankCandidatesAsync(
            [htmlChallenge, wrongLength, wrongRange, truncated, healthy],
            expectedTotal,
            TestToken);

        Assert.Equal(healthy, result.OrderedCandidates[0]);
        Assert.True(result.Samples[0].Reachable);
        Assert.All(result.Samples.Skip(1), s => Assert.False(s.Reachable));
    }

    [Fact]
    public async Task RankCandidatesAsync_Accepts200WithoutRangeSupportAndStopsAfterSampleBytes()
    {
        var noRangeMirror = new Uri("https://norange.mirror.invalid/setup.exe");
        var deadMirror = new Uri("https://dead.mirror.invalid/setup.exe");
        const int sampleBytes = 4096;
        const long fullPackageSize = 1024 * 1024;
        var stream = new CountingFullStream(fullPackageSize);

        using var client = new HttpClient(new AsyncRoutingHandler((req, _) =>
        {
            if (req.RequestUri == deadMirror)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));

            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream)
            };
            resp.Content.Headers.ContentLength = fullPackageSize;
            return Task.FromResult(resp);
        }));

        var selector = new StartupUpdateMirrorSelector(
            client,
            probeTimeout: TimeSpan.FromSeconds(2),
            earlyExitGrace: TimeSpan.FromMilliseconds(50),
            sampleBytes: sampleBytes,
            timeProvider: new ManualTimeProvider());

        var result = await selector.RankCandidatesAsync([deadMirror, noRangeMirror], fullPackageSize, TestToken);

        Assert.Equal([noRangeMirror, deadMirror], result.OrderedCandidates);
        Assert.True(result.Samples[0].Reachable);
        Assert.True(result.Samples[0].CompletedSample);
        Assert.Equal(sampleBytes, result.Samples[0].BytesRead);
        Assert.True(stream.TotalBytesServed < 64 * 1024, $"Expected stream reading to stop near sampleBytes, served {stream.TotalBytesServed}.");
    }

    [Fact]
    public async Task RankCandidatesAsync_ShortCircuitsSingleOrEmptyAndFiltersNonHttps()
    {
        int calls = 0;
        using var client = new HttpClient(new AsyncRoutingHandler((_, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var selector = new StartupUpdateMirrorSelector(client);
        var onlyValid = new Uri("https://valid.mirror.invalid/setup.exe");
        var httpUri = new Uri("http://insecure.mirror.invalid/setup.exe");
        var credUri = new Uri("https://user@cred.mirror.invalid/setup.exe");

        var singleResult = await selector.RankCandidatesAsync([httpUri, onlyValid, credUri, onlyValid], 1024, TestToken);
        Assert.Equal([onlyValid], singleResult.OrderedCandidates);
        Assert.Empty(singleResult.Samples);
        Assert.Equal(0, calls);

        var emptyResult = await selector.RankCandidatesAsync([], 1024, TestToken);
        Assert.Empty(emptyResult.OrderedCandidates);
        Assert.Empty(emptyResult.Samples);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RankCandidatesAsync_MarksMidStreamIoExceptionAsUnreachable()
    {
        var flaky = new Uri("https://flaky.mirror.invalid/setup.exe");
        var healthy = new Uri("https://healthy.mirror.invalid/setup.exe");
        const int sampleBytes = 2048;
        byte[] samplePayload = new byte[sampleBytes];

        using var client = new HttpClient(new AsyncRoutingHandler((req, _) =>
        {
            if (req.RequestUri == flaky)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new StreamContent(new PartialThenThrowStream([.. Enumerable.Repeat((byte)7, 512)]))
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, sampleBytes - 1, 16384);
                return Task.FromResult(resp);
            }

            return Task.FromResult(PartialBytesResponse(samplePayload, 16384));
        }));

        var selector = new StartupUpdateMirrorSelector(
            client,
            probeTimeout: TimeSpan.FromSeconds(2),
            earlyExitGrace: TimeSpan.FromMilliseconds(50),
            sampleBytes: sampleBytes,
            timeProvider: new ManualTimeProvider());

        var result = await selector.RankCandidatesAsync([flaky, healthy], 16384, TestToken);

        Assert.Equal([healthy, flaky], result.OrderedCandidates);
        Assert.True(result.Samples[0].Reachable);
        Assert.False(result.Samples[1].Reachable);
        Assert.Equal(0, result.Samples[1].BytesRead);
    }

    [Fact]
    public async Task RankCandidatesAsync_Rejects206WithoutValidContentRangeOrUnexpectedLength()
    {
        var missingRange = new Uri("https://missing-range.mirror.invalid/setup.exe");
        var nonBytesUnit = new Uri("https://nonbytes.mirror.invalid/setup.exe");
        var wrongEnd = new Uri("https://wrong-end.mirror.invalid/setup.exe");
        var healthy = new Uri("https://healthy.mirror.invalid/setup.exe");
        const int sampleBytes = 2048;
        byte[] samplePayload = new byte[sampleBytes];

        using var client = new HttpClient(new AsyncRoutingHandler((req, _) =>
        {
            if (req.RequestUri == missingRange)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(samplePayload)
                });
            }

            if (req.RequestUri == nonBytesUnit)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(samplePayload)
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, sampleBytes - 1, 16384) { Unit = "items" };
                return Task.FromResult(resp);
            }

            if (req.RequestUri == wrongEnd)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(samplePayload)
                };
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, sampleBytes - 2, 16384);
                return Task.FromResult(resp);
            }

            return Task.FromResult(PartialBytesResponse(samplePayload, 16384));
        }));

        var selector = new StartupUpdateMirrorSelector(
            client,
            probeTimeout: TimeSpan.FromSeconds(2),
            earlyExitGrace: TimeSpan.FromMilliseconds(150),
            sampleBytes: sampleBytes,
            timeProvider: new ManualTimeProvider());

        var result = await selector.RankCandidatesAsync(
            [missingRange, nonBytesUnit, wrongEnd, healthy],
            16384,
            TestToken);

        Assert.Equal(healthy, result.OrderedCandidates[0]);
        Assert.True(result.Samples[0].Reachable);
        Assert.All(result.Samples.Skip(1), s => Assert.False(s.Reachable));
    }

    [Fact]
    public async Task RankCandidatesAsync_PropagatesCallerCancellation()
    {
        var m1 = new Uri("https://one.mirror.invalid/setup.exe");
        var m2 = new Uri("https://two.mirror.invalid/setup.exe");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int count = 0;

        using var client = new HttpClient(new AsyncRoutingHandler(async (_, ct) =>
        {
            if (Interlocked.Increment(ref count) == 2)
                started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        var selector = new StartupUpdateMirrorSelector(
            client,
            probeTimeout: TimeSpan.FromSeconds(10),
            earlyExitGrace: TimeSpan.FromSeconds(1),
            sampleBytes: 4096,
            timeProvider: new ManualTimeProvider());

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var task = selector.RankCandidatesAsync([m1, m2], 10000, cts.Token);
        await started.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    private static HttpResponseMessage PartialBytesResponse(byte[] payload, long totalLength)
    {
        var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(payload)
        };
        response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, payload.Length - 1, totalLength);
        return response;
    }

    private sealed class AsyncRoutingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class PartialThenBlockStream(
        byte[] initialChunk,
        TaskCompletionSource? onBlocked = null) : Stream
    {
        private bool sentInitial;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!sentInitial)
            {
                sentInitial = true;
                int n = Math.Min(initialChunk.Length, buffer.Length);
                initialChunk.AsMemory(0, n).CopyTo(buffer);
                return n;
            }
            onBlocked?.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class PartialThenThrowStream(byte[] initialChunk) : Stream
    {
        private bool sentInitial;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!sentInitial)
            {
                sentInitial = true;
                int n = Math.Min(initialChunk.Length, buffer.Length);
                initialChunk.AsMemory(0, n).CopyTo(buffer);
                return ValueTask.FromResult(n);
            }
            throw new IOException("Simulated premature stream reset");
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CountingFullStream(long totalLength) : Stream
    {
        private long served;
        internal long TotalBytesServed => Interlocked.Read(ref served);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => totalLength;
        public override long Position { get => Interlocked.Read(ref served); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long remaining = totalLength - served;
            if (remaining <= 0) return ValueTask.FromResult(0);
            int toCopy = (int)Math.Min(buffer.Length, Math.Min(remaining, 4096));
            buffer[..toCopy].Span.Fill(0x42);
            Interlocked.Add(ref served, toCopy);
            return ValueTask.FromResult(toCopy);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
