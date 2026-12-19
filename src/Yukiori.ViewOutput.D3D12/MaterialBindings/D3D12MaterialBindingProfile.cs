// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Globalization;
using System.Numerics;
using System.Text;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>Explicit source-scene texture ordinal and immutable content guard. It is neither a PMX
/// texture ordinal nor a composed-frame slot; digest equality never selects a different slot.</summary>
public sealed record D3D12MaterialBindingProfileTexture(int SourceSceneTextureOrdinal, int Width, int Height,
    SceneTextureKind Kind, string RgbaSha256)
{
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(SourceSceneTextureOrdinal);
        if (Width is < 1 or > 4096 || Height is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(Width), "Texture dimensions must be in [1,4096].");
        if (!Enum.IsDefined(Kind)) throw new ArgumentOutOfRangeException(nameof(Kind));
        D3D12MaterialBindingProfile.ValidateDigest(RgbaSha256, nameof(RgbaSha256));
    }
}

/// <summary>
/// One explicit source-local material choice. Plugin bindings stay dormant outside their selected
/// pipeline; <see cref="TextureGuards"/> guard source-local texture slots across save/load round-trips.
/// </summary>
public sealed record D3D12MaterialBindingProfileRow : IEquatable<D3D12MaterialBindingProfileRow>
{
    public const float MaxUiEmissionComponent = 100f;
    private readonly IReadOnlyList<StyleMaterialBindingData> pluginBindings = Array.Empty<StyleMaterialBindingData>();
    private readonly IReadOnlyList<D3D12MaterialBindingProfileTexture> textureGuards = Array.Empty<D3D12MaterialBindingProfileTexture>();

    public int LocalMaterialIndex { get; init; }
    public D3D12CharacterMaterialRole Role { get; init; }
    public bool ExplicitRole { get; init; }
    public float FaceNormalShadeStrength { get; init; }
    public float FaceGeometricShadowStrength { get; init; }
    public float EyeGeometricShadowStrength { get; init; }
    public D3D12PmxMaterialTreatment? PmxMaterialTreatment { get; init; }
    public Vector3? EmissionColor { get; init; }

    public ViewCharacterMaterialRole ViewRole => (ViewCharacterMaterialRole)(int)Role;
    public ViewPmxMaterialTreatment? ViewPmxMaterialTreatment => PmxMaterialTreatment is { } t
        ? new(t.Saturation, t.TransitionWidthScale, t.ValueContrast, t.ShadeGamma, t.HairHighlightStrength, t.HairHighlightWidth)
        : null;

    public IReadOnlyList<StyleMaterialBindingData> PluginBindings
    {
        get => pluginBindings;
        init => pluginBindings = DetachPluginBindings(value);
    }

    public IReadOnlyList<D3D12MaterialBindingProfileTexture> TextureGuards
    {
        get => textureGuards;
        init => textureGuards = DetachTextureGuards(value);
    }

    public static D3D12MaterialBindingProfileRow Create(
        int localMaterialIndex,
        ViewCharacterMaterialRole role = ViewCharacterMaterialRole.Body,
        float faceNormalShadeStrength = .35f,
        float faceGeometricShadowStrength = 1f,
        float eyeGeometricShadowStrength = .2f,
        ViewPmxMaterialTreatment? pmxMaterialTreatment = null,
        IEnumerable<StyleMaterialBindingData>? pluginBindings = null,
        IEnumerable<D3D12MaterialBindingProfileTexture>? textureGuards = null,
        bool explicitRole = true,
        Vector3? emissionColor = null)
    {
        D3D12PmxMaterialTreatment? d3dTreatment = pmxMaterialTreatment is { } t
            ? new(t.Saturation, t.TransitionWidthScale, t.ValueContrast, t.ShadeGamma, t.HairHighlightStrength, t.HairHighlightWidth)
            : null;
        return new(
            localMaterialIndex,
            (D3D12CharacterMaterialRole)(int)role,
            faceNormalShadeStrength,
            faceGeometricShadowStrength,
            eyeGeometricShadowStrength,
            d3dTreatment,
            pluginBindings,
            textureGuards,
            explicitRole,
            emissionColor);
    }

