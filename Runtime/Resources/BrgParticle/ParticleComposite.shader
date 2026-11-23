Shader "Hidden/BrgParticle/Composite"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" }
        Cull Off
        ZTest Always
        ZWrite Off
        Blend SrcAlpha OneMinusSrcAlpha

        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareOpaqueTexture.hlsl"
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"
        TEXTURE2D_X(_BrgParticleAccum);
        TEXTURE2D_X(_BrgParticleReveal);
        TEXTURE2D_X(_BrgParticleDistort);
        float4 _BrgParticleScreen;
        struct Attributes { uint vertexID : SV_VertexID; UNITY_VERTEX_INPUT_INSTANCE_ID };
        struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; UNITY_VERTEX_OUTPUT_STEREO };
        Varyings Vert(Attributes input)
        {
            UNITY_SETUP_INSTANCE_ID(input);
            Varyings result;
            UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(result);
            result.positionCS = GetFullScreenTriangleVertexPosition(input.vertexID);
            result.uv = GetFullScreenTriangleTexCoord(input.vertexID);
            return result;
        }

        void ReadOit(float2 uv, out half4 sum, out half reveal)
        {
            sum = SAMPLE_TEXTURE2D_X(_BrgParticleAccum, sampler_LinearClamp, uv);
            reveal = SAMPLE_TEXTURE2D_X(_BrgParticleReveal, sampler_LinearClamp, uv).r;
            if (_BrgParticleScreen.z < 0.5) return;

            float depth = SampleSceneDepth(uv);
            float eye = unity_OrthoParams.w > 0.5 ? LinearDepthToEyeDepth(depth) : LinearEyeDepth(depth, _ZBufferParams);
            half weights = 1.0h;
            UNITY_UNROLL
            for (int i = 0; i < 4; i++)
            {
                float2 offset = float2((i & 1) ? 0.45 : -0.45, (i & 2) ? 0.45 : -0.45) * _BrgParticleScreen.xy;
                float2 at = saturate(uv + offset);
                float deviceDepth = SampleSceneDepth(at);
                float neighbour = unity_OrthoParams.w > 0.5 ? LinearDepthToEyeDepth(deviceDepth)
                    : LinearEyeDepth(deviceDepth, _ZBufferParams);
                half weight = (half)exp(-abs(eye - neighbour) * 2.0);
                sum += SAMPLE_TEXTURE2D_X(_BrgParticleAccum, sampler_LinearClamp, at) * weight;
                reveal += SAMPLE_TEXTURE2D_X(_BrgParticleReveal, sampler_LinearClamp, at).r * weight;
                weights += weight;
            }
            half invW = rcp(weights);
            sum *= invW;
            reveal *= invW;
        }
        ENDHLSL

        Pass
        {
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Oit
            half4 Oit(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                half4 sum;
                half reveal;
                ReadOit(input.uv, sum, reveal);
                return half4(sum.rgb / max(sum.a, 1e-4h), saturate(1.0h - reveal));
            }
            ENDHLSL
        }

        Pass
        {
            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Distortion
            half4 Distortion(Varyings input) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(input);
                half4 offset = SAMPLE_TEXTURE2D_X(_BrgParticleDistort, sampler_LinearClamp, input.uv);
                half alpha = saturate(offset.a);
                float2 displaced = saturate(input.uv + 0.02 * (float2)offset.rg / max((float)offset.a, 0.0001));
                return half4(SampleSceneColor(displaced), alpha);
            }
            ENDHLSL
        }
    }
}
