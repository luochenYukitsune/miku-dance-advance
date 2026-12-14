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
    private const double SettleSeconds = 1.80;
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
        dots.PropertyChanged += (_, change) =>
        {
            if (change.Property == LoadingDots.AnimationsEnabledProperty && !dots.AnimationsEnabled)
                Finish();
        };
    }

    internal void Play()
    {
        // Observe delivers the current motion preference synchronously before Play.
        if (played) return;
        played = true;
        if (!dots.IsActive || !dots.AnimationsEnabled) return;
        started = clock.GetTimestamp();
        logo.Background = null;
        logo.Child = this;
        Tick(default);
    }

    private void Tick(TimeSpan _)
    {
        if (!ReferenceEquals(logo.Child, this)) return;
        seconds = clock.GetElapsedTime(started).TotalSeconds;
        if (seconds >= SettleSeconds || !logo.IsEffectivelyVisible || !window.IsEffectivelyEnabled ||
            window.WindowState == WindowState.Minimized)
        {
            Finish();
            return;
        }
        signature.Opacity = Ease(1.38, 1.75, seconds);
        InvalidateVisual();
        window.RequestAnimationFrame(Tick);
    }

    // Do not depend on another frame. A pending callback must also be inert after handoff.
    internal void Finish()
    {
        played = true;
        if (!ReferenceEquals(logo.Child, this)) return;
        logo.Child = null;
        logo.Background = artwork;
        signature.Opacity = 1;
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
        double form = Ease(.90, 1.38, seconds);
        if (form < 1) DrawTimeline(dc, form);
        if (form > 0) DrawLogo(dc, form);
    }

    private void DrawTimeline(DrawingContext dc, double form)
    {
        double w = Bounds.Width, scan = (seconds - .42) / .48;
        var ink = ActualThemeVariant == ThemeVariant.Dark ? Ice : Blue;
        using (dc.PushOpacity(1 - form))
        {
            for (int j = 0; j < Centers.Length; j++)
            {
                double progress = Ease(.025 * (j % 4), .42, seconds);
                double width = w * (.09 + .91 * progress);
                double x = j % 2 == 0 ? 0 : w - width;
                dc.DrawRectangle(ink, null, new Rect(x, TrackY(j) - .7, width, 1.4));
            }
        }
        foreach (var (row, stop) in Keys)
        {
            double radius = 3.25 * Ease(stop - .025, stop + .05, scan) * (1 - Ease(.90, 1.07, seconds));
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
            using (dc.PushOpacity(Ease(1.06, 1.38, seconds)))
            using (dc.PushClip(new Rect(0, bounds.Height * .75, bounds.Width, bounds.Height * .25)))
                dc.DrawRectangle(artwork, null, bounds);
        }
    }
}
