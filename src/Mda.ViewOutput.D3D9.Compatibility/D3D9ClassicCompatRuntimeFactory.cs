// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.ViewOutput;
using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Rendering.D3D9.Compatibility;

namespace Mda.ViewOutput.D3D9.Compatibility;

/// <summary>Implements the GPU-neutral <see cref="IClassicCompatRuntimeFactory"/> contracts over D3D9 compatibility
/// types so application shells can load and drive Classic mode dynamically without static project references.</summary>
public sealed class D3D9ClassicCompatRuntimeFactory : IClassicCompatRuntimeFactory
{
    public string ClassicToonsExtensionName => D3D9ClassicProjectStore.ClassicToonsExtensionName;
    public string EditorPoseDraftsExtensionName => D3D9ClassicProjectStore.EditorPoseDraftsExtensionName;

    public PmaSaveOptions CreateProjectSaveOptions(PmaSaveOptions? options = null)
        => D3D9ClassicProjectStore.CreateSaveOptions(options);

    public void SaveProject(string path, SceneProjectSession project, PmaSaveOptions? options = null, CancellationToken cancellationToken = default)
        => D3D9ClassicProjectStore.Save(path, project, options, cancellationToken);

    public PmaSaveSnapshot CaptureProjectSnapshot(SceneProjectSession project, PmaSaveOptions? options = null, CancellationToken cancellationToken = default)
        => D3D9ClassicProjectStore.CaptureSnapshot(project, options, cancellationToken);

    public IClassicCompatPreparedProject LoadPreparedProject(
        string path,
        string cacheDirectory,
        Func<string, CancellationToken, SceneAnimationModelAsset> loadModel,
        IProjectPhysicsBackendProvider physics,
        Func<ReadOnlyMemory<byte>, string, SceneTexture>? decodeAccessoryTexture = null,
        PmaLoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var prepared = D3D9ClassicProjectStore.LoadPreparedWithAccessories(
            path, cacheDirectory, loadModel, physics, decodeAccessoryTexture, options, cancellationToken);
        return new PreparedProjectWrapper(prepared);
    }

    public IClassicCompatAccessoryAssets CaptureAccessoryAssets(
        IEnumerable<SceneProjectAccessory> accessories,
        Func<ReadOnlyMemory<byte>, string, SceneTexture> decodeTexture,
        PmaLoadOptions? limits = null,
        CancellationToken cancellationToken = default)
        => new AccessoryAssetsWrapper(D3D9ClassicAccessoryAssets.Capture(accessories, decodeTexture, limits, cancellationToken));

    public ClassicCompatEffectsCaptureResult CaptureEffects(
        EmmImportPlan plan,
        ClassicCompatNativePaths nativePaths,
        Func<string, string?, string?>? implicitResolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(nativePaths);
        cancellationToken.ThrowIfCancellationRequested();
        using var inspector = new D3D9NativeEffectDependencyInspector(
            nativePaths.NativeLibraryPath, nativePaths.D3dxLibraryPath, nativePaths.CompilerLibraryPath);
        D3D9EffectImplicitRootResolver resolver = implicitResolver is not null
            ? req => implicitResolver(req.OriginAbsoluteObjectPath, req.DefaultEffectAbsolutePath)
            : req => inspector.DiscoverImplicitRoot(req.OriginAbsoluteObjectPath, req.DefaultEffectAbsolutePath);
        var result = D3D9ClassicEffectsPreparation.Capture(plan, resolver, inspector, cancellationToken: cancellationToken);
        return WrapCaptureResult(result);
    }

    public IClassicCompatEffectsPreparation CreateUnassignedEffects(
        string absoluteEmmPath,
        IEnumerable<EmmObjectBinding> bindings,
        CancellationToken cancellationToken = default)
        => new EffectsPreparationWrapper(D3D9ClassicEffectsPreparation.CreateUnassigned(absoluteEmmPath, bindings, cancellationToken));

    public IClassicCompatPreparedProject CreatePreparedProject(
        IClassicCompatEffectsPreparation effects,
        IClassicCompatAccessoryAssets? accessoryAssets = null)
    {
        ArgumentNullException.ThrowIfNull(effects);
        var wrappedEffects = UnwrapEffects(effects);
        var wrappedAccessories = accessoryAssets is not null ? UnwrapAccessories(accessoryAssets) : null;
        return new MetadataOnlyPreparedProject(wrappedEffects.Emm, wrappedEffects.Tree, wrappedEffects.FrozenEffects, wrappedAccessories, wrappedEffects);
    }

