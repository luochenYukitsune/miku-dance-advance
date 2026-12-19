// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Text;
using System.Text.Json;
using Xunit;
using Yukiori.Application.Mcp;

namespace Yukiori.Application.Tests.Mcp;

public sealed class McpTransportAndBoundaryTests
{
    [Fact]
    public async Task NdjsonTransportRoundtripsSessionLifecycleSkipsBlankLinesAndClosesOnEof()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new McpJsonRpcDispatcherTests.DispatcherHarness(McpAuthorizationPolicy.AssistedAuthoring);

        string inputText =
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\"}}\r\n" +
            "\n" +
            "   \r\n" +
            "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n" +
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"scene.move_model\",\"arguments\":{\"modelId\":\"miku\",\"x\":5},\"_meta\":{\"commandId\":\"ndjson-1\",\"documentId\":\"doc-1\",\"expectedRevision\":0}}}\n";

        using var input = new MemoryStream(Encoding.UTF8.GetBytes(inputText));
        using var output = new MemoryStream();
        await using (var transport = new McpNdjsonTransport(input, output, harness.Dispatcher, harness.Session, leaveOpen: true))
        {
            await transport.RunAsync(ct);
        }

        Assert.Equal(McpSessionState.Closed, harness.Session.State);

        string rawOutput = Encoding.UTF8.GetString(output.ToArray());
        string[] lines = rawOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // 3 requests -> 3 single-line responses; notifications/initialized emits 0 lines.
        Assert.Equal(3, lines.Length);
        Assert.All(lines, line => Assert.DoesNotContain('\r', line));

        using JsonDocument resp1 = JsonDocument.Parse(lines[0]);
        Assert.Equal(1, resp1.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("2025-03-26", resp1.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());

        using JsonDocument resp2 = JsonDocument.Parse(lines[1]);
        Assert.Equal(2, resp2.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(2, resp2.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength());

        using JsonDocument resp3 = JsonDocument.Parse(lines[2]);
        Assert.Equal(3, resp3.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(1, resp3.RootElement.GetProperty("result").GetProperty("_meta").GetProperty("revision").GetProperty("revision").GetInt64());
    }

    [Fact]
    public async Task NdjsonTransportRecoversFramingAfterOversizedLineAndInvalidUtf8()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new McpJsonRpcDispatcherTests.DispatcherHarness(McpAuthorizationPolicy.ReadOnly);

        using var input = new MemoryStream();
        // Frame 1: exceeds 128-byte line limit
        byte[] oversized = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":{\"pad\":\"" + new string('a', 200) + "\"}}\n");
        input.Write(oversized);
        // Frame 2: invalid UTF-8 byte sequence
        input.Write([0xFF, 0xFE, (byte)'\n']);
        // Frame 3: valid ping request (proves stream framing stayed intact)
        byte[] validPing = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":\"ok-3\",\"method\":\"ping\"}\n");
        input.Write(validPing);
        input.Position = 0;

