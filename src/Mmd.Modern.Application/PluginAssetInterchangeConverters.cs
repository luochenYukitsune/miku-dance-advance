using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using Mmd.Modern.Core;
using Mmd.Modern.Formats;

namespace Mmd.Modern.Application;

public enum NeutralImportedPixelFormat
{
    Rgba8Unorm = 0,
    Rgba8UnormSrgb = 1,
    Rgba16Float = 2,
    Rgba32Float = 3,
    R8Unorm = 4
}

public sealed record NeutralImportedTexture(
    string Name,
    int Width,
    int Height,
    NeutralImportedPixelFormat Format,
    ReadOnlyMemory<byte> Pixels);

public sealed record NeutralImportedVertex(
    Vector3 Position,
    Vector3 Normal,
    Vector2 Uv,
    int[]? BoneIndices = null,
    float[]? BoneWeights = null,
    float EdgeScale = 1f);

public sealed record NeutralImportedMaterial(
    string Name,
    Vector4 Diffuse,
    Vector3 Specular,
    float SpecularPower,
    Vector3 Ambient,
    int DiffuseTextureIndex = -1,
    bool BothFaces = false,
    bool EdgeEnabled = true,
    Vector4? EdgeColor = null,
    float EdgeSize = 1f);

public sealed record NeutralImportedBone(
    string Name,
    int ParentIndex,
    Vector3 Position,
    bool CanRotate = true,
    bool CanTranslate = false);

public sealed record NeutralImportedMorph(
    string Name,
    byte ControlPanel,
    byte MorphType,
    IReadOnlyDictionary<int, Vector3>? VertexOffsets = null);

public sealed record NeutralImportedMesh(
    string Name,
    IReadOnlyList<NeutralImportedVertex> Vertices,
    IReadOnlyList<int> Indices,
    IReadOnlyList<NeutralImportedMaterial> Materials,
    IReadOnlyList<NeutralImportedTexture> Textures,
    IReadOnlyList<NeutralImportedBone>? Bones = null,
    IReadOnlyList<NeutralImportedMorph>? Morphs = null);

public sealed record NeutralImportedBoneKeyframe(
    string BoneName,
    uint Frame,
    Vector3 Translation,
    Quaternion Rotation,
    ReadOnlyMemory<byte> Interpolation = default);

public sealed record NeutralImportedMorphKeyframe(
    string MorphName,
    uint Frame,
    float Weight);

public sealed record NeutralImportedIkKeyframe(
    uint Frame,
    bool Visible,
    IReadOnlyDictionary<string, bool>? Switches = null);

public sealed record NeutralImportedCameraKeyframe(
    uint Frame,
    Vector3 LookAt,
    Vector3 AngleRadians,
    float Distance,
    float FovDegrees,
    bool Perspective,
    ReadOnlyMemory<byte> Interpolation = default);

public sealed record NeutralImportedLightKeyframe(
    uint Frame,
    Vector3 Color,
    Vector3 Direction);

public sealed record NeutralImportedSelfShadowKeyframe(
    uint Frame,
    byte Mode,
    float Distance);

public sealed record NeutralImportedMotion(
    string Name,
    IReadOnlyList<NeutralImportedBoneKeyframe> BoneKeyframes,
    IReadOnlyList<NeutralImportedMorphKeyframe> MorphKeyframes,
    IReadOnlyList<NeutralImportedIkKeyframe>? IkKeyframes = null,
    IReadOnlyList<NeutralImportedCameraKeyframe>? CameraKeyframes = null,
    IReadOnlyList<NeutralImportedLightKeyframe>? LightKeyframes = null,
    IReadOnlyList<NeutralImportedSelfShadowKeyframe>? SelfShadowKeyframes = null);

public sealed record NeutralImportedBonePose(string BoneName, Vector3 Translation, Quaternion Rotation);
public sealed record NeutralImportedMorphPose(string MorphName, float Weight);
public sealed record NeutralImportedPose(string Name, IReadOnlyList<NeutralImportedBonePose> Bones, IReadOnlyList<NeutralImportedMorphPose> Morphs);

