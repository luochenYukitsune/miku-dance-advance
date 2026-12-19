// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json.Nodes;
using Yukiori.Formats.Gltf;

namespace Yukiori.Formats.Vrm;

/// <summary>Standard VRM 0.x and VRM 1.0 glTF extension identifiers.</summary>
public static class VrmExtensionNames
{
    public const string Vrm0 = "VRM";
    public const string Vrm1 = "VRMC_vrm";
    public const string Vrm1MaterialsMtoon = "VRMC_materials_mtoon";
    public const string Vrm1SpringBone = "VRMC_springBone";
    public const string Vrm1NodeConstraint = "VRMC_node_constraint";
}

/// <summary>Detected VRM specification family.</summary>
public enum VrmSpecVersion
{
    Unknown = 0,
    Vrm0 = 1,
    Vrm1 = 2,
}

/// <summary>Target format for pre-write semantic loss evaluation.</summary>
public enum VrmConversionTarget
{
    Pmx = 0,
    GltfStandard = 1,
    Vrm0 = 2,
    Vrm1 = 3,
}

/// <summary>Four-tier semantic fidelity classification for pre-write conversion reports.</summary>
public enum VrmConversionLossSeverity
{
    Preserved = 0,
    Approximated = 1,
    Truncated = 2,
    Lost = 3,
}

/// <summary>Single structured pre-write diagnostic describing semantic fidelity for a VRM feature.</summary>
public sealed record VrmSemanticLossItem
{
    public required string Code { get; init; }
    public required string Category { get; init; }
    public required VrmConversionLossSeverity Severity { get; init; }
    public required string Feature { get; init; }
    public required string Summary { get; init; }
    public int AffectedCount { get; init; } = 1;
}

/// <summary>Pre-write semantic loss report produced before converting or downgrading a VRM document.</summary>
public sealed record VrmPreWriteLossReport
{
    public required VrmSpecVersion SourceVersion { get; init; }
    public required VrmConversionTarget Target { get; init; }
    public IReadOnlyList<VrmSemanticLossItem> Items { get; init; } = [];

    public bool HasApproximation => Items.Any(static i => i.Severity == VrmConversionLossSeverity.Approximated);
    public bool HasTruncation => Items.Any(static i => i.Severity == VrmConversionLossSeverity.Truncated);
    public bool HasLoss => Items.Any(static i => i.Severity == VrmConversionLossSeverity.Lost);

    public VrmConversionLossSeverity MaxSeverity =>
        Items.Count == 0 ? VrmConversionLossSeverity.Preserved : Items.Max(static i => i.Severity);

    public int CountBySeverity(VrmConversionLossSeverity severity) =>
        Items.Count(i => i.Severity == severity);
}

/// <summary>Unified VRM 0.x / 1.0 metadata and rights/license attributes (shared with copyright-helper consumers).</summary>
public sealed record VrmMetaInfo
{
    public string? Title { get; init; }
    public string? Version { get; init; }
    public IReadOnlyList<string> Authors { get; init; } = [];
    public string? CopyrightInformation { get; init; }
    public string? ContactInformation { get; init; }
    public IReadOnlyList<string> References { get; init; } = [];
    public string? ThirdPartyLicenses { get; init; }
    public int? ThumbnailTextureIndex { get; init; }
    public int? ThumbnailImageIndex { get; init; }
    public string? LicenseName { get; init; }
    public string? LicenseUrl { get; init; }
    public string? OtherLicenseUrl { get; init; }
    public string? OtherPermissionUrl { get; init; }
    public string? AvatarPermission { get; init; }
    public bool? AllowExcessivelyViolentUsage { get; init; }
    public bool? AllowExcessivelySexualUsage { get; init; }
    public string? RawViolentUsageName { get; init; }
    public string? RawSexualUsageName { get; init; }
    public string? CommercialUsage { get; init; }
    public bool? AllowPoliticalOrReligiousUsage { get; init; }
    public bool? AllowAntisocialOrHateUsage { get; init; }
    public string? CreditNotation { get; init; }
    public bool? AllowRedistribution { get; init; }
    public string? Modification { get; init; }
    public int UnknownMetaFieldCount { get; init; }
    public JsonObject? RawMeta { get; init; }

