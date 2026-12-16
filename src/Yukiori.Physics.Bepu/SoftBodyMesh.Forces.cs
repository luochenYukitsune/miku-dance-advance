// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics.Bepu;

internal sealed partial class SoftBodyMesh
{
    private void ApplyForces(float dt)
    {
        float drag = Math.Max(Settings.Config[2], 0), lift = Math.Max(Settings.Config[3], 0);
        if (drag > 0 || lift > 0)
        {
            Array.Clear(forces);
            int model = Settings.AeroModel;
            if (model <= 2)
            {
                UpdateNormals();
                for (int i = 0; i < Positions.Length; ++i)
                {
                    float speed = Length(Velocities[i]);
                    if (speed == 0 || Pinned[i]) continue;
                    var normal = model == 0 ? Velocities[i] / speed : normals[i];
                    forces[i] += AeroForce(Velocities[i], normal, areas[i], model == 1, drag, lift);
                }
            }
            else
            {
                foreach (ref readonly var f in faces.AsSpan())
                {
                    var velocity = (Velocities[f.A] + Velocities[f.B] + Velocities[f.C]) / 3;
                    var cross = Vector3.Cross(Positions[f.B] - Positions[f.A], Positions[f.C] - Positions[f.A]);
                    float length = Length(cross);
                    if (length == 0) continue;
                    var force = AeroForce(velocity, cross / length, length * .5f, model == 3, drag, lift) / 3;
                    forces[f.A] += force; forces[f.B] += force; forces[f.C] += force;
                }
            }
            for (int i = 0; i < Positions.Length; ++i)
            {
                if (Pinned[i]) continue;
                var delta = forces[i] * (InverseMass[i] * dt);
                float change = Length(delta), speed = Length(Velocities[i]);
                if (change > speed && speed > 0) delta *= speed / change;
                Velocities[i] += delta;
            }
        }
        float pressure = Settings.Config[4];
        if (pressure == 0) return;
        foreach (var shell in shells)
        {
            double signedVolume = SignedVolume(shell.Faces, Positions[shell.Nodes[0]]);
            double volume = Math.Abs(signedVolume);
            // A collapsed chamber has no finite pressure equilibrium. Push outward from the
            // current enclosed cavity so positive pressure always inflates |V| away from zero.
            if (volume == 0) continue;
            double strength = pressure * Math.Sign(signedVolume) * (double)dt / volume;
            VolumeGradients(shell);
            foreach (int i in shell.Nodes) Velocities[i] += gradients[i] * (float)(strength * InverseMass[i]);
        }
    }

    private static Vector3 AeroForce(Vector3 velocity, Vector3 normal, float area, bool twoSided, float drag, float lift)
    {
        float speed = Length(velocity);
        if (speed == 0 || area == 0) return default;
        double facing = Dot(velocity, normal);
        if (twoSided && facing < 0) { normal = -normal; facing = -facing; }
        if (facing <= 0) return default;
        // Still air at 1.2 kg/m3. Projected area controls the impulse on each exposed side.
        double dynamicPressure = .6 * area * facing * speed;
        var direction = velocity / speed;
        return direction * (float)(-dynamicPressure * drag) + normal * (float)(-dynamicPressure * lift);
    }

    private void MatchShape(int[] nodes, float strength)
    {
        if (strength <= 0 || nodes.Length < 2) return;
        double total = 0, px = 0, py = 0, pz = 0, rx = 0, ry = 0, rz = 0;
        foreach (int i in nodes)
        {
            double w = nodeMass[i];
            total += w;
            px += w * Positions[i].X; py += w * Positions[i].Y; pz += w * Positions[i].Z;
            rx += w * rest[i].X; ry += w * rest[i].Y; rz += w * rest[i].Z;
        }
        var center = new Vector3((float)(px / total), (float)(py / total), (float)(pz / total));
        var reference = new Vector3((float)(rx / total), (float)(ry / total), (float)(rz / total));
        double xx = 0, xy = 0, xz = 0, yx = 0, yy = 0, yz = 0, zx = 0, zy = 0, zz = 0;
        foreach (int i in nodes)
        {
            Vector3 a = rest[i] - reference, b = Positions[i] - center;
            double w = nodeMass[i] / total;
            xx += w * a.X * b.X; xy += w * a.X * b.Y; xz += w * a.X * b.Z;
            yx += w * a.Y * b.X; yy += w * a.Y * b.Y; yz += w * a.Y * b.Z;
            zx += w * a.Z * b.X; zy += w * a.Z * b.Y; zz += w * a.Z * b.Z;
        }
        // Horn's symmetric quaternion eigensystem fits a proper rotation even for flat cloth.
        Span<double> d = stackalloc double[16]
        {
            xx + yy + zz, yz - zy, zx - xz, xy - yx,
            yz - zy, xx - yy - zz, xy + yx, zx + xz,
            zx - xz, xy + yx, yy - xx - zz, yz + zy,
            xy - yx, zx + xz, yz + zy, zz - xx - yy
        };
        Span<double> v = stackalloc double[16];
        v.Clear(); v[0] = v[5] = v[10] = v[15] = 1;
        for (int sweep = 0; sweep < 12; ++sweep)
        {
            bool changed = false;
            for (int a = 0; a < 3; ++a)
                for (int b = a + 1; b < 4; ++b)
                {
                    double off = d[a * 4 + b], da = d[a * 4 + a], db = d[b * 4 + b];
                    if (off == 0 || Math.Abs(off) <= 1e-15 * (Math.Abs(da) + Math.Abs(db))) continue;
                    changed = true;
                    double angle = .5 * Math.Atan2(2 * off, db - da), c = Math.Cos(angle), s = Math.Sin(angle);
                    d[a * 4 + a] = c * c * da - 2 * c * s * off + s * s * db;
                    d[b * 4 + b] = s * s * da + 2 * c * s * off + c * c * db;
                    d[a * 4 + b] = d[b * 4 + a] = 0;
                    for (int k = 0; k < 4; ++k)
                    {
                        if (k != a && k != b)
                        {
                            double x = d[k * 4 + a], y = d[k * 4 + b];
                            d[k * 4 + a] = d[a * 4 + k] = c * x - s * y;
                            d[k * 4 + b] = d[b * 4 + k] = s * x + c * y;
                        }
                        double u = v[k * 4 + a], t = v[k * 4 + b];
                        v[k * 4 + a] = c * u - s * t; v[k * 4 + b] = s * u + c * t;
                    }
                }
            if (!changed) break;
        }
        int largest = 0;
        for (int i = 1; i < 4; ++i)
            if (d[i * 4 + i] > d[largest * 4 + largest]) largest = i;
        var rotation = Quaternion.Normalize(new((float)v[4 + largest], (float)v[8 + largest], (float)v[12 + largest], (float)v[largest]));
        foreach (int i in nodes)
            if (!Pinned[i])
            {
                var goal = center + Vector3.Transform(rest[i] - reference, rotation);
                Positions[i] += (goal - Positions[i]) * strength;
            }
    }
}
