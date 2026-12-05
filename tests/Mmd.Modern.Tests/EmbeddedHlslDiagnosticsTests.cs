using System.Text.RegularExpressions;
using Mmd.Modern.Core;
using Mmd.Modern.Rendering.D3D12;
using Vortice.D3DCompiler;
using Xunit;

namespace Mmd.Modern.Tests;

/// <summary>
/// Non-GPU CPU tests for embedded HLSL resource loading, FXC/DXC compilation,
/// and 1-based #line filename/line diagnostic accuracy across preambles and pruned #ifdef branches.
/// </summary>
public sealed class EmbeddedHlslDiagnosticsTests
{
    [Fact]
    public void AllEmbeddedHlslResourcesLoadNonEmptyAndRawHostSourcesLackLinePrefix()
    {
        var names = D3D12EmbeddedShaders.ListEmbeddedShaderNames();
        Assert.Equal(108, names.Count);

        foreach (string name in names)
        {
            string raw = D3D12EmbeddedShaders.ReadRaw(name);
            Assert.False(string.IsNullOrWhiteSpace(raw), $"Embedded shader '{name}' should not be empty.");
            Assert.DoesNotContain("\r", raw, StringComparison.Ordinal);

            string withLine = D3D12EmbeddedShaders.ReadWithLineDirective(name);
            Assert.StartsWith($"#line 1 \"Shaders/{name}\"\n", withLine, StringComparison.Ordinal);
        }

        // SHA-256 baseline-pinned raw host strings must NOT have #line prepended.
        Assert.False(OriginalFrameShaders.Source.StartsWith("#line ", StringComparison.Ordinal));
        Assert.False(OriginalFrameShaders.GiSource.StartsWith("#line ", StringComparison.Ordinal));
        Assert.False(OriginalFrameShaders.NativeSource.StartsWith("#line ", StringComparison.Ordinal));
        Assert.False(OriginalStyleShaders.Source.StartsWith("#line ", StringComparison.Ordinal));
    }

    [Fact]
    public void StandaloneEmbeddedFxcShadersCompileCleanly()
    {
        var requests = new List<D3D12FxcShaderRequest>();
        requests.AddRange(D3D12BloomPass.GetPrewarmRequests(alphaCoverage: false));
        requests.AddRange(D3D12BloomPass.GetPrewarmRequests(alphaCoverage: true));
        requests.AddRange(D3D12DepthRimPass.GetPrewarmRequests(alphaCoverage: false));
        requests.AddRange(D3D12DepthRimPass.GetPrewarmRequests(alphaCoverage: true));
        requests.AddRange(D3D12DiffusionPass.GetPrewarmRequests(alphaCoverage: false));
        requests.AddRange(D3D12DiffusionPass.GetPrewarmRequests(alphaCoverage: true));
        requests.AddRange(D3D12Fsr1Pass.GetPrewarmRequests());
        requests.AddRange(D3D12SmaaPass.GetPrewarmRequests(SmaaQuality.High, alphaCoverage: false)
            .Select(r => r with { EntryPoint = r.EntryPoint.Replace("Blend", "Neighborhood", StringComparison.Ordinal) }));
        requests.AddRange(D3D12SmaaPass.GetPrewarmRequests(SmaaQuality.Ultra, alphaCoverage: true)
            .Select(r => r with { EntryPoint = r.EntryPoint.Replace("Blend", "Neighborhood", StringComparison.Ordinal) }));
        requests.AddRange(D3D12ToneCurvePass.GetPrewarmRequests());
        requests.Add(new(D3D12ExposurePass.Source, "VSMain", "exposure.hlsl", "vs_5_1", ShaderFlags.EnableStrictness));
        requests.Add(new(D3D12ExposurePass.Source, "PSMain", "exposure.hlsl", "ps_5_1", ShaderFlags.EnableStrictness));
        requests.Add(new(D3D12RenderScalePass.Source, "VSMain", "renderscale.hlsl", "vs_5_1", ShaderFlags.EnableStrictness));
        requests.Add(new(D3D12RenderScalePass.Source, "PSMain", "renderscale.hlsl", "ps_5_1", ShaderFlags.EnableStrictness));

        var ct = TestContext.Current.CancellationToken;
        foreach (var req in requests)
        {
            byte[] bytecode = D3D12FxcShaderCache.Compile(
                req.Source, req.EntryPoint, req.SourceName, req.Profile, req.Flags, cancellationToken: ct);
            Assert.NotEmpty(bytecode);
        }
    }

