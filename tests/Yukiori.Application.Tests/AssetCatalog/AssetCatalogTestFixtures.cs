// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Yukiori.Application.AssetCatalog;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application.Tests.AssetCatalog;

internal sealed class TempCatalogWorkspace : IDisposable
{
    public string RootPath { get; }

    public TempCatalogWorkspace(string prefix)
    {
        RootPath = Path.Combine(
            MdaWorkRoot.Root,
            "asset-catalog-tests",
            $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(RootPath);
    }

    public string SubPath(params string[] segments)
    {
        string combined = RootPath;
        foreach (string seg in segments)
            combined = Path.Combine(combined, seg);
        return combined;
    }

    public string CreateSubDirectory(params string[] segments)
    {
        string path = SubPath(segments);
        Directory.CreateDirectory(path);
        return path;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootPath))
                Directory.Delete(RootPath, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class AssetCatalogTestFixtures
{
    public static byte[] CreateMinimalPmxBytes(
        string name = "Yuki",
        string englishName = "Yuki_EN",
        string comment = "Synthetic test model",
        string[]? textures = null,
        int morphCount = 1)
    {
        textures ??= [];
        var vertices = new PmxVertex[]
        {
            new()
            {
                Position = new Vector3(0, 0, 0),
                Normal = Vector3.UnitZ,
                Uv = new Vector2(0, 0),
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1f, 0f, 0f, 0f],
                EdgeScale = 1f
            },
            new()
            {
                Position = new Vector3(1, 0, 0),
                Normal = Vector3.UnitZ,
                Uv = new Vector2(1, 0),
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1f, 0f, 0f, 0f],
                EdgeScale = 1f
            },
            new()
            {
                Position = new Vector3(0, 1, 0),
                Normal = Vector3.UnitZ,
                Uv = new Vector2(0, 1),
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1f, 0f, 0f, 0f],
                EdgeScale = 1f
            }
        };

        var material = new PmxMaterial
        {
            Name = "Body",
            EnglishName = "Body_EN",
            Diffuse = Vector4.One,
            Specular = Vector3.Zero,
            SpecularPower = 1f,
            Ambient = new Vector3(0.5f, 0.5f, 0.5f),
            DrawMode = PmxDrawModeFlags.None,
            EdgeColor = Vector4.UnitW,
            EdgeSize = 1f,
            TextureIndex = textures.Length > 0 ? 0 : -1,
            SphereTextureIndex = textures.Length > 1 ? 1 : -1,
            SphereMode = textures.Length > 1 ? PmxSphereMode.Add : PmxSphereMode.None,
            ToonMode = textures.Length > 2 ? PmxToonMode.Separate : PmxToonMode.Common,
            ToonTextureIndex = textures.Length > 2 ? 2 : 0,
            Memo = string.Empty,
            FaceVertexCount = 3
        };

        var bone = new PmxBone
        {
            Name = "センター",
            EnglishName = "Center",
            Position = Vector3.Zero,
            ParentIndex = -1,
            DeformDepth = 0,
            Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl
        };

