#if UNITY_EDITOR
using UnityEngine;

namespace Shell.Protector
{
    internal sealed class MaterialEncryptor
    {
        readonly AssetWriter writer;
        readonly bool turnOnAllSafetyFallback;
        readonly int algorithm;
        readonly uint rounds;

        public MaterialEncryptor(AssetWriter writer, bool turnOnAllSafetyFallback, int algorithm, uint rounds)
        {
            this.writer = writer;
            this.turnOnAllSafetyFallback = turnOnAllSafetyFallback;
            this.algorithm = algorithm;
            this.rounds = rounds;
        }

        // lilToon also saves the main image under the URP and HDRP property names. Keep these
        // aliases on the same fallback before optimizers or material swaps copy the material.
        static void SetMainFallback(Material result, Material source, Texture fallback)
        {
            result.mainTexture = fallback;
            // Injected outline and transparent shader names no longer contain "lilToon".
            if (!AssetManager.GetInstance().IsLilToon(source.shader)) return;
            foreach (string name in new[] { "_BaseMap", "_BaseColorMap" })
                if (result.HasProperty(name) && result.GetTexture(name) == source.mainTexture)
                    result.SetTexture(name, fallback);
        }

        public Material CreateEncryptedMaterial(string folderGuid, string fileName, Material source, Shader shader, Texture2D fallback, Texture2D mip, AuxiliaryTextures auxiliary, ProcessedTexture texture, byte[] keyBytes, int fixedKeySize, IEncryptor encryptor, Injector injector, ShaderSecrets secrets, Texture2D fallbackBlack, int emissionMask = 0, MaterialObfuscator obfuscator = null, ShaderObfuscation obfuscation = null, uint meshSecret = 0u, bool encryptVertices = false, bool noise = false)
        {
            obfuscation = obfuscation ?? ShaderObfuscation.Identity;
            Material result = new Material(source.shader);
            result.CopyPropertiesFromMaterial(source);
            result.shader = shader;
            var originalTex = (Texture2D)result.mainTexture;
            SetMainFallback(result, source, fallback);

            if (texture.Encrypted.Texture1 != null)
                result.SetTexture(obfuscation.EncryptTexture0, texture.Encrypted.Texture1);
            if (texture.Encrypted.Texture2 != null)
                result.SetTexture(obfuscation.EncryptTexture1, texture.Encrypted.Texture2);

            result.SetTexture(obfuscation.MipTexture, mip);
            result.renderQueue = source.renderQueue;
            if (turnOnAllSafetyFallback)
                result.SetOverrideTag("VRCFallback", "Unlit");

            var (widthOffset, heightOffset) = TextureEncryptManager.CalculateOffsets(originalTex);
            result.SetInteger(obfuscation.WidthOffset, widthOffset);
            result.SetInteger(obfuscation.HeightOffset, heightOffset);
            for (int i = 0; i < fixedKeySize; ++i)
                result.SetFloat(obfuscation.GetKeyProperty(i), obfuscation.EncodeKeyValue(i, keyBytes[i]));

            if (algorithm == (int)ShellProtectorAlgorithm.Chacha)
            {
                Chacha20 chacha = encryptor as Chacha20;
                result.SetInteger(obfuscation.Nonce0, (int)chacha.GetNonceUint3()[0]);
                result.SetInteger(obfuscation.Nonce1, (int)chacha.GetNonceUint3()[1]);
                result.SetInteger(obfuscation.Nonce2, (int)chacha.GetNonceUint3()[2]);
            }
            else if (algorithm == (int)ShellProtectorAlgorithm.XXTEA)
            {
                result.SetInteger(obfuscation.Rounds, (int)rounds);
            }

            byte[] effectiveKey = MeshSecretBinder.MixKey(keyBytes, meshSecret);
            uint hashMagic = (uint)source.GetInstanceID();
            bool vertex = encryptVertices && VertexEncryption.SupportsShader(shader);
            uint hash = noise && !vertex ? 0u : KeyGenerator.SimpleHash(effectiveKey, hashMagic, secrets);
            result.SetInteger(ShaderProperties.Noise, noise ? 1 : 0);
            result.SetInteger(obfuscation.HashMagic, (int)hashMagic);
            result.SetInteger(obfuscation.PasswordHash, (int)hash);
            result.SetFloat(obfuscation.MeshBind, meshSecret != 0u ? 1f : 0f);
            if (result.HasProperty(VertexEncryption.Property))
                result.SetFloat(VertexEncryption.Property, vertex ? 1f : 0f);

            injector.SetKeywords(result, auxiliary.LimTexture != null);
            TextureEncryptManager.SetFormatKeywords(result, originalTex);
            if (texture.Encrypted.Layout != null)
                BC7Format.SetLayoutProperties(result, texture.Encrypted.Layout);
            EmissionEncryption.Apply(source, result, effectiveKey, encryptor, secrets, writer, folderGuid, fallbackBlack, emissionMask);
            if (obfuscator != null)
            {
                int reset = obfuscator.Apply(result, source);
                if (reset >= 0)
                    Debug.LogFormat("{0} : material obfuscation reset {1} values", source.name, reset);
            }
            writer.CreateAssetInFolder(result, folderGuid, fileName);
            return result;
        }
    }
}
#endif
