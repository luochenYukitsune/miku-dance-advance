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
    public override long GetTimestamp() => Milliseconds;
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
            Assert.Equal("Powered by", Assert.IsType<TextBlock>(signature.Children[0]).Text);
            Assert.Equal("Yukiori", AutomationProperties.GetName(Assert.IsType<YukioriHorizontal>(signature.Children[1])));
            Assert.Equal(2, signature.Children.Count);
            clock.Milliseconds = 850;
            window.ResetUpdateSurface(); // A check with no update must not interrupt the entrance.
            AssertTimeline(window, logo);
            clock.Milliseconds = 1380;
            using var formed = HeadlessTestHost.CaptureLayoutFrame(window);
            Assert.Equal(0, signature.Opacity);
            clock.Milliseconds = 1565;
            using var fading = HeadlessTestHost.CaptureLayoutFrame(window);
            Assert.Equal(.5, signature.Opacity, 10);
            clock.Milliseconds = 1750;
            using var signed = HeadlessTestHost.CaptureLayoutFrame(window);
            Assert.Equal(1, signature.Opacity);
            clock.Milliseconds = 1800;
            using var settled = HeadlessTestHost.CaptureLayoutFrame(window);
            AssertStatic(window);
            Assert.Same(original, logo.Background);
            clock.Milliseconds = 5900;
            using var waiting = HeadlessTestHost.CaptureLayoutFrame(window);
            AssertStatic(window);
            Assert.True(window.FindControl<LoadingDots>("StartupDots")!.IsActive);
            return true;
        }
        finally { window.Close(); }
    }, Token);

    [Theory]
    [InlineData("ready", 0)]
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
                switch (route)
                {
                    case "update":
                        var review = window.ReviewUpdateAsync(new("0.1.9", "Release"), false, Token);
                        AssertStatic(window);
                        Assert.False(window.FindControl<StackPanel>("BrandContent")!.IsVisible);
                        var button = window.FindControl<Button>("StartupUpdateContinue")!;
                        Assert.True(button.IsEffectivelyEnabled);
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Equal(EditorStartupUpdateDecision.Continue, await review.WaitAsync(Token));
                        window.ResetUpdateSurface();
                        break;
                    case "failure":
                        window.ShowFailure(new InvalidOperationException("startup"));
                        Assert.False(window.FindControl<StackPanel>("BrandContent")!.IsVisible);
                        Assert.True(window.FindControl<Button>("FailureClose")!.IsEffectivelyVisible);
                        Assert.False(dots.IsActive);
                        break;
                    case "escape":
                        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                        Assert.False(window.IsVisible);
                        Assert.False(dots.IsActive);
                        break;
                    case "reduced":
                        dots.AnimationsEnabled = false;
                        AssertStatic(window);
                        Assert.True(dots.IsActive);
                        dots.AnimationsEnabled = true;
                        break;
                    case "disabled":
                        window.IsEnabled = false;
                        AssertStatic(window);
                        window.IsEnabled = true;
                        break;
                    case "selection":
                        window.StopAnimation();
                        AssertStatic(window);
                        Assert.False(dots.IsActive);
                        var selection = new EditorRenderEngineSelectionWindow([
                            new("modern", "Mda.Text.RenderEngineSelection.ModernName", "Mda.Text.RenderEngineSelection.ModernPurpose", true)]);
                        var decision = selection.ShowDialog<string?>(window);
                        var confirm = selection.FindControl<Button>("ConfirmRenderEngineButton")!;
                        Assert.True(confirm.IsEffectivelyEnabled);
                        confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Equal("modern", await decision.WaitAsync(Token));
                        window.ResetUpdateSurface();
                        break;
                    case "ready":
                        window.StopAnimation();
                        Assert.False(dots.IsActive);
                        break;
                }
                AssertStatic(window);
                if (window.IsVisible)
                {
                    using var queued = HeadlessTestHost.CaptureLayoutFrame(window);
                    AssertStatic(window);
                }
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
