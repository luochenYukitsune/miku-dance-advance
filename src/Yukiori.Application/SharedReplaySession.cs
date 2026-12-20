// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using Yukiori.Core;
using Yukiori.Physics;

namespace Yukiori.Application;

/// <summary>
/// Experimental single-owner playback for a fixed set of rigid characters. The owner supplies immutable
/// models, motions and rest frames for the lifetime of this session, and a fresh, equivalently
/// configured solver on each factory call. Do not drive the solver outside this owner.
/// The in-memory history retains every successful call, including zero steps and clock edits.
/// All operations, including preparation, publication and disposal, must be serialized.
/// </summary>
public sealed partial class SharedReplaySession : IDisposable
{
    private readonly RuntimeSceneObject[] objects;
    private readonly SceneActorMotion[] motions;
    private readonly Func<ICharacterPhysicsMutableBackend> factory;
    private readonly Vector3 gravity;
    private readonly double initialFrame;
    private readonly ConditionalWeakTable<ICharacterPhysicsMutableBackend, object> issued = new();
    private readonly List<Action<SceneAnimationSession, CancellationToken>> history = [];
    private readonly List<string> cleanupDiagnostics = [];
    private SceneAnimationSession active;
    private PreparedReplay? pending;
    private bool busy, disposed;

    /// <summary>Creates a headless shared replay session from two runtime-neutral rigid actors.</summary>
    public SharedReplaySession(RealtimeRosterActor first, RealtimeRosterActor second,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, Vector3 gravity, double initialFrame = 0,
        CancellationToken cancellationToken = default)
        : this(ConvertActors(first, second, sharedPhysicsFactory, cancellationToken),
            sharedPhysicsFactory, gravity, initialFrame, cancellationToken)
    { }

    /// <summary>Creates a headless shared replay session from an ordered pair of runtime-neutral rigid actors.</summary>
    public SharedReplaySession(IEnumerable<RealtimeRosterActor> actors,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, Vector3 gravity, double initialFrame = 0,
        CancellationToken cancellationToken = default)
        : this(ConvertActors(actors, sharedPhysicsFactory, cancellationToken),
            sharedPhysicsFactory, gravity, initialFrame, cancellationToken)
    { }

