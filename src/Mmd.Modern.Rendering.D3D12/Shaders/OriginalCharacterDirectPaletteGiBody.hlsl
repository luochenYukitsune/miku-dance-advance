if(NativeDiffuse.a<=0) {
    float4 color=PSSurfaceGi(v,primitive); color.rgb=NativeAddSoft(color.rgb,NativeDirect(v)); return color;
}
if(GiAmbientShare.w<1) {
    float4 color=PSSurfaceGi(v,primitive);
    float3 directIncrement=NativeDirect(v);
    float scale=CharacterAddedLightScale(CharacterRemainingLightBudget(v),directIncrement,0);
    if(scale==1) color.rgb+=directIncrement;
    else color.rgb+=scale*directIncrement;
    return color;
}
float3 giIncrement; bool hasGiIncrement;
float4 color=CharacterGiSurfaceBase(v,primitive,giIncrement,hasGiIncrement);
float3 directIncrement=NativeDirect(v);
float scale=CharacterAddedLightScale(CharacterRemainingLightBudget(v),directIncrement,giIncrement);
if(scale==1) {
    if(hasGiIncrement) color.rgb+=giIncrement;
    color.rgb+=directIncrement;
} else color.rgb+=scale*(directIncrement+giIncrement);
return color;