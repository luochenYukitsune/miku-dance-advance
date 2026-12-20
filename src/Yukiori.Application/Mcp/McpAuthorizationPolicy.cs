// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Mcp;

/// <summary>
/// Built-in authorization tiers supported by Yukiori MCP sessions.
/// </summary>
public enum McpAuthorizationPreset
{
    ReadOnly = 0,
    AssistedAuthoring = 1,
    FullControl = 2,
    Custom = 3
}

/// <summary>
/// Risk classification of a registered MCP tool.
/// Tools classified as <see cref="Sensitive"/> always require explicit host confirmation.
/// </summary>
public enum McpToolRiskLevel
{
    ReadOnly = 0,
    Authoring = 1,
    Sensitive = 2
}

/// <summary>
/// Outcome of evaluating an MCP tool against an <see cref="McpAuthorizationPolicy"/>.
/// </summary>
public enum McpAuthorizationDecisionKind
{
    Allowed = 0,
    RequiresConfirmation = 1,
    Denied = 2
}

/// <summary>
/// Structured result returned by <see cref="McpAuthorizationPolicy.Evaluate"/>.
/// </summary>
public sealed record McpAuthorizationDecision(
    McpAuthorizationDecisionKind Kind,
    string Reason,
    CommandScopeSet? MissingScopes = null,
    CommandScopeSet? DeniedScopes = null);

/// <summary>
/// Well-known authorization scopes shared across MCP policies and 5C command envelopes.
/// </summary>
public static class McpScopes
{
    public const string CharacterRead = CommandScopes.CharacterRead;
    public const string CharacterWrite = CommandScopes.CharacterWrite;
    public const string MotionRead = CommandScopes.MotionRead;
    public const string MotionWrite = CommandScopes.MotionWrite;
    public const string CameraRead = CommandScopes.CameraRead;
    public const string CameraWrite = CommandScopes.CameraWrite;
    public const string LightingRead = CommandScopes.LightingRead;
    public const string LightingWrite = CommandScopes.LightingWrite;
    public const string ExportRun = CommandScopes.ExportRun;
    public const string SceneRead = CommandScopes.SceneRead;
    public const string TimelineRead = "timeline.read";
    public const string AssetsRead = "assets.read";
    public const string DiagnosticsRead = "diagnostics.read";

    public const string SceneWrite = CommandScopes.SceneWrite;
    public const string TimelineWrite = "timeline.write";
    public const string AssetsWrite = "assets.write";

    public const string ProjectManage = "project.manage";
    public const string ExportExecute = "export.execute";
    public const string SceneDelete = "scene.delete";

    public static CommandScopeSet ReadOnlySet { get; } = CommandScopeSet.Of(
        CharacterRead, MotionRead, CameraRead, LightingRead,
        SceneRead, TimelineRead, AssetsRead, DiagnosticsRead);

    public static CommandScopeSet AssistedAuthoringSet { get; } = CommandScopeSet.Of(
        [.. ReadOnlySet.Scopes, CharacterWrite, MotionWrite, CameraWrite, LightingWrite,
            SceneWrite, TimelineWrite, AssetsWrite]);

    public static CommandScopeSet FullControlSet { get; } = CommandScopeSet.Of(
        [.. AssistedAuthoringSet.Scopes, ProjectManage, ExportExecute, SceneDelete, ExportRun]);
}

/// <summary>
/// Immutable tiered authorization policy enforcing ReadOnly, AssistedAuthoring, FullControl, and Custom
/// permission boundaries. Sensitive operations always require explicit host confirmation and cannot bypass
/// confirmation under any preset.
/// </summary>
public sealed class McpAuthorizationPolicy
{
    private static readonly ReadOnlyCollection<string> EmptyToolList = Array.AsReadOnly(Array.Empty<string>());

    private readonly bool _hasAllowedToolFilter;
    private readonly HashSet<string> _allowedTools;
    private readonly HashSet<string> _deniedTools;
    private readonly HashSet<string> _confirmationRequiredTools;

    public static McpAuthorizationPolicy ReadOnly { get; } = new(
        McpAuthorizationPreset.ReadOnly,
        McpScopes.ReadOnlySet,
        CommandScopeSet.Empty,
        allowAllScopes: false,
        maxRiskLevel: McpToolRiskLevel.ReadOnly,
        allowedTools: null,
        deniedTools: null,
        confirmationRequiredTools: null,
        confirmationRequiredScopes: CommandScopeSet.Empty,
        requireConfirmationForAuthoring: false);

    public static McpAuthorizationPolicy AssistedAuthoring { get; } = new(
        McpAuthorizationPreset.AssistedAuthoring,
        McpScopes.AssistedAuthoringSet,
        CommandScopeSet.Empty,
        allowAllScopes: false,
        maxRiskLevel: McpToolRiskLevel.Sensitive,
        allowedTools: null,
        deniedTools: null,
        confirmationRequiredTools: null,
        confirmationRequiredScopes: CommandScopeSet.Empty,
        requireConfirmationForAuthoring: false);

