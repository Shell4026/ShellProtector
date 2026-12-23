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
    public class UvAtlasSplitTests
    {
        readonly List<Object> objects = new List<Object>();
        T Track<T>(T obj) where T : Object { objects.Add(obj); return obj; }

        [TearDown]
        public void Cleanup() => TestAssetScope.DestroyObjects(objects);

        // The two outer edges cross the sampling guard. An intact island here cannot move.
        internal static void MakeStrip(Mesh mesh, int columns = 64)
        {
            const int rows = 12;
            int count = (columns + 1) * (rows + 1);
            var positions = new Vector3[count];
            var uv = new Vector2[count];
            var indices = new List<int>();
            for (int y = 0; y <= rows; y++)
            for (int x = 0; x <= columns; x++)
            {
                int i = x + y * (columns + 1);
                float u = (float)x / columns, v = (float)y / rows;
                positions[i] = new Vector3(u - .5f, v - .5f, 0);
                uv[i] = new Vector2(u, .375f + .25f * v);
                if (x == columns || y == rows) continue;
                int next = i + columns + 1;
                indices.AddRange(new[] { i, next, i + 1, next, next + 1, i + 1 });
            }
            mesh.ClearBlendShapes();
            mesh.Clear(false);
            mesh.vertices = positions;
            mesh.uv = uv;
            mesh.triangles = indices.ToArray();
            mesh.RecalculateNormals();
            mesh.RecalculateTangents();
            mesh.RecalculateBounds();
        }

        [TestCase(512)]
        [TestCase(256)]
        public void NeighbouringTrianglesShareCutsWithinTheVertexBudget(int resolution)
        {
            var mesh = Track(new Mesh());
            MakeStrip(mesh);
            mesh.uv = mesh.uv.Select(v => v * .5f + Vector2.one * .25f).ToArray();
            var plan = new UvAtlasMesh(mesh, new[] { 0 });
            var atlas = new UvAtlas(resolution / 4, resolution);
            Assert.IsTrue(atlas.Add(plan) && atlas.Pack());
            var split = Track(plan.CreateMesh());
            Assert.That(split.vertexCount, Is.InRange(mesh.vertexCount + 1, mesh.vertexCount + mesh.vertexCount * 15 / 100));
            var before = mesh.uv;
            var after = split.uv;
            var indices = mesh.triangles;
            var remapped = split.triangles;
            Assert.AreEqual(indices.Length, remapped.Length);
            var pieces = new HashSet<Vector2Int>();
            for (int i = 0; i < indices.Length; i += 3)
            {
                Vector2 delta = after[remapped[i]] - before[indices[i]];
                for (int j = 1; j < 3; j++)
                    Assert.AreEqual(delta, after[remapped[i + j]] - before[indices[i + j]]);
                if (delta != Vector2.zero) pieces.Add(Vector2Int.RoundToInt(delta * resolution));
            }
            Assert.GreaterOrEqual(pieces.Count, 2);
        }

        [Test]
        public void SplitCopiesSkinningChannelsAndEveryBlendShapeFrameThroughVertexEncryption()
        {
            var mesh = Track(new Mesh());
            MakeStrip(mesh);
            int count = mesh.vertexCount;
            mesh.colors32 = Enumerable.Range(0, count).Select(i => new Color32((byte)i, 2, 3, 4)).ToArray();
            mesh.SetUVs(2, mesh.vertices.ToList());
            mesh.SetUVs(5, mesh.tangents.ToList());
            mesh.bindposes = Enumerable.Repeat(Matrix4x4.identity, 5).ToArray();
            using var counts = new NativeArray<byte>(Enumerable.Repeat((byte)5, count).ToArray(), Allocator.Temp);
            using var weights = new NativeArray<BoneWeight1>(Enumerable.Range(0, count * 5)
                .Select(i => new BoneWeight1 { boneIndex = i % 5, weight = .2f }).ToArray(), Allocator.Temp);
            mesh.SetBoneWeights(counts, weights);
            for (int shape = 0; shape < 2; shape++)
            foreach (int frame in new[] { 35, 100 })
            {
                var delta = mesh.vertices.Select(p => (p + Vector3.one) * (.0001f * frame * (shape + 1))).ToArray();
                mesh.AddBlendShapeFrame("Shape" + shape, frame, delta, delta.Select(d => d * 2).ToArray(), delta.Select(d => d * 3).ToArray());
            }

            var plan = new UvAtlasMesh(mesh, new[] { 0 });
            var atlas = new UvAtlas(64, 1024);
            Assert.IsTrue(atlas.Add(plan) && atlas.Pack());
            var split = Track(plan.CreateMesh());
            Assert.That(split.vertexCount, Is.InRange(count + 1, count + count * 15 / 100));
            Assert.AreEqual(count, mesh.vertexCount);
            Assert.AreEqual(mesh.triangles.Length, split.triangles.Length);
            Assert.AreEqual(mesh.bounds, split.bounds);
            Assert.AreEqual(mesh.bindposes, split.bindposes);
            Assert.That(split.GetBonesPerVertex().ToArray(), Is.All.EqualTo((byte)5));
            Assert.AreEqual(split.vertexCount * 5, split.GetAllBoneWeights().Length);
            var positions = mesh.vertices;
            var lookup = positions.Select((p, i) => (p, i)).ToDictionary(t => t.p, t => t.i);
            var original = split.vertices.Select(p => lookup[p]).ToArray();
            var sourceIndices = mesh.triangles;
            var outputIndices = split.triangles;
            CollectionAssert.AreEqual(sourceIndices, outputIndices.Select(i => original[i]));
            var uv3 = new List<Vector3>();
            var uv4 = new List<Vector4>();
            split.GetUVs(2, uv3);
            split.GetUVs(5, uv4);
            var colors = split.colors32;
            var tex = split.uv;
            var tangents = mesh.tangents;
            for (int v = count; v < split.vertexCount; v++)
            {
                Assert.AreNotEqual(tex[v], tex[original[v]]);
                Assert.AreEqual(positions[original[v]], uv3[v]);
                Assert.AreEqual(tangents[original[v]], uv4[v]);
                Assert.AreEqual(colors[original[v]], colors[v]);
            }

            var key = VertexEncryption.MakeKey(VertexEncryptionTests.KeyBytes, VertexEncryptionTests.MeshSecret);
            Assert.AreEqual(split.vertexCount, VertexEncryptionTests.Encrypt(split, VertexEncryptionTests.AllTrue(split.vertexCount), key));
            var encrypted = split.vertices;
            var normals = split.normals;
            var turned = split.tangents;
            var data = new List<Vector2>();
            split.GetUVs(VertexEncryption.UvChannel, data);
            var dv = new Vector3[split.vertexCount];
            var dn = new Vector3[split.vertexCount];
            var dt = new Vector3[split.vertexCount];
            var expected = new Vector3[count];
            Assert.AreEqual(2, split.blendShapeCount);
            for (int shape = 0; shape < 2; shape++)
            for (int frame = 0; frame < 2; frame++)
            {
                Assert.AreEqual(mesh.GetBlendShapeName(shape), split.GetBlendShapeName(shape));
                Assert.AreEqual(mesh.GetBlendShapeFrameWeight(shape, frame), split.GetBlendShapeFrameWeight(shape, frame));
                mesh.GetBlendShapeFrameVertices(shape, frame, expected, null, null);
                split.GetBlendShapeFrameVertices(shape, frame, dv, dn, dt);
                for (int v = count; v < split.vertexCount; v++)
                {
                    int src = original[v];
                    Assert.AreEqual(encrypted[src], encrypted[v]);
                    Assert.AreEqual(normals[src], normals[v]);
                    Assert.AreEqual(turned[src], turned[v]);
                    Assert.AreEqual(dv[src], dv[v]);
                    Assert.AreEqual(dn[src], dn[v]);
                    Assert.AreEqual(dt[src], dt[v]);
                    Assert.AreNotEqual(data[src].y, data[v].y);
                    Vector3 p = encrypted[v] + dv[v], n = normals[v] + dn[v];
                    Vector4 t = turned[v] + (Vector4)dt[v];
                    Assert.IsTrue(VertexEncryption.Decrypt(key, data[v], ref p, ref n, ref t));
                    Assert.Less((p - positions[src] - expected[src]).magnitude, 1e-5f);
                    Assert.Less((n - Vector3.back - expected[src] * 2).magnitude, 1e-5f);
                    Assert.Less((t - tangents[src] - (Vector4)expected[src] * 3).magnitude, 1e-5f);
                }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PosedSplitSeamMatchesOriginalSkinningAndBlendedFrames(bool singleInfluence)
        {
            var mesh = Track(new Mesh());
            MakeStrip(mesh);
            var original = mesh.vertices;
            mesh.bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity };
            if (singleInfluence)
            {
                using var counts = new NativeArray<byte>(Enumerable.Repeat((byte)1, original.Length).ToArray(), Allocator.Temp);
                using var weights = new NativeArray<BoneWeight1>(original.Select(p =>
                    new BoneWeight1 { boneIndex = p.x < 0 ? 1 : 0, weight = 1 }).ToArray(), Allocator.Temp);
                mesh.SetBoneWeights(counts, weights);
                Assert.IsTrue(mesh.HasVertexAttribute(VertexAttribute.BlendIndices));
                Assert.IsFalse(mesh.HasVertexAttribute(VertexAttribute.BlendWeight));
            }
            else
            {
                mesh.boneWeights = original.Select(p => new BoneWeight
                {
                    boneIndex0 = 0, boneIndex1 = 1, weight0 = .75f + p.y * .4f, weight1 = .25f - p.y * .4f
                }).ToArray();
            }
            foreach (int weight in new[] { 35, 100 })
            {
                var delta = original.Select(p => Vector3.forward * (weight * .003f * (p.x + .75f))).ToArray();
                mesh.AddBlendShapeFrame("Smile", weight, delta, null, null);
            }
            var plan = new UvAtlasMesh(mesh, new[] { 0 });
            var atlas = new UvAtlas(64, 1024);
            Assert.IsTrue(atlas.Add(plan) && atlas.Pack());
            var split = Track(plan.CreateMesh());
            Assert.Greater(split.vertexCount, original.Length);
            Assert.AreEqual(split.vertexCount, split.GetBonesPerVertex().Length);
            Assert.AreEqual(split.vertexCount * (singleInfluence ? 1 : 2), split.GetAllBoneWeights().Length);

            var root = Track(new GameObject("Skin"));
            var bone = new GameObject("Jaw").transform;
            bone.SetParent(root.transform, false);
            bone.localRotation = Quaternion.Euler(20, 10, 5);
            bone.localPosition = new Vector3(.04f, -.08f, .02f);
            var renderer = root.AddComponent<SkinnedMeshRenderer>();
            renderer.bones = new[] { root.transform, bone };
            var baked = Track(new Mesh());
            var lookup = original.Select((p, i) => (p, i)).ToDictionary(t => t.p, t => t.i);
            var indices = split.vertices.Select(p => lookup[p]).ToArray();
            foreach (float weight in new[] { 0f, 35f, 63f, 100f })
            {
                var expected = Bake(mesh, weight);
                var actual = Bake(split, weight);
                Assert.Greater((expected[0] - original[0]).magnitude, .001f);
                for (int v = 0; v < indices.Length; v++)
                    Assert.Less((expected[indices[v]] - actual[v]).magnitude, 1e-5f);
            }

            Vector3[] Bake(Mesh input, float weight)
            {
                renderer.sharedMesh = input;
                renderer.SetBlendShapeWeight(0, weight);
                renderer.BakeMesh(baked);
                return baked.vertices;
            }
        }

        [Test]
        public void SplittingOneSubmeshPreservesTheOtherIndicesAndBounds()
        {
            var mesh = Track(new Mesh());
            MakeStrip(mesh);
            var indices = mesh.triangles;
            mesh.subMeshCount = 2;
            mesh.SetIndices(indices.Take(64 * 10 * 6).ToArray(), MeshTopology.Triangles, 0);
            mesh.SetIndices(indices.Skip(64 * 11 * 6).ToArray(), MeshTopology.Triangles, 1);
            var plan = new UvAtlasMesh(mesh, new[] { 0 });
            var atlas = new UvAtlas(64, 1024);
            Assert.IsTrue(atlas.Add(plan) && atlas.Pack());
            var split = Track(plan.CreateMesh());
            Assert.Greater(split.vertexCount, mesh.vertexCount);
            Assert.AreEqual(2, split.subMeshCount);
            Assert.AreEqual(mesh.GetIndices(1), split.GetIndices(1));
            Assert.AreEqual(mesh.GetSubMesh(1).bounds, split.GetSubMesh(1).bounds);
            var uv = mesh.uv;
            var after = split.uv;
            foreach (int index in mesh.GetIndices(1)) Assert.AreEqual(uv[index], after[index]);
        }

        [TestCase(1024, 64, false)]
        [TestCase(512, 128, true)]
        public void EveryCutKeepsTheOriginalBilinearFootprintAtEachCopiedMip(int resolution, int grid, bool inset)
        {
            var mesh = Track(new Mesh());
            MakeStrip(mesh);
            if (inset) mesh.uv = mesh.uv.Select(v => v * .5f + Vector2.one * .25f).ToArray();
            var plan = new UvAtlasMesh(mesh, new[] { 0 });
            var atlas = new UvAtlas(grid, resolution);
            Assert.IsTrue(atlas.Add(plan) && atlas.Pack());
            var split = Track(plan.CreateMesh());
            Assert.Greater(split.vertexCount, mesh.vertexCount);
            var before = mesh.uv;
            var after = split.uv;
            var indices = mesh.triangles;
            var moved = split.triangles;
            for (int side = resolution; side >= grid * 4; side /= 2)
            {
                var raw = new byte[side * side];
                new System.Random(side).NextBytes(raw);
                var output = atlas.CopyCells(raw, side, side);
                for (int i = 0; i < indices.Length; i += 3)
                {
                    Vector2 delta = after[moved[i]] - before[indices[i]];
                    for (int e = 0; e < 3; e++)
                    {
                        Vector2 a = before[indices[i + e]], b = before[indices[i + (e + 1) % 3]];
                        Assert.Less((after[moved[i + e]] - a - delta).magnitude, 1e-6f);
                        for (int j = 0; j <= 8; j++)
                        {
                            var sample = Vector2.Lerp(a, b, j / 8f) * side - Vector2.one * .5f;
                            int x = Mathf.FloorToInt(sample.x), y = Mathf.FloorToInt(sample.y);
                            int dx = Mathf.RoundToInt(delta.x * side), dy = Mathf.RoundToInt(delta.y * side);
                            for (int u = 0; u <= 1; u++)
                            for (int v = 0; v <= 1; v++)
                                if (raw[Index(x + u, y + v)] != output[Index(x + u + dx, y + v + dy)])
                                    Assert.Fail("Bilinear neighbourhood changed.");
                        }
                    }
                }
                int Index(int x, int y) => ((y + side) % side) * side + (x + side) % side;
            }
        }

        [Test]
        public void DisabledSplittingKeepsPinnedIslandIntact()
        {
            var mesh = Track(new Mesh());
            MakeStrip(mesh);
            var plan = new UvAtlasMesh(mesh, new[] { 0 }, false);
            var atlas = new UvAtlas(64, 1024);
            Assert.IsTrue(atlas.Add(plan));
            Assert.IsFalse(atlas.Pack());
        }

        [Test]
        public void TinyBudgetCanMoveInteriorTrianglesWithoutCuttingThePinnedEdges()
        {
            var mesh = Track(new Mesh());
            MakeStrip(mesh, 4);
            var plan = new UvAtlasMesh(mesh, new[] { 0 });
            var atlas = new UvAtlas(64, 1024);
            Assert.IsTrue(atlas.Add(plan) && atlas.Pack());
            var split = Track(plan.CreateMesh());
            Assert.That(split.vertexCount, Is.InRange(mesh.vertexCount + 1, mesh.vertexCount + mesh.vertexCount * 15 / 100));
            var before = mesh.uv;
            var after = split.uv;
            var indices = mesh.triangles;
            var remapped = split.triangles;
            int moved = 0;
            for (int i = 0; i < indices.Length; i += 3)
            {
                bool pinned = false;
                for (int j = 0; j < 3; j++)
                {
                    float x = before[indices[i + j]].x;
                    pinned |= x == 0 || x == 1;
                }
                if (pinned)
                    for (int j = 0; j < 3; j++) Assert.AreEqual(before[indices[i + j]], after[remapped[i + j]]);
                else if (before[indices[i]] != after[remapped[i]]) moved++;
            }
            Assert.Greater(moved, 0);
        }
    }
}
#endif
