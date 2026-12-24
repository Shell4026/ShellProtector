#if UNITY_EDITOR
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Shell.Protector.Tests.Unit
{
    public class VertexReorderTests
    {
        Mesh source, result;

        [TearDown]
        public void Cleanup()
        {
            if (result != null) Object.DestroyImmediate(result);
            if (source != null) Object.DestroyImmediate(source);
        }

        [TestCase(IndexFormat.UInt16)]
        [TestCase(IndexFormat.UInt32)]
        public void KeepsDrawOrderRangesAndFetchGroups(IndexFormat format)
        {
            const int count = 65536 + 768;
            source = new Mesh { indexFormat = format };
            var vertices = Enumerable.Range(0, count).Select(i => new Vector3(i, i % 7, 0)).ToArray();
            source.vertices = vertices;
            source.subMeshCount = 3;
            source.SetIndices(new[] { 0, 7, 16, 16, 7, 511 }, MeshTopology.Triangles, 0);
            source.SetIndices(new[] { 0, 1, 2, 255 }, MeshTopology.LineStrip, 1, true, 256);
            source.SetIndices(Enumerable.Range(0, 768).ToArray(), MeshTopology.Triangles, 2, true, 65536);
            result = VertexReorder.CreateMesh(source);
            var order = result.vertices.Select(p => (int)p.x).ToArray();
            CollectionAssert.AreEqual(vertices, source.vertices);
            Assert.AreEqual(format, result.indexFormat);
            Assert.AreEqual(source.bounds, result.bounds);
            Assert.AreEqual(source.subMeshCount, result.subMeshCount);
            CollectionAssert.AreEqual(Enumerable.Range(0, count), order.OrderBy(i => i));
            for (int i = 0; i < source.subMeshCount; i++)
            {
                Assert.AreEqual(source.GetSubMesh(i), result.GetSubMesh(i));
                CollectionAssert.AreEqual(source.GetIndices(i), result.GetIndices(i).Select(v => order[v]));
            }
            for (int i = 0; i < count; ++i)
            {
                Assert.AreNotEqual(i, order[i]);
                Assert.AreEqual(order[i & ~7] / 8, order[i] / 8);
            }
        }

        [Test]
        public void PreservesSeparatePackedStreams()
        {
            source = new Mesh();
            source.SetVertexBufferParams(4,
                new VertexAttributeDescriptor(VertexAttribute.Position),
                new VertexAttributeDescriptor(VertexAttribute.Color, VertexAttributeFormat.UNorm8, 4, 1),
                new VertexAttributeDescriptor(VertexAttribute.TexCoord3, VertexAttributeFormat.Float16, 2, 2));
            var vertices = new[] { Vector3.zero, Vector3.up, Vector3.right, Vector3.one };
            var colors = new uint[] { 0xff000000, 0xff0000ff, 0xff00ff00, 0xffff0000 };
            var uvs = new uint[] { 0, 0x3c000000, 0x3c00, 0x3c003c00 };
            source.SetVertexBufferData(vertices, 0, 0, 4);
            source.SetVertexBufferData(colors, 0, 0, 4, 1);
            source.SetVertexBufferData(uvs, 0, 0, 4, 2);
            source.triangles = new[] { 0, 1, 2, 1, 3, 2 };
            result = VertexReorder.CreateMesh(source);
            CollectionAssert.AreEqual(source.GetVertexAttributes(), result.GetVertexAttributes());
            using var data = Mesh.AcquireReadOnlyMeshData(result);
            var order = result.vertices.Select(p => System.Array.IndexOf(vertices, p)).ToArray();
            CollectionAssert.AreEqual(order.Select(i => colors[i]), data[0].GetVertexData<uint>(1).ToArray());
            CollectionAssert.AreEqual(order.Select(i => uvs[i]), data[0].GetVertexData<uint>(2).ToArray());
        }

        [TestCase(1)]
        [TestCase(5)]
        public void KeepsSkinningPackedColorsUvsAndAllShapeFrames(int maxInfluences)
        {
            const int count = 15;
            var vertices = Enumerable.Range(0, count).Select(i => new Vector3(i, i + 1, i + 2)).ToArray();
            source = new Mesh { vertices = vertices, triangles = Enumerable.Range(0, count).ToArray() };
            source.normals = vertices.Select(v => v.normalized).ToArray();
            source.tangents = vertices.Select(v => new Vector4(v.z, v.x, v.y, -1)).ToArray();
            source.colors32 = vertices.Select(v => new Color32(255, 20, (byte)v.x, 150)).ToArray();
            source.SetUVs(0, vertices.Select(v => (Vector2)v).ToList());
            source.SetUVs(4, vertices.ToList());
            source.SetUVs(7, source.tangents.ToList());
            source.bindposes = Enumerable.Repeat(Matrix4x4.identity, 6).ToArray();
            using var counts = new NativeArray<byte>(Enumerable.Range(0, count).Select(i => (byte)(i % maxInfluences + 1)).ToArray(), Allocator.Temp);
            var weights = new List<BoneWeight1>();
            for (int i = 0; i < count; ++i)
            for (int j = 0; j < counts[i]; ++j)
                weights.Add(new BoneWeight1 { boneIndex = (i + j) % 6, weight = 1f / counts[i] });
            using var influences = new NativeArray<BoneWeight1>(weights.ToArray(), Allocator.Temp);
            source.SetBoneWeights(counts, influences);
            foreach (int frame in new[] { 20, 100 })
                source.AddBlendShapeFrame("Smile", frame, vertices.Select(v => v * frame).ToArray(), source.normals, vertices);

            result = VertexReorder.CreateMesh(source);
            var order = result.vertices.Select(v => (int)v.x).ToArray();
            CollectionAssert.AreEqual(source.GetVertexAttributes(), result.GetVertexAttributes());
            CollectionAssert.AreEqual(source.bindposes, result.bindposes);
            void Check<T>(T[] before, T[] after) => CollectionAssert.AreEqual(order.Select(i => before[i]), after);
            Check(source.normals, result.normals);
            Check(source.tangents, result.tangents);
            Check(source.colors32, result.colors32);
            foreach (int channel in new[] { 0, 4, 7 })
            {
                var before = new List<Vector4>();
                var after = new List<Vector4>();
                source.GetUVs(channel, before);
                result.GetUVs(channel, after);
                Check(before.ToArray(), after.ToArray());
            }
            Check(source.GetBonesPerVertex().ToArray(), result.GetBonesPerVertex().ToArray());
            var oldWeights = source.GetAllBoneWeights().ToArray();
            var sizes = source.GetBonesPerVertex().ToArray();
            var expected = order.SelectMany(i => oldWeights.Skip(sizes.Take(i).Sum(n => (int)n)).Take(sizes[i]));
            CollectionAssert.AreEqual(expected, result.GetAllBoneWeights().ToArray());
            Assert.AreEqual("Smile", result.GetBlendShapeName(0));
            Assert.AreEqual(2, result.GetBlendShapeFrameCount(0));
            for (int frame = 0; frame < 2; ++frame)
            {
                Assert.AreEqual(source.GetBlendShapeFrameWeight(0, frame), result.GetBlendShapeFrameWeight(0, frame));
                var p = new Vector3[count];
                var n = new Vector3[count];
                var t = new Vector3[count];
                result.GetBlendShapeFrameVertices(0, frame, p, n, t);
                Check(vertices.Select(v => v * (frame == 0 ? 20 : 100)).ToArray(), p);
                Check(source.normals, n);
                Check(vertices, t);
            }
        }

        [Test]
        public void PosedSkinningAndBlendedFramesMatchAtEveryTriangleCorner()
        {
            var root = new GameObject("Skin");
            var baked = new Mesh();
            try
            {
                var bone = new GameObject("Jaw").transform;
                bone.SetParent(root.transform, false);
                bone.localRotation = Quaternion.Euler(23, 12, 4);
                bone.localPosition = new Vector3(.1f, -.2f, .05f);
                var renderer = root.AddComponent<SkinnedMeshRenderer>();
                renderer.bones = new[] { root.transform, bone };
                source = new Mesh
                {
                    vertices = new[] { Vector3.zero, Vector3.up, Vector3.right, Vector3.one },
                    triangles = new[] { 0, 1, 2, 1, 3, 2 },
                    bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity },
                    boneWeights = Enumerable.Range(1, 4).Select(i => new BoneWeight
                    {
                        boneIndex0 = 0, boneIndex1 = 1, weight0 = 1 - i * .1f, weight1 = i * .1f
                    }).ToArray()
                };
                foreach (int frame in new[] { 25, 100 })
                    source.AddBlendShapeFrame("Smile", frame, source.vertices.Select(p => p * (frame * .003f)).ToArray(), null, null);
                result = VertexReorder.CreateMesh(source);
                var expected = Bake(source);
                var actual = Bake(result);
                for (int i = 0; i < expected.Length; i++)
                    Assert.Less(Vector3.Distance(expected[i], actual[i]), 1e-5f);

                Vector3[] Bake(Mesh mesh)
                {
                    renderer.sharedMesh = mesh;
                    renderer.SetBlendShapeWeight(0, 62);
                    renderer.BakeMesh(baked);
                    var positions = baked.vertices;
                    return mesh.triangles.Select(v => positions[v]).ToArray();
                }
            }
            finally
            {
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(baked);
            }
        }
    }
}
#endif
