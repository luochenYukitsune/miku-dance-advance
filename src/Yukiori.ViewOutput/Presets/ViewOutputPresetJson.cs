// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Application;
using Yukiori.Core;

namespace Yukiori.ViewOutput;

/// <summary>Metadata describing read-only legacy migrations applied while deserializing a preset.</summary>
public sealed record ViewOutputPresetMigrationInfo(
    bool RetiredDlssInPreview = false,
    bool RetiredDlssInExport = false,
    string? LegacyPreviewDlssQuality = null,
    string? LegacyExportDlssQuality = null,
    bool StrippedLegacyDlssFields = false)
{
    public static ViewOutputPresetMigrationInfo None { get; } = new();
    public bool HasRetiredDlss => RetiredDlssInPreview || RetiredDlssInExport;
}

/// <summary>Strict, bounded portable JSON. Only explicitly listed configuration fields cross this boundary.</summary>
public static class ViewOutputPresetJson
{
    public const int MaxBytes = 65536;
    public const int MaxDepth = 16;
    private const string Format = "mmd-modern-view-output-preset";
    private static readonly JsonSerializerOptions Options = CreateOptions();

    public static byte[] Serialize(ViewOutputPresetDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var dto = new PresetDto(Format, definition.SchemaVersion, definition.StableId, definition.Name,
            RenderDto.From(definition.Preview), ExportDto.From(definition.Export), EncodingDto.From(definition.Encoding));
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(dto, Options);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("View/output preset exceeds the supported byte budget.");
        return bytes;
    }

    public static ViewOutputPresetDefinition Deserialize(ReadOnlySpan<byte> bytes)
        => Deserialize(bytes, out _);

    public static ViewOutputPresetDefinition Deserialize(
        ReadOnlySpan<byte> bytes,
        out ViewOutputPresetMigrationInfo migration)
    {
        migration = ViewOutputPresetMigrationInfo.None;
        if (bytes.Length is < 1 or > MaxBytes)
            throw new InvalidDataException("View/output preset exceeds the supported byte budget.");
        try
        {
            _ = ViewOutputPresetDefinition.StrictUtf8.GetCharCount(bytes);
            using var document = JsonDocument.Parse(bytes.ToArray(), new()
            { MaxDepth = MaxDepth, AllowDuplicateProperties = false, AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("A view/output preset must be a JSON object.");
            if (!root.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number
                || !schema.TryGetInt32(out int version))
                throw new InvalidDataException("A view/output preset requires an integer schemaVersion.");
            if (version != ViewOutputPresetDefinition.CurrentSchemaVersion)
                throw new NotSupportedException($"View/output preset schema {version} is not supported.");
            var dto = DeserializePresetDto(root, out var detectedMigration) ?? throw new InvalidDataException("A view/output preset must be an object.");
            if (dto.Format != Format) throw new InvalidDataException("Unknown view/output preset format.");
            try
            {
                var definition = new ViewOutputPresetDefinition(dto.StableId, dto.Name, dto.Preview.ToRequest(), dto.Export.ToPreset(),
                    dto.Encoding?.ToPreset(), dto.SchemaVersion);
                migration = detectedMigration;
                return definition;
            }
            catch (NotSupportedException error)
            { throw new InvalidDataException("The view/output preset contains an unsupported quality combination.", error); }
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
        { throw new InvalidDataException("Invalid view/output preset data.", error); }
    }

    private struct MigrationAccumulator
    {
        public bool RetiredDlssInPreview;
        public bool RetiredDlssInExport;
        public string? LegacyPreviewDlssQuality;
        public string? LegacyExportDlssQuality;
        public bool StrippedLegacyDlssFields;

        public readonly ViewOutputPresetMigrationInfo Build()
            => RetiredDlssInPreview || RetiredDlssInExport || StrippedLegacyDlssFields
                ? new(RetiredDlssInPreview, RetiredDlssInExport, LegacyPreviewDlssQuality, LegacyExportDlssQuality, StrippedLegacyDlssFields)
                : ViewOutputPresetMigrationInfo.None;
    }

    private static PresetDto? DeserializePresetDto(JsonElement root, out ViewOutputPresetMigrationInfo migration)
    {
        if (!NeedsLegacyMigration(root))
        {
            migration = ViewOutputPresetMigrationInfo.None;
            return root.Deserialize<PresetDto>(Options);
        }

        var buffer = new ArrayBufferWriter<byte>();
        MigrationAccumulator acc = default;
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { SkipValidation = false }))
        {
            WriteMigratedRoot(writer, root, ref acc);
        }
        var dto = JsonSerializer.Deserialize<PresetDto>(buffer.WrittenSpan, Options);
        migration = acc.Build();
        return dto;
    }

    private static bool NeedsLegacyMigration(JsonElement root)
    {
        foreach (string sectionName in new[] { "preview", "export" })
        {
            if (root.TryGetProperty(sectionName, out var section) && section.ValueKind == JsonValueKind.Object
                && section.TryGetProperty("quality", out var quality) && quality.ValueKind == JsonValueKind.Object)
            {
                if (quality.TryGetProperty("pipelineMode", out var mode) && IsLegacyPipelineMode(mode))
                    return true;
                if (quality.TryGetProperty("modernV2", out var v2) && v2.ValueKind == JsonValueKind.Object
                    && v2.TryGetProperty("allowV1FallbackOnUnsupportedHardware", out _))
                    return true;
                if (quality.TryGetProperty("temporalUpscaling", out var temporal) && temporal.ValueKind == JsonValueKind.Object
                    && ((temporal.TryGetProperty("mode", out var tMode) && IsLegacyDlssMode(tMode))
                        || temporal.TryGetProperty("dlssQuality", out _)))
                    return true;
            }
        }
        return false;
    }

    private static bool IsLegacyPipelineMode(JsonElement value) =>
        (value.ValueKind == JsonValueKind.String && value.GetString() is ("Forward" or "ClusteredForward"))
        || (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int raw) && raw is 0 or 1);

