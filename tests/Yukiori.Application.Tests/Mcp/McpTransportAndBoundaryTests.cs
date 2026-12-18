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
        string challengeId = JsonDocument.Parse(chResp!).RootElement.GetProperty("error").GetProperty("data").GetProperty("challengeId").GetString()!;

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
