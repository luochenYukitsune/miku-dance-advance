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
        var tokens = Tokenize(stripped);
        var partialTypes = ExtractPartialTypeScans(tokens);
        var externalMemberAccesses = ExtractExternalTypeMemberAccesses(tokens);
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
                            scans.Add(ScanPartialType(typeName, tokens, nameIndex + 1, headerEnd, bodyStart, closeBrace));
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

    private static PartialTypeScan ScanPartialType(
        string typeName, List<Token> tokens, int headerAfterName, int headerEnd, int bodyStart, int bodyEnd)
    {
        var declared = new List<PartialMemberDeclaration>();
        var directRefs = new HashSet<string>(StringComparer.Ordinal);
        var sameTypeRefs = new HashSet<string>(StringComparer.Ordinal);
        var nestedStaticRefs = new HashSet<string>(StringComparer.Ordinal);

        var typeLevelShadowed = new HashSet<string>(StringComparer.Ordinal);
        var typeLevelSameTypeVars = new HashSet<string>(StringComparer.Ordinal);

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
                ExtractParameterNames(tokens, h + 1, rpEnd, typeName, typeLevelShadowed, typeLevelSameTypeVars);
                ScanTokenRange(tokens, h + 1, rpEnd, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                h = rpEnd + 1;
            }
        }
        if (h < headerEnd)
            ScanTokenRange(tokens, h, headerEnd, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);

        // First quick pass: collect any field names in this partial typed as `typeName` so member bodies know them.
        CollectSameTypeFieldNames(tokens, bodyStart, bodyEnd, typeName, typeLevelSameTypeVars);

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
                ScanTokenRange(tokens, aStart, aEnd, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);

            // 1. Nested type declaration: class/struct/record/interface/enum
            if (IsTypeDeclarationKeyword(tokens, i, bodyEnd))
            {
                int kwIndex = i;
                i++;
                if (tokens[kwIndex].Text == "record" && i < bodyEnd && !tokens[i].IsVerbatim && tokens[i].Text is "class" or "struct")
                    i++;
                if (i < bodyEnd && tokens[i].Kind == TokenKind.Identifier)
                {
                    declared.Add(new(tokens[i].Text, PartialMemberKind.NestedType, IsStatic: true));
                    i++;
                }
                int nestedStart = i;
                int nestedEnd = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanNestedTypeRange(tokens, nestedStart, nestedEnd, typeName, typeLevelSameTypeVars, nestedStaticRefs, sameTypeRefs);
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
                ScanNestedTypeRange(tokens, sigStart, semi, typeName, typeLevelSameTypeVars, nestedStaticRefs, sameTypeRefs);
                i = semi < bodyEnd ? semi + 1 : bodyEnd;
                continue;
            }

            // 3. Event declaration
            if (IsKeyword(tokens[i], "event"))
            {
                i++;
                int typeStart = i;
                SkipTypeSyntax(tokens, ref i, bodyEnd);
                ScanTokenRange(tokens, typeStart, i, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);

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
                    ScanTokenRange(tokens, i + 1, close > i ? close : bodyEnd, typeName, evShadow, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                    i = close > i ? close + 1 : bodyEnd;
                }
                else
                {
                    ParseFieldDeclaratorTail(tokens, ref i, bodyEnd, typeName, isStatic, PartialMemberKind.Event,
                        typeLevelShadowed, typeLevelSameTypeVars, declared, directRefs, sameTypeRefs);
                }
                continue;
            }

            // 4. Finalizer: ~TypeName()
            if (tokens[i].Text == "~")
            {
                int end = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanTokenRange(tokens, i + 1, end, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                i = end;
                continue;
            }

            // 5. Conversion operator: implicit/explicit operator ...
            if (IsKeyword(tokens[i], "implicit") || IsKeyword(tokens[i], "explicit"))
            {
                int end = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanMethodLikeMember(tokens, i, end, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                i = end;
                continue;
            }

            // 6. Constructor: TypeName(...)
            if (tokens[i].Kind == TokenKind.Identifier && tokens[i].Text == typeName
                && i + 1 < bodyEnd && tokens[i + 1].Text == "(")
            {
                int end = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanMethodLikeMember(tokens, i + 1, end, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                i = end;
                continue;
            }

            // 7. Typed member: method, property, field, indexer, or operator
            int memberTypeStart = i;
            SkipTypeSyntax(tokens, ref i, bodyEnd);
            int memberTypeEnd = i;
            ScanTokenRange(tokens, memberTypeStart, memberTypeEnd, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);

            if (i >= bodyEnd) break;

            // Operator: Type operator +(...)
            if (IsKeyword(tokens[i], "operator"))
            {
                int end = AdvanceMemberEnd(tokens, i, bodyEnd);
                ScanMethodLikeMember(tokens, i, end, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                i = end;
                continue;
            }

            // Indexer: Type this[...]
            if (IsKeyword(tokens[i], "this") && i + 1 < bodyEnd && tokens[i + 1].Text == "[")
            {
                int rb = FindMatchingClose(tokens, i + 1, "[", "]");
                var idxShadow = new HashSet<string>(typeLevelShadowed, StringComparer.Ordinal) { "value" };
                var idxSameType = new HashSet<string>(typeLevelSameTypeVars, StringComparer.Ordinal);
                if (rb > i + 1)
                {
                    ExtractParameterNames(tokens, i + 2, rb, typeName, idxShadow, idxSameType);
                    ScanTokenRange(tokens, i + 2, rb, typeName, idxShadow, idxSameType, directRefs, sameTypeRefs);
                }
                int afterBracket = rb > i + 1 ? rb + 1 : i + 1;
                int end = AdvanceMemberEnd(tokens, afterBracket, bodyEnd);
                ScanTokenRange(tokens, afterBracket, end, typeName, idxShadow, idxSameType, directRefs, sameTypeRefs);
                i = end;
                continue;
            }

            // Named member (method, property, or field)
            string memberName = ReadMemberNameOrExplicitInterface(tokens, ref i, bodyEnd, out bool isExplicitImpl);
            if (memberName.Length == 0)
            {
                i = AdvanceMemberEnd(tokens, i, bodyEnd);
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
                    ExtractParameterNames(tokens, i + 1, rp, typeName, memberShadow, memberSameType);
                    ScanTokenRange(tokens, i + 1, rp, typeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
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
                        ScanTokenRange(tokens, bodyOrEnd, close > i ? close : bodyEnd, typeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                        i = close > i ? close + 1 : bodyEnd;
                        break;
                    }
                    if (tokens[i].Text == "=>")
                    {
                        hasBody = true;
                        int semi = AdvanceToTopLevelSemicolon(tokens, i + 1, bodyEnd);
                        ScanTokenRange(tokens, bodyOrEnd, semi, typeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                        i = semi < bodyEnd ? semi + 1 : bodyEnd;
                        break;
                    }
                    if (tokens[i].Text == ";")
                    {
                        ScanTokenRange(tokens, bodyOrEnd, i, typeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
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
                    ScanTokenRange(tokens, i + 1, close > i ? close : bodyEnd, typeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                    i = close > i ? close + 1 : bodyEnd;
                    if (i < bodyEnd && tokens[i].Text == "=")
                    {
                        int semi = AdvanceToTopLevelSemicolon(tokens, i + 1, bodyEnd);
                        ScanTokenRange(tokens, i + 1, semi, typeName, typeLevelShadowed, typeLevelSameTypeVars, directRefs, sameTypeRefs);
                        i = semi < bodyEnd ? semi + 1 : bodyEnd;
                    }
                }
                else
                {
                    int semi = AdvanceToTopLevelSemicolon(tokens, i + 1, bodyEnd);
                    ScanTokenRange(tokens, i + 1, semi, typeName, memberShadow, memberSameType, directRefs, sameTypeRefs);
                    i = semi < bodyEnd ? semi + 1 : bodyEnd;
                }
                continue;
            }

            // Field / const (possibly with multiple comma-separated declarators)
            if (!isExplicitImpl)
                declared.Add(new(memberName, PartialMemberKind.Field, isStatic));
            ParseFieldDeclaratorTail(tokens, ref i, bodyEnd, typeName, isStatic, PartialMemberKind.Field,
                typeLevelShadowed, typeLevelSameTypeVars, declared, directRefs, sameTypeRefs);
        }

        return new PartialTypeScan(typeName, declared, directRefs, sameTypeRefs, nestedStaticRefs);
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
                if (next < bodyEnd && tokens[next].Text == "?") next++;
                if (next < bodyEnd && tokens[next].Kind == TokenKind.Identifier
                    && next + 1 < bodyEnd && tokens[next + 1].Text is ";" or "=" or ",")
                {
                    sameTypeVars.Add(tokens[next].Text);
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
        var nestedLocals = new HashSet<string>(StringComparer.Ordinal);
        DiscoverLocalTypedVars(tokens, start, end, enclosingTypeName, nestedLocals, sameType);
        // Inside a nested type, unqualified identifiers can reference static members and nested types of the enclosing type.
        ScanTokenRange(tokens, start, end, enclosingTypeName, nestedLocals, sameType, nestedStaticRefs, sameTypeRefs);
    }

    private static void ScanTokenRange(
        List<Token> tokens, int start, int end, string typeName,
        HashSet<string> initialShadowed, HashSet<string> initialSameTypeVars,
        HashSet<string> directRefs, HashSet<string> sameTypeRefs)
    {
        if (start >= end) return;
        var shadowed = new HashSet<string>(initialShadowed, StringComparer.Ordinal);
        var sameTypeVars = new HashSet<string>(initialSameTypeVars, StringComparer.Ordinal);
        DiscoverLocalTypedVars(tokens, start, end, typeName, shadowed, sameTypeVars);

        // Track brace depths that belong to object/with initializers (`new ... { Prop = ... }` or `with { Prop = ... }`).
        var initializerBraceStack = new Stack<bool>();
        for (int k = start; k < end; k++)
        {
            var tok = tokens[k];
            if (tok.Text == "{")
            {
                bool isInit = k > start && IsObjectOrWithInitializerOpen(tokens, start, k);
                initializerBraceStack.Push(isInit);
                continue;
            }
            if (tok.Text == "}")
            {
                if (initializerBraceStack.Count > 0) initializerBraceStack.Pop();
                continue;
            }

            if (tok.Kind != TokenKind.Identifier) continue;
            if (!tok.IsVerbatim && CSharpKeywords.Contains(tok.Text)) continue;

            string prevText = k > start ? tokens[k - 1].Text : string.Empty;
            string nextText = k + 1 < end ? tokens[k + 1].Text : string.Empty;

            // Qualified member access: `receiver.Member` / `receiver?.Member` / `receiver->Member`
            if (prevText is "." or "?." or "->")
            {
                if (k >= start + 2)
                {
                    var receiver = tokens[k - 2];
                    if (receiver.Text == "this" || (receiver.Kind == TokenKind.Identifier && receiver.Text == typeName))
                        directRefs.Add(tok.Text);
                    else if (receiver.Kind == TokenKind.Identifier && sameTypeVars.Contains(receiver.Text))
                        sameTypeRefs.Add(tok.Text);
                }
                continue;
            }

            // Alias qualifier `global::Foo`
            if (prevText == "::") continue;

            // Named argument label `Method(argName: value)`
            if (nextText == ":" && prevText is "(" or "," or "[") continue;

            // Object or `with` initializer target property: `{ Prop = value, Prop2 = value2 }`
            if (initializerBraceStack.Count > 0 && initializerBraceStack.Peek()
                && prevText is "{" or "," && nextText == "=")
                continue;

            // Local variable / parameter shadowing suppresses unqualified references (explicit `this.` was handled above).
            if (shadowed.Contains(tok.Text)) continue;

            directRefs.Add(tok.Text);
        }
    }

    private static void DiscoverLocalTypedVars(
        List<Token> tokens, int start, int end, string typeName,
        HashSet<string> shadowed, HashSet<string> sameTypeVars)
    {
        for (int k = start; k < end; k++)
        {
            var tok = tokens[k];
            if (tok.Kind != TokenKind.Identifier) continue;

            // `var x = ...` or `out var x` or `foreach (var x in ...)`
            if (!tok.IsVerbatim && tok.Text == "var" && k + 1 < end && tokens[k + 1].Kind == TokenKind.Identifier)
            {
                string varName = tokens[k + 1].Text;
                shadowed.Add(varName);
                // Detect `var x = new TypeName(`
                if (k + 4 < end && tokens[k + 2].Text == "=" && IsKeyword(tokens[k + 3], "new")
                    && tokens[k + 4].Kind == TokenKind.Identifier && tokens[k + 4].Text == typeName)
                {
                    sameTypeVars.Add(varName);
                }
                continue;
            }

            // `TypeName x` or `TypeName? x` (parameter, local, foreach, catch, pattern `is TypeName x`)
            if (tok.Text == typeName)
            {
                int next = k + 1;
                if (next < end && tokens[next].Text == "?") next++;
                if (next < end && tokens[next].Kind == TokenKind.Identifier
                    && (!CSharpKeywords.Contains(tokens[next].Text) || tokens[next].IsVerbatim))
                {
                    string varName = tokens[next].Text;
                    sameTypeVars.Add(varName);
                    shadowed.Add(varName);
                }
                continue;
            }

            // `catch (SomeException ex)` or `foreach (SomeType item in ...)`
            if (!tok.IsVerbatim && tok.Text is "foreach" or "catch" && k + 1 < end && tokens[k + 1].Text == "(")
            {
                int rp = FindMatchingClose(tokens, k + 1, "(", ")");
                if (rp > k + 1)
                {
                    int stop = rp;
                    if (tok.Text == "foreach")
                    {
                        for (int m = k + 2; m < rp; m++)
                            if (IsKeyword(tokens[m], "in")) { stop = m; break; }
                    }
                    if (stop > k + 2 && tokens[stop - 1].Kind == TokenKind.Identifier
                        && (!CSharpKeywords.Contains(tokens[stop - 1].Text) || tokens[stop - 1].IsVerbatim))
                    {
                        shadowed.Add(tokens[stop - 1].Text);
                    }
                }
                continue;
            }

            // `out Type name`
            if (!tok.IsVerbatim && tok.Text == "out" && k + 2 < end)
            {
                int p = k + 1;
                SkipTypeSyntax(tokens, ref p, end);
                if (p < end && tokens[p].Kind == TokenKind.Identifier
                    && (!CSharpKeywords.Contains(tokens[p].Text) || tokens[p].IsVerbatim))
                    shadowed.Add(tokens[p].Text);
                continue;
            }

            // Simple single-parameter lambda `x => ...`
            if (k + 1 < end && tokens[k + 1].Text == "=>" && !CSharpKeywords.Contains(tok.Text))
            {
                string prevText = k > start ? tokens[k - 1].Text : string.Empty;
                if (prevText is "(" or "," or "=" or "=>" or ":" or "return" or "?" or "??")
                    shadowed.Add(tok.Text);
                continue;
            }

            // Typed local declaration `Type ident =` or `Type ident;` (excluding `return`, `throw`, `await`, etc.)
            if (k > start && tokens[k - 1].Text is ";" or "{" or "else" or ")" or "using" or "for")
            {
                if (!CSharpKeywords.Contains(tok.Text) || tok.Text is "int" or "uint" or "long" or "ulong" or "short"
                    or "ushort" or "byte" or "sbyte" or "bool" or "double" or "float" or "decimal" or "string" or "char" or "object" or "nint" or "nuint")
                {
                    int p = k;
                    SkipTypeSyntax(tokens, ref p, end);
                    if (p < end && tokens[p].Kind == TokenKind.Identifier
                        && (!CSharpKeywords.Contains(tokens[p].Text) || tokens[p].IsVerbatim)
                        && p + 1 < end && tokens[p + 1].Text is "=" or ";" or ",")
                    {
                        shadowed.Add(tokens[p].Text);
                    }
                }
            }
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> ExtractExternalTypeMemberAccesses(List<Token> tokens)
    {
        // Map variable/parameter/field identifiers to their declared top-level type name (e.g. `SceneAnimationSession session`).
        var varToType = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Kind != TokenKind.Identifier) continue;
            if (!tok.IsVerbatim && CSharpKeywords.Contains(tok.Text)) continue;

            // `var x = new TypeName(...)`
            if (i >= 3 && IsKeyword(tokens[i - 1], "new") && tokens[i - 2].Text == "="
                && tokens[i - 3].Kind == TokenKind.Identifier && i + 1 < tokens.Count && tokens[i + 1].Text is "(" or "{")
            {
                AddVarType(varToType, tokens[i - 3].Text, tok.Text);
            }

            // `TypeName ident` or `TypeName? ident` (where TypeName starts with uppercase)
            if (tok.Text.Length > 0 && char.IsUpper(tok.Text[0]))
            {
                int next = i + 1;
                if (next < tokens.Count && tokens[next].Text == "?") next++;
                if (next < tokens.Count && tokens[next].Kind == TokenKind.Identifier
                    && (!CSharpKeywords.Contains(tokens[next].Text) || tokens[next].IsVerbatim))
                {
                    string afterVar = next + 1 < tokens.Count ? tokens[next + 1].Text : string.Empty;
                    if (afterVar is "," or ")" or ";" or "=" or "in")
                        AddVarType(varToType, tokens[next].Text, tok.Text);
                }
            }
        }

        var accesses = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        for (int i = 2; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != TokenKind.Identifier) continue;
            if (tokens[i - 1].Text is not ("." or "?.")) continue;
            var receiver = tokens[i - 2];
            if (receiver.Kind != TokenKind.Identifier) continue;

            // Direct static access: `TypeName.Member`
            if (receiver.Text.Length > 0 && char.IsUpper(receiver.Text[0]) && !CSharpKeywords.Contains(receiver.Text))
                AddTypeAccess(accesses, receiver.Text, tokens[i].Text);

            // Instance access via typed variable: `session.SetActorClock`
            if (varToType.TryGetValue(receiver.Text, out var types))
                foreach (string t in types)
                    AddTypeAccess(accesses, t, tokens[i].Text);
        }

        // Also capture object-initializer member assignments: `new TypeName(...) { Member = value }`
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Text != "{") continue;
            string? initType = TryResolveObjectInitializerType(tokens, i);
            if (initType is null) continue;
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
                    AddTypeAccess(accesses, initType, tokens[k].Text);
                }
            }
        }

        return accesses.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlySet<string>)kv.Value,
            StringComparer.Ordinal);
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
        while (i < limit)
        {
            if (tokens[i].Text == "{")
            {
                int close = FindMatchingBrace(tokens, i);
                return close > i ? close + 1 : limit;
            }
            if (tokens[i].Text == ";")
                return i + 1;
            if (tokens[i].Text == "(") { SkipBalancedTokens(tokens, ref i, "(", ")"); continue; }
            if (tokens[i].Text == "[") { SkipBalancedTokens(tokens, ref i, "[", "]"); continue; }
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
