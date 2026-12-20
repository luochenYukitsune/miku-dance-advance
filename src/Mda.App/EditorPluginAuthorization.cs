// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using System.Text;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

/// <summary>Only the editor build grants defaults. A folder name or a declared ID is not proof of origin.</summary>
internal static class EditorPluginAuthorization
{
    internal static readonly Func<PluginInfo, bool> IsBundled = PluginPackage.CreateBundlePolicy(
        typeof(EditorPluginAuthorization).Assembly, Path.Combine(AppContext.BaseDirectory, "plugins"));

    // Store neither machine-specific paths nor user names in the grant file.
    internal static string Grant(PluginInfo plugin, bool inProcess = false)
    {
        string location = OperatingSystem.IsWindows() ? plugin.Directory.ToUpperInvariant() : plugin.Directory;
        string identity = $"{PluginHostInfo.CurrentApiVersion}\0{location}\0{plugin.Id}\0{plugin.Package!.Digest}";
        // A legacy enablement or worker approval must never authorize execution in the editor.
        if (inProcess) identity = "in-process\0" + identity;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }
}
