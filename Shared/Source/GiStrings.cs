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
    // The long thin strips that glow (GiEmission.IsStrip: a line of light round a roof's edge) are lit the same way, with "Glowing
    // Surfaces Give Light": as points along them, each lighting what is in front of it. A ray meets one so rarely that their light
    // came in splotches. No brighter than StripMost; String Light Strength is not theirs. Shorter or thicker ones (light bars: some maps
    // have hundreds) are a few points each, BarStep apart, and have no share close by: that one's price is each point's.
    internal static class GiStrings
    {
        public static int FewestCopies = 100;
        public static float Near = 1.25f, NearFade = 0.35f;   // m: how near a bulb lights a surface by itself; where that starts to give way
        public static float Reach = 16f;                      // m: how far a bulb's light goes
        public static int LookWork = 16;                      // sight lines looked along a frame, at most (x 512: one for each point of a block)
        public static int WallWork = 24;                      // bulbs whose surfaces are looked for a frame, at most
        public static float StripMost = 1f;                   // the brightest a strip's light is worked out from (the game's numbers: about snow in the sun)

        private const int Points = 64, BlockPoints = 8, Blocks = Points / BlockPoints, Deep = Points + 2, Slots = Blocks * Blocks * Blocks;
        private const int Brick = 8, ListWidth = 2048, MostKinds = 32, MostPicked = 4096;
        private const float SmallCluster = 0.5f, BigCluster = 4f;   // m (GISixStrings.compute: STR_BIG)
        private const int MostShares = 56;                   // the most sight lines a point looks along: 48, and the 8 left open at the end
        private const float FaintRay = 3e-4f;                // (STR_FAINT)
        private static readonly float[] Spacing = { 1f, 2f };
        private const float StripStep = 0.25f, StripSlice = 0.05f, StripAhead = 0.05f;   // m: a strip's points this far apart, summed from slices this wide, this far in front of it
        private const float BarStep = 1f, BarSlice = 0.2f;   // m: the same of a bar
        private const float StripFar = 100f;                 // m: further than this from every strip (and no bulbs) nothing is worked out
        private const int Strips = 1 << 16;                  // a tag: the game's switch (GiLampGroups), + for a strip this x (1 + about which way it faces)

        private sealed class Kind
        {
            public Mesh mesh;
            public Material mat;
            public int group;   // the game's switch for them (GiLampGroups), 0 = none
            public int lit;     // how many have a game lamp on them
            public readonly List<Vector4> at = new List<Vector4>();   // xyz = a bulb's middle, w = its size squared (1 = as the mesh is)
        }

        private struct Bulb { public Vector3 pos, way; public float size; public int kind, tag; public Vector3 col; public bool bar; }   // way: a strip's facing; bar: no share close by

        private sealed class Strip
        {
            public Mesh mesh;
            public Material mat;
            public int group;
            public Vector3[] corners;   // three a triangle, in the world
            public int[] verts;         // which of the mesh's vertices they are
            public bool bar;            // short or thick: few points, none of its light close by
            // read for the worker thread:
            public string name;
            public int matId;
            public Vector4 glow;        // GiEmission.Glow.col0
            public Vector2[] uv;
            public Vector2 scale, offset;
            public Color32[] px;        // the material's texture, w x h
            public int w = 1, h = 1;
            public bool hidden;         // out of sight as the map was read (for the log)
        }

        private struct StripPoint { public Vector3 pos, way, light; public int tag; public bool bar; }

        // What the worker thread makes of the bulbs.
        private sealed class Layout
        {
            public Vector3 min;
            public int bx, by, bz, bricks, cellsWithBulbs, most;
            public float[] lists;                  // _GiStrList: the bricks, their cells, the cells' bulbs
            public Vector4[] bulbs;                // _GiStrBulbIn: the bulbs, then a strip's points' facings (w 0; 100 = not a strip's)
            public bool hasBulbs, hasStrips;
            public Vector4[] cols;                 // the kinds' light and tags
            public int[] colTag;
            public string strips, failed;          // for the log
            public Vector4[] clusters;             // three each: where, light, facing (w 1 = a strip's); the small ones, then the big ones
            public int small, big;
            public Vector3[] bigMin;               // a big cluster's cell
            public float[] bigPower;               // its light at 1 m, the colours together
            public int[] bigTag;                   // its bulbs' tag
            public int[] bulbFirst, bulbCount;     // its bulbs
            public readonly HashSet<long>[] reached = { new HashSet<long>(), new HashSet<long>() };   // per spacing: the blocks any bulb reaches
            public double ms;
        }

        private static readonly Dictionary<(int mesh, int mat, int group), Kind> _kinds = new Dictionary<(int mesh, int mat, int group), Kind>();
        private static readonly List<Strip> _strips = new List<Strip>();
        private static bool _bulbsOn, _stripsOn, _stripNear;
        private static float _stripShare = 1f;     // undoes String Light Strength (_GiStrP.x) for the strips
        private static int _nextStripLook;
        private static Task<Layout> _job;
        private static Layout _lay;
        private static Texture2D _list, _bulbIn;
        private static RenderTexture _bulb, _far;   // the bulbs and their surfaces; the points of both windows
        private static ComputeBuffer _clusters, _picks, _shares, _seen;
        private static readonly Vector4[] _cols = new Vector4[MostKinds], _colsNow = new Vector4[MostKinds], _win = new Vector4[2];   // (_colsNow: black for the kinds that are off)
        private static readonly int[] _colTag = new int[MostKinds];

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
            _strips.Clear();
            _nextStripLook = 0;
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

        // A long thin glowing strip (GiEmission.Allowed): the triangles of one material of a mesh, in the world.
        public static bool TakesStrips => GiAssets.StringsCompute != null;
        public static void Consider(Mesh mesh, Material mat, int group, Vector3[] corners, int[] verts, bool bar, bool hidden) =>
            _strips.Add(new Strip { mesh = mesh, mat = mat, group = group, corners = corners, verts = verts, bar = bar, hidden = hidden });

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
            if (kinds.Count == 0 && _strips.Count == 0) return;
            kinds.Sort((a, b) => b.at.Count.CompareTo(a.at.Count));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var bulbs = new List<Bulb>();
            var said = new StringBuilder();
            int n = 0;
            var cols = new Vector4[MostKinds];
            var tags = new int[MostKinds];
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
                cols[n] = power;
                tags[n] = k.group;
                foreach (Vector4 a in k.at)
                {
                    float size = Mathf.Min(a.w, 15f);
                    bulbs.Add(new Bulb { pos = a, size = size, kind = n, tag = k.group, col = power * size });
                }
                n++;
            }
            if (kinds.Count > 0) Plugin.LogDetail("[TraceSix] String lights: " + bulbs.Count + " bulbs of " + n + " kinds, read in " + sw.ElapsedMilliseconds + " ms." + said);
            Strip[] strips = _strips.ToArray();
            _strips.Clear();
            sw.Restart();
            Read(strips);
            long read = sw.ElapsedMilliseconds;
            if (bulbs.Count == 0 && strips.Length == 0) return;
            float near = Near, reach = Reach;
            _job = Task.Run(() =>
            {
                string told = null, failed = null;
                if (strips.Length > 0) told = AddStrips(strips, bulbs, n, cols, tags, read, ref failed);
                Layout lay = bulbs.Count > 0 ? Make(bulbs.ToArray(), near, reach) : new Layout();
                lay.cols = cols;
                lay.colTag = tags;
                lay.strips = told;
                lay.failed = failed;
                return lay;
            });
        }

        // What the strips' meshes and materials hold (the main thread's part: PointsOf does the rest).
        private static void Read(Strip[] strips)
        {
            var uvs = new Dictionary<int, Vector2[]>();
            var maps = new Dictionary<int, (Color32[] px, int w, int h)>();
            foreach (Strip s in strips)
            {
                s.name = "'" + s.mesh.name + "' (" + s.mat.name + ")";
                s.matId = s.mat.GetInstanceID();
                try
                {
                    GiEmission.Glow g = GiEmission.Of(s.mat);
                    s.glow = g.col0;
                    if (!uvs.TryGetValue(s.mesh.GetInstanceID(), out s.uv)) uvs[s.mesh.GetInstanceID()] = s.uv = ReadUv(s.mesh);
                    if (g.tex0 != null)
                    {
                        if (!maps.TryGetValue(g.tex0.GetInstanceID(), out (Color32[] px, int w, int h) map))
                        {
                            map.w = Mathf.Min(g.tex0.width, 512);
                            map.h = Mathf.Min(g.tex0.height, 512);
                            map.px = ReadTexture(g.tex0, map.w, map.h);
                            maps[g.tex0.GetInstanceID()] = map;
                        }
                        (s.px, s.w, s.h) = map;
                    }
                    s.scale = s.mat.HasProperty("_MainTex") ? s.mat.GetTextureScale("_MainTex") : Vector2.one;
                    s.offset = s.mat.HasProperty("_MainTex") ? s.mat.GetTextureOffset("_MainTex") : Vector2.zero;
                }
                catch (System.Exception e)
                {
                    s.corners = new Vector3[0];
                    Plugin.MyLog.LogWarning("[TraceSix] The glowing strip " + s.name + " could not be read (" + e.GetType().Name + ": " + e.Message + "): it gives no light.");
                }
                s.mesh = null;
                s.mat = null;
            }
        }

        // The strips as points, a kind for each material (and switch): its light on average, how much of it a point has in its size.
        // (Worker thread, from here to PointsOf: no Unity objects.) Returns what the log says of them.
        private static string AddStrips(Strip[] strips, List<Bulb> bulbs, int n, Vector4[] cols, int[] tags, long read, ref string failed)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var said = new StringBuilder();
            var byKind = new Dictionary<(int mat, int group), List<StripPoint>>();
            int first = bulbs.Count, firstKind = n, bars = 0;
            foreach (Strip s in strips)
            {
                if (s.bar) bars++;
                var key = (s.matId, s.group);
                if (!byKind.TryGetValue(key, out List<StripPoint> points)) byKind[key] = points = new List<StripPoint>();
                int was = points.Count;
                try { PointsOf(s, points); }
                catch (System.Exception e) { failed = failed ?? "The glowing strip " + s.name + " could not be worked out (" + e.GetType().Name + ": " + e.Message + "): it gives no light."; }
                if (was < points.Count && said.Length < 2000)
                    said.Append("\n    ").Append(s.name).Append(" at ").Append(Down(points[was].pos.x + 0.5f)).Append(", ").Append(Down(points[was].pos.y + 0.5f)).Append(", ").Append(Down(points[was].pos.z + 0.5f))
                        .Append(": ").Append(points.Count - was).Append(s.bar ? " points, a bar" : " points").Append(s.hidden ? ", out of sight as the map was read" : "");
            }
            foreach (var e in byKind)
            {
                float most = 0f;
                Vector3 sum = Vector3.zero;
                foreach (StripPoint p in e.Value) { sum += p.light; most = Mathf.Max(most, p.light.x + p.light.y + p.light.z); }
                if (most <= 1e-7f) continue;
                int kind = Mathf.Min(n, MostKinds - 1);   // (more kinds than there is room for: the last ones share a colour)
                if (kind == n) n++;
                cols[kind] = sum / (sum.x + sum.y + sum.z) * (most / (8f * Mathf.PI));
                tags[kind] = Strips | e.Key.group;
                foreach (StripPoint p in e.Value)
                    bulbs.Add(new Bulb { pos = p.pos, way = p.way, size = 8f * (p.light.x + p.light.y + p.light.z) / most, kind = kind, tag = p.tag, col = p.light / Mathf.PI, bar = p.bar });
            }
            return "Glowing strips: " + strips.Length + " long thin ones (" + bars + " of them bars), lit as " + (bulbs.Count - first) + " points of " + (n - firstKind) + " kinds, read in " + read + " ms, worked out in "
                + sw.ElapsedMilliseconds + " ms (worker thread)." + said;
        }

        // A strip's points: its triangles in thin slices along their longest side, the slices of a StripStep cell that face one way
        // as one point. Each slice's light: its glow there, no brighter than StripMost (linear), x its area.
        private static void PointsOf(Strip s, List<StripPoint> into)
        {
            Vector2[] uv = s.uv;
            Vector3 mean = Vector3.zero;   // (texture coordinates that cannot be read: the map's mean)
            if (uv == null && s.px != null)
            {
                foreach (Color32 c in s.px) mean += Light(c, s.glow);
                mean /= s.px.Length;
            }
            var cells = new Dictionary<(long, int), int>();
            var weight = new List<float>();
            int start = into.Count;
            float step = s.bar ? BarStep : StripStep, slice = s.bar ? BarSlice : StripSlice;
            for (int t = 0; t + 2 < s.corners.Length; t += 3)
            {
                Vector3 facing = Vector3.Cross(s.corners[t + 1] - s.corners[t], s.corners[t + 2] - s.corners[t]);
                float area = 0.5f * facing.magnitude;
                if (area < 1e-7f) continue;
                facing.Normalize();
                Vector3 about = s.bar ? Main(facing) : facing;
                int tag = Strips * (1 + Side(about.x) + 3 * Side(about.y) + 9 * Side(about.z)) | s.group;
                // a - b its longest side, c across from it, over the place f of the way along
                int o = 0;
                float longest = 0f;
                for (int k = 0; k < 3; k++)
                {
                    float l = (s.corners[t + (k + 1) % 3] - s.corners[t + k]).magnitude;
                    if (l > longest) { longest = l; o = k; }
                }
                int ia = t + o, ib = t + (o + 1) % 3, ic = t + (o + 2) % 3;
                Vector3 a = s.corners[ia], b = s.corners[ib], c3 = s.corners[ic];
                float f = Mathf.Clamp(Vector3.Dot(c3 - a, b - a) / (longest * longest), 0.001f, 0.999f);
                int slices = Mathf.Clamp(Mathf.CeilToInt(longest / slice), 1, 4000);
                for (int k = 0; k < slices; k++)
                {
                    float u = (k + 0.5f) / slices, wide = u < f ? u / f : (1f - u) / (1f - f);
                    // (the middle of the slice, as shares of the three corners)
                    float wc = 0.5f * wide, wa = 0.5f * (1f - u) + 0.5f * (u < f ? 1f - wide : 0f), wb = 0.5f * u + 0.5f * (u < f ? 0f : 1f - wide);
                    Vector3 light = uv == null && s.px != null ? mean : Light(White, s.glow);
                    if (uv != null && s.px != null)
                    {
                        Vector2 m = Vector2.Scale(uv[s.verts[ia]] * wa + uv[s.verts[ib]] * wb + uv[s.verts[ic]] * wc, s.scale) + s.offset;
                        light = Light(s.px[Mathf.Min((int)(Mathf.Repeat(m.y, 1f) * s.h), s.h - 1) * s.w + Mathf.Min((int)(Mathf.Repeat(m.x, 1f) * s.w), s.w - 1)], s.glow);
                    }
                    float part = area * 2f * wide / slices;
                    Vector3 p = a * wa + b * wb + c3 * wc;
                    var key = (Key(Down(p.x / step), Down(p.y / step), Down(p.z / step)), tag);
                    if (!cells.TryGetValue(key, out int at))
                    {
                        cells[key] = at = into.Count;
                        into.Add(new StripPoint { tag = tag, bar = s.bar });
                        weight.Add(0f);
                    }
                    StripPoint sp = into[at];
                    sp.pos += p * part;
                    sp.way += facing * part;
                    sp.light += light * part;
                    into[at] = sp;
                    weight[at - start] += part;
                }
            }
            for (int i = start; i < into.Count; i++)
            {
                StripPoint sp = into[i];
                sp.way.Normalize();
                sp.pos = sp.pos / weight[i - start] + sp.way * StripAhead;
                into[i] = sp;
            }
        }

        // The axis it faces most.
        private static Vector3 Main(Vector3 v)
        {
            float x = Mathf.Abs(v.x), y = Mathf.Abs(v.y), z = Mathf.Abs(v.z);
            return y >= x && y >= z ? new Vector3(0f, Mathf.Sign(v.y), 0f) : x >= z ? new Vector3(Mathf.Sign(v.x), 0f, 0f) : new Vector3(0f, 0f, Mathf.Sign(v.z));
        }

        private static int Side(float v) => v > 0.38f ? 2 : v < -0.38f ? 0 : 1;

        private static readonly Color32 White = new Color32(255, 255, 255, 255);

        private static Vector3 Light(Color32 t, Vector4 glow)
        {
            var c = new Vector3(t.r / 255f * glow.x, t.g / 255f * glow.y, t.b / 255f * glow.z);
            c *= Mathf.Min(1f, StripMost / Mathf.Max(c.x, Mathf.Max(c.y, Mathf.Max(c.z, 1e-6f))));
            return new Vector3(Mathf.Pow(c.x, 2.2f), Mathf.Pow(c.y, 2.2f), Mathf.Pow(c.z, 2.2f));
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
            if (mesh.isReadable) { Vector2[] own = mesh.uv.Copied(); return own.Length == mesh.vertexCount ? own : null; }
            if (!mesh.HasVertexAttribute(VertexAttribute.TexCoord0) || mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0) < 2) return null;
            int stream = mesh.GetVertexAttributeStream(VertexAttribute.TexCoord0), off = mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0);
            VertexAttributeFormat fmt = mesh.GetVertexAttributeFormat(VertexAttribute.TexCoord0);
            int one = fmt == VertexAttributeFormat.Float32 ? 4 : fmt == VertexAttributeFormat.Float16 || fmt == VertexAttributeFormat.UNorm16 ? 2 : 0;
            GraphicsBuffer vb = one > 0 ? mesh.VertexBuffer(stream) : null;
            if (vb == null) return null;
            byte[] raw;
            int stride;
            try
            {
                stride = vb.stride;
                raw = new byte[vb.count * stride];
                vb.Read(raw);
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
                return copy.GetPixels32().Copied();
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
            var way = new Vector3[bulbs.Length];
            var tag = new int[bulbs.Length];
            for (int i = 0; i < bulbs.Length; i++)
            {
                pos[i] = bulbs[i].pos;
                col[i] = bulbs[i].col;
                way[i] = bulbs[i].way;
                tag[i] = bulbs[i].tag;
                if (tag[i] >= Strips) lay.hasStrips = true; else lay.hasBulbs = true;
            }
            Cluster(pos, col, way, tag, SmallCluster, out Vector3[] sPos, out Vector3[] sCol, out Vector3[] sWay, out int[] sTag, out int[] bulbIn, out _);
            Cluster(sPos, sCol, sWay, sTag, BigCluster, out Vector3[] bPos, out Vector3[] bCol, out Vector3[] bWay, out lay.bigTag, out int[] parent, out lay.bigMin);
            Vector4 Facing(Vector3 v, int t) => new Vector4(v.x, v.y, v.z, t >= Strips ? 1f : 0f);
            lay.small = sPos.Length;
            lay.big = bPos.Length;
            var bigFirst = new int[lay.big];   // a big one's small ones
            var bigCount = new int[lay.big];
            foreach (int p in parent) bigCount[p]++;
            for (int i = 1; i < lay.big; i++) bigFirst[i] = bigFirst[i - 1] + bigCount[i - 1];
            lay.bigPower = new float[lay.big];
            lay.clusters = new Vector4[3 * (lay.small + lay.big)];
            var next = (int[])bigFirst.Clone();
            for (int i = 0; i < lay.small; i++)
            {
                int at = next[parent[i]]++;
                lay.clusters[3 * at] = sPos[i];
                lay.clusters[3 * at + 1] = sCol[i];
                lay.clusters[3 * at + 2] = Facing(sWay[i], sTag[i]);
            }
            for (int i = 0; i < lay.big; i++)
            {
                lay.clusters[3 * (lay.small + i)] = new Vector4(bPos[i].x, bPos[i].y, bPos[i].z, bigFirst[i]);
                lay.clusters[3 * (lay.small + i) + 1] = new Vector4(bCol[i].x, bCol[i].y, bCol[i].z, bigCount[i]);
                lay.clusters[3 * (lay.small + i) + 2] = Facing(bWay[i], lay.bigTag[i]);
                lay.bigPower[i] = bCol[i].x + bCol[i].y + bCol[i].z;
            }

            // the bulbs in the order of the large clusters
            lay.bulbFirst = new int[lay.big];
            lay.bulbCount = new int[lay.big];
            int near1 = 0;   // (the bars are in the clusters alone)
            for (int i = 0; i < bulbs.Length; i++) if (!bulbs[i].bar) { lay.bulbCount[parent[bulbIn[i]]]++; near1++; }
            for (int i = 1; i < lay.big; i++) lay.bulbFirst[i] = lay.bulbFirst[i - 1] + lay.bulbCount[i - 1];
            next = (int[])lay.bulbFirst.Clone();
            var sorted = new Bulb[near1];
            for (int i = 0; i < bulbs.Length; i++) if (!bulbs[i].bar) sorted[next[parent[bulbIn[i]]]++] = bulbs[i];
            bulbs = sorted;
            int block = Rows(bulbs.Length) * ListWidth;
            lay.bulbs = new Vector4[2 * block];
            for (int i = 0; i < block; i++) lay.bulbs[block + i] = new Vector4(0f, 0f, 0f, 100f);
            for (int i = 0; i < bulbs.Length; i++)
            {
                lay.bulbs[i] = new Vector4(bulbs[i].pos.x, bulbs[i].pos.y, bulbs[i].pos.z, 16f * bulbs[i].kind + bulbs[i].size);
                if (bulbs[i].tag >= Strips) lay.bulbs[block + i] = bulbs[i].way;
            }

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

        private static void Cluster(Vector3[] pos, Vector3[] col, Vector3[] way, int[] tag, float size, out Vector3[] outPos, out Vector3[] outCol, out Vector3[] outWay, out int[] outTag,
                                    out int[] parent, out Vector3[] cellMin)
        {
            var index = new Dictionary<(long, int), int>();   // (one switched by the game never shares a cluster with others, nor a strip with a bulb or another facing)
            var of = new List<int>();
            var mean = new List<Vector4>();
            var sum = new List<Vector3>();
            var ways = new List<Vector3>();
            var min = new List<Vector3>();
            parent = new int[pos.Length];
            for (int i = 0; i < pos.Length; i++)
            {
                int x = Down(pos[i].x / size), y = Down(pos[i].y / size), z = Down(pos[i].z / size);
                var key = (Key(x, y, z), tag[i]);
                if (!index.TryGetValue(key, out int at))
                {
                    index[key] = at = mean.Count;
                    of.Add(tag[i]);
                    mean.Add(Vector4.zero);
                    sum.Add(Vector3.zero);
                    ways.Add(Vector3.zero);
                    min.Add(new Vector3(x, y, z) * size);
                }
                float w = col[i].x + col[i].y + col[i].z;
                mean[at] += new Vector4(pos[i].x * w, pos[i].y * w, pos[i].z * w, w);
                sum[at] += col[i];
                ways[at] += way[i] * w;
                parent[i] = at;
            }
            outPos = new Vector3[mean.Count];
            outCol = sum.ToArray();
            outTag = of.ToArray();
            outWay = ways.ToArray();
            for (int i = 0; i < outWay.Length; i++) outWay[i] = outWay[i].normalized;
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
                else
                {
                    if (job.Result.strips != null) Plugin.LogDetail("[TraceSix] " + job.Result.strips);
                    if (job.Result.failed != null) Plugin.MyLog.LogWarning("[TraceSix] " + job.Result.failed);
                    if (job.Result.bulbs != null) Upload(job.Result);
                }
            }
            if (_lay != null) Switches();
            bool on = _lay != null && (_bulbsOn || (_stripsOn && StripNear(cam.transform.position)));
            _params.x = !on ? 0f : _bulbsOn ? GiConfig.StringsStrength.Value : 1f;
            Shader.SetGlobalVector(IdP, _params);
            if (!on || !GiConfig.Enabled.Value) return;
            Vector3 at = cam.transform.position;
            for (int c = 0; c < Spacing.Length; c++) Window(c, at);
            GiUnity.SetGlobals(IdWin, _win);
            for (int k = 0; k < 16 && _fillC < 0 && _nextLook <= Time.frameCount; k++) Next(at);   // (those with nothing lit in reach are done at once)
            if (_fillC >= 0) Fill();
            if (_nextWalls <= Time.frameCount) Walls(at);
        }

        // The settings: the string lights' own, "Glowing Surfaces Give Light" for the strips. Both on: the strips' light is held over
        // the string lights' strength, which goes on all of it.
        private static void Switches()
        {
            float strength = GiConfig.StringsStrength.Value;
            bool bulbs = _lay.hasBulbs && GiConfig.Strings.Value && strength > 1e-3f, strips = _lay.hasStrips && GiEmission.On;
            float share = bulbs ? 1f / strength : 1f;
            bool newBulbs = bulbs != _bulbsOn, newStrips = strips != _stripsOn || (strips && share != _stripShare);
            if (!newBulbs && !newStrips) return;
            _bulbsOn = bulbs;
            _stripsOn = strips;
            _stripShare = share;
            if (_lay.hasBulbs && _lay.hasStrips) Stale(tag => tag >= Strips ? newStrips : newBulbs);   // (one kind alone: its light is held as it was)
            else Colours();
        }

        private static bool StripNear(Vector3 at)
        {
            if (Time.frameCount < _nextStripLook) return _stripNear;
            _nextStripLook = Time.frameCount + 15;
            _stripNear = false;
            for (int i = 0; i < _lay.big && !_stripNear; i++) _stripNear = _lay.bigTag[i] >= Strips && Gap(_lay.bigMin[i], BigCluster, at, 0f) < StripFar;
            return _stripNear;
        }

        private static bool Lit(int tag) => (tag >= Strips ? _stripsOn : _bulbsOn) && GiLampGroups.On(tag & (Strips - 1));

        private static void Upload(Layout lay)
        {
            _list = new Texture2D(ListWidth, lay.lists.Length / ListWidth, TextureFormat.RFloat, false, true) { name = "TraceSix String Light Lists", hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
            _list.Upload(lay.lists);
            _list.Apply(false, true);
            int rows = lay.bulbs.Length / ListWidth / 2;
            _bulbIn = new Texture2D(ListWidth, 2 * rows, TextureFormat.RGBAFloat, false, true) { name = "TraceSix String Light Bulbs", hideFlags = HideFlags.DontSave, filterMode = FilterMode.Point };
            _bulbIn.Upload(lay.bulbs);
            _bulbIn.Apply(false, true);
            _bulb = new RenderTexture(ListWidth, 3 * rows, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear) { name = "TraceSix String Light Bulbs + Surfaces", hideFlags = HideFlags.DontSave, enableRandomWrite = true, filterMode = FilterMode.Point };
            _bulb.Create();
            var none = new CommandBuffer { name = "TraceSix String Lights" };
            none.SetRenderTarget(_bulb);
            none.ClearRenderTarget(false, true, new Color(0f, 0f, 0f, 100f));   // (no surface known: nothing in the way)
            none.CopyTexture(_bulbIn, 0, 0, 0, 0, ListWidth, 2 * rows, _bulb, 0, 0, 0, 0);   // (a strip's own surface: its facing)
            Graphics.ExecuteCommandBuffer(none);
            none.Release();
            _wallState = new byte[lay.big];
            for (int i = 0; i < _wallState.Length; i++) _wallState[i] = lay.bulbCount[i] > 0 ? Waiting : (byte)0;
            _nextWalls = _wallNext = _wallDone = 0;
            _wallQueue.Clear();
            _params = new Vector4(0f, Near, NearFade, rows);
            System.Array.Copy(lay.cols, _cols, MostKinds);
            System.Array.Copy(lay.colTag, _colTag, MostKinds);
            _clusters = new ComputeBuffer(lay.clusters.Length, 16);
            _clusters.Upload(lay.clusters);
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
            _bulbsOn = _stripsOn = false;   // (Switches sets them, and the colours)
            Colours();
            for (int c = 0; c < Spacing.Length; c++)
            {
                _middle[c] = new Vector3Int(int.MinValue, 0, 0);
                for (int s = 0; s < Slots; s++) { _held[c][s] = new Vector3Int(int.MinValue, 0, 0); _state[c][s] = Waiting; }
            }
            Plugin.LogDetail("[TraceSix] String lights: listed in " + lay.ms.ToString("F0") + " ms (worker thread): " + lay.cellsWithBulbs + " cells of 1 m with bulbs in reach (at most "
                + lay.most + "), " + lay.bricks + " bricks, " + lay.small + " clusters in " + lay.big + " large ones; textures "
                + ((lay.lists.Length * 4L + lay.bulbs.Length * 40L + 8L * Points * Points * 4 * Spacing.Length * Deep) / 1048576f).ToString("F0") + " MB.");
            lay.lists = null;
            lay.clusters = null;
            lay.bulbs = null;
            _lay = lay;
        }

        private static void Colours()
        {
            for (int i = 0; i < MostKinds; i++)
            {
                bool strip = _colTag[i] >= Strips;
                _colsNow[i] = !Lit(_colTag[i]) ? Vector4.zero : strip ? _cols[i] * _stripShare : _cols[i];
                _colsNow[i].w = strip ? 1f : 0f;
            }
            GiUnity.SetGlobals(IdCol, _colsNow);
        }

        // A group was switched on or off (GiLampGroups).
        public static void Switched(int group)
        {
            if (_lay != null) Stale(tag => (tag & (Strips - 1)) == group);   // (still being listed: they are taken as they are when that is done)
        }

        // Some bulbs' light has changed: their own light at once, the light further off block by block, the nearest first; each holds
        // what it had until then.
        private static void Stale(System.Func<int, bool> changed)
        {
            Colours();
            var which = new List<Vector3>();
            for (int i = 0; i < _lay.big; i++) if (changed(_lay.bigTag[i])) which.Add(_lay.bigMin[i]);
            _fillC = -1;
            _nextLook = 0;
            _saidDone = false;
            for (int c = 0; c < Spacing.Length; c++)
            {
                float side = BlockPoints * Spacing[c];
                for (int s = 0; s < Slots; s++)
                {
                    if (_state[c][s] == Empty || _state[c][s] == Waiting) continue;
                    foreach (Vector3 m in which)
                    {
                        if (Gap(m, BigCluster, (Vector3)_held[c][s] * side, side) >= Reach) continue;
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
                        Clear(c, b, !reached);   // (no bulb in reach: it holds no light, and that is known)
                    }
        }

        private static void Clear(int c, Vector3Int b, bool known)
        {
            ComputeShader cs = GiAssets.StringsCompute;
            int kernel = GiAssets.StringsClear;
            cs.SetTexture(kernel, IdOut, _far);
            cs.SetFloat(IdTo, 4f * c);
            cs.SetVector(IdBlock, new Vector4(b.x, b.y, b.z, Spacing[c]));
            cs.SetVector(IdFill, new Vector4(0f, 0f, 0f, known ? 1f : 0f));
            cs.Dispatch(kernel, 1, 1, 1);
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
            if (_fillCount == 0)
            {
                Clear(_fillC, _fillBlock, true);
                _state[_fillC][_fillSlot] = 0;
                _fillC = -1;
                return;
            }
            _picks.Upload(_pick, 0, 0, _fillCount);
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
                if (!Lit(_lay.bigTag[i])) continue;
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
            cs.SetVector(IdFill, new Vector4(_fillCount, _fillShares, Reach, _fillLooked < 0 ? _stripShare : _fillLooked));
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
