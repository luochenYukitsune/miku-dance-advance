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
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorPreviewSettingsAsyncTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OpensImmediatelyWhileProbingAndAppliesNonCapabilityChangesWithoutWaiting() => await session.Dispatch(() =>
    {
        var gate = new TaskCompletionSource<EditorPreviewCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new EditorPreviewSettingsViewModel(EditorPreferences.DefaultPreviewQuality, capabilities: null, runtime: null, capabilitiesPending: true);
        var dialog = new EditorPreviewSettingsWindow(vm, (_, _) => gate.Task);
        object? closedResult = null;
        dialog.Closed += (_, _) => closedResult = true;
        bool applyClicked = false;

        dialog.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsProbingCapabilities);
            Assert.False(vm.CapabilitiesReady);
            Assert.False(vm.NeedsCapabilitiesForApply);
            Assert.True(dialog.FindControl<TextBlock>("PreviewCapabilityProbingNotice")!.IsVisible);

            vm.SurfaceOrderIndex = 1;
            vm.DiffusionEnabled = !vm.DiffusionEnabled;
            Assert.False(vm.NeedsCapabilitiesForApply);
            Assert.True(vm.TryCreate(out var immediate), vm.ValidationMessage);
            Assert.Equal(SurfaceDrawOrder.Original, immediate!.SurfaceOrder);

            var apply = dialog.FindControl<Button>("ApplyPreviewSettingsButton")!;
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            applyClicked = closedResult is true;
            Assert.True(applyClicked);
        }
        finally
        {
            gate.TrySetCanceled();
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task BackgroundProbeAndRefreshPopulateCapabilitiesWhilePreservingEdits() => await session.Dispatch(async () =>
    {
        var initialGate = new TaskCompletionSource<EditorPreviewCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshGate = new TaskCompletionSource<EditorPreviewCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<bool>();
        var vm = new EditorPreviewSettingsViewModel(EditorPreferences.DefaultPreviewQuality, capabilities: null, runtime: null, capabilitiesPending: true);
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
            var refreshButton = dialog.FindControl<Button>("RefreshCapabilitiesButton")!;
            Assert.False(refreshButton.IsEnabled);

            bool editedDiffusion = !vm.DiffusionEnabled;
            vm.DiffusionEnabled = editedDiffusion;
            vm.SurfaceOrderIndex = 1;

            initialGate.SetResult(new EditorPreviewCapabilities(
                Gi: new(true, 65, true, true, true),
                SpatialUpscalingAvailable: true,
                FsrStatus: ViewFsrRuntimeStatus.ContextCreated));

            await UntilAsync(() => vm.CapabilitiesReady);
            Assert.True(refreshButton.IsEnabled);
            Assert.Equal(editedDiffusion, vm.DiffusionEnabled);
            Assert.Equal(1, vm.SurfaceOrderIndex);
            Assert.True(vm.GiModes.Count >= 3);
            Assert.Contains(vm.TemporalModes, mode => mode.Contains("FSR", StringComparison.Ordinal));

            refreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal([false, true], calls);
            Assert.True(vm.IsProbingCapabilities);
            Assert.False(refreshButton.IsEnabled);

            refreshGate.SetResult(new EditorPreviewCapabilities(
                Gi: new(true, 65, true, true, false),
                SpatialUpscalingAvailable: true));

            await UntilAsync(() => vm.CapabilitiesReady);
            Assert.True(refreshButton.IsEnabled);
            Assert.Equal(2, vm.GiModes.Count);
        }
        finally
        {
            initialGate.TrySetCanceled();
            refreshGate.TrySetCanceled();
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ObservedCapabilityFailureSurvivesClosingPreviewAndReachesOutput(bool faultedTask) => await session.Dispatch(async () =>
    {
        var adapter = $"probe-fixture-{Guid.NewGuid():N}";
        var runtime = new EditorPreviewRuntimeInfo(adapter, false, 96, 64);
        var paths = EditorOptionalRuntimePaths.Resolve();
        Assert.False(EditorPreviewCapabilities.TryGetCached(paths, adapter, out _));
        var quality = EditorPreferences.DefaultPreviewQuality with { Antialiasing = FrameAntialiasing.Taa };
        var vm = new EditorPreviewSettingsViewModel(quality, runtime: runtime,
            capabilitiesPending: true, hasPhysicalStageMaterial: true);
        var dialog = new EditorPreviewSettingsWindow(vm, (_, _) => faultedTask
            ? Task.FromException<EditorPreviewCapabilities>(new InvalidOperationException("Probe fixture failure"))
            : Task.FromResult(new EditorPreviewCapabilities { DeviceUnavailableReason = "Probe fixture failure" }));
        dialog.Show();
        try
        {
            await UntilAsync(() => vm.CapabilitiesReady);
            Assert.True(vm.HasPhysicalStageConflict);
            Assert.False(vm.CanResolvePhysicalStageConflict);
        }
        finally
        {
            dialog.Close();
            Dispatcher.UIThread.RunJobs();
        }

        Assert.True(EditorPreviewCapabilities.TryGetCached(paths, adapter, out var observed));
        Assert.NotNull(observed?.DeviceUnavailableReason);
        Assert.Equal(EditorCapabilityAvailability.Unavailable, observed!.PathTracingSoftwareAvailability);
        var output = new OutputSettingsViewModel(null, 0, 0, false, quality, true, null,
            hasPhysicalStageMaterial: true);
        output.ApplyGiCapabilities(observed);
        Assert.True(output.GiCapabilitiesReady);
        Assert.True(output.HasPhysicalStageConflict);
        Assert.False(output.CanResolvePhysicalStageConflict);
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task ClosingBeforeProbeCompletionDoesNotPublishANewCapabilityState() => await session.Dispatch(async () =>
    {
        var adapter = $"probe-fixture-{Guid.NewGuid():N}";
        var runtime = new EditorPreviewRuntimeInfo(adapter, false, 96, 64);
        var gate = new TaskCompletionSource<EditorPreviewCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        var vm = new EditorPreviewSettingsViewModel(EditorPreferences.DefaultPreviewQuality,
            runtime: runtime, capabilitiesPending: true);
        var dialog = new EditorPreviewSettingsWindow(vm, (_, _) => gate.Task);
        dialog.Show();
        Dispatcher.UIThread.RunJobs();
        dialog.Close();
        gate.SetResult(new EditorPreviewCapabilities { DeviceUnavailableReason = "Late stale failure" });
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        Assert.False(EditorPreviewCapabilities.TryGetCached(EditorOptionalRuntimePaths.Resolve(), adapter, out _));
        Assert.Equal(EditorCapabilityAvailability.Unknown, new EditorPreviewCapabilities().PathTracingSoftwareAvailability);
        Assert.Equal(EditorCapabilityAvailability.Available,
            new EditorPreviewCapabilities(Gi: new(true, 65, true, true, false)).PathTracingSoftwareAvailability);
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task TemporalModesOmitDlssAndRetiredDlssMigrationShowsLocalizedFallbackNotice() => await session.Dispatch(() =>
    {
        string priorLanguage = EditorLocalization.CurrentLanguage;
        try
        {
            var bothCaps = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                FsrStatus: ViewFsrRuntimeStatus.ContextCreated,
                XeSs: new ViewTemporalUpscalerProbeResult(true, [(int)ViewXeSsQuality.Quality, (int)ViewXeSsQuality.NativeAa]));
            var noneCaps = new EditorPreviewCapabilities(
                SpatialUpscalingAvailable: true,
                FsrStatus: ViewFsrRuntimeStatus.NotInstalled,
                XeSs: new ViewTemporalUpscalerProbeResult(false, []));
            var migration = new ViewOutputPresetMigrationInfo(
                RetiredDlssInPreview: true,
                LegacyPreviewDlssQuality: "Quality",
                StrippedLegacyDlssFields: true);
            var baseQuality = new ViewQualityOptions(
                Antialiasing: FrameAntialiasing.Off,
                SpatialSamples: 1,
                TemporalUpscaling: ViewTemporalUpscalingOptions.Off);

            var vmFallback = new EditorPreviewSettingsViewModel(
                baseQuality,
                capabilities: null,
                capabilitiesPending: true,
                persistCustomPresets: false,
                previewMigration: migration);
            vmFallback.ApplyCapabilities(bothCaps);

            Assert.Equal(3, vmFallback.TemporalModes.Count);
            Assert.DoesNotContain(vmFallback.TemporalModes, mode => mode.Contains("DLSS", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(vmFallback.TemporalModes, mode => mode.Contains("FSR", StringComparison.Ordinal));
            Assert.Contains(vmFallback.TemporalModes, mode => mode.Contains("XeSS", StringComparison.Ordinal));
            Assert.True(vmFallback.HasStatusMessage);
            Assert.True(vmFallback.TryCreate(out var fallbackQuality), vmFallback.ValidationMessage);
            Assert.Equal(ViewTemporalUpscalingMode.Fsr, fallbackQuality!.EffectiveTemporalUpscaling.Mode);
            Assert.Equal(ViewTemporalQualityPreset.Quality, fallbackQuality.EffectiveTemporalUpscaling.QualityPreset);

            var vmOff = new EditorPreviewSettingsViewModel(
                baseQuality,
                capabilities: null,
                capabilitiesPending: true,
                persistCustomPresets: false,
                previewMigration: migration);
            vmOff.ApplyCapabilities(noneCaps);
            Assert.True(vmOff.HasStatusMessage);
            Assert.True(vmOff.TryCreate(out var offQuality), vmOff.ValidationMessage);
            Assert.Equal(ViewTemporalUpscalingMode.Off, offQuality!.EffectiveTemporalUpscaling.Mode);

            foreach (string lang in new[] { "zh-CN", "en", "ja" })
            {
                EditorLocalization.SetLanguage(lang);
                Assert.False(string.IsNullOrWhiteSpace(vmFallback.StatusMessage));
                Assert.DoesNotContain("Mda.Text.", vmFallback.StatusMessage, StringComparison.Ordinal);
                Assert.Contains("FSR", vmFallback.StatusMessage, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(vmOff.StatusMessage));
                Assert.DoesNotContain("Mda.Text.", vmOff.StatusMessage, StringComparison.Ordinal);
            }

            vmFallback.SelectHelpTopic("temporal.mode");
            Assert.DoesNotContain("Dlss", vmFallback.ActiveHelpTopicId, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            EditorLocalization.SetLanguage(priorLanguage);
        }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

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