    public static McpAuthorizationPolicy FullControl { get; } = new(
        McpAuthorizationPreset.FullControl,
        McpScopes.FullControlSet,
        CommandScopeSet.Empty,
        allowAllScopes: true,
        maxRiskLevel: McpToolRiskLevel.Sensitive,
        allowedTools: null,
        deniedTools: null,
        confirmationRequiredTools: null,
        confirmationRequiredScopes: CommandScopeSet.Empty,
        requireConfirmationForAuthoring: false);

    public McpAuthorizationPreset Preset { get; }
    public CommandScopeSet AllowedScopes { get; }
    public CommandScopeSet DeniedScopes { get; }
    public bool AllowAllScopes { get; }
    public McpToolRiskLevel MaxRiskLevel { get; }
    public bool HasAllowedToolFilter => _hasAllowedToolFilter;
    public IReadOnlyList<string> AllowedTools { get; }
    public IReadOnlyList<string> DeniedTools { get; }
    public IReadOnlyList<string> ConfirmationRequiredTools { get; }
    public CommandScopeSet ConfirmationRequiredScopes { get; }
    public bool RequireConfirmationForAuthoring { get; }

    private McpAuthorizationPolicy(
        McpAuthorizationPreset preset,
        CommandScopeSet allowedScopes,
        CommandScopeSet deniedScopes,
        bool allowAllScopes,
        McpToolRiskLevel maxRiskLevel,
        IEnumerable<string>? allowedTools,
        IEnumerable<string>? deniedTools,
        IEnumerable<string>? confirmationRequiredTools,
        CommandScopeSet confirmationRequiredScopes,
        bool requireConfirmationForAuthoring)
    {
        Preset = preset;
        AllowedScopes = allowedScopes ?? throw new ArgumentNullException(nameof(allowedScopes));
        DeniedScopes = deniedScopes ?? throw new ArgumentNullException(nameof(deniedScopes));
        AllowAllScopes = allowAllScopes;
        MaxRiskLevel = maxRiskLevel;
        ConfirmationRequiredScopes = confirmationRequiredScopes ?? throw new ArgumentNullException(nameof(confirmationRequiredScopes));
        RequireConfirmationForAuthoring = requireConfirmationForAuthoring;

        _hasAllowedToolFilter = allowedTools is not null;
        _allowedTools = NormalizeToolSet(allowedTools, nameof(allowedTools), out ReadOnlyCollection<string> sortedAllowed);
        _deniedTools = NormalizeToolSet(deniedTools, nameof(deniedTools), out ReadOnlyCollection<string> sortedDenied);
        _confirmationRequiredTools = NormalizeToolSet(confirmationRequiredTools, nameof(confirmationRequiredTools), out ReadOnlyCollection<string> sortedConfirm);

        AllowedTools = sortedAllowed;
        DeniedTools = sortedDenied;
        ConfirmationRequiredTools = sortedConfirm;
    }

    public static McpAuthorizationPolicy FromPreset(McpAuthorizationPreset preset) =>
        preset switch
        {
            McpAuthorizationPreset.ReadOnly => ReadOnly,
            McpAuthorizationPreset.AssistedAuthoring => AssistedAuthoring,
            McpAuthorizationPreset.FullControl => FullControl,
            McpAuthorizationPreset.Custom => throw new ArgumentException(
                "Use CreateCustom to construct a Custom authorization policy.",
                nameof(preset)),
            _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unsupported MCP authorization preset.")
        };

    /// <summary>
    /// Creates a custom authorization policy. Sensitive tools still unconditionally require host confirmation.
    /// Passing <see langword="null"/> for <paramref name="allowedTools"/> disables allowlist filtering; passing
    /// an explicit empty collection fails closed and denies all tools.
    /// </summary>
    public static McpAuthorizationPolicy CreateCustom(
        CommandScopeSet? allowedScopes = null,
        CommandScopeSet? deniedScopes = null,
        bool allowAllScopes = false,
        McpToolRiskLevel maxRiskLevel = McpToolRiskLevel.Sensitive,
        IEnumerable<string>? allowedTools = null,
        IEnumerable<string>? deniedTools = null,
        IEnumerable<string>? confirmationRequiredTools = null,
        CommandScopeSet? confirmationRequiredScopes = null,
        bool requireConfirmationForAuthoring = false)
    {
        if (!Enum.IsDefined(maxRiskLevel))
            throw new ArgumentOutOfRangeException(nameof(maxRiskLevel), maxRiskLevel, "Invalid tool risk level.");

        return new McpAuthorizationPolicy(
            McpAuthorizationPreset.Custom,
            allowedScopes ?? CommandScopeSet.Empty,
            deniedScopes ?? CommandScopeSet.Empty,
            allowAllScopes,
            maxRiskLevel,
            allowedTools,
            deniedTools,
            confirmationRequiredTools,
            confirmationRequiredScopes ?? CommandScopeSet.Empty,
            requireConfirmationForAuthoring);
    }

