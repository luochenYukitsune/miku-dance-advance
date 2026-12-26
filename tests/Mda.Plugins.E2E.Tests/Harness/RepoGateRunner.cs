// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput.D3D12;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Harness;

public sealed record SourceIndexVerificationResult(
    int ExpectedFileCount,
    int IndexedFileCount,
    IReadOnlyList<string> CoverageMissing,
    IReadOnlyList<string> CoverageExtra,
    IReadOnlyList<string> MissingFromIndex,
    IReadOnlyList<string> ExtraInIndex,
    IReadOnlyList<string> MismatchedHashes)
{
    public bool IsInSync =>
        CoverageMissing.Count == 0
        && CoverageExtra.Count == 0
        && MissingFromIndex.Count == 0
        && ExtraInIndex.Count == 0
        && MismatchedHashes.Count == 0;
}

public static class RepoGateRunner
{
    public static string FindRepoRoot() => FindRepoRootCore();

    private static string FindRepoRootCore([CallerFilePath] string callerFile = "")
    {
        var seeds = new[]
        {
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory(),
            Path.GetDirectoryName(callerFile) ?? string.Empty
        };
        foreach (string seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed))
                continue;
            var dir = new DirectoryInfo(seed);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Yukiori.slnx")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing Yukiori.slnx.");
    }

    public static string ResolveAppOutputDirectory(string? configuration = null)
    {
        string repoRoot = FindRepoRoot();
        var configs = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuration))
        {
            configs.Add(configuration);
        }
        else
        {
            string baseNormalized = AppContext.BaseDirectory.Replace('\\', '/');
            if (baseNormalized.Contains("/Debug/", StringComparison.OrdinalIgnoreCase))
            {
                configs.Add("Debug");
                configs.Add("Release");
            }
            else
            {
                configs.Add("Release");
                configs.Add("Debug");
            }
        }

        var cacheRoots = new List<string>();
        if (Environment.GetEnvironmentVariable("ModernCacheRoot") is { Length: > 0 } envCache)
            cacheRoots.Add(envCache);

        var inferredCache = TryInferCacheRootFromBaseDirectory();
        if (!string.IsNullOrWhiteSpace(inferredCache))
            cacheRoots.Add(inferredCache);

        cacheRoots.Add(Path.GetFullPath(Path.Combine(repoRoot, "..", ".dev-cache", "modern-dotnet")));
        cacheRoots.Add(Path.GetFullPath(Path.Combine(repoRoot, "..", ".dev-cache", "plugin-api2")));

        var candidates = new List<string>();
        foreach (string root in cacheRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (string cfg in configs)
                candidates.Add(Path.Combine(root, "bin", "Mda.App", cfg, "net10.0"));
        }

        foreach (string cfg in configs)
            candidates.Add(Path.Combine(repoRoot, "src", "Mda.App", "bin", cfg, "net10.0"));

        candidates.Add(AppContext.BaseDirectory);

        foreach (string dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, "Mda.App.dll"))
                && File.Exists(Path.Combine(dir, "Mda.App.runtimeconfig.json")))
            {
                return dir;
            }
        }

        throw new DirectoryNotFoundException(
            $"Could not locate built Mda.App output directory with Mda.App.runtimeconfig.json. Probed: {string.Join("; ", candidates)}");
    }

    private static string? TryInferCacheRootFromBaseDirectory()
    {
        string normalized = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dir = new DirectoryInfo(normalized);
        while (dir is not null)
        {
            if (string.Equals(dir.Name, "bin", StringComparison.OrdinalIgnoreCase) && dir.Parent is not null)
                return dir.Parent.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    public static SourceIndexVerificationResult InspectSourceIndex(bool verifyHashes = true)
    {
        string repoRoot = FindRepoRoot();
        string indexPath = Path.Combine(repoRoot, "src", "SOURCE_INDEX.json");
        Assert.True(File.Exists(indexPath), $"SOURCE_INDEX.json not found at '{indexPath}'.");

        using var stream = File.OpenRead(indexPath);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;

        var coverageMissing = new List<string>();
        var coverageExtra = new List<string>();
        if (root.TryGetProperty("coverage", out var coverage))
        {
            if (coverage.TryGetProperty("missing", out var missingArr) && missingArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in missingArr.EnumerateArray())
                    coverageMissing.Add(item.GetString() ?? string.Empty);
            }
            if (coverage.TryGetProperty("extra", out var extraArr) && extraArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in extraArr.EnumerateArray())
                    coverageExtra.Add(item.GetString() ?? string.Empty);
            }
        }

        var diskFiles = EnumerateTrackedSourceFiles(repoRoot);
        var diskSet = new HashSet<string>(diskFiles, StringComparer.Ordinal);
        var indexed = new Dictionary<string, (long Bytes, string Sha256)>(StringComparer.Ordinal);
        foreach (var entry in root.GetProperty("files").EnumerateArray())
        {
            string relPath = entry.GetProperty("path").GetString() ?? string.Empty;
            long bytes = entry.GetProperty("bytes").GetInt64();
            string sha = entry.GetProperty("sha256").GetString() ?? string.Empty;
            indexed[relPath] = (bytes, sha);
        }

        var missingFromIndex = diskFiles.Where(p => !indexed.ContainsKey(p)).ToArray();
        var extraInIndex = indexed.Keys.Where(p => !diskSet.Contains(p)).OrderBy(static p => p, StringComparer.Ordinal).ToArray();
        var mismatchedHashes = new List<string>();

        if (verifyHashes)
        {
            foreach (string relPath in diskFiles)
            {
                if (!indexed.TryGetValue(relPath, out var recorded))
                    continue;

                string fullPath = Path.Combine(repoRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
                var info = new FileInfo(fullPath);
                byte[] hashBytes = SHA256.HashData(File.ReadAllBytes(fullPath));
                string actualSha = Convert.ToHexStringLower(hashBytes);
                if (info.Length != recorded.Bytes
                    || !string.Equals(actualSha, recorded.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    mismatchedHashes.Add(relPath);
                }
            }
        }

        return new SourceIndexVerificationResult(
            diskFiles.Count,
            indexed.Count,
            coverageMissing,
            coverageExtra,
            missingFromIndex,
            extraInIndex,
            mismatchedHashes);
    }

    public static void VerifySourceIndex(bool verifyHashes = true)
    {
        var result = InspectSourceIndex(verifyHashes);
        Assert.True(result.CoverageMissing.Count == 0,
            $"SOURCE_INDEX.json coverage.missing is non-empty: {string.Join(", ", result.CoverageMissing)}");
        Assert.True(result.CoverageExtra.Count == 0,
            $"SOURCE_INDEX.json coverage.extra is non-empty: {string.Join(", ", result.CoverageExtra)}");
        Assert.True(result.MissingFromIndex.Count == 0,
            $"Files missing from SOURCE_INDEX.json: {string.Join(", ", result.MissingFromIndex)}");
        Assert.True(result.ExtraInIndex.Count == 0,
            $"Stale entries in SOURCE_INDEX.json: {string.Join(", ", result.ExtraInIndex)}");
        Assert.True(result.MismatchedHashes.Count == 0,
            $"Hash/size mismatches in SOURCE_INDEX.json: {string.Join(", ", result.MismatchedHashes)}");
    }

    private static IReadOnlyList<string> EnumerateTrackedSourceFiles(string repoRoot)
    {
        var results = new List<string>();
        foreach (string topDir in new[] { "src", "tests", "tools", "examples" })
        {
            string rootPath = Path.Combine(repoRoot, topDir);
            if (!Directory.Exists(rootPath))
                continue;

            var pending = new Stack<string>();
            pending.Push(rootPath);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                foreach (string subDir in Directory.EnumerateDirectories(current))
                {
                    string name = Path.GetFileName(subDir);
                    if (name.StartsWith('.')
                        || string.Equals(name, "bin", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "obj", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string relDir = Path.GetRelativePath(repoRoot, subDir).Replace('\\', '/');
                    if (string.Equals(relDir, "tools/perf", StringComparison.OrdinalIgnoreCase)
                        || relDir.StartsWith("tools/perf/", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    pending.Push(subDir);
                }

                foreach (string file in Directory.EnumerateFiles(current))
                {
                    string ext = Path.GetExtension(file);
                    if (!string.Equals(ext, ".cs", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(ext, ".csproj", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                    if (rel.StartsWith("tools/perf/", StringComparison.OrdinalIgnoreCase))
                        continue;
                    results.Add(rel);
                }
            }
        }

        results.Sort(StringComparer.Ordinal);
        return results;
    }

    public static bool IsConcretePluginAssemblyName(string name)
        => name.StartsWith("Mda.StylePlugin.", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("Mda.CustomStylePlugin", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("Mda.HelloPlugin", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("Mda.ShowcasePlugin", StringComparison.OrdinalIgnoreCase);

    internal static bool IsProductAssembly(string name)
        => name.StartsWith("Mda.", StringComparison.Ordinal)
           || name.StartsWith("Yukiori.", StringComparison.Ordinal)
           || name.StartsWith("Mmd.Modern.", StringComparison.Ordinal);

    private static bool IsRenderer(string name)
        => name.StartsWith("Mda.Rendering", StringComparison.Ordinal)
           || name.StartsWith("Yukiori.Rendering", StringComparison.Ordinal)
           || name.StartsWith("Mmd.Modern.Rendering", StringComparison.Ordinal);

    private static bool IsViewOutput(string name)
        => name.StartsWith("Yukiori.ViewOutput", StringComparison.Ordinal)
           || name.StartsWith("Mda.ViewOutput", StringComparison.Ordinal)
           || name.StartsWith("Mmd.Modern.ViewOutput", StringComparison.Ordinal);

    public static bool IsForbiddenPluginOrHostAssembly(string name)
        => name.StartsWith("Yukiori.Plugins", StringComparison.Ordinal)
           || string.Equals(name, "Mda.App", StringComparison.Ordinal)
           || IsConcretePluginAssemblyName(name);

    public static void VerifyCoreNeutrality()
    {
        var coreAssembly = typeof(SceneSnapshot).Assembly;
        var visited = WalkModernClosure(coreAssembly);
        foreach (string asmName in visited)
        {
            Assert.False(IsForbiddenPluginOrHostAssembly(asmName),
                $"Yukiori.Core closure must not include '{asmName}'.");
            Assert.False(IsRenderer(asmName),
                $"Yukiori.Core closure must not include rendering assembly '{asmName}'.");
            Assert.False(IsViewOutput(asmName),
                $"Yukiori.Core closure must not include ViewOutput assembly '{asmName}'.");
        }

        foreach (var reference in coreAssembly.GetReferencedAssemblies())
        {
            string refName = reference.Name ?? "";
            Assert.False(
                IsForbiddenPluginOrHostAssembly(refName)
                || IsRenderer(refName)
                || IsViewOutput(refName)
                || refName.StartsWith("Vortice", StringComparison.Ordinal)
                || refName.StartsWith("Avalonia", StringComparison.Ordinal),
                $"Yukiori.Core must not reference '{refName}'.");
        }

        AssertExportedSignaturesExclude(coreAssembly, static asm =>
            IsForbiddenPluginOrHostAssembly(asm)
            || IsRenderer(asm)
            || IsViewOutput(asm)
            || asm.StartsWith("Vortice", StringComparison.Ordinal)
            || asm.StartsWith("Avalonia", StringComparison.Ordinal));
    }

    public static void VerifyD3D12RenderingDecoupling()
    {
        var d3d12Assembly = typeof(D3D12FrameSession).Assembly;
        var visited = WalkModernClosure(d3d12Assembly);
        Assert.Contains("Yukiori.Rendering.D3D12", visited);

        foreach (string asmName in visited)
        {
            Assert.False(IsForbiddenPluginOrHostAssembly(asmName),
                $"Yukiori.Rendering.D3D12 closure must not reference '{asmName}'.");
        }

        AssertExportedSignaturesExclude(d3d12Assembly, IsForbiddenPluginOrHostAssembly);
    }

    public static void VerifyD3D12ViewOutputBoundary()
    {
        var viewRefs = typeof(D3D12ViewRenderer).Assembly
            .GetReferencedAssemblies()
            .Select(static a => a.Name ?? "")
            .ToArray();

        Assert.Contains("Yukiori.Plugins.Contracts", viewRefs);
        Assert.DoesNotContain("Yukiori.Plugins", viewRefs);
        Assert.DoesNotContain("Mda.App", viewRefs);
        Assert.DoesNotContain(viewRefs, IsConcretePluginAssemblyName);
    }

    public static void VerifyClassicIsolation()
    {
        var classicRendering = typeof(D3D9SurfaceIsolation).Assembly;
        var classicViewOutput = typeof(D3D9ClassicProjectStore).Assembly;

        foreach (var asm in new[] { classicRendering, classicViewOutput })
        {
            var closure = WalkModernClosure(asm);
            foreach (string name in closure)
            {
                Assert.False(IsForbiddenPluginOrHostAssembly(name),
                    $"Classic assembly '{asm.GetName().Name}' closure must not include '{name}'.");
                Assert.False(name.Contains("D3D12", StringComparison.OrdinalIgnoreCase),
                    $"Classic assembly '{asm.GetName().Name}' closure must not include D3D12 assembly '{name}'.");
            }
        }
    }

    public static void VerifyAppDepsJsonZeroPluginCoupling(string? appDepsPath = null)
    {
        appDepsPath ??= Path.Combine(AppContext.BaseDirectory, "Mda.App.deps.json");
        Assert.True(File.Exists(appDepsPath), $"Expected Mda.App.deps.json at '{appDepsPath}'.");

        using var stream = File.OpenRead(appDepsPath);
        using var deps = JsonDocument.Parse(stream);
        if (deps.RootElement.TryGetProperty("libraries", out var libraries))
        {
            foreach (var lib in libraries.EnumerateObject())
                Assert.False(IsConcretePluginAssemblyName(lib.Name),
                    $"Mda.App.deps.json must not reference plugin library '{lib.Name}'.");
        }
        if (deps.RootElement.TryGetProperty("targets", out var targets))
        {
            foreach (var target in targets.EnumerateObject())
            {
                foreach (var entry in target.Value.EnumerateObject())
                    Assert.False(IsConcretePluginAssemblyName(entry.Name),
                        $"Mda.App.deps.json target '{target.Name}' must not reference '{entry.Name}'.");
            }
        }
    }

    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunCheckLocalizationAsync(CancellationToken cancellationToken = default)
    {
        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, "scripts", "check-localization.py");
        return await RunProcessAsync("python", $"\"{scriptPath}\"", repoRoot, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunVerifyBundledPluginsAsync(
        string appDirectory,
        bool skipRuntimeLoad = false,
        string? workDirectory = null,
        CancellationToken cancellationToken = default)
    {
        string repoRoot = FindRepoRoot();
        string scriptPath = Path.Combine(repoRoot, "scripts", "verify-bundled-plugins.ps1");
        string args = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" -AppDirectory \"{appDirectory}\"";
        if (skipRuntimeLoad)
            args += " -SkipRuntimeLoad";
        if (!string.IsNullOrWhiteSpace(workDirectory))
            args += $" -WorkDirectory \"{workDirectory}\"";
        return await RunProcessAsync("powershell", args, repoRoot, cancellationToken).ConfigureAwait(false);
    }

    public static void VerifyBundledStylePluginContractsOnly(string? pluginsDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(pluginsDirectory))
        {
            string basePlugins = Path.Combine(AppContext.BaseDirectory, "plugins");
            try
            {
                string appPlugins = Path.Combine(ResolveAppOutputDirectory(), "plugins");
                pluginsDirectory = Directory.Exists(appPlugins) ? appPlugins : basePlugins;
            }
            catch (DirectoryNotFoundException)
            {
                pluginsDirectory = basePlugins;
            }
        }

        Assert.True(Directory.Exists(pluginsDirectory), $"Expected bundled plugins directory at '{pluginsDirectory}'.");
        string[] strayPdbs = Directory.EnumerateFiles(pluginsDirectory, "*.pdb", SearchOption.AllDirectories).ToArray();
        Assert.True(strayPdbs.Length == 0, $"Bundled plugins must not contain '.pdb' files, found: {string.Join(", ", strayPdbs)}");
        string[] duplicateContracts = Directory.EnumerateFiles(pluginsDirectory, "Yukiori.Plugins.Contracts.dll", SearchOption.AllDirectories).ToArray();
        Assert.True(duplicateContracts.Length == 0, $"Bundled plugins must not duplicate 'Yukiori.Plugins.Contracts.dll', found: {string.Join(", ", duplicateContracts)}");

        string[] actualEntries = Directory.EnumerateFileSystemEntries(pluginsDirectory)
            .OrderBy(static p => p, StringComparer.Ordinal)
            .ToArray();
        foreach (string entry in actualEntries)
        {
            Assert.True(Directory.Exists(entry), $"Unexpected non-directory entry in plugins root: '{entry}'.");
        }

        string[] actualDirs = actualEntries
            .Select(Path.GetFileName)
            .Where(static n => !string.IsNullOrEmpty(n))
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray()!;

        string[] expectedDirs = ["mda.style.endfield", "mda.style.star-rail", "mda.style.wuthering-waves"];
        Assert.True(actualDirs.SequenceEqual(expectedDirs, StringComparer.Ordinal),
            $"Bundled plugin directories mismatch. Expected [{string.Join(", ", expectedDirs)}], found [{string.Join(", ", actualDirs)}].");

        var expectedPlugins = new (string PluginId, string EntryAssembly, string StyleId)[]
        {
            ("mda.style.endfield", "Mda.StylePlugin.Endfield.dll", "endfield"),
            ("mda.style.star-rail", "Mda.StylePlugin.StarRail.dll", "star-rail"),
            ("mda.style.wuthering-waves", "Mda.StylePlugin.WutheringWaves.dll", "wuthering-waves")
        };

        foreach (var (pluginId, entryAssembly, styleId) in expectedPlugins)
        {
            string pluginDir = Path.Combine(pluginsDirectory, pluginId);
            string manifestPath = Path.Combine(pluginDir, "mda-plugin.json");
            Assert.True(File.Exists(manifestPath), $"Missing manifest '{manifestPath}'.");

            using (var stream = File.OpenRead(manifestPath))
            using (var doc = JsonDocument.Parse(stream))
            {
                var root = doc.RootElement;
                Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
                Assert.Equal(3, root.GetProperty("apiVersion").GetInt32());
                Assert.Equal(pluginId, root.GetProperty("id").GetString());
                Assert.Equal(entryAssembly, root.GetProperty("entryAssembly").GetString());
                Assert.True(
                    root.TryGetProperty("entryType", out var entryTypeProp)
                    && entryTypeProp.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(entryTypeProp.GetString()),
                    $"Missing or empty 'entryType' in '{manifestPath}'.");

                var caps = root.GetProperty("capabilities").EnumerateArray().Select(static e => e.GetString()).ToArray();
                Assert.Contains("rendering.styles", caps);

                var styles = root.GetProperty("providesStyles").EnumerateArray().Select(static e => e.GetString() ?? string.Empty).ToArray();
                Assert.Equal(new[] { styleId }, styles);
            }

            string dllPath = Path.Combine(pluginDir, entryAssembly);
            Assert.True(File.Exists(dllPath), $"Missing plugin assembly '{dllPath}'.");

            string selfPrefix = Path.GetFileNameWithoutExtension(entryAssembly);
            string depsPath = Path.ChangeExtension(dllPath, ".deps.json");
            if (File.Exists(depsPath))
            {
                using var depsStream = File.OpenRead(depsPath);
                using var depsDoc = JsonDocument.Parse(depsStream);
                if (depsDoc.RootElement.TryGetProperty("libraries", out var libraries))
                {
                    foreach (var lib in libraries.EnumerateObject())
                        AssertIsolatedDependencyName(lib.Name, selfPrefix, pluginId, "libraries");
                }
                if (depsDoc.RootElement.TryGetProperty("targets", out var targets))
                {
                    foreach (var target in targets.EnumerateObject())
                    {
                        foreach (var entry in target.Value.EnumerateObject())
                            AssertIsolatedDependencyName(entry.Name, selfPrefix, pluginId, $"targets/{target.Name}");
                    }
                }
            }

            var alc = new PluginInspectLoadContext(pluginDir);
            try
            {
                var asm = alc.LoadFromAssemblyPath(Path.GetFullPath(dllPath));
                var refs = asm.GetReferencedAssemblies();
                var contractsRef = Assert.Single(refs, static r => string.Equals(r.Name, "Yukiori.Plugins.Contracts", StringComparison.Ordinal));
                Assert.Equal(new Version(4, 0, 0, 0), contractsRef.Version);

                string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
                var bclAllowlist = new HashSet<string>(
                    Directory.EnumerateFiles(runtimeDir, "*.dll")
                        .Select(static p => Path.GetFileNameWithoutExtension(p)),
                    StringComparer.Ordinal)
                {
                    "System",
                    "mscorlib",
                    "netstandard",
                    "Microsoft.CSharp"
                };

                foreach (var r in refs)
                {
                    string refName = r.Name ?? string.Empty;
                    bool allowed = string.Equals(refName, "Yukiori.Plugins.Contracts", StringComparison.Ordinal)
                        || bclAllowlist.Contains(refName);
                    Assert.True(allowed, $"Bundled plugin '{pluginId}' must only reference Contracts + target framework BCL, found '{refName}'.");
                }
            }
            finally
            {
                alc.Unload();
            }
        }

        static void AssertIsolatedDependencyName(string name, string selfPrefix, string pluginId, string section)
        {
            if (string.Equals(name, selfPrefix, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(selfPrefix + "/", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            Assert.False(
                name.StartsWith("Mda.StylePlugin.", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Mda.App", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Yukiori.Plugins", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Yukiori.Plugins/", StringComparison.OrdinalIgnoreCase),
                $"Bundled plugin '{pluginId}' {section} contains forbidden dependency '{name}'.");
        }
    }

    private sealed class PluginInspectLoadContext(string pluginDir) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, "Yukiori.Plugins.Contracts", StringComparison.Ordinal))
            {
                string contractsPath = Path.Combine(AppContext.BaseDirectory, "Yukiori.Plugins.Contracts.dll");
                if (File.Exists(contractsPath))
                    return LoadFromAssemblyPath(contractsPath);
            }
            string candidate = Path.Combine(pluginDir, (assemblyName.Name ?? string.Empty) + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }

    private static HashSet<string> WalkModernClosure(Assembly root)
    {
        var pending = new Queue<Assembly>([root]);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var assembly = pending.Dequeue();
            string name = assembly.GetName().Name ?? "";
            if (!visited.Add(name))
                continue;

            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                string refName = reference.Name ?? "";
                if (IsForbiddenPluginOrHostAssembly(refName))
                    visited.Add(refName);
                else if (IsProductAssembly(refName))
                    pending.Enqueue(Assembly.Load(reference));
            }
        }
        return visited;
    }

    private static void AssertExportedSignaturesExclude(Assembly assembly, Func<string, bool> isForbiddenAssembly)
    {
        foreach (var type in assembly.GetExportedTypes())
        {
            CheckType(type, isForbiddenAssembly);
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                CheckType(method.ReturnType, isForbiddenAssembly);
                foreach (var param in method.GetParameters())
                    CheckType(param.ParameterType, isForbiddenAssembly);
            }
            foreach (var ctor in type.GetConstructors())
            {
                foreach (var param in ctor.GetParameters())
                    CheckType(param.ParameterType, isForbiddenAssembly);
            }
            foreach (var prop in type.GetProperties())
                CheckType(prop.PropertyType, isForbiddenAssembly);
            foreach (var field in type.GetFields())
                CheckType(field.FieldType, isForbiddenAssembly);
        }

        static void CheckType(Type type, Func<string, bool> isForbidden)
        {
            string asmName = type.Assembly.GetName().Name ?? "";
            Assert.False(isForbidden(asmName),
                $"Public type '{type.FullName}' leaks forbidden assembly '{asmName}'.");
            if (type.HasElementType && type.GetElementType() is { } elem)
                CheckType(elem, isForbidden);
            if (type.IsGenericType)
            {
                foreach (var arg in type.GetGenericArguments())
                    CheckType(arg, isForbidden);
            }
        }
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunProcessAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }
}
