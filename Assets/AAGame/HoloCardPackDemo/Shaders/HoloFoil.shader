Shader "HoloCardPackDemo/HoloFoil"
{
    Properties
    {
        [NoScaleOffset] _MainTex ("印刷图案", 2D) = "white" {}
        _CardMode ("卡牌模式", Float) = 0
        _CardIndex ("图集卡片索引", Float) = 0
        _Focus ("指针位置及抬起程度", Vector) = (0.5, 0.5, 0, 0)
        _SolidColor ("纯顶点色", Float) = 0
        _BackdropMode ("纸面背景", Float) = 0
        _ShadowEllipse ("投影中心及半径", Vector) = (0.5, 0.2, 0, 0)
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        Pass
        {
            Name "HoloFoil"
            Tags { "LightMode"="SRPDefaultUnlit" }
            Cull Off
            ZWrite On
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma target 3.0
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.core/ShaderLibrary/Color.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            CBUFFER_START(UnityPerMaterial)
                float4 _MainTex_TexelSize;
                float4 _Focus;
                float4 _ShadowEllipse;
                float _CardMode;
                float _CardIndex;
                float _SolidColor;
                float _BackdropMode;
            CBUFFER_END

            struct Attributes
            {
                float3 positionOS : POSITION;
                float2 uv : TEXCOORD0;
                float2 surfaceType : TEXCOORD1;
                half4 color : COLOR;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv : TEXCOORD0;
                float surfaceType : TEXCOORD1;
                half2 viewOffset : TEXCOORD2;
                half4 color : COLOR;
            };

            Varyings Vert(Attributes input)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(input.positionOS);
                output.uv = input.uv;
                output.surfaceType = input.surfaceType.x;
                // 用卡中心的视线控制整体箔纹的移动，光斑位置再由局部触点控制。
                output.viewOffset = normalize(TransformWorldToObject(GetCameraPositionWS()) + float3(0, 0, -0.0001)).xy;
                output.color = input.color;
                return output;
            }

            half3 ToDisplayColor(half3 color)
            {
                #if defined(UNITY_COLORSPACE_GAMMA)
                    return color;
                #else
                    return LinearToSRGB(color);
                #endif
            }

            half4 OutputColor(half3 color, half alpha)
            {
                #if !defined(UNITY_COLORSPACE_GAMMA)
                    color = SRGBToLinear(saturate(color));
                #endif
                return half4(color, alpha);
            }

            float HashCell(float2 cell)
            {
                float3 p = frac(float3(cell.xyx) * float3(0.1031, 0.11369, 0.13787));
                p += dot(p, p.yzx + 19.19);
                return frac((p.x + p.y) * p.z);
            }

            half3 Spectrum(float phase)
            {
                return 0.63h + 0.37h * cos(6.2831853 * (phase + float3(0.0, 0.67, 0.33)));
            }

            float Sparkle(float2 uv, float angle)
            {
                float2 grid = uv * float2(48, 67);
                float2 cell = floor(grid);
                float seed = HashCell(cell);
                float2 offset = 0.2 + 0.6 * float2(seed, HashCell(cell + 71.3));
                float diameter = length(frac(grid) - offset);
                float pixel = max(fwidth(grid.x), fwidth(grid.y));
                float spot = 1.0 - smoothstep(0.06, 0.10 + min(pixel, 0.55), diameter);
                float glint = saturate(1.0 - abs(frac(seed * 13.3 + angle) - 0.5) * 9.0);
                return spot * glint * smoothstep(0.55, 0.9, seed) / (1 + pixel * pixel);
            }

            half3 BackPrint(float2 uv, float2 view)
            {
                float2 p = (uv - 0.5) * float2(1, 1.4);
                float border = min(min(uv.x, 1 - uv.x), min(uv.y, 1 - uv.y) * 1.4);
                float outline = 1 - smoothstep(0.001, 0.006, abs(border - 0.043));
                float orbit = length(float2(p.x + p.y * 0.28, p.y * 0.68));
                float rings = 1 - smoothstep(0.002, 0.008, abs(frac(orbit * 7) - 0.5) / 7);
                float star = sqrt(abs(p.x)) + sqrt(abs(p.y * 0.76));
                float emblem = 1 - smoothstep(0.42, 0.44, star);
                float ink = saturate(outline + rings * 0.42 + emblem);
                half3 emboss = lerp(half3(0.72, 0.78, 0.95), Spectrum(orbit * 0.8 + view.x * 0.42), 0.62);
                return lerp(half3(0.10, 0.14, 0.29) + uv.y * 0.10, emboss, ink);
            }

            half3 CardFront(float2 uv, half2 viewOffset)
            {
                // 图集各格保留半纹素内缩，避免边缘采到相邻卡面。
                float2 cellInset = 0.5 * _MainTex_TexelSize.xy * float2(5, 1);
                float2 atlasUV = lerp(cellInset, 1 - cellInset, saturate(uv));
                atlasUV.x = (atlasUV.x + _CardIndex) / 5;
                half3 ink = ToDisplayColor(SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, atlasUV).rgb);

                float2 touchOffset = (_Focus.xy - 0.5) * _Focus.z;
                float2 tilt = viewOffset * 0.55 + touchOffset;
                float sweep = dot(uv, float2(1.13, 0.57)) + dot(tilt, float2(0.74, -0.43));
                half3 rainbow = Spectrum(sweep * 1.72 + _CardIndex * 0.12);
                float broadBand = 0.5 + 0.5 * cos(6.2831853 * sweep);
                float fineBand = cos(6.2831853 * (sweep * 36 + uv.y * 2.5));
                fineBand *= saturate(1 - fwidth(sweep) * 75);
                float sparkle = Sparkle(uv, dot(tilt, float2(1.57, 1.91)) + _CardIndex * 0.39);

                float sideMargin = min(uv.x, 1 - uv.x);
                float frame = min(sideMargin, min(uv.y, 1 - uv.y) * 1.4);
                float art = smoothstep(0.26, 0.32, uv.y) * smoothstep(0.035, 0.06, frame);
                float edge = 1 - smoothstep(0.013, 0.027, frame);
                float rare = step(2.5, _CardIndex);
                float ultra = step(3.5, _CardIndex);
                float foil = art * (0.17 + rare * 0.13 + ultra * 0.13) + edge * (0.21 + ultra * 0.22);
                foil *= (0.38 + 0.62 * broadBand) * (1 + _Focus.z * 0.42);
                half3 printedFoil = ink * (0.72h + 0.34h * rainbow) + rainbow * (0.41h + 0.04h * fineBand);
                half3 color = lerp(ink, printedFoil, saturate(foil));

                float2 hotspot = (uv - 0.5 - tilt * 0.81) * float2(1.0, 1.4);
                float glare = exp2(-dot(hotspot, hotspot) * 16.0) * (0.03 + 0.11 * _Focus.z);
                float window = 1 - smoothstep(0.012, 0.077, abs(sweep - 0.78));
                float coat = saturate(glare + window * 0.08 + art * sparkle * (0.51 + ultra * 0.32));
                return lerp(color, 1, coat * (0.32 + 0.68 * max(art, edge)));
            }

            half4 Frag(Varyings input) : SV_Target
            {
                float2 uv = input.uv;
                if (_BackdropMode > 0.5)
                {
                    float2 delta = (uv - float2(0.5, 0.61)) * float2(1.1, 1);
                    float radius = smoothstep(0.08, 0.81, length(delta));
                    half3 paper = lerp(half3(0.973, 0.965, 0.937), half3(0.875, 0.859, 0.816), radius);
                    float2 offset = (uv - _ShadowEllipse.xy) / max(_ShadowEllipse.zw, float2(0.0001, 0.0001));
                    float shadow = _ShadowEllipse.z > 0 ? exp2(-3 * dot(offset, offset)) : 0;
                    return OutputColor(paper * (1 - shadow * 0.19), 1);
                }
                if (_SolidColor > 0.5)
                {
                    clip(input.color.a - 0.01);
                    return OutputColor(input.color.rgb, input.color.a);
                }
                if (_CardMode < 0.5)
                {
                    half4 texel = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, uv);
                    half alpha = texel.a * input.color.a;
                    clip(alpha - 0.01);
                    return OutputColor(ToDisplayColor(texel.rgb) * input.color.rgb, alpha);
                }
                if (input.surfaceType > 1.5)
                {
                    half edge = 0.50 + 0.36 * uv.y;
                    return OutputColor(edge * lerp(half3(0.97, 0.94, 0.85), Spectrum(uv.y + input.viewOffset.x), 0.23), 1);
                }
                if (input.surfaceType > 0.5)
                {
                    return OutputColor(BackPrint(uv, input.viewOffset), 1);
                }
                return OutputColor(CardFront(uv, input.viewOffset), 1);
            }
            ENDHLSL
        }
    }
}
