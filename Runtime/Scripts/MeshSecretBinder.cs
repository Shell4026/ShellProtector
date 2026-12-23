#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

#if MODULAR_AVATAR
using nadena.dev.modular_avatar.core;
#endif

namespace Shell.Protector
{
    // Binds texture decryption to a per-build 32-bit secret stored in mesh UV7 (TEXCOORD7).
    // Without the avatar's mesh UV7 data, offline decryptors and plain-quad shader bakers derive the wrong key.
    public static class MeshSecretBinder
    {
        public const int UvChannel = 7;

        public static uint GenerateSecret()
        {
            byte[] bytes = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
            {
                uint value;
                do
                {
                    rng.GetBytes(bytes);
                    value = BitConverter.ToUInt32(bytes, 0);
                }
                // Avoid 0 and 1 in both halves so Unity's UV0 (0..1) fallback on meshes without UV7 can never collide.
                while ((value & 0xFFFFu) <= 1u || (value >> 16) <= 1u);
                return value;
            }
        }

        // Split into two 16-bit unsigned integers so IEEE-754 float represents both components with zero precision loss.
        public static Vector2 EncodeUv(uint secret)
        {
            return new Vector2(secret & 0xFFFFu, secret >> 16);
        }

        public static uint DecodeUv(Vector2 uv)
        {
            uint lo = (uint)Mathf.RoundToInt(uv.x) & 0xFFFFu;
            uint hi = (uint)Mathf.RoundToInt(uv.y) & 0xFFFFu;
            return lo | (hi << 16);
        }

        // Must match ShellMeshKeyWords() in Protector.cginc. Returns zeros when secret is 0 (no-op).
        public static uint[] ExpandWords(uint secret)
        {
            if (secret == 0u)
                return new uint[4];
            return new[]
            {
                secret,
                (secret << 7) | (secret >> 25),
                (secret << 13) | (secret >> 19),
                (secret << 21) | (secret >> 11)
            };
        }

        public static byte[] MixKey(byte[] key, uint secret)
        {
            byte[] mixed = (byte[])key.Clone();
            if (secret == 0u)
                return mixed;

            uint[] words = ExpandWords(secret);
            for (int i = 0; i < mixed.Length && i < 16; ++i)
                mixed[i] ^= (byte)(words[i >> 2] >> ((i & 3) * 8));
            return mixed;
        }

        public static void ApplyToMesh(Mesh mesh, uint secret)
        {
            if (mesh == null || secret == 0u)
                return;
            Vector2 uv = EncodeUv(secret);
            var uvs = new List<Vector2>(mesh.vertexCount);
            for (int i = 0; i < mesh.vertexCount; ++i)
                uvs.Add(uv);
            mesh.SetUVs(UvChannel, uvs);
        }

        public static uint ReadFromMesh(Mesh mesh)
        {
            if (mesh == null || mesh.vertexCount == 0)
                return 0u;
            var uvs = new List<Vector2>();
            mesh.GetUVs(UvChannel, uvs);
            return uvs.Count > 0 ? DecodeUv(uvs[0]) : 0u;
        }

        // Writes UV7 onto every mesh using an encrypted material. Meshes already owned by this build's Mesh output folder
        // or in-memory NDMF/optimizer meshes are updated in place; original project meshes are cloned so source assets stay untouched.
        public static int BindAvatarMeshes(GameObject avatar, HashSet<Material> encryptedMaterials, uint secret, OutputPaths paths, AssetWriter writer, string meshBindProperty = null, bool allowInMemoryInPlace = false, IEnumerable<GameObject> extraTargets = null)
        {
            if (secret == 0u || avatar == null)
                return 0;
            if ((encryptedMaterials == null || encryptedMaterials.Count == 0) && string.IsNullOrEmpty(meshBindProperty))
                return 0;

            var cloned = new Dictionary<Mesh, Mesh>();
            var bound = new HashSet<Mesh>();
            HashSet<GameObject> animatedTargets = CollectAnimatedEncryptedTargets(avatar, encryptedMaterials, meshBindProperty);
            if (extraTargets != null)
                animatedTargets.UnionWith(extraTargets);
            int updated = 0;

            foreach (SkinnedMeshRenderer renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (renderer.sharedMesh == null || (!UsesAny(renderer.sharedMaterials, encryptedMaterials, meshBindProperty) && !animatedTargets.Contains(renderer.gameObject)))
                    continue;
                Mesh target = ResolveWritableMesh(renderer.sharedMesh, paths, writer, cloned, allowInMemoryInPlace);
                if (target != renderer.sharedMesh)
                    renderer.sharedMesh = target;
                if (bound.Add(target))
                {
                    if (!target.isReadable)
                        Debug.LogWarningFormat("[ShellProtector] Mesh '{0}' is not readable; enable Read/Write on its importer to bind UV7 secret.", target.name);
                    ApplyToMesh(target, secret);
                    EditorUtility.SetDirty(target);
                    updated++;
                }
            }

            foreach (MeshRenderer renderer in avatar.GetComponentsInChildren<MeshRenderer>(true))
            {
                if (!UsesAny(renderer.sharedMaterials, encryptedMaterials, meshBindProperty) && !animatedTargets.Contains(renderer.gameObject))
                    continue;
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null)
                    continue;
                Mesh target = ResolveWritableMesh(filter.sharedMesh, paths, writer, cloned, allowInMemoryInPlace);
                if (target != filter.sharedMesh)
                    filter.sharedMesh = target;
                if (bound.Add(target))
                {
                    if (!target.isReadable)
                        Debug.LogWarningFormat("[ShellProtector] Mesh '{0}' is not readable; enable Read/Write on its importer to bind UV7 secret.", target.name);
                    ApplyToMesh(target, secret);
                    EditorUtility.SetDirty(target);
                    updated++;
                }
            }

