// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.RegularExpressions;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Vortice.D3DCompiler;
using Xunit;

namespace Mda.Integration.Tests;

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
        Assert.Equal(52, names.Count);

        foreach (string name in names)
        {
            string raw = D3D12EmbeddedShaders.ReadRaw(name);
            Assert.False(string.IsNullOrWhiteSpace(raw), $"Embedded shader '{name}' should not be empty.");
            Assert.DoesNotContain("\r", raw, StringComparison.Ordinal);

            string withLine = D3D12EmbeddedShaders.ReadWithLineDirective(name);
            Assert.StartsWith($"#line 1 \"Shaders/{name}\"\n", withLine, StringComparison.Ordinal);
        }

        var v2Names = ModernV2ShaderLibrary.ListEmbeddedV2ShaderNames();
        Assert.Equal(23, v2Names.Count);
        Assert.Contains("TransparencyOit.hlsl", v2Names);
        Assert.Contains("TransparencyOitCommon.hlsli", v2Names);
        foreach (string name in v2Names)
        {
            string raw = ModernV2ShaderLibrary.ReadEmbedded(name);
            Assert.False(string.IsNullOrWhiteSpace(raw), $"Embedded ModernV2 shader '{name}' should not be empty.");
            Assert.False(raw.StartsWith("#line ", StringComparison.Ordinal));
        }

        Assert.False(D3D12EmbeddedShaders.ReadRaw("RayGiIntegrator.hlsl").StartsWith("#line ", StringComparison.Ordinal));
        Assert.StartsWith("#line 1 \"Shaders/PathTracingResolve.hlsl\"\n", D3D12PathTracingShaders.ResolveSource, StringComparison.Ordinal);
    }

    [Fact]
    public void StandaloneEmbeddedFxcShadersCompileCleanly()
    {
        var requests = new List<D3D12FxcShaderRequest>();
        requests.AddRange(D3D12Fsr1Pass.GetPrewarmRequests());
        requests.AddRange(D3D12SmaaPass.GetPrewarmRequests(SmaaQuality.High, alphaCoverage: false)
            .Select(r => r with { EntryPoint = r.EntryPoint.Replace("Blend", "Neighborhood", StringComparison.Ordinal) }));
        requests.AddRange(D3D12SmaaPass.GetPrewarmRequests(SmaaQuality.Ultra, alphaCoverage: true)
            .Select(r => r with { EntryPoint = r.EntryPoint.Replace("Blend", "Neighborhood", StringComparison.Ordinal) }));
        requests.AddRange(D3D12FxaaPass.GetPrewarmRequests(alphaCoverage: false));
        requests.AddRange(D3D12FxaaPass.GetPrewarmRequests(alphaCoverage: true));
        requests.AddRange(D3D12NativeTaaPass.GetPrewarmRequests());
        requests.AddRange(D3D12RcasPass.GetPrewarmRequests());
        requests.AddRange(D3D12RenderScalePass.GetPrewarmRequests());
        requests.AddRange(D3D12AlphaResolvePass.GetPrewarmRequests());
        requests.AddRange(D3D12SpatialAccumulationPass.GetPrewarmRequests());
        requests.AddRange(D3D12LightGizmoPass.GetPrewarmRequests());
        requests.AddRange(D3D12PathTracingShaders.GetResolvePrewarmRequests());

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

        var denoise = compiler.CompileCompute(
            D3D12RayGiDenoiser.Source, "CSMain", "cs_6_5",
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["TEMPORAL"] = "0" });
        Assert.NotEmpty(denoise.Dxil);

        var temporalDenoise = compiler.CompileCompute(
            D3D12RayGiDenoiser.Source, "CSMain", "cs_6_5",
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["TEMPORAL"] = "1" });
        Assert.NotEmpty(temporalDenoise.Dxil);

        var rayGiSw = compiler.CompileCompute(D3D12RayGiShaders.Source(hardware: false, textureMorph: false, nativeLights: false), "CSMain", "cs_6_5");
        Assert.NotEmpty(rayGiSw.Dxil);

        foreach (var req in ModernV2ShaderLibrary.GetCorePrewarmRequests())
        {
            var result = req.Profile.StartsWith("vs_", StringComparison.Ordinal)
                ? compiler.CompileVertex(req.Source, req.EntryPoint, req.Profile, req.IncludeSource!, req.Defines, req.SourceName)
                : req.Profile.StartsWith("cs_", StringComparison.Ordinal)
                    ? compiler.CompileCompute(req.Source, req.EntryPoint, req.Profile, req.IncludeSource!, req.Defines, req.SourceName)
                    : compiler.CompilePixel(req.Source, req.EntryPoint, req.Profile, req.IncludeSource!, req.Defines, req.SourceName);
            Assert.NotEmpty(result.Dxil);
        }
    }

    [Fact]
    public void FxcErrorReportsExactEmbeddedHlslFilenameAndOneBasedLineNumberAfterPreamble()
    {
        string raw = D3D12EmbeddedShaders.ReadRaw("RenderScale.hlsl");
        string[] lines = raw.Split('\n');
        int zeroBasedTarget = Array.FindIndex(lines, static l => l.Contains("return ", StringComparison.Ordinal));
        Assert.True(zeroBasedTarget >= 1, "Expected target return statement inside RenderScale.hlsl");
        int expectedOneBasedLine = zeroBasedTarget + 1;

        lines[zeroBasedTarget] = "    return mda_undefined_symbol_for_line_check;";
        string brokenWithPreamble = "#define FOO 1\n#define BAR 2\n#define BAZ 3\n"
            + "#line 1 \"Shaders/RenderScale.hlsl\"\n"
            + string.Join('\n', lines);

        var ex = Assert.ThrowsAny<Exception>(() =>
            D3D12FxcShaderCache.Compile(brokenWithPreamble, "PSMain", "wrapper.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains($"Shaders/RenderScale.hlsl({expectedOneBasedLine},", ex.Message, StringComparison.Ordinal);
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
    public void ModernV2PluginVirtualIncludeReportsExactPluginLineOnDxcFailure()
    {
        const string badPluginSource =
            "// line 1\n" +
            "// line 2\n" +
            "MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) {\n" +
            "    MdaV2SurfaceOutput o = MdaV2CreateDefaultSurfaceOutput(input);\n" +
            "    o.ColorLinear = mda_undefined_v2_plugin_var;\n" +
            "    return o;\n" +
            "}\n";

        var spec = new ModernV2PluginSurfaceShaderSpec("diag.v2.line.check", badPluginSource);
        var compiler = CreateDxcCompiler();
        var ex = Assert.Throws<DxcShaderCompilationException>(() =>
            ModernV2ShaderAbi.CompilePluginPixel(compiler, spec));
        Assert.Contains("PluginV2Surface.hlsli:5:", ex.Diagnostics, StringComparison.Ordinal);
    }

    private static DxcShaderCompiler CreateDxcCompiler()
        => DxcShaderCompiler.GetOrCreateShared();
}
