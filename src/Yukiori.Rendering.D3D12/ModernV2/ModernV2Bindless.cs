// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>Standard dynamic sampler indices in the global Modern V2 sampler heap (s0..s31, space0).</summary>
internal enum ModernV2SamplerSlot : uint
{
    PointClamp = 0,
    PointWrap = 1,
    LinearClamp = 2,
    LinearWrap = 3,
    Aniso16WrapBias0 = 4,
    Aniso16ClampBias0 = 5,
    Aniso16WrapNegBias = 6,   // -0.5 MipBias for crisp anime character textures
    Aniso16ClampNegBias = 7,
    Aniso8WrapNegBias = 8,
    Aniso8ClampNegBias = 9,
    Aniso4WrapNegBias = 10,
    Aniso4ClampNegBias = 11,
    LinearBorderWhite = 12,
    LinearBorderBlack = 13,
    PointBorderWhite = 14,
    PointBorderBlack = 15,
    Aniso8WrapBias0 = 16,
    Aniso4WrapBias0 = 17,
    Aniso8ClampBias0 = 18,
    Aniso4ClampBias0 = 19,
    Aniso2WrapBias0 = 20,
    Aniso2ClampBias0 = 21,
    Aniso2WrapNegBias = 22,
    Aniso2ClampNegBias = 23,
}

/// <summary>Comparison sampler indices in the global comparison sampler table (s0..s3, space1).</summary>
internal enum ModernV2ComparisonSamplerSlot : uint
{
    ShadowLessEqual = 0,
    ShadowGreaterEqual = 1,
}

/// <summary>
/// Single global Root Signature 1.1 with ZERO StaticSamplerDescriptions + dynamic SamplerState[] heap +
/// per-space unbounded SRV tables (Tier 2+ / SM6.0 simulated bindless) + bounded UAV table.
/// Removing StaticSamplerDescription unlocks ID3D12PipelineLibrary disk PSO caching for all V2 graphics PSOs.
/// </summary>
internal sealed class ModernV2Bindless : IDisposable
{
    internal const int RootParamConstants = 0;       // b0, space0 (16 uints)
    internal const int RootParamFrameCbv = 1;        // b1, space0
    internal const int RootParamPassCbv = 2;         // b2, space0
    internal const int RootParamSamplerTable = 3;    // s0..s31, space0
    internal const int RootParamCmpSamplerTable = 4; // s0..s3, space1
    internal const int RootParamBindlessSrvs = 5;    // unbounded t0 space1..space6
    internal const int RootParamUavTable = 6;        // u0..u7 space0 & space1

    internal const int RegularSamplerCount = 32;
    internal const int ComparisonSamplerCount = 4;
    internal const int TotalSamplerDescriptors = RegularSamplerCount + ComparisonSamplerCount;
    internal const int UavTableSize = 8;

    private const int InitialSrvCapacity = 4096;
    private const int UavHeapReservedCount = 256;
    private const int SlotCount = D3D12SsaaGiMemoryBudget.MaximumInFlightFrames;

    private readonly D3D12GpuRuntime runtime;
    private readonly ID3D12Device device;
    private readonly int srvStride;
    private readonly int samplerStride;
    private readonly ID3D12DescriptorHeap samplerHeap;
    private readonly GpuDescriptorHandle samplerTableGpuStart;
    private readonly GpuDescriptorHandle cmpSamplerTableGpuStart;

    private readonly SlotDescriptorRing[] srvSlots = new SlotDescriptorRing[SlotCount];
    private bool disposed;

    private sealed class SlotDescriptorRing(ID3D12DescriptorHeap heap, int srvCapacity, int uavCapacity) : IDisposable
    {
        internal readonly ID3D12DescriptorHeap Heap = heap;
        internal readonly int SrvCapacity = srvCapacity;
        internal readonly int UavStart = srvCapacity;
        internal readonly int UavCapacity = uavCapacity;
        internal int NextSrv;
        internal int NextUav;
        internal long LastFrameId = -1;

        internal void Reset()
        {
            NextSrv = 0;
            NextUav = 0;
        }

        public void Dispose() => Heap.Dispose();
    }