        var morphs = new List<PmxMorph>();
        for (int i = 0; i < morphCount; i++)
        {
            morphs.Add(new PmxMorph
            {
                Name = $"Morph_{i}",
                EnglishName = $"MorphEn_{i}",
                ControlPanel = 4,
                Type = PmxMorphType.Position,
                PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))]
            });
        }

        var model = new PmxModel
        {
            Header = new PmxHeader
            {
                Version = 2.0f,
                HeaderDataSize = 8,
                TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0,
                VertexIndexSize = 1,
                TextureIndexSize = 1,
                MaterialIndexSize = 1,
                BoneIndexSize = 1,
                MorphIndexSize = 1,
                RigidBodyIndexSize = 1
            },
            Name = name,
            EnglishName = englishName,
            Comment = comment,
            EnglishComment = string.Empty,
            Vertices = vertices,
            Faces = [new PmxTriangle(0, 1, 2)],
            Textures = textures,
            Materials = [material],
            Bones = [bone],
            Morphs = morphs,
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };

        using var ms = new MemoryStream();
        PmxWriter.Write(ms, model);
        return ms.ToArray();
    }

    public static byte[] CreateMinimalPmdBytes(
        string name = "PmdHero",
        string texture = "body.png",
        byte toonIndex = 0,
        string[]? customToons = null)
    {
        var vertices = new ModelVertex[]
        {
            new(new Vector3(0, 0, 0), Vector3.UnitZ, new Vector2(0, 0), 0, 0, 1f),
            new(new Vector3(1, 0, 0), Vector3.UnitZ, new Vector2(1, 0), 0, 0, 1f),
            new(new Vector3(0, 1, 0), Vector3.UnitZ, new Vector2(0, 1), 0, 0, 1f)
        };
        var material = new ModelMaterial(Vector4.One, Vector3.Zero, new Vector3(0.5f), 5f, texture, 0, 3)
        {
            ToonIndex = toonIndex
        };
        var bone = new ModelBone("Center", -1, Vector3.Zero);
        string[] toons = customToons ?? Enumerable.Range(1, 10).Select(i => $"toon{i:00}.bmp").ToArray();

        var model = new PmdModel(name, vertices, [0, 1, 2], [material], [bone], 0)
        {
            Comment = "Synthetic PMD",
            HasAnimationTail = true,
            HasToonExtension = true,
            BoneDisplayFrames = [new PmdBoneDisplayFrame("センター", [])],
            ToonTextures = toons
        };
        return PmdWriter.ToBytes(model);
    }

    public static byte[] CreateMinimalVmdBytes(string modelName = "Yuki", uint lastFrame = 45)
    {
        var motion = new VmdMotion
        {
            ModelName = modelName,
            BoneKeyframes =
            [
                new VmdBoneKeyframe { BoneName = "Center", Frame = 0, Translation = Vector3.Zero, Rotation = Quaternion.Identity },
                new VmdBoneKeyframe { BoneName = "Center", Frame = lastFrame, Translation = new Vector3(1, 2, 3), Rotation = Quaternion.Identity }
            ],
            MorphKeyframes =
            [
                new VmdMorphKeyframe { MorphName = "Smile", Frame = 15, Weight = 0.75f }
            ]
        };
        return VmdWriter.ToBytes(motion);
    }

    public static byte[] CreateMinimalVpdBytes(string parentFileName = "yuki.osm")
    {
        var pose = new VpdPose
        {
            ParentFileName = parentFileName,
            Bones =
            [
                new VpdBonePose { Index = 0, BoneName = "Center", Translation = new Vector3(0, 1, 0), Rotation = Quaternion.Identity }
            ],
            Morphs =
            [
                new VpdMorphPose { Index = 0, MorphName = "Blink", Weight = 0.5f }
            ]
        };
        using var ms = new MemoryStream();
        VpdWriter.Write(ms, pose, VpdTextEncoding.Utf8);
        return ms.ToArray();
    }

    public static byte[] CreateMinimalXBytes(string textureName = "prop_albedo.png")
    {
        string text =
            "xof 0303txt 0032\n" +
            "Mesh Prop {\n" +
            "  3;\n" +
            "  0.0;0.0;0.0;,\n" +
            "  1.0;0.0;0.0;,\n" +
            "  0.0;1.0;0.0;;\n" +
            "  1;\n" +
            "  3;0,1,2;;\n" +
            "  MeshMaterialList {\n" +
            "    1;\n" +
            "    1;\n" +
            "    0;;\n" +
            "    Material Mat0 {\n" +
            "      1.0;1.0;1.0;1.0;;\n" +
            "      5.0;\n" +
            "      0.0;0.0;0.0;;\n" +
            "      0.0;0.0;0.0;;\n" +
            $"      TextureFilename {{ \"{textureName}\"; }}\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        return Encoding.ASCII.GetBytes(text);
    }

    public static byte[] CreateMinimalEmmBytes(
        string modelPath = "hero.pmx",
        string accessoryPath = "prop.x",
        string shaderPath = "toon.fx")
    {
        string text =
            "[Info]\r\n" +
            "Version = 3\r\n" +
            "[Object]\r\n" +
            $"Pmd0 = {modelPath}\r\n" +
            $"Acs0 = {accessoryPath}\r\n" +
            "[Effect]\r\n" +
            "Default = none\r\n" +
            $"Pmd0 = {shaderPath}\r\n" +
            "[Effect@Shadow]\r\n" +
            "Owner = Pmd0\r\n" +
            "Pmd0 = main_default\r\n" +
            "Acs0 = hide\r\n" +
            $"Pmd0[0] = {shaderPath}\r\n";
        return Encoding.ASCII.GetBytes(text);
    }

    public static byte[] CreateMinimalPmmV2Bytes(string modelPath = "hero.pmx")
    {
        var doc = new PmmDocument
        {
            Version = 2,
            AnsiCodePage = 932,
            OutputWidth = 1280,
            OutputHeight = 720,
            TimelineWidth = 400,
            CameraFov = 30f,
            PanelStates = new byte[7],
            Models =
            [
                new PmmModel
                {
                    Index = 0,
                    Name = new PmmString(0, "Hero", []),
                    EnglishName = new PmmString(0, "HeroEn", []),
                    Path = new PmmString(0, modelPath, []),
                    FixedTrackCount = 1,
                    BoneNames = [new PmmString(0, "Center", [])],
                    MorphNames = [],
                    ConstraintBoneIndices = [],
                    OutsideParentSubjectBoneIndices = [],
                    Visible = true,
                    SelectedMorphIndices = [0, 0, 0, 0],
                    ExpansionStates = [0],
                    InitialBoneKeyframes = [new PmmBoneKeyframe { Interpolation = new byte[16], Rotation = Quaternion.Identity }],
                    BoneKeyframes = [],
                    InitialMorphKeyframes = [],
                    MorphKeyframes = [],
                    InitialModelKeyframe = new PmmModelKeyframe { Visible = true, ConstraintEnabled = [], OutsideParents = [] },
                    ModelKeyframes = [],
                    BoneStates = [new PmmBoneState(0, Vector3.Zero, Quaternion.Identity, false, false, 0)]
                }
            ],
            Camera = new PmmCamera { InitialKeyframe = new PmmCameraKeyframe { Interpolation = new byte[24] } },
            Light = new PmmLight { InitialKeyframe = new PmmLightKeyframe() },
            Settings = new PmmSettings { EdgeColorRgb = [0, 0, 0], UnknownMatrix = new byte[64] },
            Gravity = new PmmGravity { InitialKeyframe = new PmmGravityKeyframe() },
            SelfShadow = new PmmSelfShadow { InitialKeyframe = new PmmSelfShadowKeyframe() }
        };
        return PmmWriter.ToBytes(doc, new PmmWriteOptions { AnsiCodePage = 932, PreserveOriginalStringBytes = false });
    }

    public static byte[] CreateMinimalArchiveProjectBytes(string format, string originalModelPath = "models/hero.pmx")
    {
        byte[] projectBytes = Encoding.UTF8.GetBytes("{\"format\":\"yukiori.scene-animation-project\",\"version\":10}");
        byte[] modelBytes = CreateMinimalPmxBytes(name: "ArchiveHero");
        string projectSha = AssetContentHasher.Compute(projectBytes).Digest;
        string modelSha = AssetContentHasher.Compute(modelBytes).Digest;

        string normalizedSource = originalModelPath.Replace('\\', '/');
        var fileEntries = new List<object>
        {
            new { path = "project.mmdscene", length = (long)projectBytes.Length, sha256 = projectSha },
            new { path = "models/0/original/model.pmx", length = (long)modelBytes.Length, sha256 = modelSha },
            new { path = "models/0/edited/model.pmx", length = (long)modelBytes.Length, sha256 = modelSha }
        };
        if (!string.Equals(normalizedSource, "models/0/original/model.pmx", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(normalizedSource, "models/0/edited/model.pmx", StringComparison.OrdinalIgnoreCase))
        {
            fileEntries.Add(new { path = normalizedSource, length = (long)modelBytes.Length, sha256 = modelSha });
        }

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            ZipArchiveEntry entry = zip.CreateEntry("manifest.json");
            using (Stream s = entry.Open())
            {
                var manifest = new
                {
                    format,
                    version = 1,
                    minimumReaderVersion = 1,
                    producer = "Yukiori.Test",
                    projectId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
                    projectPath = "project.mmdscene",
                    projectSchema = 10,
                    files = fileEntries.ToArray(),
                    models = new[]
                    {
                        new
                        {
                            objectId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
                            originalSourcePath = normalizedSource,
                            originalModelPath = "models/0/original/model.pmx",
                            editedModelPath = "models/0/edited/model.pmx"
                        }
                    },
                    requiredExtensions = Array.Empty<string>(),
                    optionalExtensions = new Dictionary<string, object>()
                };
                JsonSerializer.Serialize(s, manifest);
            }

            using (Stream blobStream = zip.CreateEntry("blobs/" + projectSha).Open())
                blobStream.Write(projectBytes);
            using (Stream blobStream = zip.CreateEntry("blobs/" + modelSha).Open())
                blobStream.Write(modelBytes);
        }

        return ms.ToArray();
    }

    public static byte[] CreateMinimalMmdSceneBytes(
        string modelSourcePath = "models/hero.pmx",
        string? motionAssetPath = "motions/dance.vmd",
        bool animated = true)
    {
        object layout = new
        {
            format = SceneProjectStore.Format,
            version = 1,
            objects = new[]
            {
                new
                {
                    id = Guid.Parse("12345678-1234-1234-1234-1234567890ab"),
                    name = "Hero",
                    sourcePath = modelSourcePath
                }
            },
            lights = new[] { new { id = Guid.NewGuid(), name = "Key" } }
        };

        if (!animated)
            return JsonSerializer.SerializeToUtf8Bytes(layout);

        object animatedDoc = new
        {
            format = SceneAnimationProjectStore.Format,
            version = 10,
            layout,
            currentFrame = 0.0,
            motions = motionAssetPath is null
                ? Array.Empty<object>()
                : new object[]
                {
                    new
                    {
                        objectId = Guid.Parse("12345678-1234-1234-1234-1234567890ab"),
                        assetPath = motionAssetPath,
                        sha256 = new string('b', 64),
                        name = "dance"
                    }
                }
        };
        return JsonSerializer.SerializeToUtf8Bytes(animatedDoc);
    }

    public static byte[] CreateMinimalLightingPresetBytes() =>
        SceneLightingPreset.CreateBuiltin(SceneLightingBuiltinPreset.PortraitSoft).Serialize();

    /// <summary>
    /// Creates an explicit <see cref="FileAttributes"/> reader that reports the specified canonical paths
    /// as <see cref="FileAttributes.ReparsePoint"/> while delegating all other paths to <see cref="File.GetAttributes(string)"/>.
    /// Zero external processes, zero global state, zero elevated OS privileges required.
    /// </summary>
    public static Func<string, FileAttributes> CreateReparseAttributeReader(params string[] reparsePaths)
    {
        var set = new HashSet<string>(AssetCatalogFileSystem.PathComparer);
        foreach (string path in reparsePaths)
            set.Add(AssetCatalogFileSystem.NormalizeFullPath(path));

        return path =>
        {
            string trimmed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (set.Contains(trimmed))
                return FileAttributes.ReparsePoint;

            return File.GetAttributes(path);
        };
    }

    public static AssetCatalogLimits CreateLimitsWithSimulatedReparsePoints(params string[] reparsePaths) =>
        new()
        {
            FileAttributeReader = CreateReparseAttributeReader(reparsePaths)
        };
}
