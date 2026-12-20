// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Yukiori.Application.Commands;

/// <summary>
/// Limits applied while validating and canonicalizing incoming command JSON payloads.
/// </summary>
public sealed class CanonicalJsonOptions
{
    public const int DefaultMaxDepth = 64;

    /// <summary>
    /// Upper bound for <see cref="MaxDepth"/> to prevent recursive parser/serializer stack overflow
    /// and guarantee <c>MaxDepth + 1</c> remains safely representable for <see cref="JsonReaderOptions"/>.
    /// </summary>
    public const int MaxAllowedDepth = 512;

    public const int DefaultMaxPayloadBytes = 1024 * 1024;

    public static CanonicalJsonOptions Default { get; } = new();

    /// <summary>
    /// Maximum allowed JSON container nesting depth (between 1 and <see cref="MaxAllowedDepth"/>).
    /// </summary>
    public int MaxDepth { get; }
    public int MaxPayloadBytes { get; }

    public CanonicalJsonOptions(int maxDepth = DefaultMaxDepth, int maxPayloadBytes = DefaultMaxPayloadBytes)
    {
        if (maxDepth < 1 || maxDepth > MaxAllowedDepth)
            throw new ArgumentOutOfRangeException(nameof(maxDepth), maxDepth, $"MaxDepth must be between 1 and {MaxAllowedDepth}.");
        if (maxPayloadBytes < 2)
            throw new ArgumentOutOfRangeException(nameof(maxPayloadBytes), maxPayloadBytes, "MaxPayloadBytes must be at least 2.");

        MaxDepth = maxDepth;
        MaxPayloadBytes = maxPayloadBytes;
    }
}

/// <summary>
/// Canonical JSON text paired with its lowercase hexadecimal SHA-256 digest.
/// </summary>
public readonly record struct CanonicalJsonDigest(string CanonicalJson, string Sha256Hex);

