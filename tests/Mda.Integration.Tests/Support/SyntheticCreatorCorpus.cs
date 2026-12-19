// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using Yukiori.Formats;

namespace Mda.Integration.Tests;

/// <summary>
/// Deterministic, copyright-free procedural asset corpus for creator workflow acceptance
/// and headless UI gallery capture: PMX 2.1 characters (41 bones with IK/Append/hair/skirt
/// chains, 9 semantic materials with decodable PNG textures, rigid/joint/soft-body physics,
/// multi-type morphs), a physical lit stage PMX, duo multi-segment VMDs, camera/light VMD,
/// same-name different-content texture directory variants, and a deterministic PCM WAV track.
/// </summary>
internal static class SyntheticCreatorCorpus
{
    internal sealed record CharacterPalette(
        string Id,
        (byte R, byte G, byte B) Skin,
        (byte R, byte G, byte B) Hair,
        (byte R, byte G, byte B) Eye,
        (byte R, byte G, byte B) Coat,
        (byte R, byte G, byte B) Leather,
        (byte R, byte G, byte B) Metal,
        (byte R, byte G, byte B) Lace);

    internal static readonly CharacterPalette AzureLeadPalette = new(
        "azure-lead",
        Skin: (248, 224, 210),
        Hair: (58, 92, 168),
        Eye: (46, 152, 232),
        Coat: (42, 74, 146),
        Leather: (54, 42, 48),
        Metal: (232, 198, 108),
        Lace: (224, 236, 252));

    internal static readonly CharacterPalette CrimsonPartnerPalette = new(
        "crimson-partner",
        Skin: (245, 220, 206),
        Hair: (176, 62, 86),
        Eye: (226, 128, 52),
        Coat: (166, 44, 68),
        Leather: (44, 34, 38),
        Metal: (218, 212, 226),
        Lace: (252, 228, 236));

    internal static readonly CharacterPalette EmeraldReloadPalette = new(
        "emerald-reload",
        Skin: (246, 222, 208),
        Hair: (36, 146, 118),
        Eye: (72, 214, 156),
        Coat: (28, 138, 104),
        Leather: (62, 52, 36),
        Metal: (244, 212, 84),
        Lace: (214, 250, 236));

    internal sealed record CreatorCorpusBundle(
        string RootDirectory,
        string LeadPmxPath,
        string PartnerPmxPath,
        string StagePmxPath,
        string AlternateTextureVariantDirectory,
        string LeadVmdPath,
        string PartnerVmdPath,
        string SceneCameraLightVmdPath,
        string AudioWavPath,
        PmxModel LeadModel,
        PmxModel PartnerModel,
        PmxModel StageModel,
        VmdMotion LeadMotion,
        VmdMotion PartnerMotion,
        VmdMotion SceneMotion);

    internal static readonly IReadOnlyList<string> CharacterTextureFiles =
    [
        "tex/face_base.png",
        "tex/toon_skin.png",
        "tex/brow_alpha.png",
        "tex/eye_iris.png",
        "tex/eye_highlight.png",
        "tex/hair_strand.png",
        "tex/hair_ring.png",
        "tex/skin_body.png",
        "tex/cloth_coat.png",
        "tex/leather_trim.png",
        "tex/metal_gold.png",
        "tex/env_metal.png",
        "tex/lace_skirt.png",
    ];

    internal static CreatorCorpusBundle MaterializeCorpus(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        Directory.CreateDirectory(rootDirectory);

        string leadDir = Path.Combine(rootDirectory, "lead");
        string partnerDir = Path.Combine(rootDirectory, "partner");
        string stageDir = Path.Combine(rootDirectory, "stage");
        string variantDir = Path.Combine(rootDirectory, "variants", "alt-textures");
        string motionDir = Path.Combine(rootDirectory, "motions");

        Directory.CreateDirectory(leadDir);
        Directory.CreateDirectory(partnerDir);
        Directory.CreateDirectory(stageDir);
        Directory.CreateDirectory(variantDir);
        Directory.CreateDirectory(motionDir);

        PmxModel leadModel = CreateCharacterModel("星宮アオイ", "Aoi_Lead", xOffset: -4.2f);
        PmxModel partnerModel = CreateCharacterModel("紅月レン", "Ren_Partner", xOffset: 4.2f);
        PmxModel stageModel = CreateStageModel();

        WriteCharacterTextureDirectory(leadDir, AzureLeadPalette);
        WriteCharacterTextureDirectory(partnerDir, CrimsonPartnerPalette);
        WriteCharacterTextureDirectory(variantDir, EmeraldReloadPalette);
        WriteStageTextureDirectory(stageDir);

        string leadPmxPath = Path.Combine(leadDir, "lead.pmx");
        string partnerPmxPath = Path.Combine(partnerDir, "partner.pmx");
        string stagePmxPath = Path.Combine(stageDir, "stage.pmx");

        File.WriteAllBytes(leadPmxPath, PmxWriter.ToBytes(leadModel));
        File.WriteAllBytes(partnerPmxPath, PmxWriter.ToBytes(partnerModel));
        File.WriteAllBytes(stagePmxPath, PmxWriter.ToBytes(stageModel));

        VmdMotion leadMotion = CreateDuoLeadMotionVmd(leadModel.Name);
        VmdMotion partnerMotion = CreateDuoPartnerMotionVmd(partnerModel.Name);
        VmdMotion sceneMotion = CreateSceneCameraAndLightVmd();

        string leadVmdPath = Path.Combine(motionDir, "duo_lead.vmd");
        string partnerVmdPath = Path.Combine(motionDir, "duo_partner.vmd");
        string sceneVmdPath = Path.Combine(motionDir, "scene_camera_light.vmd");
        string wavPath = Path.Combine(motionDir, "stage_beat.wav");

        File.WriteAllBytes(leadVmdPath, VmdWriter.ToBytes(leadMotion));
        File.WriteAllBytes(partnerVmdPath, VmdWriter.ToBytes(partnerMotion));
        File.WriteAllBytes(sceneVmdPath, VmdWriter.ToBytes(sceneMotion));
        File.WriteAllBytes(wavPath, CreateDeterministicWav(durationSeconds: 4.0, sampleRate: 48000));

        return new CreatorCorpusBundle(
            rootDirectory,
            leadPmxPath,
            partnerPmxPath,
            stagePmxPath,
            variantDir,
            leadVmdPath,
            partnerVmdPath,
            sceneVmdPath,
            wavPath,
            leadModel,
            partnerModel,
            stageModel,
            leadMotion,
            partnerMotion,
            sceneMotion);
    }