    public D3D12MaterialBindingProfileRow(
        int localMaterialIndex,
        D3D12CharacterMaterialRole role = D3D12CharacterMaterialRole.Body,
        float faceNormalShadeStrength = .35f,
        float faceGeometricShadowStrength = 1f,
        float eyeGeometricShadowStrength = .2f,
        D3D12PmxMaterialTreatment? pmxMaterialTreatment = null,
        IEnumerable<StyleMaterialBindingData>? pluginBindings = null,
        IEnumerable<D3D12MaterialBindingProfileTexture>? textureGuards = null,
        bool explicitRole = true,
        Vector3? emissionColor = null)
    {
        LocalMaterialIndex = localMaterialIndex;
        Role = role;
        ExplicitRole = explicitRole;
        FaceNormalShadeStrength = faceNormalShadeStrength;
        FaceGeometricShadowStrength = faceGeometricShadowStrength;
        EyeGeometricShadowStrength = eyeGeometricShadowStrength;
        PmxMaterialTreatment = pmxMaterialTreatment;
        EmissionColor = emissionColor;
        PluginBindings = DetachPluginBindings(pluginBindings);
        TextureGuards = DetachTextureGuards(textureGuards);
    }

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(LocalMaterialIndex);
        if (!Enum.IsDefined(Role))
            throw new ArgumentOutOfRangeException(nameof(Role), "Unknown character material role.");
        if (!float.IsFinite(FaceNormalShadeStrength) || FaceNormalShadeStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(FaceNormalShadeStrength), "Face normal shade strength must be finite and in [0,1].");
        if (!float.IsFinite(FaceGeometricShadowStrength) || FaceGeometricShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(FaceGeometricShadowStrength), "Face geometric shadow strength must be finite and in [0,1].");
        if (!float.IsFinite(EyeGeometricShadowStrength) || EyeGeometricShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(EyeGeometricShadowStrength), "Eye geometric shadow strength must be finite and in [0,1].");
        if (EmissionColor is { } emission
            && (!float.IsFinite(emission.X) || !float.IsFinite(emission.Y) || !float.IsFinite(emission.Z)
                || emission.X < 0f || emission.Y < 0f || emission.Z < 0f))
            throw new ArgumentOutOfRangeException(nameof(EmissionColor), "Material emission color must have finite non-negative components.");

        PmxMaterialTreatment?.Validate();
        if (ExplicitRole)
        {
            if (PmxMaterialTreatment is { HairHighlightStrength: > 0f } && Role != D3D12CharacterMaterialRole.Hair)
                throw new ArgumentException("Generic hair highlights require an explicit Hair material role.", nameof(PmxMaterialTreatment));
            if (PmxMaterialTreatment is not null && Role is not (D3D12CharacterMaterialRole.Body or D3D12CharacterMaterialRole.Hair))
                throw new ArgumentException("Ordinary-PMX material treatment requires explicitly selected Body or Hair.", nameof(PmxMaterialTreatment));
        }

        foreach (var binding in PluginBindings)
            _ = D3D12StylePluginAdapter.DetachBindingData(binding);

