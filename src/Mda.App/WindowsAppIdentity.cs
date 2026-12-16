// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Mda.App;

internal static class WindowsAppIdentity
{
    // Keep the installed shortcuts and process identity stable across upgrades.
    internal const string AppUserModelId = "MDA.MikuDanceAdvance";

    public static void Initialize()
    {
        if (!OperatingSystem.IsWindows()) return;

        // The Shell requires this before any application window is created.
        var result = SetCurrentProcessExplicitAppUserModelID(AppUserModelId);
        if (result < 0)
            Trace.TraceWarning("Unable to set MDA's Windows application identity (HRESULT 0x{0:X8}).", result);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
}