    public SceneCamera ResolvePassCamera(OfflineFrame frame)
        => D3D9ClassicPassInputs.ResolveCamera(frame);

    public IClassicCompatPreflight CreateIsolatedPreflight(
        IEnumerable<ClassicCompatObjectBinding> bindings,
        Func<OfflineFrame, ClassicCompatPassInputs>? resolvePassInputs = null)
    {
        var nativeBindings = ConvertBindings(bindings);
        var resolver = ConvertPassResolver(resolvePassInputs);
        return new PreflightWrapper(new D3D9SurfacePreflightInputs(nativeBindings, resolver));
    }

    public IClassicCompatPreflight CreateEmmPreflight(
        IEnumerable<ClassicCompatObjectBinding> bindings,
        IClassicCompatEffectsPreparation effects,
        Func<OfflineFrame, ClassicCompatPassInputs>? resolvePassInputs = null,
        ClassicCompatScreenCaptureMode? screenCaptureMode = null)
    {
        ArgumentNullException.ThrowIfNull(effects);
        var nativeBindings = ConvertBindings(bindings);
        var nativeEffects = UnwrapEffects(effects);
        var origins = nativeEffects.Tree?.DependencyGraph?.Nodes.Select(value => value.OriginAbsolutePath)
            ?? Enumerable.Empty<string>();
        var metadataMap = new D3D9EffectResourceMap(origins.Select(path => new D3D9EffectResourceBinding(path, path)));
        var configuration = D3D9EmmRuntimeConfiguration.Create(
            nativeEffects.FrozenEffects.ImportPlan,
            nativeEffects.FrozenEffects.RootSeeds,
            metadataMap);
        var resolver = ConvertPassResolver(resolvePassInputs);
        D3D9ClassicScreenCaptureMode? nativeCaptureMode = screenCaptureMode is { } m
            ? (D3D9ClassicScreenCaptureMode)(int)m
            : null;
        return new PreflightWrapper(new D3D9SurfacePreflightInputs(nativeBindings, configuration, resolver, nativeCaptureMode));
    }

    public Task<IRealtimeViewRenderer> CreatePreviewRendererAsync(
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
        CancellationToken cancellationToken = default)
        => CreateSessionRendererAsync<ExperimentalD3D9SurfacePreviewRenderer, IRealtimeViewRenderer>(
            nativePaths,
            effects,
            cacheDirectory,
            videoDecoder,
            mediaSources,
            screenCaptureMode,
            async (assets, media) =>
            {
                var nativePreflight = UnwrapPreflight(preflight);
                var passResolver = ConvertPassResolver(resolvePassInputs);
                var nativeCaptureMode = screenCaptureMode is { } m ? (D3D9ClassicScreenCaptureMode)(int)m : (D3D9ClassicScreenCaptureMode?)null;
                return assets is null
                    ? await ExperimentalD3D9SurfacePreviewRenderer.CreateAsync(
                        request,
                        nativePaths.NativeLibraryPath,
                        windowHandle,
                        nativePreflight.Bindings,
                        background,
                        (D3D9SurfaceIsolation)(int)isolation,
                        cancellationToken,
                        passResolver).ConfigureAwait(false)
                    : await ExperimentalD3D9SurfacePreviewRenderer.CreateEmmAsync(
                        request,
                        nativePaths.NativeLibraryPath,
                        windowHandle,
                        nativePreflight.Bindings,
                        background,
                        assets,
                        cancellationToken,
                        passResolver,
                        ResolveMediaInputs(media, nativeCaptureMode),
                        nativeCaptureMode).ConfigureAwait(false);
            },
            static (renderer, lifetime) => new PreviewRendererOwner(renderer, lifetime),
            cancellationToken);

    public Task<IViewRenderer> CreateCaptureRendererAsync(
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
        CancellationToken cancellationToken = default)
        => CreateSessionRendererAsync<ExperimentalD3D9SurfaceViewRenderer, IViewRenderer>(
            nativePaths,
            effects,
            cacheDirectory,
            videoDecoder,
            mediaSources,
            screenCaptureMode,
            async (assets, media) =>
            {
                var nativePreflight = UnwrapPreflight(preflight);
                var passResolver = ConvertPassResolver(resolvePassInputs);
                var nativeCaptureMode = screenCaptureMode is { } m ? (D3D9ClassicScreenCaptureMode)(int)m : (D3D9ClassicScreenCaptureMode?)null;
                return assets is null
                    ? await ExperimentalD3D9SurfaceViewRenderer.CreateAsync(
                        request,
                        nativePaths.NativeLibraryPath,
                        nativePreflight.Bindings,
                        background,
                        (D3D9SurfaceIsolation)(int)isolation,
                        cancellationToken,
                        passResolver).ConfigureAwait(false)
                    : await ExperimentalD3D9SurfaceViewRenderer.CreateEmmAsync(
                        request,
                        nativePaths.NativeLibraryPath,
                        nativePreflight.Bindings,
                        background,
                        assets,
                        cancellationToken,
                        passResolver,
                        ResolveMediaInputs(media, nativeCaptureMode),
                        nativeCaptureMode).ConfigureAwait(false);
            },
            static (renderer, lifetime) => new CaptureRendererOwner(renderer, lifetime),
            cancellationToken);

