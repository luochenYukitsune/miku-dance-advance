using System.Numerics;
using Mmd.Modern.Core;
using Mmd.Modern.Rendering.D3D12;
using Xunit;

namespace Mmd.Modern.Tests;

[Trait("Category", "Gpu")]
public sealed class D3D12OriginalStyleTests
{
    private static readonly ModernV2LightingFeedbackOptions NeutralFeedback = new(
        ChromaticAmbientTintStrength: 0f,
        AmbientFloorConvergence: 0f,
        DarkSceneAmbientFloor: 0f,
        RimStrength: 0f,
        TerminatorWarmBandStrength: 0f,
        ShadowHueShift: 0f,
        HairAnisotropicSpecularStrength: 0f,
        EnableToonMultiLightBanding: false);

    private static OriginalFrameScene Wrap(OriginalStyleScene scene, bool worldSpaceSphere = true)
        => new(scene, options: new(OriginalAlphaBlendMode.Normal, true, false)
        {
            ModernV2 = new ModernV2Options(
                ToneMapping: ModernV2ToneMappingMode.None,
                LightingFeedback: NeutralFeedback,
                Shadow: new ModernV2ShadowOptions(EnableContactShadow: false),
                Features: new ModernV2FeatureOptions(UseWorldSpaceSphereMap: worldSpaceSphere))
        });

    private static float SrgbToLinear(float c)
        => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    private static float LinearToSrgb(float c)
    {
        c = Math.Clamp(c, 0f, 1f);
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
    }

    private static Vector3 SrgbToLinear(Vector3 c) => new(SrgbToLinear(c.X), SrgbToLinear(c.Y), SrgbToLinear(c.Z));
    private static Vector3 LinearToSrgb(Vector3 c) => new(LinearToSrgb(c.X), LinearToSrgb(c.Y), LinearToSrgb(c.Z));

    private static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Luminance(Vector3 c) => Vector3.Dot(c, new Vector3(0.2126f, 0.7152f, 0.0722f));

