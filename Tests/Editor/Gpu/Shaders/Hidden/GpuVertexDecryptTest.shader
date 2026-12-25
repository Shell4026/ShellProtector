Shader "Hidden/GpuVertexDecryptTest"
{
    Properties
    {
        _Key0 ("key0", Float) = 0
        _Key1 ("key1", Float) = 0
        _Key2 ("key2", Float) = 0
        _Key3 ("key3", Float) = 0
        _Key4 ("key4", Float) = 0
        _Key5 ("key5", Float) = 0
        _Key6 ("key6", Float) = 0
        _Key7 ("key7", Float) = 0
        _Key8 ("key8", Float) = 0
        _Key9 ("key9", Float) = 0
        _Key10 ("key10", Float) = 0
        _Key11 ("key11", Float) = 0
        _Key12 ("key12", Float) = 0
        _Key13 ("key13", Float) = 0
        _Key14 ("key14", Float) = 0
        _Key15 ("key15", Float) = 0
        _HashMagic ("HashMagic", Integer) = 0
        _PasswordHash ("PasswordHash", Integer) = 0
        _ShellMeshBind ("MeshBind", Float) = 0
        _ShellNoise ("Noise", Integer) = 0
        _ShellVertex ("Vertex", Float) = 0
        _Output ("Output", Integer) = 0
        _TargetWidth ("Target width", Integer) = 1
        _TargetHeight ("Target height", Integer) = 1
    }

    SubShader
    {
        Cull Off ZWrite Off ZTest Always

        // Draws each vertex as a point at the pixel of its index (UV0.x) and writes the decrypted position, normal or
        // tangent, with the index in w.
        Pass
        {
            Name "DecryptVertex"
            CGPROGRAM
            #pragma target 5.0
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            int _PasswordHash;
            int _Output;
            int _TargetWidth;
            int _TargetHeight;

            #include "../../../../../Runtime/Shader/Protector.cginc"

            struct appdata
            {
                float4 vertex : POSITION;
                float3 normal : NORMAL;
                float4 tangent : TANGENT;
                float2 uv0 : TEXCOORD0;
                float2 uv6 : TEXCOORD6;
                float2 uv7 : TEXCOORD7;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float4 value : TEXCOORD0;
                // Points have no size on Vulkan and Metal unless the shader writes one.
                float size : PSIZE;
            };

            v2f vert(appdata v)
            {
                ShellDecryptVertex(v.vertex, v.normal, v.tangent, v.uv6, v.uv7);
                uint index = (uint)round(v.uv0.x);
                uint width = (uint)_TargetWidth;
                float2 pixel = float2(index % width, index / width) + 0.5;
                v2f o;
                o.pos = float4(pixel / float2(_TargetWidth, _TargetHeight) * 2.0 - 1.0, 0.5, 1.0);
                float3 value = _Output == 0 ? v.vertex.xyz : _Output == 1 ? v.normal : v.tangent.xyz;
                o.value = float4(value, index);
                o.size = 1.0;
                return o;
            }

            float4 frag(v2f i) : SV_Target
            {
                return i.value;
            }
            ENDCG
        }
    }
}