    public bool HasRightsMetadata =>
        !string.IsNullOrWhiteSpace(CopyrightInformation) ||
        !string.IsNullOrWhiteSpace(ThirdPartyLicenses) ||
        !string.IsNullOrWhiteSpace(LicenseName) ||
        !string.IsNullOrWhiteSpace(LicenseUrl) ||
        !string.IsNullOrWhiteSpace(OtherLicenseUrl) ||
        !string.IsNullOrWhiteSpace(OtherPermissionUrl) ||
        !string.IsNullOrWhiteSpace(AvatarPermission) ||
        !string.IsNullOrWhiteSpace(RawViolentUsageName) ||
        !string.IsNullOrWhiteSpace(RawSexualUsageName) ||
        !string.IsNullOrWhiteSpace(CommercialUsage) ||
        !string.IsNullOrWhiteSpace(CreditNotation) ||
        !string.IsNullOrWhiteSpace(Modification) ||
        AllowExcessivelyViolentUsage.HasValue ||
        AllowExcessivelySexualUsage.HasValue ||
        AllowPoliticalOrReligiousUsage.HasValue ||
        AllowAntisocialOrHateUsage.HasValue ||
        AllowRedistribution.HasValue;
}

/// <summary>Result of lightweight, header-only GLB/glTF/VRM metadata extraction (never reads GLB BIN buffers).</summary>
public sealed record VrmHeaderMetadataResult
{
    public required GltfJsonChunkReadStatus Status { get; init; }
    public GltfContainerFormat? ContainerFormat { get; init; }
    public string? ErrorMessage { get; init; }
    public bool IsSuccess => Status == GltfJsonChunkReadStatus.Ok;

    public GltfHeaderAsset? GltfAsset { get; init; }
    public VrmSpecVersion SpecVersion { get; init; } = VrmSpecVersion.Unknown;
    public string? RawSpecVersion { get; init; }
    public bool HasExtensionsObject { get; init; }
    public bool HasVrmMetaObject { get; init; }
    public bool HasConflictingVrmExtensions { get; init; }
    public VrmMetaInfo? Meta { get; init; }
}

/// <summary>Single VRM humanoid bone mapping.</summary>
public sealed record VrmHumanBone
{
    public required string BoneName { get; init; }
    public required int NodeIndex { get; init; }
    public bool? UseDefaultValues { get; init; }
}

/// <summary>VRM humanoid bone table.</summary>
public sealed record VrmHumanoidInfo
{
    public IReadOnlyDictionary<string, VrmHumanBone> HumanBones { get; init; } =
        new Dictionary<string, VrmHumanBone>(StringComparer.Ordinal);
}

/// <summary>Morph target binding inside a VRM expression or blendShapeGroup.</summary>
public sealed record VrmMorphTargetBind
{
    public int? NodeIndex { get; init; }
    public int? MeshIndex { get; init; }
    public required int MorphTargetIndex { get; init; }
    /// <summary>Normalized weight in [0, 1] (VRM 0.x 0..100 scale is divided by 100).</summary>
    public required float NormalizedWeight { get; init; }
    /// <summary>Original authored weight before unit normalization.</summary>
    public required float RawWeight { get; init; }
}

/// <summary>Material color binding inside a VRM expression or blendShapeGroup.</summary>
public sealed record VrmMaterialColorBind
{
    public int? MaterialIndex { get; init; }
    public string? MaterialName { get; init; }
    public required string PropertyType { get; init; }
    public IReadOnlyList<float> TargetValue { get; init; } = [];
}

