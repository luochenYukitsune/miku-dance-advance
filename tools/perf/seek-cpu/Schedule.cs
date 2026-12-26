// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Offline only. A receipt alone cannot attest to which launch produced a stream.
internal static partial class Schedule
{
    private sealed record Entry(Slot Observed, string Plan, string Token, string Raw, int Exit,
        string Thermal, string Reference, string Before, string After, bool Exclusive, bool Drained, string State);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static int Run(string[] args)
    {
        bool witnessed = args is ["audit-witness", ..] && args.Length is 6 or 8;
        if (!witnessed && args is not (["plan", _] or ["audit", _, _, _] or ["audit", _, _, _, _]))
        {
            Console.Error.WriteLine("SeekCpu plan <folder> | audit <folder> <plan-sha256> <aa-sha256> [abba-sha256]");
            Console.Error.WriteLine("SeekCpu audit-witness <folder> <plan-sha256> <batch> <aa-sha256> <aa-witness-sha256> [<abba-sha256> <abba-witness-sha256>]");
            return 2;
        }

        string folder = args[1];
        var (plan, digest) = ReadPlan(folder);
        if (args[0] == "plan")
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                plan = digest,
                sampleArgs = SampleArgs(plan),
                slots = Slots(plan, true).Concat(Slots(plan, false))
            }, Json));
            return 0;
        }

        if (digest != args[2]) throw new InvalidDataException("Plan digest mismatch.");
        string? batch = witnessed ? args[3] : null;
        if (batch != null && !Hex(batch, 32)) throw new InvalidDataException("Invalid batch.");
        string aa = witnessed ? args[4] : args[3];
        string? aaWitness = witnessed ? args[5] : null;
        string? abba = args.Length switch { 5 => args[4], 8 => args[6], _ => null };
        string? abbaWitness = args.Length == 8 ? args[7] : null;

        if (plan.B == null && (!witnessed || abba != null))
            throw new InvalidDataException("Calibration-only plans require exactly one witnessed phase.");

        var audit = new Audit(folder, plan, digest, batch);
        audit.ReadPhase(true, aa, aaWitness);
        if (abba != null) audit.ReadPhase(false, abba, abbaWitness);
        var report = new
        {
            plan = digest, phase = abba != null ? "AA+ABBA" : "AA",
            plan.Stage, plan.Metric, blocks = audit.Blocks
        };
        if (plan.B == null)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                batch, aa, aaWitness, calibrationOnly = true, plan.Warmup, measured = plan.Measured, report
            }, Json));
            return 0;
        }
        Console.WriteLine(witnessed
            ? JsonSerializer.Serialize(new { batch, aa, aaWitness, abba, abbaWitness, report }, Json)
            : JsonSerializer.Serialize(report, Json));
        return 0;
    }

    private sealed class Audit(string folder, Plan plan, string digest, string? batch)
    {
        private readonly HashSet<string> tokens = new(StringComparer.Ordinal);
        private readonly JsonElement checks = JsonSerializer.SerializeToElement(SeekCpu.Checks());
        private JsonElement? header;
        internal List<object> Blocks { get; } = [];

        public void ReadPhase(bool calibration, string hash, string? witnessHash)
        {
            string phase = calibration ? "aa" : "abba";
            string file = phase + ".jsonl";
            using var ledger = Open(file, hash);
            using var witness = batch == null ? null : Open(phase + ".witness.jsonl",
                witnessHash ?? throw new InvalidDataException("Missing witness digest."));
            double[] values = new double[4];
            foreach (var slot in Slots(plan, calibration))
            {
                var line = ledger.ReadLine() ?? throw new InvalidDataException($"Missing slot {slot.Index}.");
                var entry = JsonSerializer.Deserialize<Entry>(line, Json);
                if (entry == null || entry.Observed != slot || entry.Plan != digest ||
                    !Hex(entry.Token, 32) || !tokens.Add(entry.Token) || entry.Exit != 0 ||
                    entry.Thermal != plan.Thermal || entry.Reference != plan.Reference ||
                    entry.Before != "quiet" || entry.After != "quiet" || !entry.Exclusive ||
                    !entry.Drained || entry.State != "clean")
                    throw new InvalidDataException($"Unqualified slot {slot.Index}.");

                if (witness != null) VerifyPair(witness, batch!, slot, entry);

                int i = slot.Index % 4;
                values[i] = ReadMetric(entry);
                if (i == 3)
                {
                    double first = values[1] - values[0], second = values[2] - values[3];
                    Blocks.Add(new { slot.Kind, slot.Block, values, first, second, d = (first + second) / 2 });
                    values = new double[4];
                }
            }
            if (ledger.ReadLine() != null) throw new InvalidDataException($"Extra entry in {file}.");
            if (witness?.ReadLine() != null) throw new InvalidDataException($"Extra witness event in {phase}.");
        }

        private void VerifyPair(TextReader witness, string batchId, Slot slot, Entry entry)
        {
            // Require a completed launch before the next slot. Distinct launches can emit identical bytes.
            var launch = JsonSerializer.Deserialize<Launch>(witness.ReadLine() ?? "null", Json);
            var completion = JsonSerializer.Deserialize<Completion>(witness.ReadLine() ?? "null", Json);
            string? exposure = null;
            if (plan.PhaseRows > 0)
            {
                var bytes = File.ReadAllBytes(Path.Combine(folder, entry.Token + ".exposure.json"));
                exposure = Convert.ToHexString(SHA256.HashData(bytes));
                PhaseEvidence.Read(bytes, entry.Token, plan.Count, plan.PhaseRows, plan.Hz);
            }
            if (launch != new Launch(batchId, entry.Plan, slot, entry.Token) ||
                completion != new Completion(batchId, entry.Token, entry.Raw, entry.Exit, exposure))
                throw new InvalidDataException($"Witness mismatch at slot {slot.Index}.");
        }

        private double ReadMetric(Entry entry)
        {
            using var raw = Open(entry.Token + ".jsonl", entry.Raw);
            var report = Report.Read(raw, plan.Route, plan.Count, plan.Hz, checks, plan.Skip, plan.PhaseRows);
            var current = report.GetProperty("header");
            header ??= current;
            if (!JsonElement.DeepEquals(header.Value, current))
                throw new InvalidDataException($"Changed sample header at slot {entry.Observed.Index}.");
            return report.GetProperty("series").EnumerateArray()
                .Single(s => s.GetProperty("stage").GetString() == plan.Stage)
                .GetProperty(plan.Metric).GetDouble();
        }

        private StringReader Open(string name, string hash)
        {
            var bytes = File.ReadAllBytes(Path.Combine(folder, name));
            if (Convert.ToHexString(SHA256.HashData(bytes)) != hash)
                throw new InvalidDataException($"Digest mismatch for {name}.");
            return new StringReader(Utf8.GetString(bytes));
        }
    }
}
