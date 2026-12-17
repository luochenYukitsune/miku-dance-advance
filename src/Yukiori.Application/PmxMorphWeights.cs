// Ported from saba (https://github.com/benikabocha/saba) @ 29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332, MIT License, Copyright (c) 2016-2017 benikabocha
// PMXModel.cpp UpdateMorphAnimation / Morph: PMX root order, then depth-first Group offset order.
// Full license: third_party/saba/LICENCE.txt. Local adaptation validates the graph, traverses
// iteratively and bounds expansion. Flip morph selection is independently implemented
// from the public PMX 2.1 discrete-slot specification without incorporating external source.
// -----------------------------------------------------------------------------
// Local MDA/Yukiori original additions and adaptations:
// Copyright (c) 2026 luochen Yukitsune. SPDX-License-Identifier: MPL-2.0
// (Subject to the retained upstream license and copyright terms above.)
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>Immutable Group/Flip graph shared by all morph adapters.</summary>
internal sealed class PmxMorphWeights
{
    internal readonly record struct Contribution(int Index, float Weight);
    private const int ExpansionBudget = 1_000_000;
    private readonly PmxMorphType[] types;
    private readonly PmxMorph.GroupOffset[][] groups;
    private readonly int[] groupOrder;

    internal PmxMorphWeights(PmxModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.Morphs is null || model.Morphs.Any(m => m is null))
            throw new ArgumentException("Morph graph requires non-null morph definitions.", nameof(model));
        types = model.Morphs.Select(m => m.Type).ToArray();
        groups = new PmxMorph.GroupOffset[types.Length][];
        var incoming = new int[types.Length];
        int groupCount = 0;
        for (int i = 0; i < types.Length; i++)
        {
            groups[i] = types[i] switch
            {
                PmxMorphType.Group => (model.Morphs[i].GroupOffsets ?? throw new ArgumentException("Group offsets cannot be null.", nameof(model))).ToArray(),
                PmxMorphType.Flip => (model.Morphs[i].FlipOffsets ?? throw new ArgumentException("Flip offsets cannot be null.", nameof(model))).ToArray(),
                _ => []
            };
            if (!Branch(types[i])) continue;
            groupCount++;
            foreach (var offset in groups[i])
            {
                if (offset.MorphIndex < 0 || offset.MorphIndex >= types.Length || !float.IsFinite(offset.Weight))
                    throw new ArgumentException($"PMX {types[i]} morph '{model.Morphs[i].Name}' has an invalid morph reference or non-finite ratio.", nameof(model));
                if (Branch(types[offset.MorphIndex])) incoming[offset.MorphIndex]++;
            }
        }
        var ready = new Queue<int>();
        for (int i = 0; i < types.Length; i++)
            if (Branch(types[i]) && incoming[i] == 0) ready.Enqueue(i);
        var order = new List<int>(groupCount);
        while (ready.TryDequeue(out int index))
        {
            order.Add(index);
            foreach (var offset in groups[index])
                if (Branch(types[offset.MorphIndex]) && --incoming[offset.MorphIndex] == 0)
                    ready.Enqueue(offset.MorphIndex);
        }
        if (order.Count != groupCount)
            throw new ArgumentException("PMX Group/Flip morph graph contains a cycle, including self-references or zero-ratio edges.", nameof(model));
        groupOrder = order.ToArray();
    }

    /// <summary>Empty groups and groups with no supported descendants do not bind VMD tracks.</summary>
    internal bool[] Supported(Func<PmxMorphType, bool> supportsLeaf)
        => IncludeAncestors(types.Select(type => !Branch(type) && supportsLeaf(type)).ToArray());

    internal bool[] DiscreteRoots()
        => IncludeAncestors(types.Select(type => type is PmxMorphType.Flip or PmxMorphType.Impulse).ToArray());

    // Trace one rejected branch through the already validated DAG, including zero-ratio edges.
    internal string DiscretePath(int root, bool[] discrete)
    {
        var path = new List<string>();
        int index = root;
        while (true)
        {
            path.Add($"{types[index]}[{index}]");
            if (types[index] != PmxMorphType.Group) return string.Join(" -> ", path);
            index = groups[index].First(offset => discrete[offset.MorphIndex]).MorphIndex;
        }
    }

    private bool[] IncludeAncestors(bool[] supported)
    {
        for (int i = groupOrder.Length - 1; i >= 0; i--)
        {
            int index = groupOrder[i];
            supported[index] |= groups[index].Any(offset => supported[offset.MorphIndex]);
        }
        return supported;
    }

    /// <summary>Preserves each path separately: merging leaf weights would change material
    /// multiplication and the order of noncommuting bone rotations.</summary>
    internal IReadOnlyList<Contribution> Expand(IReadOnlyDictionary<int, float> weights, bool[] supported)
    {
        ArgumentNullException.ThrowIfNull(weights);
        foreach (float weight in weights.Values)
            if (!float.IsFinite(weight)) throw new ArgumentException("Morph weights must be finite.", nameof(weights));
        var result = new List<Contribution>();
        var pending = new Stack<Contribution>();
        int scheduled = 0;
        void Schedule(int index, float weight)
        {
            // Charge before pushing, so a wide group also cannot grow the pending stack without bound.
            if (++scheduled > ExpansionBudget)
                throw new ArgumentException($"PMX Group/Flip morph expansion exceeds the {ExpansionBudget} node budget.", nameof(weights));
            pending.Push(new(index, weight));
        }
        for (int root = 0; root < types.Length; root++)
        {
            if (!supported[root] || !weights.TryGetValue(root, out float rootWeight) || rootWeight == 0) continue;
            Schedule(root, rootWeight);
            while (pending.TryPop(out var current))
            {
                if (!Branch(types[current.Index]))
                {
                    result.Add(current);
                    continue;
                }
                var offsets = groups[current.Index];
                if (types[current.Index] == PmxMorphType.Flip)
                {
                    int selectedIndex = SelectFlipSlot(current.Weight, offsets.Length);
                    if (selectedIndex < 0) continue;
                    var chosen = offsets[selectedIndex];
                    if (supported[chosen.MorphIndex] && chosen.Weight != 0)
                        Schedule(chosen.MorphIndex, chosen.Weight);
                    continue;
                }
                for (int i = offsets.Length - 1; i >= 0; i--)
                {
                    var offset = offsets[i];
                    if (!supported[offset.MorphIndex] || offset.Weight == 0) continue;
                    float weight = current.Weight * offset.Weight;
                    if (!float.IsFinite(weight))
                        throw new ArgumentException("PMX Group morph expansion produced a non-finite weight.", nameof(weights));
                    if (weight != 0) Schedule(offset.MorphIndex, weight);
                }
            }
        }
        return result;
    }

    // Public PMX 2.1 Flip morph specification: non-positive weights select nothing; positive
    // weights partition (0, 1] into N+1 equal intervals where intervals 0 and 1 map to slot 0,
    // interval k+1 maps to slot k, and weights >= N/(N+1) clamp to the final slot N-1.
    private static int SelectFlipSlot(float weight, int optionCount)
    {
        if (optionCount <= 0 || !(weight > 0f)) return -1;
        float scaled = (optionCount + 1f) * weight;
        if (!float.IsFinite(scaled) || scaled >= optionCount) return optionCount - 1;
        int rawIndex = (int)MathF.Floor(scaled) - 1;
        return rawIndex <= 0 ? 0 : rawIndex;
    }

    private static bool Branch(PmxMorphType type) => type is PmxMorphType.Group or PmxMorphType.Flip;
}
