// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;

namespace Mda.App;

public sealed partial class EditorViewportHost
{
    internal void ResetView() => ChangeCamera(OriginalCameraPose);
    internal void FocusOn(Vector3 target)
    {
        var pose = ActiveNavigationCamera();
        if (pose.ParentModelIndex < 0)
        {
            ChangeCamera(pose with { LookAt = target, ViewOffset = Vector2.Zero });
            return;
        }
        var parent = project!.ResolveCameraParentTransform(pose)!.Value;
        if (pose.IgnoreParentRotation) target -= parent.Translation;
        else if (Matrix4x4.Invert(parent, out var inverse)) target = Vector3.Transform(target, inverse);
        else return;
        var toCamera = Matrix4x4.CreateRotationY(pose.Angle.Y) * Matrix4x4.CreateRotationX(pose.Angle.X)
            * Matrix4x4.CreateRotationZ(pose.Angle.Z);
        ChangeCamera(pose with { LookAt = Vector3.Transform(target, toCamera) + Vector3.UnitZ * pose.CameraDepth });
    }

    private PmmCameraPose EnsureFreeEditorCameraPose()
    {
        if (freeEditorCameraPose is { } existing) return existing;
        var basePose = manualCameraPose ?? sampledCameraPose ?? project?.CameraPose ?? OriginalCameraPose;
        Matrix4x4? parent = null;
        if (basePose.ParentModelIndex >= 0)
        {
            try { parent = project?.ResolveCameraParentTransform(basePose); }
            catch (Exception) { parent = null; }
        }
        var created = EditorCameraViewportInteraction.CreateObservationCameraAround(basePose, parent);
        freeEditorCameraPose = created;
        return created;
    }

    private PmmCameraPose EditableCamera()
    {
        if (!isPilotingCamera) return EnsureFreeEditorCameraPose();
        var pose = EditableLocalCamera();
        if (pose.ParentModelIndex < 0) return pose;
        var parent = project!.ResolveCameraParentTransform(pose)!.Value;
        return WorldCameraPose(pose, parent);
    }

    private static PmmCameraPose WorldCameraPose(PmmCameraPose pose, Matrix4x4 parent)
    {
        var world = pose.CreateCamera(parent);
        var forward = Vector3.Normalize(world.Target - world.Eye);
        var right = Vector3.Normalize(Vector3.Cross(world.Up, forward));
        var up = Vector3.Normalize(Vector3.Cross(forward, right));
        // Inverse of the original row-vector view rotation Ry(y)*Rx(x)*Rz(z).
        // Normalize the parent's scale and use a synthetic focus in front of the eye;
        // a parented PMM LookAt stores the camera-space eye, not an orbit center.
        float horizontal = MathF.Sqrt(forward.X * forward.X + forward.Z * forward.Z);
        float x = MathF.Atan2(forward.Y, horizontal);
        float y = MathF.Atan2(-forward.X, forward.Z);
        float z = MathF.Atan2(-right.Y, up.Y);
        if (horizontal < 1e-5f)
        { z = MathF.Atan2(up.X, right.X); y = 0; }
        float depth = MathF.Max(.01f, MathF.Abs(pose.CameraDepth));
        return pose with { LookAt = world.Eye + forward * depth, Angle = new(x, y, z),
            Distance = -depth, ParentModelIndex = -1, ParentBoneIndex = 0, IgnoreParentRotation = false, ViewOffset = Vector2.Zero };
    }

    internal static PmmCameraPose OrbitCamera(PmmCameraPose pose, float dx, float dy, bool invertX, bool invertY, float sensitivity)
    {
        const float radiansPerPixel = .3f * MathF.PI / 180;
        float scale = EditorPreferences.NormalizeCameraSensitivity(sensitivity);
        float effectiveDx = (invertX ? -dx : dx) * scale;
        float effectiveDy = (invertY ? -dy : dy) * scale;
        return pose with { Angle = pose.Angle + new Vector3(effectiveDy * radiansPerPixel, effectiveDx * radiansPerPixel, 0) };
    }

    internal static PmmCameraPose PanCameraWithPreferences(PmmCameraPose pose, float dx, float dy, float height, bool invertX, bool invertY, float sensitivity)
    {
        float scale = EditorPreferences.NormalizeCameraSensitivity(sensitivity);
        float effectiveDx = (invertX ? -dx : dx) * scale;
        float effectiveDy = (invertY ? -dy : dy) * scale;
        return PanCamera(pose, effectiveDx, effectiveDy, height);
    }

    private static PmmCameraPose PanCamera(PmmCameraPose pose, float dx, float dy, float height)
    {
        var camera = pose.CreateCamera();
        float unitsPerPixel = camera.OrthographicHeight / height;
        if (pose.ParentModelIndex >= 0)
            return pose with { LookAt = pose.LookAt + new Vector3(-dx, dy, 0) * unitsPerPixel };
        var forward = Vector3.Normalize(camera.Target - camera.Eye);
        var right = Vector3.Normalize(Vector3.Cross(camera.Up, forward));
        var up = Vector3.Normalize(Vector3.Cross(forward, right));
        return pose with { LookAt = pose.LookAt + (-dx * right + dy * up) * unitsPerPixel };
    }

