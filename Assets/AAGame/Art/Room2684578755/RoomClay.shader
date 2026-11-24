Shader "AAGame/Room/White Clay"
{
    Properties
    {
        [NoScaleOffset] _FloorContact ("Floor contact shading", 2D) = "white" {}
        _BaseColor ("Clay color", Color) = (0.94, 0.94, 0.94, 1)
        _Occlusion ("Contact shading", Range(0, 1)) = 0.85
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Tags { "LightMode"="SRPDefaultUnlit" }
            Cull Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_FloorContact);
            SAMPLER(sampler_FloorContact);
            CBUFFER_START(UnityPerMaterial)
                half4 _BaseColor;
                half _Occlusion;
            CBUFFER_END

            struct Input
            {
                float3 positionOS : POSITION;
                float3 normalOS : NORMAL;
                half4 visibility : TEXCOORD2;
            };

            struct Interpolators
            {
                float4 positionCS : SV_POSITION;
                half3 normalWS : TEXCOORD0;
                half4 visibility : TEXCOORD1;
                float2 floorUV : TEXCOORD2;
            };

            Interpolators Vert(Input input)
            {
                Interpolators output;
                output.positionCS = TransformObjectToHClip(input.positionOS);
                output.normalWS = TransformObjectToWorldNormal(input.normalOS);
                output.visibility = input.visibility;
                output.floorUV = (TransformObjectToWorld(input.positionOS).xz + float2(12.0,3.0)) / 26.0;
                return output;
            }

            half4 Frag(Interpolators input, FRONT_FACE_TYPE front : FRONT_FACE_SEMANTIC) : SV_Target
            {
                half3 normal = SafeNormalize(input.normalWS) * IS_FRONT_VFACE(front, 1.0h, -1.0h);
                half up = saturate(normal.y * 0.5h + 0.5h);
                half direct = saturate(dot(normal, half3(-0.68h, 0.58h, -0.45h)));
                // 顶点保存原始摆位下的短程遮挡与窗侧可见度。调至零即可单独检查曲面朝向。
                half2 exposure = input.visibility.xy;
                if (input.visibility.w > 0.5h)
                    exposure = SAMPLE_TEXTURE2D(_FloorContact, sampler_FloorContact, input.floorUV).rg;
                half ambient = (0.24h + 0.25h * up) * lerp(1.0h, exposure.x, _Occlusion * 0.80h);
                half key = 0.56h * direct * lerp(1.0h, exposure.y, _Occlusion * 0.82h);
                half value = lerp(ambient + key, 1.0h, input.visibility.z);
                #if defined(UNITY_COLORSPACE_GAMMA)
                    value = 1.055h * pow(max(value, 0.0031308h), 1.0h / 2.4h) - 0.055h;
                #endif
                return half4(_BaseColor.rgb * value, 1.0h);
            }
            ENDHLSL
        }
    }
}



