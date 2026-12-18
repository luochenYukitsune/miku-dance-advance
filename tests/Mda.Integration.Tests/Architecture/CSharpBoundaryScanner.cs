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
        new(@"^(?:global\s+)?using\s+static\s+(?:global::)?(@?[A-Za-z_][A-Za-z0-9_]*(?:\s*\.\s*@?[A-Za-z_][A-Za-z0-9_]*)*)\s*$",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex UsingAliasPattern =
        new(@"^(?:global\s+)?using\s+@?([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+?)\s*$",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex UsingNamespacePattern =
        new(@"^(?:global\s+)?using\s+(?:global::)?(@?[A-Za-z_][A-Za-z0-9_]*(?:\s*\.\s*@?[A-Za-z_][A-Za-z0-9_]*)*)\s*$",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex NamespaceDeclPattern =
        new(@"^namespace\s+", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    // Intentionally excludes 'file' modifier because file-local types cannot be referenced across files.
    private static readonly Regex TopLevelTypeDeclPattern =
        new(@"^(?:(?:public|internal|private|protected|sealed|static|abstract|readonly|ref|unsafe|new|partial)\s+)*(?:class|record\s+struct|record\s+class|record|struct|interface|enum)\s+@?([A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static readonly Regex TopLevelDelegateDeclPattern =
        new(@"^(?:(?:public|internal|private|protected|unsafe|new)\s+)*delegate\s+(.+)$",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);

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

    /// <summary>Extracts a block-bodied method declaration and its body from comment/string-stripped C# code.
    /// Skips call sites (e.g. <c>Method(...);</c> or <c>obj.Method(...)</c>) and supports optional generic parameters.</summary>
    public static string ExtractMethodBlock(string strippedCode, string methodName)
    {
        ArgumentNullException.ThrowIfNull(strippedCode);
        ArgumentException.ThrowIfNullOrEmpty(methodName);

        int searchFrom = 0;
        while (searchFrom < strippedCode.Length)
        {
            int nameIndex = strippedCode.IndexOf(methodName, searchFrom, StringComparison.Ordinal);
            if (nameIndex < 0)
                break;

            searchFrom = nameIndex + methodName.Length;

            if (nameIndex > 0)
            {
                char prev = strippedCode[nameIndex - 1];
                if (char.IsLetterOrDigit(prev) || prev == '_' || prev == '.')
                    continue;
            }

            int pos = nameIndex + methodName.Length;
            while (pos < strippedCode.Length && char.IsWhiteSpace(strippedCode[pos])) pos++;

            if (pos < strippedCode.Length && strippedCode[pos] == '<')
            {
                int angleDepth = 0;
                while (pos < strippedCode.Length)
                {
                    if (strippedCode[pos] == '<') angleDepth++;
                    else if (strippedCode[pos] == '>')
                    {
                        angleDepth--;
                        pos++;
                        if (angleDepth == 0) break;
                        continue;
                    }
                    pos++;
                }
                if (angleDepth != 0) continue;
                while (pos < strippedCode.Length && char.IsWhiteSpace(strippedCode[pos])) pos++;
            }

            if (pos >= strippedCode.Length || strippedCode[pos] != '(')
                continue;

            int parenDepth = 0;
            while (pos < strippedCode.Length)
            {
                if (strippedCode[pos] == '(') parenDepth++;
                else if (strippedCode[pos] == ')')
                {
                    parenDepth--;
                    pos++;
                    if (parenDepth == 0) break;
                    continue;
                }
                pos++;
            }
            if (parenDepth != 0) continue;

            int braceStart = -1;
            while (pos < strippedCode.Length)
            {
                char ch = strippedCode[pos];
                if (ch == '{') { braceStart = pos; break; }
                if (ch == ';' || ch == ')' || ch == '}') break;
                if (ch == '=' && pos + 1 < strippedCode.Length && strippedCode[pos + 1] == '>') break;
                pos++;
            }

            if (braceStart < 0)
                continue;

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

        Assert.Fail($"Method '{methodName}' with block body not found.");
        return string.Empty;
    }

    public static void AssertNoForbiddenIdentifiers(string scope, CSharpFileScan scan, IEnumerable<string> forbidden)
    {
        var matches = scan.FindForbiddenIdentifiers(forbidden);
        if (matches.Count > 0)
            Assert.Fail($"3E boundary violation in {scope}: forbidden reference(s): {string.Join(", ", matches)}.");
    }

    public static void AssertNoForbiddenIdentifiers(string scope, string strippedCode, IEnumerable<string> forbidden)
    {
        var ids = ExtractIdentifiers(strippedCode);
        var matches = forbidden
            .Where(id => ids.Contains(id))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();
        if (matches.Length > 0)
            Assert.Fail($"3E boundary violation in {scope}: forbidden reference(s): {string.Join(", ", matches)}.");
    }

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
                // Alias qualifier (global:: / alias::) inside an interpolation hole is NOT a format specifier;
                // consume both colons together so the second ':' cannot trigger the format-specifier branch.
                if (c == ':' && next == ':')
                {
                    output.Append("::");
                    i += 2;
                    atLineStart = false;
                    continue;
                }

                // Format specifier inside an interpolation hole (outside parens/brackets/braces).
                if (c == ':')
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
        int i = 0;
        while (i < stripped.Length)
        {
            char c = stripped[i];
            if (c == '{')
            {
                depth++;
                statement.Clear();
                i++;
                continue;
            }
            if (c == '}')
            {
                if (depth > 0) depth--;
                statement.Clear();
                i++;
                continue;
            }

            if (depth > 1)
            {
                i++;
                continue;
            }

            if (statement.Length == 0)
            {
                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                if (c == '[')
                {
                    SkipAttributeBlock(stripped, ref i);
                    continue;
                }
            }

            if (c == ';')
            {
                string trimmed = statement.ToString().Trim();
                statement.Clear();

                var staticMatch = UsingStaticPattern.Match(trimmed);
                if (staticMatch.Success)
                {
                    staticTypes.Add(NormalizeTarget(staticMatch.Groups[1].Value));
                    i++;
                    continue;
                }

                var aliasMatch = UsingAliasPattern.Match(trimmed);
                if (aliasMatch.Success)
                {
                    string alias = aliasMatch.Groups[1].Value;
                    string target = NormalizeTarget(aliasMatch.Groups[2].Value);
                    if (!alias.Equals("var", StringComparison.Ordinal))
                        aliases[alias] = target;
                    i++;
                    continue;
                }

                var nsMatch = UsingNamespacePattern.Match(trimmed);
                if (nsMatch.Success)
                    namespaces.Add(NormalizeTarget(nsMatch.Groups[1].Value));
                i++;
                continue;
            }

            statement.Append(c);
            i++;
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
        int braceDepth = 0;
        int namespaceDepth = 0;
        var pending = new StringBuilder();
        int i = 0;

        while (i < stripped.Length)
        {
            char c = stripped[i];

            if (braceDepth == namespaceDepth)
            {
                if (pending.Length == 0)
                {
                    if (char.IsWhiteSpace(c))
                    {
                        i++;
                        continue;
                    }

                    // Skip single-line or multi-line attribute lists (including nested brackets/braces).
                    if (c == '[')
                    {
                        SkipAttributeBlock(stripped, ref i);
                        continue;
                    }
                }

                if (c == '{')
                {
                    string candidate = pending.ToString().Trim();
                    pending.Clear();
                    braceDepth++;
                    if (NamespaceDeclPattern.IsMatch(candidate))
                    {
                        namespaceDepth = braceDepth;
                    }
                    else if (TryMatchTopLevelType(candidate, out string typeName))
                    {
                        types.Add(typeName);
                    }
                    i++;
                    continue;
                }

                if (c == ';')
                {
                    string candidate = pending.ToString().Trim();
                    pending.Clear();
                    if (TryMatchTopLevelType(candidate, out string typeName))
                        types.Add(typeName);
                    i++;
                    continue;
                }

                if (c == '}')
                {
                    pending.Clear();
                    if (braceDepth > 0) braceDepth--;
                    if (braceDepth < namespaceDepth) namespaceDepth = braceDepth;
                    i++;
                    continue;
                }

                pending.Append(c);
                i++;
                continue;
            }

            if (c == '{')
            {
                braceDepth++;
            }
            else if (c == '}')
            {
                if (braceDepth > 0) braceDepth--;
                if (braceDepth < namespaceDepth) namespaceDepth = braceDepth;
            }
            i++;
        }

        return types.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool TryMatchTopLevelType(string candidate, out string typeName)
    {
        var typeMatch = TopLevelTypeDeclPattern.Match(candidate);
        if (typeMatch.Success)
        {
            typeName = typeMatch.Groups[1].Value;
            return true;
        }

        var delegateMatch = TopLevelDelegateDeclPattern.Match(candidate);
        if (delegateMatch.Success && TryExtractDelegateName(delegateMatch.Groups[1].Value, out typeName))
            return true;

        typeName = string.Empty;
        return false;
    }

    private static bool TryExtractDelegateName(string afterDelegate, out string delegateName)
    {
        delegateName = string.Empty;
        int i = 0;
        int length = afterDelegate.Length;

        static void SkipWhitespace(string s, ref int pos)
        {
            while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
        }

        static bool TryReadWord(string s, ref int pos, out string word)
        {
            int start = pos;
            if (pos < s.Length && s[pos] == '@') pos++;
            if (pos < s.Length && (char.IsLetter(s[pos]) || s[pos] == '_'))
            {
                pos++;
                while (pos < s.Length && (char.IsLetterOrDigit(s[pos]) || s[pos] == '_')) pos++;
                word = s[start..pos];
                return true;
            }
            pos = start;
            word = string.Empty;
            return false;
        }

        static bool SkipBalanced(string s, ref int pos, char open, char close)
        {
            if (pos >= s.Length || s[pos] != open) return false;
            int depth = 0;
            while (pos < s.Length)
            {
                if (s[pos] == open) depth++;
                else if (s[pos] == close)
                {
                    depth--;
                    pos++;
                    if (depth == 0) return true;
                    continue;
                }
                pos++;
            }
            return false;
        }

        while (true)
        {
            SkipWhitespace(afterDelegate, ref i);
            int saved = i;
            if (TryReadWord(afterDelegate, ref i, out string kw)
                && (kw.Equals("ref", StringComparison.Ordinal) || kw.Equals("readonly", StringComparison.Ordinal)))
                continue;
            i = saved;
            break;
        }

        SkipWhitespace(afterDelegate, ref i);
        if (i >= length) return false;

        if (afterDelegate[i] == '(')
        {
            if (!SkipBalanced(afterDelegate, ref i, '(', ')')) return false;
        }
        else
        {
            if (!TryReadWord(afterDelegate, ref i, out _)) return false;
            while (true)
            {
                SkipWhitespace(afterDelegate, ref i);
                if (i + 1 < length && afterDelegate[i] == ':' && afterDelegate[i + 1] == ':')
                {
                    i += 2;
                    SkipWhitespace(afterDelegate, ref i);
                    if (!TryReadWord(afterDelegate, ref i, out _)) return false;
                }
                else if (i < length && afterDelegate[i] == '.')
                {
                    i++;
                    SkipWhitespace(afterDelegate, ref i);
                    if (!TryReadWord(afterDelegate, ref i, out _)) return false;
                }
                else if (i < length && afterDelegate[i] == '<')
                {
                    if (!SkipBalanced(afterDelegate, ref i, '<', '>')) return false;
                }
                else
                {
                    break;
                }
            }
        }

        while (true)
        {
            SkipWhitespace(afterDelegate, ref i);
            if (i < length && (afterDelegate[i] == '?' || afterDelegate[i] == '*'))
            {
                i++;
            }
            else if (i < length && afterDelegate[i] == '[')
            {
                if (!SkipBalanced(afterDelegate, ref i, '[', ']')) return false;
            }
            else
            {
                break;
            }
        }

        SkipWhitespace(afterDelegate, ref i);
        if (!TryReadWord(afterDelegate, ref i, out string rawName)) return false;
        string cleanName = rawName.StartsWith('@') ? rawName[1..] : rawName;

        SkipWhitespace(afterDelegate, ref i);
        if (i < length && (afterDelegate[i] == '<' || afterDelegate[i] == '('))
        {
            delegateName = cleanName;
            return true;
        }

        return false;
    }

    private static void SkipAttributeBlock(string text, ref int i)
    {
        int bracketDepth = 0;
        while (i < text.Length)
        {
            if (text[i] == '[') bracketDepth++;
            else if (text[i] == ']')
            {
                bracketDepth--;
                if (bracketDepth == 0)
                {
                    i++;
                    return;
                }
            }
            i++;
        }
    }
}
