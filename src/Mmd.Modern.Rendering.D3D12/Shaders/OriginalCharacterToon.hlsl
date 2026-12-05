// Only the palette blend is remapped. Raw texture alpha, highlight, geometry and
// the original dark/light colour endpoints keep their established contracts.
float CharacterMainToon(float combinedLight) {
    if(IncomingLight.w<=0) return combinedLight;
    float lower=ShadowOptions.w-IncomingLight.w*.5;
    float t=saturate((combinedLight-lower)/IncomingLight.w);
    return t*t*(3-2*t);
}