// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Mda.Plugins.E2E.Tests.Harness;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class E2EUiCollection
{
    public const string Name = "E2E.Ui";
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class E2EGpuCollection
{
    public const string Name = "E2E.Gpu";
}

public sealed class E2ETempScope : IDisposable
{
    public string Root { get; }

    public E2ETempScope([CallerMemberName] string scopeName = "e2e")
    {
        string safeName = string.Concat(scopeName.Select(static c =>
            char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        if (safeName.Length > 40)
            safeName = safeName[..40];
        Root = Path.GetFullPath(Path.Combine(
            Path.GetTempPath(),
            "MDA",
            "PluginApi2E2E",
            $"{safeName}-{Guid.NewGuid():N}"));
        Directory.CreateDirectory(Root);
    }

    public string Subdir(string relative)
    {
        string path = Path.GetFullPath(Path.Combine(Root, relative));
        Directory.CreateDirectory(path);
        return path;
    }

    public string FilePath(string relative)
    {
        string path = Path.GetFullPath(Path.Combine(Root, relative));
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        return path;
    }

    public void Dispose()
    {
        if (!Directory.Exists(Root))
            return;

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.Delete(Root, recursive: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                Thread.Sleep(25);
            }
            catch
            {
                return;
            }
        }
    }
}
