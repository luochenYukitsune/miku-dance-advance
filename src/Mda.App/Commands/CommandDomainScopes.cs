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
    public const string CharacterRead = CommandScopes.CharacterRead;
    public const string CharacterWrite = CommandScopes.CharacterWrite;

    public const string MotionRead = CommandScopes.MotionRead;
    public const string MotionWrite = CommandScopes.MotionWrite;

    public const string CameraRead = CommandScopes.CameraRead;
    public const string CameraWrite = CommandScopes.CameraWrite;

    public const string LightingRead = CommandScopes.LightingRead;
    public const string LightingWrite = CommandScopes.LightingWrite;

    public const string SceneRead = CommandScopes.SceneRead;
    public const string SceneWrite = CommandScopes.SceneWrite;

    public const string ExportRun = CommandScopes.ExportRun;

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
