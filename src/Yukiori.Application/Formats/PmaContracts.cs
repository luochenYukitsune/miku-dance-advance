// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Text.Json;
using Yukiori.Formats;
using Yukiori.Physics;

namespace Yukiori.Application;

/// <summary>Read-only manifest summary extracted via canonical PMA/PMC archive validation without extracting blobs or building runtime sessions.</summary>
public sealed record PmaPackageMetadataSummary(
    string Format,
    int Version,
    int ProjectSchema,
    Guid ProjectId,
    string Producer,
    int FileCount,
    IReadOnlyList<string> ModelOriginalSourcePaths);

/// <summary>Full represented PMX sections are serialized with PmxWriter, never a render-material-only override.
/// Texture paths in an override are resolved relative to that actor's source model.</summary>
public sealed record PmaSaveOptions
{
    /// <summary>For a pre-v10 import, allow replacing a copy after the host has adopted its
    /// new destination. The original legacy package remains protected. Ignored for current projects.</summary>
    public bool AllowReplacingUpgradeCopy { get; init; }
    /// <summary>Optional package content constraints, applied only to this detached save capture.</summary>
    public PmaContentSelection? ContentSelection { get; init; }
    /// <summary>Snapshots used only by this Save call. Does not edit the live session or affect a subsequent default Save.
    /// Reopening the saved PMA adopts these model snapshots. Apply a SceneProjectSession edit to change live actor metadata.</summary>
    public IReadOnlyDictionary<Guid, PmxModel> ModelOverrides { get; init; } = new Dictionary<Guid, PmxModel>();
    /// <summary>Save-only motion asset overrides used exclusively by autosave recovery snapshots when an actor's full PMX
    /// display name cannot yet fit VMD's 20-byte model header. Never mutates the live session or truncates names.</summary>
    public IReadOnlyDictionary<Guid, SceneMotionAsset>? MotionAssetOverrides { get; init; }
    /// <summary>Save-only extension overrides, defensively cloned and validated. The rendering-styles extension,
    /// when supplied here, affects only the saved package; use the session's typed edit API to change the live selection.</summary>
    public IReadOnlyDictionary<string, JsonElement> OptionalExtensions { get; init; } = new Dictionary<string, JsonElement>();
    /// <summary>Optional retained optional-extension keys to omit from this saved package (unless re-supplied in <see cref="OptionalExtensions"/>).</summary>
    public IReadOnlySet<string>? RemovedOptionalExtensions { get; init; }
    /// <summary>Save-only renderer-neutral files under render-resources/. Contents are snapshotted before staging.
    /// Existing loaded resources are preserved by default; a matching logical path replaces only this save's copy.</summary>
    public IReadOnlyDictionary<string, ReadOnlyMemory<byte>> AdditionalResources { get; init; } = new Dictionary<string, ReadOnlyMemory<byte>>();
    /// <summary>Optional retained render-resources logical paths to omit from this saved package (unless re-supplied in <see cref="AdditionalResources"/>).</summary>
    public IReadOnlySet<string>? RemovedAdditionalResources { get; init; }
    /// <summary>Classic-only opt-in supplied by a trusted accessory adapter after complete asset/dependency
    /// capture. Must cover every live accessory and match the final selected extension and resource bytes.
    /// Null preserves the explicit rejection of independent accessory saves.</summary>
    public PmaAccessoryPersistenceCapture? AccessoryPersistence { get; init; }
    /// <summary>Explicit opt-in for a user-confirmed manual save. A texture inside a model's folder that is missing
    /// or unreadable (see <see cref="MissingModelDependencyException"/>) is saved as an empty slot plus a diagnostic,
    /// as outside-folder references already are, instead of failing the save. False by default: autosave and
    /// recovery must never set it, so they keep the last good package rather than silently dropping a texture.</summary>
    public bool LeaveMissingModelDependenciesEmpty { get; init; }
    public string CacheDirectory { get; init; } = Path.Combine(Path.GetTempPath(), "Mda", "pma");
    /// <summary>Limits for validating this save. Use matching load options for packages above the default budgets.
    /// ZIP64 has no 4 GiB format limit; the defaults deliberately bound input and expanded resource costs.</summary>
    public PmaLoadOptions ValidationOptions { get; init; } = new();

    internal sealed record ResourceExtension(JsonElement Payload, PmaAdditionalResource[] Files);
    internal IReadOnlyDictionary<string, ResourceExtension> ResourceExtensions { get; private init; }
        = ReadOnlyDictionary<string, ResourceExtension>.Empty;

