// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Mda.App;

/// <summary>Task-oriented editor workspace modes for progressive disclosure.</summary>
public enum EditorWorkspaceMode
{
    Animation = 0,
    ModelEditing = 1,
    SceneAndRendering = 2
}

/// <summary>Per-workspace panel dimensions and visibility state.</summary>
public sealed record EditorWorkspacePanelLayout(
    double LeftRailWidth,
    double RightRailWidth,
    double OutlineHeight,
    bool LeftRailVisible,
    bool RightRailVisible,
    bool AnimationDockExpanded,
    bool OutlineVisible);

/// <summary>Default presets and safe bounds for each task workspace.</summary>
public static class EditorWorkspacePresets
{
    public const double MinLeftRailWidth = 168;
    public const double MaxLeftRailWidth = 640;
    public const double DefaultLeftRailWidth = 296;

    public const double MinRightRailWidth = 232;
    public const double MaxRightRailWidth = 680;
    public const double DefaultAnimationRightRailWidth = 294;
    public const double DefaultModelEditingRightRailWidth = 360;
    public const double DefaultSceneRightRailWidth = 312;

    public const double MinOutlineHeight = 96;
    public const double MaxOutlineHeight = 560;
    public const double DefaultOutlineHeight = 220;

    public const double MinViewportWidth = 280;
    public const double DefaultSplitterSize = 4;

    public static EditorWorkspacePanelLayout Animation { get; } = new(
        LeftRailWidth: DefaultLeftRailWidth,
        RightRailWidth: DefaultAnimationRightRailWidth,
        OutlineHeight: DefaultOutlineHeight,
        LeftRailVisible: true,
        RightRailVisible: true,
        AnimationDockExpanded: true,
        OutlineVisible: true);

    public static EditorWorkspacePanelLayout ModelEditing { get; } = new(
        LeftRailWidth: DefaultLeftRailWidth,
        RightRailWidth: DefaultModelEditingRightRailWidth,
        OutlineHeight: DefaultOutlineHeight,
        LeftRailVisible: false,
        RightRailVisible: true,
        AnimationDockExpanded: false,
        OutlineVisible: true);

    public static EditorWorkspacePanelLayout SceneAndRendering { get; } = new(
        LeftRailWidth: DefaultLeftRailWidth,
        RightRailWidth: DefaultSceneRightRailWidth,
        OutlineHeight: DefaultOutlineHeight,
        LeftRailVisible: true,
        RightRailVisible: true,
        AnimationDockExpanded: false,
        OutlineVisible: true);

    public static EditorWorkspaceMode NormalizeMode(EditorWorkspaceMode mode) => mode switch
    {
        EditorWorkspaceMode.Animation => EditorWorkspaceMode.Animation,
        EditorWorkspaceMode.ModelEditing => EditorWorkspaceMode.ModelEditing,
        EditorWorkspaceMode.SceneAndRendering => EditorWorkspaceMode.SceneAndRendering,
        _ => EditorWorkspaceMode.Animation
    };

    public static EditorWorkspacePanelLayout GetDefault(EditorWorkspaceMode mode) => NormalizeMode(mode) switch
    {
        EditorWorkspaceMode.ModelEditing => ModelEditing,
        EditorWorkspaceMode.SceneAndRendering => SceneAndRendering,
        _ => Animation
    };

    public static EditorWorkspacePanelLayout Normalize(EditorWorkspaceMode mode, EditorWorkspacePanelLayout? layout)
    {
        var preset = GetDefault(mode);
        if (layout is null) return preset;
        return new EditorWorkspacePanelLayout(
            LeftRailWidth: NormalizeDimension(layout.LeftRailWidth, preset.LeftRailWidth, MinLeftRailWidth, MaxLeftRailWidth),
            RightRailWidth: NormalizeDimension(layout.RightRailWidth, preset.RightRailWidth, MinRightRailWidth, MaxRightRailWidth),
            OutlineHeight: NormalizeDimension(layout.OutlineHeight, preset.OutlineHeight, MinOutlineHeight, MaxOutlineHeight),
            LeftRailVisible: layout.LeftRailVisible,
            RightRailVisible: layout.RightRailVisible,
            AnimationDockExpanded: layout.AnimationDockExpanded,
            OutlineVisible: layout.OutlineVisible);
    }

    /// <summary>Clamp effective rail widths so the center viewport never collapses below its minimum safe width.</summary>
    public static (double LeftWidth, double RightWidth) FitRailWidthsToViewport(
        double leftWidth,
        bool leftVisible,
        double rightWidth,
        bool rightVisible,
        double availableWindowWidth)
    {
        double clampedLeft = Math.Clamp(double.IsFinite(leftWidth) ? leftWidth : DefaultLeftRailWidth, MinLeftRailWidth, MaxLeftRailWidth);
        double clampedRight = Math.Clamp(double.IsFinite(rightWidth) ? rightWidth : DefaultAnimationRightRailWidth, MinRightRailWidth, MaxRightRailWidth);
        if (!double.IsFinite(availableWindowWidth) || availableWindowWidth <= 0)
            return (clampedLeft, clampedRight);

        double splitters = (leftVisible ? DefaultSplitterSize : 0) + (rightVisible ? DefaultSplitterSize : 0);
        double maxCombined = Math.Max(0, availableWindowWidth - MinViewportWidth - splitters);

        if (leftVisible && rightVisible)
        {
            if (clampedLeft + clampedRight <= maxCombined)
                return (clampedLeft, clampedRight);

            double excess = clampedLeft + clampedRight - maxCombined;
            double rightShrinkable = Math.Max(0, clampedRight - MinRightRailWidth);
            double rightReduction = Math.Min(rightShrinkable, excess);
            clampedRight -= rightReduction;
            excess -= rightReduction;

            if (excess > 0)
            {
                double leftShrinkable = Math.Max(0, clampedLeft - MinLeftRailWidth);
                clampedLeft -= Math.Min(leftShrinkable, excess);
            }
            return (clampedLeft, clampedRight);
        }

        if (leftVisible)
            clampedLeft = Math.Min(clampedLeft, Math.Max(MinLeftRailWidth, maxCombined));

        if (rightVisible)
            clampedRight = Math.Min(clampedRight, Math.Max(MinRightRailWidth, maxCombined));

        return (clampedLeft, clampedRight);
    }

    private static double NormalizeDimension(double value, double fallback, double min, double max)
    {
        if (!double.IsFinite(value) || value <= 0) return fallback;
        return Math.Clamp(value, min, max);
    }
}