    [Fact]
    public void StandaloneEmbeddedDxcShadersCompileCleanlyWithDefines()
    {
        var compiler = CreateDxcCompiler();
        var ct = TestContext.Current.CancellationToken;

        var denoise = compiler.CompileCompute(
            D3D12RayGiDenoiser.Source, "CSMain", "cs_6_5",
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["TEMPORAL"] = "0" });
        Assert.NotEmpty(denoise.Dxil);

        var temporalDenoise = compiler.CompileCompute(
            D3D12RayGiDenoiser.Source, "CSMain", "cs_6_5",
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["TEMPORAL"] = "1" });
        Assert.NotEmpty(temporalDenoise.Dxil);

        var clusterBuild = compiler.CompileCompute(D3D12ClusteredLightPass.BuildSource, "CSBuildClusters", "cs_6_5");
        Assert.NotEmpty(clusterBuild.Dxil);

        var clusterCull = compiler.CompileCompute(D3D12ClusteredLightPass.CullSource, "CSCullLights", "cs_6_5");
        Assert.NotEmpty(clusterCull.Dxil);

        var rayGiSw = compiler.CompileCompute(D3D12RayGiShaders.Source(hardware: false, textureMorph: false, nativeLights: false), "CSMain", "cs_6_5");
        Assert.NotEmpty(rayGiSw.Dxil);

        // Also check DXC FXC parity on tone curve cancellation token unused warning suppression
        Assert.NotEmpty(D3D12FxcShaderCache.Compile(D3D12ToneCurvePass.Source, "PSMain", "tone-curve.hlsl", "ps_5_1",
            ShaderFlags.EnableStrictness, cancellationToken: ct));
    }

    [Fact]
    public void FxcErrorReportsExactEmbeddedHlslFilenameAndOneBasedLineNumberAfterPreamble()
    {
        string raw = D3D12EmbeddedShaders.ReadRaw("ToneCurve.hlsl");
        string[] lines = raw.Split('\n');
        int zeroBasedTarget = Array.FindIndex(lines, static l => l.Contains("float peak = max(", StringComparison.Ordinal));
        Assert.True(zeroBasedTarget >= 10, "Expected target expression inside ToneCurve.hlsl");
        int expectedOneBasedLine = zeroBasedTarget + 1;

        lines[zeroBasedTarget] = "    float peak = mda_undefined_symbol_for_line_check;";
        string brokenWithPreamble = "#define FOO 1\n#define BAR 2\n#define BAZ 3\n"
            + "#line 1 \"Shaders/ToneCurve.hlsl\"\n"
            + string.Join('\n', lines);

        var ex = Assert.ThrowsAny<Exception>(() =>
            D3D12FxcShaderCache.Compile(brokenWithPreamble, "PSMain", "wrapper.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains($"Shaders/ToneCurve.hlsl({expectedOneBasedLine},", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DxcErrorReportsExactEmbeddedHlslFilenameAndOneBasedLineNumberAfterDefinesAndConcatenation()
    {
        var compiler = CreateDxcCompiler();
        string raw = D3D12EmbeddedShaders.ReadRaw("RayGiDenoiser.hlsl");
        string[] lines = raw.Split('\n');
        int zeroBasedTarget = Array.FindIndex(lines, static l => l.Contains("float4 center=Input[index];", StringComparison.Ordinal));
        Assert.True(zeroBasedTarget >= 5, "Expected target expression inside RayGiDenoiser.hlsl");
        int expectedOneBasedLine = zeroBasedTarget + 1;

        lines[zeroBasedTarget] = "    float4 center = mda_missing_dxc_symbol;";
        string brokenSource =
            "#define TEST_PREAMBLE_A 1\n" +
            "#define TEST_PREAMBLE_B 2\n" +
            "#line 1 \"Shaders/RayGiDenoiser.hlsl\"\n" +
            string.Join('\n', lines);

        var ex = Assert.Throws<DxcShaderCompilationException>(() =>
            compiler.CompileCompute(brokenSource, "CSMain", "cs_6_5",
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["TEMPORAL"] = "0" }));

        Assert.Contains($"Shaders/RayGiDenoiser.hlsl:{expectedOneBasedLine}:", ex.Diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public void StyleShaderAssemblerTracksLineNumbersAcrossPrunedIfdefBranchesAndLineContinuations()
    {
        const string moduleHlsl =
            "#define MDA_MULTILINE_ADD(a, b) \\\n" +
            "    ((a) + \\\n" +
            "     (b))\n" +
            "#ifdef MDA_NONEXISTENT_FLAG\n" +
            "    float skippedLine1 = 1.0;\n" +
            "    float skippedLine2 = 2.0;\n" +
            "#else\n" +
            "    #ifdef MDA_STYLE_TARGET_PS\n" +
            "    float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color) {\n" +
            "        float sum = MDA_MULTILINE_ADD(1.0, 2.0);\n" +
            "        float bad = mda_undefined_plugin_var;\n" +
            "        return float4(color.rgb * (sum + bad), color.a);\n" +
            "    }\n" +
            "    #endif\n" +
            "#endif\n";

        // 1-based line of `float bad = mda_undefined_plugin_var;` inside moduleHlsl is line 11.
        const int expectedPluginLine = 11;

        var module = new D3D12PluginShaderModule(
            ModuleId: "diag.line.check",
            HlslSource: moduleHlsl,
            Hooks: D3D12StyleShaderHookMask.FinalEntryPost,
            GeometryRequirements: D3D12StyleGeometryRequirements.None);

        string assembled = D3D12StyleShaderAssembler.AssemblePixelSource(
            "PSSurface",
            module,
            module.EffectiveHooks,
            module.GeometryRequirements,
            nativeLights: false,
            gi: false,
            textureMorph: false,
            subTexture: false,
            characterToon: false,
            preserveDirectLightPalette: false);

        // Must never emit a #line directive inside a backslash line continuation.
        string[] assembledLines = assembled.Split('\n');
        for (int i = 0; i < assembledLines.Length - 1; i++)
        {
            if (assembledLines[i].EndsWith('\\'))
                Assert.False(assembledLines[i + 1].StartsWith("#line ", StringComparison.Ordinal),
                    $"Unexpected #line injected inside backslash line continuation after line {i + 1}: '{assembledLines[i]}'");
        }

        // Must contain a #line directive resuming inside PluginModule:diag_line_check.hlsl after pruned branch lines.
        Assert.Matches(new Regex(@"#line \d+ ""PluginModule:diag_line_check\.hlsl"""), assembled);

        var ex = Assert.ThrowsAny<Exception>(() =>
            D3D12FxcShaderCache.Compile(assembled, "PSSurface", "style-diag.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains($"PluginModule:diag_line_check.hlsl({expectedPluginLine},", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StyleShaderAssemblerHostShaderPreservesOriginalStyleHlslLineNumbersWhenPruned()
    {
        var module = D3D12StyleShaderAssembler.DefaultStylizedHostModule;
        string assembled = D3D12StyleShaderAssembler.AssemblePixelSource(
            "PSSurface",
            module,
            module.EffectiveHooks,
            module.GeometryRequirements,
            nativeLights: false,
            gi: false,
            textureMorph: false,
            subTexture: false,
            characterToon: false,
            preserveDirectLightPalette: false);

        Assert.Contains("\"Shaders/StylePixelHostCore.hlsl\"", assembled, StringComparison.Ordinal);
        Assert.Contains("\"Shaders/StylePixelHostSurface.hlsl\"", assembled, StringComparison.Ordinal);
        Assert.DoesNotContain("#define MDA_STYLE_HAS_HOOK_SHADER", assembled, StringComparison.Ordinal);

        // Also confirm full pixel compile succeeds with pruned branches + #line directives intact.
        byte[] ps = D3D12StyleShaderAssembler.CompilePixel(
            "host-stylized",
            "PSSurface",
            module,
            module.EffectiveHooks,
            module.GeometryRequirements,
            nativeLights: false,
            gi: false,
            textureMorph: false,
            subTexture: false,
            characterToon: false,
            preserveDirectLightPalette: false);
        Assert.NotEmpty(ps);
    }

    [Fact]
    public void OriginalPcfShadowShaderPreservesExactOriginalFrameAndGiLineNumbers()
    {
        string[] frameLines = OriginalFrameShaders.Source.Split('\n');
        int frameTarget = Array.FindIndex(frameLines, static l => l.Contains("float4 PSColor():SV_Target", StringComparison.Ordinal));
        Assert.True(frameTarget >= 40, "Expected PSColor near the end of OriginalFrame.hlsl");
        int expectedFrameLine = frameTarget + 1;

        frameLines[frameTarget] = "float4 PSColor():SV_Target { return mda_pcf_frame_line_err; }";
        string brokenFrame = D3D12EmbeddedShaders.PrependLineDirective("OriginalFrame.hlsl", string.Join('\n', frameLines));
        string transformedFrame = OriginalPcfShadowShader.Apply(brokenFrame);

        var frameEx = Assert.ThrowsAny<Exception>(() =>
            D3D12FxcShaderCache.Compile(transformedFrame, "PSColor", "pcf-frame-diag.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains($"Shaders/OriginalFrame.hlsl({expectedFrameLine},", frameEx.Message, StringComparison.Ordinal);

        string[] giLines = OriginalFrameShaders.GiSource.Split('\n');
        int giTarget = Array.FindIndex(giLines, static l => l.Contains("color.rgb+=transport.rgb*GiSurfaceStrength;", StringComparison.Ordinal));
        Assert.True(giTarget >= 60, "Expected PSSurfaceGi tail statement near the end of OriginalFrameGi.hlsl");
        int expectedGiLine = giTarget + 1;

        giLines[giTarget] = "        color.rgb+=mda_pcf_gi_line_err;";
        string brokenGi = D3D12EmbeddedShaders.PrependLineDirective("OriginalFrame.hlsl", OriginalFrameShaders.Source)
            + "\n"
            + D3D12EmbeddedShaders.PrependLineDirective("OriginalFrameGi.hlsl", string.Join('\n', giLines));
        string transformedGi = OriginalPcfShadowShader.Apply(brokenGi);

        var giEx = Assert.ThrowsAny<Exception>(() =>
            D3D12FxcShaderCache.Compile(transformedGi, "PSSurfaceGi", "pcf-gi-diag.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains($"Shaders/OriginalFrameGi.hlsl({expectedGiLine},", giEx.Message, StringComparison.Ordinal);

        // Raw strings without #line emit helper #line for OriginalPcfShadow.hlsl only, never a bogus resume #line for OriginalFrame.hlsl.
        string rawTransformed = OriginalPcfShadowShader.Apply(OriginalFrameShaders.Source);
        Assert.Contains("#line 1 \"Shaders/OriginalPcfShadow.hlsl\"", rawTransformed, StringComparison.Ordinal);
        Assert.DoesNotContain("Shaders/OriginalFrame.hlsl", rawTransformed, StringComparison.Ordinal);
    }

    [Fact]
    public void OriginalSubTextureShaderPreservesExactOriginalFrameAndCombinedPcfLineNumbers()
    {
        string[] frameLines = OriginalFrameShaders.Source.Split('\n');
        int frameTarget = Array.FindIndex(frameLines, static l => l.Contains("float4 PSColor():SV_Target", StringComparison.Ordinal));
        Assert.True(frameTarget >= 40, "Expected PSColor near the end of OriginalFrame.hlsl");
        int expectedFrameLine = frameTarget + 1;

        frameLines[frameTarget] = "float4 PSColor():SV_Target { return mda_subtex_frame_line_err; }";
        string brokenFrame = D3D12EmbeddedShaders.PrependLineDirective("OriginalFrame.hlsl", string.Join('\n', frameLines));
        string subTexOnly = OriginalSubTextureShader.Apply(brokenFrame, frame: true);

        var subTexEx = Assert.ThrowsAny<Exception>(() =>
            D3D12FxcShaderCache.Compile(subTexOnly, "PSColor", "subtex-frame-diag.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains($"Shaders/OriginalFrame.hlsl({expectedFrameLine},", subTexEx.Message, StringComparison.Ordinal);

        // Also test chained SubTexture -> PcfShadow across OriginalFrame.hlsl + OriginalFrameGi.hlsl.
        string[] giLines = OriginalFrameShaders.GiSource.Split('\n');
        int giTarget = Array.FindIndex(giLines, static l => l.Contains("color.rgb+=transport.rgb*GiSurfaceStrength;", StringComparison.Ordinal));
        Assert.True(giTarget >= 60);
        int expectedGiLine = giTarget + 1;
        giLines[giTarget] = "        color.rgb+=mda_subtex_pcf_gi_line_err;";

        string cleanFrame = D3D12EmbeddedShaders.PrependLineDirective("OriginalFrame.hlsl", OriginalFrameShaders.Source);
        string combinedBrokenGi = cleanFrame
            + "\n"
            + D3D12EmbeddedShaders.PrependLineDirective("OriginalFrameGi.hlsl", string.Join('\n', giLines));
        string chainedFrame = OriginalPcfShadowShader.Apply(OriginalSubTextureShader.Apply(
            brokenFrame + "\n" + D3D12EmbeddedShaders.PrependLineDirective("OriginalFrameGi.hlsl", OriginalFrameShaders.GiSource),
            frame: true, native: false, gi: true));
        string chainedGi = OriginalPcfShadowShader.Apply(OriginalSubTextureShader.Apply(
            combinedBrokenGi, frame: true, native: false, gi: true));

        var chainedFrameEx = Assert.ThrowsAny<Exception>(() =>
            D3D12FxcShaderCache.Compile(chainedFrame, "PSColor", "subtex-pcf-frame-diag.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains($"Shaders/OriginalFrame.hlsl({expectedFrameLine},", chainedFrameEx.Message, StringComparison.Ordinal);

        var chainedGiEx = Assert.ThrowsAny<Exception>(() =>
            D3D12FxcShaderCache.Compile(chainedGi, "PSSurfaceGi", "subtex-pcf-gi-diag.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains($"Shaders/OriginalFrameGi.hlsl({expectedGiLine},", chainedGiEx.Message, StringComparison.Ordinal);

        // Raw strings without #line emit helper #line for OriginalTextureMorph.hlsl only, never a bogus resume #line for OriginalFrame.hlsl.
        string rawSubTex = OriginalSubTextureShader.Apply(OriginalFrameShaders.Source, frame: true);
        Assert.Contains("#line 1 \"Shaders/OriginalTextureMorph.hlsl\"", rawSubTex, StringComparison.Ordinal);
        Assert.DoesNotContain("Shaders/OriginalFrame.hlsl", rawSubTex, StringComparison.Ordinal);
    }

    private static DxcShaderCompiler CreateDxcCompiler()
        => DxcShaderCompiler.GetOrCreateShared();
}
