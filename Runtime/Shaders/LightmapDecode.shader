// Decodes a streamed lightmap PNG (RGBM, see StreamExporter.EncodeRgbm) into a RenderTexture holding the
// encoding this platform's shaders expect for unity_Lightmap (full HDR, RGBM or dLDR). Used with VRCGraphics.Blit.
Shader "Hidden/StreamData/LightmapDecode"
{
    Properties
    {
        _MainTex ("Streamed RGBM", 2D) = "black" {}
        _Range ("RGBM Range", Float) = 16
        _SourceLinear ("Source sampled without sRGB decode", Float) = 0
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float _Range;
            float _SourceLinear;

            float4 frag(v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, i.uv);
                // The PNG stores rgb gamma-encoded for precision; an sRGB texture already undoes that on sampling.
                float3 rgb = _SourceLinear > 0.5 ? GammaToLinearSpace(c.rgb) : c.rgb;
                float3 hdr = rgb * c.a * _Range;
            #if defined(UNITY_LIGHTMAP_RGBM_ENCODING)
                // Inverse of DecodeLightmapRGBM in linear space: (34.49 * a^2.2) * rgb.
                float m = max(max(hdr.r, hdr.g), max(hdr.b, 1e-6));
                float a = saturate(pow(m / 34.49, 1.0 / 2.2));
                a = ceil(a * 255.0) / 255.0;
                return float4(hdr / (34.49 * pow(a, 2.2)), a);
            #elif defined(UNITY_LIGHTMAP_DLDR_ENCODING)
                return float4(hdr / unity_ColorSpaceDouble.x, 1.0);
            #else
                return float4(hdr, 1.0);
            #endif
            }
            ENDCG
        }
    }
}
