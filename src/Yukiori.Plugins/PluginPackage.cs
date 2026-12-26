// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

/// <summary>Read-only inventory of one immutable package. No plugin code runs during inspection.</summary>
public sealed class PluginPackage
{
    internal static readonly string Rebuild =
        $"Adapt and recompile the plugin for API {PluginHostInfo.CurrentApiVersion} without shipping a private contracts assembly.";
    private const string RetiredContractName = "Mmd.Modern.Plugins.Contracts";
    private static readonly AssemblyName Contract = typeof(IMdaPlugin).Assembly.GetName();
    public IReadOnlyDictionary<string, string> Files { get; }
    public string Digest { get; }

    private PluginPackage(Dictionary<string, string> files)
    {
        Files = new ReadOnlyDictionary<string, string>(files);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, digest) in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
            hash.AppendData(Convert.FromHexString(digest));
        }
        Digest = Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Build a default-start policy from the file hashes embedded in the host at build time.</summary>
    public static Func<PluginInfo, bool> CreateBundlePolicy(Assembly host, string directory)
    {
        const string prefix = "MDA.Bundle/";
        string root = Path.GetFullPath(directory);
        var pins = host.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(a => a.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(a => a.Key[prefix.Length..], a => a.Value, StringComparer.Ordinal);
        return plugin =>
        {
            if (plugin.Package is not { } package ||
                !PluginPaths.Comparer.Equals(plugin.Directory, Path.Combine(root, plugin.Id))) return false;
            string folder = plugin.Id + "/";
            return package.Files.Count == pins.Keys.Count(k => k.StartsWith(folder, StringComparison.Ordinal)) &&
                package.Files.All(file => pins.TryGetValue(folder + file.Key, out string? expected) && expected == file.Value);
        };
    }

    internal static PluginPackage Inspect(string directory, string entryPath, byte[] manifest, bool providesStyles, CancellationToken token)
    {
        var files = Inventory(directory, entryPath, token, providesStyles);
        if (!files.TryGetValue(PluginManifest.FileName, out var hash) || hash != Convert.ToHexString(SHA256.HashData(manifest)))
            throw new InvalidDataException("The plugin manifest changed during discovery.");
        if (!files.ContainsKey(Relative(directory, entryPath)))
            throw new InvalidDataException("The plugin entry assembly disappeared during discovery.");
        return new(files);
    }

    private static string Relative(string root, string file) => Path.GetRelativePath(root, file).Replace('\\', '/');

    private static Dictionary<string, string> Inventory(string directory, string? entryPath, CancellationToken token, bool providesStyles = false)
    {
        var files = new Dictionary<string, string>(PluginPaths.Comparer);
        var pending = new Stack<string>();
        pending.Push(directory);
        long bytes = 0;
        int count = 0;
        while (pending.TryPop(out var folder))
        {
            foreach (string item in Directory.EnumerateFileSystemEntries(folder))
            {
                token.ThrowIfCancellationRequested();
                if (++count > PluginPackageInstaller.MaximumEntries)
                    throw new InvalidDataException("Plugin package contains too many entries.");
                string path = PluginPaths.RequireContainedFile(directory, item);
                if (Directory.Exists(path))
                {
                    pending.Push(path);
                    continue;
                }

                using var file = File.OpenRead(path);
                if (file.Length > PluginPackageInstaller.MaximumEntryBytes ||
                    (bytes += file.Length) > PluginPackageInstaller.MaximumExpandedBytes)
                    throw new InvalidDataException("Plugin package exceeds the size limit.");
                if (entryPath is not null)
                    CheckMetadata(file, PluginPaths.Comparer.Equals(path, entryPath), providesStyles);
                file.Position = 0;
                files.Add(Relative(directory, path), Convert.ToHexString(SHA256.HashData(file)));
            }
        }
        return files;
    }

    internal const string StyleMigration = "Modern V1 styles have been retired. Implement IModernV2RenderingStyleDefinition " +
        "and rebuild the style and its dependencies with Yukiori.Plugins.Contracts 4.0.0 (manifest API 3).";
    private static readonly Version PreviousContract = new(3, 0, 0, 0);

    internal static bool AcceptsVersion(AssemblyName definition, Version? requested)
        => requested == definition.Version ||
           (definition.Name == Contract.Name && requested == PreviousContract);

    // Inspect private libraries as well as the entry. A current manifest alone cannot
    // make an assembly compiled against the retired shader interface safe to load.
    private static void CheckStyleContract(MetadataReader metadata, AssemblyReferenceHandle contract,
        Version version, bool declaresStyles)
    {
        if (version == PreviousContract && declaresStyles)
            throw new InvalidDataException(StyleMigration);

        foreach (var handle in metadata.TypeReferences)
        {
            var type = metadata.GetTypeReference(handle);
            if (type.ResolutionScope != contract ||
                !metadata.StringComparer.Equals(type.Namespace, typeof(IMdaPlugin).Namespace!)) continue;
            string name = metadata.GetString(type.Name);
            if (name is "StyleDrawData" or "StyleShaderModule" or "StyleShaderHookMask" or "StyleGeometryRequirements" ||
                (version == PreviousContract && name is nameof(IRenderingStyleProvider) or nameof(RenderingStyleDefinitionBase)
                    or nameof(IRenderingStyleDefinition) or nameof(IModernV2RenderingStyleDefinition)))
                throw new InvalidDataException(StyleMigration);
        }
    }

    private static void CheckMetadata(FileStream file, bool entry, bool providesStyles)
    {
        if (!entry && (file.ReadByte() != 'M' || file.ReadByte() != 'Z')) return;
        file.Position = 0;
        try
        {
            using var image = new PEReader(file, PEStreamOptions.LeaveOpen);
            if (!image.HasMetadata && !entry) return; // Private native library.
            if (!image.HasMetadata) throw new InvalidDataException(Rebuild);
            var metadata = image.GetMetadataReader();
            if (!metadata.IsAssembly) throw new InvalidDataException(Rebuild);
            string definition = metadata.GetString(metadata.GetAssemblyDefinition().Name);
            if (StringComparer.OrdinalIgnoreCase.Equals(definition, Contract.Name) ||
                StringComparer.OrdinalIgnoreCase.Equals(definition, RetiredContractName))
                throw new InvalidDataException(Rebuild);
            bool referencesContract = false;
            foreach (var handle in metadata.AssemblyReferences)
            {
                var reference = metadata.GetAssemblyReference(handle);
                string name = metadata.GetString(reference.Name);
                if (StringComparer.OrdinalIgnoreCase.Equals(name, RetiredContractName))
                    throw new InvalidDataException(Rebuild);
                if (!StringComparer.OrdinalIgnoreCase.Equals(name, Contract.Name)) continue;
                if (referencesContract || !AcceptsVersion(Contract, reference.Version) ||
                    !StringComparer.OrdinalIgnoreCase.Equals(metadata.GetString(reference.Culture), Contract.CultureName) ||
                    reference.Flags != 0 || !metadata.GetBlobBytes(reference.PublicKeyOrToken).SequenceEqual(Contract.GetPublicKeyToken() ?? []))
                    throw new InvalidDataException(Rebuild);
                CheckStyleContract(metadata, handle, reference.Version, entry && providesStyles);
                referencesContract = true;
            }
            if (entry && !referencesContract) throw new InvalidDataException(Rebuild);
        }
        catch (BadImageFormatException)
        {
            if (entry || !IsTextResource(file)) throw new InvalidDataException(Rebuild);
        }
    }

    // An MZ prefix alone can be ordinary text. Keep code paths and malformed binary
    // images fail-closed. A real PE signature contains NULs, even in a renamed file.
    private static bool IsTextResource(FileStream file)
    {
        if (Path.GetExtension(file.Name).ToUpperInvariant() is ".DLL" or ".EXE" or ".NETMODULE" or ".WINMD")
            return false;

        file.Position = 0;
        using var reader = new StreamReader(file, new UTF8Encoding(false, true),
            detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        Span<char> buffer = stackalloc char[1024];
        try
        {
            int count;
            while ((count = reader.Read(buffer)) > 0)
                foreach (char c in buffer[..count])
                    if (char.IsControl(c) && c is not ('\r' or '\n' or '\t')) return false;
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    internal void Verify(string root, CancellationToken token)
    {
        var actual = Inventory(root, null, token);
        if (actual.Count != Files.Count || Files.Any(pair => !actual.TryGetValue(pair.Key, out var value) || value != pair.Value))
            throw new InvalidDataException("The plugin manifest or package changed after discovery. Refresh before enabling it.");
    }

    // Revalidate lazy private loads as well as the entry. Keep the file read-locked through the OS load.
    internal FileStream OpenVerified(string directory, string path)
    {
        path = PluginPaths.RequireContainedFile(directory, path);
        var file = File.OpenRead(path);
        try
        {
            if (!Files.TryGetValue(Relative(directory, path), out var digest) ||
                file.Length > PluginPackageInstaller.MaximumEntryBytes || digest != Convert.ToHexString(SHA256.HashData(file)))
                throw new InvalidDataException("Plugin dependency changed after discovery.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}
