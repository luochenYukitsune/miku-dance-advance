// Copyright (c) 2027 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Animation;
using Yukiori.Core;

namespace Yukiori.Application;

/// <summary>One actor-local sample, before world placement or any vertex replacement.
/// Version increases within the binding, including at a fixed animation time. Deformation is
/// available for deferred rendering. Both sides refer to the same unmodified input.</summary>
public sealed record PanelContactFrame(long Version, SceneDeformation? Deformation,
    PanelCorrectionStep Right, PanelCorrectionStep Left)
{
    /// <summary>A temporary edit or fractional display refresh, never a simulation tick.</summary>
    public bool IsPreview { get; init; }
}

/// <summary>Declare CPU reads before each boundary. Consume runs synchronously on the actor's
/// evaluation thread, including intermediate steps. Vertices are empty for a deferred-only
/// boundary. Do not reenter the session or modify inputs. A failed advance can already have
/// delivered steps, so discard pending output on failure.</summary>
public interface IPanelContactConsumer
{
    bool RequiresCpuVertices { get; }
    void Consume(PanelContactFrame frame, ReadOnlySpan<SceneVertex> vertices);
}

internal sealed class PanelContactPlayback(PmxPanelCorrection right, PmxPanelCorrection left,
    IPanelContactConsumer[] consumers)
{
    private long version;
    private (Matrix4x4[] Bones, MorphPose? Morphs, PanelCorrectionStep Right, PanelCorrectionStep Left)? committed;
    private (PmxPanelCorrection Right, PmxPanelCorrection Left)? draft;
    public bool HasPreview { get; private set; }

    // Coupled seeks build a replacement graph before committing it. Its callbacks
    // must not reset the old actor's history if the candidate is later rejected.
    public PanelContactPlayback Restart(Formats.PmxModel model)
    {
        var pair = CreatePair(model);
        return new(pair.Right, pair.Left, consumers) { version = version };
    }

    private (PmxPanelCorrection Right, PmxPanelCorrection Left) CreatePair(Formats.PmxModel model)
        => (new(model, LimbSide.Right, right.Mode, right.Mapping),
            new(model, LimbSide.Left, left.Mode, left.Mapping));

    public bool TeleportPending { get; private set; }

    public void MarkTeleport() => TeleportPending = true;

    private void ClearHistory()
    {
        right.Reset();
        left.Reset();
        committed = null;
        draft = null;
    }

    // The display crossed a loop seam before the next tick. Drop the old pose now,
    // but never let the display become a sweep endpoint or a source of rebound.
    public void BeginLoopPreview()
    {
        ClearHistory();
        HasPreview = true;
        MarkTeleport();
    }

    public void Reset(CharacterSample pose)
    {
        MarkTeleport();
        Step(pose);
    }

    public void Step(CharacterSample pose)
    {
        if (TeleportPending) ClearHistory();
        TeleportPending = false;
        var vertices = ResolveVertices(pose);
        Publish(pose, vertices, Commit(pose, vertices), preview: false);
    }

    private (PanelCorrectionStep Right, PanelCorrectionStep Left) Commit(CharacterSample pose, SceneVertex[]? vertices)
    {
        var result = Evaluate(pose, vertices, right, left);
        committed = (pose.BoneWorldMatrices, pose.SkinMorphs, result.Right, result.Left);
        return result;
    }

    private static bool SameInputs(CharacterSample pose, Matrix4x4[] bones, MorphPose? morphs)
        => ReferenceEquals(morphs, pose.SkinMorphs)
            && MemoryMarshal.AsBytes(bones.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(pose.BoneWorldMatrices.AsSpan()));

    public void Preview(Formats.PmxModel model, CharacterSample pose, CharacterSample? origin, bool binding = false)
    {
        var vertices = ResolveVertices(pose);
        // A new mode needs the same starting history it would have received before the
        // edit. Only the visible draft is delivered. Never demand a full hidden skin.
        if (binding && origin != null)
            Commit(origin, origin.Deformation is { IsMaterialized: false } ? null
                : origin.Deformation?.Materialize() ?? origin.Vertices);

        if (committed is { } prior && SameInputs(pose, prior.Bones, prior.Morphs))
        {
            // Undoing the draft also restores any release in progress, at exactly its old age.
            Publish(pose, vertices, (prior.Right, prior.Left), preview: true);
            return;
        }

        // A draft is a replacement display, not another endpoint of the sweep. Evaluate it
        // statically with the same permissions. Never decay or overwrite the live history.
        var pair = draft ??= CreatePair(model);
        // A fractional display can differ from the last tick even after undo. Hold
        // release at its current age, but reapply limits on the actual displayed sheet.
        if (origin == null || SameInputs(pose, origin.BoneWorldMatrices, origin.SkinMorphs))
        {
            pair.Right.HoldReleaseFrom(right);
            pair.Left.HoldReleaseFrom(left);
        }
        var result = Evaluate(pose, vertices, pair.Right, pair.Left);
        pair.Right.Reset();
        pair.Left.Reset();
        Publish(pose, vertices, result, preview: true);
    }

    private SceneVertex[]? ResolveVertices(CharacterSample pose)
    {
        var deferred = pose.Deformation;
        bool full = deferred is null || deferred.IsMaterialized;
        foreach (var consumer in consumers) full |= consumer.RequiresCpuVertices;

        // Resolve demand before either side can touch a local vertex. Never expose the
        // caller-owned mutable copy of a deferred CPU reference.
        return full ? deferred?.Materialize() ?? pose.Vertices : null;
    }

    private static (PanelCorrectionStep Right, PanelCorrectionStep Left) Evaluate(CharacterSample pose,
        SceneVertex[]? vertices, PmxPanelCorrection right, PmxPanelCorrection left)
    {
        if (vertices == null || !(right.HasPanels || left.HasPanels)) return (right.Step(pose), left.Step(pose));
        var positions = Array.ConvertAll(vertices, vertex => vertex.Position);
        var bones = Array.ConvertAll(pose.BoneWorldMatrices, bone => bone.Translation);
        return (right.Step(positions, bones), left.Step(positions, bones));
    }

    private void Publish(CharacterSample pose, SceneVertex[]? vertices,
        (PanelCorrectionStep Right, PanelCorrectionStep Left) result, bool preview)
    {
        var frame = new PanelContactFrame(++version, pose.Deformation, result.Right, result.Left) { IsPreview = preview };
        HasPreview = preview;
        foreach (var consumer in consumers) consumer.Consume(frame, vertices);
    }
}