public sealed record NeutralImportedNativeLight(
    Guid Id,
    string Name,
    SceneLightKind Kind,
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Color,
    float Intensity = 1f,
    float Range = 10f,
    float InnerConeRadians = 0.35f,
    float OuterConeRadians = 0.7f,
    bool Enabled = true,
    bool CastShadows = true,
    Guid? GroupId = null,
    Guid? ParentObjectId = null,
    int? ParentBoneIndex = null,
    SceneLightReceiverMode ReceiverMode = SceneLightReceiverMode.All,
    IReadOnlyList<Guid>? ReceiverObjectIds = null,
    Vector2? AreaSize = null,
    float? AimDistance = null);

public sealed record NeutralImportedLightGroup(
    Guid Id,
    string Name,
    bool Enabled = true,
    float Intensity = 1f);

public sealed record NeutralImportedLightPack(
    string Name,
    IReadOnlyList<NeutralImportedNativeLight> Lights,
    IReadOnlyList<NeutralImportedLightGroup> Groups,
    SceneLightingSettings? Settings = null);

public sealed record ConvertedPmxModelPackage(
    PmxModel Model,
    IReadOnlyList<(string FileName, byte[] PngBytes)> Textures);

/// <summary>Neutral conversion helpers turning plugin-imported asset payloads into standard PMX/VMD/VPD/lighting assets
/// with zero runtime or serialization dependency on the importing plugin.</summary>
public static class PluginAssetInterchangeConverters
{
    private static readonly byte[] DefaultBoneLinearInterpolation = PmmMotionAdapter.ConvertBoneInterpolation(
        [20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107]);

    private static readonly byte[] DefaultCameraLinearInterpolation = Enumerable.Repeat((byte)20, 24).ToArray();

