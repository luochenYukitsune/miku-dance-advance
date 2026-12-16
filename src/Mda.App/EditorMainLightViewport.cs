// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.ViewOutput;

namespace Mda.App;

/// <summary>The VMD light has a direction and no position. Draw its handle around a fixed world point.
/// A drag previews a pose locally and publishes a single unregistered scene draft on release.</summary>
internal sealed class EditorMainLightViewport(EditorSceneInspectorViewModel model, Func<bool> begin, Action redraw)
{
    // Use the default MMD subject center even when the editor or scene camera moves.
    private static readonly Vector3 WorldCenter = EditorLightPlacement.DefaultCamera.LookAt;
    private const float WorldRadius = 6f;
    private sealed record Handle(SceneCamera Camera, int Width, int Height, long Revision, Vector2 Source, Vector2 Tip,
        float Radius, Vector3 Right, Vector3 Up, Vector3 Front);
    private readonly ConditionalWeakTable<ViewportOverlayLine, Handle> awaiting = new();
    private Handle? presented;
    private Handle? gesture;
    private Vector2 start;
    private Vector3 direction;
    internal bool IsDragging => gesture is not null;
    internal Vector3? PreviewDirection => IsDragging ? direction : null;
    internal void ClearPresentation()
    {
        presented = null;
        awaiting.Clear();
    }

    internal PreviewFrame Decorate(PreviewFrame frame, SceneCamera camera)
    {
        var pose = model.LightPose;
        if (gesture is { } active)
        {
            if (active.Revision == model.PoseRevision && active.Camera == camera &&
                active.Width == frame.Width && active.Height == frame.Height)
                frame = frame with { Light = pose with { Direction = direction } };
            else Cancel();
        }
        var ray = frame.Light?.Direction ?? pose.Direction;
        var length = ray.Length();
        if (!float.IsFinite(length) || length < 1e-6f) return frame;
        var front = Vector3.Normalize(camera.Eye - camera.Target);
        var right = Vector3.Normalize(camera.LeftHanded ? Vector3.Cross(camera.Up, -front) : Vector3.Cross(-front, camera.Up));
        var up = Vector3.Normalize(camera.LeftHanded ? Vector3.Cross(-front, right) : Vector3.Cross(front, right));
        var size = new Vector2(frame.Width, frame.Height);
        var worldSource = WorldCenter - ray / length * WorldRadius;
        if (!Project(worldSource, out var source) || !Project(worldSource + right * WorldRadius, out var edge))
            return frame;
        // An arrow endpoint may cross the near plane while the sun is still visible.
        if (!Project(Vector3.Lerp(worldSource, WorldCenter, .78f), out var tip)) tip = source;
        float radius = MathF.Max(1, Vector2.Distance(source, edge));
        bool Project(Vector3 point, out Vector2 pixel) =>
            LightViewportInteraction.TryProject(point, camera, frame.Width, frame.Height, out pixel);
        var handle = new Handle(camera, frame.Width, frame.Height, model.PoseRevision, source, tip, radius, right, up, front);
        var outline = new Vector4(.18f, .12f, .04f, 1);
        var gold = new Vector4(1, .8f, .25f, 1);
        var lines = new List<ViewportOverlayLine>();
        void Stroke(Vector2 a, Vector2 b, float width, ViewportOverlayShape shape = ViewportOverlayShape.Segment, float shapeRadius = 5)
        {
            lines.Add(new(a / size, b / size, outline, width + 2, shape, shapeRadius + 1));
            lines.Add(new(a / size, b / size, gold, width, shape, shapeRadius));
        }
        if (Vector2.DistanceSquared(source, tip) > 144)
        {
            var heading = Vector2.Normalize(tip - source);
            Stroke(source + heading * 9, tip, 2);
            var side = new Vector2(-heading.Y, heading.X) * 4;
            Stroke(tip, tip - heading * 8 + side, 2);
            Stroke(tip, tip - heading * 8 - side, 2);
        }
        Stroke(source, source, 2, ViewportOverlayShape.Circle, 7);
        for (int i = 0; i < 8; ++i)
        {
            var unit = new Vector2(MathF.Cos(i * MathF.PI / 4), MathF.Sin(i * MathF.PI / 4));
            Stroke(source + unit * 10, source + unit * 14, 2);
        }
        var scene = frame.Scene;
        var existing = scene.EditorOverlay?.Lines ?? [];
        var overlay = new ViewportOverlaySnapshot(existing.Take(ViewportOverlaySnapshot.MaxLines - lines.Count).Concat(lines));
        var result = frame with { Scene = new(scene.Surface, scene.Outline, scene.OutlineOptions, scene.Options,
            scene.Materials, scene.Lighting, overlay) };
        awaiting.Add(lines[0], handle);
        return result;
    }

