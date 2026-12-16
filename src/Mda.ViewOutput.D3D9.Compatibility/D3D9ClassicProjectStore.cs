// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Yukiori.Application;
using Yukiori.Core;

namespace Mda.ViewOutput.D3D9.Compatibility;

/// <summary>A loaded Classic package and the detached traditional metadata validated before host loading.
/// The caller owns <see cref="Package"/> and must dispose it; the metadata does not own package resources.</summary>
public sealed class D3D9ClassicPreparedProject
{
    public PmaLoadedProject Package { get; }
    public D3D9EmmPmaState? Emm { get; }
    public D3D9EffectResourceTree? Tree { get; }
    public D3D9FrozenEffectProjectState? FrozenEffects { get; }
    public D3D9ClassicAccessoryAssetsState? AccessoryAssets { get; }

    internal D3D9ClassicPreparedProject(PmaLoadedProject package, D3D9EmmPmaState? emm,
        D3D9EffectResourceTree? tree, D3D9FrozenEffectProjectState? frozenEffects,
        D3D9ClassicAccessoryAssetsState? accessoryAssets)
    { Package = package; Emm = emm; Tree = tree; FrozenEffects = frozenEffects; AccessoryAssets = accessoryAssets; }
}

/// <summary>Traditional-engine project profile over the neutral PMC container. Enforces a fail-closed
/// Classic/neutral whitelist without changing the live session. Dependency discovery and EMM/FX schema
/// interpretation remain separate traditional-engine responsibilities.</summary>
public static class D3D9ClassicProjectStore
{
    public const string ClassicToonsExtensionName = "org.mda.classic-toons";
    public const string EditorPoseDraftsExtensionName = "org.mda.editor-pose-drafts";
    private const string ClassicToonsResourcePrefix = "render-resources/classic-toons/";
    private const string ProjectConversionResourcePrefix = "render-resources/project-conversion/";
    private const string EmmResourcePrefix = "render-resources/traditional/emm/";
    private const string EffectTreeResourcePrefix = "render-resources/traditional/effect-tree/";
    private const string AccessoryAssetsResourcePrefix = "render-resources/traditional/accessory-assets/";
    private const string PluginResourcesPrefix = "render-resources/plugins/";
    private const string ModernPluginResourcesPrefix = "render-resources/plugins/_modern/";

    // Fail-closed Classic profile boundary: only known Classic, neutral, and non-modern-exclusive
    // plugin namespaces survive .pmc persistence; modern-only and unknown data are stripped/rejected.
    private static readonly string[] AllowedExtensionNames =
    [
        D3D9ClassicAccessoryAssets.ExtensionName,
        D3D9EffectResourceTree.ExtensionName,
        D3D9FrozenEffectProject.ExtensionName,
        D3D9EmmPma.ExtensionName,
        ClassicToonsExtensionName,
        PmaProjectStore.ConversionExtensionName,
        EditorPoseDraftsExtensionName
    ];
    private static readonly string[] AllowedResourcePrefixes =
    [
        AccessoryAssetsResourcePrefix,
        EffectTreeResourcePrefix,
        EmmResourcePrefix,
        ClassicToonsResourcePrefix,
        ProjectConversionResourcePrefix
    ];
    private static readonly PmaContentSelection BaseClassicSelection = PmaContentSelection.CreateWhitelist(
        AllowedExtensionNames,
        AllowedResourcePrefixes,
        excludedResourcePrefixes: [ModernPluginResourcesPrefix],
        additionalAllowedExtensionPredicate: IsAllowedPluginExtension,
        additionalAllowedResourcePredicate: IsAllowedPluginResource,
        retainNativeLighting: false,
        retainModelPurposes: false,
        retainRenderingStyles: false);