    public static ConvertedPmxModelPackage ConvertMeshToPmx(NeutralImportedMesh mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (string.IsNullOrWhiteSpace(mesh.Name))
            throw new ArgumentException("Imported mesh requires a non-empty name.", nameof(mesh));
        if (mesh.Vertices is null || mesh.Vertices.Count == 0)
            throw new ArgumentException("Imported mesh requires at least one vertex.", nameof(mesh));
        if (mesh.Indices is null || mesh.Indices.Count == 0 || mesh.Indices.Count % 3 != 0)
            throw new ArgumentException("Imported mesh requires a non-empty triangle index list (multiple of 3).", nameof(mesh));

        int vertexCount = mesh.Vertices.Count;
        for (int i = 0; i < mesh.Indices.Count; i++)
        {
            int idx = mesh.Indices[i];
            if ((uint)idx >= (uint)vertexCount)
                throw new ArgumentOutOfRangeException(nameof(mesh), $"Triangle index {idx} at position {i} is out of range [0, {vertexCount}).");
        }

        // 1. Bones (at least 1 root bone required for valid PMX skinning)
        var pmxBones = new List<PmxBone>();
        if (mesh.Bones is { Count: > 0 })
        {
            for (int i = 0; i < mesh.Bones.Count; i++)
            {
                var bone = mesh.Bones[i] ?? throw new ArgumentException($"Bone at index {i} is null.", nameof(mesh));
                if (string.IsNullOrWhiteSpace(bone.Name))
                    throw new ArgumentException($"Bone at index {i} requires a non-empty name.", nameof(mesh));
                if (bone.ParentIndex < -1 || bone.ParentIndex >= mesh.Bones.Count || bone.ParentIndex == i)
                    throw new ArgumentOutOfRangeException(nameof(mesh), $"Bone '{bone.Name}' has invalid parent index {bone.ParentIndex}.");
                ValidateFinite(bone.Position, $"bone[{i}].Position");

                var flags = PmxBoneFlags.Visible | PmxBoneFlags.AllowControl;
                if (bone.CanRotate) flags |= PmxBoneFlags.AllowRotate;
                if (bone.CanTranslate) flags |= PmxBoneFlags.AllowTranslate;

                pmxBones.Add(new PmxBone
                {
                    Name = bone.Name,
                    EnglishName = string.Empty,
                    Position = bone.Position,
                    ParentIndex = bone.ParentIndex,
                    DeformDepth = 0,
                    Flags = flags
                });
            }
        }
        else
        {
            pmxBones.Add(new PmxBone
            {
                Name = "センター",
                EnglishName = "center",
                Position = Vector3.Zero,
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl
            });
        }

        int boneCount = pmxBones.Count;

        // 2. Textures -> PNG files
        var textureFiles = new List<(string FileName, byte[] PngBytes)>(mesh.Textures?.Count ?? 0);
        var textureNames = new List<string>(mesh.Textures?.Count ?? 0);
        if (mesh.Textures is not null)
        {
            for (int i = 0; i < mesh.Textures.Count; i++)
            {
                var tex = mesh.Textures[i] ?? throw new ArgumentException($"Texture at index {i} is null.", nameof(mesh));
                byte[] rgba8 = ConvertToRgba8(tex);
                byte[] png = EncodeRgba8Png(tex.Width, tex.Height, rgba8);
                string fileName = $"tex_{i.ToString("D4", CultureInfo.InvariantCulture)}.png";
                textureFiles.Add((fileName, png));
                textureNames.Add(fileName);
            }
        }

        // 3. Vertices (strictly obeying PmxWriter BDEF1/BDEF2/BDEF4 invariants)
        var pmxVertices = new PmxVertex[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            var v = mesh.Vertices[i] ?? throw new ArgumentException($"Vertex at index {i} is null.", nameof(mesh));
            ValidateFinite(v.Position, $"vertex[{i}].Position");
            ValidateFinite(v.Normal, $"vertex[{i}].Normal");
            ValidateFinite(v.Uv, $"vertex[{i}].Uv");
            float edgeScale = float.IsFinite(v.EdgeScale) && v.EdgeScale >= 0f ? v.EdgeScale : 1f;

            Span<int> slots = [-1, -1, -1, -1];
            Span<float> weights = [0f, 0f, 0f, 0f];
            int used = 0;

            if (v.BoneIndices is not null && v.BoneWeights is not null)
            {
                int count = Math.Min(v.BoneIndices.Length, v.BoneWeights.Length);
                var combined = new List<(int BoneIndex, double Weight, int Order)>(Math.Min(count, 8));
                int order = 0;
                for (int s = 0; s < count; s++)
                {
                    int bIdx = v.BoneIndices[s];
                    float w = v.BoneWeights[s];
                    if (bIdx < 0 || !float.IsFinite(w) || w <= 0f)
                        continue;
                    if (bIdx >= boneCount)
                        throw new ArgumentOutOfRangeException(nameof(mesh), $"Vertex {i} references out-of-range bone index {bIdx}.");
                    int existingIdx = -1;
                    for (int k = 0; k < combined.Count; k++)
                    {
                        if (combined[k].BoneIndex == bIdx)
                        {
                            existingIdx = k;
                            break;
                        }
                    }
                    if (existingIdx >= 0)
                    {
                        var cur = combined[existingIdx];
                        combined[existingIdx] = (cur.BoneIndex, cur.Weight + w, cur.Order);
                    }
                    else
                    {
                        combined.Add((bIdx, w, order++));
                    }
                }

                if (combined.Count > 4)
                {
                    combined.Sort(static (a, b) =>
                    {
                        int cmp = b.Weight.CompareTo(a.Weight);
                        return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
                    });
                }

                used = Math.Min(4, combined.Count);
                for (int s = 0; s < used; s++)
                {
                    slots[s] = combined[s].BoneIndex;
                    weights[s] = (float)combined[s].Weight;
                }

                PmxVertexWeightType weightType;
                if (used == 0)
                {
                    weightType = PmxVertexWeightType.Bdef1;
                    slots[0] = 0;
                    weights[0] = 1f;
                }
                else if (used == 1)
                {
                    weightType = PmxVertexWeightType.Bdef1;
                    weights[0] = 1f;
                }
                else if (used == 2)
                {
                    weightType = PmxVertexWeightType.Bdef2;
                    double sum = combined[0].Weight + combined[1].Weight;
                    float w0 = sum > 0d && double.IsFinite(sum) ? Math.Clamp((float)(combined[0].Weight / sum), 0f, 1f) : 0.5f;
                    weights[0] = w0;
                    weights[1] = 1f - w0;
                }
                else
                {
                    weightType = PmxVertexWeightType.Bdef4;
                    double sum = 0d;
                    for (int s = 0; s < used; s++) sum += combined[s].Weight;
                    if (sum > 0d && double.IsFinite(sum))
                    {
                        double inv = 1d / sum;
                        for (int s = 0; s < used; s++) weights[s] = (float)(combined[s].Weight * inv);
                    }
                    else
                    {
                        weights[0] = 1f;
                        for (int s = 1; s < used; s++) weights[s] = 0f;
                    }
                }

                pmxVertices[i] = new PmxVertex
                {
                    Position = v.Position,
                    Normal = v.Normal.LengthSquared() > 1e-12f ? Vector3.Normalize(v.Normal) : Vector3.UnitY,
                    Uv = v.Uv,
                    AdditionalUvs = Array.Empty<Vector4>(),
                    WeightType = weightType,
                    BoneIndices = [slots[0], slots[1], slots[2], slots[3]],
                    BoneWeights = [weights[0], weights[1], weights[2], weights[3]],
                    EdgeScale = edgeScale
                };
                continue;
            }

            {
                pmxVertices[i] = new PmxVertex
                {
                    Position = v.Position,
                    Normal = v.Normal.LengthSquared() > 1e-12f ? Vector3.Normalize(v.Normal) : Vector3.UnitY,
                    Uv = v.Uv,
                    AdditionalUvs = Array.Empty<Vector4>(),
                    WeightType = PmxVertexWeightType.Bdef1,
                    BoneIndices = [0, -1, -1, -1],
                    BoneWeights = [1f, 0f, 0f, 0f],
                    EdgeScale = edgeScale
                };
            }
        }

        // 4. Faces
        var pmxFaces = new PmxTriangle[mesh.Indices.Count / 3];
        for (int i = 0; i < pmxFaces.Length; i++)
        {
            pmxFaces[i] = new PmxTriangle(mesh.Indices[i * 3], mesh.Indices[i * 3 + 1], mesh.Indices[i * 3 + 2]);
        }

        // 5. Materials
        var pmxMaterials = new List<PmxMaterial>();
        if (mesh.Materials is { Count: > 0 })
        {
            for (int i = 0; i < mesh.Materials.Count; i++)
            {
                var m = mesh.Materials[i] ?? throw new ArgumentException($"Material at index {i} is null.", nameof(mesh));
                if (m.DiffuseTextureIndex < -1 || m.DiffuseTextureIndex >= textureNames.Count)
                    throw new ArgumentOutOfRangeException(nameof(mesh), $"Material '{m.Name}' references invalid texture index {m.DiffuseTextureIndex}.");
                var drawMode = PmxDrawModeFlags.GroundShadow | PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow;
                if (m.BothFaces) drawMode |= PmxDrawModeFlags.BothFaces;
                if (m.EdgeEnabled) drawMode |= PmxDrawModeFlags.DrawEdge;
                pmxMaterials.Add(new PmxMaterial
                {
                    Name = string.IsNullOrWhiteSpace(m.Name) ? $"Material_{i}" : m.Name,
                    EnglishName = string.Empty,
                    Diffuse = m.Diffuse,
                    Specular = m.Specular,
                    SpecularPower = float.IsFinite(m.SpecularPower) ? Math.Max(0f, m.SpecularPower) : 5f,
                    Ambient = m.Ambient,
                    DrawMode = drawMode,
                    EdgeColor = m.EdgeColor ?? new Vector4(0f, 0f, 0f, 1f),
                    EdgeSize = float.IsFinite(m.EdgeSize) ? Math.Max(0f, m.EdgeSize) : 1f,
                    TextureIndex = m.DiffuseTextureIndex,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1,
                    Memo = string.Empty,
                    FaceVertexCount = i == 0 ? mesh.Indices.Count : 0
                });
            }
        }
        else
        {
            pmxMaterials.Add(new PmxMaterial
            {
                Name = "Default",
                EnglishName = "Default",
                Diffuse = Vector4.One,
                Specular = Vector3.Zero,
                SpecularPower = 5f,
                Ambient = new Vector3(0.5f, 0.5f, 0.5f),
                DrawMode = PmxDrawModeFlags.GroundShadow | PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow | PmxDrawModeFlags.DrawEdge,
                EdgeColor = new Vector4(0f, 0f, 0f, 1f),
                EdgeSize = 1f,
                TextureIndex = textureNames.Count > 0 ? 0 : -1,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Separate,
                ToonTextureIndex = -1,
                Memo = string.Empty,
                FaceVertexCount = mesh.Indices.Count
            });
        }

        // 6. Morphs
        var pmxMorphs = new List<PmxMorph>();
        if (mesh.Morphs is not null)
        {
            for (int i = 0; i < mesh.Morphs.Count; i++)
            {
                var morph = mesh.Morphs[i] ?? throw new ArgumentException($"Morph at index {i} is null.", nameof(mesh));
                if (string.IsNullOrWhiteSpace(morph.Name))
                    throw new ArgumentException($"Morph at index {i} requires a non-empty name.", nameof(mesh));
                var offsets = new List<PmxMorph.PositionOffset>();
                if (morph.VertexOffsets is not null)
                {
                    foreach (var (vIdx, offset) in morph.VertexOffsets.OrderBy(static p => p.Key))
                    {
                        if ((uint)vIdx >= (uint)vertexCount)
                            throw new ArgumentOutOfRangeException(nameof(mesh), $"Morph '{morph.Name}' references out-of-range vertex {vIdx}.");
                        ValidateFinite(offset, $"morph[{i}].VertexOffsets[{vIdx}]");
                        offsets.Add(new PmxMorph.PositionOffset(vIdx, offset));
                    }
                }
                pmxMorphs.Add(new PmxMorph
                {
                    Name = morph.Name,
                    EnglishName = string.Empty,
                    ControlPanel = morph.ControlPanel,
                    Type = PmxMorphType.Position,
                    PositionOffsets = offsets
                });
            }
        }

        var header = new PmxHeader
        {
            Version = 2.0f,
            HeaderDataSize = 8,
            TextEncoding = PmxTextEncoding.Utf8,
            AdditionalUvCount = 0,
            VertexIndexSize = vertexCount <= 255 ? 1 : vertexCount <= 65535 ? 2 : 4,
            TextureIndexSize = IndexWidth(textureNames.Count),
            MaterialIndexSize = IndexWidth(pmxMaterials.Count),
            BoneIndexSize = IndexWidth(pmxBones.Count),
            MorphIndexSize = IndexWidth(pmxMorphs.Count),
            RigidBodyIndexSize = 1
        };

        var model = new PmxModel
        {
            Header = header,
            Name = mesh.Name,
            EnglishName = mesh.Name,
            Comment = "Imported via neutral asset converter",
            EnglishComment = string.Empty,
            Vertices = pmxVertices,
            Faces = pmxFaces,
            Textures = textureNames,
            Materials = pmxMaterials,
            Bones = pmxBones,
            Morphs = pmxMorphs,
            DisplayFrames = Array.Empty<PmxDisplayFrame>(),
            RigidBodies = Array.Empty<PmxRigidBody>(),
            Joints = Array.Empty<PmxJoint>(),
            SoftBodies = Array.Empty<PmxSoftBody>()
        };

        return new ConvertedPmxModelPackage(model, textureFiles);
    }

