// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Immutable;
using System.Text.Json;

namespace Mda.App;

/// <summary>Machine-local workspace layout persistence stored in editor-layout.json,
/// isolated from editor-preferences.json and project archives.</summary>
public sealed record EditorWorkspaceLayoutState
{
    public const int CurrentSchemaVersion = 1;
    private const int MaximumFileBytes = 256 * 1024;

    private static readonly EditorWorkspaceMode[] AllModes =
    [
        EditorWorkspaceMode.Animation,
        EditorWorkspaceMode.ModelEditing,
        EditorWorkspaceMode.SceneAndRendering
    ];

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public EditorWorkspaceMode ActiveWorkspace { get; init; } = EditorWorkspaceMode.Animation;
    public ImmutableDictionary<EditorWorkspaceMode, EditorWorkspacePanelLayout> Workspaces { get; init; } = CreateDefaultMap();

    public static string DefaultPath => Path.Combine(EditorUserDataPaths.Current.ConfigDirectory, "editor-layout.json");

    public static EditorWorkspaceLayoutState Default { get; } = new();

    public EditorWorkspacePanelLayout GetLayout(EditorWorkspaceMode mode)
    {
        var normalizedMode = EditorWorkspacePresets.NormalizeMode(mode);
        return Workspaces.TryGetValue(normalizedMode, out var layout)
            ? EditorWorkspacePresets.Normalize(normalizedMode, layout)
            : EditorWorkspacePresets.GetDefault(normalizedMode);
    }

    public EditorWorkspaceLayoutState WithActiveWorkspace(EditorWorkspaceMode mode)
        => this with { ActiveWorkspace = EditorWorkspacePresets.NormalizeMode(mode) };

    public EditorWorkspaceLayoutState WithWorkspaceLayout(EditorWorkspaceMode mode, EditorWorkspacePanelLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var normalizedMode = EditorWorkspacePresets.NormalizeMode(mode);
        var normalizedLayout = EditorWorkspacePresets.Normalize(normalizedMode, layout);
        return this with { Workspaces = EnsureAllModes(Workspaces).SetItem(normalizedMode, normalizedLayout) };
    }

    public EditorWorkspaceLayoutState ResetWorkspace(EditorWorkspaceMode mode)
    {
        var normalizedMode = EditorWorkspacePresets.NormalizeMode(mode);
        return WithWorkspaceLayout(normalizedMode, EditorWorkspacePresets.GetDefault(normalizedMode));
    }

    public EditorWorkspaceLayoutState Normalize()
    {
        var builder = ImmutableDictionary.CreateBuilder<EditorWorkspaceMode, EditorWorkspacePanelLayout>();
        foreach (var mode in AllModes)
        {
            Workspaces.TryGetValue(mode, out var existing);
            builder[mode] = EditorWorkspacePresets.Normalize(mode, existing);
        }

        return new EditorWorkspaceLayoutState
        {
            SchemaVersion = CurrentSchemaVersion,
            ActiveWorkspace = EditorWorkspacePresets.NormalizeMode(ActiveWorkspace),
            Workspaces = builder.ToImmutable()
        };
    }

    public static EditorWorkspaceLayoutState Load(string? path = null) => Load(out _, path);

    /// <summary>Read-only recovery: malformed or unsupported files remain untouched on disk while defaults are returned.</summary>
    public static EditorWorkspaceLayoutState Load(out string? diagnostic, string? path = null)
    {
        diagnostic = null;
        try
        {
            byte[]? bytes = EditorLocalJsonStorage.ReadBounded(path ?? DefaultPath, MaximumFileBytes);
            if (bytes is null) return Default;
            var snapshot = JsonSerializer.Deserialize<LocalLayoutSnapshot>(bytes, EditorLocalJsonStorage.StrictJsonOptions)
                ?? throw new InvalidDataException(EditorLocalization.Text("设置文件内容为空。"));
            if (snapshot.SchemaVersion != CurrentSchemaVersion)
                throw new NotSupportedException(EditorLocalization.Text("编辑器设置版本不受支持。"));
            if (!TryParseMode(snapshot.ActiveWorkspace, out var activeMode))
                throw new InvalidDataException($"Unknown workspace mode '{snapshot.ActiveWorkspace}'.");

            var builder = ImmutableDictionary.CreateBuilder<EditorWorkspaceMode, EditorWorkspacePanelLayout>();
            foreach (var mode in AllModes)
                builder[mode] = EditorWorkspacePresets.GetDefault(mode);

            if (snapshot.Workspaces is not null)
            {
                foreach (var (key, entry) in snapshot.Workspaces)
                {
                    if (!TryParseMode(key, out var mode))
                        throw new InvalidDataException($"Unknown workspace key '{key}'.");
                    if (entry is null) continue;
                    var preset = EditorWorkspacePresets.GetDefault(mode);
                    var raw = new EditorWorkspacePanelLayout(
                        LeftRailWidth: entry.LeftRailWidth ?? preset.LeftRailWidth,
                        RightRailWidth: entry.RightRailWidth ?? preset.RightRailWidth,
                        OutlineHeight: entry.OutlineHeight ?? preset.OutlineHeight,
                        LeftRailVisible: entry.LeftRailVisible ?? preset.LeftRailVisible,
                        RightRailVisible: entry.RightRailVisible ?? preset.RightRailVisible,
                        AnimationDockExpanded: entry.AnimationDockExpanded ?? preset.AnimationDockExpanded,
                        OutlineVisible: entry.OutlineVisible ?? preset.OutlineVisible);
                    builder[mode] = EditorWorkspacePresets.Normalize(mode, raw);
                }
            }

            return new EditorWorkspaceLayoutState
            {
                SchemaVersion = CurrentSchemaVersion,
                ActiveWorkspace = activeMode,
                Workspaces = builder.ToImmutable()
            };
        }
        catch (Exception error) when (EditorLocalJsonStorage.IsStorageFailure(error))
        {
            System.Diagnostics.Trace.WriteLine(error);
            diagnostic = EditorLocalization.Text("Mda.Text.Workspace.LayoutReadFailed");
            return Default;
        }
    }

