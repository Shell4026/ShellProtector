#if UNITY_EDITOR
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Shell.Protector.Tests.Unit
{
    public class TextureEncryptManagerTests
    {
        [TestCase(TextureFormat.RGB24, true)]
        [TestCase(TextureFormat.RGBA32, true)]
        [TestCase(TextureFormat.DXT1, false)]
        [TestCase(TextureFormat.DXT5, true)]
        public void SupportsExpectedTextureFormats(TextureFormat format, bool alpha)
        {
            Texture2D texture = TestAssetScope.CreatePatternTexture(16, 16, format, alpha);

            Assert.That(TextureEncryptManager.IsSupportedTexture(texture), Is.True);
        }

        [Test]
        public void CalculatesOffsetsPerFormat()
        {
            Texture2D rgb = TestAssetScope.CreatePatternTexture(16, 16, TextureFormat.RGB24, false);
            Texture2D rgba = TestAssetScope.CreatePatternTexture(16, 16, TextureFormat.RGBA32, true);
            Texture2D dxt = TestAssetScope.CreatePatternTexture(16, 16, TextureFormat.DXT1, false);

            Assert.That(TextureEncryptManager.CalculateOffsets(rgb), Is.EqualTo((8, 8)));
            Assert.That(TextureEncryptManager.CalculateOffsets(rgba), Is.EqualTo((8, 8)));
            Assert.That(TextureEncryptManager.CalculateOffsets(dxt), Is.EqualTo((10, 10)));
        }

        [Test]
        public void SupportsBc7MainTexturesButNotBc7EmissionMaps()
        {
            Texture2D bc7 = Bc7TestData.Pattern(16, 16, true, true);

            Assert.That(TextureEncryptManager.IsSupportedTexture(bc7), Is.True);
            Assert.That(TextureEncryptManager.CalculateOffsets(bc7), Is.EqualTo((0, 0)));
            Assert.That(EmissionEncryption.SupportsFormat(bc7), Is.False, "Emission.cginc can't decode BC7.");
        }

        [Test]
        public void GeneratesMipReferenceTexture()
        {
            Texture2D mip = TextureEncryptManager.GenerateRefMipmap(16, 16, false);

            Assert.That(mip.width, Is.EqualTo(16));
            Assert.That(mip.height, Is.EqualTo(16));
            Assert.That(mip.GetPixels32(0)[0].r, Is.EqualTo(0));
            Assert.That(mip.GetPixels32(1)[0].r, Is.EqualTo(10));
        }

        [Test]
        public void SmallFullChainMipReferenceCoversEveryLevelOfATallTexture()
        {
            Texture2D mip = TextureEncryptManager.GenerateRefMipmap(4, 4096, true, true);

            Assert.That(mip.mipmapCount, Is.EqualTo(13));
            Assert.That(mip.GetPixels32(12)[0].r, Is.EqualTo(120));
        }

        [Test]
        public void GeneratesFallbackTexture()
        {
            Texture2D original = TestAssetScope.CreatePatternTexture(128, 128, TextureFormat.RGBA32, true);

            Texture2D fallback = TextureEncryptManager.GenerateFallback(original, 32);

            Assert.That(fallback, Is.Not.Null);
            Assert.That(fallback.width, Is.EqualTo(32));
            Assert.That(fallback.height, Is.EqualTo(32));
            Assert.That(fallback.format, Is.EqualTo(TextureFormat.DXT5));
            Assert.That(fallback.filterMode, Is.EqualTo(FilterMode.Point));
        }

        [TestCase(TextureFormat.RGB24, true, TextureFormat.RGB24)]
        [TestCase(TextureFormat.RGBA32, true, TextureFormat.RGBA32)]
        [TestCase(TextureFormat.DXT1, false, TextureFormat.DXT1)]
        [TestCase(TextureFormat.DXT5, true, TextureFormat.DXT5)]
        public void EncryptTextureCreatesExpectedResultTextures(TextureFormat sourceFormat, bool alpha, TextureFormat encryptedFormat)
        {
            Texture2D texture = TestAssetScope.CreatePatternTexture(16, 16, sourceFormat, alpha);
            XXTEA xxtea = new XXTEA { Rounds = 20 };
            byte[] key = TestKeys.Default;

            EncryptResult result = TextureEncryptManager.EncryptTexture(texture, key, xxtea);

            Assert.That(result.Texture1, Is.Not.Null);
            Assert.That(result.Texture1.format, Is.EqualTo(encryptedFormat));
            if (TextureEncryptManager.IsDXTFormat(sourceFormat))
            {
                Assert.That(result.Texture2, Is.Not.Null);
                Assert.That(result.Texture2.format, Is.EqualTo(TextureFormat.RGBA32));
            }
            else
            {
                Assert.That(result.Texture2, Is.Null);
            }
        }

        [TestCase(15, 16)]
        [TestCase(16, 15)]
        public void EncryptTextureRejectsTextureWhenEitherDimensionIsOdd(int width, int height)
        {
            Texture2D texture = TestAssetScope.CreatePatternTexture(width, height, TextureFormat.RGBA32, true);
            texture.name = "OddTexture";
            XXTEA xxtea = new XXTEA { Rounds = 20 };
            byte[] key = TestKeys.Default;

            LogAssert.Expect(LogType.Error, "OddTexture : The texture size must be a power of 2, up to 4096 for RGB and RGBA and at least 8x4 for DXT!");
            EncryptResult result = TextureEncryptManager.EncryptTexture(texture, key, xxtea);

            Assert.That(result.Texture1, Is.Null);
            Assert.That(result.Texture2, Is.Null);
        }

        [TestCase(TextureFormat.RGBA32, 32, 16, true)]
        [TestCase(TextureFormat.RGBA32, 24, 24, false)]
        [TestCase(TextureFormat.RGB24, 8192, 16, false)]
        [TestCase(TextureFormat.DXT1, 8192, 16, true)]
        [TestCase(TextureFormat.DXT1, 4, 4, false)]
        [TestCase(TextureFormat.BC7, 24, 24, true)]
        public void IsSupportedSize_FollowsTheShaderSizeTables(TextureFormat format, int width, int height, bool supported)
        {
            Texture2D texture = new Texture2D(width, height, format, false);
            try
            {
                Assert.That(TextureEncryptManager.IsSupportedSize(texture), Is.EqualTo(supported));
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        [Test]
        public void DxtEncryptRejectsATextureNarrowerThanTwoBlocksWithArgumentException()
        {
            Texture2D texture = new Texture2D(4, 4, TextureFormat.DXT1, false);
            try
            {
                Assert.Throws<System.ArgumentException>(() => new DXT1Format().Encrypt(texture, TestKeys.Default, new Chacha20()));
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }
    }
}
#endif
