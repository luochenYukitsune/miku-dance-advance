// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Brand/logo/trademark rights remain reserved under MPL-2.0 Section 2.3.

using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Mda.App.Controls;

namespace Mda.App;

/// <summary>Plays once in the existing 300 by 138 brand area. No startup operation waits on it.</summary>
internal sealed class StartupBrandMotion : Control
{
    private const double TracksEnd = .70;
    private const double ScanEnd = 1.60;
    private const double KeyRise = .12;
    private const double FormEnd = 2.60;
    private const double Signed = 3.20;
    internal const double EntranceDurationSeconds = Signed;
    private const double SweepPeriod = 3.20;
    private const double SweepStart = .40;
    private const double SweepEnd = 2.00;
    private static readonly LinearGradientBrush LightBand = new()
    {
        StartPoint = new RelativePoint(0, .40, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, .60, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.FromArgb(0, 255, 255, 255), 0),
            new GradientStop(Color.FromArgb(54, 255, 255, 255), .5),
            new GradientStop(Color.FromArgb(0, 255, 255, 255), 1)
        ]
    };
    // Centers in the original 1024px mark. BrandLogo crops the middle 46% starting at 25%.
    private static readonly double[] Centers = [286, 314, 342, 370, 398, 427, 456, 485, 514, 543, 573];
    private static readonly (int Row, double Stop)[] Keys = [(2, .24), (7, .50), (4, .76)];
    private static readonly IBrush Ice = Brush.Parse("#85D9FF");
    private static readonly IBrush Blue = Brush.Parse("#308CC4");

    private readonly EditorStartupWindow window;
    private readonly TimeProvider clock;
    private readonly LoadingDots dots;
    private readonly Border logo;
    private readonly IBrush artwork;
    private readonly StackPanel signature;
    private long started;
    private bool played;
    private double seconds;
    private double sweep;

    internal StartupBrandMotion(EditorStartupWindow owner, TimeProvider clock)
    {
        window = owner;
        this.clock = clock;
        logo = owner.FindControl<Border>("BrandLogo")!;
        artwork = logo.Background ?? throw new InvalidOperationException("Startup logo is missing.");
        signature = owner.FindControl<StackPanel>("BrandSignature")!;
        dots = owner.FindControl<LoadingDots>("StartupDots")!;
        IsHitTestVisible = false;
        RenderOptions.SetBitmapInterpolationMode(this, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
    }

    internal bool IsPlaying => ReferenceEquals(logo.Child, this);
    internal bool HasPlayed => played;
    internal double ElapsedSeconds => seconds;
    internal event Action? Started;
    internal event Action<bool>? Finished;

    private void OnScalingChanged(object? sender, EventArgs args)
    {
        if (ReferenceEquals(logo.Child, this)) InvalidateVisual();
    }

    private void ActivityChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if ((change.Property == LoadingDots.IsActiveProperty || change.Property == LoadingDots.AnimationsEnabledProperty)
            && (!dots.IsActive || !dots.AnimationsEnabled))
            Finish();
    }

    internal void Play()
    {
        // Observe delivers the current motion preference synchronously before Play.
        if (played) return;
        played = true;
        if (!dots.IsActive || !dots.AnimationsEnabled) return;
        dots.PropertyChanged += ActivityChanged;
        window.ScalingChanged += OnScalingChanged;
        started = clock.GetTimestamp();
        logo.Background = null;
        logo.Child = this;
        Started?.Invoke();
        Tick(default);
    }

    private void Tick(TimeSpan _)
    {
        if (!ReferenceEquals(logo.Child, this)) return;
        seconds = clock.GetElapsedTime(started).TotalSeconds;
        if (!window.IsVisible || !logo.IsEffectivelyVisible || !window.IsEffectivelyEnabled ||
            window.WindowState == WindowState.Minimized)
        {
            Finish();
            return;
        }
        bool entering = signature.Opacity < 1;
        signature.Opacity = Ease(FormEnd, Signed, seconds);
        double phase = (seconds - Signed) % SweepPeriod;
        double next = Ease(SweepStart, SweepEnd, phase);
        // No redraw in the quiet interval. A late frame goes directly to the current phase.
        if (entering || sweep != next)
        {
            sweep = next;
            InvalidateVisual();
        }
        window.RequestAnimationFrame(Tick);
    }

    // Do not depend on another frame. A pending callback must also be inert after handoff.
    internal void Finish()
    {
        played = true;
        if (!ReferenceEquals(logo.Child, this)) return;
        dots.PropertyChanged -= ActivityChanged;
        window.ScalingChanged -= OnScalingChanged;
        logo.Child = null;
        logo.Background = artwork;
        signature.Opacity = 1;
        Finished?.Invoke(seconds < Signed);
    }

    private static double Ease(double start, double end, double value)
    {
        double u = Math.Clamp((value - start) / (end - start), 0, 1);
        return u * u * (3 - 2 * u);
    }

    private double TrackY(int row) => Bounds.Height * (Centers[row] - 256) / (1024 * .46);

    public override void Render(DrawingContext dc)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        double form = Ease(ScanEnd, FormEnd, seconds);
        if (form < 1) DrawTimeline(dc, form);
        if (form > 0) DrawLogo(dc, form);
        if (sweep > 0 && sweep < 1) DrawSweep(dc);
    }

    private void DrawSweep(DrawingContext dc)
    {
        // Keep the mask in the full logo coordinate system, above the English subtitle.
        double w = Bounds.Width, h = Bounds.Height;
        double x = w * (-.32 + 1.38 * sweep);
        using (dc.PushClip(new Rect(0, 0, w, h * .72)))
        using (dc.PushOpacityMask(artwork, new Rect(Bounds.Size)))
        using (dc.PushOpacity(Ease(0, .18, sweep) * (1 - Ease(.82, 1, sweep))))
            dc.DrawRectangle(LightBand, null, new Rect(x, 0, w * .26, h * .72));
    }

    private void DrawTimeline(DrawingContext dc, double form)
    {
        double w = Bounds.Width, scan = (seconds - TracksEnd) / (ScanEnd - TracksEnd);
        var ink = ActualThemeVariant == ThemeVariant.Dark ? Ice : Blue;
        using (dc.PushOpacity(1 - form))
        {
            for (int j = 0; j < Centers.Length; j++)
            {
                double progress = Ease(.04 * (j % 4), TracksEnd, seconds);
                double width = w * (.09 + .91 * progress);
                double x = j % 2 == 0 ? 0 : w - width;
                dc.DrawRectangle(ink, null, new Rect(x, TrackY(j) - .7, width, 1.4));
            }
        }
        foreach (var (row, stop) in Keys)
        {
            double onset = TracksEnd + (ScanEnd - TracksEnd) * stop - KeyRise / 2;
            double radius = 3.25 * Ease(onset, onset + KeyRise, seconds) * (1 - Ease(ScanEnd, ScanEnd + .35, seconds));
            if (radius <= 0) continue;
            using (dc.PushTransform(Matrix.CreateRotation(Math.PI / 4) * Matrix.CreateTranslation(w * stop, TrackY(row))))
                dc.DrawRectangle(ink, null, new Rect(-radius, -radius, radius * 2, radius * 2));
        }
        if (scan >= 0 && scan < 1)
        {
            double x = scan * (w - 2) + 1;
            dc.DrawRectangle(ink, null, new Rect(x - .75, 2, 1.5, TrackY(Centers.Length - 1) + 2));
            dc.DrawRectangle(ink, null, new Rect(x - 3, 0, 6, 5), 1, 1);
        }
    }

    private void DrawLogo(DrawingContext dc, double form)
    {
        var bounds = new Rect(Bounds.Size);
        if (form >= 1)
        {
            dc.DrawRectangle(artwork, null, bounds);
            return;
        }
        using (dc.PushOpacity(form))
        {
            double half = 1 + 3 * form;
            for (int j = 0; j < Centers.Length; j++)
            {
                using (dc.PushClip(new Rect(0, TrackY(j) - half, bounds.Width, 2 * half)))
                    dc.DrawRectangle(artwork, null, bounds);
            }
            using (dc.PushOpacity(Ease(ScanEnd + .32, FormEnd, seconds)))
            using (dc.PushClip(new Rect(0, bounds.Height * .75, bounds.Width, bounds.Height * .25)))
                dc.DrawRectangle(artwork, null, bounds);
        }
    }
}
