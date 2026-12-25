#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace Shell.Protector
{
    // Project-wide obfuscation of shader property names, key slot permutation, affine curve encoding and decoy properties.
    // Stored alongside lilToon's ShaderSecrets so Poiyomi, lilToon, key animations and the tester agree on the same layout.
    [Serializable]
    public sealed class ShaderObfuscation
    {
        public const int KeyCount = 16;
        public const int DecoyCount = 8;

        [SerializeField] string mipTex;
        [SerializeField] string encryptTex0;
        [SerializeField] string encryptTex1;
        [SerializeField] string woffset;
        [SerializeField] string hoffset;
        [SerializeField] string nonce0;
        [SerializeField] string nonce1;
        [SerializeField] string nonce2;
        [SerializeField] string rounds;
        [SerializeField] string passwordHash;
        [SerializeField] string hashMagic;
        [SerializeField] string meshBind;
        [SerializeField] string[] keyProps;
        [SerializeField] string[] decoyKeyProps;
        [SerializeField] int[] keyPermutation;
        [SerializeField] bool[] keyInvert;
        [SerializeField] int[] keyBias;
        [SerializeField] bool[] decoyInvert;
        [SerializeField] int[] decoyBias;

        ShaderObfuscation()
        {
        }

        public static ShaderObfuscation Identity
        {
            get
            {
                var p = new ShaderObfuscation
                {
                    mipTex = ShaderProperties.MipTexture,
                    encryptTex0 = ShaderProperties.EncryptTexture0,
                    encryptTex1 = ShaderProperties.EncryptTexture1,
                    woffset = ShaderProperties.WidthOffset,
                    hoffset = ShaderProperties.HeightOffset,
                    nonce0 = ShaderProperties.Nonce0,
                    nonce1 = ShaderProperties.Nonce1,
                    nonce2 = ShaderProperties.Nonce2,
                    rounds = ShaderProperties.Rounds,
                    passwordHash = ShaderProperties.PasswordHash,
                    hashMagic = ShaderProperties.HashMagic,
                    meshBind = ShaderProperties.MeshBind,
                    keyProps = new string[KeyCount],
                    decoyKeyProps = new string[0],
                    keyPermutation = new int[KeyCount],
                    keyInvert = new bool[KeyCount],
                    keyBias = new int[KeyCount],
                    decoyInvert = new bool[0],
                    decoyBias = new int[0]
                };
                for (int i = 0; i < KeyCount; ++i)
                {
                    p.keyProps[i] = ShaderProperties.KeyPrefix + i;
                    p.keyPermutation[i] = i;
                }
                return p;
            }
        }

        public bool IsValid
        {
            get
            {
                if (string.IsNullOrEmpty(mipTex) || string.IsNullOrEmpty(encryptTex0) || string.IsNullOrEmpty(encryptTex1) ||
                    string.IsNullOrEmpty(woffset) || string.IsNullOrEmpty(hoffset) ||
                    string.IsNullOrEmpty(nonce0) || string.IsNullOrEmpty(nonce1) || string.IsNullOrEmpty(nonce2) ||
                    string.IsNullOrEmpty(rounds) || string.IsNullOrEmpty(passwordHash) || string.IsNullOrEmpty(hashMagic) ||
                    string.IsNullOrEmpty(meshBind))
                    return false;
                if (keyProps == null || keyProps.Length != KeyCount ||
                    decoyKeyProps == null || decoyKeyProps.Length != DecoyCount ||
                    keyPermutation == null || keyPermutation.Length != KeyCount ||
                    keyInvert == null || keyInvert.Length != KeyCount ||
                    keyBias == null || keyBias.Length != KeyCount ||
                    decoyInvert == null || decoyInvert.Length != DecoyCount ||
                    decoyBias == null || decoyBias.Length != DecoyCount)
                    return false;
                for (int i = 0; i < KeyCount; ++i)
                {
                    if (string.IsNullOrEmpty(keyProps[i]) || keyPermutation[i] < 0 || keyPermutation[i] >= KeyCount)
                        return false;
                }
                for (int i = 0; i < DecoyCount; ++i)
                {
                    if (string.IsNullOrEmpty(decoyKeyProps[i]))
                        return false;
                }
                return true;
            }
        }

        public string MipTexture => mipTex;
        public string EncryptTexture0 => encryptTex0;
        public string EncryptTexture1 => encryptTex1;
        public string WidthOffset => woffset;
        public string HeightOffset => hoffset;
        public string Nonce0 => nonce0;
        public string Nonce1 => nonce1;
        public string Nonce2 => nonce2;
        public string Rounds => rounds;
        public string PasswordHash => passwordHash;
        public string HashMagic => hashMagic;
        public string MeshBind => meshBind;
        public int DecoyKeyCount => decoyKeyProps != null ? decoyKeyProps.Length : 0;

        public string GetKeyProperty(int logicalIndex) => keyProps[keyPermutation[logicalIndex]];
        public string GetDecoyKeyProperty(int decoyIndex) => decoyKeyProps[decoyIndex];
        public bool IsKeyInverted(int logicalIndex) => keyInvert[logicalIndex];
        public int GetKeyBias(int logicalIndex) => keyBias[logicalIndex];
        public bool IsDecoyInverted(int decoyIndex) => decoyInvert[decoyIndex];
        public int GetDecoyBias(int decoyIndex) => decoyBias[decoyIndex];

        public float EncodeKeyValue(int logicalIndex, byte value)
        {
            return keyBias[logicalIndex] + (keyInvert[logicalIndex] ? -(float)value : value);
        }

        public byte DecodeKeyValue(int logicalIndex, float encoded)
        {
            float decoded = (encoded - keyBias[logicalIndex]) * (keyInvert[logicalIndex] ? -1f : 1f);
            return (byte)Mathf.Clamp(Mathf.RoundToInt(decoded), 0, 255);
        }

        public static ShaderObfuscation Generate()
        {
            var used = new HashSet<string>();
            using (var rng = RandomNumberGenerator.Create())
            {
                string NextName()
                {
                    byte[] bytes = new byte[4];
                    string name;
                    do
                    {
                        rng.GetBytes(bytes);
                        name = "_p" + BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
                    }
                    while (!used.Add(name));
                    return name;
                }

                int NextInt(int minInclusive, int maxExclusive)
                {
                    byte[] bytes = new byte[4];
                    rng.GetBytes(bytes);
                    uint value = BitConverter.ToUInt32(bytes, 0);
                    return minInclusive + (int)(value % (uint)(maxExclusive - minInclusive));
                }

                var perm = new int[KeyCount];
                for (int i = 0; i < KeyCount; ++i)
                    perm[i] = i;
                for (int i = KeyCount - 1; i > 0; --i)
                {
                    int j = NextInt(0, i + 1);
                    int tmp = perm[i];
                    perm[i] = perm[j];
                    perm[j] = tmp;
                }

                var profile = new ShaderObfuscation
                {
                    mipTex = NextName(),
                    encryptTex0 = NextName(),
                    encryptTex1 = NextName(),
                    woffset = NextName(),
                    hoffset = NextName(),
                    nonce0 = NextName(),
                    nonce1 = NextName(),
                    nonce2 = NextName(),
                    rounds = NextName(),
                    passwordHash = NextName(),
                    hashMagic = NextName(),
                    meshBind = NextName(),
                    keyProps = new string[KeyCount],
                    decoyKeyProps = new string[DecoyCount],
                    keyPermutation = perm,
                    keyInvert = new bool[KeyCount],
                    keyBias = new int[KeyCount],
                    decoyInvert = new bool[DecoyCount],
                    decoyBias = new int[DecoyCount]
                };

                for (int i = 0; i < KeyCount; ++i)
                {
                    profile.keyProps[i] = NextName();
                    profile.keyInvert[i] = NextInt(0, 2) == 1;
                    profile.keyBias[i] = NextInt(-120, 121);
                }

                for (int i = 0; i < DecoyCount; ++i)
                {
                    profile.decoyKeyProps[i] = NextName();
                    profile.decoyInvert[i] = NextInt(0, 2) == 1;
                    profile.decoyBias[i] = NextInt(-120, 121);
                }

                return profile;
            }
        }

        public bool Matches(ShaderObfuscation other)
        {
            if (other == null || !IsValid || !other.IsValid)
                return false;
            if (mipTex != other.mipTex || encryptTex0 != other.encryptTex0 || encryptTex1 != other.encryptTex1 ||
                woffset != other.woffset || hoffset != other.hoffset ||
                nonce0 != other.nonce0 || nonce1 != other.nonce1 || nonce2 != other.nonce2 ||
                rounds != other.rounds || passwordHash != other.passwordHash || hashMagic != other.hashMagic ||
                meshBind != other.meshBind)
                return false;
            for (int i = 0; i < KeyCount; ++i)
            {
                if (keyProps[i] != other.keyProps[i] || keyPermutation[i] != other.keyPermutation[i] ||
                    keyInvert[i] != other.keyInvert[i] || keyBias[i] != other.keyBias[i])
                    return false;
            }
            for (int i = 0; i < DecoyCount; ++i)
            {
                if (decoyKeyProps[i] != other.decoyKeyProps[i] || decoyInvert[i] != other.decoyInvert[i] || decoyBias[i] != other.decoyBias[i])
                    return false;
            }
            return true;
        }

        // Emitted before including Protector.cginc so HLSL code binds to the obfuscated property names and reverses the affine curve encoding.
        public string ToDefines()
        {
            var sb = new StringBuilder();
            sb.Append("#ifndef _SHELL_PROTECTOR_OBFUSCATION\n");
            sb.Append("#define _SHELL_PROTECTOR_OBFUSCATION\n");
            sb.AppendFormat("#define _Woffset {0}\n", woffset);
            sb.AppendFormat("#define _Hoffset {0}\n", hoffset);
            sb.AppendFormat("#define _Nonce0 {0}\n", nonce0);
            sb.AppendFormat("#define _Nonce1 {0}\n", nonce1);
            sb.AppendFormat("#define _Nonce2 {0}\n", nonce2);
            sb.AppendFormat("#define _Rounds {0}\n", rounds);
            sb.AppendFormat("#define _PasswordHash {0}\n", passwordHash);
            sb.AppendFormat("#define _HashMagic {0}\n", hashMagic);
            sb.AppendFormat("#define _ShellMeshBind {0}\n", meshBind);
            for (int i = 0; i < KeyCount; ++i)
            {
                sb.AppendFormat("#define _Key{0} {1}\n", i, GetKeyProperty(i));
                string bias = keyBias[i].ToString(CultureInfo.InvariantCulture) + ".0";
                string sign = keyInvert[i] ? "-1.0" : "1.0";
                sb.AppendFormat("#define _SHELL_DECODE_KEY{0}(v) ((uint)round(((v) - ({1})) * ({2})))\n", i, bias, sign);
            }
            sb.Append("#endif\n");
            return sb.ToString();
        }

        // Replaces texture property identifiers (including sampler_* and *_TexelSize) in shader text.
        public string ApplyTextureNames(string text)
        {
            return text
                .Replace(ShaderProperties.MipTexture, mipTex)
                .Replace(ShaderProperties.EncryptTexture0, encryptTex0)
                .Replace(ShaderProperties.EncryptTexture1, encryptTex1);
        }

        // Replaces property names in ShaderLab Properties blocks (which are not preprocessed by HLSL #define).
        public string TransformPropertiesBlock(string text)
        {
            string result = ApplyTextureNames(text)
                .Replace(ShaderProperties.WidthOffset, woffset)
                .Replace(ShaderProperties.HeightOffset, hoffset)
                .Replace(ShaderProperties.Nonce0, nonce0)
                .Replace(ShaderProperties.Nonce1, nonce1)
                .Replace(ShaderProperties.Nonce2, nonce2)
                .Replace(ShaderProperties.Rounds, rounds)
                .Replace(ShaderProperties.PasswordHash, passwordHash)
                .Replace(ShaderProperties.HashMagic, hashMagic)
                .Replace(ShaderProperties.MeshBind, meshBind);

            // Replace descending so _Key10.._Key15 are replaced before _Key1.
            for (int i = KeyCount - 1; i >= 0; --i)
                result = result.Replace(ShaderProperties.KeyPrefix + i, GetKeyProperty(i));

            var sb = new StringBuilder(result);
            for (int i = 0; i < DecoyKeyCount; ++i)
                sb.AppendFormat("\n        [HideInInspector] {0} (\"p{1}\", float) = 0", decoyKeyProps[i], i);
            return sb.ToString();
        }

        // Deterministic order of all 24 animated key/decoy slots so the shader Properties block hides which slots are real.
        public string BuildPoiyomiProperties()
        {
            var sb = new StringBuilder();
            sb.AppendFormat("\n[HideInInspector] {0} (\"T0\", 2D) = \"white\" {{ }}\n", mipTex);
            sb.AppendFormat("[HideInInspector] {0} (\"T1\", 2D) = \"white\" {{ }}\n", encryptTex0);
            sb.AppendFormat("[HideInInspector] {0} (\"T2\", 2D) = \"white\" {{ }}\n", encryptTex1);
            sb.AppendFormat("[HideInInspector] {0} (\"P0\", integer) = 0\n", woffset);
            sb.AppendFormat("[HideInInspector] {0} (\"P1\", integer) = 0\n", hoffset);
            sb.AppendFormat("[HideInInspector] {0} (\"P2\", integer) = 0\n", nonce0);
            sb.AppendFormat("[HideInInspector] {0} (\"P3\", integer) = 0\n", nonce1);
            sb.AppendFormat("[HideInInspector] {0} (\"P4\", integer) = 0\n", nonce2);
            sb.AppendFormat("[HideInInspector] {0} (\"P5\", integer) = 0\n", rounds);
            sb.AppendFormat("[HideInInspector] {0} (\"P6\", integer) = 0\n", passwordHash);
            sb.AppendFormat("[HideInInspector] {0} (\"P7\", integer) = 0\n", hashMagic);
            sb.AppendFormat("[HideInInspector] {0} (\"P8\", float) = 0\n", meshBind);
            sb.AppendFormat("[HideInInspector] {0} (\"Noise\", integer) = 0\n", ShaderProperties.Noise);
            sb.AppendFormat("[HideInInspector] {0} (\"Source size\", Vector) = (1,1,1,1)\n", ShaderProperties.SourceTexelSize);
            sb.AppendFormat("[HideInInspector] {0} (\"Source sampling\", Vector) = (1,1,0,0)\n", ShaderProperties.SourceSampling);
            for (int i = 0; i < 4; ++i)
                sb.AppendFormat("[HideInInspector] {0}{1} (\"Mip offsets {1}\", Vector) = (0,0,0,0)\n", ShaderProperties.MipOffsetsPrefix, i);

            var allKeyProps = new List<string>(KeyCount + DecoyKeyCount);
            allKeyProps.AddRange(keyProps);
            if (decoyKeyProps != null)
                allKeyProps.AddRange(decoyKeyProps);
            allKeyProps.Sort(StringComparer.Ordinal);
            for (int i = 0; i < allKeyProps.Count; ++i)
                sb.AppendFormat("[HideInInspector] {0} (\"V{1}\", float) = 0\n", allKeyProps[i], i);

            return sb.ToString();
        }
    }
}
#endif
