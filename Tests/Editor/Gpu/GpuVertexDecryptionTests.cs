#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Shell.Protector.Tests.Unit;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Shell.Protector.Tests.Gpu
{
    // Encrypts a mesh on the CPU and checks that Vertex.cginc restores it on the GPU.
    public class GpuVertexDecryptionTests
    {
        private const uint HashMagic = 0x2468ACE1u;
        private const int TargetWidth = 64;
        private readonly List<Object> created = new List<Object>();
        private Material material;

        [SetUp]
        public void SetUp()
        {
            Shader shader = Shader.Find("Hidden/GpuVertexDecryptTest");
            Assert.That(shader, Is.Not.Null, "GPU vertex decrypt test shader was not imported.");
            Assert.That(shader.isSupported, Is.True, "GPU vertex decrypt test shader is not supported or failed to compile.");
            material = Track(new Material(shader));

            byte[] keyBytes = VertexEncryptionTests.KeyBytes;
            for (int i = 0; i < 16; ++i)
                material.SetFloat("_Key" + i, keyBytes[i]);
            material.SetInteger("_HashMagic", unchecked((int)HashMagic));
            material.SetInteger("_PasswordHash", unchecked((int)KeyGenerator.SimpleHash(MeshSecretBinder.MixKey(keyBytes, VertexEncryptionTests.MeshSecret), HashMagic)));
            material.SetFloat("_ShellMeshBind", 1f);
            material.SetFloat(VertexEncryption.Property, 1f);
        }

        [TearDown]
        public void TearDown()
        {
            foreach (Object o in created)
                Object.DestroyImmediate(o);
            created.Clear();
        }

        [Test]
        public void Shader_RestoresTheEncryptedMesh()
        {
            Mesh mesh = Track(VertexEncryptionTests.CreateSphereMesh(false));
            Vector3[] vertices = mesh.vertices;
            Vector3[] normals = mesh.normals;
            Vector4[] tangents = mesh.tangents;
            Encrypt(mesh);
            Assert.That(MaxDistance(vertices, mesh.vertices.Select(v => (Vector4)v).ToArray()), Is.GreaterThan(1e-3f), "The mesh should be encrypted.");

            AssertClose(vertices.Select(v => (Vector4)v).ToArray(), Render(mesh, 0), 1e-5f, "position");
            AssertClose(normals.Select(n => (Vector4)n).ToArray(), Render(mesh, 1), 1e-5f, "normal");
            AssertClose(tangents, Render(mesh, 2), 1e-5f, "tangent");
        }

        [TestCase(0)]
        [TestCase(1)]
        public void Shader_WhileLocked_KeepsTheEncryptedMesh(int noise)
        {
            material.SetInteger(ShaderProperties.Noise, noise);
            Mesh mesh = Track(VertexEncryptionTests.CreateSphereMesh(false));
            Encrypt(mesh);
            material.SetInteger("_PasswordHash", material.GetInteger("_PasswordHash") ^ 1);

            AssertClose(mesh.vertices.Select(v => (Vector4)v).ToArray(), Render(mesh, 0), 1e-6f, "position");
            AssertClose(mesh.normals.Select(n => (Vector4)n).ToArray(), Render(mesh, 1), 1e-6f, "normal");
        }

        [Test]
        public void Shader_WithTheFlagOff_LeavesTheMesh()
        {
            Mesh mesh = Track(VertexEncryptionTests.CreateSphereMesh(false));
            Encrypt(mesh);
            material.SetFloat(VertexEncryption.Property, 0f);

            AssertClose(mesh.vertices.Select(v => (Vector4)v).ToArray(), Render(mesh, 0), 1e-6f, "position");
        }

        private static void Encrypt(Mesh mesh)
        {
            uint[] key = VertexEncryption.MakeKey(VertexEncryptionTests.KeyBytes, VertexEncryptionTests.MeshSecret);
            VertexEncryptionTests.Encrypt(mesh, VertexEncryptionTests.AllTrue(mesh.vertexCount), key);
            MeshSecretBinder.ApplyToMesh(mesh, VertexEncryptionTests.MeshSecret);
        }

        // Draws the mesh as points, one pixel per vertex, and reads back the shader's position, normal or tangent per vertex.
        private Vector4[] Render(Mesh mesh, int output)
        {
            int count = mesh.vertexCount;
            int height = (count + TargetWidth - 1) / TargetWidth;
            Mesh points = Track(Object.Instantiate(mesh));
            points.SetUVs(0, Enumerable.Range(0, count).Select(i => new Vector2(i, 0f)).ToList());
            points.subMeshCount = 1;
            points.SetIndices(Enumerable.Range(0, count).ToArray(), MeshTopology.Points, 0);

            material.SetInteger("_Output", output);
            material.SetInteger("_TargetWidth", TargetWidth);
            material.SetInteger("_TargetHeight", height);

            var target = new RenderTexture(TargetWidth, height, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            target.filterMode = FilterMode.Point;
            target.Create();
            var readback = new Texture2D(TargetWidth, height, TextureFormat.RGBAFloat, false, true);
            RenderTexture previous = RenderTexture.active;
            try
            {
                Graphics.SetRenderTarget(target);
                GL.Clear(true, true, new Color(0f, 0f, 0f, -1f));
                Assert.That(material.SetPass(0), Is.True);
                Graphics.DrawMeshNow(points, Matrix4x4.identity);
                RenderTexture.active = target;
                readback.ReadPixels(new Rect(0, 0, TargetWidth, height), 0, 0);
                readback.Apply(false, false);

                var result = new Vector4[count];
                var found = new bool[count];
                foreach (Color pixel in readback.GetPixels())
                {
                    int index = Mathf.RoundToInt(pixel.a);
                    if (pixel.a < 0f || index >= count)
                        continue;
                    result[index] = new Vector4(pixel.r, pixel.g, pixel.b, 0f);
                    found[index] = true;
                }
                Assert.That(found.Count(f => f), Is.EqualTo(count), "Every vertex should be drawn to its own pixel.");
                return result;
            }
            finally
            {
                RenderTexture.active = previous;
                target.Release();
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(readback);
            }
        }

        private static float MaxDistance(Vector3[] expected, Vector4[] actual)
        {
            float max = 0f;
            for (int i = 0; i < expected.Length; ++i)
                max = Mathf.Max(max, (expected[i] - (Vector3)actual[i]).magnitude);
            return max;
        }

        private static void AssertClose(Vector4[] expected, Vector4[] actual, float tolerance, string what)
        {
            Assert.That(actual.Length, Is.EqualTo(expected.Length));
            for (int i = 0; i < expected.Length; ++i)
            {
                float distance = ((Vector3)expected[i] - (Vector3)actual[i]).magnitude;
                Assert.That(distance, Is.LessThanOrEqualTo(tolerance), "{0} of vertex {1}: expected {2}, got {3}", what, i, (Vector3)expected[i], (Vector3)actual[i]);
            }
        }

        private T Track<T>(T o) where T : Object
        {
            created.Add(o);
            return o;
        }
    }
}
#endif
