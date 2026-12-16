// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.ViewOutput;

public enum ClassicCompatSurfaceIsolation
{
    Unknown = 0,
    NoConfiguredMmeOrEmm = 1,
    ConfiguredMmeOrEmm = 2,
}

public enum ClassicCompatSurfaceScope
{
    IsolatedSurface = 0,
    ConfiguredObjectFx = 1,
    ConfiguredSceneFx = 2,
    ConfiguredEmm = 3,
}

public enum ClassicCompatScreenCaptureMode
{
    Disabled = 0,
    FullFrame = 1,
    CropFourByThree = 2,
    BackgroundRefresh = 3,
}

public enum ClassicCompatEffectDependencyStatus
{
    Complete = 0,
    MissingDependency = 1,
    Unsupported = 2,
    Failed = 3,
}

public sealed record ClassicCompatEffectDiagnostic(
    string Code,
    ClassicCompatEffectDependencyStatus Status,
    string? TopFxOriginAbsolutePath,
    string? CandidateOriginAbsolutePath,
    string Message);

public sealed record ClassicCompatNativePaths(
    string NativeLibraryPath,
    string D3dxLibraryPath,
    string CompilerLibraryPath);

public sealed record ClassicCompatGroundMaterial(
    Vector4 Diffuse,
    Vector4 Ambient,
    Vector4 Specular,
    Vector4 Emissive,
    float Power);

public sealed record ClassicCompatGroundShadowInputs(
    bool Enabled,
    Vector3 ProjectionDirection,
    ClassicCompatGroundMaterial Material,
    Vector3 LightAmbient,
    float AccessoryAmbientGray,
    bool Translucent,
    bool UseStencil);

public sealed record ClassicCompatModelPassInputs(
    Guid ObjectId,
    OriginalOutlineOptions? OutlineOptions,
    bool AdditiveBlend);

public sealed record ClassicCompatPassInputs(
    OfflineFrame Frame,
    bool SelfShadowEnabled,
    OriginalSelfShadowOptions? SelfShadow,
    ClassicCompatGroundShadowInputs GroundShadow,
    IReadOnlyList<ClassicCompatModelPassInputs> Models,
    bool GlobalSelfShadowEnabled);

public sealed record ClassicCompatMediaPlacement(
    int OffsetX,
    int OffsetY,
    float Scale);

public sealed record ClassicCompatMediaSource(
    SceneMediaTrack Track,
    ClassicCompatMediaPlacement Placement,
    bool DrawBackground);

public sealed record ClassicCompatObjectBinding(
    Guid ObjectId,
    ulong NativeObjectId,
    string AbsolutePath,
    string DisplayName,
    IReadOnlyList<string> BoneNames,
    bool IsAccessory = false,
    IReadOnlyDictionary<string, SceneTexture>? AccessoryTextures = null);

public sealed class ClassicCompatInitializationCleanupException : Exception
{
    public bool CleanupSucceeded { get; }
    public Exception? CleanupError { get; }
    public IAsyncDisposable? FailedCleanupOwner { get; }

    public ClassicCompatInitializationCleanupException(
        string message,
        Exception innerException,
        bool cleanupSucceeded,
        Exception? cleanupError,
        IAsyncDisposable? failedCleanupOwner = null)
        : base(message, innerException)
    {
        CleanupSucceeded = cleanupSucceeded;
        CleanupError = cleanupError;
        FailedCleanupOwner = failedCleanupOwner;
    }
}

public sealed record ClassicCompatEffectsCaptureResult(
    ClassicCompatEffectDependencyStatus Status,
    IClassicCompatEffectsPreparation? Preparation,
    IReadOnlyList<ClassicCompatEffectDiagnostic> Diagnostics);

