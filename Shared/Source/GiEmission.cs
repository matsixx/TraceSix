// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using UnityEngine;

namespace TraceSix.Source
{
    // "Glowing Surfaces Give Light": the game's glowing materials as light sources - in the voxel world
    // (TraceSixVoxelize: a glow per voxel, read where a light cell's ray ends) and in the ray tracing (GiRt: a glow tile per
    // material in the atlas, read where a traced ray hits).
    //   The glow, decoded from the game's compiled deferred passes (memory: gisix-emissive-survey):
    //  - p0/Reflective/Bumped Emissive Specular SMap: _EmissionMap x _EmissiveColor x _EmissionPower, faded in over the
    //    reflection by _EmissionVisibility, x 0.5 (_SpecVals.x + _SpecVals.y f) with f = 0.5 (1 - N.V)^2 - over the
    //    hemisphere f averages 1/12, and the light a surface sends every way is what lights the world round it;
    //  - ...Emissive Specular and Custom/TextureGlitch: the same without the colour;
    //  - ...Animated Emissive Specular SMap: the same, + two scrolling layers (_EmissionMapAnim1 / 2 x _EmAnim1 / 2Color x
    //    its alpha), taken where they stand unscrolled;
    //  - p0/Cutout/Bumped Diffuse Emissive: _EmissionMap x _EmissionColor x the same specular scale (its own defaults);
    //  - Standard: _EmissionMap x _EmissionColor, where _EMISSION is on.
    // Decals have an _EmissionColor too, a fixed brightness of their own that stands for no light (GiGlow).
    // The game draws in gamma space: these are its light buffer's own numbers, added to albedo x light as it adds them.
    //   Which surfaces. Not a lamp's own fixture: its LampController switches that glow with the lamp, and the lamp's light
    // is the light it gives. Nor one with one of the map's lamps within GlowGap of it: the lights that belong to a glowing
    // surface sit on it (Streets' ceiling stripes, Labs' panels, Ground Zero's office lights: 0.0 - 0.5 m from it), where
    // Factory's window slabs have the hall's lamps 1 - 3 m off (the survey).
    //   Judged material by material, on the triangles it is on: a building is one mesh (Ground Zero's lobby 56 x 17 x 54 m,
    // its ceiling panels one submesh of it), and some lamp always hangs in the box round it.
    //   A fill light (...GI) that stands alone beside a surface too dim to light its surroundings as brightly is that surface's
    // light (GiLamps.OwnLight): it stays lit, the surface gives none.
    internal static class GiEmission
    {
        // A material's glow: up to three textures at its main texture's coordinates (the 2nd and 3rd through their own
        // tiling / offset), each x a colour that carries every factor of the game's formula. peak = the most a channel of
        // it reaches with the textures at 1 (the ray tracing's glow tile is drawn over it).
        internal sealed class Glow
        {
            public Texture tex0, tex1, tex2;   // null = white, as the game's shaders default them
            public Vector4 col0, col1, col2;
            public Vector4 st1 = new Vector4(1f, 1f, 0f, 0f), st2 = new Vector4(1f, 1f, 0f, 0f);
            public float peak;
        }

        private static readonly Dictionary<int, Glow> _byMat = new Dictionary<int, Glow>();
        // the map's lamps (GiLamps.Places), in cells of 2 m, and its lone fill lights
        private const float Cell = 2f;
        private static readonly Dictionary<long, List<Vector3>> _grid = new Dictionary<long, List<Vector3>>();
        private static readonly List<GiLamps.LoneFill> _fills = new List<GiLamps.LoneFill>();
        private const float FillGap = 2.5f, FillRange = 10f;   // a lone fill this near a surface may be its light; one of a longer range lights a room
        private const float Small = 3f;                        // a surface no larger than this is judged by its box, not its triangles
        private static int _lights;
        // the meshes read back from the GPU for their triangles, until the raid's meshes are all in
        private static readonly Dictionary<Mesh, GiGlass.MeshRead> _reads = new Dictionary<Mesh, GiGlass.MeshRead>();
        private static readonly System.Diagnostics.Stopwatch _readTime = new System.Diagnostics.Stopwatch();
        private static int _nTriangles, _nUnread;
        private static string _whyUnread;
        private static readonly HashSet<int> _own = new HashSet<int>();
        private static float _gap;
        private static bool _ready;
        // for the raid's log: the largest glowing meshes taken and left out, and how many
        private struct Seen { public float score; public string text; }
        private static readonly List<Seen> _taken = new List<Seen>(), _left = new List<Seen>();
        private static int _nTaken, _nNear, _nFixture;
        private static readonly int IdOn = Shader.PropertyToID("_GiGlowOn");

