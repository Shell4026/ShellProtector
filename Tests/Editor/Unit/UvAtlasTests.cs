#if UNITY_EDITOR
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Shell.Protector.Tests.Unit
{
    public class UvAtlasTests
    {
        static Vector2[] Triangle() => new[] { new Vector2(.25f, .25f), new Vector2(.5f, .25f), new Vector2(.25f, .5f) };
        static readonly int[] indices = { 0, 1, 2 };

        [Test]
        public void OverlappingIslandsMoveTogetherAndFullCoverageStaysPut()
        {
            var atlas = new UvAtlas(16);
            Vector2[] a = Triangle(), b = Triangle();
            Assert.IsTrue(atlas.Add(a, indices));
            Assert.IsTrue(atlas.Add(b, indices));
            Assert.IsTrue(atlas.Pack());
            Assert.AreEqual(a, b);
            Assert.AreNotEqual(a[0], Triangle()[0]);
            Assert.AreEqual(a[1] - a[0], Vector2.right * .25f);
            Assert.AreEqual(a[2] - a[0], Vector2.up * .25f);

            atlas = new UvAtlas(16);
            Assert.IsTrue(atlas.Add(new[] { Vector2.zero, Vector2.up, Vector2.right, Vector2.one }, new[] { 0, 1, 2, 1, 2, 3 }));
            Assert.IsFalse(atlas.Pack());
            Assert.IsFalse(new UvAtlas(16).Add(new[] { Vector2.left, Vector2.zero, Vector2.up }, indices));
        }

        [Test]
        public void MultipleResolutionsPreserveEverySampleAndItsNeighbours()
        {
            var atlas = new UvAtlas(16);
            var uv = Triangle();
            Assert.IsTrue(atlas.Add(uv, indices));
            Assert.IsTrue(atlas.Pack());
            foreach (int width in new[] { 64, 128, 256 })
            {
                int height = width * 2;
                var source = new byte[width * height * 4];
                new System.Random(42).NextBytes(source);
                var moved = atlas.CopyCells(source, width, height);
                int dx = Mathf.RoundToInt((uv[0].x - .25f) * width);
                int dy = Mathf.RoundToInt((uv[0].y - .25f) * height);
                for (int y = -1; y <= height / 4; y++)
                for (int x = -1; x <= width / 4 - y / 2; x++)
                {
                    int p = (height / 4 + y) * width + width / 4 + x;
                    int q = p + dy * width + dx;
                    for (int c = 0; c < 4; c++)
                        if (source[p * 4 + c] != moved[q * 4 + c]) Assert.Fail("Changed sample");
                }
            }
        }

        [TestCase(4, 128, false)]
        [TestCase(8, 128, true)]
        [TestCase(16, 128, false)]
        [TestCase(32, 128, true)]
        [TestCase(64, 64, false)]
        [TestCase(128, 16, true)]
        public void RepackedFallbackPreservesPreviewPixelsAndAlphaAtEveryStoredMip(int detail, int grid, bool alpha)
        {
            var source = TestAssetScope.CreatePatternTexture(256, 256, TextureFormat.RGBA32, alpha);
            Texture2D preview = null, packed = null;
            try
            {
                var atlas = new UvAtlas(grid);
                var uv = Triangle();
                Assert.IsTrue(atlas.Add(uv, indices) && atlas.Pack());
                preview = TextureEncryptManager.GenerateFallback(source, detail);
                packed = atlas.RepackFallback(preview);
                Assert.AreEqual(detail, preview.width);
                Assert.AreEqual(Mathf.Max(detail, grid), packed.width);
                Assert.AreEqual(packed.width, packed.height);
                Assert.AreEqual(grid, packed.width >> (packed.mipmapCount - 1));
                Assert.AreEqual(preview.isDataSRGB, packed.isDataSRGB);
                Assert.AreEqual(FilterMode.Point, packed.filterMode);
                Assert.IsFalse(packed.isReadable);
                for (int level = 0; level < packed.mipmapCount; level++)
                {
                    int side = packed.width >> level;
                    int width = detail >> level;
                    var expected = preview.GetPixels32(level);
                    var read = AsyncGPUReadback.Request(packed, level);
                    read.WaitForCompletion();
                    Assert.IsFalse(read.hasError);
                    var actual = read.GetData<Color32>();
                    int dx = Mathf.RoundToInt((uv[0].x - .25f) * side);
                    int dy = Mathf.RoundToInt((uv[0].y - .25f) * side);
                    for (int y = 0; y < side / 4; y++)
                    for (int x = 0; x < side / 4 - y; x++)
                    {
                        int u = side / 4 + x, v = side / 4 + y;
                        Assert.AreEqual(expected[v * width / side * width + u * width / side], actual[(v + dy) * side + u + dx]);
                    }
                }
            }
            finally
            {
                Object.DestroyImmediate(source);
                if (preview != null) Object.DestroyImmediate(preview);
                if (packed != null) Object.DestroyImmediate(packed);
            }
        }

        [Test]
        public void NonReadableNormalMapRestoresImporter()
        {
            var path = AssetDatabase.GenerateUniqueAssetPath("Assets/ShellAtlasNormalTest.png");
            var input = new Texture2D(64, 64);
            Texture2D packed = null;
            try
            {
                System.IO.File.WriteAllBytes(path, input.EncodeToPNG());
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                var importer = (TextureImporter)AssetImporter.GetAtPath(path);
                importer.textureType = TextureImporterType.NormalMap;
                importer.isReadable = false;
                importer.SaveAndReimport();
                var source = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                var atlas = new UvAtlas(16);
                Assert.IsTrue(atlas.Add(Triangle(), indices));
                Assert.IsTrue(atlas.Pack());
                packed = UvAtlasTexture.Repack(source, atlas, 16);
                Assert.IsFalse(((TextureImporter)AssetImporter.GetAtPath(path)).isReadable);
                Assert.IsFalse(source.isReadable);
                Assert.IsFalse(packed.isDataSRGB);
                Assert.AreEqual(source.format, packed.format);
            }
            finally
            {
                Object.DestroyImmediate(input);
                if (packed != null) Object.DestroyImmediate(packed);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [TestCase(TextureFormat.RGBA32)]
        [TestCase(TextureFormat.DXT1)]
        [TestCase(TextureFormat.DXT5)]
        [TestCase(TextureFormat.BC5)]
        [TestCase(TextureFormat.BC7)]
        public void RepackPreservesTopBlocksAndBuildsMipTail(TextureFormat format)
        {
            var source = new Texture2D(128, 128, TextureFormat.RGBA32, true, true);
            Texture2D result = null;
            try
            {
                var raw = new byte[128 * 128 * 4];
                new System.Random(42).NextBytes(raw);
                source.SetPixelData(raw, 0);
                source.Apply(true);
                if (format != TextureFormat.RGBA32)
                    EditorUtility.CompressTexture(source, format, TextureCompressionQuality.Normal);
                source.Apply(false);
                var atlas = new UvAtlas(16);
                Assert.IsTrue(atlas.Add(Triangle(), indices));
                Assert.IsTrue(atlas.Pack());
                int side = format == TextureFormat.RGBA32 ? 128 : 32;
                var expected = atlas.CopyCells(source.GetPixelData<byte>(0).ToArray(), side, side);
                result = UvAtlasTexture.Repack(source, atlas, 16);
                Assert.AreEqual(format, result.format);
                Assert.AreEqual(source.mipmapCount, result.mipmapCount);
                Assert.AreEqual(expected, result.GetPixelData<byte>(0).ToArray());
                Assert.IsTrue(source.isReadable);
            }
            finally
            {
                Object.DestroyImmediate(source);
                if (result != null) Object.DestroyImmediate(result);
            }
        }
    }
}
#endif
