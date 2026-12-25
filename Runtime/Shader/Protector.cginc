#pragma once

#pragma shader_feature_local _SHELL_PROTECTOR_XXTEA
#pragma shader_feature_local _SHELL_PROTECTOR_CHACHA
#pragma shader_feature_local _SHELL_PROTECTOR_FORMAT0
#pragma shader_feature_local _SHELL_PROTECTOR_FORMAT1
#pragma shader_feature_local _SHELL_PROTECTOR_RIMLIGHT
#pragma shader_feature_local _SHELL_PROTECTOR_POINT

// Unity also compiles a no-keyword variant while importing shaders.
#if !defined(_SHELL_PROTECTOR_XXTEA) && !defined(_SHELL_PROTECTOR_CHACHA)
    #define _SHELL_PROTECTOR_CHACHA
#endif

// Format keywords
#if !defined(_SHELL_PROTECTOR_FORMAT0) && !defined(_SHELL_PROTECTOR_FORMAT1)
    #define _SHELL_PROTECTOR_DXT
#elif !defined(_SHELL_PROTECTOR_FORMAT0) && defined(_SHELL_PROTECTOR_FORMAT1)
    #define _SHELL_PROTECTOR_RGBA
#elif defined(_SHELL_PROTECTOR_FORMAT0) && !defined(_SHELL_PROTECTOR_FORMAT1)
    #define _SHELL_PROTECTOR_RGB
#else
    #define _SHELL_PROTECTOR_BC7
#endif

// BC7 is ChaCha only. Unity still compiles the XXTEA variant, so that one decrypts with ChaCha too.
#ifdef _SHELL_PROTECTOR_BC7
    #undef _SHELL_PROTECTOR_XXTEA
    #ifndef _SHELL_PROTECTOR_CHACHA
        #define _SHELL_PROTECTOR_CHACHA
    #endif
#endif

static const uint mw[13] = { 4096, 2048, 1024, 512, 256, 128, 64, 32, 16, 8, 4, 2, 1 };
static const uint mh[13] = { 4096, 2048, 1024, 512, 256, 128, 64, 32, 16, 8, 4, 2, 1 };

float _Key0, _Key1, _Key2, _Key3, _Key4, _Key5, _Key6, _Key7, _Key8, _Key9, _Key10, _Key11, _Key12, _Key13, _Key14, _Key15;

uint _Woffset;
uint _Hoffset;
uint _HashMagic;
int _ShellNoise;
float _ShellMeshBind;

// Per-shader secrets (ShaderSecrets.ToDefines): a mask XORed into the key words and the ChaCha constants. Generated
// shaders define them before including this file, so they are compiled in rather than stored in the material.
#ifndef _SHELL_PROTECTOR_SECRETS
    #define _SHELL_PROTECTOR_KEY_MASK0 0u
    #define _SHELL_PROTECTOR_KEY_MASK1 0u
    #define _SHELL_PROTECTOR_KEY_MASK2 0u
    #define _SHELL_PROTECTOR_KEY_MASK3 0u
    #define _SHELL_PROTECTOR_CHACHA_C0 0x61707865u
    #define _SHELL_PROTECTOR_CHACHA_C1 0x3320646eu
    #define _SHELL_PROTECTOR_CHACHA_C2 0x79622d32u
    #define _SHELL_PROTECTOR_CHACHA_C3 0x6b206574u
#endif

#ifndef _SHELL_PROTECTOR_OBFUSCATION
    #define _SHELL_DECODE_KEY0(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY1(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY2(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY3(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY4(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY5(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY6(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY7(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY8(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY9(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY10(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY11(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY12(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY13(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY14(v) ((uint)round(v))
    #define _SHELL_DECODE_KEY15(v) ((uint)round(v))
#endif

#include "Utility.cginc"

// Per-build 32-bit secret read from mesh UV7 in the vertex shader and carried flat to the fragment shader.
static uint _ShellMeshSecret = 0u;

// Unity falls back to UV0 when a mesh has no TEXCOORD7 stream, so only unpack UV7 when the material uses a mesh secret.
inline uint ShellPackMeshSecret(float2 uv7)
{
    return _ShellMeshBind > 0.5 ? (((uint)round(uv7.x) & 0xFFFFu) | (((uint)round(uv7.y) & 0xFFFFu) << 16)) : 0u;
}

