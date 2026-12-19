// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mda.App;

/// <summary>Machine-local snapshot of recently opened projects and remembered picker directories.</summary>
public sealed record EditorRecentProjectsSnapshot
{
    public const int CurrentSchemaVersion = 1;

    public static EditorRecentProjectsSnapshot Empty { get; } = new();

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public ImmutableArray<string> RecentProjects { get; init; } = [];
    public string? LastProjectDirectory { get; init; }
    public string? LastOpenDirectory { get; init; }
    public string? LastExportDirectory { get; init; }
    public string? LastRelinkDirectory { get; init; }
}

/// <summary>
/// Lightweight machine-local storage (editor-recent.json) for LRU recent projects and file picker
/// directory memory. Independent of EditorPreferences so project/dialog history never couples to preferences UI.
/// </summary>
public sealed class EditorRecentProjectsStore
{
    public const int DefaultMaxRecentProjects = 10;
    public const int CurrentSchemaVersion = EditorRecentProjectsSnapshot.CurrentSchemaVersion;
    private const int MaximumFileBytes = 256 * 1024;
    private const int MaximumPathLength = 32767;

    private static readonly object FileGate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowDuplicateProperties = false,
        MaxDepth = 16
    };

    private readonly object _sync = new();
    private readonly string? _explicitPath;
    private readonly bool _persistToDisk;
    private readonly int _maxRecentProjects;
    private EditorRecentProjectsSnapshot _snapshot = EditorRecentProjectsSnapshot.Empty;
    private bool _loaded;

    public static string DefaultPath => Path.Combine(EditorUserDataPaths.Current.ConfigDirectory, "editor-recent.json");

    public int MaxRecentProjects => _maxRecentProjects;
    public bool PersistsToDisk => _persistToDisk;
    public string StoragePath => _explicitPath ?? DefaultPath;

    public EditorRecentProjectsStore(string? storagePath = null, bool persistToDisk = true, int maxRecentProjects = DefaultMaxRecentProjects)
    {
        if (maxRecentProjects < 1 || maxRecentProjects > 64)
            throw new ArgumentOutOfRangeException(nameof(maxRecentProjects), "Recent project capacity must be between 1 and 64.");
        _explicitPath = string.IsNullOrWhiteSpace(storagePath) ? null : Path.GetFullPath(storagePath);
        _persistToDisk = persistToDisk;
        _maxRecentProjects = maxRecentProjects;
    }

    public EditorRecentProjectsSnapshot Current
    {
        get
        {
            lock (_sync)
            {
                if (!_loaded)
                {
                    _snapshot = LoadCore(out _);
                    _loaded = true;
                }
                return _snapshot;
            }
        }
    }

    public EditorRecentProjectsSnapshot Load() => Load(out _);

    /// <summary>Reads editor-recent.json safely; malformed or unreadable files stay untouched and fall back to empty.</summary>
    public EditorRecentProjectsSnapshot Load(out bool recoveredFromCorruption)
    {
        lock (_sync)
        {
            if (!_persistToDisk)
            {
                recoveredFromCorruption = false;
                _loaded = true;
                return _snapshot;
            }
            _snapshot = LoadCore(out recoveredFromCorruption);
            _loaded = true;
            return _snapshot;
        }
    }

    public EditorRecentProjectsSnapshot RecordProject(string projectPath)
    {
        string? normalized = TryNormalizeFilePath(projectPath);
        if (normalized is null) return Current;
        string? parent = TryNormalizeDirectoryPath(Path.GetDirectoryName(normalized));
        return Mutate(current =>
        {
            var builder = ImmutableArray.CreateBuilder<string>(Math.Min(current.RecentProjects.Length + 1, _maxRecentProjects));
            builder.Add(normalized);
            foreach (string existing in current.RecentProjects)
            {
                if (builder.Count >= _maxRecentProjects) break;
                if (!StringComparer.OrdinalIgnoreCase.Equals(existing, normalized))
                    builder.Add(existing);
            }
            return current with
            {
                SchemaVersion = CurrentSchemaVersion,
                RecentProjects = builder.ToImmutable(),
                LastProjectDirectory = parent ?? current.LastProjectDirectory
            };
        });
    }

    public EditorRecentProjectsSnapshot RemoveProject(string projectPath)
    {
        string? normalized = TryNormalizeFilePath(projectPath);
        if (normalized is null) return Current;
        return Mutate(current =>
        {
            var remaining = current.RecentProjects
                .Where(existing => !StringComparer.OrdinalIgnoreCase.Equals(existing, normalized))
                .ToImmutableArray();
            return remaining.Length == current.RecentProjects.Length
                ? current
                : current with { RecentProjects = remaining };
        });
    }

    public EditorRecentProjectsSnapshot ClearRecentProjects() => Mutate(current =>
        current.RecentProjects.IsEmpty
            ? current
            : current with { RecentProjects = [] });

    public EditorRecentProjectsSnapshot RecordProjectDirectory(string? fileOrDirectoryPath, bool isFilePath = true) =>
        RecordDirectory(fileOrDirectoryPath, isFilePath, static (snapshot, dir) => snapshot with { LastProjectDirectory = dir });

    public EditorRecentProjectsSnapshot RecordOpenDirectory(string? fileOrDirectoryPath, bool isFilePath = true) =>
        RecordDirectory(fileOrDirectoryPath, isFilePath, static (snapshot, dir) => snapshot with { LastOpenDirectory = dir });

    public EditorRecentProjectsSnapshot RecordExportDirectory(string? fileOrDirectoryPath, bool isFilePath = true) =>
        RecordDirectory(fileOrDirectoryPath, isFilePath, static (snapshot, dir) => snapshot with { LastExportDirectory = dir });

    public EditorRecentProjectsSnapshot RecordRelinkDirectory(string? fileOrDirectoryPath, bool isFilePath = true) =>
        RecordDirectory(fileOrDirectoryPath, isFilePath, static (snapshot, dir) => snapshot with { LastRelinkDirectory = dir });

    public void Save(EditorRecentProjectsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var sanitized = Sanitize(snapshot);
        lock (_sync)
        {
            _snapshot = sanitized;
            _loaded = true;
            if (!_persistToDisk) return;
            var payload = new StoredSnapshot(
                CurrentSchemaVersion,
                sanitized.RecentProjects.ToList(),
                sanitized.LastProjectDirectory,
                sanitized.LastOpenDirectory,
                sanitized.LastExportDirectory,
                sanitized.LastRelinkDirectory);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            WriteAtomic(StoragePath, bytes);
        }
    }

    internal static string? TryNormalizeFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaximumPathLength || path.Any(char.IsControl)
            || !Path.IsPathFullyQualified(path))
            return null;
        try
        {
            string full = Path.GetFullPath(path.Trim());
            if (string.IsNullOrEmpty(Path.GetFileName(full))) return null;
            return full;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    internal static string? TryNormalizeDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > MaximumPathLength || path.Any(char.IsControl)
            || !Path.IsPathFullyQualified(path))
            return null;
        try
        {
            string full = Path.GetFullPath(path.Trim());
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private EditorRecentProjectsSnapshot RecordDirectory(
        string? fileOrDirectoryPath,
        bool isFilePath,
        Func<EditorRecentProjectsSnapshot, string, EditorRecentProjectsSnapshot> updater)
    {
        string? candidate = isFilePath
            ? EditorFilePickerHelpers.GetParentDirectory(fileOrDirectoryPath)
            : TryNormalizeDirectoryPath(fileOrDirectoryPath);
        if (candidate is null) return Current;
        return Mutate(current => updater(current, candidate));
    }

    private EditorRecentProjectsSnapshot Mutate(Func<EditorRecentProjectsSnapshot, EditorRecentProjectsSnapshot> update)
    {
        lock (_sync)
        {
            EditorRecentProjectsSnapshot baseline = _persistToDisk
                ? LoadCore(out _)
                : _snapshot;
            EditorRecentProjectsSnapshot updated = Sanitize(update(baseline));
            _snapshot = updated;
            _loaded = true;
            if (_persistToDisk && !SnapshotEquals(baseline, updated))
                TrySaveCore(updated);
            return updated;
        }
    }

    private EditorRecentProjectsSnapshot LoadCore(out bool recoveredFromCorruption)
    {
        recoveredFromCorruption = false;
        if (!_persistToDisk) return _snapshot;
        try
        {
            byte[]? bytes = ReadBounded(StoragePath);
            if (bytes is null) return EditorRecentProjectsSnapshot.Empty;
            var stored = JsonSerializer.Deserialize<StoredSnapshot>(bytes, JsonOptions);
            if (stored is null || stored.SchemaVersion != CurrentSchemaVersion)
            {
                recoveredFromCorruption = true;
                return EditorRecentProjectsSnapshot.Empty;
            }
            return Sanitize(new EditorRecentProjectsSnapshot
            {
                SchemaVersion = CurrentSchemaVersion,
                RecentProjects = stored.RecentProjects is null ? [] : [.. stored.RecentProjects],
                LastProjectDirectory = stored.LastProjectDirectory,
                LastOpenDirectory = stored.LastOpenDirectory,
                LastExportDirectory = stored.LastExportDirectory,
                LastRelinkDirectory = stored.LastRelinkDirectory
            });
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            recoveredFromCorruption = true;
            return EditorRecentProjectsSnapshot.Empty;
        }
    }

    private void TrySaveCore(EditorRecentProjectsSnapshot snapshot)
    {
        try
        {
            var payload = new StoredSnapshot(
                CurrentSchemaVersion,
                snapshot.RecentProjects.ToList(),
                snapshot.LastProjectDirectory,
                snapshot.LastOpenDirectory,
                snapshot.LastExportDirectory,
                snapshot.LastRelinkDirectory);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            WriteAtomic(StoragePath, bytes);
        }
        catch (Exception error) when (IsStorageFailure(error))
        {
            System.Diagnostics.Trace.WriteLine("Failed to persist editor-recent.json: " + error.Message);
        }
    }

    private EditorRecentProjectsSnapshot Sanitize(EditorRecentProjectsSnapshot snapshot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var builder = ImmutableArray.CreateBuilder<string>();
        if (!snapshot.RecentProjects.IsDefaultOrEmpty)
        {
            foreach (string raw in snapshot.RecentProjects)
            {
                if (builder.Count >= _maxRecentProjects) break;
                string? normalized = TryNormalizeFilePath(raw);
                if (normalized is not null && seen.Add(normalized))
                    builder.Add(normalized);
            }
        }
        return new EditorRecentProjectsSnapshot
        {
            SchemaVersion = CurrentSchemaVersion,
            RecentProjects = builder.ToImmutable(),
            LastProjectDirectory = TryNormalizeDirectoryPath(snapshot.LastProjectDirectory),
            LastOpenDirectory = TryNormalizeDirectoryPath(snapshot.LastOpenDirectory),
            LastExportDirectory = TryNormalizeDirectoryPath(snapshot.LastExportDirectory),
            LastRelinkDirectory = TryNormalizeDirectoryPath(snapshot.LastRelinkDirectory)
        };
    }

    private static bool SnapshotEquals(EditorRecentProjectsSnapshot left, EditorRecentProjectsSnapshot right) =>
        left.SchemaVersion == right.SchemaVersion
        && left.RecentProjects.SequenceEqual(right.RecentProjects, StringComparer.OrdinalIgnoreCase)
        && StringComparer.OrdinalIgnoreCase.Equals(left.LastProjectDirectory, right.LastProjectDirectory)
        && StringComparer.OrdinalIgnoreCase.Equals(left.LastOpenDirectory, right.LastOpenDirectory)
        && StringComparer.OrdinalIgnoreCase.Equals(left.LastExportDirectory, right.LastExportDirectory)
        && StringComparer.OrdinalIgnoreCase.Equals(left.LastRelinkDirectory, right.LastRelinkDirectory);

    private static byte[]? ReadBounded(string path)
    {
        lock (FileGate)
        {
            try
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length is < 1 or > MaximumFileBytes)
                    throw new InvalidDataException("Recent projects file size is out of bounds.");
                using var buffer = new MemoryStream();
                byte[] block = new byte[8192];
                while (true)
                {
                    int read = input.Read(block, 0, Math.Min(block.Length, MaximumFileBytes + 1 - checked((int)buffer.Length)));
                    if (read == 0) break;
                    buffer.Write(block, 0, read);
                    if (buffer.Length > MaximumFileBytes)
                        throw new InvalidDataException("Recent projects file size is out of bounds.");
                }
                return buffer.ToArray();
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
        }
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        if (bytes.Length is < 1 or > MaximumFileBytes)
            throw new InvalidDataException("Recent projects file size is out of bounds.");
        string destination = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(destination)!;
        lock (FileGate)
        {
            Directory.CreateDirectory(directory);
            string temporary = Path.Combine(directory, "." + Path.GetFileName(destination) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(bytes);
                    output.Flush(flushToDisk: true);
                }
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temporary)) File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsStorageFailure(Exception error) => error is IOException or InvalidDataException
        or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException or OverflowException
        or System.Security.SecurityException;

    private sealed record StoredSnapshot(
        int SchemaVersion,
        List<string>? RecentProjects,
        string? LastProjectDirectory,
        string? LastOpenDirectory,
        string? LastExportDirectory,
        string? LastRelinkDirectory);
}
