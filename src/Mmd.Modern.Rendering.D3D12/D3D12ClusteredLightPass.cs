using System.Numerics;
using System.Runtime.InteropServices;
using Mmd.Modern.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D12;

namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Recorded Clustered Forward 3D frustum grid and compute light-culling statistics.</summary>
public sealed record D3D12ClusteredLightStatistics(
    bool Active,
    int GridX,
    int GridY,
    int GridZ,
    int TotalClusters,
    int ActiveLightCount,
    int MaxLightsPerCluster,
    int DispatchCount);

/// <summary>Rewrites forward NativeDirect light iteration to look up the fragment's 3D frustum cluster
/// light list in space3 while keeping Forward shaders untouched.</summary>
internal static class OriginalClusteredLightShader
{
    internal static readonly string HlslHeader = D3D12EmbeddedShaders.ReadWithLineDirective("ClusteredLightHeader.hlsl");

    private const string CompactLoopAnchor = "[loop] for(uint i=0;i<(uint)NativeInfo.x;i++) {";
    private const string SpacedLoopAnchor = "[loop] for (uint i = 0; i < (uint)NativeInfo.x; i++) {";

    internal static readonly string ClusteredLoopReplacement = D3D12EmbeddedShaders.ReadWithLineDirective("ClusteredLightLoop.hlsl");

    internal static string Apply(string source)
    {
        int insertAt = source.IndexOf("float3 NativeDirect(", StringComparison.Ordinal);
        if (insertAt < 0)
            throw new InvalidOperationException("Clustered light shader NativeDirect anchor missing.");

        string anchor;
        int loopAt = source.IndexOf(CompactLoopAnchor, insertAt, StringComparison.Ordinal);
        if (loopAt >= 0)
        {
            anchor = CompactLoopAnchor;
        }
        else
        {
            loopAt = source.IndexOf(SpacedLoopAnchor, insertAt, StringComparison.Ordinal);
            if (loopAt < 0)
                throw new InvalidOperationException("Clustered light shader loop anchor missing.");
            anchor = SpacedLoopAnchor;
        }

        string updated = D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(source, anchor, ClusteredLoopReplacement, startIndex: insertAt);
        return D3D12EmbeddedShaders.InsertBeforeAnchorWithLineSync(updated, "float3 NativeDirect(", HlslHeader);
    }
}

/// <summary>GPU compute pass that builds 3D frustum cluster AABBs (exponential depth slices for perspective,
/// uniform slices for orthographic) and culls native scene lights into per-cluster offset/count + index buffers.</summary>
internal sealed class D3D12ClusteredLightPass(D3D12GpuRuntime runtime, D3D12GpuCache cache)
{
    private (byte[] Build, byte[] Cull)? shaders;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct BuildConstants(
        Matrix4x4 InverseProjection,
        Vector4 NearFarLogOrtho,
        RayGiUInt4 GridAndSign);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CullConstants(
        Matrix4x4 View,
        RayGiUInt4 GridAndCount,
        RayGiUInt4 Limits);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct PixelConstants(
        Matrix4x4 ClusterView,
        Vector4 ClusterParams,
        Vector4 ClusterViewport,
        RayGiUInt4 ClusterGridDims);

    internal sealed record PreparedClusteredLights(
        ulong PixelConstantsAddress,
        ID3D12Resource LightGrid,
        ID3D12Resource LightIndices,
        D3D12ClusteredLightStatistics Statistics);

