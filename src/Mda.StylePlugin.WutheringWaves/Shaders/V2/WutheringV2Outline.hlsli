#include "ModernV2/Common.hlsli"
#include "ModernV2/SurfaceContract.hlsli"

// Wuthering Waves V2 Lightweight Colored Outline Evaluator (ZERO full surface re-evaluation!)
float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput oIn, DrawConstantsData drawData)
{
    return MdaV2EvaluateStylizedOutlineColor(
        oIn.SemanticRole, oIn.Uv, drawData,
        1.22, 0.42, 0.025, 0.52, float3(1.04, 0.90, 0.86), 0.18);
}
