// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;

namespace Mda.App;

/// <summary>Distributes a limited set of overhead lights across the connected indoor space around the import focus.</summary>
internal static class EditorIndoorLightLayout
{
    private const float Near = .001f;
    // In automatic mode each sampled surface seeks this fraction of its best visible panel.
    private const float DirectCoverageTarget = .6f;
    private static readonly (int X, int Z)[] Neighbours = [(1, 0), (-1, 0), (0, 1), (0, -1)];
    private readonly record struct Cell(int X, int Z, Vector3 Centre, float Floor, float Ceiling)
    {
        internal float Height => Ceiling - Floor;
    }
    private readonly record struct Receiver(Vector3 Point, Vector3 Normal);

    internal static IReadOnlyList<NativeSceneLight>? TryArrange(SceneSurfacePicker pick, Vector3 focus,
        Vector3 span, NativeSceneLight prototype, int count, bool automatic = false, float? openGroundClearance = null)
    {
        float far = MathF.Max(1, span.Y * 1.01f + (openGroundClearance ?? 0));
        if (!float.IsFinite(far)) return null;
        if (openGroundClearance.HasValue && focus.Y <= prototype.Position.Y - prototype.EffectiveAimDistance + Near)
            focus.Y = prototype.Position.Y - prototype.EffectiveAimDistance * .5f;
        if (!TrySection(pick, far, openGroundClearance, focus, 0, 0, out var start)) return null;

        // Each neighbour starts at the current cell's interior height. This lets the probe ascend
        // stairs and descend into a side aisle without jumping through a wall or the floor above it.
        float step = automatic ? start.Height * .75f
            : MathF.Min(start.Height * .75f, Math.Max(span.X, span.Z) / MathF.Sqrt(count));
        if (!float.IsFinite(step) || step < Near) return null;
        // A large exterior mesh can surround a small room. Refine the same connected region
        // when the initial spacing yields too few distinct mounting positions.
        int surveyCapacity = automatic ? SceneLightingSnapshot.MaxActiveLights : count;
        var cells = Survey(pick, start, focus, far, openGroundClearance, step, surveyCapacity, out var receivers);
        for (int resolution = 1; !automatic && cells.Count < count && resolution < count && step >= Near * 2; resolution *= 2)
        {
            step *= .5f;
            cells = Survey(pick, start, focus, far, openGroundClearance, step, count, out receivers);
        }
        if (automatic) count = Math.Min(count, cells.Count);
        else if (cells.Count < count) return null;
        var scores = ScoreReceivers(pick, cells, receivers, span, automatic, out var positions);
        return SelectLights(pick, cells, scores, positions, span, step, prototype, count, automatic);
    }

    private static bool TrySection(SceneSurfacePicker pick, float far, float? openGroundClearance, Vector3 point, int x, int z, out Cell cell)
    {
        cell = default;
        if (!pick.TryPickSurfaceDepth(point, -Vector3.UnitY, Near, far, out float below)) return false;
        float floor = point.Y - below;
        float ceiling;
        if (pick.TryPickSurfaceDepth(point, Vector3.UnitY, Near, far, out float above)) ceiling = point.Y + above;
        else if (openGroundClearance is { } clearance) ceiling = floor + clearance;
        else return false;
        cell = new(x, z, point with { Y = floor + (ceiling - floor) * .45f }, floor, ceiling);
        return float.IsFinite(cell.Height) && cell.Height > Near * 2;
    }

    private static List<Cell> Survey(SceneSurfacePicker pick, Cell start, Vector3 focus, float far, float? openGroundClearance, float step, int count,
        out List<Receiver> receivers)
    {
        var cells = new List<Cell> { start };
        var seen = new HashSet<(int, int)> { (0, 0) };
        receivers = new List<Receiver>();
        // Bound import work by the requested number of lights, including on very large multi-room PMX files.
        int budget = count * 24;
        for (int i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            float inset = Math.Clamp(cell.Height * .01f, Near, cell.Height * .5f);
            receivers.Add(new(cell.Centre with { Y = cell.Floor + inset }, Vector3.UnitY));
            foreach (var (dx, dz) in Neighbours)
            {
                var direction = new Vector3(dx, 0, dz);
                if (pick.TryPickSurfaceDepth(cell.Centre, direction, Near, step, out float hit))
                {
                    receivers.Add(new(cell.Centre + direction * MathF.Max(0, hit - inset), -direction));
                    var upperWall = cell.Centre with { Y = cell.Floor + cell.Height * .78f };
                    if (pick.TryPickSurfaceDepth(upperWall, direction, Near, step, out float upperHit))
                        receivers.Add(new(upperWall + direction * MathF.Max(0, upperHit - inset), -direction));
                    continue;
                }
                var key = (cell.X + dx, cell.Z + dz);
                if (cells.Count >= budget || seen.Contains(key)) continue;
                var point = new Vector3(focus.X + key.Item1 * step, cell.Centre.Y, focus.Z + key.Item2 * step);
                if (TrySection(pick, far, openGroundClearance, point, key.Item1, key.Item2, out var next) && next.Height >= start.Height * .15f)
                {
                    seen.Add(key);
                    cells.Add(next);
                }
            }
        }
        return cells;
    }