    /// <summary>Prepares save options before renderer codecs perform their resource-budget checks. Additional
    /// caller exclusions are retained; the Classic whitelist profile cannot be relaxed. All other caller options
    /// survive. This prepares immutable constraints only; the neutral capture later freezes model and resource contents.</summary>
    public static PmaSaveOptions CreateSaveOptions(PmaSaveOptions? options = null)
    {
        options ??= new();
        ArgumentNullException.ThrowIfNull(options.ValidationOptions);
        var selection = Selection(options.ContentSelection, options.ValidationOptions.ContentSelection);
        if (options.OptionalExtensions is not null &&
            options.OptionalExtensions.TryGetValue(PmaProjectStore.ModernPluginExtensionsName, out var modernPluginExtensions))
        {
            var (extraKeys, extraPrefixes) = ParseModernPluginExtensions(modernPluginExtensions);
            if (extraKeys.Length > 0 || extraPrefixes.Length > 0)
                selection = selection.WithAdditionalExclusions(extraKeys, extraPrefixes);
        }
        return options with
        {
            ContentSelection = selection,
            ValidationOptions = options.ValidationOptions with { ContentSelection = selection }
        };
    }

    public static void Save(string path, SceneProjectSession project, PmaSaveOptions? options = null,
        CancellationToken cancellationToken = default)
        => PmcProjectStore.Save(path, project, CreateSaveOptions(options), cancellationToken);

    /// <summary>Captures a detached Classic projection without seeking animation or stepping physics.
    /// Retained resources and caller overrides pass through the same exclusions before staging.</summary>
    public static PmaSaveSnapshot CaptureSnapshot(SceneProjectSession project, PmaSaveOptions? options = null,
        CancellationToken cancellationToken = default)
        => PmcProjectStore.CaptureSnapshot(project, CreateSaveOptions(options), cancellationToken);

    /// <summary>Rejects excluded Classic-profile content and malformed traditional metadata before caller
    /// preflight, model callbacks or physics construction. Does not execute effects or materialize their files.</summary>
    public static PmaLoadedProject Load(string path, string cacheDirectory,
        Func<string, CancellationToken, SceneAnimationModelAsset> loadModel, IProjectPhysicsBackendProvider physics,
        PmaLoadOptions? options = null, CancellationToken cancellationToken = default)
        => LoadPrepared(path, cacheDirectory, loadModel, physics, options, cancellationToken).Package;

    /// <summary>Freezes EMM and the effect-resource tree once after neutral archive validation and before
    /// caller preflight or any host loading. Frozen effect assignments, when present, are cross-validated
    /// against both. Legacy packages remain readable without inventing assignments from original files.</summary>
    public static D3D9ClassicPreparedProject LoadPrepared(string path, string cacheDirectory,
        Func<string, CancellationToken, SceneAnimationModelAsset> loadModel, IProjectPhysicsBackendProvider physics,
        PmaLoadOptions? options = null, CancellationToken cancellationToken = default)
        => LoadPreparedWithAccessories(path, cacheDirectory, loadModel, physics, null, options, cancellationToken);

    /// <summary>The same validated Classic load, with an explicit decoder for packaged accessory images.
    /// Decoding receives frozen bytes and authored tokens; no original texture path is opened.</summary>
    public static D3D9ClassicPreparedProject LoadPreparedWithAccessories(string path, string cacheDirectory,
        Func<string, CancellationToken, SceneAnimationModelAsset> loadModel, IProjectPhysicsBackendProvider physics,
        Func<ReadOnlyMemory<byte>, string, SceneTexture>? decodeAccessoryTexture,
        PmaLoadOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new();
        var callerPreflight = options.PackagePreflight;
        var callerAccessories = options.AccessoryPreparation;
        D3D9EmmPmaState? emm = null;
        D3D9EffectResourceTree? tree = null;
        D3D9FrozenEffectProjectState? frozenEffects = null;
        D3D9ClassicAccessoryAssetsState? accessories = null;
        var package = PmcProjectStore.Load(path, cacheDirectory, loadModel, physics,
            options with
            {
                ContentSelection = Selection(options.ContentSelection),
                AccessoryPreparation = (resources, token) => accessories is not null
                    ? accessories.ToPersistenceCapture() : callerAccessories?.Invoke(resources, token),
                PackagePreflight = (resources, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    emm = D3D9EmmPma.ReadPackage(resources);
                    token.ThrowIfCancellationRequested();
                    tree = D3D9EffectResourceTree.ReadPackage(resources, cancellationToken: token);
                    token.ThrowIfCancellationRequested();
                    frozenEffects = D3D9FrozenEffectProject.ReadPackage(resources, emm, tree, token);
                    token.ThrowIfCancellationRequested();
                    accessories = D3D9ClassicAccessoryAssets.ReadPackage(resources,
                        decodeAccessoryTexture ?? MissingAccessoryDecoder, cancellationToken: token);
                    if (accessories is not null && callerAccessories is not null)
                        throw new ArgumentException("Classic accessory metadata and a caller accessory preparation cannot both own restored accessories.", nameof(options));
                    token.ThrowIfCancellationRequested();
                    callerPreflight?.Invoke(resources, token);
                }
            }, cancellationToken);
        return new(package, emm, tree, frozenEffects, accessories);
    }