    internal static Vector4 EvaluateModernV2StageOracle(
        OriginalStyleScene scene,
        Vector4 diffuseTexSrgb,
        Vector4 sphereTexSrgb,
        OriginalSphereMode sphereMode,
        Vector3? normalOverride = null,
        Vector3? worldPosOverride = null)
    {
        var m = scene.Snapshot.Materials[0];
        var b = scene.Materials[0];
        Vector3 n = Vector3.Normalize(normalOverride ?? scene.Snapshot.Vertices[0].Normal);
        Vector3 lightDir = Vector3.Normalize(scene.Snapshot.LightDirection);
        Vector3 worldPos = worldPosOverride ?? Vector3.Zero;
        Vector3 viewDir = Vector3.Normalize(scene.Snapshot.Camera.Eye - worldPos);
        if (b.DoubleSided && scene.Snapshot.Indices.Length >= 3 && Vector3.Dot(n, viewDir) < 0f)
        {
            var vp = scene.Snapshot.Camera.ViewProjection(257, 191);
            static Vector2 Ndc(Vector3 p, Matrix4x4 m) { var c = Vector4.Transform(p, m); return new(c.X / c.W, c.Y / c.W); }
            var a0 = Ndc(scene.Snapshot.Vertices[(int)scene.Snapshot.Indices[0]].Position, vp);
            var a1 = Ndc(scene.Snapshot.Vertices[(int)scene.Snapshot.Indices[1]].Position, vp);
            var a2 = Ndc(scene.Snapshot.Vertices[(int)scene.Snapshot.Indices[2]].Position, vp);
            float crossZ = (a1.X - a0.X) * (a2.Y - a0.Y) - (a1.Y - a0.Y) * (a2.X - a0.X);
            bool isFrontFace = !scene.Snapshot.Camera.LeftHanded ? crossZ > 0f : crossZ < 0f;
            if (!isFrontFace) n = -n;
        }

        // Material without explicit Stage role or PhysicalStage resolves to Body (isCharacter = true).
        bool isCharacter = true;
        bool hasDiffTex = m.DiffuseTexture >= 0 && m.DiffuseTexture < scene.Snapshot.Textures.Count;
        bool hasToonTex = m.ToonTexture >= 0 && m.ToonTexture < scene.Snapshot.Textures.Count;
        bool hasSphTex = sphereMode != OriginalSphereMode.None && b.SphereTexture >= 0 && b.SphereTexture < scene.Snapshot.Textures.Count;

        Vector3 albedo = SrgbToLinear(new Vector3(m.Diffuse.X, m.Diffuse.Y, m.Diffuse.Z))
            * (hasDiffTex ? SrgbToLinear(new Vector3(diffuseTexSrgb.X, diffuseTexSrgb.Y, diffuseTexSrgb.Z)) : Vector3.One);
        Vector3 sphereLin = SrgbToLinear(new Vector3(sphereTexSrgb.X, sphereTexSrgb.Y, sphereTexSrgb.Z));
        if (sphereMode == OriginalSphereMode.Multiply && hasSphTex)
            albedo *= sphereLin;

        float alpha = Math.Clamp(m.Diffuse.W * (hasDiffTex ? diffuseTexSrgb.W : 1f), 0f, 1f);

        Vector3 profileLight = Vector3.Max(scene.Profile.LightAmbient, Vector3.Zero);
        float profilePeak = MathF.Max(profileLight.X, MathF.Max(profileLight.Y, profileLight.Z));
        float dayScale = Math.Clamp(profilePeak / 0.602f, 0f, 1.5f);
        Vector3 lightChroma = profilePeak > 1e-5f ? profileLight / profilePeak : Vector3.One;
        Vector3 lightColor = profilePeak <= 1e-5f ? Vector3.Zero : lightChroma * (profilePeak / 0.602f);

        float lightLuma = Luminance(lightColor);
        Vector3 charLightColor = lightLuma <= 1e-5f
            ? lightColor
            : Vector3.Max(Vector3.Lerp(new Vector3(lightLuma), lightColor, 0.70f), Vector3.Zero);

        Vector3 skyTint = Vector3.Max(SrgbToLinear(profileLight), new Vector3(0.24f, 0.27f, 0.34f) * MathF.Min(dayScale, 1.25f));
        Vector3 groundTint = skyTint * 0.65f;
        float hemi = Math.Clamp(n.Y * 0.5f + 0.5f, 0f, 1f);
        Vector3 lowFreqAmbient = Vector3.Lerp(groundTint, skyTint, hemi);
        Vector3 pmxAmbient = Vector3.Max(SrgbToLinear(m.Ambient), Vector3.Zero);
        Vector3 ambientBase = isCharacter ? pmxAmbient : Vector3.Max(pmxAmbient, lowFreqAmbient);

        float rawNdotL = Vector3.Dot(n, lightDir);
        float litFactor = SmoothStep(-0.04f, 0.58f, rawNdotL);
        Vector3 toonFactor;
        if (hasToonTex)
        {
            // Fixture uses a 1x1 texture at ToonTexture=0 -> constant linear sample.
            var toonTex = scene.Snapshot.Textures[m.ToonTexture];
            toonFactor = SrgbToLinear(new Vector3(toonTex.Rgba[0] / 255f, toonTex.Rgba[1] / 255f, toonTex.Rgba[2] / 255f));
        }
        else
        {
            float cel = SmoothStep(0.45f, 0.55f, litFactor);
            toonFactor = Vector3.Lerp(SrgbToLinear(b.ToonShadowColor), Vector3.One, cel);
        }

        Vector3 litLight = Vector3.Max(charLightColor * 1.05f, ambientBase);
        Vector3 shadowBase = Vector3.Max(charLightColor * 0.92f, ambientBase);
        float envFloor = 0.18f * Math.Clamp(Luminance(ambientBase), 0f, 1f);
        Vector3 shadowLight = Vector3.Lerp(toonFactor * shadowBase, ambientBase, envFloor);
        Vector3 directColor = albedo * Vector3.Lerp(shadowLight, litLight * toonFactor, litFactor);

        Vector3 h = Vector3.Normalize(lightDir + viewDir);
        float ndoth = Math.Clamp(Vector3.Dot(n, h), 0f, 1f);
        float specPow = MathF.Max(m.Shininess, 1f);
        float specRaw = ndoth > 1e-5f ? MathF.Pow(ndoth, specPow) : 0f;
        if (isCharacter && specPow > 1.5f)
            specRaw = SmoothStep(0.18f, 0.62f, specRaw) * 0.16f + SmoothStep(0.42f, 0.78f, specRaw) * 0.38f;
        Vector3 spec = SrgbToLinear(m.Specular) * charLightColor * (specRaw * litFactor);

        if (sphereMode == OriginalSphereMode.Add && hasSphTex)
        {
            float sphLuma = Luminance(sphereLin);
            float sphGate = SmoothStep(0.005f, 0.04f, sphLuma);
            if (sphGate > 1e-4f)
            {
                float celGain = 0.45f + (1.10f - 0.45f) * SmoothStep(0.06f, 0.35f, sphLuma);
                float litGate = SmoothStep(0.14f, 0.62f, litFactor);
                float sp28 = MathF.Pow(ndoth, 28f);
                float specCore = SmoothStep(0.28f, 0.60f, sp28) * 0.14f + SmoothStep(0.52f, 0.86f, sp28) * 0.28f;
                float metalRim = MathF.Pow(1f - Math.Clamp(MathF.Abs(Vector3.Dot(n, viewDir)), 0f, 1f), 3f)
                    * SmoothStep(0.04f, 0.18f, sphLuma) * 0.08f;
                Vector3 sphSafe = Vector3.Max(sphereLin, new Vector3(1e-3f));
                Vector3 specTint = Vector3.Lerp(Vector3.One, sphSafe / sphSafe.Length(), 0.35f);
                float directPeak = MathF.Max(directColor.X, MathF.Max(directColor.Y, directColor.Z));
                float sphHeadroom = 0.22f + (1.0f - 0.22f) * Math.Clamp(1.14f - directPeak, 0f, 1f);
                spec += (Vector3.Min(sphereLin, new Vector3(1.15f)) * (celGain * 0.45f)
                    + specTint * ((specCore + metalRim) * Math.Clamp(sphLuma * 2.0f, 0f, 1f)))
                    * (sphGate * litGate * sphHeadroom) * charLightColor;
            }
        }

        Vector3 hdr = directColor + spec;
        Vector3 bgLin = SrgbToLinear(new Vector3(20f / 255f, 24f / 255f, 32f / 255f));
        Vector3 blendedLin = hdr * alpha + bgLin * (1f - alpha);
        return new Vector4(LinearToSrgb(blendedLin), 1f);
    }

