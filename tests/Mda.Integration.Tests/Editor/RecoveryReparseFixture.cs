// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using Xunit;

namespace Mda.Integration.Tests;

internal static class RecoveryReparseFixture
{
    private const int PrivilegeNotHeld = unchecked((int)0x80070522);

    internal static bool TryCreateSymbolicLink(string link, string target, bool isDirectory)
    {
        try
        {
            if (isDirectory) Directory.CreateSymbolicLink(link, target);
            else File.CreateSymbolicLink(link, target);
            TestContext.Current.TestOutputHelper?.WriteLine(isDirectory ? "Directory symbolic link" : "File symbolic link");
            return true;
        }
        catch (IOException error) when (OperatingSystem.IsWindows() && error.HResult == PrivilegeNotHeld)
        {
            return false;
        }
    }

    internal static void CreateJunction(string link, string target)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = "/d /v:off /c mklink /J \"%RECOVERY_LINK%\" \"%RECOVERY_TARGET%\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment["RECOVERY_LINK"] = link;
        start.Environment["RECOVERY_TARGET"] = target;
        using var process = Process.Start(start)!;
        Assert.True(process.WaitForExit(10000));
        Assert.Equal(0, process.ExitCode);
        TestContext.Current.TestOutputHelper?.WriteLine("Directory junction (symbolic link privilege unavailable)");
    }
}
