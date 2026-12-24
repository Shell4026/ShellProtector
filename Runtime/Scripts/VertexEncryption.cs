#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.SDK3.Avatars.Components;

namespace Shell.Protector
{
    // Moves the vertices of meshes drawn only with encrypted materials along their normals, and turns their normals and
    // tangents, by smooth fields. Vertex.cginc undoes both once the key is right, so a ripped mesh keeps the distorted shape
    // while a locked avatar still looks roughly like itself. The fields are symmetric left to right, so averaging the two
    // halves of a symmetric avatar doesn't cancel them.
    public static class VertexEncryption
    {
        public const string Property = "_ShellVertex";
        public const int UvChannel = 6;

        // Contract with Vertex.cginc: UV6 = (masked word, seed). The word packs the displacement along the normal (bits 0-10,
        // offset 1024, in steps of 2^(exponent - 30)), the angle the normal and tangent were turned by (bits 11-18, offset
        // 128, in steps of 1/256 radian) and the exponent (bits 19-23). It is XORed with word 0 of a standard ChaCha6 block:
        // key = key bytes ^ mesh secret words with Domain XORed into word 0, counter 1, nonce (seed, 0, 0). It uses neither
        // the shader secrets nor the polymorphic ChaCha: a vertex at a seam between submeshes, or in a slot that a material
        // swap changes, can be drawn by Poiyomi copies with different secrets, and its one UV6 value has to decrypt in each.
        public const uint Domain = 0x56455254u;
        // Unity binds UV0 when a mesh has no UV6, so a seed below 2^16 marks a vertex that isn't encrypted.
        public const uint MinSeed = 1u << 16;
        public const uint MaxSeed = 1u << 24;
        public const float MaxAngle = 0.5f;
        // The displacement at strength 1, as a fraction of the avatar's eye height.
        public const float MaxDisplacement = 0.0125f;
        public const float MinStrength = 0.05f;
        public const float DefaultStrength = 0.2f;
        const int ExponentBias = 30;
        const int MaxExponent = 31;
        const int ChachaRounds = 6;

        static readonly uint[] Constants = { 0x61707865u, 0x3320646eu, 0x79622d32u, 0x6b206574u };

        // PoiyomiInjector declares the property with -1 in a copy where a pass can't undo it. lilToon runs its vertex hook after
        // tessellation, where the vertex data is interpolated, and its FakeShadow shader has no hook.
        public static bool SupportsShader(Shader shader)
        {
            if (shader == null)
                return false;
            int index = shader.FindPropertyIndex(Property);
            if (index < 0 || shader.GetPropertyDefaultFloatValue(index) < 0f)
                return false;
            string name = shader.name;
            return name.IndexOf("/Tessellation/", StringComparison.Ordinal) < 0 && name.IndexOf("FakeShadow", StringComparison.Ordinal) < 0;
        }

        // False for a shader injected before vertex encryption; it has to be injected again.
        public static bool HasProperty(Shader shader)
        {
            return shader != null && shader.FindPropertyIndex(Property) >= 0;
        }

        public static string PoiyomiProperty(bool supported)
        {
            return string.Format("[HideInInspector] {0} (\"SV\", Float) = {1}\n", Property, supported ? "0" : "-1");
        }

        // Optimizers (e.g. AAO) clone materials, so the flag is read from the material rather than compared by reference.
        public static bool Decrypts(Material material)
        {
            return material != null && material.HasProperty(Property) && material.GetFloat(Property) > 0.5f && SupportsShader(material.shader);
        }

        public static uint[] MakeKey(byte[] keyBytes, uint meshSecret)
        {
            uint[] mesh = MeshSecretBinder.ExpandWords(meshSecret);
            var key = new uint[4];
            for (int i = 0; i < 4; ++i)
                key[i] = (keyBytes[i * 4] | ((uint)keyBytes[i * 4 + 1] << 8) | ((uint)keyBytes[i * 4 + 2] << 16) | ((uint)keyBytes[i * 4 + 3] << 24)) ^ mesh[i];
            key[0] ^= Domain;
            return key;
        }

