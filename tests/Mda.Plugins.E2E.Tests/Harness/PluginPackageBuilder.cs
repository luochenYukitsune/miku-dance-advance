// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mda.Plugins.E2E.Tests.Harness;

public sealed record PluginManifestDependencySpec(string Id, string MinimumVersion, string? MaximumVersion = null);

public sealed class PluginManifestSpec
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Version { get; init; } = "1.0.0";
    public required string EntryAssembly { get; init; }
    public required string EntryType { get; init; }
    public int ApiVersion { get; init; } = 3;
    public string MinimumHostVersion { get; init; } = "0.1.0";
    public IReadOnlyList<PluginManifestDependencySpec> Dependencies { get; init; } = [];
    public IReadOnlyList<string> Capabilities { get; init; } = [];
    public string? Description { get; init; }
    public string? Author { get; init; }
    public IReadOnlyList<string>? ProvidesStyles { get; init; }
    public IReadOnlyDictionary<string, string>? LocalizedNames { get; init; }
    public IReadOnlyDictionary<string, string>? LocalizedDescriptions { get; init; }
}

public static class PluginPackageBuilder
{
    private static readonly object CompilerToolchainCacheGate = new();
    private static readonly Dictionary<string, (string DotnetExe, string CscDll, string RefDir)> CachedCompilerToolchains =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    public static string SerializeManifest(PluginManifestSpec spec)
        => JsonSerializer.Serialize(new
        {
            spec.SchemaVersion,
            spec.Id,
            spec.Name,
            spec.Version,
            spec.EntryAssembly,
            spec.EntryType,
            spec.ApiVersion,
            spec.MinimumHostVersion,
            spec.Dependencies,
            spec.Capabilities,
            spec.Description,
            spec.Author,
            spec.ProvidesStyles,
            spec.LocalizedNames,
            spec.LocalizedDescriptions
        }, JsonOptions);

    public static string WriteManifest(string pluginDirectory, PluginManifestSpec spec)
    {
        Directory.CreateDirectory(pluginDirectory);
        string path = Path.Combine(pluginDirectory, "mda-plugin.json");
        File.WriteAllText(path, SerializeManifest(spec), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    public static async Task<string> CompilePluginAssemblyAsync(
        string outputDirectory,
        string assemblyName,
        string csharpSource,
        IEnumerable<string>? extraReferencePaths = null,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(outputDirectory);
        string sourcePath = Path.Combine(outputDirectory, assemblyName + ".cs");
        string outputDll = Path.Combine(outputDirectory, assemblyName + ".dll");
        await File.WriteAllTextAsync(sourcePath, csharpSource, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

        var (dotnetExe, cscDll, refDir) = ResolveCompilerToolchain();
        var rspLines = new List<string>
        {
            "-nologo",
            "-target:library",
            "-langversion:14.0",
            "-nullable:enable",
            "-optimize+",
            $"-out:\"{outputDll}\"",
            $"\"{sourcePath}\""
        };

        var addedRefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddRef(string dllPath)
        {
            string full = Path.GetFullPath(dllPath);
            string fileName = Path.GetFileName(full);
            if (File.Exists(full) && addedRefNames.Add(fileName))
                rspLines.Add($"-r:\"{full}\"");
        }

        foreach (string refDll in Directory.EnumerateFiles(refDir, "*.dll"))
            AddRef(refDll);

        string contractsDll = Path.Combine(AppContext.BaseDirectory, "Yukiori.Plugins.Contracts.dll");
        if (!File.Exists(contractsDll))
            contractsDll = typeof(Yukiori.Plugins.Contracts.IMdaPlugin).Assembly.Location;
        if (!File.Exists(contractsDll))
            throw new FileNotFoundException($"Yukiori.Plugins.Contracts.dll not found at '{contractsDll}'.");
        AddRef(contractsDll);

        string numericsVectors = Path.Combine(refDir, "System.Numerics.Vectors.dll");
        if (!File.Exists(numericsVectors))
            AddRef(typeof(System.Numerics.Vector3).Assembly.Location);

        if (extraReferencePaths is not null)
        {
            foreach (string extra in extraReferencePaths)
                AddRef(extra);
        }

        string rspPath = Path.Combine(outputDirectory, assemblyName + ".rsp");
        await File.WriteAllLinesAsync(rspPath, rspLines, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

        var psi = new ProcessStartInfo
        {
            FileName = dotnetExe,
            Arguments = $"exec \"{cscDll}\" @\"{rspPath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch dotnet csc.dll.");
        string stdout = await proc.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        string stderr = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        File.Delete(sourcePath);
        File.Delete(rspPath);

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"Dynamic plugin compilation failed (exit {proc.ExitCode}):\n{stdout}\n{stderr}");

        return outputDll;
    }

    public static async Task<string> BuildCompiledPluginDirectoryAsync(
        string pluginDirectory,
        PluginManifestSpec spec,
        string csharpSource,
        IEnumerable<string>? extraReferencePaths = null,
        CancellationToken cancellationToken = default)
    {
        string asmName = Path.GetFileNameWithoutExtension(spec.EntryAssembly);
        await CompilePluginAssemblyAsync(pluginDirectory, asmName, csharpSource, extraReferencePaths, cancellationToken)
            .ConfigureAwait(false);
        WriteManifest(pluginDirectory, spec);
        return pluginDirectory;
    }

    public static string CreateZipFromDirectory(string sourceDirectory, string destinationZipPath, string wrapperPrefix = "")
    {
        string? parent = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);

        using var archive = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create);
        foreach (string file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceDirectory, file).Replace('\\', '/');
            archive.CreateEntryFromFile(file, wrapperPrefix + rel);
        }
        return destinationZipPath;
    }

