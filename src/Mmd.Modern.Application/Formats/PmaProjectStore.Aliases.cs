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

    // Paths are identities even when multiple files share one blob. Only the validated input
    // inventory supplies names and bytes. Never open a path supplied by an extension.
    private static IEnumerable<FileData> RetainedAliases(PmaRetainedState retained, PmaModelVersion[] models,
        IReadOnlyDictionary<string, JsonElement> extensions, List<FileData> staged, CancellationToken token)
    {
        var output = staged.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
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
        foreach (var value in extensions.Values)
        {
            token.ThrowIfCancellationRequested();
            CollectNames(value, referenced);
        }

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
