// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Mda.Integration.Tests.Architecture;

internal sealed record CSharpFileScan(
    string StrippedCode,
    IReadOnlyList<string> UsingNamespaces,
    IReadOnlyList<string> UsingStaticTypes,
    IReadOnlyDictionary<string, string> UsingAliases,
    IReadOnlyList<string> QualifiedNames,
    IReadOnlySet<string> Identifiers,
    IReadOnlyList<string> DeclaredTopLevelTypes)
{
    public IReadOnlyList<string> FindForbiddenIdentifiers(IEnumerable<string> forbidden)
        => forbidden
            .Where(id => Identifiers.Contains(id))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

    public IReadOnlyList<string> FindForbiddenNamespaceReferences(IEnumerable<string> forbiddenNamespaces)
    {
        var matches = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string ns in forbiddenNamespaces)
        {
            if (UsingNamespaces.Any(u => MatchesNamespace(u, ns) || MatchesNamespaceSuffix(u, ns)))
                matches.Add(ns);
            else if (UsingStaticTypes.Any(u => MatchesNamespace(u, ns) || MatchesNamespaceSuffix(u, ns)))
                matches.Add(ns);
            else if (UsingAliases.Values.Any(target => MatchesNamespace(target, ns) || MatchesNamespaceSuffix(target, ns)))
                matches.Add(ns);
            else if (QualifiedNames.Any(q => MatchesNamespace(q, ns) || MatchesNamespaceSuffix(q, ns)))
                matches.Add(ns);
        }

        return matches.ToArray();
    }

    private static bool MatchesNamespace(string candidate, string targetNamespace)
        => candidate.Equals(targetNamespace, StringComparison.Ordinal)
            || candidate.StartsWith(targetNamespace + ".", StringComparison.Ordinal);

    private static bool MatchesNamespaceSuffix(string qualifiedName, string targetNamespace)
    {
        // Match exact namespace or parent-relative suffixes at the start of a qualified name
        // (e.g. "Commands.CommandEnvelope" or "Application.Commands.CommandEnvelope" inside Yukiori.Application),
        // without false-matching unrelated member chains like "host.Commands.Count".
        int dot = targetNamespace.IndexOf('.');
        while (dot >= 0 && dot + 1 < targetNamespace.Length)
        {
            string suffix = targetNamespace[(dot + 1)..];
            if (qualifiedName.Equals(suffix, StringComparison.Ordinal)
                || qualifiedName.StartsWith(suffix + ".", StringComparison.Ordinal))
                return true;
            dot = targetNamespace.IndexOf('.', dot + 1);
        }

        return false;
    }
}

