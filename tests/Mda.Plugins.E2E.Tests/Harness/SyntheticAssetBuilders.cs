// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.ViewOutput;

namespace Mda.Plugins.E2E.Tests.Harness;

public sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
{
    public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject target)
        => throw new InvalidOperationException("Physics backend is disabled in CPU E2E fixture.");

    public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
        => throw new InvalidOperationException("Physics backend is disabled in CPU E2E fixture.");
}

public static class SyntheticAssetBuilders
{
    public static PmxModel CreateMinimalPmxModel(
        string name = "synthetic-actor",
        string[]? boneNames = null,
        string[]? morphNames = null,
        string[]? textureNames = null,
        string comment = "synthetic-e2e-model")
    {
        boneNames ??= ["root"];
        morphNames ??= [];
        textureNames ??= ["texture.png"];

        var header = new PmxHeader
        {
            Version = 2,
            HeaderDataSize = 8,
            TextEncoding = PmxTextEncoding.Utf8,
            AdditionalUvCount = 0,
            VertexIndexSize = 1,
            TextureIndexSize = 1,
            MaterialIndexSize = 1,
            BoneIndexSize = 1,
            MorphIndexSize = 1,
            RigidBodyIndexSize = 1
        };

        PmxVertex MakeVertex(Vector3 pos, Vector2 uv) => new()
        {
            Position = pos,
            Normal = -Vector3.UnitZ,
            Uv = uv,
            AdditionalUvs = [],
            WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [0, -1, -1, -1],
            BoneWeights = [1f, 0f, 0f, 0f],
            EdgeScale = 1f
        };

        return new PmxModel
        {
            Header = header,
            Name = name,
            EnglishName = name,
            Comment = comment,
            EnglishComment = comment,
            Vertices =
            [
                MakeVertex(new(-1f, -1f, 0f), new(0f, 0f)),
                MakeVertex(new(0f, 1f, 0f), new(0.5f, 1f)),
                MakeVertex(new(1f, -1f, 0f), new(1f, 0f))
            ],
            Faces = [new(0, 1, 2)],
            Textures = textureNames,
            Materials =
            [
                new()
                {
                    Name = "mat-body",
                    EnglishName = "mat-body",
                    Diffuse = new(0.85f, 0.72f, 0.68f, 1f),
                    Specular = new(0.25f),
                    SpecularPower = 8f,
                    Ambient = new(0.3f),
                    EdgeColor = new(0f, 0f, 0f, 1f),
                    EdgeSize = 1f,
                    DrawMode = PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.DrawEdge,
                    TextureIndex = textureNames.Length > 0 ? 0 : -1,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = textureNames.Length > 0 ? 0 : -1,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones = boneNames.Select(static boneName => new PmxBone
            {
                Name = boneName,
                EnglishName = boneName,
                Position = Vector3.Zero,
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
            }).ToArray(),
            Morphs = morphNames.Select(static morphName => new PmxMorph
            {
                Name = morphName,
                EnglishName = morphName,
                ControlPanel = 1,
                Type = PmxMorphType.Position
            }).ToArray(),
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    public static byte[] CreateMinimalPmxBytes(
        string name = "synthetic-actor",
        string[]? boneNames = null,
        string[]? morphNames = null)
        => PmxWriter.ToBytes(CreateMinimalPmxModel(name, boneNames, morphNames));

    public static PmxModel CreateSpherePmxModel(
        string name = "synthetic-sphere",
        Vector4? diffuse = null,
        string[]? boneNames = null,
        string[]? textureNames = null,
        string comment = "synthetic-e2e-sphere")
    {
        boneNames ??= ["root"];
        textureNames ??= ["texture.png"];

        const int rings = 20, segments = 28;
        var vertices = new List<PmxVertex>((rings + 1) * (segments + 1));
        var faces = new List<PmxTriangle>(rings * segments * 2);

        for (int r = 0; r <= rings; r++)
        {
            for (int s = 0; s <= segments; s++)
            {
                float theta = MathF.PI * r / rings;
                float phi = 2f * MathF.PI * s / segments;
                var normal = Vector3.Normalize(new Vector3(
                    MathF.Sin(theta) * MathF.Cos(phi),
                    MathF.Cos(theta),
                    MathF.Sin(theta) * MathF.Sin(phi)));
                vertices.Add(new PmxVertex
                {
                    Position = normal * 0.95f,
                    Normal = normal,
                    Uv = new((float)s / segments, (float)r / rings),
                    AdditionalUvs = [],
                    WeightType = PmxVertexWeightType.Bdef1,
                    BoneIndices = [0, -1, -1, -1],
                    BoneWeights = [1f, 0f, 0f, 0f],
                    EdgeScale = 1f
                });
            }
        }

        for (int r = 0; r < rings; r++)
        {
            for (int s = 0; s < segments; s++)
            {
                int a = r * (segments + 1) + s;
                int b = a + (segments + 1);
                faces.Add(new PmxTriangle(a, a + 1, b));
                faces.Add(new PmxTriangle(a + 1, b + 1, b));
            }
        }

        var header = new PmxHeader
        {
            Version = 2,
            HeaderDataSize = 8,
            TextEncoding = PmxTextEncoding.Utf8,
            AdditionalUvCount = 0,
            VertexIndexSize = 2,
            TextureIndexSize = 1,
            MaterialIndexSize = 1,
            BoneIndexSize = 1,
            MorphIndexSize = 1,
            RigidBodyIndexSize = 1
        };

        return new PmxModel
        {
            Header = header,
            Name = name,
            EnglishName = name,
            Comment = comment,
            EnglishComment = comment,
            Vertices = vertices,
            Faces = faces,
            Textures = textureNames,
            Materials =
            [
                new()
                {
                    Name = "mat-sphere",
                    EnglishName = "mat-sphere",
                    Diffuse = diffuse ?? new(0.82f, 0.56f, 0.60f, 1f),
                    Specular = new(0.25f),
                    SpecularPower = 8f,
                    Ambient = new(0.3f),
                    EdgeColor = new(0f, 0f, 0f, 1f),
                    EdgeSize = 1f,
                    DrawMode = PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.DrawEdge,
                    TextureIndex = textureNames.Length > 0 ? 0 : -1,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = textureNames.Length > 0 ? 0 : -1,
                    Memo = "",
                    FaceVertexCount = faces.Count * 3
                }
            ],
            Bones = boneNames.Select(static boneName => new PmxBone
            {
                Name = boneName,
                EnglishName = boneName,
                Position = Vector3.Zero,
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
            }).ToArray(),
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    public static VmdMotion CreateMinimalVmdMotion(string boneName = "root", uint endFrame = 30, Vector3? endTranslation = null)
        => new()
        {
            ModelName = "synthetic-actor",
            BoneKeyframes =
            [
                new() { BoneName = boneName, Frame = 0, Translation = Vector3.Zero, Rotation = Quaternion.Identity },
                new() { BoneName = boneName, Frame = endFrame, Translation = endTranslation ?? Vector3.UnitX, Rotation = Quaternion.Identity }
            ]
        };

    public static VmdMotion CreateBoneRotationVmdMotion(
        string boneName,
        uint frame,
        Quaternion rotation)
        => new()
        {
            ModelName = "synthetic-character",
            BoneKeyframes =
            [
                new() { BoneName = boneName, Frame = 0, Translation = Vector3.Zero, Rotation = Quaternion.Identity },
                new() { BoneName = boneName, Frame = frame, Translation = Vector3.Zero, Rotation = Quaternion.Normalize(rotation) }
            ]
        };

    public static PmxModel CreateMultiRolePmxModel(
        string name = "synthetic-character",
        string[]? boneNames = null,
        string[]? textureNames = null,
        bool includeOutline = true)
    {
        boneNames ??= ["root", "head"];
        textureNames ??= ["texture.png"];

        int headBone = boneNames.Length > 1 ? 1 : 0;
        var drawMode = PmxDrawModeFlags.BothFaces | (includeOutline ? PmxDrawModeFlags.DrawEdge : PmxDrawModeFlags.None);

        var vertices = new List<PmxVertex>();
        var faces = new List<PmxTriangle>();

        void AddQuad(float x0, float y0, float x1, float y1, float z, int boneIndex, bool invertWinding = false)
        {
            int start = vertices.Count;
            PmxVertex V(float x, float y, Vector2 uv) => new()
            {
                Position = new(x, y, z),
                Normal = -Vector3.UnitZ,
                Uv = uv,
                AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [boneIndex, -1, -1, -1],
                BoneWeights = [1f, 0f, 0f, 0f],
                EdgeScale = 1f
            };
            vertices.Add(V(x0, y0, new(0f, 0f)));
            vertices.Add(V(x1, y0, new(1f, 0f)));
            vertices.Add(V(x1, y1, new(1f, 1f)));
            vertices.Add(V(x0, y1, new(0f, 1f)));
            if (!invertWinding)
            {
                faces.Add(new(start, start + 2, start + 1));
                faces.Add(new(start, start + 3, start + 2));
            }
            else
            {
                faces.Add(new(start, start + 1, start + 2));
                faces.Add(new(start, start + 2, start + 3));
            }
        }

        // 0: face (top-left, 2 triangles = 6 indices)
        AddQuad(-0.9f, 0.1f, -0.1f, 0.9f, 0f, headBone);
        // 1: hair (top-right front + back-facing sub-quad, 4 triangles = 12 indices)
        AddQuad(0.1f, 0.45f, 0.9f, 0.9f, 0f, headBone, invertWinding: false);
        AddQuad(0.1f, 0.05f, 0.9f, 0.40f, 0f, headBone, invertWinding: true);
        // 2: body (bottom-left, 2 triangles = 6 indices)
        AddQuad(-0.9f, -0.9f, -0.1f, -0.1f, 0f, 0);
        // 3: eye (bottom-right, 2 triangles = 6 indices)
        AddQuad(0.1f, -0.9f, 0.9f, -0.1f, 0f, headBone);

        int TexSlot(int idx) => textureNames.Length == 0 ? -1 : Math.Min(idx, textureNames.Length - 1);

        PmxMaterial MakeMat(string matName, Vector4 diffuse, int faceVertexCount, int texIndex) => new()
        {
            Name = matName,
            EnglishName = matName,
            Diffuse = diffuse,
            Specular = new(0.2f),
            SpecularPower = 8f,
            Ambient = new(0.3f),
            EdgeColor = new(0f, 0f, 0f, 1f),
            EdgeSize = 1f,
            DrawMode = drawMode,
            TextureIndex = texIndex,
            SphereTextureIndex = -1,
            SphereMode = PmxSphereMode.None,
            ToonMode = PmxToonMode.Separate,
            ToonTextureIndex = texIndex,
            Memo = "",
            FaceVertexCount = faceVertexCount
        };

        return new PmxModel
        {
            Header = new PmxHeader
            {
                Version = 2,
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
            EnglishName = name,
            Comment = "synthetic-e2e-character",
            EnglishComment = "synthetic-e2e-character",
            Vertices = vertices,
            Faces = faces,
            Textures = textureNames,
            Materials =
            [
                MakeMat("face", new(0.95f, 0.84f, 0.78f, 1f), 6, TexSlot(0)),
                MakeMat("hair", new(0.45f, 0.55f, 0.75f, 1f), 12, TexSlot(1)),
                MakeMat("body", new(0.75f, 0.50f, 0.42f, 1f), 6, TexSlot(2)),
                MakeMat("eye", new(0.35f, 0.65f, 0.90f, 1f), 6, TexSlot(3))
            ],
            Bones = boneNames.Select((boneName, idx) => new PmxBone
            {
                Name = boneName,
                EnglishName = boneName,
                Position = Vector3.Zero,
                ParentIndex = idx == 0 ? -1 : 0,
                DeformDepth = idx,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
            }).ToArray(),
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    public static byte[] CreateMinimalVmdBytes(string boneName = "root", uint endFrame = 30)
        => VmdWriter.ToBytes(CreateMinimalVmdMotion(boneName, endFrame));

    public static VpdPose CreateMinimalVpdPose(string boneName = "root", Vector3? translation = null)
        => new()
        {
            ParentFileName = "synthetic-actor.osm",
            Bones = [new VpdBonePose { Index = 0, BoneName = boneName, Translation = translation ?? new Vector3(0.25f, 0.5f, 0f), Rotation = Quaternion.Identity }],
            Morphs = []
        };

    public static byte[] CreateMinimalVpdBytes(string boneName = "root")
    {
        using var ms = new MemoryStream();
        VpdWriter.Write(ms, CreateMinimalVpdPose(boneName));
        return ms.ToArray();
    }

    public static byte[] CreateSolidPng2x2(byte r, byte g, byte b, byte a = 255)
    {
        using var ms = new MemoryStream();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), 2);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(ms, "IHDR", ihdr);

        byte[] raw =
        [
            0, r, g, b, a, r, g, b, a,
            0, r, g, b, a, r, g, b, a
        ];
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        WriteChunk(ms, "IDAT", compressed.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();

        static void WriteChunk(Stream dst, string type, byte[] data)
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

        static uint Crc32(byte[] a, byte[] b)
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

    public static OriginalFrameScene CreateRestScene(PmxModel model)
        => new(
            PmxOriginalStyleAdapter.FromRestPose(model).Scene,
            PmxOriginalOutlineAdapter.FromRestPose(model),
            new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
            materials: PmxOriginalFrameAdapter.FromMaterials(model));

    public static SceneAnimationModelAsset LoadModelAsset(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        var model = PmxReader.Read(input);
        return new(model, CreateRestScene(model));
    }

    public static SceneProjectSession CreateSceneProjectSession(
        string directory,
        out PmxModel model,
        out Guid objectId,
        bool includeNativeLights = true,
        ModelRole role = ModelRole.Character,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(directory);
        model = CreateMinimalPmxModel();
        string pmxPath = Path.Combine(directory, "actor.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        File.WriteAllBytes(Path.Combine(directory, "texture.png"), CreateSolidPng2x2(200, 140, 120, 255));

        var composition = new SceneCompositionEditor();
        var actor = composition.Add("synthetic-actor", pmxPath, role, CreateRestScene(model));
        objectId = actor.Id;

        var lighting = new SceneLightingEditor();
        if (includeNativeLights)
        {
            lighting.Add(new(Guid.NewGuid(), "key-light", SceneLightKind.Point, Vector3.UnitY, Quaternion.Identity, Vector3.One));
        }

        var motion = SceneMotionAsset.FromMotion(CreateMinimalVmdMotion());
        return new SceneProjectSession(
            composition,
            lighting,
            [new(actor.Id, model, motion.Motion, PhysicsEnabled: false, Asset: motion)],
            new NoPhysicsProvider(),
            new() { Width = 1280, Height = 720 },
            initialFrame: 0,
            cancellationToken: cancellationToken);
    }

    public static EditorProjectWorkspace CreateModernEditorWorkspace(out string pmxPath, E2ETempScope scope, CancellationToken token = default)
        => CreateModernEditorWorkspace(out pmxPath, scope, pluginService: null, disablePhysics: true, token: token);

    internal static EditorProjectWorkspace CreateModernEditorWorkspace(
        out string pmxPath,
        E2ETempScope scope,
        EditorPluginService? pluginService,
        bool disablePhysics = true,
        CancellationToken token = default)
    {
        string modelDir = scope.Subdir("model-" + Guid.NewGuid().ToString("N"));
        var model = CreateMinimalPmxModel();
        pmxPath = Path.Combine(modelDir, "actor.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        File.WriteAllBytes(Path.Combine(modelDir, "texture.png"), CreateSolidPng2x2(180, 180, 220, 255));

        var workspace = new EditorProjectWorkspace
        {
            PackageCacheDirectory = scope.Subdir("pkg-cache-" + Guid.NewGuid().ToString("N"))
        };
        if (disablePhysics)
            workspace.PhysicsProviderFactory = static () => new NoPhysicsProvider();
        if (pluginService is not null)
            workspace.AttachPluginService(pluginService);
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, token);
        workspace.AddModel(pmxPath, asset, ModelRole.Character);
        return workspace;
    }

    internal static EditorProjectWorkspace CreateClassicEditorWorkspace(
        out string pmxPath,
        E2ETempScope scope,
        bool disablePhysics = true,
        CancellationToken token = default)
    {
        string modelDir = scope.Subdir("model-" + Guid.NewGuid().ToString("N"));
        var model = CreateMinimalPmxModel();
        pmxPath = Path.Combine(modelDir, "actor.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        File.WriteAllBytes(Path.Combine(modelDir, "texture.png"), CreateSolidPng2x2(180, 180, 220, 255));

        string compatDir = scope.Subdir("classic-compat-" + Guid.NewGuid().ToString("N"));
        string nativePath = Path.Combine(compatDir, "Mda.D3D9.Compatibility.dll");
        string d3dxPath = Path.Combine(compatDir, "d3dx9_43.dll");
        string compilerPath = Path.Combine(compatDir, "d3dcompiler_43.dll");
        File.WriteAllText(nativePath, "fixture");
        File.WriteAllText(d3dxPath, "fixture");
        File.WriteAllText(compilerPath, "fixture");
        var engine = new EditorCompatibilityRenderEngine(
            new EditorCompatibilityRuntimeSource(nativePath, d3dxPath, compilerPath),
            ClassicCompatSurfaceIsolation.NoConfiguredMmeOrEmm);

        var workspace = new EditorProjectWorkspace(engine)
        {
            PackageCacheDirectory = scope.Subdir("pkg-cache-" + Guid.NewGuid().ToString("N"))
        };
        if (disablePhysics)
            workspace.PhysicsProviderFactory = static () => new NoPhysicsProvider();
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, token);
        workspace.AddModel(pmxPath, asset, ModelRole.Character);
        return workspace;
    }

    public static JsonDocument ReadPmaManifestJson(string packagePath)
    {
        using var zip = ZipFile.OpenRead(packagePath);
        var entry = zip.GetEntry("manifest.json")
            ?? throw new FileNotFoundException($"Missing manifest.json in package '{packagePath}'.");
        using var stream = entry.Open();
        return JsonDocument.Parse(stream);
    }

    public static string[] GetRequiredExtensions(string packagePath)
    {
        using var doc = ReadPmaManifestJson(packagePath);
        if (!doc.RootElement.TryGetProperty("requiredExtensions", out var arr))
            return [];
        return arr.EnumerateArray().Select(static e => e.GetString()!).ToArray();
    }

    public static string[] GetOptionalExtensionKeys(string packagePath)
    {
        using var doc = ReadPmaManifestJson(packagePath);
        if (!doc.RootElement.TryGetProperty("optionalExtensions", out var obj) || obj.ValueKind != JsonValueKind.Object)
            return [];
        return obj.EnumerateObject().Select(static p => p.Name).ToArray();
    }

    public static JsonElement? TryGetOptionalExtension(string packagePath, string key)
    {
        using var doc = ReadPmaManifestJson(packagePath);
        if (!doc.RootElement.TryGetProperty("optionalExtensions", out var obj) || obj.ValueKind != JsonValueKind.Object)
            return null;
        return obj.TryGetProperty(key, out var value) ? value.Clone() : null;
    }

    public static IReadOnlyList<(string Path, long Length, string Sha256)> GetPackagedFiles(string packagePath)
    {
        using var doc = ReadPmaManifestJson(packagePath);
        return doc.RootElement.GetProperty("files")
            .EnumerateArray()
            .Select(static f => (
                f.GetProperty("path").GetString()!,
                f.GetProperty("length").GetInt64(),
                f.GetProperty("sha256").GetString()!))
            .ToArray();
    }

    public static byte[] ReadPackagedBlob(string packagePath, string logicalPath)
    {
        using var zip = ZipFile.OpenRead(packagePath);
        using var doc = ReadPmaManifestJson(packagePath);
        var match = doc.RootElement.GetProperty("files")
            .EnumerateArray()
            .FirstOrDefault(f => string.Equals(f.GetProperty("path").GetString(), logicalPath, StringComparison.Ordinal));
        if (match.ValueKind == JsonValueKind.Undefined)
            throw new FileNotFoundException($"Logical path '{logicalPath}' not found in '{packagePath}'.");
        string sha = match.GetProperty("sha256").GetString()!;
        var entry = zip.GetEntry("blobs/" + sha)
            ?? throw new FileNotFoundException($"Blob 'blobs/{sha}' missing from '{packagePath}'.");
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }
}
