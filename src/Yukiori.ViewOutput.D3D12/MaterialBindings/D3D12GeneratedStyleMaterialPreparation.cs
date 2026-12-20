// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>Explicit user classification; never inferred from names or painted albedo.</summary>
public sealed record D3D12GeneratedStyleMaterialSelection(int LocalMaterialIndex, D3D12GeneratedPmxMapOptions Options);

/// <summary>Detached generated inputs, portable profile and reproducible editable provenance.</summary>
public sealed class D3D12GeneratedStyleMaterialResult
{
    private readonly D3D12GeneratedStyleMaterialPreparation.Manifest manifest;
    public OriginalFrameScene SourceRest { get; }
    public D3D12MaterialBindingProfile Profile { get; }
    public string PipelineId => manifest.PipelineId;
    public byte[] ManifestBytes => D3D12GeneratedStyleMaterialPreparation.Encode(manifest);

    internal D3D12GeneratedStyleMaterialResult(OriginalFrameScene frame, D3D12MaterialBindingProfile profile,
        D3D12GeneratedStyleMaterialPreparation.Manifest manifest)
    { SourceRest = frame; Profile = profile; this.manifest = manifest; }

    /// <summary>Imports an edited numerical/color image into a named generated slot only.
    /// Original source images, coverage and the previous result are immutable.</summary>
    public D3D12GeneratedStyleMaterialResult WithEditedMap(int localMaterialIndex, string mapName, SceneTexture replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        int material = Array.FindIndex(manifest.Materials, value => value.LocalMaterialIndex == localMaterialIndex);
        if (material < 0) throw new ArgumentOutOfRangeException(nameof(localMaterialIndex));
        var entry = manifest.Materials[material];
        int map = Array.FindIndex(entry.Outputs, value => value.Name == mapName);
        if (map < 0) throw new ArgumentException("Select a named generated map from this material.", nameof(mapName));
        var old = entry.Outputs[map];
        var textures = SourceRest.Surface.Snapshot.Textures.ToArray();
        D3D12GeneratedMaterialShared.ReplaceGeneratedSlot(
            textures, manifest.FirstGeneratedOrdinal, old.Guard.SourceSceneTextureOrdinal, replacement);
        var (frame, layout, profile) = D3D12GeneratedMaterialShared.ApplyEditedTextures(SourceRest, Profile, textures);
        var entries = manifest.Materials.ToArray(); var outputs = entry.Outputs.ToArray();
        outputs[map] = old with { Guard = layout.CaptureTexture(old.Guard.SourceSceneTextureOrdinal), UserEdited = true };
        entries[material] = entry with { Outputs = outputs };
        return new(frame, profile, manifest with { Materials = entries });
    }

    internal static D3D12MaterialBindingProfileRow RefreshGuards(D3D12MaterialBindingProfileRow row, D3D12MaterialBindingLayout layout)
        => D3D12GeneratedMaterialShared.RefreshGuards(row, layout);
}

