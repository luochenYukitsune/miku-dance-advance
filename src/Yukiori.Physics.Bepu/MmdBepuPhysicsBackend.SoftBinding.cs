// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics.Bepu;

public sealed partial class MmdBepuPhysicsBackend
{
    private sealed class SoftBinding : ICharacterSoftBodyBinding
    {
        private MmdBepuPhysicsBackend? owner;
        private World? world;
        private int[] slots;
        private SoftBodyComponent[] components = [];
        private CoupledSoftBoundary[] boundaries = [];
        private (int Component, int Node, int Body)[] near = [];
        private Vector3[] targets = [];
        private FrozenNodes[]? history;
        public SoftBodyMesh[] Meshes { get; private set; } = [];
        public bool Frozen => history is not null;
        public bool Initialized { get; private set; }
        public bool SupportsFrozenCollisionSurface => true;
        public IReadOnlyList<string> Diagnostics { get; private set; } = Array.Empty<string>();

        public SoftBinding(MmdBepuPhysicsBackend owner, World world, int[] slots)
        {
            this.owner = owner;
            this.world = world;
            this.slots = slots;
        }

        public bool ReferencesSlot(int slot) => Array.IndexOf(slots, slot) >= 0;

        private void RequireLive(bool content = true)
        {
            ObjectDisposedException.ThrowIf(owner is null, this);
            ObjectDisposedException.ThrowIf(!ReferenceEquals(owner.RequireWorld(), world), this);
            if (content && !Initialized)
                throw new InvalidOperationException("Initialize the attached soft content before sampling or updating it.");
        }

        public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, ReadOnlySpan<Vector3> worldSkinnedPositions)
        {
            RequireLive(content: false);
            ArgumentNullException.ThrowIfNull(definitions);
            var source = definitions.ToArray();
            foreach (var d in source)
            {
                ArgumentNullException.ThrowIfNull(d);
                foreach (var a in d.Anchors)
                    if ((uint)a.BodyIndex >= (uint)slots.Length) throw new ArgumentException("Anchor index exceeds the actor's rigid slot mapping.", nameof(definitions));
            }

            var groups = SoftBodyComponent.Build(source);
            SoftBodyComponent.ValidateTargets(groups, worldSkinnedPositions);
            var meshes = new SoftBodyMesh[groups.Length];
            var edges = new CoupledSoftBoundary[groups.Length];
            var nodes = new Dictionary<int, (int Component, int Node)>();
            int targetCount = 0;
            for (int i = 0; i < groups.Length; ++i)
            {
                var mesh = meshes[i] = new SoftBodyMesh(groups[i], worldSkinnedPositions);
                ValidateGeometry(mesh, worldSkinnedPositions, pinsOnly: false);
                edges[i] = new CoupledSoftBoundary(world!, slots, groups[i], mesh, owner!.groundY);
                for (int j = 0; j < mesh.Ids.Length; ++j)
                {
                    int id = mesh.Ids[j];
                    nodes.Add(id, (i, j));
                    targetCount = Math.Max(targetCount, id + 1);
                }
            }

            // PMX applies Near in source-record and anchor order, including repeated pairs.
            var commands = new List<(int, int, int)>();
            var dynamicPulls = new Dictionary<int, List<string>>();
            for (int i = 0; i < source.Length; ++i)
                for (int j = 0; j < source[i].Anchors.Count; ++j)
                {
                    var a = source[i].Anchors[j];
                    if (!a.NearMode) continue;
                    var node = nodes[a.VertexIndex];
                    commands.Add((node.Component, node.Node, a.BodyIndex));
                    var bodyDefinition = world!.BodyAt(slots[a.BodyIndex]).Definition;
                    if (bodyDefinition.Mode == PhysicsBodyMode.Kinematic || bodyDefinition.Mass <= 0) continue;
                    if (!dynamicPulls.TryGetValue(a.BodyIndex, out var locations)) dynamicPulls.Add(a.BodyIndex, locations = []);
                    locations.Add($"soft {i} '{source[i].Name}' anchor {j} vertex {a.VertexIndex}");
                }
            var messages = dynamicPulls.Where(p => p.Value.Count > 1).Select(p =>
                $"Dynamic Near rigid {p.Key} has multiple pull locations ({string.Join(", ", p.Value)}). The last authored pair determines the origin.").ToArray();
            var diagnostics = Array.AsReadOnly(messages);
            var candidateNear = commands.ToArray();
            var candidateTargets = new Vector3[targetCount];
            foreach (var mesh in meshes)
                foreach (int id in mesh.Ids) candidateTargets[id] = worldSkinnedPositions[id];
            var candidateHistory = Frozen ? Freeze(meshes) : null;

            components = groups;
            Meshes = meshes;
            boundaries = edges;
            near = candidateNear;
            targets = candidateTargets;
            history = candidateHistory;
            Diagnostics = diagnostics;
            Initialized = true;
        }

