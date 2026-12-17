// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Plugins.Contracts;

/// <summary>Compositor stage where a screen-space post-process effect executes.</summary>
public enum PostProcessHookPoint
{
    BeforePostProcess = 0,
    BeforeBloom = 1,
    AfterToneCurve = 2,
    FinalOutput = 3
}

/// <summary>One serial HLSL pixel pass within a post-process effect (max 4 passes, <c>space2</c> ABI).</summary>
public sealed record PostProcessSubPassDefinition(
    string SubPassId,
    string HlslSource,
    string EntryPoint = "PSMain",
    IReadOnlyDictionary<string, string>? Defines = null,
    string? CacheKeySuffix = null);

/// <summary>Per-frame inputs supplied when building post-process draw bindings.</summary>
public sealed record PostProcessBuildContext(
    int Width,
    int Height,
    float TimeSeconds,
    uint FrameIndex,
    CameraSnapshot? Camera,
    StyleMaterialBindingData? Parameters);

/// <summary>Per-sub-pass constant buffer and resource bindings matching the <c>space2</c> register ABI.</summary>
public sealed record PostProcessSubPassDrawData(
    string SubPassId,
    ReadOnlyMemory<byte> ConstantBufferData = default,
    IReadOnlyList<StyleTextureBinding>? TextureBindings = null,
    IReadOnlyList<StyleBufferBinding>? BufferBindings = null);

/// <summary>Per-frame render payload returned by an <see cref="IPostProcessEffectDefinition"/>.</summary>
public sealed record PostProcessRenderData(
    IReadOnlyList<PostProcessSubPassDrawData> SubPasses);

/// <summary>Defines a screen-space post-process effect using FXC SM 5.1 and <c>space2</c> bindings.</summary>
public interface IPostProcessEffectDefinition
{
    string EffectId { get; }
    LocalizedText DisplayName { get; }
    LocalizedText? Description { get; }
    string? Author { get; }
    Version Version { get; }
    PostProcessHookPoint HookPoint { get; }
    bool NeedsSceneDepth { get; }
    IReadOnlyList<StyleParameterDescriptor> Parameters { get; }

    IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses();

    PostProcessRenderData BuildRenderData(PostProcessBuildContext context);
}

/// <summary>Extension entry point registered by plugins declaring <see cref="PluginCapabilities.RenderingPostProcess"/>.</summary>
public interface IPostProcessEffectProvider
{
    IReadOnlyList<IPostProcessEffectDefinition> GetEffects();
}

/// <summary>Source representation used by a sky/IBL environment provider.</summary>
public enum SkyEnvironmentSourceKind
{
    Equirectangular = 0,
    Cubemap = 1,
    Procedural = 2
}

/// <summary>Per-frame context supplied when building a sky/IBL environment.</summary>
public sealed record SkyEnvironmentBuildContext(
    float TimeSeconds,
    uint FrameIndex,
    Vector3 PrimaryLightDirection,
    Vector3 PrimaryLightColor,
    StyleMaterialBindingData? Parameters);

/// <summary>GPU-neutral sky/IBL payload returned by an <see cref="ISkyEnvironmentDefinition"/>.</summary>
public sealed record SkyEnvironmentBuildResult(
    SkyEnvironmentSourceKind SourceKind,
    StyleInlineTexture? EquirectangularTexture = null,
    IReadOnlyList<StyleInlineTexture>? CubemapFaces = null,
    string? ProceduralHlslSource = null,
    ReadOnlyMemory<byte> ConstantBufferData = default,
    float Intensity = 1f,
    float RotationRadians = 0f,
    Vector3? AmbientTint = null,
    bool AllowCharacterDiffuseAmbient = false);

/// <summary>Defines an opt-in sky/IBL environment preset.</summary>
public interface ISkyEnvironmentDefinition
{
    string EnvironmentId { get; }
    LocalizedText DisplayName { get; }
    LocalizedText? Description { get; }
    string? Author { get; }
    Version Version { get; }
    SkyEnvironmentSourceKind SourceKind { get; }
    IReadOnlyList<StyleParameterDescriptor> Parameters { get; }

    SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context);
}

/// <summary>Extension entry point registered by plugins declaring <see cref="PluginCapabilities.RenderingEnvironment"/>.</summary>
public interface ISkyEnvironmentProvider
{
    IReadOnlyList<ISkyEnvironmentDefinition> GetEnvironments();
}
