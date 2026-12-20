// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Xunit;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Tests.Commands;

/// <summary>
/// Cross-language parity guard verifying that C# <see cref="CanonicalJsonHasher"/> and the
/// Python pure-stdlib SDK share byte-identical canonical JSON output, SHA-256 digests,
/// request hashes, and error classifications against the shared golden vector file.
/// </summary>
public sealed class CanonicalJsonCrossLanguageVectorTests
{
    private static string FindSharedVectorFile([CallerFilePath] string sourceFilePath = "")
    {
        string?[] startDirs =
        [
            string.IsNullOrWhiteSpace(sourceFilePath) ? null : Path.GetDirectoryName(sourceFilePath),
            Environment.CurrentDirectory,
            AppContext.BaseDirectory
        ];

        foreach (string? startDir in startDirs)
        {
            string? dir = startDir;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(
                    dir,
                    "sdk",
                    "python",
                    "yukiori_commands",
                    "tests",
                    "vectors",
                    "canonical_json_vectors.json");
                if (File.Exists(candidate))
                    return candidate;

                dir = Directory.GetParent(dir)?.FullName;
            }
        }

        throw new FileNotFoundException("Could not locate shared canonical_json_vectors.json from repository root.");
    }

    [Fact]
    public void SharedGoldenVectors_CanonicalJsonAndSha256MatchCSharpByteForByte()
    {
        string vectorPath = FindSharedVectorFile();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(vectorPath));
        JsonElement canonicalVectors = doc.RootElement.GetProperty("canonicalVectors");
        Assert.True(canonicalVectors.GetArrayLength() >= 7);

        foreach (JsonElement entry in canonicalVectors.EnumerateArray())
        {
            string name = entry.GetProperty("name").GetString()!;
            string inputJson = entry.GetProperty("inputJson").GetString()!;
            string expectedCanonical = entry.GetProperty("expectedCanonicalJson").GetString()!;
            string expectedSha256 = entry.GetProperty("expectedSha256Hex").GetString()!;

            bool ok = CanonicalJsonHasher.TryCanonicalizeAndHash(inputJson, out CanonicalJsonDigest digest, out CommandError? error);
            Assert.True(ok, $"Vector '{name}' failed in C#: {error}");
            Assert.Equal(expectedCanonical, digest.CanonicalJson);
            Assert.Equal(expectedSha256, digest.Sha256Hex);
        }
    }

    [Fact]
    public void SharedGoldenVectors_CommandRequestHashMatchesCSharpByteForByte()
    {
        string vectorPath = FindSharedVectorFile();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(vectorPath));
        JsonElement requestVectors = doc.RootElement.GetProperty("requestHashVectors");
        Assert.True(requestVectors.GetArrayLength() >= 3);

        foreach (JsonElement entry in requestVectors.EnumerateArray())
        {
            string name = entry.GetProperty("name").GetString()!;
            CommandProtocolVersion version = CommandProtocolVersion.Parse(entry.GetProperty("protocolVersion").GetString()!);
            string commandName = entry.GetProperty("commandName").GetString()!;
            string? documentId = entry.GetProperty("documentId").ValueKind == JsonValueKind.Null
                ? null
                : entry.GetProperty("documentId").GetString();
            long? expectedRevision = entry.GetProperty("expectedRevision").ValueKind == JsonValueKind.Null
                ? null
                : entry.GetProperty("expectedRevision").GetInt64();
            string payloadJson = entry.GetProperty("payloadJson").GetString()!;
            string expectedRequestHash = entry.GetProperty("expectedRequestHash").GetString()!;

            bool ok = CanonicalJsonHasher.TryCanonicalizeAndHash(payloadJson, out CanonicalJsonDigest payloadDigest, out CommandError? error);
            Assert.True(ok, $"Request vector '{name}' payload canonicalization failed: {error}");

            var envelope = new CommandEnvelope(
                version,
                commandId: "vector-cmd",
                commandName,
                callerId: "vector-caller",
                scopes: CommandScopeSet.Empty,
                documentId: documentId,
                expectedRevision: expectedRevision,
                payloadJson: payloadJson);

            string actualHash = CanonicalJsonHasher.ComputeCommandRequestHash(envelope, payloadDigest.CanonicalJson);
            Assert.Equal(expectedRequestHash, actualHash);
        }
    }

    [Fact]
    public void SharedGoldenVectors_InvalidPayloadsReturnMatchingErrorCodes()
    {
        string vectorPath = FindSharedVectorFile();
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(vectorPath));
        JsonElement invalidVectors = doc.RootElement.GetProperty("invalidVectors");
        Assert.True(invalidVectors.GetArrayLength() >= 10);

        foreach (JsonElement entry in invalidVectors.EnumerateArray())
        {
            string name = entry.GetProperty("name").GetString()!;
            string inputJson = entry.GetProperty("inputJson").GetString()!;
            string expectedErrorCode = entry.GetProperty("expectedErrorCode").GetString()!;

            bool ok = CanonicalJsonHasher.TryCanonicalizeAndHash(inputJson, out _, out CommandError? error);
            Assert.False(ok, $"Invalid vector '{name}' unexpectedly succeeded.");
            Assert.NotNull(error);
            Assert.Equal(expectedErrorCode, CommandWireErrorCodes.FromCommandErrorCode(error!.Code));
        }
    }
}
