// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Runtime.Loader;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.ViewOutput.D3D9.Compatibility.Tests;

/// <summary>
/// Pure-CPU architecture boundary guard verifying Classic (D3D9/MME/FX) compatibility assemblies
/// never transitively reference Modern (D3D12/ModernV2), Plugin, or Avalonia UI assemblies/types,
/// and verifying <see cref="ClassicCompatRuntimeLoader"/> enforces fail-closed dynamic loading boundaries.
/// Does not create a D3D9/D3D12 device and does not replace hardware GPU visual verification.
/// </summary>
public sealed class ClassicToModernIsolationBoundaryTests : IDisposable
{
    private readonly string tempRoot = Path.Combine(
        MdaWorkRoot.Path("compat/classic-isolation"),
        Guid.NewGuid().ToString("N"));

    public ClassicToModernIsolationBoundaryTests() => Directory.CreateDirectory(tempRoot);

    [Fact]
    public void ClassicCompatibilityDependencyGraphsExcludeModernD3D12PluginsAndUiAssemblies()
    {
        var rootAssemblies = new[]
        {
            typeof(D3D9EffectDependencyInspection).Assembly,
            typeof(D3D9ClassicCompatRuntimeFactory).Assembly,
        };

        var pending = new Queue<Assembly>(rootAssemblies);
        var visited = new HashSet<string>(StringComparer.Ordinal);

        while (pending.Count > 0)
        {
            var assembly = pending.Dequeue();
            string name = assembly.GetName().Name!;
            if (!visited.Add(name))
                continue;

            Assert.False(IsForbiddenModernPluginOrUiAssembly(name),
                $"Classic compatibility transitive graph loaded forbidden assembly '{name}'.");

            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                string refName = reference.Name ?? string.Empty;
                Assert.False(IsForbiddenModernPluginOrUiAssembly(refName),
                    $"Classic compatibility assembly '{name}' must not reference forbidden assembly '{refName}'.");

                if (refName.StartsWith("Mda.", StringComparison.Ordinal)
                    || refName.StartsWith("Yukiori.", StringComparison.Ordinal)
                    || refName.StartsWith("Mmd.Modern.", StringComparison.Ordinal))
                {
                    pending.Enqueue(Assembly.Load(reference));
                }
            }
        }

