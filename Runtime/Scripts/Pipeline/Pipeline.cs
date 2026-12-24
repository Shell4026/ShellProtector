#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using Debug = UnityEngine.Debug;

namespace Shell.Protector
{
    // Assets are saved once at the end: everything is created through the AssetDatabase, which imports it right away,
    // so nothing in between needs a save or a refresh.
    public sealed partial class Pipeline
    {
        readonly BuildRequest request;
        readonly BuildSettings settings;
        readonly AssetWriter writer = new AssetWriter();
        readonly AssetManager shaderManager = AssetManager.GetInstance();
        readonly BuildTimings timings = new BuildTimings();

        OutputPaths paths;
        EncryptedHistory history;
        IEncryptor encryptor;
        Texture2D fallbackWhite;
        Texture2D fallbackBlack;
        Texture2D encryptionFallback;

        // A deferred pass continues the result of the build it belongs to.
        public Pipeline(BuildRequest request, BuildSettings settings, BuildResult result = null)
        {
            this.request = request;
            this.settings = settings;
            Result = result ?? new BuildResult();
        }

        public BuildResult Result { get; }

        // The avatar being rewritten: the copy when cloning, otherwise the requested avatar.
        public GameObject Avatar { get; private set; }

        // UV repacking can run on a fresh deferred pipeline without Prepare.
        Texture2D FallbackWhite => LoadFallback(ref fallbackWhite, "white.png");
        Texture2D FallbackBlack => LoadFallback(ref fallbackBlack, "black.png");

        Texture2D LoadFallback(ref Texture2D texture, string fileName)
        {
            if (texture == null)
                texture = AssetDatabase.LoadAssetAtPath<Texture2D>(OutputPaths.Combine(settings.RuntimeDir, fileName));
            return texture;
        }

        // For a slot that has no generated fallback of its own. Loaded on first use, since the avatar steps and the deferred
        // pass also run without Prepare.
        Texture2D EncryptionFallback
        {
            get
            {
                if (encryptionFallback == null)
                {
                    string path = OutputPaths.Combine(settings.RuntimeDir, "encryption_fallback.png");
                    encryptionFallback = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
                    if (encryptionFallback == null)
                        Debug.LogError("[ShellProtector] Can't load " + path);
                }
                return encryptionFallback;
            }
        }

        public BuildResult Run()
        {
            if (request?.Avatar == null)
            {
                Debug.LogError("Can't find avatar descriptor!");
                return Result;
            }

            using (timings.Measure("prepare"))
            {
                if (!Prepare())
                    return Result;
            }

            EncryptMaterials();
            if (settings.DeleteFolders)
                paths.DeleteUnusedShaders(writer, Result.encryptedMaterials.Values.Select(m => m.shader));

            using (timings.Measure("parameters"))
                AddKeyParameters();

            ProcessAvatar();

            using (timings.Measure("save"))
                AssetDatabase.SaveAssets();

            Result.avatar = Avatar;
            if (request.DeferObfuscation) BuildValidation.Encrypted(Avatar, settings, Result);
            Debug.LogFormat("[ShellProtector] Build {0}: {1} materials, {2}", request.Avatar.name, Result.encryptedMaterials.Count, timings);
            return Result;
        }

        bool Prepare()
        {
            GameObject source = request.Avatar;
            var descriptor = source.GetComponent<VRCAvatarDescriptor>();
            if (descriptor == null)
            {
                Debug.LogError(source.name + ": can't find VRCAvatarDescriptor!");
                return false;
            }
            if (descriptor.expressionParameters == null)
            {
                Debug.LogError(source.name + ": can't find expressionParmeters!");
                return false;
            }
            // Only manual encryption needs one here: the NDMF build gets an FX controller from NDMF.
            if (request.Clone && GetFx(source) == null)
            {
                Debug.LogError(source.name + ": can't find the FX animator controller!");
                return false;
            }

            Debug.Log("AssetDir: " + settings.AssetDir);
            CleanOutdatedOutputs();
            SaltRegistry.Register(settings.UserKey.Salt);

            source.SetActive(true);
            Avatar = source;
            if (request.Clone)
            {
                Avatar = DuplicateAvatar(source);
                Debug.Log("Duplicate avatar success.");
            }
            ClearRootController(Avatar);

            // The fixed key bytes are stored in the encrypted materials, so nobody has to remember them and each build picks new ones.
            Result.keyBytes = KeyGenerator.MakeKeyBytes(KeyGenerator.GenerateRandomString(16 - settings.KeySize), settings.UserKey.GetKeyBytes());
            Result.meshSecret = settings.BindMeshSecret ? MeshSecretBinder.GenerateSecret() : 0u;
            //Debug.Log("Key bytes: " + string.Join(", ", Result.keyBytes));

            paths = new OutputPaths(settings.AssetDir, source);
            paths.PrepareFolders(writer, settings.DeleteFolders && AssetDatabase.IsValidFolder(paths.Avatar));
            encryptor = CreateEncryptor(Result.keyBytes);
            history = LoadOrCreateHistory();

            // Without its own animators the copy would edit the original's, so the build stops here and leaves the original as it is.
            if (request.Clone && !DuplicateAnimators())
            {
                Debug.LogError("[ShellProtector] Encryption stopped: the avatar's animators couldn't be copied.");
                UnityEngine.Object.DestroyImmediate(Avatar);
                Avatar = null;
                return false;
            }
            return true;
        }

