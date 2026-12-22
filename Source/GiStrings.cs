// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "String Lights Give Light": the light of the small glowing bulbs a map hangs by the hundred (the winter event's string
    // lights: 5000 - 18000 bulbs of 10 cm a map, one mesh each, no game light on them). Too small for the voxels and for rays,
    // so their light is worked out from where they hang (GISixStrings.cginc says how the two shares add up):
    //  - the bulbs in reach of each 1 m cell of the map, listed once a raid (on a worker thread) into textures, and for each bulb
    //    the two surfaces nearest it, which stop its light (a compute shader, when the 1 m voxels cover it and again when the
    //    0.5 m ones do);
    //  - their light further off, at points 1 m and 2 m apart round the camera (64 a side each): a compute shader works out a
    //    block of 8 x 8 x 8 points when the window first reaches it, walls in the way seen through the voxels, and once more when
    //    finer voxels cover it. A block done costs nothing until the window moves on.
    // Which bulbs: a mesh under 25 cm (VoxelScene leaves those out) of a material that glows (GiEmission), at least FewestCopies
    // of it on the map, not part of a lamp, most of them with none of the game's lamps on them. Those the game switches (GiLampGroups)
    // are kinds and clusters of their own, in the lists all the time: off, their colour is black and their clusters are passed over.
    internal static class GiStrings
    {
        public static int FewestCopies = 100;
        public static float Near = 1.25f, NearFade = 0.35f;   // m: how near a bulb lights a surface by itself; where that starts to give way
        public static float Reach = 16f;                      // m: how far a bulb's light goes
        public static int LookWork = 16;                      // sight lines looked along a frame, at most (x 512: one for each point of a block)
        public static int WallWork = 24;                      // bulbs whose surfaces are looked for a frame, at most

        private const int Points = 64, BlockPoints = 8, Blocks = Points / BlockPoints, Deep = Points + 2, Slots = Blocks * Blocks * Blocks;
        private const int Brick = 8, ListWidth = 2048, MostKinds = 16, MostPicked = 4096;
        private const float SmallCluster = 0.5f, BigCluster = 4f;   // m (GISixStrings.compute: STR_BIG)
        private const int MostShares = 56;                   // the most sight lines a point looks along: 48, and the 8 left open at the end
        private const float FaintRay = 3e-4f;                // (STR_FAINT)
        private static readonly float[] Spacing = { 1f, 2f };

        private sealed class Kind
        {
            public Mesh mesh;
            public Material mat;
            public int group;   // the game's switch for them (GiLampGroups), 0 = none
            public int lit;     // how many have a game lamp on them
            public readonly List<Vector4> at = new List<Vector4>();   // xyz = a bulb's middle, w = its size squared (1 = as the mesh is)
        }

        private struct Bulb { public Vector3 pos; public float size; public int kind, group; public Vector3 col; }

        // What the worker thread makes of the bulbs.
        private sealed class Layout
        {
            public Vector3 min;
            public int bx, by, bz, bricks, cellsWithBulbs, most;
            public float[] lists;                  // _GiStrList: the bricks, their cells, the cells' bulbs
            public Vector4[] bulbs;
            public Vector4[] clusters;             // two each: where, light; the small ones, then the big ones
            public int small, big;
            public Vector3[] bigMin;               // a big cluster's cell
            public float[] bigPower;               // its light at 1 m, the colours together
            public int[] bigGroup;                 // its bulbs' group
            public int[] bulbFirst, bulbCount;     // its bulbs
            public readonly HashSet<long>[] reached = { new HashSet<long>(), new HashSet<long>() };   // per spacing: the blocks any bulb reaches
            public double ms;
        }

        private static readonly Dictionary<(int mesh, int mat, int group), Kind> _kinds = new Dictionary<(int mesh, int mat, int group), Kind>();
        private static Task<Layout> _job;
        private static Layout _lay;
        private static Texture2D _list, _bulbIn;
        private static RenderTexture _bulb, _far;   // the bulbs and their surfaces; the points of both windows
        private static ComputeBuffer _clusters, _picks, _shares, _seen;
        private static readonly Vector4[] _cols = new Vector4[MostKinds], _colsNow = new Vector4[MostKinds], _win = new Vector4[2];   // (_colsNow: black for the kinds that are off)
        private static readonly int[] _colGroup = new int[MostKinds];

        // the window: per spacing and place in it, the block held there and how it was worked out
        private const byte Waiting = 255, Empty = 254;   // else the voxel volume the walls were looked for in
        private static readonly Vector3Int[][] _held = { new Vector3Int[Slots], new Vector3Int[Slots] };
        private static readonly byte[][] _state = { new byte[Slots], new byte[Slots] };
        private static readonly Vector3Int[] _middle = new Vector3Int[2];
        private static Vector4 _params;   // _GiStrP
        private static readonly uint[] _pick = new uint[MostPicked];
        private static int _fillC = -1, _fillSlot, _fillCount, _fillShares, _fillLooked;   // (_fillLooked -1: not planned yet)
        private static byte _fillState;
        private static Vector3Int _fillBlock;
        private static int _nextLook;
        private static bool _saidDone;
        private static byte[] _wallState;                  // per large cluster: the voxel volume its bulbs' surfaces were looked for in
        private static int _nextWalls, _wallNext, _wallDone;   // the place in the queue; how many of that one's bulbs are done
        private static readonly List<KeyValuePair<float, int>> _wallQueue = new List<KeyValuePair<float, int>>();   // how far off (squared), the cluster

        private static readonly int IdP = Shader.PropertyToID("_GiStrP"), IdMin = Shader.PropertyToID("_GiStrMin"), IdDim = Shader.PropertyToID("_GiStrDim"),
            IdList = Shader.PropertyToID("_GiStrList"), IdFar = Shader.PropertyToID("_GiStrFar"), IdOut = Shader.PropertyToID("_GiStrOut"), IdTo = Shader.PropertyToID("_GiStrTo"),
            IdBulb = Shader.PropertyToID("_GiStrBulb"), IdBulbIn = Shader.PropertyToID("_GiStrBulbIn"), IdOutWall = Shader.PropertyToID("_GiStrOutWall"),
            IdCol = Shader.PropertyToID("_GiStrCol"), IdWin = Shader.PropertyToID("_GiStrWin"), IdBlock = Shader.PropertyToID("_GiStrBlock"),
            IdFill = Shader.PropertyToID("_GiStrFill"), IdClus = Shader.PropertyToID("_GiStrClus"), IdPick = Shader.PropertyToID("_GiStrPick"),
            IdShares = Shader.PropertyToID("_GiStrShares"), IdSeen = Shader.PropertyToID("_GiStrSeen");

        // Lets go of the raid's bulbs (VoxelScene.Reset).
        public static void Reset()
        {
            _kinds.Clear();
            _job = null;
            _lay = null;
            _fillC = -1;
            _saidDone = false;
            Shader.SetGlobalVector(IdP, Vector4.zero);
            if (_list != null) Object.Destroy(_list);
            if (_bulbIn != null) Object.Destroy(_bulbIn);
            _list = _bulbIn = null;
            foreach (RenderTexture rt in new[] { _bulb, _far }) if (rt != null) { rt.Release(); Object.Destroy(rt); }
            _bulb = _far = null;
            foreach (ComputeBuffer b in new[] { _clusters, _picks, _shares, _seen }) b?.Release();
            _clusters = _picks = _shares = _seen = null;
        }

        //--- which bulbs ----------------------------------------------------------------------------------------

        // A mesh too small for the voxels, of one material: a bulb if that glows. full: the full-detail copy of its LOD
        // group. lit: one of the game's lamps is on it.
        public static void Consider(MeshRenderer r, Mesh mesh, Material mat, Matrix4x4 l2w, Bounds b, bool fixture, bool full, bool lit, int group)
        {
            if (GiAssets.StringsCompute == null || GiEmission.Of(mat) == null) return;
            if (fixture || !full || r.shadowCastingMode == ShadowCastingMode.ShadowsOnly || !(r.enabled || GiCulling.Culls(r))) return;
            var key = (mesh.GetInstanceID(), mat.GetInstanceID(), group);
            if (!_kinds.TryGetValue(key, out Kind k)) _kinds[key] = k = new Kind { mesh = mesh, mat = mat, group = group };
            if (lit) k.lit++;
            k.at.Add(new Vector4(b.center.x, b.center.y, b.center.z, Mathf.Pow(Mathf.Abs(l2w.determinant), 2f / 3f)));
        }

        // The map's meshes are all in: how much light each kind gives, and the lists made on a worker thread.
        public static void Build()
        {
            // (how many copies, and how many of them with a lamp: of a mesh and material on the whole map, whatever switches them)
            var copies = new Dictionary<(int, int), (int all, int lit)>();
            foreach (var e in _kinds)
            {
                copies.TryGetValue((e.Key.mesh, e.Key.mat), out (int all, int lit) n0);
                copies[(e.Key.mesh, e.Key.mat)] = (n0.all + e.Value.at.Count, n0.lit + e.Value.lit);
            }
            (int all, int lit) Copies(Kind k) => copies[(k.mesh.GetInstanceID(), k.mat.GetInstanceID())];
            var kinds = new List<Kind>();
            foreach (Kind k in _kinds.Values) if (Copies(k).all >= FewestCopies) kinds.Add(k);
            _kinds.Clear();
            if (kinds.Count == 0) return;
            kinds.Sort((a, b) => b.at.Count.CompareTo(a.at.Count));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var bulbs = new List<Bulb>();
            var said = new StringBuilder();
            int n = 0;
            System.Array.Clear(_cols, 0, _cols.Length);
            foreach (Kind k in kinds)
            {
                if (n >= MostKinds) break;
                string why = null;
                Vector3 power = Vector3.zero;
                if (2 * Copies(k).lit > Copies(k).all) why = Copies(k).lit + " of " + Copies(k).all + " have a lamp on them";
                else power = Power(k.mesh, k.mat, ref why) / Mathf.PI;
                said.Append("\n    ").Append(k.at.Count).Append(" x '").Append(k.mesh.name).Append("' (").Append(k.mat.name).Append(k.group == 0 ? "): " : GiLampGroups.On(k.group) ? ", switched on): " : ", switched off): ")
                    .Append(why == null ? "light at 1 m " + power.ToString("F4") : "left out, " + why);
                if (why != null || Mathf.Max(power.x, Mathf.Max(power.y, power.z)) <= 1e-6f) continue;
                _cols[n] = power;
                _colGroup[n] = k.group;
                foreach (Vector4 a in k.at)
                {
                    float size = Mathf.Min(a.w, 15f);
                    bulbs.Add(new Bulb { pos = a, size = size, kind = n, group = k.group, col = power * size });
                }
                n++;
            }
            Plugin.LogDetail("[TraceSix] String lights: " + bulbs.Count + " bulbs of " + n + " kinds, read in " + sw.ElapsedMilliseconds + " ms." + said);
            if (bulbs.Count == 0) return;
            Bulb[] all = bulbs.ToArray();
            float near = Near, reach = Reach;
            _job = Task.Run(() => Make(all, near, reach));
        }

        // A bulb's light as seen from any side on average: its glow (linear) x the area it shows (a quarter of its surface).
        private static Vector3 Power(Mesh mesh, Material mat, ref string why)
        {
            GiEmission.Glow g = GiEmission.Of(mat);
            GiGlass.MeshRead mr = GiGlass.ReadMesh(mesh);
            var tri = new List<int>();
            if (!GiGlass.SubTriangles(mesh, 0, mr, tri, ref why)) return Vector3.zero;
            Vector2[] uv = ReadUv(mesh);
            Color32[] tex = null;
            int w = 1, h = 1;
            if (g.tex0 != null)
            {
                if (uv == null) { why = "its texture coordinates are not readable"; return Vector3.zero; }
                w = Mathf.Min(g.tex0.width, 512);
                h = Mathf.Min(g.tex0.height, 512);
                tex = ReadTexture(g.tex0, w, h);
            }
            Vector2 scale = mat.HasProperty("_MainTex") ? mat.GetTextureScale("_MainTex") : Vector2.one;
            Vector2 offset = mat.HasProperty("_MainTex") ? mat.GetTextureOffset("_MainTex") : Vector2.zero;
            Vector3 sum = Vector3.zero;
            for (int i = 0; i + 2 < tri.Count; i += 3)
            {
                Vector3 a = mr.v[tri[i]], b = mr.v[tri[i + 1]], c = mr.v[tri[i + 2]];
                float area = 0.5f * Vector3.Cross(b - a, c - a).magnitude;
                Color t = Color.white;
                if (tex != null)
                {
                    Vector2 m = Vector2.Scale((uv[tri[i]] + uv[tri[i + 1]] + uv[tri[i + 2]]) / 3f, scale) + offset;
                    t = tex[Mathf.Min((int)(Mathf.Repeat(m.y, 1f) * h), h - 1) * w + Mathf.Min((int)(Mathf.Repeat(m.x, 1f) * w), w - 1)];
                }
                sum += area * new Vector3(Mathf.Pow(t.r * g.col0.x, 2.2f), Mathf.Pow(t.g * g.col0.y, 2.2f), Mathf.Pow(t.b * g.col0.z, 2.2f));
            }
            return sum * 0.25f;
        }

        private static Vector2[] ReadUv(Mesh mesh)
        {
            if (mesh.isReadable) { Vector2[] own = mesh.uv; return own.Length == mesh.vertexCount ? own : null; }
            if (!mesh.HasVertexAttribute(VertexAttribute.TexCoord0) || mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0) < 2) return null;
            int stream = mesh.GetVertexAttributeStream(VertexAttribute.TexCoord0), off = mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0);
            VertexAttributeFormat fmt = mesh.GetVertexAttributeFormat(VertexAttribute.TexCoord0);
            int one = fmt == VertexAttributeFormat.Float32 ? 4 : fmt == VertexAttributeFormat.Float16 || fmt == VertexAttributeFormat.UNorm16 ? 2 : 0;
            GraphicsBuffer vb = one > 0 ? mesh.GetVertexBuffer(stream) : null;
            if (vb == null) return null;
            byte[] raw;
            int stride;
            try
            {
                stride = vb.stride;
                raw = new byte[vb.count * stride];
                vb.GetData(raw);
            }
            finally { vb.Dispose(); }
            int n = mesh.vertexCount;
            if (raw.Length < n * stride || stride < off + 2 * one) return null;
            float At(int at) => fmt == VertexAttributeFormat.Float32 ? System.BitConverter.ToSingle(raw, at)
                              : fmt == VertexAttributeFormat.Float16 ? Mathf.HalfToFloat(System.BitConverter.ToUInt16(raw, at)) : System.BitConverter.ToUInt16(raw, at) / 65535f;
            var uv = new Vector2[n];
            for (int i = 0; i < n; i++) uv[i] = new Vector2(At(i * stride + off), At(i * stride + off + one));
            return uv;
        }

        // The game's textures are not readable: drawn into a target and read back from that.
        private static Color32[] ReadTexture(Texture t, int w, int h)
        {
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear), was = RenderTexture.active;
            var copy = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            try
            {
                Graphics.Blit(t, rt);
                RenderTexture.active = rt;
                copy.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                return copy.GetPixels32();
            }
            finally
            {
                RenderTexture.active = was;
                RenderTexture.ReleaseTemporary(rt);
                Object.Destroy(copy);
            }
        }

        //--- the lists (worker thread: no Unity objects) ---------------------------------------------------------

        private static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
        private static int Down(float v) => (int)System.Math.Floor(v);
        private static int Rows(int n) => System.Math.Max(1, (n + ListWidth - 1) / ListWidth);

        private static Layout Make(Bulb[] bulbs, float near, float reach)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var lay = new Layout();
            Vector3 lo = bulbs[0].pos, hi = lo;
            foreach (Bulb b in bulbs) { lo = Vector3.Min(lo, b.pos); hi = Vector3.Max(hi, b.pos); }
            lay.min = new Vector3(Down(lo.x - near), Down(lo.y - near), Down(lo.z - near));
            lay.bx = Down((hi.x + near - lay.min.x) / Brick) + 1;
            lay.by = Down((hi.y + near - lay.min.y) / Brick) + 1;
            lay.bz = Down((hi.z + near - lay.min.z) / Brick) + 1;
            var brick = new int[lay.bx * lay.by * lay.bz];   // its number + 1, 0 = no bulb in reach

            // the clusters: a cell's bulbs as one, where the bulb nearest their middle hangs (never inside what they hang round)
            var pos = new Vector3[bulbs.Length];
            var col = new Vector3[bulbs.Length];
            var group = new int[bulbs.Length];
            for (int i = 0; i < bulbs.Length; i++) { pos[i] = bulbs[i].pos; col[i] = bulbs[i].col; group[i] = bulbs[i].group; }
            Cluster(pos, col, group, SmallCluster, out Vector3[] sPos, out Vector3[] sCol, out int[] sGroup, out int[] bulbIn, out _);
            Cluster(sPos, sCol, sGroup, BigCluster, out Vector3[] bPos, out Vector3[] bCol, out lay.bigGroup, out int[] parent, out lay.bigMin);
            lay.small = sPos.Length;
            lay.big = bPos.Length;
            var bigFirst = new int[lay.big];   // a big one's small ones
            var bigCount = new int[lay.big];
            foreach (int p in parent) bigCount[p]++;
            for (int i = 1; i < lay.big; i++) bigFirst[i] = bigFirst[i - 1] + bigCount[i - 1];
            lay.bigPower = new float[lay.big];
            lay.clusters = new Vector4[2 * (lay.small + lay.big)];
            var next = (int[])bigFirst.Clone();
            for (int i = 0; i < lay.small; i++)
            {
                int at = next[parent[i]]++;
                lay.clusters[2 * at] = sPos[i];
                lay.clusters[2 * at + 1] = sCol[i];
            }
            for (int i = 0; i < lay.big; i++)
            {
                lay.clusters[2 * (lay.small + i)] = new Vector4(bPos[i].x, bPos[i].y, bPos[i].z, bigFirst[i]);
                lay.clusters[2 * (lay.small + i) + 1] = new Vector4(bCol[i].x, bCol[i].y, bCol[i].z, bigCount[i]);
                lay.bigPower[i] = bCol[i].x + bCol[i].y + bCol[i].z;
            }

            // the bulbs in the order of the large clusters
            lay.bulbFirst = new int[lay.big];
            lay.bulbCount = new int[lay.big];
            foreach (int s in bulbIn) lay.bulbCount[parent[s]]++;
            for (int i = 1; i < lay.big; i++) lay.bulbFirst[i] = lay.bulbFirst[i - 1] + lay.bulbCount[i - 1];
            next = (int[])lay.bulbFirst.Clone();
            var sorted = new Bulb[bulbs.Length];
            for (int i = 0; i < bulbs.Length; i++) sorted[next[parent[bulbIn[i]]]++] = bulbs[i];
            bulbs = sorted;
            lay.bulbs = new Vector4[Rows(bulbs.Length) * ListWidth];
            for (int i = 0; i < bulbs.Length; i++) lay.bulbs[i] = new Vector4(bulbs[i].pos.x, bulbs[i].pos.y, bulbs[i].pos.z, 16f * bulbs[i].kind + bulbs[i].size);

            // the bulbs in reach of each 1 m cell: counted, then laid out
            var counts = new List<int[]>();
            void EachCell(Bulb b, System.Action<int, int> take)
            {
                Vector3 p = b.pos - lay.min;
                for (int z = Down(p.z - near); z <= Down(p.z + near); z++)
                    for (int y = Down(p.y - near); y <= Down(p.y + near); y++)
                        for (int x = Down(p.x - near); x <= Down(p.x + near); x++)
                        {
                            float dx = System.Math.Max(System.Math.Max(x - p.x, p.x - x - 1f), 0f), dy = System.Math.Max(System.Math.Max(y - p.y, p.y - y - 1f), 0f),
                                  dz = System.Math.Max(System.Math.Max(z - p.z, p.z - z - 1f), 0f);
                            if (dx * dx + dy * dy + dz * dz >= near * near || x < 0 || y < 0 || z < 0) continue;
                            take((z / Brick * lay.by + y / Brick) * lay.bx + x / Brick, (z % Brick * Brick + y % Brick) * Brick + x % Brick);
                        }
            }
            foreach (Bulb b in bulbs)
                EachCell(b, (br, cell) =>
                {
                    if (brick[br] == 0) { counts.Add(new int[Brick * Brick * Brick]); brick[br] = counts.Count; }
                    counts[brick[br] - 1][cell]++;
                });
            lay.bricks = counts.Count;
            int BrickCells(int br) => brick.Length + (brick[br] - 1) * Brick * Brick * Brick;
            int total = brick.Length + counts.Count * Brick * Brick * Brick;
            foreach (int[] of in counts)
                foreach (int n in of)
                {
                    if (n == 0) continue;
                    total += n + 1;
                    lay.cellsWithBulbs++;
                    lay.most = System.Math.Max(lay.most, n);
                }
            lay.lists = new float[Rows(total) * ListWidth];
            int end = brick.Length + counts.Count * Brick * Brick * Brick;
            for (int br = 0; br < brick.Length; br++)
            {
                if (brick[br] == 0) continue;
                lay.lists[br] = BrickCells(br);
                for (int c = 0; c < Brick * Brick * Brick; c++)
                {
                    int n = counts[brick[br] - 1][c];
                    if (n == 0) continue;
                    lay.lists[BrickCells(br) + c] = end;
                    end += n + 1;
                }
            }
            for (int i = 0; i < bulbs.Length; i++)
            {
                int number = i;
                EachCell(bulbs[i], (br, cell) =>
                {
                    int list = (int)lay.lists[BrickCells(br) + cell];
                    lay.lists[list + (int)++lay.lists[list]] = number;
                });
            }

            // the blocks any of them reaches
            for (int c = 0; c < Spacing.Length; c++)
            {
                float side = BlockPoints * Spacing[c];
                foreach (Vector3 m in lay.bigMin)
                    for (int z = Down((m.z - reach) / side); z <= Down((m.z + BigCluster + reach) / side); z++)
                        for (int y = Down((m.y - reach) / side); y <= Down((m.y + BigCluster + reach) / side); y++)
                            for (int x = Down((m.x - reach) / side); x <= Down((m.x + BigCluster + reach) / side); x++)
                                if (Gap(m, BigCluster, new Vector3(x, y, z) * side, side) < reach) lay.reached[c].Add(Key(x, y, z));
            }
            lay.ms = sw.Elapsed.TotalMilliseconds;
            return lay;
        }

        // How far apart two cubes are (low corner, side).
        private static float Gap(Vector3 a, float sa, Vector3 b, float sb)
        {
            float x = System.Math.Max(System.Math.Max(b.x - a.x - sa, a.x - b.x - sb), 0f), y = System.Math.Max(System.Math.Max(b.y - a.y - sa, a.y - b.y - sb), 0f),
                  z = System.Math.Max(System.Math.Max(b.z - a.z - sa, a.z - b.z - sb), 0f);
            return (float)System.Math.Sqrt(x * x + y * y + z * z);
        }

        private static void Cluster(Vector3[] pos, Vector3[] col, int[] group, float size, out Vector3[] outPos, out Vector3[] outCol, out int[] outGroup, out int[] parent, out Vector3[] cellMin)
        {
            var index = new Dictionary<(long, int), int>();   // (one switched by the game never shares a cluster with others)
            var of = new List<int>();
            var mean = new List<Vector4>();
            var sum = new List<Vector3>();
            var min = new List<Vector3>();
            parent = new int[pos.Length];
            for (int i = 0; i < pos.Length; i++)
            {
                int x = Down(pos[i].x / size), y = Down(pos[i].y / size), z = Down(pos[i].z / size);
                var key = (Key(x, y, z), group[i]);
                if (!index.TryGetValue(key, out int at))
                {
                    index[key] = at = mean.Count;
                    of.Add(group[i]);
                    mean.Add(Vector4.zero);
                    sum.Add(Vector3.zero);
                    min.Add(new Vector3(x, y, z) * size);
                }
                float w = col[i].x + col[i].y + col[i].z;
                mean[at] += new Vector4(pos[i].x * w, pos[i].y * w, pos[i].z * w, w);
                sum[at] += col[i];
                parent[i] = at;
            }
            outPos = new Vector3[mean.Count];
            outCol = sum.ToArray();
            outGroup = of.ToArray();
            cellMin = min.ToArray();
            var best = new float[mean.Count];
            for (int i = 0; i < best.Length; i++) best[i] = float.MaxValue;
            for (int i = 0; i < pos.Length; i++)
            {
                Vector4 m = mean[parent[i]];
                float d = (pos[i] - new Vector3(m.x, m.y, m.z) / m.w).sqrMagnitude;
                if (d < best[parent[i]]) { best[parent[i]] = d; outPos[parent[i]] = pos[i]; }
            }
        }

        //--- every frame ----------------------------------------------------------------------------------------

        public static void Tick(Camera cam)
        {
            if (_job != null && _job.IsCompleted)
            {
                Task<Layout> job = _job;
                _job = null;
                if (job.IsFaulted) Plugin.MyLog.LogWarning("[TraceSix] String lights: their lists could not be made, they give no light: " + job.Exception.GetBaseException());
                else Upload(job.Result);
            }
            bool on = _lay != null && GiConfig.Strings.Value;
            _params.x = on ? GiConfig.StringsStrength.Value : 0f;
            Shader.SetGlobalVector(IdP, _params);
            if (!on || !GiConfig.Enabled.Value) return;
            Vector3 at = cam.transform.position;
            for (int c = 0; c < Spacing.Length; c++) Window(c, at);
            Shader.SetGlobalVectorArray(IdWin, _win);
            if (_fillC < 0 && (_nextLook <= Time.frameCount)) Next(at);
            if (_fillC >= 0) Fill();
            if (_nextWalls <= Time.frameCount) Walls(at);
        }

        private static void Upload(Layout lay)
        {
            _list = new Texture2D(ListWidth, lay.lists.Length / ListWidth, TextureFormat.RFloat, false, true) { name = "TraceSix String Light Lists", hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
            _list.SetPixelData(lay.lists, 0);
            _list.Apply(false, true);
            int rows = lay.bulbs.Length / ListWidth;
            _bulbIn = new Texture2D(ListWidth, rows, TextureFormat.RGBAFloat, false, true) { name = "TraceSix String Light Bulbs", hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
            _bulbIn.SetPixelData(lay.bulbs, 0);
            _bulbIn.Apply(false, true);
            _bulb = new RenderTexture(ListWidth, 3 * rows, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear) { name = "TraceSix String Light Bulbs + Surfaces", hideFlags = HideFlags.DontSave, enableRandomWrite = true, filterMode = FilterMode.Point };
            _bulb.Create();
            var none = new CommandBuffer { name = "TraceSix String Lights" };
            none.SetRenderTarget(_bulb);
            none.ClearRenderTarget(false, true, new Color(0f, 0f, 0f, 100f));   // (no surface known: nothing in the way)
            none.CopyTexture(_bulbIn, 0, 0, 0, 0, ListWidth, rows, _bulb, 0, 0, 0, 0);
            Graphics.ExecuteCommandBuffer(none);
            none.Release();
            _wallState = new byte[lay.big];
            for (int i = 0; i < _wallState.Length; i++) _wallState[i] = Waiting;
            _nextWalls = _wallNext = _wallDone = 0;
            _wallQueue.Clear();
            _params = new Vector4(0f, Near, NearFade, rows);
            _clusters = new ComputeBuffer(lay.clusters.Length, 16);
            _clusters.SetData(lay.clusters);
            _picks = new ComputeBuffer(MostPicked, 4);
            _shares = new ComputeBuffer(MostShares * BlockPoints * BlockPoints * BlockPoints, 64);
            _seen = new ComputeBuffer(MostShares * BlockPoints * BlockPoints * BlockPoints, 4);
            _far = new RenderTexture(Points, Points, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = "TraceSix String Light Points", hideFlags = HideFlags.DontSave, dimension = TextureDimension.Tex3D, volumeDepth = 4 * Spacing.Length * Deep,
                enableRandomWrite = true, wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear,
            };
            _far.Create();
            Shader.SetGlobalTexture(IdFar, _far);
            Shader.SetGlobalTexture(IdList, _list);
            Shader.SetGlobalTexture(IdBulb, _bulb);
            Shader.SetGlobalVector(IdMin, lay.min);
            Shader.SetGlobalVector(IdDim, new Vector4(lay.bx, lay.by, lay.bz, ListWidth));
            Colours();
            for (int c = 0; c < Spacing.Length; c++)
            {
                _middle[c] = new Vector3Int(int.MinValue, 0, 0);
                for (int s = 0; s < Slots; s++) { _held[c][s] = new Vector3Int(int.MinValue, 0, 0); _state[c][s] = Waiting; }
            }
            Plugin.LogDetail("[TraceSix] String lights: listed in " + lay.ms.ToString("F0") + " ms (worker thread): " + lay.cellsWithBulbs + " cells of 1 m with bulbs in reach (at most "
                + lay.most + "), " + lay.bricks + " bricks, " + lay.small + " clusters in " + lay.big + " large ones; textures "
                + ((lay.lists.Length * 4L + lay.bulbs.Length * 64L + 8L * Points * Points * 4 * Spacing.Length * Deep) / 1048576f).ToString("F0") + " MB.");
            lay.lists = null;
            lay.clusters = null;
            lay.bulbs = null;
            _lay = lay;
        }

        private static void Colours()
        {
            for (int i = 0; i < MostKinds; i++) _colsNow[i] = GiLampGroups.On(_colGroup[i]) ? _cols[i] : Vector4.zero;
            Shader.SetGlobalVectorArray(IdCol, _colsNow);
        }

        // A group was switched on or off (GiLampGroups): its bulbs' own light at once, the light further off block by block, the
        // nearest first; each holds what it had until then.
        public static void Switched(int group)
        {
            if (_lay == null) return;   // (still being listed: they are taken as they are when that is done)
            Colours();
            _fillC = -1;
            _nextLook = 0;
            _saidDone = false;
            for (int c = 0; c < Spacing.Length; c++)
            {
                float side = BlockPoints * Spacing[c];
                for (int s = 0; s < Slots; s++)
                {
                    if (_state[c][s] == Empty || _state[c][s] == Waiting) continue;
                    for (int i = 0; i < _lay.big; i++)
                    {
                        if (_lay.bigGroup[i] != group || Gap(_lay.bigMin[i], BigCluster, (Vector3)_held[c][s] * side, side) >= Reach) continue;
                        _state[c][s] = Waiting;
                        break;
                    }
                }
            }
        }

        private static int Slot(Vector3Int b) => ((b.z & (Blocks - 1)) * Blocks + (b.y & (Blocks - 1))) * Blocks + (b.x & (Blocks - 1));

        // The window follows the camera a block at a time; a place that now holds another block is emptied at once.
        private static void Window(int c, Vector3 at)
        {
            float side = BlockPoints * Spacing[c];
            var mid = new Vector3Int(Mathf.FloorToInt(at.x / side + 0.5f), Mathf.FloorToInt(at.y / side + 0.5f), Mathf.FloorToInt(at.z / side + 0.5f));
            if (mid == _middle[c]) return;
            _middle[c] = mid;
            _win[c] = new Vector4(mid.x * side, mid.y * side, mid.z * side, Spacing[c]);
            _nextLook = 0;
            ComputeShader cs = GiAssets.StringsCompute;
            int kernel = GiAssets.StringsClear;
            cs.SetTexture(kernel, IdOut, _far);
            cs.SetFloat(IdTo, 4f * c);
            for (int z = -Blocks / 2; z < Blocks / 2; z++)
                for (int y = -Blocks / 2; y < Blocks / 2; y++)
                    for (int x = -Blocks / 2; x < Blocks / 2; x++)
                    {
                        Vector3Int b = mid + new Vector3Int(x, y, z);
                        int s = Slot(b);
                        if (_held[c][s] == b) continue;
                        _held[c][s] = b;
                        bool reached = _lay.reached[c].Contains(Key(b.x, b.y, b.z));
                        _state[c][s] = reached ? Waiting : Empty;
                        cs.SetVector(IdBlock, new Vector4(b.x, b.y, b.z, Spacing[c]));
                        cs.SetVector(IdFill, new Vector4(0f, 0f, 0f, reached ? 0f : 1f));   // (no bulb in reach: it holds no light, and that is known)
                        cs.Dispatch(kernel, 1, 1, 1);
                    }
        }

        // The nearest block still to be worked out; with none, the nearest one a finer voxel volume covers by now.
        private static void Next(Vector3 at)
        {
            if (!VoxelScene.RoomsBuilt) return;
            float best = float.MaxValue;
            bool bestWaits = false;
            int waiting = 0;
            for (int c = 0; c < Spacing.Length; c++)
            {
                float side = BlockPoints * Spacing[c];
                for (int s = 0; s < Slots; s++)
                {
                    byte st = _state[c][s];
                    if (st == Empty) continue;
                    bool waits = st == Waiting;
                    if (waits) waiting++;
                    if (bestWaits && !waits) continue;
                    if (!waits && st == 0) continue;
                    Vector3 m = ((Vector3)_held[c][s] + Vector3.one * 0.5f) * side;
                    float d = (m - at).sqrMagnitude;
                    if (d >= best && waits == bestWaits) continue;
                    int level = VoxelScene.FinestAt(m, 0.5f * side);
                    if (level > 2 || (!waits && level >= st)) continue;
                    best = d;
                    bestWaits = waits;
                    _fillC = c;
                    _fillSlot = s;
                    _fillState = (byte)level;
                }
            }
            if (_fillC < 0)
            {
                _nextLook = Time.frameCount + 30;
                if (waiting == 0 && !_saidDone)
                {
                    _saidDone = true;
                    Plugin.LogDetail("[TraceSix] String lights: their light round the camera is worked out.");
                }
                return;
            }
            _fillBlock = _held[_fillC][_fillSlot];
            _fillLooked = -1;
            _fillCount = Gather(_fillBlock, BlockPoints * Spacing[_fillC]);
            _picks.SetData(_pick, 0, 0, Mathf.Max(_fillCount, 1));
        }

        // The large clusters in reach of a block, into _pick; the most sight lines a point of it is worth (by about how much light
        // reaches it).
        private static int Gather(Vector3Int block, float side)
        {
            Vector3 lo = (Vector3)block * side;
            int n = 0;
            float light = 0f;
            for (int i = 0; i < _lay.big; i++)
            {
                if (!GiLampGroups.On(_lay.bigGroup[i])) continue;
                float d = Gap(_lay.bigMin[i], BigCluster, lo, side);
                if (d >= Reach) continue;
                light += _lay.bigPower[i] / Mathf.Max(d * d, 1f);
                if (n < MostPicked) _pick[n++] = (uint)(_lay.small + i);
            }
            _fillShares = Mathf.Clamp(Mathf.CeilToInt(light / FaintRay), 2, MostShares - 8) + 8;
            return n;
        }

        // The surfaces nearest the bulbs, large cluster by large cluster: the nearest ones not looked at yet, or only in coarser voxels.
        private static void Walls(Vector3 at)
        {
            if (!VoxelScene.RoomsBuilt) return;
            if (_wallNext >= _wallQueue.Count)
            {
                _wallQueue.Clear();
                _wallNext = 0;
                for (int i = 0; i < _wallState.Length; i++)
                {
                    if (_wallState[i] == 0) continue;
                    Vector3 m = _lay.bigMin[i] + Vector3.one * (0.5f * BigCluster);
                    float d = (m - at).sqrMagnitude;
                    if (d > 100f * 100f) continue;
                    int level = VoxelScene.FinestAt(m, 0.5f * BigCluster + Near);
                    if (level <= 1 && level < _wallState[i]) _wallQueue.Add(new KeyValuePair<float, int>(d, i));
                }
                _wallQueue.Sort((a, b) => a.Key.CompareTo(b.Key));
                if (_wallQueue.Count > 32) _wallQueue.RemoveRange(32, _wallQueue.Count - 32);   // (looked again where you are by then)
                if (_wallQueue.Count == 0) { _nextWalls = Time.frameCount + 15; return; }
            }
            ComputeShader cs = GiAssets.StringsCompute;
            int kernel = GiAssets.StringsWalls;
            for (int room = WallWork; room > 0 && _wallNext < _wallQueue.Count;)
            {
                int pick = _wallQueue[_wallNext].Value, n = Mathf.Min(_lay.bulbCount[pick] - _wallDone, room);
                int level = VoxelScene.FinestAt(_lay.bigMin[pick] + Vector3.one * (0.5f * BigCluster), 0.5f * BigCluster + Near);
                if (level > 1) { _wallNext++; _wallDone = 0; continue; }   // (the voxels have moved on from it)
                cs.SetTexture(kernel, IdOutWall, _bulb);
                cs.SetTexture(kernel, IdBulbIn, _bulbIn);
                cs.SetVector(IdP, _params);
                cs.SetVector(IdDim, new Vector4(_lay.bx, _lay.by, _lay.bz, ListWidth));
                cs.SetVector(IdFill, new Vector4(n, _lay.bulbFirst[pick] + _wallDone, 0f, 0f));
                cs.Dispatch(kernel, n, 1, 1);
                room -= n;
                _wallDone += n;
                if (_wallDone < _lay.bulbCount[pick]) return;
                _wallState[pick] = (byte)level;
                _wallNext++;
                _wallDone = 0;
            }
        }

        private static void Fill()
        {
            if (_held[_fillC][_fillSlot] != _fillBlock) { _fillC = -1; return; }   // (the window has moved on from it)
            const int Groups = BlockPoints * BlockPoints * BlockPoints / 64;
            ComputeShader cs = GiAssets.StringsCompute;
            cs.SetVector(IdP, _params);
            cs.SetVector(IdBlock, new Vector4(_fillBlock.x, _fillBlock.y, _fillBlock.z, Spacing[_fillC]));
            cs.SetVector(IdFill, new Vector4(_fillCount, _fillShares, Reach, Mathf.Max(_fillLooked, 0)));
            if (_fillLooked < 0)
            {
                Use(cs, GiAssets.StringsPlan, true);
                cs.SetBuffer(GiAssets.StringsPlan, IdPick, _picks);
                cs.Dispatch(GiAssets.StringsPlan, Groups, 1, 1);
                _fillLooked = 0;
                return;
            }
            int now = Mathf.Min(LookWork, _fillShares - _fillLooked);
            Use(cs, GiAssets.StringsLook, false);
            cs.Dispatch(GiAssets.StringsLook, now * Groups, 1, 1);
            _fillLooked += now;
            if (_fillLooked < _fillShares) return;
            Use(cs, GiAssets.StringsSum, false);
            cs.SetTexture(GiAssets.StringsSum, IdOut, _far);
            cs.SetFloat(IdTo, 4f * _fillC);
            cs.Dispatch(GiAssets.StringsSum, Groups, 1, 1);
            _state[_fillC][_fillSlot] = _fillState;
            _fillC = -1;
        }

        private static void Use(ComputeShader cs, int kernel, bool plan)
        {
            cs.SetBuffer(kernel, IdShares, _shares);
            if (plan) cs.SetBuffer(kernel, IdClus, _clusters);
            else cs.SetBuffer(kernel, IdSeen, _seen);
        }
    }
}
