cbuffer TextureMorphConstants:register(b3) {
    float4 TextureMultiply; float4 TextureAdd;
    float4 SphereMultiply; float4 SphereAdd;
    float4 ToonMultiply; float4 ToonAdd;
};
float3 MorphDiffuse(float3 sampleColor) {
    if(Options.z==0) return sampleColor;
    precise float alpha=TextureMultiply.w+TextureAdd.w;
    precise float3 scaled=sampleColor*TextureMultiply.rgb;
    precise float3 biased=scaled+TextureAdd.rgb;
    precise float3 weighted=biased*alpha;
    return weighted+(1-alpha);
}
float3 MorphSphere(float3 sampleColor,bool additive) {
    precise float alpha=SphereMultiply.w+SphereAdd.w;
    precise float3 scaled=sampleColor*SphereMultiply.rgb;
    precise float3 biased=scaled+SphereAdd.rgb;
    precise float3 weighted=biased*alpha;
    if(additive) return weighted;
    return weighted+(1-alpha);
}