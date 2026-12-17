// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.ViewOutput.D3D9.Compatibility.Tests;

public sealed class SurfaceCaptureMemoryPreflightTests
{
    [Fact]
    public void DefaultAutomaticPolicyPreservesClassicRequest()
    {
        var quality = new ViewQualityOptions(Antialiasing: FrameAntialiasing.Off,
            SpatialSamples: 1, SurfaceOrder: SurfaceDrawOrder.Original);
        var request = new ViewRenderRequest(193, 145, quality);

        var frozen = D3D9SurfacePreflight.FreezeRequest(request, Vector4.One,
            D3D9SurfaceIsolation.NoConfiguredMmeOrEmm);

        Assert.Equal(ViewCaptureMemoryMode.Auto, frozen.CaptureMemory);
        Assert.Equal(request.Width, frozen.Width);
        Assert.Equal(request.Height, frozen.Height);
        Assert.Equal(quality, frozen.EffectiveQuality);
    }

    [Theory]
    [InlineData(ViewCaptureMemoryMode.PreferSpeed)]
    [InlineData(ViewCaptureMemoryMode.LowMemory)]
    public void ExplicitModernPolicyIsRejectedBeforeClassicCapture(ViewCaptureMemoryMode mode)
    {
        var request = new ViewRenderRequest(193, 145, CaptureMemory: mode);

        Assert.Throws<NotSupportedException>(() => D3D9SurfacePreflight.FreezeRequest(request,
            Vector4.One, D3D9SurfaceIsolation.NoConfiguredMmeOrEmm));
    }
}
