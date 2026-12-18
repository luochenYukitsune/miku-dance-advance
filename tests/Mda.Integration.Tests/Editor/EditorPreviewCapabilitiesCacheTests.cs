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
public sealed class EditorPreviewCapabilitiesCacheTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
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

            // Resolution-agnostic lookup returns the most recently accessed entry for the adapter.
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
    public void ForceRefreshInvalidatesNullAdapterAliasWhenObservedAdapterMatches()
    {
        EditorPreviewCapabilities.ClearCapabilityCache();
        try
        {
            var paths = EditorOptionalRuntimePaths.Resolve();
            const string observedAdapter = "CacheTest-GPU-StartupAlias";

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

            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, null, 1280, 720, out var nullCached));
            Assert.Same(initial, nullCached);
            Assert.True(EditorPreviewCapabilities.TryGetCached(paths, observedAdapter, 1280, 720, out var namedCached));
            Assert.Same(initial, namedCached);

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
            Assert.Throws<ArgumentOutOfRangeException>(() => EditorPreviewCapabilities.QueryInstalledCached(4097, 720, paths, adapter, (_, _, _, _) => initial, cancellationToken: Token));
            Assert.Throws<ArgumentOutOfRangeException>(() => EditorPreviewCapabilities.QueryInstalledCached(1280, 4097, paths, adapter, (_, _, _, _) => initial, cancellationToken: Token));
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 0, 720, out _));
            Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, 1280, 4097, out _));
        }
        finally
        {
            EditorPreviewCapabilities.ClearCapabilityCache();
        }
    }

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

            // Clicking manual Refresh re-probes and invalidates stale 720p for the same adapter.
            var refreshButton = dialog.FindControl<Button>("RefreshCapabilitiesButton")!;
            refreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([false, true], calls);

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

            // 1. Open at 640x360 -> probes once, XeSS unavailable.
            qualityButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dialog1 = await WaitForOwnedDialogAsync<EditorPreviewSettingsWindow>(window);
            try
            {
                await UntilAsync(() => dialog1.ViewModel.CapabilitiesReady);
                Assert.Single(queriedSizes);
                Assert.Equal((640, 360, false), queriedSizes[0]);
                Assert.DoesNotContain(dialog1.ViewModel.TemporalModes, mode => mode.Contains("XeSS", StringComparison.Ordinal));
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
