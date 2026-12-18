// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>An explicit local material choice; neither material names nor image names infer a surface kind.</summary>
public sealed record D3D12GeneratedEndfieldMaterialSelection(int LocalMaterialIndex, D3D12GeneratedPmxMapOptions Options);

/// <summary>Detached derived assets and their ordinary portable material profile. The manifest is a
/// separate PMA additional resource; none of these data are written to the original model or image.</summary>
public sealed class D3D12GeneratedEndfieldMaterialPreparationResult
{
    private readonly D3D12GeneratedEndfieldMaterialPreparation.Provenance[] provenance;
    private readonly byte[] manifestBytes;
    public OriginalFrameScene SourceRest { get; }
    public D3D12MaterialBindingProfile Profile { get; }
    public byte[] ManifestBytes => manifestBytes.ToArray();

    internal D3D12GeneratedEndfieldMaterialPreparationResult(OriginalFrameScene sourceRest,
        D3D12MaterialBindingProfile profile, D3D12GeneratedEndfieldMaterialPreparation.Provenance[] provenance)
    {
        SourceRest = sourceRest; Profile = profile; this.provenance = provenance.ToArray();
        manifestBytes = D3D12GeneratedEndfieldMaterialPreparation.EncodeManifest(sourceRest, profile, provenance);
    }

    /// <summary>Replaces only this result's selected derived slots. Editing regenerates all image
    /// guards and provenance hashes while preserving the source diffuse image and previous result.</summary>
    public D3D12GeneratedEndfieldMaterialPreparationResult WithEditedMaps(int localMaterialIndex,
        SceneTexture? normal = null, SceneTexture? p = null, SceneTexture? matcap = null)
    {
        int index = Array.FindIndex(provenance, entry => entry.LocalMaterialIndex == localMaterialIndex);
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(localMaterialIndex), "Select a material prepared by this result.");
        if (normal is null && p is null && matcap is null)
            throw new ArgumentException("Supply at least one edited derived map.");
        var textures = SourceRest.Surface.Snapshot.Textures.ToArray();
        var entry = provenance[index];
        Replace(entry.NormalOrdinal, normal); Replace(entry.POrdinal, p); Replace(entry.MatcapOrdinal, matcap);
        void Replace(int ordinal, SceneTexture? replacement)
        {
            if (replacement is null) return;
            D3D12GeneratedMaterialShared.ReplaceGeneratedSlot(textures, entry.FirstGeneratedOrdinal, ordinal, replacement);
        }
        var updated = provenance.ToArray();
        updated[index] = entry with
        {
            NormalUserEdited = entry.NormalUserEdited || normal is not null,
            PUserEdited = entry.PUserEdited || p is not null,
            MatcapUserEdited = entry.MatcapUserEdited || matcap is not null
        };
        var (frame, _, profile) = D3D12GeneratedMaterialShared.ApplyEditedTextures(SourceRest, Profile, textures);
        return new(frame, profile, updated);
    }
}

/// <summary>Prepares generated, explicitly labelled auxiliary inputs for the existing Endfield
/// MatCap adapter. This does not reconstruct unavailable original game material data.</summary>
public static class D3D12GeneratedEndfieldMaterialPreparation
{
    /// <summary>Aggregate bytes of the three generated RGBA8 images, before allocating any output.</summary>
    public const long MaxGeneratedBytes = D3D12GeneratedMaterialShared.MaxGeneratedBytes;
    public const int MaxPreparedTextures = D3D12GeneratedMaterialShared.MaxPreparedTextures;

