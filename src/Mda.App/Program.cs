// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia;
using Yukiori.Plugins.Isolation;

namespace Mda.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (IsolatedPluginWorkerHost.TryRunFromArgs(args, out int workerExitCode))
            return workerExitCode;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception error) EditorFailureLog.Write("crash", error);
        };
        WindowsAppIdentity.Initialize();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
