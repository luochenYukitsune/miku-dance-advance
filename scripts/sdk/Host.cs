// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace CpuSample;

internal static class Host
{
    private static readonly string Root = AppContext.BaseDirectory;

    private static string Hash(string file) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));

    internal static T Throws<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T exception) when (exception.GetType() == typeof(T)) { return exception; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void CheckIsolation(string cache)
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64 ||
            Environment.Version.Major != 10)
            throw new PlatformNotSupportedException("Requires Windows x64 and .NET 10.");
        var prefix = Path.GetFullPath(cache) + Path.DirectorySeparatorChar;
        foreach (var key in new[] { "TEMP", "TMP", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "DOTNET_CLI_HOME",
                                    "NUGET_PACKAGES", "MMD_DXC_CACHE" })
        {
            var folder = Environment.GetEnvironmentVariable(key);
            if (folder != Path.Combine(prefix, key == "NUGET_PACKAGES" ? "packages" : key) || !Directory.Exists(folder))
                throw new InvalidOperationException($"Unisolated {key}");
        }
        if (!Path.GetTempPath().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unisolated temp");
        Console.WriteLine($"ISOLATED pid={Environment.ProcessId}");
    }

    private static int Main(string[] args)
    {
        try
        {
            CheckIsolation(args.Single());
            var files = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(Path.Combine(Root, "payload.json")))!;
            // A missing entry cannot be detected by walking the manifest alone.
            const string root = "Licenses/Yukiori/";
            List<string> notices = [root + "LICENSE", root + "LICENSING.md", root + "THIRD_PARTY_NOTICES.md",
                root + "third_party/nanoem-pmm/LICENSE.MIT", root + "third_party/nanoem-pmm/LICENSE.md",
                root + "third_party/nanoem-pmm/LICENSE.MPL"];
            if (files.ContainsKey("Yukiori.Animation.dll"))
            {
                notices.Add(root + "third_party/saba/LICENCE.txt");
                notices.Add(root + "src/Yukiori.Animation/LICENSE.BabylonMmd.txt");
            }
            if (files.ContainsKey("Yukiori.Physics.Bullet.dll"))
            {
                notices.Add(root + "src/Yukiori.Physics.Bullet/LICENSE.BulletCredits.txt");
                notices.Add(root + "src/Yukiori.Physics.Bullet/GIMPACT-LICENSE-ZLIB.TXT");
            }
            if (files.ContainsKey("Yukiori.Rendering.D3D12.dll"))
            {
                notices.Add(root + "third_party/smaa/LICENSE.txt");
                notices.Add(root + "third_party/fsr1/LICENSE.txt");
                notices.Add(root + "third_party/fsr-api/LICENSE.md");
                notices.Add(root + "third_party/fsr-api/3rdpartynotice.md");
                notices.Add(root + "third_party/xess-api/LICENSE.txt");
                notices.Add(root + "third_party/xess-api/third-party-programs.txt");
                notices.Add(root + "third_party/nuget-notices/UP-10/LICENSE.txt");
                notices.Add(root + "third_party/nuget-notices/UP-13/LICENSE");
                notices.Add(root + "third_party/nuget-notices/UP-14/LICENSE");
            }
            foreach (var notice in notices)
            {
                if (files.ContainsKey(notice)) continue;
                Console.Error.WriteLine($"REJECT missing {notice}");
                return 20;
            }
            foreach (var (name, expected) in files)
            {
                var path = Path.Combine(Root, name);
                string? error = !File.Exists(path) ? "missing" : Hash(path) != expected ? "hash" : null;
                if (error is null) continue;
                Console.Error.WriteLine($"REJECT {error} {name}");
                return 20;
            }
            if (files.ContainsKey("dxc.exe"))
                Environment.SetEnvironmentVariable("MMD_DXC_PATH", Path.Combine(Root, "dxc.exe"));
            Console.WriteLine("START");
            RunAndObserve(files);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    // Keep optional types out of the JIT path until the complete deployment is verified.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunExample() => Example.Run();

    private static void RunAndObserve(Dictionary<string, string> files)
    {
        void Record(string path, Version? version)
        {
            string name = Path.GetRelativePath(Root, path).Replace('\\', '/');
            var key = files.Keys.SingleOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));
            if (key is null || Hash(path) != files[key])
                throw new InvalidOperationException($"Unexpected loaded image {name}");
            Console.WriteLine($"LOAD {key} {version?.ToString() ?? "native"} {files[key]}");
        }

        // A plugin can be collected before the final inventory. Observe its image at load time.
        void Loaded(object? sender, AssemblyLoadEventArgs args)
        {
            if (args.LoadedAssembly.IsCollectible)
                Record(args.LoadedAssembly.Location, args.LoadedAssembly.GetName().Version);
        }

        AppDomain.CurrentDomain.AssemblyLoad += Loaded;
        try { RunExample(); }
        finally { AppDomain.CurrentDomain.AssemblyLoad -= Loaded; }
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly == Assembly.GetExecutingAssembly() || assembly.IsCollectible) continue;
            if (assembly.IsDynamic) throw new InvalidOperationException("Unexpected dynamic assembly.");
            if (assembly.Location.StartsWith(RuntimeEnvironment.GetRuntimeDirectory(), StringComparison.OrdinalIgnoreCase))
                continue;
            Record(assembly.Location, assembly.GetName().Version);
        }
        using var process = Process.GetCurrentProcess();
        foreach (ProcessModule module in process.Modules)
        {
            string key = module.ModuleName.ToLowerInvariant();
            if (key.StartsWith("mmd_", StringComparison.Ordinal) || key is "dxcompiler.dll" or "dxil.dll")
                Record(module.FileName, null);
            if (!files.ContainsKey("dxc.exe") && key is "d3d12.dll" or "d3d11.dll" or "d3d9.dll")
                throw new InvalidOperationException($"Unexpected graphics module {key}");
        }
    }
}