    private static float[,] ScoreReceivers(SceneSurfacePicker pick, List<Cell> cells, List<Receiver> receivers,
        Vector3 span, bool automatic, out Vector3[] positions)
    {
        positions = new Vector3[cells.Count];
        var scores = new float[cells.Count, receivers.Count];
        for (int i = 0; i < cells.Count; i++)
        {
            var cell = cells[i];
            float drop = MathF.Min(cell.Height * .15f, MathF.Min(span.X, span.Z) * .1f);
            var position = cell.Centre with { Y = cell.Ceiling - MathF.Max(Near, drop) };
            positions[i] = position;
            for (int j = 0; j < receivers.Count; j++)
            {
                var receiver = receivers[j];
                var delta = position - receiver.Point;
                float distance = delta.Length();
                if (!(distance > Near * 2) || !float.IsFinite(distance)) continue;
                // Beyond four clearances an individual panel contributes little to this local allocation.
                // The authored light keeps its full physical range when rendered.
                if (distance > 4 * cell.Height) continue;
                var towardLight = delta / distance;
                float cosines = towardLight.Y * Math.Max(0, Vector3.Dot(receiver.Normal, towardLight));
                if (cosines <= 0 || pick.TryPickSurfaceDepth(receiver.Point, towardLight, Near, distance - Near, out _)) continue;
                float normalizedDistance = distance / cell.Height;
                scores[i, j] = automatic
                    ? cosines * SceneLightFalloff.Window(normalizedDistance, 4) / SceneLightFalloff.Window(1, 4)
                    : cosines / (1 + normalizedDistance * normalizedDistance);
            }
        }
        return scores;
    }

    private static IReadOnlyList<NativeSceneLight> SelectLights(SceneSurfacePicker pick, List<Cell> cells, float[,] scores,
        Vector3[] positions, Vector3 span, float step, NativeSceneLight prototype, int count, bool automatic)
    {
        var start = cells[0];
        // Reserve coverage along the long direction of a hall. Side corridors can otherwise consume
        // several lights while the stairs between two well-lit landings remain in shadow.
        int xMin = cells.Min(c => c.X), xMax = cells.Max(c => c.X);
        int zMin = cells.Min(c => c.Z), zMax = cells.Max(c => c.Z);
        bool alongX = xMax - xMin >= zMax - zMin;
        int length = (alongX ? xMax - xMin : zMax - zMin) + 1;
        int width = (alongX ? zMax - zMin : xMax - xMin) + 1;
        int bands = Math.Min(length, count / Math.Max(1, (int)Math.Sqrt((double)count * width / length)));
        int Band(Cell c) => (alongX ? c.X - xMin : c.Z - zMin) * bands / length;
        var served = new bool[bands];
        var middleFlight = FindMiddleFlight(cells, step, out float farElevation);
        bool OnFarLanding(Cell c) => farElevation >= start.Floor ? c.Floor >= farElevation : c.Floor <= farElevation;
        bool farLandingServed = false;
        var coverage = new float[scores.GetLength(1)];
        var target = new float[coverage.Length];
        var selected = new List<int>(count);
        if (automatic)
        {
            for (int j = 0; j < target.Length; j++)
                for (int i = 0; i < cells.Count; i++)
                    target[j] = Math.Max(target[j], scores[i, j]);
        }
        var used = new bool[cells.Count];
        var lights = new List<NativeSceneLight>(count);
        while (lights.Count < count)
        {
            int best = -1, bestPriority = -1;
            float bestGain = float.NegativeInfinity;
            for (int i = 0; i < cells.Count; i++)
            {
                if (used[i]) continue;
                var c = cells[i];
                int priority = !automatic && !served[Band(c)] ? 1 : 0;
                if (middleFlight.Count != 0)
                {
                    // Automatic selection may finish early. Give the far landing a panel before
                    // allocating the remaining capacity to uncovered surfaces.
                    priority = lights.Count switch
                    {
                        0 => Vector3.Distance(c.Centre, start.Centre) <= 1.5f * start.Height ? 1 : 0,
                        1 => middleFlight.Contains((c.X, c.Z)) ? 1 : 0,
                        _ when lights.Count == (automatic ? 2 : count - 1) && !farLandingServed => OnFarLanding(c) ? 1 : 0,
                        _ => 0
                    };
                }
                if (priority < bestPriority) continue;
                float gain = 0;
                for (int j = 0; j < coverage.Length; j++)
                {
                    float improvement = Math.Max(0, scores[i, j] - coverage[j]);
                    if (automatic && target[j] > 0)
                        improvement = Math.Max(0, Math.Min(scores[i, j], target[j] * DirectCoverageTarget) - coverage[j]) / target[j];
                    gain += improvement;
                }
                if (priority > bestPriority || gain > bestGain) { best = i; bestPriority = priority; bestGain = gain; }
            }
            if (automatic && lights.Count > 0 && bestGain <= 0 && bestPriority == 0) break;
            selected.Add(best);
            served[Band(cells[best])] = true;
            farLandingServed |= OnFarLanding(cells[best]);
            used[best] = true;
            for (int j = 0; j < coverage.Length; j++) coverage[j] = Math.Max(coverage[j], scores[best, j]);
            var cell = cells[best];
            var position = positions[best];
            lights.Add(prototype with { Id = Guid.NewGuid(), Name = $"{prototype.Name} {lights.Count + 1}",
                Position = position, AimDistance = cell.Height, Range = automatic ? cell.Height * 4 : MathF.Max(prototype.Range, cell.Height * 4),
                AreaSize = FitPanel(pick, position, Vector2.Max(new(.01f),
                    Vector2.Min(new(cell.Height * .8f), new(span.X, span.Z)) * .98f)) });
        }
        if (automatic) BalanceIntensities(lights, selected, scores, coverage);
        return lights;
    }