    public static string StageImportedMeshToDirectory(NeutralImportedMesh mesh, string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var package = ConvertMeshToPmx(mesh);
        Directory.CreateDirectory(directory);
        foreach (var (fileName, pngBytes) in package.Textures)
            File.WriteAllBytes(Path.Combine(directory, fileName), pngBytes);

        string pmxPath = Path.Combine(directory, "model.pmx");
        using var stream = new FileStream(pmxPath, FileMode.Create, FileAccess.Write, FileShare.None);
        PmxWriter.Write(stream, package.Model, new PmxWriteOptions());
        return pmxPath;
    }

    public static (VmdMotion? ActorMotion, VmdMotion? SceneMotion) ConvertMotionToVmd(
        NeutralImportedMotion motion, string actorModelName)
    {
        ArgumentNullException.ThrowIfNull(motion);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorModelName);

        var boneKeys = new List<VmdBoneKeyframe>(motion.BoneKeyframes.Count);
        foreach (var k in motion.BoneKeyframes)
        {
            ArgumentNullException.ThrowIfNull(k);
            if (string.IsNullOrWhiteSpace(k.BoneName))
                throw new ArgumentException("Bone keyframe requires a non-empty BoneName.", nameof(motion));
            ValidateFinite(k.Translation, nameof(k.Translation));
            ValidateQuaternion(k.Rotation, k.BoneName);
            byte[] interp = k.Interpolation.Length == 64
                ? k.Interpolation.ToArray()
                : (k.Interpolation.Length == 0 ? DefaultBoneLinearInterpolation
                    : throw new ArgumentException($"Bone keyframe '{k.BoneName}' interpolation must be empty or 64 bytes.", nameof(motion)));
            boneKeys.Add(new VmdBoneKeyframe
            {
                BoneName = k.BoneName,
                Frame = k.Frame,
                Translation = k.Translation,
                Rotation = Quaternion.Normalize(k.Rotation),
                Interpolation = interp
            });
        }