    public void Save(string? path = null)
    {
        var normalized = Normalize();
        var workspaceSnapshots = new Dictionary<string, LocalWorkspacePanelSnapshot>(AllModes.Length, StringComparer.Ordinal);
        foreach (var mode in AllModes)
        {
            var layout = normalized.GetLayout(mode);
            workspaceSnapshots[FormatMode(mode)] = new LocalWorkspacePanelSnapshot(
                layout.LeftRailWidth,
                layout.RightRailWidth,
                layout.OutlineHeight,
                layout.LeftRailVisible,
                layout.RightRailVisible,
                layout.AnimationDockExpanded,
                layout.OutlineVisible);
        }

        var snapshot = new LocalLayoutSnapshot(
            CurrentSchemaVersion,
            FormatMode(normalized.ActiveWorkspace),
            workspaceSnapshots);
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, EditorLocalJsonStorage.StrictJsonOptions);
        EditorLocalJsonStorage.WriteAtomic(path ?? DefaultPath, bytes, MaximumFileBytes);
    }

    private static ImmutableDictionary<EditorWorkspaceMode, EditorWorkspacePanelLayout> CreateDefaultMap()
    {
        var builder = ImmutableDictionary.CreateBuilder<EditorWorkspaceMode, EditorWorkspacePanelLayout>();
        foreach (var mode in AllModes)
            builder[mode] = EditorWorkspacePresets.GetDefault(mode);
        return builder.ToImmutable();
    }

    private static ImmutableDictionary<EditorWorkspaceMode, EditorWorkspacePanelLayout> EnsureAllModes(
        ImmutableDictionary<EditorWorkspaceMode, EditorWorkspacePanelLayout>? map)
    {
        if (map is null) return CreateDefaultMap();
        var result = map;
        foreach (var mode in AllModes)
        {
            if (!result.ContainsKey(mode))
                result = result.SetItem(mode, EditorWorkspacePresets.GetDefault(mode));
        }
        return result;
    }

    private static string FormatMode(EditorWorkspaceMode mode) => mode switch
    {
        EditorWorkspaceMode.ModelEditing => "modelEditing",
        EditorWorkspaceMode.SceneAndRendering => "sceneAndRendering",
        _ => "animation"
    };

    private static bool TryParseMode(string? raw, out EditorWorkspaceMode mode)
    {
        if (string.Equals(raw, "animation", StringComparison.OrdinalIgnoreCase))
        {
            mode = EditorWorkspaceMode.Animation;
            return true;
        }
        if (string.Equals(raw, "modelEditing", StringComparison.OrdinalIgnoreCase))
        {
            mode = EditorWorkspaceMode.ModelEditing;
            return true;
        }
        if (string.Equals(raw, "sceneAndRendering", StringComparison.OrdinalIgnoreCase))
        {
            mode = EditorWorkspaceMode.SceneAndRendering;
            return true;
        }
        mode = EditorWorkspaceMode.Animation;
        return false;
    }

    private sealed record LocalLayoutSnapshot(
        int SchemaVersion,
        string ActiveWorkspace,
        Dictionary<string, LocalWorkspacePanelSnapshot>? Workspaces);

    private sealed record LocalWorkspacePanelSnapshot(
        double? LeftRailWidth,
        double? RightRailWidth,
        double? OutlineHeight,
        bool? LeftRailVisible,
        bool? RightRailVisible,
        bool? AnimationDockExpanded,
        bool? OutlineVisible);
}
