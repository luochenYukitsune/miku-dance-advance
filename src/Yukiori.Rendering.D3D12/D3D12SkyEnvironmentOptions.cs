// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Yukiori.Core;

namespace Yukiori.Rendering.D3D12;

/// <summary>Source representation used by an opt-in sky/IBL environment descriptor.</summary>
public enum D3D12SkyEnvironmentSourceKind
{
    Equirectangular = 0,
    Cubemap = 1,
    Procedural = 2,
}

/// <summary>Material shading role for environment IBL isolation.</summary>
public enum D3D12SkyMaterialRole
{
    Unspecified = 0,
    Character = 1,
    Environment = 2,
    Prop = 3,
}

/// <summary>Neutral D3D12 sky/IBL descriptor. Default <see cref="Off"/> preserves 100% MMD baseline.</summary>
public sealed record D3D12SkyEnvironmentDescriptor(
    bool Enabled = false,
    string? EnvironmentId = null,
    D3D12SkyEnvironmentSourceKind SourceKind = D3D12SkyEnvironmentSourceKind.Equirectangular,
    D3D12PluginInlineTexture? EquirectangularTexture = null,
    IReadOnlyList<D3D12PluginInlineTexture>? CubemapFaces = null,
    string? ProceduralHlslSource = null,
    ReadOnlyMemory<byte> ConstantBufferData = default,
    float Intensity = 1f,
    float RotationRadians = 0f,
    Vector3? AmbientTint = null,
    bool AllowCharacterDiffuseAmbient = false,
    bool RenderBackground = true,
    IReadOnlyList<D3D12SkyMaterialRole>? MaterialRoles = null,
    Vector3 PrimaryLightDirection = default,
    Vector3 PrimaryLightColor = default)
{
    // Derived hashes must neither participate in record equality nor survive a "with" edit.
    private static readonly ConditionalWeakTable<D3D12SkyEnvironmentDescriptor, string> SourceHashes = new();
    private static readonly ConditionalWeakTable<D3D12SkyEnvironmentDescriptor, string> FullHashes = new();

    public static D3D12SkyEnvironmentDescriptor Off { get; } = new();

    public bool IsActive => Enabled;

    public Vector3 EffectiveAmbientTint => AmbientTint ?? Vector3.One;

    internal Vector3 LinearAmbientTint
    {
        get
        {
            // An above-white channel is already a linear gain in the GI and PT contracts.
            static float Decode(float c) => c > 1f ? c : D3D12ColorSpace.DecodeSrgb(c);
            var tint = EffectiveAmbientTint;
            return new(Decode(tint.X), Decode(tint.Y), Decode(tint.Z));
        }
    }

    public void Validate(int materialCount = -1)
    {
        if (!Enabled)
            return;

        if (!Enum.IsDefined(SourceKind))
            throw new ArgumentOutOfRangeException(nameof(SourceKind));
        if (!float.IsFinite(Intensity) || Intensity is < 0f or > 16f)
            throw new ArgumentOutOfRangeException(nameof(Intensity), "Sky intensity must be finite and in [0, 16].");
        if (!float.IsFinite(RotationRadians))
            throw new ArgumentOutOfRangeException(nameof(RotationRadians), "Sky rotation must be finite.");
        if (AmbientTint is { } tint
            && (!float.IsFinite(tint.X) || !float.IsFinite(tint.Y) || !float.IsFinite(tint.Z)
                || tint.X < 0f || tint.Y < 0f || tint.Z < 0f))
            throw new ArgumentOutOfRangeException(nameof(AmbientTint), "Sky ambient tint must be finite and nonnegative.");
        if (ConstantBufferData.Length > D3D12PluginResourceLimits.MaxConstantBufferBytes)
            throw new ArgumentOutOfRangeException(nameof(ConstantBufferData),
                $"Sky constant buffer exceeds {D3D12PluginResourceLimits.MaxConstantBufferBytes} bytes.");
        if (MaterialRoles is not null)
        {
            if (materialCount >= 0 && MaterialRoles.Count != materialCount)
                throw new ArgumentException($"Sky MaterialRoles count ({MaterialRoles.Count}) must match frame material count ({materialCount}).", nameof(MaterialRoles));
            for (int i = 0; i < MaterialRoles.Count; i++)
            {
                if (!Enum.IsDefined(MaterialRoles[i]))
                    throw new ArgumentOutOfRangeException(nameof(MaterialRoles), $"Invalid sky material role at index {i}.");
            }
        }

        switch (SourceKind)
        {
            case D3D12SkyEnvironmentSourceKind.Equirectangular:
                if (EquirectangularTexture is null)
                    throw new ArgumentException("Equirectangular sky environment requires EquirectangularTexture.", nameof(EquirectangularTexture));
                EquirectangularTexture.Validate();
                break;

            case D3D12SkyEnvironmentSourceKind.Cubemap:
                if (CubemapFaces is null || CubemapFaces.Count != 6)
                    throw new ArgumentException("Cubemap sky environment requires exactly 6 faces (+X,-X,+Y,-Y,+Z,-Z).", nameof(CubemapFaces));
                int size = 0;
                D3D12PluginTexturePixelFormat format = default;
                for (int i = 0; i < 6; i++)
                {
                    var face = CubemapFaces[i] ?? throw new ArgumentException($"Cubemap face {i} cannot be null.", nameof(CubemapFaces));
                    face.Validate();
                    if (face.Width != face.Height)
                        throw new ArgumentException($"Cubemap face {i} must be square (got {face.Width}x{face.Height}).", nameof(CubemapFaces));
                    if (i == 0)
                    {
                        size = face.Width;
                        format = face.Format;
                    }
                    else if (face.Width != size || face.Format != format)
                    {
                        throw new ArgumentException($"All 6 cubemap faces must have identical dimensions ({size}x{size}) and format ({format}).", nameof(CubemapFaces));
                    }
                }
                break;

            case D3D12SkyEnvironmentSourceKind.Procedural:
                if (string.IsNullOrWhiteSpace(ProceduralHlslSource))
                    throw new ArgumentException("Procedural sky environment requires non-empty ProceduralHlslSource.", nameof(ProceduralHlslSource));
                break;
        }
    }

    internal bool IsEnvironmentMaterial(int materialIndex, OriginalFrameMaterialFlags flags)
    {
        if (MaterialRoles is not null && (uint)materialIndex < (uint)MaterialRoles.Count)
            return MaterialRoles[materialIndex] == D3D12SkyMaterialRole.Environment;
        return flags.UseSceneLighting;
    }

    internal bool IsCharacterMaterial(int materialIndex, OriginalFrameMaterialFlags flags)
    {
        if (MaterialRoles is not null && (uint)materialIndex < (uint)MaterialRoles.Count)
        {
            var role = MaterialRoles[materialIndex];
            if (role == D3D12SkyMaterialRole.Character) return true;
            if (role == D3D12SkyMaterialRole.Environment) return false;
        }
        return !flags.UseSceneLighting;
    }

    internal string ComputeSourceHash() => SourceHashes.GetValue(this, static sky => sky.HashSource());

    private string HashSource()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        FeedInt(hash, (int)SourceKind);
        if (SourceKind == D3D12SkyEnvironmentSourceKind.Equirectangular && EquirectangularTexture is { } eq)
            FeedInlineTexture(hash, eq);
        else if (SourceKind == D3D12SkyEnvironmentSourceKind.Cubemap && CubemapFaces is not null)
        {
            for (int i = 0; i < CubemapFaces.Count; i++)
                FeedInlineTexture(hash, CubemapFaces[i]);
        }
        else if (SourceKind == D3D12SkyEnvironmentSourceKind.Procedural)
        {
            FeedString(hash, ProceduralHlslSource);
            FeedBytes(hash, ConstantBufferData.Span);
            FeedVec3(hash, PrimaryLightDirection);
            FeedVec3(hash, PrimaryLightColor);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal string ComputeFullIdentityHash() =>
        Enabled ? FullHashes.GetValue(this, static sky => sky.HashIdentity()) : "off";

    private string HashIdentity()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        FeedString(hash, EnvironmentId);
        FeedString(hash, ComputeSourceHash());
        FeedFloat(hash, Intensity);
        FeedFloat(hash, RotationRadians);
        FeedVec3(hash, EffectiveAmbientTint);
        FeedInt(hash, AllowCharacterDiffuseAmbient ? 1 : 0);
        FeedInt(hash, RenderBackground ? 1 : 0);
        if (MaterialRoles is not null)
        {
            FeedInt(hash, MaterialRoles.Count);
            for (int i = 0; i < MaterialRoles.Count; i++)
                FeedInt(hash, (int)MaterialRoles[i]);
        }
        else
        {
            FeedInt(hash, -1);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void FeedInt(IncrementalHash h, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        h.AppendData(buf);
    }

    private static void FeedFloat(IncrementalHash h, float value)
        => FeedInt(h, BitConverter.SingleToInt32Bits(value));

    private static void FeedVec3(IncrementalHash h, Vector3 v)
    {
        FeedFloat(h, v.X);
        FeedFloat(h, v.Y);
        FeedFloat(h, v.Z);
    }

    private static void FeedBytes(IncrementalHash h, ReadOnlySpan<byte> data)
    {
        FeedInt(h, data.Length);
        if (!data.IsEmpty) h.AppendData(data);
    }

    private static void FeedString(IncrementalHash h, string? s)
    {
        byte[] bytes = s is null ? [] : Encoding.UTF8.GetBytes(s);
        FeedInt(h, s is null ? -1 : bytes.Length);
        if (bytes.Length > 0) h.AppendData(bytes);
    }

    private static void FeedInlineTexture(IncrementalHash h, D3D12PluginInlineTexture tex)
    {
        FeedString(h, tex.AssetKey);
        FeedInt(h, tex.Width);
        FeedInt(h, tex.Height);
        FeedInt(h, (int)tex.Format);
        FeedInt(h, (int)tex.MipRule);
        FeedBytes(h, tex.Pixels.Span);
    }
}