public interface IClassicCompatEffectsPreparation
{
    EmmImportPlan ImportPlan { get; }
    EmmDocument Document { get; }
    bool HasTree { get; }
    bool HasFrozenEffects { get; }
    IReadOnlyList<string> DependencyOriginPaths { get; }
    IClassicCompatEffectsPreparation WithoutEffects();
    ClassicCompatEffectsCaptureResult PrepareAssignments(
        EmmDocument document,
        ClassicCompatNativePaths nativePaths,
        bool reloadAll = false,
        IReadOnlyDictionary<Guid, int>? materialCounts = null,
        CancellationToken cancellationToken = default,
        bool removeEditedPages = false);
    ClassicCompatEffectsCaptureResult PrepareObjectEdit(
        IEnumerable<EmmObjectBinding> liveObjects,
        IReadOnlySet<Guid> changedObjectIds,
        ClassicCompatNativePaths nativePaths,
        Func<Guid, string, string?>? implicitResolver = null,
        IReadOnlyDictionary<Guid, int>? materialCounts = null,
        CancellationToken cancellationToken = default);
    PmaSaveOptions CreateSaveOptions(SceneProjectSession project, PmaSaveOptions? options = null, CancellationToken cancellationToken = default);
}

public interface IClassicCompatAccessoryAssets
{
    IReadOnlyList<SceneProjectAccessory> Accessories { get; }
    IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, SceneTexture>> AccessoryTextures { get; }
    PmaSaveOptions CreateSaveOptions(SceneProjectSession session, PmaSaveOptions options);
    IClassicCompatAccessoryAssets CaptureIncremental(
        SceneProjectSession session,
        IReadOnlySet<Guid> changedOrAdded,
        Func<ReadOnlyMemory<byte>, string, SceneTexture> decodeTexture);
    IClassicCompatAccessoryAssets CaptureIncremental(
        IEnumerable<SceneProjectAccessory> reloadedAccessories,
        Func<ReadOnlyMemory<byte>, string, SceneTexture> decodeTexture,
        PmaLoadOptions? limits = null,
        CancellationToken cancellationToken = default);
}

public interface IClassicCompatPreparedProject
{
    PmaLoadedProject Package { get; }
    bool HasEmm { get; }
    bool HasTree { get; }
    bool HasFrozenEffects { get; }
    EmmImportPlan? EmmImportPlan { get; }
    EmmDocument? EmmDocument { get; }
    IClassicCompatEffectsPreparation? Effects { get; }
    IClassicCompatAccessoryAssets? AccessoryAssets { get; }
    bool MatchesEffects(IClassicCompatEffectsPreparation effects);
    IClassicCompatPreparedProject WithEffects(IClassicCompatEffectsPreparation effects, IClassicCompatAccessoryAssets? accessoryAssets = null);
    void ValidateEmmAgainstSession(
        SceneProjectSession session,
        Func<Guid, string?> getModelSourcePath,
        Func<Guid, (string? OriginalSourcePath, byte StoredId)> getAccessoryOriginalSource);
    PmaSaveOptions CreatePreserveMetadataSaveOptions(SceneProjectSession session, PmaSaveOptions options);
}

public interface IClassicCompatPreflight
{
    ClassicCompatSurfaceScope Scope { get; }
    IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests { get; }
    ViewRenderRequest ValidateRequest(ViewRenderRequest request, Vector4 background, ClassicCompatSurfaceIsolation isolation);
    ViewRenderRequest ValidateEmmRequest(ViewRenderRequest request, Vector4 background);
    void ValidateSceneStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> styles, ViewQualityOptions quality);
    void ValidatePotentialSource(OriginalFrameScene source, IReadOnlyList<SceneRenderingStyleBinding> styles, ViewQualityOptions quality);
    void ValidateFrame(PreviewFrame frame, ViewRenderRequest request, Vector4 background, ClassicCompatSurfaceIsolation isolation);
    void ValidateEmmFrame(PreviewFrame frame, ViewRenderRequest request, Vector4 background);
}