        // The bundle can draw the glow into the voxels and read it (the glow is built whenever it can be)
        public static bool Built => GiAssets.Glow;
        // ... and it lights the world (a live switch: the shaders read _GiGlowOn)
        public static bool On => GiConfig.Glow.Value && Built && !GiTest.NoGlow;

        public static void SetSwitch() => Shader.SetGlobalFloat(IdOn, On ? 1f : 0f);

        public static void Reset()
        {
            _byMat.Clear();   // (holds the map's textures: let go with the map)
            _grid.Clear();
            _taken.Clear();
            _left.Clear();
            _nTaken = _nNear = _nFixture = _lights = _nTriangles = _nUnread = 0;
            _whyUnread = null;
            _fills.Clear();
            _own.Clear();
            _reads.Clear();
            _readTime.Reset();
            _ready = false;
            _groupStrips.Clear();
        }

        // At the raid's set-up, after GiLamps.Collect and before the meshes are read.
        public static void Begin()
        {
            Reset();
            _gap = Mathf.Max(0f, GiConfig.GlowGap.Value);
            var places = new List<Vector3>();
            var lone = new List<GiLamps.LoneFill>();
            GiLamps.Places(places, lone);
            foreach (GiLamps.LoneFill f in lone) if (f.range <= FillRange) _fills.Add(f);
            foreach (Vector3 p in places)
            {
                long key = Key(Mathf.FloorToInt(p.x / Cell), Mathf.FloorToInt(p.y / Cell), Mathf.FloorToInt(p.z / Cell));
                if (!_grid.TryGetValue(key, out List<Vector3> list)) _grid[key] = list = new List<Vector3>();
                list.Add(p);
            }
            _lights = places.Count;
            _ready = true;
        }

        private static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

        // The map's lamps within the gap of the box, into _near. False = none.
        private static readonly List<Vector3> _near = new List<Vector3>();
        private static bool LampsNear(Bounds b)
        {
            _near.Clear();
            if (_gap <= 0f || _lights == 0) return false;
            Vector3 lo = b.min - Vector3.one * _gap, hi = b.max + Vector3.one * _gap;
            int x0 = Mathf.FloorToInt(lo.x / Cell), y0 = Mathf.FloorToInt(lo.y / Cell), z0 = Mathf.FloorToInt(lo.z / Cell);
            int x1 = Mathf.FloorToInt(hi.x / Cell), y1 = Mathf.FloorToInt(hi.y / Cell), z1 = Mathf.FloorToInt(hi.z / Cell);
            long cells = (long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1);
            if (cells > 4096)
            {
                // a box of a map's size: every lamp instead
                foreach (List<Vector3> list in _grid.Values)
                    foreach (Vector3 p in list) if (Within(b, p, _gap)) _near.Add(p);
                return _near.Count > 0;
            }
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                        if (_grid.TryGetValue(Key(x, y, z), out List<Vector3> list))
                            foreach (Vector3 p in list) if (Within(b, p, _gap)) _near.Add(p);
            return _near.Count > 0;
        }

        private static bool Within(Bounds b, Vector3 p, float gap) => b.SqrDistance(p) <= gap * gap;

        // Bit i of a mesh's glow (Allowed): its material i gives light.
        internal static bool Bit(ulong glow, int i) => i < 64 && (glow >> i & 1UL) != 0;

        // The LOD group being read: the materials its full detail has long thin strips of (its simpler levels go the same way).
        private static readonly HashSet<Material> _groupStrips = new HashSet<Material>();
        public static void NewGroup() => _groupStrips.Clear();