    internal void FramePresented(PreviewFrame frame)
    {
        presented = null;
        foreach (var line in frame.Scene.EditorOverlay?.Lines ?? [])
        {
            if (awaiting.TryGetValue(line, out var pose))
            {
                awaiting.Remove(line);
                presented = pose;
                return;
            }
        }
    }

    internal bool TryBegin(Vector2 pointer, SceneCamera camera, int width, int height)
    {
        if (gesture is not null || presented is not { } hit || hit.Revision != model.PoseRevision ||
            hit.Camera != camera || hit.Width != width || hit.Height != height) return false;
        var segment = hit.Tip - hit.Source;
        var along = segment.LengthSquared() > 144 ? Math.Clamp(Vector2.Dot(pointer - hit.Source, segment) / segment.LengthSquared(), 0, 1) : 0;
        if (Vector2.DistanceSquared(pointer, hit.Source) > 19 * 19 &&
            Vector2.DistanceSquared(pointer, hit.Source + segment * along) > 10 * 10) return false;
        if (!begin() || hit.Revision != model.PoseRevision) return true;
        gesture = hit;
        start = pointer;
        direction = model.LightPose.Direction;
        return true;
    }

    internal void Move(Vector2 pointer)
    {
        if (gesture is not { } handle) return;
        if (handle.Revision != model.PoseRevision) { Cancel(); return; }
        var original = model.LightPose.Direction;
        var pixels = pointer - start;
        var next = original;
        if (pixels != Vector2.Zero && handle.Camera.VerticalFovDegrees is { } fov)
            next = DragPerspective(handle, original, pixels, fov);
        else if (pixels != Vector2.Zero)
        {
            var delta = pixels / handle.Radius;
            float sign = Vector3.Dot(-original, handle.Front) < 0 ? -1 : 1;
            float handedness = Vector3.Dot(Vector3.Cross(handle.Right, handle.Up), handle.Front) < 0 ? -1 : 1;
            var rotation = Quaternion.CreateFromAxisAngle(handle.Up, delta.X * sign * handedness)
                * Quaternion.CreateFromAxisAngle(handle.Right, delta.Y * sign * handedness);
            next = Vector3.Transform(original, rotation);
        }
        if (next == direction) return;
        direction = next;
        redraw();
    }

    private static Vector3 DragPerspective(Handle handle, Vector3 original, Vector2 pixels, float fov)
    {
        var eye = handle.Camera.Eye - WorldCenter;
        float length = original.Length();
        var radial = -original / length * WorldRadius;
        var fromEye = radial - eye;
        float depth = -Vector3.Dot(fromEye, handle.Front);
        float unitsPerPixel = 2 * depth * MathF.Tan(fov * MathF.PI / 360) / handle.Height;
        var shift = (handle.Right * pixels.X - handle.Up * pixels.Y) * unitsPerPixel;
        // The initial surface normal identifies the grabbed sheet, including the exit hit for an eye inside the sphere.
        float side = Vector3.Dot(radial, fromEye) < 0 ? -1 : 1;
        if (TryHit(1, out var result)) return result;

        // Beyond the silhouette or a clip plane, stop at the last reachable pixel along this drag.
        float low = 0, high = 1;
        result = original;
        for (int i = 0; i < 20; i++)
        {
            float middle = (low + high) * .5f;
            if (TryHit(middle, out var hit)) { low = middle; result = hit; }
            else high = middle;
        }
        return result;

        bool TryHit(float fraction, out Vector3 hit)
        {
            hit = default;
            var ray = Vector3.Normalize(fromEye + shift * fraction);
            // Closest point on the ray to the sphere center, in center-relative coordinates.
            var closest = Vector3.Cross(ray, Vector3.Cross(eye, ray));
            float chordSquared = WorldRadius * WorldRadius - closest.LengthSquared();
            if (chordSquared < 0) return false;
            var point = closest + ray * (side * MathF.Sqrt(chordSquared));
            float hitDepth = -Vector3.Dot(point - eye, handle.Front);
            if (!(hitDepth >= handle.Camera.Near && hitDepth <= handle.Camera.Far)) return false;
            hit = -Vector3.Normalize(point) * length;
            return true;
        }
    }

    internal void End(Vector2 pointer)
    {
        Move(pointer);
        if (gesture is null) return;
        gesture = null;
        model.LightDirectionVector = direction;
        redraw();
    }

    internal void Cancel()
    {
        if (gesture is null) return;
        gesture = null;
        redraw();
    }
}
