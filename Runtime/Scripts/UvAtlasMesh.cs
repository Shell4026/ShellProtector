#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Shell.Protector
{
    public sealed class UvAtlasMesh
    {
        readonly Mesh source;
        readonly Dictionary<int, (int start, int length)> submeshes = new Dictionary<int, (int, int)>();
        readonly List<int> duplicates = new List<int>();
        readonly List<Vector2> coordinates = new List<Vector2>();
        readonly int[] remapped;

        internal Vector2[] Uv { get; }
        internal int[] Indices { get; }
        internal Vector2Int[] Moves { get; }
        internal int SplitLimit { get; }
        internal bool CanSplit => SplitLimit > 0;

        internal UvAtlasMesh(Vector2[] uv, int[] indices)
        {
            Uv = uv;
            Indices = indices;
            Moves = new Vector2Int[indices.Length / 3];
            remapped = new int[indices.Length];
        }

        public UvAtlasMesh(Mesh mesh, IEnumerable<int> slots, bool allowSplit = true)
        {
            source = mesh;
            Uv = mesh.uv;
            var indices = new List<int>();
            var used = new HashSet<int>();
            foreach (int slot in slots)
            {
                var triangles = mesh.GetIndices(slot);
                // Two submeshes can have different vertex encryption scopes. Keep such seams intact.
                if (used.Overlaps(triangles)) allowSplit = false;
                used.UnionWith(triangles);
                submeshes.Add(slot, (indices.Count, triangles.Length));
                indices.AddRange(triangles);
            }
            for (int i = 1; i < 8; i++)
                if (mesh.HasVertexAttribute(VertexAttribute.TexCoord0 + i) &&
                    mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0 + i) < 2) allowSplit = false;
            Indices = indices.ToArray();
            Moves = new Vector2Int[Indices.Length / 3];
            remapped = new int[Indices.Length];
            SplitLimit = allowSplit ? used.Count * 15 / 100 : 0;
        }

        internal bool Plan(int size)
        {
            duplicates.Clear();
            coordinates.Clear();
            coordinates.AddRange(Uv);
            var assigned = new bool[Uv.Length];
            var byMove = new Dictionary<(int, Vector2Int), int>();
            for (int i = 0; i < Indices.Length; i++)
            {
                int vertex = Indices[i];
                Vector2Int shift = Moves[i / 3];
                if (!byMove.TryGetValue((vertex, shift), out int dest))
                {
                    dest = vertex;
                    if (assigned[vertex])
                    {
                        if (duplicates.Count >= SplitLimit) return false;
                        dest = coordinates.Count;
                        duplicates.Add(vertex);
                        coordinates.Add(default);
                    }
                    assigned[vertex] = true;
                    coordinates[dest] = Uv[vertex] + (Vector2)shift / size;
                    byMove.Add((vertex, shift), dest);
                }
                remapped[i] = dest;
            }
            return true;
        }

        internal void Commit()
        {
            if (source == null) coordinates.CopyTo(Uv);
        }

        public Mesh CreateMesh()
        {
            var result = Object.Instantiate(source);
            result.name = source.name;
            try
            {
                if (duplicates.Count > 0) Expand(result);
                result.SetUVs(0, coordinates);
                return result;
            }
            catch
            {
                Object.DestroyImmediate(result);
                throw;
            }
        }

        T[] ExpandChannel<T>(T[] channel)
        {
            Array.Resize(ref channel, coordinates.Count);
            for (int i = 0; i < duplicates.Count; i++)
                channel[Uv.Length + i] = channel[duplicates[i]];
            return channel;
        }

        void Expand(Mesh result)
        {
            result.ClearBlendShapes();
            result.Clear(false);
            if (coordinates.Count > ushort.MaxValue) result.indexFormat = IndexFormat.UInt32;
            result.vertices = ExpandChannel(source.vertices);
            if (source.HasVertexAttribute(VertexAttribute.Normal)) result.normals = ExpandChannel(source.normals);
            if (source.HasVertexAttribute(VertexAttribute.Tangent)) result.tangents = ExpandChannel(source.tangents);
            if (source.HasVertexAttribute(VertexAttribute.Color))
            {
                if (source.GetVertexAttributeFormat(VertexAttribute.Color) == VertexAttributeFormat.UNorm8)
                    result.colors32 = ExpandChannel(source.colors32);
                else result.colors = ExpandChannel(source.colors);
            }
            for (int channel = 1; channel < 8; channel++)
            {
                var attribute = VertexAttribute.TexCoord0 + channel;
                if (!source.HasVertexAttribute(attribute)) continue;
                int dimension = source.GetVertexAttributeDimension(attribute);
                if (dimension == 2)
                {
                    var uv = new List<Vector2>(coordinates.Count);
                    source.GetUVs(channel, uv);
                    result.SetUVs(channel, Extend(uv));
                }
                else if (dimension == 3)
                {
                    var uv = new List<Vector3>(coordinates.Count);
                    source.GetUVs(channel, uv);
                    result.SetUVs(channel, Extend(uv));
                }
                else
                {
                    var uv = new List<Vector4>(coordinates.Count);
                    source.GetUVs(channel, uv);
                    result.SetUVs(channel, Extend(uv));
                }
            }
            result.bindposes = source.bindposes;
            CopyWeights(result);
            result.subMeshCount = source.subMeshCount;
            for (int slot = 0; slot < source.subMeshCount; slot++)
            {
                if (submeshes.TryGetValue(slot, out var range))
                    result.SetIndices(remapped, range.start, range.length, MeshTopology.Triangles, slot, false);
                else
                    result.SetIndices(source.GetIndices(slot), source.GetTopology(slot), slot, false);
                var descriptor = result.GetSubMesh(slot);
                descriptor.bounds = source.GetSubMesh(slot).bounds;
                result.SetSubMesh(slot, descriptor, MeshUpdateFlags.DontRecalculateBounds);
            }
            result.bounds = source.bounds;
            CopyShapes(result);

            List<T> Extend<T>(List<T> data)
            {
                foreach (int index in duplicates) data.Add(data[index]);
                return data;
            }
        }

        // Mesh.boneWeights would truncate imported vertices with more than four influences.
        void CopyWeights(Mesh result)
        {
            // With one influence per vertex Unity can store only BlendIndices and imply a weight of 1.
            var weights = source.GetAllBoneWeights();
            if (weights.Length == 0) return;
            var counts = source.GetBonesPerVertex();
            var offsets = new int[counts.Length + 1];
            for (int i = 0; i < counts.Length; i++) offsets[i + 1] = offsets[i] + counts[i];
            int total = weights.Length;
            foreach (int v in duplicates) total += counts[v];
            using var expandedCounts = new NativeArray<byte>(ExpandChannel(counts.ToArray()), Allocator.Temp);
            using var expandedWeights = new NativeArray<BoneWeight1>(total, Allocator.Temp);
            NativeArray<BoneWeight1>.Copy(weights, expandedWeights, weights.Length);
            int cursor = weights.Length;
            for (int i = 0; i < duplicates.Count; i++)
            {
                int vertex = duplicates[i];
                NativeArray<BoneWeight1>.Copy(weights, offsets[vertex], expandedWeights, cursor, counts[vertex]);
                cursor += counts[vertex];
            }
            result.SetBoneWeights(expandedCounts, expandedWeights);
        }

        void CopyShapes(Mesh result)
        {
            if (source.blendShapeCount == 0) return;
            // Unity requires exactly one entry per source vertex, including for the delta normals and tangents.
            var sourcePositions = new Vector3[Uv.Length];
            var sourceNormals = new Vector3[Uv.Length];
            var sourceTangents = new Vector3[Uv.Length];
            var positions = new Vector3[coordinates.Count];
            var normals = new Vector3[coordinates.Count];
            var tangents = new Vector3[coordinates.Count];
            for (int shape = 0; shape < source.blendShapeCount; shape++)
            {
                string name = source.GetBlendShapeName(shape);
                for (int frame = 0; frame < source.GetBlendShapeFrameCount(shape); frame++)
                {
                    source.GetBlendShapeFrameVertices(shape, frame, sourcePositions, sourceNormals, sourceTangents);
                    Array.Copy(sourcePositions, positions, Uv.Length);
                    Array.Copy(sourceNormals, normals, Uv.Length);
                    Array.Copy(sourceTangents, tangents, Uv.Length);
                    for (int i = 0; i < duplicates.Count; i++)
                    {
                        int v = duplicates[i], dest = Uv.Length + i;
                        positions[dest] = positions[v];
                        normals[dest] = normals[v];
                        tangents[dest] = tangents[v];
                    }
                    result.AddBlendShapeFrame(name, source.GetBlendShapeFrameWeight(shape, frame), positions, normals, tangents);
                }
            }
        }
    }
}
#endif
