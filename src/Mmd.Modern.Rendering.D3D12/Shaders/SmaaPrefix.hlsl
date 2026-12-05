cbuffer SmaaConstants : register(b0) { float4 SmaaMetrics; };
#define SMAA_RT_METRICS SmaaMetrics
#define SMAA_HLSL_4
#define SMAA_PRESET_HIGH
#define SMAA_REPROJECTION 0
#define SMAA_PREDICATION 0