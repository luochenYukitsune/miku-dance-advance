float3 CharacterRemainingLightBudget(SurfaceOutput v) {
    ENDPOINT
    // Signed/nonfinite and other previously accepted special domains
    // keep legacy arithmetic. This protection introduces no new material
    // rejection and never turns a negative budget into a negative scale.
    if(!all(isfinite(diffuseLit)) || any(diffuseLit<0)
        || !all(isfinite(ToonShadowColor.rgb)) || any(ToonShadowColor.rgb<0) || any(ToonShadowColor.rgb>1)) return -1;
    CONTROL
    return diffuseLit*max(1-toonFactor,0);
}
float CharacterAddedLightScale(float3 budget,float3 directIncrement,float3 giIncrement) {
    precise float3 total=directIncrement+giIncrement;
    // Preserve the old arithmetic if an already accepted input overflows
    // or has signed diffuse light. In particular, never evaluate Inf*0.
    if(any(budget<0) || !all(isfinite(budget)) || any(directIncrement<0) || any(giIncrement<0)
        || !all(isfinite(total))) return 1;
    if(all(total<=budget)) return 1;
    float scale=1;
    if(total.x>0) scale=min(scale,budget.x/total.x);
    if(total.y>0) scale=min(scale,budget.y/total.y);
    if(total.z>0) scale=min(scale,budget.z/total.z);
    return scale;
}