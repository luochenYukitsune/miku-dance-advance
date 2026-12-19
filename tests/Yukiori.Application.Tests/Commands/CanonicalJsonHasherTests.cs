// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using Xunit;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Tests.Commands;

public sealed class CanonicalJsonHasherTests
{
    [Fact]
    public void ProtocolVersionParsesV1AndRejectsUnsupportedOrMalformedStrings()
    {
        Assert.True(CommandProtocolVersion.TryParse("1.0", out CommandProtocolVersion v1));
        Assert.Equal(CommandProtocolVersion.V1, v1);
        Assert.True(v1.IsSupported);
        Assert.Equal("1.0", v1.WireFormat);

        Assert.True(CommandProtocolVersion.TryParse("2.0", out CommandProtocolVersion v2));
        Assert.False(v2.IsSupported);
        Assert.False(v1.IsCompatibleWith(v2));

        Assert.False(CommandProtocolVersion.TryParse(null, out _));
        Assert.False(CommandProtocolVersion.TryParse("", out _));
        Assert.False(CommandProtocolVersion.TryParse("0.1", out _));
        Assert.False(CommandProtocolVersion.TryParse("01.0", out _));
        Assert.False(CommandProtocolVersion.TryParse("1.00", out _));
        Assert.False(CommandProtocolVersion.TryParse("1.0.0", out _));
        Assert.False(CommandProtocolVersion.TryParse(" 1.0", out _));
    }

