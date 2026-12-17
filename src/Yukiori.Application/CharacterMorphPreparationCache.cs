// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application;

internal sealed class CharacterMorphPreparationCache
{
    internal static readonly IReadOnlyDictionary<int, float> EmptyMorphWeights = new Dictionary<int, float>();

    private readonly OriginalStyleScene restSurface;
    private readonly OriginalOutlineData restOutline;
    private readonly PmxMorphAdapter morphs;
    private readonly PmxMaterialMorphAdapter materialMorphs;
    private readonly PmxExtendedMorphAdapter extendedMorphs;
    private readonly PmxImpulseMorphAdapter impulseMorphs;
    private readonly Func<double, IReadOnlyDictionary<int, float>> evaluateWeights;

    private CharacterAnimationController.PreparedMorphs? cache;
    private double preparedFrame;
    private bool preparedEnabled;
    private IReadOnlyDictionary<int, float>? preparedWeights;
    private IReadOnlyList<PmxAdditionalUvVertex>? preparedAdditionalUvRows;
    private SceneAdditionalUvs? preparedAdditionalUvStream;
    private SceneVertexColors? preparedVertexColorStream;

    public CharacterMorphPreparationCache(
        PmxModel model,
        OriginalStyleScene restSurface,
        OriginalOutlineData restOutline,
        Func<double, IReadOnlyDictionary<int, float>> evaluateWeights)
    {
        this.restSurface = restSurface;
        this.restOutline = restOutline;
        this.evaluateWeights = evaluateWeights;
        morphs = new PmxMorphAdapter(model);
        materialMorphs = new PmxMaterialMorphAdapter(model);
        extendedMorphs = new PmxExtendedMorphAdapter(model);
        impulseMorphs = new PmxImpulseMorphAdapter(model);
        SupportedMorphCount = morphs.SupportedIndices
            .Concat(materialMorphs.SupportedIndices)
            .Concat(extendedMorphs.SupportedMorphIndices.Values)
            .Concat(impulseMorphs.SupportedMorphIndices.Values)
            .Distinct()
            .Count();
    }

    public int SupportedMorphCount { get; }

    public double PreparedFrame => preparedFrame;

    public IReadOnlyDictionary<int, float> EvaluatedMorphWeights
        => preparedEnabled ? (preparedWeights ?? EmptyMorphWeights) : EmptyMorphWeights;

    public void AppendInitialDiagnostics(List<string> diagnostics)
    {
        diagnostics.AddRange(
            morphs.Diagnostics.Where(d =>
                !d.StartsWith("PMX morph type 'Material'", StringComparison.Ordinal)
                && !d.StartsWith("PMX morph type 'Impulse'", StringComparison.Ordinal)));
        diagnostics.AddRange(materialMorphs.Diagnostics);
        diagnostics.AddRange(impulseMorphs.Diagnostics);
    }

    public MmdMorphMotionAdapter BindMorphs(VmdMotion motion)
    {
        var morphNames = morphs.SupportedMorphIndices
            .Concat(materialMorphs.SupportedMorphIndices)
            .Concat(extendedMorphs.SupportedMorphIndices)
            .Concat(impulseMorphs.SupportedMorphIndices)
            .DistinctBy(p => p.Key, StringComparer.Ordinal)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        return new MmdMorphMotionAdapter(morphNames, motion);
    }

    public bool[] CreateDiscreteRoots() => morphs.DiscreteRoots();

    public string? FindDiscretePath(string name, bool[] discreteRoots)
        => morphs.DiscretePath(name, discreteRoots);

    public void Invalidate()
    {
        cache = null;
        preparedWeights = null;
    }