// Must match MeshSecretBinder.ExpandWords(). Returns zero when no UV7 secret is bound.
inline uint4 ShellMeshKeyWords()
{
    uint s = _ShellMeshSecret;
    return uint4(s, (s << 7) | (s >> 25), (s << 13) | (s >> 19), (s << 21) | (s >> 11));
}

// Ciphers
#ifdef _SHELL_PROTECTOR_XXTEA
	#include "XXTEA.cginc"
#endif

#ifdef _SHELL_PROTECTOR_CHACHA
	#include "Chacha.cginc"
#endif

#ifdef _SHELL_PROTECTOR_RGB
	#include "RGB.cginc"
#endif

#ifdef _SHELL_PROTECTOR_RGBA
	#include "RGBA.cginc"
#endif

#ifdef _SHELL_PROTECTOR_DXT
	#include "DXT.cginc"
#endif

#ifdef _SHELL_PROTECTOR_BC7
	#include "BC7.cginc"
#endif

void DecryptData(inout uint data[_SHELL_PROTECTOR_DATA_LENGTH], Texture2D tex0, Texture2D tex1, SamplerState tex0Sampler, float2 uv, int m)
{
#if defined(_SHELL_PROTECTOR_DXT) || defined(_SHELL_PROTECTOR_BLOCK_STREAM) || defined(_SHELL_PROTECTOR_BC7)
	const int idx = GetBlockIndex(uv, m);
#else
	const int idx = GetIndex(uv, m);
#endif
	// Mip level in the top 8 bits (indices stay below 2^24) so mip levels never share a keystream.
	const uint4 meshKey = ShellMeshKeyWords();
	const uint key[4] = 
	{
		_SHELL_PROTECTOR_KEY_MASK0 ^ meshKey.x ^ (_SHELL_DECODE_KEY0(_Key0) | (_SHELL_DECODE_KEY1(_Key1) << 8) | (_SHELL_DECODE_KEY2(_Key2) << 16) | (_SHELL_DECODE_KEY3(_Key3) << 24)),
		_SHELL_PROTECTOR_KEY_MASK1 ^ meshKey.y ^ (_SHELL_DECODE_KEY4(_Key4) | (_SHELL_DECODE_KEY5(_Key5) << 8) | (_SHELL_DECODE_KEY6(_Key6) << 16) | (_SHELL_DECODE_KEY7(_Key7) << 24)),
		_SHELL_PROTECTOR_KEY_MASK2 ^ meshKey.z ^ (_SHELL_DECODE_KEY8(_Key8) | (_SHELL_DECODE_KEY9(_Key9) << 8) | (_SHELL_DECODE_KEY10(_Key10) << 16) | (_SHELL_DECODE_KEY11(_Key11) << 24)),
		_SHELL_PROTECTOR_KEY_MASK3 ^ meshKey.w ^ (_SHELL_DECODE_KEY12(_Key12) | (_SHELL_DECODE_KEY13(_Key13) << 8) | (_SHELL_DECODE_KEY14(_Key14) << 16) | (_SHELL_DECODE_KEY15(_Key15) << 24)) ^ (uint)((idx >> _SHELL_PROTECTOR_INDEX_ALIGNMENT) << _SHELL_PROTECTOR_INDEX_ALIGNMENT) ^ ((uint)m << 24)
	};
#ifdef _SHELL_PROTECTOR_DXT
    GetData(tex1, tex0Sampler, data, uv, m);
#else
    GetData(tex0, tex0Sampler, data, uv, m);
#endif
	Decrypt(data, key);
}

// The decrypted main color, for an emission slot that holds the main texture at the main UV (Emission.cginc). It stays 0
// when showing a fallback or in a pass without the main texture.
static float4 _ShellMainColor = 0;

float4 ShellStoreMainColor(float4 color)
{
	_ShellMainColor = color;
	return color;
}

float4 DecryptTexture(Texture2D tex0, Texture2D tex1, SamplerState tex0Sampler, float2 uv, int m)
{
	uint data[_SHELL_PROTECTOR_DATA_LENGTH];
	DecryptData(data, tex0, tex1, tex0Sampler, uv, m);
    return GetPixel(tex0, tex1, tex0Sampler, data, uv, m);
}

#ifdef _SHELL_PROTECTOR_BC7

