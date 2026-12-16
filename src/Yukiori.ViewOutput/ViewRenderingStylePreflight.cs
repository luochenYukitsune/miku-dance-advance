// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Core;

namespace Yukiori.ViewOutput;

/// <summary>Optional adapter validation before a preview advances or an export seeks or opens its sink.
/// Validate all project references, including hidden objects. An unavailable preset must be resolved
/// explicitly by the host before rendering can continue; neutral owners do not choose a fallback.</summary>
public interface IViewRenderingStylePreflight
{
    void ValidateRenderingStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> bindings);
}
