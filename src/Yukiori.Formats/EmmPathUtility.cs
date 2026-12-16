// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;

namespace Yukiori.Formats;

internal static class EmmPathUtility
{
    internal static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static bool IsEffectFileValue(string value, bool namedSection)
        => value != "none" && (!namedSection || (value != "hide" && value != "main_default"));

    internal static string OriginalPath(string path, string workingDirectory)
    {
        TextValidity(path);
        if (string.IsNullOrWhiteSpace(path)) throw Invalid("EMM file identities must not be empty.");
        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' &&
            (path.Length == 2 || path[2] is not ('\\' or '/')))
        {
            if (!string.Equals(path[..2], workingDirectory[..2], StringComparison.OrdinalIgnoreCase))
                throw Invalid($"Drive-relative EMM path '{path}' has no frozen working directory for that drive.");
            path = Path.Combine(workingDirectory, path[2..]);
        }
        return Canonicalize(Path.GetFullPath(path, workingDirectory), nameof(path));
    }

    private static int TextValidity(string value)
    {
        if (value is null || value.Contains('\0')) throw Invalid("EMM runtime strings cannot be null or contain NUL.");
        int bytes;
        try { bytes = StrictUtf8.GetByteCount(value); }
        catch (EncoderFallbackException error) { throw new ArgumentException("EMM runtime strings require valid Unicode for strict UTF-8.", "plan", error); }
        if (bytes > 32767) throw Invalid("An EMM runtime string exceeds 32767 UTF-8 bytes.");
        return bytes;
    }

    private static ArgumentException Invalid(string message) => new(message, "plan");

    internal static string Canonicalize(string path, string parameter)
    {
        ArgumentNullException.ThrowIfNull(path, parameter);
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/'))
            throw new ArgumentException("An absolute Windows drive path is required.", parameter);
        if (path[^1] is '\\' or '/')
            throw new ArgumentException("An effect resource path must identify a file, not a directory path.", parameter);
        int bytes;
        try { bytes = StrictUtf8.GetByteCount(path); }
        catch (EncoderFallbackException error) { throw new ArgumentException("Effect resource paths must be valid Unicode for strict UTF-8 encoding.", parameter, error); }
        if (bytes > 32767) throw new ArgumentException("An effect resource path exceeds 32767 UTF-8 bytes.", parameter);
        for (var i = 2; i < path.Length; i++)
        {
            if (path[i] < 32 || path[i] is ':' or '<' or '>' or '"' or '|' or '?' or '*')
                throw new ArgumentException("An effect resource path contains an invalid Windows path character.", parameter);
        }
        var segments = new List<string>();
        foreach (var segment in path[3..].Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (segments.Count == 0) throw new ArgumentException("An effect resource path traverses above the drive root.", parameter);
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            if (segment.EndsWith(' ') || segment.EndsWith('.'))
                throw new ArgumentException("Trailing dots or spaces are not supported in effect resource paths.", parameter);
            var device = segment.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) || device.StartsWith("LPT", StringComparison.Ordinal)) &&
                device[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3')
                throw new ArgumentException("Reserved Windows device names are not supported in effect resource paths.", parameter);
            segments.Add(segment);
        }
        if (segments.Count == 0)
            throw new ArgumentException("An effect resource path must identify a file below the drive root.", parameter);
        return char.ToUpperInvariant(path[0]) + ":\\" + string.Join('\\', segments);
    }
}
