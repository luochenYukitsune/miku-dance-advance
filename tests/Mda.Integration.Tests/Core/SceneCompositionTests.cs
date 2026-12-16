// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Mda.App;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class SceneCompositionTests
{
    [Fact] public void MultipleObjectsRetainSourceOrderAndIndependentTransforms()
    {
        var source=EngineShowcaseScene.Create().Frame;var editor=new SceneCompositionEditor();
        var first=editor.Add("character","character.pmx",ModelRole.Character,source);
        Assert.Same(source.Surface,editor.Frame.Surface);
        Assert.Same(source.Outline,editor.Frame.Outline);
        Assert.Same(source.Options,editor.Frame.Options);
        Assert.All(editor.Frame.Materials,flags=>Assert.Equal(RayGiToonResponse.PreservePaletteBands,flags.GiToonResponseOverride));
        Assert.All(source.Materials,flags=>Assert.Null(flags.GiToonResponseOverride));
        Assert.Same(editor.Frame,editor.Frame);
        var second=editor.Add("environment","room.pmx",ModelRole.Environment,source);
        editor.SetTransform(second.Id,new(10,2,-3),Quaternion.CreateFromAxisAngle(Vector3.UnitY,.5f),2);
        var combined=editor.Frame;
        Assert.Equal(source.Surface.Snapshot.Vertices.Length*2,combined.Surface.Snapshot.Vertices.Length);
        Assert.Equal(source.Surface.Snapshot.Vertices[0],combined.Surface.Snapshot.Vertices[0]);
        var expected=Vector3.Transform(source.Surface.Snapshot.Vertices[0].Position,Matrix4x4.CreateScale(2)*Matrix4x4.CreateRotationY(.5f)*Matrix4x4.CreateTranslation(10,2,-3));
        Assert.InRange(Vector3.Distance(expected,combined.Surface.Snapshot.Vertices[source.Surface.Snapshot.Vertices.Length].Position),0,1e-5f);
        Assert.Equal(source.Surface.Snapshot.Materials[0].IndexCount,combined.Surface.Snapshot.Materials[0].IndexCount);
        Assert.Equal(source.Surface.Snapshot.Indices.Length,combined.Surface.Snapshot.Materials[source.Surface.Materials.Count].StartIndex);
        Assert.Equal(source.Surface.Snapshot.Vertices[0].Position,source.Outline!.Vertices[0].Position);
        Assert.Same(combined,editor.Frame);Assert.Equal(second.Id,editor.SelectedId);Assert.NotEqual(first.Id,second.Id);
    }
    [Fact] public void SelectionUndoAndRejectedTransformDoNotCorruptOtherObjects()
    {
        var source=EngineShowcaseScene.Create().Frame;var editor=new SceneCompositionEditor();
        var first=editor.Add("one","same.pmx",ModelRole.Character,source);var second=editor.Add("two","same.pmx",ModelRole.Prop,source);
        editor.SetTransform(first.Id,Vector3.UnitX,Quaternion.Identity,1);var moved=editor.Frame;
        Assert.Throws<ArgumentOutOfRangeException>(()=>editor.SetTransform(first.Id,Vector3.Zero,Quaternion.Identity,0));
        Assert.Same(moved,editor.Frame);editor.Undo();Assert.Equal(Vector3.Zero,editor.Objects[0].Position);
        editor.Redo();Assert.Equal(Vector3.UnitX,editor.Objects[0].Position);Assert.Equal(Vector3.Zero,editor.Objects[1].Position);
        editor.Remove(second.Id);Assert.Single(editor.Objects);editor.Undo();Assert.Equal(2,editor.Objects.Count);
    }
}
