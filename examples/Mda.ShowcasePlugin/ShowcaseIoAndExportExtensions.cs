// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Yukiori.Plugins.Contracts;

namespace Mda.ShowcasePlugin;

internal sealed class ShowcaseLightPackImporter : IPluginAssetImporter
{
    public string ImporterId => "showcase-lightpack";
    public LocalizedText DisplayName { get; } = LocalizedText.From(
        "MDA Light Pack (.mdalight.json)",
        zhCn: "MDA 灯光包 (.mdalight.json)",
        en: "MDA Light Pack (.mdalight.json)",
        ja: "MDA ライトパック (.mdalight.json)");
    public IReadOnlyList<string> FileExtensions { get; } = [".mdalight.json"];
    public ImportedAssetKind SupportedKinds => ImportedAssetKind.LightPack;

    public async Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        string json = await File.ReadAllTextAsync(request.SourcePath, cancellationToken);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string name = root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
            ? nameProp.GetString() ?? "Imported Light Pack"
            : Path.GetFileNameWithoutExtension(request.SourcePath);

        var groupId = Guid.NewGuid();
        var groups = new List<LightGroupSnapshot>
        {
            new(groupId, name, Enabled: true, Intensity: 1f)
        };
        var lights = new List<NativeLightSnapshot>();
        if (root.TryGetProperty("lights", out var lightsElem) && lightsElem.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in lightsElem.EnumerateArray())
            {
                string lightName = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString() ?? "Light"
                    : "Light";
                var pos = ReadVector3(item, "position", new Vector3(0f, 2f, -2f));
                var color = ReadVector3(item, "color", Vector3.One);
                float intensity = item.TryGetProperty("intensity", out var inten) && inten.TryGetSingle(out float iv)
                    ? iv
                    : 1f;
                lights.Add(new NativeLightSnapshot(
                    Id: Guid.NewGuid(),
                    Name: lightName,
                    Kind: NativeLightKind.Point,
                    Position: pos,
                    Rotation: Quaternion.Identity,
                    Color: color,
                    Intensity: intensity,
                    GroupId: groupId));
            }
        }

        return new ImportedLightPackAsset(name, lights, groups);
    }

    private static Vector3 ReadVector3(JsonElement obj, string propName, Vector3 fallback)
    {
        if (!obj.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() < 3)
            return fallback;
        return new Vector3(
            arr[0].GetSingle(),
            arr[1].GetSingle(),
            arr[2].GetSingle());
    }
}

internal sealed class ShowcaseSceneManifestExporter : IPluginAssetExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string ExporterId => "showcase-scene-manifest";
    public LocalizedText DisplayName { get; } = LocalizedText.From(
        "MDA Scene Manifest (.mdascene.json)",
        zhCn: "MDA 场景清单 (.mdascene.json)",
        en: "MDA Scene Manifest (.mdascene.json)",
        ja: "MDA シーンマニフェスト (.mdascene.json)");
    public IReadOnlyList<string> FileExtensions { get; } = [".mdascene.json"];
    public IReadOnlyList<StyleParameterDescriptor> Options => Array.Empty<StyleParameterDescriptor>();

    public async Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var dir = Path.GetDirectoryName(request.DestinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var payload = new
        {
            documentId = request.Snapshot.DocumentId,
            engineMode = request.Snapshot.EngineMode,
            modelCount = request.Snapshot.Scene.Models.Count,
            models = request.Snapshot.Scene.Models.Select(m => new { m.ObjectId, m.Name, role = m.Role.ToString() }),
            nativeLightCount = request.Snapshot.Scene.NativeLights.Count,
            lightGroupCount = request.Snapshot.Scene.LightGroups.Count,
            defaultStyleId = request.Snapshot.Scene.Styles.DefaultStyleId,
            postProcessEffects = request.Snapshot.Scene.PostProcessStack.Select(p => new { p.EffectId, p.Enabled }),
            skyEnabled = request.Snapshot.Scene.SkyEnvironment.Enabled,
            skyEnvironmentId = request.Snapshot.Scene.SkyEnvironment.EnvironmentId
        };

        await File.WriteAllTextAsync(request.DestinationPath, JsonSerializer.Serialize(payload, JsonOptions), cancellationToken);
    }
}

internal sealed class ShowcaseFrameMetadataProcessor : IPluginExportFrameProcessor
{
    public const string StampCornerKey = "stampCorner";
    public const string WriteSidecarKey = "writeSidecar";

    private static readonly IReadOnlyList<StyleParameterDescriptor> ParameterList =
    [
        new(
            Key: StampCornerKey,
            DisplayName: LocalizedText.From("Stamp Corner Marker", zhCn: "写入角标像素标记", en: "Stamp Corner Marker", ja: "コーナーマーカーを描画"),
            Kind: StyleParameterKind.Bool,
            DefaultBool: false),
        new(
            Key: WriteSidecarKey,
            DisplayName: LocalizedText.From("Write JSONL Sidecar", zhCn: "导出 JSONL 旁路元数据", en: "Write JSONL Sidecar", ja: "JSONL サイドカーを出力"),
            Kind: StyleParameterKind.Bool,
            DefaultBool: true)
    ];

    public string ProcessorId => "showcase-frame-metadata";
    public LocalizedText DisplayName { get; } = LocalizedText.From(
        "Showcase Frame Metadata",
        zhCn: "展示帧元数据处理器",
        en: "Showcase Frame Metadata",
        ja: "ショーケースフレームメタデータ");
    public int Order => 100;
    public IReadOnlyList<StyleParameterDescriptor> Parameters => ParameterList;