        var guardsBySlot = new Dictionary<int, D3D12MaterialBindingProfileTexture>();
        foreach (var guard in TextureGuards)
        {
            guard.Validate();
            if (guardsBySlot.TryGetValue(guard.SourceSceneTextureOrdinal, out var existing) && existing != guard)
                throw new ArgumentException($"Conflicting texture guards for source texture ordinal {guard.SourceSceneTextureOrdinal}.", nameof(TextureGuards));
            guardsBySlot[guard.SourceSceneTextureOrdinal] = guard;
        }
    }

    public bool Equals(D3D12MaterialBindingProfileRow? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        if (LocalMaterialIndex != other.LocalMaterialIndex
            || Role != other.Role
            || ExplicitRole != other.ExplicitRole
            || FaceNormalShadeStrength != other.FaceNormalShadeStrength
            || FaceGeometricShadowStrength != other.FaceGeometricShadowStrength
            || EyeGeometricShadowStrength != other.EyeGeometricShadowStrength
            || !Equals(PmxMaterialTreatment, other.PmxMaterialTreatment)
            || !Nullable.Equals(EmissionColor, other.EmissionColor)
            || PluginBindings.Count != other.PluginBindings.Count
            || TextureGuards.Count != other.TextureGuards.Count)
            return false;

        for (int i = 0; i < PluginBindings.Count; i++)
        {
            if (!D3D12StylePluginAdapter.BindingDataEquivalent(PluginBindings[i], other.PluginBindings[i]))
                return false;
        }

        for (int i = 0; i < TextureGuards.Count; i++)
        {
            if (!Equals(TextureGuards[i], other.TextureGuards[i]))
                return false;
        }

        return true;
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(LocalMaterialIndex);
        hash.Add(Role);
        hash.Add(ExplicitRole);
        hash.Add(FaceNormalShadeStrength);
        hash.Add(FaceGeometricShadowStrength);
        hash.Add(EyeGeometricShadowStrength);
        hash.Add(PmxMaterialTreatment);
        hash.Add(EmissionColor);
        hash.Add(PluginBindings.Count);
        foreach (var b in PluginBindings)
        {
            hash.Add(b.StyleId, StringComparer.Ordinal);
            hash.Add(b.ModeId, StringComparer.Ordinal);
        }
        hash.Add(TextureGuards.Count);
        foreach (var g in TextureGuards)
            hash.Add(g);
        return hash.ToHashCode();
    }

    private static IReadOnlyList<StyleMaterialBindingData> DetachPluginBindings(IEnumerable<StyleMaterialBindingData>? bindings)
    {
        if (bindings is null) return Array.Empty<StyleMaterialBindingData>();
        var list = bindings.Select(static b =>
        {
            ArgumentNullException.ThrowIfNull(b);
            return D3D12StylePluginAdapter.DetachBindingData(b);
        }).ToArray();
        return list.Length == 0 ? Array.Empty<StyleMaterialBindingData>() : Array.AsReadOnly(list);
    }

    private static IReadOnlyList<D3D12MaterialBindingProfileTexture> DetachTextureGuards(IEnumerable<D3D12MaterialBindingProfileTexture>? guards)
    {
        if (guards is null) return Array.Empty<D3D12MaterialBindingProfileTexture>();
        var list = guards.Select(static g =>
        {
            ArgumentNullException.ThrowIfNull(g);
            g.Validate();
            return g;
        }).ToArray();
        return list.Length == 0 ? Array.Empty<D3D12MaterialBindingProfileTexture>() : Array.AsReadOnly(list);
    }
}

/// <summary>Independent source-local outline multiplier. It does not classify the material or
/// replace its current rendering style's effective outline width.</summary>
public sealed record D3D12MaterialBindingProfileOutline(int LocalMaterialIndex, float Scale = 1f)
{
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(LocalMaterialIndex);
        if (!float.IsFinite(Scale) || Scale is < 0f or > 4f)
            throw new ArgumentOutOfRangeException(nameof(Scale), "Outline scale must be finite and in [0,4].");
    }
}

/// <summary>Detached target descriptor for updating automatic material role guessing across a scene's models.</summary>
public readonly record struct D3D12MaterialBindingRoleTarget(
    Guid ObjectId,
    string? Name,
    bool IsCharacter,
    OriginalFrameScene Source);

