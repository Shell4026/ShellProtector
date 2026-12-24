#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Shell.Protector
{
    public static class VertexReorder
    {
        // Keep nearby fetches together, even when two large regions trade places.
        const int Block = 256;
        const int Group = 8;

        static int[] Permutation(int vertexCount, int[][] draws)
        {
            var random = new System.Random(Guid.NewGuid().GetHashCode());
            var order = new int[vertexCount];
            for (int i = 0; i < order.Length; i++) order[i] = i;

            // Stay inside each draw's original vertex range, including overlapping draws and
            // UInt16 draws with a nonzero baseVertex on meshes larger than 64K vertices.
            var boundaries = new SortedSet<int> { vertexCount };
            foreach (var indices in draws)
            {
                if (indices.Length == 0) continue;
                int min = int.MaxValue, max = 0;
                foreach (int index in indices)
                {
                    min = Math.Min(min, index);
                    max = Math.Max(max, index);
                }
                boundaries.Add(min);
                boundaries.Add(max + 1);
            }
            int start = 0;
            foreach (int end in boundaries)
            {
                for (int i = (end - start) / Block - 1; i > 0; --i)
                {
                    int a = start + i * Block, b = start + random.Next(i + 1) * Block;
                    for (int k = 0; k < Block; ++k)
                        (order[a + k], order[b + k]) = (order[b + k], order[a + k]);
                }
                // Sattolo's shuffle changes every index even on a single small mesh.
                for (int first = start; first < end; first += Group)
                for (int i = Math.Min(first + Group, end) - 1; i > first; --i)
                {
                    int j = random.Next(first, i);
                    (order[i], order[j]) = (order[j], order[i]);
                }
                start = end;
            }
            return order;
        }

        public static Mesh CreateMesh(Mesh source)
        {
            var draws = new int[source.subMeshCount][];
            for (int slot = 0; slot < draws.Length; slot++) draws[slot] = source.GetIndices(slot);
            var order = Permutation(source.vertexCount, draws);
            var inverse = new int[order.Length];
            for (int i = 0; i < order.Length; ++i) inverse[order[i]] = i;

            var result = Object.Instantiate(source);
            result.name = source.name;
            try
            {
                using (var snapshot = Mesh.AcquireReadOnlyMeshData(source))
                {
                    var data = snapshot[0];
                    // Copy complete records so packed colors, UV dimensions and stream layouts survive.
                    for (int stream = 0; stream < data.vertexBufferCount; ++stream)
                    {
                        var input = data.GetVertexData<byte>(stream);
                        int stride = data.GetVertexBufferStride(stream);
                        using var output = new NativeArray<byte>(input.Length, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
                        for (int i = 0; i < order.Length; i++)
                            NativeArray<byte>.Copy(input, order[i] * stride, output, i * stride, stride);
                        result.SetVertexBufferData(output, 0, 0, output.Length, stream);
                    }
                }
                // Keep primitive order and winding, including transparent surfaces and line strips.
                for (int slot = 0; slot < source.subMeshCount; ++slot)
                {
                    var sub = source.GetSubMesh(slot);
                    if (sub.indexCount == 0) continue;
                    var indices = draws[slot];
                    for (int i = 0; i < indices.Length; i++) indices[i] = inverse[indices[i]] - sub.baseVertex;
                    if (source.indexFormat == IndexFormat.UInt16)
                        result.SetIndexBufferData(Array.ConvertAll(indices, i => checked((ushort)i)), 0, sub.indexStart, indices.Length);
                    else
                        result.SetIndexBufferData(indices, 0, sub.indexStart, indices.Length);
                }
                CopySkinning(source, result, order);
                CopyShapes(source, result, order);
                return result;
            }
            catch
            {
                Object.DestroyImmediate(result);
                throw;
            }
        }

        static void CopySkinning(Mesh source, Mesh result, int[] order)
        {
            // Unity also stores variable-length influences outside the fixed vertex streams.
            var weights = source.GetAllBoneWeights();
            if (weights.Length == 0) return;
            var counts = source.GetBonesPerVertex();
            var offsets = new int[order.Length + 1];
            for (int i = 0; i < order.Length; i++) offsets[i + 1] = offsets[i] + counts[i];
            using var sizes = new NativeArray<byte>(Array.ConvertAll(order, v => counts[v]), Allocator.Temp);
            using var reordered = new NativeArray<BoneWeight1>(weights.Length, Allocator.Temp);
            int cursor = 0;
            for (int i = 0; i < order.Length; i++)
            {
                int v = order[i];
                NativeArray<BoneWeight1>.Copy(weights, offsets[v], reordered, cursor, counts[v]);
                cursor += counts[v];
            }
            result.SetBoneWeights(sizes, reordered);
        }

        static void CopyShapes(Mesh source, Mesh result, int[] order)
        {
            if (source.blendShapeCount == 0) return;
            result.ClearBlendShapes();
            var positions = new Vector3[order.Length];
            var normals = new Vector3[order.Length];
            var tangents = new Vector3[order.Length];
            var p = new Vector3[order.Length];
            var n = new Vector3[order.Length];
            var t = new Vector3[order.Length];
            for (int shape = 0; shape < source.blendShapeCount; shape++)
            for (int frame = 0; frame < source.GetBlendShapeFrameCount(shape); frame++)
            {
                source.GetBlendShapeFrameVertices(shape, frame, positions, normals, tangents);
                for (int i = 0; i < order.Length; ++i)
                {
                    p[i] = positions[order[i]];
                    n[i] = normals[order[i]];
                    t[i] = tangents[order[i]];
                }
                result.AddBlendShapeFrame(source.GetBlendShapeName(shape), source.GetBlendShapeFrameWeight(shape, frame), p, n, t);
            }
        }
    }
}
#endif