    internal static PmmCameraPose ZoomCameraWithPreferences(PmmCameraPose pose, int delta, bool invertZoom, float sensitivity)
    {
        float scale = EditorPreferences.NormalizeCameraSensitivity(sensitivity);
        float effectiveDelta = (invertZoom ? -(float)delta : (float)delta) * scale;
        return ZoomCameraCore(pose, effectiveDelta);
    }

    private static PmmCameraPose ZoomCamera(PmmCameraPose pose, int delta) => ZoomCameraCore(pose, delta);

    private static PmmCameraPose ZoomCameraCore(PmmCameraPose pose, float effectiveDelta)
    {
        float depth = Math.Clamp(MathF.Abs(pose.CameraDepth) * MathF.Pow(.9f, effectiveDelta / 120f), .05f, 1_000_000);
        depth = pose.CameraDepth > 0 ? depth : -depth;
        return pose.ParentModelIndex >= 0 ? pose with { LookAt = pose.LookAt with { Z = depth } }
            : pose with { Distance = depth };
    }

    private PmmCameraPose EditableLocalCamera()
    {
        if (manualCameraPose is { } edited) return edited;
        if (sampledCameraPose is { } sampled) return sampled;
        if (project?.CameraPose is { } current) return current;
        if (currentCamera == OriginalCameraPose.CreateCamera()) return OriginalCameraPose;
        var forward = Vector3.Normalize(currentCamera.Target - currentCamera.Eye);
        float fov = currentCamera.VerticalFovDegrees ?? 30;
        float distance = MathF.Max(.05f, currentCamera.OrthographicHeight / (2 * MathF.Tan(fov * MathF.PI / 360)));
        return new(currentCamera.Eye + forward * distance,
            new(MathF.Asin(Math.Clamp(forward.Y, -1, 1)), MathF.Atan2(-forward.X, forward.Z), 0),
            -distance, fov, currentCamera.VerticalFovDegrees is not null);
    }

    private void ChangeCamera(PmmCameraPose pose)
    {
        lock (workerGate) InvalidateRecordingAheadLocked();
        if (isPilotingCamera)
        {
            manualCameraPose = pose;
            currentCamera = ResolveCamera(pose);
            CameraPoseChanged?.Invoke(pose); CameraChanged?.Invoke(currentCamera);
        }
        else
        {
            freeEditorCameraPose = pose;
            currentCamera = ResolveCamera(pose);
            CameraChanged?.Invoke(currentCamera);
        }
        RequestRender();
    }

    private PmmCameraPose ActiveNavigationCamera() => isPilotingCamera ? EditableLocalCamera() : EnsureFreeEditorCameraPose();

    private SceneCamera ResolveCamera(PmmCameraPose pose)
    {
        Matrix4x4? parent = null;
        if (pose.ParentModelIndex >= 0)
            parent = project?.ResolveCameraParentTransform(pose)
                ?? throw new InvalidDataException("The camera's follow object or bone is unavailable in the current project.");
        return pose.CreateCamera(parent);
    }

    private void BeginCameraDrag()
    {
        cameraBeforeDrag = isPilotingCamera ? manualCameraPose : freeEditorCameraPose;
        dragCamera = ActiveNavigationCamera();
    }

    internal void ApplyOrbitDrag(float dx, float dy)
        => ChangeCamera(OrbitCamera(dragCamera, dx, dy, InvertCameraOrbitX, InvertCameraOrbitY, CameraOrbitSensitivity));

    internal void ApplyPanDrag(float dx, float dy, float height)
        => ChangeCamera(PanCameraWithPreferences(dragCamera, dx, dy, height, InvertCameraPanX, InvertCameraPanY, CameraPanSensitivity));

    internal void ApplyZoomWheel(int delta)
        => ChangeCamera(ZoomCameraWithPreferences(ActiveNavigationCamera(), delta, InvertCameraZoom, CameraZoomSensitivity));

    private void PanViewport(Avalonia.Vector delta)
    {
        if (Bounds.Height <= 0 || IsSuspended) return;
        ApplyPanDrag((float)delta.X, (float)delta.Y, (float)Bounds.Height);
    }

    private void RevertCameraDrag()
    {
        lock (workerGate) InvalidateRecordingAheadLocked();
        if (isPilotingCamera)
        {
            manualCameraPose = cameraBeforeDrag;
            if (manualCameraPose is { } restored) ChangeCamera(restored);
            else
            {
                currentCamera = ResolveCamera(dragCamera);
                CameraPoseChanged?.Invoke(dragCamera); CameraChanged?.Invoke(currentCamera);
                RequestRender();
            }
        }
        else
        {
            freeEditorCameraPose = cameraBeforeDrag ?? dragCamera;
            currentCamera = ResolveCamera(freeEditorCameraPose.Value);
            CameraChanged?.Invoke(currentCamera);
            RequestRender();
        }
    }
}
