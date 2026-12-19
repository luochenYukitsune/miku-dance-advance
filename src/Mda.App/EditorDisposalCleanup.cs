// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.ExceptionServices;

namespace Mda.App;

/// <summary>Aggregates cleanup failures across multi-resource disposal and rollback paths
/// without interrupting remaining releases or overwriting primary exceptions.</summary>
internal static class EditorDisposalCleanup
{
    internal static void DisposeAll<T>(IEnumerable<T?> items, string aggregateMessage) where T : class, IDisposable
    {
        List<Exception>? failures = null;
        foreach (var item in items)
        {
            if (item is null) continue;
            try { item.Dispose(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        ThrowIfFailed(failures, aggregateMessage);
    }

    internal static void RunAll(ReadOnlySpan<Action> actions, string aggregateMessage)
    {
        List<Exception>? failures = null;
        foreach (var action in actions)
        {
            try { action(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        ThrowIfFailed(failures, aggregateMessage);
    }

    internal static void DisposeAfterFailure(IDisposable? owner, Exception primary, string dataKey)
    {
        if (owner is null) return;
        try { owner.Dispose(); }
        catch (Exception cleanupError)
        {
            if (ReferenceEquals(primary, cleanupError)) return;
            try
            {
                string key = dataKey;
                int index = 1;
                while (primary.Data.Contains(key)) key = $"{dataKey}.{index++}";
                primary.Data[key] = cleanupError;
            }
            catch (Exception) { /* Preserve the primary failure even if its Data dictionary is read-only. */ }
        }
    }

    private static void ThrowIfFailed(List<Exception>? failures, string aggregateMessage)
    {
        if (failures is null || failures.Count == 0) return;
        if (failures.Count == 1) ExceptionDispatchInfo.Capture(failures[0]).Throw();
        throw new AggregateException(aggregateMessage, failures);
    }
}
