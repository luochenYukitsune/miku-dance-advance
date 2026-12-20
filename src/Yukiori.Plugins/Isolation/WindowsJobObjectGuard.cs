// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Yukiori.Plugins.Isolation;

/// <summary>
/// Windows Job Object configured with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> so worker
/// processes and any child processes they spawn are terminated if the host exits or closes the job.
/// </summary>
public sealed class WindowsJobObjectGuard : IDisposable
{
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformation = 9;

    private SafeJobObjectHandle? _handle;
    private int _disposed;

    private WindowsJobObjectGuard(SafeJobObjectHandle handle)
    {
        _handle = handle;
    }

    public static bool IsSupported => OperatingSystem.IsWindows();

    public bool IsActive =>
        Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _handle) is { IsInvalid: false, IsClosed: false };

    public static WindowsJobObjectGuard? TryCreate(out string? diagnostic)
    {
        if (!OperatingSystem.IsWindows())
        {
            diagnostic = "Windows Job Objects are only supported on Windows.";
            return null;
        }

        SafeJobObjectHandle handle = CreateJobObjectW(nint.Zero, null);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            diagnostic = $"CreateJobObjectW failed: {new Win32Exception(error).Message} (Win32 {error}).";
            return null;
        }

        var info = new JobObjectExtendedLimitInfo
        {
            BasicLimitInformation = new JobObjectBasicLimitInfo
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };

        uint length = (uint)Marshal.SizeOf<JobObjectExtendedLimitInfo>();
        if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, length))
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            diagnostic = $"SetInformationJobObject(KILL_ON_JOB_CLOSE) failed: {new Win32Exception(error).Message} (Win32 {error}).";
            return null;
        }

        diagnostic = null;
        return new WindowsJobObjectGuard(handle);
    }

    public bool TryAssignProcess(Process process, out string? diagnostic)
    {
        ArgumentNullException.ThrowIfNull(process);
        SafeJobObjectHandle? handle = Volatile.Read(ref _handle);
        if (Volatile.Read(ref _disposed) != 0 || handle is null || handle.IsInvalid || handle.IsClosed)
        {
            diagnostic = "The Windows Job Object guard is not active.";
            return false;
        }

        try
        {
            if (process.HasExited)
            {
                diagnostic = "The worker process already exited before job assignment.";
                return false;
            }

            if (!AssignProcessToJobObject(handle, process.Handle))
            {
                int error = Marshal.GetLastWin32Error();
                diagnostic = $"AssignProcessToJobObject failed: {new Win32Exception(error).Message} (Win32 {error}).";
                return false;
            }

            diagnostic = null;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException)
        {
            diagnostic = $"AssignProcessToJobObject failed: {ex.Message}";
            return false;
        }
    }

    public bool TryTerminateAll(uint exitCode = 1)
    {
        SafeJobObjectHandle? handle = Volatile.Read(ref _handle);
        if (Volatile.Read(ref _disposed) != 0 || handle is null || handle.IsInvalid || handle.IsClosed)
            return false;

        try
        {
            return TerminateJobObject(handle, exitCode);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        SafeJobObjectHandle? handle = Interlocked.Exchange(ref _handle, null);
        handle?.Dispose();
    }

    private sealed class SafeJobObjectHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeJobObjectHandle() : base(ownsHandle: true)
        {
        }

        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInfo
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInfo
    {
        public JobObjectBasicLimitInfo BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeJobObjectHandle CreateJobObjectW(nint lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        SafeJobObjectHandle hJob,
        int infoClass,
        ref JobObjectExtendedLimitInfo lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobObjectHandle hJob, nint hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeJobObjectHandle hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