    internal static PmxModel CreateCharacterModel(string name, string englishName, float xOffset = 0f)
    {
        var bones = BuildCharacterBones(xOffset);
        var vertices = new List<PmxVertex>(256);
        var faces = new List<PmxTriangle>(256);
        var materials = new List<PmxMaterial>(9);

        void AddBoxPart(
            Vector3 center,
            Vector3 halfExtents,
            int boneA,
            int boneB = -1,
            float weightA = 1f)
        {
            int v0 = vertices.Count;
            Vector3[] corners =
            [
                // Front (-Z)
                center + new Vector3(-halfExtents.X, -halfExtents.Y, -halfExtents.Z),
                center + new Vector3( halfExtents.X, -halfExtents.Y, -halfExtents.Z),
                center + new Vector3( halfExtents.X,  halfExtents.Y, -halfExtents.Z),
                center + new Vector3(-halfExtents.X,  halfExtents.Y, -halfExtents.Z),
                // Back (+Z)
                center + new Vector3( halfExtents.X, -halfExtents.Y,  halfExtents.Z),
                center + new Vector3(-halfExtents.X, -halfExtents.Y,  halfExtents.Z),
                center + new Vector3(-halfExtents.X,  halfExtents.Y,  halfExtents.Z),
                center + new Vector3( halfExtents.X,  halfExtents.Y,  halfExtents.Z),
            ];
            Vector3[] normals =
            [
                Vector3.Normalize(new Vector3(-0.3f, -0.2f, -1f)),
                Vector3.Normalize(new Vector3( 0.3f, -0.2f, -1f)),
                Vector3.Normalize(new Vector3( 0.3f,  0.2f, -1f)),
                Vector3.Normalize(new Vector3(-0.3f,  0.2f, -1f)),
                Vector3.Normalize(new Vector3( 0.3f, -0.2f,  1f)),
                Vector3.Normalize(new Vector3(-0.3f, -0.2f,  1f)),
                Vector3.Normalize(new Vector3(-0.3f,  0.2f,  1f)),
                Vector3.Normalize(new Vector3( 0.3f,  0.2f,  1f)),
            ];
            Vector2[] uvs =
            [
                new(0, 1), new(1, 1), new(1, 0), new(0, 0),
                new(0, 1), new(1, 1), new(1, 0), new(0, 0),
            ];
            for (int i = 0; i < 8; i++)
                vertices.Add(MakeVertex(corners[i], normals[i], uvs[i], boneA, boneB, weightA));

            int[,] quads =
            {
                { 0, 1, 2, 3 }, // Front
                { 4, 5, 6, 7 }, // Back
                { 3, 2, 7, 6 }, // Top
                { 5, 4, 1, 0 }, // Bottom
                { 1, 4, 7, 2 }, // Right
                { 5, 0, 3, 6 }, // Left
            };
            for (int q = 0; q < 6; q++)
            {
                int a = v0 + quads[q, 0];
                int b = v0 + quads[q, 1];
                int c = v0 + quads[q, 2];
                int d = v0 + quads[q, 3];
                // Left-handed (PMX/DirectX) CW outward winding matching outward vertex normals.
                faces.Add(new PmxTriangle(a, c, b));
                faces.Add(new PmxTriangle(a, d, c));
            }
        }

        void AddGridRibbon(
            Vector3 topLeft,
            Vector3 rightStep,
            Vector3 downStep,
            int cols,
            int rows,
            int topBone,
            int bottomBone,
            int midBone = -1)
        {
            int baseIdx = vertices.Count;
            Vector3 normal = Vector3.Normalize(Vector3.Cross(rightStep, downStep));
            if (normal.LengthSquared() < 1e-4f) normal = -Vector3.UnitZ;

            for (int r = 0; r <= rows; r++)
            {
                float v = rows == 0 ? 0f : (float)r / rows;
                int bA;
                int bB;
                float wA;
                if (midBone >= 0)
                {
                    if (v <= 0.5f)
                    {
                        float t = v * 2f;
                        bA = t >= 0.999f ? midBone : topBone;
                        bB = (t > 0.001f && t < 0.999f) ? midBone : -1;
                        wA = bB >= 0 ? 1f - t : 1f;
                    }
                    else
                    {
                        float t = (v - 0.5f) * 2f;
                        bA = t >= 0.999f ? bottomBone : midBone;
                        bB = (t > 0.001f && t < 0.999f) ? bottomBone : -1;
                        wA = bB >= 0 ? 1f - t : 1f;
                    }
                }
                else
                {
                    float topW = 1f - v;
                    bA = topW <= 0.001f ? bottomBone : topBone;
                    bB = (topW > 0.001f && topW < 0.999f) ? bottomBone : -1;
                    wA = bB >= 0 ? topW : 1f;
                }

                for (int c = 0; c <= cols; c++)
                {
                    float u = cols == 0 ? 0f : (float)c / cols;
                    Vector3 pos = topLeft + rightStep * c + downStep * r;
                    vertices.Add(MakeVertex(pos, normal, new Vector2(u, v), bA, bB, wA));
                }
            }

            int stride = cols + 1;
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    int i00 = baseIdx + r * stride + c;
                    int i10 = i00 + 1;
                    int i01 = i00 + stride;
                    int i11 = i01 + 1;
                    faces.Add(new PmxTriangle(i00, i10, i11));
                    faces.Add(new PmxTriangle(i00, i11, i01));
                }
            }
        }

        int AddMaterialFrom(
            int startFaceCount,
            string matName,
            string matEnglish,
            Vector4 diffuse,
            Vector3 specular,
            float specPower,
            Vector3 ambient,
            PmxDrawModeFlags drawMode,
            float edgeSize,
            int texIndex,
            int sphereIndex = -1,
            PmxSphereMode sphereMode = PmxSphereMode.None,
            PmxToonMode toonMode = PmxToonMode.Common,
            int toonIndex = 0)
        {
            int faceVertexCount = (faces.Count - startFaceCount) * 3;
            materials.Add(new PmxMaterial
            {
                Name = matName,
                EnglishName = matEnglish,
                Diffuse = diffuse,
                Specular = specular,
                SpecularPower = specPower,
                Ambient = ambient,
                DrawMode = drawMode,
                EdgeColor = new Vector4(0.18f, 0.14f, 0.16f, 1f),
                EdgeSize = edgeSize,
                TextureIndex = texIndex,
                SphereTextureIndex = sphereIndex,
                SphereMode = sphereMode,
                ToonMode = toonMode,
                ToonTextureIndex = toonIndex,
                Memo = matEnglish,
                FaceVertexCount = faceVertexCount,
            });
            return materials.Count - 1;
        }

        const PmxDrawModeFlags StandardDraw =
            PmxDrawModeFlags.GroundShadow | PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow | PmxDrawModeFlags.DrawEdge;
        const PmxDrawModeFlags TwoSidedDraw = StandardDraw | PmxDrawModeFlags.BothFaces;

        // 0. 顔_Face (Face)
        int faceStart = faces.Count;
        int faceVertexStart = vertices.Count;
        AddBoxPart(new Vector3(xOffset, 14.2f, 0f), new Vector3(1.05f, 1.15f, 0.95f), boneA: 7);
        AddMaterialFrom(faceStart, "顔_Face", "Face",
            new Vector4(1f, 0.96f, 0.94f, 1f), new Vector3(0.08f), 4f, new Vector3(0.55f),
            StandardDraw, 0.6f, texIndex: 0, toonMode: PmxToonMode.Separate, toonIndex: 1);

        // 1. 眉_Eyebrow (Face)
        int browStart = faces.Count;
        AddBoxPart(new Vector3(xOffset - 0.42f, 14.65f, -0.98f), new Vector3(0.28f, 0.07f, 0.04f), boneA: 7);
        AddBoxPart(new Vector3(xOffset + 0.42f, 14.65f, -0.98f), new Vector3(0.28f, 0.07f, 0.04f), boneA: 7);
        AddMaterialFrom(browStart, "眉_Eyebrow", "Eyebrow",
            new Vector4(0.95f, 0.95f, 0.95f, 1f), Vector3.Zero, 2f, new Vector3(0.45f),
            TwoSidedDraw, 0.3f, texIndex: 2);

        // 2. 目_EyeIris (Eye)
        int eyeStart = faces.Count;
        int eyeVertexStart = vertices.Count;
        AddBoxPart(new Vector3(xOffset - 0.42f, 14.32f, -0.97f), new Vector3(0.24f, 0.22f, 0.05f), boneA: 8);
        AddBoxPart(new Vector3(xOffset + 0.42f, 14.32f, -0.97f), new Vector3(0.24f, 0.22f, 0.05f), boneA: 9);
        int eyeVertexEnd = vertices.Count;
        AddMaterialFrom(eyeStart, "目_EyeIris", "EyeIris",
            Vector4.One, new Vector3(0.6f), 24f, new Vector3(0.6f),
            TwoSidedDraw, 0.2f, texIndex: 3, sphereIndex: 4, sphereMode: PmxSphereMode.Add);

        // 3. 髪_Hair (Hair - crown + front/back hair chains)
        int hairStart = faces.Count;
        AddBoxPart(new Vector3(xOffset, 15.15f, 0.1f), new Vector3(1.22f, 0.72f, 1.15f), boneA: 7);
        AddGridRibbon(new Vector3(xOffset - 0.85f, 14.95f, -1.02f), new Vector3(0.85f, 0f, 0f), new Vector3(0f, -0.65f, -0.04f), 2, 2, topBone: 31, bottomBone: 32);
        AddGridRibbon(new Vector3(xOffset + 1.05f, 14.85f, 1.08f), new Vector3(-1.05f, 0f, 0f), new Vector3(0f, -1.45f, 0.12f), 2, 3, topBone: 33, bottomBone: 35, midBone: 34);
        AddMaterialFrom(hairStart, "髪_Hair", "Hair",
            new Vector4(0.95f, 0.96f, 1f, 1f), new Vector3(0.35f), 18f, new Vector3(0.45f),
            TwoSidedDraw, 0.9f, texIndex: 5, sphereIndex: 6, sphereMode: PmxSphereMode.Multiply);

        // 4. 肌_SkinBody (Body - neck, arms, legs)
        int skinStart = faces.Count;
        AddBoxPart(new Vector3(xOffset, 12.9f, 0f), new Vector3(0.42f, 0.55f, 0.42f), boneA: 6);
        AddBoxPart(new Vector3(xOffset - 2.35f, 10.7f, 0f), new Vector3(0.34f, 1.45f, 0.34f), boneA: 13, boneB: 14, weightA: 0.6f);
        AddBoxPart(new Vector3(xOffset + 2.35f, 10.7f, 0f), new Vector3(0.34f, 1.45f, 0.34f), boneA: 18, boneB: 19, weightA: 0.6f);
        AddBoxPart(new Vector3(xOffset - 0.72f, 3.6f, 0f), new Vector3(0.42f, 3.1f, 0.42f), boneA: 21, boneB: 22, weightA: 0.5f);
        AddBoxPart(new Vector3(xOffset + 0.72f, 3.6f, 0f), new Vector3(0.42f, 3.1f, 0.42f), boneA: 24, boneB: 25, weightA: 0.5f);
        AddMaterialFrom(skinStart, "肌_SkinBody", "SkinBody",
            new Vector4(1f, 0.95f, 0.92f, 1f), new Vector3(0.12f), 8f, new Vector3(0.5f),
            StandardDraw, 0.7f, texIndex: 7, toonMode: PmxToonMode.Separate, toonIndex: 1);

        // 5. 服_ClothCoat (Body - torso + sleeves)
        int coatStart = faces.Count;
        AddBoxPart(new Vector3(xOffset, 10.8f, 0f), new Vector3(1.38f, 2.05f, 0.88f), boneA: 4, boneB: 5, weightA: 0.5f);
        AddBoxPart(new Vector3(xOffset - 1.95f, 11.7f, 0f), new Vector3(0.48f, 0.95f, 0.48f), boneA: 11, boneB: 29, weightA: 0.65f);
        AddBoxPart(new Vector3(xOffset + 1.95f, 11.7f, 0f), new Vector3(0.48f, 0.95f, 0.48f), boneA: 16, boneB: 30, weightA: 0.65f);
        AddMaterialFrom(coatStart, "服_ClothCoat", "ClothCoat",
            new Vector4(0.96f, 0.96f, 0.98f, 1f), new Vector3(0.18f), 10f, new Vector3(0.42f),
            StandardDraw, 1.0f, texIndex: 8);

        // 6. 革_LeatherTrim (Body - belt + boots)
        int leatherStart = faces.Count;
        AddBoxPart(new Vector3(xOffset, 8.65f, 0f), new Vector3(1.42f, 0.34f, 0.94f), boneA: 3);
        AddBoxPart(new Vector3(xOffset - 0.72f, 0.65f, -0.15f), new Vector3(0.48f, 0.65f, 0.72f), boneA: 23);
        AddBoxPart(new Vector3(xOffset + 0.72f, 0.65f, -0.15f), new Vector3(0.48f, 0.65f, 0.72f), boneA: 26);
        AddMaterialFrom(leatherStart, "革_LeatherTrim", "LeatherTrim",
            new Vector4(0.92f, 0.92f, 0.94f, 1f), new Vector3(0.45f), 28f, new Vector3(0.32f),
            StandardDraw, 0.9f, texIndex: 9);

        // 7. 金属_MetalAccessory (Body - hair clip + belt buckle)
        int metalStart = faces.Count;
        AddBoxPart(new Vector3(xOffset - 0.92f, 15.1f, -0.82f), new Vector3(0.32f, 0.16f, 0.12f), boneA: 7);
        AddBoxPart(new Vector3(xOffset, 8.65f, -0.98f), new Vector3(0.38f, 0.28f, 0.10f), boneA: 3);
        int metalMaterialIndex = AddMaterialFrom(metalStart, "金属_MetalAccessory", "MetalAccessory",
            new Vector4(1f, 0.96f, 0.85f, 1f), new Vector3(0.9f, 0.86f, 0.72f), 48f, new Vector3(0.38f),
            StandardDraw, 0.6f, texIndex: 10, sphereIndex: 11, sphereMode: PmxSphereMode.Add);

        // 8. レース_LaceSkirt (Body - translucent cloth + PMX 2.1 TriMesh SoftBody)
        int laceStart = faces.Count;
        int laceVertexStart = vertices.Count;
        AddGridRibbon(
            new Vector3(xOffset - 1.35f, 8.35f, -0.95f),
            new Vector3(1.35f, 0f, 0f),
            new Vector3(0f, -1.25f, -0.18f),
            cols: 2,
            rows: 2,
            topBone: 37,
            bottomBone: 38);
        int laceMaterialIndex = AddMaterialFrom(laceStart, "レース_LaceSkirt", "LaceSkirt",
            new Vector4(1f, 1f, 1f, 0.86f), new Vector3(0.22f), 14f, new Vector3(0.48f),
            TwoSidedDraw, 0.5f, texIndex: 12);

        // Physics: 3 static core bodies + 3 hair chain bodies + 4 skirt chain bodies = 10 rigid bodies, 7 SpringDof6 joints.
        var rigidBodies = BuildCharacterRigidBodies(xOffset);
        var joints = BuildCharacterJoints(xOffset);

        // PMX 2.1 SoftBody bound to レース_LaceSkirt material: pin top row (3 vertices), anchor bottom corners to skirt dynamics.
        var softBodies = new[]
        {
            new PmxSoftBody
            {
                Name = "レース裾ソフト",
                EnglishName = "LaceSkirtSoftBody",
                Type = PmxSoftBodyType.TriMesh,
                MaterialIndex = laceMaterialIndex,
                Group = 2,
                CollisionGroup = 0xFFFB,
                Flags = PmxSoftBodyFlags.BLink,
                BLinkLength = 2,
                ClusterCount = 0,
                TotalMass = 0.85f,
                CollisionMargin = 0.03f,
                AeroModel = 0,
                Config = new PmxSoftBodyConfig(1f, 0.04f, 0f, 0f, 0f, 0f, 0.25f, 0f, 1f, 0.15f, 1f, 0.7f),
                ClusterConfig = new PmxSoftBodyClusterConfig(1f, 0.1f, 0.5f, 0.5f, 0.5f, 0.5f),
                Iterations = new PmxSoftBodyIterations(0, 4, 0, 4),
                MaterialConfig = new PmxSoftBodyMaterialConfig(0.95f, 0.95f, 0.95f),
                Anchors =
                [
                    new PmxSoftBodyAnchor(RigidBodyIndex: 2, VertexIndex: laceVertexStart + 4, NearMode: true),
                    new PmxSoftBodyAnchor(RigidBodyIndex: 6, VertexIndex: laceVertexStart + 6, NearMode: false),
                    new PmxSoftBodyAnchor(RigidBodyIndex: 7, VertexIndex: laceVertexStart + 8, NearMode: false),
                ],
                PinVertexIndices = [laceVertexStart, laceVertexStart + 1, laceVertexStart + 2],
            }
        };

        // 6 valid morphs spanning 5 PmxMorphType values: Position, Group, Uv, Material, Bone.
        var morphs = BuildCharacterMorphs(faceVertexStart, eyeVertexStart, eyeVertexEnd, metalMaterialIndex);

        var displayFrames = new[]
        {
            new PmxDisplayFrame
            {
                Name = "Root", EnglishName = "Root", Type = PmxDisplayFrameType.Special,
                Targets = [new PmxDisplayTarget(PmxDisplayTargetType.Bone, 0)],
            },
            new PmxDisplayFrame
            {
                Name = "表情", EnglishName = "Exp", Type = PmxDisplayFrameType.Special,
                Targets = Enumerable.Range(0, morphs.Count).Select(i => new PmxDisplayTarget(PmxDisplayTargetType.Morph, i)).ToArray(),
            },
            new PmxDisplayFrame
            {
                Name = "体幹・四肢", EnglishName = "Body", Type = PmxDisplayFrameType.Default,
                Targets = new[] { 1, 3, 4, 5, 6, 7, 11, 13, 16, 18, 27, 28 }.Select(i => new PmxDisplayTarget(PmxDisplayTargetType.Bone, i)).ToArray(),
            },
            new PmxDisplayFrame
            {
                Name = "髪・スカート", EnglishName = "HairAndSkirt", Type = PmxDisplayFrameType.Default,
                Targets = Enumerable.Range(31, 10).Select(i => new PmxDisplayTarget(PmxDisplayTargetType.Bone, i)).ToArray(),
            },
        };

        return new PmxModel
        {
            Header = new PmxHeader
            {
                Version = 2.1f,
                HeaderDataSize = 8,
                TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0,
                VertexIndexSize = 2,
                TextureIndexSize = 1,
                MaterialIndexSize = 1,
                BoneIndexSize = 1,
                MorphIndexSize = 1,
                RigidBodyIndexSize = 1,
            },
            Name = name,
            EnglishName = englishName,
            Comment = "Synthetic copyright-free creator test character (PMX 2.1).",
            EnglishComment = "Synthetic copyright-free creator test character (PMX 2.1).",
            Vertices = vertices,
            Faces = faces,
            Textures = CharacterTextureFiles,
            Materials = materials,
            Bones = bones,
            Morphs = morphs,
            DisplayFrames = displayFrames,
            RigidBodies = rigidBodies,
            Joints = joints,
            SoftBodies = softBodies,
        };
    }

    internal static PmxModel CreateStageModel()
    {
        var vertices = new List<PmxVertex>(64);
        var faces = new List<PmxTriangle>(64);
        var materials = new List<PmxMaterial>(4);

        void AddBox(Vector3 center, Vector3 halfExtents)
        {
            int v0 = vertices.Count;
            Vector3[] corners =
            [
                center + new Vector3(-halfExtents.X, -halfExtents.Y, -halfExtents.Z),
                center + new Vector3( halfExtents.X, -halfExtents.Y, -halfExtents.Z),
                center + new Vector3( halfExtents.X,  halfExtents.Y, -halfExtents.Z),
                center + new Vector3(-halfExtents.X,  halfExtents.Y, -halfExtents.Z),
                center + new Vector3( halfExtents.X, -halfExtents.Y,  halfExtents.Z),
                center + new Vector3(-halfExtents.X, -halfExtents.Y,  halfExtents.Z),
                center + new Vector3(-halfExtents.X,  halfExtents.Y,  halfExtents.Z),
                center + new Vector3( halfExtents.X,  halfExtents.Y,  halfExtents.Z),
            ];
            Vector3[] normals =
            [
                Vector3.Normalize(new Vector3(-0.2f, -0.3f, -0.5f)),
                Vector3.Normalize(new Vector3( 0.2f, -0.3f, -0.5f)),
                Vector3.Normalize(new Vector3( 0.2f,  0.9f, -0.3f)),
                Vector3.Normalize(new Vector3(-0.2f,  0.9f, -0.3f)),
                Vector3.Normalize(new Vector3( 0.2f, -0.3f,  0.5f)),
                Vector3.Normalize(new Vector3(-0.2f, -0.3f,  0.5f)),
                Vector3.Normalize(new Vector3(-0.2f,  0.9f,  0.3f)),
                Vector3.Normalize(new Vector3( 0.2f,  0.9f,  0.3f)),
            ];
            Vector2[] uvs =
            [
                new(0, 1), new(1, 1), new(1, 0), new(0, 0),
                new(0, 1), new(1, 1), new(1, 0), new(0, 0),
            ];
            for (int i = 0; i < 8; i++)
                vertices.Add(MakeVertex(corners[i], normals[i], uvs[i], 0));

            int[,] quads =
            {
                { 0, 1, 2, 3 }, { 4, 5, 6, 7 }, { 3, 2, 7, 6 },
                { 5, 4, 1, 0 }, { 1, 4, 7, 2 }, { 5, 0, 3, 6 },
            };
            for (int q = 0; q < 6; q++)
            {
                int a = v0 + quads[q, 0];
                int b = v0 + quads[q, 1];
                int c = v0 + quads[q, 2];
                int d = v0 + quads[q, 3];
                // Left-handed (PMX/DirectX) CW outward winding matching outward vertex normals.
                faces.Add(new PmxTriangle(a, c, b));
                faces.Add(new PmxTriangle(a, d, c));
            }
        }

        void AddMat(int startFaces, string name, string eng, Vector4 diffuse, Vector3 spec, float specPower, int tex)
        {
            materials.Add(new PmxMaterial
            {
                Name = name,
                EnglishName = eng,
                Diffuse = diffuse,
                Specular = spec,
                SpecularPower = specPower,
                Ambient = new Vector3(0.45f),
                DrawMode = PmxDrawModeFlags.GroundShadow | PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow,
                EdgeColor = Vector4.Zero,
                EdgeSize = 0f,
                TextureIndex = tex,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Common,
                ToonTextureIndex = 0,
                Memo = eng,
                FaceVertexCount = (faces.Count - startFaces) * 3,
            });
        }

        int s0 = faces.Count;
        AddBox(new Vector3(0f, -0.4f, 0f), new Vector3(22f, 0.4f, 16f));
        AddMat(s0, "舞台床_Floor", "StageFloor", new Vector4(0.88f, 0.9f, 0.94f, 1f), new Vector3(0.25f), 16f, 0);

        int s1 = faces.Count;
        AddBox(new Vector3(0f, 11f, 11.5f), new Vector3(22f, 11f, 0.5f));
        AddMat(s1, "背景壁_Backdrop", "StageBackdrop", new Vector4(0.82f, 0.86f, 0.95f, 1f), new Vector3(0.15f), 8f, 1);

        int s2 = faces.Count;
        AddBox(new Vector3(-11.5f, 10f, 5.5f), new Vector3(1.1f, 10f, 1.1f));
        AddBox(new Vector3(11.5f, 10f, 5.5f), new Vector3(1.1f, 10f, 1.1f));
        AddMat(s2, "柱_PillarMetal", "StagePillars", new Vector4(0.95f, 0.92f, 0.85f, 1f), new Vector3(0.75f), 36f, 2);

        int s3 = faces.Count;
        AddBox(new Vector3(0f, 0.35f, 4.5f), new Vector3(9.5f, 0.35f, 2.5f));
        AddMat(s3, "台座_PodiumCloth", "StagePodium", new Vector4(0.9f, 0.82f, 0.86f, 1f), new Vector3(0.18f), 10f, 3);

        var stageBones = new[]
        {
            new PmxBone
            {
                Name = "全ての親", EnglishName = "StageRoot", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl,
            },
            new PmxBone
            {
                Name = "照明アンカー", EnglishName = "LightAnchor", Position = new Vector3(0f, 12f, -4f), ParentIndex = 0, DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl,
            },
        };

        var stageRigidBodies = new[]
        {
            new PmxRigidBody
            {
                Name = "床コリジョン", EnglishName = "FloorCollider", BoneIndex = 0, Group = 0, CollisionGroup = 0xFFFF,
                Shape = PmxRigidBodyShape.Box, ShapeSize = new Vector3(22f, 0.4f, 16f),
                Translation = new Vector3(0f, -0.4f, 0f), Rotation = Vector3.Zero,
                Mass = 0f, TranslationDamping = 0f, RotationDamping = 0f, Repulsion = 0.05f, Friction = 0.6f,
                Operation = PmxRigidBodyOperation.Static,
            },
        };

        return new PmxModel
        {
            Header = new PmxHeader
            {
                Version = 2.1f,
                HeaderDataSize = 8,
                TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0,
                VertexIndexSize = 2,
                TextureIndexSize = 1,
                MaterialIndexSize = 1,
                BoneIndexSize = 1,
                MorphIndexSize = 1,
                RigidBodyIndexSize = 1,
            },
            Name = "光影ステージ",
            EnglishName = "SyntheticLitStage",
            Comment = "Synthetic copyright-free physical lit stage (PMX 2.1).",
            EnglishComment = "Synthetic copyright-free physical lit stage (PMX 2.1).",
            Vertices = vertices,
            Faces = faces,
            Textures = ["tex/stage_floor.png", "tex/stage_backdrop.png", "tex/stage_pillar.png", "tex/stage_podium.png"],
            Materials = materials,
            Bones = stageBones,
            Morphs = [],
            DisplayFrames =
            [
                new PmxDisplayFrame
                {
                    Name = "Root", EnglishName = "Root", Type = PmxDisplayFrameType.Special,
                    Targets = [new PmxDisplayTarget(PmxDisplayTargetType.Bone, 0)],
                },
            ],
            RigidBodies = stageRigidBodies,
            Joints = [],
            SoftBodies = [],
        };
    }

    internal static VmdMotion CreateDuoLeadMotionVmd(string modelName = "星宮アオイ")
    {
        return new VmdMotion
        {
            ModelName = modelName,
            BoneKeyframes =
            [
                BoneKey("センター", 0, Vector3.Zero, Quaternion.Identity),
                BoneKey("センター", 30, new Vector3(0.6f, 0.35f, -0.4f), Quaternion.CreateFromYawPitchRoll(0.35f, 0.05f, 0f)),
                BoneKey("センター", 60, new Vector3(-0.4f, 1.35f, -0.9f), Quaternion.CreateFromYawPitchRoll(-0.45f, -0.04f, 0.06f)),
                BoneKey("センター", 90, Vector3.Zero, Quaternion.Identity),

                BoneKey("上半身", 0, Vector3.Zero, Quaternion.Identity),
                BoneKey("上半身", 30, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.25f, 0.12f, -0.08f)),
                BoneKey("上半身", 60, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(-0.3f, -0.08f, 0.1f)),
                BoneKey("上半身", 90, Vector3.Zero, Quaternion.Identity),

                BoneKey("頭", 0, Vector3.Zero, Quaternion.Identity),
                BoneKey("頭", 30, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(-0.22f, -0.08f, 0.06f)),
                BoneKey("頭", 60, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.28f, 0.06f, -0.06f)),
                BoneKey("頭", 90, Vector3.Zero, Quaternion.Identity),

                BoneKey("左腕", 0, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0f, 0f, -0.35f)),
                BoneKey("左腕", 30, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.35f, -0.4f, 0.55f)),
                BoneKey("左腕", 60, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(-0.2f, -0.65f, 0.85f)),
                BoneKey("左腕", 90, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0f, 0f, -0.35f)),

                BoneKey("右腕", 0, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0f, 0f, 0.35f)),
                BoneKey("右腕", 30, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(-0.3f, -0.25f, -0.45f)),
                BoneKey("右腕", 60, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.25f, -0.55f, -0.75f)),
                BoneKey("右腕", 90, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0f, 0f, 0.35f)),

                BoneKey("左足ＩＫ", 0, Vector3.Zero, Quaternion.Identity),
                BoneKey("左足ＩＫ", 30, new Vector3(-0.35f, 0.85f, -0.45f), Quaternion.Identity),
                BoneKey("左足ＩＫ", 60, new Vector3(0.25f, 0.15f, 0.25f), Quaternion.Identity),
                BoneKey("左足ＩＫ", 90, Vector3.Zero, Quaternion.Identity),

                BoneKey("右足ＩＫ", 0, Vector3.Zero, Quaternion.Identity),
                BoneKey("右足ＩＫ", 30, new Vector3(0.2f, 0.1f, 0.15f), Quaternion.Identity),
                BoneKey("右足ＩＫ", 60, new Vector3(0.4f, 0.95f, -0.55f), Quaternion.Identity),
                BoneKey("右足ＩＫ", 90, Vector3.Zero, Quaternion.Identity),
            ],
            MorphKeyframes =
            [
                new VmdMorphKeyframe { MorphName = "まばたき", Frame = 0, Weight = 0f },
                new VmdMorphKeyframe { MorphName = "まばたき", Frame = 18, Weight = 1f },
                new VmdMorphKeyframe { MorphName = "まばたき", Frame = 24, Weight = 0f },
                new VmdMorphKeyframe { MorphName = "にこり", Frame = 30, Weight = 0.85f },
                new VmdMorphKeyframe { MorphName = "にこり", Frame = 75, Weight = 0.2f },
                new VmdMorphKeyframe { MorphName = "衣装発光", Frame = 0, Weight = 0.1f },
                new VmdMorphKeyframe { MorphName = "衣装発光", Frame = 45, Weight = 0.9f },
                new VmdMorphKeyframe { MorphName = "衣装発光", Frame = 90, Weight = 0.15f },
            ],
            IkKeyframes =
            [
                new VmdIkKeyframe
                {
                    Frame = 0,
                    Visible = true,
                    Switches = [new VmdIkSwitch("左足ＩＫ", true), new VmdIkSwitch("右足ＩＫ", true)],
                },
                new VmdIkKeyframe
                {
                    Frame = 60,
                    Visible = true,
                    Switches = [new VmdIkSwitch("左足ＩＫ", true), new VmdIkSwitch("右足ＩＫ", true)],
                },
            ],
        };
    }

    internal static VmdMotion CreateDuoPartnerMotionVmd(string modelName = "紅月レン")
    {
        return new VmdMotion
        {
            ModelName = modelName,
            BoneKeyframes =
            [
                BoneKey("センター", 0, Vector3.Zero, Quaternion.Identity),
                BoneKey("センター", 30, new Vector3(-0.55f, 0.25f, -0.35f), Quaternion.CreateFromYawPitchRoll(-0.42f, 0.04f, 0f)),
                BoneKey("センター", 60, new Vector3(0.45f, 1.15f, -0.8f), Quaternion.CreateFromYawPitchRoll(0.38f, -0.05f, -0.05f)),
                BoneKey("センター", 90, Vector3.Zero, Quaternion.Identity),

                BoneKey("上半身", 0, Vector3.Zero, Quaternion.Identity),
                BoneKey("上半身", 30, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(-0.28f, 0.1f, 0.08f)),
                BoneKey("上半身", 60, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.32f, -0.06f, -0.1f)),
                BoneKey("上半身", 90, Vector3.Zero, Quaternion.Identity),

                BoneKey("左腕", 0, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0f, 0f, -0.3f)),
                BoneKey("左腕", 30, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(-0.25f, -0.5f, 0.7f)),
                BoneKey("左腕", 60, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.3f, -0.3f, 0.45f)),
                BoneKey("左腕", 90, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0f, 0f, -0.3f)),

                BoneKey("右腕", 0, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0f, 0f, 0.3f)),
                BoneKey("右腕", 30, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.32f, -0.55f, -0.8f)),
                BoneKey("右腕", 60, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(-0.22f, -0.4f, -0.55f)),
                BoneKey("右腕", 90, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0f, 0f, 0.3f)),

                BoneKey("左足ＩＫ", 0, Vector3.Zero, Quaternion.Identity),
                BoneKey("左足ＩＫ", 30, new Vector3(-0.2f, 0.75f, -0.4f), Quaternion.Identity),
                BoneKey("左足ＩＫ", 60, new Vector3(0.3f, 0.25f, 0.2f), Quaternion.Identity),
                BoneKey("左足ＩＫ", 90, Vector3.Zero, Quaternion.Identity),
            ],
            MorphKeyframes =
            [
                new VmdMorphKeyframe { MorphName = "あ", Frame = 0, Weight = 0f },
                new VmdMorphKeyframe { MorphName = "あ", Frame = 30, Weight = 0.7f },
                new VmdMorphKeyframe { MorphName = "あ", Frame = 60, Weight = 0.1f },
                new VmdMorphKeyframe { MorphName = "瞳ハイライト", Frame = 15, Weight = 0.6f },
                new VmdMorphKeyframe { MorphName = "両目寄り", Frame = 45, Weight = 0.5f },
            ],
            IkKeyframes =
            [
                new VmdIkKeyframe
                {
                    Frame = 0,
                    Visible = true,
                    Switches = [new VmdIkSwitch("左足ＩＫ", true), new VmdIkSwitch("右足ＩＫ", true)],
                },
            ],
        };
    }

    internal static VmdMotion CreateSceneCameraAndLightVmd()
    {
        return new VmdMotion
        {
            ModelName = "カメラ・照明",
            CameraKeyframes =
            [
                new VmdCameraKeyframe
                {
                    Frame = 0, Distance = -32f, Interest = new Vector3(0f, 9.2f, 0f),
                    Rotation = new Vector3(-0.08f, 0f, 0f), ViewAngle = 32, Perspective = true, Interpolation = LinearCameraInterpolation(),
                },
                new VmdCameraKeyframe
                {
                    Frame = 30, Distance = -26f, Interest = new Vector3(-0.6f, 10.4f, -0.2f),
                    Rotation = new Vector3(-0.12f, 0.22f, 0f), ViewAngle = 30, Perspective = true, Interpolation = LinearCameraInterpolation(),
                },
                new VmdCameraKeyframe
                {
                    Frame = 60, Distance = -28f, Interest = new Vector3(0.6f, 9.8f, -0.4f),
                    Rotation = new Vector3(-0.06f, -0.24f, 0f), ViewAngle = 34, Perspective = true, Interpolation = LinearCameraInterpolation(),
                },
                new VmdCameraKeyframe
                {
                    Frame = 90, Distance = -32f, Interest = new Vector3(0f, 9.2f, 0f),
                    Rotation = new Vector3(-0.08f, 0f, 0f), ViewAngle = 32, Perspective = true, Interpolation = LinearCameraInterpolation(),
                },
            ],
            LightKeyframes =
            [
                new VmdLightKeyframe { Frame = 0, Color = new Vector3(0.64f, 0.62f, 0.60f), Direction = new Vector3(-0.45f, -0.82f, 0.52f) },
                new VmdLightKeyframe { Frame = 45, Color = new Vector3(0.72f, 0.64f, 0.56f), Direction = new Vector3(0.40f, -0.78f, 0.48f) },
                new VmdLightKeyframe { Frame = 90, Color = new Vector3(0.60f, 0.65f, 0.72f), Direction = new Vector3(-0.35f, -0.85f, 0.44f) },
            ],
            SelfShadowKeyframes =
            [
                // Raw VMD shadow scale S = 0.1 - L / 100000 (MMD UI distances 8875 and 6200).
                new VmdSelfShadowKeyframe { Frame = 0, Mode = 1, Distance = 0.01125f },
                new VmdSelfShadowKeyframe { Frame = 45, Mode = 2, Distance = 0.038f },
            ],
        };
    }

    internal static void WriteCharacterTextureDirectory(string modelRootDirectory, CharacterPalette palette)
    {
        string texDir = Path.Combine(modelRootDirectory, "tex");
        Directory.CreateDirectory(texDir);

        File.WriteAllBytes(Path.Combine(texDir, "face_base.png"),
            CreateGradientPng(16, 16, palette.Skin, Blend(palette.Skin, (255, 198, 198), 0.35f)));
        File.WriteAllBytes(Path.Combine(texDir, "toon_skin.png"),
            CreateToonRampPng(16, 16, Blend(palette.Skin, (186, 152, 168), 0.45f), (255, 255, 255)));
        File.WriteAllBytes(Path.Combine(texDir, "brow_alpha.png"),
            CreateStripePng(16, 16, Darken(palette.Hair, 0.75f), Darken(palette.Hair, 0.9f), alpha: 235));
        File.WriteAllBytes(Path.Combine(texDir, "eye_iris.png"),
            CreateRadialIrisPng(16, 16, palette.Eye, Brighten(palette.Eye, 1.35f)));
        File.WriteAllBytes(Path.Combine(texDir, "eye_highlight.png"),
            CreateRadialIrisPng(16, 16, (255, 255, 255), (28, 28, 36)));
        File.WriteAllBytes(Path.Combine(texDir, "hair_strand.png"),
            CreateStripePng(16, 16, palette.Hair, Brighten(palette.Hair, 1.28f)));
        File.WriteAllBytes(Path.Combine(texDir, "hair_ring.png"),
            CreateToonRampPng(16, 16, (188, 194, 210), (255, 255, 255)));
        File.WriteAllBytes(Path.Combine(texDir, "skin_body.png"),
            CreateGradientPng(16, 16, palette.Skin, Darken(palette.Skin, 0.94f)));
        File.WriteAllBytes(Path.Combine(texDir, "cloth_coat.png"),
            CreateCheckerPng(16, 16, palette.Coat, Brighten(palette.Coat, 1.24f), cellSize: 4));
        File.WriteAllBytes(Path.Combine(texDir, "leather_trim.png"),
            CreateCheckerPng(16, 16, palette.Leather, Brighten(palette.Leather, 1.32f), cellSize: 2));
        File.WriteAllBytes(Path.Combine(texDir, "metal_gold.png"),
            CreateGradientPng(16, 16, Darken(palette.Metal, 0.85f), Brighten(palette.Metal, 1.15f)));
        File.WriteAllBytes(Path.Combine(texDir, "env_metal.png"),
            CreateRadialIrisPng(16, 16, (250, 242, 224), (48, 56, 72)));
        File.WriteAllBytes(Path.Combine(texDir, "lace_skirt.png"),
            CreateCheckerPng(16, 16, palette.Lace, Darken(palette.Lace, 0.88f), cellSize: 2, alphaB: 175));
    }

    internal static void WriteStageTextureDirectory(string stageRootDirectory)
    {
        string texDir = Path.Combine(stageRootDirectory, "tex");
        Directory.CreateDirectory(texDir);

        File.WriteAllBytes(Path.Combine(texDir, "stage_floor.png"),
            CreateCheckerPng(16, 16, (72, 78, 94), (96, 104, 124), cellSize: 4));
        File.WriteAllBytes(Path.Combine(texDir, "stage_backdrop.png"),
            CreateGradientPng(16, 16, (34, 44, 72), (82, 98, 146)));
        File.WriteAllBytes(Path.Combine(texDir, "stage_pillar.png"),
            CreateStripePng(16, 16, (164, 158, 146), (218, 210, 192)));
        File.WriteAllBytes(Path.Combine(texDir, "stage_podium.png"),
            CreateGradientPng(16, 16, (108, 66, 88), (154, 98, 126)));
    }

    internal static byte[] CreateDeterministicWav(double durationSeconds = 4.0, int sampleRate = 48000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(durationSeconds, 0.0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sampleRate, 0);
        int sampleCount = Math.Max(1, (int)Math.Round(durationSeconds * sampleRate));
        int dataBytes = sampleCount * 2;
        byte[] bytes = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), bytes.Length - 8);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), 1); // Mono
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), dataBytes);

        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / sampleRate;
            short sample = (short)(Math.Sin(2.0 * Math.PI * 440.0 * t) * 4000.0);
            BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(44 + i * 2), sample);
        }
        return bytes;
    }

    internal static byte[] CreateProceduralPng(int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixel)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        ArgumentNullException.ThrowIfNull(pixel);
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // 8-bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(ms, "IHDR", ihdr);

        int rowStride = width * 4 + 1;
        byte[] raw = new byte[height * rowStride];
        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * rowStride;
            raw[rowOffset] = 0; // Filter None
            for (int x = 0; x < width; x++)
            {
                var (r, g, b, a) = pixel(x, y);
                int p = rowOffset + 1 + x * 4;
                raw[p] = r;
                raw[p + 1] = g;
                raw[p + 2] = b;
                raw[p + 3] = a;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        WriteChunk(ms, "IDAT", compressed.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static IReadOnlyList<PmxBone> BuildCharacterBones(float x)
    {
        const PmxBoneFlags Std = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl;
        const PmxBoneFlags Move = Std | PmxBoneFlags.AllowTranslate;
        const PmxBoneFlags Phys = PmxBoneFlags.AllowRotate | PmxBoneFlags.DeformAfterPhysics;

        PmxBone B(string name, string eng, int parent, float px, float py, float pz, PmxBoneFlags flags = Std, int depth = 0) => new()
        {
            Name = name, EnglishName = eng, ParentIndex = parent, DeformDepth = depth,
            Position = new Vector3(x + px, py, pz), Flags = flags,
        };

        return
        [
            /* 00 */ B("全ての親", "Root", -1, 0f, 0f, 0f, Move),
            /* 01 */ B("センター", "Center", 0, 0f, 8.2f, 0f, Move),
            /* 02 */ B("グルーブ", "Groove", 1, 0f, 8.4f, 0f, Move),
            /* 03 */ B("腰", "Waist", 2, 0f, 8.7f, 0f, Move),
            /* 04 */ B("上半身", "UpperBody", 3, 0f, 9.6f, 0f),
            /* 05 */ B("上半身2", "UpperBody2", 4, 0f, 11.4f, 0f),
            /* 06 */ B("首", "Neck", 5, 0f, 12.7f, 0f),
            /* 07 */ B("頭", "Head", 6, 0f, 13.6f, 0f),
            /* 08 */ B("左目", "LeftEye", 7, -0.42f, 14.32f, -0.75f),
            /* 09 */ B("右目", "RightEye", 7, 0.42f, 14.32f, -0.75f),

            /* 10 */ B("左肩", "LeftShoulder", 5, -0.95f, 12.4f, 0f),
            /* 11 */ B("左腕", "LeftArm", 10, -1.55f, 12.2f, 0f),
            /* 12 */ new PmxBone
            {
                Name = "左腕捩", EnglishName = "LeftArmTwist", ParentIndex = 11, DeformDepth = 0,
                Position = new Vector3(x - 1.95f, 11.6f, 0f),
                Flags = Std | PmxBoneFlags.AppendRotate, AppendBoneIndex = 11, AppendWeight = 0.5f,
            },
            /* 13 */ B("左ひじ", "LeftElbow", 12, -2.25f, 11.0f, 0f),
            /* 14 */ B("左手首", "LeftWrist", 13, -2.55f, 9.6f, 0f),

            /* 15 */ B("右肩", "RightShoulder", 5, 0.95f, 12.4f, 0f),
            /* 16 */ B("右腕", "RightArm", 15, 1.55f, 12.2f, 0f),
            /* 17 */ new PmxBone
            {
                Name = "右腕捩", EnglishName = "RightArmTwist", ParentIndex = 16, DeformDepth = 0,
                Position = new Vector3(x + 1.95f, 11.6f, 0f),
                Flags = Std | PmxBoneFlags.AppendRotate, AppendBoneIndex = 16, AppendWeight = 0.5f,
            },
            /* 18 */ B("右ひじ", "RightElbow", 17, 2.25f, 11.0f, 0f),
            /* 19 */ B("右手首", "RightWrist", 18, 2.55f, 9.6f, 0f),

            /* 20 */ B("下半身", "LowerBody", 3, 0f, 8.5f, 0f),
            /* 21 */ B("左足", "LeftLeg", 20, -0.72f, 7.6f, 0f),
            /* 22 */ B("左ひざ", "LeftKnee", 21, -0.72f, 4.1f, 0f),
            /* 23 */ B("左足首", "LeftAnkle", 22, -0.72f, 0.85f, 0f),
            /* 24 */ B("右足", "RightLeg", 20, 0.72f, 7.6f, 0f),
            /* 25 */ B("右ひざ", "RightKnee", 24, 0.72f, 4.1f, 0f),
            /* 26 */ B("右足首", "RightAnkle", 25, 0.72f, 0.85f, 0f),

            /* 27 */ new PmxBone
            {
                Name = "左足ＩＫ", EnglishName = "LeftLegIK", ParentIndex = 0, DeformDepth = 0,
                Position = new Vector3(x - 0.72f, 0.85f, 0f),
                Flags = Move | PmxBoneFlags.Ik,
                IkTargetBoneIndex = 23, IkIterationCount = 16, IkLimit = 0.8f,
                IkLinks =
                [
                    new PmxIkLink(22, EnableLimit: true, LimitMin: new Vector3(-2.2f, 0f, 0f), LimitMax: new Vector3(-0.02f, 0f, 0f)),
                    new PmxIkLink(21, EnableLimit: false, LimitMin: Vector3.Zero, LimitMax: Vector3.Zero),
                ],
            },
            /* 28 */ new PmxBone
            {
                Name = "右足ＩＫ", EnglishName = "RightLegIK", ParentIndex = 0, DeformDepth = 0,
                Position = new Vector3(x + 0.72f, 0.85f, 0f),
                Flags = Move | PmxBoneFlags.Ik,
                IkTargetBoneIndex = 26, IkIterationCount = 16, IkLimit = 0.8f,
                IkLinks =
                [
                    new PmxIkLink(25, EnableLimit: true, LimitMin: new Vector3(-2.2f, 0f, 0f), LimitMax: new Vector3(-0.02f, 0f, 0f)),
                    new PmxIkLink(24, EnableLimit: false, LimitMin: Vector3.Zero, LimitMax: Vector3.Zero),
                ],
            },

            /* 29 */ new PmxBone
            {
                Name = "左袖連動", EnglishName = "LeftSleeveAppend", ParentIndex = 13, DeformDepth = 1,
                Position = new Vector3(x - 2.35f, 10.6f, 0f),
                Flags = Std | PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate, AppendBoneIndex = 14, AppendWeight = 0.35f,
            },
            /* 30 */ new PmxBone
            {
                Name = "右袖連動", EnglishName = "RightSleeveAppend", ParentIndex = 18, DeformDepth = 1,
                Position = new Vector3(x + 2.35f, 10.6f, 0f),
                Flags = Std | PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate, AppendBoneIndex = 19, AppendWeight = 0.35f,
            },

            // Hair chains (6 bones)
            /* 31 */ B("前髪1", "FrontHair1", 7, 0f, 14.95f, -1.0f, Std, 1),
            /* 32 */ B("前髪2", "FrontHair2", 31, 0f, 14.15f, -1.05f, Phys, 1),
            /* 33 */ B("後髪1", "BackHair1", 7, 0f, 14.5f, 1.05f, Phys, 1),
            /* 34 */ B("後髪2", "BackHair2", 33, 0f, 13.0f, 1.18f, Phys, 1),
            /* 35 */ B("後髪3", "BackHair3", 34, 0f, 11.4f, 1.32f, Phys, 1),
            /* 36 */ B("横髪L", "SideHairL", 7, -1.1f, 14.0f, -0.25f, Phys, 1),

            // Skirt chains (4 bones)
            /* 37 */ B("スカート前1", "SkirtFront1", 20, 0f, 8.2f, -0.92f, Phys, 1),
            /* 38 */ B("スカート前2", "SkirtFront2", 37, 0f, 6.7f, -1.15f, Phys, 1),
            /* 39 */ B("スカート後1", "SkirtBack1", 20, 0f, 8.2f, 0.92f, Phys, 1),
            /* 40 */ B("スカート後2", "SkirtBack2", 39, 0f, 6.7f, 1.15f, Phys, 1),
        ];
    }

    private static IReadOnlyList<PmxRigidBody> BuildCharacterRigidBodies(float x)
    {
        PmxRigidBody Body(
            string name, string eng, int bone, byte group, ushort mask,
            PmxRigidBodyShape shape, Vector3 size, Vector3 pos, float mass, PmxRigidBodyOperation op) => new()
        {
            Name = name, EnglishName = eng, BoneIndex = bone, Group = group, CollisionGroup = mask,
            Shape = shape, ShapeSize = size, Translation = new Vector3(x + pos.X, pos.Y, pos.Z), Rotation = Vector3.Zero,
            Mass = mass, TranslationDamping = 0.25f, RotationDamping = 0.35f, Repulsion = 0.02f, Friction = 0.4f,
            Operation = op,
        };

        return
        [
            /* 0 */ Body("頭剛体", "HeadBody", 7, 0, 0xFFFE, PmxRigidBodyShape.Sphere, new(1.0f, 1.0f, 1.0f), new(0f, 14.2f, 0f), 0f, PmxRigidBodyOperation.Static),
            /* 1 */ Body("上半身剛体", "UpperBody", 4, 0, 0xFFFE, PmxRigidBodyShape.Capsule, new(0.95f, 1.8f, 0f), new(0f, 10.8f, 0f), 0f, PmxRigidBodyOperation.Static),
            /* 2 */ Body("腰剛体", "WaistBody", 3, 0, 0xFFFE, PmxRigidBodyShape.Capsule, new(0.95f, 1.0f, 0f), new(0f, 8.6f, 0f), 0f, PmxRigidBodyOperation.Static),

            /* 3 */ Body("後髪1剛体", "BackHair1Body", 33, 1, 0xFFFD, PmxRigidBodyShape.Sphere, new(0.28f), new(0f, 13.8f, 1.12f), 0.35f, PmxRigidBodyOperation.Dynamic),
            /* 4 */ Body("後髪2剛体", "BackHair2Body", 34, 1, 0xFFFD, PmxRigidBodyShape.Sphere, new(0.26f), new(0f, 12.2f, 1.25f), 0.30f, PmxRigidBodyOperation.Dynamic),
            /* 5 */ Body("後髪3剛体", "BackHair3Body", 35, 1, 0xFFFD, PmxRigidBodyShape.Sphere, new(0.24f), new(0f, 10.6f, 1.38f), 0.25f, PmxRigidBodyOperation.Dynamic),

            /* 6 */ Body("スカート前1剛体", "SkirtFront1Body", 37, 2, 0xFFFB, PmxRigidBodyShape.Box, new(0.95f, 0.55f, 0.14f), new(0f, 7.6f, -1.02f), 0.40f, PmxRigidBodyOperation.Dynamic),
            /* 7 */ Body("スカート前2剛体", "SkirtFront2Body", 38, 2, 0xFFFB, PmxRigidBodyShape.Box, new(1.05f, 0.55f, 0.14f), new(0f, 6.2f, -1.20f), 0.35f, PmxRigidBodyOperation.Dynamic),
            /* 8 */ Body("スカート後1剛体", "SkirtBack1Body", 39, 2, 0xFFFB, PmxRigidBodyShape.Box, new(0.95f, 0.55f, 0.14f), new(0f, 7.6f, 1.02f), 0.40f, PmxRigidBodyOperation.Dynamic),
            /* 9 */ Body("スカート後2剛体", "SkirtBack2Body", 40, 2, 0xFFFB, PmxRigidBodyShape.Box, new(1.05f, 0.55f, 0.14f), new(0f, 6.2f, 1.20f), 0.35f, PmxRigidBodyOperation.Dynamic),
        ];
    }

    private static IReadOnlyList<PmxJoint> BuildCharacterJoints(float x)
    {
        PmxJoint Spring(string name, string eng, int a, int b, Vector3 pos, float rotLimit, float springRot) => new()
        {
            Name = name, EnglishName = eng, Type = PmxJointType.SpringDof6,
            RigidBodyAIndex = a, RigidBodyBIndex = b,
            Translation = new Vector3(x + pos.X, pos.Y, pos.Z), Rotation = Vector3.Zero,
            TranslationLowerLimit = Vector3.Zero, TranslationUpperLimit = Vector3.Zero,
            RotationLowerLimit = new Vector3(-rotLimit), RotationUpperLimit = new Vector3(rotLimit),
            SpringTranslationFactor = Vector3.Zero, SpringRotationFactor = new Vector3(springRot, springRot * 0.5f, springRot),
        };

        return
        [
            Spring("後髪J1", "HairJoint1", 0, 3, new(0f, 14.5f, 1.05f), 0.55f, 6f),
            Spring("後髪J2", "HairJoint2", 3, 4, new(0f, 13.0f, 1.18f), 0.65f, 5f),
            Spring("後髪J3", "HairJoint3", 4, 5, new(0f, 11.4f, 1.32f), 0.70f, 4f),
            Spring("スカート前J1", "SkirtFrontJoint1", 2, 6, new(0f, 8.2f, -0.92f), 0.55f, 8f),
            Spring("スカート前J2", "SkirtFrontJoint2", 6, 7, new(0f, 6.9f, -1.10f), 0.65f, 6f),
            Spring("スカート後J1", "SkirtBackJoint1", 2, 8, new(0f, 8.2f, 0.92f), 0.55f, 8f),
            Spring("スカート後J2", "SkirtBackJoint2", 8, 9, new(0f, 6.9f, 1.10f), 0.65f, 6f),
        ];
    }

    private static IReadOnlyList<PmxMorph> BuildCharacterMorphs(
        int faceVertexStart, int eyeVertexStart, int eyeVertexEnd, int metalMaterialIndex)
    {
        var blinkOffsets = Enumerable.Range(eyeVertexStart, eyeVertexEnd - eyeVertexStart)
            .Select(vi => new PmxMorph.PositionOffset(vi, new Vector3(0f, -0.06f, 0f)))
            .ToArray();

        var mouthOffsets = new[]
        {
            new PmxMorph.PositionOffset(faceVertexStart + 0, new Vector3(0f, -0.08f, -0.04f)),
            new PmxMorph.PositionOffset(faceVertexStart + 1, new Vector3(0f, -0.08f, -0.04f)),
        };

        var uvOffsets = Enumerable.Range(eyeVertexStart, eyeVertexEnd - eyeVertexStart)
            .Select(vi => new PmxMorph.UvOffset(vi, new Vector4(0.08f, -0.04f, 0f, 0f)))
            .ToArray();

        return
        [
            /* 0 */ new PmxMorph
            {
                Name = "まばたき", EnglishName = "Blink", ControlPanel = 2, Type = PmxMorphType.Position,
                PositionOffsets = blinkOffsets,
            },
            /* 1 */ new PmxMorph
            {
                Name = "あ", EnglishName = "MouthA", ControlPanel = 3, Type = PmxMorphType.Position,
                PositionOffsets = mouthOffsets,
            },
            /* 2 */ new PmxMorph
            {
                Name = "にこり", EnglishName = "SmileGroup", ControlPanel = 2, Type = PmxMorphType.Group,
                GroupOffsets = [new PmxMorph.GroupOffset(0, 0.7f), new PmxMorph.GroupOffset(1, 0.3f)],
            },
            /* 3 */ new PmxMorph
            {
                Name = "瞳ハイライト", EnglishName = "EyeHighlightUv", ControlPanel = 2, Type = PmxMorphType.Uv,
                UvOffsets = uvOffsets,
            },
            /* 4 */ new PmxMorph
            {
                Name = "衣装発光", EnglishName = "AccessoryGlow", ControlPanel = 4, Type = PmxMorphType.Material,
                MaterialOffsets =
                [
                    new PmxMorph.MaterialOffset(
                        metalMaterialIndex,
                        PmxMaterialMorphOperation.Add,
                        new Vector4(0.18f, 0.16f, 0.08f, 0f),
                        new Vector3(0.25f),
                        4f,
                        new Vector3(0.2f),
                        new Vector4(0.12f, 0.1f, 0.04f, 0f),
                        0.15f,
                        Vector4.Zero,
                        Vector4.Zero,
                        Vector4.Zero),
                ],
            },
            /* 5 */ new PmxMorph
            {
                Name = "両目寄り", EnglishName = "EyesConverge", ControlPanel = 2, Type = PmxMorphType.Bone,
                BoneOffsets =
                [
                    new PmxMorph.BoneOffset(8, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(0.08f, 0f, 0f)),
                    new PmxMorph.BoneOffset(9, Vector3.Zero, Quaternion.CreateFromYawPitchRoll(-0.08f, 0f, 0f)),
                ],
            },
        ];
    }

    private static PmxVertex MakeVertex(Vector3 position, Vector3 normal, Vector2 uv, int boneA, int boneB = -1, float weightA = 1f)
    {
        if (boneB >= 0 && boneB != boneA)
        {
            return new PmxVertex
            {
                Position = position,
                Normal = Vector3.Normalize(normal),
                Uv = uv,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef2,
                BoneIndices = [boneA, boneB, -1, -1],
                BoneWeights = [weightA, 1f - weightA, 0f, 0f],
                EdgeScale = 1f,
            };
        }

        return new PmxVertex
        {
            Position = position,
            Normal = Vector3.Normalize(normal),
            Uv = uv,
            AdditionalUvs = [],
            WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [boneA, -1, -1, -1],
            BoneWeights = [1f, 0f, 0f, 0f],
            EdgeScale = 1f,
        };
    }

    private static VmdBoneKeyframe BoneKey(string name, uint frame, Vector3 translation, Quaternion rotation) => new()
    {
        BoneName = name,
        Frame = frame,
        Translation = translation,
        Rotation = Quaternion.Normalize(rotation),
        Interpolation = SmoothBoneInterpolation(),
    };

    private static byte[] SmoothBoneInterpolation()
    {
        // Canonical 4x4 (parameter, channel) table: (x1=32, y1=16, x2=96, y2=112) for X/Y/Z/Rotation.
        ReadOnlySpan<byte> canonical =
        [
            32,  32,  32,  32,
            16,  16,  16,  16,
            96,  96,  96,  96,
            112, 112, 112, 112,
        ];
        // Standard MMD VMD 4x16 shifted layout: slice s (0..3) stores canonical[s..15] at offset 16*s.
        byte[] bytes = new byte[64];
        for (int slice = 0; slice < 4; slice++)
            canonical[slice..].CopyTo(bytes.AsSpan(slice * 16));
        return bytes;
    }

    private static byte[] LinearCameraInterpolation()
    {
        byte[] bytes = new byte[24];
        for (int c = 0; c < 6; c++)
        {
            bytes[c * 4 + 0] = 20;
            bytes[c * 4 + 1] = 107;
            bytes[c * 4 + 2] = 20;
            bytes[c * 4 + 3] = 107;
        }
        return bytes;
    }

    private static byte[] CreateGradientPng(int w, int h, (byte R, byte G, byte B) top, (byte R, byte G, byte B) bottom)
        => CreateProceduralPng(w, h, (_, y) =>
        {
            float t = h <= 1 ? 0f : (float)y / (h - 1);
            var (r, g, b) = Blend(top, bottom, t);
            return (r, g, b, 255);
        });

    private static byte[] CreateToonRampPng(int w, int h, (byte R, byte G, byte B) shadow, (byte R, byte G, byte B) lit)
        => CreateProceduralPng(w, h, (_, y) =>
        {
            float t = y < h / 2 ? 1f : Math.Clamp(1f - (y - h / 2f) / (h / 2f), 0f, 1f);
            var (r, g, b) = Blend(shadow, lit, t);
            return (r, g, b, 255);
        });

    private static byte[] CreateStripePng(int w, int h, (byte R, byte G, byte B) a, (byte R, byte G, byte B) b, byte alpha = 255)
        => CreateProceduralPng(w, h, (x, _) =>
        {
            var c = ((x / 2) & 1) == 0 ? a : b;
            return (c.R, c.G, c.B, alpha);
        });

    private static byte[] CreateCheckerPng(int w, int h, (byte R, byte G, byte B) a, (byte R, byte G, byte B) b, int cellSize, byte alphaB = 255)
        => CreateProceduralPng(w, h, (x, y) =>
        {
            bool even = (((x / cellSize) + (y / cellSize)) & 1) == 0;
            var c = even ? a : b;
            return (c.R, c.G, c.B, even ? (byte)255 : alphaB);
        });

    private static byte[] CreateRadialIrisPng(int w, int h, (byte R, byte G, byte B) inner, (byte R, byte G, byte B) outer)
        => CreateProceduralPng(w, h, (x, y) =>
        {
            float dx = (x + 0.5f) / w - 0.5f;
            float dy = (y + 0.5f) / h - 0.5f;
            float t = Math.Clamp(MathF.Sqrt(dx * dx + dy * dy) * 2.0f, 0f, 1f);
            var (r, g, b) = Blend(inner, outer, t);
            return (r, g, b, 255);
        });

    private static (byte R, byte G, byte B) Blend((byte R, byte G, byte B) a, (byte R, byte G, byte B) b, float t) =>
    (
        (byte)Math.Clamp((int)MathF.Round(a.R + (b.R - a.R) * t), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(a.G + (b.G - a.G) * t), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(a.B + (b.B - a.B) * t), 0, 255)
    );

    private static (byte R, byte G, byte B) Brighten((byte R, byte G, byte B) c, float factor) =>
    (
        (byte)Math.Clamp((int)MathF.Round(c.R * factor), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.G * factor), 0, 255),
        (byte)Math.Clamp((int)MathF.Round(c.B * factor), 0, 255)
    );

    private static (byte R, byte G, byte B) Darken((byte R, byte G, byte B) c, float factor) => Brighten(c, factor);

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        Span<byte> buf4 = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf4, data.Length);
        dst.Write(buf4);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write(typeBytes);
        dst.Write(data);
        uint crc = Crc32(typeBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(buf4, crc);
        dst.Write(buf4);
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte val in a) crc = Update(crc, val);
        foreach (byte val in b) crc = Update(crc, val);
        return ~crc;

        static uint Update(uint c, byte v)
        {
            c ^= v;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;
            return c;
        }
    }
}
