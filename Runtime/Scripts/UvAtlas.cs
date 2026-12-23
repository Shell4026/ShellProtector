#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Shell.Protector
{
    // The grid is shared by every UV0 map, including maps with different resolutions.
    // Only the final UVs and pixels leave this build step.
    public sealed class UvAtlas
    {
        const int TargetPixels = 64;
        readonly int size;
        readonly int[] parents;
        readonly int target;
        readonly float guard;
        readonly int[] claims;
        readonly int[] sourceCells;
        readonly List<Face> faces = new List<Face>();
        readonly List<UvAtlasMesh> meshes = new List<UvAtlasMesh>();
        readonly System.Random random = new System.Random(Guid.NewGuid().GetHashCode());

        sealed class Face
        {
            public int[] cells;
            public Vector2 center;
            public bool pinned;
            public UvAtlasMesh mesh;
            public int index;
        }

        public UvAtlas(int size, int mainSize = 0)
        {
            this.size = size;
            parents = Enumerable.Repeat(-1, size * size).ToArray();
            claims = new int[parents.Length];
            // Split by triangle centres, excluding the padding that will be copied on both sides.
            target = mainSize > TargetPixels ? Math.Max(1, TargetPixels * size / mainSize) : size;
            // Keep both sides of a cut, including the source pixels across the seam.
            guard = mainSize > TargetPixels ? Math.Max(0.5f, 8f * size / mainSize) + .001f : .251f;
            sourceCells = new int[parents.Length];
        }

        int Root(int cell)
        {
            while (parents[cell] != cell)
            {
                parents[cell] = parents[parents[cell]];
                cell = parents[cell];
            }
            return cell;
        }

        bool Outside(Vector2 a, Vector2 b, Vector2 c, Vector2 center)
        {
            Vector2 n = new Vector2(a.y - b.y, b.x - a.x);
            float radius = (0.5f + guard) * (Math.Abs(n.x) + Math.Abs(n.y));
            float d = Vector2.Dot(n, center - a);
            float e = Vector2.Dot(n, c - a);
            return d > Math.Max(e, 0) + radius || d < Math.Min(e, 0) - radius;
        }

        public bool Add(Vector2[] uv, int[] triangles)
        {
            return Add(new UvAtlasMesh(uv, triangles));
        }

        public bool Add(UvAtlasMesh mesh)
        {
            meshes.Add(mesh);
            Vector2[] uv = mesh.Uv;
            int[] triangles = mesh.Indices;
            if (triangles.Length % 3 != 0) return false;
            var cells = new List<int>();
            for (int i = 0; i < triangles.Length; i += 3)
            {
                Vector2 a = uv[triangles[i]] * size;
                Vector2 b = uv[triangles[i + 1]] * size;
                Vector2 c = uv[triangles[i + 2]] * size;
                Vector2 min = Vector2.Min(a, Vector2.Min(b, c));
                Vector2 max = Vector2.Max(a, Vector2.Max(b, c));
                if (!(min.x >= 0 && min.y >= 0 && max.x <= size && max.y <= size)) return false;

                int x0 = Mathf.FloorToInt(min.x - guard), x1 = Mathf.FloorToInt(max.x + guard);
                int y0 = Mathf.FloorToInt(min.y - guard), y1 = Mathf.FloorToInt(max.y + guard);
                int first = -1;
                bool pinned = false;
                cells.Clear();
                for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    var center = new Vector2(x + 0.5f, y + 0.5f);
                    if (Outside(a, b, c, center) || Outside(b, c, a, center) || Outside(c, a, b, center)) continue;
                    int cell = ((y + size) % size) * size + (x + size) % size;
                    cells.Add(cell);
                    if (parents[cell] < 0) parents[cell] = cell;
                    if (first < 0) first = Root(cell);
                    else parents[Root(cell)] = first;
                    // Keep wrap/clamp edges and their opposite neighbours in place.
                    if (x < 0 || x >= size || y < 0 || y >= size) pinned = true;
                }
                if (first < 0) return false;
                faces.Add(new Face
                {
                    cells = cells.ToArray(), center = (a + b + c) / 3, pinned = pinned,
                    mesh = mesh, index = i / 3
                });
            }
            return true;
        }

        public bool Pack()
        {
            if (parents.All(p => p >= 0)) return false;
            var groups = faces.GroupBy(f => Root(f.cells[0])).Select(g => g.ToArray())
                .OrderByDescending(g => g.Sum(f => f.cells.Length)).ToArray();
            for (int limit = target; ; limit = Math.Min(size, limit * 2))
            {
                Array.Clear(claims, 0, claims.Length);
                foreach (var face in faces)
                {
                    face.mesh.Moves[face.index] = Vector2Int.zero;
                    foreach (int cell in face.cells) claims[cell]++;
                }
                for (int i = 0; i < claims.Length; i++) sourceCells[i] = claims[i] == 0 ? -1 : i;
                bool moved = false;
                foreach (var group in groups)
                    moved |= Place(group, group.All(f => f.mesh.CanSplit) ? limit : size);
                // Retry coarser partitions before falling back to intact islands.
                if (moved && meshes.All(m => m.Plan(size)))
                {
                    foreach (var mesh in meshes) mesh.Commit();
                    break;
                }
                if (!moved || limit >= size) return false;
            }

            // Fill unused space from neighbouring occupied cells, never from the original layout.
            var queue = new Queue<int>(Enumerable.Range(0, sourceCells.Length).Where(i => sourceCells[i] >= 0));
            while (queue.Count > 0)
            {
                int i = queue.Dequeue();
                if (i % size != 0) Fill(i - 1);
                if (i % size != size - 1) Fill(i + 1);
                if (i >= size) Fill(i - size);
                if (i < sourceCells.Length - size) Fill(i + size);
                void Fill(int j)
                {
                    if (sourceCells[j] >= 0) return;
                    sourceCells[j] = sourceCells[i];
                    queue.Enqueue(j);
                }
            }
            return true;
        }

        bool Place(Face[] group, int limit)
        {
            if (limit >= size || group.Length == 1) return Move(group);

            Vector2 min = group[0].center, max = min;
            foreach (var face in group)
            {
                min = Vector2.Min(min, face.center);
                max = Vector2.Max(max, face.center);
            }
            Vector2 span = max - min;
            int axis = span.x >= span.y ? 0 : 1;
            bool splitFirst = span[axis] > limit;
            if (!splitFirst)
            {
                if (Move(group)) return true;
                // A pinned edge or a narrow gap can still leave room for part of a target-sized piece.
                if (span[axis] <= Math.Max(1f, limit * .5f)) return false;
            }

            // Never split a triangle or resample its attributes.
            float middle = (min[axis] + max[axis]) * .5f;
            var low = new List<Face>();
            var high = new List<Face>();
            foreach (var face in group) (face.center[axis] < middle ? low : high).Add(face);
            bool moved = Place(low.ToArray(), limit);
            moved |= Place(high.ToArray(), limit);
            // A successful child already owns its padding. Only retry the parent if both failed.
            return moved || (splitFirst && Move(group));
        }

        bool Move(Face[] group)
        {
            if (group.Any(face => face.pinned)) return false;
            var cells = new HashSet<int>();
            int left = size, bottom = size, right = 0, top = 0;
            foreach (var face in group)
            foreach (int cell in face.cells)
            {
                if (!cells.Add(cell)) continue;
                left = Math.Min(left, cell % size);
                right = Math.Max(right, cell % size);
                bottom = Math.Min(bottom, cell / size);
                top = Math.Max(top, cell / size);
            }

            int width = size - right + left, height = size - top + bottom;
            if (width == 1 && height == 1) return false;
            // Neighbouring pieces can share source pixels but must each have their own destination padding.
            foreach (var face in group)
                foreach (int cell in face.cells)
                    if (--claims[cell] == 0) sourceCells[cell] = -1;

            int count = width * height;
            int start = random.Next(count);
            int trials = Math.Min(count, 4096);
            for (int n = 0; n < trials; n++)
            {
                int pos = (start + n * count / trials) % count;
                int dx = pos % width - left, dy = pos / width - bottom;
                if (dx == 0 && dy == 0) continue;
                int step = dy * size + dx;
                bool fits = true;
                foreach (int cell in cells)
                    if (sourceCells[cell + step] >= 0) { fits = false; break; }
                if (!fits) continue;
                foreach (int cell in cells) sourceCells[cell + step] = cell;
                foreach (var face in group) face.mesh.Moves[face.index] = new Vector2Int(dx, dy);
                return true;
            }
            foreach (var face in group)
                foreach (int cell in face.cells)
                    if (++claims[cell] == 1) sourceCells[cell] = cell;
            return false;
        }

        public byte[] CopyCells(byte[] source, int width, int height)
        {
            if (width % size != 0 || height % size != 0 || source.Length % (width * height) != 0)
                throw new ArgumentException("UV grid does not align with the texture.");
            int stride = source.Length / height;
            int rowBytes = stride / size, rows = height / size;
            var output = new byte[source.Length];
            for (int i = 0; i < sourceCells.Length; i++)
            {
                int src = sourceCells[i] / size * rows * stride + sourceCells[i] % size * rowBytes;
                int dst = i / size * rows * stride + i % size * rowBytes;
                for (int y = 0; y < rows; y++)
                    Buffer.BlockCopy(source, src + y * stride, output, dst + y * stride, rowBytes);
            }
            return output;
        }
    }
}
#endif
