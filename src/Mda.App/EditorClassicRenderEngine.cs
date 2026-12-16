// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Threading;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.FFmpeg;

namespace Mda.App;

/// <summary>Classic production assembly over the existing MME host and public ViewOutput renderers.
/// Registration remains gated separately until the remaining native input and real-project checks pass.</summary>
internal sealed partial class EditorClassicRenderEngine : IEditorRenderEngine
{
    private readonly EditorCompatibilityRuntimeSource runtime;
    private readonly string cacheDirectory;
    private readonly IClassicCompatRuntimeFactory compatFactory;
    private readonly IEditorClassicRendererFactory factory;
    private readonly EditorClassicToonResources? toonResources;
    private readonly Dictionary<Guid, ulong> nativeIds = [];
    private ulong nextNativeId = 1;
    private readonly Lazy<IEditorRenderBinding> empty;
    public string Id => "classic.d3d9.mme";
    public IEditorProjectPersistence Persistence { get; }
    public IEditorRenderBinding EmptyBinding => empty.Value;
    internal bool EffectsEnabled { get; set; } = true;
    internal IClassicCompatRuntimeFactory CompatFactory => compatFactory;
    // 十槽界面“恢复默认”只读取这里冻结的原版图片，不另外搜索路径。
    internal EditorClassicToonResources? ToonResources => toonResources;

    internal EditorClassicRenderEngine(EditorCompatibilityRuntimeSource runtime, string existingAbsoluteCacheDirectory,
        EditorClassicToonResources? toonResources = null, IClassicCompatRuntimeFactory? compatFactory = null)
        : this(runtime, existingAbsoluteCacheDirectory, new NativeFactory(compatFactory), toonResources, compatFactory) { }

    internal EditorClassicRenderEngine(EditorCompatibilityRuntimeSource runtime, string existingAbsoluteCacheDirectory,
        IEditorClassicRendererFactory factory, EditorClassicToonResources? toonResources = null,
        IClassicCompatRuntimeFactory? compatFactory = null)
    {
        ArgumentNullException.ThrowIfNull(runtime); ArgumentNullException.ThrowIfNull(factory);
        ArgumentException.ThrowIfNullOrWhiteSpace(existingAbsoluteCacheDirectory);
        if (!Path.IsPathFullyQualified(existingAbsoluteCacheDirectory))
            throw new ArgumentException("An explicit absolute Classic runtime cache directory is required.", nameof(existingAbsoluteCacheDirectory));
        this.runtime = runtime; this.factory = factory; this.toonResources = toonResources;
        this.compatFactory = compatFactory ?? EditorClassicCompatHost.LoadFactory();
        cacheDirectory = Path.GetFullPath(existingAbsoluteCacheDirectory);
        Persistence = new EditorMmeProjectPersistence(this,
            toonResources is null ? null : toonResources.LoadCommon,
            toonResources is null ? null : toonResources.LoadDefault, toonResources, this.compatFactory);
        // This isolated zero-object path is only for the editor's no-session state. A typed document,
        // including configured postprocessing over empty geometry, always takes its EMM path below.
        empty = new(() => new Binding(this, null, this.compatFactory.CreateIsolatedPreflight([]), [], EmptyFrame()));
    }

    internal SceneAnimationModelAsset PrepareModelAsset(SceneAnimationModelAsset asset, string path, CancellationToken token)
        => EditorClassicModelAssets.RetainToonTextures(asset, path, token,
            toonResources is null ? null : toonResources.LoadCommon,
            toonResources is null ? null : toonResources.LoadDefault);

    internal EditorClassicToonPackage PrepareToons(SceneProjectEdit edit, EditorClassicToonPackage? previous, CancellationToken token)
        => EditorClassicToonPackage.Capture(edit, toonResources, previous, token);

    internal EditorClassicDocumentState CaptureDocument(SceneProjectSession session, IClassicCompatEffectsPreparation effects,
        IClassicCompatAccessoryAssets? accessories = null, CancellationToken token = default)
        => EditorClassicDocumentState.Capture(session, effects, accessories, compatFactory).WithToonResources(session, toonResources, token);

