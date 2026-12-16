// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application;

/// <summary>Immutable, renderer-neutral package content constraints. Save applies these constraints to a detached
/// capture; load rejects content outside them before invoking host model loaders or constructing physics.
/// Unknown optional data is retained unless explicitly excluded.</summary>
public sealed class PmaContentSelection
{
    private const string InvalidExcludedExtensionMessage = "PMA excluded extension names must be namespaced ASCII identifiers.";
    private const string InvalidAllowedExtensionMessage = "PMA allowed extension names must be namespaced ASCII identifiers.";
    private const string InvalidExcludedPrefixMessage = "PMA excluded resource prefixes must be canonical directories ending in '/'.";
    private const string InvalidAllowedPrefixMessage = "PMA allowed resource prefixes must be canonical directories ending in '/'.";

    public IReadOnlyList<string> ExcludedExtensionNames { get; }
    public IReadOnlyList<string> ExcludedResourcePrefixes { get; }
    public IReadOnlyList<string>? AllowedExtensionNames { get; }
    public IReadOnlyList<string>? AllowedResourcePrefixes { get; }
    public Func<string, bool>? AdditionalAllowedExtensionPredicate { get; }
    public Func<string, bool>? AdditionalAllowedResourcePredicate { get; }
    public bool RetainNativeLighting { get; }
    public bool RetainModelPurposes { get; }
    public bool RetainRenderingStyles { get; }

    /// <param name="excludedExtensionNames">Exact, case-sensitive namespaced extension identities.</param>
    /// <param name="excludedResourcePrefixes">Canonical directory prefixes under render-resources/, including
    /// the trailing slash. Matching is case-insensitive, consistently with logical resource identities.</param>
    public PmaContentSelection(IEnumerable<string>? excludedExtensionNames = null, IEnumerable<string>? excludedResourcePrefixes = null,
        bool retainNativeLighting = true, bool retainModelPurposes = true, bool retainRenderingStyles = true)
        : this(
            ValidateAndDistinctExtensionNames(excludedExtensionNames, InvalidExcludedExtensionMessage),
            ValidateAndDistinctResourcePrefixes(excludedResourcePrefixes, InvalidExcludedPrefixMessage),
            allowedExtensionNames: null,
            allowedResourcePrefixes: null,
            additionalAllowedExtensionPredicate: null,
            additionalAllowedResourcePredicate: null,
            retainNativeLighting,
            retainModelPurposes,
            retainRenderingStyles)
    {
    }

    private PmaContentSelection(
        string[] excludedExtensionNames,
        string[] excludedResourcePrefixes,
        string[]? allowedExtensionNames,
        string[]? allowedResourcePrefixes,
        Func<string, bool>? additionalAllowedExtensionPredicate,
        Func<string, bool>? additionalAllowedResourcePredicate,
        bool retainNativeLighting,
        bool retainModelPurposes,
        bool retainRenderingStyles)
    {
        ExcludedExtensionNames = Array.AsReadOnly(excludedExtensionNames);
        ExcludedResourcePrefixes = Array.AsReadOnly(excludedResourcePrefixes);
        AllowedExtensionNames = allowedExtensionNames is null ? null : Array.AsReadOnly(allowedExtensionNames);
        AllowedResourcePrefixes = allowedResourcePrefixes is null ? null : Array.AsReadOnly(allowedResourcePrefixes);
        AdditionalAllowedExtensionPredicate = additionalAllowedExtensionPredicate;
        AdditionalAllowedResourcePredicate = additionalAllowedResourcePredicate;
        RetainNativeLighting = retainNativeLighting;
        RetainModelPurposes = retainModelPurposes;
        RetainRenderingStyles = retainRenderingStyles;
    }

    /// <summary>Creates a fail-closed whitelist constraint. Only explicitly allowed extensions/prefixes
    /// (or items matched by the optional predicates) are retained unless additionally excluded.</summary>
    public static PmaContentSelection CreateWhitelist(
        IEnumerable<string> allowedExtensionNames,
        IEnumerable<string> allowedResourcePrefixes,
        IEnumerable<string>? excludedExtensionNames = null,
        IEnumerable<string>? excludedResourcePrefixes = null,
        Func<string, bool>? additionalAllowedExtensionPredicate = null,
        Func<string, bool>? additionalAllowedResourcePredicate = null,
        bool retainNativeLighting = false,
        bool retainModelPurposes = false,
        bool retainRenderingStyles = false)
    {
        ArgumentNullException.ThrowIfNull(allowedExtensionNames);
        ArgumentNullException.ThrowIfNull(allowedResourcePrefixes);
        return new(
            ValidateAndDistinctExtensionNames(excludedExtensionNames, InvalidExcludedExtensionMessage),
            ValidateAndDistinctResourcePrefixes(excludedResourcePrefixes, InvalidExcludedPrefixMessage),
            ValidateAndDistinctExtensionNames(allowedExtensionNames, InvalidAllowedExtensionMessage),
            ValidateAndDistinctResourcePrefixes(allowedResourcePrefixes, InvalidAllowedPrefixMessage),
            additionalAllowedExtensionPredicate,
            additionalAllowedResourcePredicate,
            retainNativeLighting,
            retainModelPurposes,
            retainRenderingStyles);
    }

