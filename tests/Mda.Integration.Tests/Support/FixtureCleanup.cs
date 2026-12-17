// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.ExceptionServices;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>A failed wait does not transfer ownership of the operation to its waiter.</summary>
internal sealed class FixtureCleanup
{
    private static readonly TimeSpan DefaultGraceTimeout = TimeSpan.FromSeconds(1);

    // Different scopes can observe the same exception while an earlier owner is still unwinding.
    private static readonly object DataLock = new();
    private readonly object sync = new();
    private readonly List<string> trace = [];
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan graceTimeout;
    private Task retirement = Task.CompletedTask;
    private ExceptionDispatchInfo? first;

    internal FixtureCleanup()
        : this(TimeProvider.System, DefaultGraceTimeout)
    {
    }

    internal FixtureCleanup(TimeProvider timeProvider, TimeSpan? graceTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        this.timeProvider = timeProvider;
        this.graceTimeout = graceTimeout ?? DefaultGraceTimeout;
    }

    internal void Record(string phase, Exception error)
    {
        lock (sync)
        {
            first ??= ExceptionDispatchInfo.Capture(error);
            var primary = first.SourceException;
            lock (DataLock)
            {
                const string key = "FixtureCleanupErrors";
                // Publish snapshots so late faults never mutate a reader's list.
                var previous = (List<Exception>)(primary.Data[key] ??= new List<Exception>());
                if (!ReferenceEquals(error, primary) && !previous.Contains(error, ReferenceEqualityComparer.Instance))
                    primary.Data[key] = new List<Exception>(previous) { error };
            }
            trace.Add($"{phase}={error.GetType().Name}");
        }
    }

    internal void Attempt(string phase, Action action)
    {
        try
        {
            action();
            lock (sync) trace.Add($"{phase}=done");
        }
        catch (Exception error) { Record(phase, error); }
    }

    internal async Task ObserveAsync(string phase, Task? operation)
    {
        if (operation is null) return;
        try { await operation; }
        catch (Exception error)
        {
            // Await exposes just one fault. Only unwrap the task's container, never a supplied aggregate.
            if (operation.Exception is { } faults)
                foreach (var item in faults.InnerExceptions) Record(phase, item);
            else Record(phase, error);
        }
        lock (sync) trace.Add($"{phase}={operation.Status}");
    }

    internal Task FinishAsync(Task? owner, Func<Task> release) =>
        FinishCoreAsync(owner, release, allowGrace: true);

    internal Task FinishAfterAsync(FixtureCleanup inner, Func<Task> release) =>
        FinishCoreAsync(inner.retirement, release, allowGrace: false);

    private async Task FinishCoreAsync(Task? owner, Func<Task> release, bool allowGrace)
    {
        async Task RetireAsync()
        {
            await ObserveAsync("owner", owner);
            try { await ObserveAsync("release", release()); }
            catch (Exception error) { Record("release", error); }
        }

        retirement = RetireAsync();
        // Only a failed wait gets cleanup grace. A late success cannot change the verdict.
        ExceptionDispatchInfo? failure;
        lock (sync) failure = first;
        if (!retirement.IsCompleted && failure is not null)
        {
            if (allowGrace)
            {
                try { await retirement.WaitAsync(graceTimeout, timeProvider, CancellationToken.None); }
                catch (TimeoutException error) { Record("cleanup still pending", error); }
            }
            if (!retirement.IsCompleted)
            {
                lock (DataLock) failure.SourceException.Data["FixtureRetirement"] = retirement;
            }
        }
        else await retirement;

        string details;
        lock (sync)
        {
            if (first is null) return;
            failure = first;
            details = string.Join(", ", trace);
        }
        Attempt("diagnostics", () => TestContext.Current.TestOutputHelper?.WriteLine(details));
        failure.Throw();
    }
}
