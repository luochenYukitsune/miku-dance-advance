// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

internal static class ProbeIdentity
{
    internal const string SlotToken = "SEEK_AA_TOKEN";
    internal sealed record Stamp(string Path, long Length, string Sha256, string? ProductVersion);
    internal sealed record Image(Stamp File, string Name, string Version, Guid Mvid, bool InfoPresent, string? Info);
    internal sealed record Loaded(string Token, int Pid, string Host, string[] Args, Image[] Images);

    internal static Stamp Inspect(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget != null) throw new InvalidDataException("Missing or redirected file.");
        using var stream = file.OpenRead();
        return new(file.FullName, file.Length, Convert.ToHexString(SHA256.HashData(stream)),
            file.Extension == ".json" ? null : FileVersionInfo.GetVersionInfo(path).ProductVersion);
    }

    private static Image LoadedImage(Assembly assembly)
    {
        var name = assembly.GetName();
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        return new(Inspect(assembly.Location), name.Name!, name.Version!.ToString(), assembly.ManifestModule.ModuleVersionId,
            info != null, info?.InformationalVersion);
    }

    internal static Image[] LoadedImages() =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && (a == Assembly.GetEntryAssembly() ||
                a.GetName().Name!.StartsWith("Yukiori.", StringComparison.Ordinal) ||
                a.GetName().Name is "BepuPhysics" or "BepuUtilities" or "ICSharpCode.SharpZipLib"))
            .Select(LoadedImage).OrderBy(i => i.Name, StringComparer.Ordinal).ToArray();

    // Called only after all samples have been printed. No startup hook on a measured process.
    internal static void RecordSlot()
    {
        if (Environment.GetEnvironmentVariable(SlotToken) is not { } token) return;
        if (token.Length != 32 || !token.All(char.IsAsciiHexDigitUpper))
            throw new InvalidDataException("Invalid slot token.");
        var record = new Loaded(token, Environment.ProcessId, Environment.ProcessPath!,
            Environment.GetCommandLineArgs(), LoadedImages());
        using var file = new FileStream(token + ".loaded.json", FileMode.CreateNew, FileAccess.Write);
        JsonSerializer.Serialize(file, record, JsonSerializerOptions.Web);
    }
}
