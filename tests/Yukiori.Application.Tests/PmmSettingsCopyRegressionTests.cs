// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class PmmSettingsCopyRegressionTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly string directory = Path.Combine(Path.GetTempPath(), "yukiori-pmm-settings-copy-" + Guid.NewGuid().ToString("N"));

    public PmmSettingsCopyRegressionTests() => Directory.CreateDirectory(directory);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PmmSessionExporterPreservesAll42SettingsFieldsExceptOutputOverrides(bool alternateVariant)
    {
        var model = EditedMotionProjectTests.Model();
        string modelPath = Path.Combine(directory, $"actor-{alternateVariant}.pmx");
        File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));

        var sourceSettings = CreatePopulatedSettings(
            alternateVariant,
            modelSelectionCount: 1,
            cameraLookAtModelIndex: -1,
            cameraLookAtBoneIndex: -1);
        AssertAllPropertiesPopulatedDistinctly(sourceSettings, alternateVariant);

        var template = CreateSingleModelDocument(model, modelPath, sourceSettings);
        var composition = new SceneCompositionEditor();
        var actor = composition.Add("actor", modelPath, ModelRole.Character, EditedMotionProjectTests.Rest(model));
        using var session = new SceneAnimationSession(
            composition.Objects,
            [new(actor.Id, model, PmmMotionAdapter.Convert(template.Models[0], model), PhysicsEnabled: false)],
            _ => throw new InvalidOperationException("Fixture has no physics bodies."),
            cancellationToken: Token);

        float targetFps = alternateVariant ? 59.94f : 48.25f;
        bool targetBlack = !sourceSettings.BlackBackgroundEnabled;

        var exported = PmmSessionExporter.Export(session, new()
        {
            Template = template,
            TemplateModelIndices = new Dictionary<Guid, byte> { [actor.Id] = template.Models[0].Index },
            OverrideTemplateOutput = true,
            OutputWidth = 1440,
            OutputHeight = 900,
            PreferredFps = targetFps,
            BlackBackgroundEnabled = targetBlack,
        });

        Assert.NotSame(sourceSettings, exported.Settings);
        AssertAllPropertiesCopiedWithOverrides(
            sourceSettings,
            exported.Settings,
            new Dictionary<string, object?>
            {
                [nameof(PmmSettings.PreferredFps)] = targetFps,
                [nameof(PmmSettings.BlackBackgroundEnabled)] = targetBlack,
            },
            ignoreOffset: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PmmSceneMotionExporterPreservesAll42SettingsFieldsExceptCameraParentOverrides(bool alternateVariant)
    {
        var baseDoc = PmmEditedMotionExporterTests.Document();
        var sourceSettings = CreatePopulatedSettings(
            alternateVariant,
            modelSelectionCount: baseDoc.Models.Count,
            cameraLookAtModelIndex: 0,
            cameraLookAtBoneIndex: 1);
        AssertAllPropertiesPopulatedDistinctly(sourceSettings, alternateVariant);

        var source = WithSettings(baseDoc, sourceSettings);
        var motion = new VmdMotion
        {
            CameraKeyframes = [new() { Frame = 0, Interest = new(1, 2, 3), Distance = -25, ViewAngle = 35, Perspective = true, Interpolation = new byte[24] }],
        };

        var result = PmmSceneMotionExporter.ReplaceSceneMotion(source, motion, currentFrame: 5, refreshSavedPose: true, preserveCameraParents: false);

        Assert.NotSame(sourceSettings, result.Settings);
        AssertAllPropertiesCopiedWithOverrides(
            sourceSettings,
            result.Settings,
            new Dictionary<string, object?>
            {
                [nameof(PmmSettings.CameraLookAtModelIndex)] = -1,
                [nameof(PmmSettings.CameraLookAtBoneIndex)] = -1,
            },
            ignoreOffset: false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScenePmmControlStateWithCameraParentPreservesAllWireSettingsFieldsExceptCameraParentOverrides(bool alternateVariant)
    {
        var model = EditedMotionProjectTests.Model();
        string modelPath = Path.Combine(directory, $"ctrl-{alternateVariant}.pmx");
        File.WriteAllBytes(modelPath, PmxWriter.ToBytes(model));

        var sourceSettings = CreatePopulatedSettings(
            alternateVariant,
            modelSelectionCount: 1,
            cameraLookAtModelIndex: -1,
            cameraLookAtBoneIndex: -1);
        AssertAllPropertiesPopulatedDistinctly(sourceSettings, alternateVariant);

        var rawTemplate = CreateSingleModelDocument(model, modelPath, sourceSettings);
        var template = PmmReader.Read(new MemoryStream(PmmWriter.ToBytes(rawTemplate)), new() { AnsiCodePage = rawTemplate.AnsiCodePage });
        var actorId = Guid.NewGuid();
        var state = ScenePmmControlState.Create(template, [new(actorId, template.Models[0].Index, model)]);

        var pose = new PmmCameraPose(
            LookAt: new(2, 11, -3),
            Angle: new(0.1f, 0.2f, 0.3f),
            Distance: -30,
            Fov: 40,
            Perspective: true,
            ParentModelIndex: template.Models[0].Index,
            ParentBoneIndex: 0);

        var updated = state.WithCameraParent(3, pose);
        var updatedSettings = updated.ExportDocument().Settings;

        Assert.True(updatedSettings.Offset > 0);
        AssertAllPropertiesCopiedWithOverrides(
            template.Settings,
            updatedSettings,
            new Dictionary<string, object?>
            {
                [nameof(PmmSettings.CameraLookAtModelIndex)] = (int)template.Models[0].Index,
                [nameof(PmmSettings.CameraLookAtBoneIndex)] = 0,
            },
            ignoreOffset: true);
    }

    private static PmmSettings CreatePopulatedSettings(
        bool alternateVariant,
        int modelSelectionCount,
        int cameraLookAtModelIndex,
        int cameraLookAtBoneIndex)
    {
        bool flag = !alternateVariant;
        int shift = alternateVariant ? 100 : 0;
        var selections = alternateVariant
            ? Array.Empty<PmmModelSelection>()
            : Enumerable.Range(0, modelSelectionCount)
                .Select(i => new PmmModelSelection(300 + i, (byte)i, 70 + i))
                .ToArray();

        return new PmmSettings
        {
            Offset = 1001 + shift,
            HorizontalScroll = 102 + shift,
            HorizontalScrollThumb = 103 + shift,
            EditingMode = 2 + (alternateVariant ? 1 : 0),
            CameraLookMode = (byte)(3 + (alternateVariant ? 1 : 0)),
            LoopEnabled = flag,
            BeginFrameEnabled = flag,
            EndFrameEnabled = flag,
            BeginFrame = 104 + shift,
            EndFrame = 205 + shift,
            AudioEnabled = flag,
            AudioPath = new(0, alternateVariant ? "alt-audio.wav" : "main-audio.wav", []),
            VideoOffsetX = 106 + shift,
            VideoOffsetY = -107 - shift,
            VideoScale = 1.25f + shift * 0.01f,
            VideoPath = new(0, alternateVariant ? "alt-video.avi" : "main-video.avi", []),
            VideoEnabledRaw = 108 + shift,
            ImageOffsetX = 109 + shift,
            ImageOffsetY = -110 - shift,
            ImageScale = 1.75f + shift * 0.01f,
            ImagePath = new(0, alternateVariant ? "alt-image.png" : "main-image.png", []),
            ImageEnabled = flag,
            InformationShown = flag,
            GridAndAxisShown = flag,
            GroundShadowShown = flag,
            PreferredFps = 29.5f + shift * 0.1f,
            ScreenCaptureMode = 111 + shift,
            AccessoryIndexAfterModels = 112 + shift,
            GroundShadowBrightness = 0.42f + shift * 0.001f,
            TranslucentGroundShadowEnabled = flag,
            PhysicsSimulationMode = (byte)(alternateVariant ? 1 : 2),
            EdgeColorRgb = [11 + shift, 22 + shift, 33 + shift],
            BlackBackgroundEnabled = flag,
            CameraLookAtModelIndex = cameraLookAtModelIndex,
            CameraLookAtBoneIndex = cameraLookAtBoneIndex,
            UnknownMatrix = Enumerable.Range(1, 64).Select(i => (byte)(i + (alternateVariant ? 64 : 0))).ToArray(),
            FollowingLookAtRaw = (byte)(alternateVariant ? 4 : 1),
            UnknownBooleanRaw = (byte)(alternateVariant ? 5 : 2),
            PhysicsGroundEnabled = flag,
            CurrentFrameText = 113 + shift,
            SelectionTrailerFlag = alternateVariant ? (byte)0 : (byte)1,
            ModelSelections = selections,
        };
    }

    private static void AssertAllPropertiesPopulatedDistinctly(PmmSettings populated, bool alternateVariant)
    {
        var properties = typeof(PmmSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(42, properties.Length);

        var defaults = new PmmSettings();
        foreach (var prop in properties)
        {
            object? value = prop.GetValue(populated);
            object? defaultValue = prop.GetValue(defaults);
            if (prop.PropertyType == typeof(bool))
            {
                Assert.Equal(!alternateVariant, (bool)value!);
            }
            else if (prop.Name == nameof(PmmSettings.SelectionTrailerFlag))
            {
                Assert.NotNull(value);
            }
            else if (prop.Name == nameof(PmmSettings.ModelSelections) && alternateVariant)
            {
                Assert.Empty((IReadOnlyList<PmmModelSelection>)value!);
            }
            else if (prop.Name == nameof(PmmSettings.CameraLookAtModelIndex) && (int)value! == 0)
            {
                Assert.Equal(0, (int)value!);
            }
            else
            {
                Assert.NotEqual(defaultValue, value);
            }
        }
    }

    private static void AssertAllPropertiesCopiedWithOverrides(
        PmmSettings source,
        PmmSettings actual,
        IReadOnlyDictionary<string, object?> overrides,
        bool ignoreOffset)
    {
        var properties = typeof(PmmSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(42, properties.Length);

        foreach (var prop in properties)
        {
            if (ignoreOffset && prop.Name == nameof(PmmSettings.Offset))
            {
                continue;
            }

            object? expected = overrides.TryGetValue(prop.Name, out var overridden)
                ? overridden
                : prop.GetValue(source);
            object? actualValue = prop.GetValue(actual);

            switch (expected)
            {
                case PmmString expectedString:
                    var actualString = Assert.IsType<PmmString>(actualValue);
                    Assert.Equal(expectedString.Value, actualString.Value);
                    if (!ignoreOffset)
                    {
                        Assert.Equal(expectedString, actualString);
                    }
                    break;
                case IReadOnlyList<int> expectedInts:
                    Assert.Equal(expectedInts, Assert.IsAssignableFrom<IReadOnlyList<int>>(actualValue));
                    break;
                case IReadOnlyList<byte> expectedBytes:
                    Assert.Equal(expectedBytes, Assert.IsAssignableFrom<IReadOnlyList<byte>>(actualValue));
                    break;
                case IReadOnlyList<PmmModelSelection> expectedSelections:
                    var actualSelections = Assert.IsAssignableFrom<IReadOnlyList<PmmModelSelection>>(actualValue);
                    Assert.Equal(expectedSelections.Count, actualSelections.Count);
                    for (int i = 0; i < expectedSelections.Count; i++)
                    {
                        Assert.Equal(expectedSelections[i].ModelIndex, actualSelections[i].ModelIndex);
                        Assert.Equal(expectedSelections[i].SelectionIndex, actualSelections[i].SelectionIndex);
                        if (!ignoreOffset)
                        {
                            Assert.Equal(expectedSelections[i].Offset, actualSelections[i].Offset);
                        }
                    }
                    break;
                default:
                    Assert.Equal(expected, actualValue);
                    break;
            }
        }
    }

    private static PmmDocument CreateSingleModelDocument(PmxModel model, string modelPath, PmmSettings settings)
    {
        byte[] boneCurve = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(c => c).ToArray();
        byte[] cameraCurve = Enumerable.Repeat(new byte[] { 20, 107, 20, 107 }, 6).SelectMany(c => c).ToArray();
        var lightColor = new Vector3(0.6f);
        var lightDirection = new Vector3(-0.5f, -1f, -0.5f);
        var pmmModel = new PmmModel
        {
            Index = 0,
            Name = new(0, "actor", []),
            Path = new(0, modelPath, []),
            BoneNames = model.Bones.Select(b => new PmmString(0, b.Name, [])).ToArray(),
            MorphNames = model.Morphs.Select(m => new PmmString(0, m.Name, [])).ToArray(),
            Visible = true,
            SelectedMorphIndices = [-1, -1, -1, -1],
            LastFrame = 0,
            InitialBoneKeyframes = model.Bones.Select((_, i) => new PmmBoneKeyframe
            {
                ObjectIndex = i,
                RecordIndex = i,
                Rotation = Quaternion.Identity,
                Interpolation = boneCurve,
            }).ToArray(),
            InitialMorphKeyframes = model.Morphs.Select((_, i) => new PmmMorphKeyframe
            {
                ObjectIndex = i,
                RecordIndex = i,
            }).ToArray(),
            InitialModelKeyframe = new() { Visible = true },
            BoneStates = model.Bones.Select(_ => new PmmBoneState(0, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
            MorphStates = model.Morphs.Select(_ => new PmmMorphState(0, 0)).ToArray(),
        };

        return new PmmDocument
        {
            Version = 2,
            AnsiCodePage = 932,
            OutputWidth = 1280,
            OutputHeight = 720,
            TimelineWidth = 250,
            CameraFov = 30,
            PanelStates = new byte[7],
            SelectedModelIndex = 0,
            Models = [pmmModel],
            Camera = new()
            {
                InitialKeyframe = new()
                {
                    Distance = -45,
                    LookAt = new(0, 10, 0),
                    Fov = 30,
                    Perspective = true,
                    Interpolation = cameraCurve,
                    ParentModelIndex = -1,
                    ParentBoneIndex = -1,
                },
                LookAt = new(0, 10, 0),
                Position = new(0, 0, -45),
                Perspective = true,
            },
            Light = new()
            {
                InitialKeyframe = new() { Color = lightColor, Direction = lightDirection },
                Color = lightColor,
                Direction = lightDirection,
            },
            Gravity = new()
            {
                Acceleration = 9.8f,
                Direction = -Vector3.UnitY,
                InitialKeyframe = new() { Acceleration = 9.8f, Direction = -Vector3.UnitY },
            },
            SelfShadow = new()
            {
                Enabled = true,
                Distance = 0.011f,
                InitialKeyframe = new() { Mode = 1, Distance = 0.011f },
            },
            CurrentFrame = 0,
            Settings = settings,
        };
    }

    private static PmmDocument WithSettings(PmmDocument source, PmmSettings settings) => new()
    {
        Version = source.Version,
        AnsiCodePage = source.AnsiCodePage,
        HeaderBytes = source.HeaderBytes,
        OutputWidth = source.OutputWidth,
        OutputHeight = source.OutputHeight,
        TimelineWidth = source.TimelineWidth,
        CameraFov = source.CameraFov,
        PanelStates = source.PanelStates,
        SelectedModelIndex = source.SelectedModelIndex,
        Models = source.Models,
        V1ModelNames = source.V1ModelNames,
        Camera = source.Camera,
        Light = source.Light,
        SelectedAccessoryIndex = source.SelectedAccessoryIndex,
        AccessoryHorizontalScroll = source.AccessoryHorizontalScroll,
        AccessoryNames = source.AccessoryNames,
        Accessories = source.Accessories,
        CurrentFrame = source.CurrentFrame,
        Settings = settings,
        Gravity = source.Gravity,
        SelfShadow = source.SelfShadow,
        ParsedLength = source.ParsedLength,
        BytesConsumed = source.BytesConsumed,
        UnknownTail = source.UnknownTail,
        Diagnostics = source.Diagnostics,
    };

    public void Dispose()
    {
        string root = Path.GetFullPath(directory);
        string temp = Path.GetFullPath(Path.GetTempPath());
        if (!root.StartsWith(temp, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Invalid fixture directory.");
        }
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
