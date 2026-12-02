using System.Numerics;
using Mmd.Modern.Application;
using Mmd.Modern.Core;

namespace Mmd.Modern.App;

/// <summary>Captures a local starting light once. It never attaches an authored light to the camera.</summary>
internal static class EditorLightPlacement
{
    public static readonly PmmCameraPose DefaultCamera = new(new(0, 10, 0), Vector3.Zero, -45, 30, true);

    internal static float DefaultIntensity(SceneLightKind kind) => kind == SceneLightKind.Directional ? .3f : .8f;

    public static NativeSceneLight Create(Guid id, string name, SceneLightKind kind, PmmCameraPose pose)
    {
        var camera = ValidateCamera(pose);
        // PMM LookAt is the orbit center; SceneCamera.Target is just a point along the view direction.
        var focus = pose.LookAt;
        var forward = Vector3.Normalize(camera.Target - camera.Eye);
        var up = Vector3.Normalize(camera.Up);
        float span = Math.Clamp(camera.OrthographicHeight, 2, 120);
        var position = focus - forward * (span * .4f) + up * (span * .25f);
        var travel = Vector3.Normalize(focus - position);
        var rotation = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(
            Matrix4x4.CreateWorld(Vector3.Zero, travel, up)));
        // Aimed at the orbit centre. Intensity is the brightness received there (1 matches the fully lit
        // main light), so it does not depend on the scene scale; the light fades out at three aim distances.
        float aim = Vector3.Distance(position, focus);
        return new(id, name, kind, position, rotation, Vector3.One, DefaultIntensity(kind), aim * 3,
            AreaSize: kind == SceneLightKind.Area ? new(span * .25f) : null, AimDistance: aim);
    }

    public static SceneCamera ValidateCamera(PmmCameraPose pose)
    {
        if (pose.ParentModelIndex >= 0)
            throw new ArgumentException("Light placement requires a world-space editor camera.", nameof(pose));
        var camera = pose.CreateCamera();
        _ = camera.ViewProjection(1, 1);
        return camera;
    }

    public static NativeSceneLight CreateEnvironmentFill(Guid id, string name, PmmCameraPose pose,
        Guid environmentId, SceneSnapshot geometry, SceneObjectMaterialInputs materials)
    {
        var light = Create(id, name, SceneLightKind.Point, pose) with
        {
            Color = new(.90f, .95f, 1), Intensity = .23f, CastShadows = false,
            Receivers = new(SceneLightReceiverMode.Include, [environmentId])
        };
        var camera = pose.CreateCamera();
        if (!geometry.TryPickSurfaceDepth(camera, materials.MaterialFlags, materials.Bindings, materials.Profile.TextureSampling, out float depth))
            return light;

        var forward = Vector3.Normalize(camera.Target - camera.Eye);
        float visibleHeight = camera.VerticalFovDegrees is { } fov
            ? 2 * depth * MathF.Tan(fov * MathF.PI / 360) : camera.OrthographicHeight;
        // Place the lamp on the viewer's side of the hit. Its aim distance follows the size
        // of the framed patch at the wall, even when the orbit centre is on a foreground actor.
        float aim = MathF.Min(visibleHeight * .15f, depth * .5f);
        return light with { Position = camera.Eye + forward * (depth - aim),
            Rotation = SceneLightAim.Arc(-Vector3.UnitZ, forward), Range = aim * 3, AimDistance = aim };
    }
}
