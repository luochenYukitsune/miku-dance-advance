// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Xunit;
using static Mda.Integration.Tests.BepuCrossChainScene;

namespace Mda.Integration.Tests;

public sealed class BepuCrossChainTests(ITestOutputHelper output)
{
    private static readonly bool[] OffOn = [false, true];
    private static readonly ProjectPhysicsBackend[] Backends = [ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SphereContactAndLateralPinsIndependentlyAlterPairedBoxChains(bool lockedMiddle)
    {
        var trials = new Dictionary<(ProjectPhysicsBackend, bool, bool), Sample[]>();
        foreach (var backend in Backends)
        foreach (bool contact in OffOn)
        foreach (bool cross in OffOn)
            trials[(backend, contact, cross)] = Run(backend, contact, cross, lockedMiddle);

        var summary = new List<string>
        {
            "backend,contact,cross,tip_left_rmse_vs_bullet,tip_right_rmse_vs_bullet,tip_left_peak_vs_bullet,tip_right_peak_vs_bullet," +
            "left_z_amplitude,right_z_amplitude,right_minus_left_phase_deg,chain_anchor_rms,cross_anchor_rms,peak_depth,peak_depth_rms"
        };
        string? folder = Environment.GetEnvironmentVariable("MMD_CROSS_CHAIN_RESULTS");
        if (lockedMiddle && !string.IsNullOrWhiteSpace(folder)) folder = Path.Combine(folder, "locked-middle");
        if (!string.IsNullOrWhiteSpace(folder)) Directory.CreateDirectory(folder);
        if (lockedMiddle) summary[0] += ",middle_angle_rms_rad,cross_limit_violation_rms";
        foreach (var ((backend, contact, cross), samples) in trials)
        {
            var reference = trials[(ProjectPhysicsBackend.Bullet, contact, cross)];
            var moving = samples.Skip(Rest + 1).ToArray();
            var tipErrors = new[] { 0, 1 }.Select(side => moving.Select((s, t) =>
                (double)Vector3.Distance(s.Tips[side], reference[t + Rest + 1].Tips[side])).ToArray()).ToArray();
            var left = DriveHarmonic(samples, 0);
            var right = DriveHarmonic(samples, 1);
            double phase = Math.IEEERemainder((right.Phase - left.Phase) * 180 / Math.PI, 360);
            double[] maxDepth = moving.Select(s => (double)s.Depths.Max()).ToArray();
            double chainRms = Rms(moving.SelectMany(s => s.ChainGaps).Select(x => (double)x));
            double crossRms = Rms(moving.SelectMany(s => s.CrossGaps).Select(x => (double)x));
            summary.Add(FormattableString.Invariant(
                $"{backend},{(contact ? 1 : 0)},{(cross ? 1 : 0)},{Rms(tipErrors[0]):G9},{Rms(tipErrors[1]):G9},{tipErrors[0].Max():G9},{tipErrors[1].Max():G9},{left.Amplitude:G9},{right.Amplitude:G9},{phase:G9},{chainRms:G9},{crossRms:G9},{maxDepth.Max():G9},{Rms(maxDepth):G9}"));
            if (lockedMiddle)
            {
                double angle = Rms(moving.SelectMany(s => s.MiddleAngles).Select(x => (double)x));
                double excess = Rms(moving.SelectMany(s => s.CrossExcess).Select(x => (double)x));
                summary[^1] += FormattableString.Invariant($",{angle:G9},{excess:G9}");
            }
            for (int side = 0; side < 2; side++)
                Assert.InRange(samples.Max(s => Vector3.Distance(s.Tips[side], samples[0].Tips[side])), 0, 2 * (Links + 1) * Pitch);
            Assert.True(left.Amplitude > .01 * Pitch && right.Amplitude > .01 * Pitch,
                $"{backend} contact={contact} cross={cross}: tip oscillation too small to interpret phase");
        }
        foreach (string line in summary) output.WriteLine(line);
        if (!string.IsNullOrWhiteSpace(folder))
        {
            File.WriteAllLines(Path.Combine(folder, "cross-chain-summary.csv"), summary);
            WriteTrajectories(Path.Combine(folder, "cross-chain-trajectory.csv"), trials, lockedMiddle);
        }

        foreach (var backend in Backends)
        foreach (bool other in OffOn)
        {
            var masked = trials[(backend, false, other)];
            var contact = trials[(backend, true, other)];
            Assert.Equal(0f, contact[0].Depths.Max());
            Assert.True(masked.Max(s => s.Depths.Max()) > .1 * Pitch, $"{backend} cross={other}: sphere missed chain");
            Assert.True(contact.Average(s => s.Depths.Max()) < masked.Average(s => s.Depths.Max()),
                $"{backend} cross={other}: enabling contact should reduce overlap");
            Assert.True(PeakTipDifference(masked, contact, 0) > .05 * Pitch, $"{backend} cross={other}: no sphere deflection");
            if (!other) Assert.InRange(PeakTipDifference(masked, contact, 1), 0, .0001f * Pitch);

            var unlinked = trials[(backend, other, false)];
            var linked = trials[(backend, other, true)];
            Assert.True(linked.Average(s => s.CrossGaps.Max()) < unlinked.Average(s => s.CrossGaps.Max()),
                $"{backend} contact={other}: lateral anchors did not converge");
            Assert.True(PeakTipDifference(unlinked, linked, 1) > .05 * Pitch, $"{backend} contact={other}: right tip uncoupled");
            if (lockedMiddle)
                Assert.True(linked.Average(s => s.CrossExcess.Max()) < unlinked.Average(s => s.CrossExcess.Max()),
                    $"{backend} contact={other}: lateral travel limits did not reduce excess separation");
        }
    }

    // Fundamental of the final three complete driven cycles, in world Z. Use equal tick weights and
    // omit the repeated endpoint. The signed phase is positive when the right tip leads the left.
    private static (double Amplitude, double Phase) DriveHarmonic(Sample[] samples, int side)
    {
        double cosine = 0, sine = 0;
        for (int t = Stop - 3 * Period; t < Stop; t++)
        {
            double angle = Math.Tau * ((t - Rest) % Period) / Period;
            double z = samples[t].Tips[side].Z;
            cosine += z * Math.Cos(angle);
            sine += z * Math.Sin(angle);
        }
        return (2 * Math.Sqrt(cosine * cosine + sine * sine) / (3 * Period), Math.Atan2(cosine, sine));
    }

    private static double Rms(IEnumerable<double> values) => Math.Sqrt(values.Average(x => x * x));

    private static float PeakTipDifference(Sample[] a, Sample[] b, int side) =>
        a.Zip(b, (x, y) => Vector3.Distance(x.Tips[side], y.Tips[side])).Max();

    private static void WriteTrajectories(string path, Dictionary<(ProjectPhysicsBackend, bool, bool), Sample[]> trials,
        bool lockedMiddle)
    {
        using var writer = File.CreateText(path);
        writer.WriteLine("backend,contact,cross,tick_120hz,side,link,body_x,body_y,body_z,qx,qy,qz,qw," +
            "tip_x,tip_y,tip_z,probe_x,probe_y,probe_z,chain_anchor_gap,cross_anchor_gap,sphere_depth" +
            (lockedMiddle ? ",middle_angle_rad,cross_limit_violation" : ""));
        foreach (var ((backend, contact, cross), samples) in trials)
        for (int tick = 0; tick < samples.Length; tick++)
        for (int side = 0; side < 2; side++)
        for (int link = 0; link < Links; link++)
        {
            var s = samples[tick];
            int ordinal = side * Links + link;
            var body = s.Bodies[ordinal];
            var p = body.Translation;
            var q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(body));
            var tip = s.Tips[side];
            var probe = s.ProbeCenter;
            string gap = link % 2 == 1 ? FormattableString.Invariant($"{s.CrossGaps[link / 2]:R}") : "";
            writer.Write(FormattableString.Invariant(
                $"{backend},{(contact ? 1 : 0)},{(cross ? 1 : 0)},{tick},{side},{link},{p.X:R},{p.Y:R},{p.Z:R},{q.X:R},{q.Y:R},{q.Z:R},{q.W:R},{tip.X:R},{tip.Y:R},{tip.Z:R},{probe.X:R},{probe.Y:R},{probe.Z:R},{s.ChainGaps[ordinal]:R},{gap},{s.Depths[ordinal]:R}"));
            if (lockedMiddle)
            {
                string excess = link % 2 == 1 ? FormattableString.Invariant($"{s.CrossExcess[link / 2]:R}") : "";
                writer.Write(FormattableString.Invariant($",{s.MiddleAngles[ordinal]:R},{excess}"));
            }
            writer.WriteLine();
        }
    }
}
