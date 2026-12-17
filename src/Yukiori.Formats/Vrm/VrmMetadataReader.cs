// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json.Nodes;
using Yukiori.Formats.Gltf;

namespace Yukiori.Formats.Vrm;

/// <summary>Semantic reader and pre-write loss classifier for VRM 0.x and VRM 1.0 extensions.</summary>
public static class VrmMetadataReader
{
    private static readonly HashSet<string> KnownCoreVrmExtensions = new(StringComparer.Ordinal)
    {
        VrmExtensionNames.Vrm0,
        VrmExtensionNames.Vrm1,
        VrmExtensionNames.Vrm1MaterialsMtoon,
        VrmExtensionNames.Vrm1SpringBone,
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

        IReadOnlyList<string> unknownExtensions = CollectUnknownExtensions(document);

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

            int meshAnnotCount = fpObj.TryGetPropertyValue("meshAnnotations", out JsonNode? annNode) && annNode is JsonArray annArr
                ? annArr.Count
                : 0;

            firstPerson = new VrmFirstPersonInfo
            {
                FirstPersonBoneNodeIndex = fpBone,
                MeshAnnotationCount = meshAnnotCount,
            };

            string? lookAtType = GetOptionalString(fpObj, "lookAtTypeName", "VRM.firstPerson");
            bool hasCurves =
                fpObj.ContainsKey("lookAtHorizontalInner") ||
                fpObj.ContainsKey("lookAtHorizontalOuter") ||
                fpObj.ContainsKey("lookAtVerticalDown") ||
                fpObj.ContainsKey("lookAtVerticalUp");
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

        string? violent = GetOptionalString(metaObj, "violentUssageName", "VRM.meta")
            ?? GetOptionalString(metaObj, "violentUsageName", "VRM.meta");
        string? sexual = GetOptionalString(metaObj, "sexualUssageName", "VRM.meta")
            ?? GetOptionalString(metaObj, "sexualUsageName", "VRM.meta");
        string? commercial = GetOptionalString(metaObj, "commercialUssageName", "VRM.meta")
            ?? GetOptionalString(metaObj, "commercialUsageName", "VRM.meta");

        return new VrmMetaInfo
        {
            Title = GetOptionalString(metaObj, "title", "VRM.meta"),
            Version = GetOptionalString(metaObj, "version", "VRM.meta"),
            Authors = string.IsNullOrEmpty(author) ? [] : [author],
            ContactInformation = GetOptionalString(metaObj, "contactInformation", "VRM.meta"),
            References = string.IsNullOrEmpty(reference) ? [] : [reference],
            ThumbnailTextureIndex = thumbTex,
            LicenseName = GetOptionalString(metaObj, "licenseName", "VRM.meta"),
            OtherLicenseUrl = GetOptionalString(metaObj, "otherLicenseUrl", "VRM.meta")
                ?? GetOptionalString(metaObj, "otherPermissionUrl", "VRM.meta"),
            AvatarPermission = GetOptionalString(metaObj, "allowedUserName", "VRM.meta"),
            AllowExcessivelyViolentUsage = ParseVrm0AllowFlag(violent),
            AllowExcessivelySexualUsage = ParseVrm0AllowFlag(sexual),
            CommercialUsage = commercial,
            RawMeta = metaObj.DeepClone().AsObject(),
        };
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

                string boneName = GetRequiredString(boneObj, "bone", $"VRM.humanoid.humanBones[{i}]");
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
                    if ((uint)meshIdx >= (uint)doc.Meshes.Count)
                        throw new InvalidDataException($"{path}.binds[{b}].mesh index {meshIdx} is out of range [0, {doc.Meshes.Count}).");

                    int targetIdx = GetRequiredInt(bindObj, "index", $"{path}.binds[{b}]");
                    if (targetIdx < 0)
                        throw new InvalidDataException($"{path}.binds[{b}].index ({targetIdx}) must be non-negative.");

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
                for (int m = 0; m < doc.Materials.Count; m++)
                {
                    if (string.Equals(doc.Materials[m].Name, name, StringComparison.Ordinal))
                    {
                        matIndex = m;
                        break;
                    }
                }
            }

            JsonObject? floats = GetOptionalObject(matObj, "floatProperties", path);
            JsonObject? vectors = GetOptionalObject(matObj, "vectorProperties", path);
            JsonObject? textures = GetOptionalObject(matObj, "textureProperties", path);