        var morphKeys = new List<VmdMorphKeyframe>(motion.MorphKeyframes.Count);
        foreach (var k in motion.MorphKeyframes)
        {
            ArgumentNullException.ThrowIfNull(k);
            if (string.IsNullOrWhiteSpace(k.MorphName) || !float.IsFinite(k.Weight))
                throw new ArgumentException("Morph keyframe requires a non-empty MorphName and finite weight.", nameof(motion));
            morphKeys.Add(new VmdMorphKeyframe
            {
                MorphName = k.MorphName,
                Frame = k.Frame,
                Weight = k.Weight
            });
        }

        var ikKeys = new List<VmdIkKeyframe>(motion.IkKeyframes?.Count ?? 0);
        if (motion.IkKeyframes is not null)
        {
            foreach (var k in motion.IkKeyframes)
            {
                ArgumentNullException.ThrowIfNull(k);
                var switches = k.Switches is null
                    ? Array.Empty<VmdIkSwitch>()
                    : k.Switches.Select(static s => new VmdIkSwitch(s.Key, s.Value)).ToArray();
                ikKeys.Add(new VmdIkKeyframe
                {
                    Frame = k.Frame,
                    Visible = k.Visible,
                    Switches = switches
                });
            }
        }

        VmdMotion? actorMotion = boneKeys.Count > 0 || morphKeys.Count > 0 || ikKeys.Count > 0
            ? new VmdMotion
            {
                ModelName = actorModelName,
                BoneKeyframes = boneKeys,
                MorphKeyframes = morphKeys,
                IkKeyframes = ikKeys
            }
            : null;

