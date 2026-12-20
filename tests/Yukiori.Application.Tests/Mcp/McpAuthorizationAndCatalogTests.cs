// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;
using Yukiori.Application.Commands;
using Yukiori.Application.Mcp;

namespace Yukiori.Application.Tests.Mcp;

public sealed class McpAuthorizationAndCatalogTests
{
    [Theory]
    [InlineData("character")]
    [InlineData("motion")]
    [InlineData("camera")]
    [InlineData("lighting")]
    [InlineData("scene")]
    public void HostDomainPresetsSeparateReadWriteAndExport(string domain)
    {
        var read = CommandScopeSet.Of(domain + ".read");
        var write = CommandScopeSet.Of(domain + ".write");
        Assert.True(McpAuthorizationPolicy.ReadOnly.CoversScopes(read));
        Assert.False(McpAuthorizationPolicy.ReadOnly.CoversScopes(write));
        Assert.True(McpAuthorizationPolicy.AssistedAuthoring.CoversScopes(read));
        Assert.True(McpAuthorizationPolicy.AssistedAuthoring.CoversScopes(write));
        Assert.True(McpScopes.FullControlSet.Covers(write));
        Assert.False(McpAuthorizationPolicy.ReadOnly.CoversScopes(CommandScopeSet.Of("export.run")));
        Assert.False(McpAuthorizationPolicy.AssistedAuthoring.CoversScopes(CommandScopeSet.Of("export.run")));
        Assert.True(McpScopes.FullControlSet.Covers(CommandScopeSet.Of("export.run")));
    }

    private static McpToolDescriptor CreateReadTool(string name = "scene.inspect") =>
        new(
            name,
            McpToolVersion.V1,
            "Inspect active scene snapshot.",
            CommandScopeSet.Of(McpScopes.SceneRead),
            McpToolRiskLevel.ReadOnly,
            inputSchemaJson: "{\"type\":\"object\",\"properties\":{\"includeBones\":{\"type\":\"boolean\"}},\"additionalProperties\":false}");

    private static McpToolDescriptor CreateAuthoringTool(string name = "scene.move_model", bool requiresConfirmation = false) =>
        new(
            name,
            McpToolVersion.V1,
            "Move a model in the active scene.",
            CommandScopeSet.Of(McpScopes.SceneWrite),
            McpToolRiskLevel.Authoring,
            inputSchemaJson: "{\"type\":\"object\",\"required\":[\"modelId\"],\"properties\":{\"modelId\":{\"type\":\"string\",\"minLength\":1},\"x\":{\"type\":\"number\",\"minimum\":-1000,\"maximum\":1000}},\"additionalProperties\":false}",
            requiresConfirmation: requiresConfirmation);

    private static McpToolDescriptor CreateSensitiveAuthoringTool(string name = "timeline.clear_all_keyframes") =>
        new(
            name,
            McpToolVersion.V1,
            "Clear all keyframes on the active timeline track.",
            CommandScopeSet.Of(McpScopes.TimelineWrite),
            McpToolRiskLevel.Sensitive,
            inputSchemaJson: "{\"type\":\"object\",\"required\":[\"trackId\"],\"properties\":{\"trackId\":{\"type\":\"string\"}},\"additionalProperties\":false}");

    private static McpToolDescriptor CreatePrivilegedSensitiveTool(string name = "scene.delete_model") =>
        new(
            name,
            McpToolVersion.V1,
            "Delete a model from the active project.",
            CommandScopeSet.Of(McpScopes.SceneDelete),
            McpToolRiskLevel.Sensitive,
            inputSchemaJson: "{\"type\":\"object\",\"required\":[\"modelId\"],\"properties\":{\"modelId\":{\"type\":\"string\"},\"force\":{\"type\":\"boolean\"}},\"additionalProperties\":false}");

