// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

/// <summary>
/// Pure-CPU offline DXC SM6.0 compilation and macro-contract verification for all 26 V2 surface shader
/// modules across the three bundled official style plugins under the Modern V2 OIT gather pass
/// (<c>PSOitGather</c> with <c>MDA_V2_OIT_GATHER</c> and optional <c>MDA_V2_OIT_MSAA</c>).
/// Does not create a D3D12 device and does not replace hardware GPU visual verification.
/// </summary>
[Trait("Tier", "Tier1")]
[Trait("Feature", "F17")]
public sealed class T1_F17_ModernV2StylePluginOitCompileTests
{
    private const string OitGatherEntryPoint = "PSOitGather";
    private const string OitGatherMacro = "MDA_V2_OIT_GATHER";
    private const string OitMsaaMacro = "MDA_V2_OIT_MSAA";

    private static readonly (string PluginId, string StyleId, int ExpectedSurfaceModules)[] BundledOfficialStyles =
    [
        ("mda.style.star-rail", "star-rail", 5),
        ("mda.style.wuthering-waves", "wuthering-waves", 4),
        ("mda.style.endfield", "endfield", 17),
    ];

    private static readonly string[] ReservedHostOitMacros =
    [
        OitGatherMacro,
        OitMsaaMacro,
        ModernV2ShaderAbi.PluginSurfaceMacro,
        ModernV2ShaderAbi.PluginOutlineMacro,
        "MDA_V2_HAS_VERTEX_EXTRAS",
    ];

    private static readonly string[] ForbiddenLegacyTokens =
    [
        "MikkTangentCorners",
        "MdaTangentCorner",
        "RawSeed",
        "SV_PrimitiveID",
    ];

    private sealed record SurfaceModuleEntry(
        string StyleId,
        StyleV2ShaderModule Module,
        ModernV2PluginSurfaceShaderSpec Spec);

    private sealed record OitCompileJob(
        string StyleId,
        string SourceModuleId,
        ModernV2PluginSurfaceShaderSpec Spec,
        bool HasVertexExtras,
        int SampleCount);

