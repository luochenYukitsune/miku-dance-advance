// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

/// <summary>Offline output needs the existing GI device query, without initializing optional
/// reconstruction SDKs or submitting an application frame. Actual capture budgets are checked
/// by the renderer using the requested output dimensions and scene, without reducing quality.</summary>
public static class EditorOutputCapabilities
{
    public static EditorPreviewCapabilities QueryInstalledGi(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return new() { DeviceUnavailableReason = "设备检查需要 Windows 64 位 D3D12 运行环境。" };
        var gi = D3D12ViewDeviceCapabilitiesService.Instance.QueryOutputRayGiCapabilities();
        cancellationToken.ThrowIfCancellationRequested();
        if (!gi.Compute && gi.ShaderModel == 0 && !gi.CompilerAvailable && !gi.SoftwareAvailable && !gi.HardwareAvailable
            && gi.UnavailableReason is not null)
        {
            return new() { GiUnavailableReason = "GI：设备查询未完成，当前未开放。" };
        }
        return new(gi)
        {
            GiUnavailableReason = !gi.CompilerAvailable ? "GI：未找到所需的 DXC 着色器组件。"
                : !gi.SoftwareAvailable ? "GI：当前设备未通过软件光照检查。"
                : !gi.HardwareAvailable ? "硬件 GI：当前设备未通过 DXR 检查，可使用软件 GI。" : null
        };
    }
}
