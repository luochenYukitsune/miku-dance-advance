// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

/// <summary>Queries process-local residency on the selected renderer's adapter through the neutral capability service.
/// The sampling thread never accesses a renderer's device or command queue.</summary>
internal sealed class ExportGpuResourceProvider
{
    private ViewRendererDeviceInfo? device;
    public void SetDevice(ViewRendererDeviceInfo value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Volatile.Write(ref device, value);
    }

    public RenderGpuMemorySnapshot? Sample()
    {
        var selected = Volatile.Read(ref device);
        if (selected is null) return null;
        var memory = D3D12ViewDeviceCapabilitiesService.Instance.QueryLocalVideoMemory(selected);
        return new RenderGpuMemorySnapshot
        {
            AdapterName = memory.AdapterName,
            AdapterLuid = memory.AdapterLuid,
            SampledAtUtc = DateTimeOffset.UtcNow,
            ProcessLocalVideoMemoryUsageBytes = memory.ProcessLocalVideoMemoryUsageBytes,
            LocalVideoMemoryBudgetBytes = memory.LocalVideoMemoryBudgetBytes,
            UnavailableReason = memory.UnavailableReason
        };
    }
}
