//----------------------------------------------------------------------------------------------------------------------
// Macro

// Route both static and animated emission UVs through LIL_GET_EMITEX so the
// installed lilToon retains its own emission blending, masks and AudioLink.
#define LIL_FEATURE_ANIMATE_EMISSION_UV
#define LIL_REQUIRE_APP_TEXCOORD7
// Vertex encryption (Vertex.cginc). Every pass gets the normal and tangent so the shape decrypts the same in all of them.
#define LIL_REQUIRE_APP_TEXCOORD6
#define LIL_REQUIRE_APP_NORMAL
#define LIL_REQUIRE_APP_TANGENT

// The tessellation shaders run this hook after tessellation, on interpolated vertex data. VertexEncryption.SupportsShader leaves them out.
#if !defined(LIL_TESSELLATION)
#define LIL_CUSTOM_VERTEX_OS \
	ShellDecryptVertex(positionOS, input.normalOS, input.tangentOS, input.uv6, input.uv7);
#endif

#define LIL_CUSTOM_V2F_MEMBER(id0,id1,id2,id3,id4,id5,id6,id7) \
	int isDecrypted : TEXCOORD##id0; \
	nointerpolation uint shellMeshKey : TEXCOORD##id1;
	
#define LIL_CUSTOM_VERT_COPY \
	output.shellMeshKey = ShellPackMeshSecret(input.uv7); \
	_ShellMeshSecret = output.shellMeshKey; \
	output.isDecrypted = IsDecrypted();

#define LIL_CUSTOM_PROPERTIES\
	half4 _EncryptTex0_TexelSize;\
	int _PasswordHash;

// Custom textures
#define LIL_CUSTOM_TEXTURES\
	TEXTURE2D(_MipTex);\
	TEXTURE2D(_EncryptTex0);\
	TEXTURE2D(_EncryptTex1);\
	SAMPLER(sampler_MipTex);\
	SAMPLER(sampler_EncryptTex0); 
	
#ifdef _SHELL_PROTECTOR_POINT
	#define CODE\
		fd.col = DecryptTextureBox(_EncryptTex0, _EncryptTex1, sampler_EncryptTex0, _EncryptTex0_TexelSize, _MipTex, sampler_MipTex, fd.uvMain);
#else
	#define CODE\
		fd.col = DecryptTextureBilinear(_EncryptTex0, _EncryptTex1, sampler_EncryptTex0, _EncryptTex0_TexelSize, _MipTex, sampler_MipTex, fd.uvMain);
#endif

// _ShellDecryptedState: Emission.cginc reuses the vertex stage's result instead of hashing the key again per pixel. A 0/1
// value lets the compiler drop its fallback.
#define OVERRIDE_MAIN\
	_ShellMeshSecret = input.shellMeshKey;\
	_ShellDecryptedState = input.isDecrypted != 0 ? 1 : 0;\
	LIL_GET_MAIN_TEX\
	UNITY_BRANCH\
	if(input.isDecrypted == 0)\
	{\
		LIL_APPLY_MAIN_TONECORRECTION\
		fd.col *= _Color;\
	}\
	else\
	{\
		CODE\
		LIL_APPLY_MAIN_TONECORRECTION\
		fd.col *= _Color;\
	}
	
#define OVERRIDE_MATCAP \
	lilGetMatCap(fd, sampler_MipTex);
	
