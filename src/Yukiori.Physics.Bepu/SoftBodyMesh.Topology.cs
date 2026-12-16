// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics.Bepu;

internal sealed partial class SoftBodyMesh
{
    internal const int MaxBendingLinksPerPart = 524_288;
    internal const int MaxTotalLinks = 1_048_576;
    internal const int MaxBendingVisitsPerPart = 8_388_608;

    private struct Edge(int a, int b, float length, float stiffness)
    {
        public readonly int A = a, B = b;
        public readonly float Rest = length, Stiffness = stiffness;
        public double Lambda;
    }

    private struct Face(int a, int b, int c, float area, float stiffness, float volumeStiffness)
    {
        public readonly int A = a, B = b, C = c;
        public readonly float Rest = area, Stiffness = stiffness, VolumeStiffness = volumeStiffness;
        public double Lambda;
    }

    private sealed class Shell(int[] faces, int[] nodes, double restVolume, float stiffness)
    {
        public readonly int[] Faces = faces, Nodes = nodes;
        public readonly double Rest = restVolume;
        public readonly float Stiffness = stiffness;
        public double Lambda;
    }

    private (Edge[], Face[], int[], int[][], float[]) BuildTopology(SoftBodyComponent component)
    {
        var links = new List<Edge>(); var surface = new List<Face>(); var indices = new List<int>();
        var clusters = new List<int[]>(); var clusterRates = new List<float>();
        foreach (var part in component.Parts)
        {
            var local = part.VertexIndices.Select(id => component.Map[id]).ToArray();
            var settings = part.Settings;
            var graph = Enumerable.Range(0, local.Length).Select(_ => new List<int>()).ToArray();
            var added = new HashSet<(int, int)>();
            void AddEdge(int a, int b)
            {
                if (!added.Add((Math.Min(a, b), Math.Max(a, b)))) return;
                if (links.Count >= MaxTotalLinks) throw new ArgumentException("Soft body link count exceeds the solver limit.");
                links.Add(new(local[a], local[b], Length(rest[local[a]] - rest[local[b]]), settings.Stiffness[0]));
                graph[a].Add(b); graph[b].Add(a);
            }
            if (part.Shape == SoftBodyShape.Rope)
            {
                for (int i = 1; i < local.Length; ++i) AddEdge(i - 1, i);
            }
            else
            {
                var triangles = part.TriangleIndices;
                for (int i = 0; i < triangles.Count; i += 3)
                {
                    int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
                    AddEdge(a, b); AddEdge(b, c); AddEdge(c, a);
                    int x = local[a], y = local[b], z = local[c];
                    float area = .5f * Length(Vector3.Cross(rest[y] - rest[x], rest[z] - rest[x]));
                    if (area <= 5e-9f) throw new ArgumentException("Degenerate soft-node reset triangle.");
                    surface.Add(new(x, y, z, area, settings.Stiffness[1], settings.Stiffness[2]));
                    indices.Add(x); indices.Add(y); indices.Add(z);
                }
            }
            // PMX B-link length counts edges in this source's graph. Existing edges shared by
            // different source materials remain separate constraints on the same solver nodes.
            int radius = settings.BendingDistance;
            if ((settings.Flags & 1) != 0 && radius > 1 && radius < local.Length)
            {
                int bendingLinks = 0, visits = 0;
                int[] seen = new int[local.Length], depth = new int[local.Length], queue = new int[local.Length];
                for (int start = 0; start < local.Length; ++start)
                {
                    int head = 0, tail = 0, token = start + 1;
                    queue[tail++] = start; seen[start] = token; depth[start] = 0;
                    while (head < tail)
                    {
                        int node = queue[head++];
                        foreach (int neighbor in graph[node])
                        {
                            if (++visits > MaxBendingVisitsPerPart)
                                throw new ArgumentException("Soft body bending-link traversal exceeds the solver limit.");
                            if (seen[neighbor] == token) continue;
                            seen[neighbor] = token;
                            depth[neighbor] = depth[node] + 1;
                            if (depth[neighbor] < radius) queue[tail++] = neighbor;
                            else if (start < neighbor)
                            {
                                if (++bendingLinks > MaxBendingLinksPerPart || links.Count >= MaxTotalLinks)
                                    throw new ArgumentException("Soft body bending-link count exceeds the solver limit.");
                                links.Add(new(local[start], local[neighbor], Length(rest[local[start]] - rest[local[neighbor]]), settings.Stiffness[1]));
                            }
                        }
                    }
                }
            }
            if ((settings.Flags & 2) != 0)
            {
                int before = clusters.Count;
                if (settings.ClusterCount == 0)
                {
                    if (part.Shape == SoftBodyShape.Rope)
                        foreach (var edge in added) clusters.Add([local[edge.Item1], local[edge.Item2]]);
                    else
                        for (int i = 0; i < part.TriangleIndices.Count; i += 3)
                            clusters.Add([local[part.TriangleIndices[i]], local[part.TriangleIndices[i + 1]], local[part.TriangleIndices[i + 2]]]);
                }
                else
                {
                    // Traverse the authored adjacency so neighboring vertices share a patch.
                    // Include the one-ring along patch boundaries to transmit the fitted rotations.
                    var order = new List<int>(local.Length); var seen = new bool[local.Length];
                    for (int start = 0; start < local.Length; ++start)
                    {
                        if (seen[start]) continue;
                        int cursor = order.Count;
                        seen[start] = true; order.Add(start);
                        while (cursor < order.Count)
                            foreach (int neighbor in graph[order[cursor++]])
                                if (!seen[neighbor]) { seen[neighbor] = true; order.Add(neighbor); }
                    }
                    int count = Math.Min(settings.ClusterCount, local.Length);
                    for (int j = 0; j < count; ++j)
                    {
                        var nodes = new SortedSet<int>();
                        int start = (int)((long)j * local.Length / count), end = (int)((long)(j + 1) * local.Length / count);
                        for (int i = start; i < end; ++i)
                        {
                            int node = order[i];
                            nodes.Add(local[node]);
                            foreach (int neighbor in graph[node]) nodes.Add(local[neighbor]);
                        }
                        clusters.Add(nodes.ToArray());
                    }
                }
                for (int i = before; i < clusters.Count; ++i) clusterRates.Add(settings.Stiffness[1]);
            }
        }
        if ((Settings.Flags & 4) != 0)
        {
            // A fixed permutation gives PMX randomized Gauss-Seidel ordering without global RNG state.
            uint state = 0x9E3779B9;
            Shuffle(links, ref state);
            Shuffle(surface, ref state);
        }
        return (links.ToArray(), surface.ToArray(), indices.ToArray(), clusters.ToArray(), clusterRates.ToArray());
    }

