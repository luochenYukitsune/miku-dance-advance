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
using System.Text.Json.Serialization;

// Offline only. A receipt alone cannot attest to which launch produced a stream.
internal static class Schedule
{
    private sealed record Plan(string Cell, string Reference, string A, string B, string Thermal,
        string Route, string Stage, string Metric, int Count, long Hz, int Aa, int Abba);
    private sealed record Slot(int Index, int Block, string Kind, string SlotId, string Image);
    private sealed record Entry(Slot Observed, string Plan, string Token, string Raw, int Exit,
        string Thermal, string Reference, string Before, string After, bool Exclusive, bool Drained, string State);
    private sealed record Launch(string Batch, string Plan, Slot Observed, string Token);
    private sealed record Completion(string Batch, string Token, string Stdout, int Exit);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };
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
        byte[] bytes = File.ReadAllBytes(Path.Combine(folder, "plan.json"));
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        var plan = JsonSerializer.Deserialize<Plan>(bytes, Json) ?? throw new InvalidDataException("Missing plan.");
        Validate(plan);
        if (args[0] == "plan")
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                plan = digest,
                sampleArgs = new[] { "sample", plan.Route, plan.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) },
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

        var audit = new Audit(folder, plan, digest, batch);
        audit.ReadPhase(true, aa, aaWitness);
        if (abba != null) audit.ReadPhase(false, abba, abbaWitness);
        var report = new
        {
            plan = digest, phase = abba != null ? "AA+ABBA" : "AA",
            plan.Stage, plan.Metric, blocks = audit.Blocks
        };
        Console.WriteLine(witnessed
            ? JsonSerializer.Serialize(new { batch, aa, aaWitness, abba, abbaWitness, report }, Json)
            : JsonSerializer.Serialize(report, Json));
        return 0;
    }

    private static bool Hex(string value, int length) =>
        value.Length == length && value.All(char.IsAsciiHexDigitUpper);

    private static void Validate(Plan p)
    {
        if (!Hex(p.A, 64) || !Hex(p.B, 64) || p.A == p.B || !Hex(p.Cell, 64) || !Hex(p.Reference, 64) ||
            p.Thermal != "process-hot" || p.Count <= 0 || p.Hz <= 0 ||
            p.Aa <= 0 || p.Abba <= 0 || (long)p.Aa + p.Abba > int.MaxValue / 4 ||
            (p.Route, p.Stage) is not (("project", "project.seek") or ("single", "single.seek" or "single.stabilize")) ||
            p.Metric is not ("meanMs" or "maxMs" or "p50Ms" or "p95Ms" or "p99Ms"))
            throw new InvalidDataException("Invalid process-hot comparison plan.");
    }

    private static IEnumerable<Slot> Slots(Plan p, bool calibration)
    {
        string[] names = ["A1", "B1", "B2", "A2"];
        int first = calibration ? 0 : p.Aa;
        int end = calibration ? p.Aa : p.Aa + p.Abba;
        for (int block = first; block < end; block++)
        for (int i = 0; i < names.Length; i++)
        {
            string image = calibration || i is 0 or 3 ? p.A : p.B;
            yield return new Slot(4 * block + i, block, calibration ? "AA" : "ABBA", names[i], image);
        }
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

        private static void VerifyPair(TextReader witness, string batchId, Slot slot, Entry entry)
        {
            // Require a completed launch before the next slot. Distinct launches can emit identical bytes.
            var launch = JsonSerializer.Deserialize<Launch>(witness.ReadLine() ?? "null", Json);
            var completion = JsonSerializer.Deserialize<Completion>(witness.ReadLine() ?? "null", Json);
            if (launch != new Launch(batchId, entry.Plan, slot, entry.Token) ||
                completion != new Completion(batchId, entry.Token, entry.Raw, entry.Exit))
                throw new InvalidDataException($"Witness mismatch at slot {slot.Index}.");
        }

        private double ReadMetric(Entry entry)
        {
            using var raw = Open(entry.Token + ".jsonl", entry.Raw);
            var report = Report.Read(raw, plan.Route, plan.Count, plan.Hz, checks);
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