        using var output = new MemoryStream();
        var options = new McpNdjsonTransportOptions(maxLineBytes: 128, closeSessionOnEof: true);
        await using (var transport = new McpNdjsonTransport(input, output, harness.Dispatcher, harness.Session, options, leaveOpen: true))
        {
            await transport.RunAsync(ct);
        }

        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);

        using JsonDocument err1 = JsonDocument.Parse(lines[0]);
        Assert.Equal((int)McpErrorCode.PayloadTooLarge, err1.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        using JsonDocument err2 = JsonDocument.Parse(lines[1]);
        Assert.Equal((int)McpErrorCode.ParseError, err2.RootElement.GetProperty("error").GetProperty("code").GetInt32());

        using JsonDocument ok3 = JsonDocument.Parse(lines[2]);
        Assert.Equal("ok-3", ok3.RootElement.GetProperty("id").GetString());
        Assert.True(ok3.RootElement.TryGetProperty("result", out _));
    }

    [Fact]
    public async Task NdjsonTransportDisposeIsIdempotentAndCancelsSessionChallenges()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new McpJsonRpcDispatcherTests.DispatcherHarness(McpAuthorizationPolicy.FullControl);
        await harness.HandshakeAsync(ct);

        string? chResp = await harness.Dispatcher.DispatchAsync(
            harness.Session,
            """
            {"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"scene.delete_model","arguments":{"modelId":"miku","force":true}}}
            """,
            ct);
        string challengeId;
        using (JsonDocument chDoc = JsonDocument.Parse(chResp!))
            challengeId = chDoc.RootElement.GetProperty("error").GetProperty("data").GetProperty("challengeId").GetString()!;

        using var input = new MemoryStream();
        using var output = new MemoryStream();
        var transport = new McpNdjsonTransport(input, output, harness.Dispatcher, harness.Session, leaveOpen: true);

        await transport.DisposeAsync();
        await transport.DisposeAsync();
        transport.Dispose();

        Assert.Equal(McpSessionState.Closed, harness.Session.State);
        Assert.True(harness.ConfirmationStore.TryGetChallenge(challengeId, out McpConfirmationChallenge? afterDispose));
        Assert.Equal(McpConfirmationState.Cancelled, afterDispose!.State);
    }

    [Fact]
    public async Task McpErrorNormalizesMultilineDataJsonAndTransportRejectsNewlineFrames()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string indentedData = "{\r\n  \"reason\": \"line1\\nline2\",\r\n  \"nested\": {\n    \"code\": 42\n  }\r\n}";
        var multilineErr = new McpError(McpErrorCode.InvalidParams, "Bad input", indentedData);
        var compactErr = new McpError(McpErrorCode.InvalidParams, "Bad input", "{\"reason\":\"line1\\nline2\",\"nested\":{\"code\":42}}");

        Assert.NotNull(multilineErr.DataJson);
        Assert.DoesNotContain('\r', multilineErr.DataJson!);
        Assert.DoesNotContain('\n', multilineErr.DataJson!);
        Assert.Equal(compactErr, multilineErr);
        Assert.Equal(compactErr.GetHashCode(), multilineErr.GetHashCode());

        // Serialized JSON-RPC error object contains zero raw CR/LF bytes.
        using var errBuf = new MemoryStream();
        using (var writer = new Utf8JsonWriter(errBuf, new JsonWriterOptions { Indented = false }))
            multilineErr.WriteJsonRpcErrorObject(writer);
        string serializedErr = Encoding.UTF8.GetString(errBuf.ToArray());
        Assert.DoesNotContain('\r', serializedErr);
        Assert.DoesNotContain('\n', serializedErr);

        // McpNdjsonTransport.WriteLineAsync enforces single-line NDJSON framing and rejects raw CR/LF.
        using var harness = new McpJsonRpcDispatcherTests.DispatcherHarness(McpAuthorizationPolicy.ReadOnly);
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await using var transport = new McpNdjsonTransport(input, output, harness.Dispatcher, harness.Session, leaveOpen: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.WriteLineAsync("{\"a\":1}\n{\"b\":2}", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => transport.WriteLineAsync("{\"a\":1}\r{\"b\":2}", ct));
        Assert.Equal(0, output.Length);

        // Writing a valid single-line JSON error frame emits exactly one LF-terminated NDJSON line.
        await transport.WriteLineAsync(serializedErr, ct);
        string written = Encoding.UTF8.GetString(output.ToArray());
        Assert.EndsWith("\n", written, StringComparison.Ordinal);
        string[] lines = written.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.DoesNotContain('\r', lines[0]);
    }

    [Fact]
    public async Task NdjsonTransportHandlesIntMaxLineBytesCancellationAndSessionStateMachineBoundaries()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var harness = new McpJsonRpcDispatcherTests.DispatcherHarness(McpAuthorizationPolicy.ReadOnly);

        // MaxLineBytes == int.MaxValue must not overflow MaxLineBytes + 1 into negative.
        byte[] pingBytes = Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}\n");
        using var input = new MemoryStream(pingBytes);
        using var output = new MemoryStream();
        var maxOptions = new McpNdjsonTransportOptions(maxLineBytes: int.MaxValue, closeSessionOnEof: false);
        await using (var transport = new McpNdjsonTransport(input, output, harness.Dispatcher, harness.Session, maxOptions, leaveOpen: true))
        {
            await transport.RunAsync(ct);

            // Already-cancelled token throws OperationCanceledException instead of silently returning.
            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transport.RunAsync(cancelledCts.Token));
        }

        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        using (JsonDocument okDoc = JsonDocument.Parse(lines[0]))
            Assert.True(okDoc.RootElement.TryGetProperty("result", out _));

        // Standalone McpSession state machine: overly long unsupported protocolVersion is truncated, and closed session returns SessionClosed first.
        using var standaloneSession = new McpSession("caller-boundary");
        string veryLongVersion = new('9', 200);
        Assert.False(standaloneSession.TryBeginInitialize(veryLongVersion, clientInfo: null, out McpError? versionErr));
        Assert.Equal(McpErrorCode.UnsupportedProtocolVersion, versionErr!.Code);
        Assert.True(versionErr.Message.Length < 180, $"Expected truncated protocolVersion error message, got length {versionErr.Message.Length}.");
        Assert.Contains("...", versionErr.Message, StringComparison.Ordinal);

        Assert.True(standaloneSession.Close());
        Assert.False(standaloneSession.TryBeginInitialize("invalid-after-close", clientInfo: null, out McpError? closedErr));
        Assert.Equal(McpErrorCode.SessionClosed, closedErr!.Code);
    }

    [Fact]
    public void CommandErrorMappingCoversEveryNonNoneCommandErrorCodeDeterministically()
    {
        foreach (Yukiori.Application.Commands.CommandErrorCode code in Enum.GetValues<Yukiori.Application.Commands.CommandErrorCode>())
        {
            if (code == Yukiori.Application.Commands.CommandErrorCode.None)
                continue;

            var cmdErr = new Yukiori.Application.Commands.CommandError(code, $"Error {code}", "detail");
            McpError mapped = McpError.FromCommandError(cmdErr);
            Assert.NotEqual(McpErrorCode.InternalError, mapped.Code);
            Assert.Contains(code.ToString(), mapped.DataJson, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void McpModuleHasZeroUiPluginsRenderingOrExternalSdkDependencies()
    {
        Assembly appAssembly = typeof(McpJsonRpcDispatcher).Assembly;
        AssemblyName[] referencedAssemblies = appAssembly.GetReferencedAssemblies();

        string[] forbiddenPrefixes =
        [
            "Avalonia",
            "SukiUI",
            "Mda.App",
            "Mda.Plugins",
            "Yukiori.Plugins",
            "Yukiori.Rendering",
            "Mda.Rendering",
            "Yukiori.ViewOutput",
            "Mda.ViewOutput",
            "Vortice",
            "Microsoft.WindowsDesktop",
            "ModelContextProtocol"
        ];

        foreach (AssemblyName refAsm in referencedAssemblies)
        {
            string name = refAsm.Name ?? string.Empty;
            foreach (string forbidden in forbiddenPrefixes)
            {
                Assert.False(
                    name.Equals(forbidden, StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(forbidden + ".", StringComparison.OrdinalIgnoreCase),
                    $"Yukiori.Application must not reference '{name}'.");
            }
        }

        // Verify every public type in Yukiori.Application.Mcp depends solely on BCL or Yukiori.Application types.
        Type[] mcpTypes = appAssembly.GetTypes()
            .Where(t => string.Equals(t.Namespace, "Yukiori.Application.Mcp", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(mcpTypes);
        foreach (Type type in mcpTypes)
        {
            if (type.BaseType is not null)
                AssertAllowedDependencyType(type.BaseType, $"{type.Name} base");

            foreach (Type iface in type.GetInterfaces())
                AssertAllowedDependencyType(iface, $"{type.Name} interface");

            foreach (ConstructorInfo ctor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
            {
                foreach (ParameterInfo param in ctor.GetParameters())
                    AssertAllowedDependencyType(param.ParameterType, $"{type.Name}..ctor({param.Name})");
            }

            foreach (FieldInfo field in type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                AssertAllowedDependencyType(field.FieldType, $"{type.Name}.{field.Name}");

            foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
                AssertAllowedDependencyType(prop.PropertyType, $"{type.Name}.{prop.Name}");

            foreach (MethodInfo method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                AssertAllowedDependencyType(method.ReturnType, $"{type.Name}.{method.Name} return");
                foreach (ParameterInfo param in method.GetParameters())
                    AssertAllowedDependencyType(param.ParameterType, $"{type.Name}.{method.Name}({param.Name})");
            }
        }
    }

    private static void AssertAllowedDependencyType(Type type, string context)
    {
        if (type.IsByRef || type.IsArray || type.IsPointer)
        {
            AssertAllowedDependencyType(type.GetElementType()!, context);
            return;
        }

        if (type.IsGenericType)
        {
            foreach (Type arg in type.GetGenericArguments())
                AssertAllowedDependencyType(arg, context);
            type = type.GetGenericTypeDefinition();
        }

        string asmName = type.Assembly.GetName().Name ?? string.Empty;
        bool allowed =
            asmName.Equals("System.Private.CoreLib", StringComparison.Ordinal) ||
            asmName.Equals("Yukiori.Application", StringComparison.Ordinal) ||
            asmName.StartsWith("System.", StringComparison.Ordinal);

        Assert.True(allowed, $"MCP type member {context} references disallowed assembly '{asmName}' ({type.FullName}).");
    }
}
