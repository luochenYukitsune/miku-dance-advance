// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Application;

/// <summary>Maps explicit project purpose to neutral rendering metadata without changing source assets or saved roles.</summary>
public static class SceneModelShadingPolicy
{
    internal static void ValidatePurpose(string stableKey, ModelRole role, bool? environmentIndoor, bool physicalStage = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stableKey);
        if (physicalStage && (role != ModelRole.Environment || environmentIndoor.HasValue))
            throw new ArgumentException("A physical stage must be an Environment without a legacy indoor/outdoor selection.", nameof(physicalStage));
        if (!Enum.IsDefined(role) || (environmentIndoor.HasValue && role != ModelRole.Environment))
            throw new ArgumentException("Indoor/outdoor is an optional tag for Environment; a supported explicit role is required.", nameof(role));
    }

    internal static ModelRole ResolveRole(RuntimeSceneObject item, IReadOnlyDictionary<string, ModelPurpose>? modelRoles = null)
        => ResolvePurpose(item, modelRoles).Role;

    internal static ModelPurpose ResolvePurpose(RuntimeSceneObject item, IReadOnlyDictionary<string, ModelPurpose>? modelRoles = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        // Presence matters: an explicit Unspecified purpose overrides an older object role too.
        var resolved = modelRoles is not null && modelRoles.TryGetValue(item.Key, out var purpose) ? purpose : new ModelPurpose(item.Role);
        if (!Enum.IsDefined(resolved.Role)) throw new ArgumentOutOfRangeException(nameof(modelRoles));
        ValidatePurpose(item.Key, resolved.Role, resolved.EnvironmentIndoor, resolved.PhysicalStage);
        return resolved;
    }

    public static ModelRole ResolveRole(EditableSceneObject item, IReadOnlyDictionary<string, ModelPurpose>? modelRoles = null)
        => ResolvePurpose(item, modelRoles).Role;

    public static ModelPurpose ResolvePurpose(EditableSceneObject item, IReadOnlyDictionary<string, ModelPurpose>? modelRoles = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        return ResolvePurpose(item.ToRuntimeObject(), modelRoles);
    }

    public static OriginalFrameScene Apply(OriginalFrameScene frame, ModelRole role)
        => Apply(frame, new ModelPurpose(role));

    public static OriginalFrameScene Apply(OriginalFrameScene frame, ModelPurpose purpose)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(purpose);
        var role = purpose.Role;
        if (!Enum.IsDefined(role)) throw new ArgumentOutOfRangeException(nameof(role));
        ValidatePurpose("render-purpose", role, purpose.EnvironmentIndoor, purpose.PhysicalStage);
        bool sceneLighting = role == ModelRole.Environment && purpose.EnvironmentIndoor == true;
        bool directPalette = role == ModelRole.Character;
        bool useMipmaps = role is ModelRole.Environment or ModelRole.Prop;
        RayGiToonResponse? response = role switch
        {
            ModelRole.Character => RayGiToonResponse.PreservePaletteBands,
            ModelRole.Environment => RayGiToonResponse.Continuous,
            _ => null,
        };
        if (response is null)
            return !frame.UsesSceneLighting
                && frame.Materials.All(flags => !flags.PhysicalStage && !flags.PreserveDirectLightPalette && flags.UseMipmaps == useMipmaps) ? frame
                : new(frame.Surface, frame.Outline, frame.OutlineOptions, frame.Options,
                    frame.Materials.Select(flags => flags with
                    {
                        UseSceneLighting = false,
                        PhysicalStage = false,
                        PreserveDirectLightPalette = false,
                        UseMipmaps = useMipmaps,
                    }),
                    frame.Lighting, frame.EditorOverlay);
        // Role governs GI treatment, while the selected rendering style owns main-light and outline overrides.
        CharacterToonResponse? MainLight(OriginalFrameMaterialFlags flags) => role == ModelRole.Character
            ? flags.CharacterToonResponse : null;
        CharacterOutlineStyle? Outline(OriginalFrameMaterialFlags flags) => role == ModelRole.Character
            ? flags.CharacterOutlineStyle : null;
        if (frame.Materials.All(flags => flags.GiToonResponseOverride == response
            && flags.CharacterToonResponse == MainLight(flags) && flags.CharacterOutlineStyle == Outline(flags)
            && flags.UseSceneLighting == sceneLighting && flags.PreserveDirectLightPalette == directPalette
            && flags.PhysicalStage == purpose.PhysicalStage && flags.UseMipmaps == useMipmaps)) return frame;
        return new(frame.Surface, frame.Outline, frame.OutlineOptions, frame.Options,
            frame.Materials.Select(flags => flags with { GiToonResponseOverride = response, CharacterToonResponse = MainLight(flags),
                CharacterOutlineStyle = Outline(flags), UseSceneLighting = sceneLighting,
                PhysicalStage = purpose.PhysicalStage, PreserveDirectLightPalette = directPalette, UseMipmaps = useMipmaps }), frame.Lighting, frame.EditorOverlay);
    }
}