            string? outlineMode = null;
            if (floats is not null && GetOptionalFloat(floats, "_OutlineWidthMode", $"{path}.floatProperties") is float modeVal)
            {
                outlineMode = (int)MathF.Round(modeVal) switch
                {
                    0 => "none",
                    1 => "worldCoordinates",
                    2 => "screenCoordinates",
                    _ => modeVal.ToString(System.Globalization.CultureInfo.InvariantCulture),
                };
            }

            results.Add(new VrmMtoonMaterialInfo
            {
                MaterialIndex = matIndex,
                MaterialName = name ?? (matIndex >= 0 ? doc.Materials[matIndex].Name : null),
                ShaderName = shader,
                SpecVersion = "0.0",
                RenderQueueOffsetNumber = GetOptionalInt(matObj, "renderQueue", path) ?? 0,
                ShadeColorFactor = vectors is not null ? ParseOptionalFloatArray(vectors, "_ShadeColor", $"{path}.vectorProperties") : null,
                ShadeMultiplyTextureIndex = textures is not null ? ReadValidatedOptionalTextureIndex(doc, textures, "_ShadeTexture", $"{path}.textureProperties") : null,
                ShadingShiftFactor = floats is not null ? GetOptionalFloat(floats, "_ShadeShift", $"{path}.floatProperties") : null,
                ShadingToonyFactor = floats is not null ? GetOptionalFloat(floats, "_ShadeToony", $"{path}.floatProperties") : null,
                GiEqualizationFactor = floats is not null ? GetOptionalFloat(floats, "_IndirectLightIntensity", $"{path}.floatProperties") : null,
                MatcapTextureIndex = textures is not null ? ReadValidatedOptionalTextureIndex(doc, textures, "_SphereAdd", $"{path}.textureProperties") : null,
                ParametricRimColorFactor = vectors is not null ? ParseOptionalFloatArray(vectors, "_RimColor", $"{path}.vectorProperties") : null,
                ParametricRimFresnelPowerFactor = floats is not null ? GetOptionalFloat(floats, "_RimFresnelPower", $"{path}.floatProperties") : null,
                ParametricRimLiftFactor = floats is not null ? GetOptionalFloat(floats, "_RimLift", $"{path}.floatProperties") : null,
                RimLightingMixFactor = floats is not null ? GetOptionalFloat(floats, "_RimLightingMix", $"{path}.floatProperties") : null,
                RimMultiplyTextureIndex = textures is not null ? ReadValidatedOptionalTextureIndex(doc, textures, "_RimTexture", $"{path}.textureProperties") : null,
                OutlineWidthMode = outlineMode,
                OutlineWidthFactor = floats is not null ? GetOptionalFloat(floats, "_OutlineWidth", $"{path}.floatProperties") : null,
                OutlineWidthMultiplyTextureIndex = textures is not null ? ReadValidatedOptionalTextureIndex(doc, textures, "_OutlineWidthTexture", $"{path}.textureProperties") : null,
                OutlineColorFactor = vectors is not null ? ParseOptionalFloatArray(vectors, "_OutlineColor", $"{path}.vectorProperties") : null,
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
                        float radius = GetOptionalFloat(colObj, "radius", $"{path}.colliders[{c}]") ?? 0f;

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

                float stiffness = GetOptionalFloat(bgObj, "stiffiness", path)
                    ?? GetOptionalFloat(bgObj, "stiffness", path)
                    ?? 1f;
                float gravityPower = GetOptionalFloat(bgObj, "gravityPower", path) ?? 0f;
                float[] gravityDir = ParseOptionalVector3Object(bgObj, "gravityDir", path) ?? [0f, -1f, 0f];
                float dragForce = GetOptionalFloat(bgObj, "dragForce", path) ?? 0.4f;
                float hitRadius = GetOptionalFloat(bgObj, "hitRadius", path) ?? 0.02f;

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
                            GravityDir = gravityDir,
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
            int count = fpObj.TryGetPropertyValue("meshAnnotations", out JsonNode? annNode) && annNode is JsonArray arr ? arr.Count : 0;
            firstPerson = new VrmFirstPersonInfo { MeshAnnotationCount = count };
        }

        VrmLookAtInfo? lookAt = null;
        if (GetOptionalObject(vrmObj, "lookAt", VrmExtensionNames.Vrm1) is { } lookObj)
        {
            lookAt = new VrmLookAtInfo
            {
                Type = GetOptionalString(lookObj, "type", "VRMC_vrm.lookAt"),
                OffsetFromHeadBone = ParseOptionalFloatArray(lookObj, "offsetFromHeadBone", "VRMC_vrm.lookAt"),
                HasRangeMapCurves =
                    lookObj.ContainsKey("rangeMapHorizontalInner") ||
                    lookObj.ContainsKey("rangeMapHorizontalOuter") ||
                    lookObj.ContainsKey("rangeMapVerticalDown") ||
                    lookObj.ContainsKey("rangeMapVerticalUp"),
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

        return new VrmDocumentMetadata
        {
            SpecVersion = VrmSpecVersion.Vrm1,
            RawSpecVersion = specVersion,
            Meta = meta,
            Humanoid = humanoid,
            Expressions = expressions,
            MtoonMaterials = mtoonMaterials,
            SpringBone = springBone,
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
            Title = GetRequiredString(metaObj, "name", path),
            Version = GetOptionalString(metaObj, "version", path),
            Authors = ParseStringArray(metaObj, "authors", path),
            CopyrightInformation = GetOptionalString(metaObj, "copyrightInformation", path),
            ContactInformation = GetOptionalString(metaObj, "contactInformation", path),
            References = ParseStringArray(metaObj, "references", path),
            ThirdPartyLicenses = GetOptionalString(metaObj, "thirdPartyLicenses", path),
            ThumbnailImageIndex = thumbImg,
            LicenseUrl = GetRequiredString(metaObj, "licenseUrl", path),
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
            RawMeta = metaObj.DeepClone().AsObject(),
        };
    }

    private static VrmHumanoidInfo ParseVrm1Humanoid(GltfDocument doc, JsonObject humObj)
    {
        JsonObject bonesObj = GetRequiredObject(humObj, "humanBones", "VRMC_vrm.humanoid");
        Dictionary<string, VrmHumanBone> bones = new(StringComparer.Ordinal);

        foreach ((string boneName, JsonNode? val) in bonesObj)
        {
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
                if (val is not JsonObject itemObj)
                    throw new InvalidDataException($"VRMC_vrm.expressions.preset.{presetName} must be an object.");
                results.Add(ParseVrm1ExpressionItem(doc, presetName, presetName, isPreset: true, itemObj, $"VRMC_vrm.expressions.preset.{presetName}"));
            }
        }

        if (GetOptionalObject(exprObj, "custom", "VRMC_vrm.expressions") is { } customObj)
        {
            foreach ((string customName, JsonNode? val) in customObj)
            {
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
                int targetIdx = GetRequiredInt(bindObj, "index", $"{path}.morphTargetBinds[{i}]");
                if (targetIdx < 0)
                    throw new InvalidDataException($"{path}.morphTargetBinds[{i}].index ({targetIdx}) must be non-negative.");
                float weight = GetOptionalFloat(bindObj, "weight", $"{path}.morphTargetBinds[{i}]") ?? 0f;

                morphBinds.Add(new VrmMorphTargetBind
                {
                    NodeIndex = nodeIdx,
                    MeshIndex = doc.Nodes[nodeIdx].Mesh,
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
                    TargetValue = ParseOptionalFloatArray(bindObj, "targetValue", $"{path}.materialColorBinds[{i}]") ?? [],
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
                    Scale = ParseOptionalFloatArray(bindObj, "scale", $"{path}.textureTransformBinds[{i}]"),
                    Offset = ParseOptionalFloatArray(bindObj, "offset", $"{path}.textureTransformBinds[{i}]"),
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
                ShadeColorFactor = ParseOptionalFloatArray(ext, "shadeColorFactor", path),
                ShadeMultiplyTextureIndex = ReadValidatedTextureInfoIndex(doc, ext, "shadeMultiplyTexture", path),
                ShadingShiftFactor = GetOptionalFloat(ext, "shadingShiftFactor", path),
                ShadingToonyFactor = GetOptionalFloat(ext, "shadingToonyFactor", path),
                GiEqualizationFactor = GetOptionalFloat(ext, "giEqualizationFactor", path),
                MatcapFactor = ParseOptionalFloatArray(ext, "matcapFactor", path),
                MatcapTextureIndex = ReadValidatedTextureInfoIndex(doc, ext, "matcapTexture", path),
                ParametricRimColorFactor = ParseOptionalFloatArray(ext, "parametricRimColorFactor", path),
                ParametricRimFresnelPowerFactor = GetOptionalFloat(ext, "parametricRimFresnelPowerFactor", path),
                ParametricRimLiftFactor = GetOptionalFloat(ext, "parametricRimLiftFactor", path),
                RimLightingMixFactor = GetOptionalFloat(ext, "rimLightingMixFactor", path),
                RimMultiplyTextureIndex = ReadValidatedTextureInfoIndex(doc, ext, "rimMultiplyTexture", path),
                OutlineWidthMode = GetOptionalString(ext, "outlineWidthMode", path),
                OutlineWidthFactor = GetOptionalFloat(ext, "outlineWidthFactor", path),
                OutlineWidthMultiplyTextureIndex = ReadValidatedTextureInfoIndex(doc, ext, "outlineWidthMultiplyTexture", path),
                OutlineColorFactor = ParseOptionalFloatArray(ext, "outlineColorFactor", path),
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

                if (GetOptionalObject(shapeObj, "sphere", $"{path}.shape") is { } sphereObj)
                {
                    colliders.Add(new VrmSpringBoneCollider
                    {
                        NodeIndex = nodeIdx,
                        ShapeType = "sphere",
                        Offset = ParseOptionalFloatArray(sphereObj, "offset", $"{path}.shape.sphere") ?? [0f, 0f, 0f],
                        Radius = GetOptionalFloat(sphereObj, "radius", $"{path}.shape.sphere") ?? 0f,
                    });
                }
                else if (GetOptionalObject(shapeObj, "capsule", $"{path}.shape") is { } capsuleObj)
                {
                    colliders.Add(new VrmSpringBoneCollider
                    {
                        NodeIndex = nodeIdx,
                        ShapeType = "capsule",
                        Offset = ParseOptionalFloatArray(capsuleObj, "offset", $"{path}.shape.capsule") ?? [0f, 0f, 0f],
                        Radius = GetOptionalFloat(capsuleObj, "radius", $"{path}.shape.capsule") ?? 0f,
                        Tail = ParseOptionalFloatArray(capsuleObj, "tail", $"{path}.shape.capsule") ?? [0f, 0f, 0f],
                    });
                }
                else
                {
                    throw new InvalidDataException($"{path}.shape must define either 'sphere' or 'capsule'.");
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
                            HitRadius = GetOptionalFloat(jObj, "hitRadius", jPath) ?? 0f,
                            Stiffness = GetOptionalFloat(jObj, "stiffness", jPath) ?? 1f,
                            GravityPower = GetOptionalFloat(jObj, "gravityPower", jPath) ?? 0f,
                            GravityDir = ParseOptionalFloatArray(jObj, "gravityDir", jPath) ?? [0f, -1f, 0f],
                            DragForce = GetOptionalFloat(jObj, "dragForce", jPath) ?? 0.5f,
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

    private static IReadOnlyList<string> CollectUnknownExtensions(GltfDocument doc)
    {
        SortedSet<string> unknown = new(StringComparer.Ordinal);
        void AddKeys(IReadOnlyDictionary<string, JsonNode?> extensions)
        {
            foreach (string key in extensions.Keys)
            {
                if (!KnownCoreVrmExtensions.Contains(key))
                    unknown.Add(key);
            }
        }

        AddKeys(doc.Extensions);
        foreach (GltfNode n in doc.Nodes) AddKeys(n.Extensions);
        foreach (GltfMesh m in doc.Meshes)
        {
            AddKeys(m.Extensions);
            foreach (GltfMeshPrimitive p in m.Primitives) AddKeys(p.Extensions);
        }
        foreach (GltfMaterial mat in doc.Materials) AddKeys(mat.Extensions);
        foreach (GltfTexture tex in doc.Textures) AddKeys(tex.Extensions);
        foreach (GltfImage img in doc.Images) AddKeys(img.Extensions);
        return unknown.ToList();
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
            if (i < 0)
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
        if (node is JsonValue val)
        {
            if (val.TryGetValue(out int i))
                return i;
            if (val.TryGetValue(out long l) && l >= int.MinValue && l <= int.MaxValue)
                return (int)l;
        }
        throw new InvalidDataException($"VRM '{path}' must be an integer.");
    }

    private static float? GetOptionalFloat(JsonObject obj, string name, string path)
    {
        if (!obj.TryGetPropertyValue(name, out JsonNode? node) || node is null)
            return null;
        if (node is JsonValue val && val.TryGetValue(out double d) && double.IsFinite(d))
            return (float)d;
        throw new InvalidDataException($"VRM '{path}.{name}' must be a finite number.");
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
        {
            if (arr[i] is JsonValue val && val.TryGetValue(out double d) && double.IsFinite(d))
                values[i] = (float)d;
            else
                throw new InvalidDataException($"VRM '{path}.{name}[{i}]' must be a finite number.");
        }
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
