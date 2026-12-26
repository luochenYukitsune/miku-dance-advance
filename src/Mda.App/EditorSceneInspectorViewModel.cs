// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using static Mda.App.EditorLocalization;

namespace Mda.App;

/// <summary>Scene pose drafts use the core VMD evaluator. Only registration calls the project
/// transaction; the host owns persistence and the shared character/scene Undo history.</summary>
public sealed partial class EditorSceneInspectorViewModel : INotifyPropertyChanged
{
    private static readonly PmmCameraPose DefaultCamera = new(new(0, 10, 0), Vector3.Zero, -45, 30, true);
    private static readonly PmmLightPose DefaultLight = new(new(.6f), new(-.5f, -1, .5f));
    private PmmCameraPose baseCamera, cameraPose;
    private PmmLightPose baseLight, lightPose;
    private PmmLightPose? surfaceLight;
    private VmdSelfShadowPose selfShadowPose;
    private readonly Dictionary<int, VmdSelfShadowPose> deferredShadowRestores = [];
    private VmdMotion motion = new();
    private bool primaryLightTrackActive = true;
    private EditorSceneTimelineTrack cameraTimeline = new(SceneTrackKind.Camera, []);
    private EditorSceneTimelineTrack lightTimeline = new(SceneTrackKind.Light, []);
    public bool ShowsPrimaryLightTrack => IsLightInspector && primaryLightTrackActive;
    public EditorSceneTimelineTrack? ActiveTimelineTrack => IsCameraInspector ? cameraTimeline : ShowsPrimaryLightTrack ? lightTimeline : null;

    internal void SetPrimaryLightTrackActive(bool active)
    {
        if (primaryLightTrackActive == active) return;
        primaryLightTrackActive = active; Changed(nameof(ShowsPrimaryLightTrack)); Changed(nameof(ActiveTimelineTrack));
        DraftChanged();
    }

    private void RebuildSceneTimeline()
    {
        cameraTimeline = new(SceneTrackKind.Camera, motion.CameraKeyframes.Select(key => key.Frame));
        lightTimeline = new(SceneTrackKind.Light, motion.LightKeyframes.Select(key => key.Frame));
        Changed(nameof(ActiveTimelineTrack)); Changed(nameof(CameraKeyframeSummary)); Changed(nameof(LightKeyframeSummary));
        RefreshAvailability();
    }
    private SceneMotionAsset? source;
    private VmdSceneTracks tracks = new(new VmdMotion());
    private SceneTrackClipboard? cameraClipboard, lightClipboard;
    private ScenePmmControlState? pmmControls;
    private IReadOnlyDictionary<Guid, (string Name, PmxModel Model)> cameraTargets = new Dictionary<Guid, (string, PmxModel)>();
    private int sceneSelectionIndex, currentFrame;
    private long contextRevision;
    private SceneTrackKind? committingTrack;
    private bool isBusy, cameraDraft, lightDraft, selfShadowDraft, refreshingLocalization;
    private string status = "调整参数后，登记到当前帧";
    private object?[] statusArguments = [];
    private Exception? statusError;
    private decimal? centerX, centerY, centerZ, rotationX, rotationY, rotationZ, distance, fov;
    private decimal? colorR, colorG, colorB, intensity, directionX, directionY, directionZ;
    private bool perspective;

    public EditorSceneInspectorViewModel() : this(DefaultCamera) { }
    public EditorSceneInspectorViewModel(PmmCameraPose camera, PmmLightPose? light = null)
    {
        baseCamera = camera; baseLight = light ?? DefaultLight;
        RegisterCameraKeyframeCommand = new SceneCommand(RegisterCameraKeyframeAsync, () => CanRegisterCamera, ReportCommandFailure);
        RegisterLightKeyframeCommand = new SceneCommand(RegisterLightKeyframeAsync, () => CanRegisterLight, ReportCommandFailure);
        DeleteCameraKeyframeCommand = new SceneCommand(DeleteCameraKeyframeAsync, () => CanDeleteCameraKeyframe, ReportCommandFailure);
        CopyCameraKeyframeCommand = new SceneCommand(() => { CopyCameraKeyframe(); return Task.CompletedTask; }, () => CanCopyCameraKeyframe, ReportCommandFailure);
        PasteCameraKeyframeCommand = new SceneCommand(PasteCameraKeyframeAsync, () => CanPasteCameraKeyframe, ReportCommandFailure);
        DeleteLightKeyframeCommand = new SceneCommand(DeleteLightKeyframeAsync, () => CanDeleteLightKeyframe, ReportCommandFailure);
        CopyLightKeyframeCommand = new SceneCommand(() => { CopyLightKeyframe(); return Task.CompletedTask; }, () => CanCopyLightKeyframe, ReportCommandFailure);
        PasteLightKeyframeCommand = new SceneCommand(PasteLightKeyframeAsync, () => CanPasteLightKeyframe, ReportCommandFailure);
        RevertDraftCommand = new SceneCommand(() => { RevertDraft(); return Task.CompletedTask; }, () => CanRevertDraft, ReportCommandFailure);
        RevertLightDraftCommand = new SceneCommand(() => { RevertLightDraft(); return Task.CompletedTask; }, () => CanRevertLightDraft, ReportCommandFailure);
        LoadPoses();
        Observe(this, static model => model.RefreshLocalization());
    }