            return updated;
        }

        static bool IsEncryptedMaterial(Material m, HashSet<Material> targets, string meshBindProperty)
        {
            if (m == null)
                return false;
            if (targets != null && targets.Contains(m))
                return true;
            // Optimizers (e.g. AAO) clone materials between Transforming and PlatformFinish, breaking reference equality.
            return !string.IsNullOrEmpty(meshBindProperty) && m.HasProperty(meshBindProperty) && m.GetFloat(meshBindProperty) > 0.5f;
        }

        static bool UsesAny(Material[] materials, HashSet<Material> targets, string meshBindProperty)
        {
            if (materials == null)
                return false;
            foreach (Material m in materials)
            {
                if (IsEncryptedMaterial(m, targets, meshBindProperty))
                    return true;
            }
            return false;
        }

        // Meshes that only receive an encrypted material through an animation swap also need UV7 and key animations.
        internal static HashSet<GameObject> CollectAnimatedEncryptedTargets(GameObject avatar, HashSet<Material> targets, string meshBindProperty)
        {
            var result = new HashSet<GameObject>();
            foreach (var swap in CollectMaterialSwaps(avatar))
            {
                if (swap.Value.Exists(m => IsEncryptedMaterial(m, targets, meshBindProperty)))
                    result.Add(swap.Key.target);
            }
            return result;
        }

        // The materials the avatar's animations put into each renderer slot, keyed by the renderer's GameObject and the slot index.
        internal static Dictionary<(GameObject target, int slot), List<Material>> CollectMaterialSwaps(GameObject avatar)
        {
            const string slotPrefix = "m_Materials.Array.data[";
            var result = new Dictionary<(GameObject target, int slot), List<Material>>();
            foreach (AnimationClip clip in CollectAvatarClips(avatar))
            {
                foreach (EditorCurveBinding binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    if (!typeof(Renderer).IsAssignableFrom(binding.type) || !binding.propertyName.StartsWith(slotPrefix, StringComparison.Ordinal))
                        continue;
                    int end = binding.propertyName.IndexOf(']', slotPrefix.Length);
                    if (end < 0 || !int.TryParse(binding.propertyName.Substring(slotPrefix.Length, end - slotPrefix.Length), out int slot))
                        continue;
                    ObjectReferenceKeyframe[] keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                    if (keys == null)
                        continue;
                    Transform targetTransform = string.IsNullOrEmpty(binding.path) ? avatar.transform : avatar.transform.Find(binding.path);
                    if (targetTransform == null)
                        continue;
                    var key = (targetTransform.gameObject, slot);
                    if (!result.TryGetValue(key, out List<Material> materials))
                    {
                        materials = new List<Material>();
                        result.Add(key, materials);
                    }
                    foreach (ObjectReferenceKeyframe keyframe in keys)
                        materials.Add(keyframe.value as Material);
                }
            }
            return result;
        }

        internal static HashSet<AnimationClip> CollectAvatarClips(GameObject avatar)
        {
            var clips = new HashSet<AnimationClip>();
            var controllers = new HashSet<AnimatorController>();

            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            if (descriptor != null)
            {
                var layers = (descriptor.baseAnimationLayers ?? Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>())
                    .Concat(descriptor.specialAnimationLayers ?? Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>());
                foreach (var layer in layers)
                {
                    if (layer.animatorController is AnimatorController ac)
                        controllers.Add(ac);
                }
            }
#if MODULAR_AVATAR
            foreach (var merge in avatar.GetComponentsInChildren<ModularAvatarMergeAnimator>(true))
            {
                if (merge.animator is AnimatorController ac)
                    controllers.Add(ac);
            }
#endif
            foreach (AnimatorController controller in controllers)
                clips.UnionWith(AnimatorManager.CollectClips(controller));
            return clips;
        }

        internal static Mesh ResolveWritableMesh(Mesh source, OutputPaths paths, AssetWriter writer, Dictionary<Mesh, Mesh> cloned, bool allowInMemoryInPlace)
        {
            if (cloned.TryGetValue(source, out Mesh existing))
                return existing;

            string assetPath = OutputPaths.Normalize(AssetDatabase.GetAssetPath(source));
            if ((allowInMemoryInPlace && string.IsNullOrEmpty(assetPath)) ||
                assetPath.StartsWith("Packages/nadena.dev.ndmf/", StringComparison.OrdinalIgnoreCase) ||
                (paths != null && assetPath.StartsWith(paths.Mesh + "/", StringComparison.OrdinalIgnoreCase)))
            {
                cloned[source] = source;
                return source;
            }

            Mesh copy = UnityEngine.Object.Instantiate(source);
            copy.name = source.name;
            if (!allowInMemoryInPlace && paths != null && writer != null && paths.Folders != null)
                writer.CreateAssetInFolder(copy, paths.Folders.MeshGuid, paths.MeshAssetName(source));
            cloned[source] = copy;
            return copy;
        }
    }
}
#endif
