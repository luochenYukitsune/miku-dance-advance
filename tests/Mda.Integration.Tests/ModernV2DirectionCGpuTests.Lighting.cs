// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class ModernV2DirectionCGpuTests
{
    [Fact]
    public void AutoCharacterLight_SmallBudgetsLimitRoomFillAndReflections_WithoutLimitingExplicitLinks()
    {
        var stageId = Guid.NewGuid();
        var characterId = Guid.NewGuid();
        var lamp = new NativeSceneLight(Guid.NewGuid(), "Room lamp", SceneLightKind.Point,
            new(-1.2f, 0f, -1f), Quaternion.Identity, Vector3.One,
            Intensity: 10f, Range: 10f, AimDistance: 1f, CastShadows: false,
            Receivers: new(SceneLightReceiverMode.StageAndCharacters, [stageId]));
        var explicitLamp = lamp with { Receivers = new(SceneLightReceiverMode.StageAndCharacters, [stageId, characterId]) };
        using var session = new D3D12FrameSession();

        Assert.All(new[] { MaterialSemanticRole.Cloth, MaterialSemanticRole.Metal }, role =>
        {
            var normal = role == MaterialSemanticRole.Metal ? new Vector3(0f, 0.14f, -1f) : -Vector3.UnitZ;
            var frame = CreateQuadScene([GrayQuad(role.ToString(), role), GrayQuad("Room", MaterialSemanticRole.Stage)],
                Vector3.UnitZ, new(0.30f), normal: normal);
            OriginalFrameMaterialFlags[] flags =
            [
                frame.Materials[0] with { LightReceiverObjectId = characterId },
                frame.Materials[1] with { LightReceiverObjectId = stageId, UseSceneLighting = true, PhysicalStage = true },
            ];
            byte[] Sample(float budget, bool explicitLink = false)
            {
                var settings = new ViewModernV2Options(MultiLightMaxContribution: budget);
                var scene = new OriginalFrameScene(frame.Surface, options: LightingOptions(settings.ToCoreOptions()),
                    materials: flags, lighting: new SceneLightingSnapshot([explicitLink ? explicitLamp : lamp]));
                return CaptureLightingPixel(session, scene, $"{role} explicit={explicitLink} budget={budget}");
            }

            var off = Sample(0f);
            var threshold = Sample(0.0001f);
            var aboveThreshold = Sample(0.00011f);
            var low = Sample(0.01f);
            var medium = Sample(0.30f);
            var full = Sample(0.85f);
            var explicitZero = Sample(0f, explicitLink: true);
            var explicitFull = Sample(0.85f, explicitLink: true);

            // Crossing the former cutoff must not switch the whole room reflection on or off.
            Assert.InRange(MaxRgbDelta(off, threshold), 0, 1);
            Assert.InRange(MaxRgbDelta(off, aboveThreshold), 0, 1);
            Assert.InRange(MaxRgbDelta(off, low), 0, 8);
            Assert.True(Luma(medium) > Luma(low) && Luma(full) >= Luma(medium));
            Assert.Equal(explicitFull, explicitZero);
            Assert.True(LumaDelta(off, explicitZero) > 20);
        });
    }

    [Fact]
    public void LightingFeedbackStrength_TinyValuesStayCloseToTheNeutralPaletteUnderSky()
    {
        using var session = new D3D12FrameSession();
        var sky = CreateRedBlueSky(0f);
        QuadMaterialSpec[] materials =
        [
            GrayQuad("Metal", MaterialSemanticRole.Metal),
            GrayQuad("Leather", MaterialSemanticRole.Cloth),
            GrayQuad("Cloth", MaterialSemanticRole.Cloth),
        ];
        Assert.All(materials, material =>
        {
            var frame = CreateQuadScene([material], Vector3.UnitZ, new(0.02f));
            byte[] Sample(float strength)
            {
                var settings = new ViewModernV2Options(LightingFeedbackStrength: strength);
                var scene = new OriginalFrameScene(frame.Surface, options: LightingOptions(settings.ToCoreOptions()),
                    materials: frame.Materials, lighting: SceneLightingSnapshot.Empty);
                return CaptureLightingPixel(session, scene, $"{material.Name} feedback={strength}", sky);
            }

            var off = Sample(0f);
            var neutral = new OriginalFrameScene(frame.Surface,
                options: LightingOptions(new ViewModernV2Options(LightingFeedbackStrength: 0f).ToCoreOptions()),
                materials: frame.Materials, lighting: SceneLightingSnapshot.Empty);
            Assert.Equal(CaptureChecked(session, neutral, sky).Rgba, CaptureChecked(session, neutral, CreateRedBlueSky(MathF.PI)).Rgba);
            var threshold = Sample(0.0001f);
            var aboveThreshold = Sample(0.00011f);
            var low = Sample(0.001f);
            var medium = Sample(0.30f);
            var full = Sample(1f);
            var boosted = Sample(2f);

            Assert.InRange(MaxRgbDelta(off, threshold), 0, 1);
            Assert.InRange(MaxRgbDelta(off, aboveThreshold), 0, 1);
            Assert.InRange(MaxRgbDelta(off, low), 0, 3);
            if (material.Role == MaterialSemanticRole.Metal)
            {
                Assert.True(medium[0] > low[0] && full[0] > medium[0] && boosted[0] >= full[0]);
                Assert.True(full[0] > full[2] + 20);
            }
        });
    }

    [Fact]
    public void GgxDirectHighlight_GemPeakDoesNotDimAsShininessIncreases()
    {
        using var session = new D3D12FrameSession();
        var options = LightingOptions(new(ModernV2ToneMappingMode.GtUchimura,
            LightingFeedback: new() { CharacterSpecularIblStrength = 0f }));
        // N, V and L coincide at the center. No sky or native lamp contributes to this peak.
        float[] powers = [20f, 40f, 60f, 80f, 100f, 120f];
        var peaks = powers.Select(power =>
        {
            var frame = CreateQuadScene([GrayQuad("Gem", MaterialSemanticRole.Body, power)], -Vector3.UnitZ, new(0.02f));
            var scene = new OriginalFrameScene(frame.Surface, options: options, materials: frame.Materials);
            return Luma(CaptureLightingPixel(session, scene, $"Gem shininess={power}"));
        }).ToArray();

        for (int i = 1; i < peaks.Length; i++)
            Assert.True(peaks[i] >= peaks[i - 1], $"GGX peak dropped between shininess {powers[i - 1]} and {powers[i]}");
        Assert.True(peaks[^1] > peaks[0]);
    }

    private static QuadMaterialSpec GrayQuad(string name, MaterialSemanticRole role, float shininess = 32f)
        => new(name, role, new(0.65f, 0.65f, 0.65f, 1f), Vector3.Zero, shininess);

    private static OriginalFrameOptions LightingOptions(ModernV2Options options)
        => new(OriginalAlphaBlendMode.Normal, true, false, PipelineMode: RenderPipelineMode.ModernV2) { ModernV2 = options };

    private static byte[] CaptureLightingPixel(D3D12FrameSession session, OriginalFrameScene scene,
        string label, D3D12SkyEnvironmentDescriptor? sky = null)
    {
        var image = CaptureChecked(session, scene, skyEnvironment: sky);
        var pixel = SampleQuadCenter(image, 0, scene.Materials.Count);
        TestContext.Current.TestOutputHelper?.WriteLine($"{label} RGBA=({string.Join(",", pixel)})");
        return pixel;
    }

    private static int MaxRgbDelta(byte[] a, byte[] b)
        => Math.Max(Math.Abs(a[0] - b[0]), Math.Max(Math.Abs(a[1] - b[1]), Math.Abs(a[2] - b[2])));
}
