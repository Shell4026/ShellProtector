#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using VRC.SDK3.Avatars.ScriptableObjects;

namespace Shell.Protector
{
    public sealed class BuildSettings
    {
        public string AssetDir { get; set; }
        // The package's Runtime folder: shaders, key animations and fallback textures.
        public string RuntimeDir { get; set; }
        public UserKey UserKey { get; set; }
        public string Language { get; set; }
        public int LanguageIndex { get; set; }
        public uint Rounds { get; set; }
        public int Filter { get; set; }
        public int Fallback { get; set; }
        public int Algorithm { get; set; }
        public int KeySize { get; set; }
        public int SyncSize { get; set; }
        public bool EnableBroadcastControl { get; set; }
        // Null installs into the root Expressions Menu.
        public VRCExpressionsMenu BroadcastMenuTarget { get; set; }
        public bool DeleteFolders { get; set; }
        public bool UseSmallMipTexture { get; set; }
        public bool PreserveMMD { get; set; }
        public bool SplitBlendShapes { get; set; }
        public bool TurnOnAllSafetyFallback { get; set; }
        // Poiyomi only: reset the encrypted materials' values that the locked shader doesn't read.
        public bool ObfuscateMaterials { get; set; }
        // Mix a per-build 32-bit secret stored in mesh UV7 into the encryption key. Vertex encryption needs it: without a
        // per-build secret its key is the same on every upload with the same password, so its keystream repeats.
        public bool BindMeshSecret { get => bindMeshSecret || EncryptVertices; set => bindMeshSecret = value; }
        bool bindMeshSecret = true;
        public bool RepackUv { get; set; }
        public bool ReorderVertices { get; set; }
        // Move and turn the vertices of meshes drawn only with encrypted materials (VertexEncryption).
        public bool EncryptVertices { get; set; }
        // 0.05 to 1, see VertexEncryption.MaxDisplacement.
        public float VertexStrength { get; set; } = VertexEncryption.DefaultStrength;
        // Rename the avatar's GameObjects at the end of the NDMF build (HierarchyObfuscator). The manual build skips it.
        public bool ObfuscateHierarchy { get; set; }
        // Rename the parameters the avatar itself writes at the end of the NDMF build (ParameterObfuscator).
        public bool ObfuscateParameters { get; set; }
        // Rename the assets the avatar carries at the end of the NDMF build (AssetNameObfuscator).
        public bool ObfuscateAssets { get; set; }
        // Exact names, or prefixes ending in '*', that ParameterObfuscator keeps.
        public List<string> ParameterExclusions { get; set; } = new List<string>();
        public List<Material> Materials { get; set; } = new List<Material>();
        public Dictionary<Material, ShellProtector.MatOption> MaterialOptions { get; set; } = new Dictionary<Material, ShellProtector.MatOption>();
        // The user's material behind each copy that an earlier build tool put on the avatar (MaterialCopies).
        public Dictionary<Material, Material> OriginalMaterials { get; } = new Dictionary<Material, Material>();
        public List<SkinnedMeshRenderer> ObfuscationRenderers { get; set; } = new List<SkinnedMeshRenderer>();
    }
}
#endif
