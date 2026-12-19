// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats;

namespace Yukiori.Application;

public sealed partial class ScenePmmControlState
{
    private static readonly PmmLightPose DefaultLightPose = new(new(.6f), new(-.5f, -1, .5f));
    /// <summary>Registers the explicit parent-local editor camera with its original target in one immutable candidate.
    /// The project owner must publish the matching scene VMD in the same Edit transaction.</summary>
    public ScenePmmControlState WithCameraParent(uint frame, PmmCameraPose pose)
    {
        if (frame > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(frame));
        pose = pose.ToKeyframePose();
        _ = ResolveCameraParent(pose);
        if (!float.IsFinite(pose.Fov) || pose.Fov != MathF.Truncate(pose.Fov) || pose.Fov < 1 || pose.Fov > 179)
            throw new ArgumentOutOfRangeException(nameof(pose), "A registered PMM camera requires an integer FOV from 1 through 179.");
        var source = ExportDocument();
        var old = new[] { source.Camera.InitialKeyframe }.Concat(source.Camera.Keyframes).OrderBy(k => k.Frame).ToArray();
        var anchor = old.LastOrDefault(k => k.Frame <= frame) ?? old[0];
        var records = old.Where(k => k.Frame != frame).Append(new PmmCameraKeyframe
        {
            Frame = (int)frame, Distance = pose.Distance, LookAt = pose.LookAt, Angle = pose.Angle,
            Fov = (int)pose.Fov, Perspective = pose.Perspective, ParentModelIndex = pose.ParentModelIndex,
            ParentBoneIndex = pose.ParentBoneIndex, Interpolation = anchor.Interpolation.ToArray(), Selected = anchor.Selected,
        }).OrderBy(k => k.Frame).Select(k => CloneCameraKeyframe(k)).ToArray();
        var settings = WithSavedCameraParent(source.Settings, pose.ParentModelIndex, pose.ParentBoneIndex);
        return RebuildCameraTrack(source, records, pose.LookAt, pose.Angle, new(pose.ViewOffset, pose.Distance),
            pose.Perspective, pose.Fov, (int)frame, settings);
    }

    /// <summary>Removes any authored PMM camera parent record at <paramref name="frame"/> in one immutable candidate.
    /// Frame 0 retains the mandatory PMM initial record with its parent detached (-1, -1); later frames remove the record.
    /// When <paramref name="clearSavedParent"/> is true or detaching leaves only the detached frame-0 record,
    /// the retained saved camera parent (<see cref="PmmSettings.CameraLookAtModelIndex"/> and
    /// <see cref="PmmSettings.CameraLookAtBoneIndex"/>) is also reset to (-1, -1).</summary>
    public ScenePmmControlState WithoutCameraParent(uint frame, bool clearSavedParent = false)
    {
        if (frame > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(frame));
        int target = (int)frame;
        var source = ExportDocument();
        var old = new[] { source.Camera.InitialKeyframe }.Concat(source.Camera.Keyframes).OrderBy(k => k.Frame).ToArray();
        if (target == 0)
        {
            var initial = old.FirstOrDefault(k => k.Frame == 0) ?? old[0];
            var detached = CloneCameraKeyframe(initial, frame: 0, parentModelIndex: -1, parentBoneIndex: -1);
            var records = new[] { detached }.Concat(old.Where(k => k.Frame != 0).Select(k => CloneCameraKeyframe(k))).ToArray();
            bool resetSaved = clearSavedParent || records.Length == 1;
            bool keyUnchanged = old.Length > 0 && old[0].Frame == 0 && old[0].ParentModelIndex < 0 && !old.Skip(1).Any(k => k.Frame == 0);
            bool savedUnchanged = !resetSaved || HasClearedSavedCameraParent(source.Settings);
            if (keyUnchanged && savedUnchanged)
                return this;
            var settings = resetSaved && !HasClearedSavedCameraParent(source.Settings)
                ? WithSavedCameraParent(source.Settings, -1, -1)
                : source.Settings;
            return RebuildCameraTrack(source, records, source.Camera.LookAt, source.Camera.Angle, source.Camera.Position,
                source.Camera.Perspective, source.CameraFov, source.CurrentFrame, settings);
        }
        if (!old.Any(k => k.Frame == target))
        {
            if (!clearSavedParent || HasClearedSavedCameraParent(source.Settings))
                return this;
            return WithSceneState(source, settings: WithSavedCameraParent(source.Settings, -1, -1));
        }
        var remaining = old.Where(k => k.Frame != target).Select(k => CloneCameraKeyframe(k)).ToArray();
        if (remaining.Length == 0)
        {
            if (!clearSavedParent || HasClearedSavedCameraParent(source.Settings))
                return this;
            return WithSceneState(source, settings: WithSavedCameraParent(source.Settings, -1, -1));
        }
        bool clearSaved = clearSavedParent || (remaining.Length == 1 && remaining[0].Frame == 0 && remaining[0].ParentModelIndex < 0);
        var updatedSettings = clearSaved && !HasClearedSavedCameraParent(source.Settings)
            ? WithSavedCameraParent(source.Settings, -1, -1)
            : source.Settings;
        return RebuildCameraTrack(source, remaining, source.Camera.LookAt, source.Camera.Angle, source.Camera.Position,
            source.Camera.Perspective, source.CameraFov, source.CurrentFrame, updatedSettings);
    }

