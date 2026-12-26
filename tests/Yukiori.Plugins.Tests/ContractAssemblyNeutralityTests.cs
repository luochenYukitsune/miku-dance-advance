// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class ContractAssemblyNeutralityTests
{
    private static readonly string[] ForbiddenPrefixes =
    [
        "Avalonia",
        "Vortice",
        "SharpDX",
        "Silk",
        "Skia",
        "Yukiori.Core",
        "Yukiori.Formats",
        "Yukiori.Physics",
        "Mmd.Modern.Rendering",
        "Mda.Rendering",
        "Yukiori.Rendering",
        "Mda.ViewOutput",
        "Yukiori.ViewOutput",
        "Yukiori.Application",
        "Mda.App"
    ];

    [Fact]
    public void Contracts_assembly_is_v3_and_references_only_bcl_and_system_numerics()
    {
        var assembly = typeof(IMdaPlugin).Assembly;
        Assert.Equal(new Version(4, 0, 0, 0), assembly.GetName().Version);

        var references = assembly.GetReferencedAssemblies();
        Assert.NotEmpty(references);
        foreach (var reference in references)
        {
            var name = reference.Name ?? string.Empty;
            Assert.False(
                ForbiddenPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)),
                $"Forbidden non-neutral reference '{name}' found in Yukiori.Plugins.Contracts.");
            Assert.True(
                name == "System.Runtime" || name.StartsWith("System.", StringComparison.Ordinal) || name == "netstandard",
                $"Unexpected external reference '{name}' in Yukiori.Plugins.Contracts.");
        }

        // Verify all public exported types only expose BCL, System.Numerics, or Contract types.
        foreach (var type in assembly.GetExportedTypes())
        {
            AssertNeutralType(type.BaseType);
            foreach (var iface in type.GetInterfaces())
                AssertNeutralType(iface);
            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                AssertNeutralType(prop.PropertyType);
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                AssertNeutralType(field.FieldType);
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                AssertNeutralType(method.ReturnType);
                foreach (var param in method.GetParameters())
                    AssertNeutralType(param.ParameterType);
            }
        }
    }

    [Fact]
    public void PluginCapabilities_contains_all_21_domain_1_to_5_capabilities()
    {
        string[] expected =
        [
            "workspace.read", "workspace.scene", "workspace.materials", "workspace.animation", "workspace.lighting", "workspace.settings",
            "editor.commands", "editor.menus", "editor.panels", "editor.ui",
            "rendering.styles", "rendering.postprocess", "rendering.environment",
            "io.importers", "io.exporters", "export.frame_processors", "export.sinks", "export.request_png",
            "editor.events", "storage.settings", "storage.project"
        ];

        Assert.Equal(21, PluginCapabilities.All.Count);
        Assert.Equal(21, PluginCapabilities.All.Distinct(StringComparer.Ordinal).Count());
        foreach (var cap in expected)
            Assert.Contains(cap, PluginCapabilities.All);
    }

    [Fact]
    public void Declarative_ui_and_modern_style_contract_expose_only_supported_shader_abi()
    {
        var uiNodeTypes = typeof(PluginUiNode).Assembly
            .GetExportedTypes()
            .Where(t => !t.IsAbstract && typeof(PluginUiNode).IsAssignableFrom(t))
            .ToArray();
        Assert.Equal(19, uiNodeTypes.Length);

        Assert.Equal(2, (int)Assert.Single(Enum.GetValues<StyleShaderAbiVersion>()));
        Assert.Equal(1 << 7, (int)StyleV2SurfaceFeatures.CustomOutlineColor);
        Assert.Equal(1 << 8, (int)StyleV2SurfaceFeatures.CustomOutlineWidth);
        Assert.Equal(1 << 11, (int)StyleV2SurfaceFeatures.PreserveV2AmbientFeedback);
        Assert.DoesNotContain(typeof(IMdaPlugin).Assembly.GetExportedTypes(),
            type => type.Name is "StyleShaderModule" or "StyleShaderHookMask" or "StyleDrawData" or "StyleGeometryRequirements");

        // BigInteger is in System.Numerics and matches ExportFrameProcessorContext rational timing.
        Assert.Equal(typeof(BigInteger), typeof(ExportFrameProcessorContext).GetProperty(nameof(ExportFrameProcessorContext.PresentationTimeNumerator))!.PropertyType);
    }

    private static void AssertNeutralType(Type? type)
    {
        if (type is null)
            return;
        if (type.IsByRef || type.IsPointer || type.IsArray)
        {
            AssertNeutralType(type.GetElementType());
            return;
        }
        if (type.IsGenericType)
        {
            foreach (var arg in type.GetGenericArguments())
                AssertNeutralType(arg);
        }
        var asmName = type.Assembly.GetName().Name ?? string.Empty;
        Assert.False(
            ForbiddenPrefixes.Any(prefix => asmName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)),
            $"Forbidden type '{type.FullName}' from assembly '{asmName}' exposed in Contracts.");
    }
}
