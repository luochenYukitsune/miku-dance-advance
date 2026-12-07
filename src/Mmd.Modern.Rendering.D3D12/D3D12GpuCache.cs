using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Numerics;
using Mmd.Modern.Core;
using Vortice.Direct3D12;
using Vortice.DXGI;
namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Device-local cached streams and compiled state. Mutable vertices and staging use fence slots.</summary>
internal sealed class D3D12GpuCache:IDisposable
{
    private readonly D3D12GpuRuntime runtime;
    private readonly Dictionary<string,IDisposable> objects=[];
    private readonly Dictionary<string,(string Hash,ID3D12Resource Resource,object? Identity)> dynamicBuffers=[];
    // Fixed stream names bound the active cache. Replaced entries survive only through frame-fence leases.
    private readonly Dictionary<string,D3D12RetainedResource> replaceableObjects=[];
    private readonly D3D12BufferUploadStaging bufferUploadStaging;
    private readonly D3D12VertexBufferPool sceneVertexBuffers;
    private readonly D3D12VertexBufferPool expandedPositionBuffers;
    // UAV-capable streams whose deferred ranges are overwritten by GPU skinning after the static upload.
    private readonly D3D12VertexBufferPool skinnedVertexBuffers,skinnedExpandedBuffers,staticOutlineBuffers,writableGpuBuffers;
    private D3D12GpuSkinning? gpuSkinning;
    private long largeGiRetentionFrameId=-1;
    private bool retainLargeGiUploads;
    private const int MaxAsBuffersPerBucket=4;
    private const int MaxAsBufferBuckets=16;
    private readonly object asBufferPoolGate=new();
    private readonly Dictionary<(ulong ResultBytes,bool IsTopLevel),List<(ID3D12Resource Resource,ulong Fence)>> asBufferPool=[];
    private readonly (ID3D12GraphicsCommandList? Raw,ID3D12GraphicsCommandList4? List4)[] cachedCommandLists4=
        new (ID3D12GraphicsCommandList?,ID3D12GraphicsCommandList4?)[D3D12SsaaGiMemoryBudget.MaximumInFlightFrames];
    private bool disposed;
    internal D3D12GpuCache(D3D12GpuRuntime runtime)
    {this.runtime=runtime;bufferUploadStaging=new(runtime);sceneVertexBuffers=new(runtime,bufferUploadStaging);expandedPositionBuffers=new(runtime,bufferUploadStaging);
        skinnedVertexBuffers=new(runtime,bufferUploadStaging,unorderedAccess:true);skinnedExpandedBuffers=new(runtime,bufferUploadStaging,unorderedAccess:true);
        staticOutlineBuffers=new(runtime,bufferUploadStaging);writableGpuBuffers=new(runtime,bufferUploadStaging,unorderedAccess:true);}
    internal D3D12GpuSkinning GpuSkinning => gpuSkinning ??= new(runtime,this);
    internal D3D12GpuSkinning? ExistingGpuSkinning => gpuSkinning;
    /// <summary>Per-slot UAV vertex stream holding the static view's bytes; wrote reports any copy or replacement.</summary>
    internal ID3D12Resource SkinnedVertexBuffer(string stream,SceneSnapshot staticView,out bool wrote)
    {
        if(!runtime.IsRecording)throw new InvalidOperationException("Scene vertex uploads require an open GPU frame.");
        var buffer=skinnedVertexBuffers.Get(stream,staticView);wrote=skinnedVertexBuffers.LastGetWrote;return buffer;
    }
    internal ID3D12Resource SkinnedExpandedBuffer(string stream,D3D12ExpandedPositions positions,out bool wrote)
    {
        if(!runtime.IsRecording)throw new InvalidOperationException("Expanded position uploads require an open GPU frame.");
        var buffer=skinnedExpandedBuffers.GetExpanded(stream,positions);wrote=skinnedExpandedBuffers.LastGetWrote;return buffer;
    }
    /// <summary>Frame-lifetime upload-heap bytes, usable directly as a root SRV by this recording.</summary>
    internal ID3D12Resource StaticOutlineBuffer(string stream,OriginalOutlineData staticOutline,out bool wrote)
    {
        if(!runtime.IsRecording)throw new InvalidOperationException("Static outline uploads require an open GPU frame.");
        var buffer=staticOutlineBuffers.GetOutlineStatic(stream,staticOutline);wrote=staticOutlineBuffers.LastGetWrote;return buffer;
    }
    internal ID3D12Resource WritableGpuBuffer(string stream,int count,int stride,out ResourceStates currentState,out bool replaced)
        =>writableGpuBuffers.GetWritable(stream,count,stride,out currentState,out replaced);
    internal void SetWritableGpuBufferState(string stream,ResourceStates state)=>writableGpuBuffers.SetWritableState(stream,state);
    /// <summary>Aligns the byte offset within the upload buffer. GPU addresses have the requested alignment
    /// when the underlying committed resource's base address also satisfies it.</summary>
    internal D3D12BufferUploadStaging.Allocation StageFrameBytes(ReadOnlySpan<byte> bytes, int alignment = 4)
        => bufferUploadStaging.Write(bytes, alignment);
    internal ID3D12GraphicsCommandList4 AcquireCommandList4(ID3D12GraphicsCommandList commands)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed),this);
        int slot=runtime.SlotIndex;
        if((uint)slot<(uint)cachedCommandLists4.Length)
        {
            ref var entry=ref cachedCommandLists4[slot];
            if(ReferenceEquals(entry.Raw,commands)&&entry.List4 is not null)return entry.List4;
            entry.List4?.Dispose();
            var list4=commands.QueryInterface<ID3D12GraphicsCommandList4>();
            entry=(commands,list4);
            return list4;
        }
        throw new InvalidOperationException("Command list query requires an active GPU recording slot.");
    }
    internal ID3D12Resource AcquireAccelerationBuffer(ulong resultBytes,bool isTopLevel)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed),this);
        ulong completed=runtime.CompletedFence;
        if(completed!=ulong.MaxValue)
        {
            lock(asBufferPoolGate)
            {
                if(!disposed&&asBufferPool.TryGetValue((resultBytes,isTopLevel),out var bucket))
                {
                    for(int i=bucket.Count-1;i>=0;i--)
                    {
                        if(bucket[i].Fence<=completed)
                        {
                            var resource=bucket[i].Resource;
                            bucket.RemoveAt(i);
                            if(bucket.Count==0)asBufferPool.Remove((resultBytes,isTopLevel));
                            return resource;
                        }
                    }
                }
            }
        }
        return runtime.Device.CreateCommittedResource(HeapType.Default,
            ResourceDescription.Buffer(resultBytes,ResourceFlags.AllowUnorderedAccess),
            ResourceStates.RaytracingAccelerationStructure);
    }
    internal bool TryRecycleAccelerationBuffer(ID3D12Resource resource,ulong resultBytes,bool isTopLevel,ulong fence)
    {
        if(Volatile.Read(ref disposed))return false;
        lock(asBufferPoolGate)
        {
            if(disposed)return false;
            var key=(resultBytes,isTopLevel);
            if(!asBufferPool.TryGetValue(key,out var bucket))
            {
                if(asBufferPool.Count>=MaxAsBufferBuckets)
                {
                    foreach(var existingKey in asBufferPool.Keys)
                    {
                        if(asBufferPool.Remove(existingKey,out var evicted))
                        {
                            foreach(var item in evicted)item.Resource.Dispose();
                        }
                        break;
                    }
                }
                bucket=new List<(ID3D12Resource Resource,ulong Fence)>(MaxAsBuffersPerBucket);
                asBufferPool.Add(key,bucket);
            }
            while(bucket.Count>=MaxAsBuffersPerBucket)
            {
                bucket[0].Resource.Dispose();
                bucket.RemoveAt(0);
            }
            bucket.Add((resource,fence));
            return true;
        }
    }
    internal D3D12BufferUploadStatistics BufferUploadStatistics=>bufferUploadStaging.Statistics;
    internal void BeginFrame(bool retainLargeGiUploads)
    {
        bufferUploadStaging.BeginFrame();
        largeGiRetentionFrameId=runtime.FrameId;this.retainLargeGiUploads=retainLargeGiUploads;
        if(!retainLargeGiUploads)bufferUploadStaging.ClearLargeRetainedPages();
    }
    internal D3D12SceneVertexBufferStatistics SceneVertexBufferStatistics=>sceneVertexBuffers.Statistics;
    internal D3D12SceneVertexBufferStatistics ExpandedPositionBufferStatistics=>expandedPositionBuffers.Statistics;
    private sealed record TextureIdentity(string Key,ID3D12Resource Resource);
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SceneTexture,TextureIdentity> textureIdentities=new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SceneTexture,TextureIdentity> mipmappedTextureIdentities=new();
    // The same source bytes may be numerical UNorm and authored sRGB in one frame.
    // Separate identity and content namespaces prevent either role from changing the other.
    private readonly ConditionalWeakTable<SceneTexture,TextureIdentity> srgbColorTextureIdentities=new();
    private readonly ConditionalWeakTable<SceneTexture,TextureIdentity> srgbMipmappedTextureIdentities=new();
    private readonly ConditionalWeakTable<SceneTexture,string> textureHashes=new();
    internal static string GetOrComputeTextureSha256(ConditionalWeakTable<SceneTexture,string> table,SceneTexture texture)
        =>table.GetValue(texture,static value=>Convert.ToHexString(SHA256.HashData(value.Rgba)));
    private string GetTextureSha256(SceneTexture texture)=>GetOrComputeTextureSha256(textureHashes,texture);
    internal int LiveResourceCount=>objects.Count+dynamicBuffers.Count+replaceableObjects.Count+sceneVertexBuffers.RetainedBufferCount+expandedPositionBuffers.RetainedBufferCount
        +skinnedVertexBuffers.RetainedBufferCount+skinnedExpandedBuffers.RetainedBufferCount+staticOutlineBuffers.RetainedBufferCount+writableGpuBuffers.RetainedBufferCount;
    internal ID3D12Resource ExpandedPositionBuffer(string stream,Vector4[] positions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);ArgumentNullException.ThrowIfNull(positions);
        if(!runtime.IsRecording)throw new InvalidOperationException("Expanded position uploads require an open GPU frame.");
        if(!D3D12ExpandedPositionRevision.TryGet(positions,out var revision)||!revision!.SupportsIncrementalUpdates)
        {
            expandedPositionBuffers.Remove(stream);
            return BufferByIdentity(stream,MemoryMarshal.AsBytes(positions.AsSpan()),ResourceStates.VertexAndConstantBuffer,positions);
        }
        RemoveReplaceable(stream);return expandedPositionBuffers.GetExpanded(stream,positions);
    }
    internal ID3D12Resource ExpandedPositionBuffer(string stream,D3D12ExpandedPositions positions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);ArgumentNullException.ThrowIfNull(positions);
        if(!runtime.IsRecording)throw new InvalidOperationException("Expanded position uploads require an open GPU frame.");
        if(positions.Length==0)throw new ArgumentException("An expanded buffer requires nonempty geometry.",nameof(positions));
        if(!positions.Revision.SupportsIncrementalUpdates)
        {
            expandedPositionBuffers.Remove(stream);
            return GetReplaceable(stream,positions,()=>CreateExpandedBuffer(positions));
        }
        RemoveReplaceable(stream);return expandedPositionBuffers.GetExpanded(stream,positions);
    }
    private ID3D12Resource CreateExpandedBuffer(D3D12ExpandedPositions positions)
    {
        var gpu=runtime.Device.CreateCommittedResource(HeapType.Default,ResourceDescription.Buffer(checked((ulong)positions.Length*16)),ResourceStates.CopyDest);
        try
        {
            ulong offset=0;
            for(int index=0;index<positions.ChunkCount;index++)
            {
                var bytes=MemoryMarshal.AsBytes(positions.GetChunk(index));var upload=bufferUploadStaging.Write(bytes);
                runtime.Commands.CopyBufferRegion(gpu,offset,upload.Resource,upload.Offset,(ulong)bytes.Length);offset+=(ulong)bytes.Length;
            }
            runtime.Commands.ResourceBarrierTransition(gpu,ResourceStates.CopyDest,ResourceStates.VertexAndConstantBuffer);
            runtime.BufferUploads++;return gpu;
        }
        catch{gpu.Dispose();throw;}
    }
    internal ID3D12Resource SceneVertexBuffer(string stream,SceneSnapshot scene)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stream);ArgumentNullException.ThrowIfNull(scene);
        if(!runtime.IsRecording)throw new InvalidOperationException("Scene vertex uploads require an open GPU frame.");
        if(!scene.VertexRevision.SupportsIncrementalUpdates)
        {
            // Public arbitrary deformation has no proven unchanged chunks. Preserve its
            // existing single immutable owner and global no-change reuse across slots.
            sceneVertexBuffers.Remove(stream);
            return BufferByIdentity(stream,MemoryMarshal.AsBytes(scene.Vertices),ResourceStates.VertexAndConstantBuffer,new D3D12VertexStreamIdentity(scene));
        }
        RemoveReplaceable(stream);return sceneVertexBuffers.Get(stream,scene);
    }
    internal T GetReplaceable<T>(string stream,object identity,Func<T> create) where T:class,IDisposable
    {
        if(TryGetReplaceable<T>(stream,identity,out var found))return found!;
        return Replace(stream,identity,create());
    }
    // Lend the previous immutable value only after leasing it through this recording fence.
    // The replacement factory may record GPU reads of that value before replacing its owner.
    internal T GetReplaceable<T>(string stream,object identity,Func<T?,T> create) where T:class,IDisposable
    {
        if(TryGetReplaceable<T>(stream,identity,out var found))return found!;
        T? previous=null;
        if(replaceableObjects.TryGetValue(stream,out var retained))
        {KeepForFrame(retained);previous=(T)retained.Value;}
        return Replace(stream,identity,create(previous));
    }
    private bool TryGetReplaceable<T>(string stream,object identity,out T? value) where T:class,IDisposable
    {
        if(!runtime.IsRecording)throw new InvalidOperationException("Replaceable GPU resources require an open frame.");
        if(replaceableObjects.TryGetValue(stream,out var found)&&Equals(found.Identity,identity))
        {KeepForFrame(found);value=(T)found.Value;return true;}
        value=null;return false;
    }
    private T Replace<T>(string stream,object identity,T value) where T:class,IDisposable
    {
        var retained=new D3D12RetainedResource(identity,value);
        if(replaceableObjects.Remove(stream,out var previous))previous.Dispose();
        replaceableObjects.Add(stream,retained);
        runtime.OnAbort(()=>
        {
            if(replaceableObjects.TryGetValue(stream,out var current)&&ReferenceEquals(current,retained))
            {replaceableObjects.Remove(stream);retained.Dispose();}
        });
        KeepForFrame(retained);return value;
    }
    private void KeepForFrame(D3D12RetainedResource retained)
    {
        if(retained.LastFrameId==runtime.FrameId)return;
        runtime.Own(retained.Lease());retained.LastFrameId=runtime.FrameId;
        if(retained.Value is D3D12HardwareRayGi.AccelerationStructure acceleration)
        {
            ulong pendingFence=runtime.SubmittedFence+1;
            ulong previousFence=acceleration.MaxSubmittedFence;
            if(pendingFence>previousFence)
            {
                acceleration.MaxSubmittedFence=pendingFence;
                runtime.OnAbort(()=>acceleration.MaxSubmittedFence=previousFence);
            }
        }
    }
    // Removing the cache owner never invalidates already recorded readers: every use
    // has its own fence lease. Optional identity retains compatible pool slots on resize.
    internal void RemoveReplaceable(string stream,object? keepIdentity=null)
    {
        if(!replaceableObjects.TryGetValue(stream,out var retained)
            ||keepIdentity is not null&&Equals(retained.Identity,keepIdentity))return;
        replaceableObjects.Remove(stream);retained.Dispose();
    }
    internal ID3D12Resource BufferByIdentity(string stream,ReadOnlySpan<byte> bytes,ResourceStates finalState,object identity)
    {
        if(TryGetReplaceable<ID3D12Resource>(stream,identity,out var found))return found!;
        return CreateIdentityBuffer(stream,bytes,finalState,identity);
    }
    private ID3D12Resource CreateIdentityBuffer(string stream,ReadOnlySpan<byte> bytes,ResourceStates finalState,object identity)
    {
        // Honor the renderer's policy only for its current frame. Direct cache callers
        // that do not call BeginFrame retain the established GI upload behavior.
        bool retainLargeUpload=stream=="gi:triangles"&&(largeGiRetentionFrameId!=runtime.FrameId||retainLargeGiUploads);
        return Replace(stream,identity,CreateBuffer(bytes,finalState,retainLargeUpload));
    }
    /// <summary>Defers CPU stream assembly until an immutable payload actually changes.</summary>
    internal ID3D12Resource BufferByIdentity<T>(string stream,ResourceStates finalState,object identity,Func<T[]> create) where T:unmanaged
    {
        if(TryGetReplaceable<ID3D12Resource>(stream,identity,out var found))return found!;
        var values=create();
        return CreateIdentityBuffer(stream,MemoryMarshal.AsBytes(values.AsSpan()),finalState,identity);
    }
    internal delegate ReadOnlySpan<byte> BufferDataFactory();
    // The upload consumes the borrowed bytes before returning and keeps only the GPU resource.
    internal ID3D12Resource DeferredBufferByIdentity(string stream,ResourceStates finalState,object identity,BufferDataFactory create)
    {
        if(TryGetReplaceable<ID3D12Resource>(stream,identity,out var found))return found!;
        return CreateIdentityBuffer(stream,create(),finalState,identity);
    }
    /// <summary>One immutable topology owner; old resources remain fence-leased while in flight.</summary>
    internal ID3D12Resource IndexBuffer(SceneSnapshot scene)
        =>BufferByIdentity("immutable-triangle-indices",MemoryMarshal.AsBytes(scene.Indices),ResourceStates.IndexBuffer,new D3D12IndexStreamIdentity(scene));
    /// <summary>Build input used only by the current frame. It is not retained in a content-addressed cache.</summary>
    internal ID3D12Resource FrameBuffer(ReadOnlySpan<byte> bytes,ResourceStates finalState)
        =>runtime.Own(CreateBuffer(bytes,finalState));
    /// <summary>The synchronous writer fills a frame-owned upload range before any GPU copy is recorded.</summary>
    internal ID3D12Resource FrameBuffer(int byteCount,ResourceStates finalState,D3D12BufferUploadWriter writer)
    {
        if(byteCount<=0)throw new ArgumentOutOfRangeException(nameof(byteCount));
        ArgumentNullException.ThrowIfNull(writer);
        if(!runtime.IsRecording)throw new InvalidOperationException("GPU uploads require an open frame.");
        var gpu=runtime.Device.CreateCommittedResource(HeapType.Default,ResourceDescription.Buffer((ulong)byteCount),ResourceStates.CopyDest);
        try
        {
            var upload=bufferUploadStaging.Write(byteCount,writer);
            runtime.Commands.CopyBufferRegion(gpu,0,upload.Resource,upload.Offset,(ulong)byteCount);
            runtime.Commands.ResourceBarrierTransition(gpu,ResourceStates.CopyDest,finalState);
            runtime.Own(gpu);runtime.BufferUploads++;return gpu;
        }
        catch{gpu.Dispose();throw;}
    }
    private ID3D12Resource CreateBuffer(ReadOnlySpan<byte> bytes,ResourceStates finalState,bool retainLargeUpload=false)
    {
        if(!runtime.IsRecording)throw new InvalidOperationException("GPU uploads require an open frame.");
        var gpu=runtime.Device.CreateCommittedResource(HeapType.Default,ResourceDescription.Buffer((ulong)bytes.Length),ResourceStates.CopyDest);
        try
        {
            var upload=retainLargeUpload?bufferUploadStaging.WriteLargeRetained(bytes):bufferUploadStaging.Write(bytes);
            runtime.Commands.CopyBufferRegion(gpu,0,upload.Resource,upload.Offset,(ulong)bytes.Length);runtime.Commands.ResourceBarrierTransition(gpu,ResourceStates.CopyDest,finalState);
            runtime.BufferUploads++;return gpu;
        }
        catch{gpu.Dispose();throw;}
    }
    internal T Get<T>(string key,Func<T> create) where T:class,IDisposable
    {
        if(objects.TryGetValue(key,out var value))return (T)value;
        var created=create();objects.Add(key,created);
        runtime.OnAbort(()=>{if(objects.Remove(key,out var aborted))aborted.Dispose();});
        return created;
    }
    internal bool TryGet<T>(string key,out T? value) where T:class,IDisposable
    {
        if(objects.TryGetValue(key,out var found)){value=(T)found;return true;}
        value=null;return false;
    }
    internal ID3D12Resource Buffer(ReadOnlySpan<byte> bytes,ResourceStates finalState)
    {
        var key=$"buffer:{finalState}:{Convert.ToHexString(SHA256.HashData(bytes))}";
        if(objects.TryGetValue(key,out var found))return (ID3D12Resource)found;
        var gpu=CreateBuffer(bytes,finalState);
        objects.Add(key,gpu);
        runtime.OnAbort(()=>{if(objects.Remove(key,out var aborted))aborted.Dispose();});return gpu;
    }
    internal ID3D12Resource Texture(SceneTexture texture)=>Texture(texture,generateMipmaps:false);
    internal ID3D12Resource Texture(SceneTexture texture,bool generateMipmaps)
    {
        ArgumentNullException.ThrowIfNull(texture);
        bool useMips=generateMipmaps&&(texture.Width>1||texture.Height>1);
        var identities=useMips?mipmappedTextureIdentities:textureIdentities;
        if(identities.TryGetValue(texture,out var identity))
        {
            if(objects.TryGetValue(identity.Key,out var live)&&ReferenceEquals(live,identity.Resource))return identity.Resource;
            identities.Remove(texture);
        }
        string prefix=useMips?"texture-mip":"texture";
        string key=$"{prefix}:{texture.Width}:{texture.Height}:{GetTextureSha256(texture)}";
        if(objects.TryGetValue(key,out var found)){identities.Add(texture,new(key,(ID3D12Resource)found));return (ID3D12Resource)found;}
        var gpu=UploadTexture2D(texture.Width,texture.Height,4,Format.R8G8B8A8_UNorm,texture.Rgba,useMips,canBoxDownsample:true);
        objects.Add(key,gpu);identities.Add(texture,new(key,gpu));runtime.TextureUploads++;
        runtime.OnAbort(()=>{identities.Remove(texture);if(objects.Remove(key,out var aborted))aborted.Dispose();});return gpu;
    }
    private static void CopyMipLevel(int width,int height,int bytesPerPixel,ReadOnlySpan<byte> pixels,Span<byte> mapped,PlacedSubresourceFootPrint layout)
    {
        int rowBytes=checked(width*bytesPerPixel),baseOffset=checked((int)layout.Offset),pitch=layout.Footprint.RowPitch;
        for(int y=0;y<height;y++)pixels.Slice(y*rowBytes,rowBytes).CopyTo(mapped.Slice(baseOffset+y*pitch,rowBytes));
    }
    /// <summary>Authored plugin texture color role. Hardware sRGB decode precedes bilinear filtering;
    /// alpha remains linear. Linear color reuses the unchanged numerical UNorm resource.</summary>
    internal ID3D12Resource TextureColor(SceneTexture texture,D3D12PluginTextureEncoding encoding,bool generateMipmaps=false)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if(!Enum.IsDefined(encoding))throw new ArgumentOutOfRangeException(nameof(encoding));
        if(encoding==D3D12PluginTextureEncoding.Linear)return Texture(texture,generateMipmaps);
        bool useMips=generateMipmaps&&(texture.Width>1||texture.Height>1);
        var identities=useMips?srgbMipmappedTextureIdentities:srgbColorTextureIdentities;
        if(identities.TryGetValue(texture,out var identity))
        {
            if(objects.TryGetValue(identity.Key,out var live)&&ReferenceEquals(live,identity.Resource))return identity.Resource;
            identities.Remove(texture);
        }
        string prefix=useMips?"texture-color-srgb-mip":"texture-color-srgb";
        string key=$"{prefix}:{texture.Width}:{texture.Height}:{GetTextureSha256(texture)}";
        if(objects.TryGetValue(key,out var found))
        {
            identities.Add(texture,new(key,(ID3D12Resource)found));return (ID3D12Resource)found;
        }
        var gpu=UploadTexture2D(texture.Width,texture.Height,4,Format.R8G8B8A8_UNorm_SRgb,texture.Rgba,useMips,canBoxDownsample:true);
        objects.Add(key,gpu);identities.Add(texture,new(key,gpu));runtime.TextureUploads++;
        runtime.OnAbort(()=>{identities.Remove(texture);if(objects.Remove(key,out var aborted))aborted.Dispose();});
        return gpu;
    }
    internal ID3D12Resource PluginInlineTexture(D3D12PluginInlineTexture texture,D3D12PluginTextureEncoding encoding,D3D12PluginTextureMipRule mipRule)
    {
        ArgumentNullException.ThrowIfNull(texture);
        texture.Validate();
        Format format=texture.Format switch
        {
            D3D12PluginTexturePixelFormat.Rgba8Unorm=>encoding==D3D12PluginTextureEncoding.SrgbColor?Format.R8G8B8A8_UNorm_SRgb:Format.R8G8B8A8_UNorm,
            D3D12PluginTexturePixelFormat.Rgba8UnormSrgb=>Format.R8G8B8A8_UNorm_SRgb,
            D3D12PluginTexturePixelFormat.Rgba16Float=>Format.R16G16B16A16_Float,
            D3D12PluginTexturePixelFormat.Rgba32Float=>Format.R32G32B32A32_Float,
            D3D12PluginTexturePixelFormat.R8Unorm=>Format.R8_UNorm,
            _=>throw new ArgumentOutOfRangeException(nameof(texture))
        };
        bool canDownsample=texture.Format is D3D12PluginTexturePixelFormat.Rgba8Unorm or D3D12PluginTexturePixelFormat.Rgba8UnormSrgb;
        bool useMips=mipRule==D3D12PluginTextureMipRule.GenerateMips&&canDownsample&&(texture.Width>1||texture.Height>1);
        string key=$"plugin-inline:{texture.AssetKey}:{format}:{texture.Width}:{texture.Height}:{(useMips?1:0)}:{Convert.ToHexString(SHA256.HashData(texture.Pixels.Span))}";
        if(objects.TryGetValue(key,out var found))return (ID3D12Resource)found;
        int bpp=D3D12PluginInlineTexture.BytesPerPixel(texture.Format);
        var gpu=UploadTexture2D(texture.Width,texture.Height,bpp,format,texture.Pixels.Span,useMips,canDownsample);
        objects.Add(key,gpu);runtime.TextureUploads++;
        runtime.OnAbort(()=>{if(objects.Remove(key,out var aborted))aborted.Dispose();});
        return gpu;
    }
    internal ID3D12Resource PluginCubemapTexture(IReadOnlyList<D3D12PluginInlineTexture> faces)
    {
        ArgumentNullException.ThrowIfNull(faces);
        if(faces.Count!=6)throw new ArgumentException("Cubemap requires exactly 6 faces.",nameof(faces));
        int size=faces[0].Width;
        var srcFormat=faces[0].Format;
        for(int i=0;i<6;i++)
        {
            faces[i].Validate();
            if(faces[i].Width!=size||faces[i].Height!=size||faces[i].Format!=srcFormat)
                throw new ArgumentException("All 6 cubemap faces must have identical square dimensions and format.",nameof(faces));
        }
        Format format=srcFormat switch
        {
            D3D12PluginTexturePixelFormat.Rgba8Unorm=>Format.R8G8B8A8_UNorm,
            D3D12PluginTexturePixelFormat.Rgba8UnormSrgb=>Format.R8G8B8A8_UNorm_SRgb,
            D3D12PluginTexturePixelFormat.Rgba16Float=>Format.R16G16B16A16_Float,
            D3D12PluginTexturePixelFormat.Rgba32Float=>Format.R32G32B32A32_Float,
            D3D12PluginTexturePixelFormat.R8Unorm=>Format.R8_UNorm,
            _=>throw new ArgumentOutOfRangeException(nameof(faces))
        };
        using var keyHash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for(int i=0;i<6;i++)
            keyHash.AppendData(SHA256.HashData(faces[i].Pixels.Span));
        string key=$"plugin-cubemap:{format}:{size}:{Convert.ToHexString(keyHash.GetHashAndReset())}";
        if(objects.TryGetValue(key,out var found))return (ID3D12Resource)found;
        int bpp=D3D12PluginInlineTexture.BytesPerPixel(srcFormat);
        var desc=ResourceDescription.Texture2D(format,(uint)size,(uint)size,arraySize:6,mipLevels:1);
        var gpu=runtime.Device.CreateCommittedResource(HeapType.Default,desc,ResourceStates.CopyDest);
        try
        {
            var layouts=new PlacedSubresourceFootPrint[6];var rows=new int[6];var sizes=new ulong[6];
            runtime.Device.GetCopyableFootprints(desc,0,6,0,layouts,rows,sizes,out ulong totalSize);
            var upload=runtime.Own(runtime.Device.CreateCommittedResource(HeapType.Upload,ResourceDescription.Buffer(totalSize),ResourceStates.GenericRead));
            var mapped=upload.Map<byte>(0,checked((int)totalSize));
            try
            {
                for(int face=0;face<6;face++)
                    CopyMipLevel(size,size,bpp,faces[face].Pixels.Span,mapped,layouts[face]);
            }
            finally{upload.Unmap(0);}
            for(int face=0;face<6;face++)
                runtime.Commands.CopyTextureRegion(new TextureCopyLocation(gpu,face),0,0,0,new TextureCopyLocation(upload,layouts[face]));
            runtime.Commands.ResourceBarrierTransition(gpu,ResourceStates.CopyDest,ResourceStates.PixelShaderResource|ResourceStates.NonPixelShaderResource);
            objects.Add(key,gpu);runtime.TextureUploads++;
            runtime.OnAbort(()=>{if(objects.Remove(key,out var aborted))aborted.Dispose();});
            return gpu;
        }
        catch{gpu.Dispose();throw;}
    }
    private ID3D12Resource UploadTexture2D(int width,int height,int bytesPerPixel,Format format,ReadOnlySpan<byte> pixels,bool useMips,bool canBoxDownsample)
    {
        ushort mipCount=useMips&&canBoxDownsample?checked((ushort)D3D12TextureMipmaps.MipLevelCount(width,height)):(ushort)1;
        var desc=ResourceDescription.Texture2D(format,(uint)width,(uint)height,mipLevels:mipCount);
        var gpu=runtime.Device.CreateCommittedResource(HeapType.Default,desc,ResourceStates.CopyDest);
        try
        {
            var layouts=new PlacedSubresourceFootPrint[mipCount];var rows=new int[mipCount];var sizes=new ulong[mipCount];
            runtime.Device.GetCopyableFootprints(desc,0,mipCount,0,layouts,rows,sizes,out ulong size);
            var upload=runtime.Own(runtime.Device.CreateCommittedResource(HeapType.Upload,ResourceDescription.Buffer(size),ResourceStates.GenericRead));
            var mapped=upload.Map<byte>(0,checked((int)size));
            try
            {
                CopyMipLevel(width,height,bytesPerPixel,pixels,mapped,layouts[0]);
                if(mipCount>1)
                {
                    int prevWidth=width,prevHeight=height;
                    byte[]? prevPixels=null,nextPixels=null;
                    for(int mip=1;mip<mipCount;mip++)
                    {
                        int mipWidth=Math.Max(1,prevWidth>>1),mipHeight=Math.Max(1,prevHeight>>1);
                        int byteCount=checked(mipWidth*mipHeight*4);
                        var dstBuffer=nextPixels is not null&&nextPixels.Length>=byteCount?nextPixels:new byte[byteCount];
                        var dstSpan=dstBuffer.AsSpan(0,byteCount);
                        ReadOnlySpan<byte> srcSpan=prevPixels is null?pixels:prevPixels.AsSpan(0,checked(prevWidth*prevHeight*4));
                        D3D12TextureMipmaps.DownsampleBox2x2(prevWidth,prevHeight,srcSpan,mipWidth,mipHeight,dstSpan);
                        CopyMipLevel(mipWidth,mipHeight,4,dstSpan,mapped,layouts[mip]);
                        nextPixels=prevPixels;prevPixels=dstBuffer;prevWidth=mipWidth;prevHeight=mipHeight;
                    }
                }
            }
            finally{upload.Unmap(0);}
            for(int mip=0;mip<mipCount;mip++)
                runtime.Commands.CopyTextureRegion(new TextureCopyLocation(gpu,mip),0,0,0,new TextureCopyLocation(upload,layouts[mip]));
            // Plugin surface and outline vertex hooks may sample the same immutable 2D textures as pixel shaders.
            runtime.Commands.ResourceBarrierTransition(gpu,ResourceStates.CopyDest,ResourceStates.PixelShaderResource|ResourceStates.NonPixelShaderResource);
            return gpu;
        }
        catch{gpu.Dispose();throw;}
    }
    // One mutable stream per slot. Camera-dependent edge geometry cannot grow an unbounded content cache.
    internal ID3D12Resource DynamicBuffer(string stream,ReadOnlySpan<byte> bytes,ResourceStates finalState,object? identity=null)
    {
        string key=$"{stream}:{runtime.SlotIndex}";
        if(identity is not null&&dynamicBuffers.TryGetValue(key,out var same)&&ReferenceEquals(same.Identity,identity))return same.Resource;
        string hash=Convert.ToHexString(SHA256.HashData(bytes));
        if(dynamicBuffers.TryGetValue(key,out var previous)&&previous.Hash==hash){dynamicBuffers[key]=(hash,previous.Resource,identity);return previous.Resource;}
        var gpu=CreateBuffer(bytes,finalState);
        // The same stream can be replaced more than once in one command list. Its earlier
        // draws/copies still reference the old buffer until this submission's fence retires.
        if(previous.Resource is not null)runtime.Own(previous.Resource);
        dynamicBuffers[key]=(hash,gpu,identity);
        runtime.OnAbort(()=>{if(dynamicBuffers.Remove(key,out var aborted))aborted.Resource.Dispose();});return gpu;
    }
    public void Dispose(){Volatile.Write(ref disposed,true);gpuSkinning?.Dispose();gpuSkinning=null;foreach(var value in replaceableObjects.Values)value.Dispose();replaceableObjects.Clear();foreach(var value in dynamicBuffers.Values)value.Resource.Dispose();dynamicBuffers.Clear();foreach(var value in objects.Values)value.Dispose();objects.Clear();for(int i=0;i<cachedCommandLists4.Length;i++){cachedCommandLists4[i].List4?.Dispose();cachedCommandLists4[i]=default;}lock(asBufferPoolGate){foreach(var bucket in asBufferPool.Values)foreach(var entry in bucket)entry.Resource.Dispose();asBufferPool.Clear();}sceneVertexBuffers.Dispose();expandedPositionBuffers.Dispose();skinnedVertexBuffers.Dispose();skinnedExpandedBuffers.Dispose();staticOutlineBuffers.Dispose();writableGpuBuffers.Dispose();bufferUploadStaging.Dispose();}
}

