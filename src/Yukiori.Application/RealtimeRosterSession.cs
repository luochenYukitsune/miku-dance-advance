// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Physics;

namespace Yukiori.Application;

/// <summary>
/// Experimental single-owner realtime world with one resident and dynamic non-resident members.
/// Serialize all calls, keep the supplied assets immutable and give this session exclusive
/// ownership of a fresh rigid backend. There is no seek or replay across membership changes.
/// Capture Current when preparing a command and submit that exact revision. Membership edits
/// honor cancellation up to the live slot change. A faulted world must be closed.
/// </summary>
public sealed partial class RealtimeRosterSession : IDisposable
{
    /// <summary>One live incarnation. Rejoining with the same object ID creates a different member.</summary>
    public sealed class Member
    {
        internal Member(Guid objectId) => ObjectId = objectId;
        public Guid ObjectId { get; }
    }

    /// <summary>Capture with the inputs of a command. Every successful command consumes its revision.</summary>
    public sealed class Revision
    {
        internal Revision() { }
    }

    private readonly SceneAnimationSession scene;
    private readonly List<Member> members = [];
    private readonly List<Exception> worldCleanupFailures = [];
    private IReadOnlyList<Member> membersSnapshot;
    private bool busy, disposed;

    public RealtimeRosterSession(RealtimeRosterActor resident,
        Func<ICharacterPhysicsMutableBackend> sharedPhysicsFactory, Vector3 gravity, double initialFrame = 0,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(sharedPhysicsFactory);
        ValidateActor(resident);
        var (runtimeObject, actorMotion) = resident.ToRuntimePair();
        Resident = new(runtimeObject.Id);
        members.Add(Resident);
        membersSnapshot = Array.AsReadOnly(members.ToArray());
        scene = new([runtimeObject], [actorMotion], sharedPhysicsFactory, gravity, initialFrame,
            cancellationToken, worldCleanupFailures.Add)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
    }

    public Member Resident { get; }
    public IReadOnlyList<Member> Members => membersSnapshot;
    /// <summary>Compatibility accessor for a single non-resident member. Returns <see langword="null"/>
    /// when only <see cref="Resident"/> is active, returns the lone guest when two members are active,
    /// and throws <see cref="InvalidOperationException"/> when more than two members are active;
    /// prefer <see cref="Members"/> for multi-actor rosters.</summary>
    public Member? Guest => members.Count switch
    {
        1 => null,
        2 => members[1],
        _ => throw new InvalidOperationException("Guest is ambiguous when more than two roster members are active; inspect Members instead.")
    };
    public Revision Current { get; private set; } = new();
    public bool IsCurrent(Revision source) => !disposed && !busy && !scene.IsFaulted && source == Current;

    public OriginalFrameScene Frame => scene.Frame;
    public IReadOnlyList<SceneActorPlaybackState> Actors => scene.Actors;
    public double CurrentFrame => scene.CurrentFrame;
    public uint DurationFrames => scene.DurationFrames;
    public long SharedPhysicsStepCount => scene.SharedPhysicsStepCount;
    public bool IsFaulted => scene.IsFaulted;
    public Exception? FaultCause => scene.FaultCause;
    public IReadOnlyList<string> CleanupDiagnostics => scene.CleanupDiagnostics;
    public IReadOnlyList<Exception> WorldCleanupFailures => worldCleanupFailures.AsReadOnly();

    public IReadOnlyList<Matrix4x4> GetBoneWorldMatrices(Member member) =>
        scene.GetBoneWorldMatrices(RequireMember(member));

    /// <summary>Publish at the current scene time. The new member participates in the next full tick,
    /// including any time already accumulated. Clear independent clocks before editing membership.</summary>
    public Member Join(Revision source, RealtimeRosterActor actor,
        CancellationToken cancellationToken = default)
        => JoinCore(source, () => actor, cancellationToken);

    private Member JoinCore(Revision source, Func<RealtimeRosterActor> resolveActor,
        CancellationToken cancellationToken)
    {
        Member? joined = null;
        Execute(source, cancellationToken, () =>
        {
            var actor = resolveActor();
            ValidateActor(actor);
            var (runtimeObject, actorMotion) = actor.ToRuntimePair();
            var next = new Member(runtimeObject.Id);
            scene.JoinRosterActor(runtimeObject, actorMotion, cancellationToken);
            members.Add(next);
            membersSnapshot = Array.AsReadOnly(members.ToArray());
            joined = next;
        });
        return joined!;
    }

