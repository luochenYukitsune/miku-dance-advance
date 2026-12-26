// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using static ProbeIdentity;

// An independent observer supplies the pins. This process never creates a qualification receipt.
internal static partial class CheckWitness
{
    private sealed record Approval(string Purpose, string Batch, string Plan, Schedule.Slot Slot,
        string Inventory, string Reference, string Before, bool Exclusive, bool Drained,
        string? Previous, string? AaDecision);
    private sealed record ProcessRecord(Schedule.Launch Launch, int Pid, string[] Args, string Approval,
        string? AaDecision, Schedule.Completion End, string Stderr, string Witness);

    private static (string Image, string Inventory, object Files, Image[] Images) SlotImage()
    {
        var images = ProbeImages();
        var config = Inspect(Path.ChangeExtension(Probe, ".runtimeconfig.json"));
        // Moving identical bytes to a second directory must not create a candidate.
        var content = images.Select(i => i.File).Append(config)
            .Select(file => new { name = Path.GetFileName(file.Path), file.Sha256 });
        var files = new { images, config, host = Inspect(Host), driver = Inspect(Tool),
            driverConfig = Inspect(Path.ChangeExtension(Tool, ".runtimeconfig.json")) };
        return (Hash(Encode(content)), Hash(Encode(files)), files, images);
    }

