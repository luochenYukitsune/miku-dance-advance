// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.Loader;
using Mda.App;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EditorRuntimeProbeContractTests
{
    [Fact]
    public void ProductEvidenceRequiresBothRootsAndTheOriginalPublishedBytes() => VerifyPublishedBytes();

    [Fact]
    public void UnloadingAnotherFixtureDoesNotChangeTheProbeSample()
    {
        // Unload requests collection. A different test can still observe the assembly afterwards.
        var context = new AssemblyLoadContext(null, isCollectible: true);
        var copy = context.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "Yukiori.ViewOutput.dll"));
        context.Unload();

        Assert.Contains(copy, AppDomain.CurrentDomain.GetAssemblies());
        VerifyPublishedBytes();
        GC.KeepAlive(copy);
    }

    private static void VerifyPublishedBytes()
    {
        string root = AppContext.BaseDirectory;
        string[] names = ["Mda.App", "Yukiori.ViewOutput", "Yukiori.Rendering.D3D12"];
        var expected = names.Select(name => Path.Combine(root, name + ".dll"))
            .ToDictionary(path => path, path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
        // The shared test worker also hosts plugins whose directories can move after Unload().
        var required = EditorProductAssembly.ResolveRequired();
        var targets = EditorProductAssembly.Capture(required);
        Assert.Equal(names.Order(), targets.Select(a => a.Name).Order());
        EditorProductAssembly.Verify(targets, root, expected);
        var withDependency = EditorProductAssembly.Capture([.. required, System.Reflection.Assembly.Load("Yukiori.Core")]);
        Assert.Contains(withDependency, item => item.Name == "Yukiori.Core");
        Assert.Throws<InvalidOperationException>(() => EditorProductAssembly.Verify(withDependency, root, expected));
        Assert.False(EditorProductAssembly.IsProduct("MdaX.App"));
        Assert.False(EditorProductAssembly.IsProduct("YukioriX.Core"));

        foreach (var target in targets)
        {
            var others = targets.Where(a => a != target).ToArray();
            Assert.Throws<InvalidOperationException>(() => EditorProductAssembly.Verify(others, root, expected));
            var outside = target with { Location = Path.Combine(root, "..", target.Name + ".dll") };
            Assert.Throws<InvalidOperationException>(() => EditorProductAssembly.Verify([.. targets, outside], root, expected));
            var modified = target with { Sha256 = new string('0', 64) };
            Assert.Throws<InvalidOperationException>(() => EditorProductAssembly.Verify([.. others, modified], root, expected));
        }
    }

    private static EditorPreviewCapabilities Snapshot => new(XeSs: new(false, []))
    {
        AdapterName = "test adapter", QueryWidth = 640, QueryHeight = 480
    };

    [Fact]
    public void ViewIdsPreferQualityAndIncludeNativeAaForSupportedProviders()
    {
        var snapshot = Snapshot with
        {
            FsrStatus = ViewFsrRuntimeStatus.ContextCreated,
            XeSs = new(true, [1, 6, 3])
        };
        var plan = EditorRuntimeProbePlan.Create(snapshot, 640, 480, ["Fsr", "XeSs"]);
        Assert.Equal([ViewXeSsQuality.Quality, ViewXeSsQuality.NativeAa], plan.XeSs);
    }

    [Fact]
    public void FallbackUsesFirstInitializedQualityAndDoesNotRepeatNativeAa()
    {
        var snapshot = Snapshot with { XeSs = new(true, [5, 0]) };
        var plan = EditorRuntimeProbePlan.Create(snapshot, 640, 480, []);
        Assert.Equal(ViewXeSsQuality.UltraQualityPlus, Assert.Single(plan.XeSs));

        var nativeOnly = Snapshot with { XeSs = new(true, [6]) };
        var nativePlan = EditorRuntimeProbePlan.Create(nativeOnly, 640, 480, []);
        Assert.Equal(ViewXeSsQuality.NativeAa, Assert.Single(nativePlan.XeSs));
    }

    [Theory]
    [InlineData("fsr")]
    [InlineData("XESS")]
    public void UnavailableProvidersMayOnlyBeSkippedWhenOptional(string provider)
    {
        var plan = EditorRuntimeProbePlan.Create(Snapshot, 640, 480, []);
        Assert.Empty(plan.XeSs);
        Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(Snapshot, 640, 480, [provider]));
    }

    [Fact]
    public void ARequiredProviderCannotBeSatisfiedByAnotherInstalledProvider()
    {
        var snapshot = Snapshot with { XeSs = new(true, [3]) };
        var plan = EditorRuntimeProbePlan.Create(snapshot, 640, 480, ["XESS"]);
        Assert.Equal(ViewXeSsQuality.Quality, Assert.Single(plan.XeSs));
        Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(snapshot, 640, 480, ["XeSs", "Fsr"]));
        Assert.Throws<ArgumentException>(() => EditorRuntimeProbePlan.Create(snapshot, 640, 480, ["unknown"]));
    }

    [Theory]
    [InlineData("Dlss")]
    [InlineData("dlss")]
    public void RetiredDlssProviderIsExplicitlyRejectedByProbePlan(string provider)
    {
        var snapshot = Snapshot with
        {
            FsrStatus = ViewFsrRuntimeStatus.ContextCreated,
            XeSs = new(true, [3, 6])
        };
        Assert.Throws<ArgumentException>(() => EditorRuntimeProbePlan.Create(snapshot, 640, 480, [provider]));
    }

    [Fact]
    public void NoDeviceOrWrongQueryDimensionsCannotPassAsOptionalAbsence()
    {
        var failed = Snapshot with { DeviceUnavailableReason = "device creation failed" };
        Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(failed, 640, 480, []));
        Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(Snapshot with { AdapterName = null }, 640, 480, []));
        Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(Snapshot, 640, 720, []));
        Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(Snapshot, 800, 480, []));
    }

    [Fact]
    public void InconsistentOrUnknownViewQualitiesCannotSilentlyLoseCoverage()
    {
        foreach (var result in new ViewTemporalUpscalerProbeResult?[] { null, new(true, []), new(false, [1]), new(true, [3, 103]) })
        {
            Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(Snapshot with { XeSs = result }, 640, 480, []));
        }
    }
}
