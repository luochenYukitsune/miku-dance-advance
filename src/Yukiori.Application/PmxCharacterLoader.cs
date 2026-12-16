// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>Prepares PMX characters without a project, clock, renderer or physics backend.</summary>
public static class PmxCharacterLoader
{
    /// <summary>
    /// Reads from the current stream positions and returns an unsampled, caller-owned controller.
    /// Both streams stay open on success and failure and can be closed immediately after this call.
    /// An omitted VMD or a valid VMD with no keys binds a zero-duration clip. After detachment,
    /// a nonempty motion must contain at least one usable character track, as for a scene actor.
    /// </summary>
    /// <remarks>
    /// No external textures are opened. Sample in VMD frames with <see cref="CharacterAnimationController.SampleAt"/>.
    /// Except for soft-body models, reading the surface or outline vertices computes their CPU deformation
    /// on demand. Published snapshots remain valid after disposing the controller.
    /// </remarks>
    public static CharacterAnimationController Load(Stream pmx, Stream? vmd = null,
        SceneMotionDetachment? detachment = null, int ansiCodePage = 932,
        IReadOnlyList<VmdNameOverride>? nameOverrides = null, PmxReadOptions? pmxOptions = null)
    {
        ArgumentNullException.ThrowIfNull(pmx);
        var model = PmxReader.Read(pmx, pmxOptions ?? new());
        var motion = vmd is null
            ? new VmdMotion { ModelName = model.Name }
            : VmdReader.Read(vmd, CreateVmdReadOptions(model, ansiCodePage, nameOverrides));
        var (surface, outline) = PrepareRestPose(model);
        var controller = Bind(model, motion, surface, outline, detachment);
        controller.DeferVertexSkinning = true;
        return controller;
    }

    /// <summary>Uses native PMX names to disambiguate VMD bone, IK and morph names across code pages.</summary>
    public static VmdReadOptions CreateVmdReadOptions(PmxModel? targetModel, int ansiCodePage,
        IReadOnlyList<VmdNameOverride>? nameOverrides = null) => new()
    {
        AnsiCodePage = ansiCodePage,
        NameOverrides = nameOverrides ?? [],
        BoneNameCandidates = targetModel?.Bones.Select(bone => bone.Name).Distinct(StringComparer.Ordinal).ToArray(),
        MorphNameCandidates = targetModel?.Morphs.Select(morph => morph.Name).Distinct(StringComparer.Ordinal).ToArray()
    };

    /// <summary>Pairs the original surface with its load-time outline. Texture resolution stays with the host.</summary>
    public static (OriginalStyleScene Surface, OriginalOutlineData Outline) PrepareRestPose(PmxModel model,
        Func<string, SceneTexture?>? loadTexture = null, Func<int, SceneTexture?>? loadCommonToon = null,
        bool retainToonTextures = false, Func<SceneTexture?>? loadDefaultToon = null)
    {
        var surface = PmxOriginalStyleAdapter.FromRestPose(model, loadTexture, loadCommonToon,
            retainToonTextures: retainToonTextures, loadDefaultToon: loadDefaultToon).Scene;
        return (surface, PmxOriginalOutlineAdapter.FromRestPose(model));
    }

    // The scene already owns a prepared surface and outline. Keep the authored motion intact for editing.
    internal static CharacterAnimationController Bind(PmxModel model, VmdMotion motion,
        OriginalStyleScene surface, OriginalOutlineData outline, SceneMotionDetachment? detachment)
        => new(model, detachment?.Filter(motion) ?? motion, surface, outline, allowEmptyMotion: true);
}
