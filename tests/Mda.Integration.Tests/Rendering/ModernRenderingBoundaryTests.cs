// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Mda.App;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>Modern renderers do not host MME. Retained legacy effect experiments are not
/// a modern dependency or a modern public loading contract.</summary>
public sealed class ModernRenderingBoundaryTests
{
    [Fact]
    public void ModernRenderAndOutputDependencyGraphsContainNoMmeAssembly()
    {
        var pending=new Queue<Assembly>(new[] {typeof(D3D12FrameSession).Assembly,typeof(D3D12ViewRenderer).Assembly});
        var visited=new HashSet<string>(StringComparer.Ordinal);
        while(pending.Count>0)
        {
            var assembly=pending.Dequeue();
            string name=assembly.GetName().Name!;
            if(!visited.Add(name))continue;
            Assert.NotEqual("Mmd.Modern.Effects",name);
            Assert.NotEqual("Mda.Rendering.D3D9.Compatibility",name);
            Assert.NotEqual("Mda.ViewOutput.D3D9.Compatibility",name);
            Assert.NotEqual("Mmd.Modern.Rendering.Veldrid",name);
            Assert.NotEqual("Mmd.Modern.Scheduling",name);
            foreach(var reference in assembly.GetReferencedAssemblies())
            {
                Assert.NotEqual("Mmd.Modern.Effects",reference.Name);
                Assert.NotEqual("Mda.Rendering.D3D9.Compatibility",reference.Name);
                Assert.NotEqual("Mda.ViewOutput.D3D9.Compatibility",reference.Name);
                Assert.NotEqual("Mmd.Modern.Rendering.Veldrid",reference.Name);
                Assert.NotEqual("Mmd.Modern.Scheduling",reference.Name);
                if (reference.Name is string dependency && (dependency.StartsWith("Mda.", StringComparison.Ordinal)
                    || dependency.StartsWith("Yukiori.", StringComparison.Ordinal)
                    || dependency.StartsWith("Mmd.Modern.", StringComparison.Ordinal)))
                    pending.Enqueue(Assembly.Load(reference));
            }
        }
        Assert.Contains("Yukiori.Rendering.D3D12",visited);
        Assert.Contains("Yukiori.ViewOutput.D3D12",visited);
    }

    [Fact]
    public void ModernPublicSignaturesContainNoMmeLanguageOrExecutionTypes()
    {
        foreach(var assembly in new[] {typeof(D3D12FrameSession).Assembly,typeof(D3D12ViewRenderer).Assembly})
        foreach(var type in assembly.GetExportedTypes())
        {
            NoMme(type);
            foreach(var method in type.GetMethods(BindingFlags.Public|BindingFlags.Instance|BindingFlags.Static|BindingFlags.DeclaredOnly))
            {
                NoMme(method.ReturnType);
                foreach(var parameter in method.GetParameters())NoMme(parameter.ParameterType);
            }
            foreach(var constructor in type.GetConstructors())
                foreach(var parameter in constructor.GetParameters())NoMme(parameter.ParameterType);
            foreach(var property in type.GetProperties())NoMme(property.PropertyType);
            foreach(var field in type.GetFields())NoMme(field.FieldType);
        }
        var modern=typeof(D3D12FrameSession).Assembly;
        Assert.NotNull(modern.GetType("Yukiori.Rendering.D3D12.D3D12FrameRenderer"));
        Assert.Null(modern.GetType("Yukiori.Rendering.D3D12.D3D12EffectRenderer"));
        Assert.Null(modern.GetType("Yukiori.Rendering.D3D12.D3D12OffscreenRenderer"));
        Assert.All(typeof(D3D12FrameSession).GetMethods().Where(m=>m.Name is "Render" or "Capture"),method=>
        {
            Assert.DoesNotContain(method.GetParameters(),p=>p.Name is "effect" or "overrides");
            Assert.Contains(method.GetParameters(),p=>p.ParameterType==typeof(RayGiOptions));
            Assert.Contains(method.GetParameters(),p=>p.ParameterType==typeof(D3D12TemporalUpscalingOptions));
        });
    }

    [Fact]
    public void ModernEditorHasNoMmeAssemblyReference()
    {
        Assert.DoesNotContain(typeof(global::Mda.App.App).Assembly.GetReferencedAssemblies(), a => a.Name == "Mmd.Modern.Effects");
        Assert.DoesNotContain(typeof(D3D12FrameSession).Assembly.GetReferencedAssemblies(), a => a.Name == "Mmd.Modern.Effects");
        Assert.DoesNotContain(typeof(D3D12ViewRenderer).Assembly.GetReferencedAssemblies(), a => a.Name == "Mmd.Modern.Effects");
    }

    private static void NoMme(Type type)
    {
        Assert.NotEqual("Mmd.Modern.Effects",type.Assembly.GetName().Name);
        Assert.False(type.Namespace?.StartsWith("Mmd.Modern.Effects",StringComparison.Ordinal)==true,type.FullName);
        if(type.HasElementType)NoMme(type.GetElementType()!);
        if(type.IsGenericType)foreach(var argument in type.GetGenericArguments())NoMme(argument);
    }
}