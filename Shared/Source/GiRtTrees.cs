// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // With Ray Tracing on, the trees in the ray-traced scene lean with the game's wind. Nature/SpeedTreeEFT's global
    // wind moves each vertex along the wind (in the tree's own space) by an amount that grows with its height, then keeps its
    // distance from the root: a lean of the whole tree. Each tree near you is turned about its root by the lean the game gives
    // a point SwayMatchHeight up it, from the game's own inputs: the wind per tree kind WindCalculator computes on the GPU (its
    // buffer read back), or the shader's fallback formula when that is off. The turned matrices go to the native side like the
    // doors' (it refits the top level in place before the trace).
    // "Tree Wind": the nearest trees (Tree Wind Reach / Max Trees) are bent per vertex instead - branches, fronds and
    // leaves - by the game's own vertex wind run on the native side (GISixRTWind.hlsl) from a record per tree: its wind settings,
    // the game's GPU wind for its kind, the time, its matrices and the sun's axes (facing leaves turn to them, as in the game's
    // shadow map). Those trees are sent at rest here (their bending includes the lean).
    internal static class GiRtTrees
    {
        [DllImport("TraceSixRT", CallingConvention = CallingConvention.Cdecl)] private static extern void RtUpdateInstances(int count, int[] index, float[] mats);
        [DllImport("TraceSixRT", CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetTreeWind(int count, int[] inst, float[] recs);

        public static float SwayMatchHeight = 0.75f;   // of the tree's height: where its lean matches the game's
        public static int SwayEvery = 2;               // frames between sway updates at the least: each one refreshes the whole scene's top level
        // ... and no more of them a second than this: each also moves the wind trees' vertices and refits their bottom levels,
        // and the shadows they change are held over several frames anyway. 0 = every SwayEvery frames, whatever the frame rate.
        public static float SwayPerSecond = 30f;
        public static float WindWaitSeconds = 5f;      // a tree's wind settings (TreeWind sets them a moment after loading) waited for this long

        private const int WindRows = 73, WindSlots = 32;   // a tree's record (rows of 4 values, GISixRTWind.hlsl); the native side's slots

        private sealed class Tree
        {
            public int index;           // its instance in the ray-traced scene
            public MeshRenderer rend;
            public Matrix4x4 rest, restInverse, sent;
            public float height;        // object space: SwayMatchHeight x the mesh's top
            public bool off;            // sent off its rest
            public int read;            // 0 its wind settings not read yet, 1 read, -1 it does not sway
            public float firstLook = -1f;
            public int windId;
            public Vector4 global, globalA, globalB, globalC;
            public float adherence, adherenceA;
            public float quality, enabled;   // _WindQuality (the most of its materials), _WindEnabled
            public Vector4[] wind;           // its record's rows 16-63 (WindIds)
            public int slot = -1;            // its wind slot (-1: none)
            public float dist2;
            public bool picked;
        }

        private static readonly List<Tree> _trees = new List<Tree>();
        // The trees within the sway / wind reach (the larger) + CloseMargin of where it was made, the only ones Follow and
        // PickWindTrees go through (Customs: 8749 trees in the scene); made again when the camera has gone CloseMargin from there,
        // a reach changed or trees came or went. Swayed or wind-slotted trees stay in it until put back.
        public static float CloseMargin = 10f;
        private static readonly List<Tree> _close = new List<Tree>();
        private static Vector3 _closeAt;
        private static float _closeReach = -1f;
        private static int _closeOf = -1;   // (the tree count it was made from; -1 = make it)
        private static int[] _idx = new int[64];
        private static float[] _mat = new float[64 * 12];
        private static MaterialPropertyBlock _mpb;
        private static bool _logged;
        private static int _swayFrame = -1000;
        private static float _swayAt = -1000f, _logAt;
        internal static int LastSent, LastWind, LastSlotChanges;   // (the last: trees that took or left a wind slot this frame)

        // the game's GPU wind: 9 float4 a tree kind, read back a frame or two late
        private static EFT.Weather.WindController _controller;
        private static float _lookedForController = -100f;
        private static bool _pending;
        private static float _pendingSince;   // (a request whose callback never came is given up after 2 s)
        private static Vector4[] _windAll = new Vector4[0];
        private static int _globalCount;

        // the wind slots
        private static readonly Tree[] _slot = new Tree[WindSlots];
        private static readonly int[] _slotInst = new int[WindSlots];
        private static readonly float[] _rec = new float[WindSlots * WindRows * 4];
        private static readonly List<Tree> _near = new List<Tree>();
        private static readonly System.Comparison<Tree> ByDistance = (a, b) => a.dist2.CompareTo(b.dist2);
        private static bool _windSent;   // the last wind frame held trees: one without them gives them back

        private static readonly int IdWindVector = Shader.PropertyToID("_ST_WindVector"), IdCalculated = Shader.PropertyToID("_WindCalculated"),
            IdWindId = Shader.PropertyToID("_WindId"), IdEnabled = Shader.PropertyToID("_WindEnabled"), IdQuality = Shader.PropertyToID("_WindQuality"),
            IdGlobal = Shader.PropertyToID("_ST_WindGlobal"), IdGlobalA = Shader.PropertyToID("_ST_WindGlobal_A"),
            IdGlobalB = Shader.PropertyToID("_ST_WindGlobal_B"), IdGlobalC = Shader.PropertyToID("_ST_WindGlobal_C"),
            IdAdherence = Shader.PropertyToID("_ST_WindBranchAdherences"), IdAdherenceA = Shader.PropertyToID("_ST_WindBranchAdherences_A");

        // The record's rows 16-63: SpeedTreeWind (after _WindId), its _A copy, the _B and _C time rates - in the shader's order.
        private static readonly string[] WindNames = { "Global", "Branch", "BranchTwitch", "BranchWhip", "BranchAnchor", "BranchAdherences", "Turbulences",
            "Leaf1Ripple", "Leaf1Tumble", "Leaf1Twitch", "Leaf2Ripple", "Leaf2Tumble", "Leaf2Twitch", "FrondRipple", "Animation" };
        private static readonly string[] TimedNames = { "Global", "Branch", "Leaf1Ripple", "Leaf1Tumble", "Leaf1Twitch", "Leaf2Ripple", "Leaf2Tumble",
            "Leaf2Twitch", "FrondRipple" };
        private static int[] _windIds;
        private static int[] WindIds()
        {
            if (_windIds != null) return _windIds;
            var ids = new List<int>();
            foreach (string n in WindNames) ids.Add(Shader.PropertyToID("_ST_Wind" + n));
            foreach (string n in WindNames) ids.Add(Shader.PropertyToID("_ST_Wind" + n + "_A"));
            foreach (string n in TimedNames) ids.Add(Shader.PropertyToID("_ST_Wind" + n + "_B"));
            foreach (string n in TimedNames) ids.Add(Shader.PropertyToID("_ST_Wind" + n + "_C"));
            return _windIds = ids.ToArray();
        }

        private static readonly VertexAttribute[] WindAttributes =
            { VertexAttribute.Normal, VertexAttribute.TexCoord0, VertexAttribute.TexCoord1, VertexAttribute.TexCoord2, VertexAttribute.Color };

        // A swaying tree's (or bush's) renderer: TreeWind sets its wind on it.
#if SPT41
        internal static bool IsTree(Renderer r) => r != null && r.TryGetComponent(out EFT.SpeedTree.TreeWind _);
#else
        internal static bool IsTree(Renderer r) => r != null && r.GetComponent<EFT.SpeedTree.TreeWind>() != null;
#endif

        // A tree's submeshes' kinds for its wind (0 branch, 1 frond, 2 leaf), from their materials' geometry keyword.
        internal static int[] Kinds(Material[] mats, int subCount)
        {
            var k = new int[subCount];
            for (int i = 0; mats != null && i < mats.Length && i < subCount; i++)
            {
                Material m = mats[i];
                if (m == null) continue;
                k[i] = m.IsKeywordEnabled("GEOM_TYPE_LEAF") ? 2 : m.IsKeywordEnabled("GEOM_TYPE_FROND") ? 1 : 0;
            }
            return k;
        }

        // A wind tree's mesh for RtSetWindMeshes: its normal, uv0, uv1, uv2 and colour where they sit in its position
        // stream (offset, format, dimension; format 0 = not there), then its first entry in kinds; its listed submeshes' kinds.
        internal static void Describe(int meshIndex, Mesh m, int stream, int[] kindOfSub, List<int> listed, List<int> desc, List<int> kinds)
        {
            desc.Add(meshIndex);
            foreach (VertexAttribute a in WindAttributes)
            {
                int f = 0, off = 0, dim = 0;
                if (m.HasVertexAttribute(a) && m.GetVertexAttributeStream(a) == stream)
                {
                    f = FormatCode(m.GetVertexAttributeFormat(a));
                    off = m.GetVertexAttributeOffset(a);
                    dim = m.GetVertexAttributeDimension(a);
                }
                desc.Add(f > 0 ? off : 0);
                desc.Add(f);
                desc.Add(f > 0 ? dim : 0);
            }
            desc.Add(kinds.Count);
            if (listed != null) foreach (int k in listed) kinds.Add(kindOfSub != null && k < kindOfSub.Length ? kindOfSub[k] : 0);
        }

        private static int FormatCode(VertexAttributeFormat f) =>
            f == VertexAttributeFormat.Float32 ? 1 : f == VertexAttributeFormat.Float16 ? 2 : f == VertexAttributeFormat.UNorm8 ? 3
            : f == VertexAttributeFormat.UNorm16 ? 4 : f == VertexAttributeFormat.SNorm8 ? 5 : f == VertexAttributeFormat.SNorm16 ? 6 : 0;

        // From GiRt's scene build: a placed mesh that is a swaying tree.
        internal static void Consider(int index, MeshRenderer rend, Mesh mesh, Matrix4x4 l2w)
        {
            if (mesh == null || !IsTree(rend)) return;
            float top = mesh.bounds.max.y;
            if (top <= 0.5f) return;
            _trees.Add(new Tree { index = index, rend = rend, rest = l2w, restInverse = l2w.inverse, sent = l2w, height = top * SwayMatchHeight });
        }

        internal static void Clear()
        {
            _trees.Clear();
            _close.Clear();
            _closeOf = -1;
            _logged = false;
            _logAt = Time.unscaledTime + 5f;
            _controller = null;
            _lookedForController = -100f;
            _globalCount = 0;
            LastSent = LastWind = 0;
            for (int s = 0; s < WindSlots; s++) _slot[s] = null;
            _windSent = false;   // (the native side's slots go with its scene)
        }

        // "Trace Swaying Trees" off (or SixBench's still trees): every tree back to rest and the wind slots freed.
        private static bool Swaying => GiConfig.RtSway.Value && !GiTest.RtTreesStill;

        // Each frame with the ray-traced scene up: the trees within reach to their sway, the ones that left it back to rest.
        internal static void Follow(Vector3 camPos)
        {
            int n = 0;
            LastSlotChanges = 0;
            if (_trees.Count == 0) { LastSent = 0; return; }
            // (half a frame of slack: at a frame rate that fits SwayPerSecond a whole number of times no turn is missed)
            int frame = Time.frameCount;
            float now = Time.unscaledTime;
            if (frame - _swayFrame < SwayEvery
                || (SwayPerSecond > 0f && !GiTest.RtSwayUnpaced && now - _swayAt < 1f / SwayPerSecond - 0.5f * Time.unscaledDeltaTime)) { LastSent = 0; return; }
            _swayFrame = frame;
            _swayAt = now;
            PollWind();
            Vector4 wv = Shader.GetGlobalVector(IdWindVector);
            float f = Mathf.Clamp(wv.w, 0.1f, 1f);
            bool calculated = Shader.GetGlobalFloat(IdCalculated) > 0f;
            float time = Time.timeSinceLevelLoad;   // (the shader's _Time.y)
            float reach = GiConfig.RtTreeReach.Value, reach2 = reach * reach;
            UpdateClose(camPos, Mathf.Max(reach, GiConfig.RtWindReach.Value));
            PickWindTrees(camPos);
            int swaying = 0;
            foreach (Tree t in _close)
            {
                bool near = (new Vector3(t.rest.m03, t.rest.m13, t.rest.m23) - camPos).sqrMagnitude <= reach2;
                Matrix4x4 swayedM = t.rest;
                bool swayed = near && t.slot < 0 && Swaying && Read(t) > 0 && Sway(t, wv, f, calculated, time, out swayedM);
                if (!swayed && !t.off) continue;   // (at rest and staying there)
                Matrix4x4 m = swayed ? swayedM : t.rest;
                t.off = swayed;
                if (swayed) swaying++;
                if (!Moved(m, t.sent)) continue;
                t.sent = m;
                Add(ref n, t.index, m);
            }
            Send(n);
            SendWind(wv, calculated, time);
            bool logTurn = now >= _logAt;
            if (logTurn) _logAt = now + 5f;
            if (!_logged && (swaying > 0 || LastWind > 0 || logTurn))
            {
                _logged = true;
                int kinds = 0;
                foreach (Tree t in _trees) if (t.read > 0) kinds++;
                Plugin.MyLog.LogInfo("[TraceSix] Swaying trees: " + _trees.Count + " tree(s) in the ray-traced scene, " + swaying + " swaying within "
                    + reach.ToString("F0") + " m, " + LastWind + " bent by the wind branch by branch within " + GiConfig.RtWindReach.Value.ToString("F0") + " m ("
                    + kinds + " with their wind read), wind from " + (calculated ? "the game's GPU wind (" + _globalCount + " kind(s) read back)" : "the shader's fallback formula") + ".");
            }
            else if (GiConfig.DebugLog.Value && logTurn)
                Plugin.MyLog.LogInfo("[TraceSix] Swaying trees: " + swaying + " swaying, " + n + " sent this frame, " + LastWind + " bent by the wind.");
        }

        private static void UpdateClose(Vector3 camPos, float reach)
        {
            if (_closeOf == _trees.Count && reach == _closeReach && (camPos - _closeAt).sqrMagnitude <= CloseMargin * CloseMargin) return;
            _closeOf = _trees.Count;
            _closeReach = reach;
            _closeAt = camPos;
            float r = reach + CloseMargin, r2 = r * r;
            _close.Clear();
            foreach (Tree t in _trees)
                if (t.off || t.slot >= 0 || (new Vector3(t.rest.m03, t.rest.m13, t.rest.m23) - camPos).sqrMagnitude <= r2) _close.Add(t);
        }

        // The nearest trees within Tree Wind Reach take the wind slots; one keeps its slot while it stays among them.
        private static void PickWindTrees(Vector3 camPos)
        {
            float reach = GiConfig.RtWindReach.Value;
            int max = reach > 0f && Swaying ? Mathf.Clamp(GiConfig.RtWindMax.Value, 1, WindSlots) : 0;
            _near.Clear();
            if (max > 0)
            {
                float reach2 = reach * reach;
                foreach (Tree t in _close)
                {
                    t.dist2 = (new Vector3(t.rest.m03, t.rest.m13, t.rest.m23) - camPos).sqrMagnitude;
                    if (t.dist2 <= reach2 && t.rend != null && Read(t) > 0) _near.Add(t);
                }
                if (_near.Count > max)
                {
                    _near.Sort(ByDistance);
                    _near.RemoveRange(max, _near.Count - max);
                }
            }
            foreach (Tree t in _near) t.picked = true;
            for (int s = 0; s < WindSlots; s++)
            {
                Tree t = _slot[s];
                if (t == null || t.picked) continue;
                t.slot = -1;
                _slot[s] = null;
                LastSlotChanges++;
            }
            int free = 0;
            foreach (Tree t in _near)
            {
                t.picked = false;
                if (t.slot >= 0) continue;
                while (free < WindSlots && _slot[free] != null) free++;
                if (free == WindSlots) continue;
                _slot[free] = t;
                t.slot = free;
                LastSlotChanges++;
            }
        }

        // The slots' trees and their records to the native side (and, once, an empty frame after the last tree left).
        private static void SendWind(Vector4 wv, bool calculated, float time)
        {
            int count = 0, held = 0;
            for (int s = 0; s < WindSlots; s++) if (_slot[s] != null) { count = s + 1; held++; }
            LastWind = held;
            if (count == 0 && !_windSent) return;
            _windSent = count > 0;
            Light sun = GiProbes.Sun;
            // the "view" facing leaves turn to: the sun's shadow camera (right, up, back), as the game's shadow map draws them
            Vector3 right = sun != null ? sun.transform.right : Vector3.right;
            Vector3 up = sun != null ? sun.transform.up : Vector3.forward;
            Vector3 back = sun != null ? -sun.transform.forward : Vector3.up;
            int[] ids = WindIds();
            for (int s = 0; s < count; s++)
            {
                Tree t = _slot[s];
                _slotInst[s] = t != null ? t.index : -1;
                if (t == null) continue;
                int o = s * WindRows * 4;
                Row(o, 0, new Vector4(t.quality, t.enabled, 0f, 0f));
                Row(o, 1, wv);
                Row(o, 2, new Vector4(calculated ? 1f : 0f, 0f, 0f, 0f));
                Row(o, 3, new Vector4(time / 20f, time, time * 2f, time * 3f));
                for (int c = 0; c < 4; c++) { Row(o, 4 + c, t.rest.GetColumn(c)); Row(o, 8 + c, t.restInverse.GetColumn(c)); }
                Row(o, 12, right);
                Row(o, 13, up);
                Row(o, 14, back);
                Row(o, 15, new Vector4(System.BitConverter.Int32BitsToSingle(t.windId), 0f, 0f, 0f));
                for (int j = 0; j < ids.Length; j++) Row(o, 16 + j, t.wind != null && j < t.wind.Length ? t.wind[j] : Vector4.zero);
                bool gpu = calculated && t.windId >= 0 && t.windId < _globalCount;
                for (int j = 0; j < 9; j++) Row(o, 64 + j, gpu ? _windAll[t.windId * 9 + j] : Vector4.zero);
            }
            RtSetTreeWind(count, _slotInst, _rec);
        }

        private static void Row(int at, int row, Vector4 v)
        {
            int b = at + row * 4;
            _rec[b] = v.x; _rec[b + 1] = v.y; _rec[b + 2] = v.z; _rec[b + 3] = v.w;
        }

        private static void Add(ref int n, int index, Matrix4x4 m)
        {
            if (n == _idx.Length)
            {
                System.Array.Resize(ref _idx, n * 2);
                System.Array.Resize(ref _mat, n * 2 * 12);
            }
            _idx[n] = index;
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 4; c++) _mat[n * 12 + r * 4 + c] = m[r, c];
            n++;
        }

        private static void Send(int n)
        {
            if (n > 0) RtUpdateInstances(n, _idx, _mat);
            LastSent = n;
        }

        private static bool Moved(Matrix4x4 a, Matrix4x4 b)
        {
            for (int e = 0; e < 12; e++) if (Mathf.Abs(a[e >> 2, e & 3] - b[e >> 2, e & 3]) > 1e-4f) return true;
            return false;
        }

        // The tree's wind settings: TreeWind's property block (or its material's, without one), once.
        private static int Read(Tree t)
        {
            if (t.read != 0) return t.read;
            if (t.rend == null) return t.read = -1;
            if (_mpb == null) _mpb = new MaterialPropertyBlock();
            t.rend.GetPropertyBlock(_mpb);
            if (t.firstLook < 0f) t.firstLook = Time.unscaledTime;
#if SPT41
            bool block = !_mpb.isEmpty;
#else
            var treeWind = t.rend.GetComponent<EFT.SpeedTree.TreeWind>();
            bool block = treeWind != null && treeWind._mpb != null;
#endif
            if (!block && Time.unscaledTime - t.firstLook < WindWaitSeconds) return 0;
            Material mat = t.rend.sharedMaterial;
            float quality = 0f;
            foreach (Material m in t.rend.sharedMaterials) if (m != null && m.HasProperty(IdQuality)) quality = Mathf.Max(quality, m.GetFloat(IdQuality));
            float enabled = block ? _mpb.GetFloat(IdEnabled) : mat != null && mat.HasProperty(IdEnabled) ? mat.GetFloat(IdEnabled) : 1f;
            if (quality * enabled <= 0f || mat == null) return t.read = -1;
            // (a value the block does not set comes from the material, as when the game draws it)
#if SPT41
            Vector4 V(int id) => block && _mpb.HasVector(id) ? _mpb.GetVector(id) : mat.HasProperty(id) ? mat.GetVector(id) : Vector4.zero;
#else
            Vector4 V(int id)
            {
                Vector4 set = block ? _mpb.GetVector(id) : Vector4.zero;
                return set != Vector4.zero || !mat.HasProperty(id) ? set : mat.GetVector(id);
            }
#endif
            t.windId = Mathf.RoundToInt(block ? _mpb.GetFloat(IdWindId) : 0f);
            t.global = V(IdGlobal); t.globalA = V(IdGlobalA); t.globalB = V(IdGlobalB); t.globalC = V(IdGlobalC);
            t.adherence = V(IdAdherence).x; t.adherenceA = V(IdAdherenceA).x;
            t.quality = quality;
            t.enabled = enabled;
            int[] ids = WindIds();
            t.wind = new Vector4[ids.Length];
            for (int j = 0; j < ids.Length; j++) t.wind[j] = V(ids[j]);
            return t.read = 1;
        }

        // Nature/SpeedTreeEFT's global wind at the tree's match height, as a turn about its root (object space, before its scale).
        private static bool Sway(Tree t, Vector4 wv, float f, bool calculated, float time, out Matrix4x4 m)
        {
            m = t.rest;
            Vector4 g;
            if (calculated)
            {
                if (t.windId < 0 || t.windId >= _globalCount) return false;
                g = _windAll[t.windId * 9];
            }
            else g = Vector4.Lerp(t.global, t.globalA, f) + Vector4.Lerp(t.globalC, t.globalB, f) * time;
            if (g.z <= 1e-4f) return false;
            float h = t.height;
            float adjust = Mathf.Max(h - 0.25f / g.z, 0f) * g.z;
            adjust = adjust > 0f ? Mathf.Pow(adjust, 2f * g.w) : 0f;
            float ty = Tri(t.rest.m13 + 0.8f * g.x);
            float osc = Tri(t.rest.m03 + g.x) + ty * ty;
            float move = (g.y * osc + Mathf.Lerp(t.adherence, t.adherenceA, f) / g.z) * adjust;
            // the wind in the tree's own space (the shader: the world wind dotted with the object-to-world columns, normalised)
            var w = new Vector3(wv.x * t.rest.m00 + wv.y * t.rest.m10 + wv.z * t.rest.m20,
                                wv.x * t.rest.m01 + wv.y * t.rest.m11 + wv.z * t.rest.m21,
                                wv.x * t.rest.m02 + wv.y * t.rest.m12 + wv.z * t.rest.m22);
            if (w.sqrMagnitude < 1e-12f || float.IsNaN(move) || Mathf.Abs(move) < 1e-5f) return false;
            w.Normalize();
            Quaternion q = Quaternion.FromToRotation(Vector3.up, new Vector3(w.x * move, h, w.z * move));
            m = t.rest * Matrix4x4.Rotate(q);
            return true;
        }

        // SpeedTree's smoothed triangle wave: -1..1
        private static float Tri(float v)
        {
            float a = Mathf.Abs((v + 0.5f - Mathf.Floor(v + 0.5f)) * 2f - 1f);
            return (a * a * (3f - 2f * a) - 0.5f) * 2f;
        }

        // The wind buffer the trees draw with this frame (WindCalculator swaps its two each frame), read back without a stall:
        // every kind's 9 rows (the tree wind takes them all; the sway its Global row).
        // Taken in the request's own callback: a finished request's data is there for one frame only, and the sway's updates are
        // further apart than that (polled from them, most requests had lapsed - the wind stood still, and the trees with it).
        private static readonly System.Action<AsyncGPUReadbackRequest> WindRead = OnWindRead;
        private static void OnWindRead(AsyncGPUReadbackRequest req)
        {
            _pending = false;
            if (req.hasError) return;
            var data = req.GetData<Vector4>();
            if (_windAll.Length != data.Length) _windAll = new Vector4[data.Length];
            data.CopyTo(_windAll);
            _globalCount = data.Length / 9;
        }

        private static void PollWind()
        {
            if (_pending && Time.unscaledTime - _pendingSince < 2f) return;
            if (_controller == null && Time.unscaledTime - _lookedForController > 5f)
            {
                _lookedForController = Time.unscaledTime;
                _controller = GiUnity.FindOne<EFT.Weather.WindController>();
            }
            ComputeBuffer buffer = _controller != null && _controller._windCalculator != null ? _controller._windCalculator._windBuffer : null;
            if (buffer == null || !buffer.Valid() || buffer.stride != 144) return;
            _pending = true;
            _pendingSince = Time.unscaledTime;
            AsyncGPUReadback.Request(buffer, WindRead);
        }
    }
}
