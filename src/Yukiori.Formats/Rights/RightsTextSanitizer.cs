// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Yukiori.Formats.Rights;

/// <summary>Single-owner text, display name, URL, and final export sanitizer that prevents local filesystem paths
/// and embedded URL credentials from leaking into credit sheets or JSON archives.</summary>
public static class RightsTextSanitizer
{
    public const string RedactedPathToken = "[REDACTED_PATH]";
    public const int DefaultMaxExcerptChars = 240;
    public const int DefaultMaxUserNoteChars = 512;
    public const int DefaultMaxDisplayNameChars = 128;
    public const int DefaultMaxAssetKeyChars = 128;
    public const int DefaultMaxLicenseSummaryChars = 240;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);

    private static readonly Regex FileUriRegex = new(
        @"\bfile:[\\/]{2,}[^\s""'<>]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexTimeout);

    private static readonly Regex UncPathRegex = new(
        @"\\{2,}[A-Za-z0-9._-]+\\+[^\r\n\t""'<>|]+",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexTimeout);

    private static readonly Regex WindowsDrivePathRegex = new(
        @"(?:^|[^A-Za-z0-9_])[A-Za-z]:[\\/][^\r\n\t""'<>|]+",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexTimeout);

    private static readonly Regex PosixPathRegex = new(
        @"(?:^|[^A-Za-z0-9_.-])/(?:Users|home|Volumes|mnt|var|tmp|private|etc|root|opt)/[^\r\n\t""'<>|]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexTimeout);

    private static readonly Regex InlineUrlCredentialsRegex = new(
        @"\b(https?://)[^/\s""'<>@]+@",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexTimeout);

    private static readonly Regex BareDriveTokenRegex = new(
        @"^[A-Za-z]:$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexTimeout);

    private static readonly HashSet<string> SensitiveQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token",
        "access_token",
        "id_token",
        "refresh_token",
        "auth",
        "authorization",
        "key",
        "api_key",
        "apikey",
        "secret",
        "password",
        "passwd",
        "pwd",
        "sig",
        "signature",
        "session",
        "sessionid",
        "credential",
        "credentials",
    };

    private static readonly char[] TrailingUrlPunctuation =
        ['.', ',', ';', ':', '!', '?', ')', ']', '}', '>', '"', '\'', '）', '】', '」', '』', '。', '、', '，', '；'];

    /// <summary>Strips directory segments, drive prefixes, control characters, and BiDi overrides from a display name.</summary>
    public static string SanitizeDisplayName(string? raw, string fallback = "unnamed-asset")
    {
        string safeFallback = NormalizeSafeFallback(fallback, "unnamed-asset");
        if (string.IsNullOrWhiteSpace(raw)) return safeFallback;

        string cleaned = StripControlAndBidi(raw, preserveLineBreaks: false).Trim();
        if (cleaned.Length == 0) return safeFallback;

        bool? fileUri = TryMatch(FileUriRegex, cleaned);
        if (fileUri is null) return safeFallback;
        if (fileUri.Value)
        {
            cleaned = ExtractFileUriLeaf(cleaned);
        }
        else if (cleaned.StartsWith(@"\\", StringComparison.Ordinal))
        {
            string[] uncParts = cleaned.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            cleaned = uncParts.Length >= 3 ? uncParts[^1] : string.Empty;
        }
        else if (cleaned.IndexOfAny(['\\', '/']) >= 0 || (cleaned.Length >= 2 && char.IsAsciiLetter(cleaned[0]) && cleaned[1] == ':'))
        {
            string[] parts = cleaned.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            cleaned = parts.Length > 0 ? parts[^1] : string.Empty;
        }

        cleaned = CollapseInlineWhitespace(cleaned);
        if (cleaned.Length == 0 ||
            cleaned is "." or ".." ||
            TryMatch(BareDriveTokenRegex, cleaned) is not false ||
            ContainsLocalPathLeak(cleaned))
        {
            return safeFallback;
        }

        return TruncateWithEllipsis(cleaned, DefaultMaxDisplayNameChars);
    }

    /// <summary>Normalizes an AssetKey and guarantees no filesystem path can pass through as an identifier.</summary>
    public static string SanitizeAssetKey(string? raw, string fallback)
    {
        string safeFallback = NormalizeSafeFallback(fallback, "asset-000");
        if (string.IsNullOrWhiteSpace(raw)) return safeFallback;

        string cleaned = CollapseInlineWhitespace(StripControlAndBidi(raw, preserveLineBreaks: false));
        if (cleaned.Length == 0) return safeFallback;

        if (HasPathSeparator(cleaned))
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(cleaned));
            return "sha256:" + Convert.ToHexStringLower(hash.AsSpan(0, 8));
        }

        return TruncateWithEllipsis(cleaned, DefaultMaxAssetKeyChars);
    }

    /// <summary>Sanitizes free-form text (comments, excerpts, user notes) by normalizing line endings, removing
    /// control/BiDi characters, redacting local paths and URL credentials, and applying a length bound.</summary>
    public static string SanitizeFreeText(string? raw, int maxChars, out int redactedPathCount)
    {
        redactedPathCount = 0;
        if (maxChars <= 0) throw new ArgumentOutOfRangeException(nameof(maxChars), maxChars, "Maximum length must be positive.");
        if (string.IsNullOrEmpty(raw)) return string.Empty;

        string normalized = StripControlAndBidi(raw, preserveLineBreaks: true);
        string redacted = RedactPathsAndCredentials(normalized, out redactedPathCount).Trim();
        return TruncateWithEllipsis(redacted, maxChars);
    }

    /// <summary>Sanitizes a single-line metadata value (e.g. author name or license summary).</summary>
    public static string SanitizeSingleLine(string? raw, int maxChars, out int redactedPathCount)
    {
        string text = SanitizeFreeText(raw, maxChars, out redactedPathCount);
        if (text.Length == 0) return string.Empty;
        return TruncateWithEllipsis(CollapseInlineWhitespace(text), maxChars);
    }

    /// <summary>Validates and normalizes an HTTP/HTTPS URL. Rejects non-HTTP(S) schemes, embedded credentials,
    /// and local path patterns, and strips obvious credential query parameters.</summary>
    public static string? SanitizeHttpUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        string candidate = StripControlAndBidi(raw, preserveLineBreaks: false).Trim();
        candidate = TrimTrailingUrlPunctuation(candidate);
        if (candidate.Length == 0) return null;

        if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri)) return null;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(uri.Host)) return null;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return null;

        string sanitizedQuery = SanitizeQuery(uri.Query);
        string result;
        if (!string.Equals(sanitizedQuery, uri.Query, StringComparison.Ordinal))
        {
            var builder = new UriBuilder(uri)
            {
                Query = sanitizedQuery.TrimStart('?'),
            };
            if (uri.IsDefaultPort) builder.Port = -1;
            result = builder.Uri.AbsoluteUri;
        }
        else
        {
            result = uri.AbsoluteUri;
        }

        return ContainsLocalPathLeak(result) ? null : result;
    }

    /// <summary>Returns true if the text contains any Windows drive path, UNC path, POSIX user/system path,
    /// or file:// URI pattern (including JSON-escaped backslashes), or if matching times out.</summary>
    public static bool ContainsLocalPathLeak(string? text)
    {
        if (string.IsNullOrEmpty(text) || !HasPathSeparator(text)) return false;
        return TryMatch(FileUriRegex, text) is not false ||
               TryMatch(UncPathRegex, text) is not false ||
               TryMatch(WindowsDrivePathRegex, text) is not false ||
               TryMatch(PosixPathRegex, text) is not false;
    }

    /// <summary>Returns true for embedded HTTP/HTTPS userinfo credentials or a match timeout.</summary>
    public static bool ContainsUrlCredentials(string? text)
        => !string.IsNullOrEmpty(text) && TryMatch(InlineUrlCredentialsRegex, text) is not false;

    // All local path patterns require a separator. Keys and fallbacks reject
    // any separator, so they never need a second, regex-based check.
    private static bool HasPathSeparator(string value) => value.IndexOfAny(['\\', '/']) >= 0;

    // Only a completed negative match can clear a leak check. A timeout must
    // also be distinguishable from a confirmed file URI when extracting a leaf.
    private static bool? TryMatch(Regex pattern, string text)
    {
        try { return pattern.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>Final defense-in-depth pass for rendered text/Markdown exports.</summary>
    public static string RedactFinalText(string content, out int redactedCount)
    {
        ArgumentNullException.ThrowIfNull(content);
        return RedactPathsAndCredentials(content, out redactedCount);
    }

    private static string RedactPathsAndCredentials(string text, out int redactedCount)
    {
        try
        {
            return RedactPathsAndCredentialsCore(text, out redactedCount);
        }
        catch (RegexMatchTimeoutException)
        {
            // Discard all intermediate output. Count the whole input as one redaction.
            redactedCount = 1;
            return RedactedPathToken;
        }
    }

    private static string RedactPathsAndCredentialsCore(string text, out int redactedCount)
    {
        int count = 0;

        string result = FileUriRegex.Replace(text, _ =>
        {
            count++;
            return RedactedPathToken;
        });

        result = UncPathRegex.Replace(result, _ =>
        {
            count++;
            return RedactedPathToken;
        });

        result = WindowsDrivePathRegex.Replace(result, match =>
        {
            count++;
            string value = match.Value;
            if (value.Length >= 3 && value[1] == ':') return RedactedPathToken;
            return value[0] + RedactedPathToken;
        });

        result = PosixPathRegex.Replace(result, match =>
        {
            count++;
            string value = match.Value;
            if (value[0] == '/') return RedactedPathToken;
            return value[0] + RedactedPathToken;
        });

        result = InlineUrlCredentialsRegex.Replace(result, match =>
        {
            count++;
            return match.Groups[1].Value;
        });

        redactedCount = count;
        return result;
    }

    private static string ExtractFileUriLeaf(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.IsFile)
        {
            string local = uri.AbsolutePath;
            string[] parts = local.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0)
            {
                string decoded = Uri.UnescapeDataString(parts[^1]);
                return decoded;
            }
        }

        string[] fallbackParts = value.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return fallbackParts.Length > 1 ? fallbackParts[^1] : string.Empty;
    }

    private static string SanitizeQuery(string query)
    {
        if (string.IsNullOrEmpty(query) || query == "?") return string.Empty;

        string trimmed = query.StartsWith('?') ? query[1..] : query;
        string[] segments = trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(segments.Length);
        foreach (string segment in segments)
        {
            int eq = segment.IndexOf('=');
            string key = eq >= 0 ? segment[..eq] : segment;
            if (SensitiveQueryKeys.Contains(key)) continue;
            kept.Add(segment);
        }

        return kept.Count == 0 ? string.Empty : "?" + string.Join("&", kept);
    }

    private static string TrimTrailingUrlPunctuation(string value)
    {
        int end = value.Length;
        while (end > 0 && Array.IndexOf(TrailingUrlPunctuation, value[end - 1]) >= 0)
        {
            char last = value[end - 1];
            if (last == ')' && HasBalancedParentheses(value.AsSpan(0, end))) break;
            end--;
        }

        return value[..end];
    }

    private static bool HasBalancedParentheses(ReadOnlySpan<char> span)
    {
        int depth = 0;
        foreach (char c in span)
        {
            if (c == '(') depth++;
            else if (c == ')')
            {
                if (depth == 0) return false;
                depth--;
            }
        }

        return depth == 0;
    }

    private static string StripControlAndBidi(string input, bool preserveLineBreaks)
    {
        var sb = new StringBuilder(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '\r')
            {
                if (i + 1 < input.Length && input[i + 1] == '\n') i++;
                sb.Append(preserveLineBreaks ? '\n' : ' ');
                continue;
            }

            if (c == '\n')
            {
                sb.Append(preserveLineBreaks ? '\n' : ' ');
                continue;
            }

            if (c == '\t')
            {
                sb.Append(preserveLineBreaks ? '\t' : ' ');
                continue;
            }

            if (IsDisallowedControlOrBidi(c)) continue;
            sb.Append(c);
        }

        return sb.ToString();
    }

    private static bool IsDisallowedControlOrBidi(char c)
        => c < 0x20 ||
           (c >= 0x7F && c <= 0x9F) ||
           c == '\u061C' ||
           c == '\u200E' ||
           c == '\u200F' ||
           (c >= '\u202A' && c <= '\u202E') ||
           (c >= '\u2066' && c <= '\u2069') ||
           c == '\uFEFF';

    private static string CollapseInlineWhitespace(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;

        var sb = new StringBuilder(value.Length);
        bool previousWasSpace = false;
        foreach (char c in value)
        {
            if (char.IsWhiteSpace(c))
            {
                if (!previousWasSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    previousWasSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                previousWasSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.ToString();
    }

    private static string TruncateWithEllipsis(string value, int maxChars)
    {
        if (value.Length <= maxChars) return value;
        if (maxChars == 1) return "…";
        return value[..(maxChars - 1)].TrimEnd() + "…";
    }

    private static string NormalizeSafeFallback(string? fallback, string defaultValue)
    {
        if (string.IsNullOrWhiteSpace(fallback)) return defaultValue;
        string cleaned = CollapseInlineWhitespace(StripControlAndBidi(fallback, preserveLineBreaks: false));
        if (cleaned.Length == 0 || HasPathSeparator(cleaned))
        {
            return defaultValue;
        }

        return cleaned;
    }
}
