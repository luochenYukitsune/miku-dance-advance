// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Frozen;
using Yukiori.Application.Commands;
using Yukiori.Plugins.Contracts;

namespace Mda.App.Commands;

/// <summary>
/// Canonical caller authorization scopes and least-privilege <see cref="PluginCapabilities"/> sets
/// for the six host command domains (character, motion, camera, lighting, scene, export).
/// </summary>
public static class CommandDomainScopes
{
    public const string CharacterRead = "character.read";
    public const string CharacterWrite = "character.write";

    public const string MotionRead = "motion.read";
    public const string MotionWrite = "motion.write";

    public const string CameraRead = "camera.read";
    public const string CameraWrite = "camera.write";

    public const string LightingRead = "lighting.read";
    public const string LightingWrite = "lighting.write";

    public const string SceneRead = "scene.read";
    public const string SceneWrite = "scene.write";

    public const string ExportRun = "export.run";

    public static CommandScopeSet All { get; } = CommandScopeSet.Of(
        CharacterRead,
        CharacterWrite,
        MotionRead,
        MotionWrite,
        CameraRead,
        CameraWrite,
        LightingRead,
        LightingWrite,
        SceneRead,
        SceneWrite,
        ExportRun);

    internal static IReadOnlySet<string> ReadOnlyCapabilities { get; } = CreateCapabilities(
        PluginCapabilities.WorkspaceRead);

    internal static IReadOnlySet<string> CharacterWriteCapabilities { get; } = CreateCapabilities(
        PluginCapabilities.WorkspaceRead,
        PluginCapabilities.WorkspaceScene);

    internal static IReadOnlySet<string> MotionWriteCapabilities { get; } = CreateCapabilities(
        PluginCapabilities.WorkspaceRead,
        PluginCapabilities.WorkspaceAnimation);

    internal static IReadOnlySet<string> CameraWriteCapabilities { get; } = CreateCapabilities(
        PluginCapabilities.WorkspaceRead,
        PluginCapabilities.WorkspaceAnimation);

    internal static IReadOnlySet<string> LightingAnimationCapabilities { get; } = CreateCapabilities(
        PluginCapabilities.WorkspaceRead,
        PluginCapabilities.WorkspaceAnimation);

    internal static IReadOnlySet<string> LightingNativeCapabilities { get; } = CreateCapabilities(
        PluginCapabilities.WorkspaceRead,
        PluginCapabilities.WorkspaceLighting);

    internal static IReadOnlySet<string> SceneSettingsCapabilities { get; } = CreateCapabilities(
        PluginCapabilities.WorkspaceRead,
        PluginCapabilities.WorkspaceSettings);

    private static IReadOnlySet<string> CreateCapabilities(params string[] capabilities) =>
        capabilities.ToFrozenSet(StringComparer.Ordinal);
}
