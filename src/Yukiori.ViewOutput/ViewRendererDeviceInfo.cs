// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.ViewOutput;

/// <summary>Value-only identity of the device selected by an owned renderer. No GPU resource escapes.</summary>
public sealed record ViewRendererDeviceInfo(string BackendId, string AdapterName, long AdapterLuid, bool IsSoftware);

/// <summary>Optional device identity for export diagnostics; callers must not select a default adapter instead.</summary>
public interface IViewRendererDeviceInfoProvider
{
    ViewRendererDeviceInfo DeviceInfo { get; }
}
