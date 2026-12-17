// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics;

/// <summary>One connected set of authored parts sharing physical particles by global vertex ID.</summary>
internal sealed record SoftBodyComponent(SoftBodyDefinition[] Parts, int[] Ids, Dictionary<int, int> Map)
{
    internal static SoftBodyComponent[] Build(SoftBodyDefinition[] source)
    {
        var parent = Enumerable.Range(0, source.Length).ToArray();
        int Root(int i) { while (i != parent[i]) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
        var owner = new Dictionary<int, int>();
        var rest = new Dictionary<int, Vector3>();
        for (int i = 0; i < source.Length; i++)
            for (int j = 0; j < source[i].VertexIndices.Count; j++)
            {
                int id = source[i].VertexIndices[j]; var point = source[i].Positions[j];
                if (rest.TryGetValue(id, out var previous) && previous != point)
                    throw new ArgumentException($"Shared vertex {id} has inconsistent rest positions in '{source[i].Name}'.");
                rest[id] = point;
                if (owner.TryGetValue(id, out int other)) parent[Root(i)] = Root(other);
                else owner.Add(id, i);
            }
        var result = new List<SoftBodyComponent>();
        foreach (var group in Enumerable.Range(0, source.Length).GroupBy(Root))
        {
            var parts = group.Select(i => source[i]).ToArray();
            if (parts.Length > 1)
            {
                var first = parts[0]; var a = first.Settings;
                foreach (var part in parts)
                {
                    var b = part.Settings;
                    void Require(bool equal, string field)
                    {
                        if (!equal) throw new NotSupportedException($"Common-node parts '{first.Name}' and '{part.Name}' conflict in body-wide {field}.");
                    }
                    Require(a.Margin == b.Margin, nameof(a.Margin));
                    Require(a.Group == b.Group, nameof(a.Group));
                    Require(a.CollisionMask == b.CollisionMask, nameof(a.CollisionMask));
                    Require(a.AeroModel == b.AeroModel, nameof(a.AeroModel));
                    Require(a.Config.SequenceEqual(b.Config), nameof(a.Config));
                    Require(a.ClusterConfig.SequenceEqual(b.ClusterConfig), nameof(a.ClusterConfig));
                    Require(a.Iterations.SequenceEqual(b.Iterations), nameof(a.Iterations));
                    Require((a.Flags & 4) == (b.Flags & 4), "Flags.Randomization");
                    Require((a.Flags & 2) == (b.Flags & 2), "Flags.Cluster");
                }
                foreach (var anchors in parts.SelectMany(p => p.Anchors).GroupBy(a => (a.VertexIndex, a.BodyIndex)))
                    if (anchors.Select(a => a.NearMode).Distinct().Count() > 1)
                        throw new NotSupportedException($"Common-node anchor {anchors.Key} has conflicting Near modes.");
                double total = parts.Sum(p => (double)p.Settings.Mass);
                if (total > float.MaxValue) throw new ArgumentException("Shared total mass overflows float32.");
                foreach (var mass in parts.SelectMany(p => p.VertexIndices.Select(id =>
                    (Id: id, Mass: (double)p.Settings.Mass / p.VertexIndices.Count))).GroupBy(v => v.Id))
                {
                    float sum = (float)mass.Sum(v => v.Mass);
                    if (!float.IsFinite(sum) || sum <= 0 || !float.IsFinite(1 / sum))
                        throw new ArgumentException($"Shared vertex {mass.Key} mass is outside finite float32 solver range.");
                }
            }
            // A singleton keeps its authored local order, preserving the authored solver order.
            var ids = parts.Length == 1 ? parts[0].VertexIndices.ToArray()
                : parts.SelectMany(p => p.VertexIndices).Distinct().Order().ToArray();
            result.Add(new(parts, ids, ids.Select((id, index) => (id, index)).ToDictionary(p => p.id, p => p.index)));
        }
        return result.ToArray();
    }

    internal static void ValidateTargets(SoftBodyComponent[] components, ReadOnlySpan<Vector3> targets)
    {
        foreach (var component in components)
            foreach (int id in component.Ids)
                if ((uint)id >= (uint)targets.Length || !PhysicsMath.Finite(targets[id]))
                    throw new ArgumentException("Invalid skinned soft target.", nameof(targets));
    }
}
