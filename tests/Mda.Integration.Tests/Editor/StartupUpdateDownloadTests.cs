// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Mda.App;
using Mda.App.Updates;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class StartupUpdateDownloadTests
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("test installer bytes; never executable");
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public void ConstructionRequiresConsentAndLaunchAndDoesNotTouchNetworkOrDisk()
    {
        using var fixture = new DownloadFixture();
        _ = fixture.Create();
        Assert.Equal(0, fixture.Http.Requests);
        Assert.False(Directory.Exists(fixture.Directory));
        Assert.Throws<ArgumentNullException>(() => new StartupUpdateDownloadUpgradeHandler(fixture.Client,
            null!, (_, _) => Task.FromResult(true)));
        Assert.Throws<ArgumentNullException>(() => new StartupUpdateDownloadUpgradeHandler(fixture.Client,
            (_, _) => Task.FromResult(true), null!));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedDownloadIsOfferedBeforeLaunchAndOnlySuccessfulLaunchRetainsFile(bool includeSize)
    {
        using var fixture = new DownloadFixture();
        var order = new List<string>();
        VerifiedStartupUpdateInstaller? offered = null;
        var progress = new RecordingProgress();
        var handler = fixture.Create(async (installer, token) =>
        {
            order.Add("consent");
            offered = installer;
            Assert.Equal(Payload, await File.ReadAllBytesAsync(installer.Path, token));
            Assert.Equal(Hash(Payload), installer.Sha256);
            Assert.Equal(Payload.LongLength, installer.Size);
            Assert.Equal("0.1.9", installer.Release.Version);
            Assert.EndsWith(".exe", installer.Path);
            Assert.Equal([installer.Path], System.IO.Directory.GetFiles(fixture.Directory));
            return true;
        }, (installer, _) =>
        {
            order.Add("launch");
            Assert.Same(offered, installer);
            return Task.FromResult(true);
        });

        var result = await handler.UpgradeAsync(Release(size: includeSize ? Payload.LongLength : null), progress, TestToken);

        Assert.True(result.InstallerStarted);
        Assert.Equal(["consent", "launch"], order);
        Assert.NotNull(offered);
        Assert.True(File.Exists(offered.Path));
        Assert.Equal(Payload.LongLength, progress.Values[^1].DownloadedBytes);
        Assert.Equal(Payload.LongLength, progress.Values[^1].TotalBytes);
        // The handler has released its launch-time read handle.
        File.Delete(offered.Path);
    }

    [Theory]
    [InlineData("checksum")]
    [InlineData("size-short")]
    [InlineData("size-long")]
    [InlineData("stream-size-short")]
    [InlineData("stream-size-long")]
    [InlineData("budget")]
    [InlineData("empty")]
    [InlineData("http-error")]
    [InlineData("insecure-final-url")]
    public async Task FailedVerificationNeverRequestsConsentOrLaunchesAndDeletesOwnedPartial(string failure)
    {
        using var fixture = new DownloadFixture();
        var release = Release();
        long budget = 1024;
        switch (failure)
        {
            case "checksum": release = Release(hash: new string('0', 64)); break;
            case "size-short": release = Release(size: Payload.LongLength - 1); break;
            case "size-long": release = Release(size: Payload.LongLength + 1); break;
            case "stream-size-short":
            case "stream-size-long":
                fixture.Http.Content = () => new StreamContent(new UnknownLengthStream(Payload));
                release = Release(size: Payload.LongLength + (failure == "stream-size-short" ? -1 : 1));
                break;
            case "budget": budget = Payload.LongLength - 1; break;
            case "empty": fixture.Http.Content = () => new ByteArrayContent([]); break;
            case "http-error": fixture.Http.Status = HttpStatusCode.ServiceUnavailable; break;
            case "insecure-final-url": fixture.Http.FinalUri = new("http://updates.test.invalid/setup.exe"); break;
        }
        var handler = fixture.Create(maximumBytes: budget);

        Assert.False((await handler.UpgradeAsync(release, cancellationToken: TestToken)).InstallerStarted);
        Assert.Equal(0, fixture.ConsentCalls);
        Assert.Equal(0, fixture.LaunchCalls);
        fixture.AssertNoFiles();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("http")]
    [InlineData("credentials")]
    [InlineData("bad-hash")]
    [InlineData("zero-size")]
    [InlineData("over-budget")]
    public async Task InvalidPackageIsRejectedBeforeNetworkOrDisk(string failure)
    {
        using var fixture = new DownloadFixture();
        var release = failure switch
        {
            "missing" => new StartupUpdateRelease("0.1.9", "test"),
            "http" => Release(url: new("http://updates.test.invalid/setup.exe")),
            "credentials" => Release(url: new("https://user:secret@updates.test.invalid/setup.exe")),
            "bad-hash" => Release(hash: "not a SHA256"),
            "zero-size" => Release(size: 0),
            _ => Release(size: 1025)
        };
        var handler = fixture.Create(maximumBytes: 1024);

        Assert.False((await handler.UpgradeAsync(release, cancellationToken: TestToken)).InstallerStarted);
        Assert.Equal(0, fixture.Http.Requests);
        Assert.False(Directory.Exists(fixture.Directory));
        Assert.Equal(0, fixture.ConsentCalls);
        Assert.Equal(0, fixture.LaunchCalls);
    }

    [Fact]
    public async Task UnknownLengthStreamCannotExceedBudgetOrOverwriteUnrelatedFile()
    {
        using var fixture = new DownloadFixture();
        System.IO.Directory.CreateDirectory(fixture.Directory);
        var unrelated = System.IO.Path.Combine(fixture.Directory, "keep.txt");
        await File.WriteAllTextAsync(unrelated, "keep", TestToken);
        fixture.Http.Content = () => new StreamContent(new UnknownLengthStream(Payload));
        var handler = fixture.Create(maximumBytes: Payload.LongLength - 1);

        Assert.False((await handler.UpgradeAsync(Release(), cancellationToken: TestToken)).InstallerStarted);
        Assert.Equal([unrelated], System.IO.Directory.GetFiles(fixture.Directory));
        Assert.Equal("keep", await File.ReadAllTextAsync(unrelated, TestToken));
        Assert.Equal(0, fixture.ConsentCalls);
        Assert.Equal(0, fixture.LaunchCalls);
    }

    [Fact]
    public async Task CancelingDuringStreamRemovesPartialWithoutOfferingInstaller()
    {
        using var fixture = new DownloadFixture();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        fixture.Http.Content = () => new StreamContent(new UnknownLengthStream(Payload));
        var handler = fixture.Create();
        var progress = new RecordingProgress(_ => cancellation.Cancel());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            handler.UpgradeAsync(Release(), progress, cancellation.Token));

        fixture.AssertNoFiles();
        Assert.Equal(0, fixture.ConsentCalls);
        Assert.Equal(0, fixture.LaunchCalls);
    }

    [Fact]
    public async Task DownloadTimeoutNeverOffersInstallerAndCleansPartial()
    {
        var clock = new ManualTimeProvider();
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new DownloadFixture(clock);
        fixture.Http.Content = () => new StreamContent(new BlockingStream(readStarted));

        var checkTask = CheckTimeoutAsync(fixture, TestToken, TimeSpan.FromMilliseconds(50), new FixtureCleanup(clock));
        await readStarted.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        await checkTask;
    }

    [Fact]
    public async Task LockedFileKeepsTheFileAssertionAheadOfCleanupFailures()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Windows sharing violations are required for this check."); return; }
        var clock = new ManualTimeProvider();
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fixture = new DownloadFixture(clock);
        fixture.Http.Content = () => new StreamContent(new BlockingStream(readStarted));

        var checkTask = CheckHeldFileAsync(fixture, TestToken, clock);
        await readStarted.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        await checkTask;
        Assert.False(Directory.Exists(fixture.Directory));
    }

    private static async Task CheckHeldFileAsync(
        DownloadFixture fixture,
        CancellationToken token,
        TimeProvider? innerCleanupClock = null)
    {
        Directory.CreateDirectory(fixture.Directory);
        string path = Path.Combine(fixture.Directory, "held.partial");
        var inner = innerCleanupClock is null ? new FixtureCleanup() : new FixtureCleanup(innerCleanupClock);
        var cleanup = new FixtureCleanup();
        try
        {
            using var reader = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            var error = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(() =>
                CheckTimeoutAsync(fixture, token, TimeSpan.FromMilliseconds(50), inner));
            Assert.Contains(nameof(DownloadFixture.AssertNoFiles), error.StackTrace!);
            var errors = Assert.IsType<List<Exception>>(error.Data["FixtureCleanupErrors"]);
            Assert.Collection(errors, file => Assert.Equal(0x20, Assert.IsType<IOException>(file).HResult & 0xffff),
                directory => Assert.IsType<IOException>(directory));
            Assert.Equal(0, fixture.LaunchCalls);
        }
        catch (Exception error) { cleanup.Record("held file assertions", error); }
        // xUnit can wrap the failure. Transfer ownership separately, after the reader has closed.
        await cleanup.FinishAfterAsync(inner, () =>
        {
            if (!Directory.Exists(fixture.Directory)) return Task.CompletedTask;
            cleanup.Attempt("remove held file", () => File.Delete(path));
            cleanup.Attempt("remove fixture directory", () => Directory.Delete(fixture.Directory));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task HeldFileReaderClosesButDirectoryWaitsForWrappedCancellation()
    {
        var downloadClock = new ManualTimeProvider();
        var cleanupClock = new ManualTimeProvider();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var fixture = new DownloadFixture(downloadClock);
        var stream = new DeferredRead(stop);
        fixture.Http.Content = () => new StreamContent(stream);
        Task retirement;
        try
        {
            var checkTask = CheckHeldFileAsync(fixture, stop.Token, cleanupClock);
            await cleanupClock.WaitForActiveTimerCountAsync(1, TestToken).WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
            cleanupClock.Advance(TimeSpan.FromSeconds(1));

            var wrapper = await Assert.ThrowsAsync<Xunit.Sdk.ThrowsException>(() => checkTask);
            var cancelled = Assert.IsAssignableFrom<OperationCanceledException>(wrapper.InnerException);
            Assert.Equal(stop.Token, cancelled.CancellationToken);
            Assert.IsType<TimeoutException>(Assert.Single(Errors(cancelled)));
            Assert.Empty(Errors(wrapper));
            retirement = Assert.IsAssignableFrom<Task>(wrapper.Data["FixtureRetirement"]);
            Assert.False(retirement.IsCompleted);
            Assert.Equal(2, Directory.GetFiles(fixture.Directory, "*.partial").Length);
            using var reader = File.Open(Path.Combine(fixture.Directory, "held.partial"), FileMode.Open, FileAccess.Read, FileShare.None);
        }
        finally { stream.Resume.TrySetResult(); }

        await retirement.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.False(Directory.Exists(fixture.Directory));
        Assert.Equal(0, fixture.LaunchCalls);
    }

    private static List<Exception> Errors(Exception error) =>
        Assert.IsType<List<Exception>>(error.Data["FixtureCleanupErrors"]);

    [Fact]
    public async Task NestedCleanupKeepsPriorAndLateFailuresOnTheOriginalException()
    {
        var clock = new ManualTimeProvider();
        var primary = new IOException();
        var inner = new FixtureCleanup(clock);
        var outer = new FixtureCleanup(clock);
        var prior = new IOException();
        var next = new IOException();
        var late = new IOException();
        var owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inner.Record("body", primary);
        inner.Record("previous", prior);

        var innerFinish = inner.FinishAsync(owner.Task, () => throw late);
        await clock.WaitForActiveTimerCountAsync(1, TestToken).WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Same(primary, await Assert.ThrowsAsync<IOException>(() => innerFinish));
        var pending = Assert.IsAssignableFrom<Task>(primary.Data["FixtureRetirement"]);
        try
        {
            outer.Record("nested", primary);
            Assert.Same(primary, await Assert.ThrowsAsync<IOException>(() =>
                outer.FinishAsync(Task.FromException(prior), () => throw next)));
        }
        finally { owner.TrySetResult(); }

        await pending.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.Collection(Errors(primary), e => Assert.Same(prior, e), e => Assert.IsType<TimeoutException>(e),
            e => Assert.Same(next, e), e => Assert.Same(late, e));
    }

    [Fact]
    public async Task OwnerAndReleaseKeepAllFaultsInTaskOrderWithoutFlattening()
    {
        var first = new IOException();
        var second = new IOException();
        var third = new IOException();
        var explicitGroup = new AggregateException(first, second);
        var cleanup = new FixtureCleanup();
        var owner = Task.WhenAll(Task.FromException(first), Task.FromException(second));
        var release = Task.WhenAll(Task.FromException(second), Task.FromException(third), Task.FromException(explicitGroup));
        Assert.Same(first, await Assert.ThrowsAsync<IOException>(() => cleanup.FinishAsync(owner, () => release)));
        Assert.Equal([second, third, explicitGroup], Errors(first));
        Assert.Equal([first, second], explicitGroup.InnerExceptions);

        var releaseOnly = new FixtureCleanup();
        Assert.Same(second, await Assert.ThrowsAsync<IOException>(() =>
            releaseOnly.FinishAsync(null, () => release)));
        Assert.Equal([third, explicitGroup], Errors(second));
    }

    [Fact]
    public async Task LateCompletionCannotReplaceWaitFailureOrReleaseFilesEarly()
    {
        var clock = new ManualTimeProvider();
        var fixture = new DownloadFixture();
        var cleanup = new FixtureCleanup(clock);
        Directory.CreateDirectory(fixture.Directory);
        string path = Path.Combine(fixture.Directory, "pending.partial");
        var owner = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = new TimeoutException();
        cleanup.Record("wait", original);
        int releases = 0;
        Task finishing;
        try
        {
            using var writer = File.Create(path);
            finishing = cleanup.FinishAsync(owner.Task, () =>
            {
                releases++;
                fixture.Dispose();
                return Task.CompletedTask;
            });
            await clock.WaitForActiveTimerCountAsync(1, TestToken).WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
            Assert.Equal(0, releases);
            Assert.True(File.Exists(path));
        }
        finally { owner.TrySetResult(); }
        Assert.Same(original, await Assert.ThrowsAsync<TimeoutException>(() => finishing.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken)));
        Assert.Equal(1, releases);
        Assert.False(Directory.Exists(fixture.Directory));
    }

    [Fact]
    public async Task CancelledWaitLeavesThePendingHandlerInChargeOfItsPartialFile()
    {
        var downloadClock = new ManualTimeProvider();
        var cleanupClock = new ManualTimeProvider();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var fixture = new DownloadFixture(downloadClock);
        var stream = new DeferredRead(stop);
        fixture.Http.Content = () => new StreamContent(stream);
        Task retirement;
        try
        {
            var checkTask = CheckTimeoutAsync(fixture, stop.Token, TimeSpan.FromSeconds(3), new FixtureCleanup(cleanupClock));
            await cleanupClock.WaitForActiveTimerCountAsync(1, TestToken).WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
            cleanupClock.Advance(TimeSpan.FromSeconds(1));

            var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checkTask);
            Assert.Equal(stop.Token, failure.CancellationToken);
            retirement = Assert.IsAssignableFrom<Task>(failure.Data["FixtureRetirement"]);
            Assert.False(retirement.IsCompleted);
            Assert.IsType<TimeoutException>(Assert.Single(
                Assert.IsType<List<Exception>>(failure.Data["FixtureCleanupErrors"])));
            Assert.Single(Directory.GetFiles(fixture.Directory, "*.partial"));
        }
        finally { stream.Resume.TrySetResult(); }

        await retirement.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.False(Directory.Exists(fixture.Directory));
        Assert.Equal(0, fixture.LaunchCalls);
    }

    private sealed class DeferredRead(CancellationTokenSource stop) : UnknownLengthStream([])
    {
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            stop.Cancel();
            await Resume.Task;
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }
    }

    private static async Task CheckTimeoutAsync(DownloadFixture fixture, CancellationToken token,
        TimeSpan downloadTimeout, FixtureCleanup cleanup)
    {
        var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<StartupUpdateUpgradeResult>? download = null;
        Task<StartupUpdateUpgradeResult>? wait = null;
        try
        {
            var handler = fixture.Create(downloadTimeout: downloadTimeout);
            download = handler.UpgradeAsync(Release(), cancellationToken: stop.Token);
            wait = download.WaitAsync(ManualTimeProvider.SafeWaitTimeout, token);
            Assert.False((await wait).InstallerStarted);

            fixture.AssertNoFiles();
            Assert.Equal(0, fixture.ConsentCalls);
            Assert.Equal(0, fixture.LaunchCalls);
        }
        catch (Exception error)
        {
            cleanup.Record($"download wait {wait?.Status}, download {download?.Status}", error);
            if (download is { IsCompleted: false }) cleanup.Attempt("cancel download", stop.Cancel);
        }
        await cleanup.FinishAsync(download, () =>
        {
            cleanup.Attempt("token source", stop.Dispose);
            fixture.Close(cleanup.Attempt);
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("consent-failure")]
    [InlineData("launch-false")]
    [InlineData("launch-failure")]
    public async Task RejectedConsentOrFailedLaunchDeletesVerifiedFile(string outcome)
    {
        using var fixture = new DownloadFixture();
        var launches = 0;
        var handler = fixture.Create((_, _) => outcome == "consent-failure" ?
            Task.FromException<bool>(new InvalidOperationException()) : Task.FromResult(outcome != "reject"), (_, _) =>
        {
            launches++;
            return outcome == "launch-failure" ? Task.FromException<bool>(new InvalidOperationException()) : Task.FromResult(false);
        });

        Assert.False((await handler.UpgradeAsync(Release(), cancellationToken: TestToken)).InstallerStarted);

        Assert.Equal(outcome.StartsWith("launch", StringComparison.Ordinal) ? 1 : 0, launches);
        fixture.AssertNoFiles();
    }

    [Fact]
    public async Task CancellationWhileConsentIsOpenPreventsLaunchAndDeletesVerifiedFile()
    {
        using var fixture = new DownloadFixture();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var handler = fixture.Create((_, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(true);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            handler.UpgradeAsync(Release(), cancellationToken: cancellation.Token));

        Assert.Equal(0, fixture.LaunchCalls);
        fixture.AssertNoFiles();
    }

    [Fact]
    public async Task VerifiedInstallerCannotBeModifiedWhileConsentOrLaunchRunsOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var fixture = new DownloadFixture();
        var consents = 0;
        var launches = 0;
        var handler = fixture.Create((installer, _) =>
        {
            consents++;
            Assert.Throws<IOException>(() => File.WriteAllBytes(installer.Path, [0]));
            return Task.FromResult(true);
        }, (installer, _) =>
        {
            launches++;
            Assert.Throws<IOException>(() => File.Delete(installer.Path));
            return Task.FromResult(false);
        });

        Assert.False((await handler.UpgradeAsync(Release(), cancellationToken: TestToken)).InstallerStarted);
        Assert.Equal(1, consents);
        Assert.Equal(1, launches);
        fixture.AssertNoFiles();
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static StartupUpdateRelease Release(long? size = null, string? hash = null, Uri? url = null) => new(
        "0.1.9", "test update", Package: new(url ?? new("https://updates.test.invalid/setup.exe"), hash ?? Hash(Payload), size));

    private sealed class DownloadFixture : IDisposable
    {
        private readonly TimeProvider timeProvider;
        internal string Directory { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mda-download-tests-" + Guid.NewGuid().ToString("N"));
        internal StubHttpHandler Http { get; } = new();
        internal HttpClient Client { get; }
        internal int ConsentCalls { get; private set; }
        internal int LaunchCalls { get; private set; }
        internal DownloadFixture(TimeProvider? timeProvider = null)
        {
            this.timeProvider = timeProvider ?? TimeProvider.System;
            Client = new(Http);
        }
        internal StartupUpdateDownloadUpgradeHandler Create(
            Func<VerifiedStartupUpdateInstaller, CancellationToken, Task<bool>>? consent = null,
            Func<VerifiedStartupUpdateInstaller, CancellationToken, Task<bool>>? launch = null,
            long maximumBytes = 1024, TimeSpan? downloadTimeout = null) => new(Client,
                consent ?? ((_, _) => { ConsentCalls++; return Task.FromResult(false); }),
                launch ?? ((_, _) => { LaunchCalls++; return Task.FromResult(true); }),
                Directory, maximumBytes, downloadTimeout,
                resolveCandidateUrls: null, idleTimeout: null, resolveCandidateUrlsAsync: null,
                timeProvider: timeProvider);
        internal void AssertNoFiles() => Assert.True(!System.IO.Directory.Exists(Directory) ||
            System.IO.Directory.GetFiles(Directory).Length == 0);
        public void Dispose() => Close(static (_, action) => action());

        internal void Close(Action<string, Action> attempt)
        {
            attempt("client", Client.Dispose);
            if (!System.IO.Directory.Exists(Directory)) return;
            foreach (var file in System.IO.Directory.GetFiles(Directory))
                attempt("file", () => File.Delete(file));
            attempt("directory", () => System.IO.Directory.Delete(Directory));
        }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        internal int Requests { get; private set; }
        internal Func<HttpContent> Content { get; set; } = () => new ByteArrayContent(Payload);
        internal HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        internal Uri? FinalUri { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(Status) { Content = Content(),
                RequestMessage = FinalUri is null ? request : new HttpRequestMessage(HttpMethod.Get, FinalUri) });
        }
    }

    private sealed class RecordingProgress(Action<StartupUpdateProgress>? report = null) : IProgress<StartupUpdateProgress>
    {
        internal List<StartupUpdateProgress> Values { get; } = [];
        public void Report(StartupUpdateProgress value) { Values.Add(value); report?.Invoke(value); }
    }

    private class UnknownLengthStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream input = new(bytes);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => input.ReadAsync(buffer, cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) input.Dispose(); base.Dispose(disposing); }
    }

    private sealed class BlockingStream(TaskCompletionSource? onReadStarted = null) : UnknownLengthStream([])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            onReadStarted?.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task InstallerDownloadFallsBackToMirrorWhenPrimaryFails()
    {
        byte[] payload = "valid-installer-binary-content"u8.ToArray();
        string sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));
        var primary = new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.6.0-Inside/MDA-0.6.0-Inside-win-x64-setup.exe");
        var mirror = new Uri($"https://ghfast.top/{primary.AbsoluteUri}");
        var requested = new List<Uri>();

        using var client = new HttpClient(new DelegateHandler(req =>
        {
            requested.Add(req.RequestUri!);
            if (req.RequestUri == primary) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (req.RequestUri == mirror) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var downloadDir = Path.Combine(Path.GetTempPath(), "mda-upd-mirror-" + Guid.NewGuid().ToString("N"));
        try
        {
            var launched = false;
            var sut = new StartupUpdateDownloadUpgradeHandler(
                client,
                (_, _) => Task.FromResult(true),
                (verified, _) =>
                {
                    launched = verified.Sha256.Equals(sha256, StringComparison.OrdinalIgnoreCase) && File.Exists(verified.Path);
                    return Task.FromResult(true);
                },
                downloadDir,
                resolveCandidateUrls: _ => [primary, mirror]);

            var release = new StartupUpdateRelease(
                "0.6.0-Inside",
                "Mirror test",
                new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"),
                new StartupUpdatePackage(primary, sha256, payload.Length));

            var result = await sut.UpgradeAsync(release, cancellationToken: TestContext.Current.CancellationToken);

            Assert.True(result.InstallerStarted);
            Assert.True(launched);
            Assert.Equal([primary, mirror], requested);
        }
        finally
        {
            if (Directory.Exists(downloadDir)) Directory.Delete(downloadDir, true);
        }
    }

    [Fact]
    public async Task InstallerDownloadRetriesNextMirrorWhenPreviousCandidateIsCorrupted()
    {
        byte[] payload = "clean-installer-binary-content"u8.ToArray();
        byte[] corrupt = "corrupted-installer-payload-xx"u8.ToArray();
        string sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));
        var primary = new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.6.0-Inside/MDA-0.6.0-Inside-win-x64-setup.exe");
        var badMirror = new Uri($"https://ghfast.top/{primary.AbsoluteUri}");
        var goodMirror = new Uri($"https://gh-proxy.org/{primary.AbsoluteUri}");

        var requested = new List<Uri>();
        using var client = new HttpClient(new DelegateHandler(req =>
        {
            requested.Add(req.RequestUri!);
            if (req.RequestUri == badMirror) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupt) };
            if (req.RequestUri == goodMirror) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }));

        var downloadDir = Path.Combine(Path.GetTempPath(), "mda-upd-corrupt-" + Guid.NewGuid().ToString("N"));
        try
        {
            var confirmed = false;
            byte[]? confirmedBytes = null;
            var sut = new StartupUpdateDownloadUpgradeHandler(
                client,
                async (verified, ct) =>
                {
                    confirmed = true;
                    confirmedBytes = await File.ReadAllBytesAsync(verified.Path, ct);
                    return false;
                },
                (_, _) => Task.FromResult(true),
                downloadDir,
                resolveCandidateUrls: _ => [primary, badMirror, goodMirror]);

            var release = new StartupUpdateRelease(
                "0.6.0-Inside",
                "Retry test",
                new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"),
                new StartupUpdatePackage(primary, sha256, payload.Length));

            var result = await sut.UpgradeAsync(release, cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.InstallerStarted);
            Assert.True(confirmed);
            Assert.Equal([primary, badMirror, goodMirror], requested);
            Assert.Equal(payload, confirmedBytes);
            Assert.Empty(Directory.EnumerateFiles(downloadDir));
        }
        finally
        {
            if (Directory.Exists(downloadDir)) Directory.Delete(downloadDir, true);
        }
    }

    [Fact]
    public async Task InstallerDownloadFailsOverWhenFirstCandidateStalls()
    {
        byte[] payload = "stalled-primary-mirror-succeeds"u8.ToArray();
        string sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(payload));
        var primary = new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.6.0-Inside/MDA-0.6.0-Inside-win-x64-setup.exe");
        var mirror = new Uri($"https://ghfast.top/{primary.AbsoluteUri}");
        var requested = new List<Uri>();

        var clock = new ManualTimeProvider();
        var primaryStalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new DelegateHandler(req =>
        {
            requested.Add(req.RequestUri!);
            if (req.RequestUri == primary) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BlockingStream(primaryStalled)) };
            if (req.RequestUri == mirror) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var downloadDir = Path.Combine(Path.GetTempPath(), "mda-upd-stall-" + Guid.NewGuid().ToString("N"));
        try
        {
            var launched = false;
            var sut = new StartupUpdateDownloadUpgradeHandler(
                client,
                (_, _) => Task.FromResult(true),
                (_, _) => { launched = true; return Task.FromResult(true); },
                downloadDir,
                StartupUpdateDownloadUpgradeHandler.DefaultMaximumPackageBytes,
                downloadTimeout: TimeSpan.FromSeconds(5),
                resolveCandidateUrls: _ => [primary, mirror],
                idleTimeout: TimeSpan.FromMilliseconds(50),
                resolveCandidateUrlsAsync: null,
                timeProvider: clock);

            var release = new StartupUpdateRelease(
                "0.6.0-Inside",
                "Stall failover",
                new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"),
                new StartupUpdatePackage(primary, sha256, payload.Length));

            var upgradeTask = sut.UpgradeAsync(release, cancellationToken: TestContext.Current.CancellationToken);
            await primaryStalled.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
            clock.Advance(TimeSpan.FromMilliseconds(50));

            var result = await upgradeTask.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);

            Assert.True(result.InstallerStarted);
            Assert.True(launched);
            Assert.Equal([primary, mirror], requested);
        }
        finally
        {
            if (Directory.Exists(downloadDir)) Directory.Delete(downloadDir, true);
        }
    }

    [Fact]
    public async Task InstallerDownloadUsesAsyncRankedMirrorsReportsSourceAndFallsBackWhenFirstFails()
    {
        byte[] payload = "ranked-mirror-installer-binary"u8.ToArray();
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        var primary = new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.6.0-Inside/MDA-0.6.0-Inside-win-x64-setup.exe");
        var fastestMirror = new Uri($"https://edgeone.gh-proxy.org/{primary.AbsoluteUri}");
        var secondMirror = new Uri($"https://gh-proxy.org/{primary.AbsoluteUri}");
        var requested = new List<Uri>();

        using var client = new HttpClient(new DelegateHandler(req =>
        {
            requested.Add(req.RequestUri!);
            if (req.RequestUri == fastestMirror) return new HttpResponseMessage(HttpStatusCode.BadGateway);
            if (req.RequestUri == secondMirror) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var downloadDir = Path.Combine(Path.GetTempPath(), "mda-upd-ranked-" + Guid.NewGuid().ToString("N"));
        var progress = new RecordingProgress();
        try
        {
            var launched = false;
            var sut = new StartupUpdateDownloadUpgradeHandler(
                client,
                (_, _) => Task.FromResult(true),
                (_, _) => { launched = true; return Task.FromResult(true); },
                downloadDir,
                resolveCandidateUrls: _ => [primary],
                resolveCandidateUrlsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([fastestMirror, secondMirror, primary]));

            var release = new StartupUpdateRelease(
                "0.6.0-Inside",
                "Ranked test",
                new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"),
                new StartupUpdatePackage(primary, sha256, payload.Length));

            var result = await sut.UpgradeAsync(release, progress, TestToken);

            Assert.True(result.InstallerStarted);
            Assert.True(launched);
            Assert.Equal([fastestMirror, secondMirror], requested);
            Assert.NotEmpty(progress.Values);
            Assert.Equal(secondMirror, progress.Values[^1].SourceUri);
        }
        finally
        {
            if (Directory.Exists(downloadDir)) Directory.Delete(downloadDir, true);
        }
    }

    [Fact]
    public async Task InstallerDownloadFallsBackToSyncCandidatesWhenAsyncResolverThrows()
    {
        byte[] payload = "fallback-sync-resolver-content"u8.ToArray();
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        var primary = new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.6.0-Inside/MDA-0.6.0-Inside-win-x64-setup.exe");
        var syncMirror = new Uri($"https://ghfast.top/{primary.AbsoluteUri}");
        var requested = new List<Uri>();

        using var client = new HttpClient(new DelegateHandler(req =>
        {
            requested.Add(req.RequestUri!);
            if (req.RequestUri == syncMirror) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var downloadDir = Path.Combine(Path.GetTempPath(), "mda-upd-syncfb-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sut = new StartupUpdateDownloadUpgradeHandler(
                client,
                (_, _) => Task.FromResult(true),
                (_, _) => Task.FromResult(true),
                downloadDir,
                resolveCandidateUrls: _ => [syncMirror],
                resolveCandidateUrlsAsync: (_, _) => Task.FromException<IReadOnlyList<Uri>>(new HttpRequestException("probe failed")));

            var release = new StartupUpdateRelease(
                "0.6.0-Inside",
                "Fallback test",
                new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"),
                new StartupUpdatePackage(primary, sha256, payload.Length));

            var result = await sut.UpgradeAsync(release, cancellationToken: TestToken);

            Assert.True(result.InstallerStarted);
            Assert.Equal([syncMirror], requested);
        }
        finally
        {
            if (Directory.Exists(downloadDir)) Directory.Delete(downloadDir, true);
        }
    }

    [Fact]
    public async Task InstallerDownloadTimesOutWhenUnresponsiveAsyncResolverHangs()
    {
        byte[] payload = "unused"u8.ToArray();
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        var primary = new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.6.0-Inside/MDA-0.6.0-Inside-win-x64-setup.exe");
        var clock = new ManualTimeProvider();
        var resolverStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<IReadOnlyList<Uri>>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var client = new HttpClient(new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));
        var downloadDir = Path.Combine(Path.GetTempPath(), "mda-upd-res-to-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sut = new StartupUpdateDownloadUpgradeHandler(
                client,
                (_, _) => Task.FromResult(true),
                (_, _) => Task.FromResult(true),
                downloadDir,
                StartupUpdateDownloadUpgradeHandler.DefaultMaximumPackageBytes,
                downloadTimeout: TimeSpan.FromMilliseconds(80),
                resolveCandidateUrls: null,
                idleTimeout: null,
                resolveCandidateUrlsAsync: (_, _) =>
                {
                    resolverStarted.TrySetResult();
                    return pending.Task;
                },
                timeProvider: clock);

            var release = new StartupUpdateRelease(
                "0.6.0-Inside",
                "Hung resolver",
                new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"),
                new StartupUpdatePackage(primary, sha256, payload.Length));

            var upgradeTask = sut.UpgradeAsync(release, cancellationToken: TestToken);
            await resolverStarted.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
            clock.Advance(TimeSpan.FromMilliseconds(80));

            var result = await upgradeTask.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);

            Assert.False(result.InstallerStarted);
            Assert.Contains("timed out", result.Message, StringComparison.OrdinalIgnoreCase);
            pending.SetException(new TimeoutException("late resolver completion"));
        }
        finally
        {
            if (Directory.Exists(downloadDir)) Directory.Delete(downloadDir, true);
        }
    }

    [Fact]
    public async Task InstallerDownloadFallsBackToSyncCandidatesWhenAsyncResolverOnlyReturnsHttp()
    {
        byte[] payload = "http-filtered-fallback-content"u8.ToArray();
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(payload));
        var primary = new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.6.0-Inside/MDA-0.6.0-Inside-win-x64-setup.exe");
        var insecureMirror = new Uri("http://insecure.mirror.invalid/setup.exe");
        var syncMirror = new Uri($"https://ghfast.top/{primary.AbsoluteUri}");
        var requested = new List<Uri>();

        using var client = new HttpClient(new DelegateHandler(req =>
        {
            requested.Add(req.RequestUri!);
            if (req.RequestUri == syncMirror) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));

        var downloadDir = Path.Combine(Path.GetTempPath(), "mda-upd-httpfb-" + Guid.NewGuid().ToString("N"));
        try
        {
            var sut = new StartupUpdateDownloadUpgradeHandler(
                client,
                (_, _) => Task.FromResult(true),
                (_, _) => Task.FromResult(true),
                downloadDir,
                resolveCandidateUrls: _ => [syncMirror],
                resolveCandidateUrlsAsync: (_, _) => Task.FromResult<IReadOnlyList<Uri>>([insecureMirror]));

            var release = new StartupUpdateRelease(
                "0.6.0-Inside",
                "Filtered async fallback test",
                new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"),
                new StartupUpdatePackage(primary, sha256, payload.Length));

            var result = await sut.UpgradeAsync(release, cancellationToken: TestToken);

            Assert.True(result.InstallerStarted);
            Assert.Equal([syncMirror], requested);
        }
        finally
        {
            if (Directory.Exists(downloadDir)) Directory.Delete(downloadDir, true);
        }
    }

    [Fact]
    public void FormatDownloadProgressMessageHandlesRelativeSourceUriSafely()
    {
        var relativeMessage = EditorStartupApplication.FormatDownloadProgressMessage(
            512 * 1024,
            1024 * 1024,
            new Uri("setup.exe", UriKind.Relative));
        Assert.DoesNotContain("Mda.Text.", relativeMessage);

        var mirrorMessage = EditorStartupApplication.FormatDownloadProgressMessage(
            512 * 1024,
            1024 * 1024,
            new Uri("https://gh-proxy.org/https://github.com/setup.exe"));
        Assert.Contains("gh-proxy.org", mirrorMessage, StringComparison.Ordinal);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
