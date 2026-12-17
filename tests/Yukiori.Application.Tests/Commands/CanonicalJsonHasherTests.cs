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
}
