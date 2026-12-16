// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.ExceptionServices;

namespace Yukiori.Physics;

/// <summary>Keep the original exception and stack when unwinding a failed ownership transfer.</summary>
internal static class PhysicsCleanup
{
    // Each scope either unwinds a primary failure or delays throwing until every owner was tried.
    internal struct Failures(Exception? primary)
    {
        private Exception? first = primary;

        internal void Record(Exception error, Action<Exception>? report = null)
        {
            report?.Invoke(error);
            if (first is null) first = error;
            else if (!ReferenceEquals(first, error))
            {
                // A foreign exception may not allow adding diagnostic data. Never replace the cause.
                try { first.Data[Key(NextIndex(first))] = error; }
                catch (Exception) { /* The original exception and any live diagnostic sink take priority. */ }
            }
        }

        internal void Dispose(IDisposable? owner, Action<Exception>? report = null)
        {
            try { owner?.Dispose(); }
            catch (Exception error) { Record(error, report); }
        }

        internal readonly void ThrowIfFailed()
        {
            if (first is not null) ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    internal static void DisposeAll(params ReadOnlySpan<IDisposable?> owners)
    {
        var failures = new Failures();
        foreach (var owner in owners) failures.Dispose(owner);
        failures.ThrowIfFailed();
    }

    internal static void DisposeAfterFailure(IDisposable? owner, Exception primary, Action<Exception>? report = null)
        => new Failures(primary).Dispose(owner, report);

    private static string Key(int index)
    {
        const string name = "Physics.CleanupException";
        return index == 0 ? name : name + "." + index;
    }

    private static int NextIndex(Exception error)
    {
        int index = 0;
        while (error.Data.Contains(Key(index))) index++;
        return index;
    }

    // Nested owners finish closing before their siblings. Follow only our numbered records.
    internal static IEnumerable<Exception> InDisposalOrder(Exception first)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(first);
        while (pending.TryPop(out var error))
        {
            if (!seen.Add(error)) continue;
            yield return error;
            for (int i = NextIndex(error) - 1; i >= 0; i--)
                if (error.Data[Key(i)] is Exception cleanup) pending.Push(cleanup);
        }
    }
}
