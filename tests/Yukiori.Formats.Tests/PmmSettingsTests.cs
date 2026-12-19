// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Xunit;

namespace Yukiori.Formats.Tests;

public sealed class PmmSettingsTests
{
    private static readonly string[] ExpectedPropertyNames =
    [
        nameof(PmmSettings.Offset),
        nameof(PmmSettings.HorizontalScroll),
        nameof(PmmSettings.HorizontalScrollThumb),
        nameof(PmmSettings.EditingMode),
        nameof(PmmSettings.CameraLookMode),
        nameof(PmmSettings.LoopEnabled),
        nameof(PmmSettings.BeginFrameEnabled),
        nameof(PmmSettings.EndFrameEnabled),
        nameof(PmmSettings.BeginFrame),
        nameof(PmmSettings.EndFrame),
        nameof(PmmSettings.AudioEnabled),
        nameof(PmmSettings.AudioPath),
        nameof(PmmSettings.VideoOffsetX),
        nameof(PmmSettings.VideoOffsetY),
        nameof(PmmSettings.VideoScale),
        nameof(PmmSettings.VideoPath),
        nameof(PmmSettings.VideoEnabledRaw),
        nameof(PmmSettings.ImageOffsetX),
        nameof(PmmSettings.ImageOffsetY),
        nameof(PmmSettings.ImageScale),
        nameof(PmmSettings.ImagePath),
        nameof(PmmSettings.ImageEnabled),
        nameof(PmmSettings.InformationShown),
        nameof(PmmSettings.GridAndAxisShown),
        nameof(PmmSettings.GroundShadowShown),
        nameof(PmmSettings.PreferredFps),
        nameof(PmmSettings.ScreenCaptureMode),
        nameof(PmmSettings.AccessoryIndexAfterModels),
        nameof(PmmSettings.GroundShadowBrightness),
        nameof(PmmSettings.TranslucentGroundShadowEnabled),
        nameof(PmmSettings.PhysicsSimulationMode),
        nameof(PmmSettings.EdgeColorRgb),
        nameof(PmmSettings.BlackBackgroundEnabled),
        nameof(PmmSettings.CameraLookAtModelIndex),
        nameof(PmmSettings.CameraLookAtBoneIndex),
        nameof(PmmSettings.UnknownMatrix),
        nameof(PmmSettings.FollowingLookAtRaw),
        nameof(PmmSettings.UnknownBooleanRaw),
        nameof(PmmSettings.PhysicsGroundEnabled),
        nameof(PmmSettings.CurrentFrameText),
        nameof(PmmSettings.SelectionTrailerFlag),
        nameof(PmmSettings.ModelSelections),
    ];

