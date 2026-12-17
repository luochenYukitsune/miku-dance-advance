// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Physics;

namespace Yukiori.Examples.RosterRecovery;

/// <summary>
/// A bounded, single-owner example. Keep both inputs immutable, supply a fresh backend
/// per world, and serialize all operations. Only a faulted owner can be replaced.
/// </summary>
public sealed class RosterLog : IDisposable
{
    public enum Op { Invalid, Join, Warm, Kick, Advance, Leave }
    public readonly record struct Call(Op Kind, int Generation = 0, double Seconds = 0, float X = 0);

    private readonly EditableSceneObject resident, guest;
    private readonly SceneActorMotion residentMotion, guestMotion;
    private readonly Func<ICharacterPhysicsMutableBackend> factory;
    private readonly Call[] history;
    private readonly List<Exception> cleanup = [];
    private RealtimeRosterSession? active;
    private int generation;
    private bool busy, disposed;

    public RosterLog(EditableSceneObject resident, SceneActorMotion residentMotion,
        EditableSceneObject guest, SceneActorMotion guestMotion,
        Func<ICharacterPhysicsMutableBackend> factory, int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.resident = resident;
        this.residentMotion = residentMotion;
        this.guest = guest;
        this.guestMotion = guestMotion;
        this.factory = factory;
        history = new Call[capacity];
        active = Open(default);
        Frame = active.Frame;
    }

    public int Count { get; private set; }
    public Call this[int index] =>
        (uint)index < (uint)Count ? history[index] : throw new ArgumentOutOfRangeException(nameof(index));
    public OriginalFrameScene Frame { get; private set; }
    public RealtimeRosterSession.Revision Current => Live.Current;
    public bool NeedsRecovery => !disposed && active is null;
    public Exception? FaultCause { get; private set; }
    public IReadOnlyList<Exception> CleanupFailures => cleanup.AsReadOnly();
    /// <summary>Calls that returned in the most recent attempt, even if it was discarded.</summary>
    public int ReplayedCount { get; private set; }

    private RealtimeRosterSession Live => active ?? throw new InvalidOperationException("No active world.");
    private RealtimeRosterSession Open(CancellationToken token) =>
        new(resident, residentMotion, factory, Vector3.Zero, cancellationToken: token);

    /// <summary>Capture the revision with the input. Only a normal return appends a call.</summary>
    public void Send(RealtimeRosterSession.Revision source, Call input, CancellationToken token = default)
    {
        RequireIdle();
        var world = Live;
        if (!world.IsCurrent(source)) throw new InvalidOperationException("Stale input.");
        if (Count == history.Length) throw new InvalidOperationException("History is full.");
        busy = true;
        try
        {
            Apply(world, source, ref generation, input, token);
            // A late cancellation cannot undo a successful membership edit.
            history[Count++] = input;
            Frame = world.Frame;
        }
        catch (Exception error) when (world.IsFaulted)
        {
            FaultCause = world.FaultCause ?? error;
            active = null;
            Retire(world);
            throw;
        }
        finally { busy = false; }
    }

    /// <summary>Rebuild from the beginning. Failure leaves the same prefix available for a retry.</summary>
    public void Recover(CancellationToken token = default)
    {
        RequireIdle();
        if (!NeedsRecovery) throw new InvalidOperationException("The active world is healthy.");
        busy = true;
        RealtimeRosterSession? candidate = null;
        try
        {
            ReplayedCount = 0;
            int next = 0;
            candidate = Open(token);
            foreach (var input in history.AsSpan(0, Count))
            {
                Apply(candidate, candidate.Current, ref next, input, token);
                ReplayedCount++;
            }
            var frame = candidate.Frame;
            token.ThrowIfCancellationRequested();
            generation = next;
            Frame = frame;
            active = candidate;
            candidate = null;
        }
        finally
        {
            if (candidate is not null) Retire(candidate);
            busy = false;
        }
    }

    private void Apply(RealtimeRosterSession world, RealtimeRosterSession.Revision source,
        ref int ordinal, Call input, CancellationToken token)
    {
        switch (input.Kind)
        {
            case Op.Join when input.Generation == ordinal + 1:
                world.Join(source, guest, guestMotion, token);
                ordinal++;
                break;
            case Op.Warm:
                world.StabilizePhysicsAtCurrentFrame(source, 1, token);
                break;
            case Op.Advance:
                world.Advance(source, input.Seconds, token);
                break;
            case Op.Kick when input.Generation == ordinal && world.Guest is { } target:
                world.ApplyImpulse(source, target, 0, new Vector3(input.X, 0, 0), Vector3.Zero, token);
                break;
            case Op.Leave when input.Generation == ordinal && world.Guest is { } member:
                world.Leave(source, member, token);
                break;
            default:
                throw new ArgumentException("Unknown operation or incorrect guest generation.", nameof(input));
        }
    }

    private void RequireIdle()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (busy) throw new InvalidOperationException("Cannot reenter the roster.");
    }

    // Disposal can propagate the first reported cleanup failure. Preserve the operation error.
    private void Retire(RealtimeRosterSession world)
    {
        Exception? thrown = null;
        try { world.Dispose(); }
        catch (Exception error) { thrown = error; }

        var reports = world.WorldCleanupFailures;
        cleanup.AddRange(reports);
        if (thrown is null) return;
        foreach (var reported in reports)
            if (ReferenceEquals(thrown, reported)) return;
        cleanup.Add(thrown);
    }

    public void Dispose()
    {
        if (disposed) return;
        RequireIdle();
        disposed = true;
        if (active is { } world) Retire(world);
        active = null;
    }
}
