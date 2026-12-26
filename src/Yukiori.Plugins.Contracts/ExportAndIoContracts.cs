// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Plugins.Contracts;

/// <summary>Neutral asset categories producible by plugin asset importers.</summary>
[Flags]
public enum ImportedAssetKind
{
    None = 0,
    Mesh = 1 << 0,
    Motion = 1 << 1,
    Pose = 1 << 2,
    LightPack = 1 << 3
}

/// <summary>Request payload supplied to an <see cref="IPluginAssetImporter"/>.</summary>
public sealed record PluginAssetImportRequest(
    string SourcePath,
    ImportedAssetKind? PreferredKind = null,
    StyleMaterialBindingData? Options = null);

/// <summary>Base record for neutral, plugin-independent imported asset data.</summary>
public abstract record ImportedAssetData(ImportedAssetKind Kind, string Name);

public sealed record ImportedMeshVertex(
    Vector3 Position,
    Vector3 Normal,
    Vector2 Uv,
    int[]? BoneIndices = null,
    float[]? BoneWeights = null,
    float EdgeScale = 1f);

public sealed record ImportedMeshMaterial(
    string Name,
    Vector4 Diffuse,
    Vector3 Specular,
    float SpecularPower,
    Vector3 Ambient,
    int DiffuseTextureIndex = -1,
    bool BothFaces = false,
    bool EdgeEnabled = true,
    Vector4? EdgeColor = null,
    float EdgeSize = 1f);

public sealed record ImportedInlineTexture(
    string Name,
    int Width,
    int Height,
    StyleTexturePixelFormat Format,
    ReadOnlyMemory<byte> Pixels);

public sealed record ImportedBone(
    string Name,
    int ParentIndex,
    Vector3 Position,
    bool CanRotate = true,
    bool CanTranslate = false);

public sealed record ImportedMorph(
    string Name,
    byte ControlPanel,
    byte MorphType,
    IReadOnlyDictionary<int, Vector3>? VertexOffsets = null);

public sealed record ImportedMeshAsset(
    string Name,
    IReadOnlyList<ImportedMeshVertex> Vertices,
    IReadOnlyList<int> Indices,
    IReadOnlyList<ImportedMeshMaterial> Materials,
    IReadOnlyList<ImportedInlineTexture> Textures,
    IReadOnlyList<ImportedBone>? Bones = null,
    IReadOnlyList<ImportedMorph>? Morphs = null) : ImportedAssetData(ImportedAssetKind.Mesh, Name);

public sealed record ImportedMotionAsset(
    string Name,
    IReadOnlyList<BoneKeyframeData> BoneKeyframes,
    IReadOnlyList<MorphKeyframeData> MorphKeyframes,
    IReadOnlyList<IkKeyframeData>? IkKeyframes = null,
    IReadOnlyList<CameraKeyframeData>? CameraKeyframes = null,
    IReadOnlyList<LightKeyframeData>? LightKeyframes = null,
    IReadOnlyList<SelfShadowKeyframeData>? SelfShadowKeyframes = null) : ImportedAssetData(ImportedAssetKind.Motion, Name);

public sealed record ImportedBonePose(
    string BoneName,
    Vector3 Translation,
    Quaternion Rotation);

public sealed record ImportedMorphPose(
    string MorphName,
    float Weight);

public sealed record ImportedPoseAsset(
    string Name,
    IReadOnlyList<ImportedBonePose> Bones,
    IReadOnlyList<ImportedMorphPose> Morphs) : ImportedAssetData(ImportedAssetKind.Pose, Name);

public sealed record ImportedLightPackAsset(
    string Name,
    IReadOnlyList<NativeLightSnapshot> Lights,
    IReadOnlyList<LightGroupSnapshot> Groups,
    LightingSettingsSnapshot? LightingSettings = null) : ImportedAssetData(ImportedAssetKind.LightPack, Name);

