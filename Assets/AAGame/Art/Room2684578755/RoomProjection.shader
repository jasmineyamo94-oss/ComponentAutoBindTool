Shader "AAGame/Room/Illustration Projection"
{
    Properties
    {
        [NoScaleOffset] _Artwork ("Room artwork", 2D) = "white" {}
        [NoScaleOffset] _Visibility ("Reference depth", 2D) = "black" {}
        _Projection ("Artwork strength", Range(0, 1)) = 1
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Name "Room illustration"
            Tags { "LightMode"="SRPDefaultUnlit" }
            Cull Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_Artwork);
            SAMPLER(sampler_Artwork);
            TEXTURE2D(_Visibility);
            SAMPLER(sampler_Visibility);
            CBUFFER_START(UnityPerMaterial)
                float _Projection;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float3 reference : TEXCOORD0;
                half4 tint : COLOR;
                float4 fillRegion : TEXCOORD1;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 reference : TEXCOORD0;
                half3 surface : TEXCOORD1;
                float4 fillRegion : TEXCOORD2;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS.xyz);
                output.reference = input.reference;
                output.fillRegion = input.fillRegion;
                half3 normal = TransformObjectToWorldNormal(input.normalOS);
                half light = 0.48h + 0.52h * abs(dot(normal, half3(-0.41h, 0.85h, -0.33h)));
                output.surface = input.tint.rgb * light;
                return output;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float3 reference = input.reference;
                float2 uv = reference.xy / max(reference.z, 0.001);
                // 原视角下被挡住的表面使用网格底色，以免移动家具时露出重影。
                float2 packedDepth = SAMPLE_TEXTURE2D(_Visibility, sampler_Visibility, uv).rg;
                float inverseDepth = dot(packedDepth, float2(65280.0, 255.0)) / 65535.0;
                float inside = all(uv >= 0.0) && all(uv <= 1.0) && reference.z > 0;
                float visible = step(inverseDepth - 0.0008, rcp(reference.z));
                half3 artwork = SAMPLE_TEXTURE2D(_Artwork, sampler_Artwork, uv).rgb;
                // 对窗外、地板与布艺的遮挡区，取同一张原画中的同类材质补色。
                float2 tile = max(input.fillRegion.zw, 0.001);
                float2 folded = 1.0 - abs(frac((uv - input.fillRegion.xy) / (2.0 * tile)) * 2.0 - 1.0);
                half3 fill = SAMPLE_TEXTURE2D(_Artwork, sampler_Artwork, input.fillRegion.xy + folded * tile).rgb;
                half3 concealed = lerp(input.surface, fill, step(0.001, input.fillRegion.z));
                half3 painted = lerp(concealed, artwork, inside * visible);
                return half4(lerp(input.surface, painted, _Projection), 1.0h);
            }
            ENDHLSL
        }
    }
}

