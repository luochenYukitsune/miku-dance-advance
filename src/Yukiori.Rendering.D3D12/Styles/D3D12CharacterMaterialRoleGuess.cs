// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Rendering.D3D12;

/// <summary>按 PMX 材质名猜测角色材质类型，供没有手动标记的材质使用。
/// 统一委托给 <see cref="MaterialSemanticClassifier.Guess"/>，避免子字符串误判；
/// 无法可靠归入脸/眼/发时一律保守回退至 Body。手动标记始终优先。</summary>
public static class D3D12CharacterMaterialRoleGuess
{
    public static D3D12CharacterMaterialRole Guess(string? materialName)
        => MaterialSemanticClassifier.Guess(materialName) switch
        {
            MaterialSemanticRole.Face or MaterialSemanticRole.Eyebrow => D3D12CharacterMaterialRole.Face,
            MaterialSemanticRole.Eye or MaterialSemanticRole.Eyelash => D3D12CharacterMaterialRole.Eye,
            MaterialSemanticRole.Hair => D3D12CharacterMaterialRole.Hair,
            _ => D3D12CharacterMaterialRole.Body,
        };
}