    [Fact]
    public void ActualRendererMatchesCpuSurfaceAndRepeatsOnSameAndFreshDevices()
    {
        using var session = new D3D12FrameSession();
        var diffTex = new Vector4(128f / 255f, 192f / 255f, 64f / 255f, 160f / 255f);
        var sphTex = new Vector4(64f / 255f, 128f / 255f, 192f / 255f, 208f / 255f);
        foreach (var mode in new[] { OriginalSphereMode.None, OriginalSphereMode.Multiply, OriginalSphereMode.Add })
        foreach (float d in new[] { -.25f, 0, 1/6f, 1/3f, 1 })
        {
            var raw = Fixture(mode, d);
            var scene = Wrap(raw);
            var frame = session.Capture(scene, 257, 191);
            Vector4 expected = EvaluateModernV2StageOracle(raw, diffTex, sphTex, mode);
            int centerIdx = (95 * 257 + 128) * 4;
            for (int c = 0; c < 4; c++)
            {
                float got = frame.Rgba[centerIdx + c];
                float exp = expected[c] * 255f;
                float diff = MathF.Abs(got - exp);
                Assert.True(diff <= 1.5f,
                    $"mode={mode}, d={d}, c={c}: got=({frame.Rgba[centerIdx]},{frame.Rgba[centerIdx + 1]},{frame.Rgba[centerIdx + 2]},{frame.Rgba[centerIdx + 3]}), " +
                    $"exp=({expected.X * 255f:F2},{expected.Y * 255f:F2},{expected.Z * 255f:F2},{expected.W * 255f:F2}), diff={diff:F2}");
            }
            Assert.Equal(frame.Rgba, session.Capture(scene, 257, 191).Rgba);
            using var fresh = new D3D12FrameSession();
            Assert.Equal(frame.Rgba, fresh.Capture(scene, 257, 191).Rgba);
            Assert.Empty(session.LastDebugMessages);
        }
    }

