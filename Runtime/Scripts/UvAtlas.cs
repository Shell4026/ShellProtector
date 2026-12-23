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
        const int TargetPixels = 32;
        const int SharedVertexWeight = 8;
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
            public Vertex[] corners;
            public float area;
            public bool pinned;
            public UvAtlasMesh mesh;
            public int index;
        }

        public UvAtlas(int size, int mainSize = 0)
        {
            this.size = size;
            parents = Enumerable.Repeat(-1, size * size).ToArray();
            claims = new int[parents.Length];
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
                    cells = cells.ToArray(), pinned = pinned,
                    area = Math.Abs((b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x)),
                    mesh = mesh, index = i / 3
                });
            }
            return true;
        }

        sealed class Piece
        {
            public Face[] faces;
            public int[] cells;
            public Vertex[] vertices;
            public Piece left, right;
            public float area;

            public Piece(Face face, Vertex[] corners)
            {
                faces = new[] { face };
                cells = face.cells;
                vertices = corners[0] == corners[1] || corners[1] == corners[2] || corners[0] == corners[2]
                    ? corners.Distinct().ToArray() : corners;
                area = face.area;
            }

            public Piece(Piece a, Piece b)
            {
                left = a;
                right = b;
                faces = a.faces.Concat(b.faces).ToArray();
                cells = a.cells.Union(b.cells).ToArray();
                vertices = a.vertices.Union(b.vertices).ToArray();
                area = a.area + b.area;
            }
        }

        sealed class Vertex
        {
            public SplitBudget budget;
            public int remaining;
            public int owner = -1;
        }

        sealed class SplitBudget
        {
            public int available;
            public int planned;
        }

        // Build a hierarchy from individual triangles. An edge saves two duplicate vertices;
        // overlapping footprints also save padding, including between stacked UV islands.
        List<Piece> GroupTriangles(IEnumerable<Face> movable)
        {
            var vertices = new Dictionary<UvAtlasMesh, Vertex[]>();
            foreach (var mesh in meshes)
            {
                var budget = new SplitBudget { available = mesh.SplitLimit };
                var entries = new Vertex[mesh.Uv.Length];
                foreach (int i in mesh.Indices)
                {
                    if (entries[i] == null) entries[i] = new Vertex { budget = budget };
                    entries[i].remaining++;
                }
                vertices.Add(mesh, entries);
            }

            var active = new List<Piece>();
            foreach (var face in movable)
            {
                var mesh = face.mesh;
                var entries = vertices[mesh];
                int i = face.index * 3;
                var corners = new[] { entries[mesh.Indices[i]], entries[mesh.Indices[i + 1]], entries[mesh.Indices[i + 2]] };
                face.corners = corners;
                if (!face.pinned) active.Add(new Piece(face, corners));
            }

            var roots = new List<Piece>();
            var owner = new int[claims.Length];
            var weights = new Dictionary<(int a, int b), int>();
            while (active.Count > 0)
            {
                Array.Fill(owner, -1);
                weights.Clear();
                for (int i = 0; i < active.Count; i++)
                {
                    foreach (var vertex in active[i].vertices)
                    {
                        Link(vertex.owner, i, SharedVertexWeight);
                        vertex.owner = i;
                    }
                    foreach (int cell in active[i].cells)
                    {
                        Link(owner[cell], i, 1);
                        owner[cell] = i;
                    }
                }
                foreach (var piece in active)
                    foreach (var v in piece.vertices) v.owner = -1;

                var next = new List<Piece>();
                var paired = new bool[active.Count];
                var connected = new bool[active.Count];
                // Prefer compact neighbours. A round merges each piece at most once.
                foreach (var pair in weights.OrderByDescending(p =>
                    (float)p.Value / (active[p.Key.a].cells.Length + active[p.Key.b].cells.Length)))
                {
                    var (a, b) = pair.Key;
                    connected[a] = connected[b] = true;
                    if (paired[a] || paired[b]) continue;
                    paired[a] = paired[b] = true;
                    next.Add(new Piece(active[a], active[b]));
                }
                for (int i = 0; i < active.Count; i++)
                    if (!paired[i]) (connected[i] ? next : roots).Add(active[i]);
                active = next;
            }
            return roots;

            void Link(int a, int b, int weight)
            {
                if (a < 0 || a == b) return;
                weights.TryGetValue((a, b), out int previous);
                weights[(a, b)] = previous + weight;
            }
        }

        // The intersection is the exact additional cost of giving both children distinct UVs.
        // Plan the largest cuts first so an early fine split cannot consume the entire mesh budget.
        static bool PlanCut(Piece piece)
        {
            foreach (var v in piece.left.vertices) v.owner = 0;
            bool fits = true;
            foreach (var v in piece.right.vertices)
                if (v.owner == 0 && ++v.budget.planned > v.budget.available) fits = false;
            if (!fits)
                foreach (var v in piece.right.vertices)
                    if (v.owner == 0) v.budget.planned--;
            foreach (var v in piece.left.vertices) v.owner = -1;
            return fits;
        }

        // Charge a cut only if the same vertex is still needed outside this piece.
        // Previously placed pieces have already paid for their copy.
        static bool Reserve(Piece piece)
        {
            foreach (var f in piece.faces)
                foreach (var v in f.corners) v.remaining--;
            bool fits = true;
            foreach (var v in piece.vertices)
                if (v.remaining > 0 && --v.budget.available < 0) fits = false;
            if (!fits) Release(piece);
            return fits;
        }

        static void Release(Piece piece)
        {
            foreach (var v in piece.vertices)
                if (v.remaining > 0) v.budget.available++;
            foreach (var f in piece.faces)
                foreach (var v in f.corners) v.remaining++;
        }

        void PlaceGroups(List<Piece> roots, List<Piece> placed, int maxCells, bool planCuts)
        {
            var pending = new SortedDictionary<int, List<Piece>>();
            foreach (var root in roots) Enqueue(root);
            while (pending.Count > 0)
            {
                var batch = pending.First();
                pending.Remove(batch.Key);
                foreach (var piece in batch.Value.OrderByDescending(p => p.area))
                {
                    if (piece.left != null && piece.cells.Length > maxCells && (!planCuts || PlanCut(piece)))
                    {
                        Enqueue(piece.left);
                        Enqueue(piece.right);
                        continue;
                    }
                    if (Reserve(piece))
                    {
                        if (Move(piece.faces, piece.cells))
                        {
                            placed.Add(piece);
                            continue;
                        }
                        Release(piece);
                    }
                    if (piece.left == null) continue;
                    Enqueue(piece.left);
                    Enqueue(piece.right);
                }
            }

            void Enqueue(Piece piece)
            {
                int key = -piece.cells.Length;
                if (!pending.TryGetValue(key, out var list)) pending.Add(key, list = new List<Piece>());
                list.Add(piece);
            }
        }

        public bool Pack()
        {
            if (faces.Count == 0 || parents.All(p => p >= 0)) return false;
            var movable = new List<Face>();
            var fixedGroups = new List<Face[]>();
            foreach (var group in faces.GroupBy(f => Root(f.cells[0])))
            {
                if (target < size && group.All(f => f.mesh.CanSplit)) movable.AddRange(group);
                else if (!group.Any(f => f.pinned)) fixedGroups.Add(group.ToArray());
            }

            var roots = movable.Count == 0 ? new List<Piece>() : GroupTriangles(movable);
            var placed = new List<Piece>();
            int[] best = null;
            Vector2Int[] moves = null;
            double bestScore = 0;
            double totalArea = faces.Sum(f => (double)f.area);
            int side = target + Mathf.CeilToInt(guard * 2);
            // First plan cuts within the budget. Retry coarser groups with the actual cost of each
            // successful placement, since a pinned neighbour or a failed move changes that cost.
            for (int attempt = 0; attempt < (roots.Count == 0 ? 1 : 3); attempt++)
            {
                for (int i = placed.Count - 1; i >= 0; i--) Release(placed[i]);
                placed.Clear();
                Array.Clear(claims, 0, claims.Length);
                foreach (var face in faces)
                {
                    face.mesh.Moves[face.index] = Vector2Int.zero;
                    foreach (int cell in face.cells) claims[cell]++;
                }
                for (int i = 0; i < claims.Length; i++) sourceCells[i] = claims[i] == 0 ? -1 : i;
                foreach (var group in fixedGroups)
                    Move(group, group.SelectMany(f => f.cells).Distinct().ToArray());

                int maxCells = side * side << (attempt * 2);
                PlaceGroups(roots, placed, maxCells, attempt == 0);

                int moved = 0;
                double area = 0;
                foreach (var face in faces)
                    if (face.mesh.Moves[face.index] != Vector2Int.zero)
                    {
                        moved++;
                        area += face.area;
                    }
                // Count coverage in both UV space and triangle count so dense features still matter.
                double score = area / Math.Max(totalArea, 1e-8) + (double)moved / faces.Count;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = (int[])sourceCells.Clone();
                    moves = faces.Select(f => f.mesh.Moves[f.index]).ToArray();
                }
                if (moved == faces.Count) break;
            }
            if (best == null) return false;
            Array.Copy(best, sourceCells, best.Length);
            for (int i = 0; i < faces.Count; i++) faces[i].mesh.Moves[faces[i].index] = moves[i];
            if (!meshes.All(m => m.Plan(size))) return false;
            foreach (var mesh in meshes) mesh.Commit();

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

        bool Move(Face[] group, int[] cells)
        {
            int left = size, bottom = size, right = 0, top = 0;
            foreach (int cell in cells)
            {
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

        public Texture2D RepackFallback(Texture2D preview)
        {
            // Expand the already reduced preview by nearest neighbour. One texel per cell is
            // enough for point sampling. Coarser mips or DXT blocks would mix unrelated islands.
            int side = Math.Max(preview.width, size);
            int levels = 1;
            while ((side >> levels) >= size && levels < preview.mipmapCount) levels++;
            var result = new Texture2D(side, side, TextureFormat.RGBA32, levels, !preview.isDataSRGB)
            {
                filterMode = FilterMode.Point,
                anisoLevel = 0,
                wrapModeU = preview.wrapModeU,
                wrapModeV = preview.wrapModeV,
                alphaIsTransparency = preview.alphaIsTransparency
            };
            try
            {
                for (int level = 0; level < levels; level++)
                {
                    var pixels = preview.GetPixels32(level);
                    int sourceWidth = preview.width >> level;
                    int outputWidth = side >> level;
                    int cellWidth = outputWidth / size;
                    var output = result.GetPixelData<Color32>(level);
                    for (int y = 0; y < outputWidth; y++)
                    for (int x = 0; x < outputWidth; x++)
                    {
                        int cell = sourceCells[y / cellWidth * size + x / cellWidth];
                        int u = cell % size * sourceWidth / size + x % cellWidth;
                        int v = cell / size * sourceWidth / size + y % cellWidth;
                        output[y * outputWidth + x] = pixels[v * sourceWidth + u];
                    }
                }
                result.Apply(false, true);
                return result;
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(result);
                throw;
            }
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
