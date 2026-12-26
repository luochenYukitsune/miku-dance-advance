// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Yukiori.Formats;
using Yukiori.Core;

namespace Yukiori.Application;

/// <summary>Single-file native project. ZipArchive supplies ZIP64; immutable logical files share SHA256 blobs.
/// A load validates every entry and digest before invoking a host model loader or creating a solver.</summary>
public static partial class PmaProjectStore
{
    /// <summary>Checks the union of supplied save-only logical resource lengths and retained package
    /// resources before a consuming module allocates image copies. Does not read bytes or edit the project.</summary>
    public static void ValidateAdditionalResourceBudget(SceneProjectSession project,
        IReadOnlyDictionary<string, long> resourceLengths, PmaLoadOptions? limits = null)
    {
        ArgumentNullException.ThrowIfNull(project); ArgumentNullException.ThrowIfNull(resourceLengths);
        _ = project.Objects.Count; // Validate owner lifetime without sampling animation or physics.
        limits ??= new();
        PmaAdditionalResources.ValidateBudget(resourceLengths, project.PmaRetention, limits, limits.ContentSelection);
    }

    public const string Format = "mmd-modern-pma";
    public const int Version = 1;
    private const int MaxLogicalPathLength = 512;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    };

    public static void Save(string path, SceneProjectSession project, PmaSaveOptions? options = null, CancellationToken cancellationToken = default)
    {
        var snapshot = CaptureSnapshot(project, options, cancellationToken);
        snapshot.SaveAndDispose(path, cancellationToken);
    }

    /// <summary>Captures authored project state on its owner without seeking or advancing physics.
    /// The detached capture can be saved after editing or disposing the source project. Dispose it to
    /// release any extracted-package resources. External model/texture files remain ordinary save inputs.</summary>
    public static PmaSaveSnapshot CaptureSnapshot(SceneProjectSession project, PmaSaveOptions? options = null,
        CancellationToken cancellationToken = default)
        => CaptureSnapshot(project, options, cancellationToken, PmaPackageKind.Modern);

    internal static PmaSaveSnapshot CaptureSnapshot(SceneProjectSession project, PmaSaveOptions? options,
        CancellationToken cancellationToken, PmaPackageKind kind)
    {
        ArgumentNullException.ThrowIfNull(project); options ??= new();
        ArgumentNullException.ThrowIfNull(options.ModelOverrides); ArgumentNullException.ThrowIfNull(options.OptionalExtensions);
        ArgumentNullException.ThrowIfNull(options.ValidationOptions); options.ValidationOptions.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (kind != PmaPackageKind.Classic && options.AccessoryPersistence is not null)
            throw new NotSupportedException("Independent accessory persistence is supported only through an explicit Classic package adapter.");
        var captured = project.CapturePmaSaveInputs(options.AccessoryPersistence);
        IDisposable? lease = captured.Retained?.AcquireLease();
        try
        {
            var selection = options.ContentSelection?.Copy();
            if (kind == PmaPackageKind.Classic && captured.Retained?.Extensions.ContainsKey(ModernPluginExtensionsName) == true)
            {
                if (captured.Retained.UpgradeSource is { } legacy &&
                    Path.GetExtension(legacy.Path).Equals(".pmc", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"A legacy PMC cannot preserve the Modern extension index: {ModernPluginExtensionsName}");
                var (extraKeys, extraPrefixes) = ParseModernPluginExtensions(captured.Retained.Extensions);
                string[] excludedKeys = extraKeys.Length == 0
                    ? [ModernPluginExtensionsName]
                    : [.. extraKeys, ModernPluginExtensionsName];
                string[] excludedPrefixes = extraPrefixes.Length == 0
                    ? [ModernPluginResourcesPrefix]
                    : [.. extraPrefixes, ModernPluginResourcesPrefix];
                selection = selection?.WithAdditionalExclusions(excludedKeys, excludedPrefixes)
                    ?? new PmaContentSelection(excludedKeys, excludedPrefixes);
            }
            if (selection is not null) captured = selection.Project(captured);
            var modelOverrides = options.ModelOverrides.ToDictionary(p => p.Key,
                p => p.Value ?? throw new ArgumentException("PMX override cannot be null."));
            var objectIds = captured.Composition.Objects.Select(o => o.Id).ToHashSet();
            if (modelOverrides.Keys.Any(id => !objectIds.Contains(id))) throw new ArgumentException("PMX override refers to an unknown actor.");
            if (options.MotionAssetOverrides is { Count: > 0 } motionOverrides)
            {
                if (motionOverrides.Keys.Any(id => !objectIds.Contains(id)))
                    throw new ArgumentException("Motion override refers to an unknown actor.");
                var replacedMotions = new SceneActorMotion[captured.Animation.Motions.Count];
                for (int i = 0; i < captured.Animation.Motions.Count; i++)
                {
                    var actor = captured.Animation.Motions[i];
                    if (motionOverrides.TryGetValue(actor.ObjectId, out var overrideAsset))
                    {
                        if (overrideAsset is null) throw new ArgumentException("Motion override cannot be null.");
                        if (actor.Asset is not null)
                            throw new InvalidOperationException("Motion overrides are permitted only for actors without a captured motion asset.");
                        replacedMotions[i] = actor with { Motion = overrideAsset.Motion, Asset = overrideAsset, BindingMetadata = null };
                    }
                    else
                    {
                        replacedMotions[i] = actor;
                    }
                }
                captured = captured with { Animation = captured.Animation with { Motions = replacedMotions } };
            }
            HashSet<string>? removedResources = null;
            if (options.RemovedAdditionalResources is { Count: > 0 })
            {
                removedResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string resourcePath in options.RemovedAdditionalResources)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    PmaAdditionalResources.ValidatePath(resourcePath);
                    removedResources.Add(resourcePath);
                }
            }
            HashSet<string>? removedExtensions = null;
            if (options.RemovedOptionalExtensions is { Count: > 0 })
            {
                removedExtensions = new HashSet<string>(StringComparer.Ordinal);
                foreach (string extKey in options.RemovedOptionalExtensions)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ValidateExtensionName(extKey);
                    removedExtensions.Add(extKey);
                }
            }
            var suppliedExtensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var frozenOptions = options with
            {
                ModelOverrides = modelOverrides,
                MotionAssetOverrides = null,
                ContentSelection = selection,
                ValidationOptions = options.ValidationOptions with { ContentSelection = options.ValidationOptions.ContentSelection?.Copy() },
                OptionalExtensions = suppliedExtensions,
                RemovedOptionalExtensions = removedExtensions,
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>(),
                RemovedAdditionalResources = removedResources,
            };
            var additionalResources = PmaAdditionalResources.Snapshot(
                options with { ContentSelection = selection, RemovedAdditionalResources = removedResources },
                captured.Retained, cancellationToken);
            var extensions = captured.Retained?.Extensions
                .Where(p => selection?.ExcludesExtension(p.Key) != true && removedExtensions?.Contains(p.Key) != true)
                .ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal) ?? [];
            extensions.Remove(SceneRenderingStyles.ExtensionName);
            if (selection?.ExcludesExtension(SceneRenderingStyles.ExtensionName) != true && captured.RenderingStyles.Serialize() is { } styles)
                extensions[SceneRenderingStyles.ExtensionName] = styles;
            foreach (var pair in options.OptionalExtensions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateExtensionName(pair.Key);
                if (selection?.ExcludesExtension(pair.Key) != true)
                {
                    suppliedExtensions[pair.Key] = pair.Value.Clone();
                    extensions[pair.Key] = suppliedExtensions[pair.Key];
                }
            }
            frozenOptions = frozenOptions.BindResourceExtensions(extensions);
            if (extensions.TryGetValue(SceneRenderingStyles.ExtensionName, out var selectedStyles))
                _ = PmaRenderingStyleState.Parse(selectedStyles, objectIds);
            options.AccessoryPersistence?.ValidateSelected(extensions, additionalResources, captured.Retained, selection, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Guid projectId = captured.ProjectIdentity ?? captured.Retained?.ProjectId ?? Guid.NewGuid();
            var snapshot = new PmaSaveSnapshot(new(captured, frozenOptions, additionalResources, extensions, projectId, lease, kind, project.PmaTargets));
            // Establish the session identity on its owner. Background saves never touch the live session,
            // and successive recovery captures of an unnamed project still share one stable identity.
            project.PmaProjectIdentity = projectId;
            return snapshot;
        }
        catch (Exception exception)
        {
            PmaSaveCleanup.Complete(exception, null, () => lease?.Dispose());
            throw;
        }
    }

    internal static string SaveDestination(string path, PmaSaveData captured)
    {
        string destination = PackagePath(path, captured.Kind);
        if (captured.Project.Retained?.UpgradeSource is { } source &&
            StringComparer.OrdinalIgnoreCase.Equals(destination, source.Path))
            throw new IOException("Choose a new file to preserve the original legacy project.");
        return destination;
    }

    internal static SaveTargetToken SaveSnapshot(string destination, PmaSaveData captured,
        CancellationToken cancellationToken, bool newCopy)
    {
        var project = captured.Project;
        var options = captured.Options;
        string parent = Path.GetDirectoryName(destination)!;
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException(parent);
        cancellationToken.ThrowIfCancellationRequested();
        var target = newCopy ? new SaveConcurrencyGuard() : captured.Targets.ForDestination(destination, cancellationToken);
        SaveTargetToken expected = newCopy || (project.Retained?.UpgradeSource is not null && !options.AllowReplacingUpgradeCopy)
            ? SaveTargetToken.ForNewFile(destination)
            : target.CurrentToken!;
        string stage = FreshDirectory(options.CacheDirectory);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Exception? failure = null;
        bool committed = false;
        try
        {
            var (schema, models) = SceneProjectSession.StagePma(stage, project, options, cancellationToken);
            var (files, sources) = CollectFiles(stage, models, captured, cancellationToken);
            var manifest = new Manifest
            {
                Format = PackageFormat(captured.Kind), Version = Version, MinimumReaderVersion = Version, Producer = "Mmd.Modern",
                ProjectId = captured.ProjectId, ProjectPath = "project.mmdscene",
                ProjectSchema = schema,
                Files = files.ToArray(), Models = models, RequiredExtensions = [],
                OptionalExtensions = Rights.PmaAssetRightsExtension.ForSave(captured, models, files),
            };
            var limits = options.ValidationOptions;
            ValidateProjectReferences(stage, manifest, limits, token: cancellationToken);
            byte[] bytes = SerializeManifest(manifest, limits);
            string manifestHash = AssetContentHasher.Compute(bytes).Digest;
            if (!newCopy && captured.Targets.CanReuse(expected, manifestHash, limits))
            {
                // Aliases alone came from the old inventory, not from hashing current input.
                // Do not skip the verification normally performed on the completed ZIP.
                foreach (var (hash, source) in sources)
                {
                    if (!source.FromInventory) continue;
                    using var input = File.OpenRead(source.Path);
                    if (input.Length != source.Length || Hash(input, cancellationToken, source.Length) != hash)
                        throw new InvalidDataException("PMA resource does not match its SHA256.");
                }
                var verified = SaveExecutionContext.WithPublicationLock(destination, expected, () =>
                {
                    using var lease = target.BeginSave(destination, explicitExpectedToken: expected, cancellationToken: cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    return lease.PreflightResult.ObservedToken!;
                });
                committed = true;
                return verified;
            }

            WriteArchive(temporary, bytes, sources, limits, captured.Kind, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var result = target.ExecuteGuardedSave(destination, SaveOperationKind.Save,
                context => context.PublishFile(temporary, cancellationToken), expected, cancellationToken: cancellationToken);
            committed = true;
            if (!newCopy) captured.Targets.RememberPublication(result.CommittedToken, manifestHash, limits.MaxExpandedBytes);
            return result.CommittedToken;
        }
        catch (Exception exception) { failure = exception; throw; }
        finally
        {
            PmaSaveCleanup.Complete(failure, committed ? destination : null,
                () => { if (File.Exists(temporary)) File.Delete(temporary); },
                () => { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); });
        }
    }

    private readonly record struct BlobSource(string Path, long Length, bool FromInventory = false);

    private static (List<FileData> Files, Dictionary<string, BlobSource> Sources)
        CollectFiles(string stage, PmaModelVersion[] models, PmaSaveData captured, CancellationToken cancellationToken)
    {
        var options = captured.Options;
        PmaAdditionalResources.StageSupplied(stage, captured.AdditionalResources, cancellationToken);
        var files = new List<FileData>();
        var sources = new Dictionary<string, BlobSource>(StringComparer.Ordinal);
        long logicalBytes = 0;
        foreach (string file in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            AddFile(Path.GetRelativePath(stage, file).Replace('\\', '/'), file);

        void AddFile(string logical, string file, PmaAdditionalResource? resource = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidatePath(logical);
            using var input = File.OpenRead(file);
            long length = input.Length;
            if (resource is not null && length != resource.Length)
                throw new InvalidDataException("Retained PMA resource length changed.");
            CheckBudget(length);
            string hash = Hash(input, cancellationToken, length);
            if (resource is not null && hash != resource.Sha256)
                throw new InvalidDataException("Retained PMA resource does not match its validated SHA256.");
            files.Add(new() { Path = logical, Length = length, Sha256 = hash });
            sources.TryAdd(hash, new(file, length));
        }

        if (captured.Project.Retained is { } retained)
        {
            // The snapshot lease keeps these inputs alive. Verify every path before deduplication;
            // the finished ZIP is still checked against these hashes before publication.
            int stagedCount = files.Count;
            foreach (var resource in PmaAdditionalResources.RetainedForSave(retained, captured))
                AddFile(resource.Path, Path.Combine(retained.Directory, resource.Path), resource);
            if (files.Count != stagedCount)
                files.Sort((x, y) => StringComparer.Ordinal.Compare(x.Path, y.Path));
            foreach (var alias in RetainedAliases(retained, models, captured, files, cancellationToken))
            {
                CheckBudget(alias.Length);
                files.Add(alias);
                sources.TryAdd(alias.Sha256, new(Path.Combine(retained.Directory, alias.Path), alias.Length, FromInventory: true));
            }
        }

        return (files, sources);

        void CheckBudget(long length)
        {
            if (length > options.ValidationOptions.MaxEntryBytes || files.Count >= options.ValidationOptions.MaxFiles
                || length > options.ValidationOptions.MaxExpandedBytes - logicalBytes)
                throw new InvalidDataException("PMA staged resources exceed the configured file or expanded-byte budget.");
            logicalBytes += length;
        }
    }

    private static byte[] SerializeManifest(Manifest manifest, PmaLoadOptions limits)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
        if (bytes.Length > limits.MaxManifestBytes) throw new InvalidDataException("PMA manifest exceeds its supported size.");
        return bytes;
    }

    private static void WriteArchive(string temporary, byte[] bytes, Dictionary<string, BlobSource> sources,
        PmaLoadOptions limits, PmaPackageKind kind, CancellationToken cancellationToken)
    {
        using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var entry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal).Open()) entry.Write(bytes);
                foreach (var pair in sources.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    using var input = File.OpenRead(pair.Value.Path);
                    using var entry = zip.CreateEntry("blobs/" + pair.Key, CompressionLevel.Optimal).Open();
                    Copy(input, entry, cancellationToken, pair.Value.Length);
                }
            }
            output.Flush(flushToDisk: true);
        }
        // Validate the completed archive, without constructing a second animation/physics session.
        using (var input = File.OpenRead(temporary))
        {
            if (input.Length > limits.MaxPackageBytes) throw new InvalidDataException("PMA package exceeds its input budget.");
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            ValidateArchive(zip, limits, cancellationToken, kind);
        }
    }

    public static PmaLoadedProject Load(string path, string cacheDirectory,
        Func<string, CancellationToken, SceneAnimationModelAsset> loadModel, IProjectPhysicsBackendProvider physics,
        PmaLoadOptions? options = null, CancellationToken cancellationToken = default)
        => Load(path, cacheDirectory, loadModel, physics, options, cancellationToken, PmaPackageKind.Modern);

    /// <summary>Reads the native package identity for startup routing, before selecting a renderer.
    /// Reuses the bounded archive/manifest checks without extracting or constructing models/physics.
    /// Blob digests are still verified by the normal Load path; this is not an integrity acceptance.</summary>
    public static string InspectPackageFormat(string path, PmaLoadOptions? options = null,
        CancellationToken cancellationToken = default)
        => InspectPackageMetadata(path, options, cancellationToken).Format;

    /// <summary>Reads and validates a PMA/PMC archive manifest summary by path without extracting blobs
    /// or constructing models/physics. Blob digests remain verified by the full <see cref="Load"/> path.</summary>
    public static PmaPackageMetadataSummary InspectPackageMetadata(string path, PmaLoadOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var kind = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".pma" => PmaPackageKind.Modern,
            ".pmc" => PmaPackageKind.Classic,
            _ => throw new ArgumentException("Native projects require a .pma or .pmc extension.", nameof(path))
        };
        options ??= new(); options.Validate(); cancellationToken.ThrowIfCancellationRequested();
        using var input = File.OpenRead(PackagePath(path, kind));
        return InspectPackageMetadata(input, options, cancellationToken, kind);
    }

    /// <summary>Reads and validates a Modern PMA archive manifest summary from an open readable stream
    /// without extracting blobs or constructing models/physics.</summary>
    public static PmaPackageMetadataSummary InspectPackageMetadata(Stream archiveStream, PmaLoadOptions? options = null,
        CancellationToken cancellationToken = default)
        => InspectPackageMetadata(archiveStream, options, cancellationToken, PmaPackageKind.Modern);

    internal static PmaPackageMetadataSummary InspectPackageMetadata(Stream archiveStream, PmaLoadOptions? options,
        CancellationToken cancellationToken, PmaPackageKind kind)
    {
        ArgumentNullException.ThrowIfNull(archiveStream);
        if (!archiveStream.CanRead)
            throw new ArgumentException("Archive stream must be readable.", nameof(archiveStream));
        options ??= new(); options.Validate(); cancellationToken.ThrowIfCancellationRequested();
        Stream zipInput = archiveStream;
        MemoryStream? bufferedStream = null;
        try
        {
            if (archiveStream.CanSeek)
            {
                if (archiveStream.Length > options.MaxPackageBytes)
                    throw new InvalidDataException("PMA package exceeds its input budget.");
            }
            else
            {
                bufferedStream = BufferArchiveStreamBounded(archiveStream, options.MaxPackageBytes, cancellationToken);
                zipInput = bufferedStream;
            }

            using var zip = new ZipArchive(zipInput, ZipArchiveMode.Read, leaveOpen: true);
            Manifest manifest = ValidateArchive(zip, options, cancellationToken, kind, verifyBlobDigests: false);
            string[] modelSources = manifest.Models
                .Select(m => m.OriginalSourcePath)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            return new PmaPackageMetadataSummary(
                manifest.Format,
                manifest.Version,
                manifest.ProjectSchema,
                manifest.ProjectId,
                manifest.Producer,
                manifest.Files.Length,
                modelSources);
        }
        finally
        {
            bufferedStream?.Dispose();
        }
    }

    private static MemoryStream BufferArchiveStreamBounded(Stream source, long maxPackageBytes, CancellationToken cancellationToken)
    {
        long maxBufferedBytes = Math.Min(maxPackageBytes, Array.MaxLength);
        int initialCapacity = (int)Math.Min(maxBufferedBytes, 64 * 1024);
        var buffered = new MemoryStream(initialCapacity);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long totalRead = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long remaining = maxBufferedBytes - totalRead;
                int toRead = (int)Math.Min(buffer.Length, remaining + 1);
                int read = source.Read(buffer, 0, toRead);
                if (read == 0)
                    break;
                totalRead = checked(totalRead + read);
                if (totalRead > maxBufferedBytes)
                    throw new InvalidDataException("PMA package exceeds its input budget.");
                cancellationToken.ThrowIfCancellationRequested();
                buffered.Write(buffer, 0, read);
            }
            buffered.Position = 0;
            return buffered;
        }
        catch
        {
            buffered.Dispose();
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static PmaLoadedProject Load(string path, string cacheDirectory,
        Func<string, CancellationToken, SceneAnimationModelAsset> loadModel, IProjectPhysicsBackendProvider physics,
        PmaLoadOptions? options, CancellationToken cancellationToken, PmaPackageKind kind)
    {
        ArgumentNullException.ThrowIfNull(loadModel); ArgumentNullException.ThrowIfNull(physics);
        options ??= new(); options.Validate(); cancellationToken.ThrowIfCancellationRequested();
        if (kind != PmaPackageKind.Classic && options.AccessoryPreparation is not null)
            throw new NotSupportedException("Independent accessory preparation is supported only through an explicit Classic package adapter.");
        using var input = File.OpenRead(PackagePath(path, kind));
        if (input.Length > options.MaxPackageBytes) throw new InvalidDataException("PMA package exceeds its input budget.");
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var manifest = ValidateArchive(zip, options, cancellationToken, kind);
        string stage = FreshDirectory(cacheDirectory);
        SceneProjectSession? session = null;
        PmaResourceReader? resourceReader = null;
        try
        {
            ExtractFiles(zip, manifest, stage, cancellationToken);
            var inventory = new LoadedFiles(manifest.Files);
            ValidateProjectReferences(stage, manifest, options, inventory, cancellationToken);
            resourceReader = new(stage, manifest.Files.Where(f => f.Path.StartsWith(PmaAdditionalResources.Prefix, StringComparison.Ordinal))
                .Select(f => new PmaAdditionalResource(f.Path, f.Length, f.Sha256)).ToArray());
            // The v1 envelope is common to old and current scenes. Validation requires an
            // exact schema match from v10 onward. Earlier declarations may be upper bounds.
            input.Position = 0;
            string packageHash = Hash(input, cancellationToken, input.Length);
            var loadedToken = new SaveTargetToken(input.Name, input.Length, packageHash, File.GetLastWriteTimeUtc(input.SafeFileHandle));
            PmaUpgradeSource? upgrade = manifest.ProjectSchema < SceneAnimationProjectStore.DefaultRigidBackendVersion
                ? new(input.Name, packageHash) : null;
            var retained = new PmaRetainedState(manifest.ProjectId, stage, manifest.Models,
                manifest.OptionalExtensions.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal),
                resourceReader, inventory, upgrade);
            PmaAccessoryPersistenceCapture? accessoryPersistence = null;
            if (options.PackagePreflight is not null || options.AccessoryPreparation is not null)
            {
                var context = new PmaPackageReadContext(manifest.Format, retained);
                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    options.PackagePreflight?.Invoke(context, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    accessoryPersistence = options.AccessoryPreparation?.Invoke(context, cancellationToken);
                    accessoryPersistence?.ValidatePackage(retained);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                finally { context.Invalidate(); }
            }
            Func<string, CancellationToken, SceneAnimationModelAsset> effectiveLoader = loadModel;
            int transformed = 0; (Guid Id, string Path)[] expectedModels = [];
            if (options.ModelAssetTransform is { } transform)
            {
                // SceneProjectStore.Prepare invokes its loader once for each layout object, in document order.
                // Preserve that explicit instance identity: different actors may share the same PMX path.
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(stage, manifest.ProjectPath)));
                expectedModels = document.RootElement.GetProperty("layout").GetProperty("objects").EnumerateArray()
                    .Select(o => (o.GetProperty("id").GetGuid(), Path.GetFullPath(o.GetProperty("sourcePath").GetString()!, stage))).ToArray();
                var extensions = new System.Collections.ObjectModel.ReadOnlyDictionary<string, JsonElement>(retained.Extensions);
                effectiveLoader = (sourcePath, token) =>
                {
                    if (transformed >= expectedModels.Length || !Path.GetFullPath(sourcePath).Equals(expectedModels[transformed].Path, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("PMA model loader order disagrees with the validated layout.");
                    var expected = expectedModels[transformed++];
                    var asset = loadModel(sourcePath, token);
                    if (asset?.Model is null || asset.Source is null) throw new InvalidDataException("The host must supply a PMX model and its static source.");
                    token.ThrowIfCancellationRequested();
                    var decorated = transform(new(expected.Id, resourceReader, extensions), asset);
                    if (decorated?.Source is null || !ReferenceEquals(decorated.Model, asset.Model))
                        throw new InvalidDataException("A PMA model resource transform must retain the host PMX model instance and supply a source frame.");
                    token.ThrowIfCancellationRequested(); return decorated;
                };
            }
            if (options.ModelPrefetch is { } prefetch) NotifyModelPrefetch(prefetch, Path.Combine(stage, manifest.ProjectPath), stage, cancellationToken);
            var verification = new PortableModelAssets.Verification(PortableModelAssets.Limits.FromPma(options), inventory.RegisterPortableFile);
            session = SceneProjectSession.LoadPma(Path.Combine(stage, manifest.ProjectPath), effectiveLoader, physics,
                verification, cancellationToken, accessoryPersistence);
            RegisterExtensionBundles(stage, manifest, verification, inventory, cancellationToken);
            if (options.ModelAssetTransform is not null && transformed != expectedModels.Length)
                throw new InvalidDataException("PMA model loader did not visit every validated instance.");
            session.PmaRetention = retained;
            session.PmaTargets.TrackLoaded(loadedToken);
            session.AdoptPmaRenderingStyles(manifest.OptionalExtensions.TryGetValue(SceneRenderingStyles.ExtensionName, out var styles)
                ? PmaRenderingStyleState.Parse(styles, manifest.Models.Select(m => m.ObjectId).ToHashSet()) : PmaRenderingStyleState.Default);
            return new(session, retained, manifest.Format);
        }
        catch (Exception exception)
        {
            PmaSaveCleanup.Complete(exception, null,
                () => resourceReader?.Dispose(),
                () => session?.Dispose(),
                () => { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); });
            throw;
        }
    }

    private static void ExtractFiles(ZipArchive zip, Manifest manifest, string stage, CancellationToken cancellationToken)
    {
        foreach (var file in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string target = Path.Combine(stage, file.Path.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var source = zip.GetEntry("blobs/" + file.Sha256)!.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            Copy(source, output, cancellationToken, file.Length);
        }
    }

    private static void NotifyModelPrefetch(Action<IReadOnlyList<string>, CancellationToken> prefetch, string projectPath, string stage,
        CancellationToken token)
    {
        string[] paths;
        // Advisory only: the ordered loader below remains the sole source of results and errors.
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(projectPath));
            var layout = document.RootElement.TryGetProperty("layout", out var nested) ? nested : document.RootElement;
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            paths = layout.GetProperty("objects").EnumerateArray()
                .Select(o => Path.GetFullPath(o.GetProperty("sourcePath").GetString()!, stage))
                .Distinct(comparer).ToArray();
        }
        catch (Exception) { return; }
        try { prefetch(paths, token); }
        catch (Exception) { }
    }

    private static Manifest ValidateArchive(ZipArchive zip, PmaLoadOptions options, CancellationToken token, PmaPackageKind kind,
        bool verifyBlobDigests = true)
    {
        options.Validate();
        if (zip.Entries.Count > options.MaxFiles + 1L) throw new InvalidDataException("PMA contains too many archive entries.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!names.Add(entry.FullName) || (entry.FullName != "manifest.json" &&
                !(entry.FullName.StartsWith("blobs/", StringComparison.Ordinal) && IsHash(entry.FullName[6..]))))
                throw new InvalidDataException("PMA contains duplicate or noncanonical archive entries.");
            if (entry.Length < 0 || entry.Length > (entry.FullName == "manifest.json" ? options.MaxManifestBytes : options.MaxEntryBytes))
                throw new InvalidDataException("PMA entry exceeds its expanded budget.");
            expanded = checked(expanded + entry.Length);
            if (expanded > options.MaxExpandedBytes) throw new InvalidDataException("PMA exceeds its expanded budget.");
        }
        var manifestEntry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("PMA manifest is missing.");
        using var manifestInput = manifestEntry.Open(); using var manifestBuffer = new MemoryStream();
        Copy(manifestInput, manifestBuffer, token, manifestEntry.Length);
        var manifest = JsonSerializer.Deserialize<Manifest>(manifestBuffer.ToArray(), Json) ?? throw new InvalidDataException("PMA manifest is empty.");
        if (manifest.Format != PackageFormat(kind) || manifest.Version != Version || manifest.MinimumReaderVersion is < 1 or > Version
            || manifest.ProjectSchema is < SceneAnimationProjectStore.Version or > SceneAnimationProjectStore.DefaultRigidBackendVersion
            || manifest.ProjectId == Guid.Empty || manifest.ProjectPath != "project.mmdscene"
            || string.IsNullOrWhiteSpace(manifest.Producer) || manifest.Files is null || manifest.Models is null
            || manifest.RequiredExtensions is null || manifest.OptionalExtensions is null)
            throw new NotSupportedException("Unsupported PMA format, reader version or project section schema.");
        // No plugin code is needed or executed by this reader. Unknown required capabilities are rejected.
        if (manifest.RequiredExtensions.Length != 0) throw new NotSupportedException("PMA requires unknown extensions: " + string.Join(", ", manifest.RequiredExtensions));
        foreach (var extension in manifest.OptionalExtensions.Keys) ValidateExtensionName(extension);
        if (manifest.Files.Length is < 1 || manifest.Files.Length > options.MaxFiles) throw new InvalidDataException("PMA file count exceeds its budget.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blobs = new Dictionary<string, long>(StringComparer.Ordinal);
        long logicalBytes = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null) throw new InvalidDataException("Null PMA file record.");
            ValidatePath(file.Path);
            if (file.Path.StartsWith(PmaAdditionalResources.Prefix, StringComparison.OrdinalIgnoreCase))
                PmaAdditionalResources.ValidatePath(file.Path);
            if (!paths.Add(file.Path) || !IsHash(file.Sha256) || file.Length < 0 || file.Length > options.MaxEntryBytes)
                throw new InvalidDataException("Invalid PMA file identity, length or digest.");
            // The project JSON has a stricter schema budget than opaque blobs. Reject
            // before extraction and File.ReadAllText/JsonDocument allocate its text.
            if (string.Equals(file.Path, manifest.ProjectPath, StringComparison.OrdinalIgnoreCase)
                && file.Length > SceneAnimationProjectStore.MaxDocumentBytes)
                throw new InvalidDataException("PMA project section exceeds the supported document size.");
            logicalBytes = checked(logicalBytes + file.Length);
            if (logicalBytes > options.MaxExpandedBytes) throw new InvalidDataException("PMA logical extraction exceeds its budget.");
            var entry = zip.GetEntry("blobs/" + file.Sha256);
            if (entry is null || entry.Length != file.Length) throw new InvalidDataException("PMA blob is missing or has the wrong length.");
            if (blobs.TryGetValue(file.Sha256, out long previous) && previous != file.Length) throw new InvalidDataException("Conflicting PMA blob lengths.");
            blobs[file.Sha256] = file.Length;
        }
        // A retained alias and a newly generated bundle can be valid in isolation yet
        // impossible to extract together when one file is the other's parent directory.
        var lookup = paths.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (string path in paths)
            for (int slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (lookup.Contains(path.AsSpan(0, slash)))
                    throw new InvalidDataException($"PMA file conflicts with a package directory: {path[..slash]}");
        if (!paths.Contains(manifest.ProjectPath) || zip.Entries.Count != blobs.Count + 1)
            throw new InvalidDataException("PMA contains missing project data or unreferenced blobs.");
        string ResolveModelFile(string path)
        {
            ValidatePath(path);
            return paths.TryGetValue(path, out var stored) ? stored
                : throw new InvalidDataException("PMA model version refers to a missing file.");
        }

        var ids = new HashSet<Guid>();
        for (int i = 0; i < manifest.Models.Length; i++)
        {
            var model = manifest.Models[i];
            if (model is null || model.ObjectId == Guid.Empty || !ids.Add(model.ObjectId)) throw new InvalidDataException("Invalid PMA model identity.");
            // Legacy originals may differ in case. Resolve them once, before ownership
            // and reload checks. The edited path must still match the layout exactly.
            string source = ResolveModelFile(model.OriginalSourcePath);
            string original = ResolveModelFile(model.OriginalModelPath);
            ResolveModelFile(model.EditedModelPath);
            if (source != model.OriginalSourcePath || original != model.OriginalModelPath)
                manifest.Models[i] = model with { OriginalSourcePath = source, OriginalModelPath = original };
        }
        if (manifest.OptionalExtensions.TryGetValue(SceneRenderingStyles.ExtensionName, out var styles))
            _ = PmaRenderingStyleState.Parse(styles, ids);
        foreach (string hash in verifyBlobDigests ? blobs.Keys : Enumerable.Empty<string>())
        {
            using var source = zip.GetEntry("blobs/" + hash)!.Open();
            if (Hash(source, token, blobs[hash]) != hash) throw new InvalidDataException("PMA resource does not match its SHA256.");
        }
        return manifest;
    }

    private static bool ValidateProjectReferences(string stage, Manifest manifest, PmaLoadOptions limits,
        LoadedFiles? inventory = null, CancellationToken token = default)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(stage, manifest.ProjectPath)), new() { MaxDepth = 64 });
        var root = document.RootElement;
        int version = root.GetProperty("version").GetInt32();
        if (root.GetProperty("format").GetString() != SceneAnimationProjectStore.Format || version > manifest.ProjectSchema
            || manifest.ProjectSchema >= SceneAnimationProjectStore.DefaultRigidBackendVersion && version != manifest.ProjectSchema)
            throw new InvalidDataException("PMA project section disagrees with its declared schema.");
        SceneAnimationProjectStore.ValidatePackageDocument(root, Path.Combine(stage, manifest.ProjectPath));
        var files = manifest.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var models = manifest.Models.ToDictionary(m => m.ObjectId);
        var layout = root.GetProperty("layout");
        var objects = layout.GetProperty("objects");
        var loose = layout.TryGetProperty("portableModels", out var bundles) && bundles.ValueKind != JsonValueKind.Null
            ? null : inventory;
        if (objects.GetArrayLength() != models.Count) throw new InvalidDataException("PMA model versions must cover every project actor.");
        var inspected = new HashSet<string>(StringComparer.Ordinal);
        bool requiresOriginalToons = false;
        foreach (var item in objects.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            string path = item.GetProperty("sourcePath").GetString()!; ValidatePath(path);
            if (!files.ContainsKey(path) || !models.TryGetValue(item.GetProperty("id").GetGuid(), out var model) || model.EditedModelPath != path)
                throw new InvalidDataException("PMA actor must reference its packaged edited model version.");
            inventory?.RegisterModelFile(model.OriginalSourcePath, model.OriginalSourcePath);
            inventory?.RegisterModelFile(model.OriginalModelPath, model.OriginalModelPath);
            inventory?.RegisterModelFile(path, path);
            if (inspected.Add(path))
                requiresOriginalToons |= ValidateModelDependencies(stage, path, files, limits, loose);
        }
        if (inventory is not null)
            RegisterOriginalTextures(stage, manifest, files, limits, inventory, inspected, token);
        void RequireResource(JsonElement resource)
        {
            string path = resource.GetProperty("assetPath").GetString()!; ValidatePath(path);
            if (!files.TryGetValue(path, out var file) || file.Sha256 != resource.GetProperty("sha256").GetString())
                throw new InvalidDataException("PMA motion or media is missing or disagrees with its declared digest.");
            inventory?.TrackPaths.Add(path);
        }
        foreach (var item in root.GetProperty("motions").EnumerateArray()) RequireResource(item);
        if (root.TryGetProperty("sceneMotion", out var motion) && motion.ValueKind != JsonValueKind.Null) RequireResource(motion);
        if (root.TryGetProperty("media", out var media) && media.ValueKind != JsonValueKind.Null)
            foreach (var item in media.EnumerateArray()) RequireResource(item);
        if (limits.ContentSelection is { } selection) ValidateContentSelection(root, manifest, selection);
        return requiresOriginalToons;
    }

    private static void ValidateContentSelection(JsonElement project, Manifest manifest, PmaContentSelection selection)
    {
        if (manifest.OptionalExtensions.Keys.Any(selection.ExcludesExtension))
            throw new InvalidDataException("Package contains an extension excluded by its content selection.");
        if (manifest.Files.Any(file => selection.ExcludesResource(file.Path)))
            throw new InvalidDataException("Package contains a resource excluded by its content selection.");
        var layout = project.GetProperty("layout");
        if (!selection.RetainNativeLighting && (layout.GetProperty("lights").GetArrayLength() != 0
            || layout.GetProperty("selectedLightId").ValueKind != JsonValueKind.Null
            || (layout.TryGetProperty("groups", out var groups) && groups.ValueKind != JsonValueKind.Null && groups.GetArrayLength() != 0)
            || layout.TryGetProperty("settings", out _)))
            throw new InvalidDataException("Package contains native lighting excluded by its content selection.");
        if (!selection.RetainModelPurposes)
            foreach (var item in layout.GetProperty("objects").EnumerateArray())
            {
                var purpose = item.GetProperty("purpose");
                if (!string.Equals(purpose.GetProperty("role").GetString(), nameof(ModelRole.Unspecified), StringComparison.OrdinalIgnoreCase)
                    || purpose.GetProperty("environmentIndoor").ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException("Package contains model purposes excluded by its content selection.");
            }
    }

    private static bool ValidateModelDependencies(string stage, string path, Dictionary<string, FileData> files,
        PmaLoadOptions limits, LoadedFiles? loose)
    {
        string parent = path[..(path.LastIndexOf('/') + 1)];
        bool RequireTexture(string reference, bool sharedToon)
        {
            if (reference.Length == 0) return false;
            ValidatePath(reference);
            string logical = parent + reference;
            if (!files.ContainsKey(logical))
            {
                if (!sharedToon || !IsSharedPmdToon(reference))
                    throw new InvalidDataException("PMA model texture refers outside its packaged resources.");
                // A canonical PMD slot may resolve to a local override with different casing.
                if (!File.Exists(Path.Combine(stage, logical))) return false;
            }
            loose?.RegisterModelFile(path, logical);
            return true;
        }
        return ReadModelDependencies(stage, path, limits, RequireTexture);
    }

    private static void RegisterOriginalTextures(string stage, Manifest manifest, Dictionary<string, FileData> files,
        PmaLoadOptions limits, LoadedFiles inventory, HashSet<string> inspected, CancellationToken token)
    {
        // Live models already went through strict validation. A raw source only
        // preserves its own bytes. Inspect each remaining usable original once.
        string root = Path.TrimEndingDirectorySeparator(stage) + Path.DirectorySeparatorChar;
        OriginalTextureFiles? textures = null;
        foreach (var version in manifest.Models)
        {
            token.ThrowIfCancellationRequested();
            string path = version.OriginalModelPath;
            if (!inspected.Add(path)) continue;
            // Only the edited bundles are declared in the layout. A matching content-addressed
            // manifest identifies a separate portable original. Legacy loose files can use
            // the same directory convention with an unrelated manifest.json sidecar.
            if (PortableModelAssets.BundleHash(path) is { } hash
                && files.TryGetValue(PortableModelAssets.ManifestPath(hash), out var index) && index.Sha256 == hash)
            {
                PortableModelAssets.Verify(stage, [hash], [path], token,
                    PortableModelAssets.Limits.FromPma(limits), inventory.RegisterPortableFile);
                ValidateModelDependencies(stage, path, files, limits, inventory);
                continue;
            }
            string directory = Path.GetDirectoryName(Path.Combine(root, path))!;
            bool Register(string reference, bool _)
            {
                string? logical = ModelTexturePath.ResolvePackageMember(root, directory, reference);
                if (logical is null) return false;
                textures ??= new OriginalTextureFiles(root, inventory, token);
                return textures.Register(path, reference, logical);
            }
            try
            {
                ReadModelDependencies(stage, path, limits, Register, originalOnly: true);
            }
            catch (Exception error) when (error is PmxFormatException or InvalidDataException)
            {
                // Legacy original versions can be opaque even at a PMX/PMD path.
                // The file itself remains pinned independently of texture discovery.
            }
        }
    }

    private static bool ReadModelDependencies(string stage, string path, PmaLoadOptions limits,
        Func<string, bool, bool> visitTexture, bool originalOnly = false)
    {
        string extension = Path.GetExtension(path);
        if (originalOnly) extension = extension.ToLowerInvariant();
        if (extension is not (".pmx" or ".pmd"))
        {
            if (originalOnly) return false;
            throw new NotSupportedException("PMA models must be packaged PMX or PMD assets.");
        }
        using var input = File.OpenRead(Path.Combine(stage, path));
        if (extension == ".pmx")
        {
            var model = PmxReader.Read(input, new() { MaxInputBytes = limits.MaxEntryBytes });
            foreach (string reference in model.Textures) visitTexture(reference, false);
            return model.Materials.Any(material => material.FaceVertexCount > 0 &&
                (material.ToonMode == PmxToonMode.Common || material.ToonTextureIndex == -1));
        }
        else
        {
            var model = PmdReader.Read(input);
            if (!originalOnly && (model.UnknownTailData.Length != 0 || model.UnparsedTailBytes != 0))
                throw new NotSupportedException("Unknown PMD trailer dependencies cannot be validated.");
            bool requiresOriginalToons = false;
            var packagedToons = new Dictionary<byte, bool>();
            foreach (var material in model.Materials)
            {
                foreach (string reference in material.Texture.Split('*')) visitTexture(reference, false);
                if (!packagedToons.TryGetValue(material.ToonIndex, out bool hasPackagedToon))
                {
                    hasPackagedToon = material.ToonIndex < model.ToonTextures.Length
                        && visitTexture(model.ToonTextures[material.ToonIndex], true);
                    packagedToons.Add(material.ToonIndex, hasPackagedToon);
                }
                if (material.IndexCount > 0 && !hasPackagedToon)
                    requiresOriginalToons = true;
            }
            return requiresOriginalToons;
        }
    }

    private static bool IsSharedPmdToon(string value) =>
        Enumerable.Range(1, 10).Any(i => value.Equals($"toon{i:00}.bmp", StringComparison.OrdinalIgnoreCase));

    internal static void CopyFile(string source, string destination, CancellationToken token, long maximum = long.MaxValue)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var input = File.OpenRead(source);
        if (input.Length > maximum) throw new InvalidDataException("PMA source resource exceeds the configured entry budget.");
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        Copy(input, output, token, input.Length);
    }

    private static string FreshDirectory(string parent)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parent);
        // Unique children belong exclusively to this operation; never delete the caller's cache root.
        string path = Path.Combine(Path.GetFullPath(parent), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path); return path;
    }
    private static string PackageFormat(PmaPackageKind kind) => kind switch
    {
        PmaPackageKind.Modern => Format,
        PmaPackageKind.Classic => PmcProjectStore.Format,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
    internal static string PackagePath(string path, PmaPackageKind kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string extension = kind switch
        {
            PmaPackageKind.Modern => ".pma",
            PmaPackageKind.Classic => ".pmc",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        if (!Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"Use a {extension} project path.", nameof(path));
        return Path.GetFullPath(path);
    }

    private static void ValidatePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxLogicalPathLength || path.Contains('\\') || path.Split('/').Any(p => p.Length == 0 || p is "." or ".."
            || p.EndsWith('.') || p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')) || PmaAdditionalResources.IsDeviceName(p)))
            throw new InvalidDataException("PMA logical paths must be canonical relative ASCII paths.");
    }
    private static void ValidateExtensionName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 256 || !name.Contains('.') || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
            throw new InvalidDataException("PMA extension names must be namespaced ASCII identifiers.");
    }
    private static bool IsHash(string? value) => AssetContentFingerprint.IsValidSha256Hex(value);
    private static string Hash(Stream input, CancellationToken token, long maximum = long.MaxValue)
    {
        if (maximum < 0) throw new InvalidDataException("PMA entry expanded beyond its declared length.");
        var options = new AssetHashOptions
        {
            MaxBytes = Math.Max(maximum, 1),
            ExpectedLength = maximum == long.MaxValue ? null : maximum,
        };
        return AssetContentHasher.Compute(input, options, token).Digest;
    }
    internal static void Copy(Stream input, Stream output, CancellationToken token, long maximum = long.MaxValue)
    {
        byte[] buffer = new byte[64 * 1024]; long length = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested(); int count = input.Read(buffer);
            if (count == 0) break;
            length = checked(length + count); if (length > maximum) throw new InvalidDataException("PMA entry expanded beyond its declared length.");
            output.Write(buffer, 0, count);
        }
        if (maximum != long.MaxValue && length != maximum) throw new InvalidDataException("Truncated PMA resource.");
    }
    private sealed record Manifest
    {
        public required string Format { get; init; }
        public required int Version { get; init; }
        public required int MinimumReaderVersion { get; init; }
        public required string Producer { get; init; }
        public required Guid ProjectId { get; init; }
        public required string ProjectPath { get; init; }
        public required int ProjectSchema { get; init; }
        public required FileData[] Files { get; init; }
        public required PmaModelVersion[] Models { get; init; }
        public required string[] RequiredExtensions { get; init; }
        public required Dictionary<string, JsonElement> OptionalExtensions { get; init; }
    }
    internal sealed record FileData
    {
        public required string Path { get; init; }
        public required long Length { get; init; }
        public required string Sha256 { get; init; }
    }
}