#if defined(_SHELL_PROTECTOR_RIMLIGHT)
	#if defined(LIL_LITE)
		#define OVERRIDE_RIMLIGHT \
			lilGetRim(fd);
	#else
		#if defined(LIL_FEATURE_RIMLIGHT_DIRECTION)
			#define A1\
				half4 rimColor = _RimColor;\
				half4 rimIndirColor = _RimIndirColor;
			#define A2\
				half4 rimColorTex = fd.col;\
				rimColor *= rimColorTex;\
				rimIndirColor *= rimColorTex;
			#define A3 \
				rimColor.rgb = lerp(rimColor.rgb, rimColor.rgb * fd.albedo, _RimMainStrength);\
				\
				half3 V = lilBlendVRParallax(fd.headV, fd.V, _RimVRParallaxStrength);\
				\
				half3 N = fd.N;
			#if defined(LIL_FEATURE_NORMAL_1ST) || defined(LIL_FEATURE_NORMAL_2ND)
				#define A4 \
					N = lerp(fd.origN, fd.N, _RimNormalStrength);
			#else
				#define A4 true;
			#endif
			#define A5 \
				half nvabs = abs(dot(N,V));\
				half lnRaw = dot(fd.L, N) * 0.5 + 0.5;\
				half lnDir = saturate((lnRaw + _RimDirRange) / (1.0 + _RimDirRange));\
				half lnIndir = saturate((1.0-lnRaw + _RimIndirRange) / (1.0 + _RimIndirRange));\
				half rim = pow(saturate(1.0 - nvabs), _RimFresnelPower);\
				rim = fd.facing < (_RimBackfaceMask-1.0) ? 0.0 : rim;\
				half rimDir = lerp(rim, rim*lnDir, _RimDirStrength);\
				half rimIndir = rim * lnIndir * _RimDirStrength;\
				rimDir = lilTooningScale(_AAStrength, rimDir, _RimBorder, _RimBlur);\
				rimIndir = lilTooningScale(_AAStrength, rimIndir, _RimIndirBorder, _RimIndirBlur);\
				rimDir = lerp(rimDir, rimDir * fd.shadowmix, _RimShadowMask);\
				rimIndir = lerp(rimIndir, rimIndir * fd.shadowmix, _RimShadowMask);
			#if LIL_RENDER == 2 && !defined(LIL_REFRACTION)
				#define A6 \
					if(_RimApplyTransparency)\
					{\
						rimDir *= fd.col.a;\
						rimIndir *= fd.col.a;\
					}
			#else
				#define A6 true;
			#endif
			#if !defined(LIL_PASS_FORWARDADD)
				#define A7 \
					half3 rimLightMul = 1 - _RimEnableLighting + fd.lightColor * _RimEnableLighting;
			#else
				#define A7 \
					half3 rimLightMul = _RimBlendMode < 3 ? fd.lightColor * _RimEnableLighting : 1;
			#endif
			#define A8 \
				fd.col.rgb = lilBlendColor(fd.col.rgb, rimColor.rgb * rimLightMul, rimDir * rimColor.a, _RimBlendMode);\
				fd.col.rgb = lilBlendColor(fd.col.rgb, rimIndirColor.rgb * rimLightMul, rimIndir * rimIndirColor.a, _RimBlendMode);
			#define A9 true;
		#else
			#define A1\
				half4 rimColor = _RimColor;
			#define A2 \
				rimColor *= fd.col;
			#define A3 \
				rimColor.rgb = lerp(rimColor.rgb, rimColor.rgb * fd.albedo, _RimMainStrength);\
				half3 N = fd.N;
			#if defined(LIL_FEATURE_NORMAL_1ST) || defined(LIL_FEATURE_NORMAL_2ND)
				#define A4 \
					N = lerp(fd.origN, fd.N, _RimNormalStrength);
			#else
				#define A4 true;
			#endif
			#define A5 \
				half nvabs = abs(dot(N,fd.V));\
				half rim = pow(saturate(1.0 - nvabs), _RimFresnelPower);\
				rim = fd.facing < (_RimBackfaceMask-1.0) ? 0.0 : rim;\
				rim = lilTooningScale(_AAStrength, rim, _RimBorder, _RimBlur);
			#if LIL_RENDER == 2 && !defined(LIL_REFRACTION)
				#define A6 \
					if(_RimApplyTransparency) rim *= fd.col.a;
			#else
				#define A6 true;
			#endif
			#define A7 \
				rim = lerp(rim, rim * fd.shadowmix, _RimShadowMask);
			#if !defined(LIL_PASS_FORWARDADD)
				#define A8 \
					rimColor.rgb = lerp(rimColor.rgb, rimColor.rgb * fd.lightColor, _RimEnableLighting);
			#else
				#define A8 \
					if(_RimBlendMode < 3) rimColor.rgb *= fd.lightColor * _RimEnableLighting;
			#endif
			#define A9 \
				fd.col.rgb = lilBlendColor(fd.col.rgb, rimColor.rgb, rim * rimColor.a, _RimBlendMode);
		#endif
	
		#define OVERRIDE_RIMLIGHT \
			if(_UseRim) {\
				A1\
				A2\
				A3\
				A4\
				A5\
				A6\
				A7\
				A8\
				A9\
			}
	#endif
#endif