        // The avatar steps also run on their own (as tests do), without Prepare.
        void EnsureOutputs()
        {
            if (Avatar == null)
                Avatar = request.Avatar;
            if (paths != null)
                return;
            paths = new OutputPaths(settings.AssetDir, request.Avatar);
            paths.PrepareFolders(writer, false);
        }

        // Textures encrypted with an older format version decrypt to noise with the current shader,
        // so drop every previous output (and the history) before this build writes anything.
        void CleanOutdatedOutputs()
        {
            var outdated = AssetDatabase.LoadAssetAtPath<EncryptedHistory>(OutputPaths.HistoryPath(settings.AssetDir));
            if (outdated == null || !outdated.IsOutdatedFormat)
                return;

            Debug.LogWarning("[ShellProtector] Previously encrypted files use an older format and are being deleted.");
            OutputPaths.DeleteGenerated(settings.AssetDir);
        }

        // Keep the Animator for humanoid bones. A controller here makes VRCFury attach a second, unobfuscated FX graph.
        static void ClearRootController(GameObject avatar)
        {
            if (avatar.TryGetComponent<Animator>(out var animator) && animator.runtimeAnimatorController != null)
                animator.runtimeAnimatorController = null;
        }

        static GameObject DuplicateAvatar(GameObject avatar)
        {
            GameObject copy = UnityEngine.Object.Instantiate(avatar);
            if (!avatar.name.Contains("_encrypted"))
                copy.name = avatar.name + "_encrypted";
            return copy;
        }

        IEncryptor CreateEncryptor(byte[] keyBytes)
        {
            if (settings.Algorithm == (int)ShellProtectorAlgorithm.Chacha)
            {
                Chacha20 chacha = new Chacha20();
                byte[] hash = KeyGenerator.GetKeyHash(keyBytes, KeyGenerator.GenerateRandomString(chacha.Nonce.Length));
                Array.Copy(hash, 0, chacha.Nonce, 0, chacha.Nonce.Length);
                return chacha;
            }

            XXTEA xxtea = new XXTEA();
            if (settings.Algorithm == (int)ShellProtectorAlgorithm.XXTEA)
                xxtea.Rounds = settings.Rounds;
            return xxtea;
        }

        EncryptedHistory LoadOrCreateHistory()
        {
            var loaded = AssetDatabase.LoadAssetAtPath<EncryptedHistory>(paths.History());
            if (loaded == null)
            {
                loaded = EncryptedHistory.CreateCurrent();
                writer.CreateAssetInFolder(loaded, paths.Folders.RootGuid, paths.HistoryName());
            }
            loaded.LoadData();
            return loaded;
        }

        void AddKeyParameters()
        {
            var descriptor = Avatar.GetComponent<VRCAvatarDescriptor>();
            descriptor.expressionParameters = ParameterManager.AddKeyParameter(descriptor.expressionParameters, settings.KeySize, settings.SyncSize, settings.UserKey);
            if (settings.EnableBroadcastControl)
                ParameterManager.AddBroadcastControlParameters(descriptor.expressionParameters, settings.SyncSize, settings.UserKey);
            writer.CreateAssetInFolder(descriptor.expressionParameters, paths.Folders.AvatarGuid, paths.ParametersName(descriptor.expressionParameters.name));
        }

        // Seconds per stage, for the build log. A stage measured more than once adds up.
        sealed class BuildTimings
        {
            readonly Stopwatch total = Stopwatch.StartNew();
            readonly List<string> stages = new List<string>();
            readonly Dictionary<string, TimeSpan> elapsed = new Dictionary<string, TimeSpan>();

            public Scope Measure(string stage)
            {
                if (!elapsed.ContainsKey(stage))
                {
                    stages.Add(stage);
                    elapsed.Add(stage, TimeSpan.Zero);
                }
                return new Scope(this, stage);
            }

            public override string ToString()
            {
                return string.Format("{0:F1} s ({1})", total.Elapsed.TotalSeconds, string.Join(", ", stages.Select(s => string.Format("{0} {1:F1}", s, elapsed[s].TotalSeconds))));
            }

            public readonly struct Scope : IDisposable
            {
                readonly BuildTimings owner;
                readonly string stage;
                readonly long start;

                public Scope(BuildTimings owner, string stage)
                {
                    this.owner = owner;
                    this.stage = stage;
                    start = Stopwatch.GetTimestamp();
                }

                public void Dispose()
                {
                    owner.elapsed[stage] += TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency);
                }
            }
        }
    }
}
#endif
