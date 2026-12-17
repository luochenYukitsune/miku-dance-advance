// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Plugins.Contracts;

/// <summary>Base record for immutable editor lifecycle and workspace events.</summary>
public abstract record PluginEvent(DateTimeOffset TimestampUtc);

public sealed record ProjectOpenedEvent(
    DateTimeOffset TimestampUtc,
    Guid DocumentId,
    string? ProjectPath,
    string EngineMode) : PluginEvent(TimestampUtc);

public sealed record ProjectSavedEvent(
    DateTimeOffset TimestampUtc,
    Guid DocumentId,
    string ProjectPath,
    string EngineMode) : PluginEvent(TimestampUtc);

public sealed record ProjectClosedEvent(
    DateTimeOffset TimestampUtc,
    Guid DocumentId) : PluginEvent(TimestampUtc);

public sealed record SceneChangedEvent(
    DateTimeOffset TimestampUtc,
    Guid DocumentId,
    string ChangeKind,
    Guid? ObjectId = null) : PluginEvent(TimestampUtc);

public sealed record MaterialChangedEvent(
    DateTimeOffset TimestampUtc,
    Guid DocumentId,
    Guid ObjectId,
    int? MaterialIndex = null,
    string? StyleId = null) : PluginEvent(TimestampUtc);

public sealed record LightingChangedEvent(
    DateTimeOffset TimestampUtc,
    Guid DocumentId,
    Guid? LightId = null,
    Guid? GroupId = null) : PluginEvent(TimestampUtc);

public sealed record AnimationChangedEvent(
    DateTimeOffset TimestampUtc,
    Guid DocumentId,
    Guid? ObjectId = null,
    string ChangeKind = "update") : PluginEvent(TimestampUtc);

public sealed record SelectionChangedEvent(
    DateTimeOffset TimestampUtc,
    WorkspaceSelectionSummary Selection) : PluginEvent(TimestampUtc);

public sealed record PlaybackStateChangedEvent(
    DateTimeOffset TimestampUtc,
    bool IsPlaying,
    double CurrentFrame) : PluginEvent(TimestampUtc);

/// <summary>Continuous frame change notification; host coalesces unconsumed frames to the latest frame.</summary>
public sealed record FrameChangedEvent(
    DateTimeOffset TimestampUtc,
    double CurrentFrame,
    uint DurationFrames,
    bool IsPlaying) : PluginEvent(TimestampUtc);

public enum PluginExportStage
{
    Started = 0,
    Completed = 1,
    Failed = 2,
    Canceled = 3
}

public sealed record ExportLifecycleEvent(
    DateTimeOffset TimestampUtc,
    PluginExportStage Stage,
    string? DestinationPath = null,
    long? TotalFrames = null,
    string? ErrorMessage = null) : PluginEvent(TimestampUtc);

/// <summary>Non-blocking ordered event subscription service (<see cref="PluginCapabilities.EditorEvents"/>).</summary>
public interface IPluginEventBus
{
    IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, ValueTask> handler) where TEvent : PluginEvent;

    IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : PluginEvent;
}

/// <summary>Host-managed atomic per-plugin JSON settings storage (<see cref="PluginCapabilities.StorageSettings"/>).</summary>
public interface IPluginSettingsStorage
{
    const int DefaultMaxBytes = 1024 * 1024;

    int MaxBytes { get; }

    Task<string?> ReadRawJsonAsync(CancellationToken cancellationToken = default);

    Task WriteRawJsonAsync(string json, CancellationToken cancellationToken = default);

    Task<T?> ReadAsync<T>(CancellationToken cancellationToken = default);

    Task WriteAsync<T>(T value, CancellationToken cancellationToken = default);

    Task DeleteAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Host-managed project optional-extension and resource storage (<see cref="PluginCapabilities.StorageProject"/>).
/// Keys are locked to <c>plugin.&lt;plugin-id&gt;.*</c> and resources to <c>render-resources/plugins/&lt;plugin-id&gt;/...</c>.
/// </summary>
public interface IPluginProjectStorage
{
    Task<string?> ReadExtensionJsonAsync(string key, CancellationToken cancellationToken = default);

    Task WriteExtensionJsonAsync(string key, string json, bool isModernExclusive = false, CancellationToken cancellationToken = default);

    Task<bool> RemoveExtensionAsync(string key, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ListExtensionKeysAsync(CancellationToken cancellationToken = default);

    Task<byte[]?> ReadResourceAsync(string relativePath, CancellationToken cancellationToken = default);

    Task WriteResourceAsync(string relativePath, ReadOnlyMemory<byte> data, bool isModernExclusive = false, CancellationToken cancellationToken = default);

    Task<bool> RemoveResourceAsync(string relativePath, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<string>> ListResourcePathsAsync(CancellationToken cancellationToken = default);
}
