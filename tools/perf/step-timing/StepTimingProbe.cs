// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;

namespace Yukiori.Physics;

// Compiled only into the benchmark's isolated copy of the physics assembly.
internal static class StepTimingProbe
{
    private readonly record struct Row(long Utc, long TotalTicks, long TotalBytes, long SolverTicks, long SolverBytes);

    [ThreadStatic] internal static long SolverTicks;
    [ThreadStatic] internal static long SolverBytes;
    private static readonly List<Row> Rows = new(int.Parse(Environment.GetEnvironmentVariable("PERFBENCH_STEP_CAPACITY")!));

    static StepTimingProbe()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            using var file = new StreamWriter(Environment.GetEnvironmentVariable("PERFBENCH_STEP_CSV")!);
            file.WriteLine("utc,totalTicks,totalBytes,pureTicks,pureBytes,hz");
            lock (Rows)
                foreach (var row in Rows)
                    file.WriteLine(FormattableString.Invariant($"{row.Utc},{row.TotalTicks},{row.TotalBytes},{row.SolverTicks},{row.SolverBytes},{Stopwatch.Frequency}"));
        };
    }

    internal readonly struct Sample : IDisposable
    {
        private readonly long bytes, start;
        internal Sample(long startBytes, long startTicks) { bytes = startBytes; start = startTicks; }
        public void Dispose()
        {
            long elapsed = Stopwatch.GetTimestamp() - start;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
            var row = new Row(DateTime.UtcNow.Ticks, elapsed, allocated, SolverTicks, SolverBytes);
            lock (Rows) Rows.Add(row);
        }
    }

    internal static Sample Begin()
    {
        SolverTicks = SolverBytes = -1;
        return new Sample(GC.GetAllocatedBytesForCurrentThread(), Stopwatch.GetTimestamp());
    }
}
