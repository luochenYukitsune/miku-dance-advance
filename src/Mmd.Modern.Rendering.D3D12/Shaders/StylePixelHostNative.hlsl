#ifdef MDA_STYLE_ALLOW_STYLIZED_WRAPPER
#define NATIVE_LIGHT_RESPONSE(v, n, l) StylizedNativeResponse(v, n, l)
#else
#define NATIVE_LIGHT_RESPONSE(v, n, l) MdaStyleLightResponse(v, n, l, 1)
#endif
static const float NativeHighlightKnee = .6;
float NativeHighlightShoulder(float t) {
    if (t <= NativeHighlightKnee) return t;
    float u = (t - NativeHighlightKnee) / (1 - NativeHighlightKnee);
    return NativeHighlightKnee + (1 - NativeHighlightKnee) * u / (1 + u);
}
float NativeSoftAddScale(float3 room, float3 addition) {
    if (!all(isfinite(room)) || !all(isfinite(addition)) || any(addition < 0)) return 1;
    float t = 0;
    if (room.x > 0) t = max(t, addition.x / room.x);
    if (room.y > 0) t = max(t, addition.y / room.y);
    if (room.z > 0) t = max(t, addition.z / room.z);
    if (t <= NativeHighlightKnee || !isfinite(t)) return 1;
    return NativeHighlightShoulder(t) / t;
}
float3 NativeAddSoft(float3 color, float3 addition) {
    float scale = NativeSoftAddScale(max(1 - color, 0), addition);
    return scale == 1 ? color + addition : color + scale * addition;
}
uint NativePointFace(float3 fromLight) {
    float3 a = abs(fromLight);
    if (a.x >= a.y && a.x >= a.z) return fromLight.x >= 0 ? 0 : 1;
    if (a.y >= a.z) return fromLight.y >= 0 ? 2 : 3;
    return fromLight.z >= 0 ? 4 : 5;
}
NativeLight NativeSample(NativeLight light, uint sample) {
    if (light.PositionKind.w == 3) {
        float2 sign = float2((sample & 1) ? 1 : -1, (sample & 2) ? 1 : -1);
        float3 up = cross(light.AreaRightTile.xyz, light.DirectionRange.xyz);
        light.PositionKind.xyz += (light.AreaRightTile.xyz * (sign.x * light.ConeShadow.x) + up * (sign.y * light.ConeShadow.y)) * .5773502691896258;
        light.ColorIntensity.w *= .25;
        if (light.ConeShadow.z >= 0) light.ConeShadow.z += sample * 6;
    }
    return light;
}
float NativeVisibility(uint index, NativeLight light, float3 position, float3 normal, float3 towardLight, float3 worldDx, float3 worldDy, uint sample) {
    if (light.ConeShadow.z < 0 || NativeInfo.w == 0) return 1;
    uint face = (light.PositionKind.w == 1 || light.PositionKind.w == 3) ? NativePointFace(position - light.PositionKind.xyz) : 0;
    uint tile = (uint)light.ConeShadow.z + face;
    float offset = light.PositionKind.w == 0 ? light.ConeShadow.w : max(light.DirectionRange.w * .00015, .0001);
    float4 clipPosition = mul(float4(position + normal * offset, 1), NativeShadowMatrices[tile]);
    if (clipPosition.w <= 0) return 1;
    float3 q = clipPosition.xyz / clipPosition.w;
    float2 uv = float2(.5 + .5 * q.x, .5 - .5 * q.y);
    if (any(uv < 0) || any(uv > 1) || q.z < 0 || q.z > 1) return 1;
    bool area = light.PositionKind.w == 3;
    int tileSize = area ? 256 : 512;
    uint atlasTile = (uint)light.AreaRightTile.w + face;
    uint columns = (uint)NativeAtlasLayout.x;
    int2 origin = int2(atlasTile % columns, atlasTile / columns) * 512;
    if (area) origin += int2(sample & 1, sample >> 1) * tileSize;
    int2 pixel = (int2)(uv * tileSize);
    float2 receiverDepthGradient = 0;
    if (NativeInfo.z > 0) {
        float4 tx = mul(float4(worldDx, 0), NativeShadowMatrices[tile]);
        float4 ty = mul(float4(worldDy, 0), NativeShadowMatrices[tile]);
        float3 dx = tx.xyz - q * tx.w, dy = ty.xyz - q * ty.w;
        float determinant = dx.x * dy.y - dx.y * dy.x;
        float scale = max(abs(dx.x * dy.y) + abs(dx.y * dy.x), 1e-20);
        if (abs(determinant) > scale * 1e-5) {
            float2 gradient = float2(dx.z * dy.y - dx.y * dy.z, dx.x * dy.z - dx.z * dy.x) / determinant;
            gradient *= float2(2, -2);
            if (all(isfinite(gradient))) receiverDepthGradient = gradient;
        }
    }
    if (area) {
        float receiverZ = .001 / max(1 - q.z * .999, 1e-6);
        float span = min(max(light.ConeShadow.x, light.ConeShadow.y) / light.DirectionRange.w, 4);
        float searchRadius = clamp(span * tileSize * .25 / max(receiverZ, 1e-4), 1, 24);
        float blockers = 0, blockerZ = 0;
        [unroll] for (int by = -1; by <= 1; by++) [unroll] for (int bx = -1; bx <= 1; bx++) {
            int2 local = clamp((int2)(uv * tileSize + float2(bx, by) * searchRadius), int2(0, 0), int2(tileSize - 1, tileSize - 1));
            float expected = q.z + dot(receiverDepthGradient, ((float2)local + .5) / tileSize - uv);
            float depth = NativeShadowAtlas.Load(int3(origin + local, 0));
            if (depth < expected - .00002) { blockers++; blockerZ += .001 / max(1 - depth * .999, 1e-6); }
        }
        if (blockers == 0) return 1;
        blockerZ /= blockers;
        float radius = clamp(span * tileSize * .25 * max(receiverZ - blockerZ, 0) / max(receiverZ * blockerZ, 1e-6), 1, 32);
        float soft = 0;
        [unroll] for (int tap = 0; tap < 16; tap++) {
            float angle = tap * 2.399963229728653;
            float2 offset2 = float2(cos(angle), sin(angle)) * sqrt((tap + .5) / 16) * radius;
            int2 local = clamp((int2)(uv * tileSize + offset2), int2(0, 0), int2(tileSize - 1, tileSize - 1));
            float expected = q.z + dot(receiverDepthGradient, ((float2)local + .5) / tileSize - uv);
            soft += (expected - .00002 <= NativeShadowAtlas.Load(int3(origin + local, 0))) ? 1.0 : 0.0;
        }
        return soft / 16;
    }
    float visibility = 0;
    [unroll] for (int y = -1; y <= 1; y++) [unroll] for (int x = -1; x <= 1; x++) {
        int2 local = clamp(pixel + int2(x, y), int2(0, 0), int2(tileSize - 1, tileSize - 1));
        int2 p = origin + local;
        float expected = q.z + dot(receiverDepthGradient, ((float2)local + .5) / tileSize - uv);
        visibility += (expected - .00002 <= NativeShadowAtlas.Load(int3(p, 0))) ? 1.0 : 0.0;
    }
    return visibility / 9;
}
float NativeVisibility(uint index, NativeLight light, float3 position, float3 normal, float3 towardLight) {
    return NativeVisibility(index, light, position, normal, towardLight, 0, 0, 0);
}