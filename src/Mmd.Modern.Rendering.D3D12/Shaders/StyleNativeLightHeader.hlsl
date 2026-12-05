struct NativeLight {
    float4 PositionKind; float4 DirectionRange; float4 ColorIntensity; float4 ConeShadow; float4 AreaRightTile;
};
cbuffer NativeLightConstants : register(b2) {
    uint4 NativeInfo; float4 NativeDiffuse;
    uint AutomaticReceiverMask; float AutomaticResponse; float2 AutomaticPadding;
};
cbuffer NativeSharedLightConstants : register(b0, space1) {
    float4 NativeAtlasLayout;
    NativeLight NativeLights[32];
    row_major float4x4 NativeShadowMatrices[768];
};
Texture2D<float> NativeShadowAtlas : register(t6);