// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Mda.App;

internal static class EditorFailureLog
{
    internal static void Write(string source, Exception error, SceneLightingSnapshot? lighting = null,
        EditorUserDataPaths? paths = null)
    {
        try
        {
            var directory = Path.Combine((paths ?? EditorUserDataPaths.Current).RootDirectory, "Logs", "Editor");
            EditorUserDataPaths.EnsureNoReparse(directory);
            Directory.CreateDirectory(directory);
            var time = DateTimeOffset.UtcNow;
            var path = Path.Combine(directory, $"{time:yyyyMMdd-HHmmss-fff}-{source}-{Guid.NewGuid():N}.log");
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.WriteLine($"MDA {typeof(Program).Assembly.GetName().Version} | {source} | {time:O}");
            if (lighting is not null)
            {
                writer.WriteLine($"Authored lights: {lighting.Lights.Count}");
                writer.WriteLine($"Enabled lights: {lighting.EffectiveLights.Count(light => light.Enabled)}");
                writer.WriteLine($"Enabled shadow lights: {lighting.EffectiveLights.Count(light => light.Enabled && light.CastShadows)}");
            }
            writer.WriteLine(error);
        }
        catch (Exception)
        {
            // Diagnostics must never interrupt error reporting or renderer recovery.
        }
    }
}
