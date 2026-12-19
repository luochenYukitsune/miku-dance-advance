// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins.Isolation;

/// <summary>Execution topology for a plugin instance.</summary>
public enum PluginExecutionMode
{
    InProcess = 0,
    OutOfProcess = 1
}

/// <summary>
/// Explicit, factual declaration of what isolation guarantees an execution mode provides and does not provide.
/// </summary>
public sealed record PluginSecurityBoundaryInfo(
    bool ProvidesProcessFaultIsolation,
    bool ProvidesOsSecurityBoundary,
    bool SharesHostUserIdentity,
    bool EnforcesFilesystemRestriction,
    bool EnforcesNetworkRestriction,
    bool UsesCurrentUserPipeAcl,
    bool UsesJobObjectLifetimeBinding,
    string Summary)
{
    public static PluginSecurityBoundaryInfo InProcessDefault { get; } = new(
        ProvidesProcessFaultIsolation: false,
        ProvidesOsSecurityBoundary: false,
        SharesHostUserIdentity: true,
        EnforcesFilesystemRestriction: false,
        EnforcesNetworkRestriction: false,
        UsesCurrentUserPipeAcl: false,
        UsesJobObjectLifetimeBinding: false,
        Summary: "In-process execution runs inside the host process with host user permissions and provides no OS security boundary or crash isolation.");

    public static PluginSecurityBoundaryInfo OutOfProcessDefault { get; } = new(
        ProvidesProcessFaultIsolation: true,
        ProvidesOsSecurityBoundary: false,
        SharesHostUserIdentity: true,
        EnforcesFilesystemRestriction: false,
        EnforcesNetworkRestriction: false,
        UsesCurrentUserPipeAcl: true,
        UsesJobObjectLifetimeBinding: OperatingSystem.IsWindows(),
        Summary: "Out-of-process execution provides crash/hang fault containment and process-tree termination via a dedicated worker process. It is NOT an OS security boundary: the worker runs under the same OS user identity and inherits the same filesystem and network permissions.");
}

/// <summary>Command specification used by the supervisor to spawn the headless plugin worker process.</summary>
public sealed record IsolatedPluginWorkerLaunchSpec(
    string FileName,
    IReadOnlyList<string> BaseArguments,
    string? WorkingDirectory = null)
{
    public const string DotnetExecutableEnvVar = "YUKIORI_DOTNET_EXE";

    public static IsolatedPluginWorkerLaunchSpec FromExecutable(string executablePath, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        string fullPath = Path.GetFullPath(executablePath);
        return new IsolatedPluginWorkerLaunchSpec(
            fullPath,
            Array.Empty<string>(),
            workingDirectory ?? Path.GetDirectoryName(fullPath));
    }

    public static IsolatedPluginWorkerLaunchSpec FromDotnetAssembly(
        string assemblyPath,
        string? dotnetExecutable = null,
        string? workingDirectory = null) =>
        FromDotnetAssembly(assemblyPath, dotnetExecutable, workingDirectory, Environment.GetEnvironmentVariable);

    internal static IsolatedPluginWorkerLaunchSpec FromDotnetAssembly(
        string assemblyPath,
        string? dotnetExecutable,
        string? workingDirectory,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        string fullAssembly = Path.GetFullPath(assemblyPath);
        string dotnet = ResolveDotnetExecutable(dotnetExecutable, getEnvironmentVariable);
        return new IsolatedPluginWorkerLaunchSpec(
            dotnet,
            Array.AsReadOnly(["exec", fullAssembly]),
            workingDirectory ?? Path.GetDirectoryName(fullAssembly));
    }

    public static IsolatedPluginWorkerLaunchSpec ForAppDirectory(
        string appDirectory,
        string appBaseName,
        string? dotnetExecutable = null) =>
        ForAppDirectory(appDirectory, appBaseName, dotnetExecutable, Environment.GetEnvironmentVariable);

    internal static IsolatedPluginWorkerLaunchSpec ForAppDirectory(
        string appDirectory,
        string appBaseName,
        string? dotnetExecutable,
        Func<string, string?> getEnvironmentVariable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(appBaseName);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        string fullDir = Path.GetFullPath(appDirectory);
        if (OperatingSystem.IsWindows())
        {
            string exePath = Path.Combine(fullDir, appBaseName + ".exe");
            if (File.Exists(exePath))
                return FromExecutable(exePath, fullDir);
        }

        string dllPath = Path.Combine(fullDir, appBaseName + ".dll");
        if (!File.Exists(dllPath))
            throw new FileNotFoundException($"Could not locate worker host executable or assembly under '{fullDir}'.", dllPath);
        return FromDotnetAssembly(dllPath, dotnetExecutable, fullDir, getEnvironmentVariable);
    }

    private static string ResolveDotnetExecutable(string? explicitPath, Func<string, string?> getEnvironmentVariable)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        string exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? envDotnet = getEnvironmentVariable(DotnetExecutableEnvVar);
        if (!string.IsNullOrWhiteSpace(envDotnet) && File.Exists(envDotnet))
            return Path.GetFullPath(envDotnet);

        string? dotnetRoot = getEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            string candidate = Path.Combine(dotnetRoot, exeName);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        if (Environment.ProcessPath is { Length: > 0 } processPath
            && string.Equals(Path.GetFileName(processPath), exeName, StringComparison.OrdinalIgnoreCase)
            && File.Exists(processPath))
        {
            return processPath;
        }

        return exeName;
    }
}