    /// <summary>For trusted codecs that rebuild an extension together with its own resources.
    /// Supply only the identities emitted by that codec, not other files in AdditionalResources.
    /// Equivalent JSON overrides use the captured payload on disk. Changed payloads are opaque
    /// and lose replacement rights. References from other extensions remain independent.</summary>
    public PmaSaveOptions WithResourceExtension(string name, JsonElement payload,
        IEnumerable<(string Path, long Length, string Sha256)> ownedResources)
    {
        ArgumentNullException.ThrowIfNull(ownedResources);
        var extensions = OptionalExtensions.Where(pair => ContentSelection?.ExcludesExtension(pair.Key) != true)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Clone(), StringComparer.Ordinal);
        extensions.Add(name, payload.Clone());
        var files = ownedResources.Select(file =>
        {
            PmaAdditionalResources.ValidatePath(file.Path);
            return new PmaAdditionalResource(file.Path, file.Length, file.Sha256);
        }).ToArray();
        var owners = new Dictionary<string, ResourceExtension>(ResourceExtensions, StringComparer.Ordinal)
        {
            [name] = new(extensions[name], files)
        };
        return this with { OptionalExtensions = extensions.AsReadOnly(), ResourceExtensions = owners.AsReadOnly() };
    }

    // DeepEquals accepts equivalent JSON numbers (e.g. 2 and 2.0), but a codec's
    // integer reader may only accept its original spelling. Bind replacement rights
    // to the actual payload we will publish, once, when freezing the save snapshot.
    internal PmaSaveOptions BindResourceExtensions(Dictionary<string, JsonElement> selected)
    {
        if (ResourceExtensions.Count == 0) return this;
        var bound = new Dictionary<string, ResourceExtension>(StringComparer.Ordinal);
        foreach (var (name, owner) in ResourceExtensions)
        {
            if (!selected.TryGetValue(name, out var value) || !JsonElement.DeepEquals(owner.Payload, value)) continue;
            selected[name] = owner.Payload;
            bound.Add(name, owner);
        }
        return this with { ResourceExtensions = bound.AsReadOnly() };
    }
}

public sealed record PmaLoadOptions
{
    /// <summary>Optional constraints checked after package/reference validation and before any host model
    /// callback or physics construction. Forbidden content fails explicitly instead of being discarded.</summary>
    public PmaContentSelection? ContentSelection { get; init; }
    /// <summary>Optional synchronous consumer validation after package and reference validation, before any
    /// host model callback or session/physics construction. The context is valid only during this callback;
    /// throwing rejects the load. Optional metadata and resources remain opaque to the project reader.</summary>
    public Action<PmaPackageReadContext, CancellationToken>? PackagePreflight { get; init; }
    /// <summary>Classic-only accessory preparation during package preflight, before host model callbacks.
    /// Return a complete frozen set bound to the package's opaque extension/resources, or null when absent.
    /// The context expires after both preflight consumers return; returned assets must own their frozen inputs.</summary>
    public Func<PmaPackageReadContext, CancellationToken, PmaAccessoryPersistenceCapture?>? AccessoryPreparation { get; init; }
    /// <summary>Optional per-instance model-source decoration after package/resource validation and host model loading,
    /// before animation and physics construction. Must retain the host PMX model instance; null preserves the old load path.</summary>
    public Func<PmaModelResourceContext, SceneAnimationModelAsset, SceneAnimationModelAsset>? ModelAssetTransform { get; init; }
    /// <summary>Optional advisory notice, after package/reference validation and before the first host model callback,
    /// of the distinct extracted model paths the host loader will be asked for, in layout order. Lets the host start
    /// bounded background preparation; it is called at most once, its exceptions are ignored and it never replaces
    /// the ordered loader calls, which still define every result and error.</summary>
    public Action<IReadOnlyList<string>, CancellationToken>? ModelPrefetch { get; init; }
    /// <summary>Maximum compressed package size. Independent of the expanded and per-resource budgets.</summary>
    public long MaxPackageBytes { get; init; } = 50L * 1024 * 1024 * 1024;
    /// <summary>Maximum archive expansion and logical extraction size, including repeated logical files.</summary>
    public long MaxExpandedBytes { get; init; } = 50L * 1024 * 1024 * 1024;
    /// <summary>Maximum single packaged resource size. Consumers may impose narrower parsing or in-memory limits.</summary>
    public long MaxEntryBytes { get; init; } = 10L * 1024 * 1024 * 1024;
    public int MaxFiles { get; init; } = 100_000;
    public int MaxManifestBytes { get; init; } = 16 * 1024 * 1024;
    internal void Validate()
    {
        if (MaxPackageBytes < 1 || MaxExpandedBytes < 1 || MaxEntryBytes < 1 || MaxFiles < 1 || MaxManifestBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxExpandedBytes), "All PMA load budgets must be positive.");
    }
}

public sealed record PmaModelVersion(Guid ObjectId, string OriginalSourcePath, string OriginalModelPath, string EditedModelPath);

/// <summary>A validated pre-v10 source. Its original path is never a save destination.</summary>
public sealed record PmaUpgradeSource(string Path, string Sha256);