    [Fact]
    public void KeyOrderingWhitespaceAndUnicodeEscapesProduceIdenticalCanonicalHash()
    {
        string jsonA = """
        {
          "z": [true, false, null, { "b": 2, "a": 1 }],
          "a": "\u0068\u0065llo",
          "emoji": "\uD83D\uDE00"
        }
        """;
        string jsonB = "{\"emoji\":\"😀\",\"a\":\"hello\",\"z\":[true,false,null,{\"a\":1,\"b\":2}]}";

        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(jsonA, out CanonicalJsonDigest digestA, out CommandError? errA));
        Assert.Null(errA);
        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(jsonB, out CanonicalJsonDigest digestB, out CommandError? errB));
        Assert.Null(errB);

        Assert.Equal("{\"a\":\"hello\",\"emoji\":\"😀\",\"z\":[true,false,null,{\"a\":1,\"b\":2}]}", digestA.CanonicalJson);
        Assert.Equal(digestA.CanonicalJson, digestB.CanonicalJson);
        Assert.Equal(digestA.Sha256Hex, digestB.Sha256Hex);
        Assert.Equal(64, digestA.Sha256Hex.Length);
    }

    [Theory]
    [InlineData("-0", "0")]
    [InlineData("-0.00", "0")]
    [InlineData("0e99", "0")]
    [InlineData("1.0", "1")]
    [InlineData("1.000", "1")]
    [InlineData("1e0", "1")]
    [InlineData("10e-1", "1")]
    [InlineData("1.50", "1.5")]
    [InlineData("0.15e+1", "1.5")]
    [InlineData("1e2", "100")]
    [InlineData("100.00", "100")]
    [InlineData("1e-3", "0.001")]
    [InlineData("0.0010", "0.001")]
    [InlineData("125000000000000000000000", "1.25e23")]
    [InlineData("1.250e+23", "1.25e23")]
    [InlineData("0.00000005", "5e-8")]
    [InlineData("5.0e-8", "5e-8")]
    public void NumericNormalizationProducesIdenticalCanonicalRepresentation(string rawNumber, string expectedCanonical)
    {
        string payload = $"{{\"v\":{rawNumber}}}";
        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(payload, out CanonicalJsonDigest digest, out CommandError? error));
        Assert.Null(error);
        Assert.Equal($"{{\"v\":{expectedCanonical}}}", digest.CanonicalJson);
    }

    [Theory]
    [InlineData("{\"a\":1,\"a\":2}")]
    [InlineData("{\"a\":1,\"\\u0061\":2}")]
    [InlineData("{\"outer\":{\"x\":1,\"y\":2,\"x\":3}}")]
    [InlineData("[{\"k\":true,\"k\":false}]")]
    public void RejectsDuplicateKeysIncludingEscapedDuplicates(string json)
    {
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(json, out _, out CommandError? error));
        Assert.NotNull(error);
        Assert.Equal(CommandErrorCode.DuplicateJsonKey, error.Code);
    }

    [Fact]
    public void EnforcesDepthLimitBoundary()
    {
        var options = new CanonicalJsonOptions(maxDepth: 3, maxPayloadBytes: 1024);

        string atLimit = "{\"a\":{\"b\":{\"c\":1}}}";
        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(atLimit, out _, out CommandError? okError, options));
        Assert.Null(okError);

        string overLimitObject = "{\"a\":{\"b\":{\"c\":{\"d\":1}}}}";
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(overLimitObject, out _, out CommandError? objError, options));
        Assert.NotNull(objError);
        Assert.Equal(CommandErrorCode.PayloadDepthLimitExceeded, objError.Code);

        string overLimitArray = "[[[[1]]]]";
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(overLimitArray, out _, out CommandError? arrError, options));
        Assert.NotNull(arrError);
        Assert.Equal(CommandErrorCode.PayloadDepthLimitExceeded, arrError.Code);
    }

    [Fact]
    public void EnforcesByteSizeLimitBoundaryIncludingMultiByteUtf8()
    {
        string payload = "{\"name\":\"雪\"}";
        int exactBytes = Encoding.UTF8.GetByteCount(payload);

        var exactOptions = new CanonicalJsonOptions(maxDepth: 8, maxPayloadBytes: exactBytes);
        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(payload, out _, out CommandError? exactError, exactOptions));
        Assert.Null(exactError);

        var tightOptions = new CanonicalJsonOptions(maxDepth: 8, maxPayloadBytes: exactBytes - 1);
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(payload, out _, out CommandError? sizeError, tightOptions));
        Assert.NotNull(sizeError);
        Assert.Equal(CommandErrorCode.PayloadSizeLimitExceeded, sizeError.Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{/*comment*/\"a\":1}")]
    [InlineData("{\"a\":1,}")]
    [InlineData("{\"a\":1}{\"b\":2}")]
    public void RejectsMalformedOrNonStrictJson(string invalidJson)
    {
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(invalidJson, out _, out CommandError? error));
        Assert.NotNull(error);
        Assert.Equal(CommandErrorCode.InvalidPayload, error.Code);
    }

    [Fact]
    public void EnforcesDefaultMaxDepth64BoundaryForObjectsAndArrays()
    {
        string obj64 = BuildNestedObject(CanonicalJsonOptions.DefaultMaxDepth);
        string obj65 = BuildNestedObject(CanonicalJsonOptions.DefaultMaxDepth + 1);
        string arr64 = BuildNestedArray(CanonicalJsonOptions.DefaultMaxDepth);
        string arr65 = BuildNestedArray(CanonicalJsonOptions.DefaultMaxDepth + 1);

        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(obj64, out _, out CommandError? obj64Err));
        Assert.Null(obj64Err);

        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(arr64, out _, out CommandError? arr64Err));
        Assert.Null(arr64Err);

        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(obj65, out _, out CommandError? obj65Err));
        Assert.NotNull(obj65Err);
        Assert.Equal(CommandErrorCode.PayloadDepthLimitExceeded, obj65Err.Code);

        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(arr65, out _, out CommandError? arr65Err));
        Assert.NotNull(arr65Err);
        Assert.Equal(CommandErrorCode.PayloadDepthLimitExceeded, arr65Err.Code);
    }

    [Fact]
    public void EnforcesCustomMaxDepthAbove64AndUpperBoundValidation()
    {
        var options = new CanonicalJsonOptions(maxDepth: 70);

        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(BuildNestedObject(68), out _, out CommandError? obj68Err, options));
        Assert.Null(obj68Err);
        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(BuildNestedArray(68), out _, out CommandError? arr68Err, options));
        Assert.Null(arr68Err);

        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(BuildNestedObject(70), out _, out CommandError? obj70Err, options));
        Assert.Null(obj70Err);
        Assert.True(CanonicalJsonHasher.TryCanonicalizeAndHash(BuildNestedArray(70), out _, out CommandError? arr70Err, options));
        Assert.Null(arr70Err);

        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(BuildNestedObject(71), out _, out CommandError? obj71Err, options));
        Assert.NotNull(obj71Err);
        Assert.Equal(CommandErrorCode.PayloadDepthLimitExceeded, obj71Err.Code);

        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(BuildNestedArray(71), out _, out CommandError? arr71Err, options));
        Assert.NotNull(arr71Err);
        Assert.Equal(CommandErrorCode.PayloadDepthLimitExceeded, arr71Err.Code);

        Assert.Throws<ArgumentOutOfRangeException>(() => new CanonicalJsonOptions(maxDepth: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CanonicalJsonOptions(maxDepth: CanonicalJsonOptions.MaxAllowedDepth + 1));

        var maxAllowedOptions = new CanonicalJsonOptions(maxDepth: CanonicalJsonOptions.MaxAllowedDepth);
        Assert.Equal(CanonicalJsonOptions.MaxAllowedDepth, maxAllowedOptions.MaxDepth);
    }

    [Theory]
    [InlineData("{\"a\":\"\\uD800\"}")]
    [InlineData("{\"a\":\"\\uDC00\"}")]
    [InlineData("{\"\\uD800\":1}")]
    [InlineData("{\"\\uDC00\":1}")]
    [InlineData("{\"a\":\"\\uDC00\\uD800\"}")]
    public void RejectsUnpairedUtf16SurrogateEscapesAsInvalidPayloadWithoutThrowing(string json)
    {
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(json, out _, out CommandError? stringError));
        Assert.NotNull(stringError);
        Assert.Equal(CommandErrorCode.InvalidPayload, stringError.Code);

        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(utf8, out _, out CommandError? bytesError));
        Assert.NotNull(bytesError);
        Assert.Equal(CommandErrorCode.InvalidPayload, bytesError.Code);
    }

    [Fact]
    public void RejectsInvalidUtf8BytesAndRawUnpairedSurrogateStringAsInvalidPayload()
    {
        byte[] invalidValueBytes = [(byte)'{', (byte)'"', (byte)'a', (byte)'"', (byte)':', (byte)'"', 0xFF, (byte)'"', (byte)'}'];
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(invalidValueBytes, out _, out CommandError? valueErr));
        Assert.NotNull(valueErr);
        Assert.Equal(CommandErrorCode.InvalidPayload, valueErr.Code);

        byte[] invalidKeyBytes = [(byte)'{', (byte)'"', 0xFF, (byte)'"', (byte)':', (byte)'1', (byte)'}'];
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(invalidKeyBytes, out _, out CommandError? keyErr));
        Assert.NotNull(keyErr);
        Assert.Equal(CommandErrorCode.InvalidPayload, keyErr.Code);

        string rawSurrogateString = "{\"a\":\"" + '\uD800' + "\"}";
        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(rawSurrogateString, out _, out CommandError? rawErr));
        Assert.NotNull(rawErr);
        Assert.Equal(CommandErrorCode.InvalidPayload, rawErr.Code);
    }

    [Fact]
    public void RejectsDuplicateKeyBeforeRecursingIntoDuplicateValueSubtree()
    {
        var options = new CanonicalJsonOptions(maxDepth: 2);
        string payload = "{\"a\":1,\"a\":{\"b\":{\"c\":2}}}";

        Assert.False(CanonicalJsonHasher.TryCanonicalizeAndHash(payload, out _, out CommandError? error, options));
        Assert.NotNull(error);
        Assert.Equal(CommandErrorCode.DuplicateJsonKey, error.Code);
    }

    private static string BuildNestedObject(int depth)
    {
        var sb = new StringBuilder(depth * 6 + 1);
        for (int i = 0; i < depth; i++)
            sb.Append("{\"a\":");
        sb.Append('1');
        sb.Append('}', depth);
        return sb.ToString();
    }

    private static string BuildNestedArray(int depth)
    {
        var sb = new StringBuilder(depth * 2 + 1);
        sb.Append('[', depth);
        sb.Append('1');
        sb.Append(']', depth);
        return sb.ToString();
    }
}