/// <summary>Texture UV transform binding inside a VRM 1.0 expression.</summary>
public sealed record VrmTextureTransformBind
{
    public required int MaterialIndex { get; init; }
    public IReadOnlyList<float>? Scale { get; init; }
    public IReadOnlyList<float>? Offset { get; init; }
}

/// <summary>Unified representation of a VRM 0.x blendShapeGroup or VRM 1.0 expression.</summary>
public sealed record VrmExpressionInfo
{
    public required string Name { get; init; }
    public string? PresetName { get; init; }
    public bool IsPreset { get; init; }
    public bool IsBinary { get; init; }
    public string? OverrideBlink { get; init; }
    public string? OverrideLookAt { get; init; }
    public string? OverrideMouth { get; init; }
    public IReadOnlyList<VrmMorphTargetBind> MorphTargetBinds { get; init; } = [];
    public IReadOnlyList<VrmMaterialColorBind> MaterialColorBinds { get; init; } = [];
    public IReadOnlyList<VrmTextureTransformBind> TextureTransformBinds { get; init; } = [];

    public bool HasOverrideRules =>
        (!string.IsNullOrEmpty(OverrideBlink) && !string.Equals(OverrideBlink, "none", StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrEmpty(OverrideLookAt) && !string.Equals(OverrideLookAt, "none", StringComparison.OrdinalIgnoreCase)) ||
        (!string.IsNullOrEmpty(OverrideMouth) && !string.Equals(OverrideMouth, "none", StringComparison.OrdinalIgnoreCase));
}

/// <summary>Parsed VRM MToon material semantics (from VRM 0.x materialProperties or VRM 1.0 VRMC_materials_mtoon).</summary>
public sealed record VrmMtoonMaterialInfo
{
    public required int MaterialIndex { get; init; }
    public string? MaterialName { get; init; }
    public string? ShaderName { get; init; }
    public string? SpecVersion { get; init; }
    public bool TransparentWithZWrite { get; init; }
    public int RenderQueueOffsetNumber { get; init; }
    public IReadOnlyList<float>? ShadeColorFactor { get; init; }
    public int? ShadeMultiplyTextureIndex { get; init; }
    public float? ShadingShiftFactor { get; init; }
    public float? ShadingToonyFactor { get; init; }
    public float? GiEqualizationFactor { get; init; }
    public IReadOnlyList<float>? MatcapFactor { get; init; }
    public int? MatcapTextureIndex { get; init; }
    public IReadOnlyList<float>? ParametricRimColorFactor { get; init; }
    public float? ParametricRimFresnelPowerFactor { get; init; }
    public float? ParametricRimLiftFactor { get; init; }
    public float? RimLightingMixFactor { get; init; }
    public int? RimMultiplyTextureIndex { get; init; }
    public string? OutlineWidthMode { get; init; }
    public float? OutlineWidthFactor { get; init; }
    public int? OutlineWidthMultiplyTextureIndex { get; init; }
    public IReadOnlyList<float>? OutlineColorFactor { get; init; }
    public float? OutlineLightingMixFactor { get; init; }
    public int? UvAnimationMaskTextureIndex { get; init; }
    public float? UvAnimationScrollXSpeedFactor { get; init; }
    public float? UvAnimationScrollYSpeedFactor { get; init; }
    public float? UvAnimationRotationSpeedFactor { get; init; }
    public JsonObject? RawExtension { get; init; }

