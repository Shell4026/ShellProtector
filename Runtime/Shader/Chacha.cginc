#pragma once
static const uint CHACHA_ROUNDS = 6;
uint _Nonce0;
uint _Nonce1;
uint _Nonce2;

#ifndef _SHELL_PROTECTOR_POLY
    #define _SHELL_CHACHA_COUNTER 1u
    #define _SHELL_CHACHA_R0 16u
    #define _SHELL_CHACHA_R1 12u
    #define _SHELL_CHACHA_R2 8u
    #define _SHELL_CHACHA_R3 7u
    #define _SHELL_CHACHA_K1_0 0
    #define _SHELL_CHACHA_K1_1 1
    #define _SHELL_CHACHA_K1_2 2
    #define _SHELL_CHACHA_K1_3 3
    #define _SHELL_CHACHA_K2_0 0
    #define _SHELL_CHACHA_K2_1 1
    #define _SHELL_CHACHA_K2_2 2
    #define _SHELL_CHACHA_K2_3 3
    #define _SHELL_CHACHA_DIAG_FIRST 0
    #define _SHELL_CHACHA_DIAG_SHIFT 0
    #define _SHELL_CHACHA_S0 0
    #define _SHELL_CHACHA_S1 1
    #define _SHELL_CHACHA_S2 2
    #define _SHELL_CHACHA_S3 3
    #define _SHELL_CHACHA_S4 4
    #define _SHELL_CHACHA_S5 5
    #define _SHELL_CHACHA_S6 6
    #define _SHELL_CHACHA_S7 7
    #define _SHELL_CHACHA_S8 8
    #define _SHELL_CHACHA_S9 9
    #define _SHELL_CHACHA_S10 10
    #define _SHELL_CHACHA_S11 11
    #define _SHELL_CHACHA_S12 12
    #define _SHELL_CHACHA_S13 13
    #define _SHELL_CHACHA_S14 14
    #define _SHELL_CHACHA_S15 15
#endif

uint Rotl32(uint x, int n)
{
    return x << n | (x >> (32 - n));
}

void ChaChaQuarterRound(inout uint a, inout uint b, inout uint c, inout uint d)
{
    a += b; d = Rotl32(d ^ a, _SHELL_CHACHA_R0);
    c += d; b = Rotl32(b ^ c, _SHELL_CHACHA_R1);
    a += b; d = Rotl32(d ^ a, _SHELL_CHACHA_R2);
    c += d; b = Rotl32(b ^ c, _SHELL_CHACHA_R3);
}

void Chacha20QuarterRound(inout uint state[16], int a, int b, int c, int d)
{
	state[a] += state[b]; state[d] = Rotl32(state[d] ^ state[a], 16);
	state[c] += state[d]; state[b] = Rotl32(state[b] ^ state[c], 12);
	state[a] += state[b]; state[d] = Rotl32(state[d] ^ state[a], 8);
	state[c] += state[d]; state[b] = Rotl32(state[b] ^ state[c], 7);
}