    public PmaContentSelection WithAdditionalExclusions(
        IEnumerable<string>? excludedExtensionNames = null,
        IEnumerable<string>? excludedResourcePrefixes = null)
    {
        var extraNames = ValidateAndDistinctExtensionNames(excludedExtensionNames, InvalidExcludedExtensionMessage);
        var extraPrefixes = ValidateAndDistinctResourcePrefixes(excludedResourcePrefixes, InvalidExcludedPrefixMessage);
        return new(
            ExcludedExtensionNames.Concat(extraNames).Distinct(StringComparer.Ordinal).ToArray(),
            ExcludedResourcePrefixes.Concat(extraPrefixes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            AllowedExtensionNames?.ToArray(),
            AllowedResourcePrefixes?.ToArray(),
            AdditionalAllowedExtensionPredicate,
            AdditionalAllowedResourcePredicate,
            RetainNativeLighting,
            RetainModelPurposes,
            RetainRenderingStyles);
    }

    public static PmaContentSelection? Combine(PmaContentSelection? first, PmaContentSelection? second)
    {
        if (first is null) return second;
        if (second is null) return first;
        if (ReferenceEquals(first, second)) return first.Copy();

        var excludedExtensions = first.ExcludedExtensionNames.Concat(second.ExcludedExtensionNames)
            .Distinct(StringComparer.Ordinal).ToArray();
        var excludedPrefixes = first.ExcludedResourcePrefixes.Concat(second.ExcludedResourcePrefixes)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        string[]? allowedExtensions;
        Func<string, bool>? allowedExtensionPredicate;
        if (first.AllowedExtensionNames is null && second.AllowedExtensionNames is null)
        {
            allowedExtensions = null;
            allowedExtensionPredicate = CombinePredicates(first.AdditionalAllowedExtensionPredicate, second.AdditionalAllowedExtensionPredicate);
        }
        else if (first.AllowedExtensionNames is null)
        {
            allowedExtensions = second.AllowedExtensionNames!.ToArray();
            allowedExtensionPredicate = second.AdditionalAllowedExtensionPredicate;
        }
        else if (second.AllowedExtensionNames is null)
        {
            allowedExtensions = first.AllowedExtensionNames.ToArray();
            allowedExtensionPredicate = first.AdditionalAllowedExtensionPredicate;
        }
        else
        {
            allowedExtensions = first.AllowedExtensionNames.Where(second.IsExtensionWhitelisted)
                .Concat(second.AllowedExtensionNames.Where(first.IsExtensionWhitelisted))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            allowedExtensionPredicate = first.AdditionalAllowedExtensionPredicate is not null
                || second.AdditionalAllowedExtensionPredicate is not null
                ? name => first.IsExtensionWhitelisted(name) && second.IsExtensionWhitelisted(name)
                : null;
        }

        string[]? allowedPrefixes;
        Func<string, bool>? allowedResourcePredicate;
        if (first.AllowedResourcePrefixes is null && second.AllowedResourcePrefixes is null)
        {
            allowedPrefixes = null;
            allowedResourcePredicate = CombinePredicates(first.AdditionalAllowedResourcePredicate, second.AdditionalAllowedResourcePredicate);
        }
        else if (first.AllowedResourcePrefixes is null)
        {
            allowedPrefixes = second.AllowedResourcePrefixes!.ToArray();
            allowedResourcePredicate = second.AdditionalAllowedResourcePredicate;
        }
        else if (second.AllowedResourcePrefixes is null)
        {
            allowedPrefixes = first.AllowedResourcePrefixes.ToArray();
            allowedResourcePredicate = first.AdditionalAllowedResourcePredicate;
        }
        else
        {
            allowedPrefixes = first.AllowedResourcePrefixes
                .Where(p1 => second.AllowedResourcePrefixes.Any(p2 => p1.StartsWith(p2, StringComparison.OrdinalIgnoreCase)))
                .Concat(second.AllowedResourcePrefixes
                    .Where(p2 => first.AllowedResourcePrefixes.Any(p1 => p2.StartsWith(p1, StringComparison.OrdinalIgnoreCase))))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            allowedResourcePredicate = first.AdditionalAllowedResourcePredicate is not null
                || second.AdditionalAllowedResourcePredicate is not null
                ? path => first.IsResourceWhitelisted(path) && second.IsResourceWhitelisted(path)
                : null;
        }

        return new(
            excludedExtensions,
            excludedPrefixes,
            allowedExtensions,
            allowedPrefixes,
            allowedExtensionPredicate,
            allowedResourcePredicate,
            first.RetainNativeLighting && second.RetainNativeLighting,
            first.RetainModelPurposes && second.RetainModelPurposes,
            first.RetainRenderingStyles && second.RetainRenderingStyles);

        static Func<string, bool>? CombinePredicates(Func<string, bool>? a, Func<string, bool>? b)
            => a is null ? b : b is null ? a : value => a(value) && b(value);
    }

    internal PmaContentSelection Copy() => new(
        ExcludedExtensionNames.ToArray(),
        ExcludedResourcePrefixes.ToArray(),
        AllowedExtensionNames?.ToArray(),
        AllowedResourcePrefixes?.ToArray(),
        AdditionalAllowedExtensionPredicate,
        AdditionalAllowedResourcePredicate,
        RetainNativeLighting,
        RetainModelPurposes,
        RetainRenderingStyles);

    /// <summary>Tests a validated optional-extension identity so a consuming codec can avoid copying excluded data.</summary>
    public bool ExcludesExtension(string name)
    {
        if ((!RetainRenderingStyles && name == SceneRenderingStyles.ExtensionName)
            || ExcludedExtensionNames.Contains(name, StringComparer.Ordinal))
            return true;
        return AllowedExtensionNames is not null && !IsExtensionWhitelisted(name);
    }

    /// <summary>Tests a logical resource identity under render-resources/ so consuming codecs can apply the same selection before byte copies.</summary>
    public bool ExcludesResource(string path)
    {
        if (!path.StartsWith(PmaAdditionalResources.Prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (ExcludedResourcePrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return true;
        return AllowedResourcePrefixes is not null && !IsResourceWhitelisted(path);
    }

    private bool IsExtensionWhitelisted(string name)
        => AllowedExtensionNames!.Contains(name, StringComparer.Ordinal)
            || (AdditionalAllowedExtensionPredicate?.Invoke(name) == true);

    private bool IsResourceWhitelisted(string path)
        => AllowedResourcePrefixes!.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            || (AdditionalAllowedResourcePredicate?.Invoke(path) == true);

    private static string[] ValidateAndDistinctExtensionNames(IEnumerable<string>? extensionNames, string errorMessage)
    {
        var names = (extensionNames ?? []).Distinct(StringComparer.Ordinal).ToArray();
        foreach (string name in names)
            if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || !name.Contains('.')
                || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
                throw new InvalidDataException(errorMessage);
        return names;
    }

    private static string[] ValidateAndDistinctResourcePrefixes(IEnumerable<string>? resourcePrefixes, string errorMessage)
    {
        var prefixes = (resourcePrefixes ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        foreach (string prefix in prefixes)
        {
            if (string.IsNullOrEmpty(prefix) || !prefix.EndsWith('/'))
                throw new InvalidDataException(errorMessage);
            PmaAdditionalResources.ValidatePath(prefix + "_");
        }
        return prefixes;
    }

    internal PmaProjectInputs Project(PmaProjectInputs source)
    {
        if (RetainNativeLighting && RetainModelPurposes && RetainRenderingStyles) return source;
        var composition = RetainModelPurposes ? source.Composition : SceneCompositionEditor.FromObjects(
            source.Composition.Objects.Select(item => item with { Role = ModelRole.Unspecified }), source.Composition.SelectedId);
        var lighting = new SceneLightingEditor();
        if (RetainNativeLighting)
        {
            lighting.ReplaceSnapshot(source.Lighting.Snapshot, source.Lighting.SelectedId);
        }
        if (RetainModelPurposes)
            foreach (var pair in source.Lighting.ModelRoles)
                lighting.SetModelRole(pair.Key, pair.Value.Role, pair.Value.EnvironmentIndoor, pair.Value.PhysicalStage);
        return source with
        {
            Composition = composition,
            Lighting = lighting,
            Animation = source.Animation with { Objects = Array.AsReadOnly(composition.Objects.ToArray()), Lighting = lighting.Snapshot },
            RenderingStyles = RetainRenderingStyles ? source.RenderingStyles : PmaRenderingStyleState.Default,
        };
    }
}