        public void SetTargets(ReadOnlySpan<Vector3> worldSkinnedPositions)
        {
            RequireLive();
            SoftBodyComponent.ValidateTargets(components, worldSkinnedPositions);
            if (Frozen) return;
            foreach (var mesh in Meshes) ValidateGeometry(mesh, worldSkinnedPositions, pinsOnly: true);
            foreach (var mesh in Meshes)
                for (int i = 0; i < mesh.Ids.Length; ++i)
                {
                    int id = mesh.Ids[i];
                    targets[id] = worldSkinnedPositions[id];
                    if (!mesh.Pinned[i]) continue;
                    mesh.Positions[i] = mesh.Previous[i] = targets[id];
                    mesh.Velocities[i] = Vector3.Zero;
                }
        }

        public IReadOnlyList<SoftBodySample> Sample()
        {
            RequireLive();
            var samples = new SoftBodySample[Meshes.Length];
            for (int i = 0; i < samples.Length; ++i) samples[i] = Meshes[i].Sample();
            return samples;
        }

        public void Advance(float dt, Vector3 gravity)
        {
            for (int i = 0; i < Meshes.Length; ++i)
            {
                if (!Frozen)
                {
                    boundaries[i].BeginSubstep();
                    Meshes[i].Step(dt, gravity, targets, boundaries[i]);
                }
                boundaries[i].ProjectRigidFaces(Meshes[i], Frozen, dt);
            }
        }

        // All bindings register before any soft solve: a different actor or component may
        // constrain the same rigid slot whose origin will be replaced at the end of the step.
        public void MarkDynamicNearBodies()
        {
            foreach (var command in near)
            {
                var body = world!.BodyAt(slots[command.Body]);
                if (!body.Immovable) body.HasSoftNearThisStep = true;
            }
        }

        public void ApplyNear()
        {
            if (Frozen) return;
            foreach (var command in near) boundaries[command.Component].Near(command.Node, command.Body);
        }

        private sealed record FrozenNodes(Vector3[] Positions, Vector3[] Previous, Vector3[] Velocities, float[] InverseMass);

        private static FrozenNodes[] Freeze(SoftBodyMesh[] meshes)
        {
            var snapshot = new FrozenNodes[meshes.Length];
            for (int i = 0; i < meshes.Length; ++i)
            {
                var mesh = meshes[i];
                snapshot[i] = new(mesh.Positions.ToArray(), mesh.Previous.ToArray(), mesh.Velocities.ToArray(), mesh.InverseMass.ToArray());
            }
            foreach (var mesh in meshes)
            {
                mesh.Positions.CopyTo(mesh.Previous, 0);
                Array.Clear(mesh.Velocities);
                Array.Clear(mesh.InverseMass);
            }
            return snapshot;
        }

        public void SetFrozen(bool frozen)
        {
            RequireLive();
            if (frozen == Frozen) return;
            if (frozen) history = Freeze(Meshes);
            else
            {
                for (int i = 0; i < Meshes.Length; ++i)
                {
                    var mesh = Meshes[i];
                    var saved = history![i];
                    saved.Positions.CopyTo(mesh.Positions, 0);
                    saved.Previous.CopyTo(mesh.Previous, 0);
                    saved.Velocities.CopyTo(mesh.Velocities, 0);
                    saved.InverseMass.CopyTo(mesh.InverseMass, 0);
                }
                history = null;
            }
        }

        public void ValidateFrozenCollisionSurface(ReadOnlySpan<Vector3> worldPositions)
        {
            RequireLive();
            SoftBodyComponent.ValidateTargets(components, worldPositions);
            foreach (var mesh in Meshes) ValidateGeometry(mesh, worldPositions, pinsOnly: false);
        }