        // Which of a mesh's first count materials glow and give light, a bit each. note: count them for the raid's log
        // (the full-detail copy only - the simpler levels of its LOD group are the same thing).
        // strips: those lit as strips instead (GiStrings; mayStrip: it may be), not in the bits returned.
        public static ulong Allowed(MeshRenderer r, Mesh mesh, List<Material> mats, int count, Matrix4x4 l2w, bool fixture, bool note, bool mayStrip, out ulong strips)
        {
            ulong bits = 0;
            strips = 0;
            if (!Built || !_ready) return bits;
            for (int i = 0; i < count && i < mats.Count && i < 64; i++)
            {
                Glow g = Of(mats[i]);
                if (g == null) continue;
                Bounds b = VoxelScene.TransformBounds(r.isPartOfStaticBatch ? mesh.bounds : mesh.GetSubMesh(i).bounds, l2w);
                bool ok = !fixture && !LitByOthers(r, mesh, i, g, b, l2w);
                if (ok && mayStrip && VoxelScene.Solid(mats[i]) && IsStrip(r, mesh, i, g, mats[i], b, l2w, note)) strips |= 1UL << i;
                else if (ok) bits |= 1UL << i;
                if (!note) continue;
                Vector3 s = b.size;
                var seen = new Seen
                {
                    score = g.peak * Face(b),
                    text = "'" + r.name + "' (" + mats[i].name + ", up to " + g.peak.ToString("F2") + ", " + s.x.ToString("F1") + " x " + s.y.ToString("F1")
                           + " x " + s.z.ToString("F1") + " m at " + b.center.ToString("F0") + ")"
                };
                if (ok) { _nTaken++; Keep(_taken, seen); }
                else if (fixture) _nFixture++;
                else { _nNear++; Keep(_left, seen); }
            }
            return bits;
        }

        // A long thin strip that glows - a line of light round a roof's edge, a light bar hung from a ceiling: at least StripLong (m), and
        // nearly all of its area in pieces under StripWide (m) across and StripThin times as long. Rays and voxels meet one too seldom for a
        // steady light: GiStrings lights the world from it. Unlike one as long as LineLong and as thin as LineWide, the others (bars, of
        // BarLeast m2 or more) light only what is further off.
        public static float LineLong = 3f, LineWide = 0.06f, LineThin = 8f;
        public static float StripLong = 1.5f, StripWide = 0.12f, StripThin = 4f, StripShare = 0.9f, BarLeast = 0.05f;
        private static bool IsStrip(MeshRenderer r, Mesh mesh, int i, Glow g, Material mat, Bounds b, Matrix4x4 l2w, bool full)
        {
            if (!full && _groupStrips.Contains(mat)) return true;
            if (!full && _groupStrips.Count == 0) return false;
            Vector3 s = b.size;
            if (Mathf.Max(s.x, Mathf.Max(s.y, s.z)) < StripLong || r.isPartOfStaticBatch || g.peak < 0.05f || g.col1 != Vector4.zero || g.col2 != Vector4.zero) return false;
            if (mesh.GetSubMesh(i).indexCount > 6000) return false;
            _readTime.Start();
            try
            {
                if (!_reads.TryGetValue(mesh, out GiGlass.MeshRead mr)) _reads[mesh] = mr = GiGlass.ReadMesh(mesh);
                if (!GiGlass.SubTriangles(mesh, i, mr, _sub, ref _whyUnread)) return false;
                int n = _sub.Count / 3 * 3;
                var w = new Vector3[n];
                var verts = new int[n];
                bool mirrored = l2w.determinant < 0f;
                float thin = 0f, line = 0f, all = 0f;
                for (int c = 0; c < n; c++)
                {
                    int from = mirrored && c % 3 > 0 ? c - c % 3 + 3 - c % 3 : c;   // (a mirrored one's triangles turned back round)
                    verts[c] = _sub[from];
                    if (verts[c] < 0 || verts[c] >= mr.v.Length) return false;
                    w[c] = l2w.MultiplyPoint3x4(mr.v[verts[c]]);
                }
                for (int c = 0; c < n; c += 3)
                {
                    float twice = Vector3.Cross(w[c + 1] - w[c], w[c + 2] - w[c]).magnitude;
                    float longest = Mathf.Sqrt(Mathf.Max((w[c + 1] - w[c]).sqrMagnitude, Mathf.Max((w[c + 2] - w[c + 1]).sqrMagnitude, (w[c] - w[c + 2]).sqrMagnitude)));
                    float across = twice / Mathf.Max(longest, 1e-6f);
                    all += twice;
                    if (across < StripWide && longest > StripThin * across) thin += twice;
                    if (across < LineWide && longest > LineThin * across) line += twice;
                }
                if (all <= 0f || thin < StripShare * all) return false;
                bool bar = Mathf.Max(s.x, Mathf.Max(s.y, s.z)) < LineLong || line < StripShare * all;
                if (bar && all < 2f * BarLeast) return false;
                if (full)
                {
                    _groupStrips.Add(mat);
                    GiStrings.Consider(mesh, mat, GiLampGroups.Of(r), w, verts, bar, !r.enabled);
                }
                return true;
            }
            catch (System.Exception e) { _whyUnread = _whyUnread ?? e.GetType().Name + ": " + e.Message; return false; }
            finally { _readTime.Stop(); }
        }

