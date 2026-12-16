// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Mda.App;
using Mda.App.Controls;
using Xunit;

namespace Mda.Integration.Tests;

internal sealed class StartupFrameClock : TimeProvider
{
    internal int Milliseconds { get; set; }
    public override long TimestampFrequency => 1000;
    internal int Reads { get; private set; }
    public override long GetTimestamp()
    {
        Reads++;
        return Milliseconds;
    }
}

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorStartupBrandTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimelineSettlesOnceWhileRealWorkCanContinue(bool light) => await session.Dispatch(() =>
    {
        var clock = new StartupFrameClock();
        var window = new EditorStartupWindow(clock) { RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        var logo = window.FindControl<Border>("BrandLogo")!;
        var signature = window.FindControl<StackPanel>("BrandSignature")!;
        var original = Assert.IsType<ImageBrush>(logo.Background);
        window.Show();
        try
        {
            Assert.NotNull(logo.Child);
            Assert.Null(logo.Background);
            Assert.Equal(0, signature.Opacity);
            var text = Assert.IsType<TextBlock>(signature.Children[0]);
            var mark = Assert.IsType<YukioriHorizontal>(signature.Children[1]);
            Assert.Equal("Powered by", text.Text);
            Assert.Equal(12, text.FontSize);
            Assert.Equal(6, signature.Spacing);
            Assert.Equal("Yukiori", AutomationProperties.GetName(mark));
            Assert.Equal(2, signature.Children.Count);
            clock.Milliseconds = 1506;
            window.ResetUpdateSurface(); // A check with no update must not interrupt the entrance.
            AssertTimeline(window, logo);
            Assert.Equal(66, mark.Bounds.Width);
            var center = signature.TranslatePoint(new Point(signature.Bounds.Width / 2, signature.Bounds.Height / 2), window);
            Assert.Equal(new Point(220, 215), center!.Value);
            clock.Milliseconds = 2600;
            using var formed = HeadlessTestHost.CaptureLayoutFrame(window);
            Assert.Equal(0, signature.Opacity);
            clock.Milliseconds = 2900;
            using var fading = HeadlessTestHost.CaptureLayoutFrame(window);
            Assert.Equal(.5, signature.Opacity, 10);

            int[] BrandAt(int ms)
            {
                clock.Milliseconds = ms;
                using var frame = HeadlessTestHost.CaptureLayoutFrame(window);
                Assert.Equal(1, signature.Opacity);
                using var pixels = frame.Lock();
                Assert.Equal(440, pixels.Size.Width);
                Assert.Equal(284, pixels.Size.Height);
                // Sample the whole central surface, excluding title and independently moving busy dots.
                return ReadRows(pixels, 32, 222);
            }

            var settled = BrandAt(3200);
            // The crop starts at (0, 32) on the window border. Check an interior blank
            // against a known gap between the stripes before inspecting the sweep.
            static int Index(int x, int y) => (y - 32) * 440 + x;
            int background = settled[Index(30, 50)];
            int gap = Index(228, 92);
            Assert.NotEqual(settled[0], background);
            Assert.Equal(background, settled[gap]);

            IEnumerable<int> LitGaps(int[] frame)
            {
                for (int i = 0; i < settled.Length; i++)
                {
                    if (settled[i] == frame[i]) continue;
                    Assert.InRange(i / 440 + 32, 63, 162);
                    Assert.InRange(i % 440, 70, 369);
                    if (settled[i] == background) yield return i;
                }
            }

            var sweep = BrandAt(4400);
            Assert.NotEqual(settled, sweep);
            Assert.Empty(LitGaps(sweep));
            var leak = (int[])sweep.Clone();
            leak[gap] = -1; // One opaque white pixel must be detected in either theme.
            Assert.Equal(gap, Assert.Single(LitGaps(leak)));
            Assert.Equal(settled, BrandAt(5900));
            Assert.Equal(sweep, BrandAt(7600));
            Assert.True(window.FindControl<LoadingDots>("StartupDots")!.IsActive);
            window.StopAnimation();
            AssertStatic(window);
            Assert.Same(original, logo.Background);
            Assert.Equal(settled, BrandAt(8400));
        }
        finally { window.Close(); }
    }, Token);

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public async Task SweepPreservesTransparentLogoPixels(double scale) => await session.Dispatch(() =>
    {
        var clock = new StartupFrameClock();
        var window = new EditorStartupWindow(clock);
        var logo = window.FindControl<Border>("BrandLogo")!;
        window.Show();
        try
        {
            // Render the logo alone at a device-pixel origin, without window background
            // blending or the fractional offset introduced by scaling a 1x window.
            int[] LogoPixels()
            {
                using var frame = HeadlessTestHost.CaptureLayoutFrame(window);
                var size = PixelSize.FromSize(logo.Bounds.Size, scale);
                using var target = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
                target.Render(logo);
                using var stream = new MemoryStream();
                target.Save(stream);
                stream.Position = 0;
                using var bitmap = WriteableBitmap.Decode(stream);
                using var pixels = bitmap.Lock();
                Assert.Equal(size, pixels.Size);
                return ReadRows(pixels, 0, size.Height);
            }

            clock.Milliseconds = 3200;
            var still = LogoPixels();
            Assert.Contains(0, still);
            foreach (int ms in new[] { 4200, 4400, 4600 })
            {
                clock.Milliseconds = ms;
                var lit = LogoPixels();
                Assert.NotEqual(still, lit);
                for (int i = 0; i < still.Length; i++)
                    if (still[i] != lit[i]) Assert.NotEqual(0, still[i]);
            }
            window.StopAnimation();
            Assert.Equal(still, LogoPixels());
        }
        finally { window.Close(); }
    }, Token);

    private static int[] ReadRows(ILockedFramebuffer pixels, int top, int height)
    {
        Assert.Equal(32, pixels.Format.BitsPerPixel);
        int width = pixels.Size.Width;
        var result = new int[width * height];
        for (int y = 0; y < height; y++)
            Marshal.Copy(pixels.Address + (top + y) * pixels.RowBytes, result, y * width, width);
        return result;
    }

    public static TheoryData<string, int> HandOffs
    {
        get
        {
            var cases = new TheoryData<string, int>();
            foreach (int ms in new[] { 0, 350, 1150, 2100, 2900, 3200, 4400, 7600 })
                foreach (string route in new[] { "ready", "selection", "update", "failure", "escape", "reduced",
                    "disabled", "hidden", "minimized", "closed", "inactive" })
                    cases.Add(route, ms);
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(HandOffs))]
    [InlineData("selection", 680)]
    [InlineData("update", 1140)]
    [InlineData("failure", 1565)]
    [InlineData("escape", 680)]
    [InlineData("reduced", 1140)]
    [InlineData("disabled", 680)]
    public async Task HandoffDoesNotRequireAnotherFrameOrReplay(string route, int milliseconds) =>
        await session.Dispatch(async () =>
        {
            var clock = new StartupFrameClock();
            var window = new EditorStartupWindow(clock);
            var dots = window.FindControl<LoadingDots>("StartupDots")!;
            window.Show();
            try
            {
                clock.Milliseconds = milliseconds;
                if (milliseconds > 0)
                {
                    using var frame = HeadlessTestHost.CaptureLayoutFrame(window);
                }
                Assert.NotNull(window.FindControl<Border>("BrandLogo")!.Child);
                Task<EditorStartupUpdateDecision>? review = null;
                int reads = clock.Reads;
                var start = Stopwatch.GetTimestamp();
                switch (route)
                {
                    case "update": review = window.ReviewUpdateAsync(new("0.1.9", "Release"), false, Token); break;
                    case "failure": window.ShowFailure(new InvalidOperationException("startup")); break;
                    case "escape":
                        // Headless input pumps frames before delivery. Measure from the routed key
                        // reaching the window, before the startup handler receives it.
                        bool delivered = false;
                        window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
                        {
                            Assert.Equal(Key.Escape, e.Key);
                            Assert.False(delivered);
                            delivered = true;
                            reads = clock.Reads;
                            start = Stopwatch.GetTimestamp();
                        }, RoutingStrategies.Tunnel);
                        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                        Assert.True(delivered);
                        break;
                    case "reduced": dots.AnimationsEnabled = false; break;
                    case "disabled": window.IsEnabled = false; break;
                    case "hidden": window.Hide(); break;
                    case "minimized": window.WindowState = WindowState.Minimized; break;
                    case "closed": window.Close(); break;
                    case "inactive": dots.IsActive = false; break;
                    case "selection":
                    case "ready": window.StopAnimation(); break;
                    default: throw new ArgumentOutOfRangeException(nameof(route));
                }
                var elapsed = Stopwatch.GetElapsedTime(start);
                AssertStatic(window);
                Assert.Equal(reads, clock.Reads);
                TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
                    $"handoff {route} at {milliseconds} ms, synchronous {elapsed.TotalMilliseconds:F4} ms"));

                if (review is not null)
                {
                    Assert.False(window.FindControl<StackPanel>("BrandContent")!.IsVisible);
                    var button = window.FindControl<Button>("StartupUpdateContinue")!;
                    Assert.True(button.IsEffectivelyEnabled);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(EditorStartupUpdateDecision.Continue, await review.WaitAsync(Token));
                    window.ResetUpdateSurface();
                }
                else if (route == "selection")
                {
                    Assert.False(dots.IsActive);
                    var selection = new EditorRenderEngineSelectionWindow([
                        new("modern", "Mda.Text.RenderEngineSelection.ModernName", "Mda.Text.RenderEngineSelection.ModernPurpose", true)]);
                    var decision = selection.ShowDialog<string?>(window);
                    var confirm = selection.FindControl<Button>("ConfirmRenderEngineButton")!;
                    Assert.True(confirm.IsEffectivelyEnabled);
                    confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("modern", await decision.WaitAsync(Token));
                    window.ResetUpdateSurface();
                }
                else if (route == "failure")
                {
                    Assert.False(window.FindControl<StackPanel>("BrandContent")!.IsVisible);
                    Assert.True(window.FindControl<Button>("FailureClose")!.IsEffectivelyVisible);
                    Assert.False(dots.IsActive);
                }
                else if (route is "closed" or "escape")
                {
                    Assert.False(window.IsVisible);
                    Assert.False(dots.IsActive);
                }
                else if (route is "ready" or "inactive") Assert.False(dots.IsActive);
                else
                {
                    Assert.True(dots.IsActive);
                    if (route == "reduced") dots.AnimationsEnabled = true;
                    if (route == "disabled") window.IsEnabled = true;
                    if (route == "minimized") window.WindowState = WindowState.Normal;
                    if (route == "hidden") window.Show();
                }
                AssertStatic(window);
                clock.Milliseconds = 10800;
                if (window.IsVisible)
                {
                    using var queued = HeadlessTestHost.CaptureLayoutFrame(window);
                    AssertStatic(window);
                }
                Assert.Equal(reads, clock.Reads);
                return true;
            }
            finally { if (window.IsVisible) window.Close(); }
        }, Token);

    [Fact]
    public async Task ReducedMotionStartsStaticAndRemainsStaticAcrossThemeChanges() => await session.Dispatch(() =>
    {
        var window = new EditorStartupWindow { RequestedThemeVariant = ThemeVariant.Dark };
        var dots = window.FindControl<LoadingDots>("StartupDots")!;
        dots.AnimationsEnabled = false;
        window.Show();
        try
        {
            AssertStatic(window);
            LoadingClockTestDriver.AssertStopped(dots);
            window.RequestedThemeVariant = ThemeVariant.Light;
            dots.AnimationsEnabled = true;
            using var frame = HeadlessTestHost.CaptureLayoutFrame(window);
            AssertStatic(window);
            Assert.True(dots.IsActive);
            return true;
        }
        finally { window.Close(); }
    }, Token);

    // Probe the displayed pixels in the original 300 x 138 area, independent of the drawing code.
    private static void AssertTimeline(EditorStartupWindow window, Border logo)
    {
        using var frame = HeadlessTestHost.CaptureLayoutFrame(window);
        using var pixels = frame.Lock();
        Assert.Equal(32, pixels.Format.BitsPerPixel);
        var origin = logo.TranslatePoint(default, window)!.Value;
        int Pixel(int x, int y) => Marshal.ReadInt32(pixels.Address,
            ((int)origin.Y + y) * pixels.RowBytes + ((int)origin.X + x) * sizeof(int));
        int background = Pixel(40, 0);
        bool Ink(int x, int y) => Pixel(x, y) != background;

        // Count strip starts away from keys, then check the diamonds above and below their tracks.
        Assert.Equal(11, Enumerable.Range(1, 137).Count(y => Ink(40, y) && !Ink(40, y - 1)));
        foreach (var (x, y) in new[] { (72, 25), (150, 67), (228, 42) })
        {
            Assert.True(Ink(x, y - 3) && Ink(x, y + 3));
            Assert.False(Ink(40, y - 3) || Ink(40, y + 3));
        }
        Assert.True(Enumerable.Range(5, 90).All(y => Ink(268, y)));
    }

    private static void AssertStatic(EditorStartupWindow window)
    {
        var logo = window.FindControl<Border>("BrandLogo")!;
        Assert.Null(logo.Child);
        Assert.NotNull(Assert.IsType<ImageBrush>(logo.Background).Source);
        Assert.Equal(1, window.FindControl<StackPanel>("BrandSignature")!.Opacity);
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