    /// <summary>
    /// Creates a fixed, ordered group of two or more distinct, motion-bound rigid characters.
    /// The actor sequence is captured once. The host must keep the assets immutable and supply
    /// a fresh equivalent backend for every replay. Groups larger than two support one independent
    /// clock (clamped or looping), never paired clocks. Membership changes require a new session.
    /// </summary>
    public static SharedReplaySession CreateGroup(IEnumerable<RealtimeRosterActor> actors,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, Vector3 gravity, double initialFrame = 0,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(actors);
        ArgumentNullException.ThrowIfNull(sharedPhysicsFactory);
        var members = new List<RealtimeRosterActor>();
        foreach (var actor in actors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateActor(actor, nameof(actors));
            members.Add(actor);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (members.Count < 2)
            throw new ArgumentException("Shared replay requires at least two rigid characters.", nameof(actors));

        // The scene layout validates identity uniqueness before allocating the shared world.
        var objects = new RuntimeSceneObject[members.Count];
        var motions = new SceneActorMotion[members.Count];
        for (int i = 0; i < members.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (objects[i], motions[i]) = members[i].ToRuntimePair();
        }
        return new((objects, motions), sharedPhysicsFactory, gravity, initialFrame, cancellationToken, members.Count);
    }

    private SharedReplaySession((RuntimeSceneObject[] Objects, SceneActorMotion[] Motions) inputs,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, Vector3 gravity, double initialFrame,
        CancellationToken cancellationToken, int expectedActorCount = 2)
    {
        cancellationToken.ThrowIfCancellationRequested();
        objects = inputs.Objects;
        motions = inputs.Motions;
        factory = sharedPhysicsFactory ?? throw new ArgumentNullException(nameof(sharedPhysicsFactory));
        this.gravity = gravity;
        this.initialFrame = initialFrame;
        active = Create(cancellationToken, expectedActorCount);
    }

    private static (RuntimeSceneObject[] Objects, SceneActorMotion[] Motions) ConvertActors(
        IEnumerable<RealtimeRosterActor> actors, Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(actors);
        ArgumentNullException.ThrowIfNull(sharedPhysicsFactory);
        var pair = actors.ToArray();
        if (pair.Length != 2)
            throw new ArgumentException("Shared replay requires exactly two rigid characters.", nameof(actors));
        return ConvertActors(pair[0], pair[1], sharedPhysicsFactory, cancellationToken);
    }

    private static (RuntimeSceneObject[] Objects, SceneActorMotion[] Motions) ConvertActors(
        RealtimeRosterActor first, RealtimeRosterActor second,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(sharedPhysicsFactory);
        ValidateActor(first, nameof(first));
        ValidateActor(second, nameof(second));
        if (first.Id == second.Id)
            throw new ArgumentException("Shared replay requires two distinct character identities.", nameof(second));
        var (firstObject, firstMotion) = first.ToRuntimePair();
        var (secondObject, secondMotion) = second.ToRuntimePair();
        return ([firstObject, secondObject], [firstMotion, secondMotion]);
    }

    private static void ValidateActor(RealtimeRosterActor actor, string paramName)
    {
        ArgumentNullException.ThrowIfNull(actor, paramName);
        if (actor.Id == Guid.Empty || actor.Model is null || actor.Motion is null
            || actor.Model.RigidBodies.Count == 0 || actor.Model.SoftBodies.Count != 0)
            throw new ArgumentException("Expected a motion-bound rigid character with a non-empty object ID.", paramName);
        if (actor.Source is { } source)
        {
            if (source.Outline is null)
                throw new ArgumentException("A realtime roster actor source frame requires outline geometry.", paramName);
            if (source.Surface.Snapshot.HasDynamicVertices)
                throw new ArgumentException("Animation requires static source assets, not a previously sampled pose.", paramName);
        }
        RuntimeSceneObject.ValidateTransform(actor.Position, actor.Rotation, actor.Scale);
        PhysicsMath.ValidateRigid(actor.World, paramName);
    }

    public OriginalFrameScene Frame => active.Frame;
    public IReadOnlyList<SceneActorPlaybackState> Actors => active.Actors;
    public IReadOnlyList<Matrix4x4> GetBoneWorldMatrices(Guid objectId) => active.GetBoneWorldMatrices(objectId);
    public double CurrentFrame => active.CurrentFrame;
    public long SharedPhysicsStepCount => active.SharedPhysicsStepCount;
    public bool IsFaulted => active.IsFaulted;
    public IReadOnlyList<string> CleanupDiagnostics => cleanupDiagnostics.AsReadOnly();

    /// <summary>Number of completed calls in the current branch. Zero denotes the original construction.</summary>
    public int CommandCount => history.Count;

    public OriginalFrameScene Advance(double elapsedSeconds, CancellationToken cancellationToken = default)
        => Execute((scene, token) => scene.Advance(elapsedSeconds, token), cancellationToken);

    public OriginalFrameScene StabilizePhysicsAtCurrentFrame(int substeps, CancellationToken cancellationToken = default)
        => Execute((scene, token) => scene.StabilizePhysicsAtCurrentFrame(substeps, token), cancellationToken);

    public void SetActorClock(Guid objectId, double speed, double? localFrame = null, CancellationToken cancellationToken = default)
        => Execute((scene, token) => scene.SetActorClock(objectId, speed, localFrame, token), cancellationToken);

    /// <summary>Add or re-anchor a second clamped clock when the other actor already has a
    /// non-looping clock. Neither actor can loop. ClearActorClock returns only the selected actor.</summary>
    public void SetPairedActorClock(Guid objectId, double speed, double? localFrame = null,
        CancellationToken cancellationToken = default)
        => Execute((scene, token) => scene.SetPairedActorClock(objectId, speed, localFrame, token), cancellationToken);

    /// <summary>Loop one motion over [startFrame, endFrame). Omit localFrame to resume the
    /// same interval or start a new interval at its beginning. Zero speed holds the motion.</summary>
    public void SetActorLoop(Guid objectId, double startFrame, double endFrame, double speed,
        double? localFrame = null, CancellationToken cancellationToken = default)
        => Execute((scene, token) => scene.SetActorLoop(objectId, startFrame, endFrame, speed, localFrame, token), cancellationToken);

    public void ClearActorClock(Guid objectId, CancellationToken cancellationToken = default)
        => Execute((scene, token) => scene.ClearActorClock(objectId, token), cancellationToken);

    /// <summary>Applies world-space momentum immediately, using a body index local to this actor.
    /// A prefix ending here includes the kick even if no physical tick followed it.</summary>
    public void ApplyImpulse(Guid objectId, int localBodyIndex, Vector3 linear, Vector3 angular,
        CancellationToken cancellationToken = default)
        => Execute((scene, _) => scene.ApplyReplayImpulse(objectId, localBodyIndex, linear, angular), cancellationToken);

    private OriginalFrameScene Execute(Action<SceneAnimationSession, CancellationToken> command, CancellationToken token)
    {
        RequireIdle();
        token.ThrowIfCancellationRequested();
        history.EnsureCapacity(checked(history.Count + 1));
        busy = true;
        try
        {
            command(active, token);
            history.Add(command);
            DiscardPending();
            return active.Frame;
        }
        catch
        {
            if (active.IsFaulted) DiscardPending();
            throw;
        }
        finally { busy = false; }
    }

    private ICharacterPhysicsMutableBackend CreateBackend()
    {
        var backend = factory() ?? throw new InvalidOperationException("Replay requires a shared physics backend.");
        if (!issued.TryAdd(backend, new object()))
            throw new InvalidOperationException("Replay requires a fresh backend for each world.");
        return backend;
    }

    private SceneAnimationSession Create(CancellationToken token, int expectedActorCount)
    {
        var scene = new SceneAnimationSession(objects, motions, CreateBackend, gravity, initialFrame, token, ReportCleanup)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
        try
        {
            scene.RequireReplayActors(expectedActorCount);
            token.ThrowIfCancellationRequested();
            return scene;
        }
        catch { Retire(scene); throw; }
    }

    /// <summary>
    /// Builds a private world from construction through the first commandCount successful calls
    /// in the current history. A count is a position, not an identifier across branches.
    /// A newer preparation or a live command invalidates the previous result. No events or
    /// intermediate frames are published to the caller. A faulted live session can also recover.
    /// </summary>
    public PreparedReplay PrepareReplay(int commandCount, CancellationToken cancellationToken = default)
    {
        RequireIdle();
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)commandCount > (uint)history.Count) throw new ArgumentOutOfRangeException(nameof(commandCount));
        busy = true;
        SceneAnimationSession? candidate = null;
        try
        {
            DiscardPending();
            candidate = Create(cancellationToken, objects.Length);
            if (candidate.Actors[0].PhysicsBackend != active.Actors[0].PhysicsBackend)
                throw new InvalidOperationException("The replay factory changed physics backends.");
            // Keep the original calls: even two advances to the same rounded frame may pay different ticks.
            for (int i = 0; i < commandCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                history[i](candidate, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            pending = new PreparedReplay(this, candidate, commandCount, cancellationToken);
            return pending;
        }
        catch
        {
            if (candidate is not null) Retire(candidate);
            throw;
        }
        finally { busy = false; }
    }

    /// <summary>Single-use result. Dispose to abandon it without changing the active world.</summary>
    public sealed class PreparedReplay : IDisposable
    {
        private SharedReplaySession? owner;
        private SceneAnimationSession? candidate;
        internal int CommandCount { get; }
        internal CancellationToken PreparationToken { get; private set; }

        internal PreparedReplay(SharedReplaySession owner, SceneAnimationSession candidate, int commandCount, CancellationToken token)
            => (this.owner, this.candidate, CommandCount, PreparationToken) = (owner, candidate, commandCount, token);

        internal SceneAnimationSession Take()
        {
            var scene = candidate ?? throw new InvalidOperationException("This replay was already consumed.");
            owner = null;
            candidate = null;
            PreparationToken = default;
            return scene;
        }

        /// <summary>Returns false for a stale or consumed result. Cancellation of either token up to
        /// the final check discards the candidate. Success truncates history before retiring the old world.</summary>
        public bool TryPublish(CancellationToken cancellationToken = default)
            => owner?.Complete(this, cancellationToken) ?? false;

        public void Dispose() => owner?.Complete(this, default, discard: true);
    }

    // Identity is the version: only one prepared result can still belong to the current prefix.
    private bool Complete(PreparedReplay result, CancellationToken publication, bool discard = false)
    {
        if (pending != result) return false;
        RequireIdle();
        busy = true;
        try
        {
            if (discard) { DiscardPending(); return false; }
            try
            {
                result.PreparationToken.ThrowIfCancellationRequested();
                publication.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) { DiscardPending(); throw; }
            var previous = active;
            pending = null;
            active = result.Take();
            history.RemoveRange(result.CommandCount, history.Count - result.CommandCount);
            Retire(previous);
            return true;
        }
        finally { busy = false; }
    }

    private void DiscardPending()
    {
        var abandoned = pending;
        pending = null;
        if (abandoned is not null) Retire(abandoned.Take());
    }

    private void ReportCleanup(Exception error)
    {
        // A backend exception can override Message. Formatting it must not interrupt rollback.
        string message;
        try { message = error.Message; }
        catch (Exception) { message = error.GetType().Name; }
        cleanupDiagnostics.Add("Replay world cleanup failed: " + message);
    }

    private void Retire(SceneAnimationSession scene)
    {
        // The world reports individual failures at the point of release. Its first exception
        // also propagates through Dispose, so only report here if disposal failed outside it.
        int before = cleanupDiagnostics.Count;
        try { scene.Dispose(); }
        catch (Exception error)
        {
            if (cleanupDiagnostics.Count == before) ReportCleanup(error);
        }
        cleanupDiagnostics.AddRange(scene.CleanupDiagnostics);
    }

    private void RequireIdle()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (busy) throw new InvalidOperationException("Replay session operations cannot be nested.");
    }

    public void Dispose()
    {
        if (disposed) return;
        RequireIdle();
        disposed = true;
        DiscardPending();
        Retire(active);
        history.Clear();
    }
}