// The mip reference covers the full chain of the texture's own size (Pipeline.GetMipTexture), and BC7 keeps every level
// down to 1x1, so the level only has to stay below the texture's mip count.
int GetBC7Mip(Texture2D mipTex, SamplerState mipSamp, float2 uv)
{
	const int mip = round(mipTex.Sample(mipSamp, uv).r * 255 / 10);
	return clamp(mip, 0, (int)_ShellSourceSampling.x - 1);
}

float4 DecryptTextureBox(Texture2D tex0, Texture2D tex1, SamplerState texSampler, float4 texSize, Texture2D mipTex, SamplerState mipSamp, float2 uv)
{
	return ShellStoreMainColor(DecryptTexture(tex0, tex1, texSampler, uv, GetBC7Mip(mipTex, mipSamp, uv)));
}

// Taps on the texel centers of the selected mip level; texSize is the code texture's and unused. One keystream covers a
// unit of 2x2 blocks (8x8 texels), so the taps usually share it: only taps in another unit derive their own. Every tap is
// then decoded once from its own record.
float4 DecryptTextureBilinear(Texture2D tex0, Texture2D tex1, SamplerState texSampler, float4 texSize, Texture2D mipTex, SamplerState mipSamp, float2 uv)
{
	const int mip = GetBC7Mip(mipTex, mipSamp, uv);
	const float2 size = BC7MipSize(mip);
	const float2 position = uv * size - 0.5;
	const float2 uv00 = (floor(position) + 0.5) / size;
	const float2 uv10 = uv00 + float2(1.0 / size.x, 0);
	const float2 uv01 = uv00 + float2(0, 1.0 / size.y);
	const float2 uv11 = uv00 + 1.0 / size;

	const uint2 p00 = BC7PixelCoord(uv00, mip);
	const uint2 p10 = BC7PixelCoord(uv10, mip);
	const uint2 p01 = BC7PixelCoord(uv01, mip);
	const uint2 p11 = BC7PixelCoord(uv11, mip);
	const int unit00 = BC7Unit(p00, mip);
	const int unit10 = BC7Unit(p10, mip);
	const int unit01 = BC7Unit(p01, mip);
	const int unit11 = BC7Unit(p11, mip);

	uint data[_SHELL_PROTECTOR_DATA_LENGTH];
	DecryptData(data, tex0, tex1, texSampler, uv00, mip);
	const uint4 stream00 = BC7SelectRecordStream(data, BC7UnitLocal(p00));
	uint4 stream10 = BC7SelectRecordStream(data, BC7UnitLocal(p10));
	uint4 stream01 = BC7SelectRecordStream(data, BC7UnitLocal(p01));
	uint4 stream11 = BC7SelectRecordStream(data, BC7UnitLocal(p11));

	[branch]
	if (unit10 != unit00)
	{
		DecryptData(data, tex0, tex1, texSampler, uv10, mip);
		stream10 = BC7SelectRecordStream(data, BC7UnitLocal(p10));
		if (unit11 == unit10)
			stream11 = BC7SelectRecordStream(data, BC7UnitLocal(p11));
	}
	[branch]
	if (unit01 != unit00)
	{
		DecryptData(data, tex0, tex1, texSampler, uv01, mip);
		stream01 = BC7SelectRecordStream(data, BC7UnitLocal(p01));
		if (unit11 == unit01)
			stream11 = BC7SelectRecordStream(data, BC7UnitLocal(p11));
	}
	[branch]
	if (unit11 != unit00 && unit11 != unit10 && unit11 != unit01)
	{
		DecryptData(data, tex0, tex1, texSampler, uv11, mip);
		stream11 = BC7SelectRecordStream(data, BC7UnitLocal(p11));
	}

	const float4 c00 = BC7DecodeTexel(tex0, tex1, stream00, p00, mip);
	const float4 c10 = BC7DecodeTexel(tex0, tex1, stream10, p10, mip);
	const float4 c01 = BC7DecodeTexel(tex0, tex1, stream01, p01, mip);
	const float4 c11 = BC7DecodeTexel(tex0, tex1, stream11, p11, mip);
	const float2 f = frac(position);
	return ShellStoreMainColor(lerp(lerp(c00, c10, f.x), lerp(c01, c11, f.x), f.y));
}

#else

