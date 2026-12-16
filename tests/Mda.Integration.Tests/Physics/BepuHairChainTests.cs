// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Globalization;
using System.Numerics;
using Yukiori.Application;
using Xunit;
using static Mda.Integration.Tests.BepuHairChainScene;

namespace Mda.Integration.Tests;

public sealed class BepuHairChainTests(ITestOutputHelper output)
{
    private sealed record Trial(ProjectPhysicsBackend Backend, Sample[] Contact, Sample[] Masked);

    [Fact]
    public void HeadTurnStopAndReturnReplaysWithShoulderContactAndReportsBulletError()
    {
        var trials = new List<Trial>();
        Sample[]? candidateReplay = null;
        foreach (var backend in new[] { ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.Bepu, ProjectPhysicsBackend.BepuMmd })
        {
            bool repeat = backend == ProjectPhysicsBackend.BepuMmd;
            var (contact, replay) = Run(backend, shoulderContact: true, replay: repeat);
            var (masked, _) = Run(backend, shoulderContact: false);
            trials.Add(new(backend, contact, masked));
            if (repeat) candidateReplay = replay;
        }

        var bullet = trials.Single(trial => trial.Backend == ProjectPhysicsBackend.Bullet);
        var summary = new List<string>
        {
            "backend,tip_rmse_vs_bullet,tip_peak_error_vs_bullet,stop_peak_excursion,final_30_tick_rest_rmse," +
            "settling_ticks_after_neutral_within_0.1_link,peak_penetration,masked_peak_penetration,on_off_peak_tip_distance," +
            string.Join(",", Enumerable.Range(0, Links).Select(link => $"link_{link}_angle_rmse_vs_bullet_deg"))
        };
        foreach (var trial in trials) summary.Add(Summarize(trial, bullet));
        foreach (string line in summary) output.WriteLine(line);
        string? folder = Environment.GetEnvironmentVariable("MMD_HAIR_CHAIN_RESULTS");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, "hair-chain-summary.csv"), summary);
            WriteTrajectory(Path.Combine(folder, "hair-chain-trajectory.csv"), trials, bullet);
        }

        foreach (var trial in trials)
        {
            float maskedDepth = trial.Masked.Max(sample => sample.MaxPenetration);
            float contactDepth = trial.Contact.Max(sample => sample.MaxPenetration);
            // At rest the chain clears the shoulder. The same motion with the sole pair masked must
            // pass inside the sphere by a resolved fraction of a segment, then diverge when enabled.
            Assert.Equal(0f, trial.Contact[0].MaxPenetration);
            Assert.True(maskedDepth > .05f * LinkLength, $"{trial.Backend}: masked peak depth {maskedDepth}");
            Assert.True(contactDepth < maskedDepth, $"{trial.Backend}: contact {contactDepth}, masked {maskedDepth}");
            Assert.True(MaxTipDifference(trial) > .05f * LinkLength, $"{trial.Backend}: shoulder did not deflect the chain");
            Assert.True(StopExcursion(trial.Contact) > .01f * LinkLength, $"{trial.Backend}: no follow-through after stop");
        }

        var candidate = trials.Single(trial => trial.Backend == ProjectPhysicsBackend.BepuMmd);
        var prototype = trials.Single(trial => trial.Backend == ProjectPhysicsBackend.Bepu);
        // Relative gates for this authored motion only. Both candidate and prototype use the same Bullet reference.
        Assert.True(Rms(TipErrors(candidate, bullet)) < Rms(TipErrors(prototype, bullet)),
            "Tip trajectory should track Bullet more closely than the independent-twist prototype.");
        Assert.True(AngleRmse(candidate, bullet, Links - 1) < AngleRmse(prototype, bullet, Links - 1),
            "Distal body orientation should track Bullet more closely than the independent-twist prototype.");
        Assert.NotNull(candidateReplay);
        for (int tick = 0; tick <= EndTick; tick++)
        {
            Assert.Equal(candidate.Contact[tick].Tip, candidateReplay[tick].Tip);
            Assert.Equal(candidate.Contact[tick].Bodies, candidateReplay[tick].Bodies);
            Assert.Equal(candidate.Contact[tick].Bones, candidateReplay[tick].Bones);
        }
    }

    private static string Summarize(Trial trial, Trial bullet)
    {
        var samples = trial.Contact;
        var tipErrors = TipErrors(trial, bullet).ToArray();
        var angularRms = Enumerable.Range(0, Links).Select(link => AngleRmse(trial, bullet, link));
        var fromRest = samples.Select(sample => Vector3.Distance(sample.Tip, samples[RestTick].Tip)).ToArray();
        int lastOutside = Array.FindLastIndex(fromRest, error => error > .1f * LinkLength);
        // Empty means the tip never remained inside the recovery band through the last observation.
        string settleTicks = lastOutside == EndTick ? "" : Math.Max(0, lastOutside + 1 - NeutralTick).ToString(CultureInfo.InvariantCulture);
        return string.Join(",", trial.Backend.ToString(), F(Rms(tipErrors)), F(tipErrors.Max()), F(StopExcursion(samples)),
            F(Rms(fromRest.TakeLast(30))), settleTicks, F(samples.Max(sample => sample.MaxPenetration)),
            F(trial.Masked.Max(sample => sample.MaxPenetration)), F(MaxTipDifference(trial)), string.Join(",", angularRms.Select(F)));
    }

    private static float StopExcursion(Sample[] samples) => Enumerable.Range(StopTick, ReturnTick - StopTick + 1)
        .Max(tick => Vector3.Distance(samples[tick].Tip, samples[StopTick].Tip));

    private static float MaxTipDifference(Trial trial) => trial.Contact.Zip(trial.Masked,
        (contact, masked) => Vector3.Distance(contact.Tip, masked.Tip)).Max();

    private static IEnumerable<int> MovingTicks => Enumerable.Range(RestTick + 1, EndTick - RestTick);

    private static IEnumerable<float> TipErrors(Trial trial, Trial bullet) =>
        MovingTicks.Select(tick => Vector3.Distance(trial.Contact[tick].Tip, bullet.Contact[tick].Tip));

    private static double AngleRmse(Trial trial, Trial bullet, int link) => Rms(MovingTicks.Select(tick =>
        AngleDegrees(trial.Contact[tick].Bodies[link], bullet.Contact[tick].Bodies[link])));

    private static double Rms(IEnumerable<float> values) => Math.Sqrt(values.Average(value => (double)value * value));
    private static string F(double value) => value.ToString("G10", CultureInfo.InvariantCulture);

    private static float AngleDegrees(Matrix4x4 a, Matrix4x4 b)
    {
        var first = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(a));
        var second = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(b));
        // The smaller quaternion chord avoids acos(dot) precision loss near identical orientations.
        float chord = Math.Min((first - second).Length(), (first + second).Length());
        return 4 * MathF.Asin(Math.Clamp(.5f * chord, 0, 1)) * (180 / MathF.PI);
    }

    private static void WriteTrajectory(string path, List<Trial> trials, Trial bullet)
    {
        using var writer = File.CreateText(path);
        writer.WriteLine("backend,shoulder_contact,tick_120hz,link,bone_x,bone_y,bone_z,body_qx,body_qy,body_qz,body_qw," +
            "tip_x,tip_y,tip_z,tip_error_vs_bullet,body_angle_error_vs_bullet_deg,penetration");
        foreach (var trial in trials)
        foreach (bool contact in new[] { true, false })
        {
            var samples = contact ? trial.Contact : trial.Masked;
            var reference = contact ? bullet.Contact : bullet.Masked;
            for (int tick = 0; tick <= EndTick; tick++)
            for (int link = 0; link < Links; link++)
            {
                var sample = samples[tick];
                var p = sample.Bones[link].Translation;
                var q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(sample.Bodies[link]));
                var tip = sample.Tip;
                float tipError = Vector3.Distance(tip, reference[tick].Tip);
                float angle = AngleDegrees(sample.Bodies[link], reference[tick].Bodies[link]);
                writer.WriteLine(FormattableString.Invariant(
                    $"{trial.Backend},{(contact ? 1 : 0)},{tick},{link},{p.X:R},{p.Y:R},{p.Z:R},{q.X:R},{q.Y:R},{q.Z:R},{q.W:R},{tip.X:R},{tip.Y:R},{tip.Z:R},{tipError:R},{angle:R},{sample.Penetration[link]:R}"));
            }
        }
    }
}
