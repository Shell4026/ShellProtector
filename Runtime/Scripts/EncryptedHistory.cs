#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Shell.Protector
{
    [CreateAssetMenu(fileName = "EncryptedHistory", menuName = "ShellProtector/EncryptedHistory", order = 1)]
    public class EncryptedHistory : ScriptableObject
    {
        [Serializable]
        class ShaderInfo
        {
            public string shader;
            public long size;
            public string hash;
            // Empty in entries saved before it was added; those look the copy up by name.
            public string encryptedShader; // asset GUID
            // What the injected copy bakes in (ShaderSecrets / ShaderObfuscation). Encrypting with anything else decrypts to noise.
            public ShaderSecrets secrets;
            public ShaderObfuscation obfuscation;
            // GetBakedOptions. Empty in entries saved before it was added; those are injected again once.
            public string options;
        }

        [Serializable]
        class TextureSecrets
        {
            public string texture; // asset GUID
            public ShaderSecrets secrets;
        }

        // A copy injected from a shader that was locked only for the build (Pipeline.LockPoiyomiMaterials). That shader is
        // deleted afterwards and gets a new name and GUID each time, so its content identifies the copy.
        [Serializable]
        class TemporaryCopy
        {
            public string key;
            public string encryptedShader; // asset GUID
            // The user's material, for the inspector. Empty when it isn't an asset.
            public string material;
            public string materialState;
            public string materialOptions; // GetBakedOptions of the user's material
        }

        // Bump whenever the encrypted texture layout changes; outputs from an older layout decrypt to noise.
        // 1: ChaCha 4x4 block keystream for RGB/RGBA, mip level mixed into every key.
        // 2: per-shader key mask and ChaCha constants (ShaderSecrets) compiled into the shaders.
        // 3: ChaCha DXT units cover 4x4 blocks (16x16 texels), one keystream word per block.
        // 4: ChaCha reduced from 8 to 6 rounds.
        // 5: BC7 keeps its pixel codes plain and encrypts 16-byte endpoint records, one keystream per 2x2 blocks.
        // 6: obfuscated shader properties, permuted affine key encoding, decoy properties and secret-mixed SimpleHash.
        public const int CurrentFormatVersion = 6;

        // No initializer on purpose: histories saved before this field existed must deserialize as 0.
        [SerializeField]
        int formatVersion;
        [SerializeField]
        List<ShaderInfo> shaderHistory = new List<ShaderInfo>();
        // Every Poiyomi copy whose material uses a texture bakes that texture's secrets, so a texture shared by
        // several materials is still encrypted once. They are kept across builds so the copies can be reused.
        [SerializeField]
        List<TextureSecrets> textureSecrets = new List<TextureSecrets>();
        [SerializeField]
        List<TemporaryCopy> temporaryCopies = new List<TemporaryCopy>();
        Dictionary<Shader, ShaderInfo> shaderHistoryDic = new Dictionary<Shader, ShaderInfo>();

        public bool IsOutdatedFormat => formatVersion < CurrentFormatVersion;

        public static EncryptedHistory CreateCurrent()
        {
            var history = CreateInstance<EncryptedHistory>();
            history.formatVersion = CurrentFormatVersion;
            return history;
        }

        public void LoadData()
        {
            if (shaderHistoryDic.Count != 0)
                return;

            foreach (var info in shaderHistory)
            {
                Shader shader = Shader.Find(info.shader);
                if (shader)
                {
                    shaderHistoryDic.TryAdd(shader, info);
                }
            }
        }

        public ShaderSecrets GetTextureSecrets(Texture2D texture)
        {
            string guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(texture));
            if (string.IsNullOrEmpty(guid))
                return ShaderSecrets.Generate();

            TextureSecrets entry = textureSecrets.Find(e => e.texture == guid);
            if (entry != null && entry.secrets != null && entry.secrets.IsValid)
                return entry.secrets;

            if (entry == null)
            {
                entry = new TextureSecrets { texture = guid };
                textureSecrets.Add(entry);
            }
            entry.secrets = ShaderSecrets.Generate();
            EditorUtility.SetDirty(this);
            return entry.secrets;
        }

        public void Save(Shader shader, Shader encryptedShader, ShaderSecrets secrets, ShaderObfuscation obfuscation, string options)
        {
            if (AssetManager.GetInstance().IsLilToon(shader))
                return;

            string dir = AssetDatabase.GetAssetPath(shader);
            FileInfo fileInfo = new FileInfo(dir);
            long size = fileInfo.Length;
            string hash = CalculateMD5(dir);
            string encryptedGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(encryptedShader));

            if (shaderHistoryDic.ContainsKey(shader))
            {
                shaderHistoryDic[shader].size = size;
                shaderHistoryDic[shader].hash = hash;
                shaderHistoryDic[shader].encryptedShader = encryptedGuid;
                shaderHistoryDic[shader].secrets = secrets;
                shaderHistoryDic[shader].obfuscation = obfuscation;
                shaderHistoryDic[shader].options = options;
            }
            else
            {
                var shaderInfo = new ShaderInfo { shader = shader.name, size = size, hash = hash, encryptedShader = encryptedGuid, secrets = secrets, obfuscation = obfuscation, options = options };
                shaderHistoryDic.Add(shader, shaderInfo);
                shaderHistory.Add(shaderInfo);
            }

            EditorUtility.SetDirty(this);
        }

        // The material's options that PoiyomiInjector bakes into the copy, as opposed to what the locked shader has baked in.
        public static string GetBakedOptions(int filter, AuxiliaryTextures auxiliary)
        {
            return string.Join("|", filter, auxiliary.LimTexture != null, auxiliary.LimTexture2 != null, auxiliary.OutlineTexture != null);
        }

        // The copy is returned only if it bakes in the same options (and secrets/obfuscation, when given); otherwise it has to be injected again.
        public Shader IsEncryptedBefore(Shader originalShader, string options, ShaderSecrets secrets = null, ShaderObfuscation obfuscation = null)
        {
            if (shaderHistoryDic.ContainsKey(originalShader))
            {
                if (shaderHistoryDic[originalShader].options != options)
                    return null;
                if (secrets != null && !secrets.Matches(shaderHistoryDic[originalShader].secrets))
                    return null;
                if (obfuscation != null && !obfuscation.Matches(shaderHistoryDic[originalShader].obfuscation))
                    return null;

                string dir = AssetDatabase.GetAssetPath(originalShader);
                FileInfo fileInfo = new FileInfo(dir);
                long size = fileInfo.Length;
                long oldSize = shaderHistoryDic[originalShader].size;
                string oldHash = shaderHistoryDic[originalShader].hash;

                if (size == oldSize)
                {
                    if (oldHash != CalculateMD5(dir))
                        return null;
                    string encryptedGuid = shaderHistoryDic[originalShader].encryptedShader;
                    return string.IsNullOrEmpty(encryptedGuid)
                        ? Shader.Find(originalShader.name + "_encrypted")
                        : AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(encryptedGuid));
                }
                else
                    return null;
            }
            return null;
        }

        // variant holds everything else that the injection bakes into the copy.
        public static string GetTemporaryKey(Shader lockedShader, string variant)
        {
            string path = AssetDatabase.GetAssetPath(lockedShader);
            var content = new StringBuilder(variant);
            string[] files = Directory.GetFiles(Path.GetDirectoryName(path));
            Array.Sort(files, StringComparer.Ordinal);
            foreach (string file in files)
            {
                // Thry's bookkeeping (.thrylock) isn't part of the shader.
                if (file.EndsWith(".meta") || file.EndsWith(".thrylock"))
                    continue;
                content.Append('\0').Append(Path.GetFileName(file)).Append('\0');
                content.Append(File.ReadAllText(file).Replace(lockedShader.name, ""));
            }
            using (MD5 md5 = MD5.Create())
                return ToHex(md5.ComputeHash(Encoding.UTF8.GetBytes(content.ToString())));
        }

        public Shader FindTemporaryCopy(string key)
        {
            foreach (TemporaryCopy copy in temporaryCopies)
            {
                Shader shader = copy.key == key ? LoadShader(copy.encryptedShader) : null;
                if (shader != null)
                    return shader;
            }
            return null;
        }

        public void SaveTemporaryCopy(string key, Shader encryptedShader, Material original, int filter)
        {
            string material = GetMaterialId(original);
            temporaryCopies.RemoveAll(c => (c.key == key && c.material == material) || LoadShader(c.encryptedShader) == null);
            temporaryCopies.Add(new TemporaryCopy
            {
                key = key,
                encryptedShader = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(encryptedShader)),
                material = material,
                materialState = GetMaterialState(original),
                materialOptions = GetBakedOptions(filter, AuxiliaryTextures.Of(original))
            });
            EditorUtility.SetDirty(this);
        }

        // The copy the last build used for this material. The next build only knows for sure after locking, since the tools
        // that run before the encryption can change the material.
        public Shader FindTemporaryCopy(Material original, string options)
        {
            string material = GetMaterialId(original);
            if (material == "" || !temporaryCopies.Exists(c => c.material == material))
                return null;
            string state = GetMaterialState(original);
            TemporaryCopy copy = temporaryCopies.FindLast(c => c.material == material && c.materialState == state && c.materialOptions == options);
            return copy != null ? LoadShader(copy.encryptedShader) : null;
        }

        // Injecting into a folder overwrites the copy an earlier build left there, so no entry may lead to it anymore.
        public void ForgetCopiesIn(string folder)
        {
            bool IsInFolder(string guid)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                return !string.IsNullOrEmpty(path) && OutputPaths.Normalize(Path.GetDirectoryName(path)) == folder;
            }

            int removed = temporaryCopies.RemoveAll(c => IsInFolder(c.encryptedShader));
            removed += shaderHistory.RemoveAll(info => IsInFolder(info.encryptedShader));
            if (removed == 0)
                return;
            shaderHistoryDic.Clear();
            LoadData();
            EditorUtility.SetDirty(this);
        }

        static Shader LoadShader(string guid)
        {
            return AssetDatabase.LoadAssetAtPath<Shader>(AssetDatabase.GUIDToAssetPath(guid));
        }

        static string GetMaterialId(Material material)
        {
            return material != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(material, out string guid, out long id) ? guid + ":" + id : "";
        }

        // A locked shader's file has the material's values baked in; an unlocked one says nothing about them.
        string GetMaterialState(Material material)
        {
            if (GetMaterialId(material) == "")
                return "";
            string state = CalculateMD5(AssetDatabase.GetAssetPath(material.shader));
            return AssetManager.GetInstance().IsLockPoiyomi(material) ? state : state + CalculateMD5(AssetDatabase.GetAssetPath(material));
        }

        static string ToHex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();

        string CalculateMD5(string filePath)
        {
            if (!File.Exists(filePath))
            {
                Debug.LogError($"File not found: {filePath}");
                return null;
            }

            using (FileStream stream = File.OpenRead(filePath))
            {
                MD5 md5 = MD5.Create();
                byte[] hashBytes = md5.ComputeHash(stream);
                return ToHex(hashBytes);
            }
        }
    }
}
#endif