    private static bool IsLegacyDlssMode(JsonElement value) =>
        (value.ValueKind == JsonValueKind.String && value.GetString() == "Dlss")
        || (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int raw) && raw == 3);

    private static bool IsValidLegacyDlssQuality(string? value) =>
        value is ("Performance" or "Balanced" or "Quality" or "UltraPerformance" or "UltraQuality" or "NativeAa");

    private static void WriteMigratedRoot(Utf8JsonWriter writer, JsonElement root, ref MigrationAccumulator acc)
    {
        writer.WriteStartObject();
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name is ("preview" or "export") && prop.Value.ValueKind == JsonValueKind.Object)
            {
                writer.WritePropertyName(prop.Name);
                WriteMigratedViewSection(writer, prop.Value, isPreview: prop.Name == "preview", ref acc);
            }
            else
            {
                writer.WritePropertyName(prop.Name);
                writer.WriteRawValue(prop.Value.GetRawText(), skipInputValidation: true);
            }
        }
        writer.WriteEndObject();
    }

    private static void WriteMigratedViewSection(Utf8JsonWriter writer, JsonElement section, bool isPreview, ref MigrationAccumulator acc)
    {
        writer.WriteStartObject();
        foreach (var prop in section.EnumerateObject())
        {
            if (prop.Name == "quality" && prop.Value.ValueKind == JsonValueKind.Object)
            {
                writer.WritePropertyName("quality");
                WriteMigratedQuality(writer, prop.Value, isPreview, ref acc);
            }
            else
            {
                writer.WritePropertyName(prop.Name);
                writer.WriteRawValue(prop.Value.GetRawText(), skipInputValidation: true);
            }
        }
        writer.WriteEndObject();
    }

    private static void WriteMigratedQuality(Utf8JsonWriter writer, JsonElement quality, bool isPreview, ref MigrationAccumulator acc)
    {
        writer.WriteStartObject();
        foreach (var prop in quality.EnumerateObject())
        {
            if (prop.Name == "pipelineMode" && IsLegacyPipelineMode(prop.Value))
            {
                writer.WriteString("pipelineMode", nameof(RenderPipelineMode.ModernV2));
            }
            else if (prop.Name == "modernV2" && prop.Value.ValueKind == JsonValueKind.Object)
            {
                writer.WritePropertyName("modernV2");
                WriteMigratedModernV2(writer, prop.Value);
            }
            else if (prop.Name == "temporalUpscaling" && prop.Value.ValueKind == JsonValueKind.Object)
            {
                writer.WritePropertyName("temporalUpscaling");
                WriteMigratedTemporalUpscaling(writer, prop.Value, isPreview, ref acc);
            }
            else
            {
                writer.WritePropertyName(prop.Name);
                writer.WriteRawValue(prop.Value.GetRawText(), skipInputValidation: true);
            }
        }
        writer.WriteEndObject();
    }

    private static void WriteMigratedTemporalUpscaling(Utf8JsonWriter writer, JsonElement temporal, bool isPreview, ref MigrationAccumulator acc)
    {
        writer.WriteStartObject();
        foreach (var prop in temporal.EnumerateObject())
        {
            if (prop.Name == "mode" && IsLegacyDlssMode(prop.Value))
            {
                writer.WriteString("mode", nameof(ViewTemporalUpscalingMode.Off));
                if (isPreview) acc.RetiredDlssInPreview = true;
                else acc.RetiredDlssInExport = true;
                continue;
            }
            if (prop.Name == "dlssQuality")
            {
                string? qualityName = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
                if (!IsValidLegacyDlssQuality(qualityName))
                    throw new JsonException("Legacy dlssQuality must be a known DLSS quality name.");
                if (isPreview) acc.LegacyPreviewDlssQuality = qualityName;
                else acc.LegacyExportDlssQuality = qualityName;
                acc.StrippedLegacyDlssFields = true;
                continue;
            }
            writer.WritePropertyName(prop.Name);
            writer.WriteRawValue(prop.Value.GetRawText(), skipInputValidation: true);
        }
        writer.WriteEndObject();
    }

    private static void WriteMigratedModernV2(Utf8JsonWriter writer, JsonElement modernV2)
    {
        writer.WriteStartObject();
        foreach (var prop in modernV2.EnumerateObject())
        {
            if (prop.Name == "allowV1FallbackOnUnsupportedHardware")
            {
                if (prop.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new JsonException("Legacy allowV1FallbackOnUnsupportedHardware must be a boolean.");
                continue;
            }
            writer.WritePropertyName(prop.Name);
            writer.WriteRawValue(prop.Value.GetRawText(), skipInputValidation: true);
        }
        writer.WriteEndObject();
    }

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = false,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            AllowDuplicateProperties = false,
            AllowTrailingCommas = false,
            ReadCommentHandling = JsonCommentHandling.Disallow,
            NumberHandling = JsonNumberHandling.Strict,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            MaxDepth = MaxDepth,
        };
        options.Converters.Add(new ExactEnumConverter<LightingMode>());
        options.Converters.Add(new ExactEnumConverter<RayGiComposition>());
        options.Converters.Add(new ExactEnumConverter<RayGiDenoiser>());
        options.Converters.Add(new ExactEnumConverter<RayGiToonResponse>());
        options.Converters.Add(new ExactEnumConverter<FrameAntialiasing>());
        options.Converters.Add(new ExactEnumConverter<ShadowFilterMode>());
        options.Converters.Add(new ExactEnumConverter<SmaaQuality>());
        options.Converters.Add(new ExactEnumConverter<SurfaceDrawOrder>());
        options.Converters.Add(new ExactEnumConverter<ViewCaptureMemoryMode>());
        options.Converters.Add(new ExactEnumConverter<ViewUpscalingMode>());
        options.Converters.Add(new ExactEnumConverter<ViewFsr1QualityPreset>());
        options.Converters.Add(new ExactEnumConverter<ViewTemporalUpscalingMode>());
        options.Converters.Add(new ExactEnumConverter<ViewTemporalQualityPreset>());
        options.Converters.Add(new ExactEnumConverter<ViewXeSsQuality>());
        options.Converters.Add(new ExactEnumConverter<RenderPipelineMode>());
        options.Converters.Add(new ExactEnumConverter<ModernV2ToneMappingMode>());
        options.Converters.Add(new ExactEnumConverter<PathTracingShadingMode>());
        options.Converters.Add(new ExactEnumConverter<OriginalTextureSampling>());
        options.Converters.Add(new OpaqueDataConverter());
        return options;
    }

    // Re-escaping provider strings can expand a valid 16 KiB payload beyond its own read budget.
    // Keep the already validated object text; no provider fields are interpreted here.
    private sealed class OpaqueDataConverter : JsonConverter<JsonElement>
    {
        public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            return document.RootElement.Clone();
        }
        public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options) =>
            writer.WriteRawValue(value.GetRawText());
    }

    private sealed class ExactEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.String) throw new JsonException("Preset enums must be named strings.");
            string? name = reader.GetString();
            if (name is null || !Enum.TryParse<T>(name, false, out var value) || Enum.GetName(value) != name)
                throw new JsonException($"Unknown {typeof(T).Name} value.");
            return value;
        }
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Enum.GetName(value) ?? throw new JsonException($"Unknown {typeof(T).Name} value."));
    }

    private sealed record PresetDto(string Format, int SchemaVersion, string StableId, string Name,
        RenderDto Preview, ExportDto Export, EncodingDto? Encoding);

    private sealed record RenderDto(int Width, int Height, QualityDto? Quality,
        ViewCaptureMemoryMode CaptureMemory = ViewCaptureMemoryMode.Auto)
    {
        internal static RenderDto From(ViewRenderRequest value) => new(value.Width, value.Height, QualityDto.From(value.Quality), value.CaptureMemory);
        internal ViewRenderRequest ToRequest() => new(Width, Height, Quality?.ToOptions(), CaptureMemory);
    }

    private sealed record ExportDto(int Width, int Height, RateDto FrameRate, QualityDto? Quality,
        ViewCaptureMemoryMode CaptureMemory = ViewCaptureMemoryMode.Auto)
    {
        internal static ExportDto From(ViewExportPreset value) =>
            new(value.Width, value.Height, new(value.FrameRate.Numerator, value.FrameRate.Denominator), QualityDto.From(value.Quality), value.CaptureMemory);
        internal ViewExportPreset ToPreset() => new(Width, Height, new(FrameRate.Numerator, FrameRate.Denominator), Quality?.ToOptions(), CaptureMemory);
    }

    private sealed record RateDto(int Numerator, int Denominator);

    private sealed record EncodingDto(string ProviderId, int SchemaVersion, JsonElement Data)
    {
        internal static EncodingDto? From(ViewOutputEncodingPreset? value)
        {
            if (value is null) return null;
            using var document = JsonDocument.Parse(value.DataJson, new() { MaxDepth = ViewOutputEncodingPreset.MaxDataDepth });
            return new(value.ProviderId, value.SchemaVersion, document.RootElement.Clone());
        }
        internal ViewOutputEncodingPreset ToPreset() => new(ProviderId, SchemaVersion, Data.GetRawText());
    }

    private sealed record QualityDto(GiDto? Gi, FrameAntialiasing? Antialiasing, SmaaQuality? SmaaQuality,
        int? SpatialSamples, UpscalingDto? Upscaling, TemporalDto? TemporalUpscaling,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DiffusionDto? Diffusion = null,
        SurfaceDrawOrder SurfaceOrder = SurfaceDrawOrder.OpaqueFirst,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] RenderPipelineMode PipelineMode = RenderPipelineMode.ModernV2,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PathTracingDto? PathTracing = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ShadowDto? Shadow = null,
        bool UseEnvironmentMipmaps = false,
        bool AdaptiveVramSampling = true,
        float RenderScale = 1f,
        bool PreviewOutlineEnabled = true,
        float PreviewOutlineWidthScale = 1f,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SharpeningDto? Sharpening = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? AnisotropicFiltering = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ShadowFilterMode? ShadowFilter = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] float? ShadowSoftness = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScreenSpaceAoDto? ScreenSpaceAo = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ModernV2Dto? ModernV2 = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BloomDto? Bloom = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AutoEmissiveDto? AutoEmissive = null)
    {
        internal static QualityDto? From(ViewQualityOptions? value) => value is null ? null : new(GiDto.From(value.Gi),
            value.Antialiasing, value.SmaaQuality, value.SpatialSamples, UpscalingDto.From(value.Upscaling),
            TemporalDto.From(value.TemporalUpscaling), DiffusionDto.From(value.Diffusion), value.SurfaceOrder,
            value.PipelineMode, PathTracingDto.From(value.PathTracing),
            ShadowDto.From(value.Shadow), value.UseEnvironmentMipmaps, value.AdaptiveVramSampling,
            value.RenderScale, value.PreviewOutlineEnabled, value.PreviewOutlineWidthScale,
            SharpeningDto.From(value.Sharpening), value.AnisotropicFiltering, value.ShadowFilter,
            value.ShadowSoftness, ScreenSpaceAoDto.From(value.ScreenSpaceAo), ModernV2Dto.From(value.ModernV2),
            BloomDto.From(value.Bloom), AutoEmissiveDto.From(value.AutoEmissive));
        internal ViewQualityOptions ToOptions() => new(Gi?.ToOptions(), Antialiasing, SmaaQuality, SpatialSamples,
            Upscaling?.ToOptions(), TemporalUpscaling?.ToOptions(), Diffusion?.ToOptions(), SurfaceOrder,
            PipelineMode, PathTracing?.ToOptions())
        {
            Shadow = Shadow?.ToOptions(),
            UseEnvironmentMipmaps = UseEnvironmentMipmaps,
            AdaptiveVramSampling = AdaptiveVramSampling,
            RenderScale = RenderScale,
            PreviewOutlineEnabled = PreviewOutlineEnabled,
            PreviewOutlineWidthScale = PreviewOutlineWidthScale,
            Sharpening = Sharpening?.ToOptions(),
            AnisotropicFiltering = AnisotropicFiltering,
            ShadowFilter = ShadowFilter,
            ShadowSoftness = ShadowSoftness,
            ScreenSpaceAo = ScreenSpaceAo?.ToOptions(),
            ModernV2 = ModernV2?.ToOptions(),
            Bloom = Bloom?.ToOptions(),
            AutoEmissive = AutoEmissive?.ToOptions(),
        };
    }

    private sealed record ModernV2Dto(
        ModernV2ToneMappingMode ToneMapping = ModernV2ToneMappingMode.GtUchimura,
        float ExposureEv = 0f,
        float LightingFeedbackStrength = 1.0f,
        bool HairOnFaceShadow = true,
        float HairOnFaceShadowStrength = 0.85f,
        bool EyeOverHairStencil = true,
        float EyeOverHairOpacity = 0.45f,
        bool ContactShadow = true,
        float ContactShadowStrength = 0.48f,
        bool PerCharacterShadow = true,
        bool SceneCsm = true,
        bool SphereNormalFace = true,
        bool SmoothNormalOutline = true,
        bool CharacterMipmaps = true,
        float ChromaticAmbientTintStrength = 0.45f,
        float AmbientFloorConvergence = 0.65f,
        float DarkSceneAmbientFloor = 0.06f,
        float RimStrength = 0.35f,
        float TerminatorWarmBandStrength = 0.18f,
        float ShadowHueShift = 0.08f,
        float HairAnisotropicSpecularStrength = 0.35f,
        bool EnableToonMultiLightBanding = true,
        float MultiLightMaxContribution = 0.85f)
    {
        internal static ModernV2Dto? From(ViewModernV2Options? value) => value is null ? null : new(
            value.ToneMapping, value.ExposureEv, value.LightingFeedbackStrength,
            value.HairOnFaceShadow, value.HairOnFaceShadowStrength,
            value.EyeOverHairStencil, value.EyeOverHairOpacity,
            value.ContactShadow, value.ContactShadowStrength,
            value.PerCharacterShadow, value.SceneCsm, value.SphereNormalFace,
            value.SmoothNormalOutline, value.CharacterMipmaps,
            value.ChromaticAmbientTintStrength, value.AmbientFloorConvergence,
            value.DarkSceneAmbientFloor, value.RimStrength,
            value.TerminatorWarmBandStrength, value.ShadowHueShift,
            value.HairAnisotropicSpecularStrength, value.EnableToonMultiLightBanding,
            value.MultiLightMaxContribution);
        internal ViewModernV2Options ToOptions() => new(
            ToneMapping, ExposureEv, LightingFeedbackStrength,
            HairOnFaceShadow, HairOnFaceShadowStrength,
            EyeOverHairStencil, EyeOverHairOpacity,
            ContactShadow, ContactShadowStrength,
            PerCharacterShadow, SceneCsm, SphereNormalFace,
            SmoothNormalOutline, CharacterMipmaps,
            ChromaticAmbientTintStrength, AmbientFloorConvergence,
            DarkSceneAmbientFloor, RimStrength,
            TerminatorWarmBandStrength, ShadowHueShift,
            HairAnisotropicSpecularStrength, EnableToonMultiLightBanding,
            MultiLightMaxContribution);
    }

    private sealed record BloomDto(bool Enabled = false, float Threshold = 1.05f, float Intensity = 0.25f, float Scatter = 0.65f)
    {
        internal static BloomDto? From(BloomOptions? value) => value is null ? null : new(value.Enabled, value.Threshold, value.Intensity, value.Scatter);
        internal BloomOptions ToOptions() => new(Enabled, Threshold, Intensity, Scatter);
    }

    private sealed record AutoEmissiveDto(bool Enabled = false, float Intensity = 1.5f, float Threshold = 0.65f)
    {
        internal static AutoEmissiveDto? From(AutoEmissiveOptions? value) => value is null ? null : new(value.Enabled, value.Intensity, value.Threshold);
        internal AutoEmissiveOptions ToOptions() => new(Enabled, Intensity, Threshold);
    }

    private sealed record PathTracingDto(PathTracingShadingMode ShadingMode, int SamplesPerFrame, int MaxBounces,
        bool ProgressiveAccumulation, int MaxAccumulatedFrames, int InteractiveSamplesPerFrame, float FireflyClamp,
        RayGiDenoiser Denoiser, bool UseHardwareRayTracing)
    {
        internal static PathTracingDto? From(PathTracingOptions? value) => value is null ? null : new(
            value.ShadingMode, value.SamplesPerFrame, value.MaxBounces, value.ProgressiveAccumulation,
            value.MaxAccumulatedFrames, value.InteractiveSamplesPerFrame, value.FireflyClamp,
            value.Denoiser, value.UseHardwareRayTracing);
        internal PathTracingOptions ToOptions() => new(ShadingMode, SamplesPerFrame, MaxBounces,
            ProgressiveAccumulation, MaxAccumulatedFrames, InteractiveSamplesPerFrame, FireflyClamp,
            Denoiser, UseHardwareRayTracing);
    }

    private sealed record ShadowDto(int Resolution = 2048, OriginalTextureSampling Sampling = OriginalTextureSampling.LinearClamp)
    {
        internal static ShadowDto? From(ViewShadowOptions? value) => value is null ? null : new(value.Resolution, value.Sampling);
        internal ViewShadowOptions ToOptions() => new(Resolution, Sampling);
    }

    private sealed record SharpeningDto(bool Enabled, float Sharpness)
    {
        internal static SharpeningDto? From(ViewSharpeningOptions? value) => value is null ? null :
            new(value.Enabled, value.Sharpness);
        internal ViewSharpeningOptions ToOptions() => new(Enabled, Sharpness);
    }

    private sealed record ScreenSpaceAoDto(bool Enabled, float Strength, float Radius, int SampleCount)
    {
        internal static ScreenSpaceAoDto? From(ScreenSpaceAoOptions? value) => value is null ? null :
            new(value.Enabled, value.Strength, value.Radius, value.SampleCount);
        internal ScreenSpaceAoOptions ToOptions() => new(Enabled, Strength, Radius, SampleCount);
    }

    private sealed record DiffusionDto(bool Enabled, float Strength, float Extent)
    {
        internal static DiffusionDto? From(ViewDiffusionOptions? value) => value is null ? null :
            new(value.Enabled, value.Strength, value.Extent);
        internal ViewDiffusionOptions ToOptions() => new(Enabled, Strength, Extent);
    }

    private sealed record GiDto(LightingMode Mode, float Strength, int SamplesPerPixel, uint Seed, float MaxRayDistance,
        float RayEpsilon, VectorDto? DirectionalLightDirection, VectorDto? DirectionalIrradiance, float DirectScale,
        float OcclusionStrength, float OcclusionRadius, RayGiComposition Composition, RayGiDenoiser Denoiser,
        RayGiToonResponse ToonResponse, bool PreviewAcceleration = false)
    {
        internal static GiDto? From(RayGiOptions? value) => value is null ? null : new(value.Mode, value.Strength,
            value.SamplesPerPixel, value.Seed, value.MaxRayDistance, value.RayEpsilon, VectorDto.From(value.DirectionalLightDirection),
            VectorDto.From(value.DirectionalIrradiance), value.DirectScale, value.OcclusionStrength, value.OcclusionRadius,
            value.Composition, value.Denoiser, value.ToonResponse, value.PreviewAcceleration);
        internal RayGiOptions ToOptions() => new(Mode, Strength, SamplesPerPixel, Seed, MaxRayDistance, RayEpsilon,
            DirectionalLightDirection?.ToVector(), DirectionalIrradiance?.ToVector(), DirectScale, OcclusionStrength,
            OcclusionRadius, Composition, Denoiser) { ToonResponse = ToonResponse, PreviewAcceleration = PreviewAcceleration };
    }

    private sealed record VectorDto(float X, float Y, float Z)
    {
        internal static VectorDto? From(Vector3? value) => value is { } vector ? new(vector.X, vector.Y, vector.Z) : null;
        internal Vector3 ToVector() => new(X, Y, Z);
    }

    private sealed record UpscalingDto(ViewUpscalingMode Mode, ViewFsr1QualityPreset QualityPreset, bool EnableRcas, float RcasSharpness)
    {
        internal static UpscalingDto? From(ViewUpscalingOptions? value) => value is null ? null :
            new(value.Mode, value.QualityPreset, value.EnableRcas, value.RcasSharpness);
        internal ViewUpscalingOptions ToOptions() => new()
        { Mode = Mode, QualityPreset = QualityPreset, EnableRcas = EnableRcas, RcasSharpness = RcasSharpness };
    }

    private sealed record TemporalDto(ViewTemporalUpscalingMode Mode, ViewTemporalQualityPreset QualityPreset,
        ViewXeSsQuality XeSsQuality, float FrameTimeMilliseconds)
    {
        internal static TemporalDto? From(ViewTemporalUpscalingOptions? value) => value is null ? null :
            new(value.Mode, value.QualityPreset, value.XeSsQuality, value.FrameTimeMilliseconds);
        internal ViewTemporalUpscalingOptions ToOptions() => new()
        { Mode = Mode, QualityPreset = QualityPreset, XeSsQuality = XeSsQuality, FrameTimeMilliseconds = FrameTimeMilliseconds };
    }
}