/// <summary>Extension entry point registered by plugins declaring <see cref="PluginCapabilities.IoImporters"/>.</summary>
public interface IPluginAssetImporter
{
    string ImporterId { get; }
    LocalizedText DisplayName { get; }
    IReadOnlyList<string> FileExtensions { get; }
    ImportedAssetKind SupportedKinds { get; }
    IReadOnlyList<StyleParameterDescriptor> Options => Array.Empty<StyleParameterDescriptor>();

    Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Request payload supplied to an <see cref="IPluginAssetExporter"/>.</summary>
public sealed record PluginAssetExportRequest(
    string DestinationPath,
    WorkspaceSnapshot Snapshot,
    ActorMotionSnapshot? ActorMotion = null,
    SceneTracksSnapshot? SceneTracks = null,
    StyleMaterialBindingData? Options = null);

/// <summary>Extension entry point registered by plugins declaring <see cref="PluginCapabilities.IoExporters"/>.</summary>
public interface IPluginAssetExporter
{
    string ExporterId { get; }
    LocalizedText DisplayName { get; }
    IReadOnlyList<string> FileExtensions { get; }
    IReadOnlyList<StyleParameterDescriptor> Options { get; }

    Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Per-model evaluated bone world matrices and morph weights supplied to offline frame processors.</summary>
public sealed record ExportModelPoseMetadata(
    Guid ObjectId,
    string Name,
    WorkspaceModelRole Role,
    IReadOnlyDictionary<string, Matrix4x4> BoneWorldMatrices,
    IReadOnlyDictionary<string, float> MorphWeights);

/// <summary>Mutable RGBA8 pixel buffer, exact rational timing, and scene metadata for one offline-rendered frame.</summary>
public sealed record ExportFrameProcessorContext(
    long FrameIndex,
    long TotalFrames,
    BigInteger PresentationTimeNumerator,
    BigInteger PresentationTimeDenominator,
    BigInteger SampledSourceFrameNumerator,
    BigInteger SampledSourceFrameDenominator,
    int Width,
    int Height,
    Memory<byte> RgbaPixels,
    CameraSnapshot Camera,
    LightSnapshot MainLight,
    SelfShadowSnapshot SelfShadow,
    IReadOnlyList<NativeLightSnapshot> NativeLights,
    IReadOnlyList<ExportModelPoseMetadata> Models,
    string OutputDirectory,
    StyleMaterialBindingData? Parameters = null);

/// <summary>Extension entry point registered by plugins declaring <see cref="PluginCapabilities.ExportFrameProcessors"/>.</summary>
public interface IPluginExportFrameProcessor
{
    string ProcessorId { get; }
    LocalizedText DisplayName { get; }
    int Order { get; }
    IReadOnlyList<StyleParameterDescriptor> Parameters { get; }

    ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default);
}

/// <summary>Metadata describing a custom offline export output format.</summary>
public sealed record ExportSinkMetadata(
    string SinkId,
    LocalizedText DisplayName,
    string FileExtension,
    LocalizedText? FileTypeDescription = null,
    bool SupportsAudio = false,
    IReadOnlyList<StyleParameterDescriptor>? Options = null);

/// <summary>Creation options passed when instantiating an <see cref="IPluginExportSink"/>.</summary>
public sealed record ExportSinkCreateContext(
    string DestinationPath,
    StyleMaterialBindingData? Options = null);

/// <summary>Stream parameters supplied when starting an offline export sink.</summary>
public sealed record ExportSinkBeginContext(
    string DestinationPath,
    int Width,
    int Height,
    int FpsNumerator,
    int FpsDenominator,
    long TotalFrames,
    bool HasAudio,
    int AudioSampleRate = 0,
    int AudioChannels = 0);

/// <summary>Read-only RGBA8 pixel frame and exact rational presentation timestamp for a custom export sink.</summary>
public sealed record ExportSinkFrame(
    long FrameIndex,
    BigInteger PresentationTimeNumerator,
    BigInteger PresentationTimeDenominator,
    int Width,
    int Height,
    ReadOnlyMemory<byte> RgbaPixels);

/// <summary>Neutral offline export output sink integrated into the host export coordinator.</summary>
public interface IPluginExportSink : IAsyncDisposable
{
    Task BeginAsync(ExportSinkBeginContext context, CancellationToken cancellationToken = default);

    Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken cancellationToken = default);

    Task CompleteAsync(CancellationToken cancellationToken = default);

    Task AbortAsync(Exception? error, CancellationToken cancellationToken = default);
}

/// <summary>Extension entry point registered by plugins declaring <see cref="PluginCapabilities.ExportSinks"/>.</summary>
public interface IPluginExportSinkProvider
{
    ExportSinkMetadata Metadata { get; }

    IPluginExportSink CreateSink(ExportSinkCreateContext context);
}

/// <summary>Optional, scoped service for requesting a single host-approved PNG. No path is exposed.</summary>
public interface IPluginPngExportService
{
    /// <summary>Reuse the same nonempty ID only when retrying the same frame of the same project revision.</summary>
    ValueTask<PluginPngResult> RequestAsync(Guid requestId, uint frame, CancellationToken cancellationToken = default);
}

public enum PluginPngResult { Denied, Published, Replayed, Failed }
