using System.Text.Json;

namespace Mmd.Modern.Application;

public static partial class PmaProjectStore
{
    // Paths are identities even when multiple files share one blob. Only the validated input
    // inventory supplies names and bytes. Never open a path supplied by an extension.
    private static IEnumerable<FileData> RetainedAliases(PmaRetainedState retained,
        IReadOnlyDictionary<string, JsonElement> extensions, List<FileData> staged, CancellationToken token)
    {
        var output = staged.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in retained.Extensions)
        {
            token.ThrowIfCancellationRequested();
            if (extensions.TryGetValue(name, out var current) && value.GetRawText() == current.GetRawText())
                CollectNames(value, referenced);
        }

        var models = new HashSet<string>(StringComparer.Ordinal);
        var bundles = new HashSet<string>(StringComparer.Ordinal);
        var pinnedBundles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in retained.Models)
        {
            models.Add(model.OriginalSourcePath);
            foreach (string path in new[] { model.OriginalModelPath, model.EditedModelPath })
            {
                models.Add(path);
                string parent = Parent(path);
                if (parent.Length == 0) continue;
                if (parent.StartsWith("assets/models/", StringComparison.Ordinal)) bundles.Add(parent);
                if (referenced.Contains(path)) pinnedBundles.Add(parent);
            }
        }

        foreach (var file in retained.Files)
        {
            token.ThrowIfCancellationRequested();
            string path = file.Path;
            if (path == "project.mmdscene") continue;
            bool managed = retained.TrackPaths.Contains(path) || path.StartsWith(PmaAdditionalResources.Prefix, StringComparison.Ordinal);
            string parent = Parent(path);
            bool pinned = referenced.Contains(path) || pinnedBundles.Contains(parent);
            if (!pinned && (managed || models.Contains(path) || bundles.Contains(parent))) continue;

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

        static string Parent(string path) => path[..(path.LastIndexOf('/') + 1)];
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
