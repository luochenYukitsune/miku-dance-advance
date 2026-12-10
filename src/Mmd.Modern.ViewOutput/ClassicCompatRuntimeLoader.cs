using System.Reflection;
using System.Runtime.Loader;

namespace Mmd.Modern.ViewOutput;

/// <summary>Loads the optional Classic D3D9 compatibility backend dynamically from an explicit runtime
/// directory without requiring a static compile-time ProjectReference from the application shell.</summary>
public static class ClassicCompatRuntimeLoader
{
    public const string ManagedAssemblyFileName = "Mmd.Modern.ViewOutput.D3D9.Compatibility.dll";
    private const string RenderingAssemblyFileName = "Mmd.Modern.Rendering.D3D9.Compatibility.dll";
    private static readonly object Gate = new();
    private static readonly HashSet<string> RegisteredSearchDirectories = new(StringComparer.OrdinalIgnoreCase);
    private static bool resolverAttached;

    public static IClassicCompatRuntimeFactory LoadFromDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string fullDir = Path.GetFullPath(directory);
        string managedPath = Path.Combine(fullDir, ManagedAssemblyFileName);
        if (!File.Exists(managedPath))
            throw new FileNotFoundException($"Classic compatibility managed runtime assembly '{ManagedAssemblyFileName}' was not found in '{fullDir}'.", managedPath);

        EnsureResolver(fullDir);
        var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(managedPath);
        return InstantiateFromAssembly(assembly);
    }

    public static IClassicCompatRuntimeFactory? TryLoadFromBaseDirectory()
    {
        string baseDir = AppContext.BaseDirectory;
        if (string.IsNullOrWhiteSpace(baseDir))
            return null;
        string managedPath = Path.Combine(baseDir, ManagedAssemblyFileName);
        return File.Exists(managedPath) ? LoadFromDirectory(baseDir) : null;
    }

    public static IClassicCompatRuntimeFactory InstantiateFromAssembly(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        foreach (var type in assembly.GetTypes())
        {
            if (type.IsClass && !type.IsAbstract && typeof(IClassicCompatRuntimeFactory).IsAssignableFrom(type))
            {
                return (IClassicCompatRuntimeFactory)(Activator.CreateInstance(type)
                    ?? throw new InvalidOperationException($"Failed to instantiate Classic compatibility factory '{type.FullName}'."));
            }
        }
        throw new InvalidOperationException($"No {nameof(IClassicCompatRuntimeFactory)} implementation was found in '{assembly.FullName}'.");
    }

    private static void EnsureResolver(string directory)
    {
        lock (Gate)
        {
            RegisteredSearchDirectories.Add(directory);
            if (resolverAttached)
                return;
            resolverAttached = true;
            AssemblyLoadContext.Default.Resolving += ResolveClassicAssembly;
        }
    }

    private static Assembly? ResolveClassicAssembly(AssemblyLoadContext context, AssemblyName name)
    {
        if (name.Name is not ("Mmd.Modern.ViewOutput.D3D9.Compatibility" or "Mmd.Modern.Rendering.D3D9.Compatibility"))
            return null;

        string fileName = name.Name + ".dll";
        string[] dirs;
        lock (Gate)
            dirs = RegisteredSearchDirectories.ToArray();

        foreach (string dir in dirs)
        {
            string candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate))
                return context.LoadFromAssemblyPath(candidate);
        }
        return null;
    }
}