    public static string CreateZipWithExtraEntry(string baseDirectory, string destinationZipPath, string extraEntryName, string extraContent)
    {
        CreateZipFromDirectory(baseDirectory, destinationZipPath);
        using var archive = ZipFile.Open(destinationZipPath, ZipArchiveMode.Update);
        using var writer = new StreamWriter(archive.CreateEntry(extraEntryName).Open(), new UTF8Encoding(false));
        writer.Write(extraContent);
        return destinationZipPath;
    }

    public static string CreateZipWithSymlinkEntry(string baseDirectory, string destinationZipPath, string entryName = "linked.txt", string target = "../outside.txt")
    {
        CreateZipFromDirectory(baseDirectory, destinationZipPath);
        using var archive = ZipFile.Open(destinationZipPath, ZipArchiveMode.Update);
        var entry = archive.CreateEntry(entryName);
        entry.ExternalAttributes = unchecked((int)0xA1FF0000);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(target);
        return destinationZipPath;
    }

    public static string CreateZipWithEntryCount(string destinationZipPath, int entryCount)
    {
        string? parent = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        if (File.Exists(destinationZipPath))
            File.Delete(destinationZipPath);

        using var archive = ZipFile.Open(destinationZipPath, ZipArchiveMode.Create);
        for (int i = 0; i < entryCount; i++)
            archive.CreateEntry($"entry-{i}.txt");
        return destinationZipPath;
    }

    public static string CreateZipWithOversizedEntry(string baseDirectory, string destinationZipPath, string entryName, int byteCount)
    {
        CreateZipFromDirectory(baseDirectory, destinationZipPath);
        using var archive = ZipFile.Open(destinationZipPath, ZipArchiveMode.Update);
        using var stream = archive.CreateEntry(entryName, CompressionLevel.Fastest).Open();
        byte[] chunk = new byte[Math.Min(1024 * 1024, byteCount)];
        int remaining = byteCount;
        while (remaining > 0)
        {
            int write = Math.Min(remaining, chunk.Length);
            stream.Write(chunk, 0, write);
            remaining -= write;
        }
        return destinationZipPath;
    }

