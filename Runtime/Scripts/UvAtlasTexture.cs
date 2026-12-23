#if UNITY_EDITOR
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace Shell.Protector
{
    public static class UvAtlasTexture
    {
        public static bool Supports(Texture2D texture)
        {
            if (!Mathf.IsPowerOfTwo(texture.width) || !Mathf.IsPowerOfTwo(texture.height) ||
                Math.Min(texture.width, texture.height) < 32) return false;
            switch (texture.format)
            {
                case TextureFormat.R8:
                case TextureFormat.RGB24:
                case TextureFormat.RGBA32:
                case TextureFormat.DXT1:
                case TextureFormat.DXT5:
                case TextureFormat.BC4:
                case TextureFormat.BC5:
                case TextureFormat.BC7:
                    return true;
                default: return false;
            }
        }

        public static Texture2D Repack(Texture2D source, UvAtlas atlas, int grid)
        {
            if (!Supports(source)) throw new ArgumentException("Unsupported atlas texture.");
            if (source.isReadable) return RepackReadable(source, atlas, grid);

            // D3D11 cannot read compressed blocks through AsyncGPUReadback. Restore the importer
            // even if a later mip fails, just as for an encrypted emission map.
            var path = AssetDatabase.GetAssetPath(source);
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null || importer.isReadable)
                throw new InvalidOperationException("Cannot access texture pixels.");
            try
            {
                importer.isReadable = true;
                importer.SaveAndReimport();
                return RepackReadable(source, atlas, grid);
            }
            finally
            {
                importer.isReadable = false;
                importer.SaveAndReimport();
            }
        }

        static Texture2D RepackReadable(Texture2D source, UvAtlas atlas, int grid)
        {
            var result = new Texture2D(source.width, source.height, source.format, source.mipmapCount, !source.isDataSRGB)
            {
                name = source.name,
                filterMode = source.filterMode,
                wrapModeU = source.wrapModeU,
                wrapModeV = source.wrapModeV,
                anisoLevel = source.anisoLevel,
                mipMapBias = source.mipMapBias
            };
            try
            {
                bool compressed = GraphicsFormatUtility.IsCompressedFormat(source.graphicsFormat);
                int block = compressed ? 4 : 1;
                int level = 0;
                while (true)
                {
                    int width = source.width >> level, height = source.height >> level;
                    byte[] bytes = source.GetPixelData<byte>(level).ToArray();
                    var pixels = atlas.CopyCells(bytes, width / block, height / block);
                    result.SetPixelData(pixels, level);
                    if (++level == source.mipmapCount) break;
                    if (Math.Min(width, height) < grid * 8)
                    {
                        BuildTail(result, level - 1, width, height, pixels, compressed);
                        break;
                    }
                }
                result.Apply(false, false);
                return result;
            }
            catch
            {
                Object.DestroyImmediate(result);
                throw;
            }
        }

        // Once a grid cell would cover less than one compressed block, only the smaller mips are regenerated.
        static void BuildTail(Texture2D result, int start, int width, int height, byte[] pixels, bool compressed)
        {
            Texture2D decoded = null, tail = null;
            try
            {
                if (compressed)
                {
                    decoded = new Texture2D(width, height, result.format, false, true);
                    decoded.LoadRawTextureData(pixels);
                    decoded.Apply(false, false);
                    // Read packed normal channels as linear bytes, without a normal-map shader or sRGB conversion.
                    var previous = RenderTexture.active;
                    var rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                    try
                    {
                        Graphics.Blit(decoded, rt);
                        RenderTexture.active = rt;
                        tail = new Texture2D(width, height, TextureFormat.RGBA32, result.mipmapCount - start, !result.isDataSRGB);
                        tail.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                    }
                    finally
                    {
                        RenderTexture.active = previous;
                        RenderTexture.ReleaseTemporary(rt);
                    }
                }
                else
                {
                    tail = new Texture2D(width, height, result.format, result.mipmapCount - start, !result.isDataSRGB);
                    tail.SetPixelData(pixels, 0);
                }
                tail.Apply(true, false);
                if (compressed) EditorUtility.CompressTexture(tail, result.format, TextureCompressionQuality.Normal);
                if (tail.format != result.format) throw new InvalidOperationException("Cannot encode texture mipmaps.");
                for (int m = 1; m < result.mipmapCount - start; m++)
                    result.SetPixelData(tail.GetPixelData<byte>(m), m + start);
            }
            finally
            {
                if (tail != null) Object.DestroyImmediate(tail);
                if (decoded != null) Object.DestroyImmediate(decoded);
            }
        }
    }
}
#endif
