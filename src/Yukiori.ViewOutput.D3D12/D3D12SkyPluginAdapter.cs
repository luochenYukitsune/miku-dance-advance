// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>
/// Immutable snapshot of active plugin-provided <see cref="ISkyEnvironmentDefinition"/> presets.
/// </summary>
public sealed class D3D12ViewSkyCatalog
{
    private readonly IReadOnlyDictionary<string, ISkyEnvironmentDefinition> environmentsById;

    public static D3D12ViewSkyCatalog Empty { get; } = new(null);

    public IReadOnlyList<ISkyEnvironmentDefinition> Environments { get; }

    public D3D12ViewSkyCatalog(IEnumerable<ISkyEnvironmentDefinition>? environments = null, string? displayLanguage = null)
    {
        _ = displayLanguage;
        var list = new List<ISkyEnvironmentDefinition>();
        var map = new Dictionary<string, ISkyEnvironmentDefinition>(StringComparer.Ordinal);
        if (environments is not null)
        {
            foreach (var env in environments)
            {
                if (env is null)
                    throw new ArgumentException("Sky environment catalog cannot contain null entries.", nameof(environments));
                D3D12StylePresetDefinition.ValidateIdentifier(env.EnvironmentId, nameof(env.EnvironmentId));
                if (!map.TryAdd(env.EnvironmentId, env))
                    throw new ArgumentException($"Duplicate sky environment '{env.EnvironmentId}'.", nameof(environments));
                list.Add(env);
            }
        }
        Environments = Array.AsReadOnly(list.ToArray());
        environmentsById = new ReadOnlyDictionary<string, ISkyEnvironmentDefinition>(map);
    }

    public ISkyEnvironmentDefinition? FindEnvironment(string environmentId)
    {
        if (string.IsNullOrWhiteSpace(environmentId))
            return null;
        return environmentsById.TryGetValue(environmentId, out var found) ? found : null;
    }
}

/// <summary>
/// Translates <see cref="ISkyEnvironmentDefinition"/> instances and <see cref="SkyEnvironmentStateSnapshot"/>
/// into neutral <see cref="D3D12SkyEnvironmentDescriptor"/> objects with Character IBL isolation.
/// </summary>
public static class D3D12SkyPluginAdapter
{
    public static D3D12SkyEnvironmentSourceKind ToD3D12SourceKind(SkyEnvironmentSourceKind kind) => kind switch
    {
        SkyEnvironmentSourceKind.Equirectangular => D3D12SkyEnvironmentSourceKind.Equirectangular,
        SkyEnvironmentSourceKind.Cubemap => D3D12SkyEnvironmentSourceKind.Cubemap,
        SkyEnvironmentSourceKind.Procedural => D3D12SkyEnvironmentSourceKind.Procedural,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), $"Unknown SkyEnvironmentSourceKind '{kind}'."),
    };

    public static SkyEnvironmentSourceKind ToContractSourceKind(D3D12SkyEnvironmentSourceKind kind) => kind switch
    {
        D3D12SkyEnvironmentSourceKind.Equirectangular => SkyEnvironmentSourceKind.Equirectangular,
        D3D12SkyEnvironmentSourceKind.Cubemap => SkyEnvironmentSourceKind.Cubemap,
        D3D12SkyEnvironmentSourceKind.Procedural => SkyEnvironmentSourceKind.Procedural,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), $"Unknown D3D12SkyEnvironmentSourceKind '{kind}'."),
    };

    public static SkyEnvironmentStateSnapshot? DetachState(SkyEnvironmentStateSnapshot? state)
    {
        if (state is null)
            return null;
        return new SkyEnvironmentStateSnapshot(
            state.Enabled,
            state.EnvironmentId,
            state.Parameters is { } p ? D3D12StylePluginAdapter.DetachBindingData(p) : null,
            state.IsPluginMissing);
    }

    public static D3D12SkyEnvironmentDescriptor BuildDescriptor(
        OriginalFrameScene scene,
        float timeSeconds,
        uint frameIndex,
        D3D12ViewSkyCatalog? catalog,
        SkyEnvironmentStateSnapshot? state,
        D3D12SurfaceStyleMap? surfaceStyles = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (state is null || !state.Enabled || state.IsPluginMissing || string.IsNullOrWhiteSpace(state.EnvironmentId) || catalog is null)
            return D3D12SkyEnvironmentDescriptor.Off;

        var def = catalog.FindEnvironment(state.EnvironmentId);
        if (def is null)
            return D3D12SkyEnvironmentDescriptor.Off; // Safe fallback to default OFF when provider/preset missing.

        var rawLight = scene.Surface.Snapshot.LightDirection;
        var lightDir = rawLight.LengthSquared() > 1e-8f ? Vector3.Normalize(rawLight) : Vector3.UnitY;
        var lightColor = Vector3.Max(scene.Surface.Profile.LightAmbient, Vector3.Zero);

        var built = def.BuildEnvironment(new SkyEnvironmentBuildContext(
            timeSeconds,
            frameIndex,
            lightDir,
            lightColor,
            state.Parameters))
            ?? throw new InvalidOperationException($"Sky environment '{def.EnvironmentId}' returned null build result.");

        D3D12PluginInlineTexture? eqTex = built.EquirectangularTexture is { } eq
            ? D3D12StylePluginAdapter.ToD3D12InlineTexture(eq)
            : null;

        D3D12PluginInlineTexture[]? cubeFaces = null;
        if (built.CubemapFaces is not null)
        {
            cubeFaces = new D3D12PluginInlineTexture[built.CubemapFaces.Count];
            for (int f = 0; f < built.CubemapFaces.Count; f++)
                cubeFaces[f] = D3D12StylePluginAdapter.ToD3D12InlineTexture(built.CubemapFaces[f]);
        }

        ReadOnlyMemory<byte> cb = built.ConstantBufferData.IsEmpty
            ? ReadOnlyMemory<byte>.Empty
            : built.ConstantBufferData.ToArray();

        int matCount = scene.Materials.Count;
        var roles = new D3D12SkyMaterialRole[matCount];
        for (int i = 0; i < matCount; i++)
        {
            var flags = scene.Materials[i];
            if (flags.UseSceneLighting)
            {
                roles[i] = D3D12SkyMaterialRole.Environment;
            }
            else
            {
                // Non-scene materials are treated as Character by default so they never receive realistic sky specular.
                _ = surfaceStyles;
                roles[i] = D3D12SkyMaterialRole.Character;
            }
        }

        var descriptor = new D3D12SkyEnvironmentDescriptor(
            Enabled: true,
            EnvironmentId: def.EnvironmentId,
            SourceKind: ToD3D12SourceKind(built.SourceKind),
            EquirectangularTexture: eqTex,
            CubemapFaces: cubeFaces,
            ProceduralHlslSource: built.ProceduralHlslSource,
            ConstantBufferData: cb,
            Intensity: built.Intensity,
            RotationRadians: built.RotationRadians,
            AmbientTint: built.AmbientTint,
            AllowCharacterDiffuseAmbient: built.AllowCharacterDiffuseAmbient,
            RenderBackground: true,
            MaterialRoles: roles,
            PrimaryLightDirection: lightDir,
            PrimaryLightColor: lightColor);
        descriptor.Validate(matCount);
        return descriptor;
    }
}