float4 DecryptTextureBox(Texture2D tex0, Texture2D tex1, SamplerState texSampler, float4 texSize, Texture2D mipTex, SamplerState mipSamp, float2 uv)
{
	float4 mipPixel = mipTex.Sample(mipSamp, uv);

	int mip = round(mipPixel.r * 255 / 10); //fucking precision problems
	const int m[13] = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 10, 10 }; // max size 4k

    float4 c00 = DecryptTexture(tex0, tex1, texSampler, uv, m[mip]);

	return ShellStoreMainColor(c00);
}

float4 DecryptTextureBilinear(Texture2D tex0, Texture2D tex1, SamplerState texSampler, float4 originalTexSize, Texture2D mipTex, SamplerState mipSamp, float2 uv)
{
	const float4 mipPixel = mipTex.Sample(mipSamp, uv);
	const float2 uvUnit = originalTexSize.xy;
	//bilinear interpolation
	const float2 uvBilinear = uv - 0.5 * uvUnit;
	const int mip = round(mipPixel.r * 255 / 10); //fucking precision problems
	const int m[13] = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 10, 10 }; // max size 4k

	const float2 uv00 = uvBilinear + float2(uvUnit.x * 0, uvUnit.y * 0);
	const float2 uv10 = uvBilinear + float2(uvUnit.x * 1, uvUnit.y * 0);
	const float2 uv01 = uvBilinear + float2(uvUnit.x * 0, uvUnit.y * 1);
	const float2 uv11 = uvBilinear + float2(uvUnit.x * 1, uvUnit.y * 1);

#if defined(_SHELL_PROTECTOR_DXT) || defined(_SHELL_PROTECTOR_BLOCK_STREAM)
	{
		// One decryption covers a whole unit (ChaCha DXT: 4x4 blocks = 16x16 texels, ChaCha RGB/RGBA: 4x4 pixels,
		// XXTEA DXT: 2 blocks = 8x4 texels).
		// Decrypt again only for the taps that land in another unit, so a warp only pays for the crossings
		// its lanes actually hit (at most 4, same as decrypting every tap).
		const int unit00 = GetBlockIndex(uv00, m[mip]) >> _SHELL_PROTECTOR_INDEX_ALIGNMENT;
		const int unit10 = GetBlockIndex(uv10, m[mip]) >> _SHELL_PROTECTOR_INDEX_ALIGNMENT;
		const int unit01 = GetBlockIndex(uv01, m[mip]) >> _SHELL_PROTECTOR_INDEX_ALIGNMENT;
		const int unit11 = GetBlockIndex(uv11, m[mip]) >> _SHELL_PROTECTOR_INDEX_ALIGNMENT;
		const int k00 = GetBlockLocalIndex(uv00, m[mip]);
		const int k10 = GetBlockLocalIndex(uv10, m[mip]);
		const int k01 = GetBlockLocalIndex(uv01, m[mip]);
		const int k11 = GetBlockLocalIndex(uv11, m[mip]);

		uint data[_SHELL_PROTECTOR_DATA_LENGTH];
		DecryptData(data, tex0, tex1, texSampler, uv00, m[mip]);
		const uint word00 = SelectWord(data, k00);
		uint word10 = SelectWord(data, k10);
		uint word01 = SelectWord(data, k01);
		uint word11 = SelectWord(data, k11);

		[branch]
		if (unit10 != unit00)
		{
			DecryptData(data, tex0, tex1, texSampler, uv10, m[mip]);
			word10 = SelectWord(data, k10);
			if (unit11 == unit10)
				word11 = SelectWord(data, k11);
		}
		[branch]
		if (unit01 != unit00)
		{
			DecryptData(data, tex0, tex1, texSampler, uv01, m[mip]);
			word01 = SelectWord(data, k01);
			if (unit11 == unit01)
				word11 = SelectWord(data, k11);
		}
		[branch]
		if (unit11 != unit00 && unit11 != unit10 && unit11 != unit01)
		{
			DecryptData(data, tex0, tex1, texSampler, uv11, m[mip]);
			word11 = SelectWord(data, k11);
		}

		const float4 c00 = GetBlockPixel(tex0, tex1, texSampler, word00, uv00, m[mip]);
		const float4 c10 = GetBlockPixel(tex0, tex1, texSampler, word10, uv10, m[mip]);
		const float4 c01 = GetBlockPixel(tex0, tex1, texSampler, word01, uv01, m[mip]);
		const float4 c11 = GetBlockPixel(tex0, tex1, texSampler, word11, uv11, m[mip]);
		const float2 f = frac(uvBilinear * originalTexSize.zw);
		const float4 c0 = lerp(c00, c10, f.x);
		const float4 c1 = lerp(c01, c11, f.x);
		return ShellStoreMainColor(lerp(c0, c1, f.y));
	}
