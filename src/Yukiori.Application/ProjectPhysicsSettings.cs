// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json.Serialization;

namespace Yukiori.Application;

public enum ProjectPhysicsBackend { HostDefault, Bullet, Bepu, BepuMmd }

/// <summary>Pure physics solver selection and world settings value contract,
/// decoupled from editor scene objects and project-provider adapter interfaces.</summary>
public sealed record ProjectPhysicsSettings
{
    public const ProjectPhysicsBackend NewProjectDefault = ProjectPhysicsBackend.BepuMmd;
    private ProjectPhysicsBackend backend;
    public ProjectPhysicsBackend Backend
    {
        get => backend;
        init
        {
            if (backend != value)
                DefaultRigidBackend = value == ProjectPhysicsBackend.HostDefault ? NewProjectDefault : null;
            backend = value;
        }
    }

    /// <summary>Concrete solver retained by an inherited project across saves and host updates.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectPhysicsBackend? DefaultRigidBackend { get; init; } = NewProjectDefault;

    [JsonIgnore]
    public ProjectPhysicsBackend EffectiveBackend => Backend == ProjectPhysicsBackend.HostDefault
        ? DefaultRigidBackend ?? throw new InvalidOperationException("Inherited physics requires a concrete default rigid backend.")
        : Backend;
    public bool SharedWorld { get; init; }
    /// <summary>Attach PMX soft content to the actual rigid owner. The selected host backend must supply the coupled capability.</summary>
    public bool CoupledSoftBodies { get; init; }
    public float GravityX { get; init; }
    public float GravityY { get; init; } = -98;
    public float GravityZ { get; init; }
    public bool GroundEnabled { get; init; } = true;
    [JsonIgnore] public Vector3 Gravity => new(GravityX, GravityY, GravityZ);
    public void Validate()
    {
        if (!Enum.IsDefined(Backend)) throw new ArgumentOutOfRangeException(nameof(Backend));
        if (Backend == ProjectPhysicsBackend.HostDefault
            ? DefaultRigidBackend is not (ProjectPhysicsBackend.Bullet or ProjectPhysicsBackend.Bepu or ProjectPhysicsBackend.BepuMmd)
            : DefaultRigidBackend.HasValue)
            throw new ArgumentException("Inherited physics must name a concrete default rigid backend; explicit physics must omit it.");
        if (!float.IsFinite(GravityX) || !float.IsFinite(GravityY) || !float.IsFinite(GravityZ)
            || Math.Abs(GravityX) > 1_000_000 || Math.Abs(GravityY) > 1_000_000 || Math.Abs(GravityZ) > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(GravityY), "Bounded finite gravity is required.");
    }
}