    private static async Task<TResult> CreateSessionRendererAsync<TRenderer, TResult>(
        ClassicCompatNativePaths nativePaths,
        IClassicCompatEffectsPreparation? effects,
        string? cacheDirectory,
        ISceneVideoDecoder? videoDecoder,
        IReadOnlyList<ClassicCompatMediaSource>? mediaSources,
        ClassicCompatScreenCaptureMode? screenCaptureMode,
        Func<D3D9EmmRuntimeAssets?, D3D9ClassicMediaDecoder?, Task<TRenderer>> create,
        Func<TRenderer, RuntimeSessionLifetime, TResult> wrap,
        CancellationToken cancellationToken)
        where TRenderer : IAsyncDisposable
    {
        ArgumentNullException.ThrowIfNull(nativePaths);
        if (effects is null && (mediaSources is { Count: > 0 } || screenCaptureMode is not null))
            throw new NotSupportedException("Classic backgrounds require their prepared EMM document path.");

        D3D9ClassicEffectsRuntime? prepared = null;
        D3D9EmmRuntimeAssets? assets = null;
        D3D9ClassicMediaDecoder? media = null;
        IAsyncDisposable? owner = null;
        try
        {
            if (effects is not null)
            {
                if (string.IsNullOrWhiteSpace(cacheDirectory))
                    throw new ArgumentException("Classic EMM sessions require an explicit cache directory.", nameof(cacheDirectory));
                var nativeEffects = UnwrapEffects(effects);
                using var inspector = new D3D9NativeEffectDependencyInspector(
                    nativePaths.NativeLibraryPath, nativePaths.D3dxLibraryPath, nativePaths.CompilerLibraryPath);
                prepared = nativeEffects.PrepareRuntime(cacheDirectory, inspector, cancellationToken: cancellationToken);
                assets = D3D9EmmRuntimeAssets.Open(prepared.Configuration);
            }

            if (mediaSources?.Any(static value => value.Track.Enabled) == true)
            {
                if (videoDecoder is null || string.IsNullOrWhiteSpace(cacheDirectory))
                    throw new NotSupportedException("Classic media backgrounds require a video decoder and cache directory.");
                var nativeMediaSources = mediaSources.Select(static s => new D3D9ClassicMediaSource(
                    s.Track,
                    new D3D9ClassicMediaPlacement(s.Placement.OffsetX, s.Placement.OffsetY, s.Placement.Scale),
                    s.DrawBackground)).ToArray();
                D3D9ClassicScreenCaptureMode? nativeMode = screenCaptureMode is { } m
                    ? (D3D9ClassicScreenCaptureMode)(int)m
                    : null;
                media = await D3D9ClassicMediaDecoder.OpenAsync(
                    videoDecoder, nativeMediaSources, cacheDirectory, cancellationToken, nativeMode).ConfigureAwait(false);
                owner = media;
            }

            var renderer = await create(assets, media).ConfigureAwait(false);
            owner = new RuntimeCompositeOwner(renderer, media);
            return wrap(renderer, new RuntimeSessionLifetime(owner, assets, prepared));
        }
        catch (D3D9SurfaceInitializationCleanupException error)
        {
            var cleanupOwner = new RuntimeCompositeOwner(error, media);
            throw new ClassicCompatInitializationCleanupException(
                error.Message,
                error,
                false,
                (error.InnerException as AggregateException)?.InnerExceptions.ElementAtOrDefault(1),
                new RuntimeCleanupBundle(cleanupOwner, assets, prepared));
        }
        catch (Exception error)
        {
            owner ??= error.Data["ClassicMediaCleanupOwner"] as IAsyncDisposable;
            if (owner is not null)
            {
                try { await owner.DisposeAsync().ConfigureAwait(false); }
                catch (Exception cleanup)
                {
                    throw new ClassicCompatInitializationCleanupException(
                        error.Message,
                        new AggregateException(error, cleanup),
                        cleanupSucceeded: false,
                        cleanupError: cleanup,
                        failedCleanupOwner: new RuntimeCleanupBundle(owner, assets, prepared));
                }
            }
            try { assets?.Dispose(); prepared?.Dispose(); }
            catch (Exception cleanup)
            {
                throw new ClassicCompatInitializationCleanupException(
                    error.Message,
                    new AggregateException(error, cleanup),
                    cleanupSucceeded: false,
                    cleanupError: cleanup,
                    failedCleanupOwner: new RuntimeCleanupBundle(null, assets, prepared));
            }
            throw;
        }
    }

