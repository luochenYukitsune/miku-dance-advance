// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Formats;

namespace Mda.Integration.Tests;

internal static class ZeroBulletProjectFixture
{
    internal static void Populate(EditorProjectWorkspace workspace, string directory, bool cloth, bool coupled, bool shared)
    {
        Guid Add(string name, bool soft, bool near)
        {
            string path = Path.Combine(directory, name + ".pmx");
            File.WriteAllBytes(path, PmxWriter.ToBytes(VisibleModel(soft, near)));
            var asset = EditorProjectWorkspace.LoadModelAsset(path);
            var id = workspace.AddModel(path, asset, ModelRole.Character);
            workspace.BindMotion(id, BepuWorkflowFixture.TurnJumpAndCrouch());
            return id;
        }

        // A dynamic Near anchor needs a coupled world as soon as the model enters the scene.
        Guid first = Add("first", cloth && !coupled && !shared, false);
        workspace.Edit(edit => edit.Settings = edit.Settings with
        {
            Physics = edit.Settings.Physics with { CoupledSoftBodies = coupled, SharedWorld = shared }
        });
        if (shared || coupled)
        {
            Guid second = Add("second", cloth, coupled);
            if (shared)
                workspace.Edit(edit => edit.Composition.SetTransform(second, new(1.5f, 0, 0), Quaternion.Identity, 1));
            else
                workspace.RemoveModel(first);
        }
        workspace.Edit(edit => edit.SceneMotion = SceneMotionAsset.FromMotion(new VmdMotion
        {
            CameraKeyframes = [new() { Distance = -10, Interest = new(1, 3, 0), Rotation = new(-.5f, 0, 0), ViewAngle = 35 }]
        }, "camera.vmd"));
    }

    // The free cloth turns through its original plane as it hangs from its pin.
    // Both sides must remain visible when checking exported frames.
    private static PmxModel VisibleModel(bool cloth, bool near)
    {
        var source = BepuWorkflowFixture.Model(cloth, near);
        var material = new PmxMaterial
        {
            Name = "cloth", EnglishName = "", Diffuse = new(.8f, .3f, .15f, 1),
            Specular = Vector3.Zero, SpecularPower = 1, Ambient = new(.25f, .08f, .04f),
            DrawMode = PmxDrawModeFlags.BothFaces, EdgeColor = Vector4.Zero, EdgeSize = 0, TextureIndex = -1,
            SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate,
            ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
        };
        return new PmxModel
        {
            Header = source.Header, Name = source.Name, EnglishName = source.EnglishName,
            Comment = source.Comment, EnglishComment = source.EnglishComment,
            Vertices = source.Vertices, Faces = source.Faces, Materials = [material], Textures = source.Textures,
            Bones = source.Bones, Morphs = source.Morphs, DisplayFrames = source.DisplayFrames,
            RigidBodies = source.RigidBodies, Joints = source.Joints, SoftBodies = source.SoftBodies
        };
    }
}