public interface IClassicCompatRuntimeFactory
{
    string ClassicToonsExtensionName { get; }
    string EditorPoseDraftsExtensionName { get; }
    PmaSaveOptions CreateProjectSaveOptions(PmaSaveOptions? options = null);
    void SaveProject(string path, SceneProjectSession project, PmaSaveOptions? options = null, CancellationToken cancellationToken = default);
    PmaSaveSnapshot CaptureProjectSnapshot(SceneProjectSession project, PmaSaveOptions? options = null, CancellationToken cancellationToken = default);
    IClassicCompatPreparedProject LoadPreparedProject(
        string path,
        string cacheDirectory,
        Func<string, CancellationToken, SceneAnimationModelAsset> loadModel,
        IProjectPhysicsBackendProvider physics,
        Func<ReadOnlyMemory<byte>, string, SceneTexture>? decodeAccessoryTexture = null,
        PmaLoadOptions? options = null,
        CancellationToken cancellationToken = default);
    IClassicCompatAccessoryAssets CaptureAccessoryAssets(
        IEnumerable<SceneProjectAccessory> accessories,
        Func<ReadOnlyMemory<byte>, string, SceneTexture> decodeTexture,
        PmaLoadOptions? limits = null,
        CancellationToken cancellationToken = default);
    ClassicCompatEffectsCaptureResult CaptureEffects(
        EmmImportPlan plan,
        ClassicCompatNativePaths nativePaths,
        Func<string, string?, string?>? implicitResolver = null,
        CancellationToken cancellationToken = default);
    IClassicCompatEffectsPreparation CreateUnassignedEffects(
        string absoluteEmmPath,
        IEnumerable<EmmObjectBinding> bindings,
        CancellationToken cancellationToken = default);
    IClassicCompatPreparedProject CreatePreparedProject(
        IClassicCompatEffectsPreparation effects,
        IClassicCompatAccessoryAssets? accessoryAssets = null);
    SceneCamera ResolvePassCamera(OfflineFrame frame);
    IClassicCompatPreflight CreateIsolatedPreflight(
        IEnumerable<ClassicCompatObjectBinding> bindings,
        Func<OfflineFrame, ClassicCompatPassInputs>? resolvePassInputs = null);
    IClassicCompatPreflight CreateEmmPreflight(
        IEnumerable<ClassicCompatObjectBinding> bindings,
        IClassicCompatEffectsPreparation effects,
        Func<OfflineFrame, ClassicCompatPassInputs>? resolvePassInputs = null,
        ClassicCompatScreenCaptureMode? screenCaptureMode = null);
    Task<IRealtimeViewRenderer> CreatePreviewRendererAsync(
        ClassicCompatNativePaths nativePaths,
        nint windowHandle,
        ViewRenderRequest request,
        IClassicCompatPreflight preflight,
        Vector4 background,
        ClassicCompatSurfaceIsolation isolation,
        IClassicCompatEffectsPreparation? effects = null,
        string? cacheDirectory = null,
        ISceneVideoDecoder? videoDecoder = null,
        IReadOnlyList<ClassicCompatMediaSource>? mediaSources = null,
        ClassicCompatScreenCaptureMode? screenCaptureMode = null,
        Func<OfflineFrame, ClassicCompatPassInputs>? resolvePassInputs = null,
        CancellationToken cancellationToken = default);
    Task<IViewRenderer> CreateCaptureRendererAsync(
        ClassicCompatNativePaths nativePaths,
        ViewRenderRequest request,
        IClassicCompatPreflight preflight,
        Vector4 background,
        ClassicCompatSurfaceIsolation isolation,
        IClassicCompatEffectsPreparation? effects = null,
        string? cacheDirectory = null,
        ISceneVideoDecoder? videoDecoder = null,
        IReadOnlyList<ClassicCompatMediaSource>? mediaSources = null,
        ClassicCompatScreenCaptureMode? screenCaptureMode = null,
        Func<OfflineFrame, ClassicCompatPassInputs>? resolvePassInputs = null,
        CancellationToken cancellationToken = default);
}