        // a box's largest face, m2
        private static float Face(Bounds b)
        {
            Vector3 s = b.size;
            return Mathf.Max(s.x * s.y, Mathf.Max(s.y * s.z, s.x * s.z));
        }

        // Whether a glowing surface (submesh i, b = its box) has its light from a lamp on it or a lone fill beside it: for at least half of its area.
        private static readonly List<GiLamps.LoneFill> _nearFills = new List<GiLamps.LoneFill>();
        private static bool LitByOthers(MeshRenderer r, Mesh mesh, int i, Glow g, Bounds b, Matrix4x4 l2w)
        {
            bool lamp = LampsNear(b);
            _nearFills.Clear();
            foreach (GiLamps.LoneFill f in _fills) if (Within(b, f.pos, FillGap)) _nearFills.Add(f);
            if (!lamp && _nearFills.Count == 0) return false;
            Vector3 s = b.size;
            if (Mathf.Max(s.x, Mathf.Max(s.y, s.z)) > Small && !r.isPartOfStaticBatch)
            {
                _readTime.Start();
                try
                {
                    if (ByTriangles(mesh, i, g, l2w, out bool lit)) { _nTriangles++; return lit; }
                    _nUnread++;
                }
                catch (System.Exception e) { _nUnread++; _whyUnread = _whyUnread ?? e.GetType().Name + ": " + e.Message; }
                finally { _readTime.Stop(); }
            }
            if (lamp) return true;
            bool own = false;
            foreach (GiLamps.LoneFill f in _nearFills) own |= Own(f, g, Face(b));
            return own;
        }

        // A lone fill beside area m2 of a glowing surface is its light if the surface would give a place 2 m in front of it less than the fill does.
        private static bool Own(GiLamps.LoneFill f, Glow g, float area)
        {
            if (area <= 0f || g.peak * area / (4f * Mathf.PI) >= f.power) return false;
            _own.Add(f.at);
            GiLamps.OwnLight(f.at);
            return true;
        }

        // The same on the surface's own triangles, piece by connected piece (a building's panels are pieces of one submesh). False = could not be read.
        private static readonly List<int> _sub = new List<int>(), _root = new List<int>();
        private static readonly Dictionary<Vector3Int, int> _weld = new Dictionary<Vector3Int, int>();
        private static bool ByTriangles(Mesh mesh, int i, Glow g, Matrix4x4 l2w, out bool lit)
        {
            lit = false;
            if (!_reads.TryGetValue(mesh, out GiGlass.MeshRead mr)) _reads[mesh] = mr = GiGlass.ReadMesh(mesh);
            if (!GiGlass.SubTriangles(mesh, i, mr, _sub, ref _whyUnread)) return false;
            int n = _sub.Count / 3;
            if (n == 0) { _whyUnread = _whyUnread ?? "no triangles"; return false; }
            var w = new Vector3[n * 3];
            var at = new int[n * 3];
            _weld.Clear();
            _root.Clear();
            for (int c = 0; c < n * 3; c++)
            {
                if (_sub[c] < 0 || _sub[c] >= mr.v.Length) { _whyUnread = _whyUnread ?? "triangles past its vertices"; return false; }
                Vector3 p = w[c] = l2w.MultiplyPoint3x4(mr.v[_sub[c]]);
                var key = new Vector3Int(Mathf.RoundToInt(p.x * 100f), Mathf.RoundToInt(p.y * 100f), Mathf.RoundToInt(p.z * 100f));
                if (!_weld.TryGetValue(key, out at[c])) { _weld[key] = at[c] = _root.Count; _root.Add(_root.Count); }
            }
            for (int t = 0; t < n; t++)
            {
                int a = Root(at[t * 3]);
                _root[Root(at[t * 3 + 1])] = a;
                _root[Root(at[t * 3 + 2])] = a;
            }
            var area = new float[_root.Count];
            float all = 0f;
            for (int t = 0; t < n; t++)
            {
                float m2 = 0.5f * Vector3.Cross(w[t * 3 + 1] - w[t * 3], w[t * 3 + 2] - w[t * 3]).magnitude;
                area[Root(at[t * 3])] += m2;
                all += m2;
            }
            if (all <= 0f) { _whyUnread = _whyUnread ?? "no area"; return false; }
            var hit = new bool[_root.Count];
            foreach (Vector3 p in _near) Touch(p, _gap, w, at, hit);
            foreach (GiLamps.LoneFill f in _nearFills)
            {
                var mine = new bool[_root.Count];
                Touch(f.pos, FillGap, w, at, mine);
                float m2 = 0f;
                for (int k = 0; k < mine.Length; k++) if (mine[k] && !hit[k]) m2 += area[k];
                if (!Own(f, g, m2)) continue;
                for (int k = 0; k < mine.Length; k++) hit[k] |= mine[k];
            }
            float by = 0f;
            for (int k = 0; k < hit.Length; k++) if (hit[k]) by += area[k];
            lit = by >= 0.5f * all;
            return true;
        }

