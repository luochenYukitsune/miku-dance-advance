// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

/// <summary>A native-light transaction changes no authored pose source, so its refresh and Undo/Redo
/// retain unregistered animation input. All ordinary project changes keep their invalidation policy.</summary>
internal sealed class EditorWorkspaceChangedEventArgs(bool preservePoseDrafts, bool preserveRenderBinding = false, bool suppressSelectionEvent = false) : EventArgs
{
    public bool PreservePoseDrafts { get; } = preservePoseDrafts;
    public bool PreserveRenderBinding { get; } = preserveRenderBinding;
    public bool SuppressSelectionEvent { get; } = suppressSelectionEvent;
}

/// <summary>Single UI-thread owner of the editable project. Preview borrows snapshots; export opens
/// a separately owned solver snapshot. Original models and motions are never written.</summary>
public sealed partial class EditorProjectWorkspace : IDisposable
{
    public EditorProjectWorkspace() : this(EditorModernRenderEngine.Instance) { }

    internal EditorProjectWorkspace(IEditorRenderEngine renderEngine)
    {
        ArgumentNullException.ThrowIfNull(renderEngine);
        if (string.IsNullOrWhiteSpace(renderEngine.Id)) throw new ArgumentException("A render engine requires a stable identity.", nameof(renderEngine));
        RenderEngine = renderEngine;
        persistence = EditorProjectPersistence.Require(renderEngine, renderEngine.Persistence);
        history = new WorkspaceHistoryLedger(new HistoryHostAdapter(this));
        pluginCoordinator = new WorkspacePluginTransactionCoordinator(new PluginHostAdapter(this));
        materialReloader = new WorkspaceMaterialReloader(new MaterialReloadHostAdapter(this));
        saveCoordinator = new WorkspaceSaveCoordinator(new SaveHostAdapter(this));
        pluginStorageBackend = CreateStorage();
    }