    public bool HasUvAnimation =>
        UvAnimationMaskTextureIndex.HasValue ||
        (UvAnimationScrollXSpeedFactor.HasValue && MathF.Abs(UvAnimationScrollXSpeedFactor.Value) > 0f) ||
        (UvAnimationScrollYSpeedFactor.HasValue && MathF.Abs(UvAnimationScrollYSpeedFactor.Value) > 0f) ||
        (UvAnimationRotationSpeedFactor.HasValue && MathF.Abs(UvAnimationRotationSpeedFactor.Value) > 0f);
}

/// <summary>Single spring-bone collider (sphere or capsule).</summary>
public sealed record VrmSpringBoneCollider
{
    public required int NodeIndex { get; init; }
    public required string ShapeType { get; init; }
    public IReadOnlyList<float> Offset { get; init; } = [0f, 0f, 0f];
    public float Radius { get; init; }
    public IReadOnlyList<float>? Tail { get; init; }
}

/// <summary>Named group of spring-bone colliders.</summary>
public sealed record VrmSpringBoneColliderGroup
{
    public string? Name { get; init; }
    public int? NodeIndex { get; init; }
    public IReadOnlyList<int> ColliderIndices { get; init; } = [];
}

/// <summary>Single joint in a VRM spring-bone chain.</summary>
public sealed record VrmSpringBoneJoint
{
    public required int NodeIndex { get; init; }
    public float HitRadius { get; init; }
    public float Stiffness { get; init; }
    public float GravityPower { get; init; }
    public IReadOnlyList<float> GravityDir { get; init; } = [0f, -1f, 0f];
    public float DragForce { get; init; }
}

/// <summary>Spring-bone chain definition.</summary>
public sealed record VrmSpringBoneSpring
{
    public string? Name { get; init; }
    public IReadOnlyList<VrmSpringBoneJoint> Joints { get; init; } = [];
    public IReadOnlyList<int> ColliderGroupIndices { get; init; } = [];
    public int? CenterNodeIndex { get; init; }
}

/// <summary>Unified VRM 0.x secondaryAnimation / VRM 1.0 VRMC_springBone model.</summary>
public sealed record VrmSpringBoneInfo
{
    public string? SpecVersion { get; init; }
    public IReadOnlyList<VrmSpringBoneCollider> Colliders { get; init; } = [];
    public IReadOnlyList<VrmSpringBoneColliderGroup> ColliderGroups { get; init; } = [];
    public IReadOnlyList<VrmSpringBoneSpring> Springs { get; init; } = [];
}

/// <summary>VRM first-person visibility settings summary.</summary>
public sealed record VrmFirstPersonInfo
{
    public int? FirstPersonBoneNodeIndex { get; init; }
    public int MeshAnnotationCount { get; init; }
}

/// <summary>VRM look-at eye/bone tracking summary.</summary>
public sealed record VrmLookAtInfo
{
    public string? Type { get; init; }
    public IReadOnlyList<float>? OffsetFromHeadBone { get; init; }
    public bool HasRangeMapCurves { get; init; }
}

/// <summary>Parsed VRM 1.0 VRMC_node_constraint attached to a glTF node.</summary>
public sealed record VrmNodeConstraintInfo
{
    public required int NodeIndex { get; init; }
    public required string SpecVersion { get; init; }
    public required string ConstraintType { get; init; }
    public required int SourceNodeIndex { get; init; }
    public float Weight { get; init; } = 1f;
    public string? Axis { get; init; }
    public JsonObject? RawExtension { get; init; }
}

/// <summary>Complete parsed semantic view of a VRM 0.x or VRM 1.0 document.</summary>
public sealed record VrmDocumentMetadata
{
    public required VrmSpecVersion SpecVersion { get; init; }
    public string? RawSpecVersion { get; init; }
    public string? ExporterVersion { get; init; }
    public required VrmMetaInfo Meta { get; init; }
    public VrmHumanoidInfo? Humanoid { get; init; }
    public IReadOnlyList<VrmExpressionInfo> Expressions { get; init; } = [];
    public IReadOnlyList<VrmMtoonMaterialInfo> MtoonMaterials { get; init; } = [];
    public VrmSpringBoneInfo? SpringBone { get; init; }
    public IReadOnlyList<VrmNodeConstraintInfo> NodeConstraints { get; init; } = [];
    public VrmFirstPersonInfo? FirstPerson { get; init; }
    public VrmLookAtInfo? LookAt { get; init; }
    public IReadOnlyList<string> UnknownExtensions { get; init; } = [];
}
