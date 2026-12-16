// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Text;

namespace Yukiori.Rendering.D3D12;

internal static class D3D12EmbeddedShaders
{
    private const string ResourcePrefix = "D3D12.Shaders.";
    private static readonly ConcurrentDictionary<string, string> RawCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> LineCache = new(StringComparer.Ordinal);

    internal static string ReadRaw(string resourceFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFileName);
        return RawCache.GetOrAdd(resourceFileName, static name =>
        {
            using var stream = typeof(D3D12EmbeddedShaders).Assembly.GetManifestResourceStream(ResourcePrefix + name)
                ?? throw new InvalidOperationException($"Missing embedded D3D12 shader resource: {ResourcePrefix}{name}");
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd().ReplaceLineEndings("\n");
        });
    }

    internal static string ReadWithLineDirective(string resourceFileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFileName);
        return LineCache.GetOrAdd(resourceFileName, static name =>
            $"#line 1 \"Shaders/{name}\"\n{ReadRaw(name)}");
    }

    internal static string PrependLineDirective(string resourceFileName, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resourceFileName);
        ArgumentNullException.ThrowIfNull(content);
        return $"#line 1 \"Shaders/{resourceFileName}\"\n{content}";
    }

    internal static IReadOnlyList<string> ListEmbeddedShaderNames()
    {
        return typeof(D3D12EmbeddedShaders).Assembly
            .GetManifestResourceNames()
            .Where(static n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Select(static n => n[ResourcePrefix.Length..])
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();
    }

    internal static (string? FileName, int LineNumber) GetSourceLocationAt(string source, int charIndex)
    {
        string? currentFile = null;
        int currentLine = 1;
        int pos = 0;
        while (pos < charIndex)
        {
            int nextNewline = source.IndexOf('\n', pos);
            if (nextNewline < 0 || nextNewline >= charIndex)
                break;

            string line = source[pos..nextNewline].Trim();
            if (TryParseLineDirective(line, out int lineNum, out string? file))
            {
                currentLine = lineNum;
                if (file is not null)
                    currentFile = file;
            }
            else
            {
                currentLine++;
            }
            pos = nextNewline + 1;
        }
        return (currentFile, currentLine);
    }

    internal static string InsertBeforeAnchorWithLineSync(string source, string anchor, string insertionWithLineDirective, string? errorMessage = null)
    {
        int index = source.IndexOf(anchor, StringComparison.Ordinal);
        if (index < 0)
            throw new InvalidOperationException(errorMessage ?? $"Shader anchor missing: {anchor}");

        var (file, line) = GetSourceLocationAt(source, index);
        var sb = new StringBuilder(source.Length + insertionWithLineDirective.Length + 64);
        sb.Append(source, 0, index);
        if (index > 0 && source[index - 1] != '\n')
            sb.Append('\n');
        sb.Append(insertionWithLineDirective);
        if (!insertionWithLineDirective.EndsWith('\n'))
            sb.Append('\n');
        if (file is not null)
            sb.Append("#line ").Append(line).Append(" \"").Append(file).Append("\"\n");
        sb.Append(source, index, source.Length - index);
        return sb.ToString();
    }

    internal static string InsertAfterAnchorWithLineSync(string source, string anchor, string insertionWithLineDirective, string? errorMessage = null)
    {
        int index = source.IndexOf(anchor, StringComparison.Ordinal);
        if (index < 0)
            throw new InvalidOperationException(errorMessage ?? $"Shader anchor missing: {anchor}");

        int after = index + anchor.Length;
        var (file, line) = GetSourceLocationAt(source, after);
        var sb = new StringBuilder(source.Length + insertionWithLineDirective.Length + 64);
        sb.Append(source, 0, after);
        sb.Append('\n');
        sb.Append(insertionWithLineDirective);
        if (!insertionWithLineDirective.EndsWith('\n'))
            sb.Append('\n');
        if (file is not null)
        {
            bool hasNewlineAfter = after < source.Length && source[after] == '\n';
            int resumeLine = hasNewlineAfter ? line + 1 : line;
            sb.Append("#line ").Append(resumeLine).Append(" \"").Append(file).Append('"');
            if (!hasNewlineAfter)
                sb.Append('\n');
        }
        sb.Append(source, after, source.Length - after);
        return sb.ToString();
    }

    internal static string ReplaceAnchorWithLineSync(string source, string anchor, string replacementWithLineDirective, string? errorMessage = null, int startIndex = 0)
    {
        int index = source.IndexOf(anchor, startIndex, StringComparison.Ordinal);
        if (index < 0)
            throw new InvalidOperationException(errorMessage ?? $"Shader anchor missing: {anchor}");

        return ReplaceSpanWithLineSync(source, index, anchor.Length, replacementWithLineDirective);
    }

    internal static string ReplaceSpanWithLineSync(string source, int index, int length, string replacementWithLineDirective)
    {
        int after = index + length;
        var (file, line) = GetSourceLocationAt(source, index);
        int newlinesInAnchor = 0;
        for (int i = index; i < after; i++)
        {
            if (source[i] == '\n')
                newlinesInAnchor++;
        }

        var sb = new StringBuilder(source.Length + replacementWithLineDirective.Length + 64);
        sb.Append(source, 0, index);
        if (index > 0 && source[index - 1] != '\n')
            sb.Append('\n');
        sb.Append(replacementWithLineDirective);
        if (!replacementWithLineDirective.EndsWith('\n'))
            sb.Append('\n');
        if (file is not null)
        {
            bool hasNewlineAfter = after < source.Length && source[after] == '\n';
            int resumeLine = line + newlinesInAnchor + (hasNewlineAfter ? 1 : 0);
            sb.Append("#line ").Append(resumeLine).Append(" \"").Append(file).Append('"');
            if (!hasNewlineAfter)
                sb.Append('\n');
        }
        sb.Append(source, after, source.Length - after);
        return sb.ToString();
    }

    internal static bool TryParseLineDirective(string trimmedLine, out int lineNumber, out string? fileName)
    {
        lineNumber = 0;
        fileName = null;
        if (!trimmedLine.StartsWith('#'))
            return false;
        var rest = trimmedLine.AsSpan(1).TrimStart();
        if (!rest.StartsWith("line", StringComparison.Ordinal))
            return false;
        var tail = rest[4..];
        if (tail.Length == 0 || !char.IsWhiteSpace(tail[0]))
            return false;
        tail = tail.TrimStart();
        int digits = 0;
        while (digits < tail.Length && char.IsAsciiDigit(tail[digits]))
            digits++;
        if (digits == 0 || !int.TryParse(tail[..digits], out lineNumber) || lineNumber < 1)
            return false;

        tail = tail[digits..].TrimStart();
        if (tail.Length >= 2 && tail[0] == '"')
        {
            int close = tail[1..].IndexOf('"');
            if (close < 0)
                return false;
            fileName = tail.Slice(1, close).ToString();
        }
        return true;
    }
}