/// <summary>Snapshot topology arrays are private and immutable. Exact span origin permits constant-time reuse.</summary>
internal static class D3D12ImmutableGeometry
{
    internal static bool SameStorage<T>(ReadOnlySpan<T> first,ReadOnlySpan<T> second)
        =>first.Length==second.Length&&(first.IsEmpty||first.Overlaps(second,out int offset)&&offset==0);
}
internal readonly struct D3D12VertexStreamIdentity(SceneSnapshot scene):IEquatable<D3D12VertexStreamIdentity>
{
    private readonly SceneSnapshot scene=scene;
    public bool Equals(D3D12VertexStreamIdentity other)=>scene is null||other.scene is null?ReferenceEquals(scene,other.scene):ReferenceEquals(scene.VertexRevision,other.scene.VertexRevision);
    public override bool Equals(object? value)=>value is D3D12VertexStreamIdentity other&&Equals(other);
    public override int GetHashCode()=>scene is null?0:scene.VertexCount;
}
internal readonly struct D3D12IndexStreamIdentity(SceneSnapshot scene):IEquatable<D3D12IndexStreamIdentity>
{
    private readonly SceneSnapshot scene=scene;
    public bool Equals(D3D12IndexStreamIdentity other)=>scene is null||other.scene is null?ReferenceEquals(scene,other.scene)
        :D3D12ImmutableGeometry.SameStorage(scene.Indices,other.scene.Indices)||scene.Indices.SequenceEqual(other.scene.Indices);
    public override bool Equals(object? value)=>value is D3D12IndexStreamIdentity other&&Equals(other);
    public override int GetHashCode()=>scene is null?0:scene.Indices.Length;
}
internal readonly record struct D3D12TemporalVertexIdentity(D3D12VertexStreamIdentity Current,D3D12VertexStreamIdentity Previous)
{
    internal D3D12TemporalVertexIdentity(SceneSnapshot current,SceneSnapshot previous):this(new D3D12VertexStreamIdentity(current),new D3D12VertexStreamIdentity(previous)){}
}
