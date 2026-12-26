// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Yukiori.Plugins.Contracts;
using static Mda.StylePlugin.Internal.BuiltInStylePluginHelpers;

namespace Mda.StylePlugin.StarRail;

internal static class StarRailShaders
{
    public const string DefaultModuleId = "default";
    public const string FaceSdfModuleId = "face-sdf";
    public const string HairModuleId = "hair";
    public const string BodyModuleId = "body";
    public const string LightmapRampModuleId = "lightmap-ramp";
    public const string OutlineModuleId = "outline";

    private const string V2CommonVirtualPath = "StarRailV2Common.hlsli";
    private static readonly Assembly ShaderAssembly = typeof(StarRailShaders).Assembly;

    private static string LoadV2(string fileName) => LoadV2Embedded(ShaderAssembly, fileName);

    public static IReadOnlyList<StyleV2ShaderModule> CreateV2Modules()
    {
        IReadOnlyList<StyleV2ShaderIncludeFile> commonIncludes =
        [
            new StyleV2ShaderIncludeFile(V2CommonVirtualPath, LoadV2("StarRailV2Common.hlsli")),
        ];

        return
        [
            CreateV2DefaultModule(DefaultModuleId, LoadV2("StarRailV2Default.hlsli"), commonIncludes),
            CreateV2FaceSdfModule(FaceSdfModuleId, LoadV2("StarRailV2FaceSdf.hlsli"), commonIncludes),
            CreateV2HairModule(HairModuleId, LoadV2("StarRailV2Hair.hlsli"), commonIncludes),
            CreateV2BodyModule(BodyModuleId, LoadV2("StarRailV2Body.hlsli"), commonIncludes),
            CreateV2SurfaceModule(LightmapRampModuleId, LoadV2("StarRailV2LightmapRamp.hlsli"), commonIncludes),
            CreateV2OutlineModule(OutlineModuleId, LoadV2("StarRailV2Outline.hlsli")),
        ];
    }
}
