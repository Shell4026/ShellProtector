#if UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Shell.Protector.Tests.Gpu
{
    public class GpuTextureDecryptionTests
    {
        private const int Size = 16;
        private static readonly byte[] KeyBytes = TestKeys.Default;
        private Material referenceMaterial;
        private Material decryptMaterial;
        private Texture2D mipTexture;

        [SetUp]
        public void SetUp()
        {
            Shader shader = Shader.Find("Hidden/GpuDecryptTest");
            Assert.That(shader, Is.Not.Null, "GPU decrypt test shader was not imported.");
            Assert.That(shader.isSupported, Is.True, "GPU decrypt test shader is not supported or failed to compile.");

            referenceMaterial = new Material(shader);
            decryptMaterial = new Material(shader);
            mipTexture = new Texture2D(1, 1, TextureFormat.RGB24, false, true);
            mipTexture.SetPixel(0, 0, Color.black);
            mipTexture.filterMode = FilterMode.Point;
            mipTexture.Apply(false, false);
        }

        [TearDown]
        public void TearDown()
        {
            UnityEngine.Object.DestroyImmediate(referenceMaterial);
            UnityEngine.Object.DestroyImmediate(decryptMaterial);
            UnityEngine.Object.DestroyImmediate(mipTexture);
        }

        [TestCase(TextureFormat.RGB24, false, false)]
        [TestCase(TextureFormat.RGB24, false, true)]
        [TestCase(TextureFormat.RGBA32, true, false)]
        [TestCase(TextureFormat.RGBA32, true, true)]
        [TestCase(TextureFormat.DXT1, false, false)]
        [TestCase(TextureFormat.DXT1, false, true)]
        [TestCase(TextureFormat.DXT5, true, false)]
        [TestCase(TextureFormat.DXT5, true, true)]
        public void XxteaEncryptedTexture_DecryptsToOriginalGpuSample(TextureFormat format, bool alpha, bool bilinear)
        {
            XXTEA xxtea = new XXTEA { Rounds = 20 };

            AssertDecryptsToOriginalGpuSample(format, alpha, bilinear, xxtea, material =>
            {
                material.SetInteger("_Rounds", 20);
            });
        }

        [TestCase(TextureFormat.RGB24, false, false)]
        [TestCase(TextureFormat.RGB24, false, true)]
        [TestCase(TextureFormat.RGBA32, true, false)]
        [TestCase(TextureFormat.RGBA32, true, true)]
        [TestCase(TextureFormat.DXT1, false, false)]
        [TestCase(TextureFormat.DXT1, false, true)]
        [TestCase(TextureFormat.DXT5, true, false)]
        [TestCase(TextureFormat.DXT5, true, true)]
        public void ChachaEncryptedTexture_DecryptsToOriginalGpuSample(TextureFormat format, bool alpha, bool bilinear)
        {
            Chacha20 chacha = CreateChacha();
            AssertDecryptsToOriginalGpuSample(format, alpha, bilinear, chacha, material => ConfigureChacha(material, chacha));
        }

        // Every mip level has its own key, so mip 1 has to decrypt too. Box only: bilinear steps by mip 0 texels.
        [TestCase(TextureFormat.RGB24, false)]
        [TestCase(TextureFormat.RGBA32, true)]
        [TestCase(TextureFormat.DXT1, false)]
        [TestCase(TextureFormat.DXT5, true)]
        public void ChachaEncryptedTexture_DecryptsMipLevel(TextureFormat format, bool alpha)
        {
            Chacha20 chacha = CreateChacha();
            AssertDecryptsToOriginalGpuSample(format, alpha, false, chacha, material => ConfigureChacha(material, chacha), 1);
        }

        // Several units on a non-square texture, so unit indices and their row stride are checked too
        // (a 16x16 DXT texture is a single ChaCha unit).
        [TestCase(TextureFormat.RGB24, false, false)]
        [TestCase(TextureFormat.RGBA32, true, true)]
        [TestCase(TextureFormat.DXT1, false, false)]
        [TestCase(TextureFormat.DXT1, false, true)]
        [TestCase(TextureFormat.DXT5, true, false)]
        [TestCase(TextureFormat.DXT5, true, true)]
        public void ChachaEncryptedTexture_SeveralUnits_DecryptsToOriginalGpuSample(TextureFormat format, bool alpha, bool bilinear)
        {
            Chacha20 chacha = CreateChacha();
            AssertDecryptsToOriginalGpuSample(format, alpha, bilinear, chacha, material => ConfigureChacha(material, chacha), width: 64, height: 32);
        }

        // Generated shaders compile in a key mask and ChaCha constants (ShaderSecrets); the texture is encrypted with the same.
        [TestCase(TextureFormat.RGB24, false, false)]
        [TestCase(TextureFormat.RGB24, false, true)]
        [TestCase(TextureFormat.RGBA32, true, false)]
        [TestCase(TextureFormat.RGBA32, true, true)]
        [TestCase(TextureFormat.DXT1, false, false)]
        [TestCase(TextureFormat.DXT1, false, true)]
        [TestCase(TextureFormat.DXT5, true, false)]
        [TestCase(TextureFormat.DXT5, true, true)]
        public void ChachaEncryptedTexture_WithSecrets_DecryptsToOriginalGpuSample(TextureFormat format, bool alpha, bool bilinear)
        {
            Chacha20 chacha = CreateChacha();
            AssertDecryptsToOriginalGpuSample(format, alpha, bilinear, chacha, material => ConfigureChacha(material, chacha), secrets: TestKeys.Secrets);
        }

        [TestCase(TextureFormat.RGBA32, true)]
        [TestCase(TextureFormat.DXT5, true)]
        public void XxteaEncryptedTexture_WithSecrets_DecryptsToOriginalGpuSample(TextureFormat format, bool alpha)
        {
            XXTEA xxtea = new XXTEA { Rounds = 20 };
            AssertDecryptsToOriginalGpuSample(format, alpha, true, xxtea, material => material.SetInteger("_Rounds", 20), secrets: TestKeys.Secrets);
        }

        [Test]
        public void SecretsPasses_CompileInTestSecrets()
        {
            string path = AssetDatabase.GetAssetPath(Shader.Find("Hidden/GpuDecryptTest"));
            string shader = string.Join("\n", File.ReadAllLines(path).Select(line => line.Trim())) + "\n";

            int index = shader.IndexOf(TestKeys.Secrets.ToDefines(), StringComparison.Ordinal);
            Assert.That(index, Is.GreaterThanOrEqualTo(0));
            Assert.That(shader.IndexOf(TestKeys.Secrets.ToDefines(), index + 1, StringComparison.Ordinal), Is.GreaterThan(index));
        }

        [TestCase(TextureFormat.RGB24, false, false)]
        [TestCase(TextureFormat.RGBA32, true, true)]
        [TestCase(TextureFormat.DXT1, false, false)]
        [TestCase(TextureFormat.DXT5, true, true)]
        public void ChachaEncryptedTexture_WithPolymorphicSecrets_DecryptsToOriginalGpuSample(TextureFormat format, bool alpha, bool bilinear)
        {
            ShaderSecrets poly = ShaderSecrets.Generate();
            string basePath = AssetDatabase.GetAssetPath(Shader.Find("Hidden/GpuDecryptTest"));
            string baseDir = Path.GetDirectoryName(basePath).Replace('\\', '/');
            string protectorPath = AssetDatabase.FindAssets("Protector").Select(AssetDatabase.GUIDToAssetPath)
                .First(p => p.EndsWith("/Shader/Protector.cginc")).Replace('\\', '/');

            string source = @"Shader ""Hidden/GpuDecryptPolyTest""
{
    Properties
    {
        _MainTex (""Main"", 2D) = ""white"" {}
        _MipTex (""Mip"", 2D) = ""black"" {}
        _EncryptTex0 (""Encrypted0"", 2D) = ""white"" {}
        _EncryptTex1 (""Encrypted1"", 2D) = ""white"" {}
        _Key0 (""key0"", Float) = 0
        _Key1 (""key1"", Float) = 0
        _Key2 (""key2"", Float) = 0
        _Key3 (""key3"", Float) = 0
        _Key4 (""key4"", Float) = 0
        _Key5 (""key5"", Float) = 0
        _Key6 (""key6"", Float) = 0
        _Key7 (""key7"", Float) = 0
        _Key8 (""key8"", Float) = 0
        _Key9 (""key9"", Float) = 0
        _Key10 (""key10"", Float) = 0
        _Key11 (""key11"", Float) = 0
        _Key12 (""key12"", Float) = 0
        _Key13 (""key13"", Float) = 0
        _Key14 (""key14"", Float) = 0
        _Key15 (""key15"", Float) = 0
        _Woffset (""Woffset"", Integer) = 0
        _Hoffset (""Hoffset"", Integer) = 0
        _HashMagic (""HashMagic"", Integer) = 0
        _PasswordHash (""PasswordHash"", Integer) = 0
        _Nonce0 (""Nonce0"", Integer) = 0
        _Nonce1 (""Nonce1"", Integer) = 0
        _Nonce2 (""Nonce2"", Integer) = 0
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Pass
        {
            CGPROGRAM
            #pragma target 5.0
            #pragma vertex vert_img
            #pragma fragment frag
            #pragma shader_feature_local _SHELL_PROTECTOR_CHACHA
            #pragma shader_feature_local _SHELL_PROTECTOR_FORMAT0
            #pragma shader_feature_local _SHELL_PROTECTOR_FORMAT1
            #include ""UnityCG.cginc""
            Texture2D _EncryptTex0;
            Texture2D _EncryptTex1;
            Texture2D _MipTex;
            SamplerState point_repeat_sampler;
            half4 _EncryptTex0_TexelSize;
            int _PasswordHash;
" + poly.ToDefines() + "#include \"" + protectorPath + @"""
            half4 frag(v2f_img i) : SV_Target
            {
                return " + (bilinear ? "DecryptTextureBilinear" : "DecryptTextureBox") + @"(_EncryptTex0, _EncryptTex1, point_repeat_sampler, _EncryptTex0_TexelSize, _MipTex, point_repeat_sampler, i.uv);
            }
            ENDCG
        }
    }
}";
            string tempPath = baseDir + "/__PolyGpuTest.shader";
            Material polyMat = null;
            bool previousAsync = ShaderUtil.allowAsyncCompilation;
            try
            {
                ShaderUtil.allowAsyncCompilation = false;
                File.WriteAllText(tempPath, source);
                AssetDatabase.ImportAsset(tempPath, ImportAssetOptions.ForceUpdate);
                Shader polyShader = AssetDatabase.LoadAssetAtPath<Shader>(tempPath);
                Assert.That(polyShader, Is.Not.Null);
                Assert.That(polyShader.isSupported, Is.True);

                Chacha20 chacha = CreateChacha();
                Texture2D original = TestAssetScope.CreatePatternTexture(32, 32, format, alpha);
                original.filterMode = FilterMode.Point;
                original.wrapMode = TextureWrapMode.Repeat;
                EncryptResult encrypted = TextureEncryptManager.EncryptTexture(original, KeyBytes, chacha, poly);
                FinalizeTexture(encrypted.Texture1);
                FinalizeTexture(encrypted.Texture2);

                polyMat = new Material(polyShader);
                mipTexture.SetPixel(0, 0, new Color32(0, 0, 0, 255));
                mipTexture.Apply(false, false);
                polyMat.mainTexture = original;
                polyMat.SetTexture("_EncryptTex0", encrypted.Texture1);
                polyMat.SetTexture("_EncryptTex1", encrypted.Texture2 != null ? encrypted.Texture2 : Texture2D.blackTexture);
                polyMat.SetTexture("_MipTex", mipTexture);
                for (int i = 0; i < KeyBytes.Length; i++)
                    polyMat.SetFloat("_Key" + i, KeyBytes[i]);
                var offsets = TextureEncryptManager.CalculateOffsets(original);
                polyMat.SetInteger("_Woffset", offsets.Item1);
                polyMat.SetInteger("_Hoffset", offsets.Item2);
                TextureEncryptManager.SetFormatKeywords(polyMat);
                polyMat.EnableKeyword(chacha.Keyword);
                ConfigureChacha(polyMat, chacha);

                ConfigureReferenceMaterial(original, 0);
                Color32[] reference = Render(referenceMaterial, original, 0, 32, 32);
                Color32[] decrypted = Render(polyMat, Texture2D.blackTexture, 0, 32, 32);
                AssertPixelsEqual(reference, decrypted, format, chacha.Keyword + "+Poly", bilinear);
            }
            finally
            {
                ShaderUtil.allowAsyncCompilation = previousAsync;
                if (polyMat != null)
                    UnityEngine.Object.DestroyImmediate(polyMat);
                AssetDatabase.DeleteAsset(tempPath);
            }
        }

        private static Chacha20 CreateChacha()
        {
            Chacha20 chacha = new Chacha20();
            for (int i = 0; i < chacha.Nonce.Length; i++)
                chacha.Nonce[i] = (byte)i;
            return chacha;
        }

        private static void ConfigureChacha(Material material, Chacha20 chacha)
        {
            uint[] nonce = chacha.GetNonceUint3();
            material.SetInteger("_Nonce0", unchecked((int)nonce[0]));
            material.SetInteger("_Nonce1", unchecked((int)nonce[1]));
            material.SetInteger("_Nonce2", unchecked((int)nonce[2]));
        }

        private void AssertDecryptsToOriginalGpuSample(TextureFormat format, bool alpha, bool bilinear, IEncryptor encryptor, Action<Material> configureCipher, int mip = 0, ShaderSecrets secrets = null, int width = Size, int height = Size)
        {
            Texture2D original = TestAssetScope.CreatePatternTexture(width, height, format, alpha);
            original.filterMode = FilterMode.Point;
            original.wrapMode = TextureWrapMode.Repeat;

            EncryptResult encrypted = secrets == null
                ? TextureEncryptManager.EncryptTexture(original, KeyBytes, encryptor)
                : TextureEncryptManager.EncryptTexture(original, KeyBytes, encryptor, secrets);
            FinalizeTexture(encrypted.Texture1);
            FinalizeTexture(encrypted.Texture2);

            ConfigureReferenceMaterial(original, mip);
            ConfigureDecryptMaterial(original, encrypted, encryptor, configureCipher, mip);

            int targetWidth = width >> mip;
            int targetHeight = height >> mip;
            Color32[] reference = Render(referenceMaterial, original, mip == 0 ? 0 : 3, targetWidth, targetHeight);
            int pass = (bilinear ? 2 : 1) + (secrets == null ? 0 : 3);
            Color32[] decrypted = Render(decryptMaterial, Texture2D.blackTexture, pass, targetWidth, targetHeight);

            AssertPixelsEqual(reference, decrypted, format, encryptor.Keyword, bilinear);
        }

        private void ConfigureReferenceMaterial(Texture2D original, int mip)
        {
            referenceMaterial.SetTexture("_MainTex", original);
            referenceMaterial.SetFloat("_Lod", mip);
        }

        private void ConfigureDecryptMaterial(Texture2D original, EncryptResult encrypted, IEncryptor encryptor, Action<Material> configureCipher, int mip)
        {
            // The shader reads the mip level as round(r * 255 / 10).
            mipTexture.SetPixel(0, 0, new Color32((byte)(mip * 10), 0, 0, 255));
            mipTexture.Apply(false, false);

            decryptMaterial.shaderKeywords = Array.Empty<string>();
            decryptMaterial.mainTexture = original;
            decryptMaterial.SetTexture("_EncryptTex0", encrypted.Texture1);
            decryptMaterial.SetTexture("_EncryptTex1", encrypted.Texture2 != null ? encrypted.Texture2 : Texture2D.blackTexture);
            decryptMaterial.SetTexture("_MipTex", mipTexture);

            for (int i = 0; i < KeyBytes.Length; i++)
                decryptMaterial.SetFloat("_Key" + i, KeyBytes[i]);

            var offsets = TextureEncryptManager.CalculateOffsets(original);
            decryptMaterial.SetInteger("_Woffset", offsets.Item1);
            decryptMaterial.SetInteger("_Hoffset", offsets.Item2);
            decryptMaterial.SetInteger("_HashMagic", unchecked((int)0x12345678u));
            decryptMaterial.SetInteger("_PasswordHash", unchecked((int)KeyGenerator.SimpleHash(KeyBytes, 0x12345678u)));

            TextureEncryptManager.SetFormatKeywords(decryptMaterial);
            decryptMaterial.EnableKeyword(encryptor.Keyword);
            configureCipher(decryptMaterial);
        }

        // No Apply here: EncryptTexture must return textures that are already uploaded, as the build uses them directly.
        private static void FinalizeTexture(Texture2D texture)
        {
            if (texture == null)
                return;

            texture.filterMode = FilterMode.Point;
            texture.wrapMode = TextureWrapMode.Repeat;
        }

        private static Color32[] Render(Material material, Texture source, int pass, int width, int height)
        {
            RenderTexture target = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            target.filterMode = FilterMode.Point;
            target.Create();

            RenderTexture previous = RenderTexture.active;
            Texture2D readback = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            try
            {
                Graphics.Blit(source, target, material, pass);
                RenderTexture.active = target;
                readback.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                readback.Apply(false, false);
                return readback.GetPixels32();
            }
            finally
            {
                RenderTexture.active = previous;
                target.Release();
                UnityEngine.Object.DestroyImmediate(target);
                UnityEngine.Object.DestroyImmediate(readback);
            }
        }

        private static void AssertPixelsEqual(Color32[] expected, Color32[] actual, TextureFormat format, string keyword, bool bilinear)
        {
            Assert.That(actual.Length, Is.EqualTo(expected.Length));
            for (int i = 0; i < expected.Length; i++)
            {
                if (!expected[i].Equals(actual[i]))
                {
                    Assert.Fail(
                        "{0} {1} {2} pixel {3} differs. Expected RGBA({4},{5},{6},{7}), Actual RGBA({8},{9},{10},{11})",
                        format,
                        keyword,
                        bilinear ? "bilinear" : "box",
                        i,
                        expected[i].r,
                        expected[i].g,
                        expected[i].b,
                        expected[i].a,
                        actual[i].r,
                        actual[i].g,
                        actual[i].b,
                        actual[i].a);
                }
            }
        }
    }
}
#endif