    /// <summary>
    /// Returns true when this policy permits accessing a command receipt bound to <paramref name="requiredScopes"/>.
    /// </summary>
    public bool CoversScopes(CommandScopeSet requiredScopes)
    {
        ArgumentNullException.ThrowIfNull(requiredScopes);

        foreach (string scope in requiredScopes.Scopes)
        {
            if (DeniedScopes.Contains(scope))
                return false;
        }

        return AllowAllScopes || AllowedScopes.Covers(requiredScopes);
    }

    /// <summary>
    /// Evaluates whether <paramref name="tool"/> is allowed, requires explicit host confirmation, or is denied.
    /// </summary>
    public McpAuthorizationDecision Evaluate(McpToolDescriptor tool)
    {
        ArgumentNullException.ThrowIfNull(tool);

        if (_deniedTools.Contains(tool.Name))
        {
            return new McpAuthorizationDecision(
                McpAuthorizationDecisionKind.Denied,
                $"Tool '{tool.Name}' is explicitly denied by authorization policy '{Preset}'.");
        }

        if (_hasAllowedToolFilter && !_allowedTools.Contains(tool.Name))
        {
            return new McpAuthorizationDecision(
                McpAuthorizationDecisionKind.Denied,
                $"Tool '{tool.Name}' is not present in the custom policy allowlist.");
        }

        if (tool.RiskLevel > MaxRiskLevel)
        {
            return new McpAuthorizationDecision(
                McpAuthorizationDecisionKind.Denied,
                $"Tool '{tool.Name}' risk level '{tool.RiskLevel}' exceeds policy '{Preset}' maximum '{MaxRiskLevel}'.");
        }

        List<string>? denied = null;
        List<string>? missing = null;
        foreach (string scope in tool.RequiredScopes.Scopes)
        {
            if (DeniedScopes.Contains(scope))
            {
                denied ??= [];
                denied.Add(scope);
            }
            else if (!AllowAllScopes && !AllowedScopes.Contains(scope))
            {
                missing ??= [];
                missing.Add(scope);
            }
        }

        if (denied is not null)
        {
            CommandScopeSet deniedSet = CommandScopeSet.From(denied);
            CommandScopeSet? missingSet = missing is not null ? CommandScopeSet.From(missing) : null;
            return new McpAuthorizationDecision(
                McpAuthorizationDecisionKind.Denied,
                $"Policy '{Preset}' explicitly denies required scope(s) '{deniedSet}' for tool '{tool.Name}'.",
                MissingScopes: missingSet,
                DeniedScopes: deniedSet);
        }

        if (missing is not null)
        {
            CommandScopeSet missingSet = CommandScopeSet.From(missing);
            return new McpAuthorizationDecision(
                McpAuthorizationDecisionKind.Denied,
                $"Policy '{Preset}' lacks required scope(s) '{missingSet}' for tool '{tool.Name}'.",
                MissingScopes: missingSet);
        }

        // Security invariant: sensitive actions ALWAYS require explicit host confirmation under every preset.
        if (tool.IsSensitive)
        {
            return new McpAuthorizationDecision(
                McpAuthorizationDecisionKind.RequiresConfirmation,
                $"Sensitive tool '{tool.Name}' requires explicit host confirmation.");
        }

        if (RequireConfirmationForAuthoring && tool.RiskLevel == McpToolRiskLevel.Authoring)
        {
            return new McpAuthorizationDecision(
                McpAuthorizationDecisionKind.RequiresConfirmation,
                $"Authoring tool '{tool.Name}' requires host confirmation under policy '{Preset}'.");
        }

        if (_confirmationRequiredTools.Contains(tool.Name))
        {
            return new McpAuthorizationDecision(
                McpAuthorizationDecisionKind.RequiresConfirmation,
                $"Tool '{tool.Name}' is configured to require host confirmation.");
        }

        foreach (string scope in tool.RequiredScopes.Scopes)
        {
            if (ConfirmationRequiredScopes.Contains(scope))
            {
                return new McpAuthorizationDecision(
                    McpAuthorizationDecisionKind.RequiresConfirmation,
                    $"Tool '{tool.Name}' uses confirmation-gated scope '{scope}'.");
            }
        }

        return new McpAuthorizationDecision(
            McpAuthorizationDecisionKind.Allowed,
            $"Tool '{tool.Name}' is permitted under policy '{Preset}'.");
    }

    private static HashSet<string> NormalizeToolSet(
        IEnumerable<string>? toolNames,
        string paramName,
        out ReadOnlyCollection<string> sortedReadOnly)
    {
        if (toolNames is null)
        {
            sortedReadOnly = EmptyToolList;
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var sorted = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string name in toolNames)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("Tool names in authorization policy must not be null or whitespace.", paramName);

            sorted.Add(name.Trim());
        }

        if (sorted.Count == 0)
        {
            sortedReadOnly = EmptyToolList;
            return new HashSet<string>(StringComparer.Ordinal);
        }

        string[] copy = new string[sorted.Count];
        sorted.CopyTo(copy);
        sortedReadOnly = Array.AsReadOnly(copy);
        return new HashSet<string>(copy, StringComparer.Ordinal);
    }
}
