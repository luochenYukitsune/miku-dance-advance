namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Resolves writable runtime locations without creating directories or changing process state.</summary>
internal static class D3D12RuntimePaths
{
    internal static string ResolveDxcCacheDirectory(string? cacheDirectory, string? environmentCacheDirectory,
        string? workspaceRoot, string? localApplicationData)
    {
        if (cacheDirectory is not null) return Path.GetFullPath(cacheDirectory);
        if (environmentCacheDirectory is not null) return Path.GetFullPath(environmentCacheDirectory);
        if (workspaceRoot is not null)
            return Path.GetFullPath(Path.Combine(workspaceRoot, ".dev-cache", "modern-dotnet", "dxc-compute"));
        return Path.Combine(LocalDataRoot(localApplicationData, "MMD_DXC_CACHE"), "Dxc");
    }

    internal static string ResolveFxcCacheDirectory(string? cacheDirectory, string? environmentCacheDirectory,
        string? workspaceRoot, string? localApplicationData)
        => Path.Combine(ResolveDxcCacheDirectory(cacheDirectory, environmentCacheDirectory, workspaceRoot, localApplicationData), "Fxc");

    internal static string ResolvePsoCacheDirectory(string? cacheDirectory, string? environmentCacheDirectory,
        string? workspaceRoot, string? localApplicationData)
        => Path.Combine(ResolveDxcCacheDirectory(cacheDirectory, environmentCacheDirectory, workspaceRoot, localApplicationData), "Pso");

    internal static string? FindWorkspaceRoot()
        => FindWorkspaceRoot([Environment.CurrentDirectory, AppContext.BaseDirectory]);

    internal static string? FindWorkspaceRoot(IEnumerable<string> startDirectories)
    {
        foreach (string start in startDirectories)
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            for (DirectoryInfo? directory = new(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "MMD932_modern", "AGENTS.md")))
                    return directory.FullName;

                bool hasDevCache = Directory.Exists(Path.Combine(directory.FullName, ".dev-cache"));
                if (hasDevCache && (File.Exists(Path.Combine(directory.FullName, "mda", "AGENTS.md"))
                    || (File.Exists(Path.Combine(directory.FullName, "AGENTS.md"))
                        && (Directory.Exists(Path.Combine(directory.FullName, "wt-main"))
                            || File.Exists(Path.Combine(directory.FullName, "tools", "env.ps1"))
                            || Directory.Exists(Path.Combine(directory.FullName, "src", "Mmd.Modern.Rendering.D3D12"))))))
                    return directory.FullName;

                if (!hasDevCache
                    && directory.Parent is { } parent
                    && Directory.Exists(Path.Combine(parent.FullName, ".dev-cache"))
                    && (Directory.Exists(Path.Combine(directory.FullName, "src", "Mmd.Modern.Rendering.D3D12"))
                        || File.Exists(Path.Combine(directory.FullName, "AGENTS.md"))))
                    return parent.FullName;
            }
        }
        return null;
    }

    internal static string ResolveDlssLogDirectory(string? environmentLogDirectory, string? localApplicationData)
    {
        if (environmentLogDirectory is not null) return Path.GetFullPath(environmentLogDirectory);
        return Path.Combine(LocalDataRoot(localApplicationData, "MMD_DLSS_LOG_DIRECTORY"), "Logs", "Dlss");
    }

    private static string LocalDataRoot(string? localApplicationData, string overrideVariable)
    {
        if (string.IsNullOrWhiteSpace(localApplicationData) || !Path.IsPathFullyQualified(localApplicationData))
            throw new InvalidOperationException(
                $"LocalApplicationData is unavailable or is not an absolute path. Set {overrideVariable} to a writable directory.");
        return Path.GetFullPath(Path.Combine(localApplicationData, "MDA"));
    }
}