/// <summary>Four-family data adapters over existing shaders. All generated maps are original MDA
/// approximations with explicit settings, not recovered game textures or automatic material recognition.</summary>
public static class D3D12GeneratedStyleMaterialPreparation
{
    public const string GeneratorRevision = "mda-four-style-aux-v1";
    public const int MaxManifestBytes = D3D12GeneratedMaterialShared.MaxManifestBytes;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, MaxDepth = 12
    };

    public static D3D12GeneratedStyleMaterialResult Prepare(OriginalFrameScene sourceRest,
        IEnumerable<D3D12GeneratedStyleMaterialSelection> selections, string pipelineId, string stableId, string name,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourceRest); ArgumentNullException.ThrowIfNull(selections);
        if (pipelineId is not ("star-rail" or "wuthering-waves" or "endfield"))
            throw new ArgumentException("Select one of the three modern styles explicitly.", nameof(pipelineId));
        int mapsPerMaterial = pipelineId == "endfield" ? 3 : 4;
        var selected = D3D12GeneratedMaterialShared.ValidateAndSortSelections(
            sourceRest, selections, stableId, name, mapsPerMaterial,
            static item => item.LocalMaterialIndex, static item => item.Options, cancellationToken);
        var source = sourceRest.Surface.Snapshot;
        var textures = source.Textures.ToList(); var entries = new List<Entry>(selected.Length);
        foreach (var item in selected)
        {
            var (diffuse, input, generated) = D3D12GeneratedMaterialShared.GenerateBaseMaps(source, item, cancellationToken);
            var outputs = new List<Output>(mapsPerMaterial);
            void Add(string key, SceneTexture texture)
            {
                int slot = textures.Count; textures.Add(texture);
                outputs.Add(new(key, new(slot, texture.Width, texture.Height, texture.Kind, Digest(texture.Rgba)), false));
            }
            if (pipelineId == "endfield")
            { Add("normal", generated.Normal); Add("p", generated.P); Add("matcap", generated.Matcap); }
            else
            {
                Add("normal", generated.Normal);
                Add("detail", Image("detail-neutral-G", item.Options.MapSize, (_, _) => new(128, 128, 128, 255), cancellationToken));
                byte mask = generated.P.Rgba[0];
                Add("mask", Image("shadow-R-highlight-B", item.Options.MapSize, (_, _) => new(255, 128, mask, 255), cancellationToken));
                Add("matcap", generated.Matcap);
            }
            entries.Add(new(item.LocalMaterialIndex, diffuse, generated.SourceRgbaSha256, input.Width, input.Height,
                item.Options, outputs.ToArray()));
        }
        var frame = D3D12GeneratedMaterialShared.ReplaceTextures(sourceRest, textures);
        var layout = D3D12MaterialBindingLayout.Capture(frame);
        var rows = entries.Select(entry => CreateRow(frame, pipelineId, entry));
        var profile = new D3D12MaterialBindingProfile(stableId, name, layout.Fingerprint, rows, layout.Version, pipelineId: pipelineId);
        return new(frame, profile, new(2, GeneratorRevision, true, pipelineId, stableId, source.Textures.Count, entries.ToArray()));
    }

    private static D3D12MaterialBindingProfileRow CreateRow(OriginalFrameScene frame, string pipeline, Entry entry)
    {
        bool hair = entry.Options.Kind == D3D12GeneratedPmxSurfaceKind.Hair;
        var role = D3D12GeneratedMaterialShared.ResolveRole(entry.Options.Kind);
        D3D12MaterialBindingProfileTexture Map(string name) => entry.Outputs.Single(output => output.Name == name).Guard;

        if (pipeline is "star-rail" or "wuthering-waves")
        {
            var normal = Map("normal");
            var detail = Map("detail");
            var mask = Map("mask");
            var matcap = Map("matcap");
            var shadowColor = Vector3.Clamp(frame.Surface.Materials[entry.LocalMaterialIndex].ToonShadowColor, new(.4f), Vector3.One);

            var binding = new StyleMaterialBindingData(
                pipeline,
                "body",
                D3D12GeneratedMaterialShared.Slots(("normal", normal), ("detail", detail), ("mask", mask), ("matcap", matcap)),
                D3D12GeneratedMaterialShared.Numbers(
                    ("uvChannel", 0),
                    ("normalStrength", 1),
                    ("detailStrength", 1),
                    ("metallicSaturation", pipeline == "star-rail" ? 0.9 : 0.8),
                    ("highlightCoefficient", 0),
                    ("highlightStrength", hair ? 0.22 : 0.16),
                    ("rotationRadians", 0),
                    ("shadowCoefficient", 0.5),
                    ("shadowSoftness", 0.1),
                    ("shadowColorStrength", 0.2),
                    ("warmBandStrength", pipeline == "star-rail" ? 0.13 : 0.04),
                    ("rimStrength", hair ? 0.04 : 0.025),
                    ("rimSize", 0.75),
                    ("rimDirectionRadians", 0)),
                VectorValues: D3D12GeneratedMaterialShared.Vectors(("shadowColor", shadowColor), ("rimColor", new Vector3(0.8f, 0.84f, 0.9f))),
                StringValues: D3D12GeneratedMaterialShared.Strings(("matcapEncoding", "LinearRgb"), ("generatorRevision", "mikk-v1")));

            return new D3D12MaterialBindingProfileRow(
                entry.LocalMaterialIndex,
                role,
                pluginBindings: [binding],
                textureGuards: [normal, detail, mask, matcap]);
        }

        Vector3 baseColor = D3D12GeneratedMaterialShared.ResolveBaseColor(frame, entry.LocalMaterialIndex);
        Vector3 light = Vector3.Normalize(frame.Surface.Snapshot.LightDirection);
        var efNormal = Map("normal");
        var efP = Map("p");
        var efMatcap = Map("matcap");

        var endfieldBinding = new StyleMaterialBindingData(
            "endfield",
            "matcap",
            D3D12GeneratedMaterialShared.Slots(("normal", efNormal), ("p", efP), ("matcap", efMatcap)),
            D3D12GeneratedMaterialShared.Numbers(
                ("uvChannel", 0),
                ("normalStrength", 1),
                ("rotationRadians", 0),
                ("highlightCoefficient", 0),
                ("shadowHardness", 0.5),
                ("baselineStrength", 0.22),
                ("paletteEmissionStrength", 0),
                ("paletteUniformEmissionBlue", 0),
                ("paletteLightInfluence", 0.08),
                ("paletteDensity", 0),
                ("highlightRangeOverallBrightness", 0.22),
                ("highlightRangeHighlightBrightness", 0.12),
                ("highlightRangeDirectionalShadowWidth", 0.3),
                ("highlightRangeDirectionalShadowNormalStrength", 1)),
            D3D12GeneratedMaterialShared.Bools(
                ("coupleEndfieldPalette", true),
                ("hasPalette", true),
                ("hasHighlightRange", true),
                ("hasHighlightRangeDirectionalShadow", true)),
            D3D12GeneratedMaterialShared.Vectors(
                ("baseColor", baseColor),
                ("highlightColor", Vector3.Zero),
                ("lightControlDirection", light),
                ("paletteReceivedLightLinearRgb", Vector3.Zero),
                ("highlightRangeDirectionalShadowWorldDirection", light)),
            D3D12GeneratedMaterialShared.Strings(
                ("matcapEncoding", "LinearRgb"),
                ("generatorRevision", "mikk-v1"),
                ("paletteEmissionInputMode", "Uniform"),
                ("paletteReceivedLightInputMode", "RendererDiffuse")));

        return new D3D12MaterialBindingProfileRow(
            entry.LocalMaterialIndex,
            role,
            pluginBindings: [endfieldBinding],
            textureGuards: [efNormal, efP, efMatcap]);
    }

    /// <summary>Strict byte-consistent restore, including generated suffix boundaries; not an authorship signature.</summary>
    public static D3D12GeneratedStyleMaterialResult Restore(OriginalFrameScene sourceRest,
        D3D12MaterialBindingProfile profile, ReadOnlySpan<byte> manifest)
    {
        ArgumentNullException.ThrowIfNull(sourceRest); ArgumentNullException.ThrowIfNull(profile);
        var data = D3D12GeneratedMaterialShared.DeserializeManifest<Manifest>(manifest, Json);
        if (data.SchemaVersion != 2 || data.GeneratorRevision != GeneratorRevision || !data.IsGenerated || data.ProfileStableId != profile.StableId
            || data.PipelineId is not ("genshin" or "star-rail" or "wuthering-waves" or "endfield") || data.Materials is null
            || data.Materials.Length is 0 or > D3D12MaterialBindingProfile.MaxMaterials || data.Materials.Length != profile.Materials.Count)
            throw new InvalidDataException("Unsupported generated material identity or selection.");
        var source = sourceRest.Surface.Snapshot; var layout = D3D12MaterialBindingLayout.Capture(sourceRest);
        layout.ValidateFingerprint(profile.LayoutFingerprint, profile.LayoutVersion);
        if (data.FirstGeneratedOrdinal < 0 || data.FirstGeneratedOrdinal > source.Textures.Count
            || source.Textures.Count > D3D12GeneratedMaterialShared.MaxPreparedTextures)
            throw new InvalidDataException("Invalid generated suffix.");
        D3D12GeneratedMaterialShared.EnsureNoAuthoredSlotOverlap(sourceRest, data.FirstGeneratedOrdinal);
        int next = data.FirstGeneratedOrdinal, previous = -1; long bytes = 0;
        var sourceHashes = new Dictionary<int, string>();
        foreach (var entry in data.Materials)
        {
            if (entry is null || entry.Options is null || entry.Outputs is null || entry.LocalMaterialIndex <= previous
                || (uint)entry.LocalMaterialIndex >= (uint)source.Materials.Count)
                throw new InvalidDataException("Invalid generated selection.");
            previous = entry.LocalMaterialIndex;
            try { entry.Options.Validate(); } catch (ArgumentException e) { throw new InvalidDataException("Invalid generator options.", e); }
            D3D12GeneratedMaterialShared.ValidateSourceDiffuseInput(
                source, entry.LocalMaterialIndex, data.FirstGeneratedOrdinal,
                entry.SourceOrdinal, entry.SourceWidth, entry.SourceHeight, requireDimensions: true,
                entry.SourceRgbaSha256, sourceHashes, out _, out _, out _, out _);
            string[] expected = ExpectedOutputs(data.PipelineId, entry.Options.Kind);
            if (entry.Outputs.Length != expected.Length) throw new InvalidDataException("Wrong generated map set.");
            for (int i = 0; i < expected.Length; i++)
            {
                var output = entry.Outputs[i];
                if (output is null || output.Guard is null || output.Name != expected[i] || next >= source.Textures.Count
                    || output.Guard.SourceSceneTextureOrdinal != next || output.Guard.Width != entry.Options.MapSize
                    || output.Guard.Height != entry.Options.MapSize || output.Guard.Kind != SceneTextureKind.Image
                    || layout.CaptureTexture(next) != output.Guard)
                    throw new InvalidDataException("Generated output bytes or slots changed.");
                bytes += source.Textures[next++].Rgba.Length;
            }
            if (bytes > D3D12GeneratedMaterialShared.MaxGeneratedBytes)
                throw new InvalidDataException("Generated pixel budget exceeded.");
            var row = profile.Materials.SingleOrDefault(value => value.LocalMaterialIndex == entry.LocalMaterialIndex)
                ?? throw new InvalidDataException("Missing profile material.");
            // Scalar parameters can be artist-edited; guards and the selected family must stay exact.
            if (!MatchesExpectedBinding(row, data.PipelineId, entry))
                throw new InvalidDataException("Generated map/profile selections disagree.");
        }
        if (next != source.Textures.Count) throw new InvalidDataException("Unaccounted generated suffix.");
        _ = D3D12MaterialBindingProfileResolver.Resolve(profile, sourceRest, Guid.NewGuid(), "mmd");
        return new(sourceRest, profile, data);
    }

    private static string[] ExpectedOutputs(string pipelineId, D3D12GeneratedPmxSurfaceKind kind) => pipelineId switch
    {
        "endfield" => ["normal", "p", "matcap"],
        "genshin" when kind is D3D12GeneratedPmxSurfaceKind.Hair or D3D12GeneratedPmxSurfaceKind.Cloth => ["lightmap", "atlas"],
        "genshin" => ["lightmap", "matcap"],
        _ => ["normal", "detail", "mask", "matcap"]
    };

    private static bool MatchesExpectedBinding(D3D12MaterialBindingProfileRow row, string pipelineId, Entry entry)
    {
        if (row.Role != D3D12GeneratedMaterialShared.ResolveRole(entry.Options.Kind))
            return false;
        string expectedMode = pipelineId switch
        {
            "endfield" => "matcap",
            "genshin" when entry.Options.Kind is D3D12GeneratedPmxSurfaceKind.Hair or D3D12GeneratedPmxSurfaceKind.Cloth => "hair-atlas",
            "genshin" => "metallic",
            _ => "body"
        };
        var actual = row.PluginBindings.FirstOrDefault(x =>
            string.Equals(x.StyleId, pipelineId, StringComparison.Ordinal)
            && string.Equals(x.ModeId, expectedMode, StringComparison.Ordinal));
        if (actual?.TextureSlots is null)
            return false;
        var actualGuards = row.TextureGuards.ToDictionary(static g => g.SourceSceneTextureOrdinal);
        foreach (var output in entry.Outputs)
        {
            if (!actual.TextureSlots.TryGetValue(output.Name, out int actualSlot)
                || actualSlot != output.Guard.SourceSceneTextureOrdinal
                || !actualGuards.TryGetValue(actualSlot, out var guard)
                || guard != output.Guard)
            {
                return false;
            }
        }
        return true;
    }

    internal static byte[] Encode(Manifest manifest) => JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
    private static string Digest(ReadOnlySpan<byte> rgba) => Convert.ToHexString(SHA256.HashData(rgba)).ToLowerInvariant();
    private readonly record struct Pixel(byte R, byte G, byte B, byte A);
    private static SceneTexture Image(string label, int size, Func<int, int, Pixel> pixel, CancellationToken token)
    {
        byte[] rgba = new byte[checked(size * size * 4)];
        for (int y = 0; y < size; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = 0; x < size; x++)
            { int i = (y * size + x) * 4; var p = pixel(x, y); rgba[i] = p.R; rgba[i + 1] = p.G; rgba[i + 2] = p.B; rgba[i + 3] = p.A; }
        }
        return new("GENERATED/" + GeneratorRevision + "/" + label, size, size, rgba);
    }
    internal sealed record Manifest(int SchemaVersion, string GeneratorRevision, bool IsGenerated, string PipelineId,
        string ProfileStableId, int FirstGeneratedOrdinal, Entry[] Materials);
    internal sealed record Entry(int LocalMaterialIndex, int SourceOrdinal, string SourceRgbaSha256, int SourceWidth, int SourceHeight,
        D3D12GeneratedPmxMapOptions Options, Output[] Outputs);
    internal sealed record Output(string Name, D3D12MaterialBindingProfileTexture Guard, bool UserEdited);
}
