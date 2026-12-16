// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Runtime.Loader;
using Xunit;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;

namespace Mda.Integration.Tests;

public sealed class BepuDependencyTests
{
    // Isolate the backend even if another test already loaded both dependencies.
    private sealed class MissingDependency(string name) : AssemblyLoadContext(isCollectible: true)
    {
        public readonly FileLoadException Failure = new("Unavailable solver dependency", name);
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name == name) throw Failure;
            if (assemblyName.Name == "BepuPhysics")
                return LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "BepuPhysics.dll"));
            return null;
        }
    }

    [Theory]
    [InlineData("BepuPhysics")]
    [InlineData("BepuUtilities")]
    public void SessionConstructionPreservesInitializationErrorAndClosesCandidate(string dependency)
    {
        var context = new MissingDependency(dependency);
        try
        {
            var type = typeof(MmdBepuPhysicsBackend);
            var isolated = context.LoadFromAssemblyPath(type.Assembly.Location).GetType(type.FullName!, true)!;
            var backend = (ICharacterPhysicsBackend)Activator.CreateInstance(isolated, Vector3.Zero, null, false)!;
            var error = Assert.Throws<FileLoadException>(() => new CharacterPhysicsSession(new([], [], []), backend));
            Assert.Same(context.Failure, error.GetBaseException());
            Assert.Contains(nameof(ICharacterPhysicsBackend.Initialize), error.StackTrace, StringComparison.Ordinal);
            Assert.Throws<ObjectDisposedException>(() => ((ICharacterGravityBackend)backend).SetGravity(Vector3.Zero));
            backend.Dispose();
            backend.Dispose();
        }
        finally { context.Unload(); }
    }
}
