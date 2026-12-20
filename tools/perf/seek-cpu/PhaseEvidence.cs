// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

// The wall clock and cumulative counters describe full iterations, never just Seek.
internal sealed record PhaseEvidence(string Token, int Pid, long Created, long Hz, int Processors, PhaseEvidence.Point[] Points)
{
    internal const string PhaseVariable = "SEEK_AA_PHASE_ROWS";
    internal sealed record Point(int Next, long Before, long Time, long Idle, long Kernel, long User,
        long ProcessKernel, long ProcessUser, long After);

    internal static PhaseEvidence Read(byte[] bytes, string token, int count, int rows, long hz)
    {
        var record = JsonSerializer.Deserialize<PhaseEvidence>(bytes, Schedule.Json)
            ?? throw new InvalidDataException("No exposure record.");
        if (record.Token != token || record.Pid <= 0 || record.Created <= 0 || record.Hz != hz ||
            record.Processors <= 0 || record.Points.Length != 4)
            throw new InvalidDataException("Invalid exposure identity.");
        for (int i = 0; i < 4; i++)
            if (record.Points[i]?.Next != count - (3 - i) * rows)
                throw new InvalidDataException("Unexpected phase boundary.");
        return record;
    }

    internal sealed class Recorder
    {
        private readonly Point[] points = new Point[4];
        private readonly string token;
        private readonly int rows;
        private readonly int first;
        private readonly long created;

        private Recorder(string token, int count, int rows)
        {
            if (!OperatingSystem.IsWindows() || !Guid.TryParseExact(token, "N", out _) ||
                rows <= 0 || rows > (count - 1) / 3)
                throw new InvalidDataException("Invalid phase request.");
            this.token = token;
            this.rows = rows;
            first = count - 3 * rows;
            _ = Snapshot(0, out created); // Prime the counter path outside the recorded phases.
        }

        internal static Recorder? Start(int count)
        {
            var setting = Environment.GetEnvironmentVariable(PhaseVariable);
            if (setting == null) return null;
            return new(Environment.GetEnvironmentVariable(ProbeIdentity.SlotToken) ?? "", count, int.Parse(setting));
        }

        internal void Boundary(int next)
        {
            if (next < first || (next - first) % rows != 0) return;
            points[(next - first) / rows] = Snapshot(next, out var birth);
            if (birth != created) throw new InvalidDataException("Process identity changed.");
        }

        internal void Save()
        {
            using var file = new FileStream(token + ".exposure.json", FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(file, new PhaseEvidence(token, Environment.ProcessId, created,
                Stopwatch.Frequency, Environment.ProcessorCount, points), JsonSerializerOptions.Web);
        }

        private static Point Snapshot(int next, out long birth)
        {
            long start = Stopwatch.GetTimestamp();
            long time = DateTime.UtcNow.ToFileTimeUtc();
            if (GetActiveProcessorGroupCount() != 1 || GetActiveProcessorCount(ushort.MaxValue) != Environment.ProcessorCount ||
                !GetSystemTimes(out long idle, out long kernel, out long user) ||
                !GetProcessTimes(new IntPtr(-1), out birth, out _, out long pk, out long pu))
                throw new InvalidDataException("Counter coverage unavailable.");
            return new(next, start, time, idle, kernel, user, pk, pu, Stopwatch.GetTimestamp());
        }

        [DllImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern ushort GetActiveProcessorGroupCount();
        [DllImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetActiveProcessorCount(ushort group);
        [DllImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
        [DllImport("kernel32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetProcessTimes(IntPtr handle, out long birth, out long exit,
            out long kernel, out long user);
    }
}