/// <summary>Zero-dependency lexical C# boundary scanner used across 3E architecture guards.
/// Strips comments, preprocessor directives, char/regular/verbatim/raw string literals while preserving
/// executable expressions inside interpolated strings, and extracts usings, aliases, qualified names,
/// identifiers (including verbatim <c>@id</c>), and top-level declared type names.</summary>
internal static class CSharpBoundaryScanner
{
    private static readonly Regex IdentifierPattern =
        new(@"@?([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant);

    private static readonly Regex QualifiedNamePattern =
        new(@"(?:global::)?@?[A-Za-z_][A-Za-z0-9_]*(?:\s*\.\s*@?[A-Za-z_][A-Za-z0-9_]*)+", RegexOptions.CultureInvariant);

    private static readonly Regex UsingStaticPattern =
        new(@"^(?:global\s+)?using\s+static\s+(?:global::)?([A-Za-z_][A-Za-z0-9_.]*)\s*$", RegexOptions.CultureInvariant);

    private static readonly Regex UsingAliasPattern =
        new(@"^(?:global\s+)?using\s+@?([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+?)\s*$", RegexOptions.CultureInvariant);

    private static readonly Regex UsingNamespacePattern =
        new(@"^(?:global\s+)?using\s+(?:global::)?([A-Za-z_][A-Za-z0-9_.]*)\s*$", RegexOptions.CultureInvariant);

    private static readonly Regex TopLevelTypeDeclPattern =
        new(@"^(?:(?:public|internal|private|protected|file)\s+)*(?:(?:sealed|static|abstract|readonly|ref|unsafe|new|partial)\s+)*(?:class|record\s+struct|record\s+class|record|struct|interface|enum)\s+@?([A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.CultureInvariant);

    public static CSharpFileScan ParseFile(string filePath)
        => Parse(File.ReadAllText(filePath));

    public static CSharpFileScan Parse(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        string stripped = StripCommentsAndStrings(source);
        var (usingNamespaces, usingStaticTypes, usingAliases) = ParseUsingDirectives(stripped);
        var qualifiedNames = ExtractQualifiedNames(stripped);
        var identifiers = ExtractIdentifiers(stripped);
        var topLevelTypes = ExtractTopLevelTypes(stripped);
        return new CSharpFileScan(
            stripped,
            usingNamespaces,
            usingStaticTypes,
            usingAliases,
            qualifiedNames,
            identifiers,
            topLevelTypes);
    }

    public static string StripCommentsAndStrings(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var output = new StringBuilder(source.Length);
        int i = 0;
        ScanCode(source, ref i, output, stopAtInterpolationClose: 0);
        return output.ToString();
    }

    public static string ExtractMethodBlock(string strippedCode, string methodName)
    {
        int nameIndex = strippedCode.IndexOf(methodName + "(", StringComparison.Ordinal);
        Assert.True(nameIndex >= 0, $"Method '{methodName}' not found.");
        int braceStart = strippedCode.IndexOf('{', nameIndex);
        Assert.True(braceStart >= 0, $"Opening brace for '{methodName}' not found.");
        int depth = 0;
        for (int i = braceStart; i < strippedCode.Length; i++)
        {
            if (strippedCode[i] == '{') depth++;
            else if (strippedCode[i] == '}')
            {
                depth--;
                if (depth == 0) return strippedCode[nameIndex..(i + 1)];
            }
        }
        throw new InvalidOperationException($"Unbalanced braces in '{methodName}'.");
    }

    public static void AssertNoForbiddenIdentifiers(string scope, CSharpFileScan scan, IEnumerable<string> forbidden)
    {
        var matches = scan.FindForbiddenIdentifiers(forbidden);
        if (matches.Count > 0)
            Assert.Fail($"3E boundary violation in {scope}: forbidden reference(s): {string.Join(", ", matches)}.");
    }

    public static void AssertNoForbiddenIdentifiers(string scope, string strippedCode, IEnumerable<string> forbidden)
        => AssertNoForbiddenIdentifiers(scope, Parse(strippedCode), forbidden);

    public static void AssertNoForbiddenNamespaces(string scope, CSharpFileScan scan, IEnumerable<string> forbiddenNamespaces)
    {
        var matches = scan.FindForbiddenNamespaceReferences(forbiddenNamespaces);
        if (matches.Count > 0)
            Assert.Fail($"3E boundary violation in {scope}: forbidden namespace reference(s): {string.Join(", ", matches)}.");
    }

    public static void AssertHasIdentifier(string scope, CSharpFileScan scan, string required)
        => Assert.True(scan.Identifiers.Contains(required), $"Expected identifier '{required}' in {scope}.");

    private static void ScanCode(string source, ref int i, StringBuilder output, int stopAtInterpolationClose)
    {
        int length = source.Length;
        int braceDepth = 0;
        int parenDepth = 0;
        int bracketDepth = 0;
        bool atLineStart = stopAtInterpolationClose == 0;

        while (i < length)
        {
            char c = source[i];
            char next = i + 1 < length ? source[i + 1] : '\0';

            if (stopAtInterpolationClose > 0 && braceDepth == 0 && parenDepth == 0 && bracketDepth == 0)
            {
                // Format specifier inside an interpolation hole (outside parens/brackets/braces, excluding '::').
                if (c == ':' && next != ':')
                {
                    i++;
                    while (i < length && !HasConsecutive(source, i, '}', stopAtInterpolationClose))
                        i++;
                    if (i < length)
                        i += stopAtInterpolationClose;
                    output.Append(' ');
                    return;
                }

                if (HasConsecutive(source, i, '}', stopAtInterpolationClose))
                {
                    i += stopAtInterpolationClose;
                    output.Append(' ');
                    return;
                }
            }

            // Preprocessor directive lines (e.g. #region, #pragma, #if) are not type references.
            if (atLineStart && c == '#')
            {
                while (i < length && source[i] != '\n') i++;
                if (i < length)
                {
                    output.Append('\n');
                    i++;
                }
                atLineStart = true;
                continue;
            }

            // Single-line comment
            if (c == '/' && next == '/')
            {
                i += 2;
                while (i < length && source[i] != '\n') i++;
                if (i < length)
                {
                    output.Append('\n');
                    i++;
                    atLineStart = stopAtInterpolationClose == 0;
                }
                continue;
            }

            // Multi-line comment
            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < length && !(source[i] == '*' && source[i + 1] == '/')) i++;
                i = Math.Min(i + 2, length);
                output.Append(' ');
                continue;
            }

            // Raw / raw-interpolated string literals: $..."""...""" or """..."""
            if (TryScanRawString(source, ref i, output))
            {
                atLineStart = false;
                continue;
            }

            // Verbatim interpolated string: $@"..." or @$"..."
            if ((c == '$' && next == '@' && i + 2 < length && source[i + 2] == '"')
                || (c == '@' && next == '$' && i + 2 < length && source[i + 2] == '"'))
            {
                i += 3;
                ScanInterpolatedString(source, ref i, output, isVerbatim: true);
                atLineStart = false;
                continue;
            }

            // Regular interpolated string: $"..."
            if (c == '$' && next == '"')
            {
                i += 2;
                ScanInterpolatedString(source, ref i, output, isVerbatim: false);
                atLineStart = false;
                continue;
            }

            // Verbatim string literal: @"..."
            if (c == '@' && next == '"')
            {
                i += 2;
                while (i < length)
                {
                    if (source[i] == '"')
                    {
                        if (i + 1 < length && source[i + 1] == '"') { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                output.Append(' ');
                atLineStart = false;
                continue;
            }

            // Regular string literal or char literal
            if (c == '"' || c == '\'')
            {
                char quote = c;
                i++;
                while (i < length)
                {
                    if (source[i] == '\\' && i + 1 < length) { i += 2; continue; }
                    if (source[i] == quote) { i++; break; }
                    i++;
                }
                output.Append(' ');
                atLineStart = false;
                continue;
            }

            if (c == '{') braceDepth++;
            else if (c == '}' && braceDepth > 0) braceDepth--;
            else if (c == '(') parenDepth++;
            else if (c == ')' && parenDepth > 0) parenDepth--;
            else if (c == '[') bracketDepth++;
            else if (c == ']' && bracketDepth > 0) bracketDepth--;

            output.Append(c);
            if (c == '\n')
                atLineStart = stopAtInterpolationClose == 0;
            else if (c != ' ' && c != '\t' && c != '\r')
                atLineStart = false;
            i++;
        }
    }

    private static bool TryScanRawString(string source, ref int i, StringBuilder output)
    {
        int start = i;
        int length = source.Length;
        int dollars = 0;
        while (start + dollars < length && source[start + dollars] == '$')
            dollars++;

        int quoteStart = start + dollars;
        int quotes = 0;
        while (quoteStart + quotes < length && source[quoteStart + quotes] == '"')
            quotes++;

        if (quotes < 3)
            return false;

        i = quoteStart + quotes;
        output.Append(' ');

        while (i < length)
        {
            if (source[i] == '"')
            {
                int run = 0;
                while (i + run < length && source[i + run] == '"')
                    run++;
                i += run;
                if (run >= quotes)
                {
                    output.Append(' ');
                    return true;
                }
                continue;
            }

            if (dollars > 0 && source[i] == '{')
            {
                int run = 0;
                while (i + run < length && source[i + run] == '{')
                    run++;
                i += run;
                if (run >= dollars)
                {
                    // Last `dollars` braces open an interpolation hole; preceding braces are literal text.
                    output.Append(' ');
                    ScanCode(source, ref i, output, stopAtInterpolationClose: dollars);
                    output.Append(' ');
                }
                continue;
            }

            i++;
        }

        return true;
    }

    private static void ScanInterpolatedString(string source, ref int i, StringBuilder output, bool isVerbatim)
    {
        int length = source.Length;
        output.Append(' ');
        while (i < length)
        {
            char c = source[i];
            if (!isVerbatim && c == '\\' && i + 1 < length)
            {
                i += 2;
                continue;
            }

            if (c == '"')
            {
                if (isVerbatim && i + 1 < length && source[i + 1] == '"')
                {
                    i += 2;
                    continue;
                }
                i++;
                output.Append(' ');
                return;
            }

            if (c == '{')
            {
                if (i + 1 < length && source[i + 1] == '{')
                {
                    i += 2;
                    continue;
                }
                i++;
                output.Append(' ');
                ScanCode(source, ref i, output, stopAtInterpolationClose: 1);
                output.Append(' ');
                continue;
            }

            if (c == '}' && i + 1 < length && source[i + 1] == '}')
            {
                i += 2;
                continue;
            }

            i++;
        }
    }

    private static bool HasConsecutive(string source, int index, char expected, int count)
    {
        if (index + count > source.Length) return false;
        for (int k = 0; k < count; k++)
            if (source[index + k] != expected) return false;
        return true;
    }

    private static (IReadOnlyList<string> Namespaces, IReadOnlyList<string> StaticTypes, IReadOnlyDictionary<string, string> Aliases)
        ParseUsingDirectives(string stripped)
    {
        var namespaces = new List<string>();
        var staticTypes = new List<string>();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);

        // Using directives only appear outside type bodies (brace depth 0, or depth 1 inside block namespaces).
        int depth = 0;
        var statement = new StringBuilder();
        for (int i = 0; i < stripped.Length; i++)
        {
            char c = stripped[i];
            if (c == '{')
            {
                depth++;
                statement.Clear();
                continue;
            }
            if (c == '}')
            {
                if (depth > 0) depth--;
                statement.Clear();
                continue;
            }

            if (depth > 1) continue;

            if (c == ';')
            {
                string trimmed = statement.ToString().Trim();
                statement.Clear();
                if (!trimmed.StartsWith("using ", StringComparison.Ordinal)
                    && !trimmed.StartsWith("global using ", StringComparison.Ordinal))
                    continue;

                var staticMatch = UsingStaticPattern.Match(trimmed);
                if (staticMatch.Success)
                {
                    staticTypes.Add(staticMatch.Groups[1].Value);
                    continue;
                }

                var aliasMatch = UsingAliasPattern.Match(trimmed);
                if (aliasMatch.Success)
                {
                    string alias = aliasMatch.Groups[1].Value;
                    string target = NormalizeTarget(aliasMatch.Groups[2].Value);
                    if (!alias.Equals("var", StringComparison.Ordinal))
                        aliases[alias] = target;
                    continue;
                }

                var nsMatch = UsingNamespacePattern.Match(trimmed);
                if (nsMatch.Success)
                    namespaces.Add(nsMatch.Groups[1].Value);
                continue;
            }

            statement.Append(c);
        }

        return (namespaces, staticTypes, aliases);
    }

    private static string NormalizeTarget(string rawTarget)
    {
        string normalized = Regex.Replace(rawTarget.Trim(), @"\s+", string.Empty);
        if (normalized.StartsWith("global::", StringComparison.Ordinal))
            normalized = normalized["global::".Length..];
        int genericIndex = normalized.IndexOf('<');
        if (genericIndex >= 0)
            normalized = normalized[..genericIndex];
        return normalized.Replace("@", string.Empty, StringComparison.Ordinal);
    }

    private static IReadOnlyList<string> ExtractQualifiedNames(string stripped)
    {
        var results = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in QualifiedNamePattern.Matches(stripped))
        {
            string normalized = Regex.Replace(match.Value, @"\s+", string.Empty);
            if (normalized.StartsWith("global::", StringComparison.Ordinal))
                normalized = normalized["global::".Length..];
            normalized = normalized.Replace("@", string.Empty, StringComparison.Ordinal);
            results.Add(normalized);
        }

        return results.OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlySet<string> ExtractIdentifiers(string stripped)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in IdentifierPattern.Matches(stripped))
            ids.Add(match.Groups[1].Value);
        return ids;
    }

