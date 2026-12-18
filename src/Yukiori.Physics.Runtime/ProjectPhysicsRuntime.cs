// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;

namespace Yukiori.Physics.Runtime;

/// <summary>Resolves validated project physics policy into neutral <see cref="CharacterPhysicsProvider"/>
/// instances and solver backends, without depending on editor scene objects or project-provider adapters.</summary>
public static partial class ProjectPhysicsRuntime
{
    /// <summary>Resolves validated project physics settings into a reusable neutral solver provider,
    /// preserving v10+ <see cref="ProjectPhysicsBackend.BepuMmd"/> defaults and inherited legacy selections.</summary>
    public static CharacterPhysicsProvider ResolveProvider(ProjectPhysicsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Validate();
        return Resolve(settings);
    }

    /// <summary>Creates a rigid owner from validated project settings, without initializing a world.</summary>
    public static ICharacterPhysicsMutableBackend CreateRigid(ProjectPhysicsSettings settings)
        => ResolveProvider(settings).CreateRigid();

    /// <summary>Creates the requested owner. Without a saved project, HostDefault uses the new-project default.</summary>
    public static ICharacterPhysicsMutableBackend CreateRigid(ProjectPhysicsBackend backend,
        Vector3? gravity = null, float? groundY = 0, bool coupledSoftBodies = false)
        => Resolve(backend, gravity, groundY, coupledSoftBodies).CreateRigid();

    private static CharacterPhysicsProvider Resolve(ProjectPhysicsSettings settings)
        => Resolve(settings.EffectiveBackend, settings.Gravity, settings.GroundEnabled ? 0 : null,
            settings.CoupledSoftBodies);

    private static CharacterPhysicsProvider Resolve(ProjectPhysicsBackend backend,
        Vector3? gravity, float? groundY, bool coupledSoftBodies)
    {
        if (backend == ProjectPhysicsBackend.HostDefault) backend = ProjectPhysicsSettings.NewProjectDefault;
        return backend switch
        {
            ProjectPhysicsBackend.BepuMmd => CharacterPhysicsProvider.BepuMmd(gravity, groundY, coupledSoftBodies),
            ProjectPhysicsBackend.Bullet => CharacterPhysicsProvider.Bullet(gravity, groundY, coupledSoftBodies),
            ProjectPhysicsBackend.Bepu when !coupledSoftBodies => CharacterPhysicsProvider.Bepu(gravity, groundY),
            ProjectPhysicsBackend.Bepu => throw LegacyCouplingUnavailable(),
            _ => throw new ArgumentOutOfRangeException(nameof(backend), backend, "Unknown physics backend.")
        };
    }

    private static ProjectPhysicsCapabilityException LegacyCouplingUnavailable()
        => new(ProjectPhysicsBackend.Bepu, "coupledSoftBodies",
            "The legacy Bepu backend does not support coupled soft bodies. Select MMD BEPU or Bullet.");
}

/// <summary>A neutral failure identity lets hosts explain unsupported settings in their own language.</summary>
public sealed class ProjectPhysicsCapabilityException(ProjectPhysicsBackend backend, string capability, string message)
    : NotSupportedException(message)
{
    public ProjectPhysicsBackend Backend { get; } = backend;
    public string Capability { get; } = capability;
}
