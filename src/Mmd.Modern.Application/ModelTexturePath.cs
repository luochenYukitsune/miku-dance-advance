namespace Mmd.Modern.Application;

/// <summary>Resolves a model's texture reference with the current platform's path rules.</summary>
public static class ModelTexturePath
{
    public static bool IsRelative(string reference) =>
        !string.IsNullOrWhiteSpace(reference) && reference[0] is not ('/' or '\\') && !reference.Contains(':');

    /// <summary>Returns the full path inside the model directory, or null for a non-local reference.
    /// Does not check whether a file exists or decode the texture.</summary>
    public static string? Resolve(string modelDirectory, string reference)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        if (!IsRelative(reference)) return null;
        string normalized = reference.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(modelDirectory)) + Path.DirectorySeparatorChar;
        string path = Path.GetFullPath(Path.Combine(folder, normalized));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.StartsWith(folder, comparison) ? path : null;
    }

    // The caller supplies a validated package root (with trailing separator) and model directory.
    // Resolve only the name. Byte access must use the matching entry in the verified inventory.
    internal static string? ResolvePackageMember(string root, string directory, string reference)
    {
        if (OperatingSystem.IsWindows())
        {
            // GetFullPath may query the host to expand DOS short names. Neither '~' nor '+'
            // is a package name character. Masking keeps cancellable segments intact.
            directory = directory.Replace('~', '+');
            reference = reference.Replace('~', '+');
        }
        string? path;
        try { path = Resolve(directory, reference); }
        catch (Exception error) when (error is ArgumentException or PathTooLongException or NotSupportedException)
        {
            // A malformed reference in a legacy backup does not invalidate other slots.
            return null;
        }
        if (path is null || Path.EndsInDirectorySeparator(path)) return null;
        return path[root.Length..].Replace(Path.DirectorySeparatorChar, '/');
    }
}
