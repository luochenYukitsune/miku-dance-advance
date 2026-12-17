// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Yukiori.Application;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ZeroBulletIsolationTests
{
    private const string AssemblyName = "Yukiori.Physics.Bullet";
    private const string ModeVariable = "MMD_ZERO_BULLET_MODE";

    [Fact]
    public void ExplicitBulletRequiresItsManagedAndNativeLibraries()
    {
        string mode = Environment.GetEnvironmentVariable(ModeVariable) ?? "complete";
        if (mode == "managed-missing")
        {
            var error = Assert.Throws<FileNotFoundException>(() => ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.Bullet));
            Assert.Equal(AssemblyName, new AssemblyName(error.FileName!).Name);
            return;
        }

        using var backend = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.Bullet);
        Assert.Equal(AssemblyName + ".BulletCharacterPhysicsBackend", backend.GetType().FullName);
        if (mode == "native-missing")
        {
            var error = Assert.Throws<DllNotFoundException>(() => backend.Initialize(new([], [], []), []));
            Assert.Contains("mmd_bullet", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(NativeBulletModules());
            return;
        }

        Assert.Equal("complete", mode);
        backend.Initialize(new([], [], []), []);
        backend.Step(1f / 120);
        Assert.NotEmpty(NativeBulletModules());
    }

    // Ordinary xUnit workers can legitimately run explicit Bullet tests in parallel.
    // The verification script launches the managed scenarios alone in a physically stripped copy.
    internal static void ObserveManagedRun(Action exercise)
    {
        if (Environment.GetEnvironmentVariable(ModeVariable) != "projects")
        {
            exercise();
            return;
        }

        var sightings = new ConcurrentQueue<string>();
        void Loaded(object? sender, AssemblyLoadEventArgs args)
        {
            if (args.LoadedAssembly.GetName().Name == AssemblyName) sightings.Enqueue(args.LoadedAssembly.FullName!);
        }
        Assembly? Resolving(AssemblyLoadContext context, AssemblyName name)
        {
            if (name.Name == AssemblyName) sightings.Enqueue(name.FullName);
            return null;
        }
        nint ResolvingNative(Assembly assembly, string name)
        {
            if (name.Contains("mmd_bullet", StringComparison.OrdinalIgnoreCase)) sightings.Enqueue(name);
            return 0;
        }

        AppDomain.CurrentDomain.AssemblyLoad += Loaded;
        AssemblyLoadContext.Default.Resolving += Resolving;
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += ResolvingNative;
        try
        {
            Assert.Empty(NativeBulletModules());
            Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(), a => a.GetName().Name == AssemblyName);
            exercise();
            Assert.Empty(NativeBulletModules());
            Assert.Empty(sightings);
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyLoad -= Loaded;
            AssemblyLoadContext.Default.Resolving -= Resolving;
            AssemblyLoadContext.Default.ResolvingUnmanagedDll -= ResolvingNative;
        }
    }

    private static string[] NativeBulletModules()
    {
        using var process = Process.GetCurrentProcess();
        return process.Modules.Cast<ProcessModule>().Select(module => module.ModuleName)
            .Where(name => name.Contains("mmd_bullet", StringComparison.OrdinalIgnoreCase)).ToArray();
    }
}