    /// <summary>Remove a live non-resident member immediately, without advancing or resetting the world.</summary>
    public void Leave(Revision source, Member member, CancellationToken cancellationToken = default) =>
        Execute(source, cancellationToken, () =>
        {
            int index = FindMemberIndex(member);
            if (index <= 0)
                throw new InvalidOperationException("Expected an active non-resident member.");
            scene.LeaveRosterActor(member.ObjectId, cancellationToken);
            members.RemoveAt(index);
            membersSnapshot = Array.AsReadOnly(members.ToArray());
        });

    public void Advance(Revision source, double elapsedSeconds, CancellationToken cancellationToken = default) =>
        Execute(source, cancellationToken, () => scene.Advance(elapsedSeconds, cancellationToken));

    public void StabilizePhysicsAtCurrentFrame(Revision source, int substeps, CancellationToken cancellationToken = default) =>
        Execute(source, cancellationToken, () => scene.StabilizePhysicsAtCurrentFrame(substeps, cancellationToken));

    public void SetActorClock(Revision source, Member member, double speed, double? localFrame = null,
        CancellationToken cancellationToken = default) =>
        Execute(source, cancellationToken, () => scene.SetActorClock(RequireMember(member), speed, localFrame, cancellationToken));

    /// <summary>Loop one live member's motion over [startFrame, endFrame) while all active
    /// members keep simulating. Omit localFrame to continue the same interval or begin at startFrame.
    /// Zero speed pauses the motion. Clear its clock before changing membership.</summary>
    public void SetActorLoop(Revision source, Member member, double startFrame, double endFrame, double speed,
        double? localFrame = null, CancellationToken cancellationToken = default) =>
        Execute(source, cancellationToken, () => scene.SetActorLoop(RequireMember(member), startFrame, endFrame,
            speed, localFrame, cancellationToken));

    public void ClearActorClock(Revision source, Member member, CancellationToken cancellationToken = default) =>
        Execute(source, cancellationToken, () => scene.ClearActorClock(RequireMember(member), cancellationToken));

    /// <summary>Apply world-space momentum once, addressing a body local to a live member.</summary>
    public void ApplyImpulse(Revision source, Member member, int localBodyIndex, Vector3 linear, Vector3 angular,
        CancellationToken cancellationToken = default) =>
        Execute(source, cancellationToken, () => scene.ApplyReplayImpulse(RequireMember(member), localBodyIndex, linear, angular));

    private static void ValidateActor(RealtimeRosterActor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (actor.Id == Guid.Empty || actor.Model is null || actor.Motion is null
            || actor.Model.RigidBodies.Count == 0 || actor.Model.SoftBodies.Count != 0)
            throw new ArgumentException("Expected a motion-bound rigid character with a non-empty object ID.");
        if (actor.Source is { } source)
        {
            if (source.Outline is null)
                throw new ArgumentException("A realtime roster actor source frame requires outline geometry.", nameof(actor));
            if (source.Surface.Snapshot.HasDynamicVertices)
                throw new ArgumentException("Animation requires static source assets, not a previously sampled pose.", nameof(actor));
        }
        RuntimeSceneObject.ValidateTransform(actor.Position, actor.Rotation, actor.Scale);
        PhysicsMath.ValidateRigid(actor.World, nameof(actor));
    }

    private int FindMemberIndex(Member? member)
    {
        if (member is null) return -1;
        for (int i = 0; i < members.Count; i++)
            if (ReferenceEquals(members[i], member))
                return i;
        return -1;
    }

    private Guid RequireMember(Member member)
    {
        if (FindMemberIndex(member) < 0)
            throw new InvalidOperationException("This member does not belong to the current roster.");
        return member.ObjectId;
    }

    private void Execute(Revision source, CancellationToken token, Action command)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!IsCurrent(source))
            throw new InvalidOperationException("A healthy idle session and its current revision are required.", FaultCause);
        token.ThrowIfCancellationRequested();
        var next = new Revision();
        busy = true;
        try
        {
            command();
            Current = next;
        }
        finally { busy = false; }
    }

    public void Dispose()
    {
        if (disposed) return;
        if (busy) throw new InvalidOperationException("Cannot close a session during a command.");
        disposed = true;
        scene.Dispose();
    }
}
