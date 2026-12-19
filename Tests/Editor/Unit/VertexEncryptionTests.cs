#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Shell.Protector.Tests.Unit
{
    public class VertexEncryptionTests
    {
        internal static readonly byte[] KeyBytes = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
        internal const uint MeshSecret = 0x9E3779B9u;

        private readonly List<Object> created = new List<Object>();

        [TearDown]
        public void TearDown()
        {
            foreach (Object o in created)
                Object.DestroyImmediate(o);
            created.Clear();
        }

        // From an independent ChaCha implementation that matches RFC 7539 section 2.3.2.
        [TestCase(0x10000u, 0xe3f6bab7u)]
        [TestCase(0x123456u, 0x1c63f8bau)]
        [TestCase(0xFFFFFFu, 0x9f4b2144u)]
        public void KeyStream_MatchesKnownAnswers(uint seed, uint expected)
        {
            uint[] key = VertexEncryption.MakeKey(KeyBytes, MeshSecret);
            Assert.That(VertexEncryption.KeyStream(key, seed), Is.EqualTo(expected));
        }

        [Test]
        public void KeyStream_WithoutMeshSecret_MatchesKnownAnswer()
        {
            uint[] key = VertexEncryption.MakeKey(KeyBytes, 0u);
            Assert.That(VertexEncryption.KeyStream(key, 0x123456u), Is.EqualTo(0x64e4f398u));
        }

        [Test]
        public void KeyStream_IsWordZeroOfStandardChacha()
        {
            uint[] key = VertexEncryption.MakeKey(KeyBytes, MeshSecret);
            const uint seed = 0x00ABCDEFu;
            var chacha = new Chacha20();
            BitConverter.GetBytes(seed).CopyTo(chacha.Nonce, 0);
            var block = new uint[16];
            chacha.XorKeyStream(block, key);

            Assert.That(VertexEncryption.KeyStream(key, seed), Is.EqualTo(block[0]));
        }

        [Test]
        public void Unpack_GivesTheQuantizedValues()
        {
            uint word = VertexEncryption.Pack(0, 255, 31);
            Assert.That(VertexEncryption.UnpackDisplacement(word), Is.EqualTo(-2048f));
            Assert.That(VertexEncryption.UnpackAngle(word), Is.EqualTo(127f / 256f));

            word = VertexEncryption.Pack(2047, 0, 0);
            Assert.That(VertexEncryption.UnpackDisplacement(word), Is.EqualTo(1023f * Mathf.Pow(2f, -30f)));
            Assert.That(VertexEncryption.UnpackAngle(word), Is.EqualTo(-0.5f));

            word = VertexEncryption.Pack(1024, 128, 17);
            Assert.That(VertexEncryption.UnpackDisplacement(word), Is.EqualTo(0f));
            Assert.That(VertexEncryption.UnpackAngle(word), Is.EqualTo(0f));
        }

        [Test]
        public void EncryptMesh_DecryptsBackForAnyBlendShapeWeights()
        {
            Mesh mesh = Track(CreateSphereMesh(withBlendShapes: true));
            Vector3[] vertices = mesh.vertices;
            Vector3[] normals = mesh.normals;
            Vector4[] tangents = mesh.tangents;
            Frame[] originalFrames = ReadFrames(mesh);

            uint[] key = VertexEncryption.MakeKey(KeyBytes, MeshSecret);
            int encrypted = Encrypt(mesh, AllTrue(mesh.vertexCount), key);
            Assert.That(encrypted, Is.EqualTo(mesh.vertexCount));

            Vector3[] encryptedVertices = mesh.vertices;
            Vector3[] encryptedNormals = mesh.normals;
            Vector4[] encryptedTangents = mesh.tangents;
            Frame[] encryptedFrames = ReadFrames(mesh);
            var data = new List<Vector2>();
            mesh.GetUVs(VertexEncryption.UvChannel, data);
            Assert.That(data.Count, Is.EqualTo(mesh.vertexCount));

            int moved = 0;
            for (int v = 0; v < vertices.Length; ++v)
            {
                if ((encryptedVertices[v] - vertices[v]).magnitude > 1e-4f)
                    moved++;
            }
            Assert.That(moved, Is.GreaterThan(vertices.Length / 2), "Most vertices should move.");

            foreach (float[] weights in new[] { new[] { 0f, 0f }, new[] { 1f, 0f }, new[] { 0.3f, 0.7f }, new[] { 1f, 1f } })
            {
                for (int v = 0; v < vertices.Length; ++v)
                {
                    Blend(originalFrames, weights, v, vertices[v], normals[v], tangents[v], out Vector3 p, out Vector3 n, out Vector4 t);
                    Blend(encryptedFrames, weights, v, encryptedVertices[v], encryptedNormals[v], encryptedTangents[v], out Vector3 ep, out Vector3 en, out Vector4 et);
                    Assert.That(VertexEncryption.Decrypt(key, data[v], ref ep, ref en, ref et), Is.True);
                    AssertClose(p, ep, 1e-5f, "position", v);
                    AssertClose(n, en, 1e-5f, "normal", v);
                    AssertClose(t, et, 1e-5f, "tangent", v);
                    Assert.That(et.w, Is.EqualTo(t.w));
                }
            }
        }

        [Test]
        public void Decrypt_WithWrongKey_DoesNotRestoreTheMesh()
        {
            Mesh mesh = Track(CreateSphereMesh(withBlendShapes: false));
            Vector3[] vertices = mesh.vertices;
            Encrypt(mesh, AllTrue(mesh.vertexCount), VertexEncryption.MakeKey(KeyBytes, MeshSecret));
            Vector3[] encryptedVertices = mesh.vertices;
            Vector3[] encryptedNormals = mesh.normals;
            Vector4[] encryptedTangents = mesh.tangents;
            var data = new List<Vector2>();
            mesh.GetUVs(VertexEncryption.UvChannel, data);

            uint[] wrongKey = VertexEncryption.MakeKey(KeyBytes, MeshSecret ^ 1u);
            int restored = 0;
            for (int v = 0; v < vertices.Length; ++v)
            {
                Vector3 p = encryptedVertices[v], n = encryptedNormals[v];
                Vector4 t = encryptedTangents[v];
                VertexEncryption.Decrypt(wrongKey, data[v], ref p, ref n, ref t);
                if ((p - vertices[v]).magnitude < 1e-5f)
                    restored++;
            }
            Assert.That(restored, Is.LessThan(vertices.Length / 10));
        }

        [Test]
        public void EncryptMesh_DisplacesMirroredVerticesAlike()
        {
            var random = new System.Random(7);
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            for (int i = 0; i < 64; ++i)
            {
                var p = new Vector3((float)random.NextDouble() * 0.3f + 0.01f, (float)random.NextDouble() * 1.5f, (float)random.NextDouble() * 0.4f - 0.2f);
                var n = new Vector3((float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f, (float)random.NextDouble() - 0.5f).normalized;
                vertices.Add(p);
                normals.Add(n);
                vertices.Add(new Vector3(-p.x, p.y, p.z));
                normals.Add(new Vector3(-n.x, n.y, n.z));
            }
            Mesh mesh = Track(new Mesh());
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            var indices = new int[vertices.Count];
            for (int i = 0; i < indices.Length; ++i)
                indices[i] = i;
            mesh.SetIndices(indices, MeshTopology.Points, 0);

            const float amplitude = 0.02f;
            Encrypt(mesh, AllTrue(mesh.vertexCount), VertexEncryption.MakeKey(KeyBytes, MeshSecret), amplitude);
            Vector3[] encrypted = mesh.vertices;
            for (int i = 0; i < vertices.Count; i += 2)
            {
                float right = Vector3.Dot(encrypted[i] - vertices[i], normals[i]);
                float left = Vector3.Dot(encrypted[i + 1] - vertices[i + 1], normals[i + 1]);
                Assert.That(left, Is.EqualTo(right).Within(1e-6f), "pair {0}", i / 2);
                Assert.That(Mathf.Abs(right), Is.LessThanOrEqualTo(amplitude * 1.01f));
            }
        }

        [Test]
        public void EncryptMesh_LeavesOutOfScopeVerticesAndPinsHardEdges()
        {
            Mesh mesh = Track(new Mesh());
            mesh.vertices = new[]
            {
                new Vector3(0.1f, 1.0f, 0.0f),
                new Vector3(0.2f, 1.1f, 0.0f),
                new Vector3(0.3f, 1.2f, 0.1f),
                // Same position as vertex 0 with another normal: a hard edge.
                new Vector3(0.1f, 1.0f, 0.0f),
                new Vector3(0.4f, 1.3f, 0.2f)
            };
            mesh.normals = new[] { Vector3.forward, Vector3.forward, Vector3.forward, Vector3.up, Vector3.forward };
            mesh.SetIndices(new[] { 0, 1, 2, 3, 4 }, MeshTopology.Points, 0);
            Vector3[] vertices = mesh.vertices;

            var scope = new[] { true, true, true, true, false };
            Encrypt(mesh, scope, VertexEncryption.MakeKey(KeyBytes, MeshSecret), 0.05f);

            Vector3[] encrypted = mesh.vertices;
            var data = new List<Vector2>();
            mesh.GetUVs(VertexEncryption.UvChannel, data);
            Assert.That(encrypted[0], Is.EqualTo(vertices[0]));
            Assert.That(encrypted[3], Is.EqualTo(vertices[3]));
            Assert.That(encrypted[4], Is.EqualTo(vertices[4]));
            Assert.That(data[4], Is.EqualTo(Vector2.zero));
            Assert.That(data[0].y, Is.GreaterThanOrEqualTo((float)VertexEncryption.MinSeed));
        }

        private T Track<T>(T o) where T : Object
        {
            created.Add(o);
            return o;
        }

        internal static int Encrypt(Mesh mesh, bool[] scope, uint[] key, float displacement = 0.02f, float angle = 0.4f)
        {
            VertexEncryption.Fields fields = VertexEncryption.Fields.Generate(1.4f, 1234);
            using (var rng = RandomNumberGenerator.Create())
                return VertexEncryption.EncryptMesh(mesh, scope, Matrix4x4.identity, fields, displacement, angle, key, new HashSet<uint>(), rng);
        }

        internal static bool[] AllTrue(int count)
        {
            var scope = new bool[count];
            for (int i = 0; i < count; ++i)
                scope[i] = true;
            return scope;
        }

        // A sphere of radius 0.1 at head height, with tangents along the longitude and two blend shapes that move normals and tangents.
        internal static Mesh CreateSphereMesh(bool withBlendShapes)
        {
            const int rings = 12, segments = 16;
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var tangents = new List<Vector4>();
            var indices = new List<int>();
            for (int r = 0; r < rings; ++r)
            {
                float theta = Mathf.Lerp(0.15f, Mathf.PI - 0.15f, r / (float)(rings - 1));
                for (int s = 0; s < segments; ++s)
                {
                    float phi = 2f * Mathf.PI * s / segments;
                    var n = new Vector3(Mathf.Sin(theta) * Mathf.Cos(phi), Mathf.Cos(theta), Mathf.Sin(theta) * Mathf.Sin(phi));
                    vertices.Add(new Vector3(0f, 1.3f, 0f) + 0.1f * n);
                    normals.Add(n);
                    tangents.Add(new Vector4(-Mathf.Sin(phi), 0f, Mathf.Cos(phi), s % 2 == 0 ? 1f : -1f));
                }
            }
            for (int r = 0; r + 1 < rings; ++r)
            {
                for (int s = 0; s < segments; ++s)
                {
                    int a = r * segments + s, b = r * segments + (s + 1) % segments;
                    int c = a + segments, d = b + segments;
                    indices.AddRange(new[] { a, c, b, b, c, d });
                }
            }

            var mesh = new Mesh();
            mesh.SetVertices(vertices);
            mesh.SetNormals(normals);
            mesh.SetTangents(tangents);
            mesh.SetTriangles(indices, 0);
            if (withBlendShapes)
            {
                for (int shape = 0; shape < 2; ++shape)
                {
                    var dv = new Vector3[vertices.Count];
                    var dn = new Vector3[vertices.Count];
                    var dt = new Vector3[vertices.Count];
                    for (int v = 0; v < vertices.Count; ++v)
                    {
                        float k = Mathf.Sin(v * (shape + 1) * 0.37f);
                        dv[v] = new Vector3(0.01f * k, 0.005f * shape, -0.008f * k);
                        dn[v] = new Vector3(0.2f * k, -0.1f * shape, 0.15f);
                        dt[v] = shape == 0 ? Vector3.zero : new Vector3(-0.05f, 0.1f * k, 0f);
                    }
                    mesh.AddBlendShapeFrame("Shape" + shape, 100f, dv, dn, dt);
                }
            }
            return mesh;
        }

        private struct Frame
        {
            public Vector3[] Vertices;
            public Vector3[] Normals;
            public Vector3[] Tangents;
        }

        private static Frame[] ReadFrames(Mesh mesh)
        {
            var frames = new Frame[mesh.blendShapeCount];
            for (int shape = 0; shape < frames.Length; ++shape)
            {
                var frame = new Frame
                {
                    Vertices = new Vector3[mesh.vertexCount],
                    Normals = new Vector3[mesh.vertexCount],
                    Tangents = new Vector3[mesh.vertexCount]
                };
                mesh.GetBlendShapeFrameVertices(shape, 0, frame.Vertices, frame.Normals, frame.Tangents);
                frames[shape] = frame;
            }
            return frames;
        }

        // How Unity applies blend shapes before skinning.
        private static void Blend(Frame[] frames, float[] weights, int v, Vector3 position, Vector3 normal, Vector4 tangent, out Vector3 p, out Vector3 n, out Vector4 t)
        {
            p = position;
            n = normal;
            Vector3 t3 = tangent;
            for (int shape = 0; shape < frames.Length; ++shape)
            {
                p += weights[shape] * frames[shape].Vertices[v];
                n += weights[shape] * frames[shape].Normals[v];
                t3 += weights[shape] * frames[shape].Tangents[v];
            }
            t = new Vector4(t3.x, t3.y, t3.z, tangent.w);
        }

        private static void AssertClose(Vector4 expected, Vector4 actual, float tolerance, string what, int vertex)
        {
            Vector3 difference = (Vector3)expected - (Vector3)actual;
            Assert.That(difference.magnitude, Is.LessThanOrEqualTo(tolerance), "{0} of vertex {1}: expected {2}, got {3}", what, vertex, expected, actual);
        }
    }
}
#endif