        var cameraKeys = new List<VmdCameraKeyframe>(motion.CameraKeyframes?.Count ?? 0);
        if (motion.CameraKeyframes is not null)
        {
            foreach (var k in motion.CameraKeyframes)
            {
                ArgumentNullException.ThrowIfNull(k);
                ValidateFinite(k.LookAt, nameof(k.LookAt));
                ValidateFinite(k.AngleRadians, nameof(k.AngleRadians));
                if (!float.IsFinite(k.Distance) || !float.IsFinite(k.FovDegrees))
                    throw new ArgumentException("Camera keyframe requires finite distance and FOV.", nameof(motion));
                byte[] interp = k.Interpolation.Length == 24
                    ? k.Interpolation.ToArray()
                    : (k.Interpolation.Length == 0 ? DefaultCameraLinearInterpolation
                        : throw new ArgumentException("Camera keyframe interpolation must be empty or 24 bytes.", nameof(motion)));
                cameraKeys.Add(new VmdCameraKeyframe
                {
                    Frame = k.Frame,
                    Interest = k.LookAt,
                    Rotation = k.AngleRadians,
                    Distance = k.Distance,
                    ViewAngle = (uint)Math.Clamp((int)MathF.Round(k.FovDegrees), 1, 180),
                    Perspective = k.Perspective,
                    Interpolation = interp
                });
            }
        }

        var lightKeys = new List<VmdLightKeyframe>(motion.LightKeyframes?.Count ?? 0);
        if (motion.LightKeyframes is not null)
        {
            foreach (var k in motion.LightKeyframes)
            {
                ArgumentNullException.ThrowIfNull(k);
                ValidateFinite(k.Color, nameof(k.Color));
                ValidateFinite(k.Direction, nameof(k.Direction));
                lightKeys.Add(new VmdLightKeyframe
                {
                    Frame = k.Frame,
                    Color = k.Color,
                    Direction = k.Direction
                });
            }
        }