    // Numeric morph failures are input failures, not simulation failures. Evaluate every channel and
    // material against the immutable baseline before allowing an existing solver to advance/reset.
    public CharacterAnimationController.PreparedMorphs Prepare(double frame, bool enabled)
    {
        // These adapters snapshot their PMX/VMD definitions at construction. Parent
        // transforms and physical steps can change the solved pose at one clock, but
        // cannot change its morph inputs. Keep only the most recent successful result.
        if (cache is { } cached && preparedFrame == frame && preparedEnabled == enabled)
        {
            return cached;
        }

        IReadOnlyDictionary<int, float> weights = enabled ? evaluateWeights(frame) : EmptyMorphWeights;

        // Motion sampling owns this dictionary. Equal effective inputs can safely share one
        // immutable preparation across clocks; bone/IK/physics/parents still sample every time.
        // Compare float bits so negative zero and distinct numeric payloads are not conflated.
        if (cache is { } previous
            && preparedEnabled == enabled
            && SameMorphWeightBits(preparedWeights, weights))
        {
            preparedFrame = frame;
            return previous;
        }

        // Base vertex/UV and bone morphs are immutable inputs at this motion clock, just like
        // material and extended channels. Physics, IK and outside parents still evaluate afresh.
        // Do not publish the cache until every channel has passed its existing validation.
        var pose = enabled && weights.Count > 0 ? morphs.Evaluate(weights) : null;
        var channels = new CharacterMorphChannels(
            extendedMorphs.EvaluateReusable(weights),
            materialMorphs.EvaluateTextureFactors(weights))
        {
            Impulses = impulseMorphs.Evaluate(weights)
        };
        var scene = enabled && materialMorphs.SupportedMorphCount > 0
            ? materialMorphs.Apply(restSurface, restOutline, weights)
            : (restSurface, restOutline);

        // The extended adapter has already evaluated groups and fractional/negative weights.
        // Copy only that result into the renderer-neutral vertex-order stream, without re-evaluating morphs.
        IReadOnlyList<PmxAdditionalUvVertex>? nextAdditionalUvRows = preparedAdditionalUvRows;
        SceneAdditionalUvs? nextAdditionalUvStream = preparedAdditionalUvStream;
        SceneVertexColors? nextVertexColorStream = preparedVertexColorStream;
        if (extendedMorphs.AdditionalUvCount > 0)
        {
            if (!ReferenceEquals(nextAdditionalUvRows, channels.AdditionalUvs))
            {
                bool hasVertexColor = HasVertexColor(restSurface.Snapshot);
                var values = new SceneAdditionalUvVertex[channels.AdditionalUvs.Count];
                Vector4[]? colors = hasVertexColor ? new Vector4[channels.AdditionalUvs.Count] : null;
                for (int i = 0; i < values.Length; i++)
                {
                    var value = channels.AdditionalUvs[i];
                    values[i] = new SceneAdditionalUvVertex(value.Uv1, value.Uv2, value.Uv3, value.Uv4);
                    if (colors is not null)
                    {
                        colors[i] = value.Uv1;
                    }
                }

                nextAdditionalUvRows = channels.AdditionalUvs;
                nextAdditionalUvStream = new SceneAdditionalUvs(extendedMorphs.AdditionalUvCount, values);
                nextVertexColorStream = colors is not null ? new SceneVertexColors(colors) : null;
            }

            var updatedSnapshot = scene.Item1.Snapshot.WithAdditionalUvs(nextAdditionalUvStream);
            if (nextVertexColorStream is not null)
            {
                updatedSnapshot = updatedSnapshot.WithVertexColors(nextVertexColorStream);
            }

            scene = (new OriginalStyleScene(updatedSnapshot, scene.Item1.Materials, scene.Item1.Profile), scene.Item2);
        }

        // Attach the already evaluated local-material accumulators before project composition.
        // Identity retains the established binding instances and does not change core morph arithmetic.
        if (HasNonIdentityTextureFactors(channels.TextureFactors))
        {
            var bindings = scene.Item1.Materials.ToArray();
            for (int i = 0; i < bindings.Length; i++)
            {
                var value = channels.TextureFactors[i];
                bindings[i] = bindings[i] with
                {
                    TextureFactors = new OriginalMaterialTextureFactors(
                        new OriginalTextureFactor(value.Diffuse.Multiply, value.Diffuse.Add),
                        new OriginalTextureFactor(value.Sphere.Multiply, value.Sphere.Add),
                        new OriginalTextureFactor(value.Toon.Multiply, value.Toon.Add))
                };
            }

            scene = (new OriginalStyleScene(scene.Item1.Snapshot, bindings, scene.Item1.Profile), scene.Item2);
        }

        var result = new CharacterAnimationController.PreparedMorphs(scene.Item1, scene.Item2, channels, pose);
        preparedAdditionalUvRows = nextAdditionalUvRows;
        preparedAdditionalUvStream = nextAdditionalUvStream;
        preparedVertexColorStream = nextVertexColorStream;
        preparedFrame = frame;
        preparedEnabled = enabled;
        preparedWeights = weights;
        cache = result;
        return result;
    }

    private bool HasNonIdentityTextureFactors(IReadOnlyList<PmxMaterialTextureFactors> factors)
    {
        if (ReferenceEquals(factors, materialMorphs.IdentityTextureFactors))
        {
            return false;
        }

        for (int i = 0; i < factors.Count; i++)
        {
            if (factors[i] != PmxMaterialTextureFactors.Identity)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasVertexColor(SceneSnapshot snapshot)
    {
        if (snapshot.VertexColors is not null)
        {
            return true;
        }

        var materials = snapshot.Materials;
        for (int i = 0; i < materials.Count; i++)
        {
            if (materials[i].UseVertexColor)
            {
                return true;
            }
        }

        return false;
    }

    internal static bool SameMorphWeightBits(
        IReadOnlyDictionary<int, float>? previous,
        IReadOnlyDictionary<int, float> current)
    {
        if (previous is null || previous.Count != current.Count)
        {
            return false;
        }

        foreach (var pair in previous)
        {
            if (!current.TryGetValue(pair.Key, out float value)
                || BitConverter.SingleToInt32Bits(pair.Value) != BitConverter.SingleToInt32Bits(value))
            {
                return false;
            }
        }

        return true;
    }
}
