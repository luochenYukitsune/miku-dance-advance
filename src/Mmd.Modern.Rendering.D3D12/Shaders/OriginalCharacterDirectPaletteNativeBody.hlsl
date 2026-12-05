float4 color=PSSurface(v);
float3 directIncrement=NativeDirect(v);
if(NativeDiffuse.a<=0) { color.rgb=NativeAddSoft(color.rgb,directIncrement); return color; }
float scale=CharacterAddedLightScale(CharacterRemainingLightBudget(v),directIncrement,0);
if(scale==1) color.rgb+=directIncrement;
else color.rgb+=scale*directIncrement;
return color;