        static uint Rotl(uint x, int n)
        {
            return (x << n) | (x >> (32 - n));
        }

        static void QuarterRound(ref uint a, ref uint b, ref uint c, ref uint d)
        {
            a += b; d = Rotl(d ^ a, 16);
            c += d; b = Rotl(b ^ c, 12);
            a += b; d = Rotl(d ^ a, 8);
            c += d; b = Rotl(b ^ c, 7);
        }

        // Must match ShellVertexKeyStream in Vertex.cginc.
        public static uint KeyStream(uint[] key, uint seed)
        {
            uint x0 = Constants[0], x1 = Constants[1], x2 = Constants[2], x3 = Constants[3];
            uint x4 = key[0], x5 = key[1], x6 = key[2], x7 = key[3];
            uint x8 = key[0], x9 = key[1], x10 = key[2], x11 = key[3];
            uint x12 = 1u, x13 = seed, x14 = 0u, x15 = 0u;
            for (int i = 0; i < ChachaRounds; i += 2)
            {
                QuarterRound(ref x0, ref x4, ref x8, ref x12);
                QuarterRound(ref x1, ref x5, ref x9, ref x13);
                QuarterRound(ref x2, ref x6, ref x10, ref x14);
                QuarterRound(ref x3, ref x7, ref x11, ref x15);
                QuarterRound(ref x0, ref x5, ref x10, ref x15);
                QuarterRound(ref x1, ref x6, ref x11, ref x12);
                QuarterRound(ref x2, ref x7, ref x8, ref x13);
                QuarterRound(ref x3, ref x4, ref x9, ref x14);
            }
            return x0 + Constants[0];
        }

        public static uint Pack(int displacement, int angle, int exponent)
        {
            return (uint)displacement | ((uint)angle << 11) | ((uint)exponent << 19);
        }

        public static float UnpackDisplacement(uint word)
        {
            return ((int)(word & 0x7FFu) - 1024) * Pow2((int)(word >> 19) - ExponentBias);
        }

        public static float UnpackAngle(uint word)
        {
            return ((int)((word >> 11) & 0xFFu) - 128) / 256f;
        }

        // Exact, so the shader and the build agree on the displacement bit for bit.
        static float Pow2(int exponent)
        {
            return BitConverter.Int32BitsToSingle((exponent + 127) << 23);
        }

        // The smallest exponent whose range, 2^(exponent - 20), holds the amplitude.
        static int ExponentFor(float amplitude)
        {
            for (int exponent = 0; exponent < MaxExponent; ++exponent)
            {
                if (Pow2(exponent - ExponentBias + 10) >= amplitude)
                    return exponent;
            }
            return MaxExponent;
        }

        // Taylor polynomials, within 1e-7 for |angle| <= MaxAngle. Vertex.cginc uses the same ones instead of sincos, whose
        // precision the GPU doesn't guarantee.
        public static void CosSin(float angle, out float c, out float s)
        {
            float a2 = angle * angle;
            c = 1f + a2 * (-1f / 2f + a2 * (1f / 24f + a2 * (-1f / 720f)));
            s = angle * (1f + a2 * (-1f / 6f + a2 * (1f / 120f + a2 * (-1f / 5040f))));
        }

        static bool IsWord(float value)
        {
            return value >= 0f && value < MaxSeed && value == Mathf.Floor(value);
        }

        internal static bool IsVertexData(Vector2 data) => IsWord(data.x) && IsWord(data.y) && data.y >= MinSeed;

        // Mirrors ShellDecryptVertex in Vertex.cginc. False where the vertex isn't encrypted.
        public static bool Decrypt(uint[] key, Vector2 data, ref Vector3 position, ref Vector3 normal, ref Vector4 tangent)
        {
            if (!IsVertexData(data))
                return false;
            uint word = (uint)data.x ^ (KeyStream(key, (uint)data.y) & 0xFFFFFFu);
            float displacement = UnpackDisplacement(word);
            CosSin(UnpackAngle(word), out float c, out float s);
            Vector3 t = tangent;
            Vector3 n = c * normal - s * t;
            t = s * normal + c * t;
            normal = n;
            tangent = new Vector4(t.x, t.y, t.z, tangent.w);
            position -= displacement * n;
            return true;
        }

