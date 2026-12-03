using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Text.Json;
using Mmd.Modern.Application;
using Mmd.Modern.Application.MotionEditing;
using Mmd.Modern.Core;
using Mmd.Modern.Formats;
using Mmd.Modern.Plugins;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput.D3D12;
using ContractSceneSnapshot = Mmd.Modern.Plugins.Contracts.SceneSnapshot;

namespace Mmd.Modern.App;

internal interface IWorkspaceHostBridge
{
    double CurrentFrame { get; }
    bool IsPlaying { get; }
    SelectionSnapshot CaptureSelection();
    void ApplySelection(SelectionUpdate update, bool publishEvent = false);
    IReadOnlyList<PoseDraftSnapshot> CapturePoseDrafts(IReadOnlyList<SceneActorMotion> actors, int frame);
    Func<Action<bool>> PrepareBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation)
        => () => ApplyBonePoseDraft(objectId, boneIndex, translation, rotation);
    Func<Action<bool>> PrepareClearBonePoseDraft(Guid objectId, int boneIndex)
        => () => ClearBonePoseDraft(objectId, boneIndex);
    Func<Action<bool>> PrepareMorphPoseDraft(Guid objectId, int morphIndex, float weight)
        => () => ApplyMorphPoseDraft(objectId, morphIndex, weight);
    Func<Action<bool>> PrepareClearMorphPoseDraft(Guid objectId, int morphIndex)
        => () => ClearMorphPoseDraft(objectId, morphIndex);
    Action<bool> ApplyBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation);
    Action<bool> ClearBonePoseDraft(Guid objectId, int boneIndex);
    Action<bool> ApplyMorphPoseDraft(Guid objectId, int morphIndex, float weight);
    Action<bool> ClearMorphPoseDraft(Guid objectId, int morphIndex);
    CameraSnapshot? CaptureCameraDraft();
    LightSnapshot? CaptureMainLightDraft();
    SelfShadowSnapshot? CaptureSelfShadowDraft();
    Func<Action<bool>> PrepareCameraDraft(CameraSnapshot pose, bool clearDraft)
        => () => ApplyCameraDraft(pose, clearDraft);
    Func<Action<bool>> PrepareMainLightDraft(LightSnapshot pose, bool clearDraft)
        => () => ApplyMainLightDraft(pose, clearDraft);
    Func<Action<bool>> PrepareSelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft)
        => () => ApplySelfShadowDraft(pose, clearDraft);
    Func<Action<bool>> PrepareClearSceneDrafts(bool clearCamera, bool clearLight)
        => () => _ => { };
    Action<bool> ApplyCameraDraft(CameraSnapshot pose, bool clearDraft);
    Action<bool> ApplyMainLightDraft(LightSnapshot pose, bool clearDraft);
    Action<bool> ApplySelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft);
    Task SeekAsync(double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken);
}

public sealed partial class EditorProjectWorkspace
{
    private static readonly IReadOnlyDictionary<int, float> EmptyPluginMorphWeights = new Dictionary<int, float>();
    private static readonly IReadOnlyDictionary<int, bool> EmptyPluginIkOverrides = new Dictionary<int, bool>();
    private readonly SemaphoreSlim editGate = new(1, 1);
    private readonly AsyncLocal<bool> inPluginTransaction = new();
    private readonly List<PostProcessEntryConfig> postProcessStack = [];
    private SkyEnvironmentConfig skyEnvironment = new(Enabled: false);
    private SelectionSnapshot headlessSelection = new(
        null,
        Array.Empty<int>(),
        null,
        null,
        Array.Empty<Guid>(),
        Array.Empty<Guid>(),
        "Style");
    private double headlessCurrentFrame;
    private bool headlessIsPlaying;
    private CameraSnapshot? headlessCameraDraft;
    private LightSnapshot? headlessMainLightDraft;
    private SelfShadowSnapshot? headlessSelfShadowDraft;
    private readonly object snapshotSync = new();
    private WorkspaceSnapshot? cachedWorkspaceSnapshot;
    private long snapshotGeneration;
    private int pluginEditRevision;

    private void ClearHeadlessSceneDrafts()
    {
        headlessCameraDraft = null;
        headlessMainLightDraft = null;
        headlessSelfShadowDraft = null;
    }

    internal IReadOnlyList<PostProcessEntryConfig> PostProcessStack => Array.AsReadOnly(postProcessStack.ToArray());
    internal SkyEnvironmentConfig SkyEnvironment => skyEnvironment;
    internal WorkspacePluginStorageBackend PluginStorageBackend { get; } = new();
    internal Func<Func<Task>, Task>? UiThreadMarshaler { get; set; }
    internal IWorkspaceHostBridge? HostBridge { get; set; }

    internal void SetPluginRenderingState(
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobals,
        IReadOnlyList<PostProcessEntryConfig>? postProcess,
        SkyEnvironmentConfig? sky)
    {
        StyleGlobalParameters.Clear();
        if (styleGlobals is not null)
        {
            foreach (var pair in styleGlobals)
                StyleGlobalParameters[pair.Key] = D3D12StylePluginAdapter.DetachBindingData(pair.Value);
        }

        postProcessStack.Clear();
        if (postProcess is not null)
        {
            foreach (var entry in postProcess)
                postProcessStack.Add(DetachPostProcessEntry(entry));
        }

        skyEnvironment = sky is null
            ? new SkyEnvironmentConfig(Enabled: false)
            : DetachSkyEnvironment(sky);

        pluginRenderRevision++;
        InvalidateWorkspaceSnapshot();
    }

    internal IWorkspaceService CreateScopedWorkspaceService(PluginServiceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new ScopedWorkspaceService(this, scope);
    }

    internal WorkspaceSelectionSummary CaptureSelectionSummary()
    {
        var snap = GetOrBuildWorkspaceSnapshot();
        var selectedName = snap.Selection.SelectedObjectId is { } id
            ? snap.Scene.Models.FirstOrDefault(m => m.ObjectId == id)?.Name
            : null;
        return new WorkspaceSelectionSummary(
            snap.Selection.SelectedObjectId,
            selectedName,
            snap.Selection.SelectedBoneIndices,
            snap.Selection.SelectedMorphIndex,
            snap.Selection.SelectedMaterialIndex,
            snap.Selection.SelectedLightIds,
            (uint)Math.Max(0, (long)Math.Floor(snap.Playback.CurrentFrame)));
    }

    internal void InvalidateWorkspaceSnapshot()
    {
        lock (snapshotSync)
        {
            snapshotGeneration++;
            cachedWorkspaceSnapshot = null;
        }
    }

    internal WorkspaceSnapshot GetOrBuildWorkspaceSnapshot()
    {
        long observedGeneration;
        lock (snapshotSync)
        {
            if (cachedWorkspaceSnapshot is not null && HostBridge is null)
                return cachedWorkspaceSnapshot;
            observedGeneration = snapshotGeneration;
        }

        var built = BuildWorkspaceSnapshotFromLive();

        lock (snapshotSync)
        {
            if (snapshotGeneration == observedGeneration && HostBridge is null)
                cachedWorkspaceSnapshot = built;
        }

        return built;
    }

