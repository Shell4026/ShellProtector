#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEditor;
using UnityEngine.Serialization;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Avatars.ScriptableObjects;
using VRC.SDKBase;

namespace Shell.Protector
{
    // The settings of an avatar's encryption. The build itself is Pipeline.
    public class ShellProtector : MonoBehaviour, IEditorOnly
    {
        const string LegacyOutputDir = "Assets/ShellProtect";
        const string WrongRuntimeOutputDir = "Assets/ShellProtector/Runtime";
        const string DefaultOutputDir = "Assets/ShellProtector/Generated";

        // The whole 16-byte key comes from the user password.
        public const int KeySize = 16;

        // The underscored names are those of 2.6.0 to 2.7.0.
        [FormerlySerializedAs("gameobjectList")]
        [FormerlySerializedAs("_gameObjectList")]
        [SerializeField]
        List<GameObject> gameObjectList = new List<GameObject>();
        [FormerlySerializedAs("_materialList")]
        [SerializeField]
        List<Material> materialList = new List<Material>();
        [FormerlySerializedAs("_obfuscationRenderers")]
        [SerializeField]
        List<SkinnedMeshRenderer> obfuscationRenderers = new List<SkinnedMeshRenderer>();

        string packageAssetDir;

        [FormerlySerializedAs("_assetDir")]
        [SerializeField] string assetDir = DefaultOutputDir;
        [FormerlySerializedAs("pwd")]
        [FormerlySerializedAs("_fixedPassword")]
        [SerializeField] string fixedPassword = "password";
        [FormerlySerializedAs("pwd2")]
        [FormerlySerializedAs("_userPassword")]
        [SerializeField] string userPassword = "pass";
        // Per-avatar salt for UserKey. It stays the same across builds so the OSC app keeps finding it.
        [FormerlySerializedAs("_parameterSalt")]
        [SerializeField] string parameterSalt = "";
        [FormerlySerializedAs("langIdx")]
        [FormerlySerializedAs("_languageIndex")]
        [SerializeField] int languageIndex;
        [FormerlySerializedAs("lang")]
        [FormerlySerializedAs("_language")]
        [SerializeField] string language = "kor";
        [FormerlySerializedAs("_descriptor")]
        [SerializeField] VRCAvatarDescriptor descriptor;

        public string AssetDir { get => assetDir; set => assetDir = value; }
        //public string FixedPassword { get => fixedPassword; set => fixedPassword = value; }
        public string UserPassword { get => userPassword; set => userPassword = value; }
        public string ParameterSalt { get => parameterSalt; set => parameterSalt = value; }
        public int LanguageIndex { get => languageIndex; set => languageIndex = value; }
        public string Language { get => language; set => language = value; }
        public VRCAvatarDescriptor Descriptor { get => descriptor; set => descriptor = value; }
        public int SyncSize { get => syncSize; set => syncSize = value; }
        public bool EnableBroadcastControl { get => enableBroadcastControl; set => enableBroadcastControl = value; }
        public VRCExpressionsMenu BroadcastMenuTarget { get => broadcastMenuTarget; set => broadcastMenuTarget = value; }

        [Serializable]
        public class MatOption
        {
            [FormerlySerializedAs("active")]
            public bool Active = true;
            [FormerlySerializedAs("filter")]
            public int Filter = -1;
            [FormerlySerializedAs("fallback")]
            public int Fallback = -1;
            [FormerlySerializedAs("emissionEnc")]
            public bool EmissionEnc;
            // Explicit opt-in per shader slot. Legacy EmissionEnc is not migrated.
            public int EmissionMask = 0;

            public static int ResolveFallback(MatOption option, int defaultFallback)
            {
                return option != null && option.Fallback >= 0 ? option.Fallback : defaultFallback;
            }
        }
        [Serializable]
        public class MaterialOptionPair
        {
            [FormerlySerializedAs("Material")]
            public Material material;
            [FormerlySerializedAs("Option")]
            public MatOption option;
        }

        [FormerlySerializedAs("_matOptionSaved")]
        [SerializeField]
        List<MaterialOptionPair> matOptionSaved = new List<MaterialOptionPair>();
        public Dictionary<Material, MatOption> materialOptions = new Dictionary<Material, MatOption>();

