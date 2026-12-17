// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Animation;

/// <summary>PMX loader classification and sparse layer passes; original stored-index order is retained.</summary>
internal sealed class MmdBoneSchedule
{
    internal sealed record Layer(int[] Prepare, int[] Ordinary, int[] Ik, int[] Rebuild);
    internal sealed record Phase(Layer[] Layers, int[] TranslationSources, bool[] ReadsTranslation);

    // A completed pose keeps ordinary parents only for bones that actually ran a
    // rebuild pass. The loader's provisional flags also include links and skipped layers.
    private readonly bool[] rebuilt;
    internal bool UsesOrdinaryParent(int index) => rebuilt[index];

    internal Phase BeforePhysics { get; }
    internal Phase AfterPhysics { get; }

    internal MmdBoneSchedule(IReadOnlyList<RigBone> bones)
    {
        // A9AB0 assigns one type per bone, in stored controller order. A later
        // controller, effector or link replaces an earlier assignment.
        const byte controllerType = 2, linkType = 4, effectorType = 6;
        var types = new byte[bones.Count];
        for (int i = 0; i < bones.Count; i++)
        {
            if (bones[i].Ik is not { } ik) continue;
            types[i] = controllerType;
            types[ik.TargetBoneIndex] = effectorType;
            foreach (var link in ik.Links) types[link.BoneIndex] = linkType;
        }
        var isIkLink = types.Select(type => type == linkType).ToArray();
        var rebuildAfterIk = new bool[bones.Count];
        var layers = bones.Select(bone => bone.DeformLayer).ToArray();
        // Original PMX loader A9AB0:1398-1442 walks stored indices once, not a graph sort.
        // +264 marks append-from-IK recipients and their descendants, not IK links themselves.
        for (int i = 0; i < bones.Count; i++)
        {
            var bone = bones[i];
            int parent = bone.ParentIndex;
            if (parent >= 0 && rebuildAfterIk[parent]
                || bone.Append is { } append && isIkLink[append.SourceBoneIndex])
                rebuildAfterIk[i] = true;
            else if (parent >= 0)
            {
                layers[i] = Math.Max(layers[i], layers[parent]);
                if ((types[parent] is linkType or effectorType) && types[i] is not (linkType or effectorType))
                {
                    if (layers[i] == int.MaxValue)
                        throw new ArgumentException("PMX effective deformation layer overflows.", nameof(bones));
                    layers[i]++;
                }
            }
        }
        // Empty numeric layers do no work. Avoid looping to hostile sparse int.MaxValue depths.
        rebuilt = new bool[bones.Count];
        Phase BuildPhase(bool after)
        {
            var groups = Enumerable.Range(0, bones.Count)
                .Where(i => layers[i] >= 0 && bones[i].AfterPhysics == after)
                .GroupBy(i => layers[i]).OrderBy(group => group.Key);
            var readers = new bool[bones.Count];
            for (int i = 0; i < bones.Count; i++)
                if (layers[i] >= 0 && bones[i].AfterPhysics == after && bones[i].Append is { Translate: true } append)
                    readers[append.SourceBoneIndex] = true;
            var stages = new List<Layer>();
            foreach (var indices in groups)
            {
                var prepare = new List<int>();
                var ordinary = new List<int>();
                var ik = new List<int>();
                var rebuild = new List<int>();
                foreach (int index in indices)
                {
                    // Prepare initialized every local, and each IK rotation change updates its
                    // local immediately. Before physics only a grant or a translation reader
                    // needs the scheduled local pass. Import can replace any local afterwards.
                    if (after || bones[index].Append is not null || readers[index])
                    {
                        if (rebuildAfterIk[index]) prepare.Add(index);
                        else ordinary.Add(index);
                    }
                    if (bones[index].Ik is not null) ik.Add(index);
                    if (rebuildAfterIk[index] && !isIkLink[index])
                    {
                        rebuild.Add(index);
                        rebuilt[index] = true;
                    }
                }
                stages.Add(new(prepare.ToArray(), ordinary.ToArray(), ik.ToArray(), rebuild.ToArray()));
            }
            return new(stages.ToArray(), Enumerable.Range(0, readers.Length).Where(i => readers[i]).ToArray(), readers);
        }
        BeforePhysics = BuildPhase(false);
        AfterPhysics = BuildPhase(true);
    }
}