void ChaChaKeyStream16(const uint key[4], out uint stream[16])
{
    const uint k1_0 = key[_SHELL_CHACHA_K1_0];
    const uint k1_1 = key[_SHELL_CHACHA_K1_1];
    const uint k1_2 = key[_SHELL_CHACHA_K1_2];
    const uint k1_3 = key[_SHELL_CHACHA_K1_3];
    const uint k2_0 = key[_SHELL_CHACHA_K2_0];
    const uint k2_1 = key[_SHELL_CHACHA_K2_1];
    const uint k2_2 = key[_SHELL_CHACHA_K2_2];
    const uint k2_3 = key[_SHELL_CHACHA_K2_3];

    uint x0  = _SHELL_PROTECTOR_CHACHA_C0;
    uint x1  = _SHELL_PROTECTOR_CHACHA_C1;
    uint x2  = _SHELL_PROTECTOR_CHACHA_C2;
    uint x3  = _SHELL_PROTECTOR_CHACHA_C3;

    uint x4  = k1_0;
    uint x5  = k1_1;
    uint x6  = k1_2;
    uint x7  = k1_3;

    uint x8  = k2_0;
    uint x9  = k2_1;
    uint x10 = k2_2;
    uint x11 = k2_3;

    uint x12 = _SHELL_CHACHA_COUNTER;
    uint x13 = _Nonce0;
    uint x14 = _Nonce1;
    uint x15 = _Nonce2;

    [unroll]
    for (uint round = 0u; round < CHACHA_ROUNDS; round += 2u)
    {
        #if _SHELL_CHACHA_DIAG_FIRST == 0
        ChaChaQuarterRound(x0, x4, x8,  x12);
        ChaChaQuarterRound(x1, x5, x9,  x13);
        ChaChaQuarterRound(x2, x6, x10, x14);
        ChaChaQuarterRound(x3, x7, x11, x15);
        #endif

        #if _SHELL_CHACHA_DIAG_SHIFT == 1
        ChaChaQuarterRound(x0, x7, x10, x13);
        ChaChaQuarterRound(x1, x4, x11, x14);
        ChaChaQuarterRound(x2, x5, x8,  x15);
        ChaChaQuarterRound(x3, x6, x9,  x12);
        #else
        ChaChaQuarterRound(x0, x5, x10, x15);
        ChaChaQuarterRound(x1, x6, x11, x12);
        ChaChaQuarterRound(x2, x7, x8,  x13);
        ChaChaQuarterRound(x3, x4, x9,  x14);
        #endif

        #if _SHELL_CHACHA_DIAG_FIRST == 1
        ChaChaQuarterRound(x0, x4, x8,  x12);
        ChaChaQuarterRound(x1, x5, x9,  x13);
        ChaChaQuarterRound(x2, x6, x10, x14);
        ChaChaQuarterRound(x3, x7, x11, x15);
        #endif
    }

    uint raw[16];
    raw[0]  = x0  + _SHELL_PROTECTOR_CHACHA_C0;
    raw[1]  = x1  + _SHELL_PROTECTOR_CHACHA_C1;
    raw[2]  = x2  + _SHELL_PROTECTOR_CHACHA_C2;
    raw[3]  = x3  + _SHELL_PROTECTOR_CHACHA_C3;
    raw[4]  = x4  + k1_0;
    raw[5]  = x5  + k1_1;
    raw[6]  = x6  + k1_2;
    raw[7]  = x7  + k1_3;
    raw[8]  = x8  + k2_0;
    raw[9]  = x9  + k2_1;
    raw[10] = x10 + k2_2;
    raw[11] = x11 + k2_3;
    raw[12] = x12 + _SHELL_CHACHA_COUNTER;
    raw[13] = x13 + _Nonce0;
    raw[14] = x14 + _Nonce1;
    raw[15] = x15 + _Nonce2;

    stream[0]  = raw[_SHELL_CHACHA_S0];
    stream[1]  = raw[_SHELL_CHACHA_S1];
    stream[2]  = raw[_SHELL_CHACHA_S2];
    stream[3]  = raw[_SHELL_CHACHA_S3];
    stream[4]  = raw[_SHELL_CHACHA_S4];
    stream[5]  = raw[_SHELL_CHACHA_S5];
    stream[6]  = raw[_SHELL_CHACHA_S6];
    stream[7]  = raw[_SHELL_CHACHA_S7];
    stream[8]  = raw[_SHELL_CHACHA_S8];
    stream[9]  = raw[_SHELL_CHACHA_S9];
    stream[10] = raw[_SHELL_CHACHA_S10];
    stream[11] = raw[_SHELL_CHACHA_S11];
    stream[12] = raw[_SHELL_CHACHA_S12];
    stream[13] = raw[_SHELL_CHACHA_S13];
    stream[14] = raw[_SHELL_CHACHA_S14];
    stream[15] = raw[_SHELL_CHACHA_S15];
}

uint3 ChaChaKeyStream3(const uint key[4])
{
    uint stream[16];
    ChaChaKeyStream16(key, stream);
    return uint3(stream[0], stream[1], stream[2]);
}

void Decrypt(inout uint data[2], const uint key[4])
{
	uint3 stream = ChaChaKeyStream3(key);
    data[0] ^= stream.x;
    data[1] ^= stream.y;
}

void Decrypt(inout uint data[3], const uint key[4])
{
    uint3 stream = ChaChaKeyStream3(key);

    data[0] ^= stream.x;
    data[1] ^= stream.y;
    data[2] ^= stream.z;
}

// Whole 64-byte block: one keystream word per pixel of a 4x4 RGB/RGBA block.
void Decrypt(inout uint data[16], const uint key[4])
{
    uint stream[16];
    ChaChaKeyStream16(key, stream);

    [unroll]
    for (int i = 0; i < 16; ++i)
        data[i] ^= stream[i];
}