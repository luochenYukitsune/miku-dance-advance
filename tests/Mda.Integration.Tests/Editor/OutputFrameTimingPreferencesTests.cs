// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json.Nodes;
using Mda.App;
using Yukiori.Core;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class OutputFrameTimingPreferencesTests
{
    [Fact]
    public void DurationBoundaryRoundTripsAndOldSettingsKeepTheirInclusiveRange()
    {
        string path = Path.Combine(Path.GetTempPath(), "MDA-output-timing-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var preset = new ViewOutputPresetDefinition("test.duration", "Duration", new(64, 64), new(64, 64, new(60)));
            var request = preset.Export.CreateRequest(0, 300, includeEndFrame: false);
            var draft = new OutputSettingsDraft(preset, request, OutputMediaKind.PngSequence,
                Path.Combine(Path.GetTempPath(), "MDA-timing-frames"), false, Vector4.One, null);
            EditorPreferences.SaveOutputSettings(draft, path);
            var restored = EditorPreferences.LoadOutputSettings(out var diagnostic, path);
            Assert.Null(diagnostic);
            Assert.NotNull(restored);
            Assert.False(restored.Request.Plan.IncludeEndFrame);
            Assert.Equal(600, restored.Request.Plan.FrameCount);

            var legacy = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            Assert.True(legacy.Remove("includeEndFrame"));
            File.WriteAllText(path, legacy.ToJsonString());
            restored = EditorPreferences.LoadOutputSettings(out diagnostic, path);
            Assert.Null(diagnostic);
            Assert.NotNull(restored);
            Assert.True(restored.Request.Plan.IncludeEndFrame);
            Assert.Equal(601, restored.Request.Plan.FrameCount);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void LoadOutputSettingsMigratesLegacyDlssExportDraftAndPreservesEncodingParameters()
    {
        string path = Path.Combine(Path.GetTempPath(), "MDA-output-legacy-dlss-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var exportQuality = new ViewQualityOptions(
                Antialiasing: FrameAntialiasing.Off,
                SpatialSamples: 1,
                TemporalUpscaling: ViewTemporalUpscalingOptions.Off);
            var preset = new ViewOutputPresetDefinition(
                "test.legacy-dlss",
                "Legacy DLSS Export",
                new ViewRenderRequest(1280, 720, exportQuality),
                new ViewExportPreset(1920, 1080, new(60), exportQuality));
            var request = preset.Export.CreateRequest(20, 120, physicsPreRollFrames: 15, includeEndFrame: true);
            string videoPath = Path.Combine(Path.GetTempPath(), "MDA-legacy-dlss-export.mp4");
            var video = new Yukiori.ViewOutput.FFmpeg.FfmpegOutputOptions(videoPath, Yukiori.ViewOutput.FFmpeg.VideoEncoder.H264Software)
            {
                RateControl = Yukiori.ViewOutput.FFmpeg.VideoRateControl.ConstantQuality,
                Quality = 20,
                Speed = Yukiori.ViewOutput.FFmpeg.VideoSpeed.Balanced,
            };
            var draft = new OutputSettingsDraft(preset, request, OutputMediaKind.Video,
                videoPath, false, Vector4.One, video, EndFrameFollowsAnimation: false);
            EditorPreferences.SaveOutputSettings(draft, path);

            var stored = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            foreach (string key in new[] { "presetJson", "requestPresetJson" })
            {
                var embedded = JsonNode.Parse(stored[key]!.GetValue<string>())!.AsObject();
                var temporal = embedded["export"]!["quality"]!["temporalUpscaling"]!.AsObject();
                temporal["mode"] = "Dlss";
                temporal["dlssQuality"] = "Quality";
                stored[key] = embedded.ToJsonString();
            }
            byte[] legacyBytes = System.Text.Encoding.UTF8.GetBytes(stored.ToJsonString());
            File.WriteAllBytes(path, legacyBytes);

            var restored = EditorPreferences.LoadOutputSettings(out var diagnostic, path);
            Assert.Null(diagnostic);
            Assert.NotNull(restored);
            Assert.Equal(1920, restored!.Request.Plan.Width);
            Assert.Equal(1080, restored.Request.Plan.Height);
            Assert.Equal(60, restored.Request.Plan.FrameRate.Numerator);
            Assert.Equal(20u, restored.Request.Plan.StartFrame);
            Assert.Equal(120u, restored.Request.Plan.EndFrame);
            Assert.Equal(15u, restored.Request.Plan.PhysicsPreRollFrames);
            Assert.NotNull(restored.VideoOptions);
            Assert.Equal(20, restored.VideoOptions!.Quality);
            Assert.Equal(ViewTemporalUpscalingMode.Off, restored.Preset.Export.Quality!.EffectiveTemporalUpscaling.Mode);
            Assert.Equal(ViewTemporalUpscalingMode.Off, restored.Request.Quality!.EffectiveTemporalUpscaling.Mode);
            Assert.Equal(legacyBytes, File.ReadAllBytes(path));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