    // Import composition only. The planner, native selection rules and collector are existing
    // completed components; this entry supplies the selected engine's pinned CPU runtime.
    internal IClassicCompatEffectsPreparation PrepareEffects(EmmImportPlan plan, CancellationToken token)
    {
        token.ThrowIfCancellationRequested(); runtime.ValidateFiles();
        var nativePaths = new ClassicCompatNativePaths(runtime.NativeLibraryPath, runtime.D3dxLibraryPath, runtime.CompilerLibraryPath);
        var result = compatFactory.CaptureEffects(plan, nativePaths, cancellationToken: token);
        token.ThrowIfCancellationRequested();
        if (result.Preparation is { } prepared) return prepared;
        var details = result.Diagnostics.Where(value => value.Status != ClassicCompatEffectDependencyStatus.Complete)
            .Select(value => $"[{value.Code}] {value.TopFxOriginAbsolutePath ?? value.CandidateOriginAbsolutePath}\n{value.Message}")
            .Distinct().Take(8);
        var error = new InvalidDataException(EditorLocalization.Text("Mda.Text.Classic.Import.EffectsFailed")
            + Environment.NewLine + string.Join(Environment.NewLine, details));
        error.Data["ClassicEffectDiagnostics"] = result.Diagnostics;
        throw error;
    }

    public IEditorRenderBinding Bind(EditorProjectWorkspace workspace)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(workspace);
        if (!ReferenceEquals(workspace.RenderEngine, this))
            throw new InvalidOperationException("The workspace belongs to another render engine.");
        if (workspace.MaterialBindings.Count != 0)
            throw new NotSupportedException("Modern material mappings are unsupported by the Classic render engine.");
        if (workspace.Session is not { } source) return EmptyBinding;
        var state = workspace.ProjectMetadata as EditorClassicDocumentState ?? throw new NotSupportedException(
            "Classic rendering requires its prepared document metadata and frozen effect assignments.");
        var effects = state.RequireEffects(source);
        if (!EffectsEnabled) effects = effects.WithoutEffects();
        var authored = source.CaptureAuthoredContent();
        var models = authored.Motions.ToDictionary(value => value.ObjectId, value => value.Model);
        var bindings = new List<ClassicCompatObjectBinding>(source.Objects.Count + source.Accessories.Count);
        var sources = new List<(OriginalFrameScene Scene, SceneRenderingStyleBinding Style)>();
        foreach (var item in source.Objects)
        {
            if (!models.TryGetValue(item.Id, out var model))
                throw new NotSupportedException("Every Classic model requires its exact authored model and bone metadata.");
            bindings.Add(new(item.Id, NativeId(item.Id), Path.GetFullPath(item.SourcePath), item.Name,
                model.Bones.Select(bone => bone.Name).ToArray()));
            // Classic consumes original source flags. Model purpose is modern rendering policy.
            var input = item.Source;
            var placed = input.Surface.Snapshot.WithWorld(input.Surface.Snapshot.World * item.World);
            sources.Add((new(new(placed, input.Surface.Materials, input.Surface.Profile), input.Outline,
                    input.OutlineOptions, input.Options, input.Materials, input.Lighting, input.EditorOverlay),
                new(item.Id, source.GetRenderingStyle(item.Id), item.Role, 0, item.Source.Materials.Count, true)));
        }
        foreach (var item in source.Accessories)
        {
            if (state.AccessoryAssets is null
                || !state.AccessoryAssets.AccessoryTextures.TryGetValue(item.ObjectId, out var textures))
                throw new NotSupportedException("Every Classic accessory requires its complete prepared ordinary and sphere texture map.");
            bindings.Add(new(item.ObjectId, NativeId(item.ObjectId),
                Path.GetFullPath(item.Asset.Path), Path.GetFileName(item.Asset.Path), [], IsAccessory: true, AccessoryTextures: textures));
            sources.Add((item.Asset.Source,
                new(item.ObjectId, RenderingPresetReference.BuiltIn(RenderingStyleId.Mmd), ModelRole.Unspecified,
                    0, item.Asset.Source.Materials.Count, true)));
        }

