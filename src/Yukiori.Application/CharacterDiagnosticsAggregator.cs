// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Physics;

namespace Yukiori.Application;

internal sealed class CharacterDiagnosticsAggregator
{
    private const string PhysicsNotEvaluatedPrefix = "Physics is not evaluated;";
    private static readonly IReadOnlyList<string> EmptyReadOnlyDiagnostics = Array.AsReadOnly(Array.Empty<string>());

    private readonly IReadOnlyList<string> animationDiagnostics;
    private readonly List<string> physicsCleanupDiagnostics = [];
    private IReadOnlyList<string> physicsDiagnostics = Array.Empty<string>();
    private DiagnosticsCache? diagnosticsCache;

    public CharacterDiagnosticsAggregator(IReadOnlyList<string> animationDiagnostics)
    {
        this.animationDiagnostics = animationDiagnostics;
    }

    public IReadOnlyList<string> CleanupDiagnostics
        => Array.AsReadOnly(physicsCleanupDiagnostics.ToArray());

    public void SetPhysicsDiagnostics(IReadOnlyList<string> diagnostics)
    {
        physicsDiagnostics = diagnostics;
    }

    public void ClearPhysicsDiagnostics()
    {
        physicsDiagnostics = Array.Empty<string>();
    }

    public void Retire(IDisposable? owner, string context)
    {
        try
        {
            owner?.Dispose();
        }
        catch (Exception error)
        {
            foreach (var failure in PhysicsCleanup.InDisposalOrder(error))
            {
                physicsCleanupDiagnostics.Add(context + ": " + failure.Message);
            }
        }
    }

    public IReadOnlyList<string> GetDiagnostics(
        CharacterPhysicsPlayback? currentPhysics,
        CharacterAnimationController.SharedPhysicsStatus? currentShared,
        PmxSoftBodyPlayback? currentSoft,
        PmxCoupledSoftBodyPlayback? currentCoupled,
        bool currentDeferSoft)
    {
        var currentPhysicsDiags = physicsDiagnostics;
        int currentCleanupCount = physicsCleanupDiagnostics.Count;
        var currentSharedDiags = currentShared?.Diagnostics;
        var currentBackendDiags = currentPhysics?.Diagnostics;
        var currentSoftDiags = currentSoft?.Diagnostics;
        var currentCoupledDiags = currentCoupled?.Diagnostics;

        var cached = Volatile.Read(ref diagnosticsCache);
        if (cached is not null
            && ReferenceEquals(cached.SharedStatus, currentShared)
            && ReferenceEquals(cached.Physics, currentPhysics)
            && ReferenceEquals(cached.PhysicsDiagnostics, currentPhysicsDiags)
            && ReferenceEquals(cached.SoftBodies, currentSoft)
            && ReferenceEquals(cached.CoupledSoftBodies, currentCoupled)
            && cached.DeferCpuSoftDiagnostic == currentDeferSoft
            && cached.CleanupCount == currentCleanupCount
            && SameDiagnosticStrings(cached.SharedStatusDiags, currentSharedDiags)
            && SameDiagnosticStrings(cached.PhysicsBackendDiags, currentBackendDiags)
            && SameDiagnosticStrings(cached.SoftBodyDiags, currentSoftDiags)
            && SameDiagnosticStrings(cached.CoupledDiags, currentCoupledDiags))
        {
            return cached.Result;
        }

        IReadOnlyList<string> rigid;
        if (currentShared is not null)
        {
            rigid = animationDiagnostics
                .Where(d => !d.StartsWith(PhysicsNotEvaluatedPrefix, StringComparison.Ordinal))
                .Concat(currentSharedDiags!)
                .ToArray();
        }
        else if (currentPhysics is null && currentSoft is null)
        {
            rigid = animationDiagnostics;
        }
        else
        {
            rigid = animationDiagnostics
                .Where(d => !d.StartsWith(PhysicsNotEvaluatedPrefix, StringComparison.Ordinal))
                .Concat(currentPhysicsDiags)
                .Concat(currentBackendDiags ?? [])
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        var combined = (currentSoft is null ? rigid : rigid.Concat(currentSoftDiags!))
            .Concat(currentCoupledDiags ?? [])
            .Concat(currentDeferSoft ? new[] { CharacterAnimationController.SoftBodyCpuSkinningDiagnostic } : Array.Empty<string>())
            .Concat(physicsCleanupDiagnostics)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var result = combined.Length == 0 ? EmptyReadOnlyDiagnostics : Array.AsReadOnly(combined);
        Volatile.Write(
            ref diagnosticsCache,
            new DiagnosticsCache(
                currentPhysics,
                currentShared,
                currentPhysicsDiags,
                currentSoft,
                currentCoupled,
                currentDeferSoft,
                currentCleanupCount,
                SnapshotDiagnosticStrings(currentSharedDiags),
                SnapshotDiagnosticStrings(currentBackendDiags),
                SnapshotDiagnosticStrings(currentSoftDiags),
                SnapshotDiagnosticStrings(currentCoupledDiags),
                result));
        return result;
    }

    private static bool SameDiagnosticStrings(string[] snapshot, IReadOnlyList<string>? current)
    {
        int count = current?.Count ?? 0;
        if (snapshot.Length != count)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if (!string.Equals(snapshot[i], current![i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static string[] SnapshotDiagnosticStrings(IReadOnlyList<string>? current)
    {
        if (current is null || current.Count == 0)
        {
            return Array.Empty<string>();
        }

        var copy = new string[current.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = current[i];
        }

        return copy;
    }

    private sealed record DiagnosticsCache(
        CharacterPhysicsPlayback? Physics,
        CharacterAnimationController.SharedPhysicsStatus? SharedStatus,
        IReadOnlyList<string> PhysicsDiagnostics,
        PmxSoftBodyPlayback? SoftBodies,
        PmxCoupledSoftBodyPlayback? CoupledSoftBodies,
        bool DeferCpuSoftDiagnostic,
        int CleanupCount,
        string[] SharedStatusDiags,
        string[] PhysicsBackendDiags,
        string[] SoftBodyDiags,
        string[] CoupledDiags,
        IReadOnlyList<string> Result);
}
