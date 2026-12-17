// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats;
using Yukiori.Physics;

namespace Yukiori.Application;

public sealed record PmxCharacterPhysicsAdaptation(CharacterPhysicsDefinition Definition,IReadOnlyList<string> Diagnostics);

/// <summary>Only format mapping: numerical solver selection and lifetime belong to the caller.</summary>
public static class PmxCharacterPhysicsAdapter
{
    private static bool ValidPair(PmxJoint joint, int count) => (uint)joint.RigidBodyAIndex < (uint)count
        && (uint)joint.RigidBodyBIndex < (uint)count && joint.RigidBodyAIndex != joint.RigidBodyBIndex;

    public static bool HasNegativeSpringStiffness(PmxModel model) => model.Joints.Any(joint =>
        ValidPair(joint, model.RigidBodies.Count) && PhysicsJointDefinition.HasNegativeSpringStiffness(
            (byte)joint.Type, joint.SpringTranslationFactor, joint.SpringRotationFactor));

    public static PmxCharacterPhysicsAdaptation Convert(PmxModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var diagnostics=new List<string>();var joints=new List<PhysicsJointDefinition>();
        foreach(var joint in model.Joints)
        {
            if(!ValidPair(joint, model.RigidBodies.Count))
            {diagnostics.Add($"Joint '{joint.Name}' has no valid pair of rigid bodies; skipped like Saba.");continue;}
            joints.Add(new(joint.Name,joint.RigidBodyAIndex,joint.RigidBodyBIndex,(byte)joint.Type,joint.Translation,joint.Rotation,
                joint.TranslationLowerLimit,joint.TranslationUpperLimit,joint.RotationLowerLimit,joint.RotationUpperLimit,joint.SpringTranslationFactor,joint.SpringRotationFactor));
        }
        if(model.SoftBodies.Count>0)diagnostics.Add("PMX soft bodies use either an independent soft world or a coupled rigid/soft world. Physical Near anchors and reverse impulses require a coupled world.");
        var definition=new CharacterPhysicsDefinition(model.Bones.Select(b=>new PhysicsBoneDefinition(b.ParentIndex,Matrix4x4.CreateTranslation(b.Position))),
            model.RigidBodies.Select(b=>new PhysicsBodyDefinition(b.Name,b.BoneIndex,(PhysicsShapeKind)b.Shape,b.ShapeSize,b.Translation,b.Rotation,b.Mass,
                b.TranslationDamping,b.RotationDamping,b.Repulsion,b.Friction,b.Group,b.CollisionGroup,(PhysicsBodyMode)b.Operation)),joints);
        return new(definition,diagnostics.AsReadOnly());
    }
}
