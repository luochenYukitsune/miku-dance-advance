// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Yukiori.Application;

/// <summary>A retained model needs a volume-specific texture name that cannot be reproduced on extraction.</summary>
public sealed class PmaTextureAliasException(string modelPath, string reference, string texturePath)
    : IOException($"Cannot save original model '{modelPath}': texture '{reference}' depends on a local short name. " +
        $"Use the full relative path '{texturePath}' in the source model and reopen the project.")
{
    public string ModelPath { get; } = modelPath;
    public string Reference { get; } = reference;
    public string TexturePath { get; } = texturePath;
}

public static partial class PmaProjectStore
{
    // Read alternate names only for files we just extracted from the validated manifest.
    // A reference may mix long and short names at any level of the same directory tree.
    private sealed class OriginalTextureFiles(string root, LoadedFiles files, CancellationToken token)
    {
        private readonly HashSet<string> names = files.All.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, string>? aliases;

        public bool Register(string model, string reference, string logical)
        {
            bool local = !names.TryGetValue(logical, out string? stored);
            if (local)
            {
                if (!OperatingSystem.IsWindows()) return false;
                stored = ResolveAlias(logical);
            }
            int start = model.LastIndexOf('/') + 1;
            if (stored is null || !stored.AsSpan().StartsWith(model.AsSpan(0, start), ModelTexturePath.PathComparison))
                return false;

            if (local) files.LocalTextureNames.TryAdd(model, (reference, stored[start..]));
            files.RegisterModelFile(model, stored);
            return true;
        }

        private string? ResolveAlias(string logical)
        {
            aliases ??= ReadAliases();
            if (aliases.Count == 0) return null;
            string path = "";
            foreach (string segment in logical.Split('/'))
            {
                path = path.Length == 0 ? segment : path + "/" + segment;
                if (aliases.TryGetValue(path, out string? actual)) path = actual;
                if (path.Length > MaxLogicalPathLength) return null;
            }
            return names.TryGetValue(path, out string? stored) ? stored : null;
        }

        private Dictionary<string, string> ReadAliases()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // The extraction cache plus a legal member can exceed the Win32 MAX_PATH limit.
            string prefix = root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal)
                ? root : root.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + root[2..] : @"\\?\" + root;
            char[] buffer = new char[prefix.Length + MaxLogicalPathLength + 1];
            foreach (string member in names)
            {
                token.ThrowIfCancellationRequested();
                string absolute = Path.Combine(prefix, member.Replace('/', Path.DirectorySeparatorChar));
                uint length = GetShortPathName(absolute, buffer, (uint)buffer.Length);
                if (length > buffer.Length)
                {
                    buffer = new char[length];
                    length = GetShortPathName(absolute, buffer, (uint)buffer.Length);
                }
                if (length == 0 || length >= buffer.Length)
                    throw new IOException($"Cannot verify the extracted name of '{member}'.", new Win32Exception());

                // Compare from the leaf, ignoring any short names above the package root.
                ReadOnlySpan<char> alternate = buffer.AsSpan(0, (int)length);
                ReadOnlySpan<char> path = member;
                while (!path.IsEmpty)
                {
                    int start = path.LastIndexOf('/') + 1;
                    var leaf = Path.GetFileName(alternate);
                    if (!leaf.Equals(path[start..], StringComparison.OrdinalIgnoreCase))
                        result.TryAdd(string.Concat(path[..start], leaf), path.ToString());
                    if (start == 0) break;
                    path = path[..(start - 1)];
                    alternate = Path.GetDirectoryName(alternate);
                }
            }
            return result;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetShortPathName(string path, [Out] char[] buffer, uint capacity);
    }
}
