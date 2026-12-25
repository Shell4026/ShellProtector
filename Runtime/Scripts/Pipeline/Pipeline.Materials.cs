#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Shell.Protector
{
    public sealed partial class Pipeline
    {
        readonly Dictionary<(int, int, bool), Texture2D> mipTextures = new Dictionary<(int, int, bool), Texture2D>();
        // The secrets each Poiyomi main texture got first in this build (SelectShaderSecrets).
        readonly Dictionary<Texture2D, ShaderSecrets> textureSecrets = new Dictionary<Texture2D, ShaderSecrets>();
        // Caches what each encrypted shader reads, for the build.
        readonly MaterialObfuscator materialObfuscator = new MaterialObfuscator();

        void EncryptMaterials()
        {
            List<Material> materials = settings.Materials.Where(IsSupportedFormat).ToList();
            var candidates = new List<(Material mat, ShellProtector.MatOption option, Injector injector)>();
            foreach (Material mat in materials)
            {
                if (mat == null)
                    continue;

                settings.MaterialOptions.TryGetValue(mat, out ShellProtector.MatOption option);
                if (option != null && !option.Active)
                {
                    Debug.LogFormat("{0} : Skip", mat.name);
                    continue;
                }

                Injector injector = InjectorFactory.GetInjector(mat.shader);
                if (injector == null)
                {
                    Debug.LogError(mat.shader + " is a unsupported shader! supported type:lilToon, poiyomi");
                    continue;
                }
                if (!CanEncrypt(mat, injector))
                    continue;

                candidates.Add((mat, option, injector));
            }

            string tempLockFolder = null;
            int progress = 0;
            try
            {
                Dictionary<Material, Material> lockedCopies = LockPoiyomiMaterials(candidates, out tempLockFolder);
                foreach (var (mat, option, injector) in candidates)
                {
                    EditorUtility.DisplayProgressBar("Encrypt...", "Encrypt Progress " + ++progress + " of " + candidates.Count, (float)progress / candidates.Count);
                    Material source = lockedCopies.TryGetValue(mat, out Material copy) ? copy : mat;
                    EncryptMaterial(mat, source, option, injector, tempLockFolder);
                    if (!Result.encryptedMaterials.ContainsKey(mat))
                        BuildValidation.EncryptionFailed(Avatar, mat);
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                if (!string.IsNullOrEmpty(tempLockFolder))
                    writer.DeleteAsset(tempLockFolder);
            }
        }

        // Thry's ShaderOptimizer skips in-memory materials (NDMF clones from LightController / SeeThroughHair),
        // sub-assets and material variants. Save a flattened temporary copy on disk so they lock before injection.
        Dictionary<Material, Material> LockPoiyomiMaterials(List<(Material mat, ShellProtector.MatOption option, Injector injector)> candidates, out string tempLockFolder)
        {
            var lockedCopies = new Dictionary<Material, Material>();
            var toLock = new List<Material>();
            tempLockFolder = null;
            int tempIndex = 0;

            foreach (var (mat, _, _) in candidates)
            {
                if (!shaderManager.IsPoiyomi(mat.shader) || shaderManager.IsLockPoiyomi(mat))
                    continue;

                Material target = mat;
                if (NeedsTempAssetForLock(mat))
                {
                    if (tempLockFolder == null)
                        tempLockFolder = OutputPaths.Combine(paths.Mat, "_LockTemp");
                    target = CreateTempLockAsset(mat, tempLockFolder, tempIndex++);
                    lockedCopies[mat] = target;
                }
                else
                {
                    NormalizeAnimatedTags(target);
                }
                toLock.Add(target);
            }

            if (toLock.Count > 0)
            {
                shaderManager.LockShaders(toLock);
                foreach (Material target in toLock)
                    Debug.LogFormat("Lock: {0} - {1}", target.name, AssetDatabase.GetAssetPath(target.shader));
            }

            return lockedCopies;
        }

        static bool NeedsTempAssetForLock(Material mat)
        {
            string path = AssetDatabase.GetAssetPath(mat);
            return string.IsNullOrEmpty(path) || !AssetDatabase.IsMainAsset(mat) || mat.isVariant;
        }

        Material CreateTempLockAsset(Material mat, string tempLockFolder, int index)
        {
            // One folder per copy so the asset name (and Thry's rename suffix for Animated=2) stays mat.name.
            string folder = OutputPaths.Combine(tempLockFolder, index.ToString());
            writer.EnsureFolder(folder);

            Material copy = UnityEngine.Object.Instantiate(mat);
            string copyPath = OutputPaths.Combine(folder, OutputPaths.Sanitize(mat.name) + ".mat");
            writer.CreateAsset(copy, copyPath);
            if (copy.isVariant)
                copy.parent = null;
            if (string.IsNullOrEmpty(copy.GetTag("thry_rename_suffix", false, "")) && !string.IsNullOrEmpty(mat.name))
                copy.SetOverrideTag("thry_rename_suffix", mat.name);
            NormalizeAnimatedTags(copy);
            return copy;
        }

        // Some tools (NyaPPu.LightController) mark animated Poiyomi properties with "true" instead of "1".
        // Thry's lock hash only recognizes "1"/"2", so "true" would collide with a cached non-animated shader.
        static void NormalizeAnimatedTags(Material material)
        {
            var serialized = new SerializedObject(material);
            SerializedProperty tags = serialized.FindProperty("stringTagMap");
            if (tags == null || !tags.isArray)
                return;

            bool changed = false;
            for (int i = 0; i < tags.arraySize; i++)
            {
                SerializedProperty entry = tags.GetArrayElementAtIndex(i);
                string key = entry.FindPropertyRelative("first")?.stringValue;
                SerializedProperty value = entry.FindPropertyRelative("second");
                if (key == null || value == null || !key.EndsWith("Animated", StringComparison.Ordinal))
                    continue;
                if (!string.Equals(value.stringValue, "true", StringComparison.OrdinalIgnoreCase))
                    continue;
                value.stringValue = "1";
                changed = true;
            }
            if (changed)
                serialized.ApplyModifiedPropertiesWithoutUndo();
        }

        void EncryptMaterial(Material mat, Material source, ShellProtector.MatOption option, Injector injector, string tempLockFolder)
        {
            if (shaderManager.IsPoiyomi(source.shader) && !shaderManager.IsLockPoiyomi(source) &&
                source.shader.FindPropertyIndex("_ShaderOptimizerEnabled") >= 0)
            {
                Debug.LogErrorFormat("[ShellProtector] {0}: failed to lock Poiyomi shader ({1}); skipping.", mat.name, source.shader.name);
                return;
            }

            Debug.LogFormat("{0} : Start encrypt...", mat.name);

            Texture2D mainTexture = (Texture2D)source.mainTexture;
            ShaderSecrets secrets = SelectShaderSecrets(source);
            ShaderObfuscation obfuscation = LilToonShaders.GetObfuscation();
            int filter = option != null ? option.Filter : settings.Filter;
            injector.Init(request.Avatar, mainTexture, Result.keyBytes, settings.KeySize, filter, settings.RuntimeDir, encryptor, secrets, obfuscation);

            ProcessedTexture processedTexture;
            Texture2D mipTexture;
            using (timings.Measure("textures"))
            {
                mipTexture = GetMipTexture(mainTexture);

                TextureSettings.SetRWEnableTexture(mainTexture);
                TextureSettings.SetCrunchCompression(mainTexture, false);
                TextureSettings.SetGenerateMipmap(mainTexture, true);

                ProcessedTexture? processed = GenerateEncryptedTexture(mat, mainTexture, secrets);
                if (!processed.HasValue)
                    return;
                processedTexture = processed.Value;
            }

            AuxiliaryTextures auxiliary = GetAuxiliaryTextures(source);
            Shader encryptedShader;
            using (timings.Measure("shaders"))
            {
                encryptedShader = GetEncryptedShader(mat, source, option, injector, processedTexture.Encrypted.Texture1, auxiliary, secrets, obfuscation, tempLockFolder);
                if (encryptedShader == null)
                    return;
            }

            using (timings.Measure("materials"))
            {
                GenerateEncryptedMaterial(mat, source, encryptedShader, option, mipTexture, auxiliary, processedTexture, secrets, obfuscation, injector);
            }
        }

        bool IsSupportedFormat(Material mat)
        {
            if (TextureEncryptManager.IsSupportedFormat(mat))
                return true;
            if (mat.mainTexture != null)
                Debug.LogWarningFormat("{0} : is unsupported format", mat.mainTexture.name);
            return false;
        }

        static bool CanEncrypt(Material mat, Injector injector)
        {
            if (mat.mainTexture == null)
            {
                Debug.LogWarningFormat("{0} : The mainTexture is empty. it will be skip.", mat.name);
                return false;
            }
            if ((mat.mainTexture is Texture2D) == false)
            {
                Debug.LogErrorFormat("MainTexture in {0} is not texture2D", mat.name);
                return false;
            }
            if (!TextureEncryptManager.IsSupportedSize((Texture2D)mat.mainTexture))
            {
                Debug.LogErrorFormat("{0} : The texture size must be a power of 2, up to 4096 for RGB and RGBA and at least 8x4 for DXT!", mat.mainTexture.name);
                return false;
            }
            if (injector.WasInjected(mat.shader))
            {
                Debug.LogWarning(mat.name + ": The shader is already encrypted.");
                return false;
            }
            return true;
        }

        // A Poiyomi copy bakes the secrets of its main texture, so materials sharing a texture share one encryption of it.
        // lilToon materials all use the project's secrets (LilToonShaders).
        ShaderSecrets SelectShaderSecrets(Material mat)
        {
            if (shaderManager.IsLilToon(mat.shader))
                return LilToonShaders.GetSecrets();

            var texture = (Texture2D)mat.mainTexture;
            if (!textureSecrets.TryGetValue(texture, out ShaderSecrets secrets))
            {
                secrets = history.GetTextureSecrets(texture);
                textureSecrets.Add(texture, secrets);
            }
            return secrets;
        }

        public static bool CanReuseShader(Shader shader)
        {
            return EmissionEncryption.SupportsEmission(shader) && BC7Format.SupportsShader(shader) &&
                VertexEncryption.HasProperty(shader) && shader.FindPropertyIndex(ShaderProperties.Noise) >= 0;
        }

        // Reuses the Poiyomi copy injected by an earlier build if it bakes the same options, secrets and obfuscation; lilToon always takes the project's copy.
        Shader GetEncryptedShader(Material mat, Material source, ShellProtector.MatOption option, Injector injector, Texture2D encryptedTexture, AuxiliaryTextures auxiliary, ShaderSecrets secrets, ShaderObfuscation obfuscation, string tempLockFolder)
        {
            int filter = option != null ? option.Filter : settings.Filter;
            string options = EncryptedHistory.GetBakedOptions(filter, auxiliary);
            // A shader locked only for this build is deleted when it ends, so its copy is found by content instead.
            string temporaryKey = IsInsideFolder(AssetDatabase.GetAssetPath(source.shader), tempLockFolder)
                ? EncryptedHistory.GetTemporaryKey(source.shader, string.Join("|", settings.RuntimeDir, options, JsonUtility.ToJson(secrets), JsonUtility.ToJson(obfuscation)))
                : null;
            Shader encryptedShader = null;
            if (temporaryKey != null)
                encryptedShader = history.FindTemporaryCopy(temporaryKey);
            else if (!shaderManager.IsLilToon(source.shader))
                encryptedShader = history.IsEncryptedBefore(source.shader, options, secrets, obfuscation);
            if (CanReuseShader(encryptedShader))
            {
                paths.ClaimShaderFolder(mat, encryptedShader);
                if (temporaryKey != null)
                    history.SaveTemporaryCopy(temporaryKey, encryptedShader, OriginalOf(mat), filter);
                Debug.LogFormat("{0} : reused injected shader {1}", mat.name, AssetDatabase.GetAssetPath(encryptedShader));
                return encryptedShader;
            }

            try
            {
                string shaderDir = writer.ResolveFolderPath(paths.EnsureShaderFolder(writer, mat));
                history.ForgetCopiesIn(shaderDir);
                encryptedShader = injector.Inject(source, OutputPaths.Combine(settings.RuntimeDir, "Shader/Protector.cginc"), shaderDir, encryptedTexture, auxiliary);
                if (encryptedShader == null)
                {
                    Debug.LogErrorFormat("{0}: Injection failed", mat.name);
                    return null;
                }
                if (temporaryKey != null)
                    history.SaveTemporaryCopy(temporaryKey, encryptedShader, OriginalOf(mat), filter);
                else
                    history.Save(source.shader, encryptedShader, secrets, obfuscation, options);
                return encryptedShader;
            }
            catch (UnityException e)
            {
                Debug.LogError(e.Message);
                return null;
            }
        }

        Material OriginalOf(Material mat) => settings.OriginalMaterials.TryGetValue(mat, out Material original) ? original : mat;

        static bool IsInsideFolder(string assetPath, string folderPath)
        {
            if (string.IsNullOrEmpty(assetPath) || string.IsNullOrEmpty(folderPath))
                return false;
            string prefix = OutputPaths.Normalize(folderPath).TrimEnd('/') + "/";
            return OutputPaths.Normalize(assetPath).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        AuxiliaryTextures GetAuxiliaryTextures(Material mat) => AuxiliaryTextures.Of(mat);

        // BC7 decodes every level of the texture's own size, the other formats use a square of the longer side.
        Texture2D GetMipTexture(Texture2D mainTexture)
        {
            bool fullChain = mainTexture.format == TextureFormat.BC7;
            int width = fullChain ? mainTexture.width : Math.Max(mainTexture.width, mainTexture.height);
            int height = fullChain ? mainTexture.height : width;
            if (mipTextures.TryGetValue((width, height, fullChain), out Texture2D mip))
                return mip;

            string fileName = fullChain ? paths.MipTextureName(width, height) : paths.MipTextureName(width);
            mip = TextureEncryptManager.GenerateRefMipmap(width, height, settings.UseSmallMipTexture, fullChain);
            if (mip == null)
                Debug.LogErrorFormat("{0} : Can't generate mip tex{1}x{2}.", fileName, width, height);
            else
                writer.CreateAssetInFolder(mip, paths.Folders.TexGuid, fileName);
            mipTextures[(width, height, fullChain)] = mip;
            return mip;
        }

        ProcessedTexture? GenerateEncryptedTexture(Material mat, Texture2D mainTexture, ShaderSecrets secrets)
        {
            bool processed = Result.processedTextures.TryGetValue(mainTexture, out ProcessedTexture processedTexture);
            if (!processed)
            {
                processedTexture = new ProcessedTexture
                {
                    Encrypted = new EncryptResult(),
                    Fallbacks = new List<Texture2D>(),
                    FallbackOptions = new List<int>(),
                    Nonce = new byte[12]
                };
            }

            // Set the ChaCha nonce: new for each texture, and the texture's own when it was already encrypted.
            if (encryptor is Chacha20 chacha)
            {
                if (!processed)
                {
                    byte[] hashMat = KeyGenerator.GetHash(mat.GetInstanceID());
                    for (int i = 0; i < chacha.Nonce.Length; ++i)
                        chacha.Nonce[i] ^= hashMat[i];
                    Array.Copy(chacha.Nonce, 0, processedTexture.Nonce, 0, processedTexture.Nonce.Length);
                }
                else
                {
                    Array.Copy(processedTexture.Nonce, 0, chacha.Nonce, 0, chacha.Nonce.Length);
                }
            }

            if (processed && !secrets.Matches(processedTexture.Secrets))
                return EncryptForOtherSecrets(mainTexture, processedTexture, secrets);

            if (!processed)
            {
                EncryptResult encryptResult;
                try
                {
                    encryptResult = TextureEncryptManager.EncryptTexture(mainTexture, MeshSecretBinder.MixKey(Result.keyBytes, Result.meshSecret), encryptor, secrets);
                }
                catch (ArgumentException e)
                {
                    Debug.LogErrorFormat("{0} : ArgumentException - {1}", mainTexture.name, e.Message);
                    return null;
                }
                writer.CreateAssetInFolder(encryptResult.Texture1, paths.Folders.TexGuid, paths.EncryptedTextureName(mainTexture, 0));
                if (encryptResult.Texture2 != null)
                    writer.CreateAssetInFolder(encryptResult.Texture2, paths.Folders.TexGuid, paths.EncryptedTextureName(mainTexture, 2));

                processedTexture.Encrypted = encryptResult;
                processedTexture.Secrets = secrets;

                Result.processedTextures.Add(mainTexture, processedTexture);
            }

            return processedTexture;
        }

        // The nonce and fallbacks stay those of the processed texture; only the encrypted textures differ.
        ProcessedTexture? EncryptForOtherSecrets(Texture2D mainTexture, ProcessedTexture processedTexture, ShaderSecrets secrets)
        {
            var key = (mainTexture, secrets.ToDefines());
            if (!Result.otherSecretsTextures.TryGetValue(key, out EncryptResult encryptResult))
            {
                try
                {
                    encryptResult = TextureEncryptManager.EncryptTexture(mainTexture, MeshSecretBinder.MixKey(Result.keyBytes, Result.meshSecret), encryptor, secrets);
                }
                catch (ArgumentException e)
                {
                    Debug.LogErrorFormat("{0} : ArgumentException - {1}", mainTexture.name, e.Message);
                    return null;
                }

                int variant = Result.otherSecretsTextures.Keys.Count(k => k.Item1 == mainTexture) + 1;
                writer.CreateAssetInFolder(encryptResult.Texture1, paths.Folders.TexGuid, paths.EncryptedTextureName(mainTexture, 0, variant));
                if (encryptResult.Texture2 != null)
                    writer.CreateAssetInFolder(encryptResult.Texture2, paths.Folders.TexGuid, paths.EncryptedTextureName(mainTexture, 2, variant));
                Result.otherSecretsTextures.Add(key, encryptResult);
            }

            processedTexture.Encrypted = encryptResult;
            processedTexture.Secrets = secrets;
            return processedTexture;
        }

        Texture2D GenerateFallbackTexture(int fallbackOption, Texture2D mainTexture, ProcessedTexture processedTexture)
        {
            // Safety shaders still sample _MainTex. Keep encrypted data out of the shared preview list.
            if (fallbackOption == (int)ShellProtectorFallback.Noise)
                return processedTexture.Encrypted.Texture1;

            int idx = processedTexture.FallbackOptions.FindIndex(o => o == fallbackOption);
            if (idx != -1)
                return processedTexture.Fallbacks[idx];

            Texture2D fallback;
            if (fallbackOption == (int)ShellProtectorFallback.White)
                fallback = FallbackWhite;
            else if (fallbackOption == (int)ShellProtectorFallback.Black)
                fallback = FallbackBlack;
            else
            {
                fallback = TextureEncryptManager.GenerateFallback(mainTexture, FallbackSize(fallbackOption));
                if (fallback == null)
                    return null;
                writer.CreateAssetInFolder(fallback, paths.Folders.TexGuid, paths.FallbackTextureName(mainTexture));
            }

            processedTexture.Fallbacks.Add(fallback);
            processedTexture.FallbackOptions.Add(fallbackOption);
            return fallback;
        }

        // Options 2 to 7 are 4x4 to 128x128; anything else is 32x32.
        static int FallbackSize(int fallbackOption)
        {
            return fallbackOption >= 2 && fallbackOption <= 7 ? 1 << fallbackOption : 32;
        }

        void GenerateEncryptedMaterial(Material mat, Material source, Shader encryptedShader, ShellProtector.MatOption option, Texture2D mip, AuxiliaryTextures auxiliary, ProcessedTexture processedTexture, ShaderSecrets secrets, ShaderObfuscation obfuscation, Injector injector)
        {
            int fallbackOption = ShellProtector.MatOption.ResolveFallback(option, settings.Fallback);
            bool noise = fallbackOption == (int)ShellProtectorFallback.Noise;
            var mainTexture = (Texture2D)source.mainTexture;
            Texture2D fallback = GenerateFallbackTexture(fallbackOption, mainTexture, processedTexture);
            if (fallback == null)
                Debug.LogErrorFormat("Failed to generate fallback texture: {0}", mainTexture.name);

            MaterialEncryptor materialEncryptor = new MaterialEncryptor(writer, settings.TurnOnAllSafetyFallback, settings.Algorithm, settings.Rounds);
            int emissionMask = option?.EmissionMask ?? 0;
            // Only a locked Poiyomi shader bakes the values into its code; lilToon reads them all from the material.
            MaterialObfuscator obfuscator = settings.ObfuscateMaterials && shaderManager.IsPoiyomi(source.shader) && shaderManager.IsLockPoiyomi(source) ? materialObfuscator : null;
            Material newMat = materialEncryptor.CreateEncryptedMaterial(paths.Folders.MatGuid, paths.EncryptedMaterialName(mat), source, encryptedShader, fallback, mip, auxiliary, processedTexture, Result.keyBytes, 16 - settings.KeySize, encryptor, injector, secrets, FallbackBlack, emissionMask, obfuscator, obfuscation, Result.meshSecret, settings.EncryptVertices, noise);
            Debug.LogFormat("{0} : create encrypted material : {1}", mat.name, AssetDatabase.GetAssetPath(newMat));

            if (!Result.encryptedMaterials.ContainsKey(mat))
                Result.encryptedMaterials.Add(mat, newMat);
            if (settings.RepackUv) Result.atlasSecrets[newMat] = secrets;
            Result.encryptedEmissionMaps.UnionWith(EmissionEncryption.EncryptedMaps(source, emissionMask));
        }
    }
}
#endif
