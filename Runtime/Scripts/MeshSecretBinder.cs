#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;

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
        public static int BindAvatarMeshes(GameObject avatar, HashSet<Material> encryptedMaterials, uint secret, OutputPaths paths, AssetWriter writer, string meshBindProperty = null, bool allowInMemoryInPlace = false)
        {
            if (secret == 0u || avatar == null)
                return 0;
            if ((encryptedMaterials == null || encryptedMaterials.Count == 0) && string.IsNullOrEmpty(meshBindProperty))
                return 0;

            var cloned = new Dictionary<Mesh, Mesh>();
            var bound = new HashSet<Mesh>();
            int updated = 0;

            foreach (SkinnedMeshRenderer renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (renderer.sharedMesh == null || !UsesAny(renderer.sharedMaterials, encryptedMaterials, meshBindProperty))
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
                if (!UsesAny(renderer.sharedMaterials, encryptedMaterials, meshBindProperty))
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

        static bool UsesAny(Material[] materials, HashSet<Material> targets, string meshBindProperty)
        {
            if (materials == null)
                return false;
            foreach (Material m in materials)
            {
                if (m == null)
                    continue;
                if (targets != null && targets.Contains(m))
                    return true;
                // Optimizers (e.g. AAO) clone materials between Transforming and PlatformFinish, breaking reference equality.
                if (!string.IsNullOrEmpty(meshBindProperty) && m.HasProperty(meshBindProperty) && m.GetFloat(meshBindProperty) > 0.5f)
                    return true;
            }
            return false;
        }

        static Mesh ResolveWritableMesh(Mesh source, OutputPaths paths, AssetWriter writer, Dictionary<Mesh, Mesh> cloned, bool allowInMemoryInPlace)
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
