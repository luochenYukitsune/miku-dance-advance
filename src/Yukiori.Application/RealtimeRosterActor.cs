// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>
/// Experimental headless realtime actor input for <see cref="RealtimeRosterSession"/>.
/// Carries only runtime-required character assets and world placement, without requiring
/// editor objects, file paths, timelines or project documents. Not part of the stable 1.0.0 single-character SDK contract.
/// </summary>
public sealed record RealtimeRosterActor
{
    private static readonly OriginalOutlineOptions DefaultOutlineOptions =
        new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1);

    public RealtimeRosterActor(
        Guid id,
        PmxModel model,
        VmdMotion motion,
        OriginalFrameScene? source = null,
        Vector3 position = default,
        Quaternion? rotation = null,
        float scale = 1f,
        string? name = null,
        bool ikEnabled = true,
        bool morphsEnabled = true,
        SceneMotionDetachment? detachment = null)
    {
        Id = id;
        Model = model ?? throw new ArgumentNullException(nameof(model));
        Motion = motion ?? throw new ArgumentNullException(nameof(motion));
        Source = source;
        Position = position;
        Rotation = rotation ?? Quaternion.Identity;
        Scale = scale;
        Name = string.IsNullOrWhiteSpace(name)
            ? (!string.IsNullOrWhiteSpace(model.Name) ? model.Name : id.ToString("D"))
            : name;
        IkEnabled = ikEnabled;
        MorphsEnabled = morphsEnabled;
        Detachment = detachment;
    }

    public Guid Id { get; init; }
    public PmxModel Model { get; init; }
    public VmdMotion Motion { get; init; }

    /// <summary>
    /// Optional pre-prepared immutable rest-pose frame (e.g. with host textures or style metadata).
    /// When supplied, the session reuses it directly without rebuilding. When null, a default rest pose
    /// is prepared once via <see cref="PmxCharacterLoader.PrepareRestPose"/>.
    /// </summary>
    public OriginalFrameScene? Source { get; init; }
    public Vector3 Position { get; init; }
    public Quaternion Rotation { get; init; }
    public float Scale { get; init; }
    public string Name { get; init; }
    public bool IkEnabled { get; init; }
    public bool MorphsEnabled { get; init; }
    public SceneMotionDetachment? Detachment { get; init; }

    public Matrix4x4 World =>
        Matrix4x4.CreateScale(Scale)
        * Matrix4x4.CreateFromQuaternion(Rotation)
        * Matrix4x4.CreateTranslation(Position);

    /// <summary>Prepares a reusable static rest-pose source frame from a PMX model without editor types.</summary>
    public static OriginalFrameScene PrepareRestSource(
        PmxModel model,
        Func<string, SceneTexture?>? loadTexture = null,
        Func<int, SceneTexture?>? loadCommonToon = null,
        bool retainToonTextures = false,
        Func<SceneTexture?>? loadDefaultToon = null,
        OriginalOutlineOptions? outlineOptions = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(
            model, loadTexture, loadCommonToon, retainToonTextures, loadDefaultToon);
        return new OriginalFrameScene(
            surface, outline, outlineOptions ?? DefaultOutlineOptions,
            materials: PmxOriginalFrameAdapter.FromMaterials(model));
    }

    internal (RuntimeSceneObject RuntimeObject, SceneActorMotion Motion) ToRuntimePair()
    {
        if (Id == Guid.Empty)
            throw new ArgumentException("A realtime roster actor requires a non-empty object ID.", nameof(Id));
        var resolvedSource = Source ?? PrepareRestSource(Model);
        string resolvedName = string.IsNullOrWhiteSpace(Name)
            ? (!string.IsNullOrWhiteSpace(Model.Name) ? Model.Name : Id.ToString("D"))
            : Name;
        var runtimeObject = new RuntimeSceneObject(Id, resolvedName, ModelRole.Character, resolvedSource, Position, Rotation, Scale);
        var actorMotion = new SceneActorMotion(Id, Model, Motion, IkEnabled, MorphsEnabled, PhysicsEnabled: true)
        {
            Detachment = Detachment
        };
        return (runtimeObject, actorMotion);
    }
}
