using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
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
                Assert.Equal(32, pixels.Format.BitsPerPixel);
                Assert.Equal(440, pixels.Size.Width);
                Assert.Equal(284, pixels.Size.Height);
                // Sample the whole central surface, excluding title and independently moving busy dots.
                int[] result = new int[440 * 222];
                for (int y = 0; y < 222; y++)
                    Marshal.Copy(pixels.Address + (32 + y) * pixels.RowBytes, result, y * 440, 440);
                return result;
            }

            var settled = BrandAt(3200);
            var sweep = BrandAt(4400);
            Assert.NotEqual(settled, sweep);
            for (int i = 0; i < settled.Length; i++)
            {
                if (settled[i] == sweep[i]) continue;
                Assert.InRange(i / 440 + 32, 63, 162);
                Assert.NotEqual(settled[0], settled[i]); // No light in the transparent gaps.
            }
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