        var shadowKeys = new List<VmdSelfShadowKeyframe>(motion.SelfShadowKeyframes?.Count ?? 0);
        if (motion.SelfShadowKeyframes is not null)
        {
            foreach (var k in motion.SelfShadowKeyframes)
            {
                ArgumentNullException.ThrowIfNull(k);
                if (!float.IsFinite(k.Distance))
                    throw new ArgumentException("Self-shadow keyframe requires a finite distance.", nameof(motion));
                shadowKeys.Add(new VmdSelfShadowKeyframe
                {
                    Frame = k.Frame,
                    Mode = k.Mode,
                    Distance = k.Distance
                });
            }
        }

        VmdMotion? sceneMotion = cameraKeys.Count > 0 || lightKeys.Count > 0 || shadowKeys.Count > 0
            ? new VmdMotion
            {
                ModelName = "カメラ・照明",
                CameraKeyframes = cameraKeys,
                LightKeyframes = lightKeys,
                SelfShadowKeyframes = shadowKeys
            }
            : null;

        return (actorMotion, sceneMotion);
    }

    public static VpdPose ConvertPoseToVpd(NeutralImportedPose pose)
    {
        ArgumentNullException.ThrowIfNull(pose);
        var bones = new VpdBonePose[pose.Bones.Count];
        for (int i = 0; i < pose.Bones.Count; i++)
        {
            var b = pose.Bones[i] ?? throw new ArgumentException($"Bone pose at index {i} is null.", nameof(pose));
            ValidateFinite(b.Translation, nameof(b.Translation));
            ValidateQuaternion(b.Rotation, b.BoneName);
            bones[i] = new VpdBonePose
            {
                Index = i,
                BoneName = b.BoneName,
                Translation = b.Translation,
                Rotation = Quaternion.Normalize(b.Rotation)
            };
        }

        var morphs = new VpdMorphPose[pose.Morphs.Count];
        for (int i = 0; i < pose.Morphs.Count; i++)
        {
            var m = pose.Morphs[i] ?? throw new ArgumentException($"Morph pose at index {i} is null.", nameof(pose));
            if (!float.IsFinite(m.Weight))
                throw new ArgumentException($"Morph '{m.MorphName}' requires a finite weight.", nameof(pose));
            morphs[i] = new VpdMorphPose
            {
                Index = i,
                MorphName = m.MorphName,
                Weight = m.Weight
            };
        }

        return new VpdPose
        {
            ParentFileName = string.IsNullOrWhiteSpace(pose.Name) ? "pose" : pose.Name,
            Bones = bones,
            Morphs = morphs
        };
    }

    public static SceneLightingSnapshot ConvertLightPackToSnapshot(NeutralImportedLightPack pack)
    {
        ArgumentNullException.ThrowIfNull(pack);
        var groups = pack.Groups.Select(static g =>
        {
            Guid id = g.Id == Guid.Empty ? Guid.NewGuid() : g.Id;
            return new SceneLightGroup(id, g.Name, g.Enabled, g.Intensity);
        }).ToArray();

        var lights = pack.Lights.Select(static l =>
        {
            Guid id = l.Id == Guid.Empty ? Guid.NewGuid() : l.Id;
            SceneLightParent? parent = l.ParentObjectId is { } objId && l.ParentBoneIndex is { } boneIdx
                ? new SceneLightParent(objId, boneIdx)
                : null;
            SceneLightReceivers? receivers = l.ReceiverMode == SceneLightReceiverMode.All
                ? null
                : new SceneLightReceivers(l.ReceiverMode, l.ReceiverObjectIds ?? Array.Empty<Guid>());
            return new NativeSceneLight(
                id,
                l.Name,
                l.Kind,
                l.Position,
                l.Rotation,
                l.Color,
                l.Intensity,
                l.Range,
                l.InnerConeRadians,
                l.OuterConeRadians,
                l.Enabled,
                l.CastShadows,
                l.GroupId,
                parent,
                receivers,
                l.AreaSize,
                l.AimDistance);
        }).ToArray();

        return new SceneLightingSnapshot(lights, groups, pack.Settings ?? SceneLightingSettings.Default);
    }

    private static byte[] ConvertToRgba8(NeutralImportedTexture tex)
    {
        if (tex.Width is < 1 or > 4096 || tex.Height is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(tex), $"Texture '{tex.Name}' dimensions must be in [1, 4096].");
        int pixelCount = checked(tex.Width * tex.Height);
        var src = tex.Pixels.Span;
        byte[] rgba = new byte[checked(pixelCount * 4)];

        switch (tex.Format)
        {
            case NeutralImportedPixelFormat.Rgba8Unorm:
            case NeutralImportedPixelFormat.Rgba8UnormSrgb:
                if (src.Length != rgba.Length)
                    throw new ArgumentException($"Texture '{tex.Name}' RGBA8 byte length {src.Length} does not match {rgba.Length}.", nameof(tex));
                src.CopyTo(rgba);
                break;

            case NeutralImportedPixelFormat.R8Unorm:
                if (src.Length != pixelCount)
                    throw new ArgumentException($"Texture '{tex.Name}' R8 byte length {src.Length} does not match {pixelCount}.", nameof(tex));
                for (int i = 0; i < pixelCount; i++)
                {
                    byte v = src[i];
                    int dst = i * 4;
                    rgba[dst] = v;
                    rgba[dst + 1] = v;
                    rgba[dst + 2] = v;
                    rgba[dst + 3] = 255;
                }
                break;

            case NeutralImportedPixelFormat.Rgba16Float:
                if (src.Length != checked(pixelCount * 8))
                    throw new ArgumentException($"Texture '{tex.Name}' RGBA16F byte length {src.Length} does not match {pixelCount * 8}.", nameof(tex));
                for (int i = 0; i < pixelCount * 4; i++)
                {
                    float f = (float)BinaryPrimitives.ReadHalfLittleEndian(src.Slice(i * 2, 2));
                    rgba[i] = FloatToByte(f);
                }
                break;

            case NeutralImportedPixelFormat.Rgba32Float:
                if (src.Length != checked(pixelCount * 16))
                    throw new ArgumentException($"Texture '{tex.Name}' RGBA32F byte length {src.Length} does not match {pixelCount * 16}.", nameof(tex));
                for (int i = 0; i < pixelCount * 4; i++)
                {
                    float f = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(i * 4, 4));
                    rgba[i] = FloatToByte(f);
                }
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(tex), $"Unsupported pixel format {tex.Format}.");
        }
        return rgba;
    }

    private static byte FloatToByte(float value)
    {
        if (!float.IsFinite(value)) return 0;
        return (byte)Math.Clamp((int)MathF.Round(value * 255f), 0, 255);
    }

    internal static byte[] EncodeRgba8Png(int width, int height, ReadOnlySpan<byte> rgba)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        Span<byte> header = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], height);
        header[8] = 8;
        header[9] = 6; // RGBA
        WriteChunk(output, "IHDR"u8, header);
        WriteChunk(output, "sRGB"u8, [0]);

        using (var idatBuffer = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idatBuffer, CompressionLevel.Optimal, leaveOpen: true))
            {
                int rowBytes = width * 4;
                Span<byte> filterByte = [0];
                for (int y = 0; y < height; y++)
                {
                    zlib.Write(filterByte);
                    zlib.Write(rgba.Slice(y * rowBytes, rowBytes));
                }
            }
            WriteChunk(output, "IDAT"u8, idatBuffer.GetBuffer().AsSpan(0, (int)idatBuffer.Length));
        }

        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> intBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(intBuf, data.Length);
        output.Write(intBuf);
        output.Write(type);
        output.Write(data);
        uint crc = uint.MaxValue;
        foreach (byte b in type) crc = UpdateCrc(crc, b);
        foreach (byte b in data) crc = UpdateCrc(crc, b);
        BinaryPrimitives.WriteUInt32BigEndian(intBuf, ~crc);
        output.Write(intBuf);
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (int bit = 0; bit < 8; bit++)
            crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }

    private static int IndexWidth(int count) => count <= 127 ? 1 : count <= 32767 ? 2 : 4;

    private static void ValidateFinite(Vector2 v, string name)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y))
            throw new ArgumentException($"{name} must have finite components.", name);
    }

    private static void ValidateFinite(Vector3 v, string name)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
            throw new ArgumentException($"{name} must have finite components.", name);
    }

    private static void ValidateQuaternion(Quaternion q, string name)
    {
        if (!float.IsFinite(q.X) || !float.IsFinite(q.Y) || !float.IsFinite(q.Z) || !float.IsFinite(q.W)
            || q.LengthSquared() < 1e-12f)
            throw new ArgumentException($"Quaternion for '{name}' must be finite and non-zero.", name);
    }
}
