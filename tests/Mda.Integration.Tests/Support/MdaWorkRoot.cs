// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

// 测试的临时／验证文件根目录。
internal static class MdaWorkRoot
{
    public static string Root { get; } = Resolve();

    public static string Path(string relative) => System.IO.Path.Combine(Root, relative);

    private static string Resolve()
    {
        string? configured = Environment.GetEnvironmentVariable("MDA_WORK_ROOT");
        if (!string.IsNullOrWhiteSpace(configured))
            return System.IO.Path.GetFullPath(configured);
        return System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MDA-Work");
    }
}