    public static string CopyStagedPlugin(string stageSubdir, string pluginId, string destinationPluginsRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stageSubdir);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPluginsRoot);

        string sourceDir = Path.Combine(AppContext.BaseDirectory, stageSubdir, pluginId);
        if (!Directory.Exists(sourceDir))
            throw new DirectoryNotFoundException($"Staged plugin directory not found at '{sourceDir}'.");

        string destDir = Path.Combine(destinationPluginsRoot, pluginId);
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(sourceDir, file);
            string target = Path.Combine(destDir, rel);
            string? targetParent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(targetParent))
                Directory.CreateDirectory(targetParent);
            File.Copy(file, target, overwrite: true);
        }
        return destDir;
    }

    internal static (string DotnetExe, string CscDll, string RefDir) ResolveCompilerToolchain()
    {
        string? configuredDotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        string cacheKey = string.IsNullOrWhiteSpace(configuredDotnetRoot) ? string.Empty : configuredDotnetRoot;
        lock (CompilerToolchainCacheGate)
        {
            if (CachedCompilerToolchains.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            var resolved = ResolveCompilerToolchainCore(configuredDotnetRoot);
            CachedCompilerToolchains[cacheKey] = resolved;
            return resolved;
        }
    }

    private static (string DotnetExe, string CscDll, string RefDir) ResolveCompilerToolchainCore(string? configuredDotnetRoot)
    {
        string dotnetExeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? dotnetRoot = configuredDotnetRoot;
        if (string.IsNullOrWhiteSpace(dotnetRoot) || !Directory.Exists(Path.Combine(dotnetRoot, "sdk")))
        {
            dotnetRoot = null;
        }

        if (string.IsNullOrWhiteSpace(dotnetRoot) && Environment.ProcessPath is { } procPath)
        {
            string? dir = Path.GetDirectoryName(procPath);
            if (!string.IsNullOrEmpty(dir)
                && File.Exists(Path.Combine(dir, dotnetExeName))
                && Directory.Exists(Path.Combine(dir, "sdk")))
            {
                dotnetRoot = dir;
            }
        }

        if (string.IsNullOrWhiteSpace(dotnetRoot))
        {
            string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            string? candidate = Directory.GetParent(runtimeDir)?.Parent?.Parent?.FullName;
            if (!string.IsNullOrEmpty(candidate) && Directory.Exists(Path.Combine(candidate, "sdk")))
            {
                dotnetRoot = candidate;
            }
        }

        if (string.IsNullOrWhiteSpace(dotnetRoot))
        {
            throw new DirectoryNotFoundException("Unable to locate DOTNET_ROOT for Roslyn csc.dll.");
        }

        string dotnetExe = Path.Combine(dotnetRoot, dotnetExeName);
        string sdkRoot = Path.Combine(dotnetRoot, "sdk");
        IEnumerable<string> cscCandidates = EnumerateTopLevelToolchainPaths(
            sdkRoot,
            static versionDir => Path.Combine(versionDir, "Roslyn", "bincore", "csc.dll"),
            File.Exists);
        string cscDll = SelectHighestToolchainPath(sdkRoot, cscCandidates)
            ?? throw new FileNotFoundException($"csc.dll not found under '{sdkRoot}'.");

        string refBase = Path.Combine(dotnetRoot, "packs", "Microsoft.NETCore.App.Ref");
        if (!Directory.Exists(refBase))
        {
            throw new DirectoryNotFoundException(
                $"Microsoft.NETCore.App.Ref net10.0 not found under '{refBase}'.");
        }

        IEnumerable<string> refDirCandidates = EnumerateTopLevelToolchainPaths(
            refBase,
            static versionDir => Path.Combine(versionDir, "ref", "net10.0"),
            Directory.Exists);
        string refDir = SelectHighestToolchainPath(refBase, refDirCandidates)
            ?? throw new DirectoryNotFoundException(
                $"Microsoft.NETCore.App.Ref net10.0 not found under '{refBase}'.");

        return (dotnetExe, cscDll, refDir);
    }

    private static IEnumerable<string> EnumerateTopLevelToolchainPaths(
        string rootDirectory,
        Func<string, string> buildCandidatePath,
        Func<string, bool> candidateExists)
    {
        foreach (string versionDirectory in Directory.EnumerateDirectories(rootDirectory))
        {
            string candidatePath = buildCandidatePath(versionDirectory);
            if (candidateExists(candidatePath))
            {
                yield return candidatePath;
            }
        }
    }

    private static string? SelectHighestToolchainPath(string root, IEnumerable<string> candidates)
    {
        return candidates
            .Select(path => (Path: path, Key: ParseVersionSortKey(root, path)))
            .OrderByDescending(static item => item.Key.MatchesRuntimeMajor)
            .ThenByDescending(static item => item.Key.NumericVersion)
            .ThenByDescending(static item => item.Key.IsStable)
            .ThenByDescending(static item => item.Key.FolderName, StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(static item => item.Path, StringComparer.OrdinalIgnoreCase)
            .Select(static item => item.Path)
            .FirstOrDefault();
    }

    private static (bool MatchesRuntimeMajor, Version NumericVersion, bool IsStable, string FolderName) ParseVersionSortKey(
        string root,
        string candidatePath)
    {
        string relative = Path.GetRelativePath(root, candidatePath);
        int sep = relative.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        string folder = sep >= 0 ? relative[..sep] : relative;
        int dash = folder.IndexOf('-');
        string numericPart = dash >= 0 ? folder[..dash] : folder;
        Version version = Version.TryParse(numericPart, out var parsed) ? parsed : new Version(0, 0);
        return (version.Major == Environment.Version.Major, version, dash < 0, folder);
    }
}
