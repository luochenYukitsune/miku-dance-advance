// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using System.Text.Json.Nodes;
using Yukiori.Formats.Gltf;

namespace Yukiori.Formats.Vrm;

/// <summary>Semantic reader and pre-write loss classifier for VRM 0.x and VRM 1.0 extensions.</summary>
public static class VrmMetadataReader
{
    private static readonly HashSet<string> KnownVrm0CoreExtensions = new(StringComparer.Ordinal)
    {
        VrmExtensionNames.Vrm0,
    };

    private static readonly HashSet<string> KnownVrm1CoreExtensions = new(StringComparer.Ordinal)
    {
        VrmExtensionNames.Vrm1,
        VrmExtensionNames.Vrm1MaterialsMtoon,
        VrmExtensionNames.Vrm1SpringBone,
        VrmExtensionNames.Vrm1NodeConstraint,
    };

    private static readonly HashSet<string> KnownVrm0MetaFields = new(StringComparer.Ordinal)
    {
        "title",
        "version",
        "author",
        "contactInformation",
        "reference",
        "texture",
        "allowedUserName",
        "violentUssageName",
        "violentUsageName",
        "sexualUssageName",
        "sexualUsageName",
        "commercialUssageName",
        "commercialUsageName",
        "otherPermissionUrl",
        "licenseName",
        "otherLicenseUrl",
    };

    private static readonly HashSet<string> KnownVrm1MetaFields = new(StringComparer.Ordinal)
    {
        "name",
        "version",
        "authors",
        "copyrightInformation",
        "contactInformation",
        "references",
        "thirdPartyLicenses",
        "thumbnailImage",
        "licenseUrl",
        "avatarPermission",
        "allowExcessivelyViolentUsage",
        "allowExcessivelySexualUsage",
        "commercialUsage",
        "allowPoliticalOrReligiousUsage",
        "allowAntisocialOrHateUsage",
        "creditNotation",
        "allowRedistribution",
        "modification",
        "otherLicenseUrl",
    };

    /// <summary>Attempts to parse VRM 0.x or VRM 1.0 metadata from a loaded glTF document.</summary>
    public static bool TryRead(GltfDocument document, out VrmDocumentMetadata? metadata)
    {
        ArgumentNullException.ThrowIfNull(document);
        bool hasVrm0 = document.Extensions.ContainsKey(VrmExtensionNames.Vrm0);
        bool hasVrm1 = document.Extensions.ContainsKey(VrmExtensionNames.Vrm1);

        if (!hasVrm0 && !hasVrm1)
        {
            metadata = null;
            return false;
        }

        metadata = Read(document);
        return true;
    }

    /// <summary>Parses VRM 0.x or VRM 1.0 metadata from <paramref name="document"/>; throws <see cref="InvalidDataException"/> if absent or malformed.</summary>
    public static VrmDocumentMetadata Read(GltfDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        bool hasVrm0 = document.Extensions.TryGetValue(VrmExtensionNames.Vrm0, out JsonNode? vrm0Node);
        bool hasVrm1 = document.Extensions.TryGetValue(VrmExtensionNames.Vrm1, out JsonNode? vrm1Node);

        if (hasVrm0 && hasVrm1)
            throw new InvalidDataException("glTF document cannot declare both VRM (0.x) and VRMC_vrm (1.0) root extensions.");
        if (!hasVrm0 && !hasVrm1)
            throw new InvalidDataException("glTF document does not contain a VRM 0.x or VRM 1.0 root extension.");

        IReadOnlyList<string> unknownExtensions = CollectUnknownExtensions(
            document,
            hasVrm0 ? KnownVrm0CoreExtensions : KnownVrm1CoreExtensions);

        if (hasVrm0)
        {
            if (vrm0Node is not JsonObject vrm0Obj)
                throw new InvalidDataException("VRM root extension must be a JSON object.");
            return ParseVrm0(document, vrm0Obj, unknownExtensions);
        }

        if (vrm1Node is not JsonObject vrm1Obj)
            throw new InvalidDataException("VRMC_vrm root extension must be a JSON object.");
        return ParseVrm1(document, vrm1Obj, unknownExtensions);
    }

    /// <summary>Reads a glTF/GLB stream and parses its VRM metadata.</summary>
    public static VrmDocumentMetadata Read(Stream stream, GltfReadOptions? options = null)
    {
        GltfDocument doc = GltfReader.Read(stream, options);
        return Read(doc);
    }