        // Two sums of waves with wavelengths of a few percent of the avatar's size, each term even in x.
        public sealed class Fields
        {
            const int Terms = 24;
            const float MinWavelength = 0.04f;
            const float MaxWavelength = 0.16f;

            readonly Vector4[] displacementWaves;
            readonly float[] displacementAmplitudes;
            readonly float displacementScale;
            readonly Vector4[] angleWaves;
            readonly float[] angleAmplitudes;
            readonly float angleScale;

            Fields(System.Random random, float unit)
            {
                displacementScale = CreateWaves(random, unit, out displacementWaves, out displacementAmplitudes);
                angleScale = CreateWaves(random, unit, out angleWaves, out angleAmplitudes);
            }

            public static Fields Generate(float unit)
            {
                byte[] seed = new byte[4];
                using (var rng = RandomNumberGenerator.Create())
                    rng.GetBytes(seed);
                return new Fields(new System.Random(BitConverter.ToInt32(seed, 0)), unit);
            }

            public static Fields Generate(float unit, int seed)
            {
                return new Fields(new System.Random(seed), unit);
            }

            static float CreateWaves(System.Random random, float unit, out Vector4[] waves, out float[] amplitudes)
            {
                waves = new Vector4[Terms];
                amplitudes = new float[Terms];
                double sumSquares = 0;
                for (int i = 0; i < Terms; ++i)
                {
                    Vector3 direction;
                    do
                        direction = new Vector3((float)(random.NextDouble() * 2 - 1), (float)(random.NextDouble() * 2 - 1), (float)(random.NextDouble() * 2 - 1));
                    while (direction.sqrMagnitude < 0.01f || direction.sqrMagnitude > 1f);
                    float wavelength = unit * Mathf.Lerp(MinWavelength, MaxWavelength, (float)random.NextDouble());
                    Vector3 frequency = direction.normalized * (2f * Mathf.PI / wavelength);
                    waves[i] = new Vector4(frequency.x, frequency.y, frequency.z, (float)(random.NextDouble() * 2 * Math.PI));
                    amplitudes[i] = Mathf.Lerp(0.5f, 1f, (float)random.NextDouble());
                    sumSquares += amplitudes[i] * amplitudes[i];
                }
                // Each term has a variance of a^2 / 4, so this puts the clamp at two standard deviations.
                return (float)(1.0 / Math.Sqrt(sumSquares));
            }

            static float Evaluate(Vector4[] waves, float[] amplitudes, float scale, Vector3 p)
            {
                double sum = 0;
                for (int i = 0; i < waves.Length; ++i)
                {
                    Vector4 w = waves[i];
                    sum += amplitudes[i] * Math.Cos(w.x * p.x) * Math.Cos(w.y * p.y + w.z * p.z + w.w);
                }
                return Mathf.Clamp((float)(sum * scale), -1f, 1f);
            }

            public float Displacement(Vector3 avatarPosition) => Evaluate(displacementWaves, displacementAmplitudes, displacementScale, avatarPosition);
            public float Angle(Vector3 avatarPosition) => Evaluate(angleWaves, angleAmplitudes, angleScale, avatarPosition);
        }

        public static int EncryptAvatarMeshes(GameObject avatar, byte[] keyBytes, uint meshSecret, float strength, OutputPaths paths, AssetWriter writer, bool allowInMemoryInPlace)
        {
            if (avatar == null || keyBytes == null || keyBytes.Length < 16 || strength <= 0f)
                return 0;

            var users = new List<(Renderer renderer, Mesh mesh)>();
            foreach (SkinnedMeshRenderer renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (renderer.sharedMesh != null)
                    users.Add((renderer, renderer.sharedMesh));
            }
            foreach (MeshRenderer renderer in avatar.GetComponentsInChildren<MeshRenderer>(true))
            {
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter != null && filter.sharedMesh != null)
                    users.Add((renderer, filter.sharedMesh));
            }

