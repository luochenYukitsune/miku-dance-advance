// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Reflection;
using System.Runtime.ConstrainedExecution;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace Yukiori.Plugins;

/// <summary>Private managed dependencies stay beneath the plugin directory.</summary>
/// <remarks>
/// Uses the official .NET AssemblyDependencyResolver/AssemblyLoadContext pattern:
/// https://learn.microsoft.com/dotnet/core/tutorials/creating-app-with-plugin-support
/// This original implementation adds explicit shared contracts and path checks.
/// A collectible context requests unloading; it cannot stop arbitrary plugin code.
/// </remarks>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly string _directory;
    private readonly PluginPackage _package;
    private readonly AssemblyDependencyResolver _resolver;
    private readonly IReadOnlyDictionary<string, Assembly> _sharedAssemblies;
    // AssemblyLoadContext.Unload() suppresses finalization on the context itself; allocate the
    // tracker lazily on first ALC-owned native load so pure managed plugins never enter finalization.
    private UnmanagedLibraryTracker? _unmanagedLibraries;

    internal PluginLoadContext(string id, string directory, string entryAssembly,
        IReadOnlyDictionary<string, Assembly> sharedAssemblies, PluginPackage package)
        : base($"MDA plugin: {id}", isCollectible: true)
    {
        _directory = directory;
        _package = package;
        _sharedAssemblies = sharedAssemblies;
        _resolver = new AssemblyDependencyResolver(PluginPaths.RequireContainedFile(directory, entryAssembly));
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var simpleName = assemblyName.Name ?? throw new FileLoadException("An unnamed plugin dependency was requested.");
        if (_sharedAssemblies.TryGetValue(simpleName, out var shared))
        {
            var definition = shared.GetName();
            if (!PluginPackage.AcceptsVersion(definition, assemblyName.Version) ||
                !string.Equals(assemblyName.CultureName ?? "", definition.CultureName ?? "", StringComparison.OrdinalIgnoreCase) ||
                !(assemblyName.GetPublicKeyToken() ?? []).SequenceEqual(definition.GetPublicKeyToken() ?? []))
                throw new FileLoadException($"Plugin contract assembly '{simpleName}' has an incompatible identity.");
            return shared;
        }
        if (PluginFrameworkIdentity.IsFrameworkAssembly(assemblyName))
            return null;

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        if (path is null)
        {
            // Library plugins without a deps.json may carry simple private DLLs beside the entry.
            if (simpleName.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, ':']) >= 0)
                throw new FileLoadException("Invalid plugin dependency assembly name.");
            var local = PluginPaths.RequireContainedFile(_directory, Path.Combine(_directory, simpleName + ".dll"));
            if (File.Exists(local))
                path = local;
        }
        if (path is null)
            throw new FileNotFoundException($"Private plugin dependency '{simpleName}' was not found inside its plugin directory.");
        return LoadVerified(path);
    }

    internal Assembly LoadVerified(string path)
    {
        using var file = _package.OpenVerified(_directory, path);
        return LoadFromAssemblyPath(file.Name);
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        if (path is null)
            throw new DllNotFoundException($"Native plugin dependency '{unmanagedDllName}' was not resolved inside its plugin directory.");
        using var file = _package.OpenVerified(_directory, path);
        var handle = LoadUnmanagedDllFromPath(file.Name);
        if (handle != nint.Zero && !IsExplicitNativeLibraryLoad())
        {
            var tracker = Volatile.Read(ref _unmanagedLibraries);
            if (tracker is null)
            {
                var created = new UnmanagedLibraryTracker(this);
                tracker = Interlocked.CompareExchange(ref _unmanagedLibraries, created, null) ?? created;
            }
            tracker.Track(handle);
        }
        GC.KeepAlive(this);
        return handle;
    }

    private static bool IsExplicitNativeLibraryLoad()
    {
        // AssemblyLoadContext.LoadUnmanagedDll services both CLR [DllImport] resolution (ALC-owned,
        // handle not exposed to plugin code) and explicit NativeLibrary.Load/TryLoad calls (caller-owned,
        // where plugin code is responsible for NativeLibrary.Free). Never track caller-owned handles
        // so plugin NativeLibrary.Free cannot trigger POSIX double-dlclose UB or Windows refcount underflow.
        var trace = new StackTrace(skipFrames: 1, fNeedFileInfo: false);
        for (int index = 0; index < trace.FrameCount; index++)
        {
            if (trace.GetFrame(index)?.GetMethod()?.DeclaringType == typeof(NativeLibrary))
                return true;
        }
        return false;
    }

    private sealed class UnmanagedLibraryTracker : CriticalFinalizerObject
    {
        private const int MaxFinalizerDeferrals = 16;
        private readonly object _sync = new();
        private readonly List<nint> _handles = [];
        private readonly WeakReference _ownerContext;
        private bool _finalizerRegistered;
        private bool _finalized;
        private int _deferrals;

        public UnmanagedLibraryTracker(PluginLoadContext owner)
        {
            _ownerContext = new WeakReference(owner, trackResurrection: true);
            // Suppress finalization until a handle is actually recorded so losing a CompareExchange race
            // never leaves an empty CriticalFinalizerObject in the finalization queue.
            GC.SuppressFinalize(this);
        }

        public void Track(nint handle)
        {
            if (handle == nint.Zero)
                return;

            bool releaseImmediately = false;
            lock (_sync)
            {
                if (_finalized)
                {
                    releaseImmediately = true;
                }
                else
                {
                    _handles.Add(handle);
                    if (!_finalizerRegistered)
                    {
                        _finalizerRegistered = true;
                        GC.ReRegisterForFinalize(this);
                    }
                }
            }

            if (releaseImmediately)
            {
                try { NativeLibrary.Free(handle); }
                catch { }
            }

            // Prevent Release JIT lifetime shortening from letting the finalizer race ahead of Track().
            GC.KeepAlive(this);
        }

        ~UnmanagedLibraryTracker()
        {
            if (Environment.HasShutdownStarted)
                return;

            // As a CriticalFinalizerObject, this finalizer runs after normal plugin finalizers.
            // Checking a trackResurrection weak reference to the owning PluginLoadContext ensures we
            // also defer until plugin SafeHandles (also CriticalFinalizerObjects) finish releasing
            // and the collectible ALC/LoaderAllocator is completely reclaimed.
            if (_ownerContext.IsAlive)
            {
                lock (_sync)
                {
                    if (_handles.Count == 0 || _finalized)
                        return;
                    if (_deferrals < MaxFinalizerDeferrals)
                    {
                        _deferrals++;
                        GC.ReRegisterForFinalize(this);
                    }
                    return;
                }
            }

            nint[] handles;
            lock (_sync)
            {
                _finalized = true;
                if (_handles.Count == 0)
                    return;
                handles = [.. _handles];
                _handles.Clear();
            }

            // Release ALC-owned native handles in reverse load order after GC proves the ALC is gone.
            for (int index = handles.Length - 1; index >= 0; index--)
            {
                try { NativeLibrary.Free(handles[index]); }
                catch { }
            }
        }
    }
}

