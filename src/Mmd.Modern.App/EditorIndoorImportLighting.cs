using System.Numerics;
using Mmd.Modern.Application;
using Mmd.Modern.Core;

namespace Mmd.Modern.App;

/// <summary>Explicit new-import choices. Existing project loads never pass through this path.</summary>
/// <param name="PhysicalStageLightCount">Null enables geometry-based placement, zero opts out, and a positive count requests that many editable lights.</param>
public sealed record EditorModelImportOptions(ModelPurpose Purpose, bool AddIndoorBasicLight = false,
    int? PhysicalStageLightCount = null, float PhysicalStageLightIntensity = EditorIndoorImportLighting.DefaultPhysicalStageIntensity,
    bool AddCharacterFillLight = true);

/// <summary>Builds editable import lights for indoor MMD scenes and Modern physical stages.</summary>
internal static class EditorIndoorImportLighting
{
    public static NativeSceneLight Create(SceneAnimationModelAsset asset, Vector3? workingFocus, IReadOnlyList<NativeSceneLight> existing)
    {
        var minimum = new Vector3(float.PositiveInfinity);
        var maximum = new Vector3(float.NegativeInfinity);
        foreach (var vertex in asset.Model.Vertices)
        {
            if (!Finite(vertex.Position)) continue;
            minimum = Vector3.Min(minimum, vertex.Position);
            maximum = Vector3.Max(maximum, vertex.Position);
        }
        bool hasBounds = Finite(minimum) && Finite(maximum);
        var focus = workingFocus is { } supplied && Finite(supplied) ? supplied : new Vector3(0, 10, 0);
        if (hasBounds) focus = Vector3.Clamp(focus, minimum, maximum);

        // Height, rather than the longest dimension, keeps a long station's starter light local.
        float localSpan = (float)Math.Clamp(hasBounds ? (double)maximum.Y - minimum.Y : 20d, 12d, 60d);
        float elevation = localSpan * .5f;
        var position = new Vector3(focus.X, (float)((double)focus.Y + elevation), (float)((double)focus.Z - localSpan * .25f));
        if (hasBounds)
        {
            position.X = Math.Clamp(position.X, minimum.X, maximum.X);
            position.Z = Math.Clamp(position.Z, minimum.Z, maximum.Z);
            double height = (double)maximum.Y - minimum.Y;
            if (height > 1)
                position.Y = (float)Math.Clamp(position.Y, minimum.Y + height * .1, maximum.Y - height * .1);
        }
        if (!Finite(position)) throw new ArgumentException(EditorLocalization.Text("Mda.Text.Context.Room.InvalidLightPlacement"));
        string label = EditorLocalization.Text("Mda.Text.Context.Room.BasicLightName");
        string name = label;
        int ordinal = 2;
        while (existing.Any(light => string.Equals(light.Name, name, StringComparison.Ordinal))) name = $"{label} {ordinal++}";
        float aim = MathF.Max(Vector3.Distance(position, focus), localSpan * .1f);
        return new(Guid.NewGuid(), name, SceneLightKind.Point, position, Quaternion.Identity, Vector3.One,
            Intensity: .85f, Range: MathF.Max(localSpan * 3, aim / SceneLightFalloff.MaxReferenceFraction), Enabled: true, CastShadows: true,
            AimDistance: aim);
    }

    internal const float DefaultPhysicalStageIntensity = 3.2f;

    internal static int PhysicalStageCapacity(SceneLightingSnapshot existing) => Math.Min(
        SceneLightingSnapshot.MaxLights - existing.Lights.Count,
        SceneLightingSnapshot.MaxActiveLights - existing.EffectiveLights.Count(light => light.Enabled));

    // A newly created object cannot already be a member of any authored receiver list.
    internal static int DefaultPhysicalStageCount(SceneLightingSnapshot existing)
        => PhysicalStageCapacity(existing) > 0 && existing.ReceiverMask(null) == 0 ? 1 : 0;

    internal static NativeSceneLight? CreatePhysicalStage(OriginalFrameScene source, Guid objectId,
        Vector3? workingFocus, SceneLightingSnapshot existing)
        => existing.ReceiverMask(objectId) == 0 && PhysicalStageCapacity(existing) > 0
            ? CreatePhysicalStageLights(source, objectId, workingFocus, existing, 1, DefaultPhysicalStageIntensity).SingleOrDefault() : null;

