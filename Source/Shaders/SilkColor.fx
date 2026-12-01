// Silk background colouriser (compiled to Assets/Shaders/SilkColor.ps by the CI build with fxc).
// The Silk video is the black theme: a glossy white ribbon + glints + a soft flowing glow at the
// bottom, on black. Colour themes (measured from the reference) are the same light added onto a
// coloured background that brightens towards the bottom:
//   out = Top * (1 + Gain * y^1.5) + Bias * smoothstep(0.55, 0.95, y) + video   (fitted to the reference)
// With Top = Bias = 0 this is exactly the video (black theme).

sampler2D Input : register(s0);
float4 Top : register(c0);      // rgb: top colour (0..1)
float4 Shape : register(c1);    // x: vertical gain, y: unused, z: light gain, w: unused
float4 Bias : register(c2);     // rgb: extra lift towards the bottom (0..1)

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 v = tex2D(Input, uv);
    float y = saturate(uv.y);
    float3 bg = Top.rgb * (1.0 + Shape.x * pow(y, 1.5)) + Bias.rgb * smoothstep(0.55, 0.95, y);
    float3 c = bg + v.rgb * Shape.z;
    return float4(saturate(c), 1.0);
}
