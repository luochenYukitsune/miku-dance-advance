// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Vortice.Direct3D12;
using D3D12Feature = Vortice.Direct3D12.Feature;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>Hardware and toolchain capability probe for the Modern V2 D3D12 pipeline.
/// Requires Shader Model 6.0+, ResourceBindingTier >= Tier2 (unbounded SRV tables for RTX 20-series+ / Tier 2+ GPUs),
/// Root Signature 1.1, and an available DXC compiler. Falls back cleanly to V1 Forward when unsupported.</summary>
public sealed record ModernV2CapabilityReport(
    bool Supported,
    int ShaderModelNumber,
    ResourceBindingTier ResourceBindingTier,
    ResourceHeapTier ResourceHeapTier,
    RootSignatureVersion HighestRootSignatureVersion,
    bool DxcAvailable,
    bool IsWarp,
    string? FallbackReason);

internal static class ModernV2Capabilities
{
    internal static ModernV2CapabilityReport Inspect(D3D12GpuRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        var device = runtime.Device;

        int sm = 0;
        var bindingTier = ResourceBindingTier.Tier1;
        var heapTier = ResourceHeapTier.Tier1;
        var rootVersion = RootSignatureVersion.Version10;
        bool dxcAvailable = false;

        try
        {
            _ = DxcShaderCompiler.ResolveCompilerPath();
            dxcAvailable = true;
        }
        catch
        {
            dxcAvailable = false;
        }

        try
        {
            var d3d12Options = new FeatureDataD3D12Options();
            if (device.CheckFeatureSupport(D3D12Feature.Options, ref d3d12Options))
            {
                bindingTier = d3d12Options.ResourceBindingTier;
                heapTier = d3d12Options.ResourceHeapTier;
            }

            foreach (var candidate in new[]
            {
                (ShaderModel.Model6_8, 68), (ShaderModel.Model6_7, 67), (ShaderModel.Model6_6, 66),
                (ShaderModel.Model6_5, 65), (ShaderModel.Model6_4, 64), (ShaderModel.Model6_3, 63),
                (ShaderModel.Model6_2, 62), (ShaderModel.Model6_1, 61), (ShaderModel.Model6_0, 60),
            })
            {
                var model = new FeatureDataShaderModel { HighestShaderModel = candidate.Item1 };
                if (device.CheckFeatureSupport(D3D12Feature.ShaderModel, ref model))
                {
                    sm = Math.Min(candidate.Item2, ToShaderModelNumber(model.HighestShaderModel));
                    break;
                }
            }

            rootVersion = device.CheckHighestRootSignatureVersion(RootSignatureVersion.Version11);
        }
        catch (Exception ex)
        {
            return new ModernV2CapabilityReport(
                Supported: false,
                ShaderModelNumber: sm,
                ResourceBindingTier: bindingTier,
                ResourceHeapTier: heapTier,
                HighestRootSignatureVersion: rootVersion,
                DxcAvailable: dxcAvailable,
                IsWarp: runtime.IsWarp,
                FallbackReason: $"D3D12 capability query failed: {ex.Message}");
        }

        string? reason = null;
        if (!dxcAvailable)
            reason = "DXC compiler is unavailable; falling back to V1 Forward pipeline.";
        else if (sm < 60)
            reason = $"Adapter supports Shader Model {sm / 10}.{sm % 10}; Modern V2 requires Shader Model 6.0+.";
        else if (bindingTier < ResourceBindingTier.Tier2)
            reason = $"Adapter supports ResourceBindingTier {bindingTier}; Modern V2 simulated bindless requires Tier 2+.";
        else if (rootVersion < RootSignatureVersion.Version11)
            reason = $"Adapter supports Root Signature {rootVersion}; Modern V2 requires Root Signature 1.1.";

        return new ModernV2CapabilityReport(
            Supported: reason is null,
            ShaderModelNumber: sm,
            ResourceBindingTier: bindingTier,
            ResourceHeapTier: heapTier,
            HighestRootSignatureVersion: rootVersion,
            DxcAvailable: dxcAvailable,
            IsWarp: runtime.IsWarp,
            FallbackReason: reason);
    }

    private static int ToShaderModelNumber(ShaderModel model) => model switch
    {
        ShaderModel.Model6_8 => 68,
        ShaderModel.Model6_7 => 67,
        ShaderModel.Model6_6 => 66,
        ShaderModel.Model6_5 => 65,
        ShaderModel.Model6_4 => 64,
        ShaderModel.Model6_3 => 63,
        ShaderModel.Model6_2 => 62,
        ShaderModel.Model6_1 => 61,
        ShaderModel.Model6_0 => 60,
        _ => 51,
    };
}