public sealed partial class CharacterAnimationController
{
    internal PanelContactPlayback? PanelContacts { get; private set; }

    // The scene can retain the previous vertex storage for equal palettes. Keep its
    // local cache with it, even across unpublished bone-only boundaries.
    private CharacterSample? displayedSkin;

    private CharacterSample MatchDisplayedSkin(CharacterSample sample)
    {
        if (displayedSkin?.Deformation is not { } prior || sample.Deformation is not { } next
            || ReferenceEquals(prior, next) || !prior.HasSameInputs(next)) return sample;
        return new(prior, sample.BoneWorldMatrices, sample.SkinMatrices, displayedSkin.LocalSkin!)
            { Attachments = sample.Attachments, SkinMorphs = sample.SkinMorphs };
    }

    internal void BindPanelContacts(PanelContactPlayback? playback)
    {
        if (playback != null)
        {
            var pose = MatchDisplayedSkin(sampledPose ?? throw new InvalidOperationException("A completed pose is required."));
            if (draftOrigin != null) playback.Preview(model, pose, draftOrigin, binding: true);
            else playback.Step(pose);
            // Mode changes publish the old location first. The next tick is still a cut.
            if (PanelContacts?.TeleportPending == true) playback.MarkTeleport();
        }
        PanelContacts = playback;
    }

    private CharacterSample? draftOrigin;

    internal CharacterSample? CaptureDraftOrigin()
        => draftOrigin ?? (sampledPose == null ? null : MatchDisplayedSkin(sampledPose));

    internal void PreviewPanelContacts(CharacterSample? origin)
    {
        draftOrigin = origin;
        PanelContacts?.Preview(model, MatchDisplayedSkin(sampledPose!), origin);
    }

    // Resuming with less than a tick can replace the draft before the next Step.
    internal void RefreshPanelPreview()
    {
        if (PanelContacts is { HasPreview: true } contacts)
            contacts.Preview(model, MatchDisplayedSkin(sampledPose!), origin: null);
    }

    internal void ResetPanelContacts() => PanelContacts?.Reset(MatchDisplayedSkin(sampledPose!));
    internal void PublishPanelContacts() => PanelContacts?.Step(MatchDisplayedSkin(sampledPose!));
}

public sealed partial class SceneAnimationSession
{
    // Only for a seek within the same scene. Bind after stabilization, on the owner thread,
    // so warmup ticks and discarded background candidates never reach live consumers.
    internal void RestartPanelContactsOn(SceneAnimationSession candidate)
    {
        for (int i = 0; i < entries.Length; i++)
            if (entries[i].Controller?.PanelContacts is { } contacts)
                candidate.entries[i].Controller!.BindPanelContacts(contacts.Restart(entries[i].Motion!.Model));
    }

    /// <summary>Mark a discontinuous change of the bound actor's local pose before the next
    /// physics step. Pause, display refreshes and mode changes keep the marker. A seek or
    /// clock jump seeds contacts immediately. Disconnecting the stream retires its marker.
    /// Does not move bodies, advance time or infer cuts from motion speed.</summary>
    public void MarkPanelContactTeleport(Guid objectId)
    {
        RequireHealthy();
        var contacts = entries[Index(objectId)].Controller?.PanelContacts
            ?? throw new InvalidOperationException("Bind panel consumers before marking a teleport.");
        contacts.MarkTeleport();
    }

    /// <summary>Opt in for the currently bound rigid actor. Supplies the current sample,
    /// each seek or clock jump seed, every executed physics step and temporary previews
    /// (bone edits and fractional loop crossings).
    /// An empty list disconnects the stream.
    /// Replace the motion to retire its binding. Change consumer demand between advances
    /// without rebinding to preserve history. This pass does not edit the rendered scene.</summary>
    public void SetPanelContactConsumers(Guid objectId, IEnumerable<IPanelContactConsumer> consumers,
        ContactMode mode = ContactMode.Off, string? modelSha256 = null, LimbProfile? profile = null)
    {
        RequireHealthy();
        ArgumentNullException.ThrowIfNull(consumers);
        var targets = consumers.ToArray();
        if (targets.Any(c => c is null)) throw new ArgumentException("Null contact consumer.", nameof(consumers));
        var entry = entries[Index(objectId)];
        if (entry.Controller is not { SupportsPhysics: true, PhysicsEnabled: true } controller)
            throw new InvalidOperationException("Panel playback requires an active rigid actor.");
        if (targets.Length == 0)
        {
            controller.BindPanelContacts(null);
            return;
        }
        var model = entry.Motion!.Model;
        var right = profile is null ? PmxContacts.PrepareAutomatic(model, LimbSide.Right, mode)
            : PmxContacts.PrepareAutomatic(model, LimbSide.Right, mode,
                modelSha256 ?? throw new ArgumentNullException(nameof(modelSha256)), profile);
        var left = new PmxPanelCorrection(model, LimbSide.Left, mode, right.Mapping);
        controller.BindPanelContacts(new(right, left, targets));
    }
}
