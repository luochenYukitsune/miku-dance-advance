// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;

namespace Yukiori.Application;

public sealed partial class SceneProjectSession
{
    public PmmCameraPose? CameraPose { get { RequireAlive(); return animation.CameraPose; } }
    public ScenePmmCameraParent? CameraParent { get { RequireAlive(); return animation.CameraParent; } }
    public Matrix4x4? CameraParentTransform { get { RequireAlive(); return animation.CameraParentTransform; } }
    public SceneCamera? Camera { get { RequireAlive(); return animation.Camera; } }
    public Matrix4x4? ResolveCameraParentTransform(PmmCameraPose pose)
    { RequireAlive(); return animation.ResolveCameraParentTransform(pose); }
}