    internal IEditorRenderEngine RenderEngine { get; }
    private readonly IEditorProjectPersistence persistence;
    private readonly WorkspaceHistoryLedger history;
    private readonly WorkspacePluginTransactionCoordinator pluginCoordinator;
    private readonly WorkspaceMaterialReloader materialReloader;
    private readonly WorkspaceSaveCoordinator saveCoordinator;
    public EditorProjectFormat ProjectFormat => persistence.Format;
    internal IEditorProjectMetadata? ProjectMetadata { get; private set; }
    internal EditorRenderCleanupLedger RenderCleanup { get; } = new();
    private string packageCacheDirectory = CacheDirectory;
    /// <summary>The package extraction owner can be isolated before a document is opened.
    /// Changing it while content is owned would split resource ownership across caches.</summary>
    internal string PackageCacheDirectory
    {
        get => packageCacheDirectory;
        set
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (!Path.IsPathFullyQualified(value)) throw new ArgumentException("A package cache requires an absolute path.", nameof(value));
            RequireNoActivePluginTransaction();
            if (Session is not null || package is not null) throw new InvalidOperationException("The package cache cannot change while a document is open.");
            packageCacheDirectory = Path.GetFullPath(value);
        }
    }
    internal IEditorRenderBinding CaptureRenderBinding()
        => EditorRenderEngineBinding.Require(RenderEngine, RenderEngine.Bind(this));

    private PmaLoadedProject? package;
    // Existing PMAs (including current-format saves) and PMM conversions retain their export defaults.
    // Only the default policy travels with the document. Actual output choices remain local.
    internal bool UsesAutomaticExportAaDefaults => RenderEngine is EditorModernRenderEngine
        && UpgradeSourcePath is null
        && (package is null || (package.OptionalExtensions.TryGetValue(PmaProjectStore.AutomaticExportAaExtensionName, out var value)
            && value.ValueKind == System.Text.Json.JsonValueKind.True));
    internal IReadOnlyList<string> RetainedResourcePaths => package?.ResourcePaths ?? [];
    private readonly HashSet<Guid> portableUnbackedAccessories = [];
    private readonly object dirtySync = new();
    private long editVersion;
    internal long EditVersion { get { lock (dirtySync) return editVersion; } }
    private bool pendingUpgrade;
    internal string? UpgradeSourcePath { get; private set; }
    internal bool NeedsUpgradeCopy { get { lock (dirtySync) return pendingUpgrade; } }
    internal EditorPoseDraftPackage OpenedPoseDrafts { get; private set; } = EditorPoseDraftPackage.Empty;
    internal Func<IReadOnlyList<SceneActorMotion>, EditorPoseDraftPackage>? CapturePoseDrafts { get; set; }
    internal void MarkPoseDraftEdited() { lock (dirtySync) { editVersion++; IsDirty = true; } }
    private CancellationTokenSource? shaderPrewarmCts;
    private Task shaderPrewarmTask = Task.CompletedTask;
    private bool disposed;

    internal bool HasActivePluginTransaction => pluginCoordinator.HasActivePluginTransaction;

    private void RequireNoActivePluginTransaction()
    {
        if (HasActivePluginTransaction)
            throw new InvalidOperationException("Cannot mutate the workspace synchronously while an asynchronous plugin EditAsync transaction is in progress.");
    }
    private readonly HashSet<SceneProjectSession> standaloneSessions = [];
    private readonly Dictionary<Guid, int> importedMotionCodePages = [];
    public SceneProjectSession? Session { get; private set; }
    private Guid documentId = Guid.NewGuid();
    internal Guid DocumentId { get { lock (dirtySync) return documentId; } }
    public string? ProjectPath { get; private set; }
    public bool IsDirty { get; private set; }
    public bool CanUndo => history.CanUndo;
    public bool CanRedo => history.CanRedo;
    internal event Action? NumberHistoryChanged;
    internal bool HasNumberHistory => history.HasNumberHistory;
    public bool GuessMaterialRoles { get; private set; } = true;
    public Dictionary<Guid, D3D12MaterialBindingProfile> MaterialBindings { get; private set; } = [];
    public EditorPreferences Preferences { get; set; } = new();
    public PmaLoadOptions PackageLimits => new()
    {
        MaxPackageBytes = Preferences.PmaPackageMaxBytes,
        MaxExpandedBytes = Preferences.PmaExpandedMaxBytes,
        MaxEntryBytes = Preferences.PmaEntryMaxBytes
    };
    public IReadOnlyList<SceneActorMotion> Motions => Session?.CaptureAuthoredContent().Motions ?? [];
    internal EditorPluginService? PluginService { get; private set; }
    internal D3D12ViewStyleCatalog StyleCatalog => PluginService?.CurrentStyleCatalog ?? D3D12ViewStyleCatalog.Empty;
    internal D3D12ViewPostProcessCatalog PostProcessCatalog => PluginService?.CurrentPostProcessCatalog ?? D3D12ViewPostProcessCatalog.Empty;
    internal D3D12ViewSkyCatalog SkyCatalog => PluginService?.CurrentSkyCatalog ?? D3D12ViewSkyCatalog.Empty;
    private long pluginRenderRevision;
    internal long PluginRenderRevision => pluginRenderRevision;
    public Dictionary<string, StyleMaterialBindingData> StyleGlobalParameters { get; } = new(StringComparer.Ordinal);

    internal PostProcessEntrySnapshot[] CapturePostProcessEntrySnapshots()
    {
        var pluginSvc = PluginService;
        if (postProcessStack.Count == 0)
            return [];
        var result = new PostProcessEntrySnapshot[postProcessStack.Count];
        for (int i = 0; i < postProcessStack.Count; i++)
        {
            var entry = postProcessStack[i];
            bool missing = !string.IsNullOrWhiteSpace(entry.EffectId)
                && (pluginSvc is null || !pluginSvc.HasPostProcessEffect(entry.EffectId));
            result[i] = new PostProcessEntrySnapshot(
                entry.EffectId,
                entry.Enabled,
                entry.Parameters is null ? null : D3D12ViewRendererHost.DetachBindingData(entry.Parameters),
                missing);
        }
        return result;
    }

    internal SkyEnvironmentStateSnapshot CaptureSkyEnvironmentSnapshot()
    {
        var pluginSvc = PluginService;
        var sky = skyEnvironment;
        bool missing = sky.Enabled && !string.IsNullOrWhiteSpace(sky.EnvironmentId)
            && (pluginSvc is null || !pluginSvc.HasSkyEnvironment(sky.EnvironmentId));
        return new SkyEnvironmentStateSnapshot(
            sky.Enabled,
            sky.EnvironmentId,
            sky.Parameters is null ? null : D3D12ViewRendererHost.DetachBindingData(sky.Parameters),
            missing);
    }

    internal EditorModernPluginRenderState CapturePluginRenderState()
        => new(
            pluginRenderRevision,
            SnapshotStyleGlobals(),
            PostProcessCatalog,
            CapturePostProcessEntrySnapshots(),
            SkyCatalog,
            CaptureSkyEnvironmentSnapshot());

    public void SetStyleGlobalParameters(string styleId, StyleMaterialBindingData? parameters, string? undoDescription = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RequireNoActivePluginTransaction();
        if (ProjectFormat != EditorProjectFormat.Modern)
            throw new NotSupportedException("Style global parameters are only supported in Modern engine projects.");
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        var before = SnapshotStyleGlobals();
        if (parameters is null)
            StyleGlobalParameters.Remove(styleId);
        else
            StyleGlobalParameters[styleId] = D3D12ViewRendererHost.DetachBindingData(parameters);
        var after = SnapshotStyleGlobals();
        pluginRenderRevision++;
        history.Record(RenderPluginStep.ForStyleGlobals(before, after, Session is not null, undoDescription));
        MarkChanged(preservePoseDrafts: true, preserveRenderBinding: true);
        PluginService?.EventBus.Publish(new MaterialChangedEvent(
            DateTimeOffset.UtcNow,
            DocumentId,
            Guid.Empty,
            null,
            styleId));
    }

    public void SetPostProcessStack(IReadOnlyList<PostProcessEntryConfig> entries, string? undoDescription = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RequireNoActivePluginTransaction();
        if (ProjectFormat != EditorProjectFormat.Modern)
            throw new NotSupportedException("Post-process stack is only supported in Modern engine projects.");
        ArgumentNullException.ThrowIfNull(entries);
        var before = postProcessStack.Select(WorkspaceSnapshotBuilder.DetachPostProcessEntry).ToArray();
        RestorePostProcessStack(entries);
        var after = postProcessStack.Select(WorkspaceSnapshotBuilder.DetachPostProcessEntry).ToArray();
        pluginRenderRevision++;
        history.Record(RenderPluginStep.ForPostProcessStack(before, after, Session is not null, undoDescription));
        MarkChanged(preservePoseDrafts: true, preserveRenderBinding: true);
        PluginService?.EventBus.Publish(new MaterialChangedEvent(
            DateTimeOffset.UtcNow,
            DocumentId,
            Guid.Empty,
            null,
            null));
    }

    public void SetSkyEnvironment(SkyEnvironmentConfig config, string? undoDescription = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RequireNoActivePluginTransaction();
        ArgumentNullException.ThrowIfNull(config);
        if (ProjectFormat != EditorProjectFormat.Modern
            && (config.Enabled || !string.IsNullOrWhiteSpace(config.EnvironmentId) || config.Parameters is not null))
            throw new NotSupportedException("Sky environment is only supported in Modern engine projects.");
        var before = WorkspaceSnapshotBuilder.DetachSkyEnvironment(skyEnvironment);
        skyEnvironment = WorkspaceSnapshotBuilder.DetachSkyEnvironment(config);
        var after = WorkspaceSnapshotBuilder.DetachSkyEnvironment(skyEnvironment);
        pluginRenderRevision++;
        history.Record(RenderPluginStep.ForSkyEnvironment(before, after, Session is not null, undoDescription));
        MarkChanged(preservePoseDrafts: true, preserveRenderBinding: true);
        PluginService?.EventBus.Publish(new LightingChangedEvent(
            DateTimeOffset.UtcNow,
            DocumentId,
            null,
            null));
    }
    internal void AttachPluginService(EditorPluginService? service)
    {
        if (ReferenceEquals(PluginService, service)) return;
        PluginService?.DetachWorkspace(this);
        PluginService = service;
        service?.AttachWorkspace(this);
        InvalidateWorkspaceSnapshot();
    }
    public event EventHandler? Changed;
    public static IProjectPhysicsBackendProvider CreatePhysicsProvider() => ProjectPhysicsRuntime.CreateProjectProvider();
    internal Func<IProjectPhysicsBackendProvider> PhysicsProviderFactory { get; set; } = CreatePhysicsProvider;

    public static SceneAnimationModelAsset LoadModelAsset(string path, CancellationToken token = default)
        => LoadModelAssetWithLimits(path, 10 * EditorPreferences.Gibibyte, token);

    public static SceneAnimationModelAsset LoadModelAssetWithLimits(string path, long maxBytes, CancellationToken token = default)
        => CreateModelAsset(ReadModel(path, maxBytes, token), path, token);

    internal static PmxModel ReadModel(string path, long maxBytes, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (maxBytes < 1) throw new ArgumentOutOfRangeException(nameof(maxBytes), EditorLocalization.Text("模型输入容量上限必须大于 0。"));
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        if (input.Length > maxBytes) throw new InvalidDataException(EditorLocalization.Text("模型文件超过配置的输入容量上限。"));
        var model = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".pmx" => PmxReader.Read(input, new PmxReadOptions { MaxInputBytes = maxBytes }),
            // The existing bridge retains PMD display groups, animation and physics semantics.
            // Its reader still enforces the separate 512 MiB PMD parsing limit.
            ".pmd" => PmdPmxAdapter.Convert(PmdReader.Read(input), Path.GetDirectoryName(Path.GetFullPath(path))),
            _ => throw new NotSupportedException(EditorLocalization.Text("模型载入支持 PMX 或 PMD 文件。"))
        };
        return model;
    }

    /// <summary>Builds a render source for the exact model already prepared by the PMM/core reader.
    /// The source path is used only to resolve read-only model-local textures.</summary>
    /// <remarks>Referenced images decode in parallel, then the adapter consumes them in its own order, so
    /// diagnostics, failures and pixels match sequential loading. An open operation's scope shares decodes.</remarks>
    public static SceneAnimationModelAsset CreateModelAsset(PmxModel model, string path, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        token.ThrowIfCancellationRequested();
        string root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var scope = EditorAssetPrefetch.Current?.Textures;
        var textures = scope ?? new SceneTextureCache();
        try
        {
            EditorAssetPrefetch.PrefetchTextures(textures, model, root, token);
            return CreateModelAsset(model, path, relative => EditorAssetPrefetch.LoadTexture(textures, root, relative, token), token);
        }
        finally { if (scope is null) textures.Dispose(); }
    }

    internal static SceneAnimationModelAsset CreateModelAsset(PmxModel model, string path,
        Func<string, SceneTexture?> loadTexture, CancellationToken token = default,
        bool retainToonTextures = false, Func<int, SceneTexture?>? loadCommonToon = null,
        Func<SceneTexture?>? loadDefaultToon = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        token.ThrowIfCancellationRequested();
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model, loadTexture, loadCommonToon,
            retainToonTextures, loadDefaultToon);
        var camera = new PmmCameraPose(new(0, 10, 0), Vector3.Zero, -45, 30, true).CreateCamera();
        var frame = new OriginalFrameScene(surface, outline,
            new(Vector4.One, Matrix4x4.Identity, camera.Eye, 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));
        token.ThrowIfCancellationRequested();
        return new(model, frame);
    }

    /// <summary>Adds bare model geometry with a purpose, without applying an import lighting preset.</summary>
    public Guid AddModel(string path, SceneAnimationModelAsset asset, ModelRole role)
        => AddModel(path, asset, new EditorModelImportOptions(new ModelPurpose(role), AddCharacterFillLight: false));

    /// <summary>Commits one new model, its purpose and optional local starter light as one Undo step.</summary>
    public Guid AddModel(string path, SceneAnimationModelAsset asset, EditorModelImportOptions options, Vector3? workingFocus = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RequireNoActivePluginTransaction();
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Purpose);
        var role = options.Purpose.Role;
        if (role is not (ModelRole.Character or ModelRole.Environment or ModelRole.Prop))
            throw new ArgumentException(EditorLocalization.Text("请明确选择角色、场景或道具。"), nameof(role));
        if ((role != ModelRole.Environment && options.Purpose.EnvironmentIndoor.HasValue)
            || (options.AddIndoorBasicLight && options.Purpose is not { Role: ModelRole.Environment, EnvironmentIndoor: true }))
            throw new ArgumentException(EditorLocalization.Text("Mda.Text.Context.Room.InvalidImportOptions"), nameof(options));
        if (options.AddIndoorBasicLight && (Session?.Lighting.Lights.Count ?? 0) >= SceneLightingSnapshot.MaxLights)
            throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Context.Room.LightsChanged"));
        string full = Path.GetFullPath(path);
        if (RenderEngine is EditorClassicRenderEngine classic)
            asset = classic.PrepareModelAsset(asset, full, CancellationToken.None);
        Guid id = Guid.Empty;
        Guid? characterFillId = null;
        void Add(SceneCompositionEditor composition, SceneLightingEditor lighting, IList<SceneActorMotion> motions)
        {
            var item = composition.Add(string.IsNullOrWhiteSpace(asset.Model.Name) ? Path.GetFileNameWithoutExtension(full) : asset.Model.Name,
                full, role, asset.Source, nameFollowsSource: true);
            id = item.Id;
            lighting.SetModelRole(item.Key, role, options.Purpose.EnvironmentIndoor, options.Purpose.PhysicalStage);
            if (role == ModelRole.Character && options.AddCharacterFillLight && RenderEngine is EditorModernRenderEngine)
                characterFillId = EditorLightPlacement.AddImportedCharacterFill(lighting, item);
            else if (options.AddIndoorBasicLight)
                lighting.Add(EditorIndoorImportLighting.Create(asset, workingFocus, lighting.Lights));
            else if (options.Purpose.PhysicalStage && RenderEngine is EditorModernRenderEngine)
            {
                var lights = EditorIndoorImportLighting.CreatePhysicalStageLights(asset.Source, id, workingFocus,
                    lighting.Snapshot, options.PhysicalStageLightCount, options.PhysicalStageLightIntensity);
                Guid? groupId = null;
                if (lights.Count > 1)
                {
                    groupId = Guid.NewGuid();
                    string label = EditorLocalization.Text("Mda.Text.Context.Room.PhysicalStageLightName");
                    lighting.AddGroup(new SceneLightGroup(groupId.Value, $"{item.Name} · {label}"));
                }
                foreach (var light in lights) lighting.Add(light with { GroupId = groupId });
            }
            var motion = new VmdMotion { ModelName = asset.Model.Name };
            var captured = CaptureMotion(motion, "motion.vmd", new());
            motions.Add(new(id, asset.Model, captured?.Motion ?? motion, Asset: captured));
        }
        if (Session is null)
        {
            var composition = new SceneCompositionEditor();
            var lighting = new SceneLightingEditor();
            var motions = new List<SceneActorMotion>();
            Add(composition, lighting, motions);
            var sceneMotion = SceneMotionAsset.FromMotion(new VmdMotion
            {
                CameraKeyframes = [new() { Frame = 0, Interest = new(0, 10, 0), Distance = -45, ViewAngle = 30 }]
            }, "scene.vmd");
            var candidate = new SceneProjectSession(composition, lighting, motions, PhysicsProviderFactory(),
                new ProjectSettings { BackgroundRed = 1, BackgroundGreen = 1, BackgroundBlue = 1 }, sceneMotion: sceneMotion);
            if (ReferenceEquals(RenderEngine, EditorModernRenderEngine.Instance))
                candidate.DeferVertexSkinningToRenderer = true;
            IEditorProjectMetadata? metadata;
            try { metadata = PrepareInitialModelMetadata(candidate); }
            catch (Exception error) { EditorDisposalCleanup.DisposeAfterFailure(candidate, error, "EditorAddModelCleanupError"); throw; }
            var beforeMetadata = ProjectMetadata;
            Session = candidate; ProjectMetadata = metadata;
            standaloneSessions.Add(Session);
            history.Record(new EmptySceneTransitionStep(null, Session, [], SnapshotMappings(), beforeMetadata, metadata));
            MarkChanged();
        }
        else
        {
            Edit(
                edit => Add(edit.Composition, edit.Lighting, edit.Motions),
                commitMappings: !GuessMaterialRoles && role == ModelRole.Character && RenderEngine is EditorModernRenderEngine
                    ? () =>
                    {
                        string addedName = string.IsNullOrWhiteSpace(asset.Model.Name) ? Path.GetFileNameWithoutExtension(full) : asset.Model.Name;
                        var nextMappings = D3D12MaterialBindingProfile.ApplyGuessMaterialRoles(
                            [new D3D12MaterialBindingRoleTarget(id, addedName, true, asset.Source)],
                            MaterialBindings,
                            enabled: false);
                        RestoreMappings(nextMappings);
                    }
                    : null);
        }
        PluginService?.EventBus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, DocumentId, "add-model", id));
        if (characterFillId is Guid lightId)
            PluginService?.EventBus.Publish(new LightingChangedEvent(DateTimeOffset.UtcNow, DocumentId, lightId));
        return id;
    }

    public void Edit(Action<SceneProjectEdit> edit) => Edit(edit, null);

    public void SetPhysicsBackend(ProjectPhysicsBackend backend)
    {
        RequireNoActivePluginTransaction();
        if (Session?.Settings.Physics.Backend == backend) return;
        Edit(edit => edit.Settings = edit.Settings with { Physics = edit.Settings.Physics with { Backend = backend } },
            null, preservePoseDrafts: true);
    }

    /// <summary>Edits only additional lights. Pending bone, morph, camera and main-light poses are
    /// independent of these properties and remain unregistered through this transaction and its history.</summary>
    public void EditLighting(EditorLightingDraft draft)
    {
        RequireNoActivePluginTransaction();
        ArgumentNullException.ThrowIfNull(draft);
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        if (session.Lighting.Lights.SequenceEqual(draft.Snapshot.Lights)
            && session.Lighting.Groups.SequenceEqual(draft.Snapshot.Groups)
            && session.Lighting.Settings == draft.Snapshot.Settings) return;
        // Modern bindings contain materials/styles/roles, never the per-frame additional lights.
        // Other engines retain their existing binding invalidation contract.
        Edit(edit => draft.ApplyTo(edit.Lighting), null, preservePoseDrafts: true,
            preserveRenderBinding: ReferenceEquals(RenderEngine, EditorModernRenderEngine.Instance));
        PluginService?.EventBus.Publish(new LightingChangedEvent(DateTimeOffset.UtcNow, DocumentId, draft.SelectedLightId));
    }

    public int RegeneratePhysicalStageLights(Vector3? workingFocus = null)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        var stageObjects = session.Objects.Where(obj => session.GetModelPurpose(obj.Id).PhysicalStage).ToArray();
        if (stageObjects.Length == 0) return 0;

        int createdCount = 0;
        bool changed = false;
        Edit(edit =>
        {
            foreach (var obj in stageObjects)
            {
                var cleaned = EditorIndoorImportLighting.RemoveAutoPhysicalStageLights(edit.Lighting.Snapshot, obj.Id);
                if (!ReferenceEquals(cleaned, edit.Lighting.Snapshot))
                {
                    edit.Lighting.ReplaceSnapshot(cleaned);
                    changed = true;
                }
            }
            foreach (var obj in stageObjects)
            {
                var lights = EditorIndoorImportLighting.CreatePhysicalStageLights(
                    obj.Source, obj.Id, workingFocus, edit.Lighting.Snapshot,
                    requestedCount: null, EditorIndoorImportLighting.DefaultPhysicalStageIntensity, forceRegenerate: true);
                if (lights.Count == 0) continue;
                Guid? groupId = null;
                if (lights.Count > 1)
                {
                    groupId = Guid.NewGuid();
                    string label = EditorLocalization.Text("Mda.Text.Context.Room.PhysicalStageLightName");
                    edit.Lighting.AddGroup(new SceneLightGroup(groupId.Value, $"{obj.Name} · {label}"));
                }
                foreach (var light in lights)
                    edit.Lighting.Add(light with { GroupId = groupId });
                createdCount += lights.Count;
                changed = true;
            }
        }, null, preservePoseDrafts: true, preserveRenderBinding: ReferenceEquals(RenderEngine, EditorModernRenderEngine.Instance));
        if (changed)
            PluginService?.EventBus.Publish(new LightingChangedEvent(DateTimeOffset.UtcNow, DocumentId, null));
        return createdCount;
    }

    private void Edit(Action<SceneProjectEdit> edit, Action? commitMappings, IReadOnlyList<(Guid ObjectId, int BoneIndex)>? preserveWorld = null,
        bool preservePoseDrafts = false, bool preserveRenderBinding = false, Action<bool>? poseDraftHistory = null,
        Action<bool>? postRefreshDraftHistory = null, bool inPlaceCharacterEdit = false)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        var before = SnapshotMappings();
        var beforeMetadata = ProjectMetadata;
        var preparedMetadata = beforeMetadata;
        void Prepare(SceneProjectEdit candidate)
        {
            edit(candidate);
            preparedMetadata = inPlaceCharacterEdit && beforeMetadata is EditorClassicDocumentState classic
                ? classic.WithEditedCharacter(candidate)
                : PrepareObjectEditMetadata(candidate);
        }
        if (preserveWorld is { Count: > 0 }) session.EditWithWorldPreservation(Prepare, preserveWorld);
        else session.Edit(Prepare);
        commitMappings?.Invoke();
        ProjectMetadata = preparedMetadata;
        history.Record(new SessionStep(session, before, SnapshotMappings(), beforeMetadata, preparedMetadata,
            preservePoseDrafts, preserveRenderBinding, beforeMarkChanged: poseDraftHistory, afterMarkChanged: postRefreshDraftHistory));
        MarkChanged(preservePoseDrafts, preserveRenderBinding);
    }

    public void ApplyRigSettings(EditorRigSettingsDraft draft)
    {
        RequireNoActivePluginTransaction();
        if (draft.OutsideParents.Count == 0 && draft.Motion is null) return;
        var actor = Motions.Single(item => item.ObjectId == draft.ObjectId);
        var captured = draft.Motion is null ? null : CaptureActorMotion(actor, draft.Motion);
        Edit(edit =>
        {
            foreach (var change in draft.OutsideParents)
            {
                edit.OutsideParents.RemoveAll(binding => binding.ObjectId == draft.ObjectId && binding.BoneIndex == change.BoneIndex);
                if (change.Binding is { } binding) edit.OutsideParents.Add(binding);
            }
            if (captured is not null)
            {
                int index = edit.Motions.FindIndex(item => item.ObjectId == draft.ObjectId);
                edit.Motions[index] = edit.Motions[index] with
                {
                    Motion = captured.Motion,
                    Asset = captured.Asset,
                    BindingMetadata = captured.BindingMetadata
                };
            }
        }, null, draft.OutsideParents.Where(change => change.Binding is not null && change.KeepWorld)
            .Select(change => (draft.ObjectId, change.BoneIndex)).ToArray());
    }

    public void ApplyModelProperties(EditorModelPropertiesDraft draft)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        var item = session.Objects.Single(obj => obj.Id == draft.ObjectId);
        var actor = Motions.Single(value => value.ObjectId == draft.ObjectId);
        var previousPurpose = session.GetModelPurpose(item.Id);
        bool physicalStage;
        bool? environmentIndoor;
        if (draft.Role != ModelRole.Environment)
        {
            physicalStage = false;
            environmentIndoor = null;
        }
        else if (draft.PhysicalStage is { } explicitPhysicalStage)
        {
            physicalStage = explicitPhysicalStage;
            environmentIndoor = physicalStage
                ? null
                : draft.EnvironmentIndoor ?? (previousPurpose.PhysicalStage ? null : previousPurpose.EnvironmentIndoor);
        }
        else
        {
            // Ordinary property edits preserve the imported stage. An explicit legacy lighting choice replaces it.
            physicalStage = previousPurpose.PhysicalStage && draft.EnvironmentIndoor is null;
            environmentIndoor = !physicalStage ? draft.EnvironmentIndoor ?? previousPurpose.EnvironmentIndoor : null;
        }
        var oldStyle = session.RenderingStyles.ModelOverrides.TryGetValue(item.Id, out var style) ? style : (RenderingPresetReference?)null;
        MaterialBindings.TryGetValue(item.Id, out var oldProfile);
        if (item.Name == draft.Name && item.Role == draft.Role && item.Position == draft.Position && item.Rotation == draft.Rotation && item.Scale == draft.Scale
            && actor.IkEnabled == draft.IkEnabled && actor.MorphsEnabled == draft.MorphsEnabled && actor.PhysicsEnabled == draft.PhysicsEnabled
            && oldStyle == draft.StyleOverride && Equals(oldProfile, draft.MaterialProfile)
            && previousPurpose.EnvironmentIndoor == environmentIndoor && previousPurpose.PhysicalStage == physicalStage) return;
        if (draft.MaterialProfile is { } profile)
        {
            if (profile.OutlineWidths.Count != 0 && !EditorRenderEngineOptions.UsesModernQualityPreferences(RenderEngine))
                throw new NotSupportedException(EditorLocalization.Text("Mda.Text.OutlineScale.ModernOnly"));
            var selected = StyleCatalog.FindPreset((draft.StyleOverride ?? session.RenderingStyles.DefaultStyle).StableId);
            if (!selected.IsAvailable || selected.Definition is null) throw new NotSupportedException(selected.Diagnostic);
            _ = D3D12MaterialBindingProfileResolver.Resolve(profile, item.Source, item.Id, selected.Definition.PipelineId, StyleCatalog);
        }
        Edit(edit =>
        {
            edit.Composition.SetObjectMetadata(item.Id, draft.Name, draft.Role);
            edit.Composition.SetTransform(item.Id, draft.Position, draft.Rotation, draft.Scale);
            edit.Lighting.SetModelRole(item.Key, draft.Role, environmentIndoor, physicalStage);
            edit.SetModelRenderingStyle(item.Id, draft.StyleOverride);
            int index = edit.Motions.FindIndex(value => value.ObjectId == item.Id);
            edit.Motions[index] = edit.Motions[index] with { IkEnabled = draft.IkEnabled, MorphsEnabled = draft.MorphsEnabled, PhysicsEnabled = draft.PhysicsEnabled };
        }, () => { if (draft.MaterialProfile is { } mapping) MaterialBindings[item.Id] = mapping; else MaterialBindings.Remove(item.Id); });
        if (oldStyle != draft.StyleOverride)
            StartShaderPrewarm();
    }

    /// <summary>Global default style is reference-only project metadata. The candidate is validated against
    /// every inheriting model's explicit material mapping before one workspace Undo step; a failed candidate
    /// leaves the selection, mappings, dirty flag and redo history untouched.</summary>
    public bool SetDefaultRenderingStyle(RenderingPresetReference style)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        if (!session.HasSupportedRenderingStyles)
            throw new NotSupportedException(string.Join(" ", session.RenderingStyleDiagnostics));
        var previous = session.RenderingStyles.DefaultStyle;
        if (previous == style) return false;
        ValidateStyleForModels(style, session.Objects.Where(item => !session.RenderingStyles.ModelOverrides.ContainsKey(item.Id)));
        CommitStyleChange(session, () => session.SetDefaultRenderingStyle(style));
        PluginService?.EventBus.Publish(new MaterialChangedEvent(DateTimeOffset.UtcNow, DocumentId, Guid.Empty, StyleId: style.StableId));
        return true;
    }

    internal bool InheritModelStyle(Guid objectId) => SetModelStyle(objectId, null);

    internal bool SetModelStyle(Guid objectId, RenderingPresetReference? style)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        if (!session.HasSupportedRenderingStyles)
            throw new NotSupportedException(string.Join(" ", session.RenderingStyleDiagnostics));
        var model = session.Objects.Single(item => item.Id == objectId);
        RenderingPresetReference? previous = session.RenderingStyles.ModelOverrides.TryGetValue(objectId, out var existing) ? existing : null;
        if (previous == style) return false;
        ValidateStyleForModels(style ?? session.RenderingStyles.DefaultStyle, [model]);
        CommitStyleChange(session, () => session.SetModelRenderingStyle(objectId, style));
        PluginService?.EventBus.Publish(new MaterialChangedEvent(DateTimeOffset.UtcNow, DocumentId, objectId, StyleId: style?.StableId));
        return true;
    }

    private void ValidateStyleForModels(RenderingPresetReference style, IEnumerable<EditableSceneObject> models)
    {
        var selected = StyleCatalog.FindPreset(style.StableId);
        if (!selected.IsAvailable || selected.Definition is null)
            throw new NotSupportedException(EditorLocalization.Format("画风预设“{0}”不可用。{1}", style.StableId, selected.Diagnostic));
        var styleCatalog = StyleCatalog;
        foreach (var item in models)
        {
            if (!MaterialBindings.TryGetValue(item.Id, out var profile)) continue;
            try { _ = D3D12MaterialBindingProfileResolver.Resolve(profile, item.Source, item.Id, selected.Definition.PipelineId, styleCatalog); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException or InvalidDataException)
            { throw new InvalidOperationException(EditorLocalization.Format("Mda.Text.Context.Inspector.Style.MappingConflict", item.Name, error.Message), error); }
        }
    }

    private void CommitStyleChange(SceneProjectSession session, Action apply)
    {
        var mappings = SnapshotMappings();
        apply();
        history.Record(new SessionStep(session, mappings, mappings, ProjectMetadata, ProjectMetadata,
            preservePoseDrafts: true));
        StartShaderPrewarm();
        MarkChanged(preservePoseDrafts: true);
    }

    /// <summary>Updates automatic name-based material role guessing for character models as one undoable workspace edit.</summary>
    public bool SetGuessMaterialRoles(bool enabled)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        if (GuessMaterialRoles == enabled) return false;
        var before = SnapshotMappings();
        bool beforeGuess = GuessMaterialRoles;

        var targets = session.Objects.Select(static item => new D3D12MaterialBindingRoleTarget(
            item.Id,
            item.Name,
            item.Role == ModelRole.Character,
            item.Source));
        var nextMappings = D3D12MaterialBindingProfile.ApplyGuessMaterialRoles(targets, MaterialBindings, enabled);

        RestoreMappings(nextMappings);
        GuessMaterialRoles = enabled;
        history.Record(new WorkspaceStateStep(session, before, SnapshotMappings(), ProjectMetadata, ProjectMetadata,
            preservePoseDrafts: true, guessMaterialRolesChange: (beforeGuess, enabled)));
        MarkChanged(preservePoseDrafts: true, preserveRenderBinding: false);
        return true;
    }

    /// <summary>Applies a validated style-replacement plan to the active session as one undoable edit.</summary>
    public void ApplyRenderingStyleReplacements(ViewRenderingStyleReplacementPlan plan, CancellationToken cancellationToken = default)
    {
        RequireNoActivePluginTransaction();
        ArgumentNullException.ThrowIfNull(plan);
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        if (!session.HasSupportedRenderingStyles)
            throw new NotSupportedException(string.Join(" ", session.RenderingStyleDiagnostics));
        cancellationToken.ThrowIfCancellationRequested();
        if (plan.Replacements.Count == 0)
        {
            plan.Confirm(session, cancellationToken);
            return;
        }
        var styles = session.RenderingStyles;
        var affected = session.Objects.ToLookup(item => styles.ModelOverrides.GetValueOrDefault(item.Id, styles.DefaultStyle).StableId,
            StringComparer.Ordinal);
        foreach (var (source, target) in plan.Replacements)
            ValidateStyleForModels(new(target), affected[source]);
        CommitStyleChange(session, () => plan.Confirm(session, cancellationToken));
    }

    public void RemoveModel(Guid id)
    {
        RequireNoActivePluginTransaction();
        var session = Session ?? throw new InvalidOperationException(EditorLocalization.Text("请先载入模型。"));
        if (!session.Objects.Any(item => item.Id == id)) throw new ArgumentException(EditorLocalization.Text("选中的模型已不存在。"));
        var removedFillId = SceneLightingEditor.FindImportedCharacterFill(session.Lighting, id);
        void PublishRemoval()
        {
            var now = DateTimeOffset.UtcNow;
            PluginService?.EventBus.Publish(new SceneChangedEvent(now, DocumentId, "remove-model", id));
            if (removedFillId.HasValue)
                PluginService?.EventBus.Publish(new LightingChangedEvent(now, DocumentId, removedFillId));
        }

        if (session.Objects.Count > 1)
        {
            Edit(edit => edit.RemoveObject(id), () => MaterialBindings.Remove(id));
            PublishRemoval();
            return;
        }
        var before = SnapshotMappings();
        var beforeMetadata = ProjectMetadata;
        bool beforeGuess = GuessMaterialRoles;
        var beforeHeadlessDrafts = pluginCoordinator.CaptureHeadlessSceneDrafts();
        // Project-level StyleGlobalParameters, postProcessStack, and skyEnvironment intentionally persist across
        // empty-scene transitions (matching EditAsync RemoveAllModels); only CloseContent() resets them.
        Session = null; MaterialBindings.Clear(); ProjectMetadata = null; GuessMaterialRoles = true;
        pluginCoordinator.ClearHeadlessSceneDrafts();
        history.Record(new EmptySceneTransitionStep(session, null, before, [], beforeMetadata, null,
            guessMaterialRolesChange: (beforeGuess, true),
            afterMarkChanged: undoing =>
            {
                if (undoing)
                    pluginCoordinator.RestoreHeadlessSceneDrafts(beforeHeadlessDrafts);
                else
                    pluginCoordinator.ClearHeadlessSceneDrafts();
            }));
        MarkChanged();
        PublishRemoval();
    }

    public void Save(string path, CancellationToken token = default) => Save(path, false, token);

    /// <summary>Manual save. <paramref name="leaveMissingModelDependenciesEmpty"/> is the user's explicit
    /// "save anyway" after a <see cref="MissingModelDependencyException"/>: such textures become empty slots.
    /// Autosave and recovery copies never pass it.</summary>
    public void Save(string path, bool leaveMissingModelDependenciesEmpty, CancellationToken token = default)
        => saveCoordinator.Save(path, token, leaveMissingModelDependenciesEmpty);

    internal void SaveCaptured(string path, PmaSaveSnapshot snapshot, CancellationToken token, bool release = false)
        => saveCoordinator.SaveCaptured(path, snapshot, token, release);

    internal EditorProjectFormat ConversionFormat => saveCoordinator.ConversionFormat;

    /// <summary>Export the active document, including unsaved edits and the engine's portable resources,
    /// while the editor continues to own its original document and save destination.</summary>
    internal Task<PmaConversionReport> ExportConvertedCopyAsync(string path, CancellationToken token,
        Func<CancellationToken, IReadOnlyList<EditorClassicToonResources.Resource>>? chooseClassicToons = null)
        => saveCoordinator.ExportConvertedCopyAsync(path, token, chooseClassicToons);

    public void SaveSnapshot(string path, CancellationToken token = default)
        => saveCoordinator.SaveSnapshot(path, token);

    /// <summary>Capture on the document owner thread; only the detached package is written in the background.</summary>
    internal PmaSaveSnapshot CaptureRecoverySnapshot(CancellationToken token = default, bool allowUnconfirmedMotionHeaders = false)
        => saveCoordinator.CaptureRecoverySnapshot(token, allowUnconfirmedMotionHeaders);

    internal PmaSaveSnapshot CaptureManualSaveSnapshot(bool leaveMissingModelDependenciesEmpty, CancellationToken token = default)
        => saveCoordinator.CaptureManualSaveSnapshot(leaveMissingModelDependenciesEmpty, token);

    internal EditorRecoverySessionState ProjectRecoveryState(EditorRecoverySessionState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return persistence.ProjectRecoveryState(state) with { PendingUpgrade = NeedsUpgradeCopy };
    }

    private void RequirePendingUpgradeLocked(WorkspaceSnapshotOrigin origin)
    {
        if (origin.DocumentId != documentId || !pendingUpgrade)
            throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Project.StaleUpgrade"));
    }

    private void AdoptDestinationLocked(string destination, WorkspaceSnapshotOrigin origin)
    {
        ProjectPath = destination;
        IsDirty = editVersion != origin.EditVersion;
        pendingUpgrade = false;
    }

    private void NotifySaved(Guid savedDocId, string destination)
    {
        InvalidateWorkspaceSnapshot();
        Changed?.Invoke(this, EventArgs.Empty);
        PluginService?.EventBus.Publish(new ProjectSavedEvent(
            DateTimeOffset.UtcNow,
            savedDocId,
            destination,
            ProjectFormat == EditorProjectFormat.Modern ? "Modern" : "Classic"));
    }

    private sealed class SaveHostAdapter(EditorProjectWorkspace workspace) : IWorkspaceSaveHost
    {
        public EditorProjectFormat ProjectFormat => workspace.ProjectFormat;
        public SceneProjectSession? Session => workspace.Session;
        public IReadOnlyList<SceneActorMotion> Motions => workspace.Motions;
        public PmaLoadOptions PackageLimits => workspace.PackageLimits;
        public string PackageCacheDirectory => workspace.PackageCacheDirectory;
        public string? UpgradeSourcePath => workspace.UpgradeSourcePath;
        public bool NeedsUpgradeCopy => workspace.NeedsUpgradeCopy;
        public bool AllowReplacingUpgradeCopy => workspace.ProjectPath is not null && workspace.package?.UpgradeSource is not null;
        public bool HasPackagePoseDraftExtension => workspace.package?.OptionalExtensions.ContainsKey(EditorPoseDraftPackage.Extension) == true;

        public void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(workspace.disposed, workspace);

        public void RequireNoActivePluginTransaction() => workspace.RequireNoActivePluginTransaction();

        public WorkspaceSnapshotOrigin CaptureSnapshotOriginUnderDirtyLock()
        {
            lock (workspace.dirtySync)
                return new(workspace.documentId, workspace.editVersion, workspace.pendingUpgrade);
        }

        public PmaUpgradeSource? ReadPendingUpgradeSourceUnderDirtyLock(WorkspaceSnapshotOrigin origin)
        {
            lock (workspace.dirtySync)
            {
                workspace.RequirePendingUpgradeLocked(origin);
                return workspace.package?.UpgradeSource;
            }
        }

        public (IReadOnlyList<SceneActorMotion> MissingHeaders, IReadOnlyList<string> Errors) InspectUncapturedMotions(
            IReadOnlyList<SceneActorMotion> actors,
            CancellationToken token)
            => workspace.InspectUncapturedMotions(actors, token);

        public IReadOnlyDictionary<Guid, SceneMotionAsset> CaptureTemporaryRecoveryMotionAssets(
            IReadOnlyList<SceneActorMotion> missingHeaderActors,
            CancellationToken token)
            => workspace.CaptureTemporaryRecoveryMotionAssets(missingHeaderActors, token);

        public EditorPoseDraftPackage CapturePoseDraftsForSave(IReadOnlyList<SceneActorMotion> actors)
            => workspace.CapturePoseDrafts?.Invoke(actors) ?? workspace.OpenedPoseDrafts.ForModels(actors);

        public void ApplyPluginStorageToSaveOptions(
            Dictionary<string, System.Text.Json.JsonElement> extensions,
            HashSet<string> removedExtensions,
            Dictionary<string, ReadOnlyMemory<byte>> resources,
            HashSet<string> removedResources)
            => workspace.PluginStorageBackend.ApplyToSaveOptions(extensions, removedExtensions, resources, removedResources);

        public PmaSaveSnapshot CaptureSnapshot(PmaSaveOptions options, CancellationToken token)
            => workspace.persistence.CaptureSnapshot(workspace, options, token);

        public void SaveDirect(string destination, PmaSaveOptions options, CancellationToken token)
            => workspace.persistence.Save(destination, workspace, options, token);

        public bool TryAdoptCommittedSaveUnderDirtyLock(WorkspaceSnapshotOrigin origin, string destination, out Guid savedDocId)
        {
            lock (workspace.dirtySync)
            {
                if (workspace.documentId != origin.DocumentId)
                {
                    savedDocId = Guid.Empty;
                    return false;
                }
                savedDocId = workspace.documentId;
                workspace.AdoptDestinationLocked(destination, origin);
                return true;
            }
        }

        public void CommitUpgradeMoveUnderDirtyLock(
            WorkspaceSnapshotOrigin origin,
            string destination,
            bool adopt,
            CancellationToken token,
            Action moveStageToDestination)
        {
            lock (workspace.dirtySync)
            {
                token.ThrowIfCancellationRequested();
                workspace.RequirePendingUpgradeLocked(origin);
                moveStageToDestination();
                if (adopt)
                    workspace.AdoptDestinationLocked(destination, origin);
            }
        }

        public void NotifySaved(Guid savedDocId, string destination)
            => workspace.NotifySaved(savedDocId, destination);
    }

    public void Open(string path, CancellationToken token = default) => OpenCore(path, null, false, token);

    /// <summary>Recovery is a new, dirty document. Its first manual save must choose a destination.</summary>
    internal EditorRecoverySessionState OpenRecovery(EditorRecoveryCheckpoint checkpoint, CancellationToken token = default, bool notifyChanged = true)
    {
        RequireNoActivePluginTransaction();
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.ProjectFormat != ProjectFormat)
            throw new InvalidDataException("The recovery checkpoint belongs to another rendering engine.");
        var state = EditorRecoverySessionState.FromJsonBytes(System.Text.Encoding.UTF8.GetBytes(checkpoint.EditorState.GetRawText()));
        if (state.PendingUpgrade && string.IsNullOrWhiteSpace(checkpoint.OriginalProjectPath))
            throw new InvalidDataException("An upgrade checkpoint requires its original source name.");
        void ValidateCandidate(SceneProjectSession candidate)
        {
            using var file = File.OpenRead(checkpoint.PackagePath);
            if (file.Length != checkpoint.PackageSizeBytes
                || !StringComparer.OrdinalIgnoreCase.Equals(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file)), checkpoint.Sha256))
                throw new InvalidDataException("Recovery package no longer matches its checkpoint.");
            var actors = candidate.CaptureAuthoredContent().Motions;
            state.ValidateForActors(actors);
            state.ValidateNativeLighting(candidate.Lighting);
            EditorSceneRecoveryValidator.ValidateRecoveryCameraParent(state.Scene, candidate, actors);
            if (Math.Abs(candidate.CurrentFrame - (state.ProjectFrame ?? state.Animation.CurrentFrame)) > 0.000001)
                throw new InvalidDataException("Recovery project and editor frames do not match.");
        }
        bool hasUnconfirmedHeaders = !state.UnconfirmedMotionHeaders.IsDefaultOrEmpty;
        OpenCore(checkpoint.PackagePath, ValidateCandidate, true, token, notifyChanged && !hasUnconfirmedHeaders,
            state.PendingUpgrade ? checkpoint.OriginalProjectPath : null);
        if (hasUnconfirmedHeaders && Session is { } restoredSession)
        {
            var unconfirmed = state.UnconfirmedMotionHeaders.ToDictionary(static entry => entry.ObjectId, static entry => entry.ModelName);
            restoredSession.Edit(edit =>
            {
                for (int index = 0; index < edit.Motions.Count; index++)
                {
                    var actor = edit.Motions[index];
                    if (!unconfirmed.TryGetValue(actor.ObjectId, out var originalMotionModelName)) continue;
                    int codePage = actor.Asset?.AnsiCodePage ?? importedMotionCodePages.GetValueOrDefault(actor.ObjectId, 932);
                    string assetName = actor.Asset?.Name ?? "motion.vmd";
                    var restoredMotion = WithModelHeader(actor.Motion, originalMotionModelName, originalModelName: null);
                    edit.Motions[index] = actor with
                    {
                        Motion = restoredMotion,
                        Asset = null,
                        BindingMetadata = new SceneMotionBindingMetadata(codePage, assetName, null, null)
                    };
                }
            });
            InvalidateWorkspaceSnapshot();
            if (notifyChanged) Changed?.Invoke(this, EventArgs.Empty);
        }
        return state;
    }

    private void OpenCore(string path, Action<SceneProjectSession>? validateCandidate, bool recovered, CancellationToken token,
        bool notifyChanged = true, string? recoveredUpgradePath = null)
    {
        using var prepared = PrepareOpen(path, token, validateCandidate);
        prepared.Adopt(token, recovered, notifyChanged, recoveredUpgradePath);
    }

    internal PreparedOpen PrepareOpen(string path, CancellationToken token,
        Action<SceneProjectSession>? validateCandidate = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RequireNoActivePluginTransaction();
        string fullPath = ProjectFormat.RequirePath(path);
        long modelMaxBytes = Preferences.PmxMaxBytes;
        var limits = PackageLimits;
        EditorProjectLoadedCandidate loaded;
        EditorPoseDraftPackage drafts;
        // Models and images are prepared in the background for this open only; the ordered loader consumes them.
        using (var prefetch = EditorAssetPrefetch.Begin(modelMaxBytes))
            loaded = persistence.Load(fullPath, PackageCacheDirectory, prefetch.LoadModel,
                PhysicsProviderFactory(), limits with { ModelPrefetch = prefetch.PrefetchModels }, token);
        try
        {
            token.ThrowIfCancellationRequested();
            ValidateProjectMetadata(loaded.Metadata, loaded.Package.Session);
            drafts = EditorPoseDraftPackage.Read(loaded.Package);
            validateCandidate?.Invoke(loaded.Package.Session);
            token.ThrowIfCancellationRequested();
            return new PreparedOpen(this, fullPath, loaded, drafts);
        }
        catch (Exception error)
        {
            EditorProjectPersistence.DisposeFailedCandidate(loaded.Package, error);
            throw;
        }
    }

    // Keeps the fully validated package alive across the editor's unsaved-change dialogs.
    internal sealed class PreparedOpen(EditorProjectWorkspace owner, string fullPath,
        EditorProjectLoadedCandidate loaded, EditorPoseDraftPackage drafts) : IDisposable
    {
        private bool ownsPackage = true;

        internal void Adopt(CancellationToken token, bool recovered = false, bool notifyChanged = true,
            string? recoveredUpgradePath = null)
        {
            ObjectDisposedException.ThrowIf(!ownsPackage, this);
            try
            {
                ObjectDisposedException.ThrowIf(owner.disposed, owner);
                owner.RequireNoActivePluginTransaction();
                token.ThrowIfCancellationRequested();
                owner.CloseContent();
            }
            catch (Exception error)
            {
                ownsPackage = false;
                EditorProjectPersistence.DisposeFailedCandidate(loaded.Package, error);
                throw;
            }

            ownsPackage = false;
            owner.PublishOpen(fullPath, loaded, drafts, recovered, notifyChanged, recoveredUpgradePath);
        }

        public void Dispose()
        {
            if (!ownsPackage) return;
            ownsPackage = false;
            loaded.Package.Dispose();
        }
    }

    private void PublishOpen(string fullPath, EditorProjectLoadedCandidate loaded, EditorPoseDraftPackage drafts,
        bool recovered, bool notifyChanged, string? recoveredUpgradePath)
    {
        // All schemas, renderer metadata and mapping dictionaries were prepared before old owners
        // were released. Publication only transfers complete references and does no renderer binding.
        package = loaded.Package; Session = loaded.Package.Session; OpenedPoseDrafts = drafts;
        portableUnbackedAccessories.Clear();
        foreach (var acc in Session.Accessories)
        {
            if (acc.Asset.SourceSnapshot?.OriginalPath is { } origPath
                && Path.IsPathFullyQualified(origPath)
                && !File.Exists(origPath))
            {
                portableUnbackedAccessories.Add(acc.ObjectId);
            }
        }
        if (ReferenceEquals(RenderEngine, EditorModernRenderEngine.Instance))
            Session.DeferVertexSkinningToRenderer = true;
        MaterialBindings = loaded.MaterialBindings; ProjectMetadata = loaded.Metadata;
        GuessMaterialRoles = loaded.Package.OptionalExtensions.TryGetValue(PmaProjectStore.GuessMaterialRolesExtensionName, out var guessRolesJson)
            && guessRolesJson.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False
            ? guessRolesJson.GetBoolean()
            : loaded.MaterialBindings.Count == 0 || loaded.MaterialBindings.Values.All(static p => p.GuessMaterialRoles);

        if (loaded.Metadata is EditorModernProjectMetadata modernMetadata)
            SetPluginRenderingState(modernMetadata.StyleGlobalParameters, modernMetadata.PostProcessStack, modernMetadata.SkyEnvironment);
        lock (dirtySync)
        {
            UpgradeSourcePath = recoveredUpgradePath ?? package.UpgradeSource?.Path;
            pendingUpgrade = UpgradeSourcePath is not null;
            IsDirty = recovered || pendingUpgrade;
            ProjectPath = IsDirty ? null : fullPath;
            pluginStorageBackend = CreateStorage(loaded.Package);
            editVersion++;
        }
        InvalidateWorkspaceSnapshot();
        StartShaderPrewarm();
        if (notifyChanged) Changed?.Invoke(this, EventArgs.Empty);
        PluginService?.EventBus.Publish(new ProjectOpenedEvent(
            DateTimeOffset.UtcNow,
            DocumentId,
            ProjectPath,
            ProjectFormat == EditorProjectFormat.Modern ? "Modern" : "Classic"));
    }

    /// <summary>Publishes a completely prepared PMM candidate and transfers its session ownership.
    /// A PMM import is an unsaved native project; its first save uses the selected engine's format.</summary>
    public void Adopt(EditorPmmCandidate candidate)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RequireNoActivePluginTransaction();
        ArgumentNullException.ThrowIfNull(candidate);
        _ = candidate.Session.CaptureAuthoredContent(); // Validate the candidate before releasing active content.
        ValidateProjectMetadata(candidate.Metadata, candidate.Session);
        CloseContent();
        Session = candidate.TakeSession();
        if (ReferenceEquals(RenderEngine, EditorModernRenderEngine.Instance))
            Session.DeferVertexSkinningToRenderer = true;
        ProjectMetadata = candidate.Metadata;
        standaloneSessions.Add(Session);
        foreach (var id in candidate.ModelObjects.Values)
            importedMotionCodePages.Add(id, candidate.Plan.Document.AnsiCodePage);
        lock (dirtySync)
        {
            pluginStorageBackend = CreateStorage();
            ProjectPath = null;
            UpgradeSourcePath = candidate.Plan.ProjectPath;
            pendingUpgrade = IsDirty = true;
            editVersion++;
        }
        InvalidateWorkspaceSnapshot();
        StartShaderPrewarm();
        Changed?.Invoke(this, EventArgs.Empty);
        PluginService?.EventBus.Publish(new ProjectOpenedEvent(
            DateTimeOffset.UtcNow,
            DocumentId,
            null,
            ProjectFormat == EditorProjectFormat.Modern ? "Modern" : "Classic"));
    }

    internal void RecordNumberEdit(EditorNumberHistory edit)
    {
        RequireNoActivePluginTransaction();
        history.Record(new NumberEditStep(edit));
        NumberHistoryChanged?.Invoke();
    }

    public bool Undo() => ReplayHistory(undoing: true);
    public bool Redo() => ReplayHistory(undoing: false);

    // Only a committed replay emits a workspace change. A failed or empty replay emits nothing.
    internal (bool Undoing, object? Origin)? ActiveHistoryReplay { get; private set; }
    internal object? ActiveEditOrigin => ActiveHistoryReplay?.Origin ?? pluginCoordinator.ActiveEditOrigin;

    internal bool ReplayHistory(bool undoing, object? origin = null)
    {
        var previous = ActiveHistoryReplay;
        ActiveHistoryReplay = (undoing, origin);
        try
        {
            return undoing ? history.Undo() : history.Redo();
        }
        finally
        {
            ActiveHistoryReplay = previous;
        }
    }

    private sealed class HistoryHostAdapter(EditorProjectWorkspace workspace) : IWorkspaceHistoryHost
    {
        public void RequireNoActivePluginTransaction()
            => workspace.RequireNoActivePluginTransaction();

        public bool TryReplaySessionEdit(SceneProjectSession session, bool undoing)
            => undoing ? session.Undo() : session.Redo();

        public SceneProjectSession? Session
        {
            set => workspace.Session = value;
        }

        public IEditorProjectMetadata? ProjectMetadata
        {
            set => workspace.ProjectMetadata = value;
        }

        public bool GuessMaterialRoles
        {
            set => workspace.GuessMaterialRoles = value;
        }

        public void RestoreMappings(Dictionary<Guid, D3D12MaterialBindingProfile> values)
            => workspace.RestoreMappings(values);

        public void RestoreStyleGlobals(IReadOnlyDictionary<string, StyleMaterialBindingData> values)
        {
            workspace.RestoreStyleGlobals(values);
            workspace.pluginRenderRevision++;
        }

        public void RestorePostProcessStack(IReadOnlyList<PostProcessEntryConfig> entries)
        {
            workspace.RestorePostProcessStack(entries);
            workspace.pluginRenderRevision++;
        }

        public void RestoreSkyEnvironment(SkyEnvironmentConfig config)
        {
            workspace.skyEnvironment = WorkspaceSnapshotBuilder.DetachSkyEnvironment(config);
            workspace.pluginRenderRevision++;
        }

        public void MarkChanged(bool preservePoseDrafts, bool preserveRenderBinding, bool suppressSelectionEvent)
            => workspace.MarkChanged(preservePoseDrafts, preserveRenderBinding, suppressSelectionEvent);

        public void NotifyNumberHistoryChanged()
            => workspace.NumberHistoryChanged?.Invoke();

        public void PublishSceneChanged(bool undoing)
        {
            workspace.PluginService?.EventBus.Publish(new SceneChangedEvent(
                DateTimeOffset.UtcNow,
                workspace.DocumentId,
                undoing ? "undo" : "redo"));
        }
    }
    private void ValidateProjectMetadata(IEditorProjectMetadata? metadata, SceneProjectSession session)
    {
        if (metadata is not IEditorPreparedProjectMetadata prepared) return;
        if (!ReferenceEquals(prepared.Format, ProjectFormat))
            throw new InvalidDataException("Prepared project metadata belongs to another engine's native format.");
        prepared.ValidateSession(session);
    }
    private Dictionary<Guid, D3D12MaterialBindingProfile> SnapshotMappings() => new(MaterialBindings);
    private void RestoreMappings(Dictionary<Guid, D3D12MaterialBindingProfile> values)
    { MaterialBindings.Clear(); foreach (var value in values) MaterialBindings.Add(value.Key, value.Value); }
    public void MarkChanged() => MarkChanged(false);
    private void MarkChanged(bool preservePoseDrafts, bool preserveRenderBinding = false, bool suppressSelectionEvent = false)
    {
        RequireNoActivePluginTransaction();
        lock (dirtySync) { editVersion++; IsDirty = true; }
        InvalidateWorkspaceSnapshot();
        pluginCoordinator.InvokeWithCommitReentrancyGuard(() =>
            Changed?.Invoke(this, new EditorWorkspaceChangedEventArgs(preservePoseDrafts, preserveRenderBinding, suppressSelectionEvent)));
    }
    public void New()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        RequireNoActivePluginTransaction();
        CloseContent();
        ProjectPath = null;
        lock (dirtySync)
        {
            editVersion++;
            IsDirty = false;
            pluginStorageBackend = CreateStorage();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private void StartShaderPrewarm()
    {
        if (RenderEngine is not EditorModernRenderEngine || Session is not { } current || current.Objects.Count == 0)
            return;
        CancelShaderPrewarm(wait: false);
        var cts = new CancellationTokenSource();
        shaderPrewarmCts = cts;
        var snapshot = EditorModernRenderEngine.CapturePrewarmSnapshot(current, MaterialBindings, StyleCatalog);
        shaderPrewarmTask = EditorModernRenderEngine.PrewarmProjectAsync(snapshot, cts.Token);
    }

    private void CancelShaderPrewarm(bool wait)
    {
        var cts = shaderPrewarmCts;
        var task = shaderPrewarmTask;
        shaderPrewarmCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (wait)
        {
            try { task.GetAwaiter().GetResult(); } catch { }
            shaderPrewarmTask = Task.CompletedTask;
        }
        cts?.Dispose();
    }

    private void RequireCloseAllowed()
    {
        foreach (var retained in standaloneSessions)
            if (retained.IsEditing)
                throw new InvalidOperationException("Cannot dispose the owner inside its edit transaction.");
        if (package?.Session.IsEditing == true || Session?.IsEditing == true)
            throw new InvalidOperationException("Cannot dispose the owner inside its edit transaction.");
    }

    private void CloseContent()
    {
        RequireCloseAllowed();
        Guid closingDocId;
        bool hadOpenDocument;
        lock (dirtySync)
        {
            closingDocId = documentId;
            pendingUpgrade = false;
            UpgradeSourcePath = null;
            hadOpenDocument = Session is not null || package is not null;
        }
        PluginStorageBackend.Retire();
        CancelShaderPrewarm(wait: false);
        var toDispose = new List<IDisposable>();
        foreach (var retained in standaloneSessions)
            if (!ReferenceEquals(retained, package?.Session)) toDispose.Add(retained);
        if (package is not null) toDispose.Add(package);
        else if (Session is { } current && !standaloneSessions.Contains(current)) toDispose.Add(current);
        // Clear all workspace ownership and state before releasing sessions so a throwing Dispose
        // can neither leave dangling references nor skip remaining session disposals.
        standaloneSessions.Clear();
        history.Clear();
        appliedRights = null;
        OpenedPoseDrafts = EditorPoseDraftPackage.Empty;
        portableUnbackedAccessories.Clear();
        package = null; Session = null; MaterialBindings.Clear(); StyleGlobalParameters.Clear();
        postProcessStack.Clear();
        skyEnvironment = new SkyEnvironmentConfig(Enabled: false);
        pluginRenderRevision++;

        pluginCoordinator.ResetHeadlessState();
        ProjectMetadata = null; importedMotionCodePages.Clear();
        GuessMaterialRoles = true;
        lock (dirtySync) documentId = Guid.NewGuid();
        InvalidateWorkspaceSnapshot();
        EditorDisposalCleanup.RunAll(
            [
                () => EditorDisposalCleanup.DisposeAll(toDispose, "One or more workspace sessions failed to close."),
                () =>
                {
                    if (hadOpenDocument)
                        PluginService?.EventBus.Publish(new ProjectClosedEvent(DateTimeOffset.UtcNow, closingDocId));
                },
            ],
            "One or more workspace sessions failed to close.");
    }
    public static string CacheDirectory => EditorUserDataPaths.Current.ProjectCacheDirectory;
    public void Dispose()
    {
        if (disposed) return;
        RequireCloseAllowed();
        // A failed native cleanup remains owned here. Keep the workspace retryable and its
        // content alive until no detached renderer still depends on the export lifetime.
        RenderCleanup.DrainAsync().AsTask().ConfigureAwait(false).GetAwaiter().GetResult();
        try
        {
            EditorDisposalCleanup.RunAll(
                [
                    () => CancelShaderPrewarm(wait: true),
                    CloseContent,
                    () => CancelShaderPrewarm(wait: true),
                    () => PluginService?.DetachWorkspace(this),
                    pluginCoordinator.Dispose,
                ],
                "One or more workspace resources failed to dispose.");
        }
        finally
        {
            disposed = true;
        }
    }
}
