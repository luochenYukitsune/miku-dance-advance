// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Separate executable and child startup hook. No command, executable or output path comes from the plan.
internal static partial class CheckWitness
{
    private static readonly string Tool = typeof(CheckWitness).Assembly.Location;
    private static readonly string Root = Path.GetDirectoryName(Tool)!;
    private static readonly string Probe = Path.GetFullPath(Path.Combine(Root, "..", "seek-cpu", "SeekCpu.dll"));
    private static readonly string Host = Environment.ProcessPath!;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Strict)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private static readonly string[] Required =
    [
        "BepuPhysics", "BepuUtilities", "SeekCpu", "Yukiori.Animation", "Yukiori.Application",
        "Yukiori.Core", "Yukiori.Formats", "Yukiori.Physics", "Yukiori.Physics.Bepu", "Yukiori.Physics.Runtime"
    ];

    private sealed record Stamp(string Path, long Length, string Sha256, string? ProductVersion);
    private sealed record Image(Stamp File, string Name, string Version, Guid Mvid, bool InfoPresent, string? Info);
    private sealed record Plan(string Batch, string[] Slots, string ExpectedStdout, Stamp Host, Stamp Driver,
        Stamp DriverConfig, Stamp Config, Image[] Images);
    private sealed record Launch(string Batch, string Plan, int Slot, string Token, int Pid);
    private sealed record Observation(Launch Launch, string Host, string[] Args, Image[] Images);
    private sealed record Receipt(Launch Launch, byte[] Stdout, byte[] Stderr, int Exit, string Loaded);

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);
    private static bool Hex(string text, int size) => text.Length == size && text.All(char.IsAsciiHexDigitUpper);

    private static Stamp Inspect(string path)
    {
        var file = new FileInfo(path);
        Require(file.Exists && file.LinkTarget == null, "Missing or redirected file.");
        using var stream = file.OpenRead();
        return new(file.FullName, file.Length, Convert.ToHexString(SHA256.HashData(stream)),
            file.Extension == ".json" ? null : FileVersionInfo.GetVersionInfo(path).ProductVersion);
    }

    // Inspect the planned files without loading the probe into the launcher.
    private static Image PlannedImage(string name)
    {
        string path = Path.Combine(Path.GetDirectoryName(Probe)!, name + ".dll");
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var assembly = reader.GetAssemblyDefinition();
        Require(reader.GetString(assembly.Name) == name, "Unexpected assembly name.");
        bool present = false;
        string? info = null;
        foreach (var handle in assembly.GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            var member = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
            if (reader.GetString(type.Namespace) != "System.Reflection" ||
                reader.GetString(type.Name) != nameof(AssemblyInformationalVersionAttribute)) continue;
            var blob = reader.GetBlobReader(attribute.Value);
            Require(!present && blob.ReadUInt16() == 1, "Invalid informational version.");
            present = true;
            info = blob.ReadSerializedString();
            Require(blob.ReadUInt16() == 0 && blob.RemainingBytes == 0, "Unexpected version data.");
        }
        return new(Inspect(path), name, assembly.Version.ToString(),
            reader.GetGuid(reader.GetModuleDefinition().Mvid), present, info);
    }

    private static Plan Inventory(string batch, string expected)
    {
        Require(Hex(expected, 64), "Expected a pinned stdout digest.");
        var images = ProbeImages();
        return new(batch, ["check", "check"], expected, Inspect(Host), Inspect(Tool),
            Inspect(Path.ChangeExtension(Tool, ".runtimeconfig.json")),
            Inspect(Path.ChangeExtension(Probe, ".runtimeconfig.json")), images);
    }

    private static Image[] ProbeImages()
    {
        Require(Path.GetFileNameWithoutExtension(Host) == "dotnet" &&
            !Tool.Contains(Path.PathSeparator) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS")),
            "Expected a clean dotnet host.");
        string directory = Path.GetDirectoryName(Probe)!;
        Require(new DirectoryInfo(directory).LinkTarget == null && Directory.GetFileSystemEntries(directory).Length == 13, "Expected a clean probe directory.");
        return Required.Concat(["ICSharpCode.SharpZipLib", "Yukiori.Physics.Bullet"]).Select(PlannedImage).ToArray();
    }

    private static Image LoadedImage(Assembly assembly)
    {
        var name = assembly.GetName();
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        return new(Inspect(assembly.Location), name.Name!, name.Version!.ToString(), assembly.ManifestModule.ModuleVersionId,
            info != null, info?.InformationalVersion);
    }

    private static string Sidecar(Launch launch) => Path.Combine(Root, launch.Batch, launch.Token + ".json");

    // Called only in the child. The launcher checks the observed PID against its own process handle.
    internal static void Observe()
    {
        var context = JsonSerializer.Deserialize<Launch>(Environment.GetEnvironmentVariable("SEEK_CHECK_LAUNCH")!, Json)!;
        Require(Hex(context.Batch, 32) && Hex(context.Token, 32), "Invalid launch context.");
        var launch = context with { Pid = Environment.ProcessId };
        var args = Environment.GetCommandLineArgs();
        Require(args.SequenceEqual([Probe, "check"]), "Unexpected child command.");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            var images = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && (a == Assembly.GetEntryAssembly() ||
                    a.GetName().Name!.StartsWith("Yukiori.", StringComparison.Ordinal) ||
                    a.GetName().Name is "BepuPhysics" or "BepuUtilities" or "ICSharpCode.SharpZipLib"))
                .Select(LoadedImage).OrderBy(i => i.Name, StringComparer.Ordinal).ToArray();
            using var file = NewFile(Sidecar(launch));
            file.Write(Encode(new Observation(launch, Host, args, images)));
        };
    }

    private static FileStream NewFile(string path) => new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);

    private static string Seal(FileStream file)
    {
        file.Position = 0;
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static void Append<T>(Stream file, T entry)
    {
        file.Write(Encode(entry));
        file.WriteByte((byte)'\n');
        if (file is FileStream disk) disk.Flush(true);
    }

    private static object Completion(string token, byte[] output, byte[] error, int exit, string loaded) => new
    {
        token, stdout = Hash(output), stderr = Hash(error), exit, loaded
    };

    private static void Check(Plan plan, Receipt row)
    {
        Require(row.Exit == 0 && row.Stderr.Length == 0 && Hash(row.Stdout) == plan.ExpectedStdout,
            "Unexpected check result.");
        var loaded = File.ReadAllBytes(Sidecar(row.Launch));
        var expected = new Observation(row.Launch, Host, [Probe, "check"], plan.Images[..Required.Length]);
        Require(Hash(loaded) == row.Loaded && loaded.SequenceEqual(Encode(expected)), "Child identity mismatch.");
    }

    private sealed record ProcessResult(int Pid, byte[] Stdout, byte[] Stderr, int Exit);

    private static ProcessResult RunProbe(ProcessStartInfo start, Action<int> started)
    {
        using var output = new MemoryStream();
        using var error = new MemoryStream();
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Start failed.");
        var stdout = child.StandardOutput.BaseStream.CopyToAsync(output);
        var stderr = child.StandardError.BaseStream.CopyToAsync(error);
        try { started(child.Id); }
        finally
        {
            child.WaitForExit();
            System.Threading.Tasks.Task.WaitAll(stdout, stderr);
        }
        return new(child.Id, output.ToArray(), error.ToArray(), child.ExitCode);
    }

    private static object Capture(string directory, Plan plan, string digest)
    {
        Require(Directory.GetFileSystemEntries(directory).Length == 1, "Batch already used.");
        using var witness = NewFile(Path.Combine(directory, "witness.jsonl"));
        using var receipt = NewFile(Path.Combine(directory, "receipt.jsonl"));
        for (int slot = 0; slot < plan.Slots.Length; slot++)
        {
            var context = new Launch(plan.Batch, digest, slot, Guid.NewGuid().ToString("N").ToUpperInvariant(), 0);
            var start = new ProcessStartInfo(Host)
            {
                ArgumentList = { Probe, "check" }, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.Environment["DOTNET_STARTUP_HOOKS"] = Tool;
            start.Environment["SEEK_CHECK_LAUNCH"] = JsonSerializer.Serialize(context, Json);
            var launch = context;
            var result = RunProbe(start, pid =>
            {
                launch = context with { Pid = pid };
                Append(witness, launch);
            });
            string loaded = File.Exists(Sidecar(launch)) ? Hash(File.ReadAllBytes(Sidecar(launch))) : "";
            Append(witness, Completion(launch.Token, result.Stdout, result.Stderr, result.Exit, loaded));
            var row = new Receipt(launch, result.Stdout, result.Stderr, result.Exit, loaded);
            Append(receipt, row);
            Check(plan, row);
        }
        return new { plan.Batch, plan = digest, witness = Seal(witness), receipt = Seal(receipt) };
    }

    private static void Verify(string directory, Plan plan, string digest, string witnessHash, string receiptHash)
    {
        // Plan, two ledgers and exactly one load record per child.
        Require(Directory.GetFileSystemEntries(directory).Length == 3 + plan.Slots.Length, "Incomplete or extra files.");
        var witness = File.ReadAllBytes(Path.Combine(directory, "witness.jsonl"));
        var receipt = File.ReadAllBytes(Path.Combine(directory, "receipt.jsonl"));
        Require(Hash(witness) == witnessHash && Hash(receipt) == receiptHash, "Seal mismatch.");
        var lines = new UTF8Encoding(false, true).GetString(receipt).Split('\n');
        Require(lines.Length == plan.Slots.Length + 1 && lines[^1] == "", "Incomplete or extra receipts.");
        using var events = new MemoryStream();
        string? previous = null;
        for (int i = 0; i < plan.Slots.Length; i++)
        {
            var row = JsonSerializer.Deserialize<Receipt>(lines[i], Json)!;
            var launch = row.Launch;
            Require(JsonSerializer.Serialize(row, Json) == lines[i] &&
                launch.Batch == plan.Batch && launch.Plan == digest && launch.Slot == i && launch.Pid > 0 &&
                Hex(launch.Token, 32) && launch.Token != previous, "Invalid launch.");
            previous = launch.Token;
            Check(plan, row);
            Append(events, launch);
            Append(events, Completion(launch.Token, row.Stdout, row.Stderr, row.Exit, row.Loaded));
        }
        Require(events.ToArray().SequenceEqual(witness), "Launch witness mismatch.");
    }

    public static int Main(string[] args)
    {
        if (args is ["slot-image" or "preview-slot" or "capture-slot", ..]) return RunSlot(args);
        if (args is not (["plan" or "capture", _, _] or ["verify", _, _, _, _]))
        {
            Console.Error.WriteLine("CheckWitness plan <batch> <expected-stdout-sha> | capture <batch> <plan-sha> | verify <batch> <plan-sha> <witness-sha> <receipt-sha>");
            return 2;
        }
        try
        {
            string batch = args[1];
            Require(Hex(batch, 32), "Invalid batch.");
            string directory = Path.Combine(Root, batch);
            Require(new DirectoryInfo(Root).LinkTarget == null && new DirectoryInfo(directory).LinkTarget == null,
                "Redirected witness directory.");
            string path = Path.Combine(directory, "plan.json");
            if (args[0] == "plan")
            {
                var bytes = Encode(Inventory(batch, args[2]));
                Require(!Directory.Exists(directory), "Existing batch.");
                Directory.CreateDirectory(directory);
                using (var file = NewFile(path)) file.Write(bytes);
                Console.WriteLine(JsonSerializer.Serialize(new { batch, plan = Hash(bytes) }));
                return 0;
            }

            var original = File.ReadAllBytes(path);
            string digest = Hash(original);
            Require(digest == args[2], "Wrong plan digest.");
            var plan = Inventory(batch, JsonSerializer.Deserialize<Plan>(original, Json)!.ExpectedStdout);
            Require(original.SequenceEqual(Encode(plan)), "Plan or image drift.");
            if (args[0] == "capture")
            {
                Console.WriteLine(JsonSerializer.Serialize(Capture(directory, plan, digest), Json));
            }
            else
            {
                Verify(directory, plan, digest, args[3], args[4]);
                Console.WriteLine(JsonSerializer.Serialize(new { batch, plan = digest, verified = plan.Slots.Length }));
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}

internal static class StartupHook
{
    public static void Initialize() => CheckWitness.Observe();
}