        private static int Root(int i)
        {
            while (_root[i] != i) i = _root[i] = _root[_root[i]];
            return i;
        }

        // Marks the pieces p is within gap of.
        private static void Touch(Vector3 p, float gap, Vector3[] w, int[] at, bool[] hit)
        {
            for (int c = 0; c < w.Length; c += 3)
            {
                int root = Root(at[c]);
                if (!hit[root] && SqrDistance(p, w[c], w[c + 1], w[c + 2]) <= gap * gap) hit[root] = true;
            }
        }

        // From a point to the nearest point of a triangle, squared (Ericson, Real-Time Collision Detection, 5.1.5).
        private static float SqrDistance(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return ap.sqrMagnitude;
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return bp.sqrMagnitude;
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f) return (ap - ab * (d1 / Mathf.Max(d1 - d3, 1e-12f))).sqrMagnitude;
            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return cp.sqrMagnitude;
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f) return (ap - ac * (d2 / Mathf.Max(d2 - d6, 1e-12f))).sqrMagnitude;
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && d4 - d3 >= 0f && d5 - d6 >= 0f) return (bp - (c - b) * ((d4 - d3) / Mathf.Max(d4 - d3 + (d5 - d6), 1e-12f))).sqrMagnitude;
            float k = 1f / Mathf.Max(va + vb + vc, 1e-20f);
            return (ap - ab * (vb * k) - ac * (vc * k)).sqrMagnitude;
        }

        private static void Keep(List<Seen> list, Seen s)
        {
            const int Most = 10;
            if (list.Count >= Most && s.score <= list[list.Count - 1].score) return;
            int at = list.Count;
            while (at > 0 && list[at - 1].score < s.score) at--;
            list.Insert(at, s);
            if (list.Count > Most) list.RemoveAt(list.Count - 1);
        }

        // After the meshes are read.
        public static void Log()
        {
            if (!Built) { Plugin.MyLog.LogInfo("[TraceSix] Glowing surfaces: the tracesix bundle has no glow yet (rebuild it): none give light."); return; }
            var sb = new System.Text.StringBuilder();
            sb.Append("[TraceSix] Glowing surfaces: ").Append(_nTaken).Append(" surfaces give light")
              .Append(GiConfig.Glow.Value ? "" : " once Glowing Surfaces Give Light is switched on").Append("; ")
              .Append(_nNear).Append(" are left out, one of the game's ").Append(_lights).Append(" lamps within ").Append(_gap.ToString("F2"))
              .Append(" m of them or a fill light of their own (").Append(_own.Count).Append(" of the ").Append(_fills.Count).Append(" lone ones); ")
              .Append(_nFixture).Append(" are lamp fixtures (their lamps are their light). ")
              .Append(_nTriangles).Append(" judged by their triangles (").Append(_reads.Count).Append(" meshes read, ").Append(_readTime.ElapsedMilliseconds).Append(" ms)")
              .Append(_nUnread > 0 ? ", " + _nUnread + " by their box (not readable: " + _whyUnread + ")." : ".");
            _reads.Clear();
            if (_taken.Count > 0)
            {
                sb.Append("\n    The largest that give light:");
                foreach (Seen s in _taken) sb.Append("\n      ").Append(s.text);
            }
            if (_left.Count > 0)
            {
                sb.Append("\n    The largest left out beside a light:");
                foreach (Seen s in _left) sb.Append("\n      ").Append(s.text);
            }
            Plugin.LogDetail(sb.ToString());
        }

        //--- the formula ----------------------------------------------------------------------------------------

        // A material's glow, or null (it does not glow, or not visibly).
        public static Glow Of(Material m)
        {
            if (m == null || m.shader == null) return null;
            int id = m.GetInstanceID();
            if (_byMat.TryGetValue(id, out Glow g)) return g;
            try { g = Make(m); }
            catch (System.Exception e)
            {
                Plugin.MyLog.LogWarning("[TraceSix] Glowing surfaces: material '" + m.name + "' could not be read (" + e.GetType().Name + ": " + e.Message + "): taken as not glowing.");
                g = null;
            }
            _byMat[id] = g;
            return g;
        }

        private static Glow Make(Material m)
        {
            string n = m.shader.name;
            var g = new Glow();
            if (n == "Custom/TextureGlitch" || (n.StartsWith("p0/Reflective/Bumped") && n.Contains("Emissive")))
            {
                float k = F(m, "_EmissionPower", 1f) * F(m, "_EmissionVisibility", 1f) * Spec(m, 1.1f, 2f);
                Color c = n == "p0/Reflective/Bumped Emissive Specular SMap" ? C(m, "_EmissiveColor", Color.white) : Color.white;
                g.col0 = Rgb(c) * k;
                if (n.Contains("Animated"))
                {
                    Color a1 = C(m, "_EmAnim1Color", Color.white), a2 = C(m, "_EmAnim2Color", Color.white);
                    g.tex1 = T(m, "_EmissionMapAnim1");
                    g.tex2 = T(m, "_EmissionMapAnim2");
                    g.col1 = Rgb(a1) * (a1.a * k);
                    g.col2 = Rgb(a2) * (a2.a * k);
                    g.st1 = St(m, "_EmissionMapAnim1");
                    g.st2 = St(m, "_EmissionMapAnim2");
                }
            }
            else if (n == "p0/Cutout/Bumped Diffuse Emissive")
                g.col0 = Rgb(C(m, "_EmissionColor", Color.black)) * Spec(m, 0.35f, 2f);
            else if (n == "Standard" || n == "Standard (Specular setup)")
            {
                if (!m.IsKeywordEnabled("_EMISSION")) return null;
                g.col0 = Rgb(C(m, "_EmissionColor", Color.black));
            }
            else return null;
            g.tex0 = T(m, "_EmissionMap");
            Vector4 sum = g.col0 + g.col1 + g.col2;
            g.peak = Mathf.Max(sum.x, Mathf.Max(sum.y, sum.z));
            return g.peak >= 0.01f ? g : null;
        }

        private static float F(Material m, string p, float def) => m.HasProperty(p) ? m.GetFloat(p) : def;
        private static Color C(Material m, string p, Color def) => m.HasProperty(p) ? m.GetColor(p) : def;
        private static Texture T(Material m, string p) => m.HasProperty(p) ? m.GetTexture(p) : null;
        private static Vector4 Rgb(Color c) => new Vector4(Mathf.Max(c.r, 0f), Mathf.Max(c.g, 0f), Mathf.Max(c.b, 0f), 0f);
        private static Vector4 St(Material m, string p)
        {
            if (!m.HasProperty(p)) return new Vector4(1f, 1f, 0f, 0f);
            Vector2 s = m.GetTextureScale(p), o = m.GetTextureOffset(p);
            return new Vector4(s.x, s.y, o.x, o.y);
        }
        // the specular-vals scale over the hemisphere: 0.5 (x + y / 12)
        private static float Spec(Material m, float x, float y)
        {
            Vector4 v = m.HasProperty("_SpecVals") ? m.GetVector("_SpecVals") : new Vector4(x, y, 0f, 0f);
            return Mathf.Max(0f, 0.5f * (v.x + v.y / 12f));
        }
    }
}