        [FormerlySerializedAs("_rounds")]
        [SerializeField] uint rounds = 20;
        [FormerlySerializedAs("_filter")]
        [SerializeField] int filter = 1;
        [FormerlySerializedAs("_fallback")]
        [SerializeField] int fallback = 5;
        [FormerlySerializedAs("_algorithm")]
        [SerializeField] int algorithm = 1;
        [FormerlySerializedAs("_syncSize")]
        [SerializeField] int syncSize = 2;
        // Privacy lock and one-shot burst menu for sync speed 2 or 4.
        [SerializeField] bool enableBroadcastControl = true;
        // Null installs into the root Expressions Menu.
        [SerializeField] VRCExpressionsMenu broadcastMenuTarget;
        [FormerlySerializedAs("_deleteFolders")]
        [SerializeField] bool deleteFolders = true;
        [FormerlySerializedAs("bUseSmallMipTexture")]
        [FormerlySerializedAs("_useSmallMipTexture")]
        [SerializeField] bool useSmallMipTexture = true;

        [FormerlySerializedAs("bPreserveMMD")]
        [FormerlySerializedAs("_preserveMmd")]
        [SerializeField] bool preserveMmd = true;
        [SerializeField] bool splitBlendShapes;

        [FormerlySerializedAs("_turnOnAllSafetyFallback")]
        [SerializeField] bool turnOnAllSafetyFallback = true;

        // Resets the values that a locked Poiyomi shader doesn't read on the encrypted materials (MaterialObfuscator).
        [SerializeField] bool obfuscateMaterials = true;
        // Binds texture decryption to a per-build 32-bit secret stored in mesh UV7 (MeshSecretBinder).
        [SerializeField] bool bindMeshSecret = true;
        [SerializeField] bool repackUv = true;
        [SerializeField] bool reorderVertices = true;
        // Moves and turns the vertices of meshes drawn only with encrypted materials (VertexEncryption).
        [SerializeField] bool encryptVertices;
        [Range(VertexEncryption.MinStrength, 1f)]
        [SerializeField] float vertexStrength = VertexEncryption.DefaultStrength;
        // Renames the avatar's GameObjects when it is uploaded (HierarchyObfuscator).
        [SerializeField] bool obfuscateHierarchy = true;
        // Renames the parameters the avatar itself writes when it is uploaded (ParameterObfuscator).
        [SerializeField] bool obfuscateParameters = true;
        // Renames the assets the avatar carries when it is uploaded (AssetNameObfuscator).
        [SerializeField] bool obfuscateAssets = true;
        [SerializeField] List<string> parameterObfuscationExclusions = new List<string>();

        public static readonly string[] FilterStrings = new string[2] { "Point", "Bilinear" };
        public static readonly string[] FallbackStrings = { "white", "black", "4x4", "8x8", "16x16", "32x32", "64x64", "128x128", "Noise" };

        string ResolveOutputAssetDir()
        {
            string normalized = OutputPaths.Normalize(assetDir).TrimEnd('/');
            if (string.IsNullOrEmpty(normalized) || normalized == LegacyOutputDir || normalized == WrongRuntimeOutputDir || normalized == GetRuntimeAssetDir())
                normalized = DefaultOutputDir;

            assetDir = normalized;
            return assetDir;
        }

        public void Init()
        {
            if (descriptor == null)
                return;

            Transform body = descriptor.transform.Find("Body");
            if (body == null)
                return;

            if (!gameObjectList.Contains(body.gameObject))
                gameObjectList.Add(body.gameObject);

            SkinnedMeshRenderer renderer = body.GetComponent<SkinnedMeshRenderer>();
            if (renderer != null && renderer.sharedMesh != null && !obfuscationRenderers.Contains(renderer))
                obfuscationRenderers.Add(renderer);
        }

        public void SyncMatOption()
        {
            foreach (var pair in matOptionSaved)
            {
                if (pair.material != null)
                    materialOptions[pair.material] = pair.option;
            }
        }
        // Selected emission maps of the active materials, read from the saved options so the inspector needs no sync.
        public int CountEncryptedEmissionMaps(out int materialCount)
        {
            int maps = 0;
            materialCount = 0;
            foreach (var pair in matOptionSaved)
            {
                if (pair.material == null || pair.option == null || !pair.option.Active || pair.option.EmissionMask == 0)
                    continue;
                materialCount++;
                for (int mask = pair.option.EmissionMask; mask != 0; mask &= mask - 1)
                    maps++;
            }
            return maps;
        }
        // The targets the next build encrypts, with their saved options (null for a material never shown in the settings).
        public List<(Material material, MatOption option)> GetActiveMaterials()
        {
            var saved = new Dictionary<Material, MatOption>();
            foreach (var pair in matOptionSaved)
            {
                if (pair.material != null)
                    saved[pair.material] = pair.option;
            }

            var active = new List<(Material, MatOption)>();
            foreach (Material material in GetMaterials())
            {
                if (material == null)
                    continue;
                saved.TryGetValue(material, out MatOption option);
                if (option == null || option.Active)
                    active.Add((material, option));
            }
            return active;
        }
        public void SaveMatOption()
        {
            matOptionSaved.Clear();
            foreach (var pair in materialOptions)
            {
                matOptionSaved.Add(new MaterialOptionPair { material = pair.Key, option = pair.Value });
            }
        }

