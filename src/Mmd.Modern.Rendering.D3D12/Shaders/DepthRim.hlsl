cbuffer DepthRimConstants : register(b0) {
    row_major float4x4 InvViewProjection;
    row_major float4x4 ViewProjection;
    float4 CameraEyeAndOrtho; // xyz = eye, w = 1 if ortho else 0
    float4 CameraForward;     // xyz = normalize(target - eye), w = 0
    float4 LightDirAndBias;   // xyz = lightDir, w = lightBias
    float4 Metrics;           // width, height, 1/width, 1/height
    float4 Params;            // strength, widthPixels, depthThreshold, 0
    float4 RimColor;          // rgb, 0
};
Texture2D<float4> ColorTexture : register(t0);
Texture2D<float> DepthTexture : register(t1);
SamplerState PointClamp : register(s0);

struct VSOut { float4 Position : SV_Position; float2 Uv : TEXCOORD0; };

VSOut VSMain(uint id : SV_VertexID) {
    VSOut o;
    o.Uv = float2((id << 1) & 2, id & 2);
    o.Position = float4(o.Uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float3 ReconstructWorldPos(float2 uv, float depth) {
    float4 clip = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0);
    float4 worldH = mul(clip, InvViewProjection);
    return worldH.xyz / max(abs(worldH.w), 1e-6) * (worldH.w < 0.0 ? -1.0 : 1.0);
}

float EvalDepthJump(float centerDist, float zSample, float zOpp, bool isOrtho, float threshold) {
    float expectedZ = centerDist;
    if (isOrtho) {
        expectedZ = max(2.0 * centerDist - zOpp, centerDist);
    } else if (centerDist > 1e-5 && zOpp > 1e-5) {
        // Screen-space reciprocal view depth (1/z) is linear across a flat perspective plane,
        // preventing false rim on steep tilted surfaces even at wide WidthPixels.
        // When the opposite sample is a close foreground occluder (predInvZ <= 0), keep
        // expectedZ = centerDist so real silhouettes between foreground and backdrop survive.
        float predInvZ = 2.0 / centerDist - 1.0 / zOpp;
        if (predInvZ > 1e-6)
            expectedZ = max(1.0 / predInvZ, centerDist);
    }
    return saturate((zSample - expectedZ - threshold * 0.5) / threshold);
}

float EvalRingRim(
    int2 coord,
    int2 size,
    float centerDist,
    float threshold,
    float radiusPixels,
    float2 lightUvDir,
    float hasScreenLight)
{
    static const float2 kDirs[4] = {
        float2(1.0, 0.0),
        float2(0.0, 1.0),
        float2(0.70710678, 0.70710678),
        float2(-0.70710678, 0.70710678)
    };

    bool isOrtho = CameraEyeAndOrtho.w > 0.5;
    float maxRim = 0.0;
    [unroll] for (int i = 0; i < 4; i++) {
        float2 d = kDirs[i];
        int2 step = int2(d * radiusPixels + sign(d) * 0.5);
        if (step.x == 0 && step.y == 0) continue;

        int2 coordP = coord + step;
        int2 coordM = coord - step;

        bool outP = any(coordP < 0) || any(coordP >= size);
        bool outM = any(coordM < 0) || any(coordM >= size);

        float rawP = outP ? 1.0 : DepthTexture.Load(int3(coordP, 0));
        float rawM = outM ? 1.0 : DepthTexture.Load(int3(coordM, 0));

        bool bgP = !outP && rawP >= 0.999999;
        bool bgM = !outM && rawM >= 0.999999;

        float2 uvP = (float2(coordP) + 0.5) * Metrics.zw;
        float2 uvM = (float2(coordM) + 0.5) * Metrics.zw;

        float zP = (outP || bgP)
            ? (centerDist + threshold * 8.0)
            : dot(ReconstructWorldPos(uvP, rawP) - CameraEyeAndOrtho.xyz, CameraForward.xyz);
        float zM = (outM || bgM)
            ? (centerDist + threshold * 8.0)
            : dot(ReconstructWorldPos(uvM, rawM) - CameraEyeAndOrtho.xyz, CameraForward.xyz);

        float discP = (outP || (!bgP && outM)) ? 0.0 : (bgP ? 1.0 : EvalDepthJump(centerDist, zP, zM, isOrtho, threshold));
        float discM = (outM || (!bgM && outP)) ? 0.0 : (bgM ? 1.0 : EvalDepthJump(centerDist, zM, zP, isOrtho, threshold));

        float alignP = lerp(0.75, smoothstep(-0.25, 0.45, dot(d, lightUvDir)), hasScreenLight);
        float alignM = lerp(0.75, smoothstep(-0.25, 0.45, dot(-d, lightUvDir)), hasScreenLight);

        float wP = lerp(1.0, alignP, LightDirAndBias.w);
        float wM = lerp(1.0, alignM, LightDirAndBias.w);

        maxRim = max(maxRim, max(discP * wP, discM * wM));
    }
    return maxRim;
}

float ComputeRimMask(int2 coord, float2 uv, float centerDepth) {
    float3 centerPos = ReconstructWorldPos(uv, centerDepth);
    float centerDist = dot(centerPos - CameraEyeAndOrtho.xyz, CameraForward.xyz);
    float distScale = CameraEyeAndOrtho.w > 0.5 ? 1.0 : max(abs(centerDist) * 0.05, 0.25);
    float threshold = max(Params.z * distScale, 1e-4);

    float stepLen = max(abs(centerDist) * 0.05, 0.1);
    float4 clipC = mul(float4(centerPos, 1.0), ViewProjection);
    float4 clipL = mul(float4(centerPos + LightDirAndBias.xyz * stepLen, 1.0), ViewProjection);
    float2 ndcC = clipC.xy / max(abs(clipC.w), 1e-6) * (clipC.w < 0.0 ? -1.0 : 1.0);
    float2 ndcL = clipL.xy / max(abs(clipL.w), 1e-6) * (clipL.w < 0.0 ? -1.0 : 1.0);
    float2 pxDelta = float2(ndcL.x - ndcC.x, -(ndcL.y - ndcC.y)) * Metrics.xy * 0.5;
    float pxLen = length(pxDelta);
    float2 lightUvDir = pxLen > 1e-4 ? (pxDelta / pxLen) : float2(0.0, 0.0);
    float hasScreenLight = saturate(pxLen * 0.5);

    int2 size = max(int2(Metrics.xy), int2(1, 1));
    float fullRadius = Params.y;
    float innerRadius = max(Params.y * 0.45, 0.5);
    float edgeOuter = EvalRingRim(coord, size, centerDist, threshold, fullRadius, lightUvDir, hasScreenLight);
    float edgeInner = EvalRingRim(coord, size, centerDist, threshold, innerRadius, lightUvDir, hasScreenLight);
    return saturate(edgeOuter * 0.45 + edgeInner * 0.55);
}

float3 ApplyRimColor(float3 baseColor, float rimMask) {
    float3 added = RimColor.rgb * (rimMask * Params.x);
    return saturate(baseColor + added * (1.0 - 0.25 * baseColor));
}

float4 PSMain(VSOut input) : SV_Target {
    int2 maxCoord = max(int2(Metrics.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);
    float4 center = ColorTexture.Load(int3(coord, 0));
    float centerDepth = DepthTexture.Load(int3(coord, 0));
    if (centerDepth >= 0.999999) return center;
    float rim = ComputeRimMask(coord, (float2(coord) + 0.5) * Metrics.zw, centerDepth);
    return float4(ApplyRimColor(center.rgb, rim), center.a);
}