/// <summary>Execution policy governing timeouts, diagnostic bounds, capability eligibility, and security boundary metadata.</summary>
public sealed record PluginExecutionPolicy
{
    public const int DefaultMaxStderrBytes = 16 * 1024;
    public const int MinStderrBytes = 1024;
    public const int MaxAllowedStderrBytes = 256 * 1024;
    public const int MinIpcFrameBytes = 4 * 1024;

    private static readonly IReadOnlySet<string> DefaultOutOfProcessCapabilities =
        new ReadOnlySet<string>(new HashSet<string>(StringComparer.Ordinal)
        {
            PluginCapabilities.EditorCommands
        });

    public PluginExecutionMode Mode { get; init; } = PluginExecutionMode.OutOfProcess;
    public TimeSpan PipeConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan CancellationGracePeriod { get; init; } = TimeSpan.FromMilliseconds(500);
    public int MaxStderrBytes { get; init; } = DefaultMaxStderrBytes;
    public int MaxIpcFrameBytes { get; init; } = PluginIpcProtocol.MaxFrameBytes;
    public bool BindWorkerToJobObject { get; init; } = OperatingSystem.IsWindows();
    public IReadOnlySet<string> SupportedCapabilities { get; init; } = DefaultOutOfProcessCapabilities;
    public PluginSecurityBoundaryInfo SecurityBoundary { get; init; } = PluginSecurityBoundaryInfo.OutOfProcessDefault;

    public static PluginExecutionPolicy OutOfProcessDefault { get; } = new();

    public static PluginExecutionPolicy InProcessDefault { get; } = new()
    {
        Mode = PluginExecutionMode.InProcess,
        BindWorkerToJobObject = false,
        SecurityBoundary = PluginSecurityBoundaryInfo.InProcessDefault
    };

    public void Validate()
    {
        RequirePositiveFinite(PipeConnectTimeout, nameof(PipeConnectTimeout));
        RequirePositiveFinite(StartupTimeout, nameof(StartupTimeout));
        RequirePositiveFinite(CommandTimeout, nameof(CommandTimeout));
        RequirePositiveFinite(ShutdownTimeout, nameof(ShutdownTimeout));
        RequirePositiveFinite(CancellationGracePeriod, nameof(CancellationGracePeriod));

        if (MaxStderrBytes is < MinStderrBytes or > MaxAllowedStderrBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxStderrBytes),
                $"MaxStderrBytes must be between {MinStderrBytes} and {MaxAllowedStderrBytes}.");
        }

        if (MaxIpcFrameBytes is < MinIpcFrameBytes or > PluginIpcProtocol.MaxFrameBytes)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxIpcFrameBytes),
                $"MaxIpcFrameBytes must be between {MinIpcFrameBytes} and {PluginIpcProtocol.MaxFrameBytes}.");
        }

        if (SupportedCapabilities is null || SupportedCapabilities.Count == 0)
            throw new ArgumentException("SupportedCapabilities must contain at least one capability.", nameof(SupportedCapabilities));

        if (SecurityBoundary is null)
            throw new ArgumentNullException(nameof(SecurityBoundary));

        if (SecurityBoundary.ProvidesOsSecurityBoundary)
        {
            throw new InvalidOperationException(
                "Current out-of-process worker isolation does not provide an OS security boundary; ProvidesOsSecurityBoundary must be false.");
        }

        if (!SecurityBoundary.SharesHostUserIdentity)
        {
            throw new InvalidOperationException(
                "Current out-of-process worker isolation runs under the host OS user identity; SharesHostUserIdentity must be true.");
        }

        if (SecurityBoundary.EnforcesFilesystemRestriction || SecurityBoundary.EnforcesNetworkRestriction)
        {
            throw new InvalidOperationException(
                "Current out-of-process worker isolation does not enforce OS filesystem or network restrictions.");
        }
    }

    public bool IsCapabilitySupported(string capabilityId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(capabilityId);
        return SupportedCapabilities.Contains(capabilityId);
    }

    public bool CanIsolate(IEnumerable<string> requestedCapabilities, out string? unsupportedCapability)
    {
        ArgumentNullException.ThrowIfNull(requestedCapabilities);
        foreach (string capability in requestedCapabilities)
        {
            if (!SupportedCapabilities.Contains(capability))
            {
                unsupportedCapability = capability;
                return false;
            }
        }

        unsupportedCapability = null;
        return true;
    }

    private static void RequirePositiveFinite(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero || value == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(name, $"{name} must be a positive finite duration.");
    }
}