    private static SceneTexture MissingAccessoryDecoder(ReadOnlyMemory<byte> bytes, string token)
        => throw new NotSupportedException("A texture decoder is required to restore the Classic accessory image: " + token);

    private static PmaContentSelection Selection(params PmaContentSelection?[] selections)
    {
        var combined = BaseClassicSelection;
        foreach (var selection in selections)
            if (selection is not null)
                combined = PmaContentSelection.Combine(combined, selection)!;
        return combined;
    }

    private static bool IsAllowedPluginExtension(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 256 || !name.StartsWith("plugin.", StringComparison.Ordinal))
            return false;
        int firstDot = name.IndexOf('.', 7);
        if (firstDot <= 7 || name.EndsWith('.') || name.Contains("..", StringComparison.Ordinal))
            return false;
        return name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    }

    private static bool IsAllowedPluginResource(string path)
    {
        if (!path.StartsWith(PluginResourcesPrefix, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(ModernPluginResourcesPrefix, StringComparison.OrdinalIgnoreCase))
            return false;
        int slash = path.IndexOf('/', PluginResourcesPrefix.Length);
        return slash > PluginResourcesPrefix.Length && slash < path.Length - 1;
    }

    private static (string[] ExtensionKeys, string[] ResourcePrefixes) ParseModernPluginExtensions(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("org.mda.modern-plugin-extensions must be a JSON object.");
        int? version = null;
        var keys = new List<string>();
        var prefixes = new List<string>();
        foreach (var property in element.EnumerateObject())
        {
            switch (property.Name)
            {
                case "version":
                    if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetInt32(out var v) || v != 1)
                        throw new InvalidDataException("Unsupported org.mda.modern-plugin-extensions version; expected 1.");
                    version = v;
                    break;
                case "extensionKeys":
                    if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() > 4096)
                        throw new InvalidDataException("org.mda.modern-plugin-extensions.extensionKeys must be an array of at most 4096 items.");
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                            throw new InvalidDataException("Modern plugin extension key must be a string.");
                        var key = item.GetString()!;
                        if (!IsAllowedPluginExtension(key))
                            throw new InvalidDataException($"Modern plugin extension key '{key}' must use 'plugin.<plugin-id>.<key>' format.");
                        keys.Add(key);
                    }
                    break;
                case "resourcePrefixes":
                    if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() > 4096)
                        throw new InvalidDataException("org.mda.modern-plugin-extensions.resourcePrefixes must be an array of at most 4096 items.");
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                            throw new InvalidDataException("Modern plugin resource prefix must be a string.");
                        var prefix = item.GetString()!;
                        if (!prefix.StartsWith(PluginResourcesPrefix, StringComparison.Ordinal) ||
                            prefix.Length <= PluginResourcesPrefix.Length || !prefix.EndsWith('/'))
                            throw new InvalidDataException($"Modern plugin resource prefix '{prefix}' must stay under 'render-resources/plugins/' and end with '/'.");
                        prefixes.Add(prefix);
                    }
                    break;
                default:
                    throw new InvalidDataException($"Unknown property '{property.Name}' in org.mda.modern-plugin-extensions.");
            }
        }
        if (version != 1)
            throw new InvalidDataException("org.mda.modern-plugin-extensions requires version 1.");
        return (keys.ToArray(), prefixes.ToArray());
    }
}
