// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Security.Cryptography;

namespace Yukiori.Formats.Pmx.Editing;

[Flags]
public enum PmxTextureSlotUsage : byte
{
    None = 0,
    Diffuse = 1 << 0,
    Sphere = 1 << 1,
    SeparateToon = 1 << 2,
}

public enum PmxTextureDependencyStatus : byte
{
    Present = 0,
    Missing = 1,
    InvalidPath = 2,
    UnresolvedNoSourceDirectory = 3,
}

public sealed record PmxTextureDependencyItem(
    int TextureIndex,
    string RawReference,
    PmxTextureSlotUsage Usage,
    PmxTextureDependencyStatus Status,
    string? ResolvedSourcePath,
    string? DiagnosticMessage)
{
    public bool IsReferencedByMaterial => Usage != PmxTextureSlotUsage.None;
}

public sealed record PmxTextureDependencyDiagnostic(
    int TextureIndex,
    string RawReference,
    PmxTextureDependencyStatus Status,
    bool IsReferencedByMaterial,
    string Message);

public sealed class PmxTextureDependencyReport
{
    public IReadOnlyList<PmxTextureDependencyItem> Dependencies { get; }

    public IReadOnlyList<PmxTextureDependencyItem> MissingDependencies { get; }

    public IReadOnlyList<PmxTextureDependencyItem> InvalidDependencies { get; }

    public IReadOnlyList<PmxTextureDependencyItem> UnresolvedDependencies { get; }

    public IReadOnlyList<PmxTextureDependencyDiagnostic> Diagnostics { get; }

    public bool HasMissingOrInvalid => MissingDependencies.Count > 0 || InvalidDependencies.Count > 0;

    public bool HasReferencedMissingOrInvalid =>
        MissingDependencies.Any(item => item.IsReferencedByMaterial)
        || InvalidDependencies.Any(item => item.IsReferencedByMaterial);

    internal PmxTextureDependencyReport(IReadOnlyList<PmxTextureDependencyItem> dependencies)
    {
        Dependencies = Array.AsReadOnly(dependencies.ToArray());
        MissingDependencies = Array.AsReadOnly(dependencies.Where(item => item.Status == PmxTextureDependencyStatus.Missing).ToArray());
        InvalidDependencies = Array.AsReadOnly(dependencies.Where(item => item.Status == PmxTextureDependencyStatus.InvalidPath).ToArray());
        UnresolvedDependencies = Array.AsReadOnly(dependencies.Where(item => item.Status == PmxTextureDependencyStatus.UnresolvedNoSourceDirectory).ToArray());
        Diagnostics = Array.AsReadOnly(dependencies
            .Where(item => item.Status != PmxTextureDependencyStatus.Present)
            .Select(item => new PmxTextureDependencyDiagnostic(
                item.TextureIndex,
                item.RawReference,
                item.Status,
                item.IsReferencedByMaterial,
                item.DiagnosticMessage ?? item.Status.ToString()))
            .ToArray());
    }
}

public sealed record PmxCharacterExportOptions
{
    /// <summary>Directory of the source PMX model used to inspect and optionally copy relative textures.</summary>
    public string? SourceModelDirectory { get; init; }

    /// <summary>
    /// Original source files (such as the loaded source PMX or project-referenced source assets)
    /// that export is strictly forbidden from overwriting, even if <see cref="AllowOverwriteExistingOutput"/> is true.
    /// </summary>
    public IReadOnlyList<string> ProtectedSourcePaths { get; init; } = Array.Empty<string>();

    /// <summary>Allows replacing an existing non-protected destination file. Protected sources remain blocked.</summary>
    public bool AllowOverwriteExistingOutput { get; init; }

    /// <summary>Keep texture indices but blank unused slots and exclude them from diagnostics and copying.
    /// The default retains and checks the complete texture table.</summary>
    public bool MaterialTexturesOnly { get; init; }

    /// <summary>Copies resolved existing dependency textures into the output directory preserving relative paths.</summary>
    public bool CopyDependencies { get; init; }

    /// <summary>Aborts export before writing output if any texture dependency is missing, invalid, or unresolved.</summary>
    public bool FailOnMissingDependencies { get; init; }

    public PmxWriteOptions? WriteOptions { get; init; }

    public PmxReadOptions? ReadBackOptions { get; init; }
}

public sealed record PmxCharacterExportResult(
    string OutputPath,
    long BytesWritten,
    string OutputSha256,
    bool ReadBackVerified,
    PmxTextureDependencyReport DependencyReport,
    IReadOnlyList<string> CopiedRelativeTexturePaths)
{
    public IReadOnlyList<PmxTextureDependencyDiagnostic> Diagnostics => DependencyReport.Diagnostics;
}