    public static D3D12GeneratedEndfieldMaterialPreparationResult Prepare(OriginalFrameScene sourceRest,
        IEnumerable<D3D12GeneratedEndfieldMaterialSelection> selections, string stableId, string name,
        CancellationToken cancellationToken = default)
    {
        var selected = D3D12GeneratedMaterialShared.ValidateAndSortSelections(
            sourceRest, selections, stableId, name, mapsPerMaterial: 3,
            static item => item.LocalMaterialIndex, static item => item.Options, cancellationToken);
        var source = sourceRest.Surface.Snapshot;
        var textures = source.Textures.ToList();
        var provenance = new List<Provenance>(selected.Length);
        foreach (var item in selected)
        {
            var (ordinal, input, generated) = D3D12GeneratedMaterialShared.GenerateBaseMaps(source, item, cancellationToken);
            int start = textures.Count;
            textures.Add(generated.Normal); textures.Add(generated.P); textures.Add(generated.Matcap);
            provenance.Add(new(item.LocalMaterialIndex, ordinal, generated.SourceRgbaSha256,
                generated.GeneratorRevision, generated.Options, source.Textures.Count, start, start + 1, start + 2,
                SourceWidth: input.Width, SourceHeight: input.Height));
        }
        var frame = ReplaceTextures(sourceRest, textures);
        var layout = D3D12MaterialBindingLayout.Capture(frame);
        var rows = new List<D3D12MaterialBindingProfileRow>(provenance.Count);
        var light = Vector3.Normalize(source.LightDirection);
        foreach (var item in provenance)
        {
            var baseColor = D3D12GeneratedMaterialShared.ResolveBaseColor(sourceRest, item.LocalMaterialIndex);
            var normalGuard = layout.CaptureTexture(item.NormalOrdinal);
            var pGuard = layout.CaptureTexture(item.POrdinal);
            var matcapGuard = layout.CaptureTexture(item.MatcapOrdinal);

            var binding = new StyleMaterialBindingData(
                "endfield",
                "matcap",
                D3D12GeneratedMaterialShared.Slots(("normal", normalGuard), ("p", pGuard), ("matcap", matcapGuard)),
                D3D12GeneratedMaterialShared.Numbers(
                    ("uvChannel", 0),
                    ("normalStrength", 1),
                    ("rotationRadians", 0),
                    ("highlightCoefficient", 0),
                    ("shadowHardness", 0.5),
                    ("baselineStrength", 0.35)),
                D3D12GeneratedMaterialShared.Bools(("coupleEndfieldPalette", false)),
                D3D12GeneratedMaterialShared.Vectors(
                    ("baseColor", baseColor),
                    ("highlightColor", Vector3.Zero),
                    ("lightControlDirection", light)),
                D3D12GeneratedMaterialShared.Strings(
                    ("matcapEncoding", "LinearRgb"),
                    ("generatorRevision", "mikk-v1")));

            rows.Add(new(
                item.LocalMaterialIndex,
                D3D12GeneratedMaterialShared.ResolveRole(item.Options.Kind),
                pluginBindings: [binding],
                textureGuards: [normalGuard, pGuard, matcapGuard]));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(frame, new(stableId, name, layout.Fingerprint, rows, layout.Version, pipelineId: "endfield"), provenance.ToArray());
    }

    internal static OriginalFrameScene ReplaceTextures(OriginalFrameScene original, IEnumerable<SceneTexture> textures)
        => D3D12GeneratedMaterialShared.ReplaceTextures(original, textures);

    internal sealed record Provenance(int LocalMaterialIndex, int SourceSceneTextureOrdinal, string SourceRgbaSha256,
        string GeneratorRevision, D3D12GeneratedPmxMapOptions Options, int FirstGeneratedOrdinal,
        int NormalOrdinal, int POrdinal, int MatcapOrdinal, bool NormalUserEdited = false,
        bool PUserEdited = false, bool MatcapUserEdited = false, int SourceWidth = 1, int SourceHeight = 1);

    internal static byte[] EncodeManifest(OriginalFrameScene frame, D3D12MaterialBindingProfile profile,
        IReadOnlyList<Provenance> provenance)
    {
        var layout = D3D12MaterialBindingLayout.Capture(frame);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new() { Indented = true }))
        {
            writer.WriteStartObject(); writer.WriteNumber("schemaVersion", 2);
            writer.WriteBoolean("isGenerated", true); writer.WriteString("profileStableId", profile.StableId);
            writer.WriteString("meaning", "MDA generated auxiliary data; not original game material maps");
            writer.WriteStartArray("materials");
            foreach (var item in provenance)
            {
                writer.WriteStartObject(); writer.WriteNumber("localMaterialIndex", item.LocalMaterialIndex);
                writer.WriteBoolean("isGenerated", true); writer.WriteBoolean("outputsAreGenerated", true);
                writer.WriteBoolean("outputsUserEdited", item.NormalUserEdited || item.PUserEdited || item.MatcapUserEdited);
                writer.WriteNumber("sourceSceneTextureOrdinal", item.SourceSceneTextureOrdinal);
                writer.WriteBoolean("sourceUsesWhiteFallback", item.SourceSceneTextureOrdinal < 0);
                writer.WriteString("sourceRgbaSha256", item.SourceRgbaSha256);
                writer.WriteNumber("sourceWidth", item.SourceWidth); writer.WriteNumber("sourceHeight", item.SourceHeight);
                writer.WriteString("generatorRevision", item.GeneratorRevision);
                writer.WriteStartObject("options"); writer.WriteString("kind", item.Options.Kind.ToString());
                writer.WriteNumber("mapSize", item.Options.MapSize);
                writer.WriteNumber("heightFromLuminanceStrength", item.Options.HeightFromLuminanceStrength);
                WriteNullable("highlightMask", item.Options.HighlightMask); WriteNullable("matcapWidth", item.Options.MatcapWidth);
                writer.WriteEndObject();
                writer.WriteStartArray("outputs");
                Output("normal", "Numerical linear packed RG tangent normal", item.NormalOrdinal, item.NormalUserEdited);
                Output("p", "Numerical linear Endfield P material gates", item.POrdinal, item.PUserEdited);
                Output("matcap", "Linear RGB generated MatCap shape; alpha is color coverage", item.MatcapOrdinal, item.MatcapUserEdited);
                writer.WriteEndArray(); writer.WriteEndObject();
            }
            writer.WriteEndArray(); writer.WriteEndObject();
            void WriteNullable(string name, float? value)
            { if (value.HasValue) writer.WriteNumber(name, value.Value); else writer.WriteNull(name); }
            void Output(string name, string meaning, int ordinal, bool edited)
            {
                var guard = layout.CaptureTexture(ordinal);
                writer.WriteStartObject(); writer.WriteString("name", name); writer.WriteString("meaning", meaning);
                writer.WriteBoolean("isGenerated", true); writer.WriteBoolean("userEdited", edited);
                writer.WriteNumber("sourceSceneTextureOrdinal", ordinal); writer.WriteNumber("width", guard.Width);
                writer.WriteNumber("height", guard.Height); writer.WriteString("rgbaSha256", guard.RgbaSha256);
                writer.WriteEndObject();
            }
        }
        return stream.ToArray();
    }
}