    private static void Shuffle<T>(List<T> list, ref uint state)
    {
        for (int i = list.Count - 1; i > 0; --i)
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            int j = (int)(state % (uint)(i + 1));
            (list[i], list[j]) = (list[j], list[i]);
        }
    }

    private Shell[] BuildShells()
    {
        if (faces.Length == 0 || (Settings.Config[4] == 0 && Settings.Config[5] <= 0)) return [];
        var parent = Enumerable.Range(0, faces.Length).ToArray();
        int Root(int index)
        {
            while (index != parent[index]) { parent[index] = parent[parent[index]]; index = parent[index]; }
            return index;
        }
        var incidence = new Dictionary<(int, int), (int Face, int Count, int Direction)>();
        void Record(int face, int a, int b)
        {
            var key = (Math.Min(a, b), Math.Max(a, b));
            int direction = a < b ? 1 : -1;
            if (incidence.TryGetValue(key, out var first))
            {
                parent[Root(face)] = Root(first.Face);
                incidence[key] = (first.Face, first.Count + 1, first.Direction + direction);
            }
            else incidence.Add(key, (face, 1, direction));
        }
        for (int i = 0; i < faces.Length; ++i)
        {
            var f = faces[i];
            Record(i, f.A, f.B); Record(i, f.B, f.C); Record(i, f.C, f.A);
        }
        var open = incidence.Values.Where(edge => edge.Count != 2 || edge.Direction != 0).Select(edge => Root(edge.Face)).ToHashSet();
        var result = new List<Shell>();
        foreach (var group in Enumerable.Range(0, faces.Length).GroupBy(Root))
        {
            if (open.Contains(group.Key)) continue;
            int[] groupFaces = group.ToArray();
            int[] nodes = groupFaces.SelectMany(index => new[] { faces[index].A, faces[index].B, faces[index].C }).Distinct().ToArray();
            double volume = SignedVolume(groupFaces, rest[nodes[0]]);
            double totalArea = groupFaces.Sum(i => (double)faces[i].Rest);
            float stiffness = (float)(groupFaces.Sum(i => (double)faces[i].Rest * faces[i].VolumeStiffness) / totalArea);
            if (!double.IsFinite(volume)) throw new ArgumentException("Soft rest volume exceeds solver range.");
            if (volume != 0) result.Add(new(groupFaces, nodes, volume, stiffness));
        }
        return result.ToArray();
    }
}
