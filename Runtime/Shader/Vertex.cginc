#pragma once

// Undoes VertexEncryption.cs; see the contract there. UV6 = (masked word, seed). The mask is word 0 of a standard ChaCha6
// block, without the shader secrets or the polymorphic ChaCha: shaders with different secrets can draw the same vertex (a
// seam between submeshes, a material swap), and its one UV6 value has to decrypt in each.
// Included at the end of Protector.cginc.

float _ShellVertex;

// lilToon's HDRP motion vector pass runs its vertex hook a second time on the same input.
static bool _ShellVertexDone = false;

#define SHELL_VERTEX_QR(a, b, c, d) \
    a += b; d ^= a; d = (d << 16) | (d >> 16); \
    c += d; b ^= c; b = (b << 12) | (b >> 20); \
    a += b; d ^= a; d = (d << 8) | (d >> 24); \
    c += d; b ^= c; b = (b << 7) | (b >> 25);

uint ShellVertexKeyStream(uint4 key, uint seed)
{
    uint x0 = 0x61707865u, x1 = 0x3320646eu, x2 = 0x79622d32u, x3 = 0x6b206574u;
    uint x4 = key.x, x5 = key.y, x6 = key.z, x7 = key.w;
    uint x8 = key.x, x9 = key.y, x10 = key.z, x11 = key.w;
    uint x12 = 1u, x13 = seed, x14 = 0u, x15 = 0u;
    [unroll]
    for (uint i = 0u; i < 6u; i += 2u)
    {
        SHELL_VERTEX_QR(x0, x4, x8, x12)
        SHELL_VERTEX_QR(x1, x5, x9, x13)
        SHELL_VERTEX_QR(x2, x6, x10, x14)
        SHELL_VERTEX_QR(x3, x7, x11, x15)
        SHELL_VERTEX_QR(x0, x5, x10, x15)
        SHELL_VERTEX_QR(x1, x6, x11, x12)
        SHELL_VERTEX_QR(x2, x7, x8, x13)
        SHELL_VERTEX_QR(x3, x4, x9, x14)
    }
    return x0 + 0x61707865u;
}

// Unity binds UV0 when a mesh has no UV6, so only integers below 2^24 with a seed of at least 2^16 count.
bool ShellIsVertexData(float2 data)
{
    return all(data >= float2(0.0, 65536.0)) && all(data < 16777216.0) && all(frac(data) == 0.0);
}

// VertexEncryption.CosSin: sincos isn't precise enough on every GPU.
void ShellVertexCosSin(float angle, out float c, out float s)
{
    const float a2 = angle * angle;
    c = 1.0 + a2 * (-1.0 / 2.0 + a2 * (1.0 / 24.0 + a2 * (-1.0 / 720.0)));
    s = angle * (1.0 + a2 * (-1.0 / 6.0 + a2 * (1.0 / 120.0 + a2 * (-1.0 / 5040.0))));
}

// Runs before anything reads the vertex. Every step is linear in the normal and tangent, so it also holds after skinning
// and blend shapes (VertexEncryption.EncryptBlendShapes).
void ShellDecryptVertex(inout float4 position, inout float3 normal, inout float4 tangent, float2 data, float2 uv7)
{
    bool pending = !_ShellVertexDone && _ShellVertex > 0.5 && ShellIsVertexData(data);
    _ShellVertexDone = true;
    [branch]
    if (!pending)
        return;
    _ShellMeshSecret = ShellPackMeshSecret(uv7);
    // While locked the vertices keep the encrypted shape; decrypting with a wrong key would scatter them.
    [branch]
    if (!ShellKeyMatches())
        return;

    const uint4 meshKey = ShellMeshKeyWords();
    const uint4 key = uint4(
        (_SHELL_DECODE_KEY0(_Key0) & 0xFFu) | ((_SHELL_DECODE_KEY1(_Key1) & 0xFFu) << 8) | ((_SHELL_DECODE_KEY2(_Key2) & 0xFFu) << 16) | ((_SHELL_DECODE_KEY3(_Key3) & 0xFFu) << 24),
        (_SHELL_DECODE_KEY4(_Key4) & 0xFFu) | ((_SHELL_DECODE_KEY5(_Key5) & 0xFFu) << 8) | ((_SHELL_DECODE_KEY6(_Key6) & 0xFFu) << 16) | ((_SHELL_DECODE_KEY7(_Key7) & 0xFFu) << 24),
        (_SHELL_DECODE_KEY8(_Key8) & 0xFFu) | ((_SHELL_DECODE_KEY9(_Key9) & 0xFFu) << 8) | ((_SHELL_DECODE_KEY10(_Key10) & 0xFFu) << 16) | ((_SHELL_DECODE_KEY11(_Key11) & 0xFFu) << 24),
        (_SHELL_DECODE_KEY12(_Key12) & 0xFFu) | ((_SHELL_DECODE_KEY13(_Key13) & 0xFFu) << 8) | ((_SHELL_DECODE_KEY14(_Key14) & 0xFFu) << 16) | ((_SHELL_DECODE_KEY15(_Key15) & 0xFFu) << 24)
    ) ^ meshKey ^ uint4(0x56455254u, 0u, 0u, 0u);

    const uint word = (uint)data.x ^ (ShellVertexKeyStream(key, (uint)data.y) & 0xFFFFFFu);
    const float displacement = (float)((int)(word & 0x7FFu) - 1024) * asfloat(((word >> 19) + 97u) << 23);
    const float angle = (float)((int)((word >> 11) & 0xFFu) - 128) * (1.0 / 256.0);
    float c, s;
    ShellVertexCosSin(angle, c, s);
    const float3 n = c * normal - s * tangent.xyz;
    tangent.xyz = s * normal + c * tangent.xyz;
    normal = n;
    position.xyz -= displacement * n;
}