        UserKey userKey;
        string userKeyPassword;

        void Reset()
        {
            EnsureParameterSalt();
            if (descriptor == null)
                descriptor = GetComponentInParent<VRCAvatarDescriptor>(true);
            Init();
        }

        // Returns true if a new salt was generated.
        public bool EnsureParameterSalt()
        {
            if (UserKey.IsValidSalt(parameterSalt))
                return false;
            parameterSalt = UserKey.GenerateSalt();
            if (PrefabUtility.IsPartOfPrefabInstance(this))
                PrefabUtility.RecordPrefabInstancePropertyModifications(this);
            EditorUtility.SetDirty(this);
            return true;
        }
        public GameObject Encrypt(bool isModular = true)
        {
            return Encrypt(useSmallMipTexture, isModular);
        }

        // isModular encrypts the avatar in place, as the NDMF pass on upload does. Otherwise a copy is encrypted and the original is disabled.
        public GameObject Encrypt(bool useSmallMip, bool isModular = true)
        {
            GameObject avatar = Build(useSmallMip, isModular, false, null, out _)?.avatar;
            if (!isModular && avatar != null)
                Selection.activeObject = avatar.GetComponentInChildren<ShellProtectorTester>(true);
            return avatar;
        }

        // The NDMF pass: encrypts the avatar in place like Encrypt(isModular: true), but leaves the blendshapes and the
        // material swaps that later tools add for a later pass. Returns what that pass runs, or null when the build stopped.
        // originalOf leads a copy that an earlier tool made of a material back to that material (MaterialCopies).
        public DeferredPass EncryptWithoutObfuscation(Func<Material, Material> originalOf = null, bool menuInstalled = false)
        {
            BuildResult result = Build(useSmallMipTexture, true, true, originalOf, menuInstalled, out BuildSettings settings);
            return result?.avatar != null ? new DeferredPass(settings, result) : null;
        }

        BuildResult Build(bool useSmallMip, bool isModular, bool deferObfuscation, Func<Material, Material> originalOf, out BuildSettings settings)
        {
            return Build(useSmallMip, isModular, deferObfuscation, originalOf, false, out settings);
        }

        BuildResult Build(bool useSmallMip, bool isModular, bool deferObfuscation, Func<Material, Material> originalOf, bool menuInstalled, out BuildSettings settings)
        {
            settings = null;
            if (descriptor == null)
            {
                Debug.LogError("Can't find avatar descriptor!");
                return null;
            }

            if (EnsureParameterSalt() && isModular)
                Debug.LogWarning("[ShellProtector] The parameter salt was generated during the build, so it changes on every upload. Select the ShellProtector component once to save a salt.");

            settings = CreateSettings();
            if (originalOf != null)
                MaterialCopies.Apply(descriptor.gameObject, originalOf, settings);
            settings.UseSmallMipTexture = useSmallMip;
            return new Pipeline(new BuildRequest(descriptor.gameObject, !isModular, this, deferObfuscation, menuInstalled), settings).Run();
        }

