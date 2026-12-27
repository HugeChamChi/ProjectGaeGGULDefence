Shader "UI/Shop Highlight"
{
    Properties
    {
        [PerRendererData] _MainTex ("Sprite", 2D) = "white" {}
        _Color ("Tint", Color) = (1,1,1,1)
        _LightColor ("Highlight", Color) = (1,0.83,0.42,1)
        _Intensity ("Intensity", Range(0,2)) = 1
        _BlueFocus ("Focus on blue gems", Range(0,1)) = 0
        _Period ("Cycle (seconds)", Range(1,8)) = 3.2
        [Toggle(_CASUAL_SHIMMER)] _CasualShimmer ("Stationary twinkles", Float) = 0
        _Width ("Sweep width", Range(0.01,0.4)) = 0.12
        _Slope ("Sweep tilt", Range(-1,1)) = 0.16
        _Glints ("Glint centers (XY, ZW)", Vector) = (0.27,0.61,0.89,0.84)
        _Aspect ("Width / height", Float) = 3.23
        _UVRect ("Sprite UV (min XY, size ZW)", Vector) = (0,0,1,1)
        [HideInInspector] _StencilComp ("Stencil Comparison", Float) = 8
        [HideInInspector] _Stencil ("Stencil ID", Float) = 0
        [HideInInspector] _StencilOp ("Stencil Operation", Float) = 0
        [HideInInspector] _StencilWriteMask ("Stencil Write Mask", Float) = 255
        [HideInInspector] _StencilReadMask ("Stencil Read Mask", Float) = 255
        [HideInInspector] _ColorMask ("Color Mask", Float) = 15
        [Toggle(UNITY_UI_ALPHACLIP)] _UseUIAlphaClip ("Use Alpha Clip", Float) = 0
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "CanUseSpriteAtlas"="True" "IgnoreProjector"="True" }
        Stencil
        {
            Ref [_Stencil]
            Comp [_StencilComp]
            Pass [_StencilOp]
            ReadMask [_StencilReadMask]
            WriteMask [_StencilWriteMask]
        }
        Cull Off
        ZWrite Off
        ZTest [unity_GUIZTestMode]
        Blend One OneMinusSrcAlpha
        ColorMask [_ColorMask]

        Pass
        {
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #pragma shader_feature_local _CASUAL_SHIMMER
            #pragma multi_compile_local _ UNITY_UI_CLIP_RECT
            #pragma multi_compile_local _ UNITY_UI_ALPHACLIP
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);
            half4 _TextureSampleAdd;
            float4 _ClipRect;
            float _UIMaskSoftnessX, _UIMaskSoftnessY;
            CBUFFER_START(UnityPerMaterial)
                half4 _Color, _LightColor;
                float4 _Glints, _UVRect;
                float _Period, _Width, _Slope, _Aspect, _Intensity, _BlueFocus;
            CBUFFER_END

            struct Varyings
            {
                float4 position : SV_POSITION;
                half4 color : COLOR;
                float2 uv : TEXCOORD0;
                float3 effect : TEXCOORD1;
                half2 pulse : TEXCOORD2;
                #ifdef UNITY_UI_CLIP_RECT
                    float4 mask : TEXCOORD3;
                #endif
            };

            Varyings Vert(float4 position : POSITION, half4 color : COLOR, float2 uv : TEXCOORD0)
            {
                Varyings o;
                o.position = TransformObjectToHClip(position.xyz);
                o.color = color * _Color;
                o.uv = uv;
                float2 local = (uv - _UVRect.xy) / max(_UVRect.zw, 0.00001);
                float phase = frac(_Time.y / max(_Period, 0.1));
                #if defined(_CASUAL_SHIMMER)
                    // A quick pair of pops followed by a softer shared twinkle.
                    float2 beat = 1 - smoothstep(0.0, 0.15, abs(phase - float2(0.34, 0.17)));
                    float breathe = 1 - smoothstep(0.0, 0.28, abs(phase - 0.69));
                    o.effect = float3(local, breathe);
                    o.pulse = beat + 0.65 * breathe;
                #else
                    // Move fully off the sprite before wrapping, leaving a quiet interval.
                    float margin = _Width * 1.5 + abs(_Slope) * 0.5;
                    float center = lerp(-margin, 1 + margin, saturate(phase * 1.8));
                    o.effect = float3(local, (local.x + (local.y - 0.5) * _Slope - center) / max(_Width, 0.001));
                    o.pulse = 1 - smoothstep(0.0, 0.14, abs(phase - float2(0.22, 0.68)));
                #endif
                #ifdef UNITY_UI_CLIP_RECT
                    float2 pixelSize = o.position.w / abs(mul((float2x2)UNITY_MATRIX_P, _ScreenParams.xy));
                    float4 rect = clamp(_ClipRect, -2e10, 2e10);
                    o.mask.xy = position.xy * 2 - rect.xy - rect.zw;
                    o.mask.zw = 0.25 / (0.25 * float2(_UIMaskSoftnessX, _UIMaskSoftnessY) + abs(pixelSize));
                #endif
                return o;
            }

            half Star(float2 offset, half pulse)
            {
                half2 d = abs(offset * float2(_Aspect, 1)) * 6;
                half radius = 0.35h + pulse;
                half ray = saturate(radius - max(d.x, d.y) - 9 * min(d.x, d.y));
                return pulse * (ray * ray + 0.45h * saturate(radius - 3 * dot(d,d)));
            }

            half4 Frag(Varyings i) : SV_Target
            {
                half4 c = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv) + _TextureSampleAdd;
                half sparkle = Star(i.effect.xy - _Glints.xy, i.pulse.x)
                             + Star(i.effect.xy - _Glints.zw, i.pulse.y);
                half gem = smoothstep(0.01h, 0.24h, c.b - c.r);
                #if defined(_CASUAL_SHIMMER)
                    half sheen = 0.24h * i.effect.z;
                #else
                    half band = saturate(1 - abs(i.effect.z));
                    half echo = saturate(1 - abs(i.effect.z + 1.2) * 4);
                    half sheen = 0.65h * band * band + 0.18h * echo;
                #endif
                half light = sheen * lerp(1.0h, gem, _BlueFocus) + sparkle;
                // Protect dark ink and let highlights roll off toward white.
                half ink = smoothstep(0.08h, 0.58h, max(c.r, max(c.g, c.b)));
                c.rgb += (1 - c.rgb) * saturate(_LightColor.rgb * (light * _Intensity * ink));
                c *= i.color;
                #ifdef UNITY_UI_CLIP_RECT
                    half2 mask = saturate((_ClipRect.zw - _ClipRect.xy - abs(i.mask.xy)) * i.mask.zw);
                    c.a *= mask.x * mask.y;
                #endif
                #ifdef UNITY_UI_ALPHACLIP
                    clip(c.a - 0.001h);
                #endif
                c.rgb *= c.a;
                return c;
            }
            ENDHLSL
        }
    }
}