        public void SetFrozenCollisionSurface(ReadOnlySpan<Vector3> worldPositions)
        {
            RequireLive();
            if (!Frozen) throw new InvalidOperationException("Freeze the attached content before updating collision geometry.");
            ValidateFrozenCollisionSurface(worldPositions);
            foreach (var mesh in Meshes)
                for (int i = 0; i < mesh.Ids.Length; ++i)
                    mesh.Previous[i] = mesh.Positions[i] = worldPositions[mesh.Ids[i]];
        }

        private static void ValidateGeometry(SoftBodyMesh mesh, ReadOnlySpan<Vector3> targets, bool pinsOnly)
        {
            for (int i = 0; i < mesh.Ids.Length; ++i)
                ValidateBounds(SurfacePoint(mesh, targets, i, pinsOnly), mesh.Settings.Margin);
            for (int i = 0; i < mesh.Triangles.Length; i += 3)
                ValidateFace(SurfacePoint(mesh, targets, mesh.Triangles[i], pinsOnly),
                    SurfacePoint(mesh, targets, mesh.Triangles[i + 1], pinsOnly),
                    SurfacePoint(mesh, targets, mesh.Triangles[i + 2], pinsOnly));
        }

        private static Vector3 SurfacePoint(SoftBodyMesh mesh, ReadOnlySpan<Vector3> targets, int node, bool pinsOnly)
            => !pinsOnly || mesh.Pinned[node] ? targets[mesh.Ids[node]] : mesh.Positions[node];

        private static void ValidateFace(Vector3 a, Vector3 b, Vector3 c)
        {
            if (!float.IsFinite(Vector3.Cross(b - a, c - a).LengthSquared()))
                throw new ArgumentException("Soft collision face exceeds float storage.");
        }

        private static void ValidateBounds(Vector3 point, float margin)
        {
            var abs = Vector3.Abs(point);
            if (!PhysicsMath.Finite(point) || (double)Math.Max(abs.X, Math.Max(abs.Y, abs.Z)) + margin > float.MaxValue)
                throw new ArgumentException("Soft collision bounds exceed float storage.");
        }

        public void Rebase(Matrix4x4 worldDelta)
        {
            RequireLive();
            PhysicsMath.ValidateRigid(worldDelta, nameof(worldDelta));
            for (int i = 0; i < Meshes.Length; ++i)
            {
                var mesh = Meshes[i];
                mesh.ValidateRebase(worldDelta);
                for (int j = 0; j < mesh.Ids.Length; j++)
                {
                    ValidateBounds(Vector3.Transform(mesh.Positions[j], worldDelta), mesh.Settings.Margin);
                    ValidateBounds(Vector3.Transform(targets[mesh.Ids[j]], worldDelta), 0);
                }
                if (history is null) continue;
                var saved = history[i];
                for (int j = 0; j < saved.Positions.Length; j++)
                {
                    ValidateBounds(Vector3.Transform(saved.Positions[j], worldDelta), mesh.Settings.Margin);
                    ValidateBounds(Vector3.Transform(saved.Previous[j], worldDelta), 0);
                    ValidateBounds(Vector3.TransformNormal(saved.Velocities[j], worldDelta), 0);
                }
                for (int j = 0; j < mesh.Triangles.Length; j += 3)
                    ValidateFace(Vector3.Transform(saved.Positions[mesh.Triangles[j]], worldDelta),
                        Vector3.Transform(saved.Positions[mesh.Triangles[j + 1]], worldDelta),
                        Vector3.Transform(saved.Positions[mesh.Triangles[j + 2]], worldDelta));
            }

            for (int i = 0; i < Meshes.Length; ++i)
            {
                var mesh = Meshes[i];
                mesh.Rebase(worldDelta);
                foreach (int id in mesh.Ids) targets[id] = Vector3.Transform(targets[id], worldDelta);
                if (history is null) continue;
                var saved = history[i];
                for (int j = 0; j < saved.Positions.Length; ++j)
                {
                    saved.Positions[j] = Vector3.Transform(saved.Positions[j], worldDelta);
                    saved.Previous[j] = Vector3.Transform(saved.Previous[j], worldDelta);
                    saved.Velocities[j] = Vector3.TransformNormal(saved.Velocities[j], worldDelta);
                }
            }
        }

        public void Dispose()
        {
            owner?.softBindings.Remove(this);
            owner = null;
            world = null;
            slots = [];
            components = [];
            Meshes = [];
            boundaries = [];
            near = [];
            targets = [];
            history = null;
            Diagnostics = Array.Empty<string>();
            Initialized = false;
        }
    }
}
