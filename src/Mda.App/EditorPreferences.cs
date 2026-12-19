// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Core;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.FFmpeg;

namespace Mda.App;

/// <summary>Machine-local editor choices. These values are never written into a PMA project.</summary>
public sealed record EditorPreferences
{
    public const long Gibibyte = 1024L * 1024 * 1024;
    public const int CurrentSchemaVersion = 1;
    public const float MinCameraSensitivity = 0.2f;
    public const float MaxCameraSensitivity = 3.0f;
    public const float DefaultCameraSensitivity = 1.0f;
    private const int MaximumFileBytes = 512 * 1024;
    private static readonly object StorageGate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16
    };

    private readonly float _cameraOrbitSensitivity = DefaultCameraSensitivity;
    private readonly float _cameraPanSensitivity = DefaultCameraSensitivity;
    private readonly float _cameraZoomSensitivity = DefaultCameraSensitivity;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public int ThemeIndex { get; init; }
    public bool ShowWorldGuides { get; init; } = true;
    public bool AutoCheckUpdates { get; init; } = true;
    public bool InvertCameraOrbitX { get; init; }
    public bool InvertCameraOrbitY { get; init; }
    public bool InvertCameraPanX { get; init; }
    public bool InvertCameraPanY { get; init; }
    public bool InvertCameraZoom { get; init; }

    public float CameraOrbitSensitivity
    {
        get => _cameraOrbitSensitivity;
        init => _cameraOrbitSensitivity = NormalizeCameraSensitivity(value);
    }

    public float CameraPanSensitivity
    {
        get => _cameraPanSensitivity;
        init => _cameraPanSensitivity = NormalizeCameraSensitivity(value);
    }

    public float CameraZoomSensitivity
    {
        get => _cameraZoomSensitivity;
        init => _cameraZoomSensitivity = NormalizeCameraSensitivity(value);
    }

    /// <summary>Legacy combined horizontal axis flag retained for backwards-compatible callers and migration tests.</summary>
    [JsonIgnore]
    public bool InvertCameraMouseX
    {
        get => InvertCameraOrbitX && InvertCameraPanX;
        init { InvertCameraOrbitX = value; InvertCameraPanX = value; }
    }

    /// <summary>Legacy combined vertical axis flag retained for backwards-compatible callers and migration tests.</summary>
    [JsonIgnore]
    public bool InvertCameraMouseY
    {
        get => InvertCameraOrbitY && InvertCameraPanY;
        init { InvertCameraOrbitY = value; InvertCameraPanY = value; }
    }

    public static float NormalizeCameraSensitivity(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, MinCameraSensitivity, MaxCameraSensitivity) : DefaultCameraSensitivity;
    public string Language { get; init; } = "zh-CN";
    public string FfmpegPath { get; init; } = "";
    public string FfprobePath { get; init; } = "";
    public long PmxMaxBytes { get; init; } = 10 * Gibibyte;
    public long PmaPackageMaxBytes { get; init; } = 50 * Gibibyte;
    public long PmaExpandedMaxBytes { get; init; } = 50 * Gibibyte;
    public long PmaEntryMaxBytes { get; init; } = 10 * Gibibyte;
    public bool AutoSaveEnabled { get; init; } = true;
    public int AutoSaveIntervalMinutes { get; init; } = 3;
    public int RecoveryMaxVersions { get; init; } = 5;
    public long RecoveryMaxTotalBytes { get; init; } = 5 * Gibibyte;
    public string RecoveryDirectory { get; init; } = DefaultRecoveryDirectory;
    // Previous locations remain discoverable after a preference change and process crash.
    // They are search roots only; maintenance never moves or deletes their unhandled copies.
    public ImmutableArray<string> RecoverySearchDirectories { get; init; } = [];

    public EditorPreferences WithRecoveryDirectoryHistory(EditorPreferences previous)
    {
        ArgumentNullException.ThrowIfNull(previous);
        string current = NormalizeRecoverySearchDirectory(RecoveryDirectory);
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current };
        var history = ImmutableArray.CreateBuilder<string>();
        foreach (string path in RecoverySearchDirectories.Concat(previous.RecoverySearchDirectories).Prepend(previous.RecoveryDirectory))
        {
            string normalized = NormalizeRecoverySearchDirectory(path);
            if (roots.Add(normalized)) history.Add(normalized);
        }
        var result = this with { RecoverySearchDirectories = history.ToImmutable() };
        result.ValidateRecoverySearchDirectories();
        return result;
    }

    private void ValidateRecoverySearchDirectories()
    {
        if (RecoverySearchDirectories.IsDefault || RecoverySearchDirectories.Length > 128)
            throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.DirectoryHistoryLimit");
        foreach (string path in RecoverySearchDirectories) _ = NormalizeRecoverySearchDirectory(path);
        if (JsonSerializer.SerializeToUtf8Bytes(RecoverySearchDirectories).Length > 256 * 1024)
            throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.DirectoryHistoryLimit");
    }

    private static string NormalizeRecoverySearchDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32767 || path.Any(char.IsControl)
            || !Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal))
            throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.InvalidDirectory");
        string full = Path.GetFullPath(path);
        string root = Path.GetPathRoot(full)!;
        if (full[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.InvalidDirectory");
        return Path.TrimEndingDirectorySeparator(full);
    }

    [JsonIgnore]
    public static string DirectoryPath => EditorUserDataPaths.Current.ConfigDirectory;
    [JsonIgnore]
    public static string DefaultPath => Path.Combine(DirectoryPath, "editor-preferences.json");
    [JsonIgnore]
    public static string DefaultOutputPath => Path.Combine(DirectoryPath, "editor-output.json");
    [JsonIgnore]
    public static string DefaultPreviewPresetsPath => Path.Combine(DirectoryPath, "editor-preview-presets.json");
    [JsonIgnore]
    public static string DefaultRecoveryDirectory => EditorUserDataPaths.Current.RecoveryDirectory;

    /// <summary>Editor-only first-run preset. Backend goldens, project settings and exports retain their own defaults.</summary>
    public static ViewQualityOptions DefaultPreviewQuality { get; } = new(
        Antialiasing: FrameAntialiasing.Smaa1X, SmaaQuality: SmaaQuality.High, SpatialSamples: 1,
        PipelineMode: RenderPipelineMode.ModernV2)
    {
        ModernV2 = ViewModernV2Options.Default
    };

    public static ViewQualityOptions LoadPreviewQuality(string? path = null)
        => LoadPreviewQuality(out _, path);

    public static ViewQualityOptions LoadPreviewQuality(out ViewOutputPresetMigrationInfo migration, string? path = null)
    {
        migration = ViewOutputPresetMigrationInfo.None;
        try
        {
            var bytes = ReadBounded(path ?? Path.Combine(DirectoryPath, "editor-preview.json"));
            if (bytes is null) return DefaultPreviewQuality;
            var preset = ViewOutputPresetJson.Deserialize(bytes, out migration);
            return preset.Preview.EffectiveQuality;
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            migration = ViewOutputPresetMigrationInfo.None;
            return DefaultPreviewQuality;
        }
    }

    /// <summary>Smooth capability-aware fallback (FSR -> XeSS -> Off) for legacy preview configs that used retired DLSS.</summary>
    public static ViewQualityOptions ResolveRetiredDlssFallback(
        ViewQualityOptions quality,
        ViewOutputPresetMigrationInfo migration,
        EditorPreviewCapabilities? capabilities,
        out ViewTemporalUpscalingMode resolvedMode)
    {
        ArgumentNullException.ThrowIfNull(quality);
        ArgumentNullException.ThrowIfNull(migration);
        var temporal = quality.EffectiveTemporalUpscaling;
        resolvedMode = temporal.Mode;
        if (!migration.RetiredDlssInPreview
            || quality.PipelineMode == RenderPipelineMode.PathTracing
            || temporal.Mode != ViewTemporalUpscalingMode.Off)
            return quality;

        if (capabilities is null)
            return quality;

        if (capabilities.FsrAvailable)
        {
            var preset = migration.LegacyPreviewDlssQuality switch
            {
                "NativeAa" => ViewTemporalQualityPreset.NativeAa,
                "UltraQuality" or "Quality" => ViewTemporalQualityPreset.Quality,
                "Balanced" => ViewTemporalQualityPreset.Balanced,
                "Performance" => ViewTemporalQualityPreset.Performance,
                "UltraPerformance" => ViewTemporalQualityPreset.UltraPerformance,
                _ => ViewTemporalQualityPreset.Quality,
            };
            resolvedMode = ViewTemporalUpscalingMode.Fsr;
            return NormalizeForTemporalFallback(quality, temporal with
            {
                Mode = ViewTemporalUpscalingMode.Fsr,
                QualityPreset = preset,
            });
        }

        if (capabilities.XeSsAvailable && capabilities.XeSs is { SupportedQualities.Count: > 0 } xess)
        {
            var desired = migration.LegacyPreviewDlssQuality switch
            {
                "NativeAa" => ViewXeSsQuality.NativeAa,
                "UltraQuality" => ViewXeSsQuality.UltraQuality,
                "Quality" => ViewXeSsQuality.Quality,
                "Balanced" => ViewXeSsQuality.Balanced,
                "Performance" => ViewXeSsQuality.Performance,
                "UltraPerformance" => ViewXeSsQuality.UltraPerformance,
                _ => ViewXeSsQuality.Quality,
            };
            if (TrySelectSupportedXeSsQuality(xess.SupportedQualities, desired, out var chosen))
            {
                resolvedMode = ViewTemporalUpscalingMode.XeSs;
                return NormalizeForTemporalFallback(quality, temporal with
                {
                    Mode = ViewTemporalUpscalingMode.XeSs,
                    XeSsQuality = chosen,
                });
            }
        }

        return quality;
    }

    private static ViewQualityOptions NormalizeForTemporalFallback(
        ViewQualityOptions source,
        ViewTemporalUpscalingOptions nextTemporal)
    {
        var normalized = source with
        {
            Antialiasing = FrameAntialiasing.Off,
            SpatialSamples = 1,
            Upscaling = source.EffectiveUpscaling.Mode == ViewUpscalingMode.Off
                ? source.Upscaling
                : ViewUpscalingOptions.Off,
            RenderScale = 1f,
            TemporalUpscaling = nextTemporal,
        };
        normalized.Validate();
        return normalized;
    }

    private static bool TrySelectSupportedXeSsQuality(
        IReadOnlyList<int> supportedQualities,
        ViewXeSsQuality desired,
        out ViewXeSsQuality chosen)
    {
        if (Enum.IsDefined(desired) && supportedQualities.Contains((int)desired))
        {
            chosen = desired;
            return true;
        }
        if (supportedQualities.Contains((int)ViewXeSsQuality.Quality))
        {
            chosen = ViewXeSsQuality.Quality;
            return true;
        }
        if (supportedQualities.Contains((int)ViewXeSsQuality.NativeAa))
        {
            chosen = ViewXeSsQuality.NativeAa;
            return true;
        }
        foreach (int candidate in supportedQualities)
        {
            if (Enum.IsDefined(typeof(ViewXeSsQuality), candidate))
            {
                chosen = (ViewXeSsQuality)candidate;
                return true;
            }
        }
        chosen = default;
        return false;
    }

    public static void SavePreviewQuality(ViewQualityOptions quality, string? path = null)
    {
        quality.Validate();
        var preset = new ViewOutputPresetDefinition("local.editor-preview", "Editor preview",
            new ViewRenderRequest(1280, 720, quality), new(1920, 1080, new(30, 1)));
        WriteAtomic(path ?? Path.Combine(DirectoryPath, "editor-preview.json"), ViewOutputPresetJson.Serialize(preset));
    }

    public static IReadOnlyList<EditorPreviewCustomPreset> LoadCustomPreviewPresets(out string? diagnostic, string? path = null)
    {
        diagnostic = null;
        try
        {
            byte[]? bytes = ReadBounded(path ?? DefaultPreviewPresetsPath);
            if (bytes is null) return [];
            var snapshot = JsonSerializer.Deserialize<LocalCustomPreviewPresetsSnapshot>(bytes, JsonOptions)
                ?? throw new InvalidDataException(EditorLocalization.Text("设置文件内容为空。"));
            if (snapshot.SchemaVersion != CurrentSchemaVersion)
                throw new NotSupportedException(EditorLocalization.Text("编辑器设置版本不受支持。"));
            var result = new List<EditorPreviewCustomPreset>(snapshot.Presets.Count);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in snapshot.Presets)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Id) || string.IsNullOrWhiteSpace(entry.Name))
                    throw new InvalidDataException(EditorLocalization.Text("Mda.Text.Preview.CustomPresetInvalidData"));
                var decoded = DecodePreset(entry.PresetJson);
                var quality = decoded.Preview.EffectiveQuality;
                quality.Validate();
                if (!seenIds.Add(entry.Id))
                    throw new InvalidDataException(EditorLocalization.Text("Mda.Text.Preview.CustomPresetDuplicateId"));
                result.Add(new(entry.Id, ValidateCustomPresetName(entry.Name), quality));
            }
            return result;
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            diagnostic = EditorLocalization.Text("Mda.Text.Preview.CustomPresetReadFailed") + error.Message;
            return [];
        }
    }

    public static void SaveCustomPreviewPresets(IEnumerable<EditorPreviewCustomPreset> presets, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(presets);
        var entries = new List<LocalCustomPreviewPresetEntry>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var preset in presets)
        {
            ArgumentNullException.ThrowIfNull(preset);
            preset.Quality.Validate();
            string name = ValidateCustomPresetName(preset.Name);
            string id = string.IsNullOrWhiteSpace(preset.Id) ? "custom-" + Guid.NewGuid().ToString("N") : preset.Id.Trim();
            if (!seenIds.Add(id))
                throw EditorLocalization.Error("Mda.Text.Preview.CustomPresetDuplicateId");
            var definition = new ViewOutputPresetDefinition(id, name,
                new ViewRenderRequest(1280, 720, preset.Quality), new(1920, 1080, new(30, 1)));
            entries.Add(new(id, name, EncodePreset(definition)));
            if (entries.Count > 128)
                throw EditorLocalization.Error("Mda.Text.Preview.CustomPresetLimitExceeded");
        }
        var snapshot = new LocalCustomPreviewPresetsSnapshot(CurrentSchemaVersion, entries);
        WriteAtomic(path ?? DefaultPreviewPresetsPath, JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions));
    }

    public static EditorPreviewCustomPreset SaveCustomPreviewPreset(string name, ViewQualityOptions quality,
        string? existingId = null, string? path = null)
    {
        quality.Validate();
        string validatedName = ValidateCustomPresetName(name);
        var current = LoadCustomPreviewPresets(out string? diagnostic, path).ToList();
        if (diagnostic is not null)
            throw new InvalidDataException(diagnostic);
        string id = string.IsNullOrWhiteSpace(existingId) ? "custom-" + Guid.NewGuid().ToString("N") : existingId.Trim();
        var updated = new EditorPreviewCustomPreset(id, validatedName, quality);
        int index = current.FindIndex(item => StringComparer.Ordinal.Equals(item.Id, id));
        if (index >= 0) current[index] = updated;
        else current.Add(updated);
        SaveCustomPreviewPresets(current, path);
        return updated;
    }

    public static IReadOnlyList<EditorPreviewCustomPreset> RenameCustomPreviewPreset(string id, string newName, string? path = null)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw EditorLocalization.Error("Mda.Text.Preview.CustomPresetSelectRename");
        string validatedName = ValidateCustomPresetName(newName);
        var current = LoadCustomPreviewPresets(out string? diagnostic, path).ToList();
        if (diagnostic is not null)
            throw new InvalidDataException(diagnostic);
        int index = current.FindIndex(item => StringComparer.Ordinal.Equals(item.Id, id));
        if (index < 0)
            throw new KeyNotFoundException(EditorLocalization.Text("Mda.Text.Preview.CustomPresetNotFound"));
        current[index] = current[index] with { Name = validatedName };
        SaveCustomPreviewPresets(current, path);
        return current;
    }

    public static IReadOnlyList<EditorPreviewCustomPreset> DeleteCustomPreviewPreset(string id, string? path = null)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw EditorLocalization.Error("Mda.Text.Preview.CustomPresetSelectDelete");
        var current = LoadCustomPreviewPresets(out string? diagnostic, path).ToList();
        if (diagnostic is not null)
            throw new InvalidDataException(diagnostic);
        current.RemoveAll(item => StringComparer.Ordinal.Equals(item.Id, id));
        SaveCustomPreviewPresets(current, path);
        return current;
    }

    internal static string ValidateCustomPresetName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw EditorLocalization.Error("Mda.Text.Preview.PresetNameEmpty");
        string trimmed = name.Trim();
        if (trimmed.Length > ViewOutputPresetDefinition.MaxNameLength || trimmed.Any(char.IsControl))
            throw EditorLocalization.Error("Mda.Text.Preview.PresetNameInvalid");
        return trimmed;
    }

    public void Validate(bool requireExecutableFiles = false)
    {
        if (SchemaVersion != CurrentSchemaVersion) throw new NotSupportedException(EditorLocalization.Text("编辑器设置版本不受支持。"));
        if (ThemeIndex is < 0 or > 1) throw new ArgumentException(EditorLocalization.Text("请选择黑色或白色主题。"));
        if (Language is not ("zh-CN" or "en" or "ja")) throw new ArgumentException(EditorLocalization.Text("请选择简体中文、English 或日本語。"));
        if (!float.IsFinite(CameraOrbitSensitivity) || CameraOrbitSensitivity is < MinCameraSensitivity or > MaxCameraSensitivity)
            throw EditorLocalization.Error("Mda.Text.Preferences.CameraMouse.InvalidSensitivity",
                EditorLocalization.Label("Mda.Text.Preferences.CameraMouse.OrbitSensitivity"));
        if (!float.IsFinite(CameraPanSensitivity) || CameraPanSensitivity is < MinCameraSensitivity or > MaxCameraSensitivity)
            throw EditorLocalization.Error("Mda.Text.Preferences.CameraMouse.InvalidSensitivity",
                EditorLocalization.Label("Mda.Text.Preferences.CameraMouse.PanSensitivity"));
        if (!float.IsFinite(CameraZoomSensitivity) || CameraZoomSensitivity is < MinCameraSensitivity or > MaxCameraSensitivity)
            throw EditorLocalization.Error("Mda.Text.Preferences.CameraMouse.InvalidSensitivity",
                EditorLocalization.Label("Mda.Text.Preferences.CameraMouse.ZoomSensitivity"));
        ValidateExecutable(FfmpegPath, "FFmpeg", requireExecutableFiles);
        ValidateExecutable(FfprobePath, "ffprobe", requireExecutableFiles);
        if (PmxMaxBytes < 1 || PmaPackageMaxBytes < 1 || PmaExpandedMaxBytes < 1 || PmaEntryMaxBytes < 1)
            throw new ArgumentException(EditorLocalization.Text("所有容量上限必须大于 0。"));
        if (AutoSaveIntervalMinutes is < 1 or > 60)
            throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.InvalidInterval");
        if (RecoveryMaxVersions is < 1 or > 20)
            throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.InvalidVersions");
        if (RecoveryMaxTotalBytes < 1 || RecoveryMaxTotalBytes > 100 * Gibibyte)
            throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.InvalidBudget");
        ValidateRecoveryDirectory(RecoveryDirectory);
        ValidateRecoverySearchDirectories();
    }

    public static EditorPreferences Load() => Load(out _);

    // Migration must reject unreadable preferences instead of publishing a new default copy.
    // Older schema-one files may omit the recovery location; interpret that default relative
    // to their source layout, independent of the production process's current paths.
    internal static EditorPreferences LoadForMigration(string path, string sourceDefaultRecoveryDirectory)
    {
        byte[] bytes = ReadBounded(path) ?? throw new FileNotFoundException("Preferences disappeared during migration.", path);
        var preferences = DeserializeFromStorage(bytes);
        using var json = JsonDocument.Parse(bytes);
        if (!json.RootElement.TryGetProperty("recoveryDirectory", out _))
            preferences = preferences with { RecoveryDirectory = sourceDefaultRecoveryDirectory };
        preferences.Validate();
        return preferences;
    }

    internal byte[] SerializeForStorage()
    {
        Validate();
        return JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
    }

    /// <summary>Read-only recovery: malformed files remain on disk for diagnosis, and defaults are returned.</summary>
    public static EditorPreferences Load(out string? diagnostic, string? path = null)
    {
        diagnostic = null;
        try
        {
            byte[]? bytes = ReadBounded(path ?? DefaultPath);
            if (bytes is null) return new();
            var preferences = DeserializeFromStorage(bytes);
            preferences.Validate();
            return preferences;
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            diagnostic = EditorLocalization.Text("无法读取编辑器设置，已使用默认设置；原文件未改动。") + error.Message;
            return new();
        }
    }

    private static EditorPreferences DeserializeFromStorage(byte[] bytes)
    {
        var snapshot = JsonSerializer.Deserialize<LocalPreferencesSnapshot>(bytes, JsonOptions)
            ?? throw new InvalidDataException(EditorLocalization.Text("设置文件内容为空。"));
        bool legacyX = snapshot.InvertCameraMouseX ?? false;
        bool legacyY = snapshot.InvertCameraMouseY ?? false;
        return new EditorPreferences
        {
            SchemaVersion = snapshot.SchemaVersion,
            ThemeIndex = snapshot.ThemeIndex,
            ShowWorldGuides = snapshot.ShowWorldGuides,
            AutoCheckUpdates = snapshot.AutoCheckUpdates,
            InvertCameraOrbitX = snapshot.InvertCameraOrbitX ?? legacyX,
            InvertCameraOrbitY = snapshot.InvertCameraOrbitY ?? legacyY,
            InvertCameraPanX = snapshot.InvertCameraPanX ?? legacyX,
            InvertCameraPanY = snapshot.InvertCameraPanY ?? legacyY,
            InvertCameraZoom = snapshot.InvertCameraZoom ?? false,
            CameraOrbitSensitivity = NormalizeCameraSensitivity(snapshot.CameraOrbitSensitivity ?? DefaultCameraSensitivity),
            CameraPanSensitivity = NormalizeCameraSensitivity(snapshot.CameraPanSensitivity ?? DefaultCameraSensitivity),
            CameraZoomSensitivity = NormalizeCameraSensitivity(snapshot.CameraZoomSensitivity ?? DefaultCameraSensitivity),
            Language = snapshot.Language,
            FfmpegPath = snapshot.FfmpegPath,
            FfprobePath = snapshot.FfprobePath,
            PmxMaxBytes = snapshot.PmxMaxBytes,
            PmaPackageMaxBytes = snapshot.PmaPackageMaxBytes,
            PmaExpandedMaxBytes = snapshot.PmaExpandedMaxBytes,
            PmaEntryMaxBytes = snapshot.PmaEntryMaxBytes,
            AutoSaveEnabled = snapshot.AutoSaveEnabled,
            AutoSaveIntervalMinutes = snapshot.AutoSaveIntervalMinutes,
            RecoveryMaxVersions = snapshot.RecoveryMaxVersions,
            RecoveryMaxTotalBytes = snapshot.RecoveryMaxTotalBytes,
            RecoveryDirectory = snapshot.RecoveryDirectory,
            RecoverySearchDirectories = snapshot.RecoverySearchDirectories
        };
    }

    /// <summary>Validate and flush a new sibling file, then publish it with a single atomic rename.</summary>
    public void Save(string? path = null)
    {
        WriteAtomic(path ?? DefaultPath, SerializeForStorage());
    }

    public static OutputSettingsDraft? LoadOutputSettings(out string? diagnostic, string? path = null)
    {
        diagnostic = null;
        try
        {
            byte[]? bytes = ReadBounded(path ?? DefaultOutputPath);
            if (bytes is null) return null;
            var stored = JsonSerializer.Deserialize<LocalOutputSnapshot>(bytes, JsonOptions)
                ?? throw new InvalidDataException(EditorLocalization.Text("输出设置内容为空。"));
            if (stored.SchemaVersion != CurrentSchemaVersion)
                throw new NotSupportedException(EditorLocalization.Text("本机输出设置版本不受支持。"));
            var preset = DecodePreset(stored.PresetJson);
            var requestPreset = DecodePreset(stored.RequestPresetJson);
            var request = requestPreset.Export.CreateRequest(stored.StartFrame, stored.EndFrame, stored.PhysicsPreRollFrames,
                stored.IncludeEndFrame ?? true);
            FfmpegOutputOptions? encoding = stored.VideoEncodingJson is null ? null :
                FfmpegEncodingPreset.ToOptions(new(FfmpegEncodingPreset.ProviderId,
                    FfmpegEncodingPreset.SchemaVersion, stored.VideoEncodingJson), stored.Destination, request.Plan)
                with { Timeout = TimeSpan.FromTicks(stored.VideoTimeoutTicks) };
            var draft = new OutputSettingsDraft(preset, request, stored.MediaKind, stored.Destination,
                stored.TransparentBackground, new Vector4(stored.Background.R, stored.Background.G,
                    stored.Background.B, stored.Background.A), encoding, stored.EndFrameFollowsAnimation)
            {
                AutomaticAntialiasing = stored.AutomaticAntialiasing
            };
            draft.Validate();
            return draft;
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            diagnostic = EditorLocalization.Text("无法读取本机输出设置，已使用默认输出配置；原文件未改动。") + error.Message;
            return null;
        }
    }

    /// <summary>Store preview/output presets with the existing strict codec; host paths and ranges stay local.</summary>
    public static void SaveOutputSettings(OutputSettingsDraft settings, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        var plan = settings.Request.Plan;
        var requestPreset = new ViewOutputPresetDefinition("local.editor-request", "Editor export request",
            settings.Preset.Preview, new(plan.Width, plan.Height, plan.FrameRate, settings.Request.Quality, settings.Request.CaptureMemory));
        var background = settings.BackgroundColor;
        var stored = new LocalOutputSnapshot(CurrentSchemaVersion, EncodePreset(settings.Preset),
            EncodePreset(requestPreset), settings.MediaKind, settings.Destination, settings.TransparentBackground,
            new(background.X, background.Y, background.Z, background.W), plan.StartFrame, plan.EndFrame,
            plan.PhysicsPreRollFrames, settings.EndFrameFollowsAnimation,
            settings.VideoOptions is { } encoding ? FfmpegEncodingPreset.FromOptions(encoding).DataJson : null,
            settings.VideoOptions?.Timeout.Ticks ?? TimeSpan.FromMinutes(2).Ticks, plan.IncludeEndFrame,
            settings.AutomaticAntialiasing);
        WriteAtomic(path ?? DefaultOutputPath, JsonSerializer.SerializeToUtf8Bytes(stored, JsonOptions));
    }

    private static string EncodePreset(ViewOutputPresetDefinition preset) => Encoding.UTF8.GetString(ViewOutputPresetJson.Serialize(preset));
    private static ViewOutputPresetDefinition DecodePreset(string json) => ViewOutputPresetJson.Deserialize(Encoding.UTF8.GetBytes(json));

    private static void ValidateExecutable(string path, string name, bool requireFile)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Length == 0) return;
        if (!Path.IsPathFullyQualified(path) || path.Length > 32767 || path.Any(char.IsControl)
            || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(EditorLocalization.Format("{0} 需要完整的 .exe 文件路径；留空可自动查找。", name));
        _ = Path.GetFullPath(path);
        if (requireFile && !File.Exists(path)) throw new ArgumentException(EditorLocalization.Format("找不到 {0} 文件，请重新选择，或清空路径以自动查找。", name));
    }

    private static void ValidateRecoveryDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 32767 || path.Any(char.IsControl)
            || !Path.IsPathFullyQualified(path) || path.StartsWith("\\\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal))
            throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.InvalidDirectory");
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
            string root = Path.GetPathRoot(fullPath)!;
            if (OperatingSystem.IsWindows() && new DriveInfo(root).DriveType == DriveType.Network
                || fullPath[root.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.InvalidDirectory");
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.InvalidDirectory"); }
        if (File.Exists(fullPath)) throw EditorLocalization.Error("Mda.Text.RecoveryPreferences.DirectoryIsFile");
        // A new directory is valid; creation and write failures belong to the recovery save,
        // so opening or applying preferences never creates folders or probes with user files.
    }

    private static byte[]? ReadBounded(string path)
    {
        lock (StorageGate)
        {
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length is < 1 or > MaximumFileBytes) throw new InvalidDataException(EditorLocalization.Text("设置文件大小超出范围。"));
                using var buffer = new MemoryStream();
                byte[] block = new byte[8192];
                while (true)
                {
                    int read = input.Read(block, 0, Math.Min(block.Length, MaximumFileBytes + 1 - checked((int)buffer.Length)));
                    if (read == 0) break;
                    buffer.Write(block, 0, read);
                    if (buffer.Length > MaximumFileBytes) throw new InvalidDataException(EditorLocalization.Text("设置文件大小超出范围。"));
                }
                return buffer.ToArray();
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        if (bytes.Length is < 1 or > MaximumFileBytes) throw new InvalidDataException(EditorLocalization.Text("设置文件大小超出范围。"));
        string destination = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(destination)!;
        lock (StorageGate)
        {
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, "." + Path.GetFileName(destination) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { output.Write(bytes); output.Flush(flushToDisk: true); }
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsStorageFailure(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException or OverflowException;

    private sealed record LocalColor(float R, float G, float B, float A);
    private sealed record LocalOutputSnapshot(int SchemaVersion, string PresetJson, string RequestPresetJson,
        OutputMediaKind MediaKind, string Destination, bool TransparentBackground, LocalColor Background,
        uint StartFrame, uint EndFrame, uint PhysicsPreRollFrames, bool EndFrameFollowsAnimation,
        string? VideoEncodingJson, long VideoTimeoutTicks, bool? IncludeEndFrame = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AutomaticAntialiasing = false);
    private sealed record LocalCustomPreviewPresetEntry(string Id, string Name, string PresetJson);
    private sealed record LocalCustomPreviewPresetsSnapshot(int SchemaVersion, List<LocalCustomPreviewPresetEntry> Presets);
    private sealed record LocalPreferencesSnapshot
    {
        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public int ThemeIndex { get; init; }
        public bool ShowWorldGuides { get; init; } = true;
        public bool AutoCheckUpdates { get; init; } = true;
        public bool? InvertCameraOrbitX { get; init; }
        public bool? InvertCameraOrbitY { get; init; }
        public bool? InvertCameraPanX { get; init; }
        public bool? InvertCameraPanY { get; init; }
        public bool? InvertCameraZoom { get; init; }
        public bool? InvertCameraMouseX { get; init; }
        public bool? InvertCameraMouseY { get; init; }
        [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
        public float? CameraOrbitSensitivity { get; init; }
        [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
        public float? CameraPanSensitivity { get; init; }
        [JsonNumberHandling(JsonNumberHandling.AllowNamedFloatingPointLiterals)]
        public float? CameraZoomSensitivity { get; init; }
        public string Language { get; init; } = "zh-CN";
        public string FfmpegPath { get; init; } = "";
        public string FfprobePath { get; init; } = "";
        public long PmxMaxBytes { get; init; } = 10 * Gibibyte;
        public long PmaPackageMaxBytes { get; init; } = 50 * Gibibyte;
        public long PmaExpandedMaxBytes { get; init; } = 50 * Gibibyte;
        public long PmaEntryMaxBytes { get; init; } = 10 * Gibibyte;
        public bool AutoSaveEnabled { get; init; } = true;
        public int AutoSaveIntervalMinutes { get; init; } = 3;
        public int RecoveryMaxVersions { get; init; } = 5;
        public long RecoveryMaxTotalBytes { get; init; } = 5 * Gibibyte;
        public string RecoveryDirectory { get; init; } = DefaultRecoveryDirectory;
        public ImmutableArray<string> RecoverySearchDirectories { get; init; } = [];
    }
}

public sealed record EditorPreviewCustomPreset(string Id, string Name, ViewQualityOptions Quality);