/// <summary>
/// Exports edited <see cref="PmxModel"/> instances via streaming <see cref="PmxWriter.Write(Stream, PmxModel, PmxWriteOptions)"/>,
/// performs independent <see cref="PmxReader.Read(string, PmxReadOptions)"/> read-back verification, blocks overwriting
/// protected source files, and diagnoses or copies dependency textures.
/// </summary>
/// <remarks>
/// <para>
/// Multi-file commit boundary: all dependency textures and the output <c>.pmx</c> are staged to <c>.tmp</c> files and
/// verified before committing. If moving a dependency texture fails mid-commit, the <c>.pmx</c> is not published and all
/// remaining <c>.tmp</c> files are cleaned up, while textures already moved in earlier iterations remain in place.
/// </para>
/// <para>
/// Platform path comparison boundary: path identity checks use case-insensitive comparison on Windows and macOS and
/// ordinal comparison on Linux (case-insensitive Linux mounts such as FAT32/NTFS/SMB are not dynamically probed).
/// </para>
/// </remarks>
public static class PmxCharacterAssetExporter
{
    private const int HashBufferSize = 64 * 1024;

    /// <summary>Prepare a PMX for sharing. Transform only material-bound paths, leaving other slots
    /// empty and all indices unchanged. The returned view shares non-texture sections with the input.</summary>
    public static PmxModel RemapMaterialTextures(PmxModel model, Func<string, string> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return RemapMaterialTextures(model, MaterialUsage(model), map);
    }

    private static PmxModel RemapMaterialTextures(PmxModel model, PmxTextureSlotUsage[] usage, Func<string, string> map)
    {
        var textures = model.Textures.Select((name, index) =>
            usage[index] == PmxTextureSlotUsage.None ? string.Empty : map(name)).ToArray();
        return new PmxModel
        {
            Header = model.Header, Name = model.Name, EnglishName = model.EnglishName,
            Comment = model.Comment, EnglishComment = model.EnglishComment,
            Vertices = model.Vertices, Faces = model.Faces, Textures = textures,
            Materials = model.Materials, Bones = model.Bones, Morphs = model.Morphs,
            DisplayFrames = model.DisplayFrames, RigidBodies = model.RigidBodies,
            Joints = model.Joints, SoftBodies = model.SoftBodies,
        };
    }

    private static PmxTextureSlotUsage[] MaterialUsage(PmxModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.Textures is null)
            throw new ArgumentException("PMX model textures cannot be null.", nameof(model));
        if (model.Materials is null)
            throw new ArgumentException("PMX model materials cannot be null.", nameof(model));

        var usageByIndex = new PmxTextureSlotUsage[model.Textures.Count];
        for (int i = 0; i < model.Materials.Count; i++)
        {
            PmxMaterial material = model.Materials[i]
                ?? throw new ArgumentException($"materials[{i}] cannot be null.", nameof(model));

            MarkUsage(usageByIndex, material.TextureIndex, PmxTextureSlotUsage.Diffuse);
            if (material.SphereMode != PmxSphereMode.None)
                MarkUsage(usageByIndex, material.SphereTextureIndex, PmxTextureSlotUsage.Sphere);
            if (material.ToonMode == PmxToonMode.Separate)
                MarkUsage(usageByIndex, material.ToonTextureIndex, PmxTextureSlotUsage.SeparateToon);
        }