    /// <summary>Detaches every retained PMM camera parent record and clears the saved camera parent
    /// (<see cref="PmmSettings.CameraLookAtModelIndex"/> and <see cref="PmmSettings.CameraLookAtBoneIndex"/>)
    /// so emptying the camera track does not resurrect stale camera parents on export.</summary>
    public ScenePmmControlState WithoutCameraTrack()
    {
        var source = ExportDocument();
        var initial = source.Camera.InitialKeyframe;
        if (source.Camera.Keyframes.Count == 0
            && initial.Frame == 0
            && initial.ParentModelIndex < 0
            && HasClearedSavedCameraParent(source.Settings))
            return this;
        var detached = CloneCameraKeyframe(initial, frame: 0, parentModelIndex: -1, parentBoneIndex: -1);
        var settings = HasClearedSavedCameraParent(source.Settings)
            ? source.Settings
            : WithSavedCameraParent(source.Settings, -1, -1);
        return RebuildCameraTrack(source, [detached], source.Camera.LookAt, source.Camera.Angle, source.Camera.Position,
            source.Camera.Perspective, source.CameraFov, source.CurrentFrame, settings);
    }

    /// <summary>Resets the retained PMM light track to a single neutral frame-0 default record so
    /// clearing all authored light keyframes does not resurrect stale PMM light animation on export.</summary>
    public ScenePmmControlState WithoutLightTrack(PmmLightPose? fallback = null)
    {
        var pose = fallback ?? DefaultLightPose;
        if (!float.IsFinite(pose.Color.X) || !float.IsFinite(pose.Color.Y) || !float.IsFinite(pose.Color.Z)
            || !float.IsFinite(pose.Direction.X) || !float.IsFinite(pose.Direction.Y) || !float.IsFinite(pose.Direction.Z))
            throw new ArgumentOutOfRangeException(nameof(fallback), "A PMM light pose requires finite color and direction values.");
        var source = ExportDocument();
        var current = source.Light;
        if (current.Keyframes.Count == 0
            && current.InitialKeyframe.Frame == 0
            && current.InitialKeyframe.ObjectIndex == 0
            && current.InitialKeyframe.RecordIndex == 0
            && current.InitialKeyframe.PreviousIndex == 0
            && current.InitialKeyframe.NextIndex == 0
            && !current.InitialKeyframe.Selected
            && current.InitialKeyframe.Color == pose.Color
            && current.InitialKeyframe.Direction == pose.Direction
            && current.Color == pose.Color
            && current.Direction == pose.Direction)
            return this;
        var light = new PmmLight
        {
            Offset = current.Offset,
            InitialKeyframe = new PmmLightKeyframe
            {
                Frame = 0, ObjectIndex = 0, RecordIndex = 0, PreviousIndex = 0, NextIndex = 0,
                Color = pose.Color, Direction = pose.Direction, Selected = false
            },
            Keyframes = [],
            Color = pose.Color,
            Direction = pose.Direction,
        };
        return WithSceneState(source, light: light);
    }

    private static bool HasClearedSavedCameraParent(PmmSettings s)
        => s.CameraLookAtModelIndex == -1 && s.CameraLookAtBoneIndex == -1;