        Assert.Contains("Mda.Rendering.D3D9.Compatibility", visited);
        Assert.Contains("Mda.ViewOutput.D3D9.Compatibility", visited);
        Assert.Contains("Yukiori.ViewOutput", visited);
        Assert.Contains("Yukiori.Core", visited);
    }

    [Fact]
    public void ClassicCompatibilityPublicSignaturesExcludeModernV2D3D12PluginsAndUiTypes()
    {
        var classicAssemblies = new[]
        {
            typeof(D3D9EffectDependencyInspection).Assembly,
            typeof(D3D9ClassicCompatRuntimeFactory).Assembly,
        };

        var checkedTypes = new HashSet<Type>();
        int exportedTypeCount = 0;

        foreach (var assembly in classicAssemblies)
        {
            foreach (var type in assembly.GetExportedTypes())
            {
                exportedTypeCount++;
                AssertNoForbiddenType(type, checkedTypes);

                if (type.BaseType is { } baseType)
                    AssertNoForbiddenType(baseType, checkedTypes);

                foreach (var iface in type.GetInterfaces())
                    AssertNoForbiddenType(iface, checkedTypes);

                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    AssertNoForbiddenType(method.ReturnType, checkedTypes);
                    foreach (var parameter in method.GetParameters())
                        AssertNoForbiddenType(parameter.ParameterType, checkedTypes);
                    if (method.IsGenericMethodDefinition)
                    {
                        foreach (var genericArg in method.GetGenericArguments())
                            AssertNoForbiddenType(genericArg, checkedTypes);
                    }
                }

                foreach (var ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                {
                    foreach (var parameter in ctor.GetParameters())
                        AssertNoForbiddenType(parameter.ParameterType, checkedTypes);
                }

                foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    AssertNoForbiddenType(prop.PropertyType, checkedTypes);

                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    AssertNoForbiddenType(field.FieldType, checkedTypes);

                foreach (var ev in type.GetEvents(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                {
                    if (ev.EventHandlerType is { } handlerType)
                        AssertNoForbiddenType(handlerType, checkedTypes);
                }
            }
        }

        Assert.True(exportedTypeCount > 0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\r\n")]
    public void ClassicCompatRuntimeLoaderRejectsNullOrWhitespaceDirectory(string? invalidDirectory)
    {
        Assert.ThrowsAny<ArgumentException>(() => ClassicCompatRuntimeLoader.LoadFromDirectory(invalidDirectory!));
    }

    [Fact]
    public void ClassicCompatRuntimeLoaderFailsClosedWhenManagedClassicAssemblyIsMissing()
    {
        string nonexistentDirectory = Path.Combine(tempRoot, "does-not-exist");
        var missingDirError = Assert.Throws<FileNotFoundException>(
            () => ClassicCompatRuntimeLoader.LoadFromDirectory(nonexistentDirectory));
        Assert.EndsWith(ClassicCompatRuntimeLoader.ManagedAssemblyFileName, missingDirError.FileName ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        string emptyDirectory = Path.Combine(tempRoot, "empty-runtime-dir");
        Directory.CreateDirectory(emptyDirectory);
        var emptyDirError = Assert.Throws<FileNotFoundException>(
            () => ClassicCompatRuntimeLoader.LoadFromDirectory(emptyDirectory));
        Assert.EndsWith(ClassicCompatRuntimeLoader.ManagedAssemblyFileName, emptyDirError.FileName ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Decoy modern/sibling files without Mda.ViewOutput.D3D9.Compatibility.dll must still fail closed.
        string decoyDirectory = Path.Combine(tempRoot, "decoy-only-dir");
        Directory.CreateDirectory(decoyDirectory);
        File.WriteAllBytes(Path.Combine(decoyDirectory, "Yukiori.ViewOutput.D3D12.dll"), [0x4D, 0x5A]);
        File.WriteAllBytes(Path.Combine(decoyDirectory, "Mda.Rendering.D3D9.Compatibility.dll"), [0x4D, 0x5A]);
        var decoyDirError = Assert.Throws<FileNotFoundException>(
            () => ClassicCompatRuntimeLoader.LoadFromDirectory(decoyDirectory));
        Assert.EndsWith(ClassicCompatRuntimeLoader.ManagedAssemblyFileName, decoyDirError.FileName ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ClassicCompatRuntimeLoaderFailsClosedWhenAssemblyHasNoFactoryImplementation()
    {
        Assert.Throws<ArgumentNullException>(() => ClassicCompatRuntimeLoader.InstantiateFromAssembly(null!));

        var viewOutputError = Assert.Throws<InvalidOperationException>(
            () => ClassicCompatRuntimeLoader.InstantiateFromAssembly(typeof(ClassicCompatRuntimeLoader).Assembly));
        Assert.Contains(nameof(IClassicCompatRuntimeFactory), viewOutputError.Message, StringComparison.Ordinal);

        var renderingOnlyError = Assert.Throws<InvalidOperationException>(
            () => ClassicCompatRuntimeLoader.InstantiateFromAssembly(typeof(D3D9EffectDependencyInspection).Assembly));
        Assert.Contains(nameof(IClassicCompatRuntimeFactory), renderingOnlyError.Message, StringComparison.Ordinal);

        var factory = ClassicCompatRuntimeLoader.InstantiateFromAssembly(typeof(D3D9ClassicCompatRuntimeFactory).Assembly);
        Assert.IsType<D3D9ClassicCompatRuntimeFactory>(factory);
    }

    [Fact]
    public void ClassicCompatRuntimeLoaderLoadsClassicFactoryWithoutPollutingModernAssemblyResolution()
    {
        var loadedFromDir = ClassicCompatRuntimeLoader.LoadFromDirectory(AppContext.BaseDirectory);
        Assert.IsType<D3D9ClassicCompatRuntimeFactory>(loadedFromDir);

        var loadedFromBase = ClassicCompatRuntimeLoader.TryLoadFromBaseDirectory();
        Assert.NotNull(loadedFromBase);
        Assert.IsType<D3D9ClassicCompatRuntimeFactory>(loadedFromBase);

        // Neither loading nor attaching the ClassicCompatRuntimeLoader resolver may pull Modern/Plugin/UI assemblies into the process.
        foreach (var loadedAssembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            string asmName = loadedAssembly.GetName().Name ?? string.Empty;
            Assert.False(IsForbiddenModernPluginOrUiAssembly(asmName),
                $"Classic runtime host unexpectedly loaded forbidden assembly '{asmName}'.");
        }

        // Resolver must remain strictly scoped to Classic assemblies and never resolve Modern or Plugin names.
        foreach (string forbiddenName in new[]
        {
            "Yukiori.Rendering.D3D12",
            "Yukiori.ViewOutput.D3D12",
            "Yukiori.Plugins",
            "Mda.StylePlugin.StarRail",
        })
        {
            Assert.Throws<FileNotFoundException>(
                () => AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(forbiddenName)));
        }
    }

    public void Dispose()
    {
        if (!Directory.Exists(tempRoot))
            return;
        try { Directory.Delete(tempRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool IsForbiddenModernPluginOrUiAssembly(string assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName))
            return false;

        return assemblyName.Equals("Yukiori.Rendering.D3D12", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Yukiori.Rendering.D3D12.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("Yukiori.ViewOutput.D3D12", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Yukiori.ViewOutput.D3D12.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("Vortice.Direct3D12", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Vortice.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("Yukiori.Plugins", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Yukiori.Plugins.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Mda.StylePlugin.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("Mda.CustomStylePlugin", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("Mda.HelloPlugin", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("Mda.ShowcasePlugin", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("Mda.App", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("Avalonia", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Avalonia.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Mmd.Modern.Rendering.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.StartsWith("Mmd.Modern.ViewOutput.", StringComparison.OrdinalIgnoreCase)
            || assemblyName.Equals("Mmd.Modern.Effects", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsForbiddenNamespace(string? ns)
    {
        if (string.IsNullOrEmpty(ns))
            return false;

        return ns.Contains("ModernV2", StringComparison.OrdinalIgnoreCase)
            || ns.Equals("Yukiori.Rendering.D3D12", StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith("Yukiori.Rendering.D3D12.", StringComparison.OrdinalIgnoreCase)
            || ns.Equals("Yukiori.ViewOutput.D3D12", StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith("Yukiori.ViewOutput.D3D12.", StringComparison.OrdinalIgnoreCase)
            || ns.Equals("Vortice.Direct3D12", StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith("Vortice.", StringComparison.OrdinalIgnoreCase)
            || ns.Equals("Yukiori.Plugins", StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith("Yukiori.Plugins.", StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith("Mda.StylePlugin.", StringComparison.OrdinalIgnoreCase)
            || ns.Equals("Mda.App", StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith("Mda.App.", StringComparison.OrdinalIgnoreCase)
            || ns.Equals("Avalonia", StringComparison.OrdinalIgnoreCase)
            || ns.StartsWith("Avalonia.", StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertNoForbiddenType(Type type, HashSet<Type> visited)
    {
        if (!visited.Add(type))
            return;

        string assemblyName = type.Assembly.GetName().Name ?? string.Empty;
        Assert.False(IsForbiddenModernPluginOrUiAssembly(assemblyName),
            $"Classic public API type '{type.FullName}' leaks forbidden assembly '{assemblyName}'.");
        Assert.False(IsForbiddenNamespace(type.Namespace),
            $"Classic public API type '{type.FullName}' leaks forbidden namespace '{type.Namespace}'.");

        if (type.HasElementType && type.GetElementType() is { } elementType)
            AssertNoForbiddenType(elementType, visited);

        if (type.IsGenericType)
        {
            foreach (var arg in type.GetGenericArguments())
                AssertNoForbiddenType(arg, visited);
        }

        if (type.IsGenericParameter)
        {
            foreach (var constraint in type.GetGenericParameterConstraints())
                AssertNoForbiddenType(constraint, visited);
        }
    }
}
