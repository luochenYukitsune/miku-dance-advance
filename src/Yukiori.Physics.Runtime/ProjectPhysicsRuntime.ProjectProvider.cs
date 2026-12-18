// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;

namespace Yukiori.Physics.Runtime;

/// <summary>Project-provider adapter bridge isolating <see cref="IProjectPhysicsBackendProvider"/>
/// from neutral solver creation in <see cref="CharacterPhysicsProvider"/> and
/// <see cref="ProjectPhysicsRuntime.ResolveProvider(ProjectPhysicsSettings)"/>.</summary>
public static partial class ProjectPhysicsRuntime
{
    /// <summary>Creates a provider whose backend calls each return a fresh owner. Pose initialization
    /// is host policy and does not advance the authored animation clock.</summary>
    public static IProjectPhysicsBackendProvider CreateProjectProvider(int poseInitializationSubsteps = 120)
        => new ProjectSettingsBackendProvider(
            (settings, _) => ResolveProvider(settings).CreateRigid(),
            settings => ResolveProvider(settings).CreateRigid(),
            (settings, _) => ResolveProvider(settings).CreateSoftBody(),
            poseInitializationSubsteps);
}
