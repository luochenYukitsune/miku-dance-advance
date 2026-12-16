// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.Loader;

namespace Yukiori.PluginFixture.PrivateDependency;

public static class PrivateMessage
{
    public static string Format(string pluginId) => $"private-dependency:{pluginId}";

    public static AssemblyLoadContext? LoadContext => AssemblyLoadContext.GetLoadContext(typeof(PrivateMessage).Assembly);
}
