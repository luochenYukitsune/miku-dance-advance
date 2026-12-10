using System.Numerics;
using Mmd.Modern.Core;
using Mmd.Modern.Rendering.D3D12;
using Xunit;

namespace Mmd.Modern.Tests;

[Trait("Category", "Gpu")]
public sealed class D3D12ModernShadowProjectionTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(4, 0)]
    [InlineData(4, 13)]
    public void ActualLightDirectionAndWorldFitRetainCameraInvisibleCaster(float casterX, float worldX)
    {
        var original = D3D12OriginalFrameTests.Shadow(true); var mesh = original.Surface.Snapshot;
        Vector3 incoming = Vector3.Normalize(new Vector3(casterX, 0, -1));
        var vertices = mesh.Vertices.ToArray();
        for (int i = 0; i < vertices.Length; i++) vertices[i] = vertices[i] with
        {
            Position = vertices[i].Position + (i >= 4 ? new Vector3(casterX, 0, 0) : Vector3.Zero), Normal = incoming
        };
        var world = Matrix4x4.CreateTranslation(worldX, 0, 0);
        var camera = mesh.Camera with { Eye = mesh.Camera.Eye + new Vector3(worldX, 0, 0), Target = mesh.Camera.Target + new Vector3(worldX, 0, 0) };
        var surface = new OriginalStyleScene(new(vertices, mesh.Indices, mesh.Materials, world: world, camera: camera, lightDirection: incoming),
            original.Surface.Materials, original.Surface.Profile);
        var shadow = original.Options!.SelfShadow! with { LightViewProjection = ModernDirectionalShadowProjection.Fit(surface.Snapshot) };
        var normalizedSurface = new OriginalStyleScene(
            surface.Snapshot,
            surface.Materials,
            surface.Profile with { LightAmbient = new(0.602f) });
        var frame = new OriginalFrameScene(
            normalizedSurface,
            options: original.Options with
            {
                SelfShadow = shadow,
                ModernV2 = new(
                    ToneMapping: ModernV2ToneMappingMode.None,
                    LightingFeedback: new ModernV2LightingFeedbackOptions(
                        ChromaticAmbientTintStrength: 0f,
                        AmbientFloorConvergence: 0f,
                        DarkSceneAmbientFloor: 0f,
                        RimStrength: 0f,
                        TerminatorWarmBandStrength: 0f,
                        ShadowHueShift: 0f,
                        HairAnisotropicSpecularStrength: 0f,
                        EnableToonMultiLightBanding: false),
                    Shadow: new ModernV2ShadowOptions(EnableContactShadow: false))
            },
            materials: original.Materials);
        using var renderer = new D3D12FrameSession();
        var image = renderer.Capture(frame, 257, 191);
        // PCSM's 16-tap filter + 3% edge smoothstep keeps shadowed Toon=0.2 at ~49..53 (vs 255 lit).
        Assert.InRange(image.Rgba[(95 * 257 + 128) * 4], 49, 55);
        if (casterX == 4)
        {
            Assert.True(renderer.Statistics!.SceneDrawCalls >= 1);
        }
        var noCaster = new OriginalFrameScene(surface, options: frame.Options,
            materials: [frame.Materials[0], frame.Materials[1] with { CastSelfShadow = false }]);
        var lit = renderer.Capture(noCaster, 257, 191);
        D3D12OriginalFrameTests.AssertPixel(lit, 128, 95, Vector4.One);
        Assert.NotEqual(image.Rgba, lit.Rgba);
        D3D12OriginalFrameTests.Save($"modern-fit-caster-{casterX}-world-{worldX}", image);
    }
}