            // A submesh is encrypted only if every renderer of its mesh draws it with materials that decrypt it, in every
            // material an animation can swap in.
            Dictionary<(GameObject, int), List<Material>> swaps = MeshSecretBinder.CollectMaterialSwaps(avatar);
            var submeshScopes = new Dictionary<Mesh, bool[]>();
            foreach (var (renderer, mesh) in users)
            {
                bool[] submeshes = DecryptingSubmeshes(renderer, mesh, swaps);
                if (submeshScopes.TryGetValue(mesh, out bool[] current))
                {
                    for (int i = 0; i < current.Length; ++i)
                        current[i] &= submeshes[i];
                }
                else
                {
                    submeshScopes.Add(mesh, submeshes);
                }
            }

            float unit = EyeHeight(avatar);
            Fields fields = Fields.Generate(unit);
            uint[] key = MakeKey(keyBytes, meshSecret);
            float displacement = Mathf.Clamp(strength, MinStrength, 1f) * MaxDisplacement * unit;
            float angle = Mathf.Clamp(strength, MinStrength, 1f) * MaxAngle;
            var cloned = new Dictionary<Mesh, Mesh>();
            var encrypted = new HashSet<Mesh>();
            var skipped = new HashSet<Mesh>();
            var seeds = new HashSet<uint>();
            int updated = 0;
            using (var rng = RandomNumberGenerator.Create())
            {
                foreach (var (renderer, mesh) in users)
                {
                    if (!submeshScopes.TryGetValue(mesh, out bool[] submeshes) || Array.IndexOf(submeshes, true) < 0 || skipped.Contains(mesh))
                        continue;
                    if (!cloned.ContainsKey(mesh) && !CanEncrypt(mesh))
                    {
                        skipped.Add(mesh);
                        continue;
                    }
                    Mesh target = MeshSecretBinder.ResolveWritableMesh(mesh, paths, writer, cloned, allowInMemoryInPlace);
                    SetMesh(renderer, target);
                    if (!encrypted.Add(target))
                        continue;
                    bool[] scope = VertexScope(target, submeshes);
                    Matrix4x4 toAvatar = avatar.transform.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
                    if (EncryptMesh(target, scope, toAvatar, fields, displacement, angle, key, seeds, rng) > 0)
                    {
                        EditorUtility.SetDirty(target);
                        updated++;
                    }
                }
            }
            return updated;
        }

        static bool CanEncrypt(Mesh mesh)
        {
            if (!mesh.HasVertexAttribute(VertexAttribute.Normal))
            {
                Debug.LogWarningFormat("[ShellProtector] Mesh '{0}' has no normals, so its vertices aren't encrypted.", mesh.name);
                return false;
            }
            // Something else, like lilToon's ID mask, may read the mesh's own UV6.
            if (mesh.HasVertexAttribute(VertexAttribute.TexCoord6))
            {
                Debug.LogWarningFormat("[ShellProtector] Mesh '{0}' already has UV6, so its vertices aren't encrypted.", mesh.name);
                return false;
            }
            if (!mesh.isReadable)
                Debug.LogWarningFormat("[ShellProtector] Mesh '{0}' is not readable; enable Read/Write on its importer to encrypt its vertices.", mesh.name);
            return true;
        }