#else
	float4 c00 = DecryptTexture(tex0, tex1, texSampler, uv00, m[mip]);
	float4 c10 = DecryptTexture(tex0, tex1, texSampler, uv10, m[mip]);
	float4 c01 = DecryptTexture(tex0, tex1, texSampler, uv01, m[mip]);
	float4 c11 = DecryptTexture(tex0, tex1, texSampler, uv11, m[mip]);

	float2 f = frac(uvBilinear * originalTexSize.zw);

	float4 c0 = lerp(c00, c10, f.x);
	float4 c1 = lerp(c01, c11, f.x);

	float4 bilinear = lerp(c0, c1, f.y);

	return ShellStoreMainColor(bilinear);
#endif
}

#endif

inline uint SimpleHash(int data[16])
{
    const uint secretMix = (_SHELL_PROTECTOR_CHACHA_C0 ^ 0x61707865u)
                         ^ (_SHELL_PROTECTOR_CHACHA_C1 ^ 0x3320646eu)
                         ^ (_SHELL_PROTECTOR_CHACHA_C2 ^ 0x79622d32u)
                         ^ (_SHELL_PROTECTOR_CHACHA_C3 ^ 0x6b206574u);
    const uint4 meshKey = ShellMeshKeyWords();
    const uint mask[4] = { _SHELL_PROTECTOR_KEY_MASK0 ^ meshKey.x, _SHELL_PROTECTOR_KEY_MASK1 ^ meshKey.y, _SHELL_PROTECTOR_KEY_MASK2 ^ meshKey.z, _SHELL_PROTECTOR_KEY_MASK3 ^ meshKey.w };
    uint hash = 0x811C9DC5u ^ secretMix;
	hash *= _HashMagic;

    [unroll]
    for (int i = 0; i < 16; i++)
    {
        uint maskByte = (mask[i >> 2] >> ((i & 3) * 8)) & 0xFFu;
        uint k = ((uint)(data[i] & 0xFF)) ^ maskByte;

        k *= 0xcc9e2d51u;
        k = (k << 15) | (k >> 17);
        k *= 0x1b873593u;

        hash ^= k;
        hash = (hash << 13) | (hash >> 19);
        hash = hash * 5u + 0xe6546b64u;
    }

    hash ^= 16u;
    hash ^= (hash >> 16);
    hash *= 0x85ebca6bu;
    hash ^= (hash >> 13);
    hash *= 0xc2b2ae35u;
    hash ^= (hash >> 16);

    return hash;
}

inline bool ShellKeyMatches() {
	const int key[16] = 
	{
		(int)_SHELL_DECODE_KEY0(_Key0), (int)_SHELL_DECODE_KEY1(_Key1), (int)_SHELL_DECODE_KEY2(_Key2), (int)_SHELL_DECODE_KEY3(_Key3),
		(int)_SHELL_DECODE_KEY4(_Key4), (int)_SHELL_DECODE_KEY5(_Key5), (int)_SHELL_DECODE_KEY6(_Key6), (int)_SHELL_DECODE_KEY7(_Key7),
		(int)_SHELL_DECODE_KEY8(_Key8), (int)_SHELL_DECODE_KEY9(_Key9), (int)_SHELL_DECODE_KEY10(_Key10), (int)_SHELL_DECODE_KEY11(_Key11),
		(int)_SHELL_DECODE_KEY12(_Key12), (int)_SHELL_DECODE_KEY13(_Key13), (int)_SHELL_DECODE_KEY14(_Key14), (int)_SHELL_DECODE_KEY15(_Key15)
	};
	return SimpleHash(key) == (uint)_PasswordHash;
}

// Noise uses the current key for textures even while the avatar is locked.
inline bool IsDecrypted() {
    bool useKey = true;
    [branch]
    if (_ShellNoise == 0)
        useKey = ShellKeyMatches();
    return useKey;
}

#include "Vertex.cginc"