    internal ID3D12RootSignature GlobalRootSignature { get; }
    internal int SrvDescriptorStride => srvStride;

    internal ModernV2Bindless(D3D12GpuRuntime runtime)
    {
        this.runtime = runtime;
        device = runtime.Device;
        srvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        samplerStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.Sampler);

        GlobalRootSignature = CreateGlobalRootSignature(runtime);
        samplerHeap = CreateAndPopulateSamplerHeap(device, samplerStride);
        samplerTableGpuStart = samplerHeap.GetGPUDescriptorHandleForHeapStart();
        var cmpStart = samplerTableGpuStart;
        cmpStart.Offset(RegularSamplerCount, samplerStride);
        cmpSamplerTableGpuStart = cmpStart;

        for (int i = 0; i < SlotCount; i++)
            srvSlots[i] = CreateSrvSlotRing(InitialSrvCapacity);
    }

    private SlotDescriptorRing CreateSrvSlotRing(int srvCapacity)
    {
        int total = checked(srvCapacity + UavHeapReservedCount);
        var heap = device.CreateDescriptorHeap(new DescriptorHeapDescription(
            DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
            total,
            DescriptorHeapFlags.ShaderVisible));
        return new SlotDescriptorRing(heap, srvCapacity, UavHeapReservedCount);
    }

    private static ID3D12RootSignature CreateGlobalRootSignature(D3D12GpuRuntime runtime)
    {
        const DescriptorRangeFlags bindlessSrvFlags = DescriptorRangeFlags.DescriptorsVolatile;
        const DescriptorRangeFlags uavFlags = DescriptorRangeFlags.DescriptorsVolatile;

        var srvRanges = new DescriptorRange1[]
        {
            new(DescriptorRangeType.ShaderResourceView, -1, 0, 1, 0, bindlessSrvFlags), // space1: Texture2D<float4>[]
            new(DescriptorRangeType.ShaderResourceView, -1, 0, 2, 0, bindlessSrvFlags), // space2: TextureCube<float4>[]
            new(DescriptorRangeType.ShaderResourceView, -1, 0, 3, 0, bindlessSrvFlags), // space3: ByteAddressBuffer[]
            new(DescriptorRangeType.ShaderResourceView, -1, 0, 4, 0, bindlessSrvFlags), // space4: Texture2D<float>[]
            new(DescriptorRangeType.ShaderResourceView, -1, 0, 5, 0, bindlessSrvFlags), // space5: Texture2D<uint>[]
            new(DescriptorRangeType.ShaderResourceView, -1, 0, 6, 0, bindlessSrvFlags), // space6: Texture2D<float2>[]
            new(DescriptorRangeType.ShaderResourceView, -1, 0, 7, 0, bindlessSrvFlags), // space7: Texture2DMS<float4>[]
            new(DescriptorRangeType.ShaderResourceView, -1, 0, 8, 0, bindlessSrvFlags), // space8: Texture2DMS<float>[]
        };

        var uavRanges = new DescriptorRange1[]
        {
            new(DescriptorRangeType.UnorderedAccessView, UavTableSize, 0, 0, 0, uavFlags), // space0: RWTexture2D<float4>[8]
            new(DescriptorRangeType.UnorderedAccessView, UavTableSize, 0, 1, 0, uavFlags), // space1: RWByteAddressBuffer[8]
        };

        var parameters1 = new RootParameter1[]
        {
            new(new RootConstants(0, 0, 16), ShaderVisibility.All),
            new(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0, RootDescriptorFlags.DataStaticWhileSetAtExecute), ShaderVisibility.All),
            new(RootParameterType.ConstantBufferView, new RootDescriptor1(2, 0, RootDescriptorFlags.DataStaticWhileSetAtExecute), ShaderVisibility.All),
            new(new RootDescriptorTable1(new DescriptorRange1(DescriptorRangeType.Sampler, RegularSamplerCount, 0, 0, 0, DescriptorRangeFlags.None)), ShaderVisibility.All),
            new(new RootDescriptorTable1(new DescriptorRange1(DescriptorRangeType.Sampler, ComparisonSamplerCount, 0, 1, 0, DescriptorRangeFlags.None)), ShaderVisibility.All),
            new(new RootDescriptorTable1(srvRanges), ShaderVisibility.All),
            new(new RootDescriptorTable1(uavRanges), ShaderVisibility.All),
        };

        // ZERO StaticSamplerDescription -> unlocks ID3D12PipelineLibrary graphics PSO disk caching!
        var desc1 = new RootSignatureDescription1(
            RootSignatureFlags.AllowInputAssemblerInputLayout,
            parameters1,
            Array.Empty<StaticSamplerDescription>());

        var rootSignature = runtime.Device.CreateRootSignature(desc1);

        // Register a matching hash descriptor (HasStaticSamplers = false, Version11) with D3D12PipelineLibraryCache
        // so all graphics and compute PSOs created against GlobalRootSignature use disk pipeline caching.
        var hashDesc = new RootSignatureDescription(
            RootSignatureFlags.AllowInputAssemblerInputLayout,
            [
                new(new RootConstants(0, 0, 16), ShaderVisibility.All),
                new(RootParameterType.ConstantBufferView, new RootDescriptor(1, 0), ShaderVisibility.All),
                new(RootParameterType.ConstantBufferView, new RootDescriptor(2, 0), ShaderVisibility.All),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.Sampler, RegularSamplerCount, 0, 0, 0)), ShaderVisibility.All),
                new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.Sampler, ComparisonSamplerCount, 0, 1, 0)), ShaderVisibility.All),
                new(new RootDescriptorTable(
                    new DescriptorRange(DescriptorRangeType.ShaderResourceView, -1, 0, 1, 0),
                    new DescriptorRange(DescriptorRangeType.ShaderResourceView, -1, 0, 2, 0),
                    new DescriptorRange(DescriptorRangeType.ShaderResourceView, -1, 0, 3, 0),
                    new DescriptorRange(DescriptorRangeType.ShaderResourceView, -1, 0, 4, 0),
                    new DescriptorRange(DescriptorRangeType.ShaderResourceView, -1, 0, 5, 0),
                    new DescriptorRange(DescriptorRangeType.ShaderResourceView, -1, 0, 6, 0),
                    new DescriptorRange(DescriptorRangeType.ShaderResourceView, -1, 0, 7, 0),
                    new DescriptorRange(DescriptorRangeType.ShaderResourceView, -1, 0, 8, 0)), ShaderVisibility.All),
                new(new RootDescriptorTable(
                    new DescriptorRange(DescriptorRangeType.UnorderedAccessView, UavTableSize, 0, 0, 0),
                    new DescriptorRange(DescriptorRangeType.UnorderedAccessView, UavTableSize, 0, 1, 0)), ShaderVisibility.All),
            ],
            Array.Empty<StaticSamplerDescription>());
        runtime.PipelineLibrary.RegisterRootSignature(rootSignature, hashDesc, RootSignatureVersion.Version11);
        return rootSignature;
    }

    // D3D12_SAMPLER_DESC has four scalar border values. Vortice 2.3.0 uses Color4,
    // whose SIMD alignment can insert padding before the border and shift both LOD limits.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct NativeSamplerDescription
    {
        public Filter Filter;
        public TextureAddressMode AddressU, AddressV, AddressW;
        public float MipLODBias;
        public uint MaxAnisotropy;
        public ComparisonFunction ComparisonFunction;
        public float BorderRed, BorderGreen, BorderBlue, BorderAlpha;
        public float MinLOD, MaxLOD;
    }

    private static ID3D12DescriptorHeap CreateAndPopulateSamplerHeap(ID3D12Device device, int stride)
    {
        var heap = device.CreateDescriptorHeap(new DescriptorHeapDescription(
            DescriptorHeapType.Sampler, TotalSamplerDescriptors, DescriptorHeapFlags.ShaderVisible));
        var start = heap.GetCPUDescriptorHandleForHeapStart();

        void Write(int index, NativeSamplerDescription desc)
        {
            var handle = start;
            handle.Offset(index, stride);
            // CreateSampler forwards this reference directly. Use the wrapper as checked
            // storage for the native bytes on runtimes both with and without SIMD padding.
            SamplerDescription storage = default;
            MemoryMarshal.Write(MemoryMarshal.AsBytes(new Span<SamplerDescription>(ref storage)), in desc);
            device.CreateSampler(ref storage, handle);
        }

        static NativeSamplerDescription Make(Filter filter, TextureAddressMode addr, uint aniso = 1, float mipBias = 0f,
            ComparisonFunction cmp = ComparisonFunction.Never, float border = 1f) => new()
            {
                Filter = filter,
                AddressU = addr,
                AddressV = addr,
                AddressW = addr,
                MipLODBias = mipBias,
                MaxAnisotropy = aniso,
                ComparisonFunction = cmp,
                BorderRed = border,
                BorderGreen = border,
                BorderBlue = border,
                BorderAlpha = border,
                MinLOD = 0f,
                MaxLOD = float.MaxValue,
            };

        var defaultLinearClamp = Make(Filter.MinMagMipLinear, TextureAddressMode.Clamp);
        for (int i = 0; i < RegularSamplerCount; i++)
            Write(i, defaultLinearClamp);

        Write((int)ModernV2SamplerSlot.PointClamp, Make(Filter.MinMagMipPoint, TextureAddressMode.Clamp));
        Write((int)ModernV2SamplerSlot.PointWrap, Make(Filter.MinMagMipPoint, TextureAddressMode.Wrap));
        Write((int)ModernV2SamplerSlot.LinearClamp, Make(Filter.MinMagMipLinear, TextureAddressMode.Clamp));
        Write((int)ModernV2SamplerSlot.LinearWrap, Make(Filter.MinMagMipLinear, TextureAddressMode.Wrap));
        Write((int)ModernV2SamplerSlot.Aniso16WrapBias0, Make(Filter.Anisotropic, TextureAddressMode.Wrap, 16, 0f));
        Write((int)ModernV2SamplerSlot.Aniso16ClampBias0, Make(Filter.Anisotropic, TextureAddressMode.Clamp, 16, 0f));
        Write((int)ModernV2SamplerSlot.Aniso16WrapNegBias, Make(Filter.Anisotropic, TextureAddressMode.Wrap, 16, -0.5f));
        Write((int)ModernV2SamplerSlot.Aniso16ClampNegBias, Make(Filter.Anisotropic, TextureAddressMode.Clamp, 16, -0.5f));
        Write((int)ModernV2SamplerSlot.Aniso8WrapNegBias, Make(Filter.Anisotropic, TextureAddressMode.Wrap, 8, -0.5f));
        Write((int)ModernV2SamplerSlot.Aniso8ClampNegBias, Make(Filter.Anisotropic, TextureAddressMode.Clamp, 8, -0.5f));
        Write((int)ModernV2SamplerSlot.Aniso4WrapNegBias, Make(Filter.Anisotropic, TextureAddressMode.Wrap, 4, -0.5f));
        Write((int)ModernV2SamplerSlot.Aniso4ClampNegBias, Make(Filter.Anisotropic, TextureAddressMode.Clamp, 4, -0.5f));
        Write((int)ModernV2SamplerSlot.LinearBorderWhite, Make(Filter.MinMagMipLinear, TextureAddressMode.Border, border: 1f));
        Write((int)ModernV2SamplerSlot.LinearBorderBlack, Make(Filter.MinMagMipLinear, TextureAddressMode.Border, border: 0f));
        Write((int)ModernV2SamplerSlot.PointBorderWhite, Make(Filter.MinMagMipPoint, TextureAddressMode.Border, border: 1f));
        Write((int)ModernV2SamplerSlot.PointBorderBlack, Make(Filter.MinMagMipPoint, TextureAddressMode.Border, border: 0f));
        Write((int)ModernV2SamplerSlot.Aniso8WrapBias0, Make(Filter.Anisotropic, TextureAddressMode.Wrap, 8, 0f));
        Write((int)ModernV2SamplerSlot.Aniso4WrapBias0, Make(Filter.Anisotropic, TextureAddressMode.Wrap, 4, 0f));
        Write((int)ModernV2SamplerSlot.Aniso8ClampBias0, Make(Filter.Anisotropic, TextureAddressMode.Clamp, 8, 0f));
        Write((int)ModernV2SamplerSlot.Aniso4ClampBias0, Make(Filter.Anisotropic, TextureAddressMode.Clamp, 4, 0f));
        Write((int)ModernV2SamplerSlot.Aniso2WrapBias0, Make(Filter.Anisotropic, TextureAddressMode.Wrap, 2, 0f));
        Write((int)ModernV2SamplerSlot.Aniso2ClampBias0, Make(Filter.Anisotropic, TextureAddressMode.Clamp, 2, 0f));
        Write((int)ModernV2SamplerSlot.Aniso2WrapNegBias, Make(Filter.Anisotropic, TextureAddressMode.Wrap, 2, -0.5f));
        Write((int)ModernV2SamplerSlot.Aniso2ClampNegBias, Make(Filter.Anisotropic, TextureAddressMode.Clamp, 2, -0.5f));

        // Comparison samplers (s0..s3, space1)
        var shadowLessEqual = Make(Filter.ComparisonMinMagLinearMipPoint, TextureAddressMode.Border,
            cmp: ComparisonFunction.LessEqual, border: 1f);
        var shadowGreaterEqual = Make(Filter.ComparisonMinMagLinearMipPoint, TextureAddressMode.Border,
            cmp: ComparisonFunction.GreaterEqual, border: 0f);
        for (int i = 0; i < ComparisonSamplerCount; i++)
            Write(RegularSamplerCount + i, shadowLessEqual);
        Write(RegularSamplerCount + (int)ModernV2ComparisonSamplerSlot.ShadowLessEqual, shadowLessEqual);
        Write(RegularSamplerCount + (int)ModernV2ComparisonSamplerSlot.ShadowGreaterEqual, shadowGreaterEqual);

        return heap;
    }

    internal static ModernV2SamplerSlot SelectCharacterSampler(int anisoLevel, bool wrap, bool negativeMipBias)
    {
        if (anisoLevel >= 16)
            return wrap
                ? (negativeMipBias ? ModernV2SamplerSlot.Aniso16WrapNegBias : ModernV2SamplerSlot.Aniso16WrapBias0)
                : (negativeMipBias ? ModernV2SamplerSlot.Aniso16ClampNegBias : ModernV2SamplerSlot.Aniso16ClampBias0);
        if (anisoLevel >= 8)
            return wrap
                ? (negativeMipBias ? ModernV2SamplerSlot.Aniso8WrapNegBias : ModernV2SamplerSlot.Aniso8WrapBias0)
                : (negativeMipBias ? ModernV2SamplerSlot.Aniso8ClampNegBias : ModernV2SamplerSlot.Aniso8ClampBias0);
        if (anisoLevel >= 4)
            return wrap
                ? (negativeMipBias ? ModernV2SamplerSlot.Aniso4WrapNegBias : ModernV2SamplerSlot.Aniso4WrapBias0)
                : (negativeMipBias ? ModernV2SamplerSlot.Aniso4ClampNegBias : ModernV2SamplerSlot.Aniso4ClampBias0);
        if (anisoLevel >= 2)
            return wrap
                ? (negativeMipBias ? ModernV2SamplerSlot.Aniso2WrapNegBias : ModernV2SamplerSlot.Aniso2WrapBias0)
                : (negativeMipBias ? ModernV2SamplerSlot.Aniso2ClampNegBias : ModernV2SamplerSlot.Aniso2ClampBias0);
        return wrap ? ModernV2SamplerSlot.LinearWrap : ModernV2SamplerSlot.LinearClamp;
    }

    /// <summary>
    /// Fence-safe idempotent per-frame bindless descriptor initialization.
    /// Resets the current frame slot's descriptor cursor at most ONCE per <see cref="D3D12GpuRuntime.FrameId"/>;
    /// subsequent calls within the same frame preserve prior descriptors while remaining capacity suffices,
    /// or fence-retire the full heap and allocate a fresh grown heap for subsequent draws if remaining capacity
    /// is insufficient (shader-visible D3D12 heaps cannot be used as <c>CopyDescriptorsSimple</c> sources).
    /// </summary>
    internal void BeginFrame(int requiredSrvCapacity = InitialSrvCapacity)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int slot = runtime.SlotIndex;
        var current = srvSlots[slot];
        long frameId = runtime.FrameId;
        if (current.LastFrameId == frameId && frameId > 0)
        {
            int remaining = current.SrvCapacity - current.NextSrv;
            if (remaining < requiredSrvCapacity)
            {
                int newCapacity = Math.Max(requiredSrvCapacity, current.SrvCapacity * 2);
                if (runtime.IsRecording)
                    runtime.Own(current);
                else
                    runtime.RetireAfterFence(current, runtime.SubmittedFence);
                current = CreateSrvSlotRing(newCapacity);
                current.LastFrameId = frameId;
                srvSlots[slot] = current;
            }
            return;
        }

        if (requiredSrvCapacity > current.SrvCapacity)
        {
            int newCapacity = Math.Max(requiredSrvCapacity, current.SrvCapacity * 2);
            runtime.RetireAfterFence(current, runtime.SubmittedFence);
            current = CreateSrvSlotRing(newCapacity);
            srvSlots[slot] = current;
        }
        current.Reset();
        current.LastFrameId = frameId;
    }

    /// <summary>Binds the global Modern V2 descriptor heaps, root signature, sampler tables, and unbounded bindless SRV table.</summary>
    internal void BindGraphics(ID3D12GraphicsCommandList commands, ulong frameCbvAddress)
    {
        var ring = srvSlots[runtime.SlotIndex];
        commands.SetDescriptorHeaps([ring.Heap, samplerHeap]);
        commands.SetGraphicsRootSignature(GlobalRootSignature);
        commands.SetGraphicsRootConstantBufferView(RootParamFrameCbv, frameCbvAddress);
        commands.SetGraphicsRootDescriptorTable(RootParamSamplerTable, samplerTableGpuStart);
        commands.SetGraphicsRootDescriptorTable(RootParamCmpSamplerTable, cmpSamplerTableGpuStart);
        commands.SetGraphicsRootDescriptorTable(RootParamBindlessSrvs, ring.Heap.GetGPUDescriptorHandleForHeapStart());
    }

    internal void BindCompute(ID3D12GraphicsCommandList commands, ulong frameCbvAddress)
    {
        var ring = srvSlots[runtime.SlotIndex];
        commands.SetDescriptorHeaps([ring.Heap, samplerHeap]);
        commands.SetComputeRootSignature(GlobalRootSignature);
        commands.SetComputeRootConstantBufferView(RootParamFrameCbv, frameCbvAddress);
        commands.SetComputeRootDescriptorTable(RootParamSamplerTable, samplerTableGpuStart);
        commands.SetComputeRootDescriptorTable(RootParamCmpSamplerTable, cmpSamplerTableGpuStart);
        commands.SetComputeRootDescriptorTable(RootParamBindlessSrvs, ring.Heap.GetGPUDescriptorHandleForHeapStart());
    }

    internal uint AllocateTex2DSrv(ID3D12Resource resource, Format format, int mostDetailedMip = 0, int mipLevels = -1)
    {
        var ring = srvSlots[runtime.SlotIndex];
        int index = NextSrvSlot(ring);
        var handle = ring.Heap.GetCPUDescriptorHandleForHeapStart().Offset(index, srvStride);
        int effectiveMips = mipLevels > 0 ? mipLevels : resource.Description.MipLevels - mostDetailedMip;
        device.CreateShaderResourceView(resource, new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Texture2D = new Texture2DShaderResourceView
            {
                MostDetailedMip = mostDetailedMip,
                MipLevels = Math.Max(1, effectiveMips),
                PlaneSlice = 0,
                ResourceMinLODClamp = 0f,
            },
        }, handle);
        return (uint)index;
    }

    internal uint AllocateTex2DMsSrv(ID3D12Resource resource, Format format)
    {
        var ring = srvSlots[runtime.SlotIndex];
        int index = NextSrvSlot(ring);
        var handle = ring.Heap.GetCPUDescriptorHandleForHeapStart().Offset(index, srvStride);
        device.CreateShaderResourceView(resource, new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2DMultisampled,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
        }, handle);
        return (uint)index;
    }

    internal uint AllocateTexCubeSrv(ID3D12Resource resource, Format format, int mipLevels = -1)
    {
        var ring = srvSlots[runtime.SlotIndex];
        int index = NextSrvSlot(ring);
        var handle = ring.Heap.GetCPUDescriptorHandleForHeapStart().Offset(index, srvStride);
        int effectiveMips = mipLevels > 0 ? mipLevels : resource.Description.MipLevels;
        device.CreateShaderResourceView(resource, new ShaderResourceViewDescription
        {
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.TextureCube,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            TextureCube = new TextureCubeShaderResourceView
            {
                MostDetailedMip = 0,
                MipLevels = Math.Max(1, effectiveMips),
                ResourceMinLODClamp = 0f,
            },
        }, handle);
        return (uint)index;
    }

    internal uint AllocateRawBufferSrv(ID3D12Resource resource, ulong byteLength, ulong firstByteOffset = 0UL)
    {
        var ring = srvSlots[runtime.SlotIndex];
        int index = NextSrvSlot(ring);
        var handle = ring.Heap.GetCPUDescriptorHandleForHeapStart().Offset(index, srvStride);
        ulong firstElement = firstByteOffset / 4UL;
        int numElements = Math.Max(1, checked((int)((byteLength + 3UL) / 4UL)));
        device.CreateShaderResourceView(resource, new ShaderResourceViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Buffer,
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Buffer = new BufferShaderResourceView
            {
                FirstElement = firstElement,
                NumElements = numElements,
                StructureByteStride = 0,
                Flags = BufferShaderResourceViewFlags.Raw,
            },
        }, handle);
        return (uint)index;
    }

    internal GpuDescriptorHandle AllocateUavTexture2D(ID3D12Resource resource, Format format, int mipSlice = 0)
    {
        return AllocateUav(resource, new UnorderedAccessViewDescription
        {
            Format = format,
            ViewDimension = UnorderedAccessViewDimension.Texture2D,
            Texture2D = new Texture2DUnorderedAccessView { MipSlice = mipSlice, PlaneSlice = 0 },
        });
    }

    internal GpuDescriptorHandle AllocateRawBufferUav(ID3D12Resource resource)
        => AllocateUav(resource, new UnorderedAccessViewDescription
        {
            Format = Format.R32_Typeless,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView
            {
                NumElements = checked((int)(resource.Description.Width / 4)),
                Flags = BufferUnorderedAccessViewFlags.Raw,
            },
        });

    private GpuDescriptorHandle AllocateUav(ID3D12Resource resource, UnorderedAccessViewDescription description)
    {
        var ring = srvSlots[runtime.SlotIndex];
        if (ring.NextUav + UavTableSize > ring.UavCapacity)
            throw new InvalidOperationException("Modern V2 UAV descriptor ring capacity exceeded.");
        int baseIndex = ring.UavStart + ring.NextUav;
        ring.NextUav += UavTableSize;
        var cpuHandle = ring.Heap.GetCPUDescriptorHandleForHeapStart().Offset(baseIndex, srvStride);
        device.CreateUnorderedAccessView(resource, null, description, cpuHandle);
        return ring.Heap.GetGPUDescriptorHandleForHeapStart().Offset(baseIndex, srvStride);
    }

    private int NextSrvSlot(SlotDescriptorRing ring)
    {
        if (ring.NextSrv >= ring.SrvCapacity)
            throw new InvalidOperationException($"Modern V2 bindless SRV descriptor ring capacity ({ring.SrvCapacity}) exceeded.");
        int slot = ring.NextSrv++;
        runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, ring.NextSrv);
        return slot;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        for (int i = 0; i < srvSlots.Length; i++)
        {
            srvSlots[i]?.Dispose();
            srvSlots[i] = null!;
        }
        samplerHeap.Dispose();
        GlobalRootSignature.Dispose();
    }
}
