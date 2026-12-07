#include "ModernV2/Common.hlsli"
#include "ModernV2/SurfaceContract.hlsli"

// Honkai: Star Rail V2 Lightweight Colored Outline Evaluator (ZERO full surface re-evaluation!)
float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput oIn, DrawConstantsData drawData)
{
    return MdaV2EvaluateStylizedOutlineColor(
        oIn.SemanticRole, oIn.Uv, drawData,
        1.45, 0.38, 0.030, 0.50, float3(1.06, 0.88, 0.84), 0.16);
}
