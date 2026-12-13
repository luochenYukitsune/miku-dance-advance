using Mmd.Modern.App;
using Mmd.Modern.ViewOutput;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed class EditorRuntimeProbeContractTests
{
    private static EditorPreviewCapabilities Snapshot => new(XeSs: new(false, []), Dlss: new(false, []))
    {
        AdapterName = "test adapter", QueryWidth = 640, QueryHeight = 480
    };

    [Fact]
    public void ViewIdsPreferQualityAndIncludeNativeAaForBothProviders()
    {
        var snapshot = Snapshot with
        {
            FsrStatus = ViewFsrRuntimeStatus.ContextCreated,
            XeSs = new(true, [1, 6, 3]),
            Dlss = new(true, [5, 2, 0])
        };
        var plan = EditorRuntimeProbePlan.Create(snapshot, 640, 480, ["Fsr", "XeSs", "Dlss"]);
        Assert.Equal([ViewXeSsQuality.Quality, ViewXeSsQuality.NativeAa], plan.XeSs);
        Assert.Equal([ViewDlssQuality.Quality, ViewDlssQuality.NativeAa], plan.Dlss);
    }

    [Fact]
    public void FallbackUsesFirstInitializedQualityAndDoesNotRepeatNativeAa()
    {
        var snapshot = Snapshot with { XeSs = new(true, [5, 0]), Dlss = new(true, [5]) };
        var plan = EditorRuntimeProbePlan.Create(snapshot, 640, 480, []);
        Assert.Equal(ViewXeSsQuality.UltraQualityPlus, Assert.Single(plan.XeSs));
        Assert.Equal(ViewDlssQuality.NativeAa, Assert.Single(plan.Dlss));
    }

    [Theory]
    [InlineData("fsr")]
    [InlineData("XESS")]
    [InlineData("Dlss")]
    public void UnavailableProvidersMayOnlyBeSkippedWhenOptional(string provider)
    {
        var plan = EditorRuntimeProbePlan.Create(Snapshot, 640, 480, []);
        Assert.Empty(plan.XeSs);
        Assert.Empty(plan.Dlss);
        Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(Snapshot, 640, 480, [provider]));
    }

    [Fact]
    public void ARequiredProviderCannotBeSatisfiedByAnotherInstalledProvider()
    {
        var snapshot = Snapshot with { XeSs = new(true, [3]) };
        var plan = EditorRuntimeProbePlan.Create(snapshot, 640, 480, ["XESS"]);
        Assert.Equal(ViewXeSsQuality.Quality, Assert.Single(plan.XeSs));
        Assert.Empty(plan.Dlss);
        Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(snapshot, 640, 480, ["XeSs", "Dlss"]));
        Assert.Throws<ArgumentException>(() => EditorRuntimeProbePlan.Create(snapshot, 640, 480, ["unknown"]));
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
            Assert.Throws<InvalidOperationException>(() => EditorRuntimeProbePlan.Create(Snapshot with { Dlss = result }, 640, 480, []));
        }
    }
}
