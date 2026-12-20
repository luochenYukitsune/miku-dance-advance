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
using System.Text.Json;
using System.Text.Json.Serialization;

// Shared wire format. The launcher and the offline audit must derive the same slot and argv.
internal static partial class Schedule
{
    internal sealed record Plan(string Cell, string Reference, string A, string? B, string Thermal,
        string Route, string Stage, string Metric, int Count, long Hz, int Aa, int Abba, int Warmup = 0, int PhaseRows = 0)
    {
        internal int Skip => Warmup + PhaseRows;
        internal int Measured => Count - Skip - PhaseRows;
    }
    internal sealed record Slot(int Index, int Block, string Kind, string SlotId, string Image);
    internal sealed record Launch(string Batch, string Plan, Slot Observed, string Token);
    internal sealed record Completion(string Batch, string Token, string Stdout, int Exit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Exposure = null);

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    internal static (Plan Plan, string Digest) ReadPlan(string folder)
    {
        byte[] bytes = File.ReadAllBytes(Path.Combine(folder, "plan.json"));
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        var plan = JsonSerializer.Deserialize<Plan>(bytes, Json) ?? throw new InvalidDataException("Missing plan.");
        Validate(plan);
        return (plan, digest);
    }

    internal static string[] SampleArgs(Plan plan) =>
        ["sample", plan.Route, plan.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)];

    private static bool Hex(string value, int length) =>
        value.Length == length && value.All(char.IsAsciiHexDigitUpper);

    private static void Validate(Plan p)
    {
        bool arms = p.B == null ? p.Abba == 0 : p.Abba > 0 && Hex(p.B, 64) && p.A != p.B;
        bool phases = p.PhaseRows == 0 || (p.B == null && p.PhaseRows > 0 && p.Warmup > 0 &&
            p.Count == (long)p.Warmup + 3L * p.PhaseRows && p.Route == "project" && p.Metric == "p50Ms");
        if (!phases || !arms || p.Warmup < 0 || p.Warmup >= p.Count || (p.B != null && p.Warmup != 0) ||
            !Hex(p.A, 64) || !Hex(p.Cell, 64) || !Hex(p.Reference, 64) ||
            p.Thermal != "process-hot" || p.Count <= 0 || p.Hz <= 0 ||
            p.Aa <= 0 || (long)p.Aa + p.Abba > int.MaxValue / 4 ||
            (p.Route, p.Stage) is not (("project", "project.seek") or ("single", "single.seek" or "single.stabilize")) ||
            p.Metric is not ("meanMs" or "maxMs" or "p50Ms" or "p95Ms" or "p99Ms"))
            throw new InvalidDataException("Invalid process-hot comparison plan.");
    }

    private static readonly string[] Names = ["A1", "B1", "B2", "A2"];

    internal static Slot At(Plan p, int index)
    {
        if (index < 0 || index >= 4 * (p.Aa + p.Abba)) throw new InvalidDataException("Invalid slot.");
        int block = index / 4, position = index % 4;
        if (p.B == null) return new(index, block, "AA", $"A{position + 1}", p.A);
        bool calibration = block < p.Aa;
        return new(index, block, calibration ? "AA" : "ABBA", Names[position],
            calibration || position is 0 or 3 ? p.A : p.B);
    }

    private static IEnumerable<Slot> Slots(Plan p, bool calibration)
    {
        int first = calibration ? 0 : p.Aa;
        int end = calibration ? p.Aa : p.Aa + p.Abba;
        for (int index = 4 * first; index < 4 * end; index++) yield return At(p, index);
    }
}
