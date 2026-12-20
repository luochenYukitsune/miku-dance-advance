// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Text.Json;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application.AssetCatalog;

/// <summary>
/// Read-only metadata and dependency extractor for MMD/MDA asset formats
/// (PMX, PMD, VMD, VPD, X, EMM, PMM, PMA, PMC, <c>.mmdscene</c>, and MDA lighting presets)
/// using only public format readers and BCL primitives without Avalonia, GPU, or Pfim dependencies.
/// </summary>
public static class AssetMetadataExtractor
{
    private const int MaxJsonMetadataBytes = 16 * 1024 * 1024;
    private const int MaxZipManifestBytes = 16 * 1024 * 1024;

    private static readonly HashSet<string> TextureExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".tga", ".dds", ".sph", ".spa", ".webp"
    };

    private static readonly HashSet<string> ShaderExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".fx", ".fxsub", ".hlsl"
    };

    private static readonly HashSet<string> MediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".ogg", ".flac", ".mp4", ".mkv", ".avi", ".webm"
    };

    public static LocalAssetKind ClassifyByExtension(string filePath)
    {
        string ext = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(ext))
            return LocalAssetKind.Other;

        return ext.ToLowerInvariant() switch
        {
            ".pmx" => LocalAssetKind.ModelPmx,
            ".pmd" => LocalAssetKind.ModelPmd,
            ".vmd" => LocalAssetKind.MotionVmd,
            ".vpd" => LocalAssetKind.PoseVpd,
            ".x" => LocalAssetKind.AccessoryX,
            ".emm" => LocalAssetKind.EffectEmm,
            ".pmm" => LocalAssetKind.ProjectPmm,
            ".pma" => LocalAssetKind.ProjectPma,
            ".pmc" => LocalAssetKind.ProjectPmc,
            ".mmdscene" => LocalAssetKind.ProjectMmdScene,
            _ when TextureExtensions.Contains(ext) => LocalAssetKind.Texture,
            _ when ShaderExtensions.Contains(ext) => LocalAssetKind.EffectShader,
            _ when MediaExtensions.Contains(ext) => LocalAssetKind.Media,
            _ => LocalAssetKind.Other
        };
    }

    public static AssetCategory DefaultCategoryForKind(LocalAssetKind kind) => kind switch
    {
        LocalAssetKind.ModelPmx or LocalAssetKind.ModelPmd => AssetCategory.Character,
        LocalAssetKind.MotionVmd => AssetCategory.Motion,
        LocalAssetKind.PoseVpd => AssetCategory.Pose,
        LocalAssetKind.AccessoryX => AssetCategory.Accessory,
        LocalAssetKind.EffectEmm or LocalAssetKind.EffectShader => AssetCategory.Effect,
        LocalAssetKind.ProjectPmm or LocalAssetKind.ProjectPma or LocalAssetKind.ProjectPmc or LocalAssetKind.ProjectMmdScene => AssetCategory.Project,
        LocalAssetKind.LightingPreset => AssetCategory.Lighting,
        LocalAssetKind.Texture => AssetCategory.Texture,
        _ => AssetCategory.Other
    };

    /// <summary>
    /// Extracts read-only metadata and resolved/classified dependency references from a local file.
    /// Parsing failures are captured as structured diagnostics with <see cref="AssetExtractedMetadata.ParseSucceeded"/> = false
    /// rather than crashing bulk indexing, while security errors propagate.
    /// </summary>
    public static AssetExtractedMetadata ExtractFromFile(
        string filePath,
        string? rootDirectory = null,
        AssetCatalogLimits? limits = null,
        int ansiCodePage = 932)
    {
        AssetCatalogLimits effectiveLimits = limits ?? AssetCatalogLimits.Default;
        effectiveLimits.Validate();

        string canonicalFile = AssetCatalogFileSystem.NormalizeFullPath(filePath);
        string fileDir = Path.GetDirectoryName(canonicalFile) ?? canonicalFile;
        bool hasExplicitRoot = !string.IsNullOrWhiteSpace(rootDirectory);
        string canonicalRoot = hasExplicitRoot
            ? AssetCatalogFileSystem.NormalizeFullPath(rootDirectory!)
            : fileDir;
        string? stopAtRoot = hasExplicitRoot && AssetCatalogFileSystem.IsPathWithinRoot(canonicalRoot, canonicalFile)
            ? canonicalRoot
            : null;

        string fallbackName = Path.GetFileNameWithoutExtension(canonicalFile);
        if (string.IsNullOrWhiteSpace(fallbackName))
            fallbackName = Path.GetFileName(canonicalFile);

        string ext = Path.GetExtension(canonicalFile).ToLowerInvariant();
        LocalAssetKind initialKind = ClassifyByExtension(canonicalFile);

        if (ext == ".json")
            return ExtractJsonAsset(canonicalFile, fallbackName, effectiveLimits, stopAtRoot);

        if (initialKind is LocalAssetKind.Texture or LocalAssetKind.EffectShader or LocalAssetKind.Media or LocalAssetKind.Other or LocalAssetKind.Unknown)
        {
            if (effectiveLimits.RejectReparsePoints)
                AssetCatalogFileSystem.EnsureNoReparsePoints(canonicalFile, stopAtRoot, effectiveLimits.FileAttributeReader);

            return new AssetExtractedMetadata
            {
                Kind = initialKind,
                Category = DefaultCategoryForKind(initialKind),
                DisplayName = fallbackName,
                ParseSucceeded = true
            };
        }

        try
        {
            using FileStream stream = AssetCatalogFileSystem.OpenReadVerified(canonicalFile, effectiveLimits, stopAtRoot);
            return initialKind switch
            {
                LocalAssetKind.ModelPmx => ExtractPmx(stream, fallbackName, canonicalRoot, fileDir, effectiveLimits),
                LocalAssetKind.ModelPmd => ExtractPmd(stream, fallbackName, canonicalRoot, fileDir, effectiveLimits),
                LocalAssetKind.MotionVmd => ExtractVmd(stream, fallbackName, ansiCodePage),
                LocalAssetKind.PoseVpd => ExtractVpd(stream, fallbackName),
                LocalAssetKind.AccessoryX => ExtractX(stream, fallbackName, canonicalRoot, fileDir, effectiveLimits, ansiCodePage),
                LocalAssetKind.EffectEmm => ExtractEmm(stream, fallbackName, canonicalRoot, fileDir, effectiveLimits, ansiCodePage),
                LocalAssetKind.ProjectPmm => ExtractPmm(stream, fallbackName, canonicalRoot, fileDir, effectiveLimits, ansiCodePage),
                LocalAssetKind.ProjectPma => ExtractArchiveProject(stream, fallbackName, LocalAssetKind.ProjectPma, effectiveLimits),
                LocalAssetKind.ProjectPmc => ExtractArchiveProject(stream, fallbackName, LocalAssetKind.ProjectPmc, effectiveLimits),
                LocalAssetKind.ProjectMmdScene => ExtractMmdScene(stream, fallbackName, canonicalRoot, fileDir, effectiveLimits),
                _ => new AssetExtractedMetadata
                {
                    Kind = initialKind,
                    Category = DefaultCategoryForKind(initialKind),
                    DisplayName = fallbackName,
                    ParseSucceeded = true
                }
            };
        }
        catch (AssetCatalogSecurityException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or JsonException or ArgumentException
                                   or FormatException or OverflowException
                                   or PmxFormatException or VmdFormatException or VpdFormatException or EmmFormatException or PmmFormatException)
        {
            return new AssetExtractedMetadata
            {
                Kind = initialKind,
                Category = DefaultCategoryForKind(initialKind),
                DisplayName = fallbackName,
                ParseSucceeded = false,
                Diagnostics = [$"Failed to parse {initialKind}: {ex.Message}"]
            };
        }
    }

    private static AssetExtractedMetadata ExtractPmx(
        Stream stream,
        string fallbackName,
        string rootDirectory,
        string fileDirectory,
        AssetCatalogLimits limits)
    {
        PmxModel model = PmxReader.Read(stream, new PmxReadOptions { MaxInputBytes = limits.MaxAssetFileBytes });

        var sphereIndices = new HashSet<int>();
        var toonIndices = new HashSet<int>();
        foreach (PmxMaterial material in model.Materials)
        {
            if (material.SphereMode != PmxSphereMode.None && material.SphereTextureIndex >= 0)
                sphereIndices.Add(material.SphereTextureIndex);
            if (material.ToonMode == PmxToonMode.Separate && material.ToonTextureIndex >= 0)
                toonIndices.Add(material.ToonTextureIndex);
        }

        var dependencies = new List<AssetDependencyRecord>();
        var seen = new HashSet<string>(AssetCatalogFileSystem.PathComparer);
        for (int i = 0; i < model.Textures.Count; i++)
        {
            string rawRef = model.Textures[i];
            if (string.IsNullOrWhiteSpace(rawRef))
                continue;

            AssetDependencyKind depKind = toonIndices.Contains(i)
                ? AssetDependencyKind.ToonTexture
                : sphereIndices.Contains(i)
                    ? AssetDependencyKind.SphereTexture
                    : AssetDependencyKind.Texture;

            AssetDependencyRecord dep = ResolveFileDependency(rawRef, depKind, rootDirectory, fileDirectory, limits);
            string dedupKey = (dep.NormalizedRelativePath ?? dep.RawReference) + "|" + depKind;
            if (seen.Add(dedupKey))
                dependencies.Add(dep);
        }

        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["rigidBodyCount"] = model.RigidBodies.Count.ToString(CultureInfo.InvariantCulture),
            ["jointCount"] = model.Joints.Count.ToString(CultureInfo.InvariantCulture),
            ["softBodyCount"] = model.SoftBodies.Count.ToString(CultureInfo.InvariantCulture),
            ["textureSlotCount"] = model.Textures.Count.ToString(CultureInfo.InvariantCulture)
        };

        return new AssetExtractedMetadata
        {
            Kind = LocalAssetKind.ModelPmx,
            Category = AssetCategory.Character,
            DisplayName = string.IsNullOrWhiteSpace(model.Name) ? fallbackName : model.Name.Trim(),
            SecondaryName = string.IsNullOrWhiteSpace(model.EnglishName) ? null : model.EnglishName.Trim(),
            FormatVersion = model.Header.Version.ToString("0.0", CultureInfo.InvariantCulture),
            Comment = string.IsNullOrWhiteSpace(model.Comment) ? null : model.Comment,
            VertexCount = model.Vertices.Count,
            MaterialCount = model.Materials.Count,
            BoneCount = model.Bones.Count,
            MorphCount = model.Morphs.Count,
            ParseSucceeded = true,
            Dependencies = dependencies,
            ExtraFields = extra
        };
    }

    private static AssetExtractedMetadata ExtractPmd(
        Stream stream,
        string fallbackName,
        string rootDirectory,
        string fileDirectory,
        AssetCatalogLimits limits)
    {
        PmdModel model = PmdReader.Read(stream);
        var dependencies = new List<AssetDependencyRecord>();
        var diagnostics = new List<string>();
        var seen = new HashSet<string>(AssetCatalogFileSystem.PathComparer);

        if (model.UnknownTailData.Length != 0 || model.UnparsedTailBytes != 0)
            diagnostics.Add($"PMD contains unparsed/unknown trailer bytes ({model.UnknownTailData.Length + model.UnparsedTailBytes} B).");

        var usedToons = new HashSet<int>();
        foreach (ModelMaterial material in model.Materials)
        {
            if (material.ToonIndex != 255)
                usedToons.Add(material.ToonIndex);

            if (string.IsNullOrWhiteSpace(material.Texture))
                continue;

            string[] parts = material.Texture.Split('*');
            for (int p = 0; p < parts.Length; p++)
            {
                string part = parts[p].Trim();
                if (part.Length == 0)
                    continue;

                AssetDependencyKind depKind = p == 0 ? AssetDependencyKind.Texture : AssetDependencyKind.SphereTexture;
                AssetDependencyRecord dep = ResolveFileDependency(part, depKind, rootDirectory, fileDirectory, limits);
                string dedupKey = (dep.NormalizedRelativePath ?? dep.RawReference) + "|" + depKind;
                if (seen.Add(dedupKey))
                    dependencies.Add(dep);
            }
        }

        for (int i = 0; i < model.ToonTextures.Length; i++)
        {
            string toonName = model.ToonTextures[i];
            if (string.IsNullOrWhiteSpace(toonName))
                continue;

            bool isCommonToon = AssetDependencyGraph.IsPmdCommonBuiltinToon(toonName);
            if (isCommonToon && !usedToons.Contains(i))
                continue;

            AssetDependencyRecord dep = ResolvePmdToonDependency(toonName, isCommonToon, rootDirectory, fileDirectory, limits);
            string dedupKey = (dep.NormalizedRelativePath ?? dep.RawReference) + "|" + dep.Kind;
            if (seen.Add(dedupKey))
                dependencies.Add(dep);
        }

        return new AssetExtractedMetadata
        {
            Kind = LocalAssetKind.ModelPmd,
            Category = AssetCategory.Character,
            DisplayName = string.IsNullOrWhiteSpace(model.Name) ? fallbackName : model.Name.Trim(),
            SecondaryName = string.IsNullOrWhiteSpace(model.EnglishName) ? null : model.EnglishName.Trim(),
            FormatVersion = "1.0",
            Comment = string.IsNullOrWhiteSpace(model.Comment) ? null : model.Comment,
            VertexCount = model.Vertices.Length,
            MaterialCount = model.Materials.Length,
            BoneCount = model.Bones.Length,
            MorphCount = model.Morphs.Length,
            ParseSucceeded = true,
            Dependencies = dependencies,
            Diagnostics = diagnostics
        };
    }

    private static AssetExtractedMetadata ExtractVmd(Stream stream, string fallbackName, int ansiCodePage)
    {
        VmdMotion motion = VmdReader.Read(stream, new VmdReadOptions { AnsiCodePage = ansiCodePage });
        int totalKeyframes =
            motion.BoneKeyframes.Count +
            motion.MorphKeyframes.Count +
            motion.CameraKeyframes.Count +
            motion.LightKeyframes.Count +
            motion.SelfShadowKeyframes.Count +
            motion.IkKeyframes.Count;

        uint maxFrame = 0;
        foreach (VmdBoneKeyframe k in motion.BoneKeyframes) if (k.Frame > maxFrame) maxFrame = k.Frame;
        foreach (VmdMorphKeyframe k in motion.MorphKeyframes) if (k.Frame > maxFrame) maxFrame = k.Frame;
        foreach (VmdCameraKeyframe k in motion.CameraKeyframes) if (k.Frame > maxFrame) maxFrame = k.Frame;
        foreach (VmdLightKeyframe k in motion.LightKeyframes) if (k.Frame > maxFrame) maxFrame = k.Frame;
        foreach (VmdSelfShadowKeyframe k in motion.SelfShadowKeyframes) if (k.Frame > maxFrame) maxFrame = k.Frame;
        foreach (VmdIkKeyframe k in motion.IkKeyframes) if (k.Frame > maxFrame) maxFrame = k.Frame;

        var modelRefs = new List<string>();
        if (!string.IsNullOrWhiteSpace(motion.ModelName))
            modelRefs.Add(motion.ModelName.Trim());

        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["targetModelName"] = motion.ModelName ?? string.Empty,
            ["boneKeyframes"] = motion.BoneKeyframes.Count.ToString(CultureInfo.InvariantCulture),
            ["morphKeyframes"] = motion.MorphKeyframes.Count.ToString(CultureInfo.InvariantCulture),
            ["cameraKeyframes"] = motion.CameraKeyframes.Count.ToString(CultureInfo.InvariantCulture),
            ["lightKeyframes"] = motion.LightKeyframes.Count.ToString(CultureInfo.InvariantCulture)
        };

        return new AssetExtractedMetadata
        {
            Kind = LocalAssetKind.MotionVmd,
            Category = AssetCategory.Motion,
            DisplayName = fallbackName,
            SecondaryName = string.IsNullOrWhiteSpace(motion.ModelName) ? null : motion.ModelName.Trim(),
            FormatVersion = "0002",
            KeyframeCount = totalKeyframes,
            DurationFrames = maxFrame,
            ParseSucceeded = true,
            ModelReferences = modelRefs,
            Diagnostics = motion.Diagnostics.ToArray(),
            ExtraFields = extra
        };
    }

    private static AssetExtractedMetadata ExtractVpd(Stream stream, string fallbackName)
    {
        VpdPose pose = VpdReader.Read(stream);
        var modelRefs = new List<string>();
        if (!string.IsNullOrWhiteSpace(pose.ParentFileName))
            modelRefs.Add(pose.ParentFileName.Trim());

        return new AssetExtractedMetadata
        {
            Kind = LocalAssetKind.PoseVpd,
            Category = AssetCategory.Pose,
            DisplayName = fallbackName,
            SecondaryName = string.IsNullOrWhiteSpace(pose.ParentFileName) ? null : pose.ParentFileName.Trim(),
            FormatVersion = "1.0",
            BoneCount = pose.Bones.Count,
            MorphCount = pose.Morphs.Count,
            ParseSucceeded = true,
            ModelReferences = modelRefs
        };
    }

    private static AssetExtractedMetadata ExtractX(
        Stream stream,
        string fallbackName,
        string rootDirectory,
        string fileDirectory,
        AssetCatalogLimits limits,
        int ansiCodePage)
    {
        int maxBytes = (int)Math.Min(limits.MaxAssetFileBytes, 256L * 1024 * 1024);
        XTextDocument doc = XTextReader.Read(stream, new XTextReadOptions
        {
            AnsiCodePage = ansiCodePage,
            MaxInputBytes = maxBytes
        });

        var dependencies = new List<AssetDependencyRecord>();
        var seen = new HashSet<string>(AssetCatalogFileSystem.PathComparer);
        foreach (XTextMaterialRange range in doc.Materials)
        {
            string tex = range.Material.Texture;
            if (string.IsNullOrWhiteSpace(tex))
                continue;

            AssetDependencyRecord dep = ResolveFileDependency(tex, AssetDependencyKind.Texture, rootDirectory, fileDirectory, limits);
            string key = dep.NormalizedRelativePath ?? dep.RawReference;
            if (seen.Add(key))
                dependencies.Add(dep);
        }

        return new AssetExtractedMetadata
        {
            Kind = LocalAssetKind.AccessoryX,
            Category = AssetCategory.Accessory,
            DisplayName = fallbackName,
            FormatVersion = "DirectX",
            VertexCount = doc.Vertices.Count,
            MaterialCount = doc.Materials.Count,
            ParseSucceeded = true,
            Dependencies = dependencies,
            Diagnostics = doc.Diagnostics.ToArray()
        };
    }

    private static AssetExtractedMetadata ExtractEmm(
        Stream stream,
        string fallbackName,
        string rootDirectory,
        string fileDirectory,
        AssetCatalogLimits limits,
        int ansiCodePage)
    {
        int emmCodePage = ansiCodePage is 932 or 936 ? ansiCodePage : 936;
        EmmDocument doc = EmmReader.Read(stream, new EmmReadOptions { AnsiCodePage = emmCodePage });

        var dependencies = new List<AssetDependencyRecord>();
        var seenDeps = new HashSet<string>(AssetCatalogFileSystem.PathComparer);
        var modelRefs = new List<string>();
        var diagnostics = new List<string>();

        if (!doc.IsSupportedVersion)
            diagnostics.Add($"EMM version {doc.Version} is outside supported range 1..3.");

        foreach (EmmObjectRecord obj in doc.Objects)
        {
            if (string.IsNullOrWhiteSpace(obj.Path))
                continue;

            modelRefs.Add(obj.Path);
            AssetDependencyKind depKind = obj.IsModel ? AssetDependencyKind.Model : AssetDependencyKind.Accessory;
            AddDependencyDeduplicated(dependencies, seenDeps, ResolveFileDependency(obj.Path, depKind, rootDirectory, fileDirectory, limits));
        }

        foreach (EmmEffectSection section in doc.EffectSections)
        {
            bool isNamed = !section.IsDefault;
            if (!string.IsNullOrWhiteSpace(section.DefaultPath))
                AddDependencyDeduplicated(dependencies, seenDeps, ResolveEmmEffectDependency(section.DefaultPath, isNamed, rootDirectory, fileDirectory, limits));

            foreach (EmmEffectEntry entry in section.Entries)
            {
                if (!string.IsNullOrWhiteSpace(entry.EffectPath))
                    AddDependencyDeduplicated(dependencies, seenDeps, ResolveEmmEffectDependency(entry.EffectPath, isNamed, rootDirectory, fileDirectory, limits));

                foreach (string subsetPath in entry.SubsetPaths.Values)
                {
                    if (!string.IsNullOrWhiteSpace(subsetPath))
                        AddDependencyDeduplicated(dependencies, seenDeps, ResolveEmmEffectDependency(subsetPath, isNamed, rootDirectory, fileDirectory, limits));
                }
            }
        }

        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["effectSectionCount"] = doc.EffectSections.Count.ToString(CultureInfo.InvariantCulture)
        };

        return new AssetExtractedMetadata
        {
            Kind = LocalAssetKind.EffectEmm,
            Category = AssetCategory.Effect,
            DisplayName = fallbackName,
            FormatVersion = doc.Version.ToString(CultureInfo.InvariantCulture),
            ObjectCount = doc.Objects.Count,
            ParseSucceeded = true,
            ModelReferences = modelRefs,
            Dependencies = dependencies,
            Diagnostics = diagnostics,
            ExtraFields = extra
        };
    }

    private static AssetExtractedMetadata ExtractPmm(
        Stream stream,
        string fallbackName,
        string rootDirectory,
        string fileDirectory,
        AssetCatalogLimits limits,
        int ansiCodePage)
    {
        int pmmCodePage = ansiCodePage is 932 or 936 ? ansiCodePage : 932;
        PmmDocument doc = PmmReader.Read(stream, new PmmReadOptions { AnsiCodePage = pmmCodePage });

        var dependencies = new List<AssetDependencyRecord>();
        var seenDeps = new HashSet<string>(AssetCatalogFileSystem.PathComparer);
        var modelRefs = new List<string>();

        foreach (PmmModel model in doc.Models)
        {
            string path = model.Path.Value;
            if (string.IsNullOrWhiteSpace(path))
                continue;

            modelRefs.Add(path);
            AddDependencyDeduplicated(dependencies, seenDeps, ResolveFileDependency(path, AssetDependencyKind.Model, rootDirectory, fileDirectory, limits));
        }

        foreach (PmmAccessory accessory in doc.Accessories)
        {
            string path = accessory.Path.Value;
            if (string.IsNullOrWhiteSpace(path))
                continue;

            modelRefs.Add(path);
            AddDependencyDeduplicated(dependencies, seenDeps, ResolveFileDependency(path, AssetDependencyKind.Accessory, rootDirectory, fileDirectory, limits));
        }

        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["outputWidth"] = doc.OutputWidth.ToString(CultureInfo.InvariantCulture),
            ["outputHeight"] = doc.OutputHeight.ToString(CultureInfo.InvariantCulture),
            ["modelCount"] = doc.Models.Count.ToString(CultureInfo.InvariantCulture),
            ["accessoryCount"] = doc.Accessories.Count.ToString(CultureInfo.InvariantCulture)
        };

        return new AssetExtractedMetadata
        {
            Kind = LocalAssetKind.ProjectPmm,
            Category = AssetCategory.Project,
            DisplayName = fallbackName,
            FormatVersion = doc.Version.ToString(CultureInfo.InvariantCulture),
            ObjectCount = doc.Models.Count + doc.Accessories.Count,
            ParseSucceeded = true,
            ModelReferences = modelRefs,
            Dependencies = dependencies,
            Diagnostics = doc.Diagnostics.ToArray(),
            ExtraFields = extra
        };
    }

    private static AssetExtractedMetadata ExtractArchiveProject(
        Stream stream,
        string fallbackName,
        LocalAssetKind kind,
        AssetCatalogLimits limits)
    {
        var loadOptions = new PmaLoadOptions
        {
            MaxPackageBytes = limits.MaxAssetFileBytes,
            MaxManifestBytes = MaxZipManifestBytes
        };

        PmaPackageMetadataSummary summary = kind == LocalAssetKind.ProjectPmc
            ? PmcProjectStore.InspectPackageMetadata(stream, loadOptions)
            : PmaProjectStore.InspectPackageMetadata(stream, loadOptions);

        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["archiveFormat"] = summary.Format,
            ["fileCount"] = summary.FileCount.ToString(CultureInfo.InvariantCulture),
            ["projectId"] = summary.ProjectId.ToString(),
            ["producer"] = summary.Producer,
            ["projectSchema"] = summary.ProjectSchema.ToString(CultureInfo.InvariantCulture)
        };

        return new AssetExtractedMetadata
        {
            Kind = kind,
            Category = AssetCategory.Project,
            DisplayName = fallbackName,
            FormatVersion = summary.Version.ToString(CultureInfo.InvariantCulture),
            ObjectCount = summary.ModelOriginalSourcePaths.Count,
            ParseSucceeded = true,
            ModelReferences = summary.ModelOriginalSourcePaths,
            ExtraFields = extra
        };
    }

    private static AssetExtractedMetadata ExtractMmdScene(
        Stream stream,
        string fallbackName,
        string rootDirectory,
        string fileDirectory,
        AssetCatalogLimits limits)
    {
        if (stream.Length > MaxJsonMetadataBytes)
            throw new InvalidDataException($"Scene document exceeds {MaxJsonMetadataBytes} bytes.");

        using var ms = new MemoryStream((int)Math.Min(stream.Length, MaxJsonMetadataBytes));
        CopyBounded(stream, ms, MaxJsonMetadataBytes, "Scene document");
        ms.Position = 0;

        using JsonDocument doc = JsonDocument.Parse(ms, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 64
        });

        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Scene document root must be a JSON object.");

        string? format = root.TryGetProperty("format", out JsonElement fmtEl) && fmtEl.ValueKind == JsonValueKind.String
            ? fmtEl.GetString()
            : null;
        if (!string.Equals(format, SceneProjectStore.Format, StringComparison.Ordinal) &&
            !string.Equals(format, SceneAnimationProjectStore.Format, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsupported .mmdscene format '{format}'.");
        }

        string version = root.TryGetProperty("version", out JsonElement verEl) && verEl.ValueKind == JsonValueKind.Number
            ? verEl.GetRawText()
            : "1";

        JsonElement layoutEl = string.Equals(format, SceneAnimationProjectStore.Format, StringComparison.Ordinal) &&
            root.TryGetProperty("layout", out JsonElement innerLayout) && innerLayout.ValueKind == JsonValueKind.Object
            ? innerLayout
            : root;

        var dependencies = new List<AssetDependencyRecord>();
        var seenDeps = new HashSet<string>(AssetCatalogFileSystem.PathComparer);
        var modelRefs = new List<string>();
        int objectCount = 0;
        int lightCount = 0;

        if (layoutEl.TryGetProperty("objects", out JsonElement objectsEl) && objectsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement objEl in objectsEl.EnumerateArray())
            {
                if (objEl.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Scene 'objects' array element must be a JSON object.");

                objectCount++;
                if (objEl.TryGetProperty("sourcePath", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.String)
                {
                    string? srcPath = srcEl.GetString();
                    if (!string.IsNullOrWhiteSpace(srcPath))
                    {
                        modelRefs.Add(srcPath);
                        AddDependencyDeduplicated(dependencies, seenDeps, ResolveFileDependency(srcPath, AssetDependencyKind.Model, rootDirectory, fileDirectory, limits));
                    }
                }
            }
        }

        if (layoutEl.TryGetProperty("lights", out JsonElement lightsEl) && lightsEl.ValueKind == JsonValueKind.Array)
            lightCount = lightsEl.GetArrayLength();

        if (root.TryGetProperty("motions", out JsonElement motionsEl) && motionsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement motionEl in motionsEl.EnumerateArray())
            {
                if (motionEl.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Scene 'motions' array element must be a JSON object.");

                if (motionEl.TryGetProperty("assetPath", out JsonElement pathEl) && pathEl.ValueKind == JsonValueKind.String)
                {
                    string? assetPath = pathEl.GetString();
                    if (!string.IsNullOrWhiteSpace(assetPath))
                        AddDependencyDeduplicated(dependencies, seenDeps, ResolveFileDependency(assetPath, AssetDependencyKind.Motion, rootDirectory, fileDirectory, limits));
                }
            }
        }

        if (root.TryGetProperty("sceneMotion", out JsonElement sceneMotionEl) && sceneMotionEl.ValueKind == JsonValueKind.Object &&
            sceneMotionEl.TryGetProperty("assetPath", out JsonElement smPathEl) && smPathEl.ValueKind == JsonValueKind.String)
        {
            string? assetPath = smPathEl.GetString();
            if (!string.IsNullOrWhiteSpace(assetPath))
                AddDependencyDeduplicated(dependencies, seenDeps, ResolveFileDependency(assetPath, AssetDependencyKind.Motion, rootDirectory, fileDirectory, limits));
        }

        if (root.TryGetProperty("media", out JsonElement mediaEl) && mediaEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement mediaItem in mediaEl.EnumerateArray())
            {
                if (mediaItem.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Scene 'media' array element must be a JSON object.");

                if (mediaItem.TryGetProperty("assetPath", out JsonElement mediaPathEl) && mediaPathEl.ValueKind == JsonValueKind.String)
                {
                    string? assetPath = mediaPathEl.GetString();
                    if (!string.IsNullOrWhiteSpace(assetPath))
                        AddDependencyDeduplicated(dependencies, seenDeps, ResolveFileDependency(assetPath, AssetDependencyKind.Media, rootDirectory, fileDirectory, limits));
                }
            }
        }

        var extra = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sceneFormat"] = format!
        };

        return new AssetExtractedMetadata
        {
            Kind = LocalAssetKind.ProjectMmdScene,
            Category = AssetCategory.Project,
            DisplayName = fallbackName,
            FormatVersion = version,
            ObjectCount = objectCount,
            LightCount = lightCount,
            ParseSucceeded = true,
            ModelReferences = modelRefs,
            Dependencies = dependencies,
            ExtraFields = extra
        };
    }

    private static AssetExtractedMetadata ExtractJsonAsset(
        string canonicalFile,
        string fallbackName,
        AssetCatalogLimits limits,
        string? stopAtRoot)
    {
        // Always enforce reparse-point policy before inspecting file length or contents.
        if (limits.RejectReparsePoints)
            AssetCatalogFileSystem.EnsureNoReparsePoints(canonicalFile, stopAtRoot, limits.FileAttributeReader);

        byte[] bytes;
        try
        {
            using FileStream probeStream = AssetCatalogFileSystem.OpenReadVerified(canonicalFile, limits, stopAtRoot);
            if (probeStream.Length > SceneLightingPreset.MaxFileBytes)
            {
                return new AssetExtractedMetadata
                {
                    Kind = LocalAssetKind.Other,
                    Category = AssetCategory.Other,
                    DisplayName = fallbackName,
                    ParseSucceeded = true
                };
            }

            int maxRead = (int)Math.Min(limits.MaxAssetFileBytes, SceneLightingPreset.MaxFileBytes);
            using var ms = new MemoryStream((int)Math.Min(probeStream.Length, maxRead));
            CopyBounded(probeStream, ms, maxRead, "JSON asset");
            bytes = ms.ToArray();
        }
        catch (AssetCatalogSecurityException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return new AssetExtractedMetadata
            {
                Kind = LocalAssetKind.Other,
                Category = AssetCategory.Other,
                DisplayName = fallbackName,
                ParseSucceeded = false,
                Diagnostics = [$"Failed to read JSON asset: {ex.Message}"]
            };
        }

        // Probe whether this JSON file declares MDA_LIGHTING_PRESET; ordinary/unrelated JSON falls back to Other.
        bool isLightingPreset = false;
        string? detectedVersion = null;
        try
        {
            using var probeMs = new MemoryStream(bytes, writable: false);
            using JsonDocument doc = JsonDocument.Parse(probeMs, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });

            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("format", out JsonElement fmtEl) &&
                fmtEl.ValueKind == JsonValueKind.String &&
                string.Equals(fmtEl.GetString(), "MDA_LIGHTING_PRESET", StringComparison.Ordinal))
            {
                isLightingPreset = true;
                detectedVersion = doc.RootElement.TryGetProperty("version", out JsonElement vEl) && vEl.ValueKind == JsonValueKind.Number
                    ? vEl.GetRawText()
                    : SceneLightingPreset.Version.ToString(CultureInfo.InvariantCulture);
            }
        }
        catch (JsonException)
        {
            return new AssetExtractedMetadata
            {
                Kind = LocalAssetKind.Other,
                Category = AssetCategory.Other,
                DisplayName = fallbackName,
                ParseSucceeded = true
            };
        }

        if (!isLightingPreset)
        {
            return new AssetExtractedMetadata
            {
                Kind = LocalAssetKind.Other,
                Category = AssetCategory.Other,
                DisplayName = fallbackName,
                ParseSucceeded = true
            };
        }

        try
        {
            SceneLightingPreset preset = SceneLightingPreset.Deserialize(bytes);
            var extra = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["groupCount"] = preset.Lighting.Groups.Count.ToString(CultureInfo.InvariantCulture)
            };

            return new AssetExtractedMetadata
            {
                Kind = LocalAssetKind.LightingPreset,
                Category = AssetCategory.Lighting,
                DisplayName = preset.Name,
                FormatVersion = detectedVersion,
                LightCount = preset.Lighting.Lights.Count,
                ParseSucceeded = true,
                ExtraFields = extra
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or FormatException or OverflowException)
        {
            return new AssetExtractedMetadata
            {
                Kind = LocalAssetKind.LightingPreset,
                Category = AssetCategory.Lighting,
                DisplayName = fallbackName,
                ParseSucceeded = false,
                Diagnostics = [$"Failed to parse JSON lighting preset: {ex.Message}"]
            };
        }
    }

    private static void CopyBounded(Stream source, MemoryStream destination, int maxBytes, string label)
    {
        byte[] buffer = new byte[Math.Min(16 * 1024, maxBytes)];
        while (true)
        {
            long remaining = (long)maxBytes - destination.Length;
            int toRead = (int)Math.Min(buffer.Length, remaining + 1);
            int count = source.Read(buffer, 0, toRead);
            if (count == 0)
                break;

            if (destination.Length + count > maxBytes)
                throw new InvalidDataException($"{label} expanded beyond {maxBytes} bytes.");

            destination.Write(buffer, 0, count);
        }
    }

    private static void AddDependencyDeduplicated(
        List<AssetDependencyRecord> dependencies,
        HashSet<string> seen,
        AssetDependencyRecord dependency)
    {
        string key = (dependency.NormalizedRelativePath ?? dependency.RawReference) + "|" + dependency.Kind;
        if (seen.Add(key))
            dependencies.Add(dependency);
    }

    private static AssetDependencyStatus ClassifyPathRejection(string? rejectionReason) =>
        rejectionReason is not null &&
        (rejectionReason.Contains("escapes", StringComparison.OrdinalIgnoreCase) ||
         rejectionReason.Contains("traverses", StringComparison.OrdinalIgnoreCase))
            ? AssetDependencyStatus.OutOfRootRejected
            : AssetDependencyStatus.SecurityRejected;

    private static AssetDependencyRecord ResolvePmdToonDependency(
        string rawReference,
        bool isCommonBuiltin,
        string rootDirectory,
        string fileDirectory,
        AssetCatalogLimits limits)
    {
        if (AssetCatalogFileSystem.TryResolveContainedPath(
            rootDirectory,
            fileDirectory,
            rawReference,
            limits.RejectReparsePoints,
            out string? resolvedFullPath,
            out string? normalizedRel,
            out string? rejectionReason,
            limits.FileAttributeReader))
        {
            if (File.Exists(resolvedFullPath))
            {
                return new AssetDependencyRecord
                {
                    RawReference = rawReference,
                    NormalizedRelativePath = normalizedRel,
                    ResolvedFullPath = resolvedFullPath,
                    Kind = AssetDependencyKind.ToonTexture,
                    Status = AssetDependencyStatus.Resolved
                };
            }

            if (isCommonBuiltin)
            {
                return new AssetDependencyRecord
                {
                    RawReference = rawReference,
                    NormalizedRelativePath = normalizedRel,
                    ResolvedFullPath = null,
                    Kind = AssetDependencyKind.SharedBuiltinToon,
                    Status = AssetDependencyStatus.OptionalSharedBuiltin,
                    Diagnostic = "Resolved via shared MMD built-in toon slot (no local override file present)."
                };
            }

            return new AssetDependencyRecord
            {
                RawReference = rawReference,
                NormalizedRelativePath = normalizedRel,
                ResolvedFullPath = resolvedFullPath,
                Kind = AssetDependencyKind.ToonTexture,
                Status = AssetDependencyStatus.Missing,
                Diagnostic = $"Referenced toon texture not found at '{normalizedRel}'."
            };
        }

        AssetDependencyStatus status = ClassifyPathRejection(rejectionReason);

        return new AssetDependencyRecord
        {
            RawReference = rawReference,
            Kind = AssetDependencyKind.ToonTexture,
            Status = status,
            Diagnostic = rejectionReason
        };
    }

    private static AssetDependencyRecord ResolveEmmEffectDependency(
        string rawValue,
        bool isNamedSection,
        string rootDirectory,
        string fileDirectory,
        AssetCatalogLimits limits)
    {
        if (AssetDependencyGraph.IsEmmReservedKeyword(rawValue, isNamedSection))
        {
            return new AssetDependencyRecord
            {
                RawReference = rawValue,
                Kind = AssetDependencyKind.EffectShader,
                Status = AssetDependencyStatus.ReservedKeyword,
                Diagnostic = $"EMM reserved keyword '{rawValue}' (not an external file reference)."
            };
        }

        return ResolveFileDependency(rawValue, AssetDependencyKind.EffectShader, rootDirectory, fileDirectory, limits);
    }

    internal static AssetRecord RefreshDependencies(AssetRecord asset, string rootDirectory, AssetCatalogLimits limits)
    {
        if (asset.Dependencies.Count == 0)
            return asset;

        string directory = Path.GetDirectoryName(asset.FullPath)!;
        var vault = asset.StorageMode == AssetStorageMode.ManagedVault ? new ManagedAssetVault(rootDirectory, limits) : null;
        var dependencies = asset.Dependencies.Select(dep => vault is null
            ? RebindDependency(dep, asset.Kind, rootDirectory, directory, limits)
            : RebindVaultDependency(dep, vault)).ToArray();
        if (dependencies.SequenceEqual(asset.Dependencies) && dependencies.SequenceEqual(asset.Metadata.Dependencies))
            return asset;

        return asset with { Dependencies = dependencies, Metadata = asset.Metadata with { Dependencies = dependencies } };
    }

    private static AssetDependencyRecord RebindVaultDependency(AssetDependencyRecord dependency, ManagedAssetVault vault)
    {
        // The source-relative key belongs to the project. Only the blob address moves.
        if (dependency.Status is not (AssetDependencyStatus.Resolved or AssetDependencyStatus.Missing) ||
            dependency.ExpectedDigest is not { } digest)
            return dependency;

        string extension = Path.GetExtension(dependency.ResolvedFullPath ?? dependency.RawReference);
        string blob = vault.GetBlobRelativePath(digest, extension);
        var resolved = ResolveFileDependency(blob, dependency.Kind, vault.VaultDirectory, vault.VaultDirectory, vault.Limits);
        return dependency with
        {
            ResolvedFullPath = resolved.ResolvedFullPath,
            Status = resolved.Status,
            Diagnostic = resolved.Diagnostic
        };
    }

    private static AssetDependencyRecord RebindDependency(
        AssetDependencyRecord dependency, LocalAssetKind assetKind,
        string rootDirectory, string fileDirectory, AssetCatalogLimits limits)
    {
        if (dependency.Status is AssetDependencyStatus.ReservedKeyword or AssetDependencyStatus.Ambiguous
            or AssetDependencyStatus.OutOfRootRejected or AssetDependencyStatus.SecurityRejected)
            return dependency;

        string raw = dependency.RawReference;
        var rebound = assetKind == LocalAssetKind.ModelPmd &&
            dependency.Kind is AssetDependencyKind.ToonTexture or AssetDependencyKind.SharedBuiltinToon
            ? ResolvePmdToonDependency(raw, AssetDependencyGraph.IsPmdCommonBuiltinToon(raw), rootDirectory, fileDirectory, limits)
            : ResolveFileDependency(raw, dependency.Kind, rootDirectory, fileDirectory, limits);
        // Keep captured content expectations, but resolve target IDs from the new path.
        return rebound with
        {
            ExpectedDigest = dependency.ExpectedDigest,
            TargetAssetId = rebound.Status == AssetDependencyStatus.Resolved &&
                AssetCatalogFileSystem.PathComparer.Equals(dependency.ResolvedFullPath, rebound.ResolvedFullPath)
                ? dependency.TargetAssetId : null
        };
    }

    private static AssetDependencyRecord ResolveFileDependency(
        string rawReference,
        AssetDependencyKind kind,
        string rootDirectory,
        string fileDirectory,
        AssetCatalogLimits limits)
    {
        if (AssetCatalogFileSystem.TryResolveContainedPath(
            rootDirectory,
            fileDirectory,
            rawReference,
            limits.RejectReparsePoints,
            out string? resolvedFullPath,
            out string? normalizedRel,
            out string? rejectionReason,
            limits.FileAttributeReader))
        {
            bool exists = File.Exists(resolvedFullPath);
            return new AssetDependencyRecord
            {
                RawReference = rawReference,
                NormalizedRelativePath = normalizedRel,
                ResolvedFullPath = resolvedFullPath,
                Kind = kind,
                Status = exists ? AssetDependencyStatus.Resolved : AssetDependencyStatus.Missing,
                Diagnostic = exists ? null : $"Referenced dependency not found at '{normalizedRel}'."
            };
        }

        AssetDependencyStatus status = ClassifyPathRejection(rejectionReason);

        return new AssetDependencyRecord
        {
            RawReference = rawReference,
            Kind = kind,
            Status = status,
            Diagnostic = rejectionReason
        };
    }
}