/// <summary>Owns the fresh session and its extracted immutable resources. Keep alive while the project is open.</summary>
public sealed class PmaLoadedProject : IDisposable, IPmaPackageResources
{
    /// <summary>Validated native package format identifier. This describes storage identity only;
    /// optional extension contents remain opaque to this reader.</summary>
    public string Format { get; }
    /// <summary>Present only for packages requiring a new destination on first manual save.</summary>
    public PmaUpgradeSource? UpgradeSource => retained.UpgradeSource;
    public SceneProjectSession Session { get; }
    public Guid ProjectId { get; }
    public string CacheDirectory { get; }
    public IReadOnlyList<PmaModelVersion> Models { get; }
    public IReadOnlyDictionary<string, JsonElement> OptionalExtensions { get; }
    /// <summary>Canonical logical paths of packaged render-resources files. No renderer interpretation is performed.</summary>
    public IReadOnlyList<string> ResourcePaths { get; }
    /// <summary>Preservation notices for unknown optional schemas/fields. Custom preset references are valid metadata,
    /// and this application reader does not infer renderer installation, capability or a rendering fallback.</summary>
    public IReadOnlyList<string> Diagnostics { get; }
    private bool disposed;
    private readonly PmaResourceReader resources;
    private readonly PmaRetainedState retained;
    internal PmaLoadedProject(SceneProjectSession session, PmaRetainedState retained, string format)
    {
        this.retained = retained;
        Format = format;
        Session = session; ProjectId = retained.ProjectId; CacheDirectory = retained.Directory;
        Models = Array.AsReadOnly(retained.Models); OptionalExtensions = new System.Collections.ObjectModel.ReadOnlyDictionary<string, JsonElement>(retained.Extensions);
        resources = retained.ResourceReader;
        ResourcePaths = resources.ResourcePaths;
        Diagnostics = Array.AsReadOnly(retained.Extensions.Keys.Where(k => k != SceneRenderingStyles.ExtensionName)
            .Select(k => $"{k}: unknown optional extension preserved without interpretation.")
            .Concat(session.RenderingStyleDiagnostics).ToArray());
    }
    /// <summary>Returns a detached copy of a validated packaged resource. Missing resources fail explicitly.
    /// This byte-array convenience API additionally rejects resources above Array.MaxLength.</summary>
    public byte[] ReadResource(string path, long maxBytes = long.MaxValue)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return resources.ReadResource(path, maxBytes);
    }
    public void Dispose()
    {
        if (disposed) return;
        // A rejected reentrant disposal must not close resources or remove the active
        // session's cache. Check the transaction guard before committing owner disposal.
        Session.RequireDisposalAllowed();
        disposed = true;
        var failures = new PhysicsCleanup.Failures();
        failures.Dispose(resources);
        failures.Dispose(Session);
        try { retained.ReleaseOwner(); }
        catch (Exception error) { failures.Record(error); }
        failures.ThrowIfFailed();
    }
}

internal sealed class PmaRetainedState(Guid projectId, string directory, PmaModelVersion[] models,
    Dictionary<string, JsonElement> extensions, PmaResourceReader resourceReader,
    PmaProjectStore.LoadedFiles files, PmaUpgradeSource? upgradeSource)
{
    public Guid ProjectId { get; } = projectId;
    public string Directory { get; } = directory;
    public PmaModelVersion[] Models { get; } = models;
    public Dictionary<string, JsonElement> Extensions { get; } = extensions;
    public PmaResourceReader ResourceReader { get; } = resourceReader;
    public PmaProjectStore.LoadedFiles Files { get; } = files;
    public PmaUpgradeSource? UpgradeSource { get; } = upgradeSource;
    private readonly object gate = new();
    private int references = 1;
    private bool ownerReleased;
    public PmaAdditionalResource[] Resources => ResourceReader.Resources;

    internal IDisposable AcquireLease()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(ownerReleased, this);
            var lease = new ResourceLease(this);
            references = checked(references + 1);
            return lease;
        }
    }

    internal void ReleaseOwner()
    {
        bool cleanup;
        lock (gate)
        {
            if (ownerReleased) return;
            ownerReleased = true;
            cleanup = --references == 0;
        }
        if (cleanup) DeleteDirectory();
    }

    private void ReleaseLease()
    {
        bool cleanup;
        lock (gate) cleanup = --references == 0;
        if (cleanup) DeleteDirectory();
    }

    private void DeleteDirectory()
    {
        if (System.IO.Directory.Exists(Directory)) System.IO.Directory.Delete(Directory, recursive: true);
    }

    private sealed class ResourceLease(PmaRetainedState owner) : IDisposable
    {
        private PmaRetainedState? retained = owner;
        public void Dispose() => Interlocked.Exchange(ref retained, null)?.ReleaseLease();
    }
}

/// <summary>Validated resources and explicit instance identity available to an optional model-source decorator.
/// Resource reads remain valid only for the lifetime of the loaded project, and always return detached bytes.</summary>
public sealed class PmaModelResourceContext
{
    public Guid ObjectId { get; }
    public IReadOnlyList<string> ResourcePaths => resources.ResourcePaths;
    public IReadOnlyDictionary<string, JsonElement> OptionalExtensions { get; }
    private readonly PmaResourceReader resources;
    internal PmaModelResourceContext(Guid objectId, PmaResourceReader resources, IReadOnlyDictionary<string, JsonElement> extensions)
    { ObjectId = objectId; this.resources = resources; OptionalExtensions = extensions; }
    public byte[] ReadResource(string path, long maxBytes = long.MaxValue) => resources.ReadResource(path, maxBytes);
}