    [Fact]
    public void ReflectionGuardLocksAll42PmmSettingsProperties()
    {
        var actualNames = typeof(PmmSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        var expectedNames = ExpectedPropertyNames
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(42, actualNames.Length);
        Assert.Equal(expectedNames, actualNames);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithPreservesAll42DistinctNonDefaultFieldsWithoutMutatingSource(bool alternateVariant)
    {
        var source = CreateDistinctNonDefaultSettings(alternateVariant);
        var beforeSnapshot = CaptureProperties(source);
        AssertDistinctNonDefaultValues(source, alternateVariant);

        var plainCopy = source.With();
        Assert.NotSame(source, plainCopy);
        AssertPropertiesMatch(beforeSnapshot, plainCopy, new Dictionary<string, object?>());

        var outputCopy = source.WithOutputSettings(preferredFps: 120.5f, blackBackgroundEnabled: !source.BlackBackgroundEnabled);
        Assert.NotSame(source, outputCopy);
        AssertPropertiesMatch(beforeSnapshot, outputCopy, new Dictionary<string, object?>
        {
            [nameof(PmmSettings.PreferredFps)] = 120.5f,
            [nameof(PmmSettings.BlackBackgroundEnabled)] = !source.BlackBackgroundEnabled,
        });

        var fpsOnlyCopy = source.WithOutputSettings(preferredFps: 45.25f);
        AssertPropertiesMatch(beforeSnapshot, fpsOnlyCopy, new Dictionary<string, object?>
        {
            [nameof(PmmSettings.PreferredFps)] = 45.25f,
        });

        var backgroundOnlyCopy = source.WithOutputSettings(blackBackgroundEnabled: !source.BlackBackgroundEnabled);
        AssertPropertiesMatch(beforeSnapshot, backgroundOnlyCopy, new Dictionary<string, object?>
        {
            [nameof(PmmSettings.BlackBackgroundEnabled)] = !source.BlackBackgroundEnabled,
        });

        var cameraParentCopy = source.WithCameraParent(modelIndex: 7, boneIndex: 13);
        Assert.NotSame(source, cameraParentCopy);
        AssertPropertiesMatch(beforeSnapshot, cameraParentCopy, new Dictionary<string, object?>
        {
            [nameof(PmmSettings.CameraLookAtModelIndex)] = 7,
            [nameof(PmmSettings.CameraLookAtBoneIndex)] = 13,
        });

        var combinedCopy = source.With(
            preferredFps: 75.5f,
            blackBackgroundEnabled: !source.BlackBackgroundEnabled,
            cameraLookAtModelIndex: -1,
            cameraLookAtBoneIndex: -1);
        AssertPropertiesMatch(beforeSnapshot, combinedCopy, new Dictionary<string, object?>
        {
            [nameof(PmmSettings.PreferredFps)] = 75.5f,
            [nameof(PmmSettings.BlackBackgroundEnabled)] = !source.BlackBackgroundEnabled,
            [nameof(PmmSettings.CameraLookAtModelIndex)] = -1,
            [nameof(PmmSettings.CameraLookAtBoneIndex)] = -1,
        });

        // Source instance remains completely unchanged across all copy operations.
        AssertPropertiesMatch(beforeSnapshot, source, new Dictionary<string, object?>());
    }

    [Fact]
    public void WithRoundTripsAllSerializedFieldsThroughPmmWriterAndPmmReader()
    {
        var original = PmmReader.Read(PmmReaderTests.Fixture());
        var populated = CreateDistinctNonDefaultSettings(
            alternateVariant: false,
            modelSelectionCount: original.Models.Count);
        var updated = populated
            .WithOutputSettings(preferredFps: 60.5f, blackBackgroundEnabled: false)
            .WithCameraParent(modelIndex: 0, boneIndex: 2);

        var doc = new PmmDocument
        {
            Version = original.Version,
            AnsiCodePage = original.AnsiCodePage,
            HeaderBytes = original.HeaderBytes,
            OutputWidth = original.OutputWidth,
            OutputHeight = original.OutputHeight,
            TimelineWidth = original.TimelineWidth,
            CameraFov = original.CameraFov,
            PanelStates = original.PanelStates,
            SelectedModelIndex = original.SelectedModelIndex,
            Models = original.Models,
            V1ModelNames = original.V1ModelNames,
            Camera = original.Camera,
            Light = original.Light,
            SelectedAccessoryIndex = original.SelectedAccessoryIndex,
            AccessoryHorizontalScroll = original.AccessoryHorizontalScroll,
            AccessoryNames = original.AccessoryNames,
            Accessories = original.Accessories,
            CurrentFrame = original.CurrentFrame,
            Settings = updated,
            Gravity = original.Gravity,
            SelfShadow = original.SelfShadow,
            UnknownTail = original.UnknownTail,
        };

        byte[] bytes = PmmWriter.ToBytes(doc);
        var reread = PmmReader.Read(new MemoryStream(bytes), new() { AnsiCodePage = doc.AnsiCodePage });

        Assert.True(reread.Settings.Offset > 0);
        foreach (var prop in typeof(PmmSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (prop.Name == nameof(PmmSettings.Offset))
            {
                continue;
            }

            object? expected = prop.GetValue(updated);
            object? actual = prop.GetValue(reread.Settings);
            switch (expected)
            {
                case PmmString expectedString:
                    Assert.Equal(expectedString.Value, Assert.IsType<PmmString>(actual).Value);
                    break;
                case IReadOnlyList<int> expectedInts:
                    Assert.Equal(expectedInts, Assert.IsAssignableFrom<IReadOnlyList<int>>(actual));
                    break;
                case IReadOnlyList<byte> expectedBytes:
                    Assert.Equal(expectedBytes, Assert.IsAssignableFrom<IReadOnlyList<byte>>(actual));
                    break;
                case IReadOnlyList<PmmModelSelection> expectedSelections:
                    var actualSelections = Assert.IsAssignableFrom<IReadOnlyList<PmmModelSelection>>(actual);
                    Assert.Equal(expectedSelections.Count, actualSelections.Count);
                    for (int i = 0; i < expectedSelections.Count; i++)
                    {
                        Assert.Equal(expectedSelections[i].ModelIndex, actualSelections[i].ModelIndex);
                        Assert.Equal(expectedSelections[i].SelectionIndex, actualSelections[i].SelectionIndex);
                    }
                    break;
                default:
                    Assert.Equal(expected, actual);
                    break;
            }
        }
    }

    private static PmmSettings CreateDistinctNonDefaultSettings(bool alternateVariant, int modelSelectionCount = 2)
    {
        bool flag = !alternateVariant;
        int shift = alternateVariant ? 500 : 0;
        var selections = alternateVariant
            ? Array.Empty<PmmModelSelection>()
            : Enumerable.Range(0, modelSelectionCount)
                .Select(i => new PmmModelSelection(700 + i, (byte)(i + 1), 90 + i))
                .ToArray();

        return new PmmSettings
        {
            Offset = 101 + shift,
            HorizontalScroll = 102 + shift,
            HorizontalScrollThumb = 103 + shift,
            EditingMode = 104 + shift,
            CameraLookMode = (byte)(alternateVariant ? 14 : 4),
            LoopEnabled = flag,
            BeginFrameEnabled = flag,
            EndFrameEnabled = flag,
            BeginFrame = 105 + shift,
            EndFrame = 106 + shift,
            AudioEnabled = flag,
            AudioPath = new(11 + shift, alternateVariant ? "alt-audio.wav" : "audio-a.wav", []),
            VideoOffsetX = 107 + shift,
            VideoOffsetY = -108 - shift,
            VideoScale = 1.125f + shift * 0.01f,
            VideoPath = new(12 + shift, alternateVariant ? "alt-video.avi" : "video-b.avi", []),
            VideoEnabledRaw = 109 + shift,
            ImageOffsetX = 110 + shift,
            ImageOffsetY = -111 - shift,
            ImageScale = 2.375f + shift * 0.01f,
            ImagePath = new(13 + shift, alternateVariant ? "alt-image.png" : "image-c.png", []),
            ImageEnabled = flag,
            InformationShown = flag,
            GridAndAxisShown = flag,
            GroundShadowShown = flag,
            PreferredFps = 33.75f + shift * 0.1f,
            ScreenCaptureMode = 112 + shift,
            AccessoryIndexAfterModels = 113 + shift,
            GroundShadowBrightness = 0.625f + shift * 0.0005f,
            TranslucentGroundShadowEnabled = flag,
            PhysicsSimulationMode = (byte)(alternateVariant ? 15 : 2),
            EdgeColorRgb = [11 + shift, 22 + shift, 33 + shift],
            BlackBackgroundEnabled = flag,
            CameraLookAtModelIndex = 114 + shift,
            CameraLookAtBoneIndex = 115 + shift,
            UnknownMatrix = Enumerable.Range(1, 64).Select(i => (byte)(i + (alternateVariant ? 80 : 0))).ToArray(),
            FollowingLookAtRaw = (byte)(alternateVariant ? 16 : 6),
            UnknownBooleanRaw = (byte)(alternateVariant ? 17 : 7),
            PhysicsGroundEnabled = flag,
            CurrentFrameText = 116 + shift,
            SelectionTrailerFlag = alternateVariant ? null : (byte)1,
            ModelSelections = selections,
        };
    }

    private static Dictionary<string, object?> CaptureProperties(PmmSettings settings) =>
        typeof(PmmSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .ToDictionary(p => p.Name, p => p.GetValue(settings), StringComparer.Ordinal);

    private static void AssertDistinctNonDefaultValues(PmmSettings settings, bool alternateVariant)
    {
        var defaults = new PmmSettings();
        var numericTokens = new HashSet<string>(StringComparer.Ordinal);
        var stringTokens = new HashSet<string>(StringComparer.Ordinal);

        foreach (var prop in typeof(PmmSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            object? value = prop.GetValue(settings);
            object? defaultValue = prop.GetValue(defaults);

            if (prop.PropertyType == typeof(bool))
            {
                Assert.Equal(!alternateVariant, (bool)value!);
            }
            else if (prop.Name == nameof(PmmSettings.SelectionTrailerFlag))
            {
                if (alternateVariant)
                {
                    Assert.Null(value);
                }
                else
                {
                    Assert.Equal((byte)1, value);
                }
            }
            else if (prop.Name == nameof(PmmSettings.ModelSelections))
            {
                var list = Assert.IsAssignableFrom<IReadOnlyList<PmmModelSelection>>(value);
                if (alternateVariant)
                {
                    Assert.Empty(list);
                }
                else
                {
                    Assert.NotEmpty(list);
                }
            }
            else
            {
                Assert.NotEqual(defaultValue, value);
                if (value is PmmString pmmString)
                {
                    Assert.True(stringTokens.Add(pmmString.Value), $"Duplicate string test value on {prop.Name}");
                }
                else if (value is long or int or byte or float)
                {
                    string token = $"{prop.PropertyType.Name}:{value}";
                    Assert.True(numericTokens.Add(token), $"Duplicate numeric test value on {prop.Name}: {token}");
                }
            }
        }
    }

    private static void AssertPropertiesMatch(
        IReadOnlyDictionary<string, object?> sourceSnapshot,
        PmmSettings actual,
        IReadOnlyDictionary<string, object?> overrides)
    {
        var properties = typeof(PmmSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(42, properties.Length);

        foreach (var prop in properties)
        {
            object? expected = overrides.TryGetValue(prop.Name, out var overridden)
                ? overridden
                : sourceSnapshot[prop.Name];
            object? actualValue = prop.GetValue(actual);

            Assert.Equal(expected, actualValue);
        }
    }
}
