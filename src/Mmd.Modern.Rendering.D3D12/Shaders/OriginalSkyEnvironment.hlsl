cbuffer MdaSkyConstants : register(b0, space4) {
    float4 MdaSkyTintIntensity; // rgb=ambientTint, w=intensity
    float4 MdaSkyFlags;         // x=rotationRadians, y=isEnvironmentMaterial, z=canSampleDiffuse, w=reserved
};
TextureCube<float4> MdaSkyIrradianceCube : register(t0, space4);
TextureCube<float4> MdaSkyRadianceCube : register(t1, space4);
SamplerState MdaSkySampler : register(s0, space4);
float3 MdaSampleSkyDiffuse(float3 worldNormal) {
    if (MdaSkyFlags.z <= 0.5) return float3(0, 0, 0);
    float s = sin(MdaSkyFlags.x), c = cos(MdaSkyFlags.x);
    float3 n = normalize(worldNormal);
    float3 d = float3(n.x * c - n.z * s, n.y, n.x * s + n.z * c);
    return max(MdaSkyIrradianceCube.SampleLevel(MdaSkySampler, d, 0).rgb, 0) * MdaSkyTintIntensity.rgb * MdaSkyTintIntensity.w;
}
float3 MdaApplySceneSkyDiffuse(float3 baseColor, float3 worldNormal) {
    if (MdaSkyFlags.z <= 0.5) return float3(0, 0, 0);
    return baseColor * MdaSampleSkyDiffuse(worldNormal);
}