/// <summary>
/// Deterministic RFC 8259 JSON canonicalizer and SHA-256 hasher that sorts object keys,
/// normalizes numbers, rejects duplicate keys, and enforces depth and byte-size bounds.
/// </summary>
/// <remarks>
/// Cross-language canonicalization profile (intentional differences from RFC 8785 JCS):
/// object keys are sorted by UTF-16 code unit order (<see cref="StringComparer.Ordinal"/>) with strict
/// duplicate-key rejection; decimal numbers are normalized exactly without IEEE-754 rounding, using
/// fixed-point notation for scientific exponents in <c>[-6, 21)</c> and lowercase <c>e</c> without a
/// leading <c>+</c> for positive exponents outside that range (e.g. <c>1.25e23</c>, <c>5e-8</c>).
/// </remarks>
public static class CanonicalJsonHasher
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool TryCanonicalizeAndHash(
        string? json,
        out CanonicalJsonDigest digest,
        out CommandError? error,
        CanonicalJsonOptions? options = null)
    {
        digest = default;
        CanonicalJsonOptions effective = options ?? CanonicalJsonOptions.Default;

        if (json is null)
        {
            error = new CommandError(CommandErrorCode.InvalidPayload, "Command payload JSON must not be null.");
            return false;
        }

        int byteCount = Encoding.UTF8.GetByteCount(json);
        if (byteCount > effective.MaxPayloadBytes)
        {
            error = new CommandError(
                CommandErrorCode.PayloadSizeLimitExceeded,
                $"Command payload size ({byteCount} bytes) exceeds limit ({effective.MaxPayloadBytes} bytes).");
            return false;
        }

        byte[] utf8Bytes;
        try
        {
            utf8Bytes = StrictUtf8.GetBytes(json);
        }
        catch (EncoderFallbackException)
        {
            error = new CommandError(CommandErrorCode.InvalidPayload, "Command payload contains invalid UTF-16 surrogate data.");
            return false;
        }

        return TryCanonicalizeAndHash(utf8Bytes, out digest, out error, effective);
    }

    public static bool TryCanonicalizeAndHash(
        ReadOnlySpan<byte> utf8Json,
        out CanonicalJsonDigest digest,
        out CommandError? error,
        CanonicalJsonOptions? options = null)
    {
        digest = default;
        CanonicalJsonOptions effective = options ?? CanonicalJsonOptions.Default;

        if (utf8Json.Length > effective.MaxPayloadBytes)
        {
            error = new CommandError(
                CommandErrorCode.PayloadSizeLimitExceeded,
                $"Command payload size ({utf8Json.Length} bytes) exceeds limit ({effective.MaxPayloadBytes} bytes).");
            return false;
        }

        if (utf8Json.IsEmpty)
        {
            error = new CommandError(CommandErrorCode.InvalidPayload, "Command payload JSON must not be empty.");
            return false;
        }

        // JsonReaderOptions.MaxDepth == 0 defaults to 64 in System.Text.Json.
        // Configure MaxDepth + 1 so Utf8JsonReader can read the first container token that exceeds
        // effective.MaxDepth and TryReadNode deterministically reports PayloadDepthLimitExceeded.
        var readerOptions = new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = effective.MaxDepth + 1
        };

        var reader = new Utf8JsonReader(utf8Json, readerOptions);
        try
        {
            if (!reader.Read())
            {
                error = new CommandError(CommandErrorCode.InvalidPayload, "Command payload JSON contains no tokens.");
                return false;
            }

            if (!TryReadNode(ref reader, depth: 0, effective.MaxDepth, out CanonicalNode? root, out error))
                return false;

            if (reader.Read())
            {
                error = new CommandError(CommandErrorCode.InvalidPayload, "Command payload JSON contains trailing tokens.");
                return false;
            }

            using var buffer = new MemoryStream(Math.Min(utf8Json.Length, 4096));
            WriteCanonicalNode(buffer, root!);
            byte[] canonicalBytes = buffer.ToArray();
            string canonicalJson = StrictUtf8.GetString(canonicalBytes);
            string sha256Hex = ComputeSha256Hex(canonicalBytes);

            digest = new CanonicalJsonDigest(canonicalJson, sha256Hex);
            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            error = new CommandError(CommandErrorCode.InvalidPayload, "Command payload is not valid JSON.", ex.Message);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            error = new CommandError(CommandErrorCode.InvalidPayload, "Command payload contains invalid JSON text.", ex.Message);
            return false;
        }
    }

    /// <summary>
    /// Computes the deterministic request fingerprint used for idempotency conflict detection.
    /// </summary>
    public static string ComputeCommandRequestHash(CommandEnvelope envelope, string canonicalPayloadJson)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(canonicalPayloadJson);

        using var buffer = new MemoryStream(256 + canonicalPayloadJson.Length);
        buffer.WriteByte((byte)'{');
        WriteCanonicalString(buffer, "commandName");
        buffer.WriteByte((byte)':');
        WriteCanonicalString(buffer, envelope.CommandName);
        buffer.WriteByte((byte)',');

        WriteCanonicalString(buffer, "documentId");
        buffer.WriteByte((byte)':');
        if (envelope.ExplicitDocumentId is null)
            WriteAscii(buffer, "null");
        else
            WriteCanonicalString(buffer, envelope.ExplicitDocumentId);
        buffer.WriteByte((byte)',');

        WriteCanonicalString(buffer, "expectedRevision");
        buffer.WriteByte((byte)':');
        if (envelope.ExpectedRevision.HasValue)
            WriteAscii(buffer, envelope.ExpectedRevision.Value.ToString(CultureInfo.InvariantCulture));
        else
            WriteAscii(buffer, "null");
        buffer.WriteByte((byte)',');

        WriteCanonicalString(buffer, "payload");
        buffer.WriteByte((byte)':');
        byte[] payloadBytes = StrictUtf8.GetBytes(canonicalPayloadJson);
        buffer.Write(payloadBytes, 0, payloadBytes.Length);
        buffer.WriteByte((byte)',');

        WriteCanonicalString(buffer, "protocolVersion");
        buffer.WriteByte((byte)':');
        WriteCanonicalString(buffer, envelope.ProtocolVersion.WireFormat);
        buffer.WriteByte((byte)'}');

        return ComputeSha256Hex(buffer.ToArray());
    }

    private static bool TryReadNode(
        ref Utf8JsonReader reader,
        int depth,
        int maxDepth,
        out CanonicalNode? node,
        out CommandError? error)
    {
        node = null;
        error = null;

        switch (reader.TokenType)
        {
            case JsonTokenType.StartObject:
            {
                int nextDepth = depth + 1;
                if (nextDepth > maxDepth)
                {
                    error = new CommandError(
                        CommandErrorCode.PayloadDepthLimitExceeded,
                        $"Command payload nesting depth exceeds limit ({maxDepth}).");
                    return false;
                }

                var properties = new Dictionary<string, CanonicalNode>(StringComparer.Ordinal);
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndObject)
                    {
                        node = CanonicalNode.CreateObject(properties);
                        return true;
                    }

                    if (reader.TokenType != JsonTokenType.PropertyName)
                    {
                        error = new CommandError(CommandErrorCode.InvalidPayload, "Expected property name inside JSON object.");
                        return false;
                    }

                    if (!TryGetValidatedString(ref reader, out string key, out error))
                        return false;

                    if (properties.ContainsKey(key))
                    {
                        error = new CommandError(
                            CommandErrorCode.DuplicateJsonKey,
                            $"Duplicate JSON object key '{key}' is not allowed.");
                        return false;
                    }

                    if (!reader.Read())
                    {
                        error = new CommandError(CommandErrorCode.InvalidPayload, $"Unexpected end of JSON after property '{key}'.");
                        return false;
                    }

                    if (!TryReadNode(ref reader, nextDepth, maxDepth, out CanonicalNode? valueNode, out error))
                        return false;

                    properties.Add(key, valueNode!);
                }

                error = new CommandError(CommandErrorCode.InvalidPayload, "Unterminated JSON object.");
                return false;
            }

            case JsonTokenType.StartArray:
            {
                int nextDepth = depth + 1;
                if (nextDepth > maxDepth)
                {
                    error = new CommandError(
                        CommandErrorCode.PayloadDepthLimitExceeded,
                        $"Command payload nesting depth exceeds limit ({maxDepth}).");
                    return false;
                }

                var items = new List<CanonicalNode>();
                while (reader.Read())
                {
                    if (reader.TokenType == JsonTokenType.EndArray)
                    {
                        node = CanonicalNode.CreateArray(items);
                        return true;
                    }

                    if (!TryReadNode(ref reader, nextDepth, maxDepth, out CanonicalNode? elementNode, out error))
                        return false;

                    items.Add(elementNode!);
                }

                error = new CommandError(CommandErrorCode.InvalidPayload, "Unterminated JSON array.");
                return false;
            }

            case JsonTokenType.String:
                if (!TryGetValidatedString(ref reader, out string stringValue, out error))
                    return false;

                node = CanonicalNode.CreateString(stringValue);
                return true;

            case JsonTokenType.Number:
                if (!TryNormalizeNumber(reader.ValueSpan, out string normalizedNumber))
                {
                    error = new CommandError(CommandErrorCode.InvalidPayload, "Command payload contains an invalid JSON number.");
                    return false;
                }

                node = CanonicalNode.CreateNumber(normalizedNumber);
                return true;

            case JsonTokenType.True:
                node = CanonicalNode.TrueNode;
                return true;

            case JsonTokenType.False:
                node = CanonicalNode.FalseNode;
                return true;

            case JsonTokenType.Null:
                node = CanonicalNode.NullNode;
                return true;

            default:
                error = new CommandError(CommandErrorCode.InvalidPayload, $"Unexpected JSON token '{reader.TokenType}'.");
                return false;
        }
    }

    private static bool TryGetValidatedString(ref Utf8JsonReader reader, out string value, out CommandError? error)
    {
        try
        {
            value = reader.GetString()!;
            error = null;
            return true;
        }
        catch (InvalidOperationException ex)
        {
            value = string.Empty;
            error = new CommandError(
                CommandErrorCode.InvalidPayload,
                "Command payload contains invalid UTF-8 or unpaired UTF-16 surrogate text.",
                ex.Message);
            return false;
        }
    }

    private static bool TryNormalizeNumber(ReadOnlySpan<byte> token, out string normalized)
    {
        normalized = string.Empty;
        if (token.IsEmpty)
            return false;

        int pos = 0;
        bool negative = false;
        if (token[pos] == (byte)'-')
        {
            negative = true;
            pos++;
            if (pos >= token.Length)
                return false;
        }

        int intStart = pos;
        while (pos < token.Length && IsAsciiDigit(token[pos]))
            pos++;

        int intLength = pos - intStart;
        if (intLength == 0)
            return false;

        int fracStart = -1;
        int fracLength = 0;
        if (pos < token.Length && token[pos] == (byte)'.')
        {
            pos++;
            fracStart = pos;
            while (pos < token.Length && IsAsciiDigit(token[pos]))
                pos++;
            fracLength = pos - fracStart;
            if (fracLength == 0)
                return false;
        }

        long parsedExponent = 0;
        if (pos < token.Length && (token[pos] == (byte)'e' || token[pos] == (byte)'E'))
        {
            pos++;
            bool expNegative = false;
            if (pos < token.Length && (token[pos] == (byte)'+' || token[pos] == (byte)'-'))
            {
                expNegative = token[pos] == (byte)'-';
                pos++;
            }

            int expStart = pos;
            if (pos >= token.Length || !IsAsciiDigit(token[pos]))
                return false;

            long magnitude = 0;
            while (pos < token.Length && IsAsciiDigit(token[pos]))
            {
                int digit = token[pos] - (byte)'0';
                if (magnitude <= (long.MaxValue - digit) / 10)
                    magnitude = (magnitude * 10) + digit;
                else
                    return false;
                pos++;
            }

            if (pos == expStart)
                return false;

            parsedExponent = expNegative ? -magnitude : magnitude;
        }

        if (pos != token.Length)
            return false;

        var rawDigits = new StringBuilder(intLength + fracLength);
        for (int i = 0; i < intLength; i++)
            rawDigits.Append((char)token[intStart + i]);
        for (int i = 0; i < fracLength; i++)
            rawDigits.Append((char)token[fracStart + i]);

        int firstNonZero = 0;
        while (firstNonZero < rawDigits.Length && rawDigits[firstNonZero] == '0')
            firstNonZero++;

        if (firstNonZero == rawDigits.Length)
        {
            normalized = "0";
            return true;
        }

        int lastNonZero = rawDigits.Length - 1;
        while (lastNonZero > firstNonZero && rawDigits[lastNonZero] == '0')
            lastNonZero--;

        int trimmedTrailingZeros = (rawDigits.Length - 1) - lastNonZero;
        string digits = rawDigits.ToString(firstNonZero, lastNonZero - firstNonZero + 1);

        long scaleExponent;
        try
        {
            scaleExponent = checked(parsedExponent - fracLength + trimmedTrailingZeros);
        }
        catch (OverflowException)
        {
            return false;
        }

        long scientificExponent;
        try
        {
            scientificExponent = checked(scaleExponent + digits.Length - 1);
        }
        catch (OverflowException)
        {
            return false;
        }

        var output = new StringBuilder(digits.Length + 16);
        if (negative)
            output.Append('-');

        if (scientificExponent is >= -6 and < 21)
        {
            if (scaleExponent >= 0)
            {
                output.Append(digits);
                output.Append('0', (int)scaleExponent);
            }
            else if (scientificExponent >= 0)
            {
                int integerDigits = (int)scientificExponent + 1;
                output.Append(digits, 0, integerDigits);
                output.Append('.');
                output.Append(digits, integerDigits, digits.Length - integerDigits);
            }
            else
            {
                output.Append("0.");
                output.Append('0', (int)(-scientificExponent - 1));
                output.Append(digits);
            }
        }
        else
        {
            output.Append(digits[0]);
            if (digits.Length > 1)
            {
                output.Append('.');
                output.Append(digits, 1, digits.Length - 1);
            }

            output.Append('e');
            output.Append(scientificExponent.ToString(CultureInfo.InvariantCulture));
        }

        normalized = output.ToString();
        return true;
    }

    private static bool IsAsciiDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';

    private static void WriteCanonicalNode(Stream output, CanonicalNode node)
    {
        switch (node.Kind)
        {
            case CanonicalNodeKind.Null:
                WriteAscii(output, "null");
                break;

            case CanonicalNodeKind.True:
                WriteAscii(output, "true");
                break;

            case CanonicalNodeKind.False:
                WriteAscii(output, "false");
                break;

            case CanonicalNodeKind.Number:
                WriteAscii(output, node.TextValue!);
                break;

            case CanonicalNodeKind.String:
                WriteCanonicalString(output, node.TextValue!);
                break;

            case CanonicalNodeKind.Array:
                output.WriteByte((byte)'[');
                for (int i = 0; i < node.ArrayItems!.Count; i++)
                {
                    if (i > 0)
                        output.WriteByte((byte)',');
                    WriteCanonicalNode(output, node.ArrayItems[i]);
                }
                output.WriteByte((byte)']');
                break;

            case CanonicalNodeKind.Object:
                output.WriteByte((byte)'{');
                string[] sortedKeys = new string[node.ObjectProperties!.Count];
                node.ObjectProperties.Keys.CopyTo(sortedKeys, 0);
                Array.Sort(sortedKeys, StringComparer.Ordinal);

                for (int i = 0; i < sortedKeys.Length; i++)
                {
                    if (i > 0)
                        output.WriteByte((byte)',');
                    string key = sortedKeys[i];
                    WriteCanonicalString(output, key);
                    output.WriteByte((byte)':');
                    WriteCanonicalNode(output, node.ObjectProperties[key]);
                }
                output.WriteByte((byte)'}');
                break;
        }
    }

    private static void WriteCanonicalString(Stream output, string value)
    {
        Span<char> charBuffer = stackalloc char[2];
        Span<byte> utf8Buffer = stackalloc byte[4];
        output.WriteByte((byte)'"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '"':
                    WriteAscii(output, "\\\"");
                    break;
                case '\\':
                    WriteAscii(output, "\\\\");
                    break;
                case '\b':
                    WriteAscii(output, "\\b");
                    break;
                case '\f':
                    WriteAscii(output, "\\f");
                    break;
                case '\n':
                    WriteAscii(output, "\\n");
                    break;
                case '\r':
                    WriteAscii(output, "\\r");
                    break;
                case '\t':
                    WriteAscii(output, "\\t");
                    break;
                case < (char)0x20:
                    WriteAscii(output, string.Create(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}"));
                    break;
                default:
                    if (c < 0x80)
                    {
                        output.WriteByte((byte)c);
                    }
                    else if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                    {
                        charBuffer[0] = c;
                        charBuffer[1] = value[++i];
                        int written = StrictUtf8.GetBytes(charBuffer, utf8Buffer);
                        output.Write(utf8Buffer[..written]);
                    }
                    else
                    {
                        charBuffer[0] = c;
                        int written = StrictUtf8.GetBytes(charBuffer[..1], utf8Buffer);
                        output.Write(utf8Buffer[..written]);
                    }
                    break;
            }
        }
        output.WriteByte((byte)'"');
    }

    private static void WriteAscii(Stream output, string ascii)
    {
        foreach (char c in ascii)
            output.WriteByte((byte)c);
    }

    private static string ComputeSha256Hex(byte[] data)
    {
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexStringLower(hash);
    }

    private enum CanonicalNodeKind
    {
        Null,
        True,
        False,
        Number,
        String,
        Array,
        Object
    }

    private sealed class CanonicalNode
    {
        public static CanonicalNode NullNode { get; } = new(CanonicalNodeKind.Null, null, null, null);
        public static CanonicalNode TrueNode { get; } = new(CanonicalNodeKind.True, null, null, null);
        public static CanonicalNode FalseNode { get; } = new(CanonicalNodeKind.False, null, null, null);

        public CanonicalNodeKind Kind { get; }
        public string? TextValue { get; }
        public List<CanonicalNode>? ArrayItems { get; }
        public Dictionary<string, CanonicalNode>? ObjectProperties { get; }

        private CanonicalNode(
            CanonicalNodeKind kind,
            string? textValue,
            List<CanonicalNode>? arrayItems,
            Dictionary<string, CanonicalNode>? objectProperties)
        {
            Kind = kind;
            TextValue = textValue;
            ArrayItems = arrayItems;
            ObjectProperties = objectProperties;
        }

        public static CanonicalNode CreateNumber(string normalized) =>
            new(CanonicalNodeKind.Number, normalized, null, null);

        public static CanonicalNode CreateString(string value) =>
            new(CanonicalNodeKind.String, value, null, null);

        public static CanonicalNode CreateArray(List<CanonicalNode> items) =>
            new(CanonicalNodeKind.Array, null, items, null);

        public static CanonicalNode CreateObject(Dictionary<string, CanonicalNode> properties) =>
            new(CanonicalNodeKind.Object, null, null, properties);
    }
}
