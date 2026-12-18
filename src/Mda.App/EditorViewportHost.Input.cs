// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Mda.App.Controls;
using Yukiori.Application;

namespace Mda.App;

public sealed partial class EditorViewportHost
{
    private Avalonia.Point ViewportPoint(int x, int y)
    {
        double scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        return new(x / scale, y / scale);
    }

    private nint OnWindowMessage(nint window, uint message, nint wParam, nint lParam)
    {
        var previous = previousWindowProcedure;
        try
        {
            int x = unchecked((short)(lParam.ToInt64() & 0xffff)), y = unchecked((short)((lParam.ToInt64() >> 16) & 0xffff));
            if (message == 0x5) // WM_SIZE
            {
                lock (workerGate) { poseFrameAdmission.Clear(); InvalidateRecordingAheadLocked(); }
                RequestRender();
            }
            if (message == 0xf)
            {
                // A native invalidation requires repaint even if a bone input is pending
                // and its current pose payload is otherwise identical to the last one.
                lock (workerGate) poseFrameAdmission.Clear();
                ValidateRect(window, nint.Zero); RequestRender(); return nint.Zero;
            }
            if (message == 0x14) return new nint(1); // Renderer owns background erasure.
            if (dragButton == 0x204 && (message is 0x8 or 0x1f or 0x215 || !IsEffectivelyEnabled || IsSuspended))
            {
                dragButton = 0;
                rightClick.Cancel();
                if (GetCapture() == window) ReleaseCapture();
                ResumePathTracingAfterInteractionIfNeeded();
            }
            if (MainLightViewport?.IsDragging == true)
            {
                if (message is 0x8 or 0x1f or 0x215 || message == 0x100 && wParam.ToInt64() == 27)
                { CancelMainLightDrag(); return nint.Zero; }
                if (message == 0x200)
                {
                    MainLightViewport.Move(new(x, y));
                    if (!MainLightViewport.IsDragging)
                    {
                        ReleaseMainLightCapture();
                        ResumePathTracingAfterInteractionIfNeeded();
                    }
                    return nint.Zero;
                }
                if (message == 0x202)
                {
                    MainLightViewport.End(new(x, y));
                    ReleaseMainLightCapture();
                    ResumePathTracingAfterInteractionIfNeeded();
                    return nint.Zero;
                }
                if (message is 0x201 or 0x204 or 0x207 or 0x20a) return nint.Zero;
            }
            if (CameraController?.IsDragging == true)
            {
                if (message is 0x8 or 0x1f or 0x215 || message == 0x100 && wParam.ToInt64() == 27)
                { CancelCameraGizmoDrag(); return nint.Zero; }
                if (message == 0x200)
                {
                    CameraController.MoveDrag(new(x, y));
                    if (!CameraController.IsDragging)
                    {
                        ReleaseCameraGizmoCapture();
                        ResumePathTracingAfterInteractionIfNeeded();
                    }
                    return nint.Zero;
                }
                if (message == 0x202)
                {
                    CameraController.EndDrag(new(x, y));
                    ReleaseCameraGizmoCapture();
                    ResumePathTracingAfterInteractionIfNeeded();
                    return nint.Zero;
                }
                if (message is 0x201 or 0x204 or 0x207 or 0x20a) return nint.Zero;
            }
            if ((!IsEffectivelyEnabled || IsSuspended) && message is >= 0x100 and <= 0x20e)
                return CallWindowProcW(previous, window, message, wParam, lParam);
            if (message is 0x201 or 0x204 or 0x207)
            {
                if (dragButton == 0x204) rightClick.SuppressMenu();
                if (dragButton != 0 || LightController?.IsDragging == true || BoneController?.HasPointerGesture == true || CameraController?.IsDragging == true) return nint.Zero;
                if (message == 0x201 && MainLightViewport is { } main && GetClientRect(window, out var mainBounds) &&
                    main.TryBegin(new(x, y), currentCamera, mainBounds.Right, mainBounds.Bottom))
                {
                    SetFocus(window);
                    if (!ReferenceEquals(main, MainLightViewport)) main.Cancel();
                    else if (main.IsDragging) { mainLightCaptured = true; SetCapture(window); }
                    return nint.Zero;
                }
                if (message == 0x201 && CameraController is { } camCtrl && GetClientRect(window, out var camBounds))
                {
                    long nowTick = Stopwatch.GetTimestamp();
                    bool isDoubleClick = lastLeftDownTick != 0
                        && (nowTick - lastLeftDownTick) * 1000L / Stopwatch.Frequency <= 400
                        && Math.Abs(x - lastLeftDownX) <= 5
                        && Math.Abs(y - lastLeftDownY) <= 5;
                    lastLeftDownTick = isDoubleClick ? 0 : nowTick;
                    lastLeftDownX = x;
                    lastLeftDownY = y;
                    if (camCtrl.TryBeginDrag(new(x, y), currentCamera, camBounds.Right, camBounds.Bottom, isDoubleClick))
                    {
                        SetFocus(window);
                        if (!ReferenceEquals(camCtrl, CameraController)) camCtrl.CancelDrag();
                        else if (camCtrl.IsDragging) { cameraGizmoCaptured = true; SetCapture(window); }
                        return nint.Zero;
                    }
                }
                if (message == 0x201 && GetClientRect(window, out var lightBounds)
                    && LightController?.TryBeginDrag(x, y, lightBounds.Right, lightBounds.Bottom, currentCamera, RotateLightHandle) == true)
                { SetFocus(window); if (LightController.IsDragging) SetCapture(window); return nint.Zero; }
                if (message == 0x201 && GetClientRect(window, out var boneBounds)
                    && BoneController?.TryBeginDrag(x, y, boneBounds.Right, boneBounds.Bottom, currentCamera,
                        extendSelection: (wParam.ToInt64() & (0x4 | 0x8)) != 0) == true)
                { SetFocus(window); if (BoneController.HasPointerGesture) SetCapture(window); return nint.Zero; }
                SetFocus(window);
                if (message == 0x204) rightClick.Begin(ViewportPoint(x, y), unchecked((uint)GetMessageTime()));
                else BeginCameraDrag();
                dragButton = message; pointerX = x; pointerY = y; SetCapture(window); return nint.Zero;
            }
            if (message == 0x200 && LightController?.IsDragging == true)
            { LightController.MoveDrag(x, y); return nint.Zero; }
            if (message == 0x200 && BoneController?.HasPointerGesture == true)
            {
                long input = InteractionDiagnostics.IsEnabled
                    ? EditorInteractionTrace.BeginInput("pointer.move", unchecked((long)(uint)GetMessageTime())) : 0;
                using var moveMeasure = InteractionDiagnostics.Measure("pointer.move-handler", input);
                BoneController.MoveDrag(x, y); return nint.Zero;
            }
            if (message == 0x202 && LightController?.IsDragging == true)
            { LightController.MoveDrag(x, y); LightController.EndDrag(); ReleaseCapture(); ResumePathTracingAfterInteractionIfNeeded(); return nint.Zero; }
            if (message == 0x202 && BoneController?.HasPointerGesture == true)
            { EditorInteractionTrace.BeginInput("pointer.release"); BoneController.EndPointerGesture(x, y); ReleaseCapture(); ResumePathTracingAfterInteractionIfNeeded(); return nint.Zero; }
            if ((message is 0x8 or 0x1f or 0x215 || message == 0x100 && wParam.ToInt64() == 27) && LightController?.IsDragging == true)
            {
                LightController.CancelDrag();
                if (GetCapture() == window) ReleaseCapture();
                ResumePathTracingAfterInteractionIfNeeded();
                return nint.Zero;
            }
            if ((message is 0x8 or 0x1f or 0x215 || message == 0x100 && wParam.ToInt64() == 27) && BoneController?.HasPointerGesture == true)
            { BoneController.CancelDrag(); ReleaseCapture(); ResumePathTracingAfterInteractionIfNeeded(); return nint.Zero; }
            if (message == 0x200 && dragButton != 0)
            {
                if (dragButton == 0x204) { rightClick.Move(ViewportPoint(x, y)); return nint.Zero; }
                float dx = x - pointerX, dy = y - pointerY;
                if (dragButton == 0x201)
                {
                    ApplyOrbitDrag(dx, dy);
                }
                else if (GetClientRect(window, out var bounds) && bounds.Bottom > bounds.Top)
                {
                    ApplyPanDrag(dx, dy, bounds.Bottom - bounds.Top);
                }
                return nint.Zero;
            }
            if (message is 0x202 or 0x205 or 0x208)
            {
                if (dragButton != 0 && message == dragButton + 1)
                {
                    dragButton = 0;
                    ReleaseCapture();
                    if (message == 0x205) rightClick.End(ViewportPoint(x, y), unchecked((uint)GetMessageTime()));
                    ResumePathTracingAfterInteractionIfNeeded();
                }
                return nint.Zero;
            }
            if (message == 0x215 && dragButton != 0)
            {
                dragButton = 0;
                ResumePathTracingAfterInteractionIfNeeded();
            }
            if (message == 0x100 && wParam.ToInt64() == 27 && dragButton != 0)
            {
                var button = dragButton;
                dragButton = 0;
                ReleaseCapture();
                if (button == 0x204) rightClick.Revert();
                else RevertCameraDrag();
                ResumePathTracingAfterInteractionIfNeeded();
                return nint.Zero;
            }
            if (message == 0x100 && TryMapEditorKey(wParam, out var key)
                && !((key is Key.Enter or Key.K or Key.Space) && (lParam.ToInt64() & (1L << 30)) != 0))
            {
                var args = new EditorViewportKeyEventArgs(key, ReadKeyModifiers());
                EditorKeyPressed?.Invoke(this, args);
                if (args.Handled) return nint.Zero;
            }
            if (message == 0x20a)
            {
                if (LightController?.IsDragging == true || CameraController?.IsDragging == true) return nint.Zero;
                if (dragButton == 0x204) rightClick.SuppressMenu();
                int delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xffff));
                ApplyZoomWheel(delta);
                return nint.Zero;
            }
        }
        catch (Exception error)
        {
            CancelMainLightDrag();
            CancelCameraGizmoDrag();
            bool wasCameraDragging = dragButton != 0;
            dragButton = 0;
            ReleaseCapture();
            if (wasCameraDragging) ResumePathTracingAfterInteractionIfNeeded();
            Error?.Invoke(error);
        }
        return previous == nint.Zero ? nint.Zero : CallWindowProcW(previous, window, message, wParam, lParam);
    }

    internal static bool TryMapEditorKey(nint virtualKey, out Key key)
    {
        key = virtualKey.ToInt64() switch
        {
            0x0d => Key.Enter,
            0x1b => Key.Escape,
            0x20 => Key.Space,
            0x23 => Key.End,
            0x24 => Key.Home,
            0x25 => Key.Left,
            0x27 => Key.Right,
            0x2e => Key.Delete,
            0x43 => Key.C,
            0x45 => Key.E,
            0x4b => Key.K,
            0x4e => Key.N,
            0x4f => Key.O,
            0x51 => Key.Q,
            0x53 => Key.S,
            0x56 => Key.V,
            0x57 => Key.W,
            0x59 => Key.Y,
            0x5a => Key.Z,
            _ => Key.None
        };
        return key != Key.None;
    }

    private static KeyModifiers ReadKeyModifiers()
    {
        var modifiers = KeyModifiers.None;
        if (GetKeyState(0x11) < 0) modifiers |= KeyModifiers.Control;
        if (GetKeyState(0x10) < 0) modifiers |= KeyModifiers.Shift;
        if (GetKeyState(0x12) < 0) modifiers |= KeyModifiers.Alt;
        return modifiers;
    }

    private void DetachInput()
    {
        CancelMainLightDrag(resumePathTracing: false);
        CancelCameraGizmoDrag(resumePathTracing: false);
        rightClick.Cancel();
        if (dragButton != 0) { dragButton = 0; ReleaseCapture(); }
        if (childWindow != nint.Zero && previousWindowProcedure != nint.Zero)
            SetWindowLongPtrW(childWindow, -4, previousWindowProcedure);
        previousWindowProcedure = nint.Zero; inputProcedure = null;
    }
}