    // Estimate the total direct illumination from overlapping panels using the renderer's falloff.
    // Use the strongest installed panel at each receiver as its reference. A hypothetical lamp
    // inside an unselected cell must not cause us to overdrive adjacent panels.
    private static void BalanceIntensities(List<NativeSceneLight> lights, List<int> selected, float[,] scores, float[] strongest)
    {
        var sum = new float[strongest.Length];
        foreach (int i in selected)
            for (int j = 0; j < sum.Length; j++) sum[j] += scores[i, j];
        for (int k = 0; k < lights.Count; k++)
        {
            double weights = 0, adjustment = 0;
            for (int j = 0; j < sum.Length; j++)
            {
                float score = scores[selected[k], j];
                if (score <= 0) continue;
                double weight = score * score;
                weights += weight;
                adjustment += weight * strongest[j] / sum[j];
            }
            if (weights > 0)
                lights[k] = lights[k] with { Intensity = lights[k].Intensity * (float)Math.Min(1, adjustment / weights) };
        }
    }

    private static HashSet<(int, int)> FindMiddleFlight(List<Cell> cells, float step, out float farElevation)
    {
        // An intermediate stair flight faces a different direction from either landing. Reserve
        // a source within a continuous grade, identified by rising and falling neighbours on one axis.
        var byGrid = cells.ToDictionary(c => (c.X, c.Z));
        bool OnGrade(Cell c, int dx, int dz)
        {
            if (!byGrid.TryGetValue((c.X + dx, c.Z + dz), out var next)
                || !byGrid.TryGetValue((c.X - dx, c.Z - dz), out var previous)) return false;
            float rise = next.Floor - c.Floor, approach = c.Floor - previous.Floor;
            return rise * approach > 0 && MathF.Min(MathF.Abs(rise), MathF.Abs(approach)) > step * .08f;
        }
        var slopes = cells.Where(c => OnGrade(c, 1, 0) || OnGrade(c, 0, 1)).ToArray();
        var middleFlight = new HashSet<(int, int)>();
        farElevation = cells[0].Floor;
        if (slopes.Length > 0)
        {
            float low = slopes.Min(c => c.Floor), high = slopes.Max(c => c.Floor);
            // Light the landing opposite the working level as well as the flight itself.
            farElevation = MathF.Abs(high - cells[0].Floor) >= MathF.Abs(low - cells[0].Floor) ? high : low;
            float mid = low + (high - low) * .5f;
            float tolerance = slopes.Min(c => MathF.Abs(c.Floor - mid)) + (high - low) * .2f;
            foreach (var c in slopes)
                if (MathF.Abs(c.Floor - mid) <= tolerance) middleFlight.Add((c.X, c.Z));
        }
        return middleFlight;
    }

    internal static Vector2 FitPanel(SceneSurfacePicker pick, Vector3 position, Vector2 size)
    {
        float Limit(Vector3 axis, float reach)
        {
            float limit = reach;
            if (pick.TryPickSurfaceDepth(position, axis, Near, reach, out float positive)) limit = positive * .98f;
            if (pick.TryPickSurfaceDepth(position, -axis, Near, reach, out float negative)) limit = Math.Min(limit, negative * .98f);
            return limit;
        }
        var half = new Vector2(Limit(Vector3.UnitX, size.X / 2), Limit(Vector3.UnitZ, size.Y / 2));
        // A diagonal wall can cut a corner without touching either axis through the panel centre.
        float diagonal = float.Hypot(half.X, half.Y);
        float first = Limit(new Vector3(half.X, 0, half.Y) / diagonal, diagonal);
        float second = Limit(new Vector3(half.X, 0, -half.Y) / diagonal, diagonal);
        return half * (2 * (Math.Min(first, second) / diagonal));
    }
}
