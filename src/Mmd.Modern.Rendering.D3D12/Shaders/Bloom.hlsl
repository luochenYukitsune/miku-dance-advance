cbuffer BloomConstants : register(b0) {
    float4 TexelSize;   // 1/srcW, 1/srcH, srcW, srcH
    float4 BloomParams; // threshold, knee, intensity, scatter
};
Texture2D<float4> Source0 : register(t0);
Texture2D<float4> Source1 : register(t1);
SamplerState LinearClamp : register(s0);

struct VSOut { float4 Position : SV_Position; float2 Uv : TEXCOORD0; };
VSOut VSMain(uint id : SV_VertexID) {
    VSOut o;
    o.Uv = float2((id << 1) & 2, id & 2);
    o.Position = float4(o.Uv * float2(2, -2) + float2(-1, 1), 0, 1);
    return o;
}

float3 ExtractBright(float3 color) {
    // Decode approximate sRGB to linear-ish before thresholding so midtones stay sharp
    // and only genuinely bright accents bloom cleanly.
    float3 lin = color * color;
    float br = max(lin.r, max(lin.g, lin.b));
    float thr = BloomParams.x * BloomParams.x;
    float knee = max(thr * BloomParams.y, 1e-4);
    float soft = br - thr + knee;
    soft = clamp(soft, 0.0, 2.0 * knee);
    soft = (soft * soft) / (4.0 * knee + 1e-5);
    float contribution = max(soft, br - thr) / max(br, 1e-5);
    return lin * saturate(contribution);
}

float3 CompositeBloom(float3 original, float3 bloom) {
    float3 linOrig = original * original;
    float3 added = bloom * BloomParams.z;
    // Hue-preserving soft highlight roll-off prevents bright accents from clipping into flat white.
    float3 combined = linOrig + added * (1.0 - 0.35 * saturate(linOrig));
    return sqrt(saturate(combined));
}

float4 PSPrefilter(VSOut input) : SV_Target {
    float2 uv = input.Uv;
    float2 d = TexelSize.xy * 0.5;
    float3 c0 = Source0.SampleLevel(LinearClamp, uv + float2(-d.x, -d.y), 0).rgb;
    float3 c1 = Source0.SampleLevel(LinearClamp, uv + float2( d.x, -d.y), 0).rgb;
    float3 c2 = Source0.SampleLevel(LinearClamp, uv + float2(-d.x,  d.y), 0).rgb;
    float3 c3 = Source0.SampleLevel(LinearClamp, uv + float2( d.x,  d.y), 0).rgb;
    float3 avg = (c0 + c1 + c2 + c3) * 0.25;
    return float4(ExtractBright(avg), 1.0);
}

float4 PSDownsample(VSOut input) : SV_Target {
    float2 uv = input.Uv;
    float2 d = TexelSize.xy;
    float3 c  = Source0.SampleLevel(LinearClamp, uv, 0).rgb * 4.0;
    c += Source0.SampleLevel(LinearClamp, uv + float2(-d.x, -d.y), 0).rgb;
    c += Source0.SampleLevel(LinearClamp, uv + float2( d.x, -d.y), 0).rgb;
    c += Source0.SampleLevel(LinearClamp, uv + float2(-d.x,  d.y), 0).rgb;
    c += Source0.SampleLevel(LinearClamp, uv + float2( d.x,  d.y), 0).rgb;
    c += Source0.SampleLevel(LinearClamp, uv + float2(-d.x * 2.0, 0), 0).rgb * 0.5;
    c += Source0.SampleLevel(LinearClamp, uv + float2( d.x * 2.0, 0), 0).rgb * 0.5;
    c += Source0.SampleLevel(LinearClamp, uv + float2(0, -d.y * 2.0), 0).rgb * 0.5;
    c += Source0.SampleLevel(LinearClamp, uv + float2(0,  d.y * 2.0), 0).rgb * 0.5;
    return float4(c / 10.0, 1.0);
}

float4 PSUpsample(VSOut input) : SV_Target {
    float2 uv = input.Uv;
    float2 d = TexelSize.xy;
    float3 low =
          Source1.SampleLevel(LinearClamp, uv + float2(-d.x, -d.y), 0).rgb * 1.0
        + Source1.SampleLevel(LinearClamp, uv + float2(   0, -d.y), 0).rgb * 2.0
        + Source1.SampleLevel(LinearClamp, uv + float2( d.x, -d.y), 0).rgb * 1.0
        + Source1.SampleLevel(LinearClamp, uv + float2(-d.x,    0), 0).rgb * 2.0
        + Source1.SampleLevel(LinearClamp, uv,                      0).rgb * 4.0
        + Source1.SampleLevel(LinearClamp, uv + float2( d.x,    0), 0).rgb * 2.0
        + Source1.SampleLevel(LinearClamp, uv + float2(-d.x,  d.y), 0).rgb * 1.0
        + Source1.SampleLevel(LinearClamp, uv + float2(   0,  d.y), 0).rgb * 2.0
        + Source1.SampleLevel(LinearClamp, uv + float2( d.x,  d.y), 0).rgb * 1.0;
    low /= 16.0;
    float3 high = Source0.SampleLevel(LinearClamp, uv, 0).rgb;
    return float4(lerp(high, low, BloomParams.w), 1.0);
}

float4 PSComposite(VSOut input) : SV_Target {
    float4 orig = Source0.Load(int3(int2(input.Position.xy), 0));
    float3 bloom = max(Source1.SampleLevel(LinearClamp, input.Uv, 0).rgb, 0);
    return float4(CompositeBloom(orig.rgb, bloom), orig.a);
}