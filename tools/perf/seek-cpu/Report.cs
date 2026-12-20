// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

internal static class Report
{
    // The producer exit code and expected dimensions must come from outside the captured stream.
    public static int Run(string[] args)
    {
        if (args is not ["report", "project" or "single", var n, var hz, var status] ||
            !int.TryParse(n, out int count) || count <= 0 ||
            !long.TryParse(hz, out long frequency) || frequency <= 0 ||
            !int.TryParse(status, out int exitCode))
        {
            Console.Error.WriteLine("SeekCpu report project|single <expected-count> <ticks-per-second> <sample-exit-code> (stdin: JSONL)");
            return 2;
        }
        if (exitCode != 0) throw new InvalidDataException($"Sampling failed (exit {exitCode}).");
        var checks = JsonSerializer.SerializeToElement(SeekCpu.Checks());
        Console.WriteLine(Read(Console.In, args[1], count, frequency, checks).GetRawText());
        return 0;
    }

    internal static JsonElement Read(TextReader input, string route, int count, long frequency, JsonElement expectedChecks, int warmup = 0, int tail = 0)
    {
        using var headerLine = ReadLine(input, 0);
        var header = headerLine.RootElement;
        var checks = header.GetProperty("checks");
        if (header.GetPropertyCount() != 8 || header.GetProperty("mode").GetString() != "sample" ||
            header.GetProperty("samples").GetInt32() != count || header.GetProperty("processors").GetInt32() <= 0 ||
            string.IsNullOrWhiteSpace(header.GetProperty("os").GetString()) ||
            string.IsNullOrWhiteSpace(header.GetProperty("arch").GetString()) ||
            string.IsNullOrWhiteSpace(header.GetProperty("runtime").GetString()) ||
            header.GetProperty("ideal").GetDouble() != SeekCpu.Ideal ||
            !JsonElement.DeepEquals(checks, expectedChecks))
            throw new InvalidDataException("Invalid sample header or correctness checks.");

        // Reuse the uninstrumented path as the exact sequence of poses surrounding the timing row.
        var reference = checks.EnumerateArray().Single(c =>
            c.GetProperty("route").GetString() == route && !c.GetProperty("traced").GetBoolean());
        var poses = reference.GetProperty("rows");
        int timing = poses.GetArrayLength() - 1; // Just before advance.
        var seek = new List<long>();
        var stabilize = route == "single" ? new List<long>() : null;
        for (int i = 0; i < count; i++)
        {
            using var line = ReadLine(input, i + 1);
            var sample = line.RootElement;
            var run = sample.GetProperty("run");
            if (sample.GetPropertyCount() != 3 || sample.GetProperty("i").GetInt32() != i ||
                sample.GetProperty("frequency").GetInt64() != frequency || run.GetPropertyCount() != 3 ||
                run.GetProperty("route").GetString() != route || run.GetProperty("traced").GetBoolean())
                throw new InvalidDataException($"Unexpected sample metadata at index {i}.");

            var rows = run.GetProperty("rows");
            if (rows.GetArrayLength() != timing + 2)
                throw new InvalidDataException($"Incomplete run at index {i}.");
            for (int j = 0; j <= timing; j++)
                if (!JsonElement.DeepEquals(rows[j == timing ? j + 1 : j], poses[j]))
                    throw new InvalidDataException($"Unexpected pose at index {i}, stage {j}.");

            var measured = rows[timing];
            if (measured.GetProperty("stage").GetString() != "sample" ||
                measured.GetPropertyCount() != (stabilize == null ? 2 : 3))
                throw new InvalidDataException($"Invalid timing row at index {i}.");
            seek.Add(Ticks(measured, "seekTicks"));
            stabilize?.Add(Ticks(measured, "stabilizeTicks"));
        }
        if (input.ReadLine() != null) throw new InvalidDataException("Extra sample data.");

        // Validate every row, including the predeclared warm-up prefix. Plain report keeps it.
        seek.RemoveRange(count - tail, tail);
        seek.RemoveRange(0, warmup);
        stabilize?.RemoveRange(0, warmup);
        var series = new List<object> { Summarize(route == "project" ? "project.seek" : "single.seek", seek, frequency) };
        if (stabilize != null) series.Add(Summarize("single.stabilize", stabilize, frequency));
        return JsonSerializer.SerializeToElement(new
        {
            route, count = count - warmup - tail, frequency, percentile = "Hyndman-Fan type 7", header, series
        });
    }

    private static JsonDocument ReadLine(TextReader input, int index)
    {
        var text = input.ReadLine() ?? throw new InvalidDataException($"Missing record {index}.");
        return JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
    }

    private static long Ticks(JsonElement row, string key)
    {
        long ticks = row.GetProperty(key).GetInt64();
        return ticks >= 0 ? ticks : throw new InvalidDataException($"Negative {key}.");
    }

    private static object Summarize(string stage, List<long> ticks, long frequency)
    {
        var sorted = ticks.Select(value => value * 1000d / frequency).Order().ToArray();
        // Match bench/Playback.Percentile without referencing the GPU benchmark from this CPU tool.
        double Percentile(double p)
        {
            double rank = p * (sorted.Length - 1);
            int low = (int)rank, high = Math.Min(low + 1, sorted.Length - 1);
            return sorted[low] + (sorted[high] - sorted[low]) * (rank - low);
        }

        return new
        {
            stage, ticks, count = ticks.Count, meanMs = sorted.Average(), maxMs = sorted[^1],
            p50Ms = Percentile(.50), p95Ms = Percentile(.95), p99Ms = Percentile(.99)
        };
    }
}