    internal static IReadOnlyList<NativeSceneLight> CreatePhysicalStageLights(OriginalFrameScene source, Guid objectId,
        Vector3? workingFocus, SceneLightingSnapshot existing, int? requestedCount, float intensity)
    {
        if (requestedCount < 0 || requestedCount > SceneLightingSnapshot.MaxActiveLights)
            throw new ArgumentOutOfRangeException(nameof(requestedCount));
        if (!float.IsFinite(intensity) || intensity < 0) throw new ArgumentOutOfRangeException(nameof(intensity));
        int capacity = PhysicalStageCapacity(existing);
        // A stage imported into an empty project leaves room for the first character's fill.
        // If a character came first, its own light already occupies that slot.
        int stageBudget = Math.Min(capacity, SceneLightingSnapshot.MaxActiveLights - 1);
        int count = requestedCount ?? (existing.ReceiverMask(objectId) == 0 ? stageBudget : 0);
        if (count > capacity)
            throw new InvalidOperationException(EditorLocalization.Text("Mda.Text.Context.Room.PhysicalStageCapacityChanged"));
        var geometry = source.Surface.Snapshot;
        if (count == 0 || geometry.IsEmpty) return [];
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var vertex in geometry.Vertices)
        {
            min = Vector3.Min(min, vertex.Position);
            max = Vector3.Max(max, vertex.Position);
        }
        var span = max - min;
        if (!Finite(span)) return [];
        var focus = Vector3.Clamp(workingFocus is { } point && Finite(point) ? point : EditorLightPlacement.DefaultCamera.LookAt, min, max);
        // Keep both vertical surfaces visible to the probe when the working focus lands on a boundary.
        const float probeNear = .001f;
        float lowestProbe = MathF.BitIncrement(min.Y + probeNear);
        float highestProbe = MathF.BitDecrement(max.Y - probeNear);
        if (lowestProbe <= highestProbe) focus.Y = Math.Clamp(focus.Y, lowestProbe, highestProbe);
        float outdoorRise = MathF.Max(1, MathF.Max(span.X, span.Z) * .12f);
        float far = MathF.Max(1, span.Y * 1.01f);
        if (!float.IsFinite(far) || focus.Y + 1 == focus.Y || focus.Y - 1 == focus.Y) return [];
        var label = EditorLocalization.Text("Mda.Text.Context.Room.PhysicalStageLightName");
        var receivers = new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [objectId]);
        var picker = new SceneSurfacePicker(source);
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI / 2);

        // Probe each cell separately so neighbouring rooms can have different ceiling heights.
        NativeSceneLight? Place(Vector3 at, Vector2 cellSize, string name)
        {
            bool Pick(Vector3 direction, out float distance) => picker.TryPickSurfaceDepth(at, direction, probeNear, far, out distance);
            bool hasCeiling = Pick(Vector3.UnitY, out float above);
            float floor = Pick(-Vector3.UnitY, out float below) ? at.Y - below : min.Y;
            float top = hasCeiling ? at.Y + above : max.Y + outdoorRise;
            float height = MathF.Max(.01f, top - floor);
            float y = hasCeiling ? top - height * .045f : top;
            float range = MathF.Max(height * 4, MathF.Max(span.X, span.Z));
            if (!float.IsFinite(y) || !float.IsFinite(range) || !float.IsFinite(height * 3)) return null;
            var size = Vector2.Clamp(cellSize, new(.01f), new(height * 3));
            var position = new Vector3(at.X, y, at.Z);
            if (hasCeiling) size = EditorIndoorLightLayout.FitPanel(picker, position, size);
            return new(Guid.NewGuid(), name, SceneLightKind.Area, position, rotation, Vector3.One,
                Intensity: requestedCount.HasValue ? intensity : DefaultPhysicalStageIntensity, Range: range, Parent: new(objectId), Receivers: receivers, AreaSize: size, AimDistance: height);
        }

        var footprint = new Vector2(span.X, span.Z);
        var centreLight = Place(focus, footprint, label);
        if (centreLight is null) return [];
        if (requestedCount is null)
        {
            // With no roof to mount panels on, a broad open ground can use wider, higher lights.
            float clearance = centreLight.Position.Y > max.Y
                ? MathF.Max(outdoorRise, MathF.Min(span.X, span.Z) * .5f) : outdoorRise;
            return EditorIndoorLightLayout.TryArrange(picker, focus, span, centreLight, count, automatic: true,
                openGroundClearance: clearance) ?? [centreLight];
        }
        if (count == 1) return [centreLight];
        if (centreLight.Position.Y <= max.Y && EditorIndoorLightLayout.TryArrange(picker, focus, span, centreLight, count) is { } indoor) return indoor;

        // Limit coverage around the working focus using the single light's footprint. Splitting
        // along the long axis also gives narrow corridors a row of lights instead of coincident pairs.
        var coverage = Vector2.Min(footprint, centreLight.AreaSize!.Value * MathF.Sqrt(count));
        var lower = new Vector2(min.X, min.Z);
        var origin = Vector2.Clamp(new Vector2(focus.X, focus.Z) - coverage / 2, lower,
            Vector2.Max(lower, new Vector2(max.X, max.Z) - coverage));
        bool alongX = coverage.X >= coverage.Y;
        float length = alongX ? coverage.X : coverage.Y;
        float width = alongX ? coverage.Y : coverage.X;
        int rows = Math.Max(1, (int)Math.Round(Math.Sqrt(count * (double)width / Math.Max(.01, length))));
        var lights = new List<NativeSceneLight>(count);
        for (int row = 0; row < rows; row++)
        {
            int columns = count / rows + (row < count % rows ? 1 : 0);
            float across = width * ((row + .5f) / rows);
            for (int column = 0; column < columns; column++)
            {
                float along = length * ((column + .5f) / columns);
                var offset = alongX ? new Vector2(along, across) : new Vector2(across, along);
                var cell = alongX ? new Vector2(length / columns, width / rows) : new Vector2(width / rows, length / columns);
                var at = new Vector3(origin.X + offset.X, focus.Y, origin.Y + offset.Y);
                if (Place(at, cell, $"{label} {lights.Count + 1}") is not { } lamp) return [];
                lights.Add(lamp);
            }
        }
        return lights;
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}