    /// <summary>
    /// Extracts lightweight glTF <c>asset</c> and VRM 0.x / 1.0 <c>meta</c> attributes from a GLB or glTF JSON stream
    /// without reading trailing GLB binary buffers or parsing full mesh geometry.
    /// </summary>
    public static VrmHeaderMetadataResult TryReadHeaderMetadata(
        Stream stream,
        int maxJsonBytes = 4 * 1024 * 1024,
        int maxJsonDepth = 64)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
            throw new ArgumentException("Stream must be readable.", nameof(stream));
        if (maxJsonBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxJsonBytes), "maxJsonBytes must be positive.");
        if (maxJsonDepth <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxJsonDepth), "maxJsonDepth must be positive.");

        GltfJsonChunkReadResult chunk = GltfReader.TryReadJsonChunk(stream, maxJsonBytes);
        if (!chunk.IsSuccess)
        {
            return new VrmHeaderMetadataResult
            {
                Status = chunk.Status,
                ContainerFormat = chunk.ContainerFormat,
                ErrorMessage = chunk.ErrorMessage,
            };
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(
                chunk.JsonBytes,
                new JsonDocumentOptions
                {
                    MaxDepth = maxJsonDepth,
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                });
        }
        catch (JsonException)
        {
            return new VrmHeaderMetadataResult
            {
                Status = GltfJsonChunkReadStatus.MalformedJson,
                ContainerFormat = chunk.ContainerFormat,
                ErrorMessage = "VRM/glTF JSON payload is malformed or exceeds nesting depth limits.",
            };
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new VrmHeaderMetadataResult
                {
                    Status = GltfJsonChunkReadStatus.MalformedJson,
                    ContainerFormat = chunk.ContainerFormat,
                    ErrorMessage = "Expected a JSON object at the root of the VRM/glTF document.",
                };
            }

            GltfHeaderAsset? gltfAsset = null;
            if (TryGetJsonObjectProperty(document.RootElement, "asset", out JsonElement assetElement))
            {
                gltfAsset = new GltfHeaderAsset(
                    Version: TryGetJsonStringProperty(assetElement, "version"),
                    MinVersion: TryGetJsonStringProperty(assetElement, "minVersion"),
                    Generator: TryGetJsonStringProperty(assetElement, "generator"),
                    Copyright: TryGetJsonStringProperty(assetElement, "copyright"));
            }

            bool hasExtensions = TryGetJsonObjectProperty(document.RootElement, "extensions", out JsonElement extensions);
            if (!hasExtensions)
            {
                return new VrmHeaderMetadataResult
                {
                    Status = GltfJsonChunkReadStatus.Ok,
                    ContainerFormat = chunk.ContainerFormat,
                    GltfAsset = gltfAsset,
                    SpecVersion = VrmSpecVersion.Unknown,
                    HasExtensionsObject = false,
                };
            }

            bool hasVrm1 = TryGetJsonObjectProperty(extensions, VrmExtensionNames.Vrm1, out JsonElement vrm1Element);
            bool hasVrm0 = TryGetJsonObjectProperty(extensions, VrmExtensionNames.Vrm0, out JsonElement vrm0Element);
            bool hasConflict = hasVrm1 && hasVrm0;

            if (hasVrm1)
            {
                string? rawSpec = TryGetJsonStringProperty(vrm1Element, "specVersion");
                bool hasMeta = TryGetJsonObjectProperty(vrm1Element, "meta", out JsonElement metaElement);
                VrmMetaInfo meta = hasMeta
                    ? ParseVrm1MetaLenient(metaElement, maxJsonDepth)
                    : new VrmMetaInfo();

                return new VrmHeaderMetadataResult
                {
                    Status = GltfJsonChunkReadStatus.Ok,
                    ContainerFormat = chunk.ContainerFormat,
                    GltfAsset = gltfAsset,
                    SpecVersion = VrmSpecVersion.Vrm1,
                    RawSpecVersion = rawSpec,
                    HasExtensionsObject = true,
                    HasVrmMetaObject = hasMeta,
                    HasConflictingVrmExtensions = hasConflict,
                    Meta = meta,
                };
            }

            if (hasVrm0)
            {
                string? rawSpec = TryGetJsonStringProperty(vrm0Element, "specVersion");
                bool hasMeta = TryGetJsonObjectProperty(vrm0Element, "meta", out JsonElement metaElement);
                VrmMetaInfo meta = hasMeta
                    ? ParseVrm0MetaLenient(metaElement, maxJsonDepth)
                    : new VrmMetaInfo();

                return new VrmHeaderMetadataResult
                {
                    Status = GltfJsonChunkReadStatus.Ok,
                    ContainerFormat = chunk.ContainerFormat,
                    GltfAsset = gltfAsset,
                    SpecVersion = VrmSpecVersion.Vrm0,
                    RawSpecVersion = rawSpec,
                    HasExtensionsObject = true,
                    HasVrmMetaObject = hasMeta,
                    HasConflictingVrmExtensions = hasConflict,
                    Meta = meta,
                };
            }

            return new VrmHeaderMetadataResult
            {
                Status = GltfJsonChunkReadStatus.Ok,
                ContainerFormat = chunk.ContainerFormat,
                GltfAsset = gltfAsset,
                SpecVersion = VrmSpecVersion.Unknown,
                HasExtensionsObject = true,
            };
        }
    }

    /// <summary>
    /// Extracts lightweight glTF <c>asset</c> and VRM 0.x / 1.0 <c>meta</c> attributes from an in-memory
    /// GLB or glTF JSON buffer without parsing trailing GLB binary buffers.
    /// </summary>
    public static VrmHeaderMetadataResult TryReadHeaderMetadata(
        ReadOnlyMemory<byte> data,
        int maxJsonBytes = 4 * 1024 * 1024,
        int maxJsonDepth = 64)
    {
        if (maxJsonBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxJsonBytes), "maxJsonBytes must be positive.");
        if (maxJsonDepth <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxJsonDepth), "maxJsonDepth must be positive.");

        using var memory = new MemoryStream(data.ToArray(), writable: false);
        return TryReadHeaderMetadata(memory, maxJsonBytes, maxJsonDepth);
    }

    /// <summary>Evaluates semantic fidelity and potential data loss before writing or converting a VRM asset.</summary>
    public static VrmPreWriteLossReport EvaluatePreWriteLoss(
        GltfDocument document,
        VrmDocumentMetadata metadata,
        VrmConversionTarget target = VrmConversionTarget.Pmx)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(metadata);

        List<VrmSemanticLossItem> items = [];

        EvaluateMetaLoss(metadata, target, items);
        EvaluateHumanoidLoss(metadata, target, items);
        EvaluateExpressionLoss(metadata, target, items);
        EvaluateMtoonLoss(metadata, target, items);
        EvaluateSpringBoneLoss(metadata, target, items);
        EvaluateNodeConstraintLoss(metadata, target, items);
        EvaluateFirstPersonAndLookAtLoss(metadata, target, items);
        EvaluateUnknownExtensionLoss(metadata, target, items);

        return new VrmPreWriteLossReport
        {
            SourceVersion = metadata.SpecVersion,
            Target = target,
            Items = items,
        };
    }

    private static VrmDocumentMetadata ParseVrm0(GltfDocument doc, JsonObject vrmObj, IReadOnlyList<string> unknownExtensions)
    {
        string? specVersion = GetOptionalString(vrmObj, "specVersion", "VRM");
        string? exporterVersion = GetOptionalString(vrmObj, "exporterVersion", "VRM");

        VrmMetaInfo meta = ParseVrm0Meta(doc, GetOptionalObject(vrmObj, "meta", "VRM"));
        VrmHumanoidInfo? humanoid = GetOptionalObject(vrmObj, "humanoid", "VRM") is { } humObj
            ? ParseVrm0Humanoid(doc, humObj)
            : null;
        IReadOnlyList<VrmExpressionInfo> expressions = GetOptionalObject(vrmObj, "blendShapeMaster", "VRM") is { } bsObj
            ? ParseVrm0Expressions(doc, bsObj)
            : [];
        IReadOnlyList<VrmMtoonMaterialInfo> mtoon = ParseVrm0Materials(doc, vrmObj);
        VrmSpringBoneInfo? springBone = GetOptionalObject(vrmObj, "secondaryAnimation", "VRM") is { } secObj
            ? ParseVrm0SpringBone(doc, secObj)
            : null;

        VrmFirstPersonInfo? firstPerson = null;
        VrmLookAtInfo? lookAt = null;
        if (GetOptionalObject(vrmObj, "firstPerson", "VRM") is { } fpObj)
        {
            int? fpBone = GetOptionalInt(fpObj, "firstPersonBone", "VRM.firstPerson");
            if (fpBone is int boneIdx)
            {
                if (boneIdx == -1)
                    fpBone = null;
                else
                    ValidateNodeIndex(doc, boneIdx, "VRM.firstPerson.firstPersonBone");
            }

            int meshAnnotCount = 0;
            if (fpObj.TryGetPropertyValue("meshAnnotations", out JsonNode? annNode) && annNode is not null)
            {
                if (annNode is not JsonArray annArr)
                    throw new InvalidDataException("VRM.firstPerson.meshAnnotations must be an array.");
                for (int a = 0; a < annArr.Count; a++)
                {
                    string annPath = $"VRM.firstPerson.meshAnnotations[{a}]";
                    if (annArr[a] is not JsonObject annObj)
                        throw new InvalidDataException($"{annPath} must be an object.");
                    int meshIdx = GetRequiredInt(annObj, "mesh", annPath);
                    if ((uint)meshIdx >= (uint)doc.Meshes.Count)
                        throw new InvalidDataException($"{annPath}.mesh index {meshIdx} is out of range [0, {doc.Meshes.Count}).");
                    _ = GetOptionalString(annObj, "firstPersonFlag", annPath);
                }
                meshAnnotCount = annArr.Count;
            }

            firstPerson = new VrmFirstPersonInfo
            {
                FirstPersonBoneNodeIndex = fpBone,
                MeshAnnotationCount = meshAnnotCount,
            };

            string? lookAtType = GetOptionalString(fpObj, "lookAtTypeName", "VRM.firstPerson");
            bool hasHorizontalInner = GetOptionalObject(fpObj, "lookAtHorizontalInner", "VRM.firstPerson") is not null;
            bool hasHorizontalOuter = GetOptionalObject(fpObj, "lookAtHorizontalOuter", "VRM.firstPerson") is not null;
            bool hasVerticalDown = GetOptionalObject(fpObj, "lookAtVerticalDown", "VRM.firstPerson") is not null;
            bool hasVerticalUp = GetOptionalObject(fpObj, "lookAtVerticalUp", "VRM.firstPerson") is not null;
            bool hasCurves = hasHorizontalInner || hasHorizontalOuter || hasVerticalDown || hasVerticalUp;
            if (lookAtType is not null || hasCurves)
            {
                lookAt = new VrmLookAtInfo
                {
                    Type = lookAtType,
                    OffsetFromHeadBone = ParseOptionalVector3Object(fpObj, "firstPersonBoneOffset", "VRM.firstPerson"),
                    HasRangeMapCurves = hasCurves,
                };
            }
        }

        return new VrmDocumentMetadata
        {
            SpecVersion = VrmSpecVersion.Vrm0,
            RawSpecVersion = specVersion,
            ExporterVersion = exporterVersion,
            Meta = meta,
            Humanoid = humanoid,
            Expressions = expressions,
            MtoonMaterials = mtoon,
            SpringBone = springBone,
            FirstPerson = firstPerson,
            LookAt = lookAt,
            UnknownExtensions = unknownExtensions,
        };
    }

    private static VrmMetaInfo ParseVrm0Meta(GltfDocument doc, JsonObject? metaObj)
    {
        if (metaObj is null)
            return new VrmMetaInfo();

        string? author = GetOptionalString(metaObj, "author", "VRM.meta");
        string? reference = GetOptionalString(metaObj, "reference", "VRM.meta");
        int? thumbTex = GetOptionalInt(metaObj, "texture", "VRM.meta");
        if (thumbTex is int texIdx)
        {
            if (texIdx == -1)
                thumbTex = null;
            else
                ValidateTextureIndex(doc, texIdx, "VRM.meta.texture");
        }

        string? violentPrimary = GetOptionalString(metaObj, "violentUssageName", "VRM.meta");
        string? violentFallback = GetOptionalString(metaObj, "violentUsageName", "VRM.meta");
        string? violent = !string.IsNullOrWhiteSpace(violentPrimary) ? violentPrimary : violentFallback;

        string? sexualPrimary = GetOptionalString(metaObj, "sexualUssageName", "VRM.meta");
        string? sexualFallback = GetOptionalString(metaObj, "sexualUsageName", "VRM.meta");
        string? sexual = !string.IsNullOrWhiteSpace(sexualPrimary) ? sexualPrimary : sexualFallback;

        string? commercialPrimary = GetOptionalString(metaObj, "commercialUssageName", "VRM.meta");
        string? commercialFallback = GetOptionalString(metaObj, "commercialUsageName", "VRM.meta");
        string? commercial = !string.IsNullOrWhiteSpace(commercialPrimary) ? commercialPrimary : commercialFallback;

        string? otherLicenseUrl = GetOptionalString(metaObj, "otherLicenseUrl", "VRM.meta");
        string? otherPermissionUrl = GetOptionalString(metaObj, "otherPermissionUrl", "VRM.meta");

        return new VrmMetaInfo
        {
            Title = GetOptionalString(metaObj, "title", "VRM.meta"),
            Version = GetOptionalString(metaObj, "version", "VRM.meta"),
            Authors = string.IsNullOrEmpty(author) ? [] : [author],
            ContactInformation = GetOptionalString(metaObj, "contactInformation", "VRM.meta"),
            References = string.IsNullOrEmpty(reference) ? [] : [reference],
            ThumbnailTextureIndex = thumbTex,
            LicenseName = GetOptionalString(metaObj, "licenseName", "VRM.meta"),
            OtherLicenseUrl = string.IsNullOrWhiteSpace(otherLicenseUrl) ? null : otherLicenseUrl,
            OtherPermissionUrl = string.IsNullOrWhiteSpace(otherPermissionUrl) ? null : otherPermissionUrl,
            AvatarPermission = GetOptionalString(metaObj, "allowedUserName", "VRM.meta"),
            AllowExcessivelyViolentUsage = ParseVrm0AllowFlag(violent),
            AllowExcessivelySexualUsage = ParseVrm0AllowFlag(sexual),
            RawViolentUsageName = violent,
            RawSexualUsageName = sexual,
            CommercialUsage = commercial,
            UnknownMetaFieldCount = CountUnknownMetaFields(metaObj, KnownVrm0MetaFields),
            RawMeta = metaObj.DeepClone().AsObject(),
        };
    }

    private static VrmMetaInfo ParseVrm0MetaLenient(JsonElement metaElement, int maxJsonDepth)
    {
        string? title = null;
        string? version = null;
        string? author = null;
        string? contactInformation = null;
        string? reference = null;
        int? textureIndex = null;
        string? allowedUserName = null;
        string? violentPrimary = null;
        string? violentFallback = null;
        string? sexualPrimary = null;
        string? sexualFallback = null;
        string? commercialPrimary = null;
        string? commercialFallback = null;
        string? otherPermissionUrl = null;
        string? licenseName = null;
        string? otherLicenseUrl = null;
        int unknownCount = 0;

        foreach (JsonProperty prop in metaElement.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "title": title = AsLenientString(prop.Value); break;
                case "version": version = AsLenientString(prop.Value); break;
                case "author": author = AsLenientString(prop.Value); break;
                case "contactInformation": contactInformation = AsLenientString(prop.Value); break;
                case "reference": reference = AsLenientString(prop.Value); break;
                case "texture":
                    int? rawTex = AsLenientInt(prop.Value);
                    textureIndex = rawTex is >= 0 ? rawTex : null;
                    break;
                case "allowedUserName": allowedUserName = AsLenientString(prop.Value); break;
                case "violentUssageName": violentPrimary = AsLenientString(prop.Value); break;
                case "violentUsageName": violentFallback = AsLenientString(prop.Value); break;
                case "sexualUssageName": sexualPrimary = AsLenientString(prop.Value); break;
                case "sexualUsageName": sexualFallback = AsLenientString(prop.Value); break;
                case "commercialUssageName": commercialPrimary = AsLenientString(prop.Value); break;
                case "commercialUsageName": commercialFallback = AsLenientString(prop.Value); break;
                case "otherPermissionUrl": otherPermissionUrl = AsLenientString(prop.Value); break;
                case "licenseName": licenseName = AsLenientString(prop.Value); break;
                case "otherLicenseUrl": otherLicenseUrl = AsLenientString(prop.Value); break;
                default: unknownCount++; break;
            }
        }

        string? violent = !string.IsNullOrWhiteSpace(violentPrimary) ? violentPrimary : violentFallback;
        string? sexual = !string.IsNullOrWhiteSpace(sexualPrimary) ? sexualPrimary : sexualFallback;
        string? commercial = !string.IsNullOrWhiteSpace(commercialPrimary) ? commercialPrimary : commercialFallback;

        return new VrmMetaInfo
        {
            Title = title,
            Version = version,
            Authors = string.IsNullOrWhiteSpace(author) ? [] : [author],
            ContactInformation = contactInformation,
            References = string.IsNullOrWhiteSpace(reference) ? [] : [reference],
            ThumbnailTextureIndex = textureIndex,
            LicenseName = licenseName,
            OtherLicenseUrl = string.IsNullOrWhiteSpace(otherLicenseUrl) ? null : otherLicenseUrl,
            OtherPermissionUrl = string.IsNullOrWhiteSpace(otherPermissionUrl) ? null : otherPermissionUrl,
            AvatarPermission = allowedUserName,
            AllowExcessivelyViolentUsage = ParseVrm0AllowFlag(violent),
            AllowExcessivelySexualUsage = ParseVrm0AllowFlag(sexual),
            RawViolentUsageName = violent,
            RawSexualUsageName = sexual,
            CommercialUsage = commercial,
            UnknownMetaFieldCount = unknownCount,
            RawMeta = ParseRawMetaObject(metaElement, maxJsonDepth),
        };
    }

    private static VrmMetaInfo ParseVrm1MetaLenient(JsonElement metaElement, int maxJsonDepth)
    {
        string? name = null;
        string? version = null;
        IReadOnlyList<string> authors = [];
        string? copyrightInformation = null;
        string? contactInformation = null;
        IReadOnlyList<string> references = [];
        string? thirdPartyLicenses = null;
        int? thumbnailImage = null;
        string? licenseUrl = null;
        string? avatarPermission = null;
        bool? allowExcessivelyViolentUsage = null;
        bool? allowExcessivelySexualUsage = null;
        string? commercialUsage = null;
        bool? allowPoliticalOrReligiousUsage = null;
        bool? allowAntisocialOrHateUsage = null;
        string? creditNotation = null;
        bool? allowRedistribution = null;
        string? modification = null;
        string? otherLicenseUrl = null;
        int unknownCount = 0;

        foreach (JsonProperty prop in metaElement.EnumerateObject())
        {
            switch (prop.Name)
            {
                case "name": name = AsLenientString(prop.Value); break;
                case "version": version = AsLenientString(prop.Value); break;
                case "authors": authors = AsLenientStringArray(prop.Value); break;
                case "copyrightInformation": copyrightInformation = AsLenientString(prop.Value); break;
                case "contactInformation": contactInformation = AsLenientString(prop.Value); break;
                case "references": references = AsLenientStringArray(prop.Value); break;
                case "thirdPartyLicenses": thirdPartyLicenses = AsLenientString(prop.Value); break;
                case "thumbnailImage":
                    int? rawImg = AsLenientInt(prop.Value);
                    thumbnailImage = rawImg is >= 0 ? rawImg : null;
                    break;
                case "licenseUrl": licenseUrl = AsLenientString(prop.Value); break;
                case "avatarPermission": avatarPermission = AsLenientString(prop.Value); break;
                case "allowExcessivelyViolentUsage": allowExcessivelyViolentUsage = AsLenientBool(prop.Value); break;
                case "allowExcessivelySexualUsage": allowExcessivelySexualUsage = AsLenientBool(prop.Value); break;
                case "commercialUsage": commercialUsage = AsLenientString(prop.Value); break;
                case "allowPoliticalOrReligiousUsage": allowPoliticalOrReligiousUsage = AsLenientBool(prop.Value); break;
                case "allowAntisocialOrHateUsage": allowAntisocialOrHateUsage = AsLenientBool(prop.Value); break;
                case "creditNotation": creditNotation = AsLenientString(prop.Value); break;
                case "allowRedistribution": allowRedistribution = AsLenientBool(prop.Value); break;
                case "modification": modification = AsLenientString(prop.Value); break;
                case "otherLicenseUrl": otherLicenseUrl = AsLenientString(prop.Value); break;
                default: unknownCount++; break;
            }
        }

        return new VrmMetaInfo
        {
            Title = name,
            Version = version,
            Authors = authors,
            CopyrightInformation = copyrightInformation,
            ContactInformation = contactInformation,
            References = references,
            ThirdPartyLicenses = thirdPartyLicenses,
            ThumbnailImageIndex = thumbnailImage,
            LicenseUrl = licenseUrl,
            OtherLicenseUrl = otherLicenseUrl,
            AvatarPermission = avatarPermission,
            AllowExcessivelyViolentUsage = allowExcessivelyViolentUsage,
            AllowExcessivelySexualUsage = allowExcessivelySexualUsage,
            CommercialUsage = commercialUsage,
            AllowPoliticalOrReligiousUsage = allowPoliticalOrReligiousUsage,
            AllowAntisocialOrHateUsage = allowAntisocialOrHateUsage,
            CreditNotation = creditNotation,
            AllowRedistribution = allowRedistribution,
            Modification = modification,
            UnknownMetaFieldCount = unknownCount,
            RawMeta = ParseRawMetaObject(metaElement, maxJsonDepth),
        };
    }

    private static JsonObject? ParseRawMetaObject(JsonElement metaElement, int maxJsonDepth)
        => JsonNode.Parse(
            metaElement.GetRawText(),
            documentOptions: new JsonDocumentOptions
            {
                MaxDepth = maxJsonDepth,
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
            }) as JsonObject;

    private static int CountUnknownMetaFields(JsonObject metaObj, HashSet<string> knownFields)
    {
        int count = 0;
        foreach ((string key, _) in metaObj)
        {
            if (!knownFields.Contains(key))
                count++;
        }
        return count;
    }

    private static bool TryGetJsonObjectProperty(JsonElement obj, string propertyName, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propertyName, out JsonElement prop) && prop.ValueKind == JsonValueKind.Object)
        {
            value = prop;
            return true;
        }
        value = default;
        return false;
    }

    private static string? TryGetJsonStringProperty(JsonElement obj, string propertyName)
        => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propertyName, out JsonElement prop)
            ? AsLenientString(prop)
            : null;

    private static string? AsLenientString(JsonElement element)
        => element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static bool? AsLenientBool(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static int? AsLenientInt(JsonElement element)
        => element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out int value) ? value : null;

    private static IReadOnlyList<string> AsLenientStringArray(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array)
            return [];

        List<string> list = [];
        foreach (JsonElement item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    list.Add(s);
            }
        }
        return list;
    }

    private static bool? ParseVrm0AllowFlag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (string.Equals(value, "Allow", StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(value, "Disallow", StringComparison.OrdinalIgnoreCase))
            return false;
        return null;
    }

    private static VrmHumanoidInfo ParseVrm0Humanoid(GltfDocument doc, JsonObject humObj)
    {
        Dictionary<string, VrmHumanBone> bones = new(StringComparer.Ordinal);
        if (humObj.TryGetPropertyValue("humanBones", out JsonNode? node) && node is not null)
        {
            if (node is not JsonArray arr)
                throw new InvalidDataException("VRM.humanoid.humanBones must be an array.");

            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject boneObj)
                    throw new InvalidDataException($"VRM.humanoid.humanBones[{i}] must be an object.");

                string boneName = GetRequiredNonEmptyString(boneObj, "bone", $"VRM.humanoid.humanBones[{i}]");
                int nodeIndex = GetRequiredInt(boneObj, "node", $"VRM.humanoid.humanBones[{i}]");
                if (nodeIndex == -1)
                    continue;

                ValidateNodeIndex(doc, nodeIndex, $"VRM.humanoid.humanBones[{i}].node");
                if (!bones.TryAdd(boneName, new VrmHumanBone
                {
                    BoneName = boneName,
                    NodeIndex = nodeIndex,
                    UseDefaultValues = GetOptionalBool(boneObj, "useDefaultValues", $"VRM.humanoid.humanBones[{i}]"),
                }))
                {
                    throw new InvalidDataException($"Duplicate VRM 0.x humanoid bone '{boneName}'.");
                }
            }
        }

        return new VrmHumanoidInfo { HumanBones = bones };
    }

    private static IReadOnlyList<VrmExpressionInfo> ParseVrm0Expressions(GltfDocument doc, JsonObject bsObj)
    {
        if (!bsObj.TryGetPropertyValue("blendShapeGroups", out JsonNode? node) || node is null)
            return [];
        if (node is not JsonArray arr)
            throw new InvalidDataException("VRM.blendShapeMaster.blendShapeGroups must be an array.");

        List<VrmExpressionInfo> expressions = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            string path = $"VRM.blendShapeMaster.blendShapeGroups[{i}]";
            if (arr[i] is not JsonObject groupObj)
                throw new InvalidDataException($"{path} must be an object.");

            string name = GetOptionalString(groupObj, "name", path) ?? $"group_{i}";
            string? presetName = GetOptionalString(groupObj, "presetName", path);
            bool isPreset = !string.IsNullOrWhiteSpace(presetName) &&
                !string.Equals(presetName, "unknown", StringComparison.OrdinalIgnoreCase);

            List<VrmMorphTargetBind> morphBinds = [];
            if (groupObj.TryGetPropertyValue("binds", out JsonNode? bindsNode) && bindsNode is not null)
            {
                if (bindsNode is not JsonArray bindsArr)
                    throw new InvalidDataException($"{path}.binds must be an array.");
                for (int b = 0; b < bindsArr.Count; b++)
                {
                    if (bindsArr[b] is not JsonObject bindObj)
                        throw new InvalidDataException($"{path}.binds[{b}] must be an object.");

                    int meshIdx = GetRequiredInt(bindObj, "mesh", $"{path}.binds[{b}]");
                    int targetIdx = GetRequiredInt(bindObj, "index", $"{path}.binds[{b}]");
                    ValidateMorphTargetIndex(doc, meshIdx, targetIdx, $"{path}.binds[{b}]");

                    float rawWeight = GetOptionalFloat(bindObj, "weight", $"{path}.binds[{b}]") ?? 0f;
                    morphBinds.Add(new VrmMorphTargetBind
                    {
                        MeshIndex = meshIdx,
                        MorphTargetIndex = targetIdx,
                        RawWeight = rawWeight,
                        NormalizedWeight = rawWeight / 100.0f,
                    });
                }
            }

            List<VrmMaterialColorBind> matBinds = [];
            if (groupObj.TryGetPropertyValue("materialValues", out JsonNode? matNode) && matNode is not null)
            {
                if (matNode is not JsonArray matArr)
                    throw new InvalidDataException($"{path}.materialValues must be an array.");
                for (int m = 0; m < matArr.Count; m++)
                {
                    if (matArr[m] is not JsonObject mvObj)
                        throw new InvalidDataException($"{path}.materialValues[{m}] must be an object.");

                    matBinds.Add(new VrmMaterialColorBind
                    {
                        MaterialName = GetOptionalString(mvObj, "materialName", $"{path}.materialValues[{m}]"),
                        PropertyType = GetOptionalString(mvObj, "propertyName", $"{path}.materialValues[{m}]") ?? string.Empty,
                        TargetValue = ParseOptionalFloatArray(mvObj, "targetValue", $"{path}.materialValues[{m}]") ?? [],
                    });
                }
            }

            expressions.Add(new VrmExpressionInfo
            {
                Name = name,
                PresetName = presetName,
                IsPreset = isPreset,
                IsBinary = GetOptionalBool(groupObj, "isBinary", path) ?? false,
                MorphTargetBinds = morphBinds,
                MaterialColorBinds = matBinds,
            });
        }

        return expressions;
    }

    private static IReadOnlyList<VrmMtoonMaterialInfo> ParseVrm0Materials(GltfDocument doc, JsonObject vrmObj)
    {
        if (!vrmObj.TryGetPropertyValue("materialProperties", out JsonNode? node) || node is null)
            return [];
        if (node is not JsonArray arr)
            throw new InvalidDataException("VRM.materialProperties must be an array.");

        List<VrmMtoonMaterialInfo> results = [];
        Dictionary<string, int>? materialNameToIndex = null;
        for (int i = 0; i < arr.Count; i++)
        {
            string path = $"VRM.materialProperties[{i}]";
            if (arr[i] is not JsonObject matObj)
                throw new InvalidDataException($"{path} must be an object.");

            string? name = GetOptionalString(matObj, "name", path);
            string? shader = GetOptionalString(matObj, "shader", path);
            if (shader is null || !shader.Contains("MToon", StringComparison.OrdinalIgnoreCase))
                continue;

            int matIndex = i < doc.Materials.Count ? i : -1;
            if (matIndex < 0 && name is not null)
            {
                if (materialNameToIndex is null)
                {
                    materialNameToIndex = new Dictionary<string, int>(doc.Materials.Count, StringComparer.Ordinal);
                    for (int m = 0; m < doc.Materials.Count; m++)
                    {
                        if (doc.Materials[m].Name is string matName)
                            materialNameToIndex.TryAdd(matName, m);
                    }
                }

                if (materialNameToIndex.TryGetValue(name, out int mappedIndex))
                    matIndex = mappedIndex;
            }

            if (matIndex < 0)
                throw new InvalidDataException($"{path} index {i} is out of range [0, {doc.Materials.Count}) and material name '{name ?? "<unnamed>"}' could not be mapped to any glTF material.");

            JsonObject? floats = GetOptionalObject(matObj, "floatProperties", path);
            JsonObject? vectors = GetOptionalObject(matObj, "vectorProperties", path);
            JsonObject? textures = GetOptionalObject(matObj, "textureProperties", path);

            string? outlineMode = null;
            if (floats is not null && GetOptionalFloat(floats, "_OutlineWidthMode", $"{path}.floatProperties") is float modeVal)
            {
                float rounded = MathF.Round(modeVal);
                outlineMode = rounded switch
                {
                    0f => "none",
                    1f => "worldCoordinates",
                    2f => "screenCoordinates",
                    _ => modeVal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
            }

            results.Add(new VrmMtoonMaterialInfo
            {
                MaterialIndex = matIndex,
                MaterialName = name ?? doc.Materials[matIndex].Name,
                ShaderName = shader,
                SpecVersion = "0.0",
                RenderQueueOffsetNumber = GetOptionalInt(matObj, "renderQueue", path) ?? 0,
                ShadeColorFactor = vectors is not null ? ParseOptionalFixedFloatArray(vectors, "_ShadeColor", $"{path}.vectorProperties", 4) : null,
                ShadeMultiplyTextureIndex = textures is not null ? ReadValidatedOptionalTextureIndex(doc, textures, "_ShadeTexture", $"{path}.textureProperties") : null,
                ShadingShiftFactor = floats is not null ? GetOptionalFloat(floats, "_ShadeShift", $"{path}.floatProperties") : null,
                ShadingToonyFactor = floats is not null ? GetOptionalFloat(floats, "_ShadeToony", $"{path}.floatProperties") : null,
                GiEqualizationFactor = floats is not null ? GetOptionalFloat(floats, "_IndirectLightIntensity", $"{path}.floatProperties") : null,
                MatcapTextureIndex = textures is not null ? ReadValidatedOptionalTextureIndex(doc, textures, "_SphereAdd", $"{path}.textureProperties") : null,
                ParametricRimColorFactor = vectors is not null ? ParseOptionalFixedFloatArray(vectors, "_RimColor", $"{path}.vectorProperties", 4) : null,
                ParametricRimFresnelPowerFactor = floats is not null ? GetOptionalFloat(floats, "_RimFresnelPower", $"{path}.floatProperties") : null,
                ParametricRimLiftFactor = floats is not null ? GetOptionalFloat(floats, "_RimLift", $"{path}.floatProperties") : null,
                RimLightingMixFactor = floats is not null ? GetOptionalFloat(floats, "_RimLightingMix", $"{path}.floatProperties") : null,
                RimMultiplyTextureIndex = textures is not null ? ReadValidatedOptionalTextureIndex(doc, textures, "_RimTexture", $"{path}.textureProperties") : null,
                OutlineWidthMode = outlineMode,
                OutlineWidthFactor = floats is not null ? GetOptionalFloat(floats, "_OutlineWidth", $"{path}.floatProperties") : null,
                OutlineWidthMultiplyTextureIndex = textures is not null ? ReadValidatedOptionalTextureIndex(doc, textures, "_OutlineWidthTexture", $"{path}.textureProperties") : null,
                OutlineColorFactor = vectors is not null ? ParseOptionalFixedFloatArray(vectors, "_OutlineColor", $"{path}.vectorProperties", 4) : null,
                OutlineLightingMixFactor = floats is not null ? GetOptionalFloat(floats, "_OutlineLightingMix", $"{path}.floatProperties") : null,
                UvAnimationMaskTextureIndex = textures is not null ? ReadValidatedOptionalTextureIndex(doc, textures, "_UvAnimMaskTexture", $"{path}.textureProperties") : null,
                UvAnimationScrollXSpeedFactor = floats is not null ? GetOptionalFloat(floats, "_UvAnimScrollX", $"{path}.floatProperties") : null,
                UvAnimationScrollYSpeedFactor = floats is not null ? GetOptionalFloat(floats, "_UvAnimScrollY", $"{path}.floatProperties") : null,
                UvAnimationRotationSpeedFactor = floats is not null ? GetOptionalFloat(floats, "_UvAnimRotation", $"{path}.floatProperties") : null,
                RawExtension = matObj.DeepClone().AsObject(),
            });
        }

        return results;
    }

    private static VrmSpringBoneInfo ParseVrm0SpringBone(GltfDocument doc, JsonObject secObj)
    {
        List<VrmSpringBoneCollider> colliders = [];
        List<VrmSpringBoneColliderGroup> colliderGroups = [];

        if (secObj.TryGetPropertyValue("colliderGroups", out JsonNode? cgNode) && cgNode is not null)
        {
            if (cgNode is not JsonArray cgArr)
                throw new InvalidDataException("VRM.secondaryAnimation.colliderGroups must be an array.");

            for (int i = 0; i < cgArr.Count; i++)
            {
                string path = $"VRM.secondaryAnimation.colliderGroups[{i}]";
                if (cgArr[i] is not JsonObject cgObj)
                    throw new InvalidDataException($"{path} must be an object.");

                int nodeIdx = GetRequiredInt(cgObj, "node", path);
                ValidateNodeIndex(doc, nodeIdx, $"{path}.node");

                List<int> indices = [];
                if (cgObj.TryGetPropertyValue("colliders", out JsonNode? colsNode) && colsNode is not null)
                {
                    if (colsNode is not JsonArray colsArr)
                        throw new InvalidDataException($"{path}.colliders must be an array.");
                    for (int c = 0; c < colsArr.Count; c++)
                    {
                        if (colsArr[c] is not JsonObject colObj)
                            throw new InvalidDataException($"{path}.colliders[{c}] must be an object.");
                        float[] offset = ParseOptionalVector3Object(colObj, "offset", $"{path}.colliders[{c}]") ?? [0f, 0f, 0f];
                        float radius = ValidateNonNegative(GetOptionalFloat(colObj, "radius", $"{path}.colliders[{c}]") ?? 0f, $"{path}.colliders[{c}].radius");

                        indices.Add(colliders.Count);
                        colliders.Add(new VrmSpringBoneCollider
                        {
                            NodeIndex = nodeIdx,
                            ShapeType = "sphere",
                            Offset = offset,
                            Radius = radius,
                        });
                    }
                }

                colliderGroups.Add(new VrmSpringBoneColliderGroup
                {
                    NodeIndex = nodeIdx,
                    ColliderIndices = indices,
                });
            }
        }

        List<VrmSpringBoneSpring> springs = [];
        if (secObj.TryGetPropertyValue("boneGroups", out JsonNode? bgNode) && bgNode is not null)
        {
            if (bgNode is not JsonArray bgArr)
                throw new InvalidDataException("VRM.secondaryAnimation.boneGroups must be an array.");

            for (int i = 0; i < bgArr.Count; i++)
            {
                string path = $"VRM.secondaryAnimation.boneGroups[{i}]";
                if (bgArr[i] is not JsonObject bgObj)
                    throw new InvalidDataException($"{path} must be an object.");

                float? stiffinessTypo = GetOptionalFloat(bgObj, "stiffiness", path);
                float? stiffnessStandard = GetOptionalFloat(bgObj, "stiffness", path);
                float stiffness = ValidateNonNegative(stiffinessTypo ?? stiffnessStandard ?? 1f, $"{path}.stiffness");
                float gravityPower = ValidateNonNegative(GetOptionalFloat(bgObj, "gravityPower", path) ?? 0f, $"{path}.gravityPower");
                float[] gravityDir = ParseOptionalVector3Object(bgObj, "gravityDir", path) ?? [0f, -1f, 0f];
                float dragForce = ValidateUnitRange(GetOptionalFloat(bgObj, "dragForce", path) ?? 0.4f, $"{path}.dragForce");
                float hitRadius = ValidateNonNegative(GetOptionalFloat(bgObj, "hitRadius", path) ?? 0.02f, $"{path}.hitRadius");

                int? center = GetOptionalInt(bgObj, "center", path);
                if (center is int centerIdx)
                {
                    if (centerIdx == -1)
                        center = null;
                    else
                        ValidateNodeIndex(doc, centerIdx, $"{path}.center");
                }

                List<VrmSpringBoneJoint> joints = [];
                if (bgObj.TryGetPropertyValue("bones", out JsonNode? bonesNode) && bonesNode is not null)
                {
                    if (bonesNode is not JsonArray bonesArr)
                        throw new InvalidDataException($"{path}.bones must be an array.");
                    for (int b = 0; b < bonesArr.Count; b++)
                    {
                        int boneNode = ReadRequiredIntNode(bonesArr[b], $"{path}.bones[{b}]");
                        ValidateNodeIndex(doc, boneNode, $"{path}.bones[{b}]");
                        joints.Add(new VrmSpringBoneJoint
                        {
                            NodeIndex = boneNode,
                            HitRadius = hitRadius,
                            Stiffness = stiffness,
                            GravityPower = gravityPower,
                            GravityDir = [.. gravityDir],
                            DragForce = dragForce,
                        });
                    }
                }

                List<int> cgRefs = [];
                if (bgObj.TryGetPropertyValue("colliderGroups", out JsonNode? cgRefNode) && cgRefNode is not null)
                {
                    if (cgRefNode is not JsonArray cgRefArr)
                        throw new InvalidDataException($"{path}.colliderGroups must be an array.");
                    for (int r = 0; r < cgRefArr.Count; r++)
                    {
                        int cgIdx = ReadRequiredIntNode(cgRefArr[r], $"{path}.colliderGroups[{r}]");
                        if ((uint)cgIdx >= (uint)colliderGroups.Count)
                            throw new InvalidDataException($"{path}.colliderGroups[{r}] index {cgIdx} is out of range [0, {colliderGroups.Count}).");
                        cgRefs.Add(cgIdx);
                    }
                }

                springs.Add(new VrmSpringBoneSpring
                {
                    Name = GetOptionalString(bgObj, "comment", path),
                    Joints = joints,
                    ColliderGroupIndices = cgRefs,
                    CenterNodeIndex = center,
                });
            }
        }

        return new VrmSpringBoneInfo
        {
            SpecVersion = "0.0",
            Colliders = colliders,
            ColliderGroups = colliderGroups,
            Springs = springs,
        };
    }

    private static VrmDocumentMetadata ParseVrm1(GltfDocument doc, JsonObject vrmObj, IReadOnlyList<string> unknownExtensions)
    {
        string specVersion = GetRequiredString(vrmObj, "specVersion", VrmExtensionNames.Vrm1);
        if (!specVersion.StartsWith("1.", StringComparison.Ordinal))
            throw new InvalidDataException($"Unsupported VRMC_vrm specVersion '{specVersion}'; expected 1.x.");

        VrmMetaInfo meta = ParseVrm1Meta(doc, GetRequiredObject(vrmObj, "meta", VrmExtensionNames.Vrm1));
        VrmHumanoidInfo humanoid = ParseVrm1Humanoid(doc, GetRequiredObject(vrmObj, "humanoid", VrmExtensionNames.Vrm1));
        IReadOnlyList<VrmExpressionInfo> expressions = GetOptionalObject(vrmObj, "expressions", VrmExtensionNames.Vrm1) is { } exprObj
            ? ParseVrm1Expressions(doc, exprObj)
            : [];

        VrmFirstPersonInfo? firstPerson = null;
        if (GetOptionalObject(vrmObj, "firstPerson", VrmExtensionNames.Vrm1) is { } fpObj)
        {
            int count = 0;
            if (fpObj.TryGetPropertyValue("meshAnnotations", out JsonNode? annNode) && annNode is not null)
            {
                if (annNode is not JsonArray arr)
                    throw new InvalidDataException("VRMC_vrm.firstPerson.meshAnnotations must be an array.");
                for (int a = 0; a < arr.Count; a++)
                {
                    string annPath = $"VRMC_vrm.firstPerson.meshAnnotations[{a}]";
                    if (arr[a] is not JsonObject annObj)
                        throw new InvalidDataException($"{annPath} must be an object.");
                    int nodeIdx = GetRequiredInt(annObj, "node", annPath);
                    ValidateNodeIndex(doc, nodeIdx, $"{annPath}.node");
                    _ = GetRequiredNonEmptyString(annObj, "type", annPath);
                }
                count = arr.Count;
            }
            firstPerson = new VrmFirstPersonInfo { MeshAnnotationCount = count };
        }

        VrmLookAtInfo? lookAt = null;
        if (GetOptionalObject(vrmObj, "lookAt", VrmExtensionNames.Vrm1) is { } lookObj)
        {
            bool hasHorizontalInner = GetOptionalObject(lookObj, "rangeMapHorizontalInner", "VRMC_vrm.lookAt") is not null;
            bool hasHorizontalOuter = GetOptionalObject(lookObj, "rangeMapHorizontalOuter", "VRMC_vrm.lookAt") is not null;
            bool hasVerticalDown = GetOptionalObject(lookObj, "rangeMapVerticalDown", "VRMC_vrm.lookAt") is not null;
            bool hasVerticalUp = GetOptionalObject(lookObj, "rangeMapVerticalUp", "VRMC_vrm.lookAt") is not null;
            lookAt = new VrmLookAtInfo
            {
                Type = GetOptionalString(lookObj, "type", "VRMC_vrm.lookAt"),
                OffsetFromHeadBone = ParseOptionalFixedFloatArray(lookObj, "offsetFromHeadBone", "VRMC_vrm.lookAt", 3),
                HasRangeMapCurves = hasHorizontalInner || hasHorizontalOuter || hasVerticalDown || hasVerticalUp,
            };
        }

        IReadOnlyList<VrmMtoonMaterialInfo> mtoonMaterials = ParseVrm1MtoonMaterials(doc);
        VrmSpringBoneInfo? springBone = null;
        if (doc.Extensions.TryGetValue(VrmExtensionNames.Vrm1SpringBone, out JsonNode? sbNode) && sbNode is not null)
        {
            if (sbNode is not JsonObject sbObj)
                throw new InvalidDataException("VRMC_springBone extension must be a JSON object.");
            springBone = ParseVrm1SpringBone(doc, sbObj);
        }
        IReadOnlyList<VrmNodeConstraintInfo> nodeConstraints = ParseVrm1NodeConstraints(doc);

        return new VrmDocumentMetadata
        {
            SpecVersion = VrmSpecVersion.Vrm1,
            RawSpecVersion = specVersion,
            Meta = meta,
            Humanoid = humanoid,
            Expressions = expressions,
            MtoonMaterials = mtoonMaterials,
            SpringBone = springBone,
            NodeConstraints = nodeConstraints,
            FirstPerson = firstPerson,
            LookAt = lookAt,
            UnknownExtensions = unknownExtensions,
        };
    }

    private static VrmMetaInfo ParseVrm1Meta(GltfDocument doc, JsonObject metaObj)
    {
        string path = "VRMC_vrm.meta";
        int? thumbImg = GetOptionalInt(metaObj, "thumbnailImage", path);
        if (thumbImg is int imgIdx && (uint)imgIdx >= (uint)doc.Images.Count)
            throw new InvalidDataException($"{path}.thumbnailImage index {imgIdx} is out of range [0, {doc.Images.Count}).");

        return new VrmMetaInfo
        {
            Title = GetRequiredNonEmptyString(metaObj, "name", path),
            Version = GetOptionalString(metaObj, "version", path),
            Authors = ParseRequiredNonEmptyStringArray(metaObj, "authors", path),
            CopyrightInformation = GetOptionalString(metaObj, "copyrightInformation", path),
            ContactInformation = GetOptionalString(metaObj, "contactInformation", path),
            References = ParseStringArray(metaObj, "references", path),
            ThirdPartyLicenses = GetOptionalString(metaObj, "thirdPartyLicenses", path),
            ThumbnailImageIndex = thumbImg,
            LicenseUrl = GetRequiredNonEmptyString(metaObj, "licenseUrl", path),
            OtherLicenseUrl = GetOptionalString(metaObj, "otherLicenseUrl", path),
            AvatarPermission = GetOptionalString(metaObj, "avatarPermission", path),
            AllowExcessivelyViolentUsage = GetOptionalBool(metaObj, "allowExcessivelyViolentUsage", path),
            AllowExcessivelySexualUsage = GetOptionalBool(metaObj, "allowExcessivelySexualUsage", path),
            CommercialUsage = GetOptionalString(metaObj, "commercialUsage", path),
            AllowPoliticalOrReligiousUsage = GetOptionalBool(metaObj, "allowPoliticalOrReligiousUsage", path),
            AllowAntisocialOrHateUsage = GetOptionalBool(metaObj, "allowAntisocialOrHateUsage", path),
            CreditNotation = GetOptionalString(metaObj, "creditNotation", path),
            AllowRedistribution = GetOptionalBool(metaObj, "allowRedistribution", path),
            Modification = GetOptionalString(metaObj, "modification", path),
            UnknownMetaFieldCount = CountUnknownMetaFields(metaObj, KnownVrm1MetaFields),
            RawMeta = metaObj.DeepClone().AsObject(),
        };
    }

    private static VrmHumanoidInfo ParseVrm1Humanoid(GltfDocument doc, JsonObject humObj)
    {
        JsonObject bonesObj = GetRequiredObject(humObj, "humanBones", "VRMC_vrm.humanoid");
        Dictionary<string, VrmHumanBone> bones = new(StringComparer.Ordinal);

        foreach ((string boneName, JsonNode? val) in bonesObj)
        {
            if (string.IsNullOrWhiteSpace(boneName))
                throw new InvalidDataException("VRMC_vrm.humanoid.humanBones contains an empty or whitespace bone name.");
            if (val is not JsonObject entry)
                throw new InvalidDataException($"VRMC_vrm.humanoid.humanBones.{boneName} must be an object.");

            int nodeIdx = GetRequiredInt(entry, "node", $"VRMC_vrm.humanoid.humanBones.{boneName}");
            ValidateNodeIndex(doc, nodeIdx, $"VRMC_vrm.humanoid.humanBones.{boneName}.node");

            bones[boneName] = new VrmHumanBone
            {
                BoneName = boneName,
                NodeIndex = nodeIdx,
            };
        }

        return new VrmHumanoidInfo { HumanBones = bones };
    }

    private static IReadOnlyList<VrmExpressionInfo> ParseVrm1Expressions(GltfDocument doc, JsonObject exprObj)
    {
        List<VrmExpressionInfo> results = [];

        if (GetOptionalObject(exprObj, "preset", "VRMC_vrm.expressions") is { } presetObj)
        {
            foreach ((string presetName, JsonNode? val) in presetObj)
            {
                if (string.IsNullOrWhiteSpace(presetName))
                    throw new InvalidDataException("VRMC_vrm.expressions.preset contains an empty or whitespace key.");
                if (val is not JsonObject itemObj)
                    throw new InvalidDataException($"VRMC_vrm.expressions.preset.{presetName} must be an object.");
                results.Add(ParseVrm1ExpressionItem(doc, presetName, presetName, isPreset: true, itemObj, $"VRMC_vrm.expressions.preset.{presetName}"));
            }
        }

        if (GetOptionalObject(exprObj, "custom", "VRMC_vrm.expressions") is { } customObj)
        {
            foreach ((string customName, JsonNode? val) in customObj)
            {
                if (string.IsNullOrWhiteSpace(customName))
                    throw new InvalidDataException("VRMC_vrm.expressions.custom contains an empty or whitespace key.");
                if (val is not JsonObject itemObj)
                    throw new InvalidDataException($"VRMC_vrm.expressions.custom.{customName} must be an object.");
                results.Add(ParseVrm1ExpressionItem(doc, customName, presetName: null, isPreset: false, itemObj, $"VRMC_vrm.expressions.custom.{customName}"));
            }
        }

        return results;
    }

    private static VrmExpressionInfo ParseVrm1ExpressionItem(
        GltfDocument doc,
        string name,
        string? presetName,
        bool isPreset,
        JsonObject itemObj,
        string path)
    {
        List<VrmMorphTargetBind> morphBinds = [];
        if (itemObj.TryGetPropertyValue("morphTargetBinds", out JsonNode? mtNode) && mtNode is not null)
        {
            if (mtNode is not JsonArray arr)
                throw new InvalidDataException($"{path}.morphTargetBinds must be an array.");
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject bindObj)
                    throw new InvalidDataException($"{path}.morphTargetBinds[{i}] must be an object.");
                int nodeIdx = GetRequiredInt(bindObj, "node", $"{path}.morphTargetBinds[{i}]");
                ValidateNodeIndex(doc, nodeIdx, $"{path}.morphTargetBinds[{i}].node");
                int? nodeMesh = doc.Nodes[nodeIdx].Mesh;
                if (nodeMesh is not int meshIdx || (uint)meshIdx >= (uint)doc.Meshes.Count)
                    throw new InvalidDataException($"{path}.morphTargetBinds[{i}].node ({nodeIdx}) does not reference a valid mesh.");
                int targetIdx = GetRequiredInt(bindObj, "index", $"{path}.morphTargetBinds[{i}]");
                ValidateMorphTargetIndex(doc, meshIdx, targetIdx, $"{path}.morphTargetBinds[{i}]");
                float weight = GetOptionalFloat(bindObj, "weight", $"{path}.morphTargetBinds[{i}]") ?? 0f;

                morphBinds.Add(new VrmMorphTargetBind
                {
                    NodeIndex = nodeIdx,
                    MeshIndex = meshIdx,
                    MorphTargetIndex = targetIdx,
                    NormalizedWeight = weight,
                    RawWeight = weight,
                });
            }
        }

        List<VrmMaterialColorBind> colorBinds = [];
        if (itemObj.TryGetPropertyValue("materialColorBinds", out JsonNode? mcNode) && mcNode is not null)
        {
            if (mcNode is not JsonArray arr)
                throw new InvalidDataException($"{path}.materialColorBinds must be an array.");
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject bindObj)
                    throw new InvalidDataException($"{path}.materialColorBinds[{i}] must be an object.");
                int matIdx = GetRequiredInt(bindObj, "material", $"{path}.materialColorBinds[{i}]");
                ValidateMaterialIndex(doc, matIdx, $"{path}.materialColorBinds[{i}].material");

                colorBinds.Add(new VrmMaterialColorBind
                {
                    MaterialIndex = matIdx,
                    MaterialName = doc.Materials[matIdx].Name,
                    PropertyType = GetRequiredString(bindObj, "type", $"{path}.materialColorBinds[{i}]"),
                    TargetValue = ParseRequiredFixedFloatArray(bindObj, "targetValue", $"{path}.materialColorBinds[{i}]", 4),
                });
            }
        }

        List<VrmTextureTransformBind> texBinds = [];
        if (itemObj.TryGetPropertyValue("textureTransformBinds", out JsonNode? ttNode) && ttNode is not null)
        {
            if (ttNode is not JsonArray arr)
                throw new InvalidDataException($"{path}.textureTransformBinds must be an array.");
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject bindObj)
                    throw new InvalidDataException($"{path}.textureTransformBinds[{i}] must be an object.");
                int matIdx = GetRequiredInt(bindObj, "material", $"{path}.textureTransformBinds[{i}]");
                ValidateMaterialIndex(doc, matIdx, $"{path}.textureTransformBinds[{i}].material");

                texBinds.Add(new VrmTextureTransformBind
                {
                    MaterialIndex = matIdx,
                    Scale = ParseOptionalFixedFloatArray(bindObj, "scale", $"{path}.textureTransformBinds[{i}]", 2),
                    Offset = ParseOptionalFixedFloatArray(bindObj, "offset", $"{path}.textureTransformBinds[{i}]", 2),
                });
            }
        }

        return new VrmExpressionInfo
        {
            Name = name,
            PresetName = presetName,
            IsPreset = isPreset,
            IsBinary = GetOptionalBool(itemObj, "isBinary", path) ?? false,
            OverrideBlink = GetOptionalString(itemObj, "overrideBlink", path),
            OverrideLookAt = GetOptionalString(itemObj, "overrideLookAt", path),
            OverrideMouth = GetOptionalString(itemObj, "overrideMouth", path),
            MorphTargetBinds = morphBinds,
            MaterialColorBinds = colorBinds,
            TextureTransformBinds = texBinds,
        };
    }

    private static IReadOnlyList<VrmMtoonMaterialInfo> ParseVrm1MtoonMaterials(GltfDocument doc)
    {
        List<VrmMtoonMaterialInfo> results = [];
        for (int i = 0; i < doc.Materials.Count; i++)
        {
            GltfMaterial mat = doc.Materials[i];
            if (!mat.Extensions.TryGetValue(VrmExtensionNames.Vrm1MaterialsMtoon, out JsonNode? node) || node is null)
                continue;

            string path = $"materials[{i}].extensions.{VrmExtensionNames.Vrm1MaterialsMtoon}";
            if (node is not JsonObject ext)
                throw new InvalidDataException($"{path} must be a JSON object.");

            string specVersion = GetRequiredString(ext, "specVersion", path);
            if (!specVersion.StartsWith("1.", StringComparison.Ordinal))
                throw new InvalidDataException($"{path}.specVersion '{specVersion}' is invalid; expected 1.x.");

            results.Add(new VrmMtoonMaterialInfo
            {
                MaterialIndex = i,
                MaterialName = mat.Name,
                ShaderName = VrmExtensionNames.Vrm1MaterialsMtoon,
                SpecVersion = specVersion,
                TransparentWithZWrite = GetOptionalBool(ext, "transparentWithZWrite", path) ?? false,
                RenderQueueOffsetNumber = GetOptionalInt(ext, "renderQueueOffsetNumber", path) ?? 0,
                ShadeColorFactor = ParseOptionalFixedFloatArray(ext, "shadeColorFactor", path, 3),
                ShadeMultiplyTextureIndex = ReadValidatedTextureInfoIndex(doc, ext, "shadeMultiplyTexture", path),
                ShadingShiftFactor = GetOptionalFloat(ext, "shadingShiftFactor", path),
                ShadingToonyFactor = GetOptionalFloat(ext, "shadingToonyFactor", path),
                GiEqualizationFactor = GetOptionalFloat(ext, "giEqualizationFactor", path),
                MatcapFactor = ParseOptionalFixedFloatArray(ext, "matcapFactor", path, 3),
                MatcapTextureIndex = ReadValidatedTextureInfoIndex(doc, ext, "matcapTexture", path),
                ParametricRimColorFactor = ParseOptionalFixedFloatArray(ext, "parametricRimColorFactor", path, 3),
                ParametricRimFresnelPowerFactor = GetOptionalFloat(ext, "parametricRimFresnelPowerFactor", path),
                ParametricRimLiftFactor = GetOptionalFloat(ext, "parametricRimLiftFactor", path),
                RimLightingMixFactor = GetOptionalFloat(ext, "rimLightingMixFactor", path),
                RimMultiplyTextureIndex = ReadValidatedTextureInfoIndex(doc, ext, "rimMultiplyTexture", path),
                OutlineWidthMode = GetOptionalString(ext, "outlineWidthMode", path),
                OutlineWidthFactor = GetOptionalFloat(ext, "outlineWidthFactor", path),
                OutlineWidthMultiplyTextureIndex = ReadValidatedTextureInfoIndex(doc, ext, "outlineWidthMultiplyTexture", path),
                OutlineColorFactor = ParseOptionalFixedFloatArray(ext, "outlineColorFactor", path, 3),
                OutlineLightingMixFactor = GetOptionalFloat(ext, "outlineLightingMixFactor", path),
                UvAnimationMaskTextureIndex = ReadValidatedTextureInfoIndex(doc, ext, "uvAnimationMaskTexture", path),
                UvAnimationScrollXSpeedFactor = GetOptionalFloat(ext, "uvAnimationScrollXSpeedFactor", path),
                UvAnimationScrollYSpeedFactor = GetOptionalFloat(ext, "uvAnimationScrollYSpeedFactor", path),
                UvAnimationRotationSpeedFactor = GetOptionalFloat(ext, "uvAnimationRotationSpeedFactor", path),
                RawExtension = ext.DeepClone().AsObject(),
            });
        }

        return results;
    }

    private static VrmSpringBoneInfo ParseVrm1SpringBone(GltfDocument doc, JsonObject sbObj)
    {
        string rootPath = VrmExtensionNames.Vrm1SpringBone;
        string specVersion = GetRequiredString(sbObj, "specVersion", rootPath);
        if (!specVersion.StartsWith("1.", StringComparison.Ordinal))
            throw new InvalidDataException($"{rootPath}.specVersion '{specVersion}' is invalid; expected 1.x.");

        List<VrmSpringBoneCollider> colliders = [];
        if (sbObj.TryGetPropertyValue("colliders", out JsonNode? colNode) && colNode is not null)
        {
            if (colNode is not JsonArray arr)
                throw new InvalidDataException($"{rootPath}.colliders must be an array.");

            for (int i = 0; i < arr.Count; i++)
            {
                string path = $"{rootPath}.colliders[{i}]";
                if (arr[i] is not JsonObject colObj)
                    throw new InvalidDataException($"{path} must be an object.");

                int nodeIdx = GetRequiredInt(colObj, "node", path);
                ValidateNodeIndex(doc, nodeIdx, $"{path}.node");
                JsonObject shapeObj = GetRequiredObject(colObj, "shape", path);

                JsonObject? sphereObj = GetOptionalObject(shapeObj, "sphere", $"{path}.shape");
                JsonObject? capsuleObj = GetOptionalObject(shapeObj, "capsule", $"{path}.shape");
                if (sphereObj is not null && capsuleObj is not null)
                    throw new InvalidDataException($"{path}.shape cannot define both 'sphere' and 'capsule'.");
                if (sphereObj is null && capsuleObj is null)
                    throw new InvalidDataException($"{path}.shape must define either 'sphere' or 'capsule'.");

                if (sphereObj is not null)
                {
                    colliders.Add(new VrmSpringBoneCollider
                    {
                        NodeIndex = nodeIdx,
                        ShapeType = "sphere",
                        Offset = ParseOptionalFixedFloatArray(sphereObj, "offset", $"{path}.shape.sphere", 3) ?? [0f, 0f, 0f],
                        Radius = ValidateNonNegative(GetOptionalFloat(sphereObj, "radius", $"{path}.shape.sphere") ?? 0f, $"{path}.shape.sphere.radius"),
                    });
                }
                else
                {
                    colliders.Add(new VrmSpringBoneCollider
                    {
                        NodeIndex = nodeIdx,
                        ShapeType = "capsule",
                        Offset = ParseOptionalFixedFloatArray(capsuleObj!, "offset", $"{path}.shape.capsule", 3) ?? [0f, 0f, 0f],
                        Radius = ValidateNonNegative(GetOptionalFloat(capsuleObj!, "radius", $"{path}.shape.capsule") ?? 0f, $"{path}.shape.capsule.radius"),
                        Tail = ParseOptionalFixedFloatArray(capsuleObj!, "tail", $"{path}.shape.capsule", 3) ?? [0f, 0f, 0f],
                    });
                }
            }
        }

        List<VrmSpringBoneColliderGroup> colliderGroups = [];
        if (sbObj.TryGetPropertyValue("colliderGroups", out JsonNode? cgNode) && cgNode is not null)
        {
            if (cgNode is not JsonArray arr)
                throw new InvalidDataException($"{rootPath}.colliderGroups must be an array.");

            for (int i = 0; i < arr.Count; i++)
            {
                string path = $"{rootPath}.colliderGroups[{i}]";
                if (arr[i] is not JsonObject cgObj)
                    throw new InvalidDataException($"{path} must be an object.");

                List<int> colIndices = [];
                if (cgObj.TryGetPropertyValue("colliders", out JsonNode? refsNode) && refsNode is not null)
                {
                    if (refsNode is not JsonArray refsArr)
                        throw new InvalidDataException($"{path}.colliders must be an array.");
                    for (int r = 0; r < refsArr.Count; r++)
                    {
                        int idx = ReadRequiredIntNode(refsArr[r], $"{path}.colliders[{r}]");
                        if ((uint)idx >= (uint)colliders.Count)
                            throw new InvalidDataException($"{path}.colliders[{r}] index {idx} is out of range [0, {colliders.Count}).");
                        colIndices.Add(idx);
                    }
                }

                colliderGroups.Add(new VrmSpringBoneColliderGroup
                {
                    Name = GetOptionalString(cgObj, "name", path),
                    ColliderIndices = colIndices,
                });
            }
        }

        List<VrmSpringBoneSpring> springs = [];
        if (sbObj.TryGetPropertyValue("springs", out JsonNode? spNode) && spNode is not null)
        {
            if (spNode is not JsonArray arr)
                throw new InvalidDataException($"{rootPath}.springs must be an array.");

            for (int i = 0; i < arr.Count; i++)
            {
                string path = $"{rootPath}.springs[{i}]";
                if (arr[i] is not JsonObject spObj)
                    throw new InvalidDataException($"{path} must be an object.");

                int? center = GetOptionalInt(spObj, "center", path);
                if (center is int centerIdx)
                    ValidateNodeIndex(doc, centerIdx, $"{path}.center");

                List<VrmSpringBoneJoint> joints = [];
                if (spObj.TryGetPropertyValue("joints", out JsonNode? jNode) && jNode is not null)
                {
                    if (jNode is not JsonArray jArr)
                        throw new InvalidDataException($"{path}.joints must be an array.");
                    for (int j = 0; j < jArr.Count; j++)
                    {
                        string jPath = $"{path}.joints[{j}]";
                        if (jArr[j] is not JsonObject jObj)
                            throw new InvalidDataException($"{jPath} must be an object.");
                        int boneNode = GetRequiredInt(jObj, "node", jPath);
                        ValidateNodeIndex(doc, boneNode, $"{jPath}.node");

                        joints.Add(new VrmSpringBoneJoint
                        {
                            NodeIndex = boneNode,
                            HitRadius = ValidateNonNegative(GetOptionalFloat(jObj, "hitRadius", jPath) ?? 0f, $"{jPath}.hitRadius"),
                            Stiffness = ValidateNonNegative(GetOptionalFloat(jObj, "stiffness", jPath) ?? 1f, $"{jPath}.stiffness"),
                            GravityPower = ValidateNonNegative(GetOptionalFloat(jObj, "gravityPower", jPath) ?? 0f, $"{jPath}.gravityPower"),
                            GravityDir = ParseOptionalFixedFloatArray(jObj, "gravityDir", jPath, 3) ?? [0f, -1f, 0f],
                            DragForce = ValidateUnitRange(GetOptionalFloat(jObj, "dragForce", jPath) ?? 0.5f, $"{jPath}.dragForce"),
                        });
                    }
                }

                List<int> cgRefs = [];
                if (spObj.TryGetPropertyValue("colliderGroups", out JsonNode? refNode) && refNode is not null)
                {
                    if (refNode is not JsonArray refArr)
                        throw new InvalidDataException($"{path}.colliderGroups must be an array.");
                    for (int r = 0; r < refArr.Count; r++)
                    {
                        int cgIdx = ReadRequiredIntNode(refArr[r], $"{path}.colliderGroups[{r}]");
                        if ((uint)cgIdx >= (uint)colliderGroups.Count)
                            throw new InvalidDataException($"{path}.colliderGroups[{r}] index {cgIdx} is out of range [0, {colliderGroups.Count}).");
                        cgRefs.Add(cgIdx);
                    }
                }

                springs.Add(new VrmSpringBoneSpring
                {
                    Name = GetOptionalString(spObj, "name", path),
                    Joints = joints,
                    ColliderGroupIndices = cgRefs,
                    CenterNodeIndex = center,
                });
            }
        }

        return new VrmSpringBoneInfo
        {
            SpecVersion = specVersion,
            Colliders = colliders,
            ColliderGroups = colliderGroups,
            Springs = springs,
        };
    }

    private static IReadOnlyList<VrmNodeConstraintInfo> ParseVrm1NodeConstraints(GltfDocument doc)
    {
        List<VrmNodeConstraintInfo> results = [];
        for (int i = 0; i < doc.Nodes.Count; i++)
        {
            GltfNode gltfNode = doc.Nodes[i];
            if (!gltfNode.Extensions.TryGetValue(VrmExtensionNames.Vrm1NodeConstraint, out JsonNode? extNode))
                continue;

            string path = $"nodes[{i}].extensions.{VrmExtensionNames.Vrm1NodeConstraint}";
            if (extNode is not JsonObject ext)
                throw new InvalidDataException($"{path} must be a JSON object.");

            string specVersion = GetRequiredString(ext, "specVersion", path);
            if (!specVersion.StartsWith("1.", StringComparison.Ordinal))
                throw new InvalidDataException($"{path}.specVersion '{specVersion}' is invalid; expected 1.x.");

            JsonObject constraintObj = GetRequiredObject(ext, "constraint", path);
            JsonObject? rollObj = GetOptionalObject(constraintObj, "roll", $"{path}.constraint");
            JsonObject? aimObj = GetOptionalObject(constraintObj, "aim", $"{path}.constraint");
            JsonObject? rotationObj = GetOptionalObject(constraintObj, "rotation", $"{path}.constraint");

            int definedCount = (rollObj is not null ? 1 : 0) + (aimObj is not null ? 1 : 0) + (rotationObj is not null ? 1 : 0);
            if (definedCount != 1)
                throw new InvalidDataException($"{path}.constraint must define exactly one of 'roll', 'aim', or 'rotation'.");

            string constraintType;
            JsonObject chosenObj;
            string chosenPath;
            string? axis = null;
            if (rollObj is not null)
            {
                constraintType = "roll";
                chosenObj = rollObj;
                chosenPath = $"{path}.constraint.roll";
                string rollAxis = GetRequiredString(rollObj, "rollAxis", chosenPath);
                if (rollAxis is not ("X" or "Y" or "Z"))
                    throw new InvalidDataException($"{chosenPath}.rollAxis '{rollAxis}' is invalid; expected 'X', 'Y', or 'Z'.");
                axis = rollAxis;
            }
            else if (aimObj is not null)
            {
                constraintType = "aim";
                chosenObj = aimObj;
                chosenPath = $"{path}.constraint.aim";
                string aimAxis = GetRequiredString(aimObj, "aimAxis", chosenPath);
                if (aimAxis is not ("PositiveX" or "NegativeX" or "PositiveY" or "NegativeY" or "PositiveZ" or "NegativeZ"))
                    throw new InvalidDataException($"{chosenPath}.aimAxis '{aimAxis}' is invalid; expected Positive/Negative X/Y/Z.");
                axis = aimAxis;
            }
            else
            {
                constraintType = "rotation";
                chosenObj = rotationObj!;
                chosenPath = $"{path}.constraint.rotation";
            }

            int sourceNode = GetRequiredInt(chosenObj, "source", chosenPath);
            ValidateNodeIndex(doc, sourceNode, $"{chosenPath}.source");
            if (sourceNode == i)
                throw new InvalidDataException($"{chosenPath}.source ({sourceNode}) cannot reference the constrained node itself.");
            float weight = ValidateUnitRange(GetOptionalFloat(chosenObj, "weight", chosenPath) ?? 1f, $"{chosenPath}.weight");

            results.Add(new VrmNodeConstraintInfo
            {
                NodeIndex = i,
                SpecVersion = specVersion,
                ConstraintType = constraintType,
                SourceNodeIndex = sourceNode,
                Weight = weight,
                Axis = axis,
                RawExtension = ext.DeepClone().AsObject(),
            });
        }

        return results;
    }

    private static void EvaluateMetaLoss(VrmDocumentMetadata metadata, VrmConversionTarget target, List<VrmSemanticLossItem> items)
    {
        if (!metadata.Meta.HasRightsMetadata)
            return;

        if (target is VrmConversionTarget.Pmx or VrmConversionTarget.GltfStandard)
        {
            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_META_RIGHTS",
                Category = "Metadata",
                Severity = VrmConversionLossSeverity.Lost,
                Feature = "VRM Rights & Usage Permissions",
                Summary = $"Structured VRM license/usage permissions cannot be natively represented in {target}; preserve via sidecar metadata or user notice.",
                AffectedCount = 1,
            });
        }
        else if ((metadata.SpecVersion == VrmSpecVersion.Vrm1 && target == VrmConversionTarget.Vrm0) ||
                 (metadata.SpecVersion == VrmSpecVersion.Vrm0 && target == VrmConversionTarget.Vrm1))
        {
            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_META_SCHEMA_CROSS_VERSION",
                Category = "Metadata",
                Severity = VrmConversionLossSeverity.Approximated,
                Feature = "Cross-Version VRM Rights Schema",
                Summary = $"VRM rights taxonomy differs between {metadata.SpecVersion} and {target}; review mapped permissions before export.",
                AffectedCount = 1,
            });
        }
        else
        {
            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_META_RIGHTS",
                Category = "Metadata",
                Severity = VrmConversionLossSeverity.Preserved,
                Feature = "VRM Rights & Usage Permissions",
                Summary = "VRM metadata and rights fields are preserved in the target VRM schema.",
                AffectedCount = 1,
            });
        }
    }

    private static void EvaluateHumanoidLoss(VrmDocumentMetadata metadata, VrmConversionTarget target, List<VrmSemanticLossItem> items)
    {
        int boneCount = metadata.Humanoid?.HumanBones.Count ?? 0;
        if (boneCount == 0)
            return;

        VrmConversionLossSeverity severity = target switch
        {
            VrmConversionTarget.Pmx => VrmConversionLossSeverity.Approximated,
            VrmConversionTarget.GltfStandard => VrmConversionLossSeverity.Lost,
            _ => VrmConversionLossSeverity.Preserved,
        };

        string summary = target switch
        {
            VrmConversionTarget.Pmx => "VRM humanoid bone tags require retargeting and coordinate-system conversion to MMD PMX bone naming.",
            VrmConversionTarget.GltfStandard => "Plain glTF 2.0 drops VRM humanoid semantic role bindings while keeping raw skin joints.",
            _ => "VRM humanoid bone bindings are preserved.",
        };

        items.Add(new VrmSemanticLossItem
        {
            Code = "VRM_HUMANOID_BONE_MAP",
            Category = "Humanoid",
            Severity = severity,
            Feature = "Humanoid Bone Bindings",
            Summary = summary,
            AffectedCount = boneCount,
        });
    }

    private static void EvaluateExpressionLoss(VrmDocumentMetadata metadata, VrmConversionTarget target, List<VrmSemanticLossItem> items)
    {
        if (metadata.Expressions.Count == 0)
            return;

        int morphBindCount = metadata.Expressions.Sum(static e => e.MorphTargetBinds.Count);
        int materialBindCount = metadata.Expressions.Sum(static e => e.MaterialColorBinds.Count);
        int texTransformBindCount = metadata.Expressions.Sum(static e => e.TextureTransformBinds.Count);
        int overrideRuleCount = metadata.Expressions.Count(static e => e.HasOverrideRules);

        if (morphBindCount > 0)
        {
            VrmConversionLossSeverity morphSeverity = target == VrmConversionTarget.GltfStandard
                ? VrmConversionLossSeverity.Approximated
                : VrmConversionLossSeverity.Preserved;

            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_EXPRESSION_MORPH_BIND",
                Category = "Expression",
                Severity = morphSeverity,
                Feature = "Expression Morph Target Bindings",
                Summary = target == VrmConversionTarget.GltfStandard
                    ? "Raw glTF morph targets remain, but VRM preset expression groupings and binary flags are not represented."
                    : "Expression morph target bindings map directly to target morphs.",
                AffectedCount = morphBindCount,
            });
        }

        if (materialBindCount > 0)
        {
            VrmConversionLossSeverity matSeverity = target switch
            {
                VrmConversionTarget.Pmx => VrmConversionLossSeverity.Truncated,
                VrmConversionTarget.GltfStandard => VrmConversionLossSeverity.Lost,
                _ => VrmConversionLossSeverity.Preserved,
            };

            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_EXPRESSION_MATERIAL_BIND",
                Category = "Expression",
                Severity = matSeverity,
                Feature = "Expression Material Color Bindings",
                Summary = target == VrmConversionTarget.Pmx
                    ? "VRM expression material color binds partially truncate to PMX material morph channels; MToon-specific color slots have no direct PMX equivalent."
                    : $"Expression material color binds are {(matSeverity == VrmConversionLossSeverity.Lost ? "not supported" : "preserved")} in {target}.",
                AffectedCount = materialBindCount,
            });
        }

        if (texTransformBindCount > 0)
        {
            VrmConversionLossSeverity texSeverity = target == VrmConversionTarget.Vrm1
                ? VrmConversionLossSeverity.Preserved
                : VrmConversionLossSeverity.Lost;

            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_EXPRESSION_TEXTURE_TRANSFORM",
                Category = "Expression",
                Severity = texSeverity,
                Feature = "Expression Texture UV Transform Bindings",
                Summary = texSeverity == VrmConversionLossSeverity.Preserved
                    ? "Expression texture UV transform bindings are preserved."
                    : $"Expression texture UV transform bindings are not supported by {target}.",
                AffectedCount = texTransformBindCount,
            });
        }

        if (overrideRuleCount > 0 && target != VrmConversionTarget.Vrm1)
        {
            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_EXPRESSION_OVERRIDES",
                Category = "Expression",
                Severity = VrmConversionLossSeverity.Lost,
                Feature = "Expression Blink/LookAt/Mouth Override Rules",
                Summary = $"VRM 1.0 expression override rules (overrideBlink/overrideLookAt/overrideMouth) have no native equivalent in {target}.",
                AffectedCount = overrideRuleCount,
            });
        }
    }

    private static void EvaluateMtoonLoss(VrmDocumentMetadata metadata, VrmConversionTarget target, List<VrmSemanticLossItem> items)
    {
        if (metadata.MtoonMaterials.Count == 0)
            return;

        VrmConversionLossSeverity severity = target switch
        {
            VrmConversionTarget.Pmx => VrmConversionLossSeverity.Approximated,
            VrmConversionTarget.GltfStandard => VrmConversionLossSeverity.Lost,
            VrmConversionTarget.Vrm0 when metadata.SpecVersion == VrmSpecVersion.Vrm1 => VrmConversionLossSeverity.Approximated,
            VrmConversionTarget.Vrm1 when metadata.SpecVersion == VrmSpecVersion.Vrm0 => VrmConversionLossSeverity.Approximated,
            _ => VrmConversionLossSeverity.Preserved,
        };

        items.Add(new VrmSemanticLossItem
        {
            Code = "VRM_MTOON_SHADER",
            Category = "Material",
            Severity = severity,
            Feature = "MToon Stylized Shader Parameters",
            Summary = target switch
            {
                VrmConversionTarget.Pmx => "MToon shade shift, toony ramp, rim, matcap, and outline settings are approximated onto PMX diffuse/toon/sphere/edge slots.",
                VrmConversionTarget.GltfStandard => "Standard glTF 2.0 PBR materials drop MToon cel-shading, rim, matcap, and outline parameters.",
                _ => "MToon material parameters map across VRM material definitions.",
            },
            AffectedCount = metadata.MtoonMaterials.Count,
        });

        int uvAnimCount = metadata.MtoonMaterials.Count(static m => m.HasUvAnimation);
        if (uvAnimCount > 0 && target is VrmConversionTarget.Pmx or VrmConversionTarget.GltfStandard)
        {
            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_MTOON_UV_ANIMATION",
                Category = "Material",
                Severity = VrmConversionLossSeverity.Lost,
                Feature = "MToon UV Scroll/Rotation Animation",
                Summary = $"MToon UV scroll/rotation animation has no native representation in {target}.",
                AffectedCount = uvAnimCount,
            });
        }
    }

    private static void EvaluateSpringBoneLoss(VrmDocumentMetadata metadata, VrmConversionTarget target, List<VrmSemanticLossItem> items)
    {
        if (metadata.SpringBone is null || metadata.SpringBone.Springs.Count == 0)
            return;

        VrmConversionLossSeverity severity = target switch
        {
            VrmConversionTarget.Pmx => VrmConversionLossSeverity.Approximated,
            VrmConversionTarget.GltfStandard => VrmConversionLossSeverity.Lost,
            VrmConversionTarget.Vrm0 when metadata.SpringBone.Colliders.Any(static c => string.Equals(c.ShapeType, "capsule", StringComparison.OrdinalIgnoreCase)) => VrmConversionLossSeverity.Truncated,
            _ => VrmConversionLossSeverity.Preserved,
        };

        items.Add(new VrmSemanticLossItem
        {
            Code = "VRM_SPRING_BONE",
            Category = "Physics",
            Severity = severity,
            Feature = "SpringBone Secondary Physics",
            Summary = target switch
            {
                VrmConversionTarget.Pmx => "VRM SpringBone chains and colliders are approximated as PMX rigid bodies and joints with different solver dynamics.",
                VrmConversionTarget.GltfStandard => "Standard glTF 2.0 has no secondary physics simulation; SpringBone chains are dropped.",
                VrmConversionTarget.Vrm0 when severity == VrmConversionLossSeverity.Truncated => "VRM 1.0 capsule colliders truncate when downgraded to VRM 0.x sphere-only colliders.",
                _ => "SpringBone chains and colliders are preserved.",
            },
            AffectedCount = metadata.SpringBone.Springs.Count,
        });
    }

    private static void EvaluateNodeConstraintLoss(VrmDocumentMetadata metadata, VrmConversionTarget target, List<VrmSemanticLossItem> items)
    {
        if (metadata.NodeConstraints.Count == 0)
            return;

        VrmConversionLossSeverity severity = target == VrmConversionTarget.Vrm1
            ? VrmConversionLossSeverity.Preserved
            : VrmConversionLossSeverity.Lost;

        items.Add(new VrmSemanticLossItem
        {
            Code = "VRM_NODE_CONSTRAINT",
            Category = "Constraint",
            Severity = severity,
            Feature = "VRM 1.0 Node Constraints (VRMC_node_constraint)",
            Summary = target switch
            {
                VrmConversionTarget.Vrm1 => "VRM 1.0 node constraints (roll/aim/rotation) are preserved.",
                VrmConversionTarget.Vrm0 => "VRM 0.x does not support VRMC_node_constraint (roll/aim/rotation); node constraints will be lost.",
                VrmConversionTarget.GltfStandard => "Standard glTF 2.0 does not support VRMC_node_constraint; node constraints will be lost.",
                _ => "PMX does not natively represent VRMC_node_constraint (roll/aim/rotation) semantics; node constraints will be lost.",
            },
            AffectedCount = metadata.NodeConstraints.Count,
        });
    }

    private static void EvaluateFirstPersonAndLookAtLoss(VrmDocumentMetadata metadata, VrmConversionTarget target, List<VrmSemanticLossItem> items)
    {
        if (metadata.FirstPerson is not null && target is VrmConversionTarget.Pmx or VrmConversionTarget.GltfStandard)
        {
            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_FIRST_PERSON",
                Category = "FirstPerson",
                Severity = VrmConversionLossSeverity.Lost,
                Feature = "First-Person Mesh Visibility Annotations",
                Summary = $"VRM first-person rendering annotations cannot be represented in {target}.",
                AffectedCount = Math.Max(1, metadata.FirstPerson.MeshAnnotationCount),
            });
        }

        if (metadata.LookAt is not null && target is VrmConversionTarget.Pmx or VrmConversionTarget.GltfStandard)
        {
            items.Add(new VrmSemanticLossItem
            {
                Code = "VRM_LOOK_AT",
                Category = "LookAt",
                Severity = VrmConversionLossSeverity.Lost,
                Feature = "LookAt Eye/Bone Tracking Curves",
                Summary = $"VRM LookAt tracking range maps cannot be represented natively in {target}.",
                AffectedCount = 1,
            });
        }
    }

    private static void EvaluateUnknownExtensionLoss(VrmDocumentMetadata metadata, VrmConversionTarget target, List<VrmSemanticLossItem> items)
    {
        if (metadata.UnknownExtensions.Count == 0)
            return;

        VrmConversionLossSeverity severity = target == VrmConversionTarget.Pmx
            ? VrmConversionLossSeverity.Lost
            : VrmConversionLossSeverity.Preserved;

        items.Add(new VrmSemanticLossItem
        {
            Code = "VRM_UNKNOWN_EXTENSION",
            Category = "Extension",
            Severity = severity,
            Feature = $"Additional glTF/VRM Extensions ({string.Join(", ", metadata.UnknownExtensions)})",
            Summary = severity == VrmConversionLossSeverity.Lost
                ? "Unrecognized glTF/VRM extensions cannot be represented in PMX and will be omitted unless archived externally."
                : "Unrecognized glTF extensions are preserved verbatim through glTF extension passthrough.",
            AffectedCount = metadata.UnknownExtensions.Count,
        });
    }

    private static IReadOnlyList<string> CollectUnknownExtensions(GltfDocument doc, HashSet<string> knownCoreExtensions)
    {
        SortedSet<string> unknown = new(StringComparer.Ordinal);
        void AddKeys(IReadOnlyDictionary<string, JsonNode?> extensions)
        {
            foreach (string key in extensions.Keys)
            {
                if (!knownCoreExtensions.Contains(key))
                    unknown.Add(key);
            }
        }

        AddKeys(doc.Extensions);
        foreach (GltfScene s in doc.Scenes) AddKeys(s.Extensions);
        foreach (GltfNode n in doc.Nodes) AddKeys(n.Extensions);
        foreach (GltfMesh m in doc.Meshes)
        {
            AddKeys(m.Extensions);
            foreach (GltfMeshPrimitive p in m.Primitives) AddKeys(p.Extensions);
        }
        foreach (GltfSkin sk in doc.Skins) AddKeys(sk.Extensions);
        foreach (GltfMaterial mat in doc.Materials) AddKeys(mat.Extensions);
        foreach (GltfTexture tex in doc.Textures) AddKeys(tex.Extensions);
        foreach (GltfImage img in doc.Images) AddKeys(img.Extensions);
        foreach (GltfSampler smp in doc.Samplers) AddKeys(smp.Extensions);
        foreach (GltfAccessor acc in doc.Accessors) AddKeys(acc.Extensions);
        foreach (GltfBufferView bv in doc.BufferViews) AddKeys(bv.Extensions);
        foreach (GltfBuffer buf in doc.Buffers) AddKeys(buf.Extensions);
        foreach (GltfAnimation anim in doc.Animations) AddKeys(anim.Extensions);
        foreach (GltfCamera cam in doc.Cameras) AddKeys(cam.Extensions);
        return unknown.ToList();
    }

    private static void ValidateMorphTargetIndex(GltfDocument doc, int meshIndex, int targetIndex, string path)
    {
        if ((uint)meshIndex >= (uint)doc.Meshes.Count)
            throw new InvalidDataException($"{path}.mesh index {meshIndex} is out of range [0, {doc.Meshes.Count}).");

        int targetCount = 0;
        foreach (GltfMeshPrimitive prim in doc.Meshes[meshIndex].Primitives)
        {
            if (prim.Targets.Count > targetCount)
                targetCount = prim.Targets.Count;
        }

        if ((uint)targetIndex >= (uint)targetCount)
            throw new InvalidDataException($"{path}.index ({targetIndex}) is out of range [0, {targetCount}) for mesh {meshIndex}.");
    }

    private static float ValidateNonNegative(float value, string path)
    {
        if (value < 0f)
            throw new InvalidDataException($"VRM '{path}' ({value}) must be non-negative.");
        return value;
    }

    private static float ValidateUnitRange(float value, string path)
    {
        if (value < 0f || value > 1f)
            throw new InvalidDataException($"VRM '{path}' ({value}) must be within [0, 1].");
        return value;
    }

    private static void ValidateNodeIndex(GltfDocument doc, int nodeIndex, string path)
    {
        if ((uint)nodeIndex >= (uint)doc.Nodes.Count)
            throw new InvalidDataException($"{path} node index {nodeIndex} is out of range [0, {doc.Nodes.Count}).");
    }

    private static void ValidateMaterialIndex(GltfDocument doc, int materialIndex, string path)
    {
        if ((uint)materialIndex >= (uint)doc.Materials.Count)
            throw new InvalidDataException($"{path} material index {materialIndex} is out of range [0, {doc.Materials.Count}).");
    }

    private static void ValidateTextureIndex(GltfDocument doc, int textureIndex, string path)
    {
        if ((uint)textureIndex >= (uint)doc.Textures.Count)
            throw new InvalidDataException($"{path} texture index {textureIndex} is out of range [0, {doc.Textures.Count}).");
    }

    private static int? ReadValidatedOptionalTextureIndex(GltfDocument doc, JsonObject obj, string name, string path)
    {
        int? idx = GetOptionalInt(obj, name, path);
        if (idx is int i)
        {
            if (i == -1)
                return null;
            ValidateTextureIndex(doc, i, $"{path}.{name}");
        }
        return idx;
    }

    private static int? ReadValidatedTextureInfoIndex(GltfDocument doc, JsonObject obj, string name, string path)
    {
        JsonObject? texInfo = GetOptionalObject(obj, name, path);
        if (texInfo is null)
            return null;
        int idx = GetRequiredInt(texInfo, "index", $"{path}.{name}");
        ValidateTextureIndex(doc, idx, $"{path}.{name}.index");
        return idx;
    }

    private static JsonObject GetRequiredObject(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            throw new InvalidDataException($"Missing required VRM object '{path}.{name}'.");
        if (node is not JsonObject child)
            throw new InvalidDataException($"VRM '{path}.{name}' must be an object.");
        return child;
    }

    private static JsonObject? GetOptionalObject(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is not JsonObject child)
            throw new InvalidDataException($"VRM '{path}.{name}' must be an object.");
        return child;
    }

    private static string GetRequiredString(JsonObject obj, string name, string path)
    {
        string? value = GetOptionalString(obj, name, path);
        if (value is null)
            throw new InvalidDataException($"Missing required VRM string '{path}.{name}'.");
        return value;
    }

    private static string GetRequiredNonEmptyString(JsonObject obj, string name, string path)
    {
        string value = GetRequiredString(obj, name, path);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"VRM '{path}.{name}' must not be empty or whitespace.");
        return value;
    }

    private static string? GetOptionalString(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is JsonValue val && val.TryGetValue(out string? s))
            return s;
        throw new InvalidDataException($"VRM '{path}.{name}' must be a string.");
    }

    private static bool? GetOptionalBool(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is JsonValue val && val.TryGetValue(out bool b))
            return b;
        throw new InvalidDataException($"VRM '{path}.{name}' must be a boolean.");
    }

    private static int GetRequiredInt(JsonObject obj, string name, string path)
    {
        int? value = GetOptionalInt(obj, name, path);
        if (value is null)
            throw new InvalidDataException($"Missing required VRM integer '{path}.{name}'.");
        return value.Value;
    }

    private static int? GetOptionalInt(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        return ReadRequiredIntNode(node, $"{path}.{name}");
    }

    private static int ReadRequiredIntNode(JsonNode? node, string path)
    {
        if (GltfDocumentValidator.TryReadInt32(node, out int value))
            return value;
        throw new InvalidDataException($"VRM '{path}' must be an integer.");
    }

    private static float ReadFiniteFloatNode(JsonNode? node, string path)
    {
        if (GltfDocumentValidator.TryReadFiniteFloat(node, out float value))
            return value;
        throw new InvalidDataException($"VRM '{path}' must be a finite 32-bit float.");
    }

    private static float? GetOptionalFloat(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        return ReadFiniteFloatNode(node, $"{path}.{name}");
    }

    private static IReadOnlyList<string> ParseRequiredNonEmptyStringArray(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            throw new InvalidDataException($"Missing required VRM array '{path}.{name}'.");
        if (node is not JsonArray arr)
            throw new InvalidDataException($"VRM '{path}.{name}' must be an array.");
        if (arr.Count == 0)
            throw new InvalidDataException($"VRM '{path}.{name}' must contain at least one non-empty string.");

        List<string> list = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is JsonValue val && val.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                list.Add(s);
            else
                throw new InvalidDataException($"VRM '{path}.{name}[{i}]' must be a non-empty string.");
        }
        return list;
    }

    private static IReadOnlyList<string> ParseStringArray(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return [];
        if (node is not JsonArray arr)
            throw new InvalidDataException($"VRM '{path}.{name}' must be an array.");

        List<string> list = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i] is JsonValue val && val.TryGetValue(out string? s))
                list.Add(s);
            else
                throw new InvalidDataException($"VRM '{path}.{name}[{i}]' must be a string.");
        }
        return list;
    }

    private static float[]? ParseOptionalFloatArray(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is not JsonArray arr)
            throw new InvalidDataException($"VRM '{path}.{name}' must be an array.");

        float[] values = new float[arr.Count];
        for (int i = 0; i < arr.Count; i++)
            values[i] = ReadFiniteFloatNode(arr[i], $"{path}.{name}[{i}]");
        return values;
    }

    private static float[]? ParseOptionalFixedFloatArray(JsonObject obj, string name, string path, int expectedLength)
    {
        float[]? values = ParseOptionalFloatArray(obj, name, path);
        if (values is not null && values.Length != expectedLength)
            throw new InvalidDataException($"VRM '{path}.{name}' must have exactly {expectedLength} elements (got {values.Length}).");
        return values;
    }

    private static float[] ParseRequiredFixedFloatArray(JsonObject obj, string name, string path, int expectedLength)
    {
        float[]? values = ParseOptionalFixedFloatArray(obj, name, path, expectedLength);
        if (values is null)
            throw new InvalidDataException($"Missing required VRM array '{path}.{name}'.");
        return values;
    }

    private static float[]? ParseOptionalVector3Object(JsonObject obj, string name, string path)
    {
        JsonObject? vec = GetOptionalObject(obj, name, path);
        if (vec is null)
            return null;
        float x = GetOptionalFloat(vec, "x", $"{path}.{name}") ?? 0f;
        float y = GetOptionalFloat(vec, "y", $"{path}.{name}") ?? 0f;
        float z = GetOptionalFloat(vec, "z", $"{path}.{name}") ?? 0f;
        return [x, y, z];
    }
}