/// <summary>Detached renderer-owned model mapping, independent of GPU objects and evaluated animation.
/// The codec can be used by a portable project or a local library. It contains no paths, image bytes,
/// object identity or frame-global slots. Rest-seed payloads use a separate bounded PMA resource.</summary>
public sealed class D3D12MaterialBindingProfile
{
    public const int CurrentSchemaVersion = 14;
    public const int MaxMaterials = 4096;
    public const int MaxNameLength = 128;
    public string StableId { get; }
    public string Name { get; }
    public int SchemaVersion => CurrentSchemaVersion;
    public int LayoutVersion { get; }
    public string LayoutFingerprint { get; }
    public string? PipelineId { get; }
    public bool GuessMaterialRoles { get; }
    public IReadOnlyList<D3D12MaterialBindingProfileRow> Materials { get; }
    public IReadOnlyList<D3D12MaterialBindingProfileOutline> OutlineWidths { get; }

    public D3D12MaterialBindingProfile(
        string stableId,
        string name,
        string layoutFingerprint,
        IEnumerable<D3D12MaterialBindingProfileRow> materials,
        int layoutVersion = 1,
        IEnumerable<D3D12MaterialBindingProfileOutline>? outlineWidths = null,
        string? pipelineId = null,
        bool guessMaterialRoles = true)
    {
        ValidateIdentifier(stableId);
        if (pipelineId is not null)
            ValidateIdentifier(pipelineId);
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength || name.Any(char.IsControl))
            throw new ArgumentException("A profile name must contain 1 to 128 characters without control characters.", nameof(name));
        try { _ = new UTF8Encoding(false, true).GetByteCount(name); }
        catch (EncoderFallbackException error) { throw new ArgumentException("A profile name must be valid Unicode.", nameof(name), error); }
        ValidateDigest(layoutFingerprint, nameof(layoutFingerprint));
        if (layoutVersion != 1) throw new NotSupportedException("Only material layout version 1 is supported.");
        ArgumentNullException.ThrowIfNull(materials);
        var rows = materials.Take(MaxMaterials + 1).ToArray();
        if (rows.Length > MaxMaterials) throw new ArgumentException("A profile exceeds the 4096-material budget.", nameof(materials));
        var selected = new HashSet<int>();
        foreach (var row in rows)
        {
            ArgumentNullException.ThrowIfNull(row);
            row.Validate();
            if (!selected.Add(row.LocalMaterialIndex))
                throw new ArgumentException("A source-local material may be mapped only once in one profile.", nameof(materials));
        }
        var outlines = outlineWidths?.Take(MaxMaterials + 1).ToArray() ?? [];
        if (outlines.Length > MaxMaterials)
            throw new ArgumentException("A profile exceeds the 4096-outline budget.", nameof(outlineWidths));
        selected.Clear();
        foreach (var outline in outlines)
        {
            ArgumentNullException.ThrowIfNull(outline);
            outline.Validate();
            if (!selected.Add(outline.LocalMaterialIndex))
                throw new ArgumentException("A source-local material may have only one outline multiplier in one profile.", nameof(outlineWidths));
        }
        StableId = stableId;
        Name = name;
        LayoutFingerprint = layoutFingerprint;
        LayoutVersion = layoutVersion;
        PipelineId = pipelineId;
        GuessMaterialRoles = guessMaterialRoles;
        Materials = new ReadOnlyCollection<D3D12MaterialBindingProfileRow>(rows);
        OutlineWidths = new ReadOnlyCollection<D3D12MaterialBindingProfileOutline>(outlines);
    }

    public D3D12MaterialBindingProfile WithGuessMaterialRoles(bool guessMaterialRoles)
        => GuessMaterialRoles == guessMaterialRoles
            ? this
            : new D3D12MaterialBindingProfile(
                StableId,
                Name,
                LayoutFingerprint,
                Materials,
                LayoutVersion,
                OutlineWidths,
                PipelineId,
                guessMaterialRoles);

    /// <summary>
    /// Normalizes an authored model or material display name into a valid, culture-invariant
    /// profile name (1..128 UTF-16 code units, no control characters, valid UTF-16/UTF-8)
    /// without splitting surrogate pairs or extended grapheme clusters at the length boundary.
    /// </summary>
    public static string SanitizeName(string? candidate, string fallback = "character")
    {
        string? sanitized = TrySanitizeNameCore(candidate);
        if (sanitized is not null)
            return sanitized;

        sanitized = TrySanitizeNameCore(fallback);
        return sanitized ?? "model";
    }

    /// <summary>
    /// Computes the complete next per-model material binding map for a <c>GuessMaterialRoles</c> toggle
    /// without mutating <paramref name="currentMappings"/>, ensuring all-or-nothing atomicity across all models.
    /// </summary>
    public static Dictionary<Guid, D3D12MaterialBindingProfile> ApplyGuessMaterialRoles(
        IEnumerable<D3D12MaterialBindingRoleTarget> targets,
        IReadOnlyDictionary<Guid, D3D12MaterialBindingProfile> currentMappings,
        bool enabled)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(currentMappings);

        var next = new Dictionary<Guid, D3D12MaterialBindingProfile>(currentMappings);
        foreach (var target in targets)
        {
            if (next.TryGetValue(target.ObjectId, out var existing))
            {
                if (enabled
                    && existing.Materials.Count == 0
                    && existing.OutlineWidths.Count == 0
                    && existing.PipelineId is null)
                {
                    next.Remove(target.ObjectId);
                }
                else
                {
                    next[target.ObjectId] = existing.WithGuessMaterialRoles(enabled);
                }
            }
            else if (!enabled && target.IsCharacter)
            {
                var layout = D3D12MaterialBindingLayout.Capture(target.Source);
                string profileName = SanitizeName(target.Name, "character");
                next[target.ObjectId] = new D3D12MaterialBindingProfile(
                    $"guess-roles-{target.ObjectId:N}",
                    profileName,
                    layout.Fingerprint,
                    [],
                    layout.Version,
                    outlineWidths: [],
                    pipelineId: null,
                    guessMaterialRoles: false);
            }
        }

        return next;
    }

    private static string? TrySanitizeNameCore(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var cleaned = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
                {
                    cleaned.Append(c);
                    cleaned.Append(raw[++i]);
                }
                continue;
            }
            if (char.IsLowSurrogate(c))
                continue;
            if (char.IsControl(c))
            {
                if (char.IsWhiteSpace(c))
                    cleaned.Append(' ');
                continue;
            }
            cleaned.Append(c);
        }

        string trimmed = cleaned.ToString().Trim();
        if (trimmed.Length == 0)
            return null;

        if (trimmed.Length <= MaxNameLength)
            return trimmed;

        var truncated = new StringBuilder(MaxNameLength);
        var enumerator = StringInfo.GetTextElementEnumerator(trimmed);
        while (enumerator.MoveNext())
        {
            string element = enumerator.GetTextElement();
            if (truncated.Length + element.Length > MaxNameLength)
            {
                if (truncated.Length == 0)
                {
                    foreach (var rune in element.EnumerateRunes())
                    {
                        if (truncated.Length + rune.Utf16SequenceLength > MaxNameLength)
                            break;
                        truncated.Append(rune.ToString());
                    }
                }
                break;
            }
            truncated.Append(element);
        }

        string result = truncated.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    public static bool IsCanonicalIdentifier(string id)
        => id is not null && id.Length is >= 1 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    public static void ValidateIdentifier(string id)
    {
        if (id is null || id.Length is < 1 or > 128 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new ArgumentException("A profile ID must be 1 to 128 ASCII letters, digits, dots, underscores or hyphens.", nameof(id));
    }

    internal static void ValidateDigest(string value, string parameter)
    {
        if (value is null || value.Length != 64 || value.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new ArgumentException("A fingerprint must be a canonical lowercase SHA256 hex digest.", parameter);
    }
}
