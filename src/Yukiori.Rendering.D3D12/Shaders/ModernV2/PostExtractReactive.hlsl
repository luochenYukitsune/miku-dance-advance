#include "Common.hlsli"

// Extracts explicit Reactive Mask (SemanticMask.b -> R8_UNorm) and typed DeviceDepth (R32_Float)
// for zero-re-rasterization Linear HDR TAA / FSR2 / XeSS / DLSS consumption.

cbuffer PostCB : register(b2, space0)
{
    PostConstantsData g_Post;
};

// g_Post.TexIndices0: x=semanticMaskTexIdx, y=sceneDepthTexIdx

struct TemporalExtractOut
{
    float Reactive : SV_Target0;
    float Depth    : SV_Target1;
};

TemporalExtractOut PSExtractReactive(FullscreenVSOut input)
{
    int2 maxCoord = max(int2(g_Post.Metrics.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);
    float4 sem = g_Post.TexIndices0.x != MDA_INVALID_RESOURCE
        ? LoadBindless2D(g_Post.TexIndices0.x, coord)
        : float4(0.0, 0.0, 0.0, 0.0);
    float depth = LoadBindlessDepth(g_Post.TexIndices0.y, coord);

    TemporalExtractOut o;
    o.Reactive = saturate(sem.b);
    o.Depth = saturate(1.0 - depth);
    return o;
}
