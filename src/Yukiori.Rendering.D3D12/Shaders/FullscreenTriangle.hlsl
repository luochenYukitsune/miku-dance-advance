cbuffer PassConstants : register(b0)
{
    float4 Color;
};

struct VertexOutput
{
    float4 Position : SV_POSITION;
};

VertexOutput VSMain(uint vertexId : SV_VertexID)
{
    float2 positions[3] =
    {
        float2(-1.0f, -1.0f),
        float2( 3.0f, -1.0f),
        float2(-1.0f,  3.0f)
    };

    VertexOutput output;
    output.Position = float4(positions[vertexId], 0.0f, 1.0f);
    return output;
}

float4 PSMain(float4 position : SV_POSITION) : SV_Target
{
    return Color;
}