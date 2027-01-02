// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "Tube And Panel Lamps": the lamps the game has as spotlights inside a tube or a flat panel. Each one's glowing part is looked for once,
    // as the raid starts (ShapeStep); while the setting is on GiPanels draws its light from that rectangle, shadowed with the glowing
    // panels, and leaves the spotlight out of the game's light pass. As much light as before, spread as a flat lamp spreads it: the
    // bounced light takes it so too (Shaped).
    internal static partial class GiLamps
    {
        private sealed class Shape
        {
            public Vector3 corner, ex, ey, n;   // the rectangle, and the way it shines (ex x ey the other way)
            public Pattern pattern;             // its beam as the game has it
            public float tan;                   // ... at the edge of its cone
            public float gain;                  // the light straight ahead against the spotlight's (0: not known yet)
            public int fixture;                 // the lamp it belongs to
            public float deep;                  // m: how far its glowing part stands out
            public float reach = 1f;            // how much further it reaches than its spotlight (Helpers)
            public float Reach(Lamp k) => k.light.range * reach;
            public List<Vector4> helpers;       // the point lights that go out with it (Helpers): place, 1 / range squared
        }

        // A beam pattern's strength over its square
        private sealed class Pattern { public bool ready; public byte[] a; }

        public static int ShapesPerFrame = 8;       // lamps looked at a frame
        public static float ShapeLong = 0.4f;       // m: a glowing part shorter than this is a bulb
        public static float ShapeLongest = 12f, ShapeWidest = 3f;
        private const float ShapeCone = 50f;        // degrees: a narrower spotlight is a beam, whatever it stands in
        private const float ShapeHalf = 80f;        // degrees: how far to its sides a flat lamp's light is bounced
        private const int PatternSize = 64;
        // Lamps with a reflector, by their meshes' names: they throw a beam and keep the game's
        private static readonly string[] Reflectors = { "searchlight", "floodlight", "projector", "streetlight", "street_lamp", "lamp_post", "desk_lamp", "table_lamp", "spot_lamp", "track_lamp", "lamp_industrial", "feron" };

        private static int _shapeAt = -1, _shapes;
        private static bool _shapesOn;
        private static Texture2D _lobe;
        private static readonly Dictionary<int, Pattern> _patterns = new Dictionary<int, Pattern>();
        private static readonly Dictionary<Transform, List<MeshRenderer>> _fixtureParts = new Dictionary<Transform, List<MeshRenderer>>();
        private static readonly Dictionary<long, List<Bounds>> _pieces = new Dictionary<long, List<Bounds>>();
        private static readonly Dictionary<long, List<float>> _pieceFill = new Dictionary<long, List<float>>();
        private static readonly Dictionary<Mesh, GiGlass.MeshRead> _shapeReads = new Dictionary<Mesh, GiGlass.MeshRead>();
        private static readonly List<Material> _shapeMats = new List<Material>();
        private static readonly List<int> _shapeSub = new List<int>();
        private static readonly System.Diagnostics.Stopwatch _shapeTime = new System.Diagnostics.Stopwatch();

        internal static int ShapedLamps => _shapes;

        private static void ShapesReset()
        {
            _shapeAt = -1;
            _shapes = 0;
            _shapesOn = false;
            _patterns.Clear();
            ShapesDone();
        }

        private static void ShapesDone()
        {
            _fixtureParts.Clear();
            _pieces.Clear();
            _pieceFill.Clear();
            _shapeReads.Clear();
        }

        internal static void ShapesBegin()
        {
            _shapeAt = GiAssets.Shape != null && GiAssets.LightShapes ? 0 : -1;
            _shapeTime.Reset();
            if (_shapeAt < 0) return;
            if (_lobe == null) _lobe = Lobe();
            CookieSlice(_lobe);   // (its place kept: the map's own patterns may fill the rest)
        }

        // A few lamps a frame, until all are looked at; then GiPanels has them.
        internal static void ShapeStep()
        {
            if (_shapeAt < 0) return;
            _shapeTime.Start();
            for (int i = 0; i < ShapesPerFrame && _shapeAt < _all.Count; i++)
            {
                Lamp k = _all[_shapeAt++];
                if (k.gone || k.light == null || !k.spot || k.fill || k.ir || k.moves || k.range < 2f || k.light.spotAngle < ShapeCone) continue;
                try
                {
                    k.shape = FindShape(k);
                }
                catch (System.Exception e)
                {
                    Plugin.LogDetail("[TraceSix] Tube And Panel Lamps: '" + k.name + "' at " + k.pos.ToString("F1") + " could not be looked at (" + e.GetType().Name + ": " + e.Message + ").");
                }
            }
            _shapeTime.Stop();
            if (_shapeAt < _all.Count) return;
            // (their patterns come back from the GPU a few frames later)
            foreach (Pattern p in _patterns.Values) if (!p.ready) return;
            _shapeAt = -1;
            var said = new Dictionary<string, int>();
            foreach (Lamp k in _all)
            {
                if (k.shape == null || Helper(k)) continue;
                k.shape.gain = Flux(k.shape.pattern, k.shape.tan) / Mathf.PI;
                if (k.shape.gain < 0.01f) k.shape = null;
            }
            int helpers = Helpers();
            foreach (Lamp k in _all)
            {
                if (k.shape == null || k.shape.gain <= 0f) continue;
                _shapes++;
                GiPanels.Panel p = GiPanels.AddLamp(k.light, k.shape.corner, k.shape.ex, k.shape.ey, k.shape.n, k.pos, k.shape.Reach(k), k.shape.gain, k.range);
                if (k.shape.helpers != null) p.Helpers.AddRange(k.shape.helpers);
                string size = k.shape.ex.magnitude.ToString("F1") + " x " + k.shape.ey.magnitude.ToString("F2") + " m";
                said.TryGetValue(size, out int n);
                said[size] = n + 1;
            }
            if (_shapes > 0) GiPanels.Upload();
            ShapesDone();
            var list = new List<KeyValuePair<string, int>>(said);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < list.Count && i < 8; i++) text.Append(i > 0 ? ", " : ": ").Append(list[i].Value).Append(" of ").Append(list[i].Key);
            Plugin.LogDetail("[TraceSix] Tube And Panel Lamps: " + _shapes + " of the map's " + _all.Count + " lamps are spotlights in a tube or a flat panel" + text
                + "; " + helpers + " weak point lights hung round them are out while they are lit by their shape (" + _shapeTime.ElapsedMilliseconds + " ms).");
        }

        // A spot that shines back at its lamp, to light the ceiling round it: the lamp has a stronger one the other way. It stays the game's.
        private static bool Helper(Lamp k)
        {
            foreach (Lamp o in _all)
                if (o.shape != null && o.shape.fixture == k.shape.fixture && o.range > k.range * 1.1f && Vector3.Dot(o.shape.n, k.shape.n) < -0.5f) return true;
            return false;
        }

        // The point lights a flat panel has besides ('Base', 'Volumetric': up to 4 m below it, in the middle of the room). They stand for the light
        // the spot's cone leaves out, which its shape gives; traced, each would throw its own shadows from where no lamp is. Their light
        // is added to the panel's, which reaches as far as they do. A tube that stands out shines to its sides and back too, which its
        // rectangle doesn't: it keeps them.
        private const float FlatMost = 0.17f;     // ... of its width: how far a flat panel stands out
        private const float HelperShare = 0.5f;   // of the lamp's light, HelperAt metres off: a stronger one is a lamp of its own
        private const float HelperAt = 2f;
        private const float HelperMost = 2f;      // ... times the lamp's own light added at most
        private const float HelperReach = 1.6f;   // ... times its own reach at most
        private static int Helpers()
        {
            int n = 0;
            var lamps = new Dictionary<int, List<Lamp>>();
            foreach (Lamp k in _all)
            {
                if (k.shape == null || k.shape.gain <= 0f) continue;
                if (!lamps.TryGetValue(k.shape.fixture, out List<Lamp> l)) lamps[k.shape.fixture] = l = new List<Lamp>();
                l.Add(k);
            }
            var add = new Dictionary<Lamp, float>();
            foreach (Lamp k in _all)
            {
                if (k.gone || k.light == null || k.spot || k.ir || k.moves || k.light.cookie != null && !k.fill || !lamps.TryGetValue(Fixture(k.light), out List<Lamp> l)) continue;
                Lamp host = null;
                float all = 0f, most = 0f;
                foreach (Lamp o in l)
                {
                    if (!k.fill && o.shape.deep > FlatMost * o.shape.ey.magnitude) continue;
                    Vector3 to = k.pos - o.pos;
                    if (to.sqrMagnitude > 0.5625f * o.range * o.range || Vector3.Dot(to, o.shape.n) < -0.3f) continue;
                    float light = LightAt(o, HelperAt);
                    all += light;
                    if (light > most) { most = light; host = o; }
                }
                if (host == null) continue;
                if (k.fill) { k.spill = false; continue; }   // (GiLightPass has those)
                if (LightAt(k, HelperAt) > HelperShare * all) continue;
                k.host = host;
                (host.shape.helpers ??= new List<Vector4>()).Add(new Vector4(k.pos.x, k.pos.y, k.pos.z, 1f / (k.range * k.range)));
                // (a globe of even light against a flat lamp's, straight ahead: 4 times; less half of what goes up, which a ceiling keeps)
                add.TryGetValue(host, out float more);
                add[host] = more + 3f * LightAt(k, HelperAt) / most;
                host.shape.reach = Mathf.Clamp(k.range / host.range, host.shape.reach, HelperReach);
                n++;
            }
            foreach (var kv in add)
            {
                Shape s = kv.Key.shape;
                float own = kv.Key.range;
                s.gain = (s.gain + Mathf.Min(kv.Value, HelperMost * s.gain)) * Falls(HelperAt, own) / Falls(HelperAt, own * s.reach);
            }
            return n;
        }

        private static int Fixture(Light l)
        {
            Component c = l.GetComponentInParent<EFT.Interactive.LampController>(true);
            Transform t = l.transform;
            return (c != null ? c.transform : t.parent != null ? t.parent : t).GetInstanceID();
        }

        private static float LightAt(Lamp k, float far)
        {
            Color c = k.light.color;
            return k.range > far ? k.power * (0.22f * c.r + 0.707f * c.g + 0.071f * c.b) * Falls(far, k.range) : 0f;
        }

        private static float Falls(float far, float range) => 1f / (1f + 25f * far * far / (range * range));

        // A helper whose lamp is lit by its shape now: not bounced either
        private static bool Helps(Lamp k) => k.host != null && _shapesOn && k.host.on && !k.host.gone;

        // GiPanels, each frame: whether they are lit by their shape now. The bounced light follows as the lamps are read again.
        internal static void ShapesLit(bool on)
        {
            _shapesOn = on && _shapes > 0;
        }

        // The beam pattern they all share in the bounced light's list, + 1
        internal const float NoSlice = -1000f;
        internal static float ShapeSlice => _shapesOn && _lobe != null && _cookieSlice.TryGetValue(_lobe.GetInstanceID(), out int slice) ? slice + 1 : NoSlice;

        // Read: a spot lit by its shape is, to the bounced light, a wide beam that fades to its sides as a flat lamp's light does
        private static void Shaped(Lamp k)
        {
            if (!_shapesOn || k.shape == null || k.shape.gain <= 0f) return;
            k.cookie = _lobe;
            k.cosHalf = Mathf.Cos(ShapeHalf * Mathf.Deg2Rad);
            k.fwd = k.shape.n;
            k.up = k.shape.ex.normalized;
            k.col *= k.shape.gain;
            k.range = k.shape.Reach(k);
        }

        // The cosine of the way off its axis, over the square of a cone of ShapeHalf
        private static Texture2D Lobe()
        {
            float tan = Mathf.Tan(ShapeHalf * Mathf.Deg2Rad);
            var px = new Color32[PatternSize * PatternSize];
            for (int y = 0; y < PatternSize; y++)
                for (int x = 0; x < PatternSize; x++)
                {
                    float u = ((x + 0.5f) / PatternSize * 2f - 1f) * tan, v = ((y + 0.5f) / PatternSize * 2f - 1f) * tan, r = u * u + v * v;
                    byte a = r >= tan * tan ? (byte)0 : (byte)Mathf.RoundToInt(255f / Mathf.Sqrt(1f + r));
                    px[y * PatternSize + x] = new Color32(a, a, a, a);
                }
            var t = new Texture2D(PatternSize, PatternSize, TextureFormat.RGBA32, false, true) { name = "TraceSix Flat Lamp", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.DontSave };
            t.Upload(px);
            t.Apply(false, false);
            return t;
        }

        //--- a lamp's glowing part -----------------------------------------------------------------------------------------

        private static Shape FindShape(Lamp k)
        {
            Transform t = k.light.transform;
            Component fixture = k.light.GetComponentInParent<EFT.Interactive.LampController>(true);
            Shape best = null;
            float near = float.MaxValue;
            if (fixture != null) Look(k, Parts(fixture.transform, true), ref best, ref near);
            // (what the light was placed with: its parent and what stands beside it, as OwnMeshes)
            if (best == null && t.parent != null && t.parent.childCount <= GroupMost) Look(k, Parts(t.parent, false), ref best, ref near);
            if (best == null) return null;
            // (without a LampController nothing says which meshes are its housing: the rays would end in it if the light stands deep inside)
            if (fixture == null && Vector3.Dot(k.pos - best.corner, best.n) < -0.1f) return null;
            best.fixture = Fixture(k.light);
            best.pattern = PatternOf(k.light.cookie as Texture2D);
            best.tan = Mathf.Tan(Mathf.Clamp(k.light.spotAngle, 1f, 170f) * 0.5f * Mathf.Deg2Rad);
            return best;
        }

        private static List<MeshRenderer> Parts(Transform root, bool all)
        {
            if (_fixtureParts.TryGetValue(root, out List<MeshRenderer> parts)) return parts;
            parts = new List<MeshRenderer>();
            if (all) foreach (MeshRenderer r in root.GetComponentsInChildren<MeshRenderer>(true)) Part(r, parts);
            else
            {
                Part(root.GetComponent<MeshRenderer>(), parts);
                for (int i = 0; i < root.childCount; i++)
                {
                    Transform c = root.GetChild(i);
                    Part(c.GetComponent<MeshRenderer>(), parts);
                    for (int j = 0; j < c.childCount && c.childCount <= GroupMost; j++) Part(c.GetChild(j).GetComponent<MeshRenderer>(), parts);
                }
            }
            _fixtureParts[root] = parts;
            return parts;
        }

        private static void Part(MeshRenderer r, List<MeshRenderer> parts)
        {
            if (r == null || r.isPartOfStaticBatch) return;
            string n = r.name;
            int lod = n.IndexOf("LOD", System.StringComparison.Ordinal);
            if (lod >= 0 && lod + 3 < n.Length && n[lod + 3] > '0' && n[lod + 3] <= '9') return;   // (the simpler levels go the same way)
            r.Materials(_shapeMats);
            foreach (Material m in _shapeMats) if (Glows(m)) { parts.Add(r); return; }
        }

        private static bool Glows(Material m) => m != null && m.shader != null && (GiEmission.Of(m) != null || m.shader.name.Contains("Emissive"));

        // The rectangle nearest the light among the glowing parts of these, that it shines out of
        private static void Look(Lamp k, List<MeshRenderer> parts, ref Shape best, ref float near)
        {
            foreach (MeshRenderer r in parts)
            {
                if (r == null) continue;
                MeshFilter mf = r.GetComponent<MeshFilter>();
                Mesh mesh = mf != null ? mf.sharedMesh : null;
                if (mesh == null || Reflector(mesh.name) || Reflector(r.name)) continue;
                Transform t = r.transform;
                Matrix4x4 l2w = t.localToWorldMatrix;
                var axes = new[] { (Vector3)l2w.GetColumn(0), (Vector3)l2w.GetColumn(1), (Vector3)l2w.GetColumn(2) };
                var scale = new Vector3(axes[0].magnitude, axes[1].magnitude, axes[2].magnitude);
                if (Mathf.Min(scale.x, Mathf.Min(scale.y, scale.z)) < 1e-4f) continue;
                for (int i = 0; i < 3; i++) axes[i] /= scale[i];
                // the axis it shines along
                int along = 0;
                for (int i = 1; i < 3; i++) if (Mathf.Abs(Vector3.Dot(axes[i], k.fwd)) > Mathf.Abs(Vector3.Dot(axes[along], k.fwd))) along = i;
                float facing = Vector3.Dot(axes[along], k.fwd);
                if (Mathf.Abs(facing) < 0.85f) continue;
                int u = (along + 1) % 3, v = (along + 2) % 3;
                Vector3 at = Vector3.Scale(l2w.inverse.MultiplyPoint3x4(k.pos), scale);   // (metres, in the mesh's axes)
                r.Materials(_shapeMats);
                for (int s = 0; s < mesh.subMeshCount && s < _shapeMats.Count; s++)
                {
                    if (!Glows(_shapeMats[s])) continue;
                    List<Bounds> pieces = PiecesOf(mesh, s, out List<float> fill);
                    if (pieces == null) continue;
                    // the piece nearest the light
                    int first = -1;
                    float gap0 = float.MaxValue;
                    for (int i = 0; i < pieces.Count; i++)
                    {
                        float g = Gap(at, pieces[i], scale, along, facing);
                        if (g < gap0) { gap0 = g; first = i; }
                    }
                    if (first < 0 || gap0 >= near) continue;
                    // ... and those that make one lamp with it: tubes side by side, a panel's tiles. A part of about its size that glows in
                    // front of it is the lamp instead (the first may be the wires it hangs from)
                    Bounds b = default;
                    int count = 0;
                    for (int tries = 0; tries < 4; tries++)
                    {
                        b = Whole(pieces, first, scale, along, u, v, out count);
                        float front = Front(b, along, facing), most = front + 0.03f, enough = 0.3f * b.size[u] * b.size[v];
                        int next = -1;
                        for (int i = 0; i < pieces.Count; i++)
                        {
                            if (Gap(at, pieces[i], scale, along, facing, 4f) == float.MaxValue) continue;
                            Bounds c = Scaled(pieces[i], scale);
                            if (Front(c, along, facing) <= most || c.size[u] * c.size[v] < enough) continue;
                            most = Front(c, along, facing);
                            next = i;
                        }
                        if (next < 0) break;
                        first = next;
                    }
                    int l = b.size[u] >= b.size[v] ? u : v, w = l == u ? v : u;
                    float len = b.size[l], wide = b.size[w];
                    if (len < ShapeLong || len > ShapeLongest || wide > ShapeWidest || count == 1 && fill[first] < 0.4f) continue;
                    // (not out of a flat panel's edge, nor for a light far behind it: those light the wall beside a lamp)
                    if (wide < 0.1f && b.size[along] > 1.5f * wide || Front(b, along, facing) - at[along] * Mathf.Sign(facing) > 0.35f * k.range) continue;
                    if (len < 2.5f * wide && b.size[along] > 0.6f * wide) continue;   // (a dome or a globe)
                    if (Mathf.Max(Mathf.Abs(at[u] - b.center[u]) - 0.5f * b.size[u], Mathf.Abs(at[v] - b.center[v]) - 0.5f * b.size[v]) > 0.15f) continue;   // (it shines past it: a strip set into a wall)
                    wide = Mathf.Max(wide, 0.03f);
                    var shape = new Shape { n = facing > 0f ? axes[along] : -axes[along], ex = axes[l] * len, ey = axes[w] * wide, deep = b.size[along] };
                    if (Vector3.Dot(Vector3.Cross(shape.ex, shape.ey), shape.n) > 0f) shape.ey = -shape.ey;
                    Vector3 mid = l2w.MultiplyPoint3x4(new Vector3(b.center.x / scale.x, b.center.y / scale.y, b.center.z / scale.z)) + shape.n * (0.5f * b.size[along]);
                    shape.corner = mid - 0.5f * (shape.ex + shape.ey);
                    best = shape;
                    near = gap0;
                }
            }
        }

        private static bool Reflector(string name)
        {
            foreach (string s in Reflectors) if (name.IndexOf(s, System.StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private static float Front(Bounds b, int along, float facing) => b.center[along] * Mathf.Sign(facing) + 0.5f * b.size[along];

        private static Bounds Whole(List<Bounds> pieces, int first, Vector3 scale, int along, int u, int v, out int count)
        {
            Bounds b = Scaled(pieces[first], scale);
            float area = b.size[u] * b.size[v];
            count = 1;
            var left = new List<int>();
            for (int i = 0; i < pieces.Count; i++) if (i != first) left.Add(i);
            for (bool grew = true; grew && left.Count > 0;)
            {
                grew = false;
                for (int j = left.Count - 1; j >= 0; j--)
                {
                    Bounds c = Scaled(pieces[left[j]], scale), both = b;
                    if (Mathf.Abs(c.center[along] - b.center[along]) > 0.3f) continue;
                    both.Encapsulate(c);
                    float a = area + c.size[u] * c.size[v], whole = both.size[u] * both.size[v];
                    if (a < 0.5f * whole && !(a >= 0.2f * whole && Mathf.Max(both.size[u], both.size[v]) <= 1.3f)) continue;
                    b = both;
                    area = a;
                    count++;
                    left.RemoveAt(j);
                    grew = true;
                }
            }
            return b;
        }

        private static Bounds Scaled(Bounds b, Vector3 s) => new Bounds(Vector3.Scale(b.center, s), Vector3.Scale(b.size, s));

        // How far the light stands from a piece (max: it does not shine out of it: over 0.25 m beside it, more than 0.6 m past it or too far behind)
        private static float Gap(Vector3 at, Bounds piece, Vector3 scale, int along, float facing, float behind = 2.5f)
        {
            Bounds b = Scaled(piece, scale);
            Vector3 d = at - b.center, off = Vector3.zero;
            for (int i = 0; i < 3; i++) off[i] = Mathf.Max(Mathf.Abs(d[i]) - 0.5f * b.size[i], 0f) * Mathf.Sign(d[i]);
            float past = off[along] * Mathf.Sign(facing), all = off.magnitude;
            off[along] = 0f;
            return off.magnitude > 0.25f || past > 0.6f || past < -behind ? float.MaxValue : all;
        }

        // The connected parts of a mesh's submesh as boxes in its own axes, and how much of its largest side each fills
        private static List<Bounds> PiecesOf(Mesh mesh, int s, out List<float> fill)
        {
            long key = ((long)mesh.GetInstanceID() << 8) | (uint)(s & 255);
            if (_pieces.TryGetValue(key, out List<Bounds> pieces)) { fill = _pieceFill[key]; return pieces; }
            _pieces[key] = null;
            _pieceFill[key] = fill = null;
            if (mesh.GetSubMesh(s).indexCount > 30000) return null;
            if (!_shapeReads.TryGetValue(mesh, out GiGlass.MeshRead mr)) _shapeReads[mesh] = mr = GiGlass.ReadMesh(mesh);
            string why = null;
            if (!GiGlass.SubTriangles(mesh, s, mr, _shapeSub, ref why)) return null;
            // (corners at one place are one: a mesh splits them at its seams)
            var weld = new Dictionary<Vector3Int, int>();
            var to = new List<int>();
            int Find(int i) { while (to[i] != i) i = to[i] = to[to[i]]; return i; }
            var ids = new int[_shapeSub.Count];
            for (int i = 0; i < ids.Length; i++)
            {
                int p = _shapeSub[i];
                if (p < 0 || p >= mr.v.Length) return null;
                Vector3 x = mr.v[p] * 500f;
                var cell = new Vector3Int(Mathf.RoundToInt(x.x), Mathf.RoundToInt(x.y), Mathf.RoundToInt(x.z));
                if (!weld.TryGetValue(cell, out ids[i])) { weld[cell] = ids[i] = to.Count; to.Add(ids[i]); }
            }
            for (int i = 0; i + 2 < ids.Length; i += 3)
                for (int j = 1; j < 3; j++)
                {
                    int a = Find(ids[i]), b = Find(ids[i + j]);
                    if (a != b) to[b] = a;
                }
            var at = new Dictionary<int, int>();
            var boxes = new List<Bounds>();
            var faces = new List<Vector3>();
            for (int i = 0; i + 2 < ids.Length; i += 3)
            {
                int root = Find(ids[i]);
                Vector3 a = mr.v[_shapeSub[i]], b = mr.v[_shapeSub[i + 1]], c = mr.v[_shapeSub[i + 2]], n = Vector3.Cross(b - a, c - a);
                if (!at.TryGetValue(root, out int k)) { at[root] = k = boxes.Count; boxes.Add(new Bounds(a, Vector3.zero)); faces.Add(Vector3.zero); }
                Bounds box = boxes[k];
                box.Encapsulate(a);
                box.Encapsulate(b);
                box.Encapsulate(c);
                boxes[k] = box;
                faces[k] += new Vector3(Mathf.Abs(n.x), Mathf.Abs(n.y), Mathf.Abs(n.z)) * 0.5f;
            }
            fill = new List<float>();
            for (int k = 0; k < boxes.Count; k++)
            {
                Vector3 e = boxes[k].size;
                float x = e.y * e.z, y = e.x * e.z, z = e.x * e.y;
                fill.Add(x >= y && x >= z ? faces[k].x / Mathf.Max(x, 1e-9f) : y >= z ? faces[k].y / Mathf.Max(y, 1e-9f) : faces[k].z / Mathf.Max(z, 1e-9f));
            }
            _pieces[key] = boxes;
            _pieceFill[key] = fill;
            return boxes;
        }

        //--- how much light its beam pattern lets out ----------------------------------------------------------------------

        private static Pattern PatternOf(Texture2D cookie)
        {
            int id = cookie == null ? 0 : cookie.GetInstanceID();
            if (_patterns.TryGetValue(id, out Pattern p)) return p;
            _patterns[id] = p = new Pattern();
            if (cookie == null) { p.ready = true; return p; }
            Texture2D copy = null;
            try
            {
                copy = new Texture2D(PatternSize, PatternSize, TextureFormat.RGBA32, false, true) { name = "TraceSix Beam Pattern", hideFlags = HideFlags.DontSave };
                if (!GiUnity.Convert(cookie, 0, copy, 0)) throw new System.InvalidOperationException("its format " + cookie.graphicsFormat + " could not be converted");
                int channel = InAlpha(cookie) ? 3 : 0;
                Texture2D held = copy;
                AsyncGPUReadback.Request(copy, 0, r =>
                {
                    if (!r.hasError)
                    {
                        var d = r.GetData<byte>();
                        var a = new byte[PatternSize * PatternSize];
                        for (int i = 0; i < a.Length && i * 4 + channel < d.Length; i++) a[i] = d[i * 4 + channel];
                        p.a = a;
                    }
                    p.ready = true;
                    Object.Destroy(held);
                });
            }
            catch (System.Exception e)
            {
                p.ready = true;
                if (copy != null) Object.Destroy(copy);
                Plugin.LogDetail("[TraceSix] Tube And Panel Lamps: the beam pattern '" + cookie.name + "' could not be read (" + e.Message + "): taken as a plain cone.");
            }
            return p;
        }

        // A pattern over the square of a cone with that tangent: its light over all directions (no pattern: Unity's plain cone)
        private static float Flux(Pattern p, float tan)
        {
            float sum = 0f, cell = 2f * tan / PatternSize;
            for (int y = 0; y < PatternSize; y++)
                for (int x = 0; x < PatternSize; x++)
                {
                    float u = (x + 0.5f) * cell - tan, v = (y + 0.5f) * cell - tan, r = u * u + v * v, c = 1f / (1f + r);
                    float a = p.a != null ? p.a[y * PatternSize + x] / 255f : Mathf.Clamp01((1f - Mathf.Sqrt(r) / tan) * 4f);
                    sum += a * c * Mathf.Sqrt(c);
                }
            return sum * cell * cell;
        }
    }
}