    [Fact]
    public void SphereProjectionUsesVertexRawNormalAndExplicitAsymmetricRotation()
    {
        using var session = new D3D12FrameSession();
        var scene = Fixture(OriginalSphereMode.Add, 1);
        Vector3 raw = new(.2f, .9f, -.7f);
        var rotation = Matrix4x4.CreateRotationZ(.7f) * Matrix4x4.CreateRotationY(.3f);
        var image = new SceneTexture("sphere quadrants", 2, 2, [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 0, 255]);
        var mesh = scene.Snapshot;
        var vertices = mesh.Vertices.ToArray();
        for (int i = 0; i < vertices.Length; i++) vertices[i] = vertices[i] with { Normal = raw };
        var m = mesh.Materials[0] with { Diffuse = new(0, 0, 0, 1), Ambient = Vector3.Zero, Specular = Vector3.Zero };
        mesh = new(vertices, mesh.Indices, [m], [mesh.Textures[0], image], camera: mesh.Camera, lightDirection: raw);
        var rotated = Wrap(new(mesh, scene.Materials, scene.Profile with { SphereRotation = rotation }), worldSpaceSphere: false);
        var identity = Wrap(new(mesh, scene.Materials, scene.Profile with { SphereRotation = Matrix4x4.Identity }), worldSpaceSphere: false);
        var frame = session.Capture(rotated, 257, 191);
        var uv = OriginalStyleMath.SphereUv(raw, rotation);
        int sx = Math.Clamp((int)(uv.X * 2), 0, 1), sy = Math.Clamp((int)(uv.Y * 2), 0, 1), offset = (sy * 2 + sx) * 4;
        var sphTex = new Vector4(image.Rgba[offset] / 255f, image.Rgba[offset + 1] / 255f, image.Rgba[offset + 2] / 255f, image.Rgba[offset + 3] / 255f);
        var diffTex = new Vector4(128f / 255f, 192f / 255f, 64f / 255f, 160f / 255f);
        Vector4 expected = EvaluateModernV2StageOracle(rotated.Surface, diffTex, sphTex, OriginalSphereMode.Add);
        for (int c = 0; c < 3; c++)
            Assert.InRange(MathF.Abs(frame.Rgba[(95 * 257 + 128) * 4 + c] - expected[c] * 255f), 0f, 1.5f);
        Assert.NotEqual(frame.Rgba, session.Capture(identity, 257, 191).Rgba);
    }

    [Fact]
    public void PmxWindingFacesCameraAndBackFacesCullWhileBothFacesRemainVisible()
    {
        using var session = new D3D12FrameSession();
        var source = Fixture(OriginalSphereMode.None, 1);
        var old = source.Snapshot;
        uint[] front = [0, 2, 1, 0, 3, 2], back = [0, 1, 2, 0, 2, 3];
        OriginalFrameScene Scene(uint[] indices, bool bothFaces) => Wrap(new(
            new(old.Vertices, indices, old.Materials, old.Textures, camera: old.Camera, lightDirection: old.LightDirection),
            [source.Materials[0] with { DoubleSided = bothFaces }], source.Profile));
        int center = (95 * 257 + 128) * 4;
        byte[] background = [20, 24, 32, 255];
        var visible = session.Capture(Scene(front, false), 257, 191);
        Assert.NotEqual(background, visible.Rgba.AsSpan(center, 4).ToArray());
        Assert.Equal(background, session.Capture(Scene(back, false), 257, 191).Rgba.AsSpan(center, 4).ToArray());
        Assert.Equal(visible.Rgba, session.Capture(Scene(front, true), 257, 191).Rgba);
        Assert.Equal(visible.Rgba, session.Capture(Scene(back, true), 257, 191).Rgba);
    }

