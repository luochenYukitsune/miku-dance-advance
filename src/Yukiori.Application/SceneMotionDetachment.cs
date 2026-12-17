// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>A static parent record with original native names. Null subject means the whole object.</summary>
public sealed record SceneDetachedOutsideParent(Guid ObjectId, string? BoneName, Guid ParentObjectId,
    string ParentBoneName, [property: JsonConverter(typeof(SceneDetachedMatrixConverter))] Matrix4x4 Offset);

public sealed class SceneDetachedMatrixConverter : JsonConverter<Matrix4x4>
{
    public override Matrix4x4 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("Expected a detached parent matrix.");
        var values = new float[16];
        for (int i = 0; i < values.Length; i++)
        { if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetSingle(out values[i]) || !float.IsFinite(values[i])) throw new JsonException("Invalid detached parent matrix."); }
        if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray) throw new JsonException("Invalid detached parent matrix size.");
        return new(values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7], values[8], values[9], values[10], values[11], values[12], values[13], values[14], values[15]);
    }
    public override void Write(Utf8JsonWriter writer, Matrix4x4 value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (float component in new[] { value.M11, value.M12, value.M13, value.M14, value.M21, value.M22, value.M23, value.M24,
            value.M31, value.M32, value.M33, value.M34, value.M41, value.M42, value.M43, value.M44 }) writer.WriteNumberValue(component);
        writer.WriteEndArray();
    }
}

/// <summary>Authored records stay in the original VMD; these explicit masks prevent silent rebinding.</summary>
public sealed class SceneMotionDetachment
{
    public IReadOnlyList<string> BoneNames { get; }
    public IReadOnlyList<string> MorphNames { get; }
    public IReadOnlyList<string> IkNames { get; }
    public IReadOnlyList<SceneDetachedOutsideParent> OutsideParents { get; }
    [JsonConstructor]
    public SceneMotionDetachment(IReadOnlyList<string> boneNames, IReadOnlyList<string> morphNames,
        IReadOnlyList<string> ikNames, IReadOnlyList<SceneDetachedOutsideParent> outsideParents)
    {
        BoneNames = Names(boneNames); MorphNames = Names(morphNames); IkNames = Names(ikNames);
        ArgumentNullException.ThrowIfNull(outsideParents);
        if (outsideParents.Count > 100_000 || outsideParents.Any(p => p is null || p.ObjectId == Guid.Empty || p.ParentObjectId == Guid.Empty
            || p.ObjectId == p.ParentObjectId || string.IsNullOrEmpty(p.ParentBoneName) || p.ParentBoneName.Length > 4096
            || p.BoneName?.Length > 4096 || !ValidOffset(p.Offset)))
            throw new InvalidDataException("Invalid detached outside-parent metadata.");
        OutsideParents = Array.AsReadOnly(outsideParents.ToArray());
    }
    private static bool ValidOffset(Matrix4x4 value) => value.M14 == 0 && value.M24 == 0 && value.M34 == 0 && value.M44 == 1
        && new[] { value.M11, value.M12, value.M13, value.M21, value.M22, value.M23, value.M31, value.M32, value.M33,
            value.M41, value.M42, value.M43 }.All(float.IsFinite) && Matrix4x4.Invert(value, out _);
    private static IReadOnlyList<string> Names(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count > 100_000 || names.Any(n => n is null || n.Length > 4096) || names.Distinct(StringComparer.Ordinal).Count() != names.Count)
            throw new InvalidDataException("Invalid detached native-name table.");
        return Array.AsReadOnly(names.ToArray());
    }
    public bool IsEmpty => BoneNames.Count == 0 && MorphNames.Count == 0 && IkNames.Count == 0 && OutsideParents.Count == 0;
    public VmdMotion Filter(VmdMotion motion) => new()
    {
        ModelName = motion.ModelName, OriginalModelName = motion.OriginalModelName,
        BoneKeyframes = motion.BoneKeyframes.Where(k => !BoneNames.Contains(k.BoneName, StringComparer.Ordinal)).ToArray(),
        MorphKeyframes = motion.MorphKeyframes.Where(k => !MorphNames.Contains(k.MorphName, StringComparer.Ordinal)).ToArray(),
        IkKeyframes = motion.IkKeyframes.Select(k => new VmdIkKeyframe { Frame = k.Frame, Visible = k.Visible,
            Switches = k.Switches.Where(s => !IkNames.Contains(s.BoneName, StringComparer.Ordinal)).ToArray() }).ToArray(),
        CameraKeyframes = motion.CameraKeyframes, LightKeyframes = motion.LightKeyframes,
        SelfShadowKeyframes = motion.SelfShadowKeyframes, Diagnostics = motion.Diagnostics,
    };
}
