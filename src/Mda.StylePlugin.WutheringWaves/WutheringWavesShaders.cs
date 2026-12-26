// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Yukiori.Plugins.Contracts;
using static Mda.StylePlugin.Internal.BuiltInStylePluginHelpers;

namespace Mda.StylePlugin.WutheringWaves;

internal static class WutheringWavesShaders
{
    internal const string DefaultModuleId = "default";
    internal const string FaceSdfModuleId = "face-sdf";
    internal const string HairModuleId = "hair";
    internal const string BodyModuleId = "body";
    internal const string OutlineModuleId = "outline";

    private const string V2CommonVirtualPath = "WutheringV2Common.hlsli";
    private static readonly Assembly ShaderAssembly = typeof(WutheringWavesShaders).Assembly;

    private static string LoadV2(string fileName) => LoadV2Embedded(ShaderAssembly, fileName);

    internal static IReadOnlyList<StyleV2ShaderModule> CreateV2Modules()
    {
        IReadOnlyList<StyleV2ShaderIncludeFile> commonIncludes =
        [
            new StyleV2ShaderIncludeFile(V2CommonVirtualPath, LoadV2("WutheringV2Common.hlsli")),
        ];

        return
        [
            CreateV2DefaultModule(DefaultModuleId, LoadV2("WutheringV2Default.hlsli"), commonIncludes),
            CreateV2FaceSdfModule(FaceSdfModuleId, LoadV2("WutheringV2FaceSdf.hlsli"), commonIncludes),
            CreateV2HairModule(HairModuleId, LoadV2("WutheringV2Hair.hlsli"), commonIncludes),
            CreateV2BodyModule(BodyModuleId, LoadV2("WutheringV2Body.hlsli"), commonIncludes),
            CreateV2OutlineModule(OutlineModuleId, LoadV2("WutheringV2Outline.hlsli")),
        ];
    }
}
