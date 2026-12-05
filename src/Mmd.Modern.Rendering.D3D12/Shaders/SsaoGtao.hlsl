cbuffer SsaoConstants : register(b0) {
    row_major float4x4 InvViewProjection;
    float4 CameraEyeAndOrtho;
    float4 CameraOrthoTowardEye;
    float4 Metrics; // width, height, 1/width, 1/height
    float4 Params;  // strength, radius, sampleCount, projScalePixels
};
Texture2D<float4> ColorTexture : register(t0);
Texture2D<float> RawAoTexture : register(t1);
Texture2D<float> DepthTexture : register(t2);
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

float InterleavedGradientNoise(float2 pixel) {
    return frac(52.9829189 * frac(dot(pixel, float2(0.06711056, 0.00583715))));
}

float PSSsaoRaw(VSOut input) : SV_Target {
    float2 uv = input.Uv;
    float centerDepth = DepthTexture.SampleLevel(PointClamp, uv, 0);
    if (centerDepth >= 0.999999) return 1.0;

    float3 centerPos = ReconstructWorldPos(uv, centerDepth);
    float3 toCamera = CameraEyeAndOrtho.xyz - centerPos;
    float cameraDist = max(length(toCamera), 1e-4);
    float3 viewDir = CameraEyeAndOrtho.w > 0.5 ? CameraOrthoTowardEye.xyz : (toCamera / cameraDist);

    // Discontinuity-aware normal reconstruction from adjacent depth texels.
    float2 dx = float2(Metrics.z, 0.0);
    float2 dy = float2(0.0, Metrics.w);
    float dL = DepthTexture.SampleLevel(PointClamp, uv - dx, 0);
    float dR = DepthTexture.SampleLevel(PointClamp, uv + dx, 0);
    float dT = DepthTexture.SampleLevel(PointClamp, uv - dy, 0);
    float dB = DepthTexture.SampleLevel(PointClamp, uv + dy, 0);

    float3 pL = ReconstructWorldPos(uv - dx, dL);
    float3 pR = ReconstructWorldPos(uv + dx, dR);
    float3 pT = ReconstructWorldPos(uv - dy, dT);
    float3 pB = ReconstructWorldPos(uv + dy, dB);

    float3 ddxP = (abs(dR - centerDepth) < abs(centerDepth - dL)) ? (pR - centerPos) : (centerPos - pL);
    float3 ddyP = (abs(dB - centerDepth) < abs(centerDepth - dT)) ? (pB - centerPos) : (centerPos - pT);
    float3 rawNormal = cross(ddxP, ddyP);
    float normalLen2 = dot(rawNormal, rawNormal);
    if (normalLen2 < 1e-12) return 1.0;
    float3 normal = rawNormal * rsqrt(normalLen2);
    if (dot(normal, viewDir) < 0.0) normal = -normal;

    float radius = Params.y;
    float invRadius2 = 1.0 / max(radius * radius, 1e-6);
    float screenRadius = CameraEyeAndOrtho.w > 0.5
        ? radius * Params.w
        : radius * Params.w / cameraDist;
    screenRadius = clamp(screenRadius, 2.0, 48.0);

    int sampleCount = (int)(Params.z + 0.5);
    int slices = sampleCount <= 4 ? 2 : 4;
    int steps = sampleCount >= 16 ? 4 : 2;
    float noiseAngle = InterleavedGradientNoise(input.Position.xy) * 3.14159265;
    float noiseStep = InterleavedGradientNoise(input.Position.xy + float2(17.0, 31.0));

    float occlusionSum = 0.0;
    [loop] for (int s = 0; s < slices; s++) {
        float phi = noiseAngle + ((float)s / (float)slices) * 3.14159265;
        float2 dir = float2(cos(phi), sin(phi)) * Metrics.zw;

        [unroll] for (int side = -1; side <= 1; side += 2) {
            float maxHorizon = 0.0;
            [loop] for (int st = 0; st < steps; st++) {
                float fracDist = ((float)st + 0.35 + 0.65 * noiseStep) / (float)steps;
                float pixelDist = max(1.0, fracDist * screenRadius);
                float2 sampleUv = uv + dir * (pixelDist * (float)side);
                if (any(sampleUv < 0.0) || any(sampleUv > 1.0)) continue;
                float sampleDepth = DepthTexture.SampleLevel(PointClamp, sampleUv, 0);
                if (sampleDepth >= 0.999999) continue;
                float3 delta = ReconstructWorldPos(sampleUv, sampleDepth) - centerPos;
                float dist2 = dot(delta, delta);
                if (dist2 <= 1e-6 || dist2 >= radius * radius) continue;
                float elevation = dot(delta * rsqrt(dist2), normal);
                float falloff = saturate(1.0 - dist2 * invRadius2);
                float occ = saturate((elevation - 0.08) / 0.92) * falloff;
                maxHorizon = max(maxHorizon, occ);
            }
            occlusionSum += maxHorizon;
        }
    }

    float avgOcclusion = occlusionSum / (float)(slices * 2);
    return saturate(1.0 - avgOcclusion * Params.x);
}

float4 PSSsaoComposite(VSOut input) : SV_Target {
    int2 maxCoord = max(int2(Metrics.xy) - 1, int2(0, 0));
    int2 coord = clamp(int2(input.Position.xy), int2(0, 0), maxCoord);
    float4 color = ColorTexture.Load(int3(coord, 0));
    float centerDepth = DepthTexture.Load(int3(coord, 0));
    if (centerDepth >= 0.999999) return color;

    float centerAo = RawAoTexture.Load(int3(coord, 0));
    float aoSum = centerAo;
    float weightSum = 1.0;

    static const float kSpatial[3] = { 1.0, 0.72, 0.36 };
    [unroll] for (int dy = -2; dy <= 2; dy++) {
        [unroll] for (int dx = -2; dx <= 2; dx++) {
            if (dx == 0 && dy == 0) continue;
            int2 sc = clamp(coord + int2(dx, dy), int2(0, 0), maxCoord);
            float d = DepthTexture.Load(int3(sc, 0));
            if (d >= 0.999999) continue;
            float depthDiff = abs(d - centerDepth);
            float wDepth = exp(-depthDiff * 180.0);
            float wSpatial = kSpatial[abs(dx)] * kSpatial[abs(dy)];
            float w = wSpatial * wDepth;
            aoSum += RawAoTexture.Load(int3(sc, 0)) * w;
            weightSum += w;
        }
    }

    float ao = saturate(aoSum / max(weightSum, 1e-5));
    return float4(color.rgb * ao, color.a);
}