        public BuildSettings CreateSettings()
        {
            SyncMatOption();
            return new BuildSettings
            {
                AssetDir = ResolveOutputAssetDir(),
                RuntimeDir = GetRuntimeAssetDir(),
                UserKey = GetUserKey(),
                Language = language,
                LanguageIndex = languageIndex,
                Rounds = rounds,
                Filter = filter,
                Fallback = fallback,
                Algorithm = algorithm,
                KeySize = KeySize,
                SyncSize = syncSize,
                EnableBroadcastControl = enableBroadcastControl && !ParameterManager.IsOscMultiplexed(syncSize),
                BroadcastMenuTarget = broadcastMenuTarget,
                DeleteFolders = deleteFolders,
                UseSmallMipTexture = useSmallMipTexture,
                PreserveMMD = preserveMmd,
                SplitBlendShapes = splitBlendShapes,
                TurnOnAllSafetyFallback = turnOnAllSafetyFallback,
                ObfuscateMaterials = obfuscateMaterials,
                BindMeshSecret = bindMeshSecret,
                RepackUv = repackUv,
                ReorderVertices = reorderVertices,
                EncryptVertices = encryptVertices,
                VertexStrength = vertexStrength,
                ObfuscateHierarchy = obfuscateHierarchy,
                ObfuscateParameters = obfuscateParameters,
                ObfuscateAssets = obfuscateAssets,
                ParameterExclusions = new List<string>(parameterObfuscationExclusions ?? new List<string>()),
                Materials = GetMaterials(),
                MaterialOptions = new Dictionary<Material, MatOption>(materialOptions),
                ObfuscationRenderers = new List<SkinnedMeshRenderer>(obfuscationRenderers)
            };
        }
        public void CleanEncrypted()
        {
            OutputPaths.DeleteGenerated(ResolveOutputAssetDir());
        }

        public void ResetMaterialOptions()
        {
            matOptionSaved.Clear();
            materialOptions.Clear();
        }

        // The injected copy of the material's shader that the next build reuses, if any.
        public Shader FindInjectedShader(Material material, int filter)
        {
            var history = AssetDatabase.LoadAssetAtPath<EncryptedHistory>(OutputPaths.HistoryPath(ResolveOutputAssetDir()));
            if (history == null)
                return null;
            history.LoadData();
            string options = EncryptedHistory.GetBakedOptions(filter, AuxiliaryTextures.Of(material));
            Shader injected = history.IsEncryptedBefore(material.shader, options);
            return injected != null ? injected : history.FindTemporaryCopy(material, options);
        }
        // PBKDF2 is slow on purpose, so the result is reused until the inputs change.
        public UserKey GetUserKey()
        {
            EnsureParameterSalt();
            if (userKey == null || userKeyPassword != userPassword || userKey.Salt != parameterSalt || userKey.Length != KeySize)
            {
                userKey = UserKey.Derive(userPassword, parameterSalt, KeySize);
                userKeyPassword = userPassword;
            }
            return userKey;
        }
        public byte[] GetKeyBytes()
        {
            return KeyGenerator.MakeKeyBytes(fixedPassword, GetUserKey().GetKeyBytes());
        }
        public VRCExpressionParameters GetParameter()
        {
            var av3 = descriptor;
            if (av3 == null)
                return null;
            return av3.expressionParameters;
        }
        public int GetEncryptedFoldersCount()
        {
            return OutputPaths.CountGeneratedFolders(ResolveOutputAssetDir());
        }
        public int GetDefaultFilter()
        {
            return filter;
        }
        public int GetDefaultFallback()
        {
            return fallback;
        }
        public static int GetRequiredSwitchCount(int keyLength, int syncSize)
        {
            keyLength /= syncSize;
            return Mathf.CeilToInt(Mathf.Log(keyLength, 2));
        }

        public List<Material> GetMaterials()
        {
            List<Material> materials = new List<Material>();
            foreach (GameObject g in gameObjectList)
            {
                if (g == null)
                    continue;

                var meshRenderers = g.GetComponentsInChildren<MeshRenderer>(true);
                foreach (var meshRenderer in meshRenderers)
                {
                    foreach (var material in meshRenderer.sharedMaterials)
                    {
                        if (material != null)
                        {
                            materials.Add(material);
                        }
                    }
                }

                var skinnedMeshRenderers = g.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                foreach (var skinnedMeshRenderer in skinnedMeshRenderers)
                {
                    foreach (var material in skinnedMeshRenderer.sharedMaterials)
                    {
                        if (material != null)
                        {
                            materials.Add(material);
                        }
                    }
                }
            }

            return materials.Concat(materialList).Distinct().ToList();
        }
        string GetPackageAssetDir()
        {
            if (!string.IsNullOrEmpty(packageAssetDir))
                return packageAssetDir;

            MonoScript monoScript = MonoScript.FromMonoBehaviour(this);
            string scriptPath = AssetDatabase.GetAssetPath(monoScript);
            packageAssetDir = OutputPaths.Normalize(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(scriptPath))));
            return packageAssetDir;
        }

        string GetRuntimeAssetDir()
        {
            return OutputPaths.Combine(GetPackageAssetDir(), "Runtime");
        }
    }
}
#endif