        return usageByIndex;
    }

    public static PmxTextureDependencyReport InspectDependencies(PmxModel model, string? sourceModelDirectory)
        => InspectDependencies(model, sourceModelDirectory, MaterialUsage(model), materialTexturesOnly: false);

    private static PmxTextureDependencyReport InspectDependencies(PmxModel model, string? sourceModelDirectory,
        PmxTextureSlotUsage[] usageByIndex, bool materialTexturesOnly)
    {
        string? normalizedSourceDir = string.IsNullOrWhiteSpace(sourceModelDirectory)
            ? null
            : PmxStructureEditValidation.NormalizeComparablePath(sourceModelDirectory);

        int count = materialTexturesOnly ? usageByIndex.Count(usage => usage != PmxTextureSlotUsage.None) : model.Textures.Count;
        var items = new PmxTextureDependencyItem[count];
        int next = 0;
        for (int i = 0; i < model.Textures.Count; i++)
        {
            string rawReference = model.Textures[i] ?? string.Empty;
            PmxTextureSlotUsage usage = usageByIndex[i];
            if (materialTexturesOnly && usage == PmxTextureSlotUsage.None) continue;

            if (!PmxMaterialEditPatch.IsSafeRelativeTexturePath(rawReference))
            {
                items[next++] = new PmxTextureDependencyItem(
                    i,
                    rawReference,
                    usage,
                    PmxTextureDependencyStatus.InvalidPath,
                    null,
                    $"Texture[{i}] reference '{rawReference}' is not a safe model-relative path.");
                continue;
            }

            if (normalizedSourceDir is null)
            {
                items[next++] = new PmxTextureDependencyItem(
                    i,
                    rawReference,
                    usage,
                    PmxTextureDependencyStatus.UnresolvedNoSourceDirectory,
                    null,
                    $"Texture[{i}] reference '{rawReference}' could not be checked because no source model directory was provided.");
                continue;
            }

            string? resolvedPath;
            try
            {
                resolvedPath = PmxStructureEditValidation.TryResolveRelativeTexturePath(normalizedSourceDir, rawReference);
            }
            catch (Exception error) when (error is ArgumentException or IOException or PathTooLongException or NotSupportedException)
            {
                resolvedPath = null;
            }

            if (resolvedPath is null)
            {
                items[next++] = new PmxTextureDependencyItem(
                    i,
                    rawReference,
                    usage,
                    PmxTextureDependencyStatus.InvalidPath,
                    null,
                    $"Texture[{i}] reference '{rawReference}' resolves outside the source model directory.");
                continue;
            }

            if (File.Exists(resolvedPath))
            {
                items[next++] = new PmxTextureDependencyItem(
                    i,
                    rawReference,
                    usage,
                    PmxTextureDependencyStatus.Present,
                    resolvedPath,
                    null);
            }
            else
            {
                items[next++] = new PmxTextureDependencyItem(
                    i,
                    rawReference,
                    usage,
                    PmxTextureDependencyStatus.Missing,
                    resolvedPath,
                    $"Texture[{i}] dependency '{rawReference}' was not found in the source model directory.");
            }
        }

        return new PmxTextureDependencyReport(items);
    }

    public static PmxCharacterExportResult Export(
        PmxModel model,
        string outputPath,
        PmxCharacterExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        cancellationToken.ThrowIfCancellationRequested();

        options ??= new PmxCharacterExportOptions();
        string fullOutputPath = NormalizeFilePath(outputPath, nameof(outputPath));
        if (!Path.GetExtension(fullOutputPath).Equals(".pmx", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Export destination must use the .pmx file extension.", nameof(outputPath));
        if (Directory.Exists(fullOutputPath))
            throw new ArgumentException("Export destination cannot be an existing directory.", nameof(outputPath));

        string outputDirectory = Path.GetDirectoryName(fullOutputPath)
            ?? throw new ArgumentException("Export destination must include a valid parent directory.", nameof(outputPath));

        HashSet<string> protectedPaths = BuildProtectedPathSet(options.ProtectedSourcePaths);
        EnsureNotProtected(fullOutputPath, protectedPaths, "export destination");

        if (!options.AllowOverwriteExistingOutput && File.Exists(fullOutputPath))
            throw new IOException("Export destination already exists and overwriting existing output is disabled.");

        var usage = MaterialUsage(model);
        if (options.MaterialTexturesOnly)
            model = RemapMaterialTextures(model, usage, static name => name);
        var dependencyReport = InspectDependencies(model, options.SourceModelDirectory, usage, options.MaterialTexturesOnly);
        if (options.FailOnMissingDependencies && (dependencyReport.HasMissingOrInvalid || dependencyReport.UnresolvedDependencies.Count > 0))
        {
            throw new InvalidOperationException(
                $"PMX export aborted due to {dependencyReport.MissingDependencies.Count} missing, " +
                $"{dependencyReport.InvalidDependencies.Count} invalid, and " +
                $"{dependencyReport.UnresolvedDependencies.Count} unresolved texture dependency entries.");
        }

        string? normalizedSourceDirectory = string.IsNullOrWhiteSpace(options.SourceModelDirectory)
            ? null
            : PmxStructureEditValidation.NormalizeComparablePath(options.SourceModelDirectory);

        List<TextureCopyPlanEntry> copyPlan = options.CopyDependencies
            ? BuildTextureCopyPlan(dependencyReport, normalizedSourceDirectory, outputDirectory, fullOutputPath, protectedPaths, options.AllowOverwriteExistingOutput, cancellationToken)
            : [];

        PmxWriteOptions writeOptions = options.WriteOptions ?? new PmxWriteOptions();
        PmxReadOptions readBackOptions = options.ReadBackOptions ?? new PmxReadOptions { MaxInputBytes = writeOptions.MaxOutputBytes };

        Directory.CreateDirectory(outputDirectory);
        string stagingPath = Path.Combine(
            outputDirectory,
            Path.GetFileName(fullOutputPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");

        long bytesWritten;
        string outputSha256;
        var copiedRelativePaths = new List<string>(copyPlan.Count);
        var stagedTextures = new List<StagedTextureCopy>(copyPlan.Count);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (var outputStream = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, HashBufferSize))
            {
                PmxWriter.Write(outputStream, model, writeOptions);
                outputStream.Flush(flushToDisk: true);
                bytesWritten = outputStream.Length;
            }

            cancellationToken.ThrowIfCancellationRequested();
            outputSha256 = ComputeFileSha256(stagingPath, cancellationToken);

            PmxModel readBackModel = PmxReader.Read(stagingPath, readBackOptions);
            VerifyReadBack(model, readBackModel);

            // Stage and verify all dependency textures before committing any output file.
            foreach (TextureCopyPlanEntry entry in copyPlan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entry.NeedsWrite)
                    continue;

                string textureStagingPath = StageFileCopy(
                    entry.RelativePath,
                    entry.SourcePath,
                    normalizedSourceDirectory!,
                    entry.DestinationPath,
                    outputDirectory,
                    entry.SourceSha256,
                    protectedPaths,
                    cancellationToken);
                stagedTextures.Add(new StagedTextureCopy(entry.RelativePath, textureStagingPath, entry.DestinationPath));
            }

            foreach (StagedTextureCopy staged in stagedTextures)
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureWithinDirectoryBoundary(staged.StagingPath, outputDirectory, $"staged dependency texture '{staged.RelativePath}'");
                EnsureWithinDirectoryBoundary(staged.DestinationPath, outputDirectory, $"dependency texture destination '{staged.RelativePath}'");
                EnsureNotProtected(staged.DestinationPath, protectedPaths, "dependency texture destination");
                if (IsSameCanonicalPath(staged.DestinationPath, fullOutputPath))
                    throw new InvalidOperationException($"Texture dependency '{staged.RelativePath}' maps to the same path as the export .pmx output file.");
                if (!options.AllowOverwriteExistingOutput && File.Exists(staged.DestinationPath))
                    throw new IOException($"Destination texture '{staged.RelativePath}' appeared during export and overwriting existing output is disabled.");

                File.Move(staged.StagingPath, staged.DestinationPath, overwrite: options.AllowOverwriteExistingOutput);
                copiedRelativePaths.Add(staged.RelativePath);
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsureNotProtected(fullOutputPath, protectedPaths, "export destination");
            if (!options.AllowOverwriteExistingOutput && File.Exists(fullOutputPath))
                throw new IOException("Export destination appeared during export and overwriting existing output is disabled.");

            File.Move(stagingPath, fullOutputPath, overwrite: options.AllowOverwriteExistingOutput);
        }
        finally
        {
            for (int i = 0; i < stagedTextures.Count; i++)
                TryDeleteTempFile(stagedTextures[i].StagingPath);

            TryDeleteTempFile(stagingPath);
        }

        return new PmxCharacterExportResult(
            fullOutputPath,
            bytesWritten,
            outputSha256,
            ReadBackVerified: true,
            dependencyReport,
            Array.AsReadOnly(copiedRelativePaths.ToArray()));
    }

    private static void MarkUsage(PmxTextureSlotUsage[] usageByIndex, int textureIndex, PmxTextureSlotUsage usage)
    {
        if (textureIndex >= 0 && textureIndex < usageByIndex.Length)
            usageByIndex[textureIndex] |= usage;
    }

    private static string NormalizeFilePath(string path, string paramName)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("File path cannot be null or whitespace.", paramName);
        if (path.EndsWith('/') || path.EndsWith('\\'))
            throw new ArgumentException("File path cannot end with a directory separator.", paramName);

        return PmxStructureEditValidation.NormalizeComparablePath(path);
    }

    private static HashSet<string> BuildProtectedPathSet(IReadOnlyList<string>? protectedSourcePaths)
    {
        var protectedSet = new HashSet<string>(PmxStructureEditValidation.CanonicalPathComparer);
        if (protectedSourcePaths is null)
            return protectedSet;

        for (int i = 0; i < protectedSourcePaths.Count; i++)
        {
            string entry = protectedSourcePaths[i];
            if (string.IsNullOrWhiteSpace(entry))
                continue;

            string normalized = PmxStructureEditValidation.NormalizeComparablePath(entry);
            protectedSet.Add(normalized);
            string? resolved = TryResolveFinalTarget(normalized);
            if (resolved is not null)
                protectedSet.Add(resolved);
        }

        return protectedSet;
    }

    private static void EnsureNotProtected(string candidatePath, HashSet<string> protectedPaths, string role)
    {
        if (protectedPaths.Count == 0)
            return;

        string normalizedCandidate = PmxStructureEditValidation.NormalizeComparablePath(candidatePath);
        if (protectedPaths.Contains(normalizedCandidate))
        {
            throw new InvalidOperationException(
                $"Refusing to overwrite protected source file at {role}. Choose a new output path instead.");
        }

        string? resolvedTarget = TryResolveFinalTarget(normalizedCandidate);
        if (resolvedTarget is not null && protectedPaths.Contains(resolvedTarget))
        {
            throw new InvalidOperationException(
                $"Refusing to overwrite protected source file resolved from {role}. Choose a new output path instead.");
        }
    }

    private static void EnsureWithinDirectoryBoundary(string candidatePath, string baseDirectory, string role)
    {
        string canonicalBase = PmxStructureEditValidation.ResolveCanonicalPath(baseDirectory);
        string canonicalPrefix = PmxStructureEditValidation.EnsureDirectoryPrefix(canonicalBase);
        string canonicalCandidate = PmxStructureEditValidation.ResolveCanonicalPath(candidatePath);
        if (!PmxStructureEditValidation.IsStrictlyWithinDirectory(canonicalCandidate, canonicalPrefix))
        {
            throw new InvalidOperationException(
                $"Refusing to access {role} because its canonical target escapes the allowed directory boundary.");
        }
    }

    private static string? TryResolveFinalTarget(string fullPath)
    {
        string normalized = PmxStructureEditValidation.NormalizeComparablePath(fullPath);
        string canonical = PmxStructureEditValidation.ResolveCanonicalPath(normalized);
        return string.Equals(canonical, normalized, PmxStructureEditValidation.CanonicalPathComparison) ? null : canonical;
    }

    private static bool IsSameCanonicalPath(string left, string right)
    {
        string canonicalLeft = PmxStructureEditValidation.ResolveCanonicalPath(left);
        string canonicalRight = PmxStructureEditValidation.ResolveCanonicalPath(right);
        return string.Equals(canonicalLeft, canonicalRight, PmxStructureEditValidation.CanonicalPathComparison);
    }

    private static List<TextureCopyPlanEntry> BuildTextureCopyPlan(
        PmxTextureDependencyReport report,
        string? sourceModelDirectory,
        string outputDirectory,
        string fullOutputPath,
        HashSet<string> protectedPaths,
        bool allowOverwriteExistingOutput,
        CancellationToken cancellationToken)
    {
        var plannedByDestination = new Dictionary<string, TextureCopyPlanEntry>(PmxStructureEditValidation.CanonicalPathComparer);
        var plan = new List<TextureCopyPlanEntry>();

        foreach (PmxTextureDependencyItem item in report.Dependencies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item.Status != PmxTextureDependencyStatus.Present || item.ResolvedSourcePath is null)
                continue;

            if (sourceModelDirectory is null)
                throw new InvalidOperationException($"Texture dependency '{item.RawReference}' cannot be copied without a source model directory.");

            EnsureWithinDirectoryBoundary(item.ResolvedSourcePath, sourceModelDirectory, $"source dependency texture '{item.RawReference}'");

            string? resolvedDestination = PmxStructureEditValidation.TryResolveRelativeTexturePath(outputDirectory, item.RawReference);
            if (resolvedDestination is null)
                throw new InvalidOperationException($"Texture dependency '{item.RawReference}' cannot be mapped safely inside the export directory.");

            string destinationPath = PmxStructureEditValidation.NormalizeComparablePath(resolvedDestination);
            EnsureWithinDirectoryBoundary(destinationPath, outputDirectory, $"dependency texture destination '{item.RawReference}'");

            if (IsSameCanonicalPath(destinationPath, fullOutputPath))
            {
                throw new InvalidOperationException(
                    $"Texture dependency '{item.RawReference}' maps to the same path as the export .pmx output file.");
            }

            string canonicalDestination = PmxStructureEditValidation.ResolveCanonicalPath(destinationPath);
            string sourceSha256 = ComputeFileSha256(item.ResolvedSourcePath, cancellationToken);
            if (plannedByDestination.TryGetValue(canonicalDestination, out TextureCopyPlanEntry? existingPlan))
            {
                if (!string.Equals(existingPlan.SourceSha256, sourceSha256, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Texture dependency collision: '{item.RawReference}' and '{existingPlan.RelativePath}' map to the same output file with different contents.");
                }
                continue;
            }

            if (IsSameCanonicalPath(item.ResolvedSourcePath, destinationPath))
            {
                var skippedSameFile = new TextureCopyPlanEntry(item.RawReference, item.ResolvedSourcePath, destinationPath, sourceSha256, NeedsWrite: false);
                plannedByDestination.Add(canonicalDestination, skippedSameFile);
                plan.Add(skippedSameFile);
                continue;
            }

            EnsureNotProtected(destinationPath, protectedPaths, $"dependency texture '{item.RawReference}'");

            bool needsWrite = true;
            if (File.Exists(destinationPath))
            {
                string existingDestSha256 = ComputeFileSha256(destinationPath, cancellationToken);
                if (string.Equals(existingDestSha256, sourceSha256, StringComparison.Ordinal))
                {
                    needsWrite = false;
                }
                else if (!allowOverwriteExistingOutput)
                {
                    throw new InvalidOperationException(
                        $"Destination texture '{item.RawReference}' already exists with different content and overwriting existing output is disabled.");
                }
            }

            var entry = new TextureCopyPlanEntry(item.RawReference, item.ResolvedSourcePath, destinationPath, sourceSha256, needsWrite);
            plannedByDestination.Add(canonicalDestination, entry);
            plan.Add(entry);
        }

        return plan;
    }

    private static string StageFileCopy(
        string relativePath,
        string sourcePath,
        string sourceDirectory,
        string destinationPath,
        string outputDirectory,
        string expectedSha256,
        HashSet<string> protectedPaths,
        CancellationToken cancellationToken)
    {
        EnsureWithinDirectoryBoundary(sourcePath, sourceDirectory, $"source dependency texture '{relativePath}'");
        EnsureWithinDirectoryBoundary(destinationPath, outputDirectory, $"dependency texture destination '{relativePath}'");
        EnsureNotProtected(destinationPath, protectedPaths, "dependency texture destination");

        string parentDir = Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException("Dependency texture destination has no parent directory.");
        Directory.CreateDirectory(parentDir);

        string stagingPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        EnsureWithinDirectoryBoundary(stagingPath, outputDirectory, $"staged dependency texture '{relativePath}'");
        try
        {
            using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, HashBufferSize))
            using (var output = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, HashBufferSize))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = new byte[HashBufferSize];
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = input.Read(buffer, 0, buffer.Length);
                    if (count == 0)
                        break;
                    hash.AppendData(buffer, 0, count);
                    output.Write(buffer, 0, count);
                }

                output.Flush(flushToDisk: true);
                string copiedSha256 = Convert.ToHexStringLower(hash.GetHashAndReset());
                if (!string.Equals(copiedSha256, expectedSha256, StringComparison.Ordinal))
                    throw new IOException("Source texture changed while copying; staged copy aborted.");
            }

            return stagingPath;
        }
        catch
        {
            TryDeleteTempFile(stagingPath);
            throw;
        }
    }

    private static void TryDeleteTempFile(string path)
    {
        if (!File.Exists(path))
            return;

        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string ComputeFileSha256(string path, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, HashBufferSize);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[HashBufferSize];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count = stream.Read(buffer, 0, buffer.Length);
            if (count == 0)
                break;
            hash.AppendData(buffer, 0, count);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>
    /// Verifies that a read-back <see cref="PmxModel"/> matches the exported model across header fields,
    /// model metadata, all 10 section counts, and field-by-field values for textures, faces, materials,
    /// material morph offsets, and soft-body material bindings (remaining sections are verified by count).
    /// </summary>
    public static void VerifyReadBack(PmxModel expected, PmxModel actual)
    {
        ValidateReadBackModel(expected, nameof(expected));
        ValidateReadBackModel(actual, nameof(actual));

        if (!FloatEquals(expected.Header.Version, actual.Header.Version)
            || expected.Header.HeaderDataSize != actual.Header.HeaderDataSize
            || expected.Header.TextEncoding != actual.Header.TextEncoding
            || expected.Header.AdditionalUvCount != actual.Header.AdditionalUvCount
            || expected.Header.VertexIndexSize != actual.Header.VertexIndexSize
            || expected.Header.TextureIndexSize != actual.Header.TextureIndexSize
            || expected.Header.MaterialIndexSize != actual.Header.MaterialIndexSize
            || expected.Header.BoneIndexSize != actual.Header.BoneIndexSize
            || expected.Header.MorphIndexSize != actual.Header.MorphIndexSize
            || expected.Header.RigidBodyIndexSize != actual.Header.RigidBodyIndexSize)
        {
            throw new InvalidDataException("PMX read-back verification failed: header mismatch.");
        }

        if (!string.Equals(expected.Name, actual.Name, StringComparison.Ordinal)
            || !string.Equals(expected.EnglishName, actual.EnglishName, StringComparison.Ordinal)
            || !string.Equals(expected.Comment, actual.Comment, StringComparison.Ordinal)
            || !string.Equals(expected.EnglishComment, actual.EnglishComment, StringComparison.Ordinal))
        {
            throw new InvalidDataException("PMX read-back verification failed: model metadata mismatch.");
        }

        if (expected.Vertices.Count != actual.Vertices.Count
            || expected.Faces.Count != actual.Faces.Count
            || expected.Textures.Count != actual.Textures.Count
            || expected.Materials.Count != actual.Materials.Count
            || expected.Bones.Count != actual.Bones.Count
            || expected.Morphs.Count != actual.Morphs.Count
            || expected.DisplayFrames.Count != actual.DisplayFrames.Count
            || expected.RigidBodies.Count != actual.RigidBodies.Count
            || expected.Joints.Count != actual.Joints.Count
            || expected.SoftBodies.Count != actual.SoftBodies.Count)
        {
            throw new InvalidDataException("PMX read-back verification failed: section count mismatch.");
        }

        for (int i = 0; i < expected.Textures.Count; i++)
        {
            if (!string.Equals(expected.Textures[i], actual.Textures[i], StringComparison.Ordinal))
                throw new InvalidDataException($"PMX read-back verification failed: textures[{i}] mismatch.");
        }

        for (int i = 0; i < expected.Faces.Count; i++)
        {
            if (expected.Faces[i] != actual.Faces[i])
                throw new InvalidDataException($"PMX read-back verification failed: faces[{i}] mismatch.");
        }

        for (int i = 0; i < expected.Materials.Count; i++)
        {
            PmxMaterial e = expected.Materials[i]
                ?? throw new ArgumentException($"expected.Materials[{i}] cannot be null.", nameof(expected));
            PmxMaterial a = actual.Materials[i]
                ?? throw new ArgumentException($"actual.Materials[{i}] cannot be null.", nameof(actual));
            if (!string.Equals(e.Name, a.Name, StringComparison.Ordinal)
                || !string.Equals(e.EnglishName, a.EnglishName, StringComparison.Ordinal)
                || !Vector4Equals(e.Diffuse, a.Diffuse)
                || !Vector3Equals(e.Specular, a.Specular)
                || !FloatEquals(e.SpecularPower, a.SpecularPower)
                || !Vector3Equals(e.Ambient, a.Ambient)
                || e.DrawMode != a.DrawMode
                || !Vector4Equals(e.EdgeColor, a.EdgeColor)
                || !FloatEquals(e.EdgeSize, a.EdgeSize)
                || e.TextureIndex != a.TextureIndex
                || e.SphereTextureIndex != a.SphereTextureIndex
                || e.SphereMode != a.SphereMode
                || e.ToonMode != a.ToonMode
                || e.ToonTextureIndex != a.ToonTextureIndex
                || !string.Equals(e.Memo, a.Memo, StringComparison.Ordinal)
                || e.FaceVertexCount != a.FaceVertexCount)
            {
                throw new InvalidDataException($"PMX read-back verification failed: materials[{i}] mismatch.");
            }
        }

        for (int i = 0; i < expected.Morphs.Count; i++)
        {
            PmxMorph e = expected.Morphs[i]
                ?? throw new ArgumentException($"expected.Morphs[{i}] cannot be null.", nameof(expected));
            PmxMorph a = actual.Morphs[i]
                ?? throw new ArgumentException($"actual.Morphs[{i}] cannot be null.", nameof(actual));
            if (e.MaterialOffsets is null)
                throw new ArgumentException($"expected.Morphs[{i}].MaterialOffsets cannot be null.", nameof(expected));
            if (a.MaterialOffsets is null)
                throw new ArgumentException($"actual.Morphs[{i}].MaterialOffsets cannot be null.", nameof(actual));
            if (!string.Equals(e.Name, a.Name, StringComparison.Ordinal)
                || e.Type != a.Type
                || e.MaterialOffsets.Count != a.MaterialOffsets.Count)
            {
                throw new InvalidDataException($"PMX read-back verification failed: morphs[{i}] mismatch.");
            }

            for (int j = 0; j < e.MaterialOffsets.Count; j++)
            {
                if (!MaterialOffsetEquals(e.MaterialOffsets[j], a.MaterialOffsets[j]))
                    throw new InvalidDataException($"PMX read-back verification failed: morphs[{i}].materialOffsets[{j}] mismatch.");
            }
        }

        for (int i = 0; i < expected.SoftBodies.Count; i++)
        {
            PmxSoftBody e = expected.SoftBodies[i]
                ?? throw new ArgumentException($"expected.SoftBodies[{i}] cannot be null.", nameof(expected));
            PmxSoftBody a = actual.SoftBodies[i]
                ?? throw new ArgumentException($"actual.SoftBodies[{i}] cannot be null.", nameof(actual));
            if (!string.Equals(e.Name, a.Name, StringComparison.Ordinal)
                || e.MaterialIndex != a.MaterialIndex)
            {
                throw new InvalidDataException($"PMX read-back verification failed: softBodies[{i}] mismatch.");
            }
        }
    }

    private static void ValidateReadBackModel(PmxModel model, string paramName)
    {
        ArgumentNullException.ThrowIfNull(model, paramName);
        if (model.Header is null)
            throw new ArgumentException("PMX model header cannot be null.", paramName);
        if (model.Vertices is null)
            throw new ArgumentException("PMX model vertices cannot be null.", paramName);
        if (model.Faces is null)
            throw new ArgumentException("PMX model faces cannot be null.", paramName);
        if (model.Textures is null)
            throw new ArgumentException("PMX model textures cannot be null.", paramName);
        if (model.Materials is null)
            throw new ArgumentException("PMX model materials cannot be null.", paramName);
        if (model.Bones is null)
            throw new ArgumentException("PMX model bones cannot be null.", paramName);
        if (model.Morphs is null)
            throw new ArgumentException("PMX model morphs cannot be null.", paramName);
        if (model.DisplayFrames is null)
            throw new ArgumentException("PMX model display frames cannot be null.", paramName);
        if (model.RigidBodies is null)
            throw new ArgumentException("PMX model rigid bodies cannot be null.", paramName);
        if (model.Joints is null)
            throw new ArgumentException("PMX model joints cannot be null.", paramName);
        if (model.SoftBodies is null)
            throw new ArgumentException("PMX model soft bodies cannot be null.", paramName);
    }

    private static bool FloatEquals(float left, float right)
        => (float.IsNaN(left) && float.IsNaN(right)) || left == right;

    private static bool Vector3Equals(Vector3 left, Vector3 right)
        => FloatEquals(left.X, right.X)
        && FloatEquals(left.Y, right.Y)
        && FloatEquals(left.Z, right.Z);

    private static bool Vector4Equals(Vector4 left, Vector4 right)
        => FloatEquals(left.X, right.X)
        && FloatEquals(left.Y, right.Y)
        && FloatEquals(left.Z, right.Z)
        && FloatEquals(left.W, right.W);

    private static bool MaterialOffsetEquals(PmxMorph.MaterialOffset left, PmxMorph.MaterialOffset right)
        => left.MaterialIndex == right.MaterialIndex
        && left.Operation == right.Operation
        && Vector4Equals(left.Diffuse, right.Diffuse)
        && Vector3Equals(left.Specular, right.Specular)
        && FloatEquals(left.SpecularPower, right.SpecularPower)
        && Vector3Equals(left.Ambient, right.Ambient)
        && Vector4Equals(left.EdgeColor, right.EdgeColor)
        && FloatEquals(left.EdgeSize, right.EdgeSize)
        && Vector4Equals(left.TextureFactor, right.TextureFactor)
        && Vector4Equals(left.SphereTextureFactor, right.SphereTextureFactor)
        && Vector4Equals(left.ToonTextureFactor, right.ToonTextureFactor);

    private sealed record TextureCopyPlanEntry(
        string RelativePath,
        string SourcePath,
        string DestinationPath,
        string SourceSha256,
        bool NeedsWrite);

    private sealed record StagedTextureCopy(
        string RelativePath,
        string StagingPath,
        string DestinationPath);
}