    internal PreparedClusteredLights Record(
        D3D12RecordingContext context,
        SceneCamera camera,
        int width,
        int height,
        ulong nativeFrameConstantsAddress,
        int lightCount,
        ClusterGridDimensions? gridOverride = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(camera);
        if (!ReferenceEquals(context.Runtime, runtime) || !runtime.IsRecording)
            throw new InvalidOperationException("Clustered light pass requires this runtime's active recording frame.");
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width));

        var grid = gridOverride ?? ClusterGridDimensions.Default;
        grid.Validate();
        int totalClusters = grid.TotalClusters;

        var view = ClusteredLightingMath.CreateViewMatrix(camera);
        var projection = ClusteredLightingMath.CreateProjectionMatrix(camera, width, height);
        if (!Matrix4x4.Invert(projection, out var inverseProjection))
            throw new InvalidOperationException("Camera projection matrix must be invertible for clustered lighting.");

        bool orthographic = camera.VerticalFovDegrees is null;
        float near = camera.Near;
        float far = camera.Far;
        float logRatio = MathF.Log(far / near);

        var pipeline = GetPipelines();
        ulong aabbBytes = checked((ulong)totalClusters * 32UL);
        ulong gridBytes = checked((ulong)totalClusters * 8UL);
        ulong indexBytes = checked((ulong)grid.TotalIndexCapacity * 4UL);

        var aabbBuffer = runtime.Transients.Resource(context, HeapType.Default,
            ResourceDescription.Buffer(aabbBytes, ResourceFlags.AllowUnorderedAccess), ResourceStates.UnorderedAccess);
        var lightGridBuffer = runtime.Transients.Resource(context, HeapType.Default,
            ResourceDescription.Buffer(gridBytes, ResourceFlags.AllowUnorderedAccess), ResourceStates.UnorderedAccess);
        var lightIndexBuffer = runtime.Transients.Resource(context, HeapType.Default,
            ResourceDescription.Buffer(indexBytes, ResourceFlags.AllowUnorderedAccess), ResourceStates.UnorderedAccess);

        var commands = context.Commands;

        // Pass 1: Build 3D frustum cluster AABBs in view space.
        var buildCb = new BuildConstants(
            inverseProjection,
            new Vector4(near, far, logRatio, orthographic ? 1f : 0f),
            new RayGiUInt4((uint)grid.X, (uint)grid.Y, (uint)grid.Z, camera.LeftHanded ? 1u : 0u));

        commands.SetComputeRootSignature(pipeline.BuildRoot);
        commands.SetPipelineState(pipeline.BuildState);
        commands.SetComputeRootConstantBufferView(0, context.UploadConstants(buildCb));
        commands.SetComputeRootUnorderedAccessView(1, aabbBuffer.GPUVirtualAddress);
        commands.Dispatch((grid.X + 3) / 4, (grid.Y + 3) / 4, (grid.Z + 3) / 4);
        commands.ResourceBarrierTransition(aabbBuffer, ResourceStates.UnorderedAccess, ResourceStates.NonPixelShaderResource);

        // Pass 2: Cull all active native lights against each cluster AABB.
        var cullCb = new CullConstants(
            view,
            new RayGiUInt4((uint)grid.X, (uint)grid.Y, (uint)grid.Z, (uint)Math.Max(0, lightCount)),
            new RayGiUInt4((uint)grid.MaxLightsPerCluster, (uint)totalClusters, 0u, 0u));

        commands.SetComputeRootSignature(pipeline.CullRoot);
        commands.SetPipelineState(pipeline.CullState);
        commands.SetComputeRootConstantBufferView(0, context.UploadConstants(cullCb));
        commands.SetComputeRootConstantBufferView(1, nativeFrameConstantsAddress);
        commands.SetComputeRootShaderResourceView(2, aabbBuffer.GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(3, lightGridBuffer.GPUVirtualAddress);
        commands.SetComputeRootUnorderedAccessView(4, lightIndexBuffer.GPUVirtualAddress);
        commands.Dispatch((totalClusters + 63) / 64, 1, 1);

        commands.ResourceBarrierTransition(lightGridBuffer, ResourceStates.UnorderedAccess, ResourceStates.PixelShaderResource);
        commands.ResourceBarrierTransition(lightIndexBuffer, ResourceStates.UnorderedAccess, ResourceStates.PixelShaderResource);

        var pixelCb = new PixelConstants(
            view,
            new Vector4(near, far, logRatio, orthographic ? 1f : 0f),
            new Vector4(1f / width, 1f / height, camera.LeftHanded ? 1f : -1f, 0f),
            new RayGiUInt4((uint)grid.X, (uint)grid.Y, (uint)grid.Z, (uint)grid.MaxLightsPerCluster));
        ulong pixelCbAddr = context.UploadConstants(pixelCb);

        var stats = new D3D12ClusteredLightStatistics(
            Active: true,
            GridX: grid.X,
            GridY: grid.Y,
            GridZ: grid.Z,
            TotalClusters: totalClusters,
            ActiveLightCount: lightCount,
            MaxLightsPerCluster: grid.MaxLightsPerCluster,
            DispatchCount: 2);

        return new PreparedClusteredLights(pixelCbAddr, lightGridBuffer, lightIndexBuffer, stats);
    }

    private sealed record Pipelines(
        ID3D12RootSignature BuildRoot,
        ID3D12PipelineState BuildState,
        ID3D12RootSignature CullRoot,
        ID3D12PipelineState CullState);

    private Pipelines GetPipelines()
    {
        var compiled = GetShaders();
        var buildRoot = cache.Get("clustered:build-root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
            [
                new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
                new(RootParameterType.UnorderedAccessView, new RootDescriptor(0, 0), ShaderVisibility.All),
            ]), RootSignatureVersion.Version10));
        var buildState = cache.Get("clustered:build-pso", () =>
        {
            var pso = runtime.CreateComputePipelineState(new ComputePipelineStateDescription
            { RootSignature = buildRoot, ComputeShader = compiled.Build });
            runtime.PipelineCreations++;
            return pso;
        });
        var cullRoot = cache.Get("clustered:cull-root", () => runtime.CreateRootSignature(
            new RootSignatureDescription(RootSignatureFlags.None,
            [
                new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
                new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 1), ShaderVisibility.All),
                new(RootParameterType.ShaderResourceView, new RootDescriptor(0, 0), ShaderVisibility.All),
                new(RootParameterType.UnorderedAccessView, new RootDescriptor(0, 0), ShaderVisibility.All),
                new(RootParameterType.UnorderedAccessView, new RootDescriptor(1, 0), ShaderVisibility.All),
            ]), RootSignatureVersion.Version10));
        var cullState = cache.Get("clustered:cull-pso", () =>
        {
            var pso = runtime.CreateComputePipelineState(new ComputePipelineStateDescription
            { RootSignature = cullRoot, ComputeShader = compiled.Cull });
            runtime.PipelineCreations++;
            return pso;
        });
        return new Pipelines(buildRoot, buildState, cullRoot, cullState);
    }

    internal static IEnumerable<D3D12FxcShaderRequest> GetPrewarmRequests()
    {
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
        yield return new(BuildSource, "CSBuildClusters", "clustered-build.hlsl", "cs_5_1", flags);
        yield return new(CullSource, "CSCullLights", "clustered-cull.hlsl", "cs_5_1", flags);
    }

    private (byte[] Build, byte[] Cull) GetShaders()
    {
        if (shaders is { } cached) return cached;
        const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
        var build = D3D12FxcShaderCache.Compile(BuildSource, "CSBuildClusters", "clustered-build.hlsl", "cs_5_1", flags);
        var cull = D3D12FxcShaderCache.Compile(CullSource, "CSCullLights", "clustered-cull.hlsl", "cs_5_1", flags);
        runtime.ShaderCompilations += 2;
        return (shaders = (build, cull)).Value;
    }

    internal static readonly string BuildSource = D3D12EmbeddedShaders.ReadWithLineDirective("ClusteredBuild.hlsl");

    internal static readonly string CullSource = D3D12EmbeddedShaders.ReadWithLineDirective("ClusteredCull.hlsl");
}
