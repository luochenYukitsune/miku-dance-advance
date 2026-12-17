// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Mda.App;
using Yukiori.ViewOutput;

/// <summary>Both probes consume the view host's successfully initialized quality IDs, not native SDK values.</summary>
internal sealed record EditorRuntimeProbePlan(ViewXeSsQuality[] XeSs, ViewDlssQuality[] Dlss)
{
    public static EditorRuntimeProbePlan Create(EditorPreviewCapabilities snapshot, int width, int height, IEnumerable<string> required)
    {
        if (snapshot.DeviceUnavailableReason is not null || string.IsNullOrWhiteSpace(snapshot.AdapterName))
            throw new InvalidOperationException($"D3D12 device unavailable: {snapshot.DeviceUnavailableReason ?? "missing adapter"}");
        if (snapshot.QueryWidth != width || snapshot.QueryHeight != height)
            throw new InvalidOperationException($"Expected {width}x{height} capabilities, got {snapshot.QueryWidth}x{snapshot.QueryHeight}.");
        foreach (string provider in required)
        {
            bool available = provider.ToLowerInvariant() switch
            {
                "fsr" => snapshot.FsrAvailable,
                "xess" => snapshot.XeSsAvailable,
                "dlss" => snapshot.DlssAvailable,
                _ => throw new ArgumentException($"Unknown required provider {provider}")
            };
            if (!available) throw new InvalidOperationException($"Required {provider} failed device initialization.");
        }
        return new(
            Select(snapshot.XeSs, ViewXeSsQuality.Quality, ViewXeSsQuality.NativeAa),
            Select(snapshot.Dlss, ViewDlssQuality.Quality, ViewDlssQuality.NativeAa));
    }

    private static T[] Select<T>(ViewTemporalUpscalerProbeResult? result, T preferred, T nativeAa) where T : struct, Enum
    {
        if (result?.SupportedQualities is not { } ids || result.Available != (ids.Count > 0))
            throw new InvalidOperationException($"Missing or inconsistent {typeof(T).Name} initialization results.");
        if (!result.Available) return [];
        foreach (int id in ids)
            if (!Enum.IsDefined(typeof(T), id))
                throw new InvalidOperationException($"Unknown {typeof(T).Name} ID {id}.");
        T primary = ids.Contains(Convert.ToInt32(preferred)) ? preferred : (T)Enum.ToObject(typeof(T), ids[0]);
        return !primary.Equals(nativeAa) && ids.Contains(Convert.ToInt32(nativeAa)) ? [primary, nativeAa] : [primary];
    }
}

/// <summary>Collect by identity before checking paths, so an unexpected load cannot disappear from the report.</summary>
internal sealed record EditorProductAssembly(string Name, string Identity, string Location, string Sha256)
{
    private static readonly string[] Required = ["Mda.App", "Yukiori.ViewOutput", "Yukiori.Rendering.D3D12"];

    internal static bool IsProduct(string? name) => name is not null &&
        (name.StartsWith("Mda.", StringComparison.Ordinal) || name.StartsWith("Yukiori.", StringComparison.Ordinal));

    // Resolve the managed references even for paths-only runs. This does not initialize a device.
    internal static Assembly[] ResolveRequired() => Required.Select(Assembly.Load).ToArray();

    // Published probes own their process. Capture every product assembly, including private contexts.
    internal static EditorProductAssembly[] Capture() => Capture(AppDomain.CurrentDomain.GetAssemblies());

    internal static EditorProductAssembly[] Capture(IEnumerable<Assembly> assemblies)
    {
        return assemblies
            .Where(a => IsProduct(a.GetName().Name))
            .OrderBy(a => a.FullName, StringComparer.Ordinal)
            .Select(a =>
            {
                string path = Path.GetFullPath(a.Location);
                using var stream = File.OpenRead(path);
                return new EditorProductAssembly(a.GetName().Name!, a.FullName!, path, Convert.ToHexStringLower(SHA256.HashData(stream)));
            }).ToArray();
    }

    internal static Dictionary<string, string> ReadManifest(string root, string manifestPath)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.RootElement.EnumerateArray())
        {
            string relative = file.GetProperty("path").GetString()!;
            string path = Path.GetFullPath(relative, root);
            if (Path.IsPathRooted(relative) || !path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Product manifest contains a path outside the published copy.");
            hashes.Add(path, file.GetProperty("sha256").GetString()!);
        }
        return hashes;
    }

    internal string ExpectedPath(string root)
    {
        string file = Name + ".dll";
        if (Name.StartsWith("Mda.StylePlugin.", StringComparison.Ordinal)
            && Location.StartsWith(Path.Combine(root, "plugins") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return Path.Combine(Path.GetDirectoryName(Location)!, file);
        return Path.Combine(root, file);
    }

    internal static void Verify(EditorProductAssembly[] loaded, string root, IReadOnlyDictionary<string, string>? hashes)
    {
        foreach (string name in Required)
            if (!loaded.Any(a => a.Name == name))
                throw new InvalidOperationException("Missing product assembly: " + name);
        foreach (var item in loaded)
        {
            string expected = item.ExpectedPath(root);
            if (!item.Location.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Unexpected path for {item.Name}: {item.Location}, expected {expected}");
            if (hashes is not null && (!hashes.TryGetValue(expected, out string? hash) || !item.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Missing or mismatched published SHA256: " + item.Name);
        }
    }
}