    internal Task<WorkspaceSnapshot> CaptureWorkspaceSnapshotAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (inPluginTransaction.Value)
            throw new InvalidOperationException("Cannot call GetSnapshotAsync inside an active EditAsync transaction; read tx.Snapshot instead.");
        return ExecuteOnUiOwnerAsync(async () =>
        {
            await editGate.WaitAsync(cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return GetOrBuildWorkspaceSnapshot();
            }
            finally
            {
                editGate.Release();
            }
        }, cancellationToken);
    }

    internal Task<ActorMotionSnapshot> CaptureActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (inPluginTransaction.Value)
            throw new InvalidOperationException("Cannot call GetActorMotionAsync inside an active EditAsync transaction.");
        return ExecuteOnUiOwnerAsync(async () =>
        {
            await editGate.WaitAsync(cancellationToken);
            try
            {
                var session = Session ?? throw new InvalidOperationException("No project is currently open.");
                var authored = session.CaptureAuthoredContent();
                var actor = authored.Motions.FirstOrDefault(m => m.ObjectId == objectId)
                    ?? throw new KeyNotFoundException($"Model '{objectId:D}' was not found in the active project.");
                return BuildActorMotionSnapshot(actor);
            }
            finally
            {
                editGate.Release();
            }
        }, cancellationToken);
    }

    internal Task<SceneTracksSnapshot> CaptureSceneTracksAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (inPluginTransaction.Value)
            throw new InvalidOperationException("Cannot call GetSceneTracksAsync inside an active EditAsync transaction.");
        return ExecuteOnUiOwnerAsync(async () =>
        {
            await editGate.WaitAsync(cancellationToken);
            try
            {
                var session = Session ?? throw new InvalidOperationException("No project is currently open.");
                var authored = session.CaptureAuthoredContent();
                return BuildSceneTracksSnapshot(authored.SceneMotion?.Motion, session.PmmControls);
            }
            finally
            {
                editGate.Release();
            }
        }, cancellationToken);
    }

    internal async Task<T> CaptureExportInputsAsync<T>(Func<T> capture, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(capture);
        await editGate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return capture();
        }
        finally
        {
            editGate.Release();
        }
    }

    internal Task<T> ExecuteOnUiOwnerAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        cancellationToken.ThrowIfCancellationRequested();

        if (UiThreadMarshaler is { } marshaler)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task marshalerTask;
            try
            {
                marshalerTask = marshaler(async () =>
                {
                    try
                    {
                        var value = await work();
                        tcs.TrySetResult(value);
                    }
                    catch (OperationCanceledException oce)
                    {
                        tcs.TrySetCanceled(oce.CancellationToken);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                });
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
                return tcs.Task;
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
                return tcs.Task;
            }

            _ = marshalerTask.ContinueWith(
                t =>
                {
                    if (t.IsCanceled)
                        tcs.TrySetCanceled();
                    else if (t.IsFaulted)
                        tcs.TrySetException(t.Exception!.InnerExceptions.Count == 1 ? t.Exception.InnerExceptions[0] : t.Exception);
                },
                CancellationToken.None,
                TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            return tcs.Task;
        }

        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(work);
        }

        return work();
    }

    private Task EnsureOnUiOwnerThreadAsync()
    {
        if (Avalonia.Application.Current is not null && !Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => Task.CompletedTask);
        if (SynchronizationContext.Current is null && UiThreadMarshaler is { } marshaler)
            return marshaler(() => Task.CompletedTask);
        return Task.CompletedTask;
    }

    private WorkspaceSnapshot BuildWorkspaceSnapshotFromLive()
    {
        Guid docId;
        bool dirty;
        lock (dirtySync)
        {
            docId = documentId;
            dirty = IsDirty;
        }

        string engineMode = ProjectFormat == EditorProjectFormat.Modern ? "Modern" : "Classic";
        var selection = HostBridge?.CaptureSelection() ?? headlessSelection;
        double currentFrame = HostBridge?.CurrentFrame ?? (Session?.CurrentFrame ?? headlessCurrentFrame);
        bool isPlaying = HostBridge?.IsPlaying ?? headlessIsPlaying;

        return BuildWorkspaceSnapshotCore(
            docId,
            ProjectPath,
            dirty,
            Session,
            engineMode,
            MaterialBindings,
            GuessMaterialRoles,
            StyleGlobalParameters,
            postProcessStack,
            skyEnvironment,
            selection,
            currentFrame,
            isPlaying,
            OpenedPoseDrafts,
            HostBridge,
            PluginService,
            cameraDraftOverride: HostBridge is not null ? HostBridge.CaptureCameraDraft() : headlessCameraDraft,
            hasCameraDraftOverride: true,
            lightDraftOverride: HostBridge is not null ? HostBridge.CaptureMainLightDraft() : headlessMainLightDraft,
            hasLightDraftOverride: true,
            shadowDraftOverride: HostBridge is not null ? HostBridge.CaptureSelfShadowDraft() : headlessSelfShadowDraft,
            hasShadowDraftOverride: true);
    }

    private static WorkspaceSnapshot BuildWorkspaceSnapshotCore(
        Guid docId,
        string? projectPath,
        bool isDirty,
        SceneProjectSession? session,
        string engineMode,
        IReadOnlyDictionary<Guid, D3D12MaterialBindingProfile> mappings,
        bool guessMaterialRoles,
        IReadOnlyDictionary<string, StyleMaterialBindingData> styleGlobals,
        IReadOnlyList<PostProcessEntryConfig> postProcess,
        SkyEnvironmentConfig sky,
        SelectionSnapshot selection,
        double currentFrame,
        bool isPlaying,
        EditorPoseDraftPackage headlessDrafts,
        IWorkspaceHostBridge? hostBridge,
        EditorPluginService? pluginService,
        SceneProjectEdit? stagedEdit = null,
        CameraSnapshot? cameraDraftOverride = null,
        bool hasCameraDraftOverride = false,
        LightSnapshot? lightDraftOverride = null,
        bool hasLightDraftOverride = false,
        SelfShadowSnapshot? shadowDraftOverride = null,
        bool hasShadowDraftOverride = false,
        IReadOnlyDictionary<(Guid ObjectId, int BoneIndex), (bool Clear, Vector3 Translation, Quaternion Rotation)>? stagedHostBoneDrafts = null,
        IReadOnlyDictionary<(Guid ObjectId, int MorphIndex), (bool Clear, float Weight)>? stagedHostMorphDrafts = null)
    {
        IReadOnlyList<EditableSceneObject> objects;
        IReadOnlyList<SceneActorMotion> motions;
        SceneLightingSnapshot lighting;
        SceneMotionAsset? sceneMotion;
        ScenePmmControlState? pmmControls;
        IReadOnlyList<SceneOutsideParentBinding> staticOutsideParents;
        ProjectSettings settings;
        SceneRenderingStyles styles;
        uint durationFrames;
        IReadOnlyList<SceneActorPlaybackState>? playbackActors = null;

        if (stagedEdit is not null)
        {
            objects = stagedEdit.Composition.Objects;
            motions = stagedEdit.Motions;
            lighting = stagedEdit.Lighting.Snapshot;
            sceneMotion = stagedEdit.SceneMotion;
            pmmControls = stagedEdit.PmmControls;
            staticOutsideParents = stagedEdit.OutsideParents;
            settings = stagedEdit.Settings;
            styles = stagedEdit.HasSupportedRenderingStyles
                ? stagedEdit.RenderingStyles
                : SceneRenderingStyles.Default;
            durationFrames = ComputeDurationFrames(motions, sceneMotion?.Motion, pmmControls);
        }
        else if (session is not null)
        {
            var authored = session.CaptureAuthoredContent();
            objects = session.Objects;
            motions = authored.Motions;
            lighting = session.Lighting;
            sceneMotion = authored.SceneMotion;
            pmmControls = session.PmmControls;
            staticOutsideParents = session.OutsideParents;
            settings = session.Settings;
            styles = session.HasSupportedRenderingStyles
                ? session.RenderingStyles
                : SceneRenderingStyles.Default;
            durationFrames = session.DurationFrames;
            playbackActors = session.Actors;
        }
        else
        {
            objects = Array.Empty<EditableSceneObject>();
            motions = Array.Empty<SceneActorMotion>();
            lighting = SceneLightingSnapshot.Empty;
            sceneMotion = null;
            pmmControls = null;
            staticOutsideParents = Array.Empty<SceneOutsideParentBinding>();
            settings = new ProjectSettings();
            styles = SceneRenderingStyles.Default;
            durationFrames = 0;
        }

        var objectMap = objects.ToDictionary(static o => o.Id);
        var motionMap = motions.ToDictionary(static m => m.ObjectId);
        var actorStateMap = playbackActors?.ToDictionary(static a => a.ObjectId);
        int activeDraftFrame = (int)Math.Max(0, (long)Math.Floor(currentFrame));
        var hostDrafts = hostBridge is not null
            ? hostBridge.CapturePoseDrafts(motions, activeDraftFrame)
            : null;
        var headlessDraftMap = headlessDrafts.Actors.ToDictionary(static a => a.ObjectId);
        bool canUseLiveEvaluation = stagedEdit is null && session is not null && Math.Abs(session.CurrentFrame - currentFrame) < 1e-6;

        ScenePmmControlSample? pmmSample = null;
        bool pmmSampled = false;
        Dictionary<Guid, List<SceneOutsideParentBinding>>? bindingsByChild = null;
        Dictionary<Guid, List<ScenePmmGroundOutsideParent>>? groundByChild = null;

        void EnsureOutsideParentTables()
        {
            if (pmmSampled) return;
            pmmSampled = true;
            if (pmmControls is not null)
            {
                double clampedFrame = double.IsFinite(currentFrame) ? Math.Clamp(currentFrame, 0, uint.MaxValue) : 0;
                try { pmmSample = pmmControls.Sample(clampedFrame); }
                catch (ArgumentOutOfRangeException) { pmmSample = null; }
            }
            int cap = staticOutsideParents.Count + (pmmSample?.OutsideParents.Count ?? 0);
            if (cap > 0)
            {
                bindingsByChild = new Dictionary<Guid, List<SceneOutsideParentBinding>>();
                foreach (var b in staticOutsideParents)
                {
                    if (!bindingsByChild.TryGetValue(b.ObjectId, out var list))
                        bindingsByChild[b.ObjectId] = list = [];
                    list.Add(b);
                }
                if (pmmSample?.OutsideParents is { Count: > 0 } dyn)
                {
                    foreach (var b in dyn)
                    {
                        if (!bindingsByChild.TryGetValue(b.ObjectId, out var list))
                            bindingsByChild[b.ObjectId] = list = [];
                        list.Add(b);
                    }
                }
            }
            if (pmmSample?.GroundOutsideParents is { Count: > 0 } gpList)
            {
                groundByChild = new Dictionary<Guid, List<ScenePmmGroundOutsideParent>>();
                foreach (var gp in gpList)
                {
                    if (!groundByChild.TryGetValue(gp.ObjectId, out var list))
                        groundByChild[gp.ObjectId] = list = [];
                    list.Add(gp);
                }
            }
        }

        static bool IsFiniteAffineInvertible(Matrix4x4 value)
            => float.IsFinite(value.M11) && float.IsFinite(value.M12) && float.IsFinite(value.M13)
            && float.IsFinite(value.M21) && float.IsFinite(value.M22) && float.IsFinite(value.M23)
            && float.IsFinite(value.M31) && float.IsFinite(value.M32) && float.IsFinite(value.M33)
            && float.IsFinite(value.M41) && float.IsFinite(value.M42) && float.IsFinite(value.M43)
            && value.M14 == 0f && value.M24 == 0f && value.M34 == 0f && value.M44 == 1f
            && Matrix4x4.Invert(value, out _);

        var evalCache = new Dictionary<Guid, (
            IReadOnlyList<Matrix4x4>? BoneWorlds,
            IReadOnlyDictionary<int, Matrix4x4>? OutsideParents,
            IReadOnlyDictionary<int, float> MorphWeights,
            IReadOnlyDictionary<int, bool> IkOverrides)>();
        var visiting = new HashSet<Guid>();

        (IReadOnlyList<Matrix4x4>? BoneWorlds,
         IReadOnlyDictionary<int, Matrix4x4>? OutsideParents,
         IReadOnlyDictionary<int, float> MorphWeights,
         IReadOnlyDictionary<int, bool> IkOverrides) ResolveActorEvaluation(Guid objectId)
        {
            if (evalCache.TryGetValue(objectId, out var cached))
                return cached;

            if (!objectMap.TryGetValue(objectId, out var targetObj)
                || !motionMap.TryGetValue(objectId, out var targetActor)
                || targetActor.Model is not { } targetPmx)
            {
                var empty = ((IReadOnlyList<Matrix4x4>?)null, (IReadOnlyDictionary<int, Matrix4x4>?)null, EmptyPluginMorphWeights, EmptyPluginIkOverrides);
                evalCache[objectId] = empty;
                return empty;
            }

            if (canUseLiveEvaluation && session!.TryCaptureActorPluginEvaluation(objectId, out var liveEval))
            {
                var live = (liveEval.BoneWorlds, liveEval.OutsideParents, liveEval.MorphWeights, liveEval.IkOverrides);
                evalCache[objectId] = live;
                return live;
            }

            if (!visiting.Add(objectId))
            {
                var cycleFallback = EvaluateActorPluginFallback(targetPmx, targetActor, currentFrame);
                return (cycleFallback.BoneWorlds, null, cycleFallback.MorphWeights, cycleFallback.IkOverrides);
            }

            try
            {
                EnsureOutsideParentTables();

                Dictionary<int, Matrix4x4>? resolvedOutsideParents = null;
                bool hasBindings = bindingsByChild is not null && bindingsByChild.TryGetValue(objectId, out var childBindings) && childBindings.Count > 0;
                bool hasGround = groundByChild is not null && groundByChild.TryGetValue(objectId, out var childGround) && childGround.Count > 0;
                if ((hasBindings || hasGround) && Matrix4x4.Invert(targetObj.World, out var inverseWorld))
                {
                    if (hasBindings)
                    {
                        foreach (var binding in bindingsByChild![objectId])
                        {
                            if (binding.ParentObjectId == objectId || visiting.Contains(binding.ParentObjectId))
                                continue;
                            if (binding.BoneIndex < -1 || binding.BoneIndex >= targetPmx.Bones.Count)
                                continue;
                            if (!objectMap.TryGetValue(binding.ParentObjectId, out var parentObj))
                                continue;
                            var parentEval = ResolveActorEvaluation(binding.ParentObjectId);
                            var parentWorlds = parentEval.BoneWorlds;
                            if (parentWorlds is null || (uint)binding.ParentBoneIndex >= (uint)parentWorlds.Count)
                                continue;
                            var m = binding.Offset * parentWorlds[binding.ParentBoneIndex] * parentObj.World * inverseWorld;
                            m.M14 = 0f; m.M24 = 0f; m.M34 = 0f; m.M44 = 1f;
                            if (IsFiniteAffineInvertible(m))
                            {
                                resolvedOutsideParents ??= new Dictionary<int, Matrix4x4>();
                                resolvedOutsideParents[binding.BoneIndex] = m;
                            }
                        }
                    }
                    if (hasGround)
                    {
                        foreach (var gp in groundByChild![objectId])
                        {
                            if ((uint)gp.BoneIndex >= (uint)targetPmx.Bones.Count)
                                continue;
                            var g = Matrix4x4.CreateTranslation(targetPmx.Bones[gp.BoneIndex].Position) * inverseWorld;
                            g.M14 = 0f; g.M24 = 0f; g.M34 = 0f; g.M44 = 1f;
                            if (IsFiniteAffineInvertible(g))
                            {
                                resolvedOutsideParents ??= new Dictionary<int, Matrix4x4>();
                                resolvedOutsideParents[gp.BoneIndex] = g;
                            }
                        }
                    }
                }

                IReadOnlyDictionary<int, Mmd.Modern.Animation.OutsideParentTrackWindow>? trackWindows = null;
                if (pmmSample?.OutsideParentTrackWindows is { Count: > 0 } allTrackWindows
                    && allTrackWindows.TryGetValue(objectId, out var actorWindows)
                    && actorWindows.Count > 0)
                {
                    trackWindows = actorWindows.Keys.All(k => (uint)k < (uint)targetPmx.Bones.Count)
                        ? actorWindows
                        : actorWindows.Where(kv => (uint)kv.Key < (uint)targetPmx.Bones.Count)
                            .ToDictionary(static kv => kv.Key, static kv => kv.Value);
                }

                var eval = EvaluateActorPluginFallback(targetPmx, targetActor, currentFrame, resolvedOutsideParents, trackWindows);
                var result = (eval.BoneWorlds, (IReadOnlyDictionary<int, Matrix4x4>?)resolvedOutsideParents, eval.MorphWeights, eval.IkOverrides);
                evalCache[objectId] = result;
                return result;
            }
            finally
            {
                visiting.Remove(objectId);
            }
        }

        var modelSnapshots = new ModelSnapshot[objects.Count];
        for (int i = 0; i < objects.Count; i++)
        {
            var obj = objects[i];
            motionMap.TryGetValue(obj.Id, out var actor);
            var purpose = stagedEdit is not null
                ? SceneModelShadingPolicy.ResolvePurpose(obj, stagedEdit.Lighting.ModelRoles)
                : session!.GetModelPurpose(obj.Id);
            bool visible = actorStateMap is not null && actorStateMap.TryGetValue(obj.Id, out var pb)
                ? pb.Visible
                : EvaluateActorVisibility(actor, currentFrame);
            string? styleOverride = styles.ModelOverrides.TryGetValue(obj.Id, out var ov) ? ov.StableId : null;
            mappings.TryGetValue(obj.Id, out var profile);

            var pmx = actor?.Model;
            IReadOnlyList<PoseDraftSnapshot> drafts;
            if (hostDrafts is not null)
            {
                drafts = MergeStagedHostDrafts(
                    hostDrafts.Where(d => d.ObjectId == obj.Id).ToArray(),
                    obj.Id,
                    pmx,
                    activeDraftFrame,
                    stagedHostBoneDrafts,
                    stagedHostMorphDrafts);
            }
            else if (headlessDraftMap.TryGetValue(obj.Id, out var rec))
            {
                drafts = ConvertRecoveryActorDrafts(rec, pmx);
            }
            else
            {
                drafts = Array.Empty<PoseDraftSnapshot>();
            }

            Dictionary<int, BonePoseDraft>? activeBoneDrafts = null;
            Dictionary<int, float>? activeMorphDrafts = null;
            if (!isPlaying && drafts.Count > 0)
            {
                foreach (var draftSnap in drafts)
                {
                    if (draftSnap.Frame != activeDraftFrame) continue;
                    if (draftSnap.Bones.Count > 0)
                    {
                        activeBoneDrafts ??= new Dictionary<int, BonePoseDraft>(draftSnap.Bones.Count);
                        foreach (var bd in draftSnap.Bones)
                            activeBoneDrafts[bd.BoneIndex] = bd;
                    }
                    if (draftSnap.Morphs.Count > 0)
                    {
                        activeMorphDrafts ??= new Dictionary<int, float>(draftSnap.Morphs.Count);
                        foreach (var md in draftSnap.Morphs)
                            activeMorphDrafts[md.MorphIndex] = md.Weight;
                    }
                }
            }

            IReadOnlyList<Matrix4x4>? boneWorlds = null;
            IReadOnlyDictionary<int, Matrix4x4>? outsideParents = null;
            IReadOnlyDictionary<int, float> morphWeights = EmptyPluginMorphWeights;
            IReadOnlyDictionary<int, bool> ikOverrides = EmptyPluginIkOverrides;

            if (pmx is not null && actor is not null)
            {
                (boneWorlds, outsideParents, morphWeights, ikOverrides) = ResolveActorEvaluation(obj.Id);
            }

            var matSnapshots = BuildMaterialSnapshots(obj, pmx, profile, guessMaterialRoles);
            var boneSnapshots = BuildBoneSnapshots(pmx, actor, boneWorlds, outsideParents, ikOverrides, activeBoneDrafts);
            var morphSnapshots = BuildMorphSnapshots(pmx, actor, morphWeights, activeMorphDrafts);

            modelSnapshots[i] = new ModelSnapshot(
                obj.Id,
                obj.Name,
                obj.SourcePath,
                (WorkspaceModelRole)purpose.Role,
                purpose.EnvironmentIndoor,
                obj.Position,
                obj.Rotation,
                obj.Scale,
                visible,
                actor?.IkEnabled ?? true,
                actor?.MorphsEnabled ?? true,
                actor?.PhysicsEnabled ?? true,
                styleOverride,
                matSnapshots,
                boneSnapshots,
                morphSnapshots,
                drafts);
        }

        CameraSnapshot? activeCamDraft = !isPlaying && hasCameraDraftOverride
            ? cameraDraftOverride
            : (!isPlaying && hostBridge is not null ? hostBridge.CaptureCameraDraft() : null);
        LightSnapshot? activeLightDraft = !isPlaying && hasLightDraftOverride
            ? lightDraftOverride
            : (!isPlaying && hostBridge is not null ? hostBridge.CaptureMainLightDraft() : null);
        SelfShadowSnapshot? activeShadowDraft = !isPlaying && hasShadowDraftOverride
            ? shadowDraftOverride
            : (!isPlaying && hostBridge is not null ? hostBridge.CaptureSelfShadowDraft() : null);

        var (cameraSnap, mainLightSnap, shadowSnap) = EvaluateScenePoses(
            sceneMotion?.Motion,
            pmmControls,
            currentFrame,
            activeCamDraft,
            activeLightDraft,
            activeShadowDraft);

        var nativeLights = lighting.Lights.Select(static l => new NativeLightSnapshot(
            l.Id,
            l.Name,
            (NativeLightKind)l.Kind,
            l.Position,
            l.Rotation,
            l.Color,
            l.Intensity,
            l.Range,
            l.InnerConeRadians,
            l.OuterConeRadians,
            l.Enabled,
            l.CastShadows,
            l.GroupId,
            l.Parent?.ObjectId,
            l.Parent?.BoneIndex,
            l.Receivers is null ? NativeLightReceiverMode.All : (NativeLightReceiverMode)l.Receivers.Mode,
            l.Receivers?.ObjectIds is null ? null : Array.AsReadOnly(l.Receivers.ObjectIds.ToArray()),
            l.AreaSize,
            l.AimDistance)).ToArray();

        var lightGroups = lighting.Groups.Select(static g => new LightGroupSnapshot(
            g.Id,
            g.Name,
            g.Enabled,
            g.Intensity)).ToArray();

        var lightingSettings = new LightingSettingsSnapshot(
            lighting.Settings.EnvironmentStrength,
            lighting.Settings.ExposureEv);

        var styleOverridesDict = new ReadOnlyDictionary<Guid, string>(
            styles.ModelOverrides.ToDictionary(static p => p.Key, static p => p.Value.StableId));
        var styleGlobalsDict = new ReadOnlyDictionary<string, StyleMaterialBindingData>(
            styleGlobals.ToDictionary(
                static p => p.Key,
                static p => D3D12StylePluginAdapter.DetachBindingData(p.Value),
                StringComparer.Ordinal));
        var styleState = new StyleStateSnapshot(
            styles.DefaultStyle.StableId,
            guessMaterialRoles,
            styleOverridesDict,
            styleGlobalsDict);

        var postEntries = postProcess.Select(entry =>
        {
            bool missing = !string.IsNullOrWhiteSpace(entry.EffectId)
                && (pluginService is null || !pluginService.HasPostProcessEffect(entry.EffectId));
            return new PostProcessEntrySnapshot(
                entry.EffectId,
                entry.Enabled,
                entry.Parameters is null ? null : D3D12StylePluginAdapter.DetachBindingData(entry.Parameters),
                missing);
        }).ToArray();

        bool skyMissing = sky.Enabled && !string.IsNullOrWhiteSpace(sky.EnvironmentId)
            && (pluginService is null || !pluginService.HasSkyEnvironment(sky.EnvironmentId));
        var skySnap = new SkyEnvironmentStateSnapshot(
            sky.Enabled,
            sky.EnvironmentId,
            sky.Parameters is null ? null : D3D12StylePluginAdapter.DetachBindingData(sky.Parameters),
            skyMissing);

        var sceneSnap = new ContractSceneSnapshot(
            Array.AsReadOnly(modelSnapshots),
            cameraSnap,
            mainLightSnap,
            shadowSnap,
            Array.AsReadOnly(nativeLights),
            Array.AsReadOnly(lightGroups),
            lightingSettings,
            styleState,
            Array.AsReadOnly(postEntries),
            skySnap);

        var settingsSnap = new ProjectSettingsSnapshot(
            settings.Width,
            settings.Height,
            settings.FpsNumerator,
            settings.FpsDenominator,
            (WorkspacePhysicsBackend)settings.Physics.Backend,
            settings.Physics.SharedWorld,
            settings.Physics.CoupledSoftBodies,
            settings.Physics.Gravity,
            settings.Physics.GroundEnabled,
            settings.SelfShadowEnabled,
            settings.GroundShadowEnabled,
            settings.OutlineEnabled,
            settings.Background);

        var playbackSnap = new PlaybackSnapshot(
            currentFrame,
            durationFrames,
            isPlaying,
            settings.FpsNumerator,
            settings.FpsDenominator);

        return new WorkspaceSnapshot(
            docId,
            projectPath,
            isDirty,
            session is not null || stagedEdit is not null,
            engineMode,
            sceneSnap,
            settingsSnap,
            selection,
            playbackSnap);
    }

    private static uint ComputeDurationFrames(IReadOnlyList<SceneActorMotion> motions, VmdMotion? sceneMotion, ScenePmmControlState? pmm)
    {
        uint max = pmm?.DurationFrames ?? 0;
        if (sceneMotion is not null)
        {
            foreach (var k in sceneMotion.CameraKeyframes) max = Math.Max(max, k.Frame);
            foreach (var k in sceneMotion.LightKeyframes) max = Math.Max(max, k.Frame);
            foreach (var k in sceneMotion.SelfShadowKeyframes) max = Math.Max(max, k.Frame);
        }
        foreach (var actor in motions)
        {
            foreach (var k in actor.Motion.BoneKeyframes) max = Math.Max(max, k.Frame);
            foreach (var k in actor.Motion.MorphKeyframes) max = Math.Max(max, k.Frame);
            foreach (var k in actor.Motion.IkKeyframes) max = Math.Max(max, k.Frame);
        }
        return max;
    }

    private static bool EvaluateActorVisibility(SceneActorMotion? actor, double frame)
    {
        if (actor is null)
            return true;
        var motion = actor.Detachment?.Filter(actor.Motion) ?? actor.Motion;
        if (motion.IkKeyframes.Count == 0)
            return true;
        bool visible = true;
        uint bestFrame = 0;
        bool found = false;
        foreach (var key in motion.IkKeyframes)
        {
            if (key.Frame <= frame && (!found || key.Frame >= bestFrame))
            {
                bestFrame = key.Frame;
                visible = key.Visible;
                found = true;
            }
        }
        return visible;
    }

    private static IReadOnlyList<MaterialSnapshot> BuildMaterialSnapshots(
        EditableSceneObject obj,
        PmxModel? pmx,
        D3D12MaterialBindingProfile? profile,
        bool guessMaterialRoles)
    {
        var rowMap = profile?.Materials.ToDictionary(static r => r.LocalMaterialIndex);
        var outlineMap = profile?.OutlineWidths.ToDictionary(static o => o.LocalMaterialIndex, static o => o.Scale);

        if (pmx is not null)
        {
            var result = new MaterialSnapshot[pmx.Materials.Count];
            for (int i = 0; i < pmx.Materials.Count; i++)
            {
                var mat = pmx.Materials[i];
                D3D12MaterialBindingProfileRow? row = null;
                rowMap?.TryGetValue(i, out row);
                bool explicitRole = row?.ExplicitRole ?? false;
                StyleMaterialRole resolvedRole = explicitRole
                    ? D3D12StylePluginAdapter.ToContractRole(row!.Role)
                    : (guessMaterialRoles ? RenderingStyleDefinitionBase.GuessMaterialRole(mat.Name) : StyleMaterialRole.Body);
                IReadOnlyList<StyleMaterialBindingData> bindings = row?.PluginBindings is { Count: > 0 }
                    ? Array.AsReadOnly(row.PluginBindings.Select(D3D12StylePluginAdapter.DetachBindingData).ToArray())
                    : Array.Empty<StyleMaterialBindingData>();
                StyleMaterialTreatmentParameters? treatment = row?.PmxMaterialTreatment is { } t
                    ? new StyleMaterialTreatmentParameters(t.Saturation, t.TransitionWidthScale, t.ValueContrast, t.ShadeGamma, t.HairHighlightStrength, t.HairHighlightWidth)
                    : null;
                StyleFaceEyeDefaults? faceEye = row is not null
                    ? new StyleFaceEyeDefaults(row.FaceNormalShadeStrength, row.FaceGeometricShadowStrength, row.EyeGeometricShadowStrength)
                    : null;
                float? outlineOverride = outlineMap is not null && outlineMap.TryGetValue(i, out float scale) ? scale : null;

                result[i] = new MaterialSnapshot(
                    i,
                    mat.Name,
                    mat.EnglishName,
                    mat.Diffuse,
                    mat.Specular,
                    mat.SpecularPower,
                    mat.Ambient,
                    mat.EdgeColor,
                    mat.EdgeSize,
                    mat.DrawMode.HasFlag(PmxDrawModeFlags.DrawEdge),
                    mat.DrawMode.HasFlag(PmxDrawModeFlags.BothFaces),
                    mat.TextureIndex,
                    mat.SphereTextureIndex,
                    (int)mat.SphereMode,
                    mat.ToonTextureIndex,
                    resolvedRole,
                    explicitRole,
                    bindings,
                    treatment,
                    faceEye,
                    outlineOverride);
            }
            return Array.AsReadOnly(result);
        }

        var surfaceMats = obj.Source.Surface.Snapshot.Materials;
        var surfaceBindings = obj.Source.Surface.Materials;
        var flagMats = obj.Source.Materials;
        var fallback = new MaterialSnapshot[surfaceMats.Count];
        for (int i = 0; i < surfaceMats.Count; i++)
        {
            var m = surfaceMats[i];
            var b = surfaceBindings[i];
            var f = flagMats[i];
            D3D12MaterialBindingProfileRow? row = null;
            rowMap?.TryGetValue(i, out row);
            bool explicitRole = row?.ExplicitRole ?? false;
            StyleMaterialRole resolvedRole = explicitRole
                ? D3D12StylePluginAdapter.ToContractRole(row!.Role)
                : StyleMaterialRole.Body;
            fallback[i] = new MaterialSnapshot(
                i,
                m.Name,
                string.Empty,
                m.Diffuse,
                m.Specular,
                m.Shininess,
                m.Ambient,
                Vector4.One,
                1f,
                b.DoubleSided,
                !f.SurfaceEnabled,
                m.DiffuseTexture,
                b.SphereTexture,
                (int)b.SphereMode,
                m.ToonTexture,
                resolvedRole,
                explicitRole,
                Array.Empty<StyleMaterialBindingData>());
        }
        return Array.AsReadOnly(fallback);
    }

    private static IReadOnlyList<PoseDraftSnapshot> MergeStagedHostDrafts(
        PoseDraftSnapshot[] baseDrafts,
        Guid objectId,
        PmxModel? pmx,
        int activeFrame,
        IReadOnlyDictionary<(Guid ObjectId, int BoneIndex), (bool Clear, Vector3 Translation, Quaternion Rotation)>? stagedBones,
        IReadOnlyDictionary<(Guid ObjectId, int MorphIndex), (bool Clear, float Weight)>? stagedMorphs)
    {
        bool hasBones = stagedBones is { Count: > 0 } && stagedBones.Keys.Any(k => k.ObjectId == objectId);
        bool hasMorphs = stagedMorphs is { Count: > 0 } && stagedMorphs.Keys.Any(k => k.ObjectId == objectId);
        if (!hasBones && !hasMorphs)
            return baseDrafts;

        var byFrame = new Dictionary<int, (Dictionary<int, BonePoseDraft> Bones, Dictionary<int, MorphPoseDraft> Morphs)>();
        foreach (var snap in baseDrafts)
        {
            var bMap = snap.Bones.ToDictionary(static b => b.BoneIndex);
            var mMap = snap.Morphs.ToDictionary(static m => m.MorphIndex);
            byFrame[snap.Frame] = (bMap, mMap);
        }

        if (!byFrame.TryGetValue(activeFrame, out var activeBucket))
        {
            activeBucket = (new Dictionary<int, BonePoseDraft>(), new Dictionary<int, MorphPoseDraft>());
            byFrame[activeFrame] = activeBucket;
        }

        if (hasBones)
        {
            foreach (var (key, entry) in stagedBones!)
            {
                if (key.ObjectId != objectId) continue;
                if (entry.Clear)
                {
                    activeBucket.Bones.Remove(key.BoneIndex);
                }
                else
                {
                    string name = pmx is not null && (uint)key.BoneIndex < (uint)pmx.Bones.Count
                        ? pmx.Bones[key.BoneIndex].Name
                        : $"Bone_{key.BoneIndex}";
                    activeBucket.Bones[key.BoneIndex] = new BonePoseDraft(key.BoneIndex, name, entry.Translation, Quaternion.Normalize(entry.Rotation));
                }
            }
        }

        if (hasMorphs)
        {
            foreach (var (key, entry) in stagedMorphs!)
            {
                if (key.ObjectId != objectId) continue;
                if (entry.Clear)
                {
                    activeBucket.Morphs.Remove(key.MorphIndex);
                }
                else
                {
                    string name = pmx is not null && (uint)key.MorphIndex < (uint)pmx.Morphs.Count
                        ? pmx.Morphs[key.MorphIndex].Name
                        : $"Morph_{key.MorphIndex}";
                    activeBucket.Morphs[key.MorphIndex] = new MorphPoseDraft(key.MorphIndex, name, entry.Weight);
                }
            }
        }

        var result = new List<PoseDraftSnapshot>(byFrame.Count);
        foreach (var (frame, bucket) in byFrame.OrderBy(static p => p.Key))
        {
            if (bucket.Bones.Count == 0 && bucket.Morphs.Count == 0) continue;
            result.Add(new PoseDraftSnapshot(
                objectId,
                frame,
                Array.AsReadOnly(bucket.Bones.Values.OrderBy(static b => b.BoneIndex).ToArray()),
                Array.AsReadOnly(bucket.Morphs.Values.OrderBy(static m => m.MorphIndex).ToArray())));
        }
        return Array.AsReadOnly(result.ToArray());
    }

    private static (
        IReadOnlyList<Matrix4x4>? BoneWorlds,
        IReadOnlyDictionary<int, float> MorphWeights,
        IReadOnlyDictionary<int, bool> IkOverrides)
        EvaluateActorPluginFallback(
            PmxModel pmx,
            SceneActorMotion actor,
            double currentFrame,
            IReadOnlyDictionary<int, Matrix4x4>? outsideParents = null,
            IReadOnlyDictionary<int, Mmd.Modern.Animation.OutsideParentTrackWindow>? outsideParentTrackWindows = null)
    {
        var motion = actor.Detachment?.Filter(actor.Motion) ?? actor.Motion;
        var ikMap = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int b = 0; b < pmx.Bones.Count; b++)
        {
            if (pmx.Bones[b].Flags.HasFlag(PmxBoneFlags.Ik))
                ikMap.TryAdd(pmx.Bones[b].Name, b);
        }
        var ikAdapter = new MmdIkMotionAdapter(ikMap, motion);
        var morphs = new PmxMorphAdapter(pmx);
        var materialMorphs = new PmxMaterialMorphAdapter(pmx);
        var extendedMorphs = new PmxExtendedMorphAdapter(pmx);
        var impulseMorphs = new PmxImpulseMorphAdapter(pmx);
        var morphNames = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var pair in morphs.SupportedMorphIndices) morphNames.TryAdd(pair.Key, pair.Value);
        foreach (var pair in materialMorphs.SupportedMorphIndices) morphNames.TryAdd(pair.Key, pair.Value);
        foreach (var pair in extendedMorphs.SupportedMorphIndices) morphNames.TryAdd(pair.Key, pair.Value);
        foreach (var pair in impulseMorphs.SupportedMorphIndices) morphNames.TryAdd(pair.Key, pair.Value);
        var morphMotion = new MmdMorphMotionAdapter(morphNames, motion);
        var clip = MmdBoneMotionAdapter.Convert(motion);
        uint duration = Math.Max(Math.Max(clip.DurationFrames, ikAdapter.DurationFrames), morphMotion.DurationFrames);
        double localFrame = Math.Clamp(currentFrame, 0, duration);

        var ikOverrides = ikAdapter.HasMatchedSwitches
            ? ikAdapter.Evaluate((uint)Math.Floor(localFrame))
            : EmptyPluginIkOverrides;
        var morphWeights = actor.MorphsEnabled && morphMotion.HasMatchedTracks
            ? morphMotion.Evaluate(localFrame)
            : EmptyPluginMorphWeights;

        IReadOnlyList<Matrix4x4>? boneWorlds = null;
        if (pmx.Bones.Count > 0)
        {
            try
            {
                var rigBones = new Mmd.Modern.Animation.RigBone[pmx.Bones.Count];
                for (int b = 0; b < pmx.Bones.Count; b++)
                {
                    var bone = pmx.Bones[b];
                    bool rotate = bone.Flags.HasFlag(PmxBoneFlags.AppendRotate);
                    bool translate = bone.Flags.HasFlag(PmxBoneFlags.AppendTranslate);
                    Mmd.Modern.Animation.AppendTransform? append = rotate || translate
                        ? new Mmd.Modern.Animation.AppendTransform(bone.AppendBoneIndex, bone.AppendWeight, bone.Flags.HasFlag(PmxBoneFlags.AppendLocal), rotate, translate)
                        : null;
                    Mmd.Modern.Animation.IkDefinition? ik = bone.Flags.HasFlag(PmxBoneFlags.Ik)
                        ? CreateIkDefinitionForSnapshot(bone)
                        : null;
                    rigBones[b] = new Mmd.Modern.Animation.RigBone(
                        bone.Name,
                        bone.Position,
                        bone.ParentIndex,
                        bone.DeformDepth,
                        bone.Flags.HasFlag(PmxBoneFlags.DeformAfterPhysics),
                        append,
                        ik,
                        bone.Flags.HasFlag(PmxBoneFlags.FixedAxis) ? bone.FixedAxis : null);
                }
                var rig = new Mmd.Modern.Animation.CharacterRig(
                    rigBones,
                    Array.Empty<SceneVertex>(),
                    Array.Empty<Mmd.Modern.Animation.SkinBinding>(),
                    Mmd.Modern.Animation.UnsupportedRigFeatures.None,
                    Mmd.Modern.Animation.BoneEvaluationSchedule.Mmd);
                var morphPose = actor.MorphsEnabled && morphMotion.HasMatchedTracks
                    ? morphs.Evaluate(morphWeights)
                    : null;
                var evalOptions = new Mmd.Modern.Animation.CharacterEvaluationOptions(
                    actor.IkEnabled,
                    ikOverrides.Count > 0 ? ikOverrides : null,
                    morphPose,
                    OutsideParents: outsideParents,
                    OutsideParentTrackWindows: outsideParentTrackWindows);
                boneWorlds = new Mmd.Modern.Animation.CharacterAnimator(rig, clip).SampleBoneWorldMatrices(localFrame, evalOptions);
            }
            catch (ArgumentException)
            {
                boneWorlds = null;
            }
        }

        return (boneWorlds, morphWeights, ikOverrides);
    }

    private static Mmd.Modern.Animation.IkDefinition CreateIkDefinitionForSnapshot(PmxBone bone)
    {
        float angle = bone.IkLimit * 0.25f;
        int iterations = bone.IkIterationCount;
        if (angle != 0f)
            iterations = Math.Max(iterations, (int)MathF.Min(360f, 3.141592025756836f / angle));
        var links = bone.IkLinks.Select(static link => new Mmd.Modern.Animation.IkLinkDefinition(
            link.BoneIndex,
            link.EnableLimit ? link.LimitMin : null,
            link.EnableLimit ? link.LimitMax : null)).ToArray();
        return new Mmd.Modern.Animation.IkDefinition(bone.IkTargetBoneIndex, iterations, angle, links);
    }

    private static Quaternion SafeQuaternionFromMatrix(Matrix4x4 matrix)
    {
        var q = Quaternion.CreateFromRotationMatrix(matrix);
        float lenSq = q.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-12f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }

    private static IReadOnlyList<BoneSnapshot> BuildBoneSnapshots(
        PmxModel? pmx,
        SceneActorMotion? actor,
        IReadOnlyList<Matrix4x4>? boneWorlds,
        IReadOnlyDictionary<int, Matrix4x4>? outsideParents,
        IReadOnlyDictionary<int, bool>? ikOverrides,
        IReadOnlyDictionary<int, BonePoseDraft>? activeBoneDrafts)
    {
        if (pmx is null) return Array.Empty<BoneSnapshot>();
        var keyCounts = actor?.Motion.BoneKeyframes
            .GroupBy(static k => k.BoneName, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.Ordinal);
        bool hasWorlds = boneWorlds is not null && boneWorlds.Count == pmx.Bones.Count;
        var result = new BoneSnapshot[pmx.Bones.Count];
        for (int i = 0; i < pmx.Bones.Count; i++)
        {
            var b = pmx.Bones[i];
            int count = keyCounts is not null && keyCounts.TryGetValue(b.Name, out int c) ? c : 0;

            Vector3 currentTranslation = Vector3.Zero;
            Quaternion currentRotation = Quaternion.Identity;
            if (hasWorlds)
            {
                int parent = b.ParentIndex;
                Vector3 localRest = (uint)parent < (uint)pmx.Bones.Count
                    ? b.Position - pmx.Bones[parent].Position
                    : b.Position;
                Matrix4x4 localMatrix;
                bool hasLocal = false;
                if (outsideParents is not null && outsideParents.TryGetValue(i, out var external) && Matrix4x4.Invert(external, out var invExternal))
                {
                    localMatrix = boneWorlds![i] * invExternal;
                    localMatrix.Translation += localRest;
                    hasLocal = true;
                }
                else if (parent < 0)
                {
                    if (outsideParents is not null && outsideParents.TryGetValue(-1, out var modelParent) && Matrix4x4.Invert(modelParent, out var invModelParent))
                        localMatrix = boneWorlds![i] * invModelParent;
                    else
                        localMatrix = boneWorlds![i];
                    hasLocal = true;
                }
                else if ((uint)parent < (uint)boneWorlds!.Count && Matrix4x4.Invert(boneWorlds[parent], out var invParent))
                {
                    localMatrix = boneWorlds[i] * invParent;
                    hasLocal = true;
                }
                else
                {
                    localMatrix = Matrix4x4.Identity;
                }

                if (hasLocal)
                {
                    var delta = localMatrix.Translation - localRest;
                    if (float.IsFinite(delta.X) && float.IsFinite(delta.Y) && float.IsFinite(delta.Z))
                        currentTranslation = delta;
                    currentRotation = SafeQuaternionFromMatrix(localMatrix);
                }
            }

            if (activeBoneDrafts is not null && activeBoneDrafts.TryGetValue(i, out var boneDraft))
            {
                currentTranslation = boneDraft.Translation;
                currentRotation = boneDraft.Rotation;
            }

            bool? ikOverride = b.Flags.HasFlag(PmxBoneFlags.Ik) && ikOverrides is not null && ikOverrides.TryGetValue(i, out bool ov)
                ? ov
                : null;

            result[i] = new BoneSnapshot(
                i,
                b.Name,
                b.EnglishName,
                b.ParentIndex,
                b.Position,
                b.Flags.HasFlag(PmxBoneFlags.AllowRotate),
                b.Flags.HasFlag(PmxBoneFlags.AllowTranslate),
                b.Flags.HasFlag(PmxBoneFlags.Ik),
                b.Flags.HasFlag(PmxBoneFlags.Visible),
                currentTranslation,
                currentRotation,
                ikOverride,
                count);
        }
        return Array.AsReadOnly(result);
    }

    private static IReadOnlyList<MorphSnapshot> BuildMorphSnapshots(
        PmxModel? pmx,
        SceneActorMotion? actor,
        IReadOnlyDictionary<int, float>? morphWeights,
        IReadOnlyDictionary<int, float>? activeMorphDrafts)
    {
        if (pmx is null) return Array.Empty<MorphSnapshot>();
        var keyCounts = actor?.Motion.MorphKeyframes
            .GroupBy(static k => k.MorphName, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.Count(), StringComparer.Ordinal);
        var result = new MorphSnapshot[pmx.Morphs.Count];
        for (int i = 0; i < pmx.Morphs.Count; i++)
        {
            var m = pmx.Morphs[i];
            int count = keyCounts is not null && keyCounts.TryGetValue(m.Name, out int c) ? c : 0;
            float weight = morphWeights is not null && morphWeights.TryGetValue(i, out float w) ? w : 0f;
            if (activeMorphDrafts is not null && activeMorphDrafts.TryGetValue(i, out float draftWeight))
                weight = draftWeight;
            result[i] = new MorphSnapshot(
                i,
                m.Name,
                m.EnglishName,
                m.ControlPanel,
                (byte)m.Type,
                weight,
                count);
        }
        return Array.AsReadOnly(result);
    }

    private static IReadOnlyList<PoseDraftSnapshot> ConvertRecoveryActorDrafts(EditorRecoveryActorState state, PmxModel? pmx)
    {
        var byFrame = new Dictionary<int, (List<BonePoseDraft> Bones, List<MorphPoseDraft> Morphs)>();
        foreach (var bone in state.Bones)
        {
            int frame = bone.Frame ?? 0;
            if (!byFrame.TryGetValue(frame, out var bucket))
                byFrame[frame] = bucket = ([], []);
            string name = pmx is not null && (uint)bone.Index < (uint)pmx.Bones.Count ? pmx.Bones[bone.Index].Name : $"Bone_{bone.Index}";
            var trans = new Vector3((float)(bone.X ?? 0m), (float)(bone.Y ?? 0m), (float)(bone.Z ?? 0m));
            var rot = bone.RotationEdited
                ? Quaternion.CreateFromYawPitchRoll(
                    (float)((bone.Yaw ?? 0m) * (decimal)MathF.PI / 180m),
                    (float)((bone.Pitch ?? 0m) * (decimal)MathF.PI / 180m),
                    (float)((bone.Roll ?? 0m) * (decimal)MathF.PI / 180m))
                : bone.SampledRotation;
            bucket.Bones.Add(new BonePoseDraft(bone.Index, name, trans, rot));
        }
        foreach (var morph in state.Morphs)
        {
            int frame = morph.Frame ?? 0;
            if (!byFrame.TryGetValue(frame, out var bucket))
                byFrame[frame] = bucket = ([], []);
            string name = pmx is not null && (uint)morph.Index < (uint)pmx.Morphs.Count ? pmx.Morphs[morph.Index].Name : $"Morph_{morph.Index}";
            bucket.Morphs.Add(new MorphPoseDraft(morph.Index, name, (float)(morph.Weight ?? 0m)));
        }

        return byFrame.OrderBy(static p => p.Key)
            .Select(p => new PoseDraftSnapshot(state.ObjectId, p.Key, Array.AsReadOnly(p.Value.Bones.ToArray()), Array.AsReadOnly(p.Value.Morphs.ToArray())))
            .ToArray();
    }

    private static (CameraSnapshot Camera, LightSnapshot Light, SelfShadowSnapshot SelfShadow) EvaluateScenePoses(
        VmdMotion? sceneMotion,
        ScenePmmControlState? pmmControls,
        double frame,
        CameraSnapshot? cameraDraft = null,
        LightSnapshot? lightDraft = null,
        SelfShadowSnapshot? shadowDraft = null)
    {
        CameraSnapshot camSnap;
        LightSnapshot lightSnap;
        SelfShadowSnapshot shadowSnap;

        if (sceneMotion is null && pmmControls is null)
        {
            camSnap = new CameraSnapshot(new Vector3(0f, 10f, 0f), Vector3.Zero, -45f, 30f, true);
            lightSnap = new LightSnapshot(new Vector3(0.6f, 0.6f, 0.6f), new Vector3(-0.5f, -1f, 0.5f));
            shadowSnap = new SelfShadowSnapshot(0, 0f);
        }
        else
        {
            var tracks = sceneMotion is not null ? new VmdSceneTracks(sceneMotion) : null;
            var camOpt = tracks?.CameraAt(frame) ?? pmmControls?.CameraAt(frame);
            var lightOpt = tracks?.LightAt(frame);
            var shadow = tracks?.SelfShadowAt(frame);
            var parent = pmmControls?.CameraParentAt(frame);

            camSnap = camOpt is { } cam
                ? new CameraSnapshot(
                    cam.LookAt,
                    cam.Angle,
                    cam.Distance,
                    cam.Fov,
                    cam.Perspective,
                    parent?.ObjectId,
                    parent?.BoneIndex ?? (cam.ParentModelIndex >= 0 ? cam.ParentBoneIndex : null),
                    cam.IgnoreParentRotation,
                    cam.ViewOffset)
                : new CameraSnapshot(new Vector3(0f, 10f, 0f), Vector3.Zero, -45f, 30f, true);

            lightSnap = lightOpt is { } light
                ? new LightSnapshot(light.Color, light.Direction)
                : new LightSnapshot(new Vector3(0.6f, 0.6f, 0.6f), new Vector3(-0.5f, -1f, 0.5f));
            shadowSnap = shadow is { } s ? new SelfShadowSnapshot(s.Mode, s.Distance) : new SelfShadowSnapshot(0, 0f);
        }

        if (cameraDraft is not null) camSnap = cameraDraft;
        if (lightDraft is not null) lightSnap = lightDraft;
        if (shadowDraft is not null) shadowSnap = shadowDraft;
        return (camSnap, lightSnap, shadowSnap);
    }

    private static ActorMotionSnapshot BuildActorMotionSnapshot(SceneActorMotion actor)
    {
        var bones = actor.Motion.BoneKeyframes.Select(static k => new BoneKeyframeData(
            k.BoneName,
            k.Frame,
            k.Translation,
            k.Rotation,
            k.Interpolation.ToArray())).ToArray();

        var morphs = actor.Motion.MorphKeyframes.Select(static k => new MorphKeyframeData(
            k.MorphName,
            k.Frame,
            k.Weight)).ToArray();

        var iks = actor.Motion.IkKeyframes.Select(static k => new IkKeyframeData(
            k.Frame,
            k.Visible,
            k.Switches.Count == 0
                ? null
                : new ReadOnlyDictionary<string, bool>(k.Switches.ToDictionary(static s => s.BoneName, static s => s.Enabled, StringComparer.Ordinal)))).ToArray();

        return new ActorMotionSnapshot(
            actor.ObjectId,
            actor.Model.Name,
            Array.AsReadOnly(bones),
            Array.AsReadOnly(morphs),
            Array.AsReadOnly(iks));
    }

    private static SceneTracksSnapshot BuildSceneTracksSnapshot(VmdMotion? sceneMotion, ScenePmmControlState? pmmControls)
    {
        if (sceneMotion is null)
        {
            return new SceneTracksSnapshot(
                Array.Empty<CameraKeyframeData>(),
                Array.Empty<LightKeyframeData>(),
                Array.Empty<SelfShadowKeyframeData>());
        }

        var cams = sceneMotion.CameraKeyframes.Select(k =>
        {
            var parent = pmmControls?.CameraParentAt(k.Frame);
            return new CameraKeyframeData(
                k.Frame,
                k.Interest,
                k.Rotation,
                k.Distance,
                k.ViewAngle,
                k.Perspective,
                parent?.ObjectId,
                parent?.BoneIndex,
                false,
                Vector2.Zero,
                k.Interpolation.ToArray());
        }).ToArray();

        var lights = sceneMotion.LightKeyframes.Select(static k => new LightKeyframeData(
            k.Frame,
            k.Color,
            k.Direction)).ToArray();

        var shadows = sceneMotion.SelfShadowKeyframes.Select(static k => new SelfShadowKeyframeData(
            k.Frame,
            k.Mode,
            k.Distance)).ToArray();

        return new SceneTracksSnapshot(
            Array.AsReadOnly(cams),
            Array.AsReadOnly(lights),
            Array.AsReadOnly(shadows));
    }

    private static PostProcessEntryConfig DetachPostProcessEntry(PostProcessEntryConfig entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.EffectId);
        return new PostProcessEntryConfig(
            entry.EffectId,
            entry.Enabled,
            entry.Parameters is null ? null : D3D12StylePluginAdapter.DetachBindingData(entry.Parameters));
    }

    private static SkyEnvironmentConfig DetachSkyEnvironment(SkyEnvironmentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new SkyEnvironmentConfig(
            config.Enabled,
            config.EnvironmentId,
            config.Parameters is null ? null : D3D12StylePluginAdapter.DetachBindingData(config.Parameters));
    }

    private void PublishPluginEditEvents(
        Guid docId,
        bool sceneMutated,
        Guid? sceneObjectId,
        string sceneChangeKind,
        bool materialMutated,
        Guid? materialObjectId,
        int? materialIndex,
        string? styleId,
        bool lightingMutated,
        Guid? lightId,
        Guid? groupId,
        bool animationMutated,
        Guid? animObjectId,
        string animChangeKind,
        bool selectionMutated)
    {
        var bus = PluginService?.EventBus;
        if (bus is null) return;
        var now = DateTimeOffset.UtcNow;

        if (sceneMutated)
            bus.Publish(new SceneChangedEvent(now, docId, sceneChangeKind, sceneObjectId));
        if (materialMutated)
            bus.Publish(new MaterialChangedEvent(now, docId, materialObjectId ?? Guid.Empty, materialIndex, styleId));
        if (lightingMutated)
            bus.Publish(new LightingChangedEvent(now, docId, lightId, groupId));
        if (animationMutated)
            bus.Publish(new AnimationChangedEvent(now, docId, animObjectId, animChangeKind));
        if (selectionMutated)
            bus.Publish(new SelectionChangedEvent(now, CaptureSelectionSummary()));
    }

    private sealed class ScopedWorkspaceService(EditorProjectWorkspace workspace, PluginServiceScope scope) : IWorkspaceService
    {
        private void RequireCapability(string capabilityId)
        {
            if (!scope.GrantedCapabilities.Contains(capabilityId))
                throw new UnauthorizedAccessException($"Plugin '{scope.PluginId}' does not declare capability '{capabilityId}'.");
        }

        public Task<WorkspaceSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return workspace.CaptureWorkspaceSnapshotAsync(cancellationToken);
        }

        public Task<ActorMotionSnapshot> GetActorMotionAsync(Guid objectId, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return workspace.CaptureActorMotionAsync(objectId, cancellationToken);
        }

        public Task<SceneTracksSnapshot> GetSceneTracksAsync(CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            RequireCapability(PluginCapabilities.WorkspaceRead);
            return workspace.CaptureSceneTracksAsync(cancellationToken);
        }

        public async Task SeekAsync(double frame, bool runPhysicsPreRoll = true, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            if (!double.IsFinite(frame) || frame < 0 || frame > uint.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(frame), "Seek frame must be finite and nonnegative.");

            await workspace.ExecuteOnUiOwnerAsync<object?>(async () =>
            {
                await workspace.editGate.WaitAsync(cancellationToken);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (workspace.HostBridge is { } bridge)
                    {
                        await bridge.SeekAsync(frame, runPhysicsPreRoll, cancellationToken);
                    }
                    else
                    {
                        double targetFrame = Math.Floor(frame);
                        double previousFrame = workspace.headlessCurrentFrame;
                        if (workspace.Session is { } session)
                        {
                            if (!runPhysicsPreRoll && session.RequiresPhysicsPreRoll)
                                session.SeekWithoutPhysicsPreRoll(targetFrame, cancellationToken);
                            else
                                session.Seek(targetFrame, cancellationToken);
                        }
                        double actualFrame = workspace.Session?.CurrentFrame ?? targetFrame;
                        workspace.headlessCurrentFrame = actualFrame;
                        if (Math.Abs(actualFrame - previousFrame) >= 1e-6)
                            workspace.ClearHeadlessSceneDrafts();
                        workspace.PluginService?.EventBus.Publish(new FrameChangedEvent(
                            DateTimeOffset.UtcNow,
                            actualFrame,
                            workspace.Session?.DurationFrames ?? 0,
                            workspace.headlessIsPlaying));
                    }
                    workspace.InvalidateWorkspaceSnapshot();
                    workspace.PluginService?.EventBus.Publish(new PlaybackStateChangedEvent(
                        DateTimeOffset.UtcNow,
                        workspace.HostBridge?.IsPlaying ?? workspace.headlessIsPlaying,
                        workspace.HostBridge?.CurrentFrame ?? workspace.headlessCurrentFrame));
                    return null;
                }
                finally
                {
                    workspace.editGate.Release();
                }
            }, cancellationToken).ConfigureAwait(false);
        }

        public Task<WorkspaceEditResult> EditAsync(
            string undoDescription,
            Func<IWorkspaceTransaction, ValueTask> action,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(workspace.disposed, workspace);
            ArgumentException.ThrowIfNullOrWhiteSpace(undoDescription);
            ArgumentNullException.ThrowIfNull(action);

            if (workspace.inPluginTransaction.Value)
                throw new InvalidOperationException("Nested EditAsync transactions are not supported.");

            return workspace.ExecuteOnUiOwnerAsync(async () =>
            {
                await workspace.editGate.WaitAsync(cancellationToken);
                SceneProjectSession? candidateNewSession = null;
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    workspace.inPluginTransaction.Value = true;

                    var tx = new StagedTransaction(workspace, scope, cancellationToken);
                    await action(tx);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (!tx.HasAnyMutation)
                        return new WorkspaceEditResult(true, null, workspace.pluginEditRevision);

                    // Pre-commit validation BEFORE mutating Session or creating candidateNewSession (F11-C2)
                    if (!tx.RemoveAllModels && tx.MappingsMutated)
                    {
                        var validationEdit = tx.HasSceneProjectEdits
                            ? tx.GetOrCreateStagedEdit()
                            : null;
                        var objects = validationEdit?.Composition.Objects ?? workspace.Session?.Objects;
                        if (objects is not null)
                        {
                            var styleMap = validationEdit is not null
                                ? (validationEdit.HasSupportedRenderingStyles ? validationEdit.RenderingStyles : SceneRenderingStyles.Default)
                                : (workspace.Session is { HasSupportedRenderingStyles: true } s ? s.RenderingStyles : SceneRenderingStyles.Default);
                            foreach (var obj in objects)
                            {
                                if (!tx.StagedMappings.TryGetValue(obj.Id, out var profile)) continue;
                                var activeStyle = styleMap.ModelOverrides.GetValueOrDefault(obj.Id, styleMap.DefaultStyle);
                                var selectedPreset = workspace.PresetCatalog.Find(activeStyle.StableId);
                                if (selectedPreset.IsAvailable && selectedPreset.Definition is not null)
                                    _ = D3D12MaterialBindingProfileResolver.Resolve(profile, obj.Source, obj.Id, selectedPreset.Definition.PipelineId, workspace.StyleCatalog);
                            }
                        }
                    }

                    var beforeMappings = workspace.SnapshotMappings();
                    var beforeMetadata = workspace.ProjectMetadata;
                    bool beforeGuess = workspace.GuessMaterialRoles;
                    var beforeStyleGlobals = workspace.SnapshotStyleGlobals();
                    var beforePostProcess = workspace.postProcessStack.ToArray();
                    var beforeSky = workspace.skyEnvironment;
                    var beforeSelection = workspace.HostBridge?.CaptureSelection() ?? workspace.headlessSelection;
                    var beforeHeadlessDrafts = workspace.OpenedPoseDrafts;
                    var beforeHeadlessCam = workspace.headlessCameraDraft;
                    var beforeHeadlessLight = workspace.headlessMainLightDraft;
                    var beforeHeadlessShadow = workspace.headlessSelfShadowDraft;
                    var preparedHostDraftApplies = tx.HostDraftActions.Count > 0
                        ? tx.PrepareHostDraftApplies()
                        : null;
                    bool beforeDirty;
                    long beforeEditVersion;
                    lock (workspace.dirtySync)
                    {
                        beforeDirty = workspace.IsDirty;
                        beforeEditVersion = workspace.editVersion;
                    }

                    bool sessionWasNull = workspace.Session is null;
                    bool isLightingOnlySessionEdit = !sessionWasNull && tx.IsPureLightingSessionEdit;
                    bool preservePoseDrafts = (!sessionWasNull || !tx.HasSceneProjectEdits)
                        && !tx.RemoveAllModels
                        && !tx.HasNonLightingSessionOrAnimationEdits;
                    bool preserveRenderBinding = preservePoseDrafts
                        && !tx.MappingsMutated
                        && !tx.StyleChanged
                        && ReferenceEquals(workspace.RenderEngine, EditorModernRenderEngine.Instance);
                    IEditorProjectMetadata? nextMetadata = beforeMetadata;
                    SceneProjectSession? nextSession = workspace.Session;
                    SceneProjectSession.EditRollbackToken? sessionRollbackToken = null;
                    bool sessionEdited = false;

                    // Project-level StyleGlobalParameters, postProcessStack, and skyEnvironment intentionally
                    // persist across empty-scene transitions (matching EditorProjectWorkspace.RemoveModel).
                    if (tx.RemoveAllModels)
                    {
                        nextSession = null;
                        nextMetadata = null;
                    }
                    else if (sessionWasNull && tx.HasSceneProjectEdits)
                    {
                        var edit = tx.GetOrCreateStagedEdit();
                        if (edit.Composition.Objects.Count == 0)
                            throw new InvalidOperationException("Cannot commit a project session with zero models.");
                        var sceneMotion = edit.SceneMotion ?? SceneMotionAsset.FromMotion(new VmdMotion
                        {
                            CameraKeyframes = [new() { Frame = 0, Interest = new(0, 10, 0), Distance = -45, ViewAngle = 30 }]
                        }, "scene.vmd");
                        candidateNewSession = new SceneProjectSession(
                            edit.Composition,
                            edit.Lighting,
                            edit.Motions,
                            workspace.PhysicsProviderFactory(),
                            edit.Settings,
                            edit.OutsideParents,
                            sceneMotion,
                            edit.Media,
                            workspace.HostBridge?.CurrentFrame ?? workspace.headlessCurrentFrame,
                            cancellationToken,
                            edit.PmmControls,
                            edit.Accessories);
                        if (ReferenceEquals(workspace.RenderEngine, EditorModernRenderEngine.Instance))
                            candidateNewSession.DeferVertexSkinningToRenderer = true;
                        if (edit.HasSupportedRenderingStyles)
                            candidateNewSession.EditRenderingStyles(s =>
                            {
                                s.DefaultStyle = edit.RenderingStyles.DefaultStyle;
                                s.ModelOverrides.Clear();
                                foreach (var kv in edit.RenderingStyles.ModelOverrides)
                                    s.ModelOverrides[kv.Key] = kv.Value;
                            }, cancellationToken);
                        nextMetadata = workspace.PrepareInitialModelMetadata(candidateNewSession);
                        nextSession = candidateNewSession;
                    }
                    else if (!sessionWasNull && tx.HasSceneProjectEdits)
                    {
                        sessionRollbackToken = workspace.Session!.CaptureEditRollbackToken();
                        workspace.Session!.Edit(liveEdit =>
                        {
                            tx.ApplyToLiveEdit(liveEdit);
                            nextMetadata = workspace.PrepareObjectEditMetadata(liveEdit);
                        }, cancellationToken);
                        sessionEdited = true;
                    }

                    var beforeSession = workspace.Session;
                    var beforeRedoSnapshot = workspace.redo.ToArray();
                    bool standaloneAdded = false;
                    bool liveFieldsMutated = false;
                    bool historyRecorded = false;
                    bool markChangedFired = false;
                    bool selectionApplied = false;
                    var executedDraftReplay = new List<Action<bool>>(tx.HostDraftActions.Count);
                    SelectionSnapshot? afterSelection = null;

                    try
                    {
                        if (candidateNewSession is not null)
                        {
                            workspace.standaloneSessions.Add(candidateNewSession);
                            standaloneAdded = true;
                            candidateNewSession = null;
                        }

                        liveFieldsMutated = true;
                        workspace.Session = nextSession;
                        workspace.ProjectMetadata = nextMetadata;
                        workspace.RestoreMappings(tx.StagedMappings);
                        workspace.GuessMaterialRoles = tx.StagedGuessMaterialRoles;
                        workspace.SetPluginRenderingState(tx.StagedStyleGlobals, tx.StagedPostProcess, tx.StagedSky);

                        Action<bool>? poseDraftHistory = null;
                        if (tx.HeadlessDraftsMutated)
                        {
                            var afterHeadlessDrafts = tx.StagedHeadlessDrafts;
                            workspace.OpenedPoseDrafts = afterHeadlessDrafts;
                            poseDraftHistory = undoing => workspace.OpenedPoseDrafts = undoing ? beforeHeadlessDrafts : afterHeadlessDrafts;
                        }

                        if (workspace.HostBridge is null)
                        {
                            if (tx.CameraDraftOverrideSet)
                                workspace.headlessCameraDraft = tx.StagedCameraDraftOverride;
                            if (tx.MainLightDraftOverrideSet)
                                workspace.headlessMainLightDraft = tx.StagedMainLightDraftOverride;
                            if (tx.SelfShadowDraftOverrideSet)
                                workspace.headlessSelfShadowDraft = tx.StagedSelfShadowDraftOverride;
                            if (tx.RemoveAllModels)
                            {
                                if (!tx.CameraDraftOverrideSet) workspace.headlessCameraDraft = null;
                                if (!tx.MainLightDraftOverrideSet) workspace.headlessMainLightDraft = null;
                                if (!tx.SelfShadowDraftOverrideSet) workspace.headlessSelfShadowDraft = null;
                            }
                        }

                        var afterHeadlessCam = workspace.headlessCameraDraft;
                        var afterHeadlessLight = workspace.headlessMainLightDraft;
                        var afterHeadlessShadow = workspace.headlessSelfShadowDraft;
                        bool headlessSceneDraftsChanged = workspace.HostBridge is null
                            && (!Equals(beforeHeadlessCam, afterHeadlessCam)
                                || !Equals(beforeHeadlessLight, afterHeadlessLight)
                                || !Equals(beforeHeadlessShadow, afterHeadlessShadow));

                        Action<bool>? postRefreshDraftHistory = null;
                        if (tx.HostDraftActions.Count > 0 || headlessSceneDraftsChanged)
                        {
                            postRefreshDraftHistory = undoing =>
                            {
                                if (headlessSceneDraftsChanged)
                                {
                                    workspace.headlessCameraDraft = undoing ? beforeHeadlessCam : afterHeadlessCam;
                                    workspace.headlessMainLightDraft = undoing ? beforeHeadlessLight : afterHeadlessLight;
                                    workspace.headlessSelfShadowDraft = undoing ? beforeHeadlessShadow : afterHeadlessShadow;
                                }
                                if (executedDraftReplay.Count > 0)
                                {
                                    if (undoing)
                                    {
                                        for (int i = executedDraftReplay.Count - 1; i >= 0; i--)
                                            executedDraftReplay[i](true);
                                    }
                                    else
                                    {
                                        for (int i = 0; i < executedDraftReplay.Count; i++)
                                            executedDraftReplay[i](false);
                                    }
                                }
                            };
                        }

                        Action? extraUndo = null;
                        Action? extraRedo = null;
                        if (tx.PendingSelectionUpdate is not null)
                        {
                            extraUndo = () => workspace.RestoreSelection(beforeSelection, publishEvent: true);
                            extraRedo = () => workspace.RestoreSelection(afterSelection ?? tx.StagedSelection, publishEvent: true);
                        }

                        if (preparedHostDraftApplies is { Count: > 0 })
                            tx.CommitPreparedHostDraftActions(preparedHostDraftApplies, executedDraftReplay);

                        workspace.RecordHistory(new HistoryStep(
                            beforeSession,
                            nextSession,
                            sessionEdited,
                            beforeMappings,
                            workspace.SnapshotMappings(),
                            beforeMetadata,
                            nextMetadata,
                            PreservePoseDrafts: preservePoseDrafts,
                            PreserveRenderBinding: preserveRenderBinding,
                            GuessMaterialRolesChange: beforeGuess == workspace.GuessMaterialRoles ? null : (beforeGuess, workspace.GuessMaterialRoles),
                            PoseDraftHistory: poseDraftHistory,
                            BeforeStyleGlobals: beforeStyleGlobals,
                            AfterStyleGlobals: workspace.SnapshotStyleGlobals(),
                            BeforePostProcessStack: beforePostProcess,
                            AfterPostProcessStack: workspace.postProcessStack.ToArray(),
                            BeforeSkyEnvironment: beforeSky,
                            AfterSkyEnvironment: workspace.skyEnvironment,
                            UndoDescription: undoDescription,
                            ExtraUndo: extraUndo,
                            ExtraRedo: extraRedo,
                            PostRefreshDraftHistory: postRefreshDraftHistory));
                        historyRecorded = true;

                        workspace.pluginEditRevision++;
                        markChangedFired = true;
                        workspace.MarkChanged(
                            preservePoseDrafts: preservePoseDrafts,
                            preserveRenderBinding: preserveRenderBinding,
                            suppressSelectionEvent: true);

                        if (tx.PendingSelectionUpdate is { } selUpdate)
                        {
                            selectionApplied = true;
                            if (workspace.HostBridge is { } bridge)
                                bridge.ApplySelection(selUpdate, publishEvent: false);
                            else
                                workspace.headlessSelection = tx.StagedSelection;
                            afterSelection = workspace.HostBridge?.CaptureSelection() ?? workspace.headlessSelection;
                        }

                        if (tx.StyleChanged)
                            workspace.StartShaderPrewarm();

                        bool selectionMutated = tx.PendingSelectionUpdate is not null
                            || (workspace.HostBridge is { } hostBridge
                                && !SelectionSnapshotsEqual(beforeSelection, hostBridge.CaptureSelection()));

                        workspace.PublishPluginEditEvents(
                            workspace.DocumentId,
                            tx.SceneMutated,
                            tx.LastSceneObjectId,
                            tx.LastSceneChangeKind,
                            tx.MaterialMutated,
                            tx.LastMaterialObjectId,
                            tx.LastMaterialIndex,
                            tx.LastStyleId,
                            tx.LightingMutated,
                            tx.LastLightId,
                            tx.LastGroupId,
                            tx.AnimationMutated,
                            tx.LastAnimationObjectId,
                            tx.LastAnimationChangeKind,
                            selectionMutated);

                        return new WorkspaceEditResult(true, null, workspace.pluginEditRevision);
                    }
                    catch
                    {
                        if (historyRecorded)
                        {
                            workspace.pluginEditRevision--;
                            if (workspace.undo.Count > 0) workspace.undo.Pop();
                            workspace.redo.Clear();
                            for (int i = beforeRedoSnapshot.Length - 1; i >= 0; i--)
                                workspace.redo.Push(beforeRedoSnapshot[i]);
                        }
                        if (sessionEdited)
                        {
                            try { beforeSession!.RollbackLastEdit(sessionRollbackToken!, CancellationToken.None); } catch { }
                        }
                        if (liveFieldsMutated)
                        {
                            workspace.Session = beforeSession;
                            workspace.ProjectMetadata = beforeMetadata;
                            workspace.RestoreMappings(beforeMappings);
                            workspace.GuessMaterialRoles = beforeGuess;
                            workspace.SetPluginRenderingState(beforeStyleGlobals, beforePostProcess, beforeSky);
                            workspace.OpenedPoseDrafts = beforeHeadlessDrafts;
                            workspace.headlessCameraDraft = beforeHeadlessCam;
                            workspace.headlessMainLightDraft = beforeHeadlessLight;
                            workspace.headlessSelfShadowDraft = beforeHeadlessShadow;
                        }
                        if (standaloneAdded && nextSession is not null)
                        {
                            workspace.standaloneSessions.Remove(nextSession);
                            try { nextSession.Dispose(); } catch { }
                        }
                        if (markChangedFired)
                        {
                            try
                            {
                                workspace.MarkChanged(
                                    preservePoseDrafts: preservePoseDrafts,
                                    preserveRenderBinding: preserveRenderBinding,
                                    suppressSelectionEvent: true);
                            }
                            catch { }
                        }
                        for (int i = executedDraftReplay.Count - 1; i >= 0; i--)
                        {
                            try { executedDraftReplay[i](true); } catch { }
                        }
                        if (selectionApplied)
                        {
                            try { workspace.RestoreSelection(beforeSelection, publishEvent: false); } catch { }
                        }
                        if (markChangedFired)
                        {
                            lock (workspace.dirtySync)
                            {
                                workspace.IsDirty = beforeDirty;
                                workspace.editVersion = beforeEditVersion;
                            }
                        }
                        throw;
                    }
                }
                catch (OperationCanceledException)
                {
                    candidateNewSession?.Dispose();
                    throw;
                }
                catch (UnauthorizedAccessException)
                {
                    candidateNewSession?.Dispose();
                    throw;
                }
                catch (ObjectDisposedException)
                {
                    candidateNewSession?.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    candidateNewSession?.Dispose();
                    return new WorkspaceEditResult(false, ex.Message, workspace.pluginEditRevision);
                }
                finally
                {
                    workspace.inPluginTransaction.Value = false;
                    workspace.editGate.Release();
                }
            }, cancellationToken);
        }
    }

    private sealed class StagedTransaction : IWorkspaceTransaction
    {
        private readonly EditorProjectWorkspace workspace;
        private readonly PluginServiceScope scope;
        private readonly CancellationToken cancellationToken;
        private SceneProjectEdit? stagedEdit;
        private bool sceneProjectEdited;
        private bool nonLightingSessionMutated;
        private bool snapshotDirty = true;
        private WorkspaceSnapshot? txSnapshot;

        public Dictionary<Guid, D3D12MaterialBindingProfile> StagedMappings { get; }
        public bool StagedGuessMaterialRoles { get; private set; }
        public Dictionary<string, StyleMaterialBindingData> StagedStyleGlobals { get; }
        public List<PostProcessEntryConfig> StagedPostProcess { get; }
        public SkyEnvironmentConfig StagedSky { get; private set; }
        public SelectionSnapshot StagedSelection { get; private set; }
        public SelectionUpdate? PendingSelectionUpdate { get; private set; }
        public EditorPoseDraftPackage StagedHeadlessDrafts { get; private set; }
        public enum DraftChannelKind
        {
            Bone,
            Morph,
            Camera,
            MainLight,
            SelfShadow
        }

        public readonly record struct DraftChannelKey(DraftChannelKind Kind, Guid ObjectId, int Index);

        public List<(Guid? ObjectId, DraftChannelKey Channel, Func<Func<Action<bool>>> Prepare)> HostDraftActions { get; } = [];
        public Dictionary<(Guid ObjectId, int BoneIndex), (bool Clear, Vector3 Translation, Quaternion Rotation)> StagedHostBoneDrafts { get; } = [];
        public Dictionary<(Guid ObjectId, int MorphIndex), (bool Clear, float Weight)> StagedHostMorphDrafts { get; } = [];
        public CameraSnapshot? StagedCameraDraftOverride { get; private set; }
        public bool CameraDraftOverrideSet { get; private set; }
        public LightSnapshot? StagedMainLightDraftOverride { get; private set; }
        public bool MainLightDraftOverrideSet { get; private set; }
        public SelfShadowSnapshot? StagedSelfShadowDraftOverride { get; private set; }
        public bool SelfShadowDraftOverrideSet { get; private set; }

        public bool RemoveAllModels { get; private set; }
        public bool MappingsMutated { get; private set; }
        public bool StyleChanged { get; private set; }
        public bool HeadlessDraftsMutated { get; private set; }
        public bool SceneMutated { get; private set; }
        public Guid? LastSceneObjectId { get; private set; }
        public string LastSceneChangeKind { get; private set; } = "update";
        public bool MaterialMutated { get; private set; }
        public Guid? LastMaterialObjectId { get; private set; }
        public int? LastMaterialIndex { get; private set; }
        public string? LastStyleId { get; private set; }
        public bool LightingMutated { get; private set; }
        public Guid? LastLightId { get; private set; }
        public Guid? LastGroupId { get; private set; }
        public bool AnimationMutated { get; private set; }
        public Guid? LastAnimationObjectId { get; private set; }
        public string LastAnimationChangeKind { get; private set; } = "update";

        public bool HasSceneProjectEdits => sceneProjectEdited;
        public bool IsPureLightingSessionEdit => sceneProjectEdited && !nonLightingSessionMutated && !RemoveAllModels;
        public bool HasNonLightingSessionOrAnimationEdits =>
            nonLightingSessionMutated
            || HeadlessDraftsMutated
            || CameraDraftOverrideSet
            || MainLightDraftOverrideSet
            || SelfShadowDraftOverrideSet
            || HostDraftActions.Count > 0;
        public bool HasAnyMutation =>
            sceneProjectEdited
            || RemoveAllModels
            || MappingsMutated
            || StyleChanged
            || MaterialMutated
            || LightingMutated
            || AnimationMutated
            || HeadlessDraftsMutated
            || CameraDraftOverrideSet
            || MainLightDraftOverrideSet
            || SelfShadowDraftOverrideSet
            || HostDraftActions.Count > 0
            || PendingSelectionUpdate is not null;

        public StagedTransaction(EditorProjectWorkspace workspace, PluginServiceScope scope, CancellationToken cancellationToken)
        {
            this.workspace = workspace;
            this.scope = scope;
            this.cancellationToken = cancellationToken;
            StagedMappings = workspace.SnapshotMappings();
            StagedGuessMaterialRoles = workspace.GuessMaterialRoles;
            StagedStyleGlobals = workspace.SnapshotStyleGlobals();
            StagedPostProcess = workspace.postProcessStack.Select(DetachPostProcessEntry).ToList();
            StagedSky = DetachSkyEnvironment(workspace.skyEnvironment);
            StagedSelection = workspace.HostBridge?.CaptureSelection() ?? workspace.headlessSelection;
            StagedHeadlessDrafts = workspace.OpenedPoseDrafts;

            if (workspace.Session is { } session)
                stagedEdit = session.CreateDetachedEdit();
        }

        private void RequireCapability(string capabilityId)
        {
            if (!scope.GrantedCapabilities.Contains(capabilityId))
                throw new UnauthorizedAccessException($"Plugin '{scope.PluginId}' does not declare capability '{capabilityId}'.");
        }

        private void RequireModernEngine(string operationName)
        {
            if (workspace.ProjectFormat != EditorProjectFormat.Modern)
                throw new NotSupportedException($"{operationName} is only supported in Modern engine projects.");
        }

        public SceneProjectEdit GetOrCreateStagedEdit()
        {
            stagedEdit ??= SceneProjectEdit.CreateEmpty(new ProjectSettings { BackgroundRed = 1, BackgroundGreen = 1, BackgroundBlue = 1 });
            return stagedEdit;
        }

        public WorkspaceSnapshot Snapshot
        {
            get
            {
                RequireCapability(PluginCapabilities.WorkspaceRead);
                return StagedSnapshot;
            }
        }

        private WorkspaceSnapshot StagedSnapshot
        {
            get
            {
                if (!snapshotDirty && txSnapshot is not null)
                    return txSnapshot;

                Guid docId;
                lock (workspace.dirtySync) docId = workspace.documentId;
                double frame = workspace.HostBridge?.CurrentFrame ?? (workspace.Session?.CurrentFrame ?? workspace.headlessCurrentFrame);
                bool playing = workspace.HostBridge?.IsPlaying ?? workspace.headlessIsPlaying;
                string engineMode = workspace.ProjectFormat == EditorProjectFormat.Modern ? "Modern" : "Classic";

                CameraSnapshot? effectiveCamDraft = CameraDraftOverrideSet
                    ? StagedCameraDraftOverride
                    : (workspace.HostBridge is not null ? workspace.HostBridge.CaptureCameraDraft() : workspace.headlessCameraDraft);
                LightSnapshot? effectiveLightDraft = MainLightDraftOverrideSet
                    ? StagedMainLightDraftOverride
                    : (workspace.HostBridge is not null ? workspace.HostBridge.CaptureMainLightDraft() : workspace.headlessMainLightDraft);
                SelfShadowSnapshot? effectiveShadowDraft = SelfShadowDraftOverrideSet
                    ? StagedSelfShadowDraftOverride
                    : (workspace.HostBridge is not null ? workspace.HostBridge.CaptureSelfShadowDraft() : workspace.headlessSelfShadowDraft);

                SceneProjectEdit? snapshotEdit = RemoveAllModels
                    ? stagedEdit
                    : (sceneProjectEdited ? GetOrCreateStagedEdit() : null);

                txSnapshot = BuildWorkspaceSnapshotCore(
                    docId,
                    workspace.ProjectPath,
                    isDirty: HasAnyMutation || workspace.IsDirty,
                    workspace.Session,
                    engineMode,
                    StagedMappings,
                    StagedGuessMaterialRoles,
                    StagedStyleGlobals,
                    StagedPostProcess,
                    StagedSky,
                    StagedSelection,
                    frame,
                    playing,
                    StagedHeadlessDrafts,
                    workspace.HostBridge,
                    workspace.PluginService,
                    snapshotEdit,
                    cameraDraftOverride: effectiveCamDraft,
                    hasCameraDraftOverride: true,
                    lightDraftOverride: effectiveLightDraft,
                    hasLightDraftOverride: true,
                    shadowDraftOverride: effectiveShadowDraft,
                    hasShadowDraftOverride: true,
                    stagedHostBoneDrafts: StagedHostBoneDrafts,
                    stagedHostMorphDrafts: StagedHostMorphDrafts);
                snapshotDirty = false;
                return txSnapshot;
            }
        }

        public void ApplyToLiveEdit(SceneProjectEdit liveEdit)
        {
            if (stagedEdit is null) return;
            if (!IsPureLightingSessionEdit)
            {
                // Reconcile composition objects: add new objects BEFORE removing deleted objects
                // so SceneCompositionEditor.Remove never encounters a transient 0-object scene.
                var liveIds = liveEdit.Composition.Objects.Select(o => o.Id).ToHashSet();
                var stagedIds = stagedEdit.Composition.Objects.Select(o => o.Id).ToHashSet();
                foreach (var obj in stagedEdit.Composition.Objects)
                {
                    if (!liveIds.Contains(obj.Id))
                    {
                        var added = liveEdit.Composition.Add(obj.Name, obj.SourcePath, obj.Role, obj.Source, obj.NameFollowsSource);
                        if (added.Id != obj.Id)
                            RebindObjectId(liveEdit, added.Id, obj);
                        liveEdit.Composition.SetTransform(obj.Id, obj.Position, obj.Rotation, obj.Scale);
                    }
                    else
                    {
                        liveEdit.Composition.SetObjectMetadata(obj.Id, obj.Name, obj.Role);
                        liveEdit.Composition.SetTransform(obj.Id, obj.Position, obj.Rotation, obj.Scale);
                    }
                }
                foreach (var id in liveIds.Where(id => !stagedIds.Contains(id)).ToArray())
                    liveEdit.RemoveObject(id);
                liveEdit.Composition.Select(stagedEdit.Composition.SelectedId);

                // Reconcile motions, outside parents, accessories & scene tracks
                liveEdit.Motions.Clear();
                liveEdit.Motions.AddRange(stagedEdit.Motions);
                liveEdit.OutsideParents.Clear();
                liveEdit.OutsideParents.AddRange(stagedEdit.OutsideParents);
                liveEdit.Accessories.Clear();
                liveEdit.Accessories.AddRange(stagedEdit.Accessories);

                // Reconcile scene motion & settings & controls & styles
                liveEdit.SceneMotion = stagedEdit.SceneMotion;
                liveEdit.Settings = stagedEdit.Settings;
                liveEdit.PmmControls = stagedEdit.PmmControls;
                if (stagedEdit.HasSupportedRenderingStyles)
                {
                    var known = stagedEdit.RenderingStyles;
                    liveEdit.SetDefaultRenderingStyle(known.DefaultStyle);
                    var currentOverrides = liveEdit.RenderingStyles.ModelOverrides.Keys.ToArray();
                    foreach (var id in currentOverrides)
                    {
                        if (!known.ModelOverrides.ContainsKey(id))
                            liveEdit.SetModelRenderingStyle(id, null);
                    }
                    foreach (var pair in known.ModelOverrides)
                        liveEdit.SetModelRenderingStyle(pair.Key, pair.Value);
                }
            }

            // Always reconcile lighting snapshot + model roles
            liveEdit.Lighting.ReplaceSnapshot(stagedEdit.Lighting.Snapshot, stagedEdit.Lighting.SelectedId);
            foreach (var rolePair in stagedEdit.Lighting.ModelRoles)
            {
                if (!liveEdit.Lighting.ModelRoles.TryGetValue(rolePair.Key, out var existingRole) || existingRole != rolePair.Value)
                    liveEdit.Lighting.SetModelRole(rolePair.Key, rolePair.Value.Role, rolePair.Value.EnvironmentIndoor, rolePair.Value.PhysicalStage);
            }
        }

        private static void RebindObjectId(SceneProjectEdit edit, Guid tempId, EditableSceneObject target)
        {
            // Composition.Add generates a random Guid; replace the trailing object cleanly by rebuilding via FromObjects if needed,
            // or since SceneProjectSession.Edit uses edit.Composition.Objects, swap via Remove + SceneCompositionEditor.FromObjects?
            // SceneCompositionEditor.objects is private, so let's instead allocate objects in AddModelAsync or keep a helper!
            // Actually, we can add an internal SetObjectWithId helper on SceneCompositionEditor, OR wait: let's check!
            edit.Composition.ReplaceObjectWithExactIdentity(tempId, target);
        }

        // --- workspace.scene ---
        public async ValueTask<ModelSnapshot> AddModelAsync(WorkspaceAddModelRequest request, CancellationToken ct = default)
        {
            RequireCapability(PluginCapabilities.WorkspaceScene);
            ArgumentNullException.ThrowIfNull(request);
            ArgumentException.ThrowIfNullOrWhiteSpace(request.SourcePath);

            var role = (ModelRole)request.Role;
            if (role == ModelRole.Unspecified) role = ModelRole.Character;
            if (role is not (ModelRole.Character or ModelRole.Environment or ModelRole.Prop))
                throw new ArgumentOutOfRangeException(nameof(request), "Invalid model role.");

            string fullPath = Path.GetFullPath(request.SourcePath);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, ct);
            var asset = await Task.Run(
                () => EditorProjectWorkspace.LoadModelAssetWithLimits(fullPath, workspace.Preferences.PmxMaxBytes, linked.Token),
                linked.Token);
            await workspace.EnsureOnUiOwnerThreadAsync();

            if (workspace.RenderEngine is EditorClassicRenderEngine classic)
                asset = classic.PrepareModelAsset(asset, fullPath, linked.Token);

            var edit = GetOrCreateStagedEdit();
            RemoveAllModels = false;
            string name = !string.IsNullOrWhiteSpace(request.Name)
                ? request.Name
                : (string.IsNullOrWhiteSpace(asset.Model.Name) ? Path.GetFileNameWithoutExtension(fullPath) : asset.Model.Name);
            var item = edit.Composition.Add(name, fullPath, role, asset.Source, nameFollowsSource: string.IsNullOrWhiteSpace(request.Name));
            var pos = request.Position ?? Vector3.Zero;
            var rot = request.Rotation ?? Quaternion.Identity;
            float scale = request.Scale;
            if (pos != Vector3.Zero || rot != Quaternion.Identity || scale != 1f)
            {
                edit.Composition.SetTransform(item.Id, pos, rot, scale);
                item = edit.Composition.Selected!;
            }

            edit.Lighting.SetModelRole(item.Key, role, role == ModelRole.Environment ? request.EnvironmentIndoor : null);
            if (role == ModelRole.Character && workspace.RenderEngine is EditorModernRenderEngine
                && scope.GrantedCapabilities.Contains(PluginCapabilities.WorkspaceLighting)
                && EditorLightPlacement.AddImportedCharacterFill(edit.Lighting, item) is Guid fillId)
            {
                LightingMutated = true;
                LastLightId = fillId;
            }
            var motion = new VmdMotion { ModelName = asset.Model.Name };
            var captured = CaptureMotion(motion, "motion.vmd", new());
            edit.Motions.Add(new SceneActorMotion(item.Id, asset.Model, captured?.Motion ?? motion, Asset: captured));

            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            SceneMutated = true;
            LastSceneObjectId = item.Id;
            LastSceneChangeKind = "add-model";
            snapshotDirty = true;

            return StagedSnapshot.Scene.Models.Single(m => m.ObjectId == item.Id);
        }

        public void RemoveModel(Guid objectId)
        {
            RequireCapability(PluginCapabilities.WorkspaceScene);
            var edit = RequireExistingEdit();
            if (!edit.Composition.Objects.Any(o => o.Id == objectId))
                throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));

            var removedFillId = SceneLightingEditor.FindImportedCharacterFill(edit.Lighting.Snapshot, objectId);
            if (edit.Composition.Objects.Count == 1)
            {
                RemoveAllModels = true;
                stagedEdit = CreateEmptyCarryoverEdit(edit);
                if (removedFillId is { } id) stagedEdit.Lighting.Remove(id);
                StagedMappings.Clear();
                MappingsMutated = true;
            }
            else
            {
                edit.RemoveObject(objectId);
                if (StagedMappings.Remove(objectId))
                    MappingsMutated = true;
            }
            PruneStagedDraftsForObject(objectId);
            if (removedFillId.HasValue)
            {
                LightingMutated = true;
                LastLightId = removedFillId;
            }

            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            SceneMutated = true;
            LastSceneObjectId = objectId;
            LastSceneChangeKind = "remove-model";
            snapshotDirty = true;
        }

        private static SceneProjectEdit CreateEmptyCarryoverEdit(SceneProjectEdit previous)
        {
            var empty = SceneProjectEdit.CreateEmpty(previous.Settings);
            empty.SceneMotion = previous.SceneMotion;
            empty.Media.AddRange(previous.Media);
            empty.Lighting.ReplaceSnapshot(previous.Lighting.Snapshot, previous.Lighting.SelectedId);
            if (previous.HasSupportedRenderingStyles)
                empty.SetDefaultRenderingStyle(previous.RenderingStyles.DefaultStyle);
            return empty;
        }

        private void PruneStagedDraftsForObject(Guid objectId)
        {
            HostDraftActions.RemoveAll(entry => entry.ObjectId == objectId);
            foreach (var key in StagedHostBoneDrafts.Keys.Where(k => k.ObjectId == objectId).ToArray())
                StagedHostBoneDrafts.Remove(key);
            foreach (var key in StagedHostMorphDrafts.Keys.Where(k => k.ObjectId == objectId).ToArray())
                StagedHostMorphDrafts.Remove(key);

            if (StagedHeadlessDrafts.Actors.Any(a => a.ObjectId == objectId))
            {
                StagedHeadlessDrafts = new EditorPoseDraftPackage(
                    StagedHeadlessDrafts.Version,
                    StagedHeadlessDrafts.Actors.Where(a => a.ObjectId != objectId).ToImmutableArray());
                HeadlessDraftsMutated = true;
            }
        }

        public void SetModelTransform(Guid objectId, Vector3 position, Quaternion rotation, float scale)
        {
            RequireCapability(PluginCapabilities.WorkspaceScene);
            var edit = RequireExistingEdit();
            edit.Composition.SetTransform(objectId, position, rotation, scale);
            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            SceneMutated = true;
            LastSceneObjectId = objectId;
            LastSceneChangeKind = "transform";
            snapshotDirty = true;
        }

        public void RenameModel(Guid objectId, string name)
        {
            RequireCapability(PluginCapabilities.WorkspaceScene);
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var edit = RequireExistingEdit();
            var obj = edit.Composition.Objects.FirstOrDefault(o => o.Id == objectId)
                ?? throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
            edit.Composition.SetObjectMetadata(objectId, name, obj.Role);
            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            SceneMutated = true;
            LastSceneObjectId = objectId;
            LastSceneChangeKind = "rename";
            snapshotDirty = true;
        }

        public void SetModelPurpose(Guid objectId, WorkspaceModelRole role, bool? environmentIndoor = null)
        {
            RequireCapability(PluginCapabilities.WorkspaceScene);
            var edit = RequireExistingEdit();
            var obj = edit.Composition.Objects.FirstOrDefault(o => o.Id == objectId)
                ?? throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
            var appRole = (ModelRole)role;
            edit.Composition.SetObjectMetadata(objectId, obj.Name, appRole);
            edit.Lighting.SetModelRole(obj.Key, appRole, environmentIndoor);
            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            SceneMutated = true;
            LastSceneObjectId = objectId;
            LastSceneChangeKind = "purpose";
            snapshotDirty = true;
        }

        public void SetModelVisibility(Guid objectId, bool visible)
        {
            RequireCapability(PluginCapabilities.WorkspaceScene);
            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            uint frame = (uint)Math.Max(0, (long)Math.Floor(workspace.HostBridge?.CurrentFrame ?? (workspace.Session?.CurrentFrame ?? workspace.headlessCurrentFrame)));
            var actor = edit.Motions[idx];
            var existingIk = actor.Motion.IkKeyframes.LastOrDefault(k => k.Frame == frame);
            var record = new VmdIkKeyframe
            {
                Frame = frame,
                Visible = visible,
                Switches = existingIk?.Switches ?? Array.Empty<VmdIkSwitch>()
            };
            var editor = new MotionEditor(actor.Motion);
            var plan = editor.PrepareRegister(new VmdMotion { IkKeyframes = [record] });
            editor.Apply(plan, confirmOverwrite: true);
            edit.Motions[idx] = workspace.CaptureActorMotion(actor, editor.ExportMotion());

            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            SceneMutated = true;
            LastSceneObjectId = objectId;
            LastSceneChangeKind = "visibility";
            snapshotDirty = true;
        }

        // --- workspace.materials ---
        public void SetDefaultStyle(string styleId)
        {
            RequireCapability(PluginCapabilities.WorkspaceMaterials);
            if (!string.Equals(styleId, D3D12SurfaceStyleMap.DefaultStyleId, StringComparison.Ordinal))
                RequireModernEngine(nameof(SetDefaultStyle));
            var edit = RequireExistingEdit();
            var styleRef = new RenderingPresetReference(styleId);
            ValidateStyleCompatibility(styleRef, edit.Composition.Objects.Where(o =>
                !edit.HasSupportedRenderingStyles || !edit.RenderingStyles.ModelOverrides.ContainsKey(o.Id)));
            edit.SetDefaultRenderingStyle(styleRef);
            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            StyleChanged = true;
            MaterialMutated = true;
            LastStyleId = styleId;
            snapshotDirty = true;
        }

        public void SetModelStyleOverride(Guid objectId, string? styleId)
        {
            RequireCapability(PluginCapabilities.WorkspaceMaterials);
            if (styleId is not null && !string.Equals(styleId, D3D12SurfaceStyleMap.DefaultStyleId, StringComparison.Ordinal))
                RequireModernEngine(nameof(SetModelStyleOverride));
            var edit = RequireExistingEdit();
            var obj = edit.Composition.Objects.FirstOrDefault(o => o.Id == objectId)
                ?? throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
            RenderingPresetReference? styleRef = styleId is null ? null : new RenderingPresetReference(styleId);
            var effectiveRef = styleRef ?? (edit.HasSupportedRenderingStyles
                ? edit.RenderingStyles.DefaultStyle
                : RenderingPresetReference.BuiltIn(RenderingStyleId.Mmd));
            ValidateStyleCompatibility(effectiveRef, [obj]);
            edit.SetModelRenderingStyle(objectId, styleRef);
            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            StyleChanged = true;
            MaterialMutated = true;
            LastMaterialObjectId = objectId;
            LastStyleId = styleId;
            snapshotDirty = true;
        }

        public void SetGuessMaterialRoles(bool enabled)
        {
            RequireCapability(PluginCapabilities.WorkspaceMaterials);
            if (!enabled)
                RequireModernEngine(nameof(SetGuessMaterialRoles));
            if (StagedGuessMaterialRoles == enabled) return;
            var edit = GetOrCreateStagedEdit();
            foreach (var item in edit.Composition.Objects)
            {
                if (StagedMappings.TryGetValue(item.Id, out var existing))
                {
                    if (enabled && existing.Materials.Count == 0 && existing.OutlineWidths.Count == 0 && existing.PipelineId is null)
                        StagedMappings.Remove(item.Id);
                    else
                        StagedMappings[item.Id] = new D3D12MaterialBindingProfile(
                            existing.StableId, existing.Name, existing.LayoutFingerprint,
                            existing.Materials, existing.LayoutVersion, existing.OutlineWidths,
                            existing.PipelineId, guessMaterialRoles: enabled);
                }
                else if (!enabled && item.Role == ModelRole.Character)
                {
                    var layout = D3D12MaterialBindingLayout.Capture(item.Source);
                    string profileName = string.IsNullOrWhiteSpace(item.Name) ? "character" : item.Name.Trim();
                    if (profileName.Length > 128) profileName = profileName[..128];
                    StagedMappings[item.Id] = new D3D12MaterialBindingProfile(
                        $"guess-roles-{item.Id:N}",
                        profileName,
                        layout.Fingerprint,
                        [],
                        layout.Version,
                        outlineWidths: [],
                        pipelineId: null,
                        guessMaterialRoles: false);
                }
            }
            StagedGuessMaterialRoles = enabled;
            MappingsMutated = true;
            MaterialMutated = true;
            snapshotDirty = true;
        }

        public void SetStyleGlobalParameters(string styleId, StyleMaterialBindingData parameters)
        {
            RequireCapability(PluginCapabilities.WorkspaceMaterials);
            RequireModernEngine(nameof(SetStyleGlobalParameters));
            ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
            ArgumentNullException.ThrowIfNull(parameters);
            var detached = D3D12StylePluginAdapter.DetachBindingData(parameters);
            StagedStyleGlobals[styleId] = detached;
            MaterialMutated = true;
            LastStyleId = styleId;
            snapshotDirty = true;
        }

        public void SetMaterialRole(Guid objectId, int materialIndex, StyleMaterialRole? role)
        {
            RequireCapability(PluginCapabilities.WorkspaceMaterials);
            RequireModernEngine(nameof(SetMaterialRole));
            UpdateMaterialRow(objectId, materialIndex, existing => new D3D12MaterialBindingProfileRow(
                materialIndex,
                role.HasValue ? D3D12StylePluginAdapter.ToD3D12Role(role.Value) : D3D12CharacterMaterialRole.Body,
                existing?.FaceNormalShadeStrength ?? 0.35f,
                existing?.FaceGeometricShadowStrength ?? 1f,
                existing?.EyeGeometricShadowStrength ?? 0.2f,
                existing?.PmxMaterialTreatment,
                existing?.PluginBindings,
                existing?.TextureGuards,
                explicitRole: role.HasValue));
        }

        public void SetMaterialBindings(Guid objectId, int materialIndex, IReadOnlyList<StyleMaterialBindingData> bindings)
        {
            RequireCapability(PluginCapabilities.WorkspaceMaterials);
            RequireModernEngine(nameof(SetMaterialBindings));
            ArgumentNullException.ThrowIfNull(bindings);
            var detached = bindings.Select(b =>
            {
                ArgumentNullException.ThrowIfNull(b);
                return D3D12StylePluginAdapter.DetachBindingData(b);
            }).ToArray();

            string? pipelineId = detached.FirstOrDefault()?.StyleId;
            UpdateMaterialRow(objectId, materialIndex, existing => new D3D12MaterialBindingProfileRow(
                materialIndex,
                existing?.Role ?? D3D12CharacterMaterialRole.Body,
                existing?.FaceNormalShadeStrength ?? 0.35f,
                existing?.FaceGeometricShadowStrength ?? 1f,
                existing?.EyeGeometricShadowStrength ?? 0.2f,
                existing?.PmxMaterialTreatment,
                detached,
                existing?.TextureGuards,
                explicitRole: existing?.ExplicitRole ?? false),
                pipelineIdOverride: pipelineId);
        }

        public void SetMaterialTreatment(
            Guid objectId,
            int materialIndex,
            StyleMaterialTreatmentParameters? treatmentOverride,
            StyleFaceEyeDefaults? faceEyeOverride = null,
            float? outlineWidthOverride = null)
        {
            RequireCapability(PluginCapabilities.WorkspaceMaterials);
            RequireModernEngine(nameof(SetMaterialTreatment));
            D3D12PmxMaterialTreatment? d3dTreatment = treatmentOverride is null
                ? null
                : new D3D12PmxMaterialTreatment(
                    treatmentOverride.Saturation,
                    treatmentOverride.TransitionWidthScale,
                    treatmentOverride.ValueContrast,
                    treatmentOverride.ShadeGamma,
                    treatmentOverride.HairHighlightStrength,
                    treatmentOverride.HairHighlightWidth);
            d3dTreatment?.Validate();

            UpdateMaterialRow(objectId, materialIndex, existing =>
            {
                var role = existing?.Role ?? D3D12CharacterMaterialRole.Body;
                bool explicitRole = existing?.ExplicitRole ?? false;
                if (d3dTreatment is not null && !explicitRole)
                {
                    role = d3dTreatment.HairHighlightStrength > 0f ? D3D12CharacterMaterialRole.Hair : D3D12CharacterMaterialRole.Body;
                    explicitRole = true;
                }
                return new D3D12MaterialBindingProfileRow(
                    materialIndex,
                    role,
                    faceEyeOverride?.FaceNormalShadeStrength ?? existing?.FaceNormalShadeStrength ?? 0.35f,
                    faceEyeOverride?.FaceGeometricShadowStrength ?? existing?.FaceGeometricShadowStrength ?? 1f,
                    faceEyeOverride?.EyeGeometricShadowStrength ?? existing?.EyeGeometricShadowStrength ?? 0.2f,
                    d3dTreatment,
                    existing?.PluginBindings,
                    existing?.TextureGuards,
                    explicitRole: explicitRole);
            },
            outlineWidthOverride: (materialIndex, outlineWidthOverride));
        }

        public void SetPostProcessStack(IReadOnlyList<PostProcessEntryConfig> entries)
        {
            RequireCapability(PluginCapabilities.WorkspaceMaterials);
            RequireModernEngine(nameof(SetPostProcessStack));
            ArgumentNullException.ThrowIfNull(entries);
            var copy = entries.Select(DetachPostProcessEntry).ToList();
            StagedPostProcess.Clear();
            StagedPostProcess.AddRange(copy);
            MaterialMutated = true;
            snapshotDirty = true;
        }

        // --- workspace.animation ---
        public void SetModelAnimationFlags(Guid objectId, bool? ikEnabled = null, bool? morphsEnabled = null, bool? physicsEnabled = null)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var actor = edit.Motions[idx];
            edit.Motions[idx] = actor with
            {
                IkEnabled = ikEnabled ?? actor.IkEnabled,
                MorphsEnabled = morphsEnabled ?? actor.MorphsEnabled,
                PhysicsEnabled = physicsEnabled ?? actor.PhysicsEnabled
            };
            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "flags";
            snapshotDirty = true;
        }

        public void SetBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var model = edit.Motions[idx].Model;
            if ((uint)boneIndex >= (uint)model.Bones.Count)
                throw new ArgumentOutOfRangeException(nameof(boneIndex));
            ValidateFinite(translation, nameof(translation));
            ValidateNonZeroQuaternion(rotation, nameof(rotation));

            if (workspace.HostBridge is { } bridge)
            {
                HostDraftActions.Add((objectId, new(DraftChannelKind.Bone, objectId, boneIndex), () => bridge.PrepareBonePoseDraft(objectId, boneIndex, translation, rotation)));
                StagedHostBoneDrafts[(objectId, boneIndex)] = (false, translation, rotation);
            }
            else
            {
                int frame = (int)Math.Max(0, (long)Math.Floor(workspace.headlessCurrentFrame));
                StagedHeadlessDrafts = UpdateHeadlessBoneDraft(StagedHeadlessDrafts, edit.Motions[idx], frame, boneIndex, translation, rotation, clear: false);
                HeadlessDraftsMutated = true;
            }
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "bone-draft";
            snapshotDirty = true;
        }

        public void ClearBonePoseDraft(Guid objectId, int boneIndex)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var model = edit.Motions[idx].Model;
            if ((uint)boneIndex >= (uint)model.Bones.Count)
                throw new ArgumentOutOfRangeException(nameof(boneIndex));

            if (workspace.HostBridge is { } bridge)
            {
                HostDraftActions.Add((objectId, new(DraftChannelKind.Bone, objectId, boneIndex), () => bridge.PrepareClearBonePoseDraft(objectId, boneIndex)));
                StagedHostBoneDrafts[(objectId, boneIndex)] = (true, Vector3.Zero, Quaternion.Identity);
            }
            else
            {
                int frame = (int)Math.Max(0, (long)Math.Floor(workspace.headlessCurrentFrame));
                StagedHeadlessDrafts = UpdateHeadlessBoneDraft(StagedHeadlessDrafts, edit.Motions[idx], frame, boneIndex, Vector3.Zero, Quaternion.Identity, clear: true);
                HeadlessDraftsMutated = true;
            }
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "bone-draft-clear";
            snapshotDirty = true;
        }

        public void SetMorphPoseDraft(Guid objectId, int morphIndex, float weight)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var model = edit.Motions[idx].Model;
            if ((uint)morphIndex >= (uint)model.Morphs.Count)
                throw new ArgumentOutOfRangeException(nameof(morphIndex));
            if (!float.IsFinite(weight))
                throw new ArgumentOutOfRangeException(nameof(weight), "Morph weight must be finite.");

            if (workspace.HostBridge is { } bridge)
            {
                HostDraftActions.Add((objectId, new(DraftChannelKind.Morph, objectId, morphIndex), () => bridge.PrepareMorphPoseDraft(objectId, morphIndex, weight)));
                StagedHostMorphDrafts[(objectId, morphIndex)] = (false, weight);
            }
            else
            {
                int frame = (int)Math.Max(0, (long)Math.Floor(workspace.headlessCurrentFrame));
                StagedHeadlessDrafts = UpdateHeadlessMorphDraft(StagedHeadlessDrafts, edit.Motions[idx], frame, morphIndex, weight, clear: false);
                HeadlessDraftsMutated = true;
            }
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "morph-draft";
            snapshotDirty = true;
        }

        public void ClearMorphPoseDraft(Guid objectId, int morphIndex)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var model = edit.Motions[idx].Model;
            if ((uint)morphIndex >= (uint)model.Morphs.Count)
                throw new ArgumentOutOfRangeException(nameof(morphIndex));

            if (workspace.HostBridge is { } bridge)
            {
                HostDraftActions.Add((objectId, new(DraftChannelKind.Morph, objectId, morphIndex), () => bridge.PrepareClearMorphPoseDraft(objectId, morphIndex)));
                StagedHostMorphDrafts[(objectId, morphIndex)] = (true, 0f);
            }
            else
            {
                int frame = (int)Math.Max(0, (long)Math.Floor(workspace.headlessCurrentFrame));
                StagedHeadlessDrafts = UpdateHeadlessMorphDraft(StagedHeadlessDrafts, edit.Motions[idx], frame, morphIndex, 0f, clear: true);
                HeadlessDraftsMutated = true;
            }
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "morph-draft-clear";
            snapshotDirty = true;
        }

        public void RegisterBoneKeyframes(Guid objectId, IReadOnlyList<BoneKeyframeData> keyframes)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            ArgumentNullException.ThrowIfNull(keyframes);
            if (keyframes.Count == 0) return;

            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var actor = edit.Motions[idx];
            string actorModelName = string.IsNullOrWhiteSpace(actor.Model.Name) ? "Model" : actor.Model.Name;
            var neutralMotion = new NeutralImportedMotion(
                actorModelName,
                keyframes.Select(k => new NeutralImportedBoneKeyframe(k.BoneName, k.Frame, k.Translation, k.Rotation, k.Interpolation)).ToArray(),
                Array.Empty<NeutralImportedMorphKeyframe>());
            var (vmd, _) = PluginAssetInterchangeConverters.ConvertMotionToVmd(neutralMotion, actorModelName);
            var editor = new MotionEditor(actor.Motion);
            var plan = editor.PrepareRegister(vmd!);
            editor.Apply(plan, confirmOverwrite: true);
            edit.Motions[idx] = workspace.CaptureActorMotion(actor, editor.ExportMotion());

            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "register-bones";
            snapshotDirty = true;
        }

        public void RemoveBoneKeyframes(Guid objectId, string boneName, IReadOnlyList<uint> frames)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            ArgumentException.ThrowIfNullOrWhiteSpace(boneName);
            ArgumentNullException.ThrowIfNull(frames);
            if (frames.Count == 0) return;

            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var actor = edit.Motions[idx];
            var editor = new MotionEditor(actor.Motion);
            var plan = editor.PrepareDelete(frames.Select(f => KeyframeAddress.Bone(boneName, f)));
            editor.Apply(plan, confirmOverwrite: true);
            edit.Motions[idx] = workspace.CaptureActorMotion(actor, editor.ExportMotion());

            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "remove-bones";
            snapshotDirty = true;
        }

        public void RegisterMorphKeyframes(Guid objectId, IReadOnlyList<MorphKeyframeData> keyframes)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            ArgumentNullException.ThrowIfNull(keyframes);
            if (keyframes.Count == 0) return;

            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var actor = edit.Motions[idx];
            string actorModelName = string.IsNullOrWhiteSpace(actor.Model.Name) ? "Model" : actor.Model.Name;
            var neutralMotion = new NeutralImportedMotion(
                actorModelName,
                Array.Empty<NeutralImportedBoneKeyframe>(),
                keyframes.Select(k => new NeutralImportedMorphKeyframe(k.MorphName, k.Frame, k.Weight)).ToArray());
            var (vmd, _) = PluginAssetInterchangeConverters.ConvertMotionToVmd(neutralMotion, actorModelName);
            var editor = new MotionEditor(actor.Motion);
            var plan = editor.PrepareRegister(vmd!);
            editor.Apply(plan, confirmOverwrite: true);
            edit.Motions[idx] = workspace.CaptureActorMotion(actor, editor.ExportMotion());

            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "register-morphs";
            snapshotDirty = true;
        }

        public void RemoveMorphKeyframes(Guid objectId, string morphName, IReadOnlyList<uint> frames)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            ArgumentException.ThrowIfNullOrWhiteSpace(morphName);
            ArgumentNullException.ThrowIfNull(frames);
            if (frames.Count == 0) return;

            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var actor = edit.Motions[idx];
            var editor = new MotionEditor(actor.Motion);
            var plan = editor.PrepareDelete(frames.Select(f => KeyframeAddress.Morph(morphName, f)));
            editor.Apply(plan, confirmOverwrite: true);
            edit.Motions[idx] = workspace.CaptureActorMotion(actor, editor.ExportMotion());

            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "remove-morphs";
            snapshotDirty = true;
        }

        public void RegisterIkKeyframe(Guid objectId, IkKeyframeData keyframe)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            ArgumentNullException.ThrowIfNull(keyframe);

            var edit = RequireExistingEdit();
            int idx = FindActorIndex(edit, objectId);
            var actor = edit.Motions[idx];
            var switches = keyframe.Switches?.Select(s => new VmdIkSwitch(s.Key, s.Value)).ToArray() ?? Array.Empty<VmdIkSwitch>();
            var editor = new MotionEditor(actor.Motion);
            var plan = editor.PrepareRegister(new VmdMotion
            {
                IkKeyframes = [new VmdIkKeyframe { Frame = keyframe.Frame, Visible = keyframe.Visible, Switches = switches }]
            });
            editor.Apply(plan, confirmOverwrite: true);
            edit.Motions[idx] = workspace.CaptureActorMotion(actor, editor.ExportMotion());

            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            AnimationMutated = true;
            LastAnimationObjectId = objectId;
            LastAnimationChangeKind = "register-ik";
            snapshotDirty = true;
        }

        public void SetCameraPose(CameraSnapshot pose, bool registerKeyframe = false, uint? frame = null, ReadOnlyMemory<byte> interpolation = default)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            ArgumentNullException.ThrowIfNull(pose);
            ValidateFinite(pose.LookAt, nameof(pose.LookAt));
            ValidateFinite(pose.AngleRadians, nameof(pose.AngleRadians));
            if (!float.IsFinite(pose.Distance) || !float.IsFinite(pose.FovDegrees))
                throw new ArgumentOutOfRangeException(nameof(pose), "Camera distance and FOV must be finite.");
            if (!float.IsFinite(pose.ViewOffset.X) || !float.IsFinite(pose.ViewOffset.Y))
                throw new ArgumentOutOfRangeException(nameof(pose), "Camera ViewOffset must be finite.");
            _ = new PmmCameraPose(
                pose.LookAt,
                pose.AngleRadians,
                pose.Distance,
                pose.FovDegrees,
                pose.Perspective,
                IgnoreParentRotation: pose.IgnoreParentRotation,
                ViewOffset: pose.ViewOffset).CreateCamera().ViewProjection(1, 1);

            uint currentIntFrame = (uint)Math.Max(0, (long)Math.Floor(workspace.HostBridge?.CurrentFrame ?? (workspace.Session?.CurrentFrame ?? workspace.headlessCurrentFrame)));
            if (registerKeyframe)
            {
                var edit = RequireExistingEdit();
                uint targetFrame = frame ?? currentIntFrame;
                var neutral = new NeutralImportedMotion(
                    "カメラ・照明",
                    [],
                    [],
                    CameraKeyframes: [new NeutralImportedCameraKeyframe(targetFrame, pose.LookAt, pose.AngleRadians, pose.Distance, pose.FovDegrees, pose.Perspective, interpolation)]);
                var (_, sceneVmd) = PluginAssetInterchangeConverters.ConvertMotionToVmd(neutral, "カメラ・照明");
                var currentScene = edit.SceneMotion?.Motion ?? new VmdMotion { ModelName = "カメラ・照明" };
                var sceneEditor = new SceneTrackEditor(currentScene);
                var plan = sceneEditor.PrepareRegister(sceneVmd!);
                sceneEditor.Apply(plan, confirmOverwrite: true);
                var nextMotion = sceneEditor.ExportMotion();
                edit.SceneMotion = SceneMotionAsset.FromMotion(nextMotion, edit.SceneMotion?.Name ?? "scene.vmd", new VmdWriteOptions { AnsiCodePage = edit.SceneMotion?.AnsiCodePage ?? 932 });
                sceneProjectEdited = true;
                nonLightingSessionMutated = true;
                if (targetFrame == currentIntFrame)
                {
                    StagedCameraDraftOverride = null;
                    CameraDraftOverrideSet = true;
                    if (workspace.HostBridge is { } bridge)
                        HostDraftActions.Add((null, new(DraftChannelKind.Camera, Guid.Empty, 0), () => bridge.PrepareCameraDraft(pose, clearDraft: true)));
                }
            }
            else
            {
                StagedCameraDraftOverride = pose;
                CameraDraftOverrideSet = true;
                if (workspace.HostBridge is { } bridge)
                    HostDraftActions.Add((null, new(DraftChannelKind.Camera, Guid.Empty, 0), () => bridge.PrepareCameraDraft(pose, clearDraft: false)));
            }
            AnimationMutated = true;
            LastAnimationChangeKind = "camera";
            snapshotDirty = true;
        }

        public void SetMainLightPose(LightSnapshot pose, bool registerKeyframe = false, uint? frame = null)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            ArgumentNullException.ThrowIfNull(pose);
            ValidateFinite(pose.Color, nameof(pose.Color));
            ValidateFinite(pose.Direction, nameof(pose.Direction));

            uint currentIntFrame = (uint)Math.Max(0, (long)Math.Floor(workspace.HostBridge?.CurrentFrame ?? (workspace.Session?.CurrentFrame ?? workspace.headlessCurrentFrame)));
            if (registerKeyframe)
            {
                var edit = RequireExistingEdit();
                uint targetFrame = frame ?? currentIntFrame;
                var neutral = new NeutralImportedMotion(
                    "カメラ・照明",
                    [],
                    [],
                    LightKeyframes: [new NeutralImportedLightKeyframe(targetFrame, pose.Color, pose.Direction)]);
                var (_, sceneVmd) = PluginAssetInterchangeConverters.ConvertMotionToVmd(neutral, "カメラ・照明");
                var currentScene = edit.SceneMotion?.Motion ?? new VmdMotion { ModelName = "カメラ・照明" };
                var sceneEditor = new SceneTrackEditor(currentScene);
                var plan = sceneEditor.PrepareRegister(sceneVmd!);
                sceneEditor.Apply(plan, confirmOverwrite: true);
                var nextMotion = sceneEditor.ExportMotion();
                edit.SceneMotion = SceneMotionAsset.FromMotion(nextMotion, edit.SceneMotion?.Name ?? "scene.vmd", new VmdWriteOptions { AnsiCodePage = edit.SceneMotion?.AnsiCodePage ?? 932 });
                sceneProjectEdited = true;
                nonLightingSessionMutated = true;
                if (targetFrame == currentIntFrame)
                {
                    StagedMainLightDraftOverride = null;
                    MainLightDraftOverrideSet = true;
                    if (workspace.HostBridge is { } bridge)
                        HostDraftActions.Add((null, new(DraftChannelKind.MainLight, Guid.Empty, 0), () => bridge.PrepareMainLightDraft(pose, clearDraft: true)));
                }
            }
            else
            {
                StagedMainLightDraftOverride = pose;
                MainLightDraftOverrideSet = true;
                if (workspace.HostBridge is { } bridge)
                    HostDraftActions.Add((null, new(DraftChannelKind.MainLight, Guid.Empty, 0), () => bridge.PrepareMainLightDraft(pose, clearDraft: false)));
            }
            AnimationMutated = true;
            LastAnimationChangeKind = "main-light";
            snapshotDirty = true;
        }

        public void SetSelfShadowPose(SelfShadowSnapshot pose, bool registerKeyframe = false, uint? frame = null)
        {
            RequireCapability(PluginCapabilities.WorkspaceAnimation);
            ArgumentNullException.ThrowIfNull(pose);
            if (pose.Mode > 2 || !float.IsFinite(pose.Distance))
                throw new ArgumentOutOfRangeException(nameof(pose), "SelfShadow mode must be 0..2 and distance must be finite.");

            uint currentIntFrame = (uint)Math.Max(0, (long)Math.Floor(workspace.HostBridge?.CurrentFrame ?? (workspace.Session?.CurrentFrame ?? workspace.headlessCurrentFrame)));
            if (registerKeyframe)
            {
                var edit = RequireExistingEdit();
                uint targetFrame = frame ?? currentIntFrame;
                var neutral = new NeutralImportedMotion(
                    "カメラ・照明",
                    [],
                    [],
                    SelfShadowKeyframes: [new NeutralImportedSelfShadowKeyframe(targetFrame, pose.Mode, pose.Distance)]);
                var (_, sceneVmd) = PluginAssetInterchangeConverters.ConvertMotionToVmd(neutral, "カメラ・照明");
                var currentScene = edit.SceneMotion?.Motion ?? new VmdMotion { ModelName = "カメラ・照明" };
                var sceneEditor = new SceneTrackEditor(currentScene);
                var plan = sceneEditor.PrepareRegister(sceneVmd!);
                sceneEditor.Apply(plan, confirmOverwrite: true);
                var nextMotion = sceneEditor.ExportMotion();
                edit.SceneMotion = SceneMotionAsset.FromMotion(nextMotion, edit.SceneMotion?.Name ?? "scene.vmd", new VmdWriteOptions { AnsiCodePage = edit.SceneMotion?.AnsiCodePage ?? 932 });
                sceneProjectEdited = true;
                nonLightingSessionMutated = true;
                if (targetFrame == currentIntFrame)
                {
                    StagedSelfShadowDraftOverride = null;
                    SelfShadowDraftOverrideSet = true;
                    if (workspace.HostBridge is { } bridge)
                        HostDraftActions.Add((null, new(DraftChannelKind.SelfShadow, Guid.Empty, 0), () => bridge.PrepareSelfShadowDraft(pose, clearDraft: true)));
                }
            }
            else
            {
                StagedSelfShadowDraftOverride = pose;
                SelfShadowDraftOverrideSet = true;
                if (workspace.HostBridge is { } bridge)
                    HostDraftActions.Add((null, new(DraftChannelKind.SelfShadow, Guid.Empty, 0), () => bridge.PrepareSelfShadowDraft(pose, clearDraft: false)));
            }
            AnimationMutated = true;
            LastAnimationChangeKind = "self-shadow";
            snapshotDirty = true;
        }

        // --- workspace.lighting ---
        public Guid AddNativeLight(NativeLightSnapshot light)
        {
            RequireCapability(PluginCapabilities.WorkspaceLighting);
            RequireModernEngine(nameof(AddNativeLight));
            ArgumentNullException.ThrowIfNull(light);
            var edit = RequireExistingEdit();
            Guid id = light.Id == Guid.Empty ? Guid.NewGuid() : light.Id;
            edit.Lighting.Add(ToCoreNativeLight(light with { Id = id }));
            sceneProjectEdited = true;
            LightingMutated = true;
            LastLightId = id;
            snapshotDirty = true;
            return id;
        }

        public void UpdateNativeLight(NativeLightSnapshot light)
        {
            RequireCapability(PluginCapabilities.WorkspaceLighting);
            RequireModernEngine(nameof(UpdateNativeLight));
            ArgumentNullException.ThrowIfNull(light);
            var edit = RequireExistingEdit();
            edit.Lighting.Update(ToCoreNativeLight(light));
            sceneProjectEdited = true;
            LightingMutated = true;
            LastLightId = light.Id;
            snapshotDirty = true;
        }

        public void RemoveNativeLight(Guid lightId)
        {
            RequireCapability(PluginCapabilities.WorkspaceLighting);
            RequireModernEngine(nameof(RemoveNativeLight));
            var edit = RequireExistingEdit();
            if (!edit.Lighting.Remove(lightId))
                throw new ArgumentException($"Native light '{lightId:D}' was not found.", nameof(lightId));
            sceneProjectEdited = true;
            LightingMutated = true;
            LastLightId = lightId;
            snapshotDirty = true;
        }

        public Guid AddLightGroup(string name, bool enabled = true, float intensity = 1f)
        {
            RequireCapability(PluginCapabilities.WorkspaceLighting);
            RequireModernEngine(nameof(AddLightGroup));
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            var edit = RequireExistingEdit();
            Guid id = Guid.NewGuid();
            edit.Lighting.AddGroup(new SceneLightGroup(id, name, enabled, intensity));
            sceneProjectEdited = true;
            LightingMutated = true;
            LastGroupId = id;
            snapshotDirty = true;
            return id;
        }

        public void UpdateLightGroup(LightGroupSnapshot group)
        {
            RequireCapability(PluginCapabilities.WorkspaceLighting);
            RequireModernEngine(nameof(UpdateLightGroup));
            ArgumentNullException.ThrowIfNull(group);
            var edit = RequireExistingEdit();
            edit.Lighting.UpdateGroup(new SceneLightGroup(group.Id, group.Name, group.Enabled, group.Intensity));
            sceneProjectEdited = true;
            LightingMutated = true;
            LastGroupId = group.Id;
            snapshotDirty = true;
        }

        public void RemoveLightGroup(Guid groupId)
        {
            RequireCapability(PluginCapabilities.WorkspaceLighting);
            RequireModernEngine(nameof(RemoveLightGroup));
            var edit = RequireExistingEdit();
            if (!edit.Lighting.RemoveGroup(groupId))
                throw new ArgumentException($"Light group '{groupId:D}' was not found.", nameof(groupId));
            sceneProjectEdited = true;
            LightingMutated = true;
            LastGroupId = groupId;
            snapshotDirty = true;
        }

        public void AssignLightsToGroup(IReadOnlyList<Guid> lightIds, Guid? groupId)
        {
            RequireCapability(PluginCapabilities.WorkspaceLighting);
            RequireModernEngine(nameof(AssignLightsToGroup));
            ArgumentNullException.ThrowIfNull(lightIds);
            var edit = RequireExistingEdit();
            edit.Lighting.AssignToGroup(lightIds, groupId);
            sceneProjectEdited = true;
            LightingMutated = true;
            LastGroupId = groupId;
            snapshotDirty = true;
        }

        public void SetLightingSettings(float environmentStrength, float exposureEv)
        {
            RequireCapability(PluginCapabilities.WorkspaceLighting);
            RequireModernEngine(nameof(SetLightingSettings));
            var edit = RequireExistingEdit();
            edit.Lighting.UpdateSettings(new SceneLightingSettings(environmentStrength, exposureEv));
            sceneProjectEdited = true;
            LightingMutated = true;
            snapshotDirty = true;
        }

        public void SetSkyEnvironment(SkyEnvironmentConfig config)
        {
            RequireCapability(PluginCapabilities.WorkspaceLighting);
            ArgumentNullException.ThrowIfNull(config);
            if (config.Enabled || !string.IsNullOrWhiteSpace(config.EnvironmentId) || config.Parameters is not null)
                RequireModernEngine(nameof(SetSkyEnvironment));
            StagedSky = DetachSkyEnvironment(config);
            LightingMutated = true;
            snapshotDirty = true;
        }

        // --- workspace.settings ---
        public void UpdateProjectSettings(ProjectSettingsUpdate update)
        {
            RequireCapability(PluginCapabilities.WorkspaceSettings);
            ArgumentNullException.ThrowIfNull(update);
            var edit = RequireExistingEdit();
            var cur = edit.Settings;
            var curPhys = cur.Physics;
            var nextPhys = curPhys with
            {
                Backend = update.PhysicsBackend.HasValue ? (ProjectPhysicsBackend)update.PhysicsBackend.Value : curPhys.Backend,
                SharedWorld = update.SharedPhysicsWorld ?? curPhys.SharedWorld,
                CoupledSoftBodies = update.CoupledSoftBodies ?? curPhys.CoupledSoftBodies,
                GravityX = update.Gravity?.X ?? curPhys.GravityX,
                GravityY = update.Gravity?.Y ?? curPhys.GravityY,
                GravityZ = update.Gravity?.Z ?? curPhys.GravityZ,
                GroundEnabled = update.GroundEnabled ?? curPhys.GroundEnabled
            };
            var bg = update.BackgroundColor;
            var next = cur with
            {
                Width = update.Width ?? cur.Width,
                Height = update.Height ?? cur.Height,
                FpsNumerator = update.FpsNumerator ?? cur.FpsNumerator,
                FpsDenominator = update.FpsDenominator ?? cur.FpsDenominator,
                Physics = nextPhys,
                SelfShadowEnabled = update.SelfShadowEnabled ?? cur.SelfShadowEnabled,
                GroundShadowEnabled = update.GroundShadowEnabled ?? cur.GroundShadowEnabled,
                OutlineEnabled = update.OutlineEnabled ?? cur.OutlineEnabled,
                BackgroundRed = bg?.X ?? cur.BackgroundRed,
                BackgroundGreen = bg?.Y ?? cur.BackgroundGreen,
                BackgroundBlue = bg?.Z ?? cur.BackgroundBlue,
                BackgroundAlpha = bg?.W ?? cur.BackgroundAlpha
            };
            next.Validate();
            edit.Settings = next;
            sceneProjectEdited = true;
            nonLightingSessionMutated = true;
            snapshotDirty = true;
        }

        public void SetSelection(SelectionUpdate update)
        {
            RequireCapability(PluginCapabilities.WorkspaceSettings);
            ArgumentNullException.ThrowIfNull(update);
            PendingSelectionUpdate = update;
            StagedSelection = ApplySelectionUpdate(StagedSelection, update);
            snapshotDirty = true;
        }

        public List<(bool PrePrepared, Func<Func<Action<bool>>> Prepare, Func<Action<bool>>? Apply)> PrepareHostDraftApplies()
        {
            var seenChannels = new HashSet<DraftChannelKey>();
            var prepared = new List<(bool PrePrepared, Func<Func<Action<bool>>> Prepare, Func<Action<bool>>? Apply)>(HostDraftActions.Count);
            foreach (var (_, channel, prepare) in HostDraftActions)
            {
                if (seenChannels.Add(channel))
                    prepared.Add((true, prepare, prepare()));
                else
                    prepared.Add((false, prepare, null));
            }
            return prepared;
        }

        public void CommitPreparedHostDraftActions(
            List<(bool PrePrepared, Func<Func<Action<bool>>> Prepare, Func<Action<bool>>? Apply)> prepared,
            List<Action<bool>> executedUndoRedo)
        {
            foreach (var entry in prepared)
            {
                var apply = entry.PrePrepared ? entry.Apply! : entry.Prepare();
                executedUndoRedo.Add(apply());
            }
        }

        private SceneProjectEdit RequireExistingEdit()
            => RemoveAllModels || stagedEdit is null
                ? throw new InvalidOperationException("No project is currently open.")
                : stagedEdit;

        private int FindActorIndex(SceneProjectEdit edit, Guid objectId)
        {
            int idx = edit.Motions.FindIndex(m => m.ObjectId == objectId);
            if (idx < 0)
                throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
            return idx;
        }

        private void ValidateStyleCompatibility(RenderingPresetReference style, IEnumerable<EditableSceneObject> models)
        {
            var selected = workspace.PresetCatalog.Find(style.StableId);
            if (!selected.IsAvailable || selected.Definition is null)
                throw new NotSupportedException($"Rendering style '{style.StableId}' is unavailable: {selected.Diagnostic}");
            foreach (var obj in models)
            {
                if (!StagedMappings.TryGetValue(obj.Id, out var profile)) continue;
                _ = D3D12MaterialBindingProfileResolver.Resolve(profile, obj.Source, obj.Id, selected.Definition.PipelineId, workspace.StyleCatalog);
            }
        }

        private void UpdateMaterialRow(
            Guid objectId,
            int materialIndex,
            Func<D3D12MaterialBindingProfileRow?, D3D12MaterialBindingProfileRow> updateRow,
            string? pipelineIdOverride = null,
            (int Index, float? Scale)? outlineWidthOverride = null)
        {
            var edit = RequireExistingEdit();
            var obj = edit.Composition.Objects.FirstOrDefault(o => o.Id == objectId)
                ?? throw new ArgumentException($"Model '{objectId:D}' was not found.", nameof(objectId));
            if (materialIndex < 0 || materialIndex >= obj.Source.Materials.Count)
                throw new ArgumentOutOfRangeException(nameof(materialIndex));

            var layout = D3D12MaterialBindingLayout.Capture(obj.Source);
            StagedMappings.TryGetValue(objectId, out var existing);
            var rows = existing?.Materials.ToList() ?? [];
            int rowIdx = rows.FindIndex(r => r.LocalMaterialIndex == materialIndex);
            var updatedRow = updateRow(rowIdx >= 0 ? rows[rowIdx] : null);
            updatedRow.Validate();
            if (rowIdx >= 0) rows[rowIdx] = updatedRow;
            else rows.Add(updatedRow);

            var outlines = existing?.OutlineWidths.ToList() ?? [];
            if (outlineWidthOverride is { } ow)
            {
                outlines.RemoveAll(o => o.LocalMaterialIndex == ow.Index);
                if (ow.Scale.HasValue)
                    outlines.Add(new D3D12MaterialBindingProfileOutline(ow.Index, ow.Scale.Value));
            }

            string profileName = existing?.Name ?? (string.IsNullOrWhiteSpace(obj.Name) ? "model" : obj.Name.Trim());
            if (profileName.Length > 128) profileName = profileName[..128];

            StagedMappings[objectId] = new D3D12MaterialBindingProfile(
                existing?.StableId ?? $"plugin-edit-{objectId:N}",
                profileName,
                layout.Fingerprint,
                rows,
                layout.Version,
                outlines,
                pipelineIdOverride ?? existing?.PipelineId,
                existing?.GuessMaterialRoles ?? StagedGuessMaterialRoles);

            MappingsMutated = true;
            MaterialMutated = true;
            LastMaterialObjectId = objectId;
            LastMaterialIndex = materialIndex;
            snapshotDirty = true;
        }

        private static NativeSceneLight ToCoreNativeLight(NativeLightSnapshot l)
        {
            SceneLightParent? parent = l.ParentObjectId is { } objId
                ? new SceneLightParent(objId, l.ParentBoneIndex)
                : null;
            SceneLightReceivers? receivers = l.ReceiverMode == NativeLightReceiverMode.All
                ? null
                : new SceneLightReceivers((SceneLightReceiverMode)l.ReceiverMode, l.ReceiverObjectIds ?? Array.Empty<Guid>());
            return new NativeSceneLight(
                l.Id,
                l.Name,
                (SceneLightKind)l.Kind,
                l.Position,
                l.Rotation,
                l.Color,
                l.Intensity,
                l.Range,
                l.InnerConeRadians,
                l.OuterConeRadians,
                l.Enabled,
                l.CastShadows,
                l.GroupId,
                parent,
                receivers,
                l.AreaSize,
                l.AimDistance);
        }

        private static EditorPoseDraftPackage UpdateHeadlessBoneDraft(
            EditorPoseDraftPackage current,
            SceneActorMotion actor,
            int frame,
            int boneIndex,
            Vector3 translation,
            Quaternion rotation,
            bool clear)
        {
            var actors = current.Actors.ToList();
            int idx = actors.FindIndex(a => a.ObjectId == actor.ObjectId);
            var existing = idx >= 0 ? actors[idx] : new EditorRecoveryActorState
            {
                ObjectId = actor.ObjectId,
                StructureSignature = EditorRecoverySessionState.ModelStructureSignature(actor.Model),
                BoneCount = actor.Model.Bones.Count,
                MorphCount = actor.Model.Morphs.Count,
                Bones = [],
                Morphs = []
            };

            var bones = existing.Bones.Where(b => !(b.Index == boneIndex && (b.Frame ?? 0) == frame)).ToList();
            if (!clear)
            {
                bones.Add(new EditorRecoveryBoneDraft(
                    boneIndex,
                    (decimal)translation.X,
                    (decimal)translation.Y,
                    (decimal)translation.Z,
                    null, null, null,
                    Quaternion.Normalize(rotation),
                    RotationEdited: false) { Frame = frame });
            }

            var updated = existing with { Bones = bones.ToImmutableArray() };
            if (updated.Bones.Length == 0 && updated.Morphs.Length == 0)
            {
                if (idx >= 0) actors.RemoveAt(idx);
            }
            else if (idx >= 0) actors[idx] = updated;
            else actors.Add(updated);

            return new EditorPoseDraftPackage(1, actors.ToImmutableArray());
        }

        private static EditorPoseDraftPackage UpdateHeadlessMorphDraft(
            EditorPoseDraftPackage current,
            SceneActorMotion actor,
            int frame,
            int morphIndex,
            float weight,
            bool clear)
        {
            var actors = current.Actors.ToList();
            int idx = actors.FindIndex(a => a.ObjectId == actor.ObjectId);
            var existing = idx >= 0 ? actors[idx] : new EditorRecoveryActorState
            {
                ObjectId = actor.ObjectId,
                StructureSignature = EditorRecoverySessionState.ModelStructureSignature(actor.Model),
                BoneCount = actor.Model.Bones.Count,
                MorphCount = actor.Model.Morphs.Count,
                Bones = [],
                Morphs = []
            };

            var morphs = existing.Morphs.Where(m => !(m.Index == morphIndex && (m.Frame ?? 0) == frame)).ToList();
            if (!clear)
            {
                morphs.Add(new EditorRecoveryMorphDraft(morphIndex, (decimal)weight) { Frame = frame });
            }

            var updated = existing with { Morphs = morphs.ToImmutableArray() };
            if (updated.Bones.Length == 0 && updated.Morphs.Length == 0)
            {
                if (idx >= 0) actors.RemoveAt(idx);
            }
            else if (idx >= 0) actors[idx] = updated;
            else actors.Add(updated);

            return new EditorPoseDraftPackage(1, actors.ToImmutableArray());
        }

        private static void ValidateFinite(Vector3 v, string name)
        {
            if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
                throw new ArgumentOutOfRangeException(name, "Vector components must be finite.");
        }

        private static void ValidateNonZeroQuaternion(Quaternion q, string name)
        {
            if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W) || q.LengthSquared() < 1e-12f)
                throw new ArgumentOutOfRangeException(name, "Quaternion must be finite and non-zero.");
        }
    }

    internal static SelectionSnapshot ApplySelectionUpdate(SelectionSnapshot current, SelectionUpdate update)
    {
        Guid? objId = update.ClearSelectedObject ? null : (update.SelectedObjectId ?? current.SelectedObjectId);
        var bones = update.SelectedBoneIndices is not null
            ? Array.AsReadOnly(update.SelectedBoneIndices.ToArray())
            : current.SelectedBoneIndices;
        int? morph = update.ClearSelectedMorph ? null : (update.SelectedMorphIndex ?? current.SelectedMorphIndex);
        int? material = update.ClearSelectedMaterial ? null : (update.SelectedMaterialIndex ?? current.SelectedMaterialIndex);
        var lights = update.SelectedLightIds is not null
            ? Array.AsReadOnly(update.SelectedLightIds.ToArray())
            : current.SelectedLightIds;
        var groups = update.SelectedLightGroupIds is not null
            ? Array.AsReadOnly(update.SelectedLightGroupIds.ToArray())
            : current.SelectedLightGroupIds;
        string page = update.ActiveInspectorPage ?? current.ActiveInspectorPage;

        return new SelectionSnapshot(objId, bones, morph, material, lights, groups, page);
    }

    private static bool SelectionSnapshotsEqual(SelectionSnapshot a, SelectionSnapshot b)
        => a.SelectedObjectId == b.SelectedObjectId
        && a.SelectedMorphIndex == b.SelectedMorphIndex
        && a.SelectedMaterialIndex == b.SelectedMaterialIndex
        && string.Equals(a.ActiveInspectorPage, b.ActiveInspectorPage, StringComparison.Ordinal)
        && a.SelectedBoneIndices.SequenceEqual(b.SelectedBoneIndices)
        && a.SelectedLightIds.SequenceEqual(b.SelectedLightIds)
        && a.SelectedLightGroupIds.SequenceEqual(b.SelectedLightGroupIds);

    private void RestoreSelection(SelectionSnapshot selection, bool publishEvent = false)
    {
        if (HostBridge is { } bridge)
        {
            bridge.ApplySelection(new SelectionUpdate(
                SelectedObjectId: selection.SelectedObjectId,
                ClearSelectedObject: selection.SelectedObjectId is null,
                SelectedBoneIndices: selection.SelectedBoneIndices,
                SelectedMorphIndex: selection.SelectedMorphIndex,
                ClearSelectedMorph: selection.SelectedMorphIndex is null,
                SelectedMaterialIndex: selection.SelectedMaterialIndex,
                ClearSelectedMaterial: selection.SelectedMaterialIndex is null,
                SelectedLightIds: selection.SelectedLightIds,
                SelectedLightGroupIds: selection.SelectedLightGroupIds,
                ActiveInspectorPage: selection.ActiveInspectorPage),
                publishEvent: publishEvent);
        }
        else
        {
            headlessSelection = selection;
            InvalidateWorkspaceSnapshot();
            if (publishEvent)
                PluginService?.EventBus.Publish(new SelectionChangedEvent(DateTimeOffset.UtcNow, CaptureSelectionSummary()));
        }
        InvalidateWorkspaceSnapshot();
    }

    private Dictionary<string, StyleMaterialBindingData> SnapshotStyleGlobals()
        => StyleGlobalParameters.ToDictionary(
            static p => p.Key,
            static p => D3D12StylePluginAdapter.DetachBindingData(p.Value),
            StringComparer.Ordinal);

    private void RestoreStyleGlobals(Dictionary<string, StyleMaterialBindingData>? values)
    {
        StyleGlobalParameters.Clear();
        if (values is null) return;
        foreach (var pair in values)
            StyleGlobalParameters[pair.Key] = D3D12StylePluginAdapter.DetachBindingData(pair.Value);
    }

    private void RestorePostProcessStack(IReadOnlyList<PostProcessEntryConfig>? entries)
    {
        postProcessStack.Clear();
        if (entries is null) return;
        foreach (var entry in entries)
            postProcessStack.Add(DetachPostProcessEntry(entry));
    }

    internal sealed class WorkspacePluginStorageBackend : IPluginProjectStorageBackend
    {
        private readonly object sync = new();
        private PmaLoadedProject? retainedPackage;
        private readonly Dictionary<string, string> writtenExtensions = new(StringComparer.Ordinal);
        private readonly HashSet<string> removedExtensions = new(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> writtenResources = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> removedResources = new(StringComparer.OrdinalIgnoreCase);

        internal Action? OnMutated { get; set; }

        internal void Reset()
        {
            lock (sync)
            {
                retainedPackage = null;
                writtenExtensions.Clear();
                removedExtensions.Clear();
                writtenResources.Clear();
                removedResources.Clear();
            }
        }

        internal void LoadFromPackage(PmaLoadedProject package)
        {
            lock (sync)
            {
                retainedPackage = package;
                writtenExtensions.Clear();
                removedExtensions.Clear();
                writtenResources.Clear();
                removedResources.Clear();
            }
        }

        internal void ApplyToSaveOptions(
            Dictionary<string, JsonElement> extensions,
            HashSet<string> removedExts,
            Dictionary<string, ReadOnlyMemory<byte>> resources,
            HashSet<string> removedRes)
        {
            lock (sync)
            {
                foreach (var removed in removedExtensions)
                    removedExts.Add(removed);

                foreach (var (key, rawJson) in writtenExtensions)
                {
                    removedExts.Remove(key);
                    using var doc = JsonDocument.Parse(rawJson);
                    extensions[key] = doc.RootElement.Clone();
                }

                foreach (var removed in removedResources)
                    removedRes.Add(removed);

                foreach (var (path, bytes) in writtenResources)
                {
                    removedRes.Remove(path);
                    resources[path] = bytes.ToArray();
                }
            }
        }

        public Task<string?> ReadOptionalExtensionJsonAsync(string fullKey, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (sync)
            {
                if (writtenExtensions.TryGetValue(fullKey, out var written))
                    return Task.FromResult<string?>(written);
                if (removedExtensions.Contains(fullKey))
                    return Task.FromResult<string?>(null);
                if (retainedPackage is not null && retainedPackage.OptionalExtensions.TryGetValue(fullKey, out var element))
                    return Task.FromResult<string?>(element.GetRawText());
                return Task.FromResult<string?>(null);
            }
        }

        public Task WriteOptionalExtensionJsonAsync(string fullKey, string json, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (sync)
            {
                removedExtensions.Remove(fullKey);
                writtenExtensions[fullKey] = json;
            }
            OnMutated?.Invoke();
            return Task.CompletedTask;
        }

        public Task<bool> RemoveOptionalExtensionAsync(string fullKey, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool existed;
            lock (sync)
            {
                existed = writtenExtensions.Remove(fullKey);
                if (retainedPackage?.OptionalExtensions.ContainsKey(fullKey) == true)
                {
                    existed |= removedExtensions.Add(fullKey);
                }
            }
            if (existed) OnMutated?.Invoke();
            return Task.FromResult(existed);
        }

        public Task<IReadOnlyList<string>> ListOptionalExtensionKeysAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (sync)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                if (retainedPackage is not null)
                {
                    foreach (var key in retainedPackage.OptionalExtensions.Keys)
                    {
                        if (!removedExtensions.Contains(key))
                            keys.Add(key);
                    }
                }
                foreach (var key in writtenExtensions.Keys)
                    keys.Add(key);
                return Task.FromResult<IReadOnlyList<string>>(keys.Order(StringComparer.Ordinal).ToArray());
            }
        }

        public Task<byte[]?> ReadAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (sync)
            {
                if (writtenResources.TryGetValue(fullPath, out var written))
                    return Task.FromResult<byte[]?>(written.ToArray());
                if (removedResources.Contains(fullPath))
                    return Task.FromResult<byte[]?>(null);
                if (retainedPackage is not null && retainedPackage.ResourcePaths.Any(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase)))
                    return Task.FromResult<byte[]?>(retainedPackage.ReadResource(fullPath));
                return Task.FromResult<byte[]?>(null);
            }
        }

        public Task WriteAdditionalResourceAsync(string fullPath, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (sync)
            {
                removedResources.Remove(fullPath);
                writtenResources[fullPath] = data.ToArray();
            }
            OnMutated?.Invoke();
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAdditionalResourceAsync(string fullPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool existed;
            lock (sync)
            {
                existed = writtenResources.Remove(fullPath);
                if (retainedPackage is not null && retainedPackage.ResourcePaths.Any(p => string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase)))
                {
                    existed |= removedResources.Add(fullPath);
                }
            }
            if (existed) OnMutated?.Invoke();
            return Task.FromResult(existed);
        }

        public Task<IReadOnlyList<string>> ListAdditionalResourcePathsAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (sync)
            {
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (retainedPackage is not null)
                {
                    foreach (var path in retainedPackage.ResourcePaths)
                    {
                        if (!removedResources.Contains(path))
                            paths.Add(path);
                    }
                }
                foreach (var path in writtenResources.Keys)
                    paths.Add(path);
                return Task.FromResult<IReadOnlyList<string>>(paths.Order(StringComparer.OrdinalIgnoreCase).ToArray());
            }
        }
    }
}
