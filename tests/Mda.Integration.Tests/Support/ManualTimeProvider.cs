// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Mda.Integration.Tests;

/// <summary>
/// Deterministic <see cref="TimeProvider"/> for unit and integration tests that need exact
/// control over timer expiration and elapsed timestamps without wall-clock races.
/// </summary>
/// <remarks>
/// Timer creation, modification, disposal, timestamp reads, and wait helpers are thread-safe
/// for concurrent background tasks under test. <see cref="Advance"/> is intended to be called
/// sequentially from a single test driver thread because due callbacks execute synchronously
/// outside the internal lock while the clock advances.
/// </remarks>
internal sealed class ManualTimeProvider : TimeProvider
{
    /// <summary>
    /// Shared safety timeout for async synchronization barriers in deterministic clock tests.
    /// </summary>
    internal static readonly TimeSpan SafeWaitTimeout = TimeSpan.FromSeconds(15);

    private static readonly DateTimeOffset DefaultStartUtc =
        new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly object gate = new();
    private readonly List<ManualTimer> timers = [];
    private readonly List<TimerWaiter> waiters = [];
    private readonly DateTimeOffset startUtc;
    private long nowTicks;

    internal ManualTimeProvider(DateTimeOffset? startUtc = null)
    {
        this.startUtc = startUtc ?? DefaultStartUtc;
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref nowTicks);

    public override DateTimeOffset GetUtcNow() => startUtc.AddTicks(Interlocked.Read(ref nowTicks));