    private static IReadOnlyList<string> ExtractTopLevelTypes(string stripped)
    {
        var types = new List<string>();
        int depth = 0;
        bool blockNamespace = false;
        var pending = new StringBuilder();

        foreach (string rawLine in stripped.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith("namespace ", StringComparison.Ordinal) && !line.Contains(';'))
                blockNamespace = true;

            int targetDepth = blockNamespace ? 1 : 0;
            if (depth == targetDepth)
            {
                string withoutLeadingAttrs = StripLeadingAttributes(line);
                if (withoutLeadingAttrs.Length > 0)
                {
                    if (pending.Length > 0) pending.Append(' ');
                    pending.Append(withoutLeadingAttrs);
                    string candidate = pending.ToString().Trim();
                    var match = TopLevelTypeDeclPattern.Match(candidate);
                    if (match.Success)
                    {
                        types.Add(match.Groups[1].Value);
                        pending.Clear();
                    }
                    else if (line.Contains('{') || line.Contains(';'))
                    {
                        pending.Clear();
                    }
                }
            }
            else
            {
                pending.Clear();
            }

            foreach (char ch in line)
            {
                if (ch == '{') depth++;
                else if (ch == '}' && depth > 0) depth--;
            }
        }

        return types.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string StripLeadingAttributes(string line)
    {
        int i = 0;
        while (i < line.Length && line[i] == '[')
        {
            int bracketDepth = 0;
            while (i < line.Length)
            {
                if (line[i] == '[') bracketDepth++;
                else if (line[i] == ']')
                {
                    bracketDepth--;
                    if (bracketDepth == 0) { i++; break; }
                }
                i++;
            }
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        }
        return line[i..];
    }
}