        static void SetMesh(Renderer renderer, Mesh mesh)
        {
            if (renderer is SkinnedMeshRenderer skinned)
            {
                if (skinned.sharedMesh != mesh)
                    skinned.sharedMesh = mesh;
            }
            else
            {
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter.sharedMesh != mesh)
                    filter.sharedMesh = mesh;
            }
        }

        static float EyeHeight(GameObject avatar)
        {
            var descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            float height = descriptor != null ? descriptor.ViewPosition.y : 0f;
            return height > 0.1f ? height : 1f;
        }

        static bool[] DecryptingSubmeshes(Renderer renderer, Mesh mesh, Dictionary<(GameObject, int), List<Material>> swaps)
        {
            var result = new bool[mesh.subMeshCount];
            // Cloth simulates the encrypted vertices on the CPU.
            if (renderer.GetComponent<Cloth>() != null || result.Length == 0)
                return result;
            for (int i = 0; i < result.Length; ++i)
                result[i] = true;
            Material[] materials = renderer.sharedMaterials;
            for (int slot = 0; slot < materials.Length; ++slot)
            {
                // Slots past the last submesh draw the last submesh again.
                int submesh = Math.Min(slot, result.Length - 1);
                bool decrypts = Decrypts(materials[slot]);
                if (decrypts && swaps.TryGetValue((renderer.gameObject, slot), out List<Material> swapped))
                    decrypts = swapped.TrueForAll(Decrypts);
                result[submesh] &= decrypts;
            }
            return result;
        }

        // A vertex is encrypted only if every submesh that uses it is.
        static bool[] VertexScope(Mesh mesh, bool[] submeshes)
        {
            var state = new byte[mesh.vertexCount];
            var indices = new List<int>();
            for (int i = 0; i < mesh.subMeshCount && i < submeshes.Length; ++i)
            {
                mesh.GetIndices(indices, i);
                byte flag = submeshes[i] ? (byte)1 : (byte)2;
                foreach (int index in indices)
                {
                    if (state[index] < flag)
                        state[index] = flag;
                }
            }
            var scope = new bool[state.Length];
            for (int i = 0; i < state.Length; ++i)
                scope[i] = state[i] == 1;
            return scope;
        }

        // toAvatar maps mesh space to the avatar's space (x from left to right). displacement is in avatar units, angle in radians.
        // Returns the number of vertices encrypted.
        public static int EncryptMesh(Mesh mesh, bool[] scope, Matrix4x4 toAvatar, Fields fields, float displacement, float angle, uint[] key, HashSet<uint> seeds, RandomNumberGenerator rng)
        {
            int count = mesh.vertexCount;
            if (count == 0 || Array.IndexOf(scope, true) < 0)
                return 0;

            Vector3[] vertices = mesh.vertices;
            Vector3[] normals = mesh.normals;
            bool hasTangents = mesh.HasVertexAttribute(VertexAttribute.Tangent);
            Vector4[] tangents = hasTangents ? mesh.tangents : null;
            bool[] pinned = PinnedVertices(vertices, normals, scope);

            float meshScale = (toAvatar.GetColumn(0).magnitude + toAvatar.GetColumn(1).magnitude + toAvatar.GetColumn(2).magnitude) / 3f;
            float meshDisplacement = meshScale > 1e-6f ? displacement / meshScale : displacement;
            int exponent = ExponentFor(meshDisplacement);
            float step = Pow2(exponent - ExponentBias);
            angle = Mathf.Min(angle, MaxAngle);

            var data = new List<Vector2>(count);
            var offsets = new float[count];
            var cosines = new float[count];
            var sines = new float[count];
            byte[] random = new byte[4];
            int encrypted = 0;
            for (int v = 0; v < count; ++v)
            {
                if (!scope[v])
                {
                    data.Add(Vector2.zero);
                    continue;
                }

                Vector3 avatarPosition = toAvatar.MultiplyPoint3x4(vertices[v]);
                float offset = pinned[v] ? 0f : fields.Displacement(avatarPosition) * meshDisplacement;
                float turn = hasTangents ? fields.Angle(avatarPosition) * angle : 0f;
                int offsetBits = Mathf.Clamp(Mathf.RoundToInt(offset / step) + 1024, 0, 2047);
                int angleBits = Mathf.Clamp(Mathf.RoundToInt(turn * 256f) + 128, 0, 255);
                uint word = Pack(offsetBits, angleBits, exponent);

                uint seed;
                do
                {
                    rng.GetBytes(random);
                    seed = MinSeed + BitConverter.ToUInt32(random, 0) % (MaxSeed - MinSeed);
                }
                while (!seeds.Add(seed));
                data.Add(new Vector2(word ^ (KeyStream(key, seed) & 0xFFFFFFu), seed));

                offset = UnpackDisplacement(word);
                CosSin(UnpackAngle(word), out float c, out float s);
                offsets[v] = offset;
                cosines[v] = c;
                sines[v] = s;

                Vector3 n = normals[v];
                if (hasTangents)
                {
                    Vector4 t4 = tangents[v];
                    Vector3 t = t4;
                    normals[v] = c * n + s * t;
                    t = c * t - s * n;
                    tangents[v] = new Vector4(t.x, t.y, t.z, t4.w);
                }
                vertices[v] += offset * n;
                encrypted++;
            }

            mesh.vertices = vertices;
            mesh.normals = normals;
            if (hasTangents)
                mesh.tangents = tangents;
            mesh.SetUVs(UvChannel, data);
            EncryptBlendShapes(mesh, scope, offsets, cosines, sines);
            return encrypted;
        }

        // A vertex keeps its place where another vertex at the same position stays put or has another normal (a hard edge), so
        // the locked mesh doesn't open there.
        static bool[] PinnedVertices(Vector3[] vertices, Vector3[] normals, bool[] scope)
        {
            var first = new Dictionary<Vector3, int>(vertices.Length);
            var group = new int[vertices.Length];
            var pinnedGroup = new bool[vertices.Length];
            for (int v = 0; v < vertices.Length; ++v)
            {
                if (!first.TryGetValue(vertices[v], out int f))
                {
                    first.Add(vertices[v], v);
                    group[v] = v;
                    continue;
                }
                group[v] = f;
                Vector3 a = normals[v], b = normals[f];
                if (scope[v] != scope[f] || Vector3.Dot(a, b) < 0.9999f * a.magnitude * b.magnitude)
                    pinnedGroup[f] = true;
            }
            var pinned = new bool[vertices.Length];
            for (int v = 0; v < vertices.Length; ++v)
                pinned[v] = pinnedGroup[group[v]];
            return pinned;
        }

        // The deltas turn with their vertex, and each frame's position delta gains offset * normal delta, so that undoing the
        // displacement along the blended normal gives back the blended position for any weights.
        static void EncryptBlendShapes(Mesh mesh, bool[] scope, float[] offsets, float[] cosines, float[] sines)
        {
            int shapeCount = mesh.blendShapeCount;
            if (shapeCount == 0)
                return;
            Mesh source = UnityEngine.Object.Instantiate(mesh);
            try
            {
                mesh.ClearBlendShapes();
                int count = mesh.vertexCount;
                var deltaVertices = new Vector3[count];
                var deltaNormals = new Vector3[count];
                var deltaTangents = new Vector3[count];
                for (int shape = 0; shape < shapeCount; ++shape)
                {
                    string name = source.GetBlendShapeName(shape);
                    int frameCount = source.GetBlendShapeFrameCount(shape);
                    for (int frame = 0; frame < frameCount; ++frame)
                    {
                        source.GetBlendShapeFrameVertices(shape, frame, deltaVertices, deltaNormals, deltaTangents);
                        for (int v = 0; v < count; ++v)
                        {
                            if (!scope[v])
                                continue;
                            Vector3 n = deltaNormals[v];
                            Vector3 t = deltaTangents[v];
                            float c = cosines[v], s = sines[v];
                            deltaVertices[v] += offsets[v] * n;
                            deltaNormals[v] = c * n + s * t;
                            deltaTangents[v] = c * t - s * n;
                        }
                        mesh.AddBlendShapeFrame(name, source.GetBlendShapeFrameWeight(shape, frame), deltaVertices, deltaNormals, deltaTangents);
                    }
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(source);
            }
        }
    }
}
#endif
