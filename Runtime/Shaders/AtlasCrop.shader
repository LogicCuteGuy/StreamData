// Copies one texture out of a streamed atlas page (see StreamExporter.PackPages) into its own RenderTexture.
// _Rect is the texture's place in the page in uv (x, y, width, height). Used with VRCGraphics.Blit.
Shader "Hidden/StreamData/AtlasCrop"
{
    Properties
    {
        _MainTex ("Atlas page", 2D) = "black" {}
        _Rect ("Rect (uv)", Vector) = (0, 0, 1, 1)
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
            float4 _Rect;

            float4 frag(v2f_img i) : SV_Target
            {
                return tex2D(_MainTex, _Rect.xy + i.uv * _Rect.zw);
            }
            ENDCG
        }
    }
}
