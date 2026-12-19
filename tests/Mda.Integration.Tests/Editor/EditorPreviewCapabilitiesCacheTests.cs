// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mda.App;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorPreviewCapabilitiesCacheTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void QueryInstalledCachedIsolatesResolutionsAndReusesMatchingResolution()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string adapter = "CacheTest-GPU-A";
            var probes = new List<(int Width, int Height)>();

            EditorPreviewCapabilities Probe(int width, int height, EditorOptionalRuntimePaths _, CancellationToken __)
            {
                probes.Add((width, height));
                bool xessSupported = width >= 1280 && height >= 720;
                return new EditorPreviewCapabilities(
                    Gi: new(true, 65, true, true, false),
                    SpatialUpscalingAvailable: true,
                    FsrStatus: ViewFsrRuntimeStatus.ContextCreated,
                    XeSs: xessSupported
                        ? new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality, (int)ViewXeSsQuality.NativeAa])
                        : new ViewTemporalUpscalerProbeResult(false, [], "XeSS：低分辨率初始化未通过。"))
                {
                    AdapterName = adapter,
                    QueryWidth = width,
                    QueryHeight = height
                };
            }

            var smallFirst = EditorPreviewCapabilities.QueryInstalledCached(640, 360, paths, adapter, Probe, cancellationToken: Token);
            Assert.False(smallFirst.XeSsAvailable);
            Assert.Equal(640, smallFirst.QueryWidth);
            Assert.Equal(360, smallFirst.QueryHeight);
            Assert.Equal([(640, 360)], probes);

            var smallSecond = EditorPreviewCapabilities.QueryInstalledCached(640, 360, paths, adapter, Probe, cancellationToken: Token);
            Assert.Same(smallFirst, smallSecond);
            Assert.Single(probes);

            var largeFirst = EditorPreviewCapabilities.QueryInstalledCached(1920, 1080, paths, adapter, Probe, cancellationToken: Token);
            Assert.True(largeFirst.XeSsAvailable);
            Assert.Equal(1920, largeFirst.QueryWidth);
            Assert.Equal(1080, largeFirst.QueryHeight);
            Assert.Equal([(640, 360), (1920, 1080)], probes);

            var largeSecond = EditorPreviewCapabilities.QueryInstalledCached(1920, 1080, paths, adapter, Probe, cancellationToken: Token);
            Assert.Same(largeFirst, largeSecond);
            Assert.Equal(2, probes.Count);

            var smallThird = EditorPreviewCapabilities.QueryInstalledCached(640, 360, paths, adapter, Probe, cancellationToken: Token);
            Assert.Same(smallFirst, smallThird);
            Assert.Equal(2, probes.Count);

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 640, 360, out var cachedSmall));
            Assert.Same(smallFirst, cachedSmall);
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var cachedLarge));
            Assert.Same(largeFirst, cachedLarge);
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out _));

            // Resolution-agnostic lookup returns the most recently accessed (MRU) entry without altering LRU order.
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, out var latest));
            Assert.Same(largeFirst, latest);
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public void CacheEnforcesBoundedCapacityAndEvictsLeastRecentlyUsedResolution()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string adapter = "CacheTest-GPU-Lru";
            int capacity = EditorPreviewCapabilities.MaxCapabilityCacheEntries;
            int probeCalls = 0;

            EditorPreviewCapabilities Probe(int width, int height, EditorOptionalRuntimePaths _, CancellationToken __)
            {
                probeCalls++;
                return new EditorPreviewCapabilities(
                    SpatialUpscalingAvailable: true,
                    XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
                {
                    AdapterName = adapter,
                    QueryWidth = width,
                    QueryHeight = height
                };
            }

            for (int i = 0; i < capacity; i++)
                EditorPreviewCapabilities.QueryInstalledCached(640 + i, 360, paths, adapter, Probe, cancellationToken: Token);

            Assert.Equal(capacity, probeCalls);
            Assert.Equal(capacity, EditorPreviewCapabilities.CapabilityCacheCount);

            // Promote the oldest entry (i = 0) to MRU via a cache hit.
            var promoted = EditorPreviewCapabilities.QueryInstalledCached(640, 360, paths, adapter, Probe, cancellationToken: Token);
            Assert.Equal(640, promoted.QueryWidth);
            Assert.Equal(capacity, probeCalls);

            // Insert one new resolution -> must evict i = 1 (the true LRU), preserving i = 0.
            EditorPreviewCapabilities.QueryInstalledCached(640 + capacity, 360, paths, adapter, Probe, cancellationToken: Token);
            Assert.Equal(capacity + 1, probeCalls);
            Assert.Equal(capacity, EditorPreviewCapabilities.CapabilityCacheCount);

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 640, 360, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 640 + capacity, 360, out _));
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 641, 360, out _));

            // Re-querying the evicted resolution triggers a fresh probe.
            EditorPreviewCapabilities.QueryInstalledCached(641, 360, paths, adapter, Probe, cancellationToken: Token);
            Assert.Equal(capacity + 2, probeCalls);
            Assert.Equal(capacity, EditorPreviewCapabilities.CapabilityCacheCount);

            // Continuous resizing across many resolutions never exceeds the configured bound.
            for (int i = 1; i <= capacity * 3; i++)
            {
                EditorPreviewCapabilities.QueryInstalledCached(1000 + i, 720, paths, adapter, Probe, cancellationToken: Token);
                Assert.True(EditorPreviewCapabilities.CapabilityCacheCount <= capacity);
            }
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public void ForceRefreshReprobesAndInvalidatesStaleResolutionsForSameAdapterOnly()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string adapterA = "CacheTest-GPU-Refresh-A";
            const string adapterB = "CacheTest-GPU-Refresh-B";
            int generation = 1;
            var probes = new List<(string Adapter, int Width, int Height, int Generation)>();

            EditorPreviewCapabilities ProbeFor(string adapter, int width, int height)
            {
                probes.Add((adapter, width, height, generation));
                var qualities = generation == 1
                    ? new[] { (int)ViewXeSsQuality.Quality }
                    : new[] { (int)ViewXeSsQuality.Quality, (int)ViewXeSsQuality.NativeAa };
                return new EditorPreviewCapabilities(
                    SpatialUpscalingAvailable: true,
                    XeSs: new ViewTemporalUpscalerProbeResult(true, qualities))
                {
                    AdapterName = adapter,
                    QueryWidth = width,
                    QueryHeight = height
                };
            }

            var a720Old = EditorPreviewCapabilities.QueryInstalledCached(1280, 720, paths, adapterA,
                (w, h, _, _) => ProbeFor(adapterA, w, h), cancellationToken: Token);
            var a1080Old = EditorPreviewCapabilities.QueryInstalledCached(1920, 1080, paths, adapterA,
                (w, h, _, _) => ProbeFor(adapterA, w, h), cancellationToken: Token);
            var b720Old = EditorPreviewCapabilities.QueryInstalledCached(1280, 720, paths, adapterB,
                (w, h, _, _) => ProbeFor(adapterB, w, h), cancellationToken: Token);

            Assert.Equal(3, probes.Count);
            Assert.Single(a1080Old.XeSs!.SupportedQualities);

            // Manual refresh on adapter A at 1080p must re-probe and invalidate adapter A's stale 720p entry.
            generation = 2;
            var a1080Fresh = EditorPreviewCapabilities.QueryInstalledCached(1920, 1080, paths, adapterA,
                (w, h, _, _) => ProbeFor(adapterA, w, h), forceRefresh: true, cancellationToken: Token);

            Assert.Equal(4, probes.Count);
            Assert.NotSame(a1080Old, a1080Fresh);
            Assert.Equal(2, a1080Fresh.XeSs!.SupportedQualities.Count);

            // Refreshed 1080p is cached; adapter A's stale 720p was invalidated; adapter B is untouched.
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapterA, 1920, 1080, out var cachedA1080));
            Assert.Same(a1080Fresh, cachedA1080);
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapterA, 1280, 720, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapterB, 1280, 720, out var cachedB720));
            Assert.Same(b720Old, cachedB720);

            // Subsequent query for adapter A at 720p probes generation 2 fresh instead of serving old 720p.
            var a720Fresh = EditorPreviewCapabilities.QueryInstalledCached(1280, 720, paths, adapterA,
                (w, h, _, _) => ProbeFor(adapterA, w, h), cancellationToken: Token);
            Assert.Equal(5, probes.Count);
            Assert.NotSame(a720Old, a720Fresh);
            Assert.Equal(2, a720Fresh.XeSs!.SupportedQualities.Count);
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public void ForceRefreshInvalidatesNullAndNonEmptyAdapterAliasesWhenObservedAdapterMatches()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string observedAdapter = "CacheTest-GPU-StartupAlias";
            const string nonEmptyAlias = "CacheTest-GPU-AliasKey";

            var initial = EditorPreviewCapabilities.QueryInstalledCached(1280, 720, paths, adapterName: null,
                (w, h, _, _) => new EditorPreviewCapabilities(
                    SpatialUpscalingAvailable: true,
                    XeSs: new ViewTemporalUpscalerProbeResult(false, []))
                {
                    AdapterName = observedAdapter,
                    QueryWidth = w,
                    QueryHeight = h
                },
                cancellationToken: Token);

            var aliasInitial = EditorPreviewCapabilities.QueryInstalledCached(1600, 900, paths, adapterName: nonEmptyAlias,
                (w, h, _, _) => new EditorPreviewCapabilities(
                    SpatialUpscalingAvailable: true,
                    XeSs: new ViewTemporalUpscalerProbeResult(false, []))
                {
                    AdapterName = observedAdapter,
                    QueryWidth = w,
                    QueryHeight = h
                },
                cancellationToken: Token);

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, null, 1280, 720, out var nullCached));
            Assert.Same(initial, nullCached);
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, observedAdapter, 1280, 720, out var namedCached));
            Assert.Same(initial, namedCached);
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, nonEmptyAlias, 1600, 900, out var aliasCached));
            Assert.Same(aliasInitial, aliasCached);

            var refreshed = EditorPreviewCapabilities.QueryInstalledCached(1920, 1080, paths, adapterName: observedAdapter,
                (w, h, _, _) => new EditorPreviewCapabilities(
                    SpatialUpscalingAvailable: true,
                    XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
                {
                    AdapterName = observedAdapter,
                    QueryWidth = w,
                    QueryHeight = h
                },
                forceRefresh: true,
                cancellationToken: Token);

            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, null, 1280, 720, out _));
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, observedAdapter, 1280, 720, out _));
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, nonEmptyAlias, 1600, 900, out _));
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, observedAdapter, 1600, 900, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, observedAdapter, 1920, 1080, out var freshCached));
            Assert.Same(refreshed, freshCached);
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public void CancelledForceRefreshPreservesExistingCacheAndInvalidDimensionsThrow()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string adapter = "CacheTest-GPU-Cancel";
            var initial = EditorPreviewCapabilities.QueryInstalledCached(1280, 720, paths, adapter,
                (w, h, _, _) => new EditorPreviewCapabilities(SpatialUpscalingAvailable: true)
                {
                    AdapterName = adapter,
                    QueryWidth = w,
                    QueryHeight = h
                },
                cancellationToken: Token);

            using var preCancelled = new CancellationTokenSource();
            preCancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                EditorPreviewCapabilities.QueryInstalledCached(1280, 720, paths, adapter,
                    (_, _, _, _) => throw new InvalidOperationException("Must not probe when already cancelled."),
                    forceRefresh: true,
                    cancellationToken: preCancelled.Token));

            using var midFlight = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() =>
                EditorPreviewCapabilities.QueryInstalledCached(1280, 720, paths, adapter,
                    (w, h, _, _) =>
                    {
                        midFlight.Cancel();
                        return new EditorPreviewCapabilities(SpatialUpscalingAvailable: true) { AdapterName = adapter, QueryWidth = w, QueryHeight = h };
                    },
                    forceRefresh: true,
                    cancellationToken: midFlight.Token));

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out var preserved));
            Assert.Same(initial, preserved);

            Assert.Throws<ArgumentOutOfRangeException>(() => EditorPreviewCapabilities.QueryInstalledCached(0, 720, paths, adapter, (_, _, _, _) => initial, cancellationToken: Token));
            Assert.Throws<ArgumentOutOfRangeException>(() => EditorPreviewCapabilities.QueryInstalledCached(1280, 0, paths, adapter, (_, _, _, _) => initial, cancellationToken: Token));
            Assert.Throws<ArgumentOutOfRangeException>(() => EditorPreviewCapabilities.QueryInstalledCached(EditorPreviewCapabilities.MaxDisplayDimension + 1, 720, paths, adapter, (_, _, _, _) => initial, cancellationToken: Token));
            Assert.Throws<ArgumentOutOfRangeException>(() => EditorPreviewCapabilities.QueryInstalledCached(1280, EditorPreviewCapabilities.MaxDisplayDimension + 1, paths, adapter, (_, _, _, _) => initial, cancellationToken: Token));
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 0, 720, out _));
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, EditorPreviewCapabilities.MaxDisplayDimension + 1, out _));
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public async Task InFlightNormalProbeFinishingAfterForceRefreshDoesNotWriteStaleCache()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string adapter = "CacheTest-GPU-EpochRace";

            using var normal720Entered = new ManualResetEventSlim(false);
            using var normal1080Entered = new ManualResetEventSlim(false);
            using var releaseNormalProbes = new ManualResetEventSlim(false);

            var stale720 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = adapter,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            var stale1080 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = adapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };
            var fresh1080 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality, (int)ViewXeSsQuality.NativeAa]))
            {
                AdapterName = adapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };

            var inFlight720Task = Task.Run(() => EditorPreviewCapabilities.QueryInstalledCached(
                1280, 720, paths, adapter,
                (_, _, _, ct) =>
                {
                    normal720Entered.Set();
                    releaseNormalProbes.Wait(ct);
                    return stale720;
                },
                forceRefresh: false,
                cancellationToken: Token), Token);

            var inFlight1080Task = Task.Run(() => EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, paths, adapter,
                (_, _, _, ct) =>
                {
                    normal1080Entered.Set();
                    releaseNormalProbes.Wait(ct);
                    return stale1080;
                },
                forceRefresh: false,
                cancellationToken: Token), Token);

            Assert.True(normal720Entered.Wait(TimeSpan.FromSeconds(5), Token));
            Assert.True(normal1080Entered.Wait(TimeSpan.FromSeconds(5), Token));

            // Concurrent forceRefresh completes while both normal probes are still in flight.
            var refreshed = EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, paths, adapter,
                (_, _, _, _) => fresh1080,
                forceRefresh: true,
                cancellationToken: Token);
            Assert.Same(fresh1080, refreshed);

            // Let both older normal probes finish after forceRefresh.
            releaseNormalProbes.Set();
            var returned720 = await inFlight720Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            var returned1080 = await inFlight1080Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

            Assert.Same(stale720, returned720);
            Assert.Same(stale1080, returned1080);

            // Cache must keep fresh1080 and reject both stale normal write-backs.
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var cached1080));
            Assert.Same(fresh1080, cached1080);
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out _));
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public async Task ConcurrentForceRefreshesCompletingOutOfOrderPreserveNewerRefresh()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string adapter = "CacheTest-GPU-RefreshOrder";

            using var firstRefreshEntered = new ManualResetEventSlim(false);
            using var releaseFirstRefresh = new ManualResetEventSlim(false);

            var olderRefreshResult = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = adapter,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            var newerRefreshResult = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality, (int)ViewXeSsQuality.NativeAa]))
            {
                AdapterName = adapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };

            var olderTask = Task.Run(() => EditorPreviewCapabilities.QueryInstalledCached(
                1280, 720, paths, adapter,
                (_, _, _, ct) =>
                {
                    firstRefreshEntered.Set();
                    releaseFirstRefresh.Wait(ct);
                    return olderRefreshResult;
                },
                forceRefresh: true,
                cancellationToken: Token), Token);

            Assert.True(firstRefreshEntered.Wait(TimeSpan.FromSeconds(5), Token));

            // Newer forceRefresh starts after olderTask and finishes first.
            var newerReturned = EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, paths, adapter,
                (_, _, _, _) => newerRefreshResult,
                forceRefresh: true,
                cancellationToken: Token);
            Assert.Same(newerRefreshResult, newerReturned);

            // Older forceRefresh now finishes second and must NOT invalidate or overwrite newerRefreshResult.
            releaseFirstRefresh.Set();
            var olderReturned = await olderTask.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Same(olderRefreshResult, olderReturned);

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var cachedNewer));
            Assert.Same(newerRefreshResult, cachedNewer);
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out _));
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public async Task ConcurrentForceRefreshesAcrossAdaptersAndRuntimePathsDoNotSuppressEachOther()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        string tempRoot = Path.Combine(Path.GetTempPath(), $"mda-cap-scope-{Guid.NewGuid():N}");
        try
        {
            // 1. Cross-adapter overlapping forceRefresh: B starts after A and completes first;
            //    A must still invalidate its stale 720p entry and persist its fresh 1080p result.
            var sharedPaths = EditorOptionalRuntimePaths.Resolve();
            const string adapterA = "CacheTest-GPU-Scope-A";
            const string adapterB = "CacheTest-GPU-Scope-B";

            var staleA720 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = adapterA,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            var staleB720 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = adapterB,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            EditorPreviewCapabilities.CacheObserved(sharedPaths, adapterA, 1280, 720, staleA720);
            EditorPreviewCapabilities.CacheObserved(sharedPaths, adapterB, 1280, 720, staleB720);

            var freshA1080 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = adapterA,
                QueryWidth = 1920,
                QueryHeight = 1080
            };
            var freshB1080 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality, (int)ViewXeSsQuality.NativeAa]))
            {
                AdapterName = adapterB,
                QueryWidth = 1920,
                QueryHeight = 1080
            };

            using var refreshAEntered = new ManualResetEventSlim(false);
            using var releaseRefreshA = new ManualResetEventSlim(false);

            var refreshATask = Task.Run(() => EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, sharedPaths, adapterA,
                (_, _, _, ct) =>
                {
                    refreshAEntered.Set();
                    releaseRefreshA.Wait(ct);
                    return freshA1080;
                },
                forceRefresh: true,
                cancellationToken: Token), Token);

            Assert.True(refreshAEntered.Wait(TimeSpan.FromSeconds(5), Token));

            // Adapter B refresh starts after A and completes first.
            var returnedB = EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, sharedPaths, adapterB,
                (_, _, _, _) => freshB1080,
                forceRefresh: true,
                cancellationToken: Token);
            Assert.Same(freshB1080, returnedB);
            Assert.False(EditorPreviewCapabilities.TryGetCached(sharedPaths, adapterB, 1280, 720, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(sharedPaths, adapterB, 1920, 1080, out var cachedB1080BeforeA));
            Assert.Same(freshB1080, cachedB1080BeforeA);
            Assert.True(EditorPreviewCapabilities.TryGetCached(sharedPaths, adapterA, 1280, 720, out var cachedA720BeforeA));
            Assert.Same(staleA720, cachedA720BeforeA);

            // Release A so it completes after B; A must still refresh its own scope.
            releaseRefreshA.Set();
            var returnedA = await refreshATask.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Same(freshA1080, returnedA);

            Assert.False(EditorPreviewCapabilities.TryGetCached(sharedPaths, adapterA, 1280, 720, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(sharedPaths, adapterA, 1920, 1080, out var cachedA1080));
            Assert.Same(freshA1080, cachedA1080);
            Assert.True(EditorPreviewCapabilities.TryGetCached(sharedPaths, adapterB, 1920, 1080, out var cachedB1080));
            Assert.Same(freshB1080, cachedB1080);

            // Subsequent non-forced lookup for A at 1080p hits freshA1080, and 720p re-probes instead of serving staleA720.
            int unexpectedHitCalls = 0;
            var hitA1080 = EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, sharedPaths, adapterA,
                (_, _, _, _) =>
                {
                    unexpectedHitCalls++;
                    return staleA720;
                },
                forceRefresh: false,
                cancellationToken: Token);
            Assert.Same(freshA1080, hitA1080);
            Assert.Equal(0, unexpectedHitCalls);

            int reprobeA720Calls = 0;
            var reprobedA720 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = adapterA,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            var queriedA720 = EditorPreviewCapabilities.QueryInstalledCached(
                1280, 720, sharedPaths, adapterA,
                (_, _, _, _) =>
                {
                    reprobeA720Calls++;
                    return reprobedA720;
                },
                forceRefresh: false,
                cancellationToken: Token);
            Assert.Same(reprobedA720, queriedA720);
            Assert.Equal(1, reprobeA720Calls);

            // 2. Cross-runtime-path overlapping forceRefresh for the same adapter: pathB finishes before pathA;
            //    pathA must still invalidate its stale 720p entry and persist its fresh 1080p result.
            EditorPreviewCapabilities.ClearCapabilityCache();
            string dirA = Path.Combine(tempRoot, "runtime-a");
            string dirB = Path.Combine(tempRoot, "runtime-b");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            string xessA = Path.Combine(dirA, "libxess.dll");
            string xessB = Path.Combine(dirB, "libxess.dll");
            File.WriteAllBytes(xessA, []);
            File.WriteAllBytes(xessB, []);

            var pathsA = EditorOptionalRuntimePaths.Resolve(tempRoot, key => key == "MMD_XESS_RUNTIME_PATH" ? xessA : null);
            var pathsB = EditorOptionalRuntimePaths.Resolve(tempRoot, key => key == "MMD_XESS_RUNTIME_PATH" ? xessB : null);
            Assert.NotEqual(pathsA.XessLibraryPath, pathsB.XessLibraryPath);
            const string sameAdapter = "CacheTest-GPU-SameAdapterDiffPaths";

            var stalePathA720 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = sameAdapter,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            var stalePathB720 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = sameAdapter,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            EditorPreviewCapabilities.CacheObserved(pathsA, sameAdapter, 1280, 720, stalePathA720);
            EditorPreviewCapabilities.CacheObserved(pathsB, sameAdapter, 1280, 720, stalePathB720);

            var freshPathA1080 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = sameAdapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };
            var freshPathB1080 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality, (int)ViewXeSsQuality.NativeAa]))
            {
                AdapterName = sameAdapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };

            using var pathAEntered = new ManualResetEventSlim(false);
            using var releasePathA = new ManualResetEventSlim(false);

            var pathATask = Task.Run(() => EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, pathsA, sameAdapter,
                (_, _, _, ct) =>
                {
                    pathAEntered.Set();
                    releasePathA.Wait(ct);
                    return freshPathA1080;
                },
                forceRefresh: true,
                cancellationToken: Token), Token);

            Assert.True(pathAEntered.Wait(TimeSpan.FromSeconds(5), Token));

            var returnedPathB = EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, pathsB, sameAdapter,
                (_, _, _, _) => freshPathB1080,
                forceRefresh: true,
                cancellationToken: Token);
            Assert.Same(freshPathB1080, returnedPathB);

            releasePathA.Set();
            var returnedPathA = await pathATask.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Same(freshPathA1080, returnedPathA);

            Assert.False(EditorPreviewCapabilities.TryGetCached(pathsA, sameAdapter, 1280, 720, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(pathsA, sameAdapter, 1920, 1080, out var cachedPathA1080));
            Assert.Same(freshPathA1080, cachedPathA1080);
            Assert.False(EditorPreviewCapabilities.TryGetCached(pathsB, sameAdapter, 1280, 720, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(pathsB, sameAdapter, 1920, 1080, out var cachedPathB1080));
            Assert.Same(freshPathB1080, cachedPathB1080);
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ClearCapabilityCacheBarrierBlocksInFlightForceRefreshAndBoundsScopeTickets()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string adapter = "CacheTest-GPU-ClearBarrier";

            // 1. Global ClearCapabilityCache barrier blocks pre-clear in-flight forceRefresh from writing back.
            var stalePreClear = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = adapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };
            using var preClearEntered = new ManualResetEventSlim(false);
            using var releasePreClear = new ManualResetEventSlim(false);

            var preClearTask = Task.Run(() => EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, paths, adapter,
                (_, _, _, ct) =>
                {
                    preClearEntered.Set();
                    releasePreClear.Wait(ct);
                    return stalePreClear;
                },
                forceRefresh: true,
                cancellationToken: Token), Token);

            Assert.True(preClearEntered.Wait(TimeSpan.FromSeconds(5), Token));

            EditorPreviewCapabilities.ClearCapabilityCache();
            Assert.Equal(0, EditorPreviewCapabilities.CapabilityCacheCount);
            Assert.Equal(0, EditorPreviewCapabilities.ScopeRefreshTicketCount);

            releasePreClear.Set();
            var preClearReturned = await preClearTask.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Same(stalePreClear, preClearReturned);
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out _));
            Assert.Equal(0, EditorPreviewCapabilities.CapabilityCacheCount);
            Assert.Equal(0, EditorPreviewCapabilities.ScopeRefreshTicketCount);

            // Post-clear forceRefresh succeeds normally.
            var postClearFresh = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = adapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };
            var postClearReturned = EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, paths, adapter,
                (_, _, _, _) => postClearFresh,
                forceRefresh: true,
                cancellationToken: Token);
            Assert.Same(postClearFresh, postClearReturned);
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var cachedPostClear));
            Assert.Same(postClearFresh, cachedPostClear);

            // 2. Same-scope alias out-of-order forceRefresh (null requested adapter observing same adapter vs named adapter).
            EditorPreviewCapabilities.ClearCapabilityCache();
            var olderNullAliasResult = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = adapter,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            var newerNamedResult = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = adapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };

            using var aliasEntered = new ManualResetEventSlim(false);
            using var releaseAlias = new ManualResetEventSlim(false);
            var olderAliasTask = Task.Run(() => EditorPreviewCapabilities.QueryInstalledCached(
                1280, 720, paths, adapterName: null,
                (_, _, _, ct) =>
                {
                    aliasEntered.Set();
                    releaseAlias.Wait(ct);
                    return olderNullAliasResult;
                },
                forceRefresh: true,
                cancellationToken: Token), Token);

            Assert.True(aliasEntered.Wait(TimeSpan.FromSeconds(5), Token));

            var newerNamedReturned = EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, paths, adapter,
                (_, _, _, _) => newerNamedResult,
                forceRefresh: true,
                cancellationToken: Token);
            Assert.Same(newerNamedResult, newerNamedReturned);

            releaseAlias.Set();
            var olderAliasReturned = await olderAliasTask.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Same(olderNullAliasResult, olderAliasReturned);

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var preservedNamed));
            Assert.Same(newerNamedResult, preservedNamed);
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, null, 1280, 720, out _));
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out _));

            // 3. Per-scope refresh ticket tracking stays strictly bounded and clears with ClearCapabilityCache.
            EditorPreviewCapabilities.ClearCapabilityCache();
            int capacity = EditorPreviewCapabilities.MaxCapabilityCacheEntries;
            for (int i = 0; i < capacity * 2; i++)
            {
                string scopedAdapter = $"CacheTest-GPU-BoundedScope-{i}";
                EditorPreviewCapabilities.QueryInstalledCached(
                    1280, 720, paths, scopedAdapter,
                    (w, h, _, _) => new EditorPreviewCapabilities(SpatialUpscalingAvailable: true)
                    {
                        AdapterName = scopedAdapter,
                        QueryWidth = w,
                        QueryHeight = h
                    },
                    forceRefresh: true,
                    cancellationToken: Token);
                Assert.True(EditorPreviewCapabilities.ScopeRefreshTicketCount <= capacity);
                Assert.True(EditorPreviewCapabilities.CapabilityCacheCount <= capacity);
            }

            EditorPreviewCapabilities.ClearCapabilityCache();
            Assert.Equal(0, EditorPreviewCapabilities.ScopeRefreshTicketCount);
            Assert.Equal(0, EditorPreviewCapabilities.CapabilityCacheCount);
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public async Task EvictedScopeRefreshTicketWatermarkStillBlocksInFlightOlderForceRefresh()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string adapter = "CacheTest-GPU-EvictionWatermark";
            int capacity = EditorPreviewCapabilities.MaxCapabilityCacheEntries;

            var older720 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = adapter,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            var newer1080 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = adapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };
            var manualFresh1440 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality, (int)ViewXeSsQuality.NativeAa]))
            {
                AdapterName = adapter,
                QueryWidth = 2560,
                QueryHeight = 1440
            };

            using var olderEntered = new ManualResetEventSlim(false);
            using var releaseOlder = new ManualResetEventSlim(false);

            var olderTask = Task.Run(() => EditorPreviewCapabilities.QueryInstalledCached(
                1280, 720, paths, adapter,
                (_, _, _, ct) =>
                {
                    olderEntered.Set();
                    releaseOlder.Wait(ct);
                    return older720;
                },
                forceRefresh: true,
                cancellationToken: Token), Token);

            Assert.True(olderEntered.Wait(TimeSpan.FromSeconds(5), Token));

            // A newer forceRefresh for the same scope completes while olderTask is still in flight.
            var newerReturned = EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, paths, adapter,
                (_, _, _, _) => newer1080,
                forceRefresh: true,
                cancellationToken: Token);
            Assert.Same(newer1080, newerReturned);
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var cachedNewerBeforeEviction));
            Assert.Same(newer1080, cachedNewerBeforeEviction);

            // Trigger 17+ distinct other-scope forceRefreshes to evict the target scope's ticket from the bounded LRU,
            // while normal cache hits keep newer1080 hot in CapabilityCache without touching ScopeRefreshTickets LRU.
            int otherScopeRefreshes = capacity + 1;
            Assert.True(otherScopeRefreshes >= 17);
            for (int i = 0; i < otherScopeRefreshes; i++)
            {
                string otherAdapter = $"CacheTest-GPU-EvictionPeer-{i}";
                EditorPreviewCapabilities.QueryInstalledCached(
                    1280, 720, paths, otherAdapter,
                    (w, h, _, _) => new EditorPreviewCapabilities(SpatialUpscalingAvailable: true)
                    {
                        AdapterName = otherAdapter,
                        QueryWidth = w,
                        QueryHeight = h
                    },
                    forceRefresh: true,
                    cancellationToken: Token);

                Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var hotNewer));
                Assert.Same(newer1080, hotNewer);
                Assert.True(EditorPreviewCapabilities.ScopeRefreshTicketCount <= capacity);
                Assert.True(EditorPreviewCapabilities.CapabilityCacheCount <= capacity);
            }

            // Release the older in-flight forceRefresh after its scope ticket has been evicted.
            // The monotonic eviction watermark must reject it so newer1080 stays intact and older720 is not cached.
            releaseOlder.Set();
            var olderReturned = await olderTask.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Same(older720, olderReturned);

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var preservedNewer));
            Assert.Same(newer1080, preservedNewer);
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out _));
            Assert.True(EditorPreviewCapabilities.ScopeRefreshTicketCount <= capacity);
            Assert.True(EditorPreviewCapabilities.CapabilityCacheCount <= capacity);

            // Subsequent manual forceRefresh on the same scope still succeeds and replaces newer1080.
            var manualReturned = EditorPreviewCapabilities.QueryInstalledCached(
                2560, 1440, paths, adapter,
                (_, _, _, _) => manualFresh1440,
                forceRefresh: true,
                cancellationToken: Token);
            Assert.Same(manualFresh1440, manualReturned);
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 2560, 1440, out var cachedManual));
            Assert.Same(manualFresh1440, cachedManual);
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out _));
            Assert.True(EditorPreviewCapabilities.ScopeRefreshTicketCount <= capacity);
            Assert.True(EditorPreviewCapabilities.CapabilityCacheCount <= capacity);
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public void CacheObservedValidatesParametersAndDimensionsBeforeInvalidation()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string adapter = "CacheTest-GPU-ValidateFirst";
            var valid720 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = adapter,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            EditorPreviewCapabilities.CacheObserved(paths, adapter, 1280, 720, valid720);

            Assert.Throws<ArgumentNullException>(() =>
                EditorPreviewCapabilities.CacheObserved(null!, adapter, 1280, 720, valid720, invalidateOtherResolutions: true));
            Assert.Throws<ArgumentNullException>(() =>
                EditorPreviewCapabilities.CacheObserved(paths, adapter, 1280, 720, null!, invalidateOtherResolutions: true));

            int overMax = EditorPreviewCapabilities.MaxDisplayDimension + 1;
            var invalidSizes = new[]
            {
                (0, 720),
                (1280, 0),
                (-10, 720),
                (1280, -10),
                (overMax, 720),
                (1280, overMax),
                (5120, 2880)
            };
            foreach (var (w, h) in invalidSizes)
            {
                EditorPreviewCapabilities.CacheObserved(paths, adapter, w, h, valid720, invalidateOtherResolutions: true);
                Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out var stillPresent));
                Assert.Same(valid720, stillPresent);
            }
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

    [Fact]
    public void ForceRefreshIsolatesDifferentRuntimePathsAndDualKeyWritesRespectCapacityBound()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        string tempRoot = Path.Combine(Path.GetTempPath(), $"mda-cap-cache-{Guid.NewGuid():N}");
        try
        {
            string dirA = Path.Combine(tempRoot, "a");
            string dirB = Path.Combine(tempRoot, "b");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);
            string xessA = Path.Combine(dirA, "libxess.dll");
            string xessB = Path.Combine(dirB, "libxess.dll");
            File.WriteAllBytes(xessA, []);
            File.WriteAllBytes(xessB, []);

            var pathsA = EditorOptionalRuntimePaths.Resolve(tempRoot, key => key == "MMD_XESS_RUNTIME_PATH" ? xessA : null);
            var pathsB = EditorOptionalRuntimePaths.Resolve(tempRoot, key => key == "MMD_XESS_RUNTIME_PATH" ? xessB : null);
            Assert.NotEqual(pathsA.XessLibraryPath, pathsB.XessLibraryPath);
            const string adapter = "CacheTest-GPU-PathIsolation";

            var entryA = new EditorPreviewCapabilities(SpatialUpscalingAvailable: true) { AdapterName = adapter, QueryWidth = 1280, QueryHeight = 720 };
            var entryB = new EditorPreviewCapabilities(SpatialUpscalingAvailable: true) { AdapterName = adapter, QueryWidth = 1280, QueryHeight = 720 };
            EditorPreviewCapabilities.CacheObserved(pathsA, adapter, 1280, 720, entryA);
            EditorPreviewCapabilities.CacheObserved(pathsB, adapter, 1280, 720, entryB);

            var refreshedA = EditorPreviewCapabilities.QueryInstalledCached(
                1920, 1080, pathsA, adapter,
                (w, h, _, _) => new EditorPreviewCapabilities(SpatialUpscalingAvailable: true) { AdapterName = adapter, QueryWidth = w, QueryHeight = h },
                forceRefresh: true,
                cancellationToken: Token);

            Assert.False(EditorPreviewCapabilities.TryGetCached(pathsA, adapter, 1280, 720, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(pathsA, adapter, 1920, 1080, out var cachedA1080));
            Assert.Same(refreshedA, cachedA1080);
            Assert.True(EditorPreviewCapabilities.TryGetCached(pathsB, adapter, 1280, 720, out var cachedB720));
            Assert.Same(entryB, cachedB720);

            // Dual-key writes (null requested adapter + named observed adapter) must remain strictly bounded.
            EditorPreviewCapabilities.ClearCapabilityCache();
            int capacity = EditorPreviewCapabilities.MaxCapabilityCacheEntries;
            for (int i = 0; i < capacity * 2; i++)
            {
                EditorPreviewCapabilities.QueryInstalledCached(
                    800 + i, 600, pathsA, adapterName: null,
                    (w, h, _, _) => new EditorPreviewCapabilities(SpatialUpscalingAvailable: true)
                    {
                        AdapterName = $"DualKey-GPU-{i}",
                        QueryWidth = w,
                        QueryHeight = h
                    },
                    cancellationToken: Token);
                Assert.True(EditorPreviewCapabilities.CapabilityCacheCount <= capacity);
            }
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorPreviewCapabilitiesUiCacheTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task PreviewSettingsWindowRefreshButtonInvalidatesOtherResolutionsAndUpdatesCurrentResolution() => await session.Dispatch(async () =>
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        var paths = EditorOptionalRuntimePaths.Resolve();
        string adapter = $"ui-refresh-gpu-{Guid.NewGuid():N}";
        var stale720 = new EditorPreviewCapabilities(
            SpatialUpscalingAvailable: true,
            XeSs: new ViewTemporalUpscalerProbeResult(false, []))
        {
            AdapterName = adapter,
            QueryWidth = 1280,
            QueryHeight = 720
        };
        EditorPreviewCapabilities.CacheObserved(paths, adapter, 1280, 720, stale720);

        var initialGate = new TaskCompletionSource<EditorPreviewCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshGate = new TaskCompletionSource<EditorPreviewCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<bool>();
        var runtime1080 = new EditorPreviewRuntimeInfo(adapter, false, 1920, 1080);
        var vm = new EditorPreviewSettingsViewModel(EditorPreferences.DefaultPreviewQuality, capabilities: null, runtime: runtime1080, capabilitiesPending: true);
        var dialog = new EditorPreviewSettingsWindow(vm, (forceRefresh, _) =>
        {
            calls.Add(forceRefresh);
            return calls.Count == 1 ? initialGate.Task : refreshGate.Task;
        });

        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([false], calls);

            var initial1080 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = adapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };
            initialGate.SetResult(initial1080);
            await UntilAsync(() => vm.CapabilitiesReady);

            // Both 720p and 1080p are cached after normal probe at 1080p.
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out var cached720));
            Assert.Same(stale720, cached720);
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var cached1080));
            Assert.Same(initial1080, cached1080);

            // Clicking manual Refresh synchronously resets readiness, re-probes, and invalidates stale 720p.
            var refreshButton = dialog.FindControl<Button>("RefreshCapabilitiesButton")!;
            refreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([false, true], calls);
            Assert.True(vm.IsProbingCapabilities);
            Assert.False(vm.CapabilitiesReady);

            var refreshed1080 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality, (int)ViewXeSsQuality.NativeAa]))
            {
                AdapterName = adapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };
            refreshGate.SetResult(refreshed1080);
            await UntilAsync(() => vm.CapabilitiesReady);

            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1920, 1080, out var updated1080));
            Assert.Same(refreshed1080, updated1080);
        }
        finally
        {
            initialGate.TrySetCanceled();
            refreshGate.TrySetCanceled();
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task PreviewSettingsWindowPrefersCapabilityQueryDimensionsSupportsNullRuntimeAndRespectsCacheMode() => await session.Dispatch(async () =>
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        var paths = EditorOptionalRuntimePaths.Resolve();
        string adapter = $"ui-dims-gpu-{Guid.NewGuid():N}";
        EditorPreviewSettingsWindow? clampedDialog = null;
        EditorPreviewSettingsWindow? nullRuntimeDialog = null;
        EditorPreviewSettingsWindow? fallbackOnlyDialog = null;
        try
        {
            // 1. Clamped capabilities (4096x2880) take precedence over unclamped 5K runtime (5120x2880).
            var stale720 = new EditorPreviewCapabilities(SpatialUpscalingAvailable: true)
            {
                AdapterName = adapter,
                QueryWidth = 1280,
                QueryHeight = 720
            };
            EditorPreviewCapabilities.CacheObserved(paths, adapter, 1280, 720, stale720);

            var clampedCaps = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = adapter,
                QueryWidth = EditorPreviewCapabilities.MaxDisplayDimension,
                QueryHeight = 2880
            };
            var runtime5k = new EditorPreviewRuntimeInfo(adapter, false, 5120, 2880);
            var clampedVm = new EditorPreviewSettingsViewModel(EditorPreferences.DefaultPreviewQuality, capabilities: null, runtime: runtime5k, capabilitiesPending: true);
            clampedDialog = new EditorPreviewSettingsWindow(clampedVm, (_, _) => Task.FromResult(clampedCaps));
            clampedDialog.Show();
            await UntilAsync(() => clampedVm.CapabilitiesReady);

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, EditorPreviewCapabilities.MaxDisplayDimension, 2880, out var cachedClamped));
            Assert.Same(clampedCaps, cachedClamped);

            // Refresh uses capabilities.QueryWidth/Height (4096x2880), invalidating stale 720p while keeping clamped entry.
            var refreshBtn = clampedDialog.FindControl<Button>("RefreshCapabilitiesButton")!;
            refreshBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => clampedVm.CapabilitiesReady);
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 720, out _));
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, EditorPreviewCapabilities.MaxDisplayDimension, 2880, out var refreshedClamped));
            Assert.Same(clampedCaps, refreshedClamped);

            clampedDialog.Close();
            Dispatcher.UIThread.RunJobs();

            // 2. runtime == null still caches when capabilities carry valid QueryWidth/QueryHeight.
            EditorPreviewCapabilities.ClearCapabilityCache();
            string nullRuntimeAdapter = $"ui-null-runtime-{Guid.NewGuid():N}";
            var nullRuntimeCaps = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = nullRuntimeAdapter,
                QueryWidth = 1920,
                QueryHeight = 1080
            };
            var nullRuntimeVm = new EditorPreviewSettingsViewModel(EditorPreferences.DefaultPreviewQuality, capabilities: null, runtime: null, capabilitiesPending: true);
            nullRuntimeDialog = new EditorPreviewSettingsWindow(nullRuntimeVm, (_, _) => Task.FromResult(nullRuntimeCaps));
            nullRuntimeDialog.Show();
            await UntilAsync(() => nullRuntimeVm.CapabilitiesReady);

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, nullRuntimeAdapter, 1920, 1080, out var cachedNullRuntime));
            Assert.Same(nullRuntimeCaps, cachedNullRuntime);

            nullRuntimeDialog.Close();
            Dispatcher.UIThread.RunJobs();

            // 3. CacheFallbackFailuresOnly skips duplicate write on success, but caches synthesized exception failure.
            EditorPreviewCapabilities.ClearCapabilityCache();
            string modeAdapter = $"ui-mode-gpu-{Guid.NewGuid():N}";
            var modeRuntime = new EditorPreviewRuntimeInfo(modeAdapter, false, 1280, 720);
            bool throwOnNext = false;
            var modeVm = new EditorPreviewSettingsViewModel(EditorPreferences.DefaultPreviewQuality, capabilities: null, runtime: modeRuntime, capabilitiesPending: true);
            fallbackOnlyDialog = new EditorPreviewSettingsWindow(modeVm, (_, _) =>
                throwOnNext
                    ? Task.FromException<EditorPreviewCapabilities>(new InvalidOperationException("Simulated probe failure"))
                    : Task.FromResult(new EditorPreviewCapabilities(SpatialUpscalingAvailable: true)
                    {
                        AdapterName = modeAdapter,
                        QueryWidth = 1280,
                        QueryHeight = 720
                    }))
            {
                CapabilitiesCacheMode = PreviewCapabilitiesWindowCacheMode.CacheFallbackFailuresOnly
            };
            fallbackOnlyDialog.Show();
            await UntilAsync(() => modeVm.CapabilitiesReady);
            Assert.Equal(0, EditorPreviewCapabilities.CapabilityCacheCount);

            throwOnNext = true;
            var modeRefreshBtn = fallbackOnlyDialog.FindControl<Button>("RefreshCapabilitiesButton")!;
            modeRefreshBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => modeVm.CapabilitiesReady);
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, modeAdapter, 1280, 720, out var failedCached));
            Assert.NotNull(failedCached?.DeviceUnavailableReason);
        }
        finally
        {
            clampedDialog?.Close();
            nullRuntimeDialog?.Close();
            fallbackOnlyDialog?.Close();
            Dispatcher.UIThread.RunJobs();
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task EditorWindowPreviewSettingsReprobesWhenViewportResolutionChanges() => await session.Dispatch(async () =>
    {
        EditorWindow? window = null;
        try
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
            var queriedSizes = new List<(int Width, int Height, bool ForceRefresh)>();
            window = new EditorWindow(persistPreferences: false)
            {
                Width = 960,
                Height = 600,
                PreviewCapabilitiesQueryOverride = (runtime, forceRefresh, _) =>
                {
                    queriedSizes.Add((runtime.Width, runtime.Height, forceRefresh));
                    bool xessReady = runtime.Width >= 1000;
                    return Task.FromResult(new EditorPreviewCapabilities(
                        SpatialUpscalingAvailable: true,
                        FsrStatus: ViewFsrRuntimeStatus.ContextCreated,
                        XeSs: xessReady
                            ? new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality])
                            : new ViewTemporalUpscalerProbeResult(false, []))
                    {
                        AdapterName = runtime.AdapterName ?? "Headless-Mock-GPU",
                        QueryWidth = runtime.Width,
                        QueryHeight = runtime.Height
                    });
                }
            };
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsSuspended = true;
            viewport.Width = 640;
            viewport.Height = 360;
            window.DataContext = new EditorShellViewModel();
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var qualityButton = window.FindControl<Button>("ViewportQualityButton")!;

            // 1. Open at 640x360 -> probes once, XeSS unavailable; override mock must NOT leak into global static cache.
            qualityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog1 = await WaitForOwnedDialogAsync<EditorPreviewSettingsWindow>(window);
            try
            {
                await UntilAsync(() => dialog1.ViewModel.CapabilitiesReady);
                Assert.Single(queriedSizes);
                Assert.Equal((640, 360, false), queriedSizes[0]);
                Assert.DoesNotContain(dialog1.ViewModel.TemporalModes, mode => mode.Contains("XeSS", StringComparison.Ordinal));
                Assert.Equal(0, EditorPreviewCapabilities.CapabilityCacheCount);
            }
            finally
            {
                dialog1.Close();
                await UntilAsync(() => !window.OwnedWindows.Contains(dialog1));
            }

            // 2. Re-open at the same 640x360 -> reuses cached capabilities without re-probing.
            qualityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog2 = await WaitForOwnedDialogAsync<EditorPreviewSettingsWindow>(window);
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(dialog2.ViewModel.CapabilitiesReady);
                Assert.Single(queriedSizes);
                Assert.Equal(0, EditorPreviewCapabilities.CapabilityCacheCount);
            }
            finally
            {
                dialog2.Close();
                await UntilAsync(() => !window.OwnedWindows.Contains(dialog2));
            }

            // 3. Resize viewport to 1280x720 -> must NOT reuse 640x360 cache; probes 1280x720 and exposes XeSS.
            window.Width = 1600;
            window.Height = 1000;
            viewport.Width = 1280;
            viewport.Height = 720;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            qualityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog3 = await WaitForOwnedDialogAsync<EditorPreviewSettingsWindow>(window);
            try
            {
                await UntilAsync(() => dialog3.ViewModel.CapabilitiesReady);
                Assert.Equal(2, queriedSizes.Count);
                Assert.Equal((1280, 720, false), queriedSizes[1]);
                Assert.Contains(dialog3.ViewModel.TemporalModes, mode => mode.Contains("XeSS", StringComparison.Ordinal));
                Assert.Equal(0, EditorPreviewCapabilities.CapabilityCacheCount);
            }
            finally
            {
                dialog3.Close();
                await UntilAsync(() => !window.OwnedWindows.Contains(dialog3));
            }
        }
        finally
        {
            if (window is not null)
            {
                foreach (var owned in window.OwnedWindows.ToArray()) owned.Close();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(20), Token);

    [Fact]
    public async Task EditorWindowProductionCacheBranchServesPerResolutionEntriesWithoutOverride() => await session.Dispatch(async () =>
    {
        EditorWindow? window = null;
        try
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
            var paths = EditorOptionalRuntimePaths.Resolve();
            var caps640 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                FsrStatus: ViewFsrRuntimeStatus.ContextCreated,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []))
            {
                AdapterName = "ProdBranch-GPU",
                QueryWidth = 640,
                QueryHeight = 360
            };
            var caps1280 = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                FsrStatus: ViewFsrRuntimeStatus.ContextCreated,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality]))
            {
                AdapterName = "ProdBranch-GPU",
                QueryWidth = 1280,
                QueryHeight = 720
            };
            // Headless suspended viewport reports null AdapterName -> seed static cache via production TryGetCached keys.
            EditorPreviewCapabilities.CacheObserved(paths, adapterName: null, 640, 360, caps640);
            EditorPreviewCapabilities.CacheObserved(paths, adapterName: null, 1280, 720, caps1280);

            window = new EditorWindow(persistPreferences: false)
            {
                Width = 960,
                Height = 600
            };
            Assert.Null(window.PreviewCapabilitiesQueryOverride);
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsSuspended = true;
            viewport.Width = 640;
            viewport.Height = 360;
            window.DataContext = new EditorShellViewModel();
            window.Show();
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            var qualityButton = window.FindControl<Button>("ViewportQualityButton")!;

            // 1. Open at 640x360 -> hits static TryGetCached immediately (no override, no hardware probe), XeSS omitted.
            qualityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog1 = await WaitForOwnedDialogAsync<EditorPreviewSettingsWindow>(window);
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(dialog1.ViewModel.CapabilitiesReady);
                Assert.False(dialog1.ViewModel.IsProbingCapabilities);
                Assert.DoesNotContain(dialog1.ViewModel.TemporalModes, mode => mode.Contains("XeSS", StringComparison.Ordinal));
            }
            finally
            {
                dialog1.Close();
                await UntilAsync(() => !window.OwnedWindows.Contains(dialog1));
            }

            // 2. Resize viewport to 1280x720 -> hits distinct static cache entry immediately, XeSS available.
            window.Width = 1600;
            window.Height = 1000;
            viewport.Width = 1280;
            viewport.Height = 720;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();

            qualityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog2 = await WaitForOwnedDialogAsync<EditorPreviewSettingsWindow>(window);
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(dialog2.ViewModel.CapabilitiesReady);
                Assert.False(dialog2.ViewModel.IsProbingCapabilities);
                Assert.Contains(dialog2.ViewModel.TemporalModes, mode => mode.Contains("XeSS", StringComparison.Ordinal));
            }
            finally
            {
                dialog2.Close();
                await UntilAsync(() => !window.OwnedWindows.Contains(dialog2));
            }
        }
        finally
        {
            if (window is not null)
            {
                foreach (var owned in window.OwnedWindows.ToArray()) owned.Close();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(20), Token);

    private static async Task<TWindow> WaitForOwnedDialogAsync<TWindow>(EditorWindow owner) where TWindow : Window
    {
        for (int i = 0; i < 100; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (owner.OwnedWindows.OfType<TWindow>().FirstOrDefault(window => window.IsVisible) is { } dialog)
                return dialog;
            await Task.Delay(15, Token);
        }
        Dispatcher.UIThread.RunJobs();
        return Assert.Single(owner.OwnedWindows.OfType<TWindow>());
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (int i = 0; i < 60 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(15, Token);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition());
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
