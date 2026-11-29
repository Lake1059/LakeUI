// Seven rectangles fit in one D3D12 root-constant block (60 DWORDs).
cbuffer Batch : register(b0) {
    float4 viewport;
    float4 instanceData[14];
};

struct Vertex {
    float4 position : SV_Position;
    nointerpolation float4 color : COLOR;
};

Vertex VS(uint vertex : SV_VertexID, uint instance : SV_InstanceID) {
    float4 bounds = instanceData[instance * 2];
    float2 corner = float2(vertex & 1, vertex >> 1);
    float2 pixel = lerp(bounds.xy, bounds.zw, corner);
    Vertex output;
    output.position = float4(pixel * viewport.xy + float2(-1, 1), 0, 1);
    output.color = instanceData[instance * 2 + 1];
    return output;
}

float4 PS(Vertex input) : SV_Target {
    return float4(input.color.rgb * input.color.a, input.color.a);
}