    /// <summary>Must atomically commit, or throw without changing the project.</summary>
    public Action<VmdMotion>? CommitSceneMotion { get; set; }
    /// <summary>Project hosts commit the local camera and its retained PMM parent in one Undo step.</summary>
    public Action<VmdMotion, uint, PmmCameraPose?>? CommitSceneMotionWithCameraParent { get; set; }
    /// <summary>Project hosts commit camera deletion or paste while clearing any PMM parent at the target frame in one Undo step.</summary>
    internal Action<VmdMotion, uint>? CommitSceneMotionClearingCameraParent { get; set; }
    /// <summary>SceneTrackEditor owns scene conflicts; character MotionEditPlan is not applicable.</summary>
    public Func<SceneTrackEditPlan, Task<bool>>? ConfirmSceneOverwriteAsync { get; set; }
    /// <summary>Host validation includes raw native numeric text that has no parsed Value.</summary>
    public Func<bool>? ValidateInput { get; set; }
    internal Func<bool>? CanMutateProject { get; set; }
    public void RefreshInputValidation() => RefreshAvailability();
    public Action<string>? ReportStatus { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<PmmCameraPose>? CameraPoseChanged;
    public event Action<PmmLightPose>? LightPoseChanged;
    public event Action<VmdSelfShadowPose>? SelfShadowPoseChanged;
    public ICommand RegisterCameraKeyframeCommand { get; }
    public ICommand RegisterLightKeyframeCommand { get; }
    public ICommand DeleteCameraKeyframeCommand { get; }
    public ICommand CopyCameraKeyframeCommand { get; }
    public ICommand PasteCameraKeyframeCommand { get; }
    public ICommand DeleteLightKeyframeCommand { get; }
    public ICommand CopyLightKeyframeCommand { get; }
    public ICommand PasteLightKeyframeCommand { get; }
    public ICommand RevertDraftCommand { get; }
    public ICommand RevertLightDraftCommand { get; }
    public PmmCameraPose CameraPose => cameraPose;
    /// <summary>Color includes the UI intensity multiplier, as required by VMD's RGB-only light record.</summary>
    public PmmLightPose LightPose => lightPose;
    public bool IsWorldInspector => SceneSelectionIndex == 0;
    public bool IsCameraInspector => SceneSelectionIndex == 1;
    public bool IsLightInspector => SceneSelectionIndex == 2;
    public bool IsBusy => isBusy;
    public bool CanEdit => !IsBusy;
    public bool HasCameraDraft => cameraDraft;
    internal long PoseRevision => contextRevision;
    public bool HasLightDraft => lightDraft;
    internal VmdSelfShadowPose SelfShadowPose => selfShadowPose;
    internal bool HasSelfShadowDraft => selfShadowDraft;
    internal bool HasAnySelfShadowDraft => selfShadowDraft || deferredShadowRestores.Count != 0;
    public bool HasDraft => IsCameraInspector ? HasCameraDraft : ShowsPrimaryLightTrack && HasLightDraft;
    public bool CanRevertDraft => !IsBusy && HasDraft;
    public bool CanRevertLightDraft => !IsBusy && HasLightDraft;
    private bool CanCommitSceneTrack => (CommitSceneMotion is not null || CommitSceneMotionWithCameraParent is not null || CommitSceneMotionClearingCameraParent is not null)
        && CanMutateProject?.Invoke() != false;
    private bool CanCommit => CanCommitSceneTrack && ValidateInput?.Invoke() != false;
    public bool CanRegisterCamera => !IsBusy && CameraIsValid && CanCommit;
    public bool CanRegisterLight => !IsBusy && LightIsValid && CanCommit;
    public bool HasCameraKeyframeAtCurrentFrame => HasSceneKeyframeAt(SceneTrackKind.Camera, (uint)CurrentFrame);
    public bool HasLightKeyframeAtCurrentFrame => HasSceneKeyframeAt(SceneTrackKind.Light, (uint)CurrentFrame);
    public bool HasCameraClipboard => cameraClipboard is { IsEmpty: false };
    public bool HasLightClipboard => lightClipboard is { IsEmpty: false };
    public bool CanDeleteCameraKeyframe => CanDeleteAt(SceneTrackKind.Camera, (uint)CurrentFrame);
    public bool CanCopyCameraKeyframe => CanCopyAt(SceneTrackKind.Camera, (uint)CurrentFrame);
    public bool CanPasteCameraKeyframe => !IsBusy && HasCameraClipboard && CanCommitSceneTrack;
    public bool CanDeleteLightKeyframe => CanDeleteAt(SceneTrackKind.Light, (uint)CurrentFrame);
    public bool CanCopyLightKeyframe => CanCopyAt(SceneTrackKind.Light, (uint)CurrentFrame);
    public bool CanPasteLightKeyframe => !IsBusy && HasLightClipboard && CanCommitSceneTrack;
    internal bool HasSceneKeyframeAt(SceneTrackKind kind, uint frame) => kind switch
    {
        SceneTrackKind.Camera => motion.CameraKeyframes.Any(key => key.Frame == frame),
        SceneTrackKind.Light => motion.LightKeyframes.Any(key => key.Frame == frame),
        SceneTrackKind.SelfShadow => motion.SelfShadowKeyframes.Any(key => key.Frame == frame),
        _ => false
    };
    internal bool CanDeleteAt(SceneTrackKind kind, uint frame) => !IsBusy && CanCommitSceneTrack && HasSceneKeyframeAt(kind, frame);
    internal bool CanCopyAt(SceneTrackKind kind, uint frame) => !IsBusy && CanMutateProject?.Invoke() != false && HasSceneKeyframeAt(kind, frame);
    internal bool CanPasteKind(SceneTrackKind kind) => kind switch
    {
        SceneTrackKind.Camera => CanPasteCameraKeyframe,
        SceneTrackKind.Light => CanPasteLightKeyframe,
        _ => false
    };
    public string Status => Format(status, statusArguments) + statusError?.Message;
    public string FrameSummary => Format("第 {0} 帧", CurrentFrame) + (HasDraft ? Text(" · 未登记") : "");
    public string CameraKeyframeSummary => Format("{0} 个相机关键帧", motion.CameraKeyframes.Count);
    public bool HasCameraParent => cameraPose.ParentModelIndex >= 0;
    public string CameraParentObject => CameraParentTarget() is { } parent && cameraTargets.TryGetValue(parent.ObjectId, out var target)
        ? target.Name : HasCameraParent ? Format("Mda.Text.CameraParentFallback", cameraPose.ParentModelIndex) : Text("Mda.Text.CameraParentNone");
    public string CameraParentBone => CameraParentTarget() is { } parent && cameraTargets.TryGetValue(parent.ObjectId, out var target)
        && (uint)parent.BoneIndex < (uint)target.Model.Bones.Count ? target.Model.Bones[parent.BoneIndex].Name : "";
    public string CameraParentHint => Text("Mda.Text.CameraParentHint");
    public string LightKeyframeSummary => Format("{0} 个灯光关键帧", motion.LightKeyframes.Count);
    public string CameraValidation => CameraIsValid ? "" : Text("请填完整构图参数；视角须在 1–179°，观察中心与距离须能形成有效视图。");
    public string LightValidation => LightIsValid ? "" : Text("请填完整灯光参数；RGB 和强度不能为负，方向不能全为 0。");
    public bool HasCameraValidation => !CameraIsValid;
    public bool HasLightValidation => !LightIsValid;
    public IReadOnlyList<string> Projections => [Text("透视"), Text("正交")];

    public int SceneSelectionIndex
    {
        get => sceneSelectionIndex;
        set
        {
            if (value is < 0 or > 2 || value == sceneSelectionIndex) return;
            sceneSelectionIndex = value; contextRevision++;
            Changed(); Changed(nameof(IsWorldInspector)); Changed(nameof(IsCameraInspector)); Changed(nameof(IsLightInspector));
            Changed(nameof(ShowsPrimaryLightTrack)); Changed(nameof(ActiveTimelineTrack)); DraftChanged();
        }
    }
    public int CurrentFrame
    {
        get => currentFrame;
        set
        {
            value = Math.Max(0, value);
            if (currentFrame == value) return;
            currentFrame = value; contextRevision++; Changed(); LoadPoses();
        }
    }
    public decimal? CameraCenterX { get => centerX; set => SetCamera(ref centerX, value, p => p with { LookAt = p.LookAt with { X = Float(value) } }); }
    public decimal? CameraCenterY { get => centerY; set => SetCamera(ref centerY, value, p => p with { LookAt = p.LookAt with { Y = Float(value) } }); }
    public decimal? CameraCenterZ { get => centerZ; set => SetCamera(ref centerZ, value, p => p with { LookAt = p.LookAt with { Z = Float(value) } }); }
    public decimal? CameraRotationX { get => rotationX; set => SetCamera(ref rotationX, value, p => p with { Angle = p.Angle with { X = Radians(value) } }); }
    public decimal? CameraRotationY { get => rotationY; set => SetCamera(ref rotationY, value, p => p with { Angle = p.Angle with { Y = Radians(value) } }); }
    public decimal? CameraRotationZ { get => rotationZ; set => SetCamera(ref rotationZ, value, p => p with { Angle = p.Angle with { Z = Radians(value) } }); }
    public decimal? CameraDistance { get => distance; set => SetCamera(ref distance, value, p => p.ParentModelIndex >= 0
        ? p with { LookAt = p.LookAt with { Z = Float(value) } } : p with { Distance = Float(value) }); }
    public decimal? CameraFov { get => fov; set => SetCamera(ref fov, value, p => p with { Fov = Float(value) }); }
    public int CameraProjectionIndex
    {
        get => perspective ? 0 : 1;
        set
        {
            if (refreshingLocalization || IsBusy || value is < 0 or > 1 || value == CameraProjectionIndex) return;
            perspective = value == 0; cameraPose = cameraPose with { Perspective = perspective }; cameraDraft = true;
            contextRevision++; Changed(); DraftChanged(); PublishCamera();
        }
    }
    public decimal? LightColorR { get => colorR; set => SetLight(ref colorR, value, true); }
    public decimal? LightColorG { get => colorG; set => SetLight(ref colorG, value, true); }
    public decimal? LightColorB { get => colorB; set => SetLight(ref colorB, value, true); }
    public decimal? LightIntensity { get => intensity; set => SetLight(ref intensity, value, true); }
    public decimal? LightDirectionX { get => directionX; set => SetLight(ref directionX, value, false, 0); }
    public decimal? LightDirectionY { get => directionY; set => SetLight(ref directionY, value, false, 1); }
    public decimal? LightDirectionZ { get => directionZ; set => SetLight(ref directionZ, value, false, 2); }
    public Vector3 LightDirectionVector
    {
        get => lightPose.Direction;
        set
        {
            if (IsBusy || value == lightPose.Direction || !Finite(value) || value.LengthSquared() < 1e-12f) return;
            lightPose = lightPose with { Direction = value };
            directionX = Number(value.X); directionY = Number(value.Y); directionZ = Number(value.Z);
            lightDraft = true; contextRevision++;
            foreach (string name in new[] { nameof(LightDirectionX), nameof(LightDirectionY), nameof(LightDirectionZ) }) Changed(name);
            DraftChanged(); PublishLight();
        }
    }

    /// <summary>Set defaults from persisted host state; absent VMD tracks continue to use them.</summary>
    public void SetBasePoses(PmmCameraPose camera, PmmLightPose light)
    {
        baseCamera = camera; baseLight = light; surfaceLight = null; contextRevision++; LoadPoses();
    }

    // Without a VMD light key, Modern renders the light already present on the model surface.
    internal void SetSurfaceLight(PmmLightPose? light)
    {
        if (surfaceLight == light) return;
        surfaceLight = light;
        if (lightDraft || motion.LightKeyframes.Count != 0) return;
        contextRevision++;
        LoadLight();
        DraftChanged();
    }

    /// <summary>Keep PMM's stored parent IDs separate from the VMD local pose values. The target
    /// comes from the explicit native-name mapping, never the replacement model's ordinal.</summary>
    public void SetPmmCameraContext(SceneProjectSession? project)
    {
        var controls = project?.PmmControls;
        cameraTargets = project is null ? new Dictionary<Guid, (string, PmxModel)>()
            : project.CaptureAuthoredContent().Motions.ToDictionary(actor => actor.ObjectId,
                actor => (project.Objects.Single(item => item.Id == actor.ObjectId).Name, actor.Model));
        if (ReferenceEquals(pmmControls, controls))
        {
            // Names can change in an unrelated project transaction while this immutable
            // control state stays identical. Refresh labels without discarding local edits.
            Changed(nameof(CameraParentObject)); Changed(nameof(CameraParentBone));
            return;
        }
        var previousControls = pmmControls;
        pmmControls = controls;
        if (committingTrack is SceneTrackKind.Light or SceneTrackKind.SelfShadow
            || (cameraDraft && previousControls is not null && controls is not null
                && SameCameraParentAtCurrentFrame(previousControls, controls)))
        {
            Changed(nameof(CameraParentObject)); Changed(nameof(CameraParentBone));
            return;
        }
        contextRevision++; LoadCamera(); DraftChanged();
    }

    private bool SameCameraParentAtCurrentFrame(ScenePmmControlState previous, ScenePmmControlState next)
    {
        var a = previous.CameraAt(CurrentFrame);
        var b = next.CameraAt(CurrentFrame);
        return a.ParentModelIndex == b.ParentModelIndex
            && a.ParentBoneIndex == b.ParentBoneIndex
            && a.IgnoreParentRotation == b.IgnoreParentRotation
            && previous.CameraParentAt(CurrentFrame) == next.CameraParentAt(CurrentFrame);
    }

    /// <summary>Refresh after import, project transaction, Undo or Redo. Identical snapshots retain drafts.</summary>
    public void SetSceneMotion(SceneMotionAsset? asset)
    {
        if (ReferenceEquals(source, asset)) return;
        bool hadSource = source is not null;
        var previousMotion = motion;
        var candidate = new SceneTrackEditor(asset?.Motion ?? new VmdMotion()).ExportMotion();
        var evaluator = new VmdSceneTracks(candidate);
        source = asset; motion = candidate; tracks = evaluator; contextRevision++;
        LoadRegisteredOrAllPoses(hadSource, asset is not null, previousMotion, candidate);
        RebuildSceneTimeline();
    }

    public Task RegisterCameraKeyframeAsync()
    {
        if (!CanRegisterCamera) return Task.CompletedTask;
        uint frame = (uint)CurrentFrame;
        var keyPose = CameraPose.ToKeyframePose();
        var template = motion.CameraKeyframes.LastOrDefault(k => k.Frame == frame);
        // Preserve existing curve bytes. New records use the format's own default curve policy.
        var defaults = template ?? new VmdCameraKeyframe();
        var records = new VmdMotion { CameraKeyframes = [new VmdCameraKeyframe
        {
            Frame = frame, Interest = keyPose.LookAt, Rotation = keyPose.Angle, Distance = keyPose.Distance,
            ViewAngle = checked((uint)MathF.Round(keyPose.Fov)), Perspective = keyPose.Perspective,
            Interpolation = defaults.Interpolation
        }] };
        return ApplyEditAsync(staged => staged.PrepareRegister(records), SceneTrackKind.Camera, "已登记相机关键帧",
            staleStatus: "帧或工程已变化，请重新登记。", failureTemplate: "登记关键帧失败：{0}",
            requireValidInput: true, cameraParentMode: CameraParentCommitMode.Attach);
    }

    public Task RegisterLightKeyframeAsync() => TryRegisterLightKeyframeAsync();

    internal Task<bool> TryRegisterLightKeyframeAsync()
    {
        if (!CanRegisterLight)
        {
            if (!LightIsValid || ValidateInput?.Invoke() == false) SetStatus("请先修正标出的输入值，再应用设置。");
            return Task.FromResult(false);
        }
        var records = new VmdMotion { LightKeyframes = [new VmdLightKeyframe
        { Frame = (uint)CurrentFrame, Color = LightPose.Color, Direction = LightPose.Direction }] };
        return ApplyEditAsync(staged => staged.PrepareRegister(records), SceneTrackKind.Light, "已登记主光关键帧",
            staleStatus: "帧或工程已变化，请重新登记。", failureTemplate: "登记关键帧失败：{0}",
            requireValidInput: true, cameraParentMode: CameraParentCommitMode.Preserve);
    }

    public Task DeleteCameraKeyframeAsync() => DeleteSceneKeyframeAsync(SceneTrackKind.Camera, "Mda.Text.SceneTrack.DeletedCamera");

    public Task DeleteLightKeyframeAsync() => DeleteSceneKeyframeAsync(SceneTrackKind.Light, "Mda.Text.SceneTrack.DeletedLight");

    public void CopyCameraKeyframe() => CopySceneKeyframe(SceneTrackKind.Camera, "Mda.Text.SceneTrack.CopiedCamera");

    public void CopyLightKeyframe() => CopySceneKeyframe(SceneTrackKind.Light, "Mda.Text.SceneTrack.CopiedLight");

    public Task PasteCameraKeyframeAsync() => PasteSceneKeyframeAsync(SceneTrackKind.Camera, cameraClipboard, "Mda.Text.SceneTrack.PastedCamera");

    public Task PasteLightKeyframeAsync() => PasteSceneKeyframeAsync(SceneTrackKind.Light, lightClipboard, "Mda.Text.SceneTrack.PastedLight");

    private Task DeleteSceneKeyframeAsync(SceneTrackKind kind, string success)
    {
        uint frame = (uint)CurrentFrame;
        if (!CanDeleteAt(kind, frame)) return Task.CompletedTask;
        return ApplyEditAsync(staged => staged.PrepareDelete([new SceneKeyframeAddress(kind, frame)]), kind, success,
            staleStatus: "编辑对象已变化，请重新操作", failurePrefix: "关键帧编辑失败：",
            missingCommitStatus: "请先载入模型。", requireValidInput: false,
            cameraParentMode: kind == SceneTrackKind.Camera ? CameraParentCommitMode.Clear : CameraParentCommitMode.Preserve);
    }

    private void CopySceneKeyframe(SceneTrackKind kind, string success)
    {
        uint frame = (uint)CurrentFrame;
        if (!CanCopyAt(kind, frame)) return;
        try
        {
            var copied = new SceneTrackEditor(motion).CopySelection([new SceneKeyframeAddress(kind, frame)]);
            if (copied.IsEmpty) return;
            if (kind == SceneTrackKind.Camera) cameraClipboard = copied;
            else if (kind == SceneTrackKind.Light) lightClipboard = copied;
            SetStatus(success);
            RefreshAvailability();
        }
        catch (Exception ex) { SetFailure("复制失败：", ex); }
    }

    private Task PasteSceneKeyframeAsync(SceneTrackKind kind, SceneTrackClipboard? clipboard, string success)
    {
        if (!CanPasteKind(kind) || clipboard is not { IsEmpty: false }) return Task.CompletedTask;
        uint targetFrame = (uint)CurrentFrame;
        return ApplyEditAsync(staged => staged.PreparePaste(clipboard, targetFrame), kind, success,
            staleStatus: "编辑对象已变化，请重新操作", failurePrefix: "粘贴关键帧失败：",
            missingCommitStatus: "请先载入模型。", requireValidInput: false,
            cameraParentMode: kind == SceneTrackKind.Camera ? CameraParentCommitMode.Clear : CameraParentCommitMode.Preserve);
    }

    public void RevertDraft()
    {
        if (!CanRevertDraft) return;
        contextRevision++;
        if (IsCameraInspector) LoadCamera();
        else if (IsLightInspector) LoadLight();
        DraftChanged(); SetStatus("已恢复当前帧的已登记参数");
    }

    public void RevertLightDraft()
    {
        if (!CanRevertLightDraft) return;
        contextRevision++;
        LoadLight();
        DraftChanged(); SetStatus("已恢复当前帧的已登记参数");
    }

    public void DiscardAllDrafts() => DiscardSceneDrafts(includeSelfShadowDraft: true);

    internal void DiscardSceneDrafts(bool includeSelfShadowDraft)
    {
        if (includeSelfShadowDraft) deferredShadowRestores.Clear();
        if (IsBusy) return;
        contextRevision++;
        LoadCamera();
        LoadLight();
        if (includeSelfShadowDraft) LoadSelfShadow();
        DraftChanged();
    }

    private enum CameraParentCommitMode { Preserve, Attach, Clear }

    private async Task<bool> ApplyEditAsync(
        Func<SceneTrackEditor, SceneTrackEditPlan> prepare,
        SceneTrackKind kind,
        string success,
        string staleStatus,
        string? failureTemplate = null,
        string? failurePrefix = null,
        string missingCommitStatus = "请先载入模型或打开工程，再登记关键帧。",
        bool requireValidInput = false,
        CameraParentCommitMode cameraParentMode = CameraParentCommitMode.Preserve)
    {
        if (IsBusy || (requireValidInput && ValidateInput?.Invoke() == false)) return false;
        isBusy = true; RefreshAvailability();
        long revision = contextRevision;
        try
        {
            if (CommitSceneMotion is null && CommitSceneMotionWithCameraParent is null && CommitSceneMotionClearingCameraParent is null)
            { SetStatus(missingCommitStatus); return false; }
            var staged = new SceneTrackEditor(motion);
            var plan = prepare(staged);
            if (plan.Conflicts.Count != 0 && (ConfirmSceneOverwriteAsync is null || !await ConfirmSceneOverwriteAsync(plan)))
            { SetStatus("已取消覆盖关键帧"); return false; }
            if (revision != contextRevision) { SetStatus(staleStatus); return false; }
            if (requireValidInput ? !CanCommit : !CanCommitSceneTrack) return false;
            staged.Apply(plan, confirmOverwrite: plan.Conflicts.Count != 0);
            if (staged.Revision == 0) return false;
            var candidate = staged.ExportMotion();
            committingTrack = kind;
            try
            {
                uint frame = checked((uint)CurrentFrame);
                if (cameraParentMode == CameraParentCommitMode.Clear && CommitSceneMotionClearingCameraParent is { } clearCommit)
                    clearCommit(candidate, frame);
                else if (CommitSceneMotionWithCameraParent is { } commit)
                    commit(candidate, frame, cameraParentMode == CameraParentCommitMode.Attach ? cameraPose : null);
                else CommitSceneMotion!(candidate);
                if (revision == contextRevision)
                {
                    motion = candidate; tracks = new(candidate); contextRevision++; LoadRegisteredOrAllPoses();
                    RebuildSceneTimeline();
                }
            }
            finally { committingTrack = null; }
            SetStatus(success);
            return true;
        }
        catch (Exception ex)
        {
            if (failureTemplate is not null) SetStatus(failureTemplate, ex.Message);
            else SetFailure(failurePrefix ?? "关键帧编辑失败：", ex);
            return false;
        }
        finally { isBusy = false; RefreshAvailability(); }
    }

    private void LoadPoses() { LoadCamera(); LoadLight(); LoadSelfShadow(); DraftChanged(); }
    private void LoadRegisteredOrAllPoses()
    {
        // The project's synchronous Changed callback can refresh during CommitSceneMotion.
        // Registering a camera must not discard an unrelated, unregistered light draft (or vice versa).
        if (committingTrack == SceneTrackKind.Camera) { LoadCamera(); DraftChanged(); }
        else if (committingTrack == SceneTrackKind.Light) { LoadLight(); DraftChanged(); }
        else if (committingTrack == SceneTrackKind.SelfShadow) { LoadSelfShadow(); DraftChanged(); }
        else LoadPoses();
    }
    private void LoadRegisteredOrAllPoses(bool hadSource, bool hasAsset, VmdMotion previousMotion, VmdMotion nextMotion)
    {
        if (committingTrack.HasValue)
        {
            LoadRegisteredOrAllPoses();
            return;
        }
        // Undoing the first paste and redoing the last deletion also cross the empty-asset
        // boundary. Only a document change discards unrelated drafts (RefreshWorkspace).
        if (!hadSource || !hasAsset)
        {
            if (!cameraDraft) LoadCamera();
            if (!lightDraft) LoadLight();
            if (!selfShadowDraft) LoadSelfShadow();
            DraftChanged();
            return;
        }
        bool reloadCamera = !cameraDraft && !CameraTracksEqual(previousMotion.CameraKeyframes, nextMotion.CameraKeyframes);
        bool reloadLight = !lightDraft && !LightTracksEqual(previousMotion.LightKeyframes, nextMotion.LightKeyframes);
        bool reloadShadow = !selfShadowDraft && !SelfShadowTracksEqual(previousMotion.SelfShadowKeyframes, nextMotion.SelfShadowKeyframes);
        if (reloadCamera) LoadCamera();
        if (reloadLight) LoadLight();
        if (reloadShadow) LoadSelfShadow();
        if (reloadCamera || reloadLight) DraftChanged();
    }
    internal static bool CameraTracksEqual(IReadOnlyList<VmdCameraKeyframe> a, IReadOnlyList<VmdCameraKeyframe> b)
        => SceneTrackEquality.CameraTracksEqual(a, b);
    internal static bool LightTracksEqual(IReadOnlyList<VmdLightKeyframe> a, IReadOnlyList<VmdLightKeyframe> b)
        => SceneTrackEquality.LightTracksEqual(a, b);
    internal static bool SelfShadowTracksEqual(IReadOnlyList<VmdSelfShadowKeyframe> a, IReadOnlyList<VmdSelfShadowKeyframe> b)
        => SceneTrackEquality.SelfShadowTracksEqual(a, b);
    private void LoadCamera()
    {
        cameraDraftGeneration++;
        // As in SceneAnimationSession.CameraPose, an empty VMD track still has the PMM initial pose.
        var retained = pmmControls?.CameraAt(CurrentFrame);
        cameraPose = tracks.CameraAt(CurrentFrame) ?? retained ?? baseCamera;
        if (retained is { } parent)
        {
            cameraPose = cameraPose with { ParentModelIndex = parent.ParentModelIndex, ParentBoneIndex = parent.ParentBoneIndex,
                IgnoreParentRotation = parent.IgnoreParentRotation };
        }
        ReadCameraFields(); cameraDraft = false;
        PublishCamera();
    }
    public void SetCameraDraft(PmmCameraPose pose)
    {
        if (IsBusy || cameraPose == pose) return;
        _ = pose.CreateCamera().ViewProjection(1, 1);
        cameraPose = pose; ReadCameraFields(); cameraDraft = true;
        contextRevision++; DraftChanged(); PublishCamera();
    }
    public void RestoreCameraPoseWithoutDraft(PmmCameraPose pose)
    {
        if (IsBusy) return;
        if (cameraPose == pose && !cameraDraft) return;
        _ = pose.CreateCamera().ViewProjection(1, 1);
        cameraPose = pose; ReadCameraFields(); cameraDraft = false;
        contextRevision++; DraftChanged(); PublishCamera();
    }
    /// <summary>Restores PMM's saved unregistered main light without changing its keyframes.</summary>
    public void SetLightDraft(PmmLightPose pose)
    {
        if (IsBusy || lightPose == pose) return;
        ApplyLightState(pose, draft: true);
    }
    public void RestoreLightPoseWithoutDraft(PmmLightPose pose)
    {
        if (IsBusy) return;
        if (lightPose == pose && !lightDraft) return;
        ApplyLightState(pose, draft: false);
    }
    internal void SetCameraDraftFromPlugin(PmmCameraPose pose)
    {
        _ = pose.CreateCamera().ViewProjection(1, 1);
        cameraPose = pose; ReadCameraFields(); cameraDraft = true;
        contextRevision++; DraftChanged(); PublishCamera();
    }
    internal void RestoreCameraPoseWithoutDraftFromPlugin(PmmCameraPose pose)
    {
        _ = pose.CreateCamera().ViewProjection(1, 1);
        cameraPose = pose; ReadCameraFields(); cameraDraft = false;
        contextRevision++; DraftChanged(); PublishCamera();
    }
    internal void ClearCameraDraftFromPlugin()
    {
        contextRevision++;
        LoadCamera();
        DraftChanged();
    }
    internal void SetLightDraftFromPlugin(PmmLightPose pose) => ApplyLightState(pose, draft: true);
    internal void RestoreLightPoseWithoutDraftFromPlugin(PmmLightPose pose) => ApplyLightState(pose, draft: false);
    internal void ClearLightDraftFromPlugin()
    {
        contextRevision++;
        LoadLight();
        DraftChanged();
    }
    private void ApplyLightState(PmmLightPose pose, bool draft)
    {
        lightPose = pose;
        colorR = Number(pose.Color.X); colorG = Number(pose.Color.Y); colorB = Number(pose.Color.Z); intensity = 1;
        directionX = Number(pose.Direction.X); directionY = Number(pose.Direction.Y); directionZ = Number(pose.Direction.Z);
        lightDraft = draft; contextRevision++;
        foreach (string name in new[] { nameof(LightColorR), nameof(LightColorG), nameof(LightColorB), nameof(LightIntensity), nameof(LightDirectionX), nameof(LightDirectionY), nameof(LightDirectionZ) }) Changed(name);
        DraftChanged(); PublishLight();
    }
    internal void SetSelfShadowDraft(VmdSelfShadowPose pose)
    {
        if (deferredShadowRestores.ContainsKey(CurrentFrame)) deferredShadowRestores[CurrentFrame] = pose;
        selfShadowPose = pose;
        selfShadowDraft = true;
        contextRevision++;
        PublishSelfShadow();
    }
    internal void RestoreSelfShadowPoseWithoutDraft(VmdSelfShadowPose pose)
    {
        deferredShadowRestores.Remove(CurrentFrame);
        selfShadowPose = pose;
        selfShadowDraft = false;
        contextRevision++;
        PublishSelfShadow();
    }
    internal void ClearSelfShadowDraftFromPlugin()
    {
        deferredShadowRestores.Remove(CurrentFrame);
        contextRevision++;
        LoadSelfShadow();
    }

    // Registration and discard include pending undo restores, but the viewport
    // and plugin pose always describe only the selected frame.
    internal IReadOnlyList<VmdSelfShadowKeyframe> CaptureSelfShadowDrafts()
    {
        var keys = new List<VmdSelfShadowKeyframe>();
        foreach (var (frame, pose) in deferredShadowRestores)
            keys.Add(new() { Frame = (uint)frame, Mode = pose.Mode, Distance = pose.Distance });
        if (selfShadowDraft && !deferredShadowRestores.ContainsKey(CurrentFrame))
            keys.Add(new() { Frame = (uint)CurrentFrame, Mode = selfShadowPose.Mode, Distance = selfShadowPose.Distance });
        keys.Sort((left, right) => left.Frame.CompareTo(right.Frame));
        return keys;
    }

    // Visiting a frame is not a decision to register or discard its restored draft.
    internal void RestoreRegisteredShadowDraft(int frame, VmdSelfShadowPose? draft)
    {
        contextRevision++;
        if (draft is { } pose) deferredShadowRestores[frame] = pose;
        else deferredShadowRestores.Remove(frame);
        if (CurrentFrame == frame) LoadSelfShadow();
    }

    private void LoadSelfShadow()
    {
        selfShadowDraft = deferredShadowRestores.TryGetValue(CurrentFrame, out var restored);
        selfShadowPose = selfShadowDraft ? restored : tracks.SelfShadowAt(CurrentFrame) ?? new VmdSelfShadowPose(0, 0f);
        PublishSelfShadow();
    }
    private void PublishSelfShadow()
    {
        Changed(nameof(SelfShadowPose));
        Changed(nameof(HasSelfShadowDraft));
        if (selfShadowPose.Mode <= 2 && float.IsFinite(selfShadowPose.Distance))
            SelfShadowPoseChanged?.Invoke(selfShadowPose);
    }
    private void ReadCameraFields()
    {
        centerX = Number(cameraPose.LookAt.X); centerY = Number(cameraPose.LookAt.Y); centerZ = Number(cameraPose.LookAt.Z);
        rotationX = Number(cameraPose.Angle.X * (180 / MathF.PI)); rotationY = Number(cameraPose.Angle.Y * (180 / MathF.PI)); rotationZ = Number(cameraPose.Angle.Z * (180 / MathF.PI));
        distance = Number(cameraPose.CameraDepth); fov = Number(cameraPose.Fov); perspective = cameraPose.Perspective;
        foreach (string name in new[] { nameof(CameraCenterX), nameof(CameraCenterY), nameof(CameraCenterZ), nameof(CameraRotationX), nameof(CameraRotationY), nameof(CameraRotationZ), nameof(CameraDistance), nameof(CameraFov), nameof(CameraProjectionIndex) }) Changed(name);
    }
    private void LoadLight()
    {
        lightDraftGeneration++;
        lightPose = tracks.LightAt(CurrentFrame) ?? surfaceLight ?? baseLight;
        // VMD stores radiance RGB only. Intensity starts at one on load, retaining every original RGB bit.
        colorR = Number(lightPose.Color.X); colorG = Number(lightPose.Color.Y); colorB = Number(lightPose.Color.Z); intensity = 1;
        directionX = Number(lightPose.Direction.X); directionY = Number(lightPose.Direction.Y); directionZ = Number(lightPose.Direction.Z); lightDraft = false;
        foreach (string name in new[] { nameof(LightColorR), nameof(LightColorG), nameof(LightColorB), nameof(LightIntensity), nameof(LightDirectionX), nameof(LightDirectionY), nameof(LightDirectionZ) }) Changed(name);
        PublishLight();
    }
    private void SetCamera(ref decimal? field, decimal? value, Func<PmmCameraPose, PmmCameraPose> update, [CallerMemberName] string? name = null)
    {
        if (IsBusy || field == value) return;
        field = value;
        if (value.HasValue) cameraPose = update(cameraPose);
        if (cameraPose.ParentModelIndex >= 0 && name is nameof(CameraCenterZ) or nameof(CameraDistance))
        {
            centerZ = distance = value;
            Changed(name == nameof(CameraCenterZ) ? nameof(CameraDistance) : nameof(CameraCenterZ));
        }
        cameraDraft = true; contextRevision++; Changed(name); DraftChanged(); PublishCamera();
    }
    private void SetLight(ref decimal? field, decimal? value, bool color, int axis = 0, [CallerMemberName] string? name = null)
    {
        if (IsBusy || field == value) return;
        field = value;
        if (color && TryLightRadiance(out var radiance))
            lightPose = lightPose with { Color = radiance };
        else if (!color && value.HasValue)
        {
            var direction = lightPose.Direction;
            if (axis == 0) direction.X = Float(value); else if (axis == 1) direction.Y = Float(value); else direction.Z = Float(value);
            lightPose = lightPose with { Direction = direction };
        }
        lightDraft = true; contextRevision++; Changed(name); DraftChanged(); PublishLight();
    }

    private bool CameraIsValid => centerX.HasValue && centerY.HasValue && centerZ.HasValue
        && rotationX.HasValue && rotationY.HasValue && rotationZ.HasValue && distance.HasValue && fov.HasValue
        && cameraPose.Fov is >= 1 and <= 179 && CameraCanRender();
    private bool LightIsValid => colorR is >= 0 && colorG is >= 0 && colorB is >= 0 && intensity is >= 0
        && directionX.HasValue && directionY.HasValue && directionZ.HasValue
        && TryLightRadiance(out _)
        && Finite(lightPose.Color) && Finite(lightPose.Direction) && float.IsFinite(lightPose.Direction.LengthSquared()) && lightPose.Direction.LengthSquared() >= 1e-12f;
    private bool TryLightRadiance(out Vector3 radiance)
    {
        radiance = default;
        if (!colorR.HasValue || !colorG.HasValue || !colorB.HasValue || !intensity.HasValue) return false;
        radiance = new Vector3(Float(colorR), Float(colorG), Float(colorB)) * Float(intensity);
        return Finite(radiance);
    }
    private void PublishCamera()
    {
        Changed(nameof(CameraPose)); Changed(nameof(HasCameraParent)); Changed(nameof(CameraParentObject));
        Changed(nameof(CameraParentBone)); Changed(nameof(CameraParentHint));
        if (CameraIsValid) CameraPoseChanged?.Invoke(cameraPose);
    }
    private void PublishLight() { SyncMainLightHemisphere(); Changed(nameof(LightPose)); Changed(nameof(LightDirectionVector)); Changed(nameof(LightAzimuth)); Changed(nameof(LightElevation)); Changed(nameof(IsMainLightBacklit)); Changed(nameof(MainLightHemisphereLabel)); if (LightIsValid) LightPoseChanged?.Invoke(lightPose); }
    private void DraftChanged()
    {
        Changed(nameof(HasCameraDraft)); Changed(nameof(HasLightDraft)); Changed(nameof(HasDraft)); Changed(nameof(FrameSummary));
        Changed(nameof(CameraValidation)); Changed(nameof(HasCameraValidation)); Changed(nameof(LightValidation)); Changed(nameof(HasLightValidation));
        RefreshAvailability();
    }
    private void RefreshAvailability()
    {
        Changed(nameof(IsBusy)); Changed(nameof(CanEdit)); Changed(nameof(CanRegisterCamera)); Changed(nameof(CanRegisterLight));
        Changed(nameof(HasCameraKeyframeAtCurrentFrame)); Changed(nameof(HasLightKeyframeAtCurrentFrame));
        Changed(nameof(HasCameraClipboard)); Changed(nameof(HasLightClipboard));
        Changed(nameof(CanDeleteCameraKeyframe)); Changed(nameof(CanCopyCameraKeyframe)); Changed(nameof(CanPasteCameraKeyframe));
        Changed(nameof(CanDeleteLightKeyframe)); Changed(nameof(CanCopyLightKeyframe)); Changed(nameof(CanPasteLightKeyframe));
        Changed(nameof(CanRevertDraft)); Changed(nameof(CanRevertLightDraft));
        if (!presentation.TryDeferCommands()) RaiseCommandAvailabilityChanged();
    }
    private void RaiseCommandAvailabilityChanged()
    {
        foreach (var command in new[]
        {
            RegisterCameraKeyframeCommand, RegisterLightKeyframeCommand,
            DeleteCameraKeyframeCommand, CopyCameraKeyframeCommand, PasteCameraKeyframeCommand,
            DeleteLightKeyframeCommand, CopyLightKeyframeCommand, PasteLightKeyframeCommand,
            RevertDraftCommand, RevertLightDraftCommand
        }) ((SceneCommand)command).Refresh();
    }
    private void SetStatus(string value, params object?[] arguments)
    { status = value; statusArguments = arguments; statusError = null; Changed(nameof(Status)); ReportStatus?.Invoke(Status); }
    private void SetFailure(string prefix, Exception error)
    { status = prefix; statusArguments = []; statusError = error; Changed(nameof(Status)); ReportStatus?.Invoke(Status); }
    private void ReportCommandFailure(Exception error) => SetFailure("操作失败：", error);
    private void RefreshLocalization()
    {
        refreshingLocalization = true;
        try { Changed(null); }
        finally { refreshingLocalization = false; }
        Changed(nameof(CameraProjectionIndex));
    }
    private static float Float(decimal? value) => (float)(value ?? 0);
    private static float Radians(decimal? value) => Float(value) * (MathF.PI / 180);
    private bool CameraCanRender()
    {
        try { _ = cameraPose.CreateCamera().ViewProjection(1, 1); return true; }
        catch (ArgumentException) { return false; }
    }
    private ScenePmmCameraParent? CameraParentTarget()
    {
        if (!HasCameraParent || pmmControls is null) return null;
        return pmmControls.ResolveCameraParent(cameraPose);
    }
    private static decimal? Number(float value)
    {
        if (!float.IsFinite(value)) return null;
        try { return (decimal)value; }
        catch (OverflowException) { return null; }
    }
    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    private readonly EditorDeferredPresentation presentation = new();
    /// <summary>Playback presentation: notifications raised while deferred wait for FlushPresentation.</summary>
    internal void DeferPresentation(bool defer) => presentation.IsDeferring = defer;
    internal bool HasDeferredPresentation => presentation.HasPending;
    internal void FlushPresentation() => presentation.Flush(name => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)), RaiseCommandAvailabilityChanged);
    private void Changed([CallerMemberName] string? name = null)
    { if (!presentation.TryDefer(name)) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name)); }
    private sealed class SceneCommand(Func<Task> action, Func<bool> canExecute, Action<Exception>? onError = null) : ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => canExecute();
        public async void Execute(object? parameter)
        {
            if (!CanExecute(parameter)) return;
            try
            {
                await action();
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceError("SceneCommand failed: {0}", error);
                try { onError?.Invoke(error); }
                catch (Exception handlerError)
                {
                    System.Diagnostics.Trace.TraceError("SceneCommand error handler failed: {0}", handlerError);
                }
            }
        }
        public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