    private static PmmSettings WithSavedCameraParent(PmmSettings s, int modelIndex, int boneIndex) => new()
    {
        Offset = s.Offset, HorizontalScroll = s.HorizontalScroll, HorizontalScrollThumb = s.HorizontalScrollThumb,
        EditingMode = s.EditingMode, CameraLookMode = s.CameraLookMode, LoopEnabled = s.LoopEnabled,
        BeginFrameEnabled = s.BeginFrameEnabled, EndFrameEnabled = s.EndFrameEnabled, BeginFrame = s.BeginFrame, EndFrame = s.EndFrame,
        AudioEnabled = s.AudioEnabled, AudioPath = s.AudioPath, VideoOffsetX = s.VideoOffsetX, VideoOffsetY = s.VideoOffsetY,
        VideoScale = s.VideoScale, VideoPath = s.VideoPath, VideoEnabledRaw = s.VideoEnabledRaw,
        ImageOffsetX = s.ImageOffsetX, ImageOffsetY = s.ImageOffsetY, ImageScale = s.ImageScale, ImagePath = s.ImagePath, ImageEnabled = s.ImageEnabled,
        InformationShown = s.InformationShown, GridAndAxisShown = s.GridAndAxisShown, GroundShadowShown = s.GroundShadowShown,
        PreferredFps = s.PreferredFps, ScreenCaptureMode = s.ScreenCaptureMode, AccessoryIndexAfterModels = s.AccessoryIndexAfterModels,
        GroundShadowBrightness = s.GroundShadowBrightness, TranslucentGroundShadowEnabled = s.TranslucentGroundShadowEnabled,
        PhysicsSimulationMode = s.PhysicsSimulationMode, EdgeColorRgb = s.EdgeColorRgb, BlackBackgroundEnabled = s.BlackBackgroundEnabled,
        CameraLookAtModelIndex = modelIndex, CameraLookAtBoneIndex = boneIndex, UnknownMatrix = s.UnknownMatrix,
        FollowingLookAtRaw = s.FollowingLookAtRaw, UnknownBooleanRaw = s.UnknownBooleanRaw,
        PhysicsGroundEnabled = s.PhysicsGroundEnabled, CurrentFrameText = s.CurrentFrameText,
        SelectionTrailerFlag = s.SelectionTrailerFlag, ModelSelections = s.ModelSelections,
    };

    private static PmmCameraKeyframe CloneCameraKeyframe(PmmCameraKeyframe key, int? frame = null, int? parentModelIndex = null, int? parentBoneIndex = null) => new()
    {
        Frame = frame ?? key.Frame, Distance = key.Distance, LookAt = key.LookAt, Angle = key.Angle, Fov = key.Fov,
        Perspective = key.Perspective, ParentModelIndex = parentModelIndex ?? key.ParentModelIndex,
        ParentBoneIndex = parentBoneIndex ?? key.ParentBoneIndex,
        Interpolation = key.Interpolation.ToArray(), Selected = key.Selected,
    };

    private ScenePmmControlState RebuildCameraTrack(
        PmmDocument source,
        PmmCameraKeyframe[] records,
        Vector3 lookAt,
        Vector3 angle,
        Vector3 position,
        bool perspective,
        float cameraFov,
        int currentFrame,
        PmmSettings settings)
    {
        for (int i = 0; i < records.Length; i++)
        {
            records[i].ObjectIndex = records[i].RecordIndex = i;
            records[i].PreviousIndex = Math.Max(0, i - 1);
            records[i].NextIndex = i + 1 < records.Length ? i + 1 : 0;
        }
        var camera = new PmmCamera
        {
            InitialKeyframe = records[0], Keyframes = records.Skip(1).ToArray(),
            LookAt = lookAt, Angle = angle, Position = position, Perspective = perspective
        };
        return WithSceneState(source, camera: camera, cameraFov: cameraFov, currentFrame: currentFrame, settings: settings);
    }

    private ScenePmmControlState WithSceneState(
        PmmDocument source,
        PmmCamera? camera = null,
        PmmLight? light = null,
        float? cameraFov = null,
        int? currentFrame = null,
        PmmSettings? settings = null)
    {
        var result = new PmmDocument
        {
            Version = source.Version, AnsiCodePage = source.AnsiCodePage, HeaderBytes = source.HeaderBytes,
            OutputWidth = source.OutputWidth, OutputHeight = source.OutputHeight, TimelineWidth = source.TimelineWidth,
            CameraFov = cameraFov ?? source.CameraFov, PanelStates = source.PanelStates, SelectedModelIndex = source.SelectedModelIndex, Models = source.Models,
            V1ModelNames = source.V1ModelNames, Camera = camera ?? source.Camera, Light = light ?? source.Light, SelectedAccessoryIndex = source.SelectedAccessoryIndex,
            AccessoryHorizontalScroll = source.AccessoryHorizontalScroll, AccessoryNames = source.AccessoryNames,
            Accessories = source.Accessories, CurrentFrame = currentFrame ?? source.CurrentFrame, Settings = settings ?? source.Settings, Gravity = source.Gravity,
            SelfShadow = source.SelfShadow, ParsedLength = source.ParsedLength, BytesConsumed = source.BytesConsumed,
            UnknownTail = source.UnknownTail, Diagnostics = source.Diagnostics,
        };
        return new(result, actors, OriginSha256, restoredBindings);
    }
}
