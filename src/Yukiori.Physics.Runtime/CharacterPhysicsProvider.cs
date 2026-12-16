// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Bullet;

namespace Yukiori.Physics.Runtime;

/// <summary>Reusable solver factories. Each request transfers a fresh backend to the caller.
/// The default value disables physics and allocates no world.</summary>
public readonly struct CharacterPhysicsProvider
{
    private readonly Func<ICharacterPhysicsMutableBackend>? rigid;
    private readonly Func<ISoftBodyBackend>? soft;

    private CharacterPhysicsProvider(Func<ICharacterPhysicsMutableBackend> rigid, Func<ISoftBodyBackend> soft)
        => (this.rigid, this.soft) = (rigid, soft);

    public static CharacterPhysicsProvider Disabled => default;
    public bool IsEnabled => rigid is not null;

    public static CharacterPhysicsProvider BepuMmd(Vector3? gravity = null, float? groundY = 0, bool coupledSoftBodies = false)
        => new(() => new MmdBepuPhysicsBackend(gravity, groundY, coupledSoftBodies),
            () => new MmdBepuSoftBodyBackend(gravity, groundY));

    public static CharacterPhysicsProvider Bullet(Vector3? gravity = null, float? groundY = 0, bool coupledSoftBodies = false)
        => new(() => CreateBulletRigid(gravity, groundY, coupledSoftBodies), () => CreateBulletSoft(gravity, groundY));

    /// <summary>Legacy Bepu supports only independent soft content, supplied by Bullet.</summary>
    public static CharacterPhysicsProvider Bepu(Vector3? gravity = null, float? groundY = 0)
        => new(() => new BepuCharacterPhysicsBackend(gravity, groundY), () => CreateBulletSoft(gravity, groundY));

    /// <summary>For enabled actors only. Transfer ownership to the character or world before initialization.</summary>
    public ICharacterPhysicsMutableBackend CreateRigid()
        => rigid?.Invoke() ?? throw new InvalidOperationException("Character physics is disabled.");

    /// <summary>Creates an independent soft world. For coupled content use the rigid owner's binding instead.</summary>
    public ISoftBodyBackend CreateSoftBody()
        => soft?.Invoke() ?? throw new InvalidOperationException("Character physics is disabled.");

    /// <summary>Returns null when disabled. Otherwise the session owns the backend, including on initialization failure.</summary>
    public SharedCharacterPhysicsSession? CreateSharedWorld() => IsEnabled ? new(CreateRigid()) : null;

    // Managed-only callers must be able to JIT the factories without resolving the optional Bullet assembly.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ICharacterPhysicsMutableBackend CreateBulletRigid(Vector3? gravity, float? groundY, bool coupled)
        => new BulletCharacterPhysicsBackend(gravity, groundY, coupled);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ISoftBodyBackend CreateBulletSoft(Vector3? gravity, float? groundY)
        => new SoftBodyBulletBackend(gravity, groundY);
}
