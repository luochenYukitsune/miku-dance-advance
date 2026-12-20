// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mda.App;

/// <summary>Shared bounded-read and atomic-write storage for machine-local editor JSON files
/// (such as editor-preferences.json, editor-output.json, editor-preview-presets.json, and editor-layout.json).</summary>
internal static class EditorLocalJsonStorage
{
    private static readonly object StorageGate = new();

    /// <summary>Strict camelCase JSON options rejecting unmapped properties, duplicate keys, and deep nesting.</summary>
    internal static JsonSerializerOptions StrictJsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 16
    };

    /// <summary>Reads a local JSON file up to <paramref name="maxBytes"/> bytes; returns <c>null</c> if missing.</summary>
    internal static byte[]? ReadBounded(string path, int maxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        lock (StorageGate)
        {
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length < 1 || input.Length > maxBytes)
                    throw new InvalidDataException(EditorLocalization.Text("设置文件大小超出范围。"));
                using var buffer = new MemoryStream();
                byte[] block = new byte[8192];
                while (true)
                {
                    int read = input.Read(block, 0, Math.Min(block.Length, maxBytes + 1 - checked((int)buffer.Length)));
                    if (read == 0) break;
                    buffer.Write(block, 0, read);
                    if (buffer.Length > maxBytes)
                        throw new InvalidDataException(EditorLocalization.Text("设置文件大小超出范围。"));
                }
                return buffer.ToArray();
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }
    }

    /// <summary>Flushes bytes to a sibling temporary file and atomically replaces <paramref name="path"/>.</summary>
    internal static void WriteAtomic(string path, byte[] bytes, int maxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        if (bytes.Length < 1 || bytes.Length > maxBytes)
            throw new InvalidDataException(EditorLocalization.Text("设置文件大小超出范围。"));
        string destination = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(destination)!;
        lock (StorageGate)
        {
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, "." + Path.GetFileName(destination) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(bytes);
                    output.Flush(flushToDisk: true);
                }
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Returns whether <paramref name="error"/> is a recoverable local-storage or payload validation failure.</summary>
    internal static bool IsStorageFailure(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException or OverflowException;
}
