// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.
// Brand/logo/trademark rights remain reserved under MPL-2.0 Section 2.3.

using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;

namespace Mda.App;

/// <summary>Theme-specific 03B artwork. The logotype and symbol are inseparable.</summary>
internal sealed class YukioriHorizontal : Control
{
    // The symbol occupies 56 of the 66 source pixels. The transparent padding extends
    // above and below the 16-DIP text line, scaling the entire 229 × 66 lockup together.
    private const double MarkHeight = 19;
    private static readonly Bitmap OnDark = Load("Dark");
    private static readonly Bitmap OnLight = Load("Light");

    private static Bitmap Load(string variant)
    {
        using var png = typeof(YukioriHorizontal).Assembly.GetManifestResourceStream(
            $"Horizontal03B.{variant}.png") ?? throw new InvalidOperationException("03B artwork missing");
        return new Bitmap(png);
    }

    public YukioriHorizontal()
    {
        Width = Math.Round(MarkHeight * OnLight.PixelSize.Width / OnLight.PixelSize.Height);
        Height = 16;
        VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(this, "Yukiori");
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var isDark = ActualThemeVariant == ThemeVariant.Dark;
        var image = isDark ? OnDark : OnLight;
        // Keep the exact aspect of each supplied master and the existing entrance layout.
        double width = MarkHeight * image.PixelSize.Width / image.PixelSize.Height;
        var rect = new Rect((Bounds.Width - width) / 2, (Bounds.Height - MarkHeight) / 2, width, MarkHeight);
        context.DrawImage(image, rect);
    }
}