    public async ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        bool stampCorner = context.Parameters?.BoolValues is not null
            && context.Parameters.BoolValues.TryGetValue(StampCornerKey, out bool sc) && sc;
        bool writeSidecar = context.Parameters?.BoolValues is null
            || !context.Parameters.BoolValues.TryGetValue(WriteSidecarKey, out bool ws) || ws;

        if (stampCorner && context.Width >= 4 && context.Height >= 4)
        {
            var pixels = context.RgbaPixels.Span;
            byte marker = (context.FrameIndex & 1) == 0 ? (byte)255 : (byte)64;
            for (int y = context.Height - 4; y < context.Height; y++)
            {
                for (int x = context.Width - 4; x < context.Width; x++)
                {
                    int idx = (y * context.Width + x) * 4;
                    if (idx + 3 < pixels.Length)
                    {
                        pixels[idx] = marker;
                        pixels[idx + 1] = 220;
                        pixels[idx + 2] = 64;
                        pixels[idx + 3] = 255;
                    }
                }
            }
        }

        if (writeSidecar && !string.IsNullOrWhiteSpace(context.OutputDirectory))
        {
            Directory.CreateDirectory(context.OutputDirectory);
            string sidecarPath = Path.Combine(context.OutputDirectory, "api2-showcase-frames.jsonl");
            double ptsSeconds = context.PresentationTimeDenominator.IsZero
                ? 0.0
                : (double)context.PresentationTimeNumerator / (double)context.PresentationTimeDenominator;
            string line = JsonSerializer.Serialize(new
            {
                frameIndex = context.FrameIndex,
                totalFrames = context.TotalFrames,
                ptsSeconds = Math.Round(ptsSeconds, 6),
                lookAt = new[] { context.Camera.LookAt.X, context.Camera.LookAt.Y, context.Camera.LookAt.Z },
                modelCount = context.Models.Count
            });
            await File.AppendAllTextAsync(sidecarPath, line + "\n", cancellationToken);
        }
    }
}

internal sealed class ShowcaseRawSequenceSinkProvider : IPluginExportSinkProvider
{
    public ExportSinkMetadata Metadata { get; } = new(
        SinkId: "showcase-frame-bundle",
        DisplayName: LocalizedText.From(
            "MDA Frame Bundle (.mdaframes.json)",
            zhCn: "MDA 帧序列清单 (.mdaframes.json)",
            en: "MDA Frame Bundle (.mdaframes.json)",
            ja: "MDA フレームバンドル (.mdaframes.json)"),
        FileExtension: ".mdaframes.json",
        FileTypeDescription: LocalizedText.From("MDA Frame Index", zhCn: "MDA 帧索引文件", en: "MDA Frame Index", ja: "MDA フレームインデックス"),
        SupportsAudio: false);

    public IPluginExportSink CreateSink(ExportSinkCreateContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return new ShowcaseRawSequenceSink();
    }

    private sealed class ShowcaseRawSequenceSink : IPluginExportSink
    {
        private readonly List<object> _frames = [];
        private ExportSinkBeginContext? _begin;
        private string? _tempPath;
        private bool _completed;

        public Task BeginAsync(ExportSinkBeginContext context, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(context);
            cancellationToken.ThrowIfCancellationRequested();
            _begin = context;
            _frames.Clear();
            _completed = false;
            string? dir = Path.GetDirectoryName(context.DestinationPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            _tempPath = context.DestinationPath + ".tmp";
            return Task.CompletedTask;
        }

        public Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(frame);
            cancellationToken.ThrowIfCancellationRequested();
            if (_begin is null)
                throw new InvalidOperationException("Sink has not been started.");

            uint hash = ComputeFnv1a(frame.RgbaPixels.Span);
            _frames.Add(new
            {
                frameIndex = frame.FrameIndex,
                width = frame.Width,
                height = frame.Height,
                byteCount = frame.RgbaPixels.Length,
                ptsNum = frame.PresentationTimeNumerator.ToString(CultureInfo.InvariantCulture),
                ptsDen = frame.PresentationTimeDenominator.ToString(CultureInfo.InvariantCulture),
                fnv1a = hash
            });
            return Task.CompletedTask;
        }

        public async Task CompleteAsync(CancellationToken cancellationToken = default)
        {
            if (_begin is null || _tempPath is null)
                throw new InvalidOperationException("Sink has not been started.");

            var manifest = new
            {
                width = _begin.Width,
                height = _begin.Height,
                fpsNumerator = _begin.FpsNumerator,
                fpsDenominator = _begin.FpsDenominator,
                totalFrames = _begin.TotalFrames,
                writtenFrames = _frames.Count,
                frames = _frames
            };
            await File.WriteAllTextAsync(_tempPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
            File.Move(_tempPath, _begin.DestinationPath, overwrite: true);
            _completed = true;
        }

        public Task AbortAsync(Exception? error, CancellationToken cancellationToken = default)
        {
            CleanupTemp();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            if (!_completed)
                CleanupTemp();
            return ValueTask.CompletedTask;
        }

        private void CleanupTemp()
        {
            if (!string.IsNullOrEmpty(_tempPath) && File.Exists(_tempPath))
            {
                try { File.Delete(_tempPath); }
                catch (IOException) { }
            }
        }

        private static uint ComputeFnv1a(ReadOnlySpan<byte> data)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < data.Length; i++)
            {
                hash ^= data[i];
                hash *= 16777619u;
            }
            return hash;
        }
    }
}
