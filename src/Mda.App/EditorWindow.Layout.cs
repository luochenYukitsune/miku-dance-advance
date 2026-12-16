// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Mda.App.Controls;

namespace Mda.App;

public partial class EditorWindow
{
    private const double DefaultLeftRailWidth = 296;
    private const double DefaultRightRailWidth = 294;
    private const double DefaultSplitterSize = 4;
    private bool _isLeftRailVisible = true;
    private bool _isRightRailVisible = true;
    private double _savedLeftRailWidth = DefaultLeftRailWidth;
    private double _savedRightRailWidth = DefaultRightRailWidth;
    private double _outlineHeight = 220;

    private void ApplyTheme(EditorShellViewModel shell)
    {
        RequestedThemeVariant = shell.SelectedThemeIndex == 1 ? ThemeVariant.Light : ThemeVariant.Dark;
        RefreshActivityPresentation();
    }

    private void ToggleTheme(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (_shell is not null) _shell.SelectedThemeIndex = 1 - _shell.SelectedThemeIndex;
    }

    private void ToggleLeftRail(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        => SetAnimationDockVisible(!animationDockExpanded);

    private void ToggleRightRail(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        => SetRightRailVisible(!_isRightRailVisible);

    private void ToggleTimeline(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        => SetLeftRailVisible(!_isLeftRailVisible);

    private void ResetPanelLayout(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        _savedLeftRailWidth = DefaultLeftRailWidth;
        _savedRightRailWidth = DefaultRightRailWidth;
        _outlineHeight = 220;
        SetLeftRailVisible(true);
        SetRightRailVisible(true);
        SetAnimationDockVisible(true);
        SetOutlineVisible(true);
        _nonLightingOutlineFilter = 0;
        OutlineFilter.SelectedIndex = _shell?.IsLightingPage == true ? 2 : 0;
        GetColumn("UpperStageColumnsGrid", 0).Width = new GridLength(DefaultLeftRailWidth);
        GetColumn("WorkspaceColumnsGrid", 2).Width = new GridLength(DefaultRightRailWidth);
    }

    private ColumnDefinition GetColumn(string gridName, int index)
        => this.FindControl<Grid>(gridName)!.ColumnDefinitions[index];

    private void SetLeftRailVisible(bool visible)
    {
        var panel = this.FindControl<Border>("LeftRailPanel")!;
        var line = this.FindControl<Border>("LeftSplitterLine")!;
        var splitter = this.FindControl<GridSplitter>("LeftRailSplitter")!;
        var column = GetColumn("UpperStageColumnsGrid", 0);
        var splitterColumn = GetColumn("UpperStageColumnsGrid", 1);
        if (!visible && _isLeftRailVisible)
        {
            double width = column.Width.IsAbsolute && column.Width.Value > 0 ? column.Width.Value : panel.Bounds.Width;
            if (width > 0) _savedLeftRailWidth = width;
        }
        column.MinWidth = visible ? 168 : 0;
        _isLeftRailVisible = visible;
        panel.IsVisible = visible;
        line.IsVisible = visible;
        splitter.IsVisible = visible;
        column.Width = visible ? new GridLength(_savedLeftRailWidth > 0 ? _savedLeftRailWidth : DefaultLeftRailWidth) : new GridLength(0);
        splitterColumn.Width = visible ? new GridLength(DefaultSplitterSize) : new GridLength(0);
        if (this.FindControl<MenuItem>("ShowTimelineMenuItem") is { } menuItem)
            menuItem.IsChecked = visible;
    }

    private void SetRightRailVisible(bool visible)
    {
        var panel = this.FindControl<Border>("RightRailPanel")!;
        var line = this.FindControl<Border>("RightSplitterLine")!;
        var splitter = this.FindControl<GridSplitter>("RightRailSplitter")!;
        var column = GetColumn("WorkspaceColumnsGrid", 2);
        var splitterColumn = GetColumn("WorkspaceColumnsGrid", 1);
        if (!visible && _isRightRailVisible)
        {
            double width = column.Width.IsAbsolute && column.Width.Value > 0 ? column.Width.Value : panel.Bounds.Width;
            if (width > 0) _savedRightRailWidth = width;
        }
        column.MinWidth = visible ? 232 : 0;
        _isRightRailVisible = visible;
        panel.IsVisible = visible;
        line.IsVisible = visible;
        splitter.IsVisible = visible;
        column.Width = visible ? new GridLength(_savedRightRailWidth > 0 ? _savedRightRailWidth : DefaultRightRailWidth) : new GridLength(0);
        splitterColumn.Width = visible ? new GridLength(DefaultSplitterSize) : new GridLength(0);
        if (this.FindControl<MenuItem>("ShowRightRailMenuItem") is { } menuItem)
            menuItem.IsChecked = visible;
    }

    private void ZoomTimelineOut(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        => StepTimelineZoom(1.0 / 1.25);

    private void ZoomTimelineIn(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
        => StepTimelineZoom(1.25);

    private void StepTimelineZoom(double factor)
    {
        if (_shell is not { } shell) return;
        double currentZoom = Math.Clamp(shell.PixelsPerFrame, EditorTimeline.MinimumPixelsPerFrame, EditorTimeline.MaximumPixelsPerFrame);
        double nextZoom = Math.Clamp(currentZoom * factor, EditorTimeline.MinimumPixelsPerFrame, EditorTimeline.MaximumPixelsPerFrame);
        if (nextZoom == currentZoom) return;
        var timeline = this.FindControl<EditorTimeline>(shell.IsSceneInspector ? "SceneFrameTimeline" : "FrameTimeline");
        if (timeline is not null && timeline.Bounds.Width > timeline.TrackHeaderWidth + 16)
        {
            double rulerWidth = timeline.Bounds.Width - timeline.TrackHeaderWidth;
            double playheadX = (shell.CurrentFrame - shell.FirstVisibleFrame) * currentZoom;
            double anchorX = playheadX >= 0 && playheadX <= rulerWidth ? playheadX : rulerWidth * 0.5;
            shell.FirstVisibleFrame = Math.Max(0, shell.FirstVisibleFrame + anchorX / currentZoom - anchorX / nextZoom);
        }
        shell.PixelsPerFrame = nextZoom;
    }

    private void ZoomTimelineFit(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (_shell is not { } shell) return;
        var timeline = this.FindControl<EditorTimeline>(shell.IsSceneInspector ? "SceneFrameTimeline" : "FrameTimeline");
        double rulerWidth = timeline is not null ? timeline.Bounds.Width - timeline.TrackHeaderWidth : 0;
        uint duration = shell.Workspace.Session?.DurationFrames ?? 0;
        if (rulerWidth <= 16 || duration == 0)
        {
            shell.FirstVisibleFrame = 0;
            shell.PixelsPerFrame = EditorTimeline.DefaultPixelsPerFrame;
            return;
        }
        double targetWidth = Math.Max(32, rulerWidth - 16);
        shell.FirstVisibleFrame = 0;
        shell.PixelsPerFrame = Math.Clamp(targetWidth / duration, EditorTimeline.MinimumPixelsPerFrame, EditorTimeline.MaximumPixelsPerFrame);
    }
}