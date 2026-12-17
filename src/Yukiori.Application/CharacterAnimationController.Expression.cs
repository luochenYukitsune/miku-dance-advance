// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Animation;
using Yukiori.Formats;

namespace Yukiori.Application;

public sealed partial class CharacterAnimationController
{
    private sealed record ExpressionLayer(MmdMorphMotionAdapter Tracks, float Weight, IReadOnlyDictionary<int, float>? Reference);
    private ExpressionLayer? expressionLayer;

    /// <summary>Experimental. Sets one independent layer of continuous VMD morph roots.</summary>
    /// <remarks>
    /// Pass null to clear. Otherwise supply an exact-name mask and a finite weight in [0, 1].
    /// Only selected morph tracks are read, at the same clamped absolute frame as the bone layer.
    /// Missing tracks pass through. Empty selections and zero weight clear the layer.
    /// By default the layer overrides the blended base. A reference frame within the selected
    /// tracks' duration instead adds the weighted difference from that frame, without clamping.
    /// A root reaching a Flip or impulse is invalid even if it has no keys.
    /// The layer runs before PMX expansion, respects enableMorphs and is never frozen at a splice.
    /// Changing it does not seek, advance physics, change duration or replace the last display.
    /// A missing base root starts at zero. Each call snapshots the selected keys.
    /// </remarks>
    /// <example>
    /// <code>
    /// actor.SetExpressionLayer(smile, ["smile"], .5f);
    /// actor.SampleAt(2.25);
    /// actor.SetExpressionLayer(null);
    /// </code>
    /// </example>
    public void SetExpressionLayer(VmdMotion? motion, IEnumerable<string>? morphMask = null,
        float weight = 1, double? referenceFrame = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ValidateLayerWeight(weight);
        if (motion is null && referenceFrame is not null)
            throw new ArgumentException("A reference frame requires an expression motion.", nameof(referenceFrame));
        ExpressionLayer? next = null;
        if (motion is not null)
        {
            ArgumentNullException.ThrowIfNull(morphMask);
            var mask = new HashSet<string>(morphMask, StringComparer.Ordinal);
            foreach (string name in mask)
            {
                if (name is null) throw new ArgumentException("Morph names cannot be null.", nameof(morphMask));
                if (morphPreparation.FindDiscretePath(name, DiscreteMorphRoots) is { } path)
                    throw new ArgumentException($"Expression root '{name}' reaches a discrete channel: {path}.", nameof(morphMask));
            }

            var tracks = BindMorphs(new VmdMotion
            {
                MorphKeyframes = motion.MorphKeyframes.Where(key => mask.Contains(key.MorphName)).ToArray()
            });
            if (referenceFrame is double frame && (!double.IsFinite(frame) || frame < 0 || frame > tracks.DurationFrames))
                throw new ArgumentOutOfRangeException(nameof(referenceFrame));
            if (weight > 0 && tracks.HasMatchedTracks)
                next = new(tracks, weight, referenceFrame is double origin ? tracks.Evaluate(origin) : null);
        }

        if (next is null && expressionLayer is null) return;
        expressionLayer = next;
        InvalidateMorphInputs();
    }

    private IReadOnlyDictionary<int, float> MorphWeightsAt(double frame)
    {
        var source = BaseMorphWeightsAt(frame);
        if (expressionLayer is not { } layer) return source;

        // The base may be a frozen splice. Never write layer values into that dictionary.
        var result = new Dictionary<int, float>(source);
        foreach (var (root, value) in layer.Tracks.Evaluate(frame))
        {
            float current = source.GetValueOrDefault(root);
            float combined = layer.Reference is { } reference
                ? CharacterAnimator.AddWeightedDifference(current, value, reference[root], layer.Weight)
                : layer.Weight == 1 ? value : BlendMorphWeight(current, value, layer.Weight);
            if (!float.IsFinite(combined))
                throw new InvalidOperationException("The expression layer produced a non-finite morph weight.");
            result[root] = combined;
        }
        return result;
    }

    private static float BlendMorphWeight(float source, float target, float weight)
        => (float)((1d - weight) * source + (double)weight * target);
}
