// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Mda.App;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorAboutWindowTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task RuntimeDetailsInheritTheOwnerThemeAndCloseFromOkOrEscape(bool escape) => await session.Dispatch(async () =>
    {
        string before = EditorLocalization.CurrentLanguage;
        EditorLocalization.SetLanguage("en");
        var owner = new Window { RequestedThemeVariant = ThemeVariant.Light }; owner.Show();
        var opened = new List<string>();
        bool failLaunch = false;
        var window = new EditorAboutWindow(new("0.9.1-preview", "123456789abc", ".NET test runtime"), AppContext.BaseDirectory, path =>
        {
            if (failLaunch) throw new System.ComponentModel.Win32Exception("No browser configured");
            opened.Add(path);
        });
        try
        {
            Task result = window.ShowDialog(owner); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.Equal(ThemeVariant.Light, window.ActualThemeVariant);
            Assert.Equal("Version 0.9.1-preview", window.FindControl<TextBlock>("AboutVersion")!.Text);
            Assert.Equal("Build: 123456789abc", window.FindControl<TextBlock>("AboutBuild")!.Text);
            Assert.Equal(".NET test runtime", window.FindControl<TextBlock>("AboutRuntime")!.Text);
            Assert.Contains("luochen Yukitsune", window.FindControl<TextBlock>("AboutAuthor")!.Text!);
            Assert.Equal(EditorLocalization.Text("Mda.Text.About.SpecialThanks"), window.FindControl<TextBlock>("AboutSpecialThanks")!.Text);
            var specialThanksLink = window.FindControl<Button>("AboutSpecialThanksLink")!;
            Assert.Contains(EditorAboutWindow.SpecialThanksGitHubUrl, specialThanksLink.Content?.ToString() ?? "");
            Assert.True(window.FindControl<ScrollViewer>("AboutOverview")!.IsVisible);
            Assert.False(window.FindControl<Grid>("AboutLicensesPane")!.IsVisible);

            specialThanksLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { EditorAboutWindow.SpecialThanksGitHubUrl }, opened);
            failLaunch = true;
            specialThanksLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            failLaunch = false;

            EditorLocalization.SetLanguage("ja"); Dispatcher.UIThread.RunJobs();
            Assert.Equal(EditorLocalization.Format("Mda.Text.About.Version", "0.9.1-preview"),
                window.FindControl<TextBlock>("AboutVersion")!.Text);
            Assert.Equal(EditorLocalization.Text("Mda.Text.About.SpecialThanks"),
                window.FindControl<TextBlock>("AboutSpecialThanks")!.Text);
            if (escape) window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
            else window.FindControl<Button>("AboutOkButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await result;
            Assert.False(window.IsVisible);
        }
        finally { window.Close(); owner.Close(); EditorLocalization.SetLanguage(before); }
        return true;
    }, Token);

    [Theory]
    [InlineData("zh-CN")] [InlineData("en")] [InlineData("ja")]
    public async Task ShippedWordLicenseOpensTheOriginalWithoutReadingBinaryAsText(string language) => await session.Dispatch(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "mda-about-original-" + Guid.NewGuid().ToString("N"));
        string licenseDirectory = Path.Combine(directory, "tools", "upscaling", "licenses", "vc-runtime");
        Directory.CreateDirectory(licenseDirectory);
        string original = Path.Combine(licenseDirectory, "Visual-C-V14-Runtime-2026-License.docx");
        byte[] originalBytes = [0x50, 0x4b, 0x03, 0x04, 0xff, 0x00, 0xfe];
        File.WriteAllBytes(original, originalBytes);
        File.WriteAllBytes(Path.Combine(licenseDirectory, "LICENSE-other.docx"), originalBytes);
        File.WriteAllText(Path.Combine(directory, "THIRD_PARTY_NOTICES.md"), "Installation notices");
        var opened = new List<string>();
        bool failLaunch = false;
        string before = EditorLocalization.CurrentLanguage; EditorLocalization.SetLanguage(language);
        var window = new EditorAboutWindow(new("1.2.3", null, ".NET test runtime"), directory, path =>
        {
            if (failLaunch) throw new System.ComponentModel.Win32Exception("No document viewer");
            opened.Add(path);
        });
        try
        {
            window.Show(); window.UpdateLayout();
            var open = window.FindControl<Button>("AboutOpenOriginalButton")!;
            Assert.False(open.IsVisible);
            window.FindControl<Button>("AboutLicensesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var files = window.FindControl<ComboBox>("AboutLicenseFiles")!;
            var items = files.Items.OfType<ComboBoxItem>().ToArray();
            var target = Assert.Single(items, item => ((TextBlock)item.Content!).Text ==
                "tools/upscaling/licenses/vc-runtime/Visual-C-V14-Runtime-2026-License.docx");
            Assert.DoesNotContain(items, item => ((TextBlock)item.Content!).Text!.EndsWith("LICENSE-other.docx", StringComparison.OrdinalIgnoreCase));
            files.SelectedItem = target;
            Assert.True(open.IsVisible);
            Assert.Equal(EditorLocalization.Format("Mda.Text.About.OriginalDocument", original),
                window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            Assert.Equal(EditorLocalization.Text("Mda.Text.About.OpenOriginal"), open.Content);
            Assert.Empty(opened);
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(new[] { original }, opened);
            Assert.Equal(originalBytes, File.ReadAllBytes(original));
            failLaunch = true;
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(EditorLocalization.Format("Mda.Text.About.LicenseReadFailed", "No document viewer"),
                window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            failLaunch = false;

            EditorLocalization.SetLanguage(language == "en" ? "ja" : "en");
            Assert.Equal(EditorLocalization.Format("Mda.Text.About.OriginalDocument", original),
                window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            File.Delete(original);
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            string errorText = window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text!;
            Assert.StartsWith(EditorLocalization.Text("Mda.Text.About.LicenseReadFailed").Split("{0}")[0], errorText);
            Assert.Equal(new[] { original }, opened);

            files.SelectedItem = items.First(item => !ReferenceEquals(item, target));
            Assert.False(open.IsVisible);
            Assert.Equal("Installation notices", window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            files.SelectedItem = target;
            Assert.StartsWith(EditorLocalization.Text("Mda.Text.About.LicenseReadFailed").Split("{0}")[0],
                window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text!);
        }
        finally { window.Close(); EditorLocalization.SetLanguage(before); Directory.Delete(directory, true); }
        return true;
    }, Token);

    [Fact]
    public async Task LocalLicenseReaderShowsTheCompleteFileAndHandlesAFileRemovedAfterIndexing() => await session.Dispatch(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "mda-about-notices-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "licenses", "example"));
        string license = Path.Combine(directory, "licenses", "example", "LICENSE.txt");
        string fullText = string.Join('\n', Enumerable.Range(0, 512).Select(index => "Full license line " + index)) + "\nEND OF TERMS";
        File.WriteAllText(license, fullText);
        string gimpact = Path.Combine(directory, "GIMPACT-LICENSE-ZLIB.TXT");
        File.WriteAllText(gimpact, "GIMPACT zlib/libpng terms");
        File.WriteAllText(Path.Combine(directory, "THIRD_PARTY_NOTICES.md"), "Installation notices");
        File.WriteAllText(Path.Combine(directory, "licenses", "package-notices.json"), "{}");
        string before = EditorLocalization.CurrentLanguage; EditorLocalization.SetLanguage("en");
        var window = new EditorAboutWindow(new("1.2.3", null, ".NET test runtime"), directory);
        try
        {
            window.Show(); window.UpdateLayout();
            Assert.False(window.FindControl<TextBlock>("AboutBuild")!.IsVisible);
            window.FindControl<Button>("AboutLicensesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var files = window.FindControl<ComboBox>("AboutLicenseFiles")!;
            var items = files.Items.OfType<ComboBoxItem>().ToArray();
            var gimpactItem = Assert.Single(items, item => ((TextBlock)item.Content!).Text == "GIMPACT-LICENSE-ZLIB.TXT");
            files.SelectedItem = gimpactItem;
            Assert.Equal("GIMPACT zlib/libpng terms", window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            var target = Assert.Single(items, item => ((TextBlock)item.Content!).Text == "licenses/example/LICENSE.txt");
            Assert.DoesNotContain(items, item => ((TextBlock)item.Content!).Text!.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
            files.SelectedItem = target;
            Assert.Equal(fullText, window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            Assert.True(window.FindControl<Grid>("AboutLicensesPane")!.IsVisible);
            Assert.True(window.FindControl<Button>("AboutOkButton")!.IsEffectivelyVisible);
            File.Delete(license); files.SelectedItem = items.First(item => !ReferenceEquals(item, target)); files.SelectedItem = target;
            Assert.Contains("Could not read or open the license file:", window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text!);
            window.FindControl<Button>("AboutLicensesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(window.FindControl<ScrollViewer>("AboutOverview")!.IsVisible);
            Assert.False(window.FindControl<Grid>("AboutLicensesPane")!.IsVisible);
        }
        finally { window.Close(); EditorLocalization.SetLanguage(before); Directory.Delete(directory, true); }
        return true;
    }, Token);

    [Fact]
    public async Task EmbeddedLicensesAreNotShadowedBySameNamedDiskFilesIgnoringCase() => await session.Dispatch(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "mda-about-shadow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "licenses", "HarmonyOS-Sans"));
        Directory.CreateDirectory(Path.Combine(directory, "licenses", "other"));
        Directory.CreateDirectory(Path.Combine(directory, "tools", "plugin"));
        string rootFonts = Path.Combine(directory, "license_fonts");
        string shippedFonts = Path.Combine(directory, "licenses", "HarmonyOS-Sans", "LICENSE_Fonts");
        string otherPhosphor = Path.Combine(directory, "licenses", "other", "LICENSE-PHOSPHOR.TXT");
        string toolSuki = Path.Combine(directory, "tools", "plugin", "license-sukiui.txt");
        File.WriteAllText(rootFonts, "Shadowing root font notice");
        File.WriteAllText(shippedFonts, "Tampered shipped font notice");
        File.WriteAllText(otherPhosphor, "Shadowing phosphor notice");
        File.WriteAllText(toolSuki, "Shadowing sukiui notice");
        File.WriteAllText(Path.Combine(directory, "THIRD_PARTY_NOTICES.md"), "Installation notices");
        string before = EditorLocalization.CurrentLanguage; EditorLocalization.SetLanguage("en");
        var window = new EditorAboutWindow(new("1.2.3", null, ".NET test runtime"), directory);
        try
        {
            window.Show(); window.UpdateLayout();
            window.FindControl<Button>("AboutLicensesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var files = window.FindControl<ComboBox>("AboutLicenseFiles")!;
            var items = files.Items.OfType<ComboBoxItem>().ToArray();

            var embedded = new (string Label, string Asset)[]
            {
                ("HarmonyOS Sans / LICENSE_Fonts", "Assets/Fonts/LICENSE_Fonts"),
                ("Phosphor / LICENSE-Phosphor.txt", "Assets/Icons/LICENSE-Phosphor.txt"),
                ("SukiUI / LICENSE-SukiUI.txt", "Assets/Icons/LICENSE-SukiUI.txt"),
            };
            var expectedTexts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (label, asset) in embedded)
            {
                using var stream = AssetLoader.Open(new Uri("avares://Mda.App/" + asset));
                using var reader = new StreamReader(stream);
                string authentic = reader.ReadToEnd();
                expectedTexts[label] = authentic;
                var item = Assert.Single(items, candidate => ((TextBlock)candidate.Content!).Text == label);
                files.SelectedItem = item;
                Assert.Equal(authentic, window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            }

            var diskExpectations = new (string Label, string Content)[]
            {
                ("license_fonts", "Shadowing root font notice"),
                ("licenses/HarmonyOS-Sans/LICENSE_Fonts", "Tampered shipped font notice"),
                ("licenses/other/LICENSE-PHOSPHOR.TXT", "Shadowing phosphor notice"),
                ("tools/plugin/license-sukiui.txt", "Shadowing sukiui notice"),
            };
            foreach (var (label, content) in diskExpectations)
            {
                var item = Assert.Single(items, candidate => ((TextBlock)candidate.Content!).Text == label);
                files.SelectedItem = item;
                Assert.Equal(content, window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            }

            File.Delete(rootFonts); File.Delete(shippedFonts); File.Delete(otherPhosphor); File.Delete(toolSuki);
            foreach (var (label, _) in embedded)
            {
                var item = Assert.Single(items, candidate => ((TextBlock)candidate.Content!).Text == label);
                files.SelectedItem = item;
                Assert.Equal(expectedTexts[label], window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            }
        }
        finally { window.Close(); EditorLocalization.SetLanguage(before); Directory.Delete(directory, true); }
        return true;
    }, Token);

    [Fact]
    public async Task UpstreamNuGetNoticesIncludingAvaloniaNoticeAndDualLicencesAreReadableInAboutDialog() => await session.Dispatch(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "mda-about-nuget-upstream-" + Guid.NewGuid().ToString("N"));
        string up06 = Path.Combine(directory, "licenses", "NuGet-upstream", "UP-06");
        string up08 = Path.Combine(directory, "licenses", "NuGet-upstream", "UP-08");
        string up09 = Path.Combine(directory, "licenses", "NuGet-upstream", "UP-09");
        string up12 = Path.Combine(directory, "licenses", "NuGet-upstream", "UP-12");
        Directory.CreateDirectory(up06);
        Directory.CreateDirectory(up08);
        Directory.CreateDirectory(up09);
        Directory.CreateDirectory(up12);
        string mdiLicense = "Pictogrammers Free License\nIcons: Apache 2.0\nCode: MIT";
        string avalonia113Licence = "The MIT License (MIT)\n\nCopyright (c) AvaloniaUI OÜ";
        string avalonia110Licence = "The MIT License (MIT)\n\nCopyright (c) .NET Foundation and Contributors";
        string avaloniaNotice = "# WPF\nSilverlight Toolkit\nMetsys.Bson\nChromium\nFlutter";
        string tmdsCopying = "Copyright 2006 Alp Toker\nCopyright 2016 Tom Deseyn";
        File.WriteAllText(Path.Combine(up06, "LICENSE.MaterialDesignIcons"), mdiLicense);
        File.WriteAllText(Path.Combine(up08, "licence.md"), avalonia113Licence);
        File.WriteAllText(Path.Combine(up08, "NOTICE.md"), avaloniaNotice);
        File.WriteAllText(Path.Combine(up09, "licence.md"), avalonia110Licence);
        File.WriteAllText(Path.Combine(up12, "COPYING"), tmdsCopying);
        File.WriteAllText(Path.Combine(directory, "licenses", "NuGet-upstream", "manifest.json"), "{}");
        File.WriteAllText(Path.Combine(directory, "THIRD_PARTY_NOTICES.md"), "Installation notices");
        string before = EditorLocalization.CurrentLanguage; EditorLocalization.SetLanguage("en");
        var window = new EditorAboutWindow(new("1.2.3", null, ".NET test runtime"), directory);
        try
        {
            window.Show(); window.UpdateLayout();
            window.FindControl<Button>("AboutLicensesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var files = window.FindControl<ComboBox>("AboutLicenseFiles")!;
            var items = files.Items.OfType<ComboBoxItem>().ToArray();
            Assert.DoesNotContain(items, item => ((TextBlock)item.Content!).Text!.EndsWith("manifest.json", StringComparison.OrdinalIgnoreCase));

            var expected = new (string Label, string Content)[]
            {
                ("licenses/NuGet-upstream/UP-06/LICENSE.MaterialDesignIcons", mdiLicense),
                ("licenses/NuGet-upstream/UP-08/licence.md", avalonia113Licence),
                ("licenses/NuGet-upstream/UP-08/NOTICE.md", avaloniaNotice),
                ("licenses/NuGet-upstream/UP-09/licence.md", avalonia110Licence),
                ("licenses/NuGet-upstream/UP-12/COPYING", tmdsCopying),
            };
            foreach (var (label, content) in expected)
            {
                var item = Assert.Single(items, candidate => ((TextBlock)candidate.Content!).Text == label);
                files.SelectedItem = item;
                Assert.Equal(content, window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            }
        }
        finally { window.Close(); EditorLocalization.SetLanguage(before); Directory.Delete(directory, true); }
        return true;
    }, Token);

    [Fact]
    public async Task UpscalingThirdPartyNoticesIncludingThirdPartyProgramsAreReadableInAboutDialog() => await session.Dispatch(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "mda-about-upscaling-3p-" + Guid.NewGuid().ToString("N"));
        string fsrNotices = Path.Combine(directory, "tools", "upscaling", "licenses", "fsr");
        string xessNotices = Path.Combine(directory, "tools", "upscaling", "licenses", "xess");
        Directory.CreateDirectory(fsrNotices);
        Directory.CreateDirectory(xessNotices);
        string fsrNoticeText = "# AMD FSR SDK 2.3.0\ndxheaders MIT";
        string xessNoticeText = "THIRD-PARTY-PROGRAMS\nZstandard BSD-3-Clause";
        File.WriteAllText(Path.Combine(fsrNotices, "3rdpartynotice.md"), fsrNoticeText);
        File.WriteAllText(Path.Combine(xessNotices, "third-party-programs.txt"), xessNoticeText);
        File.WriteAllBytes(Path.Combine(xessNotices, "third-party-ignored.docx"), [0x50, 0x4b, 0x03, 0x04]);
        File.WriteAllText(Path.Combine(directory, "THIRD_PARTY_NOTICES.md"), "Installation notices");
        string before = EditorLocalization.CurrentLanguage; EditorLocalization.SetLanguage("en");
        var window = new EditorAboutWindow(new("1.2.3", null, ".NET test runtime"), directory);
        try
        {
            window.Show(); window.UpdateLayout();
            window.FindControl<Button>("AboutLicensesButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var files = window.FindControl<ComboBox>("AboutLicenseFiles")!;
            var items = files.Items.OfType<ComboBoxItem>().ToArray();
            Assert.DoesNotContain(items, item => ((TextBlock)item.Content!).Text!.EndsWith(".docx", StringComparison.OrdinalIgnoreCase));

            var expected = new (string Label, string Content)[]
            {
                ("tools/upscaling/licenses/fsr/3rdpartynotice.md", fsrNoticeText),
                ("tools/upscaling/licenses/xess/third-party-programs.txt", xessNoticeText),
            };
            foreach (var (label, content) in expected)
            {
                var item = Assert.Single(items, candidate => ((TextBlock)candidate.Content!).Text == label);
                files.SelectedItem = item;
                Assert.Equal(content, window.FindControl<SelectableTextBlock>("AboutLicenseText")!.Text);
            }
        }
        finally { window.Close(); EditorLocalization.SetLanguage(before); Directory.Delete(directory, true); }
        return true;
    }, Token);

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