    [Fact]
    public void ActualBlinnUsesEyePositionSpecularColourAndZeroPowerFallback()
    {
        using var session = new D3D12FrameSession();
        var reference = Fixture(OriginalSphereMode.None, MathF.Sqrt(.75f));
        var mesh = reference.Snapshot;
        var material = mesh.Materials[0] with { Diffuse = new(0, 0, 0, 1), Specular = new(.4f, .2f, .1f), Shininess = 0, DiffuseTexture = -1 };
        mesh = new(mesh.Vertices, mesh.Indices, [material], camera: mesh.Camera, lightDirection: mesh.LightDirection);
        var rawScene = new OriginalStyleScene(mesh, [new(Vector3.One, -1, OriginalSphereMode.None, true)], reference.Profile);
        var scene = Wrap(rawScene);
        var frame = session.Capture(scene, 257, 191);
        Vector4 expected = EvaluateModernV2StageOracle(rawScene, Vector4.One, Vector4.One, OriginalSphereMode.None);
        for (int c = 0; c < 4; c++)
            Assert.InRange(MathF.Abs(frame.Rgba[(95 * 257 + 128) * 4 + c] - expected[c] * 255f), 0f, 1.5f);
        var highPower = Wrap(new(new(mesh.Vertices, mesh.Indices, [material with { Shininess = 32 }], camera: mesh.Camera, lightDirection: mesh.LightDirection), scene.Surface.Materials, reference.Profile));
        Assert.NotEqual(frame.Rgba, session.Capture(highPower, 257, 191).Rgba);
        var movedEye = mesh.Camera with { Eye = new(3, 0, -5) };
        var changedView = Wrap(new(new(mesh.Vertices, mesh.Indices, mesh.Materials, camera: movedEye, lightDirection: mesh.LightDirection), scene.Surface.Materials, reference.Profile));
        Assert.NotEqual(frame.Rgba, session.Capture(changedView, 257, 191).Rgba);
    }

    [Fact]
    public void CutoutDiscardsRawCombinedAlpha()
    {
        using var session = new D3D12FrameSession();
        var scene = Fixture(OriginalSphereMode.Multiply, 1);
        var s = scene.Snapshot;
        var texture = new SceneTexture("alpha zero", 1, 1, [255, 255, 255, 0]);
        var wrapped = Wrap(new(new(s.Vertices, s.Indices, s.Materials, [texture, s.Textures[1]], camera: s.Camera, lightDirection: s.LightDirection), scene.Materials, scene.Profile));
        Assert.Equal(new byte[] { 20, 24, 32, 255 }, session.Capture(wrapped, 257, 191).Rgba.AsSpan((95 * 257 + 128) * 4, 4).ToArray());
    }

    public static OriginalStyleScene Fixture(OriginalSphereMode mode,float d)
    {
        var quad=D3D12MeshTests.Quad();
        var vertices=quad.Vertices.ToArray();
        for(int i=0;i<vertices.Length;i++) vertices[i]=vertices[i] with {Normal=new(MathF.Sqrt(1-d*d),0,-d)};
        var m=new SceneMaterial("surface",0,6,new(.6f,.3f,.2f,.8f),Vector3.Zero,Vector3.Zero,8,0);
        var mesh=new SceneSnapshot(vertices,quad.Indices,[m],[new("diffuse",1,1,[128,192,64,160]),new("sphere",1,1,[64,128,192,208])],camera:quad.Camera,lightDirection:-Vector3.UnitZ);
        return new(mesh,[new(new(.8f,.6f,.4f),mode==OriginalSphereMode.None?-1:1,mode,true)],new(Vector3.One,Vector3.One,Matrix4x4.Identity,OriginalTextureSampling.PointClamp));
    }
}