    private static Func<OfflineFrame, CancellationToken, ValueTask<D3D9ClassicMediaInputs>>? ResolveMediaInputs(
        D3D9ClassicMediaDecoder? media,
        D3D9ClassicScreenCaptureMode? screenCaptureMode)
    {
        if (media is not null) return media.DecodeAsync;
        if (screenCaptureMode is null) return null;
        return (frame, token) =>
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new D3D9ClassicMediaInputs(frame, [], screenCaptureMode));
        };
    }

    private static ClassicCompatEffectsCaptureResult WrapCaptureResult(D3D9ClassicEffectsCaptureResult result)
        => new(
            (ClassicCompatEffectDependencyStatus)(int)result.Status,
            result.Preparation is { } prep ? new EffectsPreparationWrapper(prep) : null,
            Array.AsReadOnly(result.Diagnostics.Select(static d => new ClassicCompatEffectDiagnostic(
                d.Code,
                (ClassicCompatEffectDependencyStatus)(int)d.Status,
                d.TopFxOriginAbsolutePath,
                d.CandidateOriginAbsolutePath,
                d.Message)).ToArray()));

    private static D3D9SurfaceObjectBinding[] ConvertBindings(IEnumerable<ClassicCompatObjectBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        return bindings.Select(static b => b.IsAccessory
            ? D3D9SurfaceObjectBinding.CreateAccessory(b.ObjectId, b.NativeObjectId, b.AbsolutePath, b.DisplayName, b.AccessoryTextures)
            : new D3D9SurfaceObjectBinding(b.ObjectId, b.NativeObjectId, b.AbsolutePath, b.DisplayName, b.BoneNames)).ToArray();
    }

    private static Func<OfflineFrame, D3D9ClassicPassInputs>? ConvertPassResolver(
        Func<OfflineFrame, ClassicCompatPassInputs>? resolve)
    {
        if (resolve is null) return null;
        return frame =>
        {
            var src = resolve(frame);
            var mat = new D3D9ClassicGroundMaterial(
                src.GroundShadow.Material.Diffuse,
                src.GroundShadow.Material.Ambient,
                src.GroundShadow.Material.Specular,
                src.GroundShadow.Material.Emissive,
                src.GroundShadow.Material.Power);
            var ground = new D3D9ClassicGroundShadowInputs(
                src.GroundShadow.Enabled,
                src.GroundShadow.ProjectionDirection,
                mat,
                src.GroundShadow.LightAmbient,
                src.GroundShadow.AccessoryAmbientGray,
                src.GroundShadow.Translucent,
                src.GroundShadow.UseStencil);
            var models = src.Models.Select(static m => new D3D9ClassicModelPassInputs(m.ObjectId, m.OutlineOptions, m.AdditiveBlend));
            return new D3D9ClassicPassInputs(src.Frame, src.SelfShadowEnabled, src.SelfShadow, ground, models, src.GlobalSelfShadowEnabled);
        };
    }

    public static IClassicCompatEffectsPreparation WrapEffects(D3D9ClassicEffectsPreparation native)
    {
        ArgumentNullException.ThrowIfNull(native);
        return new EffectsPreparationWrapper(native);
    }

    public static IClassicCompatAccessoryAssets WrapAccessoryAssets(D3D9ClassicAccessoryAssetsState native)
    {
        ArgumentNullException.ThrowIfNull(native);
        return new AccessoryAssetsWrapper(native);
    }

    public static D3D9ClassicEffectsPreparation UnwrapEffectsPreparation(IClassicCompatEffectsPreparation effects)
        => UnwrapEffects(effects);

    private static D3D9ClassicEffectsPreparation UnwrapEffects(IClassicCompatEffectsPreparation effects)
        => (effects as EffectsPreparationWrapper)?.Native
            ?? throw new ArgumentException("Unexpected Classic effects preparation instance.", nameof(effects));

    private static D3D9ClassicAccessoryAssetsState UnwrapAccessories(IClassicCompatAccessoryAssets assets)
        => (assets as AccessoryAssetsWrapper)?.Native
            ?? throw new ArgumentException("Unexpected Classic accessory assets instance.", nameof(assets));

    private static D3D9SurfacePreflightInputs UnwrapPreflight(IClassicCompatPreflight preflight)
        => (preflight as PreflightWrapper)?.Native
            ?? throw new ArgumentException("Unexpected Classic preflight instance.", nameof(preflight));

    private sealed class EffectsPreparationWrapper(D3D9ClassicEffectsPreparation native) : IClassicCompatEffectsPreparation
    {
        internal D3D9ClassicEffectsPreparation Native { get; } = native;
        public EmmImportPlan ImportPlan => Native.Emm.ImportPlan;
        public EmmDocument Document => Native.Emm.Document;
        public bool HasTree => Native.Tree is not null;
        public bool HasFrozenEffects => Native.FrozenEffects is not null;
        public IReadOnlyList<string> DependencyOriginPaths => Array.AsReadOnly(
            (Native.Tree?.DependencyGraph?.Nodes.Select(static v => v.OriginAbsolutePath) ?? Enumerable.Empty<string>()).ToArray());

        public IClassicCompatEffectsPreparation WithoutEffects()
            => new EffectsPreparationWrapper(Native.WithoutEffects());

        public ClassicCompatEffectsCaptureResult PrepareAssignments(
            EmmDocument document,
            ClassicCompatNativePaths nativePaths,
            bool reloadAll = false,
            IReadOnlyDictionary<Guid, int>? materialCounts = null,
            CancellationToken cancellationToken = default,
            bool removeEditedPages = false)
        {
            ArgumentNullException.ThrowIfNull(nativePaths);
            using var inspector = new D3D9NativeEffectDependencyInspector(
                nativePaths.NativeLibraryPath, nativePaths.D3dxLibraryPath, nativePaths.CompilerLibraryPath);
            var result = Native.PrepareAssignments(document, inspector, reloadAll, materialCounts, cancellationToken, removeEditedPages);
            return WrapCaptureResult(result);
        }

        public ClassicCompatEffectsCaptureResult PrepareObjectEdit(
            IEnumerable<EmmObjectBinding> liveObjects,
            IReadOnlySet<Guid> changedObjectIds,
            ClassicCompatNativePaths nativePaths,
            Func<Guid, string, string?>? implicitResolver = null,
            IReadOnlyDictionary<Guid, int>? materialCounts = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(nativePaths);
            using var inspector = new D3D9NativeEffectDependencyInspector(
                nativePaths.NativeLibraryPath, nativePaths.D3dxLibraryPath, nativePaths.CompilerLibraryPath);
            D3D9EffectImplicitRootResolver resolver = implicitResolver is not null
                ? req => implicitResolver(req.Object.ObjectId, req.OriginAbsoluteObjectPath)
                : req => inspector.DiscoverImplicitRoot(req.OriginAbsoluteObjectPath, req.DefaultEffectAbsolutePath);
            var result = Native.PrepareObjectEdit(
                liveObjects, changedObjectIds, resolver, inspector, materialCounts: materialCounts, cancellationToken: cancellationToken);
            return WrapCaptureResult(result);
        }

        public PmaSaveOptions CreateSaveOptions(SceneProjectSession project, PmaSaveOptions? options = null, CancellationToken cancellationToken = default)
            => Native.CreateSaveOptions(project, options, cancellationToken);
    }

    private sealed class AccessoryAssetsWrapper(D3D9ClassicAccessoryAssetsState native) : IClassicCompatAccessoryAssets
    {
        internal D3D9ClassicAccessoryAssetsState Native { get; } = native;
        public IReadOnlyList<SceneProjectAccessory> Accessories => Native.Accessories;
        public IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, SceneTexture>> AccessoryTextures => Native.AccessoryTextures;

        public PmaSaveOptions CreateSaveOptions(SceneProjectSession session, PmaSaveOptions options)
            => D3D9ClassicAccessoryAssets.CreateSaveOptions(session, Native, options);

        public IClassicCompatAccessoryAssets CaptureIncremental(
            SceneProjectSession session,
            IReadOnlySet<Guid> changedOrAdded,
            Func<ReadOnlyMemory<byte>, string, SceneTexture> decodeTexture)
            => new AccessoryAssetsWrapper(D3D9ClassicAccessoryAssets.CaptureIncremental(
                Native, session.Accessories.Where(a => changedOrAdded.Contains(a.ObjectId)), decodeTexture));

        public IClassicCompatAccessoryAssets CaptureIncremental(
            IEnumerable<SceneProjectAccessory> reloadedAccessories,
            Func<ReadOnlyMemory<byte>, string, SceneTexture> decodeTexture,
            PmaLoadOptions? limits = null,
            CancellationToken cancellationToken = default)
            => new AccessoryAssetsWrapper(D3D9ClassicAccessoryAssets.CaptureIncremental(
                Native, reloadedAccessories, decodeTexture, limits, cancellationToken));
    }

    private sealed class PreparedProjectWrapper : IClassicCompatPreparedProject
    {
        private readonly D3D9EmmPmaState? emm;
        private readonly D3D9EffectResourceTree? tree;
        private readonly D3D9FrozenEffectProjectState? frozenEffects;
        private readonly D3D9ClassicAccessoryAssetsState? accessoryAssets;
        private readonly D3D9ClassicEffectsPreparation? effects;

        public PreparedProjectWrapper(D3D9ClassicPreparedProject prepared)
        {
            Package = prepared.Package;
            emm = prepared.Emm;
            tree = prepared.Tree;
            frozenEffects = prepared.FrozenEffects;
            accessoryAssets = prepared.AccessoryAssets;
            effects = prepared.FrozenEffects is not null ? D3D9ClassicEffectsPreparation.Recover(prepared) : null;
            Effects = effects is not null ? new EffectsPreparationWrapper(effects) : null;
            AccessoryAssets = accessoryAssets is not null ? new AccessoryAssetsWrapper(accessoryAssets) : null;
        }

        private PreparedProjectWrapper(
            PmaLoadedProject package,
            D3D9EmmPmaState? emm,
            D3D9EffectResourceTree? tree,
            D3D9FrozenEffectProjectState? frozenEffects,
            D3D9ClassicAccessoryAssetsState? accessoryAssets,
            D3D9ClassicEffectsPreparation? effects)
        {
            Package = package;
            this.emm = emm;
            this.tree = tree;
            this.frozenEffects = frozenEffects;
            this.accessoryAssets = accessoryAssets;
            this.effects = effects;
            Effects = effects is not null ? new EffectsPreparationWrapper(effects) : null;
            AccessoryAssets = accessoryAssets is not null ? new AccessoryAssetsWrapper(accessoryAssets) : null;
        }

        public PmaLoadedProject Package { get; }
        public bool HasEmm => emm is not null;
        public bool HasTree => tree is not null;
        public bool HasFrozenEffects => frozenEffects is not null;
        public EmmImportPlan? EmmImportPlan => emm?.ImportPlan;
        public EmmDocument? EmmDocument => emm?.Document;
        public IClassicCompatEffectsPreparation? Effects { get; }
        public IClassicCompatAccessoryAssets? AccessoryAssets { get; }

        public bool MatchesEffects(IClassicCompatEffectsPreparation candidate)
        {
            var native = UnwrapEffects(candidate);
            return ReferenceEquals(effects, native)
                || (ReferenceEquals(native.Emm, emm)
                    && ReferenceEquals(native.Tree, tree)
                    && ReferenceEquals(native.FrozenEffects, frozenEffects));
        }

        public IClassicCompatPreparedProject WithEffects(IClassicCompatEffectsPreparation nextEffects, IClassicCompatAccessoryAssets? nextAccessories = null)
        {
            var nativeEffects = UnwrapEffects(nextEffects);
            var nativeAcc = nextAccessories is not null ? UnwrapAccessories(nextAccessories) : accessoryAssets;
            return new PreparedProjectWrapper(Package, nativeEffects.Emm, nativeEffects.Tree, nativeEffects.FrozenEffects, nativeAcc, nativeEffects);
        }

        public void ValidateEmmAgainstSession(
            SceneProjectSession session,
            Func<Guid, string?> getModelSourcePath,
            Func<Guid, (string? OriginalSourcePath, byte StoredId)> getAccessoryOriginalSource)
        {
            if (emm is null)
            {
                if (frozenEffects is not null || effects is not null)
                    throw new InvalidDataException("Frozen Classic effects require their exact EMM import metadata.");
                return;
            }
            var plan = emm.ImportPlan;
            if (plan.LiveObjects.Count != session.Objects.Count + session.Accessories.Count)
                throw new InvalidDataException("Classic EMM bindings must cover the complete live model/accessory set.");
            foreach (var binding in plan.LiveObjects)
            {
                if (binding.IsModel)
                {
                    string? actualPath = getModelSourcePath(binding.ObjectId);
                    if (actualPath is null)
                        throw new InvalidDataException("An EMM model binding has no matching live model Guid/kind.");
                }
                else
                {
                    var (origPath, _) = getAccessoryOriginalSource(binding.ObjectId);
                    if (origPath is null)
                        throw new InvalidDataException("An EMM accessory binding disagrees with a live Guid/kind or original X source.");
                }
            }
        }

        public PmaSaveOptions CreatePreserveMetadataSaveOptions(SceneProjectSession session, PmaSaveOptions options)
        {
            options = D3D9ClassicProjectStore.CreateSaveOptions(options);
            if (emm is not null) options = D3D9EmmPma.CreateSaveOptions(session, emm, options);
            if (tree is not null) options = D3D9EffectResourceTree.CreateSaveOptions(session, tree, options);
            return options;
        }
    }

    private sealed class MetadataOnlyPreparedProject(
        D3D9EmmPmaState emm,
        D3D9EffectResourceTree? tree,
        D3D9FrozenEffectProjectState frozenEffects,
        D3D9ClassicAccessoryAssetsState? accessoryAssets,
        D3D9ClassicEffectsPreparation effects) : IClassicCompatPreparedProject
    {
        public PmaLoadedProject Package => throw new NotSupportedException("Capture-only Classic project metadata has no PmaLoadedProject.");
        public bool HasEmm => true;
        public bool HasTree => tree is not null;
        public bool HasFrozenEffects => true;
        public EmmImportPlan? EmmImportPlan => emm.ImportPlan;
        public EmmDocument? EmmDocument => emm.Document;
        public IClassicCompatEffectsPreparation? Effects { get; } = new EffectsPreparationWrapper(effects);
        public IClassicCompatAccessoryAssets? AccessoryAssets { get; } = accessoryAssets is not null ? new AccessoryAssetsWrapper(accessoryAssets) : null;

        public bool MatchesEffects(IClassicCompatEffectsPreparation candidate)
        {
            var native = UnwrapEffects(candidate);
            return ReferenceEquals(effects, native)
                || (ReferenceEquals(native.Emm, emm)
                    && ReferenceEquals(native.Tree, tree)
                    && ReferenceEquals(native.FrozenEffects, frozenEffects));
        }

        public IClassicCompatPreparedProject WithEffects(IClassicCompatEffectsPreparation nextEffects, IClassicCompatAccessoryAssets? nextAccessories = null)
        {
            var nativeEffects = UnwrapEffects(nextEffects);
            var nativeAcc = nextAccessories is not null ? UnwrapAccessories(nextAccessories) : accessoryAssets;
            return new MetadataOnlyPreparedProject(nativeEffects.Emm, nativeEffects.Tree, nativeEffects.FrozenEffects, nativeAcc, nativeEffects);
        }

        public void ValidateEmmAgainstSession(
            SceneProjectSession session,
            Func<Guid, string?> getModelSourcePath,
            Func<Guid, (string? OriginalSourcePath, byte StoredId)> getAccessoryOriginalSource)
        {
            var plan = emm.ImportPlan;
            if (plan.LiveObjects.Count != session.Objects.Count + session.Accessories.Count)
                throw new InvalidDataException("Classic EMM bindings must cover the complete live model/accessory set.");
        }

        public PmaSaveOptions CreatePreserveMetadataSaveOptions(SceneProjectSession session, PmaSaveOptions options)
        {
            options = D3D9ClassicProjectStore.CreateSaveOptions(options);
            options = D3D9EmmPma.CreateSaveOptions(session, emm, options);
            if (tree is not null) options = D3D9EffectResourceTree.CreateSaveOptions(session, tree, options);
            return options;
        }
    }

    private sealed class PreflightWrapper(D3D9SurfacePreflightInputs native) : IClassicCompatPreflight
    {
        internal D3D9SurfacePreflightInputs Native { get; } = native;
        public ClassicCompatSurfaceScope Scope => MapSurfaceScope(Native.Scope);
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => Native.SceneInputRequests;
        public ViewRenderRequest ValidateRequest(ViewRenderRequest request, Vector4 background, ClassicCompatSurfaceIsolation isolation)
            => Native.ValidateRequest(request, background, MapSurfaceIsolation(isolation));
        public ViewRenderRequest ValidateEmmRequest(ViewRenderRequest request, Vector4 background)
            => Native.ValidateEmmRequest(request, background);
        public void ValidateSceneStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> styles, ViewQualityOptions quality)
            => Native.ValidateSceneStyles(scene, styles, quality);
        public void ValidatePotentialSource(OriginalFrameScene source, IReadOnlyList<SceneRenderingStyleBinding> styles, ViewQualityOptions quality)
            => Native.ValidatePotentialSource(source, styles, quality);
        public void ValidateFrame(PreviewFrame frame, ViewRenderRequest request, Vector4 background, ClassicCompatSurfaceIsolation isolation)
            => Native.ValidateFrame(frame, request, background, MapSurfaceIsolation(isolation));
        public void ValidateEmmFrame(PreviewFrame frame, ViewRenderRequest request, Vector4 background)
            => Native.ValidateEmmFrame(frame, request, background);

        private static ClassicCompatSurfaceScope MapSurfaceScope(D3D9SurfaceScope scope) => scope switch
        {
            D3D9SurfaceScope.IsolatedSurface => ClassicCompatSurfaceScope.IsolatedSurface,
            D3D9SurfaceScope.ConfiguredObjectFx => ClassicCompatSurfaceScope.ConfiguredObjectFx,
            D3D9SurfaceScope.ConfiguredSceneFx => ClassicCompatSurfaceScope.ConfiguredSceneFx,
            D3D9SurfaceScope.ConfiguredEmm => ClassicCompatSurfaceScope.ConfiguredEmm,
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown D3D9SurfaceScope value."),
        };

        private static D3D9SurfaceIsolation MapSurfaceIsolation(ClassicCompatSurfaceIsolation isolation) => isolation switch
        {
            ClassicCompatSurfaceIsolation.NoConfiguredMmeOrEmm => D3D9SurfaceIsolation.NoConfiguredMmeOrEmm,
            _ => throw new ArgumentOutOfRangeException(nameof(isolation), isolation, "Unsupported surface isolation mode for D3D9 surface preflight."),
        };
    }

    private sealed class RuntimeSessionLifetime(
        IAsyncDisposable owner,
        D3D9EmmRuntimeAssets? assets,
        D3D9ClassicEffectsRuntime? prepared) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await owner.DisposeAsync().ConfigureAwait(false);
            assets?.Dispose();
            prepared?.Dispose();
        }
    }

    private sealed class RuntimeCompositeOwner(IAsyncDisposable renderer, IAsyncDisposable? media) : IAsyncDisposable
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private bool rendererDone, mediaDone;

        public async ValueTask DisposeAsync()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!rendererDone)
                {
                    await renderer.DisposeAsync().ConfigureAwait(false);
                    rendererDone = true;
                }
                if (media is not null && !mediaDone)
                {
                    await media.DisposeAsync().ConfigureAwait(false);
                    mediaDone = true;
                }
            }
            finally { gate.Release(); }
        }
    }

    private sealed class RuntimeCleanupBundle(
        IAsyncDisposable? owner,
        D3D9EmmRuntimeAssets? assets,
        D3D9ClassicEffectsRuntime? prepared) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (owner is not null)
                await owner.DisposeAsync().ConfigureAwait(false);
            assets?.Dispose();
            prepared?.Dispose();
        }
    }

    private sealed class PreviewRendererOwner(ExperimentalD3D9SurfacePreviewRenderer inner, RuntimeSessionLifetime lifetime)
        : IRealtimeViewRenderer, IViewSceneInputRequests, IViewSceneInputPreflight, IViewRenderingStylePreflight
    {
        public ViewRendererCapabilities Capabilities => inner.Capabilities;
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => inner.SceneInputRequests;
        public ValueTask PresentAsync(PreviewFrame frame, CancellationToken cancellationToken = default) => inner.PresentAsync(frame, cancellationToken);
        public ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default) => inner.ResizeAsync(width, height, cancellationToken);
        public void ValidateSceneInputs(PreviewFrame frame) => inner.ValidateSceneInputs(frame);
        public void ValidateRenderingStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> bindings) => inner.ValidateRenderingStyles(scene, bindings);
        public ValueTask DisposeAsync() => lifetime.DisposeAsync();
    }

    private sealed class CaptureRendererOwner(ExperimentalD3D9SurfaceViewRenderer inner, RuntimeSessionLifetime lifetime)
        : IViewRenderer, IViewSceneInputRequests, IViewSceneInputPreflight, IViewRenderingStylePreflight
    {
        public ViewRendererCapabilities Capabilities => inner.Capabilities;
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => inner.SceneInputRequests;
        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default) => inner.CaptureAsync(frame, cancellationToken);
        public void ValidateSceneInputs(PreviewFrame frame) => inner.ValidateSceneInputs(frame);
        public void ValidateRenderingStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> bindings) => inner.ValidateRenderingStyles(scene, bindings);
        public ValueTask DisposeAsync() => lifetime.DisposeAsync();
    }
}
