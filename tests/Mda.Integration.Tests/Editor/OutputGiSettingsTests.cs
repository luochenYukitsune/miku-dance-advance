// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using System.Reflection;
using Mda.App;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class OutputGiSettingsTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OutputQualityProvidesEditableGiControls() => await session.Dispatch(() =>
    {
        var dialog = new OutputSettingsWindow(new OutputSettingsViewModel());
        dialog.Show();
        try
        {
            Assert.NotNull(dialog.FindControl<ComboBox>("OutputGiModeBox"));
            Assert.NotNull(dialog.FindControl<NumericUpDown>("OutputGiStrengthBox"));
            Assert.NotNull(dialog.FindControl<NumericUpDown>("OutputGiSamplesBox"));
            Assert.NotNull(dialog.FindControl<ComboBox>("OutputGiCompositionBox"));
            Assert.NotNull(dialog.FindControl<ComboBox>("OutputGiDenoiserBox"));
        }
        finally { dialog.Close(); Dispatcher.UIThread.RunJobs(); }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task HardwareGiReachesTheExportRequestAndPresetWithoutReducingSsaaOrChangingPreview() => await session.Dispatch(() =>
    {
        var source = Source(); var preview = source.Preset.Preview;
        var model = new OutputSettingsViewModel(source)
        {
            MediaKindIndex = (int)OutputMediaKind.PngImage,
            TransparentBackground = true,
            GiIndex = 2, GiStrength = 4.125m, GiSamples = 64,
            GiCompositionIndex = (int)RayGiComposition.ToonPalette,
            GiDenoiserIndex = (int)RayGiDenoiser.TemporalSpatial,
            AntialiasingIndex = 2, SmaaIndex = 4, SpatialIndex = 5
        };
        model.ApplyGiCapabilities(Hardware());
        Assert.True(model.TryCreate(out var result), model.ValidationMessage);
        var quality = result!.Request.Quality!;
        Assert.Equal(LightingMode.HardwareRayTracing, quality.EffectiveGi.Mode);
        Assert.Equal(64, quality.EffectiveGi.SamplesPerPixel); Assert.Equal(4.125f, quality.EffectiveGi.Strength);
        Assert.Equal(RayGiDenoiser.TemporalSpatial, quality.EffectiveGi.Denoiser);
        Assert.Equal(RayGiComposition.ToonPalette, quality.EffectiveGi.Composition);
        Assert.Equal(16, quality.SpatialSamples); Assert.Equal(SmaaQuality.Ultra, quality.SmaaQuality);
        Assert.Equal(FrameAntialiasing.Smaa1X, quality.Antialiasing);
        Assert.Equal(quality, result.Preset.Export.Quality); Assert.Equal(preview, result.Preset.Preview);
        Assert.Equal(source.Request.Quality!.EffectiveGi.Seed, quality.EffectiveGi.Seed);
        Assert.Equal(source.Request.Quality.EffectiveGi.MaxRayDistance, quality.EffectiveGi.MaxRayDistance);
        Assert.Equal(source.Request.Quality.EffectiveGi.RayEpsilon, quality.EffectiveGi.RayEpsilon);
        Assert.Equal(source.Request.Quality.EffectiveGi.ToonResponse, quality.EffectiveGi.ToonResponse);
        Assert.Equal(0, result.BackgroundColor.W);
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task UnavailableSavedHardwareGiRequiresAnExplicitSupportedChoiceAndKeepsInactiveValues() => await session.Dispatch(() =>
    {
        var source = Source(); var original = source.Preset.Export.Quality;
        var model = new OutputSettingsViewModel(source);
        model.ApplyGiCapabilities(new(new(true, 60, false, true, false, UnavailableReason: "no DXR")));
        Assert.Equal(2, model.GiIndex); Assert.False(model.TryCreate(out _));
        Assert.True(model.HasValidationMessage); Assert.Equal(original, source.Preset.Export.Quality);
        model.GiIndex = 1;
        Assert.True(model.TryCreate(out var software), model.ValidationMessage);
        Assert.Equal(LightingMode.SoftwareRayTracing, software!.Request.Quality!.EffectiveGi.Mode);
        model.GiIndex = 0; model.GiSamples = null; model.GiStrength = null; model.GiCompositionIndex = -1;
        Assert.True(model.TryCreate(out var disabled), model.ValidationMessage);
        Assert.Equal(LightingMode.Legacy, disabled!.Request.Quality!.EffectiveGi.Mode);
        Assert.Equal(source.Request.Quality!.EffectiveGi.Strength, disabled.Request.Quality.EffectiveGi.Strength);
        Assert.Equal(source.Request.Quality.EffectiveGi.SamplesPerPixel, disabled.Request.Quality.EffectiveGi.SamplesPerPixel);
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task UntouchedOutputGiAndLocalPreferencesRoundTripEveryHiddenParameterExactly() => await session.Dispatch(() =>
    {
        var source = Source(); var model = new OutputSettingsViewModel(source);
        model.ApplyGiCapabilities(Hardware());
        Assert.True(model.TryCreate(out var result), model.ValidationMessage);
        Assert.Equal(source.Preset.Export.Quality!.Gi, result!.Request.Quality!.Gi);
        string path = Path.Combine(Path.GetTempPath(), "MDA-output-gi-test-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            EditorPreferences.SaveOutputSettings(result, path);
            var restored = EditorPreferences.LoadOutputSettings(out var diagnostic, path);
            Assert.Null(diagnostic); Assert.NotNull(restored);
            Assert.Equal(result.Request.Quality, restored.Request.Quality);
            Assert.Equal(result.Preset.Preview, restored.Preset.Preview);
        }
        finally { File.Delete(path); }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task TenSecondThirtyFpsIntervalAtSixtyFpsProducesSixHundredSamplesWithHalfFrameInterpolation() => await session.Dispatch(() =>
    {
        var model = new OutputSettingsViewModel
        {
            MediaKindIndex = (int)OutputMediaKind.PngSequence,
            FramesPerSecond = 60, StartFrame = 0, EndFrame = 300
        };
        Assert.True(model.TryCreate(out var result), model.ValidationMessage);
        var plan = result!.Request.Plan;
        Assert.Equal(600, plan.FrameCount);
        Assert.Equal(0, plan.GetSample(0).SampledSourceFrame.ToDouble());
        Assert.Equal(.5, plan.GetSample(1).SampledSourceFrame.ToDouble());
        Assert.Equal(299.5, plan.GetSample(plan.FrameCount - 1).SampledSourceFrame.ToDouble());
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    [Fact]
    public async Task DeviceQueryIsLazySharedAndAClosedDialogRejectsItsLateResult() => await session.Dispatch(async () =>
    {
        int calls = 0; CancellationToken probeToken = default;
        var gate = new TaskCompletionSource<EditorPreviewCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new OutputSettingsViewModel();
        var dialog = new OutputSettingsWindow(model, queryGiCapabilities: token =>
        { calls++; probeToken = token; return gate.Task; });
        dialog.Show();
        try
        {
            Assert.Equal(0, calls);
            var tabs = dialog.FindControl<TabControl>("OutputTabs")!;
            tabs.SelectedIndex = 1; Assert.Equal(1, calls);
            tabs.SelectedIndex = 0; tabs.SelectedIndex = 1; Assert.Equal(1, calls);
            var query = Assert.IsAssignableFrom<Task>(typeof(OutputSettingsWindow)
                .GetField("giCapabilityQuery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dialog));
            dialog.Close(); Assert.True(probeToken.IsCancellationRequested);
            gate.SetResult(Hardware());
            await query.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.False(model.GiCapabilitiesReady);
        }
        finally { dialog.Close(); Dispatcher.UIThread.RunJobs(); }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    private static EditorPreviewCapabilities Hardware() => new(new(true, 65, true, true, true));

    private static OutputSettingsDraft Source()
    {
        Assert.True(new OutputSettingsViewModel().TryCreate(out var baseline));
        var gi = new RayGiOptions(LightingMode.HardwareRayTracing, Strength: 1.2345678f, SamplesPerPixel: 37,
            Seed: 77, MaxRayDistance: 123, RayEpsilon: .0013f, DirectionalIrradiance: new(2, 3, 4),
            DirectScale: .37f, OcclusionStrength: .4f, OcclusionRadius: 2,
            Composition: RayGiComposition.ToonPalette, Denoiser: RayGiDenoiser.TemporalSpatial)
            { ToonResponse = RayGiToonResponse.PreservePaletteBands };
        var quality = baseline!.Request.Quality! with { Gi = gi };
        var preset = new ViewOutputPresetDefinition("test.output-gi", "Output GI test",
            new(640, 480, new(Gi: RayGiOptions.Off, Antialiasing: FrameAntialiasing.Smaa1X, SpatialSamples: 2)),
            baseline.Preset.Export with { Quality = quality }, baseline.Preset.Encoding);
        return baseline with { Preset = preset, Request = new(baseline.Request.Plan, quality) };
    }

    [Fact]
    public async Task OutputSettingsPreservesModernV2PipelineAndOptionsAcrossApplyRoundTrip() => await session.Dispatch(() =>
    {
        var customV2 = new ViewModernV2Options(
            ToneMapping: ModernV2ToneMappingMode.AgX,
            ExposureEv: 0.5f,
            LightingFeedbackStrength: 1.2f,
            HairOnFaceShadow: true,
            HairOnFaceShadowStrength: 0.7f,
            EyeOverHairStencil: true,
            EyeOverHairOpacity: 0.4f,
            ContactShadow: false,
            ContactShadowStrength: 0.35f);
        var defaultModern = EditorRenderEngineOptions.DefaultExportQuality(EditorModernRenderEngine.Instance);
        Assert.Equal(RenderPipelineMode.ModernV2, defaultModern.PipelineMode);

        var sourceQuality = defaultModern with { ModernV2 = customV2 };
        var sourcePreset = new ViewOutputPresetDefinition(
            "test.output-v2",
            "Output V2 test",
            new(1280, 720, ViewQualityPresets.Create(BuiltInPreviewPresetKind.Balanced)),
            new(1920, 1080, new(30), sourceQuality));
        var sourceDraft = new OutputSettingsDraft(
            sourcePreset,
            sourcePreset.Export.CreateRequest(0u, 0u),
            OutputMediaKind.PngImage,
            "export-v2.png",
            TransparentBackground: true,
            BackgroundColor: new System.Numerics.Vector4(1, 1, 1, 0),
            VideoOptions: null);

        var vm = new OutputSettingsViewModel(sourceDraft)
        {
            AntialiasingIndex = 2,
            SmaaIndex = 3
        };
        Assert.True(vm.TryCreate(out var updated), vm.ValidationMessage);
        Assert.Equal(RenderPipelineMode.ModernV2, updated!.Request.Quality!.PipelineMode);
        Assert.Equal(customV2, updated.Request.Quality.EffectiveModernV2);
        Assert.Equal(RenderPipelineMode.ModernV2, updated.Preset.Export.Quality!.PipelineMode);
        Assert.Equal(customV2, updated.Preset.Export.Quality.EffectiveModernV2);

        // Classic default export does not enable ModernV2 settings override
        string classicDir = Path.Combine(MdaWorkRoot.Path("compat/20261206/output-v2-tests"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(classicDir);
        try
        {
            string[] libs = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
            foreach (string lib in libs) File.WriteAllBytes(Path.Combine(classicDir, lib), [1]);
            var classicDefault = EditorRenderEngineOptions.DefaultExportQuality(
                new EditorClassicRenderEngine(new(Path.Combine(classicDir, libs[0]), Path.Combine(classicDir, libs[1]), Path.Combine(classicDir, libs[2])), classicDir));
            Assert.Equal(RenderPipelineMode.ModernV2, classicDefault.PipelineMode);
            Assert.Null(classicDefault.ModernV2);
            var classicVm = new OutputSettingsViewModel(defaultQuality: classicDefault);
            Assert.True(classicVm.TryCreate(out var classicUpdated), classicVm.ValidationMessage);
            Assert.Equal(RenderPipelineMode.ModernV2, classicUpdated!.Request.Quality!.PipelineMode);
        }
        finally { Directory.Delete(classicDir, recursive: true); }
        return true;
    }, Token).WaitAsync(TimeSpan.FromSeconds(15), Token);

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