/// <summary>Identifies shared framework assemblies even in a self-contained payload.</summary>
internal static class PluginFrameworkIdentity
{
    private static readonly Lazy<IReadOnlyDictionary<string, AssemblyName>> RuntimeInventory = new(CreateRuntimeInventory);
    private static readonly HashSet<string> FrameworkTokens = new(StringComparer.Ordinal)
    {
        "b03f5f7f11d50a3a", "b77a5c561934e089", "cc7b13ffcd2ddd51", "31bf3856ad364e35", "7cec85d7bea7798e"
    };

    internal static bool IsFrameworkAssembly(AssemblyName requested) => IsFrameworkAssembly(requested, RuntimeInventory.Value);

    internal static bool IsFrameworkAssembly(AssemblyName requested, IReadOnlyDictionary<string, AssemblyName> inventory)
    {
        if (requested.Name is not { } name || !inventory.TryGetValue(name, out var definition))
            return false;
        return requested.Version is not null && requested.Version <= definition.Version &&
            string.Equals(requested.CultureName ?? "", definition.CultureName ?? "", StringComparison.OrdinalIgnoreCase) &&
            (requested.GetPublicKeyToken() ?? []).SequenceEqual(definition.GetPublicKeyToken() ?? []);
    }

    internal static IReadOnlyDictionary<string, AssemblyName> CreateInventory(IEnumerable<AssemblyName> available)
    {
        var result = new Dictionary<string, AssemblyName>(StringComparer.OrdinalIgnoreCase);
        foreach (var identity in available)
        {
            if (identity.Name is not { } name || !HasFrameworkName(name) ||
                !string.IsNullOrEmpty(identity.CultureName) || identity.Version is null ||
                !FrameworkTokens.Contains(Convert.ToHexStringLower(identity.GetPublicKeyToken() ?? [])))
                continue;
            result.TryAdd(name, identity);
        }
        return result;
    }

    private static IReadOnlyDictionary<string, AssemblyName> CreateRuntimeInventory()
    {
        var directory = Path.GetDirectoryName(typeof(object).Assembly.Location)
            ?? throw new NotSupportedException("Plugin loading requires framework assembly metadata on disk.");
        var identities = new List<AssemblyName>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
        {
            if (!HasFrameworkName(Path.GetFileNameWithoutExtension(file)))
                continue;
            try { identities.Add(AssemblyName.GetAssemblyName(file)); }
            catch (BadImageFormatException) { } // Native framework libraries are not managed assembly identities.
        }
        // A self-contained directory also contains GUI, renderer and application DLLs.
        // Directory membership alone must never grant access to the host's assemblies.
        // Strong-name metadata distinguishes contract identities, not trusted or sandboxed code.
        return CreateInventory(identities);
    }

    private static bool HasFrameworkName(string name) => name is "System" or "mscorlib" or "netstandard" or
        "WindowsBase" or "Microsoft.CSharp" or "Microsoft.VisualBasic" or "Microsoft.VisualBasic.Core" or
        "Microsoft.Win32.Primitives" or "Microsoft.Win32.Registry" || name.StartsWith("System.", StringComparison.Ordinal);
}