        var passInputs = EditorClassicPassInputs.Capture(source, models);
        Func<OfflineFrame, ClassicCompatPassInputs> resolvePasses = frame => passInputs.Resolve(frame, compatFactory);
        var mediaSources = EditorClassicMediaInputs.Capture(source, out var screenCaptureMode);
        var inputs = compatFactory.CreateEmmPreflight(bindings, effects, resolvePasses, screenCaptureMode);
        foreach (var item in sources) inputs.ValidatePotentialSource(item.Scene, [item.Style], new());
        inputs.ValidateSceneStyles(EmptyFrame().Scene,
            [new(Guid.Empty, source.RenderingStyles.DefaultStyle, ModelRole.Unspecified, 0, 0, false)], new());
        var snapshot = source.CaptureRenderSnapshot(inputs.SceneInputRequests);
        var frame = new PreviewFrame(1, 1, snapshot.SourceFrame, snapshot.Scene, snapshot.Camera, snapshot.Light, snapshot.SelfShadow)
        {
            ResolvedCamera = snapshot.ResolvedCamera, CameraParentTransform = snapshot.CameraParentTransform,
            MorphChannels = snapshot.MorphChannels, RenderingStyles = snapshot.RenderingStyles, SceneInputs = snapshot.SceneInputs,
            ObjectMaterialInputs = snapshot.ObjectMaterialInputs, Accessories = snapshot.Accessories,
            MixedDrawOrder = snapshot.MixedDrawOrder, AccessoryIndexAfterModels = snapshot.AccessoryIndexAfterModels,
            UnpreparedAccessoryIndices = snapshot.UnpreparedAccessoryIndices,
            AccessoryParentBoneWorldMatrices = snapshot.AccessoryParentBoneWorldMatrices
        };
        inputs.ValidateEmmFrame(frame, new(1, 1, new(SurfaceOrder: SurfaceDrawOrder.Original)), Vector4.One);
        return new Binding(this, effects, inputs, sources.ToArray(), frame, resolvePasses, mediaSources, screenCaptureMode);
    }

    private ulong NativeId(Guid id)
    {
        if (!nativeIds.TryGetValue(id, out ulong value))
        {
            if (nextNativeId == 0) throw new InvalidOperationException("Native object identities are exhausted.");
            nativeIds.Add(id, value = nextNativeId++);
        }
        return value;
    }

    private static PreviewFrame EmptyFrame()
    {
        var camera = new PmmCameraPose(new(0, 10, 0), Vector3.Zero, -45, 30, true).CreateCamera();
        return new(1, 1, 0, new(new(SceneSnapshot.CreateEmpty(camera), [])), null, null, null) { ResolvedCamera = camera };
    }

    private sealed class Binding(EditorClassicRenderEngine owner, IClassicCompatEffectsPreparation? effects,
        IClassicCompatPreflight inputs, (OriginalFrameScene Scene, SceneRenderingStyleBinding Style)[] sources,
        PreviewFrame sample, Func<OfflineFrame, ClassicCompatPassInputs>? classicPassInputs = null,
        IReadOnlyList<ClassicCompatMediaSource>? mediaSources = null,
        ClassicCompatScreenCaptureMode? screenCaptureMode = null) : IEditorRenderBinding
    {
        private const ClassicCompatSurfaceIsolation EmptyIsolation = ClassicCompatSurfaceIsolation.NoConfiguredMmeOrEmm;
        public IEditorRenderEngine Engine => owner;
        private ViewRenderRequest Validate(ViewRenderRequest request, Vector4 background)
        {
            var frozen = EditorD3D9SurfaceAdapters.ValidateRequest(inputs, request, background, EmptyIsolation);
            foreach (var item in sources) inputs.ValidatePotentialSource(item.Scene, [item.Style], frozen.EffectiveQuality);
            EditorD3D9SurfaceAdapters.ValidateFrame(inputs, sample with { Width = request.Width, Height = request.Height },
                frozen, background, EmptyIsolation);
            return frozen;
        }
        public ExportRequest PrepareExport(ExportRequest request)
        { ArgumentNullException.ThrowIfNull(request); request.Validate(); _ = Validate(request.Render, Vector4.One); return request; }
        public IEditorViewportRenderer CreatePreview(nint window, ViewRenderRequest request)
        {
            RequireWorker();
            if (window == 0) throw new ArgumentException("A borrowed native HWND is required.", nameof(window));
            var frozen = Validate(request, Vector4.One);
            var renderer = owner.factory.CreatePreviewAsync(owner.runtime, owner.cacheDirectory, effects,
                window, frozen, inputs, Vector4.One, classicPassInputs, mediaSources, screenCaptureMode).ConfigureAwait(false).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("No Classic preview renderer was created.");
            return new EditorD3D9SurfaceAdapters.Preview(renderer, inputs, frozen, EmptyIsolation);
        }
        public IViewRenderer CreateCapture(ViewRenderRequest request, Vector4 background)
        {
            RequireWorker();
            var frozen = Validate(request, background);
            var renderer = owner.factory.CreateCaptureAsync(owner.runtime, owner.cacheDirectory, effects,
                frozen, inputs, background, classicPassInputs, mediaSources, screenCaptureMode).ConfigureAwait(false).GetAwaiter().GetResult()
                ?? throw new InvalidOperationException("No Classic capture renderer was created.");
            return new EditorD3D9SurfaceAdapters.Capture(renderer, inputs, frozen, background, EmptyIsolation);
        }
        private static void RequireWorker()
        {
            if (Dispatcher.UIThread.CheckAccess())
                throw new InvalidOperationException("Create Classic runtime and GPU resources on the editor render/export worker, not the UI thread.");
        }
    }

    private sealed class NativeFactory(IClassicCompatRuntimeFactory? explicitFactory = null) : IEditorClassicRendererFactory
    {
        private IClassicCompatRuntimeFactory Host => explicitFactory ?? EditorClassicCompatHost.LoadFactory();

        public Task<IRealtimeViewRenderer> CreatePreviewAsync(EditorCompatibilityRuntimeSource runtime, string cacheDirectory,
            IClassicCompatEffectsPreparation? effects, nint window, ViewRenderRequest request,
            IClassicCompatPreflight inputs, Vector4 background,
            Func<OfflineFrame, ClassicCompatPassInputs>? classicPassInputs = null,
            IReadOnlyList<ClassicCompatMediaSource>? mediaSources = null,
            ClassicCompatScreenCaptureMode? screenCaptureMode = null)
            => CreateAsync(runtime, cacheDirectory, effects, mediaSources, screenCaptureMode,
                nativePaths => Host.CreatePreviewRendererAsync(
                    nativePaths, window, request, inputs, background, ClassicCompatSurfaceIsolation.NoConfiguredMmeOrEmm,
                    effects, cacheDirectory,
                    mediaSources?.Any(value => value.Track.Enabled) == true ? new FfmpegSceneVideoDecoder(EditorExportService.ResolveBundledMediaTools()) : null,
                    mediaSources, screenCaptureMode, classicPassInputs),
                (renderer, lifetime) => (IRealtimeViewRenderer)new RuntimePreview(renderer, lifetime));

        public Task<IViewRenderer> CreateCaptureAsync(EditorCompatibilityRuntimeSource runtime, string cacheDirectory,
            IClassicCompatEffectsPreparation? effects, ViewRenderRequest request, IClassicCompatPreflight inputs, Vector4 background,
            Func<OfflineFrame, ClassicCompatPassInputs>? classicPassInputs = null,
            IReadOnlyList<ClassicCompatMediaSource>? mediaSources = null,
            ClassicCompatScreenCaptureMode? screenCaptureMode = null)
            => CreateAsync(runtime, cacheDirectory, effects, mediaSources, screenCaptureMode,
                nativePaths => Host.CreateCaptureRendererAsync(
                    nativePaths, request, inputs, background, ClassicCompatSurfaceIsolation.NoConfiguredMmeOrEmm,
                    effects, cacheDirectory,
                    mediaSources?.Any(value => value.Track.Enabled) == true ? new FfmpegSceneVideoDecoder(EditorExportService.ResolveBundledMediaTools()) : null,
                    mediaSources, screenCaptureMode, classicPassInputs),
                (renderer, lifetime) => (IViewRenderer)new RuntimeCapture(renderer, lifetime));

        private static async Task<TResult> CreateAsync<TRenderer, TResult>(EditorCompatibilityRuntimeSource runtime,
            string cacheDirectory, IClassicCompatEffectsPreparation? effects,
            IReadOnlyList<ClassicCompatMediaSource>? mediaSources,
            ClassicCompatScreenCaptureMode? screenCaptureMode,
            Func<ClassicCompatNativePaths, Task<TRenderer>> create,
            Func<TRenderer, EditorCompatibilityRuntimeLifetime, TResult> wrap)
            where TRenderer : IAsyncDisposable
        {
            if (effects is null && (mediaSources is { Count: > 0 } || screenCaptureMode is not null))
                throw new NotSupportedException("Classic backgrounds require their prepared EMM document path.");
            var dependencies = new EditorCompatibilityDependencyLifetime();
            try
            {
                dependencies.Add(runtime.LoadDependencies());
                var nativePaths = new ClassicCompatNativePaths(runtime.NativeLibraryPath, runtime.D3dxLibraryPath, runtime.CompilerLibraryPath);
                var renderer = await create(nativePaths).ConfigureAwait(false);
                return wrap(renderer, new EditorCompatibilityRuntimeLifetime(renderer, dependencies));
            }
            catch (ClassicCompatInitializationCleanupException error)
            {
                var owner = error.FailedCleanupOwner ?? EditorCompatibilityCompletedOwner.Instance;
                throw new EditorCompatibilityInitializationCleanupException(error, owner, dependencies);
            }
            catch (Exception error)
            {
                try { dependencies.Dispose(); }
                catch (Exception cleanup)
                { throw new EditorCompatibilityInitializationCleanupException(new AggregateException(error, cleanup),
                    EditorCompatibilityCompletedOwner.Instance, dependencies); }
                throw;
            }
        }
    }

    private sealed class RuntimePreview(IRealtimeViewRenderer renderer, EditorCompatibilityRuntimeLifetime lifetime) : IRealtimeViewRenderer
    {
        public ViewRendererCapabilities Capabilities => renderer.Capabilities;
        public ValueTask PresentAsync(PreviewFrame frame, CancellationToken cancellationToken = default) => renderer.PresentAsync(frame, cancellationToken);
        public ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default) => renderer.ResizeAsync(width, height, cancellationToken);
        public ValueTask DisposeAsync() => lifetime.DisposeAsync();
    }
    private sealed class RuntimeCapture(IViewRenderer renderer, EditorCompatibilityRuntimeLifetime lifetime) : IViewRenderer
    {
        public ViewRendererCapabilities Capabilities => renderer.Capabilities;
        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default) => renderer.CaptureAsync(frame, cancellationToken);
        public ValueTask DisposeAsync() => lifetime.DisposeAsync();
    }
}

internal interface IEditorClassicRendererFactory
{
    Task<IRealtimeViewRenderer> CreatePreviewAsync(EditorCompatibilityRuntimeSource runtime, string cacheDirectory,
        IClassicCompatEffectsPreparation? effects, nint window, ViewRenderRequest request,
        IClassicCompatPreflight inputs, Vector4 background,
        Func<OfflineFrame, ClassicCompatPassInputs>? classicPassInputs = null,
        IReadOnlyList<ClassicCompatMediaSource>? mediaSources = null,
        ClassicCompatScreenCaptureMode? screenCaptureMode = null);
    Task<IViewRenderer> CreateCaptureAsync(EditorCompatibilityRuntimeSource runtime, string cacheDirectory,
        IClassicCompatEffectsPreparation? effects, ViewRenderRequest request, IClassicCompatPreflight inputs, Vector4 background,
        Func<OfflineFrame, ClassicCompatPassInputs>? classicPassInputs = null,
        IReadOnlyList<ClassicCompatMediaSource>? mediaSources = null,
        ClassicCompatScreenCaptureMode? screenCaptureMode = null);
}
