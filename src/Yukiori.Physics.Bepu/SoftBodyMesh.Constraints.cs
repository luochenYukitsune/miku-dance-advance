// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics.Bepu;

internal sealed partial class SoftBodyMesh
{
    // XPBD compliance is constant in physical time. A PMX coefficient k in (0,1)
    // is calibrated against unit mass at the playback solver's 120 Hz reference step.
    private static double Compliance(double stiffness, double scale, float dt)
    {
        double k = Math.Clamp(stiffness, 0, 1);
        double stepRatio = CharacterPhysicsSession.FixedStepSeconds / dt;
        return (1 - k) / k * scale * stepRatio * stepRatio;
    }

    private void SolveVelocities()
    {
        foreach (ref readonly var edge in edges.AsSpan())
        {
            float k = Math.Clamp(edge.Stiffness, 0, 1);
            double weights = (double)InverseMass[edge.A] + InverseMass[edge.B];
            if (k == 0 || weights == 0) continue;
            Vector3 offset = Positions[edge.B] - Positions[edge.A];
            float length = Length(offset);
            if (length == 0) continue;
            var direction = offset / length;
            double relativeSpeed = Dot(Velocities[edge.B] - Velocities[edge.A], direction);
            double impulse = k * relativeSpeed / weights;
            Velocities[edge.A] += direction * (float)(InverseMass[edge.A] * impulse);
            Velocities[edge.B] -= direction * (float)(InverseMass[edge.B] * impulse);
        }
    }

    private void SolveInternal(float dt)
    {
        foreach (ref var e in edges.AsSpan())
        {
            double weights = (double)InverseMass[e.A] + InverseMass[e.B];
            if (e.Stiffness <= 0 || weights == 0) continue;
            var offset = Positions[e.B] - Positions[e.A];
            float length = Length(offset);
            Vector3 direction;
            if (length > 0) direction = offset / length;
            else if (e.Rest > 0)
            {
                var restOffset = rest[e.B] - rest[e.A];
                float restLength = Length(restOffset);
                if (restLength == 0) continue;
                direction = restOffset / restLength;
            }
            else continue;
            double alpha = Compliance(e.Stiffness, 1, dt);
            double delta = (e.Rest - length - alpha * e.Lambda) / (weights + alpha);
            e.Lambda += delta;
            Positions[e.A] -= direction * (float)(InverseMass[e.A] * delta);
            Positions[e.B] += direction * (float)(InverseMass[e.B] * delta);
        }
        foreach (ref var f in faces.AsSpan())
        {
            if (f.Stiffness <= 0) continue;
            var a = Positions[f.A]; var b = Positions[f.B]; var c = Positions[f.C];
            var cross = Vector3.Cross(b - a, c - a);
            float twiceArea = Length(cross);
            if (twiceArea == 0) continue;
            var halfNormal = cross / twiceArea * .5f;
            var da = Vector3.Cross(halfNormal, c - b);
            var db = Vector3.Cross(halfNormal, a - c);
            var dc = Vector3.Cross(halfNormal, b - a);
            double weights = InverseMass[f.A] * Dot(da, da) + InverseMass[f.B] * Dot(db, db) + InverseMass[f.C] * Dot(dc, dc);
            if (weights == 0) continue;
            double alpha = Compliance(f.Stiffness, f.Rest, dt);
            double delta = (f.Rest - .5 * twiceArea - alpha * f.Lambda) / (weights + alpha);
            f.Lambda += delta;
            Positions[f.A] += da * (float)(InverseMass[f.A] * delta);
            Positions[f.B] += db * (float)(InverseMass[f.B] * delta);
            Positions[f.C] += dc * (float)(InverseMass[f.C] * delta);
        }
        foreach (var shell in shells)
        {
            double volumeControl = Math.Max(Settings.Config[5], 0);
            if (shell.Stiffness <= 0 || volumeControl == 0) continue;
            double volume = SignedVolume(shell.Faces, Positions[shell.Nodes[0]]);
            VolumeGradients(shell);
            double weights = 0;
            foreach (int node in shell.Nodes) weights += InverseMass[node] * Dot(gradients[node], gradients[node]);
            if (weights == 0) continue;
            double stiffness = Math.Clamp(shell.Stiffness, 0, 1) * Math.Min(volumeControl, 1);
            double alpha = Compliance(stiffness, Math.Pow(Math.Abs(shell.Rest), 4d / 3), dt) / Math.Max(volumeControl, 1);
            double delta = (shell.Rest - volume - alpha * shell.Lambda) / (weights + alpha);
            shell.Lambda += delta;
            foreach (int node in shell.Nodes) Positions[node] += gradients[node] * (float)(InverseMass[node] * delta);
        }
    }

    private static double Dot(Vector3 a, Vector3 b) => (double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z;

    private double SignedVolume(int[] shellFaces, Vector3 origin)
    {
        double sixVolume = 0;
        foreach (int index in shellFaces)
        {
            ref readonly var face = ref faces[index];
            sixVolume += Dot(Positions[face.A] - origin, Vector3.Cross(Positions[face.B] - origin, Positions[face.C] - origin));
        }
        return sixVolume / 6;
    }

    private void VolumeGradients(Shell shell)
    {
        foreach (int node in shell.Nodes) gradients[node] = default;
        foreach (int index in shell.Faces)
        {
            ref readonly var face = ref faces[index];
            var gradient = Vector3.Cross(Positions[face.B] - Positions[face.A], Positions[face.C] - Positions[face.A]) / 6f;
            gradients[face.A] += gradient; gradients[face.B] += gradient; gradients[face.C] += gradient;
        }
    }
}