    [Fact]
    public void ReadOnlyPresetAllowsOnlyReadOnlyToolsAndDeniesAuthoringAndSensitive()
    {
        McpAuthorizationPolicy policy = McpAuthorizationPolicy.ReadOnly;
        McpToolDescriptor readTool = CreateReadTool();
        McpToolDescriptor authoringTool = CreateAuthoringTool();
        McpToolDescriptor sensitiveTool = CreatePrivilegedSensitiveTool();
        McpToolDescriptor emptyScopeWriteTool = new(
            "scene.unscoped_write",
            McpToolVersion.V1,
            "Write tool without explicit scope.",
            CommandScopeSet.Empty,
            McpToolRiskLevel.Authoring);

        Assert.Equal(McpAuthorizationPreset.ReadOnly, policy.Preset);
        Assert.Equal(McpAuthorizationDecisionKind.Allowed, policy.Evaluate(readTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.Denied, policy.Evaluate(authoringTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.Denied, policy.Evaluate(sensitiveTool).Kind);
        // Defense-in-depth: MaxRiskLevel=ReadOnly denies authoring tools even when RequiredScopes is empty.
        Assert.Equal(McpAuthorizationDecisionKind.Denied, policy.Evaluate(emptyScopeWriteTool).Kind);
    }

    [Fact]
    public void AssistedAuthoringAllowsReadAndAuthoringRequiresConfirmationForSensitiveAuthoringAndDeniesPrivilegedScopes()
    {
        McpAuthorizationPolicy policy = McpAuthorizationPolicy.AssistedAuthoring;
        McpToolDescriptor readTool = CreateReadTool();
        McpToolDescriptor authoringTool = CreateAuthoringTool();
        McpToolDescriptor flaggedAuthoringTool = CreateAuthoringTool("scene.bulk_rebind", requiresConfirmation: true);
        McpToolDescriptor sensitiveAuthoring = CreateSensitiveAuthoringTool();
        McpToolDescriptor privilegedDelete = CreatePrivilegedSensitiveTool();

        Assert.Equal(McpAuthorizationPreset.AssistedAuthoring, policy.Preset);
        Assert.Equal(McpAuthorizationDecisionKind.Allowed, policy.Evaluate(readTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.Allowed, policy.Evaluate(authoringTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.RequiresConfirmation, policy.Evaluate(flaggedAuthoringTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.RequiresConfirmation, policy.Evaluate(sensitiveAuthoring).Kind);

        McpAuthorizationDecision deleteDecision = policy.Evaluate(privilegedDelete);
        Assert.Equal(McpAuthorizationDecisionKind.Denied, deleteDecision.Kind);
        Assert.NotNull(deleteDecision.MissingScopes);
        Assert.True(deleteDecision.MissingScopes!.Contains(McpScopes.SceneDelete));
    }

    [Fact]
    public void FullControlAllowsCustomAndAuthoringToolsButStillEnforcesConfirmationForAllSensitiveActions()
    {
        McpAuthorizationPolicy policy = McpAuthorizationPolicy.FullControl;
        McpToolDescriptor readTool = CreateReadTool();
        McpToolDescriptor authoringTool = CreateAuthoringTool();
        McpToolDescriptor customScopedAuthoring = new(
            "materials.tune_shader",
            McpToolVersion.V1,
            "Adjust stylized material parameters.",
            CommandScopeSet.Of("materials.custom"),
            McpToolRiskLevel.Authoring);
        McpToolDescriptor sensitiveDelete = CreatePrivilegedSensitiveTool();

        Assert.Equal(McpAuthorizationPreset.FullControl, policy.Preset);
        Assert.Equal(McpAuthorizationDecisionKind.Allowed, policy.Evaluate(readTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.Allowed, policy.Evaluate(authoringTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.Allowed, policy.Evaluate(customScopedAuthoring).Kind);
        // Unbreakable invariant: sensitive tools ALWAYS require host confirmation even in FullControl.
        Assert.Equal(McpAuthorizationDecisionKind.RequiresConfirmation, policy.Evaluate(sensitiveDelete).Kind);
    }

    [Fact]
    public void CustomPolicyEnforcesAllowlistsDenylistsScopesAndConfirmationGatesWithoutBypassingSensitiveInvariant()
    {
        McpAuthorizationPolicy policy = McpAuthorizationPolicy.CreateCustom(
            allowedScopes: CommandScopeSet.Of(McpScopes.SceneRead, McpScopes.SceneWrite, McpScopes.SceneDelete),
            deniedScopes: CommandScopeSet.Of(McpScopes.ExportExecute),
            allowedTools: ["scene.inspect", "scene.move_model", "scene.delete_model", "scene.blocked_by_deny"],
            deniedTools: ["scene.blocked_by_deny"],
            confirmationRequiredTools: ["scene.move_model"],
            requireConfirmationForAuthoring: false);

        McpToolDescriptor readTool = CreateReadTool("scene.inspect");
        McpToolDescriptor moveTool = CreateAuthoringTool("scene.move_model");
        McpToolDescriptor deleteTool = CreatePrivilegedSensitiveTool("scene.delete_model");
        McpToolDescriptor deniedByName = CreateReadTool("scene.blocked_by_deny");
        McpToolDescriptor notInAllowlist = CreateReadTool("scene.other_inspect");

        Assert.Equal(McpAuthorizationPreset.Custom, policy.Preset);
        Assert.Equal(McpAuthorizationDecisionKind.Allowed, policy.Evaluate(readTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.RequiresConfirmation, policy.Evaluate(moveTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.RequiresConfirmation, policy.Evaluate(deleteTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.Denied, policy.Evaluate(deniedByName).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.Denied, policy.Evaluate(notInAllowlist).Kind);

        // Even with allowAllScopes=true, deniedScopes takes precedence and sensitive tools still require confirmation.
        McpAuthorizationPolicy wideCustom = McpAuthorizationPolicy.CreateCustom(
            allowAllScopes: true,
            deniedScopes: CommandScopeSet.Of(McpScopes.ExportExecute),
            requireConfirmationForAuthoring: true);
        McpToolDescriptor exportTool = new(
            "export.video",
            McpToolVersion.V1,
            "Export rendered video.",
            CommandScopeSet.Of(McpScopes.ExportExecute),
            McpToolRiskLevel.Sensitive);

        Assert.Equal(McpAuthorizationDecisionKind.Denied, wideCustom.Evaluate(exportTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.RequiresConfirmation, wideCustom.Evaluate(moveTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.RequiresConfirmation, wideCustom.Evaluate(deleteTool).Kind);
    }

    [Fact]
    public void CustomPolicyWithExplicitEmptyAllowedToolsFailsClosedAndDistinguishesDeniedScopes()
    {
        McpToolDescriptor readTool = CreateReadTool("scene.inspect");
        McpToolDescriptor moveTool = CreateAuthoringTool("scene.move_model");

        // Explicit empty allowlist MUST fail closed and deny every tool even when allowAllScopes=true.
        McpAuthorizationPolicy emptyAllowlistPolicy = McpAuthorizationPolicy.CreateCustom(
            allowAllScopes: true,
            maxRiskLevel: McpToolRiskLevel.Sensitive,
            allowedTools: Array.Empty<string>());

        Assert.True(emptyAllowlistPolicy.HasAllowedToolFilter);
        Assert.Empty(emptyAllowlistPolicy.AllowedTools);
        Assert.Equal(McpAuthorizationDecisionKind.Denied, emptyAllowlistPolicy.Evaluate(readTool).Kind);
        Assert.Equal(McpAuthorizationDecisionKind.Denied, emptyAllowlistPolicy.Evaluate(moveTool).Kind);

        // Null allowlist disables allowlist filtering.
        McpAuthorizationPolicy unrestrictedPolicy = McpAuthorizationPolicy.CreateCustom(
            allowAllScopes: true,
            maxRiskLevel: McpToolRiskLevel.Sensitive,
            allowedTools: null);

        Assert.False(unrestrictedPolicy.HasAllowedToolFilter);
        Assert.Equal(McpAuthorizationDecisionKind.Allowed, unrestrictedPolicy.Evaluate(readTool).Kind);

        // Explicitly denied scopes report DeniedScopes with explicit denial wording rather than "lacks required scope(s)".
        McpAuthorizationPolicy deniedScopePolicy = McpAuthorizationPolicy.CreateCustom(
            allowAllScopes: true,
            deniedScopes: CommandScopeSet.Of(McpScopes.SceneWrite));

        McpAuthorizationDecision deniedDecision = deniedScopePolicy.Evaluate(moveTool);
        Assert.Equal(McpAuthorizationDecisionKind.Denied, deniedDecision.Kind);
        Assert.NotNull(deniedDecision.DeniedScopes);
        Assert.True(deniedDecision.DeniedScopes!.Contains(McpScopes.SceneWrite));
        Assert.Null(deniedDecision.MissingScopes);
        Assert.Contains("explicitly denies", deniedDecision.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToolVersionParsingAndOrderingEnforceStrictSemanticFormat()
    {
        Assert.True(McpToolVersion.TryParse("1.0.0", out McpToolVersion v100));
        Assert.True(McpToolVersion.TryParse("2.10.3", out McpToolVersion v2103));
        Assert.Equal("1.0.0", v100.WireFormat);
        Assert.True(v100.CompareTo(v2103) < 0);

        Assert.False(McpToolVersion.TryParse(null, out _));
        Assert.False(McpToolVersion.TryParse("", out _));
        Assert.False(McpToolVersion.TryParse("0.1.0", out _));
        Assert.False(McpToolVersion.TryParse("1.0", out _));
        Assert.False(McpToolVersion.TryParse("1.01.0", out _));
        Assert.False(McpToolVersion.TryParse("1.0.0.1", out _));
        Assert.False(McpToolVersion.TryParse("v1.0.0", out _));
    }

    [Fact]
    public void ToolDescriptorValidatesInputSchemaAndRejectsMalformedSchemas()
    {
        Assert.Throws<ArgumentException>(() => new McpToolDescriptor(
            "bad.schema",
            McpToolVersion.V1,
            "Duplicate key schema.",
            CommandScopeSet.Of(McpScopes.SceneRead),
            McpToolRiskLevel.ReadOnly,
            inputSchemaJson: "{\"type\":\"object\",\"type\":\"object\"}"));

        Assert.Throws<ArgumentException>(() => new McpToolDescriptor(
            "bad.root",
            McpToolVersion.V1,
            "Non-object schema.",
            CommandScopeSet.Of(McpScopes.SceneRead),
            McpToolRiskLevel.ReadOnly,
            inputSchemaJson: "{\"type\":\"string\"}"));

        McpToolDescriptor tool = new(
            "scene.pose_bone",
            new McpToolVersion(1, 2, 0),
            "Rotate a named bone.",
            CommandScopeSet.Of(McpScopes.SceneWrite),
            McpToolRiskLevel.Authoring,
            inputSchemaJson: "{\"type\":\"object\",\"required\":[\"bone\",\"frame\"],\"properties\":{\"bone\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":32},\"frame\":{\"type\":\"integer\",\"minimum\":0,\"maximum\":10000},\"mode\":{\"type\":\"string\",\"enum\":[\"local\",\"world\"]}},\"additionalProperties\":false}");

        Assert.True(tool.TryValidateArguments("{\"bone\":\"head\",\"frame\":12,\"mode\":\"local\"}", out McpError? okErr));
        Assert.Null(okErr);

        Assert.False(tool.TryValidateArguments("{\"bone\":\"head\"}", out McpError? missingErr));
        Assert.Equal(McpErrorCode.InvalidParams, missingErr!.Code);

        Assert.False(tool.TryValidateArguments("{\"bone\":\"head\",\"frame\":1.5}", out McpError? floatErr));
        Assert.Equal(McpErrorCode.InvalidParams, floatErr!.Code);

        Assert.False(tool.TryValidateArguments("{\"bone\":\"head\",\"frame\":1,\"mode\":\"invalid\"}", out McpError? enumErr));
        Assert.Equal(McpErrorCode.InvalidParams, enumErr!.Code);

        Assert.False(tool.TryValidateArguments("{\"bone\":\"head\",\"frame\":1,\"extra\":true}", out McpError? extraErr));
        Assert.Equal(McpErrorCode.InvalidParams, extraErr!.Code);
    }

    [Fact]
    public void ToolDescriptorEnforcesNumericBoundsBeyondDecimalStringLengthsSemanticEnumsAndRejectsDefaultVersion()
    {
        // Default struct McpToolVersion (0.0.0) must be rejected by McpToolDescriptor.
        Assert.Throws<ArgumentOutOfRangeException>(() => new McpToolDescriptor(
            "bad.default_version",
            default,
            "Invalid default version.",
            CommandScopeSet.Of(McpScopes.SceneRead),
            McpToolRiskLevel.ReadOnly));

        McpToolDescriptor tool = new(
            "scene.bounds_check",
            McpToolVersion.V1,
            "Validate numeric, string length, and semantic enum constraints.",
            CommandScopeSet.Of(McpScopes.SceneWrite),
            McpToolRiskLevel.Authoring,
            inputSchemaJson: "{\"type\":\"object\",\"required\":[\"name\",\"x\"],\"properties\":{\"name\":{\"type\":\"string\",\"minLength\":2,\"maxLength\":5},\"x\":{\"type\":\"number\",\"minimum\":-1000,\"maximum\":1000},\"nonNeg\":{\"type\":\"number\",\"minimum\":0},\"level\":{\"type\":\"number\",\"enum\":[1,2]},\"mode\":{\"type\":\"string\",\"enum\":[\"local\",\"world\"]}},\"additionalProperties\":false}");

        // Exact boundary values succeed.
        Assert.True(tool.TryValidateArguments("{\"name\":\"ab\",\"x\":-1000}", out McpError? okMin));
        Assert.Null(okMin);
        Assert.True(tool.TryValidateArguments("{\"name\":\"abcde\",\"x\":1000}", out McpError? okMax));
        Assert.Null(okMax);

        // String minLength / maxLength violations rejected.
        Assert.False(tool.TryValidateArguments("{\"name\":\"a\",\"x\":0}", out McpError? shortErr));
        Assert.Equal(McpErrorCode.InvalidParams, shortErr!.Code);
        Assert.False(tool.TryValidateArguments("{\"name\":\"abcdef\",\"x\":0}", out McpError? longErr));
        Assert.Equal(McpErrorCode.InvalidParams, longErr!.Code);

        // Standard numeric out-of-range violations rejected.
        Assert.False(tool.TryValidateArguments("{\"name\":\"ok\",\"x\":1000.01}", out McpError? highErr));
        Assert.Equal(McpErrorCode.InvalidParams, highErr!.Code);
        Assert.False(tool.TryValidateArguments("{\"name\":\"ok\",\"x\":-1000.01}", out McpError? lowErr));
        Assert.Equal(McpErrorCode.InvalidParams, lowErr!.Code);

        // Adversarial out-of-decimal-range numbers (1e30, -1e30, 1e308, 1e500, -1e500) MUST NOT bypass minimum/maximum.
        string[] adversarialXValues = ["1e30", "-1e30", "1e308", "-1e308", "1e500", "-1e500"];
        foreach (string rawX in adversarialXValues)
        {
            Assert.False(tool.TryValidateArguments($"{{\"name\":\"ok\",\"x\":{rawX}}}", out McpError? bigErr), $"Expected x={rawX} to fail bounds validation.");
            Assert.Equal(McpErrorCode.InvalidParams, bigErr!.Code);
        }

        // Sub-decimal tiny negative value must not round to 0m and bypass minimum: 0.
        Assert.False(tool.TryValidateArguments("{\"name\":\"ok\",\"x\":0,\"nonNeg\":-1e-30}", out McpError? tinyNegErr));
        Assert.Equal(McpErrorCode.InvalidParams, tinyNegErr!.Code);

        // Semantic enum comparison accepts equivalent numeric/escaped string representations.
        Assert.True(tool.TryValidateArguments("{\"name\":\"ok\",\"x\":0,\"level\":1.0,\"mode\":\"\\u006cocal\"}", out McpError? semanticEnumErr));
        Assert.Null(semanticEnumErr);

        // Malformed JSON passed to TryValidateArguments returns false + InvalidParams instead of throwing JsonException.
        Assert.False(tool.TryValidateArguments("{not valid json", out McpError? malformedErr));
        Assert.Equal(McpErrorCode.InvalidParams, malformedErr!.Code);
    }

    [Fact]
    public void ToolCatalogBatchRegistrationRollsBackOnPartialFailureAndUnregisterIsIdempotent()
    {
        var catalog = new McpToolCatalog();
        McpToolDescriptor existing = CreateReadTool("scene.inspect");
        catalog.Register(existing);
        long versionBefore = catalog.CatalogVersion;

        // Batch fails on second item due to collision with already-registered 'scene.inspect'.
        McpToolDescriptor freshTool = CreateAuthoringTool("scene.move_model");
        bool registered = catalog.TryRegisterBatch([freshTool, CreateReadTool("scene.inspect")], out McpError? batchError);

        Assert.False(registered);
        Assert.NotNull(batchError);
        Assert.Equal(versionBefore, catalog.CatalogVersion);
        Assert.Equal(1, catalog.Count);
        Assert.False(catalog.TryGet("scene.move_model", out _));

        // Valid batch registers atomically and increments CatalogVersion once.
        bool okBatch = catalog.TryRegisterBatch([freshTool, CreatePrivilegedSensitiveTool("scene.delete_model")], out McpError? okError);
        Assert.True(okBatch);
        Assert.Null(okError);
        Assert.Equal(versionBefore + 1, catalog.CatalogVersion);
        Assert.Equal(3, catalog.Count);

        // Policy-filtered listing hides denied tools while retaining confirmation-gated tools.
        IReadOnlyList<McpToolDescriptor> readOnlyVisible = catalog.ListVisible(McpAuthorizationPolicy.ReadOnly);
        Assert.Single(readOnlyVisible);
        Assert.Equal("scene.inspect", readOnlyVisible[0].Name);

        IReadOnlyList<McpToolDescriptor> fullVisible = catalog.ListVisible(McpAuthorizationPolicy.FullControl);
        Assert.Equal(["scene.delete_model", "scene.inspect", "scene.move_model"], fullVisible.Select(t => t.Name).ToArray());

        // Repeated Unregister is idempotent and does not throw or decrement version.
        Assert.True(catalog.Unregister("scene.move_model"));
        long afterRemoveVersion = catalog.CatalogVersion;
        Assert.False(catalog.Unregister("scene.move_model"));
        Assert.Equal(afterRemoveVersion, catalog.CatalogVersion);
    }
}