    private static int RunSlot(string[] args)
    {
        try
        {
            if (args is ["slot-image"])
            {
                var (image, inventory, files, _) = SlotImage();
                Console.WriteLine(JsonSerializer.Serialize(new { image, inventory, files }, Json));
                return 0;
            }
            if (args is not (["preview-slot", _, _, _, _, _] or
                ["capture-slot", _, _, _, _, _, "--run-approved-sample"]))
            {
                Console.Error.WriteLine("CheckWitness preview-slot <folder> <batch> <plan-sha> <index> <approval-sha> | capture-slot <folder> <batch> <plan-sha> <index> <approval-sha> --run-approved-sample");
                return 2;
            }

            string folder = Path.GetFullPath(args[1]);
            int index = int.Parse(args[4], NumberStyles.None, CultureInfo.InvariantCulture);
            Require(new DirectoryInfo(folder).LinkTarget == null && Hex(args[2], 32), "Invalid batch.");
            var (plan, digest) = Schedule.ReadPlan(folder);
            var slot = Schedule.At(plan, index);
            Require(digest == args[3], "Wrong plan.");
            var bytes = File.ReadAllBytes(Path.Combine(folder, $"{index}.approval.json"));
            Require(Hash(bytes) == args[5], "Approval digest mismatch.");
            var permit = JsonSerializer.Deserialize<Approval>(bytes, Json)!;
            var actual = SlotImage();
            Require(permit.Purpose == args[0] && permit.Batch == args[2] && permit.Plan == digest &&
                permit.Slot == slot && permit.Reference == plan.Reference && permit.Before == "quiet" &&
                permit.Exclusive && permit.Drained, "Unapproved slot.");
            Require(slot.Image == actual.Image && permit.Inventory == actual.Inventory, "Wrong image or inventory.");
            Require(slot.Kind == "AA" ? permit.AaDecision == null :
                permit.AaDecision != null && Hex(permit.AaDecision, 64), "Invalid calibration gate.");

            string[] command = [Probe, .. Schedule.SampleArgs(plan)];
            var preview = args[0] == "preview-slot";
            using var gate = preview ? null : new FileStream(Path.Combine(folder, "slot.lock"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            string record = Path.Combine(folder, $"{index}.process.json");
            Require(!File.Exists(record), "Slot already attempted.");
            var previous = PreviousWitness(folder, plan, permit);
            var path = WitnessPath(folder, slot);
            if (previous == null) Require(!File.Exists(path), "Phase already started.");
            else Require(Inspect(path).Sha256 == previous, "Witness prefix changed.");

            object result = preview
                ? new { preview, slot, command }
                : CaptureSlot(folder, record, path, previous, permit, args[5], command, plan);
            Console.WriteLine(JsonSerializer.Serialize(result, Json));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static string WitnessPath(string folder, Schedule.Slot slot) =>
        Path.Combine(folder, slot.Kind == "AA" ? "aa.witness.jsonl" : "abba.witness.jsonl");

    // Each external approval pins the preceding process, even across the AA/ABBA boundary.
    private static string? PreviousWitness(string folder, Schedule.Plan plan, Approval permit)
    {
        int index = permit.Slot.Index;
        if (index == 0)
        {
            Require(permit.Previous == null, "Unexpected predecessor.");
            return null;
        }
        var bytes = File.ReadAllBytes(Path.Combine(folder, $"{index - 1}.process.json"));
        Require(Hash(bytes) == permit.Previous, "Wrong predecessor digest.");
        var prior = JsonSerializer.Deserialize<ProcessRecord>(bytes, Json)!;
        var slot = Schedule.At(plan, index - 1);
        Require(prior.Launch == new Schedule.Launch(permit.Batch, permit.Plan, slot, prior.Launch.Token) &&
            Hex(prior.Launch.Token, 32) && prior.Pid > 0 && Hex(prior.Approval, 64) &&
            prior.Args.Length == 4 && prior.Args.Skip(1).SequenceEqual(Schedule.SampleArgs(plan)) &&
            Hex(prior.Witness, 64) && Hex(prior.End.Stdout, 64) &&
            prior.End == new Schedule.Completion(permit.Batch, prior.Launch.Token, prior.End.Stdout, 0,
                plan.PhaseRows == 0 ? null : Inspect(Path.Combine(folder, prior.Launch.Token + ".exposure.json")).Sha256) &&
            prior.Stderr == Hash([]) && prior.End.Stdout != Hash([]), "Incomplete or failed predecessor.");
        if (slot.Kind == permit.Slot.Kind)
        {
            Require(prior.AaDecision == permit.AaDecision, "Changed calibration decision.");
            return prior.Witness;
        }
        Require(prior.AaDecision == null && Inspect(WitnessPath(folder, slot)).Sha256 == prior.Witness, "Changed AA witness.");
        return null;
    }

    private static object CaptureSlot(string folder, string record, string path, string? previous,
        Approval permit, string approval, string[] command, Schedule.Plan plan)
    {
        bool calibrationOnly = plan.B == null;
        using var process = NewFile(record);
        using var witness = previous == null ? NewFile(path) :
            new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (previous != null) Require(Seal(witness) == previous, "Witness changed before launch.");
        var token = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var launch = new Schedule.Launch(permit.Batch, permit.Plan, permit.Slot, token);
        using var stdout = NewFile(Path.Combine(folder, token + ".jsonl"));
        using var stderr = NewFile(Path.Combine(folder, token + ".stderr"));
        var start = new ProcessStartInfo(Host)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in command) start.ArgumentList.Add(arg);
        start.Environment.Remove(PhaseEvidence.PhaseVariable);
        if (plan.PhaseRows > 0)
            start.Environment[PhaseEvidence.PhaseVariable] = plan.PhaseRows.ToString(CultureInfo.InvariantCulture);
        if (calibrationOnly)
        {
            start.WorkingDirectory = folder;
            start.Environment[SlotToken] = token;
        }
        var result = RunProbe(start, pid =>
        {
            Append(witness, launch);
            if (calibrationOnly)
            {
                string marker = Path.Combine(folder, $"{permit.Slot.Index}.started.json");
                using (var file = NewFile(marker + ".tmp"))
                    file.Write(Encode(new { launch, pid, args = command, approval }));
                File.Move(marker + ".tmp", marker);
            }
        });
        stdout.Write(result.Stdout);
        stderr.Write(result.Stderr);
        string? exposure = null;
        if (plan.PhaseRows > 0 && result.Exit == 0)
        {
            byte[] sidecar = File.ReadAllBytes(Path.Combine(folder, token + ".exposure.json"));
            var phase = PhaseEvidence.Read(sidecar, token, plan.Count, plan.PhaseRows, plan.Hz);
            Require(phase.Pid == result.Pid, "Exposure process mismatch.");
            exposure = Hash(sidecar);
        }
        var end = new Schedule.Completion(permit.Batch, token, Hash(result.Stdout), result.Exit, exposure);
        Append(witness, end);
        string prefix = Seal(witness);
        Append(process, new ProcessRecord(launch, result.Pid, command, approval, permit.AaDecision,
            end, Hash(result.Stderr), prefix));
        Require(Seal(stdout) == end.Stdout && Seal(stderr) == Hash(result.Stderr) &&
            result.Exit == 0 && result.Stdout.Length > 0 && result.Stderr.Length == 0, "Failed slot.");
        if (calibrationOnly)
        {
            var loaded = JsonSerializer.Deserialize<Loaded>(
                File.ReadAllBytes(Path.Combine(folder, token + ".loaded.json")), Json)!;
            var current = SlotImage();
            Require(current.Inventory == permit.Inventory && loaded.Token == token &&
                loaded.Pid == result.Pid && loaded.Host == Host && loaded.Args.SequenceEqual(command) &&
                loaded.Images.SequenceEqual(current.Images[..Required.Length]),
                "Calibration process identity mismatch.");
        }
        return new { token, result.Pid, process = Seal(process), witness = prefix };
    }
}
