// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Mda.Integration.Tests;

/// <summary>Independent double-precision test oracle matching Modern V2 PSDiffusionBlur (Linear FP16 HDR).</summary>
internal static class DiffusionReferenceImage
{
    private static readonly double[] Weights = [0.227027, 0.1945946, 0.1216216, 0.054054, 0.016216];

    internal static byte[] Apply(byte[] rgba, int width, int height, double strength, double extent)
    {
        if (width < 1 || height < 1 || rgba.Length != checked(width * height * 4)) throw new ArgumentException("Invalid fixture size.");
        if (!double.IsFinite(strength) || strength < 0 || strength > 1 || !double.IsFinite(extent) || extent < 0 || extent > .01)
            throw new ArgumentOutOfRangeException(nameof(strength));
        for (int p = 3; p < rgba.Length; p += 4) if (rgba[p] != 255) throw new ArgumentException("Opaque oracle only.");
        if (strength == 0) return (byte[])rgba.Clone();

        var origLin = new double[width * height * 4];
        for (int p = 0; p < rgba.Length; p += 4)
        {
            for (int c = 0; c < 3; c++) origLin[p + c] = SrgbToLinear(rgba[p + c] / 255d);
            origLin[p + 3] = 1.0;
        }

        double stepPx = extent * 1.75 * height;
        var intermediate = new double[origLin.Length];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int p = (y * width + x) * 4;
            if (extent <= 1e-6)
            {
                for (int c = 0; c < 3; c++) intermediate[p + c] = (double)(Half)origLin[p + c];
            }
            else
            {
                for (int c = 0; c < 3; c++)
                {
                    double sum = Sample(origLin, width, height, x, y, c) * Weights[0];
                    for (int k = 1; k < 5; k++)
                    {
                        sum += Sample(origLin, width, height, x + k * stepPx, y, c) * Weights[k];
                        sum += Sample(origLin, width, height, x - k * stepPx, y, c) * Weights[k];
                    }
                    intermediate[p + c] = (double)(Half)sum;
                }
            }
            intermediate[p + 3] = 1.0;
        }

        var output = new byte[rgba.Length];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int p = (y * width + x) * 4;
            for (int c = 0; c < 3; c++)
            {
                double sum;
                if (extent <= 1e-6)
                {
                    sum = intermediate[p + c];
                }
                else
                {
                    sum = Sample(intermediate, width, height, x, y, c) * Weights[0];
                    for (int k = 1; k < 5; k++)
                    {
                        sum += Sample(intermediate, width, height, x, y + k * stepPx, c) * Weights[k];
                        sum += Sample(intermediate, width, height, x, y - k * stepPx, c) * Weights[k];
                    }
                }
                double o = origLin[p + c];
                double softLift = o + Math.Max(sum - o * 0.25, 0.0) * 0.45;
                double mixed = o + strength * (Math.Max(softLift, o) - o);
                output[p + c] = Quantize(LinearToSrgb(mixed));
            }
            output[p + 3] = 255;
        }
        return output;
    }

    private static double SrgbToLinear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
    private static double LinearToSrgb(double c) { c = Math.Clamp(c, 0, 1); return c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055; }
    private static byte Quantize(double value) => (byte)Math.Round(Math.Clamp(value, 0, 1) * 255, MidpointRounding.ToEven);
    private static double Sample(double[] image, int width, int height, double x, double y, int channel)
    {
        int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
        double fx = x - x0, fy = y - y0;
        double P(int xx, int yy) => image[(Math.Clamp(yy, 0, height - 1) * width + Math.Clamp(xx, 0, width - 1)) * 4 + channel];
        return (P(x0, y0) * (1 - fx) + P(x0 + 1, y0) * fx) * (1 - fy)
            + (P(x0, y0 + 1) * (1 - fx) + P(x0 + 1, y0 + 1) * fx) * fy;
    }
}
