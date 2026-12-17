// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Mda.App.Updates;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class StartupUpdateServiceTests
{
    private static readonly Uri Feed = new("https://updates.test.invalid/feed.json");
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DisabledConfigurationDoesNotCreateSourceOrTouchSkipStore()
    {
        var store = new MemorySkipStore { FailOnAccess = true };
        var service = new StartupUpdateService(new(), "0.1.8", () => throw new InvalidOperationException(), store);
        Assert.False(service.IsConfigured);
        var task = service.CheckAsync(TestToken);
        Assert.True(task.IsCompletedSuccessfully);
        Assert.Equal(StartupUpdateStatus.Disabled, (await task).Status);
        await service.SkipVersionAsync("0.1.9", TestToken);
        Assert.Equal(0, store.Accesses);
    }

    [Theory]
    [InlineData("0.1.9", "0.1.8", StartupUpdateStatus.Available)]
    [InlineData("0.1.10", "0.1.9", StartupUpdateStatus.Available)]
    [InlineData("0.1.8.0", "0.1.8", StartupUpdateStatus.NoUpdate)]
    [InlineData("0.1.7", "0.1.8", StartupUpdateStatus.NoUpdate)]
    [InlineData("0.1.9-rc.2", "0.1.9-rc.1", StartupUpdateStatus.Available)]
    [InlineData("0.1.9-rc.2", "0.1.9", StartupUpdateStatus.NoUpdate)]
    [InlineData("0.1.9", "0.1.9-rc.2", StartupUpdateStatus.Available)]
    [InlineData("0.1.9+build.2", "0.1.9+build.1", StartupUpdateStatus.NoUpdate)]
    public async Task OnlyNewerVersionsAreOffered(string remote, string current, StartupUpdateStatus expected)
    {
        var result = await Create(new(remote, "新版修复模型更换。"), current).CheckAsync(TestToken);
        Assert.Equal(expected, result.Status);
        if (expected == StartupUpdateStatus.Available)
        {
            Assert.Equal(remote, result.Release!.Version);
            Assert.Equal("新版修复模型更换。", result.Release.Summary);
        }
    }

    [Fact]
    public async Task SkippingOneVersionPersistsAcrossInstancesAndStillOffersTheNextVersion()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mda-update-tests-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "skip.txt");
        try
        {
            var first = Create(new("0.1.9", "first"), store: new FileStartupUpdateSkipStore(path));
            await first.SkipVersionAsync("0.1.9", TestToken);
            var reopened = Create(new("0.1.9+rebuild", "same"), store: new FileStartupUpdateSkipStore(path));
            Assert.Equal(StartupUpdateStatus.SkippedVersion, (await reopened.CheckAsync(TestToken)).Status);
            var next = Create(new("0.1.10", "next"), store: new FileStartupUpdateSkipStore(path));
            Assert.Equal(StartupUpdateStatus.Available, (await next.CheckAsync(TestToken)).Status);
            Assert.Equal("0.1.9", await File.ReadAllTextAsync(path, TestToken));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task NonCooperativeSourceTimesOutAndLateFailureDoesNotEscape()
    {
        var clock = new ManualTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<StartupUpdateRelease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new StartupUpdateService(
            new() { Endpoint = Feed, CheckTimeout = TimeSpan.FromMilliseconds(30) },
            "0.1.8",
            () => new StubSource(_ =>
            {
                started.TrySetResult();
                return pending.Task;
            }),
            new MemorySkipStore(),
            clock);

        var check = service.CheckAsync(TestToken);
        await started.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        await clock.WaitForActiveTimerCountAsync(2, TestToken).WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        clock.Advance(TimeSpan.FromMilliseconds(30));

        var result = await check.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.Equal(StartupUpdateStatus.TimedOut, result.Status);
        pending.SetException(new HttpRequestException("late failure"));
    }

    [Fact]
    public async Task SourceBlockingBeforeReturningItsTaskCannotBlockStartup()
    {
        var clock = new ManualTimeProvider();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new StartupUpdateService(
            new() { Endpoint = Feed, CheckTimeout = TimeSpan.FromMilliseconds(30) },
            "0.1.8",
            () => new StubSource(_ =>
            {
                entered.TrySetResult();
                release.Wait(TestToken);
                returned.TrySetResult();
                return Task.FromResult<StartupUpdateRelease?>(null);
            }),
            new MemorySkipStore(),
            clock);
        try
        {
            Assert.True(service.IsConfigured);
            var check = service.CheckAsync(TestToken);
            await entered.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
            await clock.WaitForActiveTimerCountAsync(2, TestToken).WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
            Assert.False(check.IsCompleted);

            clock.Advance(TimeSpan.FromMilliseconds(30));

            Assert.Equal(StartupUpdateStatus.TimedOut,
                (await check.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken)).Status);
        }
        finally { release.Set(); }
        await returned.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
    }

    [Fact]
    public async Task ClosingStartupCancelsEvenWhenSourceIgnoresCancellation()
    {
        var clock = new ManualTimeProvider();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<StartupUpdateRelease?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var service = new StartupUpdateService(
            new() { Endpoint = Feed },
            "0.1.8",
            () => new StubSource(_ =>
            {
                started.SetResult();
                return pending.Task;
            }),
            new MemorySkipStore(),
            clock);
        var check = service.CheckAsync(cancellation.Token);
        await started.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
        pending.SetResult(new("0.1.9", "late"));
    }

    [Fact]
    public async Task NetworkFailureContinuesStartupWithoutChangingSkipState()
    {
        var store = new MemorySkipStore();
        var service = new StartupUpdateService(new() { Endpoint = Feed }, "0.1.8",
            () => new StubSource(_ => Task.FromException<StartupUpdateRelease?>(new HttpRequestException())), store);
        Assert.Equal(StartupUpdateStatus.Unavailable, (await service.CheckAsync(TestToken)).Status);
        Assert.Equal(0, store.Accesses);
    }

    [Theory]
    [InlineData("")]
    [InlineData("later")]
    [InlineData("0.1.9-rc..1")]
    [InlineData("0.1.9-01")]
    public async Task InvalidVersionsAreIgnored(string version) => Assert.Equal(StartupUpdateStatus.InvalidMetadata,
        (await Create(new(version, "summary")).CheckAsync(TestToken)).Status);

    [Fact]
    public async Task ReleaseSummaryIsPlainTextWithControlCharactersRemovedAndLengthCapped()
    {
        var release = new StartupUpdateRelease("0.1.9", "<b>literal text</b>\0\n" + new string('x', 5000));
        var result = await Create(release).CheckAsync(TestToken);
        Assert.StartsWith("<b>literal text</b>\n", result.Release!.Summary);
        Assert.Equal(StartupUpdateOptions.MaximumSummaryCharacters, result.Release.Summary.Length);
        Assert.DoesNotContain('\0', result.Release.Summary);
    }

    [Fact]
    public async Task JsonFeedOnlyReadsMetadataAndAcceptsPackageForFutureUpgradeHandler()
    {
        var handler = new ResponseHandler("""
            {"version":"0.1.9","summary":"Fixes","releasePage":"https://updates.test.invalid/release",
             "package":{"url":"https://updates.test.invalid/setup.exe","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","size":123}}
            """);
        using var client = new HttpClient(handler);
        var source = new JsonStartupUpdateMetadataSource(client);
        var result = await new StartupUpdateService(new() { Endpoint = Feed }, "0.1.8", () => source,
            new MemorySkipStore()).CheckAsync(TestToken);
        Assert.Equal(StartupUpdateStatus.Available, result.Status);
        Assert.Equal(123L, result.Release!.Package!.Size);
        Assert.Equal("/setup.exe", result.Release.Package.Url.AbsolutePath);
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData("{bad json")]
    [InlineData("{\"version\":\"0.1.9\",\"summary\":null}")]
    [InlineData("{\"version\":\"0.1.9\",\"summary\":\"ok\",\"releasePage\":\"file:///setup.exe\"}")]
    public async Task InvalidJsonMetadataDoesNotOfferUpgrade(string json)
    {
        using var client = new HttpClient(new ResponseHandler(json));
        var result = await new StartupUpdateService(new() { Endpoint = Feed }, "0.1.8",
            () => new JsonStartupUpdateMetadataSource(client), new MemorySkipStore()).CheckAsync(TestToken);
        Assert.Equal(StartupUpdateStatus.InvalidMetadata, result.Status);
    }

    [Fact]
    public async Task OversizedFeedIsRejectedBeforeParsing()
    {
        using var client = new HttpClient(new ResponseHandler(new string('x', StartupUpdateOptions.MaximumFeedBytes + 1)));
        var result = await new StartupUpdateService(new() { Endpoint = Feed }, "0.1.8",
            () => new JsonStartupUpdateMetadataSource(client), new MemorySkipStore()).CheckAsync(TestToken);
        Assert.Equal(StartupUpdateStatus.InvalidMetadata, result.Status);
    }

    private static StartupUpdateService Create(StartupUpdateRelease release, string current = "0.1.8",
        IStartupUpdateSkipStore? store = null) => new(new() { Endpoint = Feed }, current,
            () => new StubSource(_ => Task.FromResult<StartupUpdateRelease?>(release)), store ?? new MemorySkipStore());

    private sealed class StubSource(Func<CancellationToken, Task<StartupUpdateRelease?>> get) : IStartupUpdateMetadataSource
    {
        public Task<StartupUpdateRelease?> GetLatestAsync(Uri endpoint, CancellationToken cancellationToken) => get(cancellationToken);
    }

    private sealed class MemorySkipStore : IStartupUpdateSkipStore
    {
        public int Accesses { get; private set; }
        public bool FailOnAccess { get; init; }
        private string? version;
        public Task<string?> ReadAsync(CancellationToken cancellationToken)
        {
            Accesses++;
            if (FailOnAccess) throw new InvalidOperationException();
            return Task.FromResult(version);
        }
        public Task WriteAsync(string value, CancellationToken cancellationToken)
        {
            Accesses++;
            if (FailOnAccess) throw new InvalidOperationException();
            version = value;
            return Task.CompletedTask;
        }
    }

    private sealed class ResponseHandler(string content) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(content, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task GitHubReleaseMetadataParsesInsidePrereleaseAndSkipsDrafts()
    {
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var json = $$"""
            [
              {
                "tag_name": "v0.9.0-Inside",
                "html_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.9.0-Inside",
                "draft": true,
                "prerelease": true,
                "body": "Draft release should be ignored",
                "assets": [
                  {
                    "name": "MDA-0.9.0-Inside-win-x64-setup.exe",
                    "browser_download_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.9.0-Inside/MDA-0.9.0-Inside-win-x64-setup.exe",
                    "size": 4096,
                    "digest": "sha256:{{hash}}"
                  }
                ]
              },
              {
                "tag_name": "v0.5.2-Inside",
                "html_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.5.2-Inside",
                "draft": false,
                "prerelease": true,
                "body": "Inside fixes",
                "assets": [
                  {
                    "name": "MDA-0.5.2-Inside-win-x64-setup.exe",
                    "browser_download_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.5.2-Inside/MDA-0.5.2-Inside-win-x64-setup.exe",
                    "size": 4096,
                    "digest": "sha256:{{hash}}"
                  }
                ]
              }
            ]
            """;

        var options = StartupUpdateConfiguration.CreateProductionOptions();
        using var client = new HttpClient(new ResponseHandler(json));
        var service = new StartupUpdateService(
            options,
            "0.5.1-Inside",
            () => new GitHubReleaseUpdateMetadataSource(client, options, "x64"));

        var result = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(StartupUpdateStatus.Available, result.Status);
        Assert.NotNull(result.Release);
        Assert.Equal("0.5.2-Inside", result.Release.Version);
        Assert.EndsWith("/MDA-0.5.2-Inside-win-x64-setup.exe", result.Release.Package?.Url.AbsoluteUri);
        Assert.Equal(hash, result.Release.Package?.Sha256);
    }

    [Fact]
    public async Task GitHubReleaseMetadataFallsBackToMirrorAtomAndChecksumsWhenPrimaryFails()
    {
        const string hash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        const string atomXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <id>tag:github.com,2008:Repository/1/v0.6.0-Inside</id>
                <link rel="alternate" type="text/html" href="https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"/>
                <title>v0.6.0-Inside</title>
                <content type="html">&lt;p&gt;Mirror fallback &lt;strong&gt;works&lt;/strong&gt;.&lt;/p&gt;</content>
              </entry>
            </feed>
            """;
        var requestedUris = new ConcurrentQueue<string>();
        var handler = new RoutingHandler(request =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            requestedUris.Enqueue(url);

            if (url.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (url.Equals("https://github.com/luochenYukitsune/miku-dance-advance/releases.atom", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            if (url.Equals("https://gh-proxy.org/https://github.com/luochenYukitsune/miku-dance-advance/releases.atom", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(atomXml, Encoding.UTF8, "application/atom+xml") };
            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{hash} *MDA-0.6.0-Inside-win-x64-setup.exe\n", Encoding.UTF8, "text/plain")
                };
            if (request.Method == HttpMethod.Head && url.EndsWith("/MDA-0.6.0-Inside-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = 8192;
                return head;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = StartupUpdateConfiguration.CreateProductionOptions();
        using var client = new HttpClient(handler);
        var service = new StartupUpdateService(
            options,
            "0.5.1-Inside",
            () => new GitHubReleaseUpdateMetadataSource(client, options, "x64"));

        var result = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(StartupUpdateStatus.Available, result.Status);
        Assert.NotNull(result.Release);
        Assert.Equal("0.6.0-Inside", result.Release.Version);
        Assert.Equal(new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.6.0-Inside/MDA-0.6.0-Inside-win-x64-setup.exe"),
            result.Release.Package?.Url);
        Assert.Equal(8192, result.Release.Package?.Size);
        Assert.Equal(hash, result.Release.Package?.Sha256);
        Assert.Contains("Mirror fallback", result.Release.Summary);
        Assert.Contains(requestedUris, u => u.StartsWith("https://gh-proxy.org/", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GitHubReleaseMetadataRejectsUntrustedDownloadDomainInJson()
    {
        const string json = """
            [
              {
                "tag_name": "v0.7.0-Inside",
                "html_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.7.0-Inside",
                "draft": false,
                "prerelease": true,
                "assets": [
                  {
                    "name": "MDA-0.7.0-Inside-win-x64-setup.exe",
                    "browser_download_url": "https://evil.example/MDA-0.7.0-Inside-win-x64-setup.exe",
                    "size": 4096,
                    "digest": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
                  }
                ]
              }
            ]
            """;

        var options = StartupUpdateConfiguration.CreateProductionOptions();
        using var client = new HttpClient(new ResponseHandler(json));
        var service = new StartupUpdateService(
            options,
            "0.5.1-Inside",
            () => new GitHubReleaseUpdateMetadataSource(client, options, "x64"));

        var result = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(StartupUpdateStatus.InvalidMetadata, result.Status);
    }

    [Fact]
    public async Task GitHubReleaseMetadataReturnsUnavailableWhenAllEndpointsAndMirrorsFail()
    {
        var options = StartupUpdateConfiguration.CreateProductionOptions();
        using var client = new HttpClient(new RoutingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var service = new StartupUpdateService(
            options,
            "0.5.1-Inside",
            () => new GitHubReleaseUpdateMetadataSource(client, options, "x64"));

        var result = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(StartupUpdateStatus.Unavailable, result.Status);
    }

    [Fact]
    public async Task HttpsOnlyRedirectHandlerRejectsHttpDowngradeRedirect()
    {
        var innerRequests = new List<Uri>();
        var inner = new RoutingHandler(request =>
        {
            innerRequests.Add(request.RequestUri!);
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("http://insecure.example/setup.exe");
            return redirect;
        });

        var startUri = new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases.atom");
        using var client = new HttpClient(new HttpsOnlyRedirectHandler(inner));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync(startUri, TestContext.Current.CancellationToken));
        Assert.Equal([startUri], innerRequests);
    }

    [Fact]
    public async Task GitHubReleaseMetadataSkipsInvalidLeadingZeroPrereleaseAndNullAssetSize()
    {
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var json = $$"""
            [
              {
                "tag_name": "v0.9.0-rc.01",
                "html_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.9.0-rc.01",
                "draft": false,
                "prerelease": true,
                "assets": [
                  {
                    "name": "MDA-0.9.0-rc.01-win-arm64-setup.exe",
                    "browser_download_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.9.0-rc.01/MDA-0.9.0-rc.01-win-arm64-setup.exe",
                    "size": 4096,
                    "digest": "sha256:{{hash}}"
                  }
                ]
              },
              {
                "tag_name": "v0.5.3-Inside",
                "html_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.5.3-Inside",
                "draft": false,
                "prerelease": true,
                "assets": [
                  {
                    "name": "MDA-0.5.3-Inside-win-x64-setup.exe",
                    "browser_download_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.5.3-Inside/MDA-0.5.3-Inside-win-x64-setup.exe",
                    "size": null
                  },
                  {
                    "name": "MDA-0.5.3-Inside-win-arm64-setup.exe",
                    "browser_download_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.5.3-Inside/MDA-0.5.3-Inside-win-arm64-setup.exe",
                    "size": 4096
                  },
                  {
                    "name": "SHA256SUMS.txt",
                    "browser_download_url": "https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.5.3-Inside/SHA256SUMS.txt",
                    "size": 128
                  }
                ]
              }
            ]
            """;

        var handler = new RoutingHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.StartsWith("https://api.github.com/", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            if (url.Equals("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.5.3-Inside/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("incomplete file\n", Encoding.UTF8, "text/plain") };
            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{hash} *MDA-0.5.3-Inside-win-arm64-setup.exe\n", Encoding.UTF8, "text/plain")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = StartupUpdateConfiguration.CreateProductionOptions();
        using var client = new HttpClient(handler);
        var service = new StartupUpdateService(
            options,
            "0.5.1-Inside",
            () => new GitHubReleaseUpdateMetadataSource(client, options, "arm64"));

        var result = await service.CheckAsync(TestContext.Current.CancellationToken);

        Assert.Equal(StartupUpdateStatus.Available, result.Status);
        Assert.Equal("0.5.3-Inside", result.Release?.Version);
        Assert.EndsWith("/MDA-0.5.3-Inside-win-arm64-setup.exe", result.Release?.Package?.Url.AbsoluteUri);
        Assert.Equal(hash, result.Release?.Package?.Sha256);
    }

    [Fact]
    public void ResolveReleaseDownloadCandidatesOnlyWrapsCanonicalRepoUrls()
    {
        var canonical = new Uri("https://github.com/luochenYukitsune/miku-dance-advance/releases/download/v0.5.1-Inside/MDA-0.5.1-Inside-win-x64-setup.exe");
        var candidates = GitHubReleaseUpdateMetadataSource.ResolveReleaseDownloadCandidates(canonical);
        Assert.Equal(canonical, candidates[0]);
        Assert.True(candidates.Count > 1);
        Assert.Contains(candidates, c => c.Host == "ghfast.top");

        var external = new Uri("https://updates.example.com/setup.exe");
        var externalOnly = GitHubReleaseUpdateMetadataSource.ResolveReleaseDownloadCandidates(external);
        Assert.Equal([external], externalOnly);
    }

    [Fact]
    public async Task GitHubReleaseMetadataRacesAtomMirrorsWhenPrimaryAtomHangs()
    {
        const string hash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        const string atomXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <id>tag:github.com,2008:Repository/1/v0.6.0-Inside</id>
                <link rel="alternate" type="text/html" href="https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"/>
                <title>v0.6.0-Inside</title>
                <content type="html">&lt;p&gt;Parallel atom race.&lt;/p&gt;</content>
              </entry>
            </feed>
            """;

        var clock = new ManualTimeProvider();
        var primaryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var primaryCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncRoutingHandler(async (request, ct) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Equals("https://github.com/luochenYukitsune/miku-dance-advance/releases.atom", StringComparison.OrdinalIgnoreCase))
            {
                primaryStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                catch (OperationCanceledException)
                {
                    primaryCanceled.TrySetResult();
                    throw;
                }
                return new HttpResponseMessage(HttpStatusCode.RequestTimeout);
            }
            if (url.Equals("https://gh-proxy.org/https://github.com/luochenYukitsune/miku-dance-advance/releases.atom", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(atomXml, Encoding.UTF8, "application/atom+xml") };
            if (url.StartsWith("https://gh-proxy.org/", StringComparison.OrdinalIgnoreCase) && url.EndsWith("/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{hash} *MDA-0.6.0-Inside-win-x64-setup.exe\n", Encoding.UTF8, "text/plain") };
            if (request.Method == HttpMethod.Head && url.EndsWith("/MDA-0.6.0-Inside-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = 8192;
                return head;
            }
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = StartupUpdateConfiguration.CreateProductionOptions() with
        {
            Endpoint = StartupUpdateConfiguration.GitHubReleasesAtomEndpoint,
            CheckTimeout = TimeSpan.FromSeconds(5),
            PerAttemptTimeout = TimeSpan.FromSeconds(4)
        };
        using var client = new HttpClient(handler);
        var service = new StartupUpdateService(
            options,
            "0.5.1-Inside",
            () => new GitHubReleaseUpdateMetadataSource(client, options, null, "x64", clock),
            skipStore: null,
            clock);

        var checkTask = service.CheckAsync(TestToken);
        await primaryStarted.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        await clock.WaitForTimerAsync(delay => delay == TimeSpan.FromMilliseconds(450), TestToken)
            .WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.False(checkTask.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(450));
        var result = await checkTask.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        await primaryCanceled.Task.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Expected parallel Atom race to avoid waiting for hung primary, took {clock.Elapsed}.");
        Assert.Equal(StartupUpdateStatus.Available, result.Status);
        Assert.Equal("0.6.0-Inside", result.Release?.Version);
    }

    [Fact]
    public async Task GitHubReleaseMetadataEmptyMirrorDoesNotCancelValidPrimaryAndNewerPrimaryBeatsStaleMirror()
    {
        const string hashOld = "1111111111111111111111111111111111111111111111111111111111111111";
        const string hashNew = "2222222222222222222222222222222222222222222222222222222222222222";
        const string emptyAtom = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom"></feed>
            """;
        static string AtomFor(string tag) => $$"""
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <id>tag:github.com,2008:Repository/1/{{tag}}</id>
                <link rel="alternate" type="text/html" href="https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/{{tag}}"/>
                <title>{{tag}}</title>
                <content type="html">&lt;p&gt;{{tag}}&lt;/p&gt;</content>
              </entry>
            </feed>
            """;

        var clock = new ManualTimeProvider();
        var primaryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleMirrorStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowStaleMirror = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emptyMirrorConsumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowPrimary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncRoutingHandler(async (request, ct) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Equals("https://edgeone.gh-proxy.org/https://github.com/luochenYukitsune/miku-dance-advance/releases.atom", StringComparison.OrdinalIgnoreCase))
            {
                var content = new StreamContent(new SignalingMemoryStream(Encoding.UTF8.GetBytes(emptyAtom), emptyMirrorConsumed));
                content.Headers.ContentType = new MediaTypeHeaderValue("application/atom+xml") { CharSet = "utf-8" };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            if (url.Equals("https://gh-proxy.org/https://github.com/luochenYukitsune/miku-dance-advance/releases.atom", StringComparison.OrdinalIgnoreCase))
            {
                staleMirrorStarted.TrySetResult();
                await allowStaleMirror.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AtomFor("v0.5.1-Inside"), Encoding.UTF8, "application/atom+xml") };
            }
            if (url.Equals("https://github.com/luochenYukitsune/miku-dance-advance/releases.atom", StringComparison.OrdinalIgnoreCase))
            {
                primaryStarted.TrySetResult();
                await allowPrimary.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(AtomFor("v0.6.0-Inside"), Encoding.UTF8, "application/atom+xml") };
            }
            if (url.Contains("/v0.5.1-Inside/", StringComparison.OrdinalIgnoreCase) && url.EndsWith("/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{hashOld} *MDA-0.5.1-Inside-win-x64-setup.exe\n", Encoding.UTF8, "text/plain") };
            if (url.Contains("/v0.6.0-Inside/", StringComparison.OrdinalIgnoreCase) && url.EndsWith("/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{hashNew} *MDA-0.6.0-Inside-win-x64-setup.exe\n", Encoding.UTF8, "text/plain") };
            if (request.Method == HttpMethod.Head && url.EndsWith("MDA-0.5.1-Inside-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = 4096;
                return head;
            }
            if (request.Method == HttpMethod.Head && url.EndsWith("MDA-0.6.0-Inside-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = 8192;
                return head;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = StartupUpdateConfiguration.CreateProductionOptions() with
        {
            Endpoint = StartupUpdateConfiguration.GitHubReleasesAtomEndpoint,
            CheckTimeout = TimeSpan.FromSeconds(5),
            PerAttemptTimeout = TimeSpan.FromSeconds(4),
            MirrorProbeEarlyExitGrace = TimeSpan.FromMilliseconds(450)
        };
        using var client = new HttpClient(handler);
        var service = new StartupUpdateService(
            options,
            "0.5.1-Inside",
            () => new GitHubReleaseUpdateMetadataSource(client, options, null, "x64", clock),
            skipStore: null,
            clock);

        var checkTask = service.CheckAsync(TestToken);
        await Task.WhenAll(primaryStarted.Task, staleMirrorStarted.Task, emptyMirrorConsumed.Task)
            .WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        await clock.WaitForTimerCountAsync(delay => delay == TimeSpan.FromSeconds(4), 2, TestToken)
            .WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.False(checkTask.IsCompleted);

        allowStaleMirror.TrySetResult();
        await clock.WaitForTimerAsync(delay => delay == TimeSpan.FromMilliseconds(450), TestToken)
            .WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        await clock.WaitForTimerCountAsync(delay => delay == TimeSpan.FromSeconds(4), 1, TestToken)
            .WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.False(checkTask.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(60));
        allowPrimary.TrySetResult();

        var result = await checkTask.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);

        Assert.Equal(StartupUpdateStatus.Available, result.Status);
        Assert.Equal("0.6.0-Inside", result.Release?.Version);
        Assert.Equal(8192, result.Release?.Package?.Size);
    }

    [Fact]
    public async Task GitHubReleaseMetadataSkipsHtmlErrorPageContentLengthWhenProbingInstallerSize()
    {
        const string hash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        const string atomXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <id>tag:github.com,2008:Repository/1/v0.6.0-Inside</id>
                <link rel="alternate" type="text/html" href="https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"/>
                <title>v0.6.0-Inside</title>
                <content type="html">&lt;p&gt;HTML head skip test.&lt;/p&gt;</content>
              </entry>
            </feed>
            """;

        var handler = new AsyncRoutingHandler((request, _) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Equals("https://github.com/luochenYukitsune/miku-dance-advance/releases.atom", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(atomXml, Encoding.UTF8, "application/atom+xml") });
            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{hash} *MDA-0.6.0-Inside-win-x64-setup.exe\n", Encoding.UTF8, "text/plain") });
            if (request.Method == HttpMethod.Head && url.EndsWith("/MDA-0.6.0-Inside-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(new string('x', 1024), Encoding.UTF8, "text/html")
                    });
                var valid = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                valid.Content.Headers.ContentLength = 8192;
                return Task.FromResult(valid);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var options = StartupUpdateConfiguration.CreateProductionOptions() with
        {
            Endpoint = StartupUpdateConfiguration.GitHubReleasesAtomEndpoint,
            MirrorBases = []
        };
        using var client = new HttpClient(handler);
        var service = new StartupUpdateService(
            options,
            "0.5.1-Inside",
            () => new GitHubReleaseUpdateMetadataSource(client, options, "x64"));

        var result = await service.CheckAsync(TestToken);

        Assert.Equal(StartupUpdateStatus.Available, result.Status);
        Assert.Equal(8192, result.Release?.Package?.Size);
    }

    [Fact]
    public async Task GitHubReleaseMetadataRejectsUntrustedPrimaryAtomEvenWhenMirrorHasValidRelease()
    {
        const string hash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        const string untrustedPrimaryAtomXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <id>tag:github.com,2008:Repository/1/v0.6.0-Inside</id>
                <link rel="alternate" type="text/html" href="https://evil.example.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"/>
                <title>v0.6.0-Inside</title>
                <content type="html">&lt;p&gt;Untrusted primary link.&lt;/p&gt;</content>
              </entry>
            </feed>
            """;
        const string validMirrorAtomXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <feed xmlns="http://www.w3.org/2005/Atom">
              <entry>
                <id>tag:github.com,2008:Repository/1/v0.6.0-Inside</id>
                <link rel="alternate" type="text/html" href="https://github.com/luochenYukitsune/miku-dance-advance/releases/tag/v0.6.0-Inside"/>
                <title>v0.6.0-Inside</title>
                <content type="html">&lt;p&gt;Mirror valid link.&lt;/p&gt;</content>
              </entry>
            </feed>
            """;

        var clock = new ManualTimeProvider();
        var allowPrimary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncRoutingHandler(async (request, ct) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            if (url.Equals("https://github.com/luochenYukitsune/miku-dance-advance/releases.atom", StringComparison.OrdinalIgnoreCase))
            {
                await allowPrimary.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(untrustedPrimaryAtomXml, Encoding.UTF8, "application/atom+xml") };
            }
            if (url.EndsWith("/releases.atom", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(validMirrorAtomXml, Encoding.UTF8, "application/atom+xml") };
            if (url.EndsWith("/SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"{hash} *MDA-0.6.0-Inside-win-x64-setup.exe\n", Encoding.UTF8, "text/plain") };
            if (request.Method == HttpMethod.Head && url.EndsWith("/MDA-0.6.0-Inside-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase))
            {
                var valid = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                valid.Content.Headers.ContentLength = 8192;
                return valid;
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var options = StartupUpdateConfiguration.CreateProductionOptions() with
        {
            Endpoint = StartupUpdateConfiguration.GitHubReleasesAtomEndpoint,
            CheckTimeout = TimeSpan.FromSeconds(5),
            PerAttemptTimeout = TimeSpan.FromSeconds(4),
            MirrorProbeEarlyExitGrace = TimeSpan.FromMilliseconds(450)
        };
        using var client = new HttpClient(handler);
        var service = new StartupUpdateService(
            options,
            "0.5.1-Inside",
            () => new GitHubReleaseUpdateMetadataSource(client, options, null, "x64", clock),
            skipStore: null,
            clock);

        var checkTask = service.CheckAsync(TestToken);
        await clock.WaitForTimerAsync(delay => delay == TimeSpan.FromMilliseconds(450), TestToken)
            .WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);
        Assert.False(checkTask.IsCompleted);

        allowPrimary.TrySetResult();
        var result = await checkTask.WaitAsync(ManualTimeProvider.SafeWaitTimeout, TestToken);

        Assert.Equal(StartupUpdateStatus.InvalidMetadata, result.Status);
    }

    private sealed class AsyncRoutingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class RoutingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class SignalingMemoryStream(byte[] buffer, TaskCompletionSource onConsumed)
        : MemoryStream(buffer, writable: false)
    {
        private bool disposed;

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                bool consumed = Position >= Length;
                base.Dispose(true);
                if (consumed)
                    onConsumed.TrySetResult();
                return;
            }

            base.Dispose(disposing);
        }
    }
}
