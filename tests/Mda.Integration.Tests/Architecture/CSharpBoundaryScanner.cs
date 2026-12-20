// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Mda.Integration.Tests.Architecture;

internal enum PartialMemberKind
{
    Method,
    Field,
    Property,
    Event,
    NestedType
}

internal sealed record PartialMemberDeclaration(
    string Name,
    PartialMemberKind Kind,
    bool IsStatic,
    bool IsPartialSignatureOnly = false);

internal sealed record PartialTypeScan(
    string TypeName,
    IReadOnlyList<PartialMemberDeclaration> DeclaredMembers,
    IReadOnlySet<string> DirectMemberReferences,
    IReadOnlySet<string> SameTypeInstanceReferences,
    IReadOnlySet<string> NestedTypeStaticReferences);

internal sealed record CSharpFileScan(
    string StrippedCode,
    IReadOnlyList<string> UsingNamespaces,
    IReadOnlyList<string> UsingStaticTypes,
    IReadOnlyDictionary<string, string> UsingAliases,
    IReadOnlyList<string> QualifiedNames,
    IReadOnlySet<string> Identifiers,
    IReadOnlyList<string> DeclaredTopLevelTypes,
    IReadOnlyList<PartialTypeScan> PartialTypes,
    IReadOnlyDictionary<string, IReadOnlySet<string>> ExternalTypeMemberAccesses)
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
/// identifiers (including verbatim <c>@id</c>), top-level declared types, cross-module partial member scans
/// (with lexical block-scoped shadowing, nested partials, null-forgiving <c>!.</c>, and <c>with</c> expressions),
/// and external type member accesses (including <c>using static</c>, <c>using Alias</c>, and property receivers).
/// <para>Inherent lexical-scanner boundaries without Roslyn semantic binding: chained call return types
/// (<c>GetSession().Member()</c>), indexer receiver element types (<c>sessions[0].Member()</c>),
/// inferred <c>var</c> from method returns (<c>var s = GetSession(); s.Member();</c>), and instance-syntax
/// extension method calls on <c>partial static class</c> remain outside static lexical inference.</para></summary>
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
        var tokens = Tokenize(stripped);
        var partialTypes = ExtractPartialTypeScans(tokens);
        var externalMemberAccesses = ExtractExternalTypeMemberAccesses(tokens, usingStaticTypes, usingAliases);
        return new CSharpFileScan(
            stripped,
            usingNamespaces,
            usingStaticTypes,
            usingAliases,
            qualifiedNames,
            identifiers,
            topLevelTypes,
            partialTypes,
            externalMemberAccesses);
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

    private enum TokenKind { Identifier, Number, Symbol }

    private readonly record struct Token(TokenKind Kind, string Text, bool IsVerbatim = false);

    private static readonly HashSet<string> MemberModifierKeywords = new(StringComparer.Ordinal)
    {
        "public", "private", "protected", "internal", "static", "readonly", "volatile",
        "const", "new", "virtual", "override", "abstract", "sealed", "extern", "unsafe",
        "async", "ref", "partial", "required", "fixed", "scoped", "file"
    };

    private static readonly HashSet<string> CSharpKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "async", "await", "base", "bool", "break", "byte", "case", "catch",
        "char", "checked", "class", "const", "continue", "decimal", "default", "delegate", "do",
        "double", "else", "enum", "event", "explicit", "extern", "false", "finally", "fixed",
        "float", "for", "foreach", "get", "global", "goto", "if", "implicit", "in", "init",
        "int", "interface", "internal", "is", "lock", "long", "nameof", "namespace", "new",
        "nint", "not", "notnull", "nuint", "null", "object", "operator", "or", "out", "override",
        "params", "partial", "private", "protected", "public", "readonly", "record", "ref",
        "remove", "required", "return", "sbyte", "scoped", "sealed", "set", "short", "sizeof",
        "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try",
        "typeof", "uint", "ulong", "unchecked", "unmanaged", "unsafe", "ushort", "using",
        "value", "var", "virtual", "void", "volatile", "when", "where", "while", "with", "yield",
        "add", "and", "dynamic", "file"
    };

    private static readonly HashSet<string> PredefinedTypeKeywords = new(StringComparer.Ordinal)
    {
        "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong",
        "nint", "nuint", "float", "double", "decimal", "char", "string", "object",
        "dynamic", "void"
    };

    private static readonly HashSet<string> PrimitiveTypeKeywords = new(StringComparer.Ordinal)
    {
        "int", "uint", "long", "ulong", "short", "ushort", "byte", "sbyte",
        "bool", "double", "float", "decimal", "string", "char", "object", "nint", "nuint"
    };

    private static List<Token> Tokenize(string stripped)
    {
        var tokens = new List<Token>(stripped.Length / 4);
        int i = 0;
        int len = stripped.Length;
        while (i < len)
        {
            char c = stripped[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (c == '@' && i + 1 < len && (char.IsLetter(stripped[i + 1]) || stripped[i + 1] == '_'))
            {
                i++;
                int start = i;
                while (i < len && (char.IsLetterOrDigit(stripped[i]) || stripped[i] == '_')) i++;
                tokens.Add(new(TokenKind.Identifier, stripped[start..i], IsVerbatim: true));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                int start = i;
                while (i < len && (char.IsLetterOrDigit(stripped[i]) || stripped[i] == '_')) i++;
                tokens.Add(new(TokenKind.Identifier, stripped[start..i]));
                continue;
            }

            if (char.IsDigit(c))
            {
                int start = i;
                while (i < len && (char.IsLetterOrDigit(stripped[i]) || stripped[i] == '_')) i++;
                tokens.Add(new(TokenKind.Number, stripped[start..i]));
                continue;
            }

            if (i + 1 < len)
            {
                char next = stripped[i + 1];
                if ((c == ':' && next == ':') || (c == '=' && next == '>') || (c == '?' && next == '.')
                    || (c == '-' && next == '>') || (c == '?' && next == '?') || (c == '=' && next == '=')
                    || (c == '!' && next == '=') || (c == '<' && next == '=') || (c == '>' && next == '=')
                    || (c == '&' && next == '&') || (c == '|' && next == '|') || (c == '+' && next == '=')
                    || (c == '-' && next == '=') || (c == '+' && next == '+') || (c == '-' && next == '-'))
                {
                    tokens.Add(new(TokenKind.Symbol, stripped.Substring(i, 2)));
                    i += 2;
                    continue;
                }
            }

            tokens.Add(new(TokenKind.Symbol, stripped.Substring(i, 1)));
            i++;
        }

        return tokens;
    }

    private static IReadOnlyList<PartialTypeScan> ExtractPartialTypeScans(List<Token> tokens)
    {
        var scans = new List<PartialTypeScan>();
        int braceDepth = 0;
        int namespaceDepth = 0;
        int i = 0;
        int stmtStart = 0;

        while (i < tokens.Count)
        {
            var tok = tokens[i];
            if (braceDepth == namespaceDepth)
            {
                if (i == stmtStart && tok.Text == "[")
                {
                    SkipBalancedTokens(tokens, ref i, "[", "]");
                    stmtStart = i;
                    continue;
                }

                if (tok.Text == "{")
                {
                    int headerEnd = i;
                    int bodyStart = i + 1;
                    if (stmtStart < headerEnd && IsKeyword(tokens[stmtStart], "namespace"))
                    {
                        braceDepth++;
                        namespaceDepth = braceDepth;
                        i++;
                        stmtStart = i;
                        continue;
                    }

                    if (TryMatchPartialTopLevelType(tokens, stmtStart, headerEnd, out string typeName, out int nameIndex))
                    {
                        int closeBrace = FindMatchingBrace(tokens, i);
                        if (closeBrace > i)
                        {
                            ScanPartialType(typeName, tokens, nameIndex + 1, headerEnd, bodyStart, closeBrace, scans);
                            i = closeBrace + 1;
                            stmtStart = i;
                            continue;
                        }
                    }

                    braceDepth++;
                    i++;
                    stmtStart = i;
                    continue;
                }

                if (tok.Text == ";")
                {
                    if (TryMatchPartialTopLevelType(tokens, stmtStart, i, out string semiTypeName, out int semiNameIndex))
                        ScanPartialType(semiTypeName, tokens, semiNameIndex + 1, i, i, i, scans);
                    i++;
                    stmtStart = i;
                    continue;
                }

                if (tok.Text == "}")
                {
                    if (braceDepth > 0) braceDepth--;
                    if (braceDepth < namespaceDepth) namespaceDepth = braceDepth;
                    i++;
                    stmtStart = i;
                    continue;
                }

                i++;
                continue;
            }

            if (tok.Text == "{") braceDepth++;
            else if (tok.Text == "}")
            {
                if (braceDepth > 0) braceDepth--;
                if (braceDepth < namespaceDepth) namespaceDepth = braceDepth;
                if (braceDepth == namespaceDepth) stmtStart = i + 1;
            }
            i++;
        }

        return scans;
    }

    private static bool TryMatchPartialTopLevelType(List<Token> tokens, int start, int end, out string typeName, out int nameIndex)
    {
        typeName = string.Empty;
        nameIndex = -1;
        bool hasPartial = false;
        int i = start;
        while (i < end)
        {
            if (tokens[i].Text == "[")
            {
                SkipBalancedTokens(tokens, ref i, "[", "]");
                continue;
            }

            if (tokens[i].Kind != TokenKind.Identifier)
                return false;

            string text = tokens[i].Text;
            if (!tokens[i].IsVerbatim && text == "file")
                return false;
            if (!tokens[i].IsVerbatim && text == "partial")
            {
                hasPartial = true;
                i++;
                continue;
            }
            if (!tokens[i].IsVerbatim && MemberModifierKeywords.Contains(text))
            {
                i++;
                continue;
            }
            if (!tokens[i].IsVerbatim && (text is "class" or "struct" or "interface" or "record"))
            {
                if (!hasPartial) return false;
                i++;
                if (text == "record" && i < end && !tokens[i].IsVerbatim && tokens[i].Text is "class" or "struct")
                    i++;
                if (i < end && tokens[i].Kind == TokenKind.Identifier)
                {
                    typeName = tokens[i].Text;
                    nameIndex = i;
                    return true;
                }
                return false;
            }
            return false;
        }
        return false;
    }

    private static void ScanPartialType(
        string typeName, List<Token> tokens, int headerAfterName, int headerEnd, int bodyStart, int bodyEnd,
        List<PartialTypeScan> allScans)
    {
        var declared = new List<PartialMemberDeclaration>();
        var directRefs = new HashSet<string>(StringComparer.Ordinal);
        var sameTypeRefs = new HashSet<string>(StringComparer.Ordinal);
        var nestedStaticRefs = new HashSet<string>(StringComparer.Ordinal);

        var typeLevelShadowed = new HashSet<string>(StringComparer.Ordinal);
        var typeLevelSameTypeVars = new HashSet<string>(StringComparer.Ordinal);

        string simpleTypeName = ExtractSimpleTypeName(typeName);

        // Extract primary constructor parameters or type parameters from the partial header.
        int h = headerAfterName;
        if (h < headerEnd && tokens[h].Text == "<")
        {
            int gtEnd = FindMatchingClose(tokens, h, "<", ">");
            if (gtEnd > h)
            {
                CollectTypeParameterNames(tokens, h + 1, gtEnd, typeLevelShadowed);
                h = gtEnd + 1;
            }
        }
        if (h < headerEnd && tokens[h].Text == "(")
        {
            int rpEnd = FindMatchingClose(tokens, h, "(", ")");
            if (rpEnd > h)
            {
                ExtractParameterNames(tokens, h + 1, rpEnd, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars);
                ScanTokenRange(tokens, h + 1, rpEnd, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                h = rpEnd + 1;
            }
        }
        if (h < headerEnd)
            ScanTokenRange(tokens, h, headerEnd, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);

        // First quick pass: collect field/property names in this partial typed as `simpleTypeName` so member bodies know them.
        CollectSameTypeFieldNames(tokens, bodyStart, bodyEnd, simpleTypeName, typeLevelSameTypeVars);

        int i = bodyStart;
        while (i < bodyEnd)
        {
            if (tokens[i].Text == ";") { i++; continue; }

            var attrRanges = new List<(int Start, int End)>();
            while (i < bodyEnd && tokens[i].Text == "[")
            {
                int aStart = i;
                SkipBalancedTokens(tokens, ref i, "[", "]");
                attrRanges.Add((aStart, i));
            }
            if (i >= bodyEnd) break;

            bool isStatic = false;
            bool isPartial = false;
            while (i < bodyEnd && tokens[i].Kind == TokenKind.Identifier && !tokens[i].IsVerbatim
                && MemberModifierKeywords.Contains(tokens[i].Text))
            {
                if (tokens[i].Text is "static" or "const") isStatic = true;
                if (tokens[i].Text == "partial") isPartial = true;
                i++;
            }
            if (i >= bodyEnd) break;

            foreach (var (aStart, aEnd) in attrRanges)
                ScanTokenRange(tokens, aStart, aEnd, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);

            // 1. Nested type declaration: class/struct/record/interface/enum
            if (IsTypeDeclarationKeyword(tokens, i, bodyEnd))
            {
                int kwIndex = i;
                i++;
                if (tokens[kwIndex].Text == "record" && i < bodyEnd && !tokens[i].IsVerbatim && tokens[i].Text is "class" or "struct")
                    i++;
                string nestedName = string.Empty;
                if (i < bodyEnd && tokens[i].Kind == TokenKind.Identifier)
                {
                    nestedName = tokens[i].Text;
                    declared.Add(new(nestedName, PartialMemberKind.NestedType, IsStatic: true));
                    i++;
                }
                int nestedStart = i;
                int nestedEnd = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanNestedTypeRange(tokens, nestedStart, nestedEnd, simpleTypeName, typeLevelSameTypeVars, nestedStaticRefs, sameTypeRefs);

                // Recursively scan nested `partial` types so cross-module nested partial splits cannot evade member guards.
                if (isPartial && nestedName.Length > 0)
                {
                    int nestedOpenBrace = FindTopLevelBrace(tokens, nestedStart, nestedEnd);
                    if (nestedOpenBrace >= nestedStart)
                    {
                        int nestedCloseBrace = FindMatchingBrace(tokens, nestedOpenBrace);
                        if (nestedCloseBrace > nestedOpenBrace && nestedCloseBrace < nestedEnd)
                        {
                            ScanPartialType($"{typeName}.{nestedName}", tokens, nestedStart, nestedOpenBrace,
                                nestedOpenBrace + 1, nestedCloseBrace, allScans);
                        }
                    }
                    else
                    {
                        int nestedSemiEnd = nestedEnd > nestedStart && tokens[nestedEnd - 1].Text == ";" ? nestedEnd - 1 : nestedEnd;
                        ScanPartialType($"{typeName}.{nestedName}", tokens, nestedStart, nestedSemiEnd,
                            nestedSemiEnd, nestedSemiEnd, allScans);
                    }
                }

                i = nestedEnd;
                continue;
            }

            // 2. Nested delegate declaration
            if (IsKeyword(tokens[i], "delegate"))
            {
                i++;
                int sigStart = i;
                int semi = AdvanceToTopLevelSemicolon(tokens, i, bodyEnd);
                if (TryExtractDelegateNameFromTokens(tokens, sigStart, semi, out string delName))
                    declared.Add(new(delName, PartialMemberKind.NestedType, IsStatic: true));
                ScanNestedTypeRange(tokens, sigStart, semi, simpleTypeName, typeLevelSameTypeVars, nestedStaticRefs, sameTypeRefs);
                i = semi < bodyEnd ? semi + 1 : bodyEnd;
                continue;
            }

            // 3. Event declaration
            if (IsKeyword(tokens[i], "event"))
            {
                i++;
                int typeStart = i;
                SkipTypeSyntax(tokens, ref i, bodyEnd);
                ScanTokenRange(tokens, typeStart, i, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);

                if (i < bodyEnd && tokens[i].Kind == TokenKind.Identifier)
                {
                    string evName = ReadMemberNameOrExplicitInterface(tokens, ref i, bodyEnd, out bool isExplicit);
                    if (!isExplicit && evName.Length > 0)
                        declared.Add(new(evName, PartialMemberKind.Event, isStatic));
                }

                if (i < bodyEnd && tokens[i].Text == "{")
                {
                    int close = FindMatchingBrace(tokens, i);
                    var evShadow = new HashSet<string>(typeLevelShadowed, StringComparer.Ordinal) { "value" };
                    ScanTokenRange(tokens, i + 1, close > i ? close : bodyEnd, simpleTypeName, evShadow, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                    i = close > i ? close + 1 : bodyEnd;
                }
                else
                {
                    ParseFieldDeclaratorTail(tokens, ref i, bodyEnd, simpleTypeName, isStatic, PartialMemberKind.Event,
                        typeLevelShadowed, typeLevelSameTypeVars, declared, directRefs, sameTypeRefs);
                }
                continue;
            }

            // 4. Finalizer: ~TypeName()
            if (tokens[i].Text == "~")
            {
                int end = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanTokenRange(tokens, i + 1, end, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                i = end;
                continue;
            }

            // 5. Conversion operator: implicit/explicit operator ...
            if (IsKeyword(tokens[i], "implicit") || IsKeyword(tokens[i], "explicit"))
            {
                int end = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanMethodLikeMember(tokens, i, end, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                i = end;
                continue;
            }

            // 6. Constructor: TypeName(...)
            if (tokens[i].Kind == TokenKind.Identifier && tokens[i].Text == simpleTypeName
                && i + 1 < bodyEnd && tokens[i + 1].Text == "(")
            {
                int end = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanMethodLikeMember(tokens, i + 1, end, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                i = end;
                continue;
            }

            // 7. Typed member: method, property, field, indexer, or operator
            int memberTypeStart = i;
            SkipTypeSyntax(tokens, ref i, bodyEnd);
            int memberTypeEnd = i;
            ScanTokenRange(tokens, memberTypeStart, memberTypeEnd, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);

            if (i >= bodyEnd) break;

            // Operator: Type operator +(...)
            if (IsKeyword(tokens[i], "operator"))
            {
                int end = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanMethodLikeMember(tokens, i, end, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                i = end;
                continue;
            }

            // Indexer: Type this[...]
            if (IsKeyword(tokens[i], "this") && i + 1 < bodyEnd && tokens[i + 1].Text == "[")
            {
                i = ScanIndexerMember(tokens, i + 1, bodyEnd, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                continue;
            }

            // Named member (method, property, explicit interface indexer, or field)
            string memberName = ReadMemberNameOrExplicitInterface(tokens, ref i, bodyEnd, out bool isExplicitImpl);
            if (memberName.Length == 0)
            {
                i = AdvanceMemberEnd(tokens, i, bodyEnd);
                continue;
            }

            // Explicit interface indexer: Type IFoo.this[...]
            if (isExplicitImpl && memberName == "this" && i < bodyEnd && tokens[i].Text == "[")
            {
                i = ScanIndexerMember(tokens, i, bodyEnd, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                continue;
            }

            var memberShadow = new HashSet<string>(typeLevelShadowed, StringComparer.Ordinal);
            var memberSameType = new HashSet<string>(typeLevelSameTypeVars, StringComparer.Ordinal);

            if (i < bodyEnd && tokens[i].Text == "<")
            {
                int gt = FindMatchingClose(tokens, i, "<", ">");
                if (gt > i)
                {
                    CollectTypeParameterNames(tokens, i + 1, gt, memberShadow);
                    i = gt + 1;
                }
            }

            if (i < bodyEnd && tokens[i].Text == "(")
            {
                // Method
                int rp = FindMatchingClose(tokens, i, "(", ")");
                if (rp > i)
                {
                    ExtractParameterNames(tokens, i + 1, rp, simpleTypeName, memberShadow, memberSameType);
                    ScanTokenRange(tokens, i + 1, rp, simpleTypeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                    i = rp + 1;
                }
                int bodyOrEnd = i;
                bool hasBody = false;
                while (i < bodyEnd)
                {
                    if (tokens[i].Text == "{")
                    {
                        hasBody = true;
                        int close = FindMatchingBrace(tokens, i);
                        ScanTokenRange(tokens, bodyOrEnd, close > i ? close : bodyEnd, simpleTypeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                        i = close > i ? close + 1 : bodyEnd;
                        break;
                    }
                    if (tokens[i].Text == "=>")
                    {
                        hasBody = true;
                        int semi = AdvanceToTopLevelSemicolon(tokens, i + 1, bodyEnd);
                        ScanTokenRange(tokens, bodyOrEnd, semi, simpleTypeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                        i = semi < bodyEnd ? semi + 1 : bodyEnd;
                        break;
                    }
                    if (tokens[i].Text == ";")
                    {
                        ScanTokenRange(tokens, bodyOrEnd, i, simpleTypeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                        i++;
                        break;
                    }
                    i++;
                }

                if (!isExplicitImpl)
                    declared.Add(new(memberName, PartialMemberKind.Method, isStatic, IsPartialSignatureOnly: isPartial && !hasBody));
                continue;
            }

            if (i < bodyEnd && (tokens[i].Text == "{" || tokens[i].Text == "=>"))
            {
                // Property
                if (!isExplicitImpl)
                    declared.Add(new(memberName, PartialMemberKind.Property, isStatic));
                memberShadow.Add("value");
                if (tokens[i].Text == "{")
                {
                    int close = FindMatchingBrace(tokens, i);
                    ScanTokenRange(tokens, i + 1, close > i ? close : bodyEnd, simpleTypeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                    i = close > i ? close + 1 : bodyEnd;
                    if (i < bodyEnd && tokens[i].Text == "=")
                    {
                        int semi = AdvanceToTopLevelSemicolon(tokens, i + 1, bodyEnd);
                        ScanTokenRange(tokens, i + 1, semi, simpleTypeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                        i = semi < bodyEnd ? semi + 1 : bodyEnd;
                    }
                }
                else
                {
                    int semi = AdvanceToTopLevelSemicolon(tokens, i + 1, bodyEnd);
                    ScanTokenRange(tokens, i + 1, semi, simpleTypeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                    i = semi < bodyEnd ? semi + 1 : bodyEnd;
                }
                continue;
            }

            // Field / const (possibly with multiple comma-separated declarators)
            if (!isExplicitImpl)
                declared.Add(new(memberName, PartialMemberKind.Field, isStatic));
            ParseFieldDeclaratorTail(tokens, ref i, bodyEnd, simpleTypeName, isStatic, PartialMemberKind.Field,
                typeLevelShadowed, typeLevelSameTypeVars, declared, directRefs, sameTypeRefs);
        }

        allScans.Add(new PartialTypeScan(typeName, declared, directRefs, sameTypeRefs, nestedStaticRefs));
    }

    private static int ScanIndexerMember(
        List<Token> tokens, int openBracketIndex, int bodyEnd, string typeName,
        HashSet<string> typeLevelShadowed, HashSet<string> typeLevelSameTypeVars,
        HashSet<string> directRefs, HashSet<string> sameTypeRefs)
    {
        int rb = FindMatchingClose(tokens, openBracketIndex, "[", "]");
        var idxShadow = new HashSet<string>(typeLevelShadowed, StringComparer.Ordinal) { "value" };
        var idxSameType = new HashSet<string>(typeLevelSameTypeVars, StringComparer.Ordinal);
        if (rb > openBracketIndex)
        {
            ExtractParameterNames(tokens, openBracketIndex + 1, rb, typeName, idxShadow, idxSameType);
            ScanTokenRange(tokens, openBracketIndex + 1, rb, typeName, idxShadow, idxSameType, directRefs, sameTypeRefs);
        }
        int afterBracket = rb > openBracketIndex ? rb + 1 : openBracketIndex + 1;
        int end = AdvanceMemberEnd(tokens, afterBracket, bodyEnd);
        ScanTokenRange(tokens, afterBracket, end, typeName, idxShadow, idxSameType, directRefs, sameTypeRefs);
        return end;
    }

    private static int FindTopLevelBrace(List<Token> tokens, int start, int end)
    {
        int paren = 0, bracket = 0;
        for (int k = start; k < end; k++)
        {
            string t = tokens[k].Text;
            if (t == "(") paren++;
            else if (t == ")" && paren > 0) paren--;
            else if (t == "[") bracket++;
            else if (t == "]" && bracket > 0) bracket--;
            else if (t == "{" && paren == 0 && bracket == 0) return k;
            else if (t == ";" && paren == 0 && bracket == 0) return -1;
        }
        return -1;
    }

    private static void ParseFieldDeclaratorTail(
        List<Token> tokens, ref int i, int limit, string typeName, bool isStatic, PartialMemberKind kind,
        HashSet<string> shadowed, HashSet<string> sameTypeVars,
        List<PartialMemberDeclaration> declared, HashSet<string> directRefs, HashSet<string> sameTypeRefs)
    {
        int exprStart = -1;
        int paren = 0, bracket = 0, brace = 0;
        while (i < limit)
        {
            string t = tokens[i].Text;
            if (t == "(") paren++;
            else if (t == ")" && paren > 0) paren--;
            else if (t == "[") bracket++;
            else if (t == "]" && bracket > 0) bracket--;
            else if (t == "{") brace++;
            else if (t == "}" && brace > 0) brace--;
            else if (paren == 0 && bracket == 0 && brace == 0)
            {
                if (t == "<" && exprStart >= 0 && TryFindGenericArgClose(tokens, i, limit, out int gtClose))
                {
                    i = gtClose + 1;
                    continue;
                }
                if (t == "=" && exprStart < 0)
                {
                    exprStart = i + 1;
                }
                else if (t == ",")
                {
                    if (exprStart >= 0)
                    {
                        ScanTokenRange(tokens, exprStart, i, typeName, shadowed, sameTypeVars, directRefs, sameTypeRefs);
                        exprStart = -1;
                    }
                    i++;
                    if (i < limit && tokens[i].Kind == TokenKind.Identifier)
                    {
                        declared.Add(new(tokens[i].Text, kind, isStatic));
                        i++;
                    }
                    continue;
                }
                else if (t == ";")
                {
                    if (exprStart >= 0)
                        ScanTokenRange(tokens, exprStart, i, typeName, shadowed, sameTypeVars, directRefs, sameTypeRefs);
                    i++;
                    return;
                }
            }
            i++;
        }
        if (exprStart >= 0)
            ScanTokenRange(tokens, exprStart, limit, typeName, shadowed, sameTypeVars, directRefs, sameTypeRefs);
    }

    private enum TypeItemState
    {
        ExpectTypeStart,
        AfterGlobal,
        ExpectQualifiedName,
        AfterRootTypeName,
        AfterTypeName,
        AfterGenericName,
        AfterClosedType,
        AfterNullable,
        AfterPointer,
        AfterArrayRank,
        AfterTupleElementName
    }

    private readonly record struct GenericScanFrame(char Kind, TypeItemState State, bool SeenNonEmpty, bool HasComma);

    private static bool IsCompleteTypeState(TypeItemState state) => state is
        TypeItemState.AfterRootTypeName
        or TypeItemState.AfterTypeName
        or TypeItemState.AfterGenericName
        or TypeItemState.AfterClosedType
        or TypeItemState.AfterNullable
        or TypeItemState.AfterPointer
        or TypeItemState.AfterArrayRank;

    private static bool TryFindGenericArgClose(List<Token> tokens, int openAngle, int limit, out int closeAngle)
    {
        closeAngle = -1;
        if (openAngle <= 0 || openAngle >= limit || tokens[openAngle].Text != "<")
            return false;

        var prev = tokens[openAngle - 1];
        if (prev.Kind != TokenKind.Identifier || (!prev.IsVerbatim && CSharpKeywords.Contains(prev.Text)))
            return false;

        // Track nested generic `<...>`, tuple `(...)`, and array-rank `[...]` frames with a closed per-item DFA.
        var stack = new List<GenericScanFrame>(4)
        {
            new('<', TypeItemState.ExpectTypeStart, SeenNonEmpty: false, HasComma: false)
        };

        for (int k = openAngle + 1; k < limit; k++)
        {
            var tok = tokens[k];
            string t = tok.Text;
            var top = stack[^1];

            // Inside array rank specifier `[...]`, only commas and closing `]` are valid (rejects indexers like `arr[idx]`).
            if (top.Kind == '[')
            {
                if (t == ",") continue;
                if (t == "]")
                {
                    stack.RemoveAt(stack.Count - 1);
                    var parent = stack[^1];
                    stack[^1] = parent with { State = TypeItemState.AfterArrayRank, SeenNonEmpty = true };
                    continue;
                }
                return false;
            }

            if (t == "<")
            {
                if (top.State is not (TypeItemState.AfterRootTypeName or TypeItemState.AfterTypeName))
                    return false;
                stack.Add(new('<', TypeItemState.ExpectTypeStart, SeenNonEmpty: false, HasComma: false));
                continue;
            }

            if (t == ">")
            {
                if (top.Kind != '<')
                    return false;
                // Accept a complete final type argument or an unbound generic (`Dictionary<,>` / `Func<,,>`).
                bool validClose = IsCompleteTypeState(top.State)
                    || (top.State == TypeItemState.ExpectTypeStart && top.HasComma && !top.SeenNonEmpty);
                if (!validClose)
                    return false;
                stack.RemoveAt(stack.Count - 1);
                if (stack.Count == 0)
                {
                    closeAngle = k;
                    return true;
                }
                var parent = stack[^1];
                stack[^1] = parent with { State = TypeItemState.AfterGenericName, SeenNonEmpty = true };
                continue;
            }

            if (t == "(")
            {
                // Tuple types only start an argument/element (never after a type token, qualifier, or unbound comma).
                if (top.State != TypeItemState.ExpectTypeStart || (top.Kind == '<' && top.HasComma && !top.SeenNonEmpty))
                    return false;
                stack.Add(new('(', TypeItemState.ExpectTypeStart, SeenNonEmpty: false, HasComma: false));
                continue;
            }

            if (t == ")")
            {
                // Parenthesized type syntax inside generic arguments must be a tuple type with >= 2 complete elements.
                if (top.Kind != '(' || !top.HasComma
                    || (!IsCompleteTypeState(top.State) && top.State != TypeItemState.AfterTupleElementName))
                {
                    return false;
                }
                stack.RemoveAt(stack.Count - 1);
                var parent = stack[^1];
                stack[^1] = parent with { State = TypeItemState.AfterClosedType, SeenNonEmpty = true };
                continue;
            }

            if (t == "[")
            {
                if (!IsCompleteTypeState(top.State))
                    return false;
                stack.Add(new('[', TypeItemState.ExpectTypeStart, SeenNonEmpty: false, HasComma: false));
                continue;
            }

            if (t == "]")
                return false;

            if (t == ",")
            {
                if (top.Kind == '<')
                {
                    if (IsCompleteTypeState(top.State))
                        stack[^1] = new('<', TypeItemState.ExpectTypeStart, SeenNonEmpty: true, HasComma: true);
                    else if (top.State == TypeItemState.ExpectTypeStart && !top.SeenNonEmpty)
                        stack[^1] = new('<', TypeItemState.ExpectTypeStart, SeenNonEmpty: false, HasComma: true);
                    else
                        return false;
                    continue;
                }

                // Tuple element separator inside `(...)`.
                if (!IsCompleteTypeState(top.State) && top.State != TypeItemState.AfterTupleElementName)
                    return false;
                stack[^1] = new('(', TypeItemState.ExpectTypeStart, SeenNonEmpty: true, HasComma: true);
                continue;
            }

            if (tok.Kind == TokenKind.Identifier)
            {
                if (top.Kind == '<' && top.HasComma && !top.SeenNonEmpty)
                    return false;

                if (top.State == TypeItemState.ExpectTypeStart)
                {
                    if (!tok.IsVerbatim && t == "global")
                        stack[^1] = top with { State = TypeItemState.AfterGlobal, SeenNonEmpty = true };
                    else if (!tok.IsVerbatim && PredefinedTypeKeywords.Contains(t))
                        stack[^1] = top with { State = TypeItemState.AfterClosedType, SeenNonEmpty = true };
                    else if (!tok.IsVerbatim && CSharpKeywords.Contains(t))
                        return false;
                    else
                        stack[^1] = top with { State = TypeItemState.AfterRootTypeName, SeenNonEmpty = true };
                    continue;
                }

                if (top.State == TypeItemState.ExpectQualifiedName)
                {
                    if (!tok.IsVerbatim && CSharpKeywords.Contains(t))
                        return false;
                    stack[^1] = top with { State = TypeItemState.AfterTypeName, SeenNonEmpty = true };
                    continue;
                }

                // Inside a tuple `(...)`, allow at most one optional element name identifier immediately after a complete type.
                if (top.Kind == '(' && IsCompleteTypeState(top.State))
                {
                    if (!tok.IsVerbatim && CSharpKeywords.Contains(t))
                        return false;
                    stack[^1] = top with { State = TypeItemState.AfterTupleElementName };
                    continue;
                }

                return false;
            }

            if (tok.Kind == TokenKind.Symbol)
            {
                if (t == ".")
                {
                    if (top.State is not (TypeItemState.AfterRootTypeName or TypeItemState.AfterTypeName or TypeItemState.AfterGenericName))
                        return false;
                    stack[^1] = top with { State = TypeItemState.ExpectQualifiedName };
                    continue;
                }

                if (t == "::")
                {
                    if (top.State is not (TypeItemState.AfterGlobal or TypeItemState.AfterRootTypeName))
                        return false;
                    stack[^1] = top with { State = TypeItemState.ExpectQualifiedName };
                    continue;
                }

                if (t == "?")
                {
                    if (top.State is not (TypeItemState.AfterRootTypeName or TypeItemState.AfterTypeName
                        or TypeItemState.AfterGenericName or TypeItemState.AfterClosedType or TypeItemState.AfterArrayRank))
                    {
                        return false;
                    }
                    stack[^1] = top with { State = TypeItemState.AfterNullable };
                    continue;
                }

                if (t == "*")
                {
                    if (top.State is not (TypeItemState.AfterRootTypeName or TypeItemState.AfterTypeName
                        or TypeItemState.AfterGenericName or TypeItemState.AfterClosedType or TypeItemState.AfterPointer))
                    {
                        return false;
                    }
                    stack[^1] = top with { State = TypeItemState.AfterPointer };
                    continue;
                }
            }

            return false;
        }
        return false;
    }

    private static bool TryFindGenericArgCloseInScan(
        List<Token> tokens, int openAngle, int limit, bool inGenericContext, out int closeAngle)
    {
        if (!TryFindGenericArgClose(tokens, openAngle, limit, out closeAngle))
            return false;

        int next = closeAngle + 1;
        if (next >= limit)
            return true;

        var after = tokens[next];
        if (after.Kind == TokenKind.Symbol)
        {
            if (after.Text == ">")
                return inGenericContext;

            return after.Text is "(" or ")" or "[" or "]" or "{" or "}"
                or "." or "," or ";" or ":" or "?" or "??"
                or "==" or "!=" or "&&" or "||" or "&" or "|" or "^" or "*" or "=>";
        }

        if (after.Kind == TokenKind.Identifier)
        {
            if (!after.IsVerbatim && after.Text is "is" or "as")
                return true;

            // `Generic<T1, T2> varName` and contextual pattern/clause keywords (`and`/`or`/`when`/`where`)
            // are only valid when the type itself begins at a declaration or pattern boundary,
            // never after an expression operator such as `=>` (prevents `a < b, c > d` / `a < b, c > where` comparisons from looking generic).
            int typeHead = openAngle - 1;
            while (typeHead >= 2 && tokens[typeHead - 1].Text is "." or "::"
                && tokens[typeHead - 2].Kind == TokenKind.Identifier)
            {
                typeHead -= 2;
            }
            if (typeHead == 0)
                return true;

            var before = tokens[typeHead - 1];
            return before.Text is "{" or ";" or "(" or "," or "]"
                || (!before.IsVerbatim && before.Text is "is" or "not" or "case" or "out" or "in" or "ref"
                    or "readonly" or "scoped" or "using" or "for" or "foreach" or "catch" or "else" or "and" or "or");
        }

        return false;
    }

    private static void CollectSameTypeFieldNames(
        List<Token> tokens, int bodyStart, int bodyEnd, string typeName, HashSet<string> sameTypeVars)
    {
        int braceDepth = 0;
        for (int k = bodyStart; k < bodyEnd; k++)
        {
            if (tokens[k].Text == "{") { braceDepth++; continue; }
            if (tokens[k].Text == "}") { if (braceDepth > 0) braceDepth--; continue; }
            if (braceDepth != 0) continue;
            if (tokens[k].Kind == TokenKind.Identifier && tokens[k].Text == typeName)
            {
                int next = k + 1;
                if (next < bodyEnd && tokens[next].Text == "<" && TryFindGenericArgClose(tokens, next, bodyEnd, out int gtClose))
                    next = gtClose + 1;
                if (next < bodyEnd && tokens[next].Text == "?") next++;
                if (next < bodyEnd && tokens[next].Kind == TokenKind.Identifier
                    && (!CSharpKeywords.Contains(tokens[next].Text) || tokens[next].IsVerbatim)
                    && next + 1 < bodyEnd && tokens[next + 1].Text is ";" or "=" or "," or "{" or "=>")
                {
                    sameTypeVars.Add(tokens[next].Text);
                    if (tokens[next + 1].Text is "=" or ",")
                    {
                        // Also collect subsequent declarators in multi-field declarations: `Session a = ..., b;`
                        int scan = next + 1;
                        int p = 0, b = 0, br = 0;
                        while (scan < bodyEnd)
                        {
                            string st = tokens[scan].Text;
                            if (st == "(") p++;
                            else if (st == ")" && p > 0) p--;
                            else if (st == "[") b++;
                            else if (st == "]" && b > 0) b--;
                            else if (st == "{") br++;
                            else if (st == "}" && br > 0) br--;
                            else if (p == 0 && b == 0 && br == 0)
                            {
                                if (st == "<" && TryFindGenericArgClose(tokens, scan, bodyEnd, out int innerGt))
                                {
                                    scan = innerGt + 1;
                                    continue;
                                }
                                if (st == ";") break;
                                if (st == "," && scan + 1 < bodyEnd && tokens[scan + 1].Kind == TokenKind.Identifier
                                    && (!CSharpKeywords.Contains(tokens[scan + 1].Text) || tokens[scan + 1].IsVerbatim))
                                {
                                    sameTypeVars.Add(tokens[scan + 1].Text);
                                    scan += 2;
                                    continue;
                                }
                            }
                            scan++;
                        }
                    }
                }
            }
        }
    }

    private static void ScanMethodLikeMember(
        List<Token> tokens, int start, int end, string typeName,
        HashSet<string> parentShadowed, HashSet<string> parentSameTypeVars,
        HashSet<string> directRefs, HashSet<string> sameTypeRefs)
    {
        var shadow = new HashSet<string>(parentShadowed, StringComparer.Ordinal);
        var sameType = new HashSet<string>(parentSameTypeVars, StringComparer.Ordinal);
        int i = start;
        while (i < end && tokens[i].Text != "(") i++;
        if (i < end && tokens[i].Text == "(")
        {
            int rp = FindMatchingClose(tokens, i, "(", ")");
            if (rp > i)
            {
                ExtractParameterNames(tokens, i + 1, rp, typeName, shadow, sameType);
                ScanTokenRange(tokens, start, end, typeName, shadow, sameType, directRefs, sameTypeRefs);
                return;
            }
        }
        ScanTokenRange(tokens, start, end, typeName, shadow, sameType, directRefs, sameTypeRefs);
    }

    private static void ScanNestedTypeRange(
        List<Token> tokens, int start, int end, string enclosingTypeName,
        HashSet<string> enclosingSameTypeVars, HashSet<string> nestedStaticRefs, HashSet<string> sameTypeRefs)
    {
        var sameType = new HashSet<string>(enclosingSameTypeVars, StringComparer.Ordinal);
        var emptyShadow = new HashSet<string>(StringComparer.Ordinal);
        // Inside a nested type, unqualified identifiers can reference static members and nested types of the enclosing type.
        ScanTokenRange(tokens, start, end, enclosingTypeName, emptyShadow, sameType, nestedStaticRefs, sameTypeRefs);
    }

    private enum BraceScopeKind { Block, SwitchExpression, ObjectOrWithInitializer }
    private enum InitializerTargetKind { None, DirectThisType, SameTypeInstance, Other }
    private enum ScheduledDeclBinding { CurrentScope, PendingHeader, SkipOnly }

    private sealed class LexicalScopeFrame(
        BraceScopeKind kind,
        InitializerTargetKind initTarget,
        bool isTransient,
        bool isExprLambda,
        int anchorBraceDepth,
        int anchorParenDepth,
        int anchorBracketDepth,
        HashSet<string>? initialShadowed = null,
        HashSet<string>? initialSameTypeVars = null)
    {
        public BraceScopeKind Kind { get; } = kind;
        public InitializerTargetKind InitTarget { get; } = initTarget;
        public bool IsTransient { get; } = isTransient;
        public bool IsExprLambda { get; } = isExprLambda;
        public int AnchorBraceDepth { get; } = anchorBraceDepth;
        public int AnchorParenDepth { get; } = anchorParenDepth;
        public int AnchorBracketDepth { get; } = anchorBracketDepth;
        public int LocalParenDepth { get; set; }
        public int LocalBracketDepth { get; set; }
        public bool InSwitchArmBody { get; set; }
        public HashSet<string> Shadowed { get; } = initialShadowed is null
            ? new(StringComparer.Ordinal)
            : new(initialShadowed, StringComparer.Ordinal);
        public HashSet<string> SameTypeVars { get; } = initialSameTypeVars is null
            ? new(StringComparer.Ordinal)
            : new(initialSameTypeVars, StringComparer.Ordinal);
    }

    private static bool IsInScope(List<LexicalScopeFrame> scopes, string name, bool checkSameType)
    {
        for (int s = scopes.Count - 1; s >= 0; s--)
        {
            var set = checkSameType ? scopes[s].SameTypeVars : scopes[s].Shadowed;
            if (set.Contains(name)) return true;
        }
        return false;
    }

    private static LexicalScopeFrame CurrentBraceFrame(List<LexicalScopeFrame> scopes)
    {
        for (int s = scopes.Count - 1; s >= 0; s--)
            if (!scopes[s].IsTransient)
                return scopes[s];
        return scopes[0];
    }

    private static bool IsInSwitchExpressionArmPattern(LexicalScopeFrame curBrace)
        => curBrace.Kind == BraceScopeKind.SwitchExpression
            && !curBrace.InSwitchArmBody
            && curBrace.LocalParenDepth == 0
            && curBrace.LocalBracketDepth == 0;

    private static void ScanTokenRange(
        List<Token> tokens, int start, int end, string typeName,
        HashSet<string> initialShadowed, HashSet<string> initialSameTypeVars,
        HashSet<string> directRefs, HashSet<string> sameTypeRefs)
    {
        if (start >= end) return;

        var scopes = new List<LexicalScopeFrame>
        {
            new(BraceScopeKind.Block, InitializerTargetKind.None, isTransient: false, isExprLambda: false,
                anchorBraceDepth: 0, anchorParenDepth: 0, anchorBracketDepth: 0,
                initialShadowed, initialSameTypeVars)
        };

        var pendingBraceShadow = new HashSet<string>(StringComparer.Ordinal);
        var pendingBraceSameType = new HashSet<string>(StringComparer.Ordinal);
        var scheduledLocalDecls = new Dictionary<int, (string Name, bool IsSameType, ScheduledDeclBinding Binding)>();
        var multiParamLambdaClosures = new Dictionary<int, (HashSet<string> Shadow, HashSet<string> SameType)>();
        var headerCloseParens = new HashSet<int>();
        var genericCloseStack = new Stack<int>();

        int braceDepth = 0;
        int parenDepth = 0;
        int bracketDepth = 0;

        for (int k = start; k < end; k++)
        {
            var tok = tokens[k];
            string t = tok.Text;

            // Pop expression-bodied lambda scopes before processing a delimiter at their anchor nesting level.
            if ((t == "," && genericCloseStack.Count == 0) || t is ")" or "]" or ";" or "}")
            {
                while (scopes.Count > 1 && scopes[^1].IsExprLambda
                    && braceDepth == scopes[^1].AnchorBraceDepth
                    && parenDepth == scopes[^1].AnchorParenDepth
                    && bracketDepth == scopes[^1].AnchorBracketDepth)
                {
                    scopes.RemoveAt(scopes.Count - 1);
                }
            }

            if (t == "{")
            {
                BraceScopeKind kind = BraceScopeKind.Block;
                InitializerTargetKind initTarget = InitializerTargetKind.None;

                if (k > start && IsKeyword(tokens[k - 1], "switch"))
                {
                    kind = BraceScopeKind.SwitchExpression;
                }
                else if (k > start && IsKeyword(tokens[k - 1], "with"))
                {
                    kind = BraceScopeKind.ObjectOrWithInitializer;
                    initTarget = ResolveWithTargetInPartial(tokens, start, k, typeName, scopes);
                }
                else if (k > start && IsObjectOrWithInitializerOpen(tokens, start, k))
                {
                    kind = BraceScopeKind.ObjectOrWithInitializer;
                    string? constructedType = TryResolveObjectInitializerType(tokens, k);
                    initTarget = constructedType is not null && constructedType.Equals(typeName, StringComparison.Ordinal)
                        ? InitializerTargetKind.SameTypeInstance
                        : InitializerTargetKind.Other;
                }

                braceDepth++;
                var frame = new LexicalScopeFrame(kind, initTarget, isTransient: false, isExprLambda: false,
                    braceDepth, parenDepth, bracketDepth);
                if (kind == BraceScopeKind.Block && (pendingBraceShadow.Count > 0 || pendingBraceSameType.Count > 0))
                {
                    frame.Shadowed.UnionWith(pendingBraceShadow);
                    frame.SameTypeVars.UnionWith(pendingBraceSameType);
                    pendingBraceShadow.Clear();
                    pendingBraceSameType.Clear();
                }
                scopes.Add(frame);
                continue;
            }

            if (t == "}")
            {
                if (braceDepth > 0) braceDepth--;
                while (scopes.Count > 1 && scopes[^1].IsTransient)
                    scopes.RemoveAt(scopes.Count - 1);
                BraceScopeKind? poppedBraceKind = null;
                if (scopes.Count > 1)
                {
                    poppedBraceKind = scopes[^1].Kind;
                    scopes.RemoveAt(scopes.Count - 1);
                }
                // If a single-statement scope wrapped a block (not an object/with initializer or switch expression), close it too.
                if (poppedBraceKind == BraceScopeKind.Block)
                {
                    while (scopes.Count > 1 && scopes[^1].IsTransient && !scopes[^1].IsExprLambda
                        && braceDepth <= scopes[^1].AnchorBraceDepth
                        && parenDepth == scopes[^1].AnchorParenDepth
                        && bracketDepth == scopes[^1].AnchorBracketDepth)
                    {
                        scopes.RemoveAt(scopes.Count - 1);
                    }
                }
                continue;
            }

            if (t == "(")
            {
                // Detect parenthesized / multi-parameter lambda `(a) => ...`, `(a, b) => ...`, or `(Type a, Type b) => ...`,
                // while excluding switch expression arm patterns like `(TimelineConst) => ...` and `(A, B) => ...`.
                if (!IsInSwitchExpressionArmPattern(CurrentBraceFrame(scopes)))
                {
                    int rp = FindMatchingClose(tokens, k, "(", ")");
                    if (rp > k && rp + 1 < end && tokens[rp + 1].Text == "=>")
                    {
                        var lShadow = new HashSet<string>(StringComparer.Ordinal);
                        var lSame = new HashSet<string>(StringComparer.Ordinal);
                        ScheduleLambdaParameterDecls(tokens, k + 1, rp, typeName, lShadow, lSame, scheduledLocalDecls);
                        multiParamLambdaClosures[rp] = (lShadow, lSame);
                    }
                }

                parenDepth++;
                CurrentBraceFrame(scopes).LocalParenDepth++;
                continue;
            }

            if (t == ")")
            {
                if (parenDepth > 0) parenDepth--;
                var bf = CurrentBraceFrame(scopes);
                if (bf.LocalParenDepth > 0) bf.LocalParenDepth--;

                if (multiParamLambdaClosures.Remove(k, out var lambdaParams) && k + 1 < end && tokens[k + 1].Text == "=>")
                {
                    if (k + 2 < end && tokens[k + 2].Text == "{")
                    {
                        pendingBraceShadow.UnionWith(lambdaParams.Shadow);
                        pendingBraceSameType.UnionWith(lambdaParams.SameType);
                    }
                    else
                    {
                        scopes.Add(new(BraceScopeKind.Block, InitializerTargetKind.None, isTransient: true, isExprLambda: true,
                            braceDepth, parenDepth, bracketDepth, lambdaParams.Shadow, lambdaParams.SameType));
                    }
                    k++; // skip `=>`
                    continue;
                }

                if (headerCloseParens.Remove(k) && (pendingBraceShadow.Count > 0 || pendingBraceSameType.Count > 0))
                {
                    if (!(k + 1 < end && tokens[k + 1].Text == "{"))
                    {
                        // Single-statement `for`/`foreach`/`using` without braces: scope lasts until the next `;` at this nesting depth.
                        scopes.Add(new(BraceScopeKind.Block, InitializerTargetKind.None, isTransient: true, isExprLambda: false,
                            braceDepth, parenDepth, bracketDepth, pendingBraceShadow, pendingBraceSameType));
                        pendingBraceShadow.Clear();
                        pendingBraceSameType.Clear();
                    }
                }
                continue;
            }

            if (t == "[")
            {
                bracketDepth++;
                CurrentBraceFrame(scopes).LocalBracketDepth++;
                continue;
            }

            if (t == "]")
            {
                if (bracketDepth > 0) bracketDepth--;
                var bf = CurrentBraceFrame(scopes);
                if (bf.LocalBracketDepth > 0) bf.LocalBracketDepth--;
                continue;
            }

            if (t == "<" && TryFindGenericArgCloseInScan(tokens, k, end, genericCloseStack.Count > 0, out int genericClose))
            {
                if (genericCloseStack.Count == 0 || genericClose < genericCloseStack.Peek())
                    genericCloseStack.Push(genericClose);
                continue;
            }

            if (t == ">")
            {
                if (genericCloseStack.Count > 0 && genericCloseStack.Peek() == k)
                    genericCloseStack.Pop();
                continue;
            }

            if (t == ";")
            {
                while (scopes.Count > 1 && scopes[^1].IsTransient && !scopes[^1].IsExprLambda
                    && braceDepth == scopes[^1].AnchorBraceDepth
                    && parenDepth == scopes[^1].AnchorParenDepth
                    && bracketDepth == scopes[^1].AnchorBracketDepth)
                {
                    scopes.RemoveAt(scopes.Count - 1);
                }
                continue;
            }

            if (t == ",")
            {
                if (genericCloseStack.Count == 0)
                {
                    var cur = CurrentBraceFrame(scopes);
                    if (cur.Kind == BraceScopeKind.SwitchExpression && cur.LocalParenDepth == 0 && cur.LocalBracketDepth == 0)
                        cur.InSwitchArmBody = false;
                }
                continue;
            }

            if (t == "=>")
            {
                var cur = CurrentBraceFrame(scopes);
                if (cur.Kind == BraceScopeKind.SwitchExpression && cur.LocalParenDepth == 0 && cur.LocalBracketDepth == 0)
                    cur.InSwitchArmBody = true;
                continue;
            }

            // If this token was scheduled as a newly declared local variable / lambda parameter, bind it into scope now.
            if (scheduledLocalDecls.Remove(k, out var decl))
            {
                if (decl.Binding == ScheduledDeclBinding.PendingHeader)
                {
                    pendingBraceShadow.Add(decl.Name);
                    if (decl.IsSameType) pendingBraceSameType.Add(decl.Name);
                }
                else if (decl.Binding == ScheduledDeclBinding.CurrentScope)
                {
                    scopes[^1].Shadowed.Add(decl.Name);
                    if (decl.IsSameType) scopes[^1].SameTypeVars.Add(decl.Name);
                }
                // ScheduledDeclBinding.SkipOnly: skip the parameter declaration token without mutating outer scopes.
                continue;
            }

            if (tok.Kind != TokenKind.Identifier) continue;

            string prevText = k > start ? tokens[k - 1].Text : string.Empty;
            string nextText = k + 1 < end ? tokens[k + 1].Text : string.Empty;

            // Header-scoped control constructs: `for (...)`, `foreach (...)`, `catch (...)`, `using (...)`
            if (!tok.IsVerbatim && t is "foreach" or "catch" or "for" or "using" && k + 1 < end && tokens[k + 1].Text == "(")
            {
                int rp = FindMatchingClose(tokens, k + 1, "(", ")");
                if (rp > k + 1 && rp < end)
                {
                    headerCloseParens.Add(rp);
                    if (t is "foreach" or "catch")
                    {
                        int stop = rp;
                        if (t == "foreach")
                        {
                            for (int m = k + 2; m < rp; m++)
                                if (IsKeyword(tokens[m], "in")) { stop = m; break; }
                        }
                        if (stop > k + 2 && tokens[stop - 1].Kind == TokenKind.Identifier
                            && (!CSharpKeywords.Contains(tokens[stop - 1].Text) || tokens[stop - 1].IsVerbatim))
                        {
                            bool isSame = false;
                            for (int m = k + 2; m < stop - 1; m++)
                                if (tokens[m].Kind == TokenKind.Identifier && tokens[m].Text == typeName)
                                {
                                    isSame = true;
                                    break;
                                }
                            scheduledLocalDecls[stop - 1] = (tokens[stop - 1].Text, isSame, ScheduledDeclBinding.PendingHeader);
                        }
                    }
                    else if (t is "for" or "using")
                    {
                        ScheduleHeaderLocalDecls(tokens, k + 2, rp, typeName, scheduledLocalDecls);
                    }
                }
                continue;
            }

            // `var x = ...` or `out var x`
            if (!tok.IsVerbatim && t == "var" && k + 1 < end && tokens[k + 1].Kind == TokenKind.Identifier
                && (!CSharpKeywords.Contains(tokens[k + 1].Text) || tokens[k + 1].IsVerbatim))
            {
                if (!scheduledLocalDecls.ContainsKey(k + 1))
                {
                    bool isSame = IsNewOfTypeAfterEquals(tokens, k + 2, end, typeName);
                    scheduledLocalDecls[k + 1] = (tokens[k + 1].Text, isSame, ScheduledDeclBinding.CurrentScope);
                }
                continue;
            }

            // `out Type name` (non-var)
            if (!tok.IsVerbatim && t == "out" && k + 2 < end && !IsKeyword(tokens[k + 1], "var"))
            {
                int p = k + 1;
                int typeStart = p;
                SkipTypeSyntax(tokens, ref p, end);
                if (p < end && tokens[p].Kind == TokenKind.Identifier
                    && (!CSharpKeywords.Contains(tokens[p].Text) || tokens[p].IsVerbatim)
                    && !scheduledLocalDecls.ContainsKey(p))
                {
                    bool isSame = TypeRangeMatchesSimpleName(tokens, typeStart, p, typeName);
                    scheduledLocalDecls[p] = (tokens[p].Text, isSame, ScheduledDeclBinding.CurrentScope);
                }
                continue;
            }

            // Pattern binding: `is Type name` or `case Type name`
            if (!tok.IsVerbatim && t is "is" or "case" && k + 2 < end)
            {
                int p = k + 1;
                if (p < end && IsKeyword(tokens[p], "not")) p++;
                int typeStart = p;
                SkipTypeSyntax(tokens, ref p, end);
                if (p > typeStart && p < end && tokens[p].Kind == TokenKind.Identifier
                    && (!CSharpKeywords.Contains(tokens[p].Text) || tokens[p].IsVerbatim)
                    && !scheduledLocalDecls.ContainsKey(p))
                {
                    bool isSame = TypeRangeMatchesSimpleName(tokens, typeStart, p, typeName);
                    scheduledLocalDecls[p] = (tokens[p].Text, isSame, ScheduledDeclBinding.CurrentScope);
                }
                continue;
            }

            // Typed local declaration `Type ident =` / `Type ident;` / `Type ident,`
            if ((k == start || prevText is ";" or "{" or "else" or ")" or "using" or "for")
                && (!CSharpKeywords.Contains(t) || PrimitiveTypeKeywords.Contains(t)))
            {
                int p = k;
                SkipTypeSyntax(tokens, ref p, end);
                if (p > k && p < end && tokens[p].Kind == TokenKind.Identifier
                    && (!CSharpKeywords.Contains(tokens[p].Text) || tokens[p].IsVerbatim)
                    && p + 1 < end && tokens[p + 1].Text is "=" or ";" or ",")
                {
                    bool isSame = TypeRangeMatchesSimpleName(tokens, k, p, typeName);
                    if (!scheduledLocalDecls.ContainsKey(p))
                        scheduledLocalDecls[p] = (tokens[p].Text, isSame, ScheduledDeclBinding.CurrentScope);
                }
            }

            if (!tok.IsVerbatim && CSharpKeywords.Contains(t)) continue;

            // Qualified member access: `receiver.Member` / `receiver?.Member` / `receiver!.Member` / `receiver->Member`
            if (prevText is "." or "?." or "->")
            {
                int recvIdx = k - 2;
                while (recvIdx >= start && tokens[recvIdx].Text == "!") recvIdx--;
                if (recvIdx >= start)
                {
                    var receiver = tokens[recvIdx];
                    if (receiver.Text == "this" || (receiver.Kind == TokenKind.Identifier && receiver.Text == typeName))
                        directRefs.Add(t);
                    else if (receiver.Kind == TokenKind.Identifier && IsInScope(scopes, receiver.Text, checkSameType: true))
                        sameTypeRefs.Add(t);
                }
                continue;
            }

            // Alias qualifier `global::Foo`
            if (prevText == "::") continue;

            // Named argument label `Method(argName: value)`
            if (nextText == ":" && prevText is "(" or "," or "[") continue;

            // Object or `with` initializer target property: `{ Prop = value, Prop2 = value2 }`
            var curBrace = CurrentBraceFrame(scopes);
            if (curBrace.Kind == BraceScopeKind.ObjectOrWithInitializer
                && curBrace.LocalParenDepth == 0 && curBrace.LocalBracketDepth == 0
                && prevText is "{" or "," && nextText == "=")
            {
                if (curBrace.InitTarget == InitializerTargetKind.DirectThisType)
                    directRefs.Add(t);
                else if (curBrace.InitTarget == InitializerTargetKind.SameTypeInstance)
                    sameTypeRefs.Add(t);
                continue;
            }

            // Simple single-parameter lambda `x => ...` (explicitly excluding `switch` expression arm patterns).
            if (nextText == "=>")
            {
                bool inSwitchArmPattern = IsInSwitchExpressionArmPattern(curBrace);
                if (!inSwitchArmPattern && prevText is "(" or "," or "=" or "=>" or ":" or "return" or "?" or "??")
                {
                    if (k + 2 < end && tokens[k + 2].Text == "{")
                    {
                        pendingBraceShadow.Add(t);
                    }
                    else
                    {
                        var lShadow = new HashSet<string>(StringComparer.Ordinal) { t };
                        scopes.Add(new(BraceScopeKind.Block, InitializerTargetKind.None, isTransient: true, isExprLambda: true,
                            braceDepth, parenDepth, bracketDepth, lShadow));
                    }
                    k++; // skip `=>`
                    continue;
                }
            }

            // Local variable / parameter shadowing suppresses unqualified references (explicit `this.` was handled above).
            if (IsInScope(scopes, t, checkSameType: false)) continue;

            directRefs.Add(t);
        }
    }

    private static InitializerTargetKind ResolveWithTargetInPartial(
        List<Token> tokens, int start, int braceIndex, string typeName, List<LexicalScopeFrame> scopes)
    {
        int recvIdx = braceIndex - 2; // token immediately before `with`
        while (recvIdx >= start && tokens[recvIdx].Text == "!") recvIdx--;
        if (recvIdx < start) return InitializerTargetKind.Other;

        var recv = tokens[recvIdx];
        if (IsKeyword(recv, "this"))
            return InitializerTargetKind.DirectThisType;
        if (recv.Kind == TokenKind.Identifier && IsInScope(scopes, recv.Text, checkSameType: true))
            return InitializerTargetKind.SameTypeInstance;
        if (recv.Text == ")")
        {
            string? constructed = TryResolveObjectInitializerType(tokens, recvIdx + 1);
            if (constructed is not null && constructed.Equals(typeName, StringComparison.Ordinal))
                return InitializerTargetKind.SameTypeInstance;
        }
        else if (recv.Text == "}")
        {
            int openBrace = FindMatchingOpen(tokens, start, recvIdx, "{", "}");
            if (openBrace > start)
            {
                if (IsKeyword(tokens[openBrace - 1], "with"))
                    return ResolveWithTargetInPartial(tokens, start, openBrace, typeName, scopes);

                string? constructed = TryResolveObjectInitializerType(tokens, openBrace);
                if (constructed is not null && constructed.Equals(typeName, StringComparison.Ordinal))
                    return InitializerTargetKind.SameTypeInstance;
            }
        }
        return InitializerTargetKind.Other;
    }

    private static void ScheduleLambdaParameterDecls(
        List<Token> tokens, int start, int end, string enclosingTypeName,
        HashSet<string> shadowed, HashSet<string> sameTypeVars,
        Dictionary<int, (string Name, bool IsSameType, ScheduledDeclBinding Binding)> scheduled)
    {
        int segStart = start;
        int depth = 0;
        for (int k = start; k <= end; k++)
        {
            if (k < end)
            {
                string t = tokens[k].Text;
                if (t is "(" or "[" or "<" or "{") depth++;
                else if (t is ")" or "]" or ">" or "}" && depth > 0) depth--;
            }

            if (k == end || (depth == 0 && tokens[k].Text == ","))
            {
                int nameEnd = k;
                int d2 = 0;
                for (int m = segStart; m < k; m++)
                {
                    string mt = tokens[m].Text;
                    if (mt is "(" or "[" or "<" or "{") d2++;
                    else if (mt is ")" or "]" or ">" or "}" && d2 > 0) d2--;
                    else if (d2 == 0 && mt == "=") { nameEnd = m; break; }
                }

                if (nameEnd > segStart && tokens[nameEnd - 1].Kind == TokenKind.Identifier
                    && (!CSharpKeywords.Contains(tokens[nameEnd - 1].Text) || tokens[nameEnd - 1].IsVerbatim))
                {
                    string paramName = tokens[nameEnd - 1].Text;
                    bool isSame = false;
                    for (int m = segStart; m < nameEnd - 1; m++)
                        if (tokens[m].Kind == TokenKind.Identifier && tokens[m].Text == enclosingTypeName)
                        {
                            isSame = true;
                            break;
                        }
                    shadowed.Add(paramName);
                    if (isSame) sameTypeVars.Add(paramName);
                    scheduled[nameEnd - 1] = (paramName, isSame, ScheduledDeclBinding.SkipOnly);
                }
                segStart = k + 1;
            }
        }
    }

    private static void ScheduleHeaderLocalDecls(
        List<Token> tokens, int start, int end, string typeName,
        Dictionary<int, (string Name, bool IsSameType, ScheduledDeclBinding Binding)> scheduled)
    {
        int limit = end;
        for (int m = start; m < end; m++)
            if (tokens[m].Text == ";") { limit = m; break; }
        if (start >= limit) return;

        if (IsKeyword(tokens[start], "var") && start + 1 < limit && tokens[start + 1].Kind == TokenKind.Identifier)
        {
            bool isSame = IsNewOfTypeAfterEquals(tokens, start + 2, limit, typeName);
            scheduled[start + 1] = (tokens[start + 1].Text, isSame, ScheduledDeclBinding.PendingHeader);
            return;
        }

        int p = start;
        SkipTypeSyntax(tokens, ref p, limit);
        if (p > start && p < limit && tokens[p].Kind == TokenKind.Identifier
            && (!CSharpKeywords.Contains(tokens[p].Text) || tokens[p].IsVerbatim)
            && p + 1 < limit && tokens[p + 1].Text is "=" or ",")
        {
            bool isSame = TypeRangeMatchesSimpleName(tokens, start, p, typeName);
            scheduled[p] = (tokens[p].Text, isSame, ScheduledDeclBinding.PendingHeader);
        }
    }

    private static bool IsNewOfTypeAfterEquals(List<Token> tokens, int eqIndex, int end, string typeName)
    {
        if (eqIndex + 1 >= end || tokens[eqIndex].Text != "=" || !IsKeyword(tokens[eqIndex + 1], "new"))
            return false;
        int pos = eqIndex + 2;
        string? constructed = TryReadQualifiedTypeName(tokens, ref pos, end);
        return constructed is not null && constructed.Equals(typeName, StringComparison.Ordinal)
            && pos < end && tokens[pos].Text is "(" or "{";
    }

    private static string? TryReadQualifiedTypeName(List<Token> tokens, ref int pos, int limit)
    {
        if (pos >= limit || tokens[pos].Kind != TokenKind.Identifier) return null;
        string lastName = tokens[pos].Text;
        pos++;
        while (pos < limit)
        {
            if (tokens[pos].Text is "." or "::")
            {
                pos++;
                if (pos < limit && tokens[pos].Kind == TokenKind.Identifier)
                {
                    lastName = tokens[pos].Text;
                    pos++;
                }
                else
                {
                    return null;
                }
            }
            else if (tokens[pos].Text == "<" && TryFindGenericArgClose(tokens, pos, limit, out int gtClose))
            {
                pos = gtClose + 1;
            }
            else
            {
                break;
            }
        }
        return lastName;
    }

    private static bool TypeRangeMatchesSimpleName(List<Token> tokens, int typeStart, int typeEnd, string targetSimpleName)
    {
        string? lastIdent = null;
        int angleDepth = 0;
        for (int k = typeStart; k < typeEnd; k++)
        {
            string t = tokens[k].Text;
            if (t == "<") { angleDepth++; continue; }
            if (t == ">" && angleDepth > 0) { angleDepth--; continue; }
            if (angleDepth == 0 && tokens[k].Kind == TokenKind.Identifier)
                lastIdent = t;
        }
        return lastIdent is not null && lastIdent.Equals(targetSimpleName, StringComparison.Ordinal);
    }

    private static string ExtractSimpleTypeName(string qualifiedOrNested)
    {
        int dot = qualifiedOrNested.LastIndexOf('.');
        return dot >= 0 && dot + 1 < qualifiedOrNested.Length ? qualifiedOrNested[(dot + 1)..] : qualifiedOrNested;
    }

    private static string ResolveAlias(string candidate, Dictionary<string, string> aliasToType)
        => aliasToType.TryGetValue(candidate, out string? resolved) ? resolved : candidate;

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> ExtractExternalTypeMemberAccesses(
        List<Token> tokens,
        IReadOnlyList<string> usingStaticTypes,
        IReadOnlyDictionary<string, string> usingAliases)
    {
        var aliasToType = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (alias, target) in usingAliases)
        {
            string simple = ExtractSimpleTypeName(target);
            if (simple.Length > 0)
                aliasToType[alias] = simple;
        }

        // Map variable/parameter/field/property identifiers to their declared type name (e.g. `SceneAnimationSession session`).
        var varToType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Kind != TokenKind.Identifier) continue;

            // `var x = new [A.B.]TypeName[<...>](...)` or `Prop => new [A.B.]TypeName(...)`
            if (IsKeyword(tok, "new") && i >= 2 && tokens[i - 1].Text is "=" or "=>" && tokens[i - 2].Kind == TokenKind.Identifier)
            {
                int pos = i + 1;
                string? constructed = TryReadQualifiedTypeName(tokens, ref pos, tokens.Count);
                if (constructed is not null && pos < tokens.Count && tokens[pos].Text is "(" or "{")
                    AddVarType(varToType, tokens[i - 2].Text, ResolveAlias(constructed, aliasToType));
                continue;
            }

            if (!tok.IsVerbatim && CSharpKeywords.Contains(tok.Text)) continue;

            // `TypeName[<...>][?] ident` (field, parameter, local, auto-property `{`, expr-bodied property `=>`, `foreach`, pattern)
            bool isTypeCandidate = (tok.Text.Length > 0 && char.IsUpper(tok.Text[0])) || aliasToType.ContainsKey(tok.Text);
            if (isTypeCandidate)
            {
                if (i > 0 && tokens[i - 1].Text is "new" or "typeof" or "nameof" or "default")
                    continue;

                int next = i + 1;
                if (next < tokens.Count && tokens[next].Text == "<" && TryFindGenericArgClose(tokens, next, tokens.Count, out int gtClose))
                    next = gtClose + 1;
                if (next < tokens.Count && tokens[next].Text == "?") next++;
                if (next < tokens.Count && tokens[next].Kind == TokenKind.Identifier
                    && (!CSharpKeywords.Contains(tokens[next].Text) || tokens[next].IsVerbatim))
                {
                    bool afterVarIsKeyword = next + 1 < tokens.Count && !tokens[next + 1].IsVerbatim;
                    string afterVar = next + 1 < tokens.Count ? tokens[next + 1].Text : string.Empty;
                    bool isPatternVar = (afterVarIsKeyword && afterVar is "when" or "and")
                        || (afterVar == ":" && IsPrecededByKeywordBeforeType(tokens, i, "case"))
                        || (afterVar == "?" && IsPrecededByKeywordBeforeType(tokens, i, "is"));
                    if (isPatternVar || afterVar is "," or ")" or ";" or "=" or "in" or "{" or "=>" or "&&" or "||")
                    {
                        string resolvedType = ResolveAlias(tok.Text, aliasToType);
                        AddVarType(varToType, tokens[next].Text, resolvedType);

                        // Collect subsequent declarators in multi-declarator fields/locals (`Type a, b;` / `Type a = ..., b = ...;`),
                        // stopping immediately on parameter lists (`Type a, OtherType b`), tuple patterns, or enclosing delimiters.
                        if (afterVar is "=" or ",")
                        {
                            List<string>? extraDeclarators = null;
                            bool terminatedBySemi = false;
                            bool terminatedByCloseParen = false;
                            int scan = next + 1;
                            int p = 0, b = 0, br = 0;
                            while (scan < tokens.Count)
                            {
                                string st = tokens[scan].Text;
                                if (st == "(") p++;
                                else if (st == ")")
                                {
                                    if (p == 0)
                                    {
                                        terminatedByCloseParen = true;
                                        break;
                                    }
                                    p--;
                                }
                                else if (st == "[") b++;
                                else if (st == "]")
                                {
                                    if (b == 0) break;
                                    b--;
                                }
                                else if (st == "{") br++;
                                else if (st == "}")
                                {
                                    if (br == 0) break;
                                    br--;
                                }
                                else if (p == 0 && b == 0 && br == 0)
                                {
                                    if (st == "<" && TryFindGenericArgClose(tokens, scan, tokens.Count, out int innerGt))
                                    {
                                        scan = innerGt + 1;
                                        continue;
                                    }
                                    if (st == ";")
                                    {
                                        terminatedBySemi = true;
                                        break;
                                    }
                                    if (st == ",")
                                    {
                                        if (scan + 2 < tokens.Count
                                            && tokens[scan + 1].Kind == TokenKind.Identifier
                                            && (!CSharpKeywords.Contains(tokens[scan + 1].Text) || tokens[scan + 1].IsVerbatim)
                                            && tokens[scan + 2].Text is "," or "=" or ";")
                                        {
                                            extraDeclarators ??= new List<string>();
                                            extraDeclarators.Add(tokens[scan + 1].Text);
                                            scan += 2;
                                            continue;
                                        }
                                        break;
                                    }
                                }
                                scan++;
                            }

                            if (extraDeclarators is not null && (terminatedBySemi || (afterVar == "=" && terminatedByCloseParen)))
                            {
                                foreach (string extraVar in extraDeclarators)
                                    AddVarType(varToType, extraVar, resolvedType);
                            }
                        }
                    }
                }
            }
        }

        var accesses = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        for (int i = 2; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != TokenKind.Identifier) continue;
            if (tokens[i - 1].Text is not ("." or "?.")) continue;

            int recvIdx = i - 2;
            while (recvIdx >= 0 && tokens[recvIdx].Text == "!") recvIdx--;
            if (recvIdx < 0) continue;

            var receiver = tokens[recvIdx];
            if (receiver.Kind != TokenKind.Identifier) continue;

            // Direct static access or alias static access: `TypeName.Member` / `Alias.Member`
            if (aliasToType.TryGetValue(receiver.Text, out string? aliasedType))
                AddTypeAccess(accesses, aliasedType, tokens[i].Text);
            else if (receiver.Text.Length > 0 && char.IsUpper(receiver.Text[0]) && !CSharpKeywords.Contains(receiver.Text))
                AddTypeAccess(accesses, receiver.Text, tokens[i].Text);

            // Instance access via typed variable/property/alias-typed variable: `session.Member` / `Current!.Member`
            if (varToType.TryGetValue(receiver.Text, out var types))
                foreach (string t in types)
                    AddTypeAccess(accesses, t, tokens[i].Text);
        }

        // Capture object-initializer and `with`-expression member assignments:
        // `new TypeName(...) { Member = value }` and `typedVar[!] with { Member = value }`
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Text != "{") continue;

            List<string>? targetTypes = null;
            string? initType = TryResolveObjectInitializerType(tokens, i);
            if (initType is not null)
            {
                targetTypes = [ResolveAlias(initType, aliasToType)];
            }
            else if (i >= 2 && IsKeyword(tokens[i - 1], "with"))
            {
                targetTypes = ResolveExternalWithTargetTypes(tokens, i, varToType, aliasToType);
            }

            if (targetTypes is null || targetTypes.Count == 0) continue;
            int close = FindMatchingBrace(tokens, i);
            if (close <= i) continue;

            int depth = 0;
            for (int k = i + 1; k < close; k++)
            {
                string t = tokens[k].Text;
                if (t is "{" or "(" or "[") { depth++; continue; }
                if (t is "}" or ")" or "]") { if (depth > 0) depth--; continue; }
                if (depth == 0 && tokens[k].Kind == TokenKind.Identifier
                    && k + 1 < close && tokens[k + 1].Text == "="
                    && (k == i + 1 || tokens[k - 1].Text == ","))
                {
                    foreach (string targetType in targetTypes)
                        AddTypeAccess(accesses, targetType, tokens[k].Text);
                }
            }
        }

        // Capture unqualified static member accesses imported via `using static Namespace.Type;`
        if (usingStaticTypes.Count > 0)
        {
            var staticTargets = usingStaticTypes
                .Select(s => ResolveAlias(ExtractSimpleTypeName(s), aliasToType))
                .Where(s => s.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (staticTargets.Length > 0)
            {
                int bodyStart = FindAfterUsingDirectives(tokens);
                var initBraces = new Stack<bool>();
                for (int k = bodyStart; k < tokens.Count; k++)
                {
                    string t = tokens[k].Text;
                    if (t == "{")
                    {
                        initBraces.Push(k > bodyStart && IsObjectOrWithInitializerOpen(tokens, bodyStart, k));
                        continue;
                    }
                    if (t == "}")
                    {
                        if (initBraces.Count > 0) initBraces.Pop();
                        continue;
                    }
                    if (tokens[k].Kind != TokenKind.Identifier) continue;
                    if (!tokens[k].IsVerbatim && CSharpKeywords.Contains(t)) continue;

                    string prevText = k > bodyStart ? tokens[k - 1].Text : string.Empty;
                    string nextText = k + 1 < tokens.Count ? tokens[k + 1].Text : string.Empty;
                    if (prevText is "." or "?." or "->" or "::") continue;
                    if (nextText == ":" && prevText is "(" or "," or "[") continue;
                    if (initBraces.Count > 0 && initBraces.Peek() && prevText is "{" or "," && nextText == "=") continue;

                    foreach (string st in staticTargets)
                        AddTypeAccess(accesses, st, t);
                }
            }
        }

        return accesses.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlySet<string>)kv.Value,
            StringComparer.Ordinal);
    }

    private static bool IsPrecededByKeywordBeforeType(List<Token> tokens, int typeTokenIndex, string keyword)
    {
        int scan = typeTokenIndex - 1;
        while (scan >= 0 && (tokens[scan].Text is "." or "::" || (tokens[scan].Kind == TokenKind.Identifier && !IsKeyword(tokens[scan], keyword))))
        {
            if (tokens[scan].Kind == TokenKind.Identifier && !tokens[scan].IsVerbatim && CSharpKeywords.Contains(tokens[scan].Text))
            {
                if (!(tokens[scan].Text == "global" && scan + 1 < typeTokenIndex && tokens[scan + 1].Text == "::"))
                    return false;
            }
            scan--;
        }
        return scan >= 0 && IsKeyword(tokens[scan], keyword);
    }

    private static List<string>? ResolveExternalWithTargetTypes(
        List<Token> tokens,
        int braceIndex,
        Dictionary<string, HashSet<string>> varToType,
        Dictionary<string, string> aliasToType)
    {
        int recvIdx = braceIndex - 2; // token immediately before `with`
        while (recvIdx >= 0 && tokens[recvIdx].Text == "!") recvIdx--;
        if (recvIdx < 0) return null;

        var recv = tokens[recvIdx];
        if (recv.Kind == TokenKind.Identifier && varToType.TryGetValue(recv.Text, out var wTypes))
            return wTypes.ToList();

        if (recv.Text == ")")
        {
            string? constructed = TryResolveObjectInitializerType(tokens, recvIdx + 1);
            if (constructed is not null)
                return [ResolveAlias(constructed, aliasToType)];
        }
        else if (recv.Text == "}")
        {
            int openBrace = FindMatchingOpen(tokens, 0, recvIdx, "{", "}");
            if (openBrace > 0)
            {
                if (IsKeyword(tokens[openBrace - 1], "with"))
                    return ResolveExternalWithTargetTypes(tokens, openBrace, varToType, aliasToType);

                string? constructed = TryResolveObjectInitializerType(tokens, openBrace);
                if (constructed is not null)
                    return [ResolveAlias(constructed, aliasToType)];
            }
        }
        return null;
    }

    private static int FindAfterUsingDirectives(List<Token> tokens)
    {
        int i = 0;
        while (i < tokens.Count)
        {
            if (tokens[i].Text == "[")
            {
                SkipBalancedTokens(tokens, ref i, "[", "]");
                continue;
            }
            if (IsKeyword(tokens[i], "global") && i + 1 < tokens.Count && IsKeyword(tokens[i + 1], "using"))
            {
                int semi = AdvanceToTopLevelSemicolon(tokens, i + 2, tokens.Count);
                i = semi < tokens.Count ? semi + 1 : tokens.Count;
                continue;
            }
            if (IsKeyword(tokens[i], "using"))
            {
                int semi = AdvanceToTopLevelSemicolon(tokens, i + 1, tokens.Count);
                i = semi < tokens.Count ? semi + 1 : tokens.Count;
                continue;
            }
            break;
        }
        return i;
    }

    private static string? TryResolveObjectInitializerType(List<Token> tokens, int braceIndex)
    {
        int prev = braceIndex - 1;
        if (prev < 0) return null;
        if (tokens[prev].Text == ")")
        {
            int open = FindMatchingOpen(tokens, 0, prev, "(", ")");
            if (open < 0) return null;
            prev = open - 1;
        }
        if (prev < 0) return null;
        // Skip generic arguments on `new Type<T>(...) { ... }`
        if (tokens[prev].Text == ">")
        {
            int open = FindMatchingOpen(tokens, 0, prev, "<", ">");
            if (open < 0) return null;
            prev = open - 1;
        }
        if (prev < 0 || tokens[prev].Kind != TokenKind.Identifier) return null;
        string candidate = tokens[prev].Text;
        if (CSharpKeywords.Contains(candidate)) return null;
        // Confirm preceded by `new` (possibly via qualified namespace `new A.B.Type`).
        int scan = prev - 1;
        while (scan >= 0 && (tokens[scan].Text is "." or "::" || tokens[scan].Kind == TokenKind.Identifier))
        {
            if (IsKeyword(tokens[scan], "new")) return candidate;
            scan--;
        }
        return null;
    }

    private static void AddVarType(Dictionary<string, HashSet<string>> map, string varName, string typeName)
    {
        if (CSharpKeywords.Contains(varName)) return;
        if (!map.TryGetValue(varName, out var set))
            map[varName] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(typeName);
    }

    private static void AddTypeAccess(Dictionary<string, HashSet<string>> map, string typeName, string memberName)
    {
        if (!map.TryGetValue(typeName, out var set))
            map[typeName] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(memberName);
    }

    private static bool IsObjectOrWithInitializerOpen(List<Token> tokens, int start, int braceIndex)
    {
        int prev = braceIndex - 1;
        if (prev < start) return false;
        if (IsKeyword(tokens[prev], "with")) return true;
        if (tokens[prev].Text == ")")
        {
            int open = FindMatchingOpen(tokens, start, prev, "(", ")");
            if (open > start) prev = open - 1;
        }
        // Walk backwards over qualified/generic type name to see if preceded by `new`.
        while (prev >= start && tokens[prev].Text is "]" or ">")
        {
            string openSym = tokens[prev].Text == "]" ? "[" : "<";
            int open = FindMatchingOpen(tokens, start, prev, openSym, tokens[prev].Text);
            if (open < start) break;
            prev = open - 1;
        }
        while (prev >= start && (tokens[prev].Kind == TokenKind.Identifier || tokens[prev].Text is "." or "::"))
        {
            if (IsKeyword(tokens[prev], "new")) return true;
            prev--;
        }
        return false;
    }

    private static bool IsKeyword(Token tok, string keyword)
        => tok.Kind == TokenKind.Identifier && !tok.IsVerbatim && tok.Text == keyword;

    private static bool IsTypeDeclarationKeyword(List<Token> tokens, int i, int limit)
        => i < limit && tokens[i].Kind == TokenKind.Identifier && !tokens[i].IsVerbatim
            && tokens[i].Text is "class" or "struct" or "interface" or "enum" or "record";

    private static void CollectTypeParameterNames(List<Token> tokens, int start, int end, HashSet<string> shadowed)
    {
        for (int k = start; k < end; k++)
            if (tokens[k].Kind == TokenKind.Identifier && !CSharpKeywords.Contains(tokens[k].Text))
                shadowed.Add(tokens[k].Text);
    }

    private static void ExtractParameterNames(
        List<Token> tokens, int start, int end, string enclosingTypeName,
        HashSet<string> shadowed, HashSet<string> sameTypeVars)
    {
        int segStart = start;
        int depth = 0;
        for (int k = start; k <= end; k++)
        {
            if (k < end)
            {
                string t = tokens[k].Text;
                if (t is "(" or "[" or "<" or "{") depth++;
                else if (t is ")" or "]" or ">" or "}" && depth > 0) depth--;
            }

            if (k == end || (depth == 0 && tokens[k].Text == ","))
            {
                int nameEnd = k;
                int d2 = 0;
                for (int m = segStart; m < k; m++)
                {
                    string mt = tokens[m].Text;
                    if (mt is "(" or "[" or "<" or "{") d2++;
                    else if (mt is ")" or "]" or ">" or "}" && d2 > 0) d2--;
                    else if (d2 == 0 && mt == "=") { nameEnd = m; break; }
                }

                if (nameEnd > segStart && tokens[nameEnd - 1].Kind == TokenKind.Identifier)
                {
                    string paramName = tokens[nameEnd - 1].Text;
                    shadowed.Add(paramName);
                    for (int m = segStart; m < nameEnd - 1; m++)
                        if (tokens[m].Kind == TokenKind.Identifier && tokens[m].Text == enclosingTypeName)
                        {
                            sameTypeVars.Add(paramName);
                            break;
                        }
                }
                segStart = k + 1;
            }
        }
    }

    private static string ReadMemberNameOrExplicitInterface(List<Token> tokens, ref int i, int limit, out bool isExplicitInterface)
    {
        isExplicitInterface = false;
        if (i >= limit || tokens[i].Kind != TokenKind.Identifier) return string.Empty;
        string name = tokens[i].Text;
        i++;
        while (i < limit && (tokens[i].Text == "." || tokens[i].Text == "<"))
        {
            if (tokens[i].Text == "<")
            {
                int gt = FindMatchingClose(tokens, i, "<", ">");
                if (gt > i && gt + 1 < limit && tokens[gt + 1].Text == ".")
                {
                    isExplicitInterface = true;
                    i = gt + 2;
                    if (i < limit && tokens[i].Kind == TokenKind.Identifier) { name = tokens[i].Text; i++; }
                    continue;
                }
                break;
            }
            isExplicitInterface = true;
            i++;
            if (i < limit && tokens[i].Kind == TokenKind.Identifier) { name = tokens[i].Text; i++; }
        }
        return name;
    }

    private static bool TryExtractDelegateNameFromTokens(List<Token> tokens, int start, int end, out string name)
    {
        name = string.Empty;
        int i = start;
        SkipTypeSyntax(tokens, ref i, end);
        if (i < end && tokens[i].Kind == TokenKind.Identifier)
        {
            name = tokens[i].Text;
            return true;
        }
        return false;
    }

    private static void SkipTypeSyntax(List<Token> tokens, ref int i, int limit)
    {
        while (i < limit && (IsKeyword(tokens[i], "ref") || IsKeyword(tokens[i], "readonly") || IsKeyword(tokens[i], "scoped")))
            i++;
        if (i >= limit) return;

        if (tokens[i].Text == "(")
        {
            SkipBalancedTokens(tokens, ref i, "(", ")");
        }
        else if (tokens[i].Kind == TokenKind.Identifier)
        {
            i++;
            while (i < limit)
            {
                if (tokens[i].Text is "::" or ".")
                {
                    i++;
                    if (i < limit && tokens[i].Kind == TokenKind.Identifier) i++;
                }
                else if (tokens[i].Text == "<")
                {
                    SkipBalancedTokens(tokens, ref i, "<", ">");
                }
                else break;
            }
        }

        while (i < limit)
        {
            if (tokens[i].Text is "?" or "*") i++;
            else if (tokens[i].Text == "[") SkipBalancedTokens(tokens, ref i, "[", "]");
            else break;
        }
    }

    private static int AdvanceMemberEnd(List<Token> tokens, int i, int limit)
    {
        int paren = 0, bracket = 0;
        while (i < limit)
        {
            string t = tokens[i].Text;
            if (t == "(") { paren++; i++; continue; }
            if (t == ")" && paren > 0) { paren--; i++; continue; }
            if (t == "[") { bracket++; i++; continue; }
            if (t == "]" && bracket > 0) { bracket--; i++; continue; }
            if (paren == 0 && bracket == 0)
            {
                if (t == "=>")
                {
                    int semi = AdvanceToTopLevelSemicolon(tokens, i + 1, limit);
                    return semi < limit ? semi + 1 : limit;
                }
                if (t == "{")
                {
                    int close = FindMatchingBrace(tokens, i);
                    return close > i && close < limit ? close + 1 : limit;
                }
                if (t == ";")
                    return i + 1;
            }
            i++;
        }
        return limit;
    }

    private static int AdvanceToTopLevelSemicolon(List<Token> tokens, int i, int limit)
    {
        int paren = 0, bracket = 0, brace = 0;
        while (i < limit)
        {
            string t = tokens[i].Text;
            if (t == "(") paren++;
            else if (t == ")" && paren > 0) paren--;
            else if (t == "[") bracket++;
            else if (t == "]" && bracket > 0) bracket--;
            else if (t == "{") brace++;
            else if (t == "}" && brace > 0) brace--;
            else if (t == ";" && paren == 0 && bracket == 0 && brace == 0) return i;
            i++;
        }
        return limit;
    }

    private static void SkipBalancedTokens(List<Token> tokens, ref int i, string open, string close)
    {
        int end = FindMatchingClose(tokens, i, open, close);
        i = end >= i ? end + 1 : tokens.Count;
    }

    private static int FindMatchingBrace(List<Token> tokens, int openIndex)
        => FindMatchingClose(tokens, openIndex, "{", "}");

    private static int FindMatchingClose(List<Token> tokens, int openIndex, string open, string close)
    {
        int depth = 0;
        for (int k = openIndex; k < tokens.Count; k++)
        {
            if (tokens[k].Text == open) depth++;
            else if (tokens[k].Text == close)
            {
                depth--;
                if (depth == 0) return k;
            }
        }
        return -1;
    }

    private static int FindMatchingOpen(List<Token> tokens, int minIndex, int closeIndex, string open, string close)
    {
        int depth = 0;
        for (int k = closeIndex; k >= minIndex; k--)
        {
            if (tokens[k].Text == close) depth++;
            else if (tokens[k].Text == open)
            {
                depth--;
                if (depth == 0) return k;
            }
        }
        return -1;
    }
}