    internal TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref nowTicks));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        var timer = new ManualTimer(this, callback, state);
        List<TaskCompletionSource>? readyWaiters;
        bool fireImmediately = false;
        lock (gate)
        {
            timers.Add(timer);
            fireImmediately = ScheduleLocked(timer, dueTime, period);
            readyWaiters = CollectSatisfiedWaitersLocked();
        }

        CompleteWaiters(readyWaiters);
        if (fireImmediately)
            ThreadPool.UnsafeQueueUserWorkItem(static item => item.Invoke(), timer, preferLocal: false);

        return timer;
    }

    /// <summary>
    /// Advances the manual clock by <paramref name="delta"/> and invokes any due timers in
    /// chronological order. Call sequentially from a single test driver thread.
    /// </summary>
    internal void Advance(TimeSpan delta)
    {
        if (delta < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delta), "Cannot move manual clock backwards.");

        long targetTicks;
        lock (gate)
        {
            targetTicks = nowTicks + delta.Ticks;
        }

        while (true)
        {
            ManualTimer? dueTimer = null;
            List<TaskCompletionSource>? readyWaiters = null;

            lock (gate)
            {
                long earliestDue = long.MaxValue;
                foreach (var candidate in timers)
                {
                    if (candidate.Disposed || candidate.DueTicks is not long due || due > targetTicks)
                        continue;

                    if (due < earliestDue)
                    {
                        earliestDue = due;
                        dueTimer = candidate;
                    }
                }

                if (dueTimer is null)
                {
                    Interlocked.Exchange(ref nowTicks, targetTicks);
                    readyWaiters = CollectSatisfiedWaitersLocked();
                }
                else
                {
                    long nextNow = Math.Max(nowTicks, earliestDue);
                    Interlocked.Exchange(ref nowTicks, nextNow);
                    dueTimer.DueTicks = dueTimer.PeriodTicks > 0
                        ? nextNow + dueTimer.PeriodTicks
                        : null;
                    readyWaiters = CollectSatisfiedWaitersLocked();
                }
            }

            CompleteWaiters(readyWaiters);

            if (dueTimer is null)
                return;

            dueTimer.Invoke();
        }
    }

    internal Task WaitForActiveTimerCountAsync(int minimumCount, CancellationToken cancellationToken)
    {
        if (minimumCount <= 0)
            return Task.CompletedTask;

        return WaitForConditionAsync(
            activeTimers => activeTimers.Count >= minimumCount,
            cancellationToken);
    }

    internal Task WaitForTimerAsync(Func<TimeSpan, bool> dueDelayPredicate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dueDelayPredicate);
        return WaitForConditionAsync(
            activeTimers =>
            {
                foreach (var timer in activeTimers)
                {
                    if (dueDelayPredicate(timer.ConfiguredDueTime))
                        return true;
                }
                return false;
            },
            cancellationToken);
    }

    internal Task WaitForTimerCountAsync(
        Func<TimeSpan, bool> dueDelayPredicate,
        int expectedCount,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(dueDelayPredicate);
        if (expectedCount < 0)
            throw new ArgumentOutOfRangeException(nameof(expectedCount), "Expected timer count cannot be negative.");

        return WaitForConditionAsync(
            activeTimers =>
            {
                int matchingCount = 0;
                foreach (var timer in activeTimers)
                {
                    if (dueDelayPredicate(timer.ConfiguredDueTime))
                        matchingCount++;
                }
                return matchingCount == expectedCount;
            },
            cancellationToken);
    }

    private async Task WaitForConditionAsync(
        Func<List<ManualTimer>, bool> predicate,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        TimerWaiter? waiter = null;
        lock (gate)
        {
            if (predicate(GetActiveTimersLocked()))
                return;

            waiter = new TimerWaiter(
                predicate,
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            waiters.Add(waiter);
        }

        await using var registration = cancellationToken.Register(
            static state =>
            {
                var (owner, target, token) = ((ManualTimeProvider, TimerWaiter, CancellationToken))state!;
                lock (owner.gate)
                {
                    owner.waiters.Remove(target);
                }
                target.Completion.TrySetCanceled(token);
            },
            (this, waiter, cancellationToken));

        await waiter.Completion.Task.ConfigureAwait(false);
    }

    private bool ChangeTimer(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        List<TaskCompletionSource>? readyWaiters;
        bool fireImmediately;
        lock (gate)
        {
            if (timer.Disposed)
                return false;

            fireImmediately = ScheduleLocked(timer, dueTime, period);
            readyWaiters = CollectSatisfiedWaitersLocked();
        }

        CompleteWaiters(readyWaiters);
        if (fireImmediately)
            ThreadPool.UnsafeQueueUserWorkItem(static item => item.Invoke(), timer, preferLocal: false);

        return true;
    }

    private bool IsTimerDisposed(ManualTimer timer)
    {
        lock (gate)
        {
            return timer.Disposed;
        }
    }

    private void DisposeTimer(ManualTimer timer)
    {
        List<TaskCompletionSource>? readyWaiters;
        lock (gate)
        {
            if (timer.Disposed)
                return;

            timer.Disposed = true;
            timer.DueTicks = null;
            timers.Remove(timer);
            readyWaiters = CollectSatisfiedWaitersLocked();
        }

        CompleteWaiters(readyWaiters);
    }

    private bool ScheduleLocked(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        timer.PeriodTicks = period == Timeout.InfiniteTimeSpan || period <= TimeSpan.Zero
            ? 0
            : period.Ticks;

        if (dueTime == Timeout.InfiniteTimeSpan || dueTime.Ticks < 0)
        {
            timer.DueTicks = null;
            timer.ConfiguredDueTime = Timeout.InfiniteTimeSpan;
            return false;
        }

        timer.ConfiguredDueTime = dueTime;
        if (dueTime == TimeSpan.Zero)
        {
            timer.DueTicks = timer.PeriodTicks > 0 ? nowTicks + timer.PeriodTicks : null;
            return true;
        }

        timer.DueTicks = nowTicks + dueTime.Ticks;
        return false;
    }

    private List<ManualTimer> GetActiveTimersLocked()
    {
        var active = new List<ManualTimer>(timers.Count);
        foreach (var timer in timers)
        {
            if (!timer.Disposed && timer.DueTicks is not null)
                active.Add(timer);
        }
        return active;
    }

    private List<TaskCompletionSource>? CollectSatisfiedWaitersLocked()
    {
        if (waiters.Count == 0)
            return null;

        var active = GetActiveTimersLocked();
        List<TaskCompletionSource>? ready = null;
        for (int i = waiters.Count - 1; i >= 0; i--)
        {
            if (!waiters[i].Predicate(active))
                continue;

            ready ??= [];
            ready.Add(waiters[i].Completion);
            waiters.RemoveAt(i);
        }
        return ready;
    }

    private static void CompleteWaiters(List<TaskCompletionSource>? readyWaiters)
    {
        if (readyWaiters is null)
            return;

        foreach (var completion in readyWaiters)
            completion.TrySetResult();
    }

    private sealed class TimerWaiter(Func<List<ManualTimer>, bool> predicate, TaskCompletionSource completion)
    {
        internal Func<List<ManualTimer>, bool> Predicate { get; } = predicate;
        internal TaskCompletionSource Completion { get; } = completion;
    }

    private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        internal bool Disposed { get; set; }
        internal long? DueTicks { get; set; }
        internal long PeriodTicks { get; set; }
        internal TimeSpan ConfiguredDueTime { get; set; } = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan period) => owner.ChangeTimer(this, dueTime, period);

        public void Dispose() => owner.DisposeTimer(this);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        internal void Invoke()
        {
            if (owner.IsTimerDisposed(this))
                return;

            callback(state);
        }
    }
}
