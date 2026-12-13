using System.Text.Json;

namespace Mmd.Modern.Application;

public static partial class PmaProjectStore
{
    internal sealed class LoadedFiles(FileData[] files)
    {
        public FileData[] All { get; } = files;
        public HashSet<string> TrackPaths { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ModelFiles { get; } = new(StringComparer.Ordinal);
    }

    private static string Parent(string path) => path[..(path.LastIndexOf('/') + 1)];

    // Paths are identities even when multiple files share one blob. Only the validated input
    // inventory supplies names and bytes. Never open a path supplied by an extension.
    private static IEnumerable<FileData> RetainedAliases(PmaRetainedState retained,
        IReadOnlyDictionary<string, JsonElement> extensions, List<FileData> staged, CancellationToken token)
    {
        var output = staged.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        // An extension may be rewritten, renamed or added while retaining a package path.
        // Only the final selection determines which input names must still resolve.
        foreach (var value in extensions.Values)
        {
            token.ThrowIfCancellationRequested();
            CollectNames(value, referenced);
        }

        // Retain a referenced model with its local dependencies. Do not classify every
        // sibling as live model data: a portable bundle can contain unbound sidecars.
        var pinnedBundles = retained.Models.SelectMany(m => new[] { m.OriginalModelPath, m.EditedModelPath })
            .Where(referenced.Contains).Select(Parent).Where(parent => parent.Length != 0).ToHashSet(StringComparer.Ordinal);
        foreach (var file in retained.Files.All)
        {
            token.ThrowIfCancellationRequested();
            string path = file.Path;
            if (path == "project.mmdscene") continue;
            bool managed = retained.Files.TrackPaths.Contains(path) || path.StartsWith(PmaAdditionalResources.Prefix, StringComparison.Ordinal);
            bool pinned = referenced.Contains(path) || pinnedBundles.Contains(Parent(path));
            if (!pinned && (managed || retained.Files.ModelFiles.Contains(path))) continue;

            if (output.TryGetValue(path, out var existing))
            {
                if (existing != file)
                    throw new InvalidDataException($"Retained package file conflicts with staged content: {path}");
                continue;
            }
            // Never resurrect media, motion or renderer resources that an edit or format filter removed.
            if (managed)
                throw new InvalidDataException($"A retained extension still references a removed resource: {path}");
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
