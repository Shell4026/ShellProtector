#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;

namespace Shell.Protector
{
    public struct ProcessedTexture
    {
        public EncryptResult Encrypted;
        public List<Texture2D> Fallbacks;
        public List<int> FallbackOptions;
        public byte[] Nonce;
        // What Encrypted was encrypted with (see ShaderSecrets).
        public ShaderSecrets Secrets;
    }

    public struct AuxiliaryTextures
    {
        public Texture2D LimTexture;
        public Texture2D LimTexture2;
        public Texture2D OutlineTexture;
        public Texture2D LimShadeTexture;

        // The rim and outline textures the injected shader samples through the decrypted main color. A rim texture turns
        // on the rim light override (Injector.SetKeywords), whether or not the material uses its rim light.
        public static AuxiliaryTextures Of(Material mat)
        {
            AssetManager shaderManager = AssetManager.GetInstance();
            AuxiliaryTextures others = new AuxiliaryTextures();
            if (shaderManager.IsPoiyomi(mat.shader))
            {
                foreach (var t in mat.GetTexturePropertyNames())
                {
                    if (t == "_RimTex")
                        others.LimTexture = mat.GetTexture(t) as Texture2D;
                    else if (t == "_Rim2Tex")
                        others.LimTexture2 = mat.GetTexture(t) as Texture2D;
                    else if (t == "_OutlineTexture")
                        others.OutlineTexture = mat.GetTexture(t) as Texture2D;
                }
            }
            else if (shaderManager.IsLilToon(mat.shader))
            {
                foreach (var t in mat.GetTexturePropertyNames())
                {
                    if (t == "_RimColorTex")
                        others.LimTexture = mat.GetTexture(t) as Texture2D;
                    else if (t == "_OutlineTex")
                        others.OutlineTexture = mat.GetTexture(t) as Texture2D;
                    else if (t == "_RimShadeMask")
                        others.LimShadeTexture = mat.GetTexture(t) as Texture2D;
                }
            }
            return others;
        }
    }

    public sealed class BuildResult
    {
        // The encrypted avatar, or null if the build failed.
        public GameObject avatar { get; set; }
        // The 16 key bytes of this build: new fixed bytes, then the user key.
        public byte[] keyBytes { get; set; }
        // Per-build 32-bit secret written into mesh UV7 and mixed into the encryption key (0 disables mesh binding).
        public uint meshSecret { get; set; }
        public HashSet<GameObject> meshes { get; } = new HashSet<GameObject>();
        public HashSet<GameObject> keyAnimatedMeshes { get; } = new HashSet<GameObject>();
        public Dictionary<Material, Material> encryptedMaterials { get; } = new Dictionary<Material, Material>();
        internal Dictionary<Material, ShaderSecrets> atlasSecrets { get; } = new Dictionary<Material, ShaderSecrets>();
        public Dictionary<Texture2D, ProcessedTexture> processedTextures { get; } = new Dictionary<Texture2D, ProcessedTexture>();
        // Extra encryptions of a processed texture for materials whose shaders bake other secrets, such as a lilToon and
        // a Poiyomi material sharing a main texture. Keyed by the texture and ShaderSecrets.ToDefines.
        public Dictionary<(Texture2D, string), EncryptResult> otherSecretsTextures { get; } = new Dictionary<(Texture2D, string), EncryptResult>();
        // The original maps of the encrypted emission slots (not those that reuse the main texture). Wherever else they
        // appear on the avatar they are replaced with the encryption fallback (Pipeline.EncryptionFallback).
        public HashSet<Texture2D> encryptedEmissionMaps { get; } = new HashSet<Texture2D>();
        // Each material that uses a protected texture or an encrypted emission map and its copy with the fallbacks, for
        // renderers and material swaps. A material that uses none maps to null.
        public Dictionary<Material, Material> fallbackMaterials { get; } = new Dictionary<Material, Material>();
        public ClipCopies clipCopies { get; } = new ClipCopies();
    }
}
#endif
