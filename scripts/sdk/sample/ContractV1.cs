// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;

namespace CpuSample;

// Hand-written against the first local 1.0.0 kit. Never derive expectations from the package under test.
// Ordinary C# calls alone would silently accept changed optional values or an extra optional argument.
internal static class ContractV1
{
    private static readonly object Required = Missing.Value;
    private static readonly Type Actor = typeof(CharacterAnimationController);

    public static void Check()
    {
        // Tuple types omit element names. Cpu.cs reads Surface and Outline on each inferred result.
        var pose = typeof((OriginalStyleScene, OriginalOutlineData));
        Method(typeof(PmxCharacterLoader), "Load", Actor,
            ("pmx", typeof(Stream), Required), ("vmd", typeof(Stream), null),
            ("detachment", typeof(SceneMotionDetachment), null), ("ansiCodePage", typeof(int), 932),
            ("nameOverrides", typeof(IReadOnlyList<VmdNameOverride>), null), ("pmxOptions", typeof(PmxReadOptions), null));

        var frame = ("frame", typeof(double), (object?)Required);
        var ik = ("enableIk", typeof(bool), (object?)true);
        var morphs = ("enableMorphs", typeof(bool), (object?)true);
        Method(Actor, "SampleAt", pose, frame, ik, morphs);
        Method(Actor, "Advance", pose, frame, ("elapsedSeconds", typeof(double), Required),
            ik, morphs, ("applyImpulses", typeof(bool), true));
        Method(Actor, "ResetPhysics", pose, ("frame", typeof(uint), Required), ik, morphs);
        Method(Actor, "EnablePhysicsAt", typeof(void), ("backend", typeof(ICharacterPhysicsBackend), Required),
            frame, ik, morphs);
        Method(Actor, "DisablePhysics", typeof(void));
        Method(Actor, "Dispose", typeof(void));

        Property(Actor, "CurrentSample", pose);
        Property(Actor, "DurationFrames", typeof(uint));
        Property(Actor, "IsVisible", typeof(bool));
        Property(Actor, "BoneWorldMatrices", typeof(IReadOnlyList<Matrix4x4>));
        Property(Actor, "MorphChannels", typeof(CharacterMorphChannels));
        Property(Actor, "SupportsPhysics", typeof(bool));
        Property(Actor, "PhysicsEnabled", typeof(bool));
        Property(Actor, "PhysicsFaulted", typeof(bool));
        Property(Actor, "CleanupDiagnostics", typeof(IReadOnlyList<string>));
        Property(Actor, "Diagnostics", typeof(IReadOnlyList<string>));
        Property(typeof(CharacterMorphChannels), "TextureFactors", typeof(IReadOnlyList<PmxMaterialTextureFactors>));
    }

    private static void Property(Type owner, string name, Type type)
    {
        var property = owner.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        if (property?.PropertyType != type || property.GetMethod?.IsPublic != true)
            throw new InvalidOperationException($"v1 getter changed: {owner.Name}.{name}");
    }

    private static void Method(Type owner, string name, Type result,
        params (string Name, Type Type, object? Default)[] expected)
    {
        var flags = BindingFlags.Public | BindingFlags.ExactBinding |
            (owner == Actor ? BindingFlags.Instance : BindingFlags.Static);
        var method = owner.GetMethod(name, flags, null, expected.Select(p => p.Type).ToArray(), null);
        if (method?.ReturnType != result)
            throw new InvalidOperationException($"v1 signature changed: {owner.Name}.{name}");

        foreach (var (actual, parameter) in method.GetParameters().Zip(expected))
        {
            bool optional = !ReferenceEquals(parameter.Default, Required);
            if (actual.Name != parameter.Name || actual.IsOptional != optional ||
                (optional && (!actual.HasDefaultValue || !Equals(actual.DefaultValue, parameter.Default))))
                throw new InvalidOperationException($"v1 parameter changed: {owner.Name}.{name}.{parameter.Name}");
        }
    }
}
