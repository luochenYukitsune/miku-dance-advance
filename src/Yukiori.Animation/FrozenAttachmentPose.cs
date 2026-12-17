// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Animation;

// A final pose can outlive its pooled evaluator. Keep the slot that actually
// supplied each completed world, including worlds held across a later rebuild.
internal sealed class FrozenAttachmentPose(int count, CharacterEvaluationOptions options)
{
    internal const int NoParent = -2;
    internal int[] Subjects { get; } = new int[count];
    internal CharacterEvaluationOptions Options { get; } = options;
    internal (int Index, Matrix4x4 Local)[] PhysicsLocals { get; set; } = [];
    private HashSet<(int Goal, int Member)>? splitSpaces;
    internal bool HasSplitIk => splitSpaces is not null;

    // Capture dependencies at the solve, before the next layer can change them.
    internal void ObserveIk(int controller, IkDefinition ik)
    {
        int goal = Subjects[controller];
        Observe(Subjects[ik.TargetBoneIndex]);
        foreach (var link in ik.Links) Observe(Subjects[link.BoneIndex]);

        void Observe(int member)
        {
            if (goal != member) (splitSpaces ??= []).Add((goal, member));
        }
    }

    internal static Matrix4x4 Frame(int subject, IReadOnlyDictionary<int, Matrix4x4>? parents)
        => parents is not null && parents.TryGetValue(subject, out var frame) ? frame : Matrix4x4.Identity;

    internal bool NeedsIk(IReadOnlyDictionary<int, Matrix4x4>? previous, IReadOnlyDictionary<int, Matrix4x4>? next)
    {
        if (splitSpaces is null) return false;
        foreach (var (goal, member) in splitSpaces)
            if (Delta(goal) != Delta(member)) return true;
        return false;

        Matrix4x4 Delta(int subject)
        {
            var before = Frame(subject, previous);
            var after = Frame(subject, next);
            if (before == after) return Matrix4x4.Identity;
            if (!Matrix4x4.Invert(before, out var inverse))
                throw new NotSupportedException("Frozen outside-parent baseline is not invertible.");
            return inverse * after;
        }
    }
}
