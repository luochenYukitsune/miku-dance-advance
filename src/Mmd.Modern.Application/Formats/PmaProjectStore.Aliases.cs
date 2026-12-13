using System.Text.Json;

namespace Mmd.Modern.Application;

public static partial class PmaProjectStore
{
    internal sealed class LoadedFiles(FileData[] files)
    {
        public FileData[] All { get; } = files;
        public HashSet<string> TrackPaths { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ModelByFile { get; } = new(StringComparer.Ordinal);
    }

    // An original and the live model can share one extracted file. Material reload can
    // change that file or its textures. Use the freshly captured disk bundle only for
    // changed originals, never just because the current writer would encode them differently.
    internal static Dictionary<string, string> ReloadedOriginals(PmaRetainedState? retained,
        IReadOnlyDictionary<Guid, string> originals, CancellationToken token)
    {
        var changed = new Dictionary<string, string>(StringComparer.Ordinal);
        if (retained is null) return changed;
        // Different actors can share an original while using distinct edited models.
        var candidates = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in retained.Models)
            if (originals.TryGetValue(item.ObjectId, out var current) && current != item.EditedModelPath)
                candidates.TryAdd(item.EditedModelPath, current);
        if (candidates.Count == 0) return changed;
        var originalPaths = retained.Models.Select(item => item.OriginalModelPath).ToHashSet(StringComparer.Ordinal);
        foreach (var file in retained.Files.All)
        {
            token.ThrowIfCancellationRequested();
            if (!retained.Files.ModelByFile.TryGetValue(file.Path, out var model) || !originalPaths.Contains(model)
                || !candidates.TryGetValue(model, out var replacement)) continue;
            using var input = File.OpenRead(Path.Combine(retained.Directory, file.Path));
            if (input.Length != file.Length || Hash(input, token, file.Length) != file.Sha256)
            {
                changed.Add(model, replacement);
                candidates.Remove(model);
                if (candidates.Count == 0) break;
            }
        }
        return changed;
    }

    // Paths are identities even when multiple files share one blob. Only the validated input
    // inventory supplies names and bytes. Never open a path supplied by an extension.
    private static IEnumerable<FileData> RetainedAliases(PmaRetainedState retained, PmaModelVersion[] models,
        PmaSaveData captured, List<FileData> staged, CancellationToken token)
    {
        var output = staged.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var referenced = ReferencedPaths(models, captured, token);
        foreach (var file in retained.Files.All)
        {
            token.ThrowIfCancellationRequested();
            string path = file.Path;
            if (path == "project.mmdscene") continue;
            bool managed = retained.Files.TrackPaths.Contains(path) || path.StartsWith(PmaAdditionalResources.Prefix, StringComparison.Ordinal);
            // A referenced model pins its verified bundle. Other siblings have independent identities.
            retained.Files.ModelByFile.TryGetValue(path, out var model);
            bool pinned = referenced.Contains(path) || (model is not null && referenced.Contains(model));
            if (!pinned && (managed || model is not null)) continue;

            if (output.TryGetValue(path, out var existing))
            {
                if (existing != file)
                    throw new InvalidDataException($"Retained package file conflicts with staged content: {path}");
                continue;
            }
            // Never resurrect media, motion or renderer resources that an edit or format filter removed.
            if (managed)
                throw new InvalidDataException($"A retained package entry still references a removed resource: {path}");
            yield return file;
        }
    }

    private static HashSet<string> ReferencedPaths(PmaModelVersion[] models, PmaSaveData captured, CancellationToken token)
    {
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        // Route originals through the same collision check. Copying their entire directory
        // into the stage could replace a newly generated manifest before comparison.
        foreach (var model in models)
        {
            referenced.Add(model.OriginalSourcePath);
            referenced.Add(model.OriginalModelPath);
        }
        // An extension may be rewritten, renamed or added while retaining a package path.
        // Only the final selection determines which input names must still resolve.
        foreach (var (key, value) in captured.Extensions)
        {
            token.ThrowIfCancellationRequested();
            if (captured.Options.AccessoryPersistence is { } owner && key == owner.ExtensionName)
            {
                // ValidateSelected proved the adapter's replacement bytes. Only its own
                // payload can follow them. Independent references still pin the input.
                var names = new HashSet<string>(StringComparer.Ordinal);
                CollectNames(value, names);
                names.ExceptWith(owner.RequiredResourcePaths.Where(captured.AdditionalResources.ContainsKey));
                referenced.UnionWith(names);
            }
            else CollectNames(value, referenced);
        }
        return referenced;
    }

    private static void CollectNames(JsonElement value, HashSet<string> names)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                names.Add(value.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) CollectNames(item, names);
                break;
            case JsonValueKind.Object:
                foreach (var item in value.EnumerateObject())
                {
                    names.Add(item.Name);
                    CollectNames(item.Value, names);
                }
                break;
        }
    }
}
