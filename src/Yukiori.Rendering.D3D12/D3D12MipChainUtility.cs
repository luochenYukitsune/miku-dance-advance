// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Rendering.D3D12;

/// <summary>Shared mipmap pyramid sizing helper for bloom and screen-space post passes.</summary>
internal static class D3D12MipChainUtility
{
    private const int MaxMipLevels = 5;

    internal static List<(int Width, int Height)> ComputeMipChain(int width, int height)
    {
        var levels = new List<(int Width, int Height)>(MaxMipLevels);
        int w = Math.Max(1, width / 2);
        int h = Math.Max(1, height / 2);
        for (int i = 0; i < MaxMipLevels; i++)
        {
            levels.Add((w, h));
            if (w <= 2 && h <= 2) break;
            int nw = w <= 2 ? w : Math.Max(2, w / 2);
            int nh = h <= 2 ? h : Math.Max(2, h / 2);
            if (nw == w && nh == h) break;
            w = nw;
            h = nh;
        }
        return levels;
    }
}