    [Fact]
    public async Task T1_V2_Oit_01_AllBundledStylePluginSurfaceModulesPreserveExtraDefinesAndForbidLegacyInputs()
    {
        var surfaceEntries = await LoadAllBundledSurfaceSpecsAsync();
        Assert.Equal(26, surfaceEntries.Count);

        var seenUniqueSpecIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in surfaceEntries)
        {
            Assert.True(seenUniqueSpecIds.Add(entry.Spec.ModuleId),
                $"Duplicate unique PSO key '{entry.Spec.ModuleId}' across bundled V2 style plugins.");
            Assert.False(entry.Spec.GeometryInputs.HasFlag(ModernV2GeometryInputs.RawRadialSeeds),
                $"Style '{entry.StyleId}' module '{entry.Module.ModuleId}' must not request removed RawRadialSeeds.");

            // Verify plugin ExtraDefines never collide with host/OIT macros injected by CompileOitGather.
            if (entry.Spec.ExtraDefines is not null)
            {
                foreach (string reserved in ReservedHostOitMacros)
                {
                    Assert.False(entry.Spec.ExtraDefines.ContainsKey(reserved),
                        $"Style '{entry.StyleId}' module '{entry.Module.ModuleId}' must not declare reserved host/OIT macro '{reserved}'.");
                }
            }

            // Mirror ModernV2GeometryPasses.Transparency.CompileOitGather define assembly for MSAA=1 and MSAA=4.
            foreach (int sampleCount in new[] { 1, 4 })
            {
                var oitSpec = BuildOitGatherSpec(entry.Spec, sampleCount);
                Assert.NotNull(oitSpec.ExtraDefines);
                Assert.Equal("1", oitSpec.ExtraDefines[OitGatherMacro]);
                if (sampleCount > 1)
                    Assert.Equal("1", oitSpec.ExtraDefines[OitMsaaMacro]);
                else
                    Assert.False(oitSpec.ExtraDefines.ContainsKey(OitMsaaMacro));

                if (entry.Spec.ExtraDefines is not null)
                {
                    foreach (var (key, value) in entry.Spec.ExtraDefines)
                    {
                        Assert.True(oitSpec.ExtraDefines.TryGetValue(key, out string? actual),
                            $"OIT gather macro merge dropped plugin ExtraDefine '{key}' for '{entry.StyleId}:{entry.Module.ModuleId}'.");
                        Assert.Equal(value, actual);
                    }
                }
            }

            // Guard PSOitGather surface source and virtual includes against banned legacy geometry tokens.
            AssertNoForbiddenLegacyTokens(entry.StyleId, entry.Module.ModuleId, entry.Spec.SurfaceHlslSource);
            if (entry.Spec.VirtualIncludes is not null)
            {
                foreach (var (virtualPath, includeSource) in entry.Spec.VirtualIncludes)
                    AssertNoForbiddenLegacyTokens(entry.StyleId, $"{entry.Module.ModuleId} ({virtualPath})", includeSource);
            }
        }
    }

    [Fact]
    public async Task T1_V2_Oit_02_AllBundledStylePluginSurfaceModulesCompileCleanlyForOitGatherVariantsViaDxcSm60()
    {
        using var scope = new E2ETempScope();
        var compiler = new DxcShaderCompiler(cacheDirectory: scope.Subdir("dxc-v2-plugins-oit-cache"));

        var surfaceEntries = await LoadAllBundledSurfaceSpecsAsync();
        Assert.Equal(26, surfaceEntries.Count);

        var seenUniqueSpecIds = new HashSet<string>(StringComparer.Ordinal);
        var jobs = new List<OitCompileJob>(surfaceEntries.Count * 4);
        foreach (var entry in surfaceEntries)
        {
            Assert.True(seenUniqueSpecIds.Add(entry.Spec.ModuleId),
                $"Duplicate unique PSO key '{entry.Spec.ModuleId}' across bundled V2 style plugins.");

            foreach (bool hasVertexExtras in new[] { true, false })
            {
                foreach (int sampleCount in new[] { 1, 4 })
                {
                    jobs.Add(new OitCompileJob(
                        entry.StyleId,
                        entry.Module.ModuleId,
                        BuildOitGatherSpec(entry.Spec, sampleCount),
                        hasVertexExtras,
                        sampleCount));
                }
            }
        }

        Assert.Equal(104, jobs.Count); // 26 surface modules * 2 vertex-extras modes * 2 OIT sample modes (non-MSAA/MSAA)

        var compiledByKey = new ConcurrentDictionary<(string StyleId, string SourceModuleId, bool HasExtras, int SampleCount), DxcCompilationResult>();
        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount),
            CancellationToken = TestContext.Current.CancellationToken,
        };

        Parallel.ForEach(jobs, parallelOptions, job =>
        {
            var result = ModernV2ShaderAbi.CompilePluginPixel(
                compiler,
                job.Spec,
                hasVertexExtras: job.HasVertexExtras,
                entryPoint: OitGatherEntryPoint);

            Assert.NotEmpty(result.Dxil);
            Assert.True(result.Dxil.Length > 32,
                $"Expected valid DXIL (>32 bytes) for {job.StyleId}:{job.SourceModuleId} (extras={job.HasVertexExtras}, samples={job.SampleCount}).");
            Assert.Equal("DXBC"u8.ToArray(), result.Dxil[..4]);
            Assert.False(result.CacheHit,
                $"Cold OIT gather compile should not hit cache for {job.StyleId}:{job.SourceModuleId} (extras={job.HasVertexExtras}, samples={job.SampleCount}).");

            bool added = compiledByKey.TryAdd((job.StyleId, job.SourceModuleId, job.HasVertexExtras, job.SampleCount), result);
            Assert.True(added);
        });

        Assert.Equal(jobs.Count, compiledByKey.Count);
        Assert.Equal(jobs.Count, compiler.CompileInvocationCount);

        // Verify MDA_V2_OIT_MSAA produces distinct DXIL bytecode from non-MSAA and repeat compiles hit in-memory cache.
        foreach (var (_, styleId, _) in BundledOfficialStyles)
        {
            var defaultEntry = Assert.Single(surfaceEntries, e => e.StyleId == styleId && e.Module.ModuleId == "default");
            var nonMsaa = compiledByKey[(styleId, "default", true, 1)];
            var msaa = compiledByKey[(styleId, "default", true, 4)];
            Assert.False(nonMsaa.Dxil.AsSpan().SequenceEqual(msaa.Dxil),
                $"Style '{styleId}' default module must emit distinct PSOitGather DXIL for non-MSAA vs MDA_V2_OIT_MSAA.");

            var cached = ModernV2ShaderAbi.CompilePluginPixel(
                compiler,
                BuildOitGatherSpec(defaultEntry.Spec, sampleCount: 4),
                hasVertexExtras: true,
                entryPoint: OitGatherEntryPoint);
            Assert.True(cached.CacheHit,
                $"Repeat PSOitGather compile for '{styleId}:default' (MSAA) should hit DXC in-memory cache.");
            Assert.Equal(msaa.Dxil, cached.Dxil);
        }

        Assert.Equal(jobs.Count, compiler.CompileInvocationCount);
    }

    private static async Task<List<SurfaceModuleEntry>> LoadAllBundledSurfaceSpecsAsync()
    {
        var entries = new List<SurfaceModuleEntry>(26);
        foreach (var (pluginId, styleId, expectedSurfaceCount) in BundledOfficialStyles)
        {
            var rawStyle = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync(pluginId, styleId);
            var v2 = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(rawStyle);
            Assert.Equal(styleId, v2.StyleId);

            int surfaceCount = 0;
            foreach (var module in v2.GetV2ShaderModules())
            {
                if (string.Equals(module.EntryPoint, StyleV2ShaderAbi.DefaultOutlineColorEntryPoint, StringComparison.Ordinal))
                    continue;

                var spec = D3D12V2StylePluginAdapter.ToSurfaceShaderSpec(v2.StyleId, module);
                entries.Add(new SurfaceModuleEntry(v2.StyleId, module, spec));
                surfaceCount++;
            }

            Assert.Equal(expectedSurfaceCount, surfaceCount);
        }

        return entries;
    }

    /// <summary>
    /// Mirrors <c>ModernV2GeometryPasses.Transparency.CompileOitGather</c> macro assembly so tests
    /// validate the exact define contract used by the Modern V2 OIT gather pipeline.
    /// </summary>
    private static ModernV2PluginSurfaceShaderSpec BuildOitGatherSpec(
        ModernV2PluginSurfaceShaderSpec spec,
        int sampleCount)
    {
        var defines = sampleCount > 1
            ? new Dictionary<string, string?>(StringComparer.Ordinal) { [OitMsaaMacro] = "1" }
            : new Dictionary<string, string?>(StringComparer.Ordinal);
        if (spec.ExtraDefines is not null)
        {
            foreach (var pair in spec.ExtraDefines)
                defines.TryAdd(pair.Key, pair.Value);
        }

        defines[OitGatherMacro] = "1";
        return spec with { ExtraDefines = defines };
    }

    private static void AssertNoForbiddenLegacyTokens(string styleId, string moduleLabel, string hlslSource)
    {
        string codeOnly = StripComments(hlslSource);
        foreach (string token in ForbiddenLegacyTokens)
        {
            Assert.False(
                codeOnly.Contains(token, StringComparison.Ordinal),
                $"Style '{styleId}' module '{moduleLabel}' must not reference removed legacy token '{token}'.");
        }
    }

    private static string StripComments(string hlsl)
    {
        string withoutBlockComments = Regex.Replace(hlsl, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        return string.Join('\n', withoutBlockComments.Split('\n').Select(static line =>
        {
            int idx = line.IndexOf("//", StringComparison.Ordinal);
            return idx >= 0 ? line[..idx] : line;
        }));
    }
}
