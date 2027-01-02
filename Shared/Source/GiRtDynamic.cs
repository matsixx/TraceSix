// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Comfort.Common;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // With Ray Tracing on, the characters near you - bots, other players, corpses, your own body, their gear and guns -
    // in the ray-traced scene: they show in the ray-traced reflections, cast their sun and lamp shadows from the rays (taken
    // out of the game's sun shadow: TakeOut), and shade the bounced light and the ray-traced AO. Every frame (GiRtCamera, before the trace in
    // the same command buffer): each skinned part's vertices this frame (Unity's skinned buffer, in its root bone's space)
    // packed in world space into one texture (GISixDynPack), and the frame's layout handed over by event 68 + slot (the render
    // thread can be a frame behind); rigid parts (helmets, guns) by their transforms. A mesh's indices (and a rigid one's
    // vertices and its texture coordinates) go over once (RtDynMesh). Materials: each one's texture x tint drawn into a tile of
    // a small atlas of their own as it shows up (the least used let go when it is full), and its average colour - what a far
    // or blurry ray reads, and all a material gets while its tile waits.
    // "Trace Loose Loot": the loose loot within the same reach too, its parts rigid ones (TraceLoot).
    internal static class GiRtDynamic
    {
        private const string Dll = "TraceSixRT";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int RtDynEpoch();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void RtDynMesh(int id, IntPtr vb, int stride, int posOffset, int posFormat, IntPtr ib, int index32, int vertexCount, int[] subs, int subCount,
                                             IntPtr uvVb, int uvStride, int uvOffset, int uvFormat);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void RtSetDynamic(int slot, IntPtr tex, int verts, int[] ints, int intCount, float[] floats, int floatCount,
                                                IntPtr atlas, int atlasGen, int tile);

        public static float SphereMargin = 0.3f;   // m round a character's bounds: a ray passing all of them skips the characters
        public static bool ShadowMotion = true;    // the sun shadow's history follows each character's shadow as it moves (RTSUNTEMPORAL)
        public static float RescanSeconds = 2f;    // a character's renderers listed again this often (gear, weapon changes)
        public static int NewMeshesPerFrame = 4;   // each asks Unity's render thread for its buffers (a sync)
        public static int NewColoursPerFrame = 16;
        private const int TexCols = 3072, VertsPerRow = 1024, MaxVerts = 2048 * VertsPerRow;
        private const uint Grey = 0xff808080u;

        private struct Part
        {
            public Renderer r;
            public SkinnedMeshRenderer skin;   // null: rigid
            public Mesh mesh;
            public Material[] mats;
            public int lod;                    // its level of detail in a LODGroup of the character (-1 none)
        }
        private sealed class Char
        {
            public EFT.Player player;
            public Part[] parts = new Part[0];
            public GameObject handsObject;
            public float scannedAt = -100f;
            public int takenFrame = -10;       // the last frame its parts were out of the game's shadow
        }
        private struct Pack { public GraphicsBuffer gb; public int count, stride, first; public Matrix4x4 m; }

        private static readonly Dictionary<int, Char> _chars = new Dictionary<int, Char>();
        private static readonly Dictionary<int, bool> _meshes = new Dictionary<int, bool>();   // handed over (true) or unusable (false)
        private static readonly List<KeyValuePair<float, EFT.Player>> _near = new List<KeyValuePair<float, EFT.Player>>();
        private static readonly List<Pack> _packs = new List<Pack>();
        private static readonly List<KeyValuePair<int, GraphicsBuffer>> _toFree = new List<KeyValuePair<int, GraphicsBuffer>>();
        private static readonly List<Renderer> _scratch = new List<Renderer>();
        private static int[] _ints = new int[1024], _rigidInts = new int[256];
        private static float[] _floats = new float[256];
        private static float[] _spheres = new float[64];
        private const int MaxMovers = 8;           // (RTSUNTEMPORAL's arrays)
        private static readonly EFT.Player[] _movers = new EFT.Player[MaxMovers];
        private static readonly Vector4[] _moverLocal = new Vector4[MaxMovers];   // each one's sphere in its body's frame (w = radius)
        private static int _moverCount;
        private static readonly Vector4[] _sph = new Vector4[MaxMovers], _move = new Vector4[3 * MaxMovers];
        private static Dictionary<int, Matrix4x4> _rootsBefore = new Dictionary<int, Matrix4x4>(), _rootsNow = new Dictionary<int, Matrix4x4>();
        private static int _ni, _nr, _nf;
        private static int[] _subs = new int[48];
        private static readonly int[] _packP = new int[4];
        private static RenderTexture _tex;
        private static IntPtr _texPtr;
        private static int _frame = -1, _epoch = -1, _registeredThisFrame, _logged, _sentFrames;
        private static bool _sentEmpty = true;

        private static readonly Comparison<KeyValuePair<float, EFT.Player>> Nearer = (a, b) => a.Key.CompareTo(b.Key);
        private static readonly int IdSrc = Shader.PropertyToID("_GiDynSrc"), IdDst = Shader.PropertyToID("_GiDynDst"),
            IdP = Shader.PropertyToID("_GiDynP"), IdM = Shader.PropertyToID("_GiDynM"),
            IdCharSph = Shader.PropertyToID("_GiRtCharSph"), IdCharMove = Shader.PropertyToID("_GiRtCharMove"), IdCharCount = Shader.PropertyToID("_GiRtCharCount");

        // "Trace Characters" and "Trace Loose Loot": either without the other (Record).
        private static bool CharactersOn => GiConfig.RtChars.Value && !GiTest.RtNoCharacters;
        private static bool LootOn => GiConfig.RtLoot.Value && !GiTest.RtNoLoot;

        // Into rc before GiRtCamera's trace event (once a frame: VR's second eye traces the same build).
        internal static void Record(CommandBuffer rc, Vector3 camPos)
        {
            int frame = Time.frameCount;
            if (frame == _frame) return;
            _frame = frame;
            FreeOld(frame, false);
            PollColours();
            int slot = frame & 3;
            if (GiRt.Ready) DrawTiles(frame);
            ComputeShader cs = GiAssets.DynPack;
            bool people = CharactersOn;
            bool on = GiRt.Ready && cs != null && (people || LootOn);
            if (!on)
            {
                _moverCount = 0;
                GiveBack(-1);
                LetRest(-1);
                if (!_sentEmpty) { Send(rc, slot, 0, 0, 0); _sentEmpty = true; }
                return;
            }
            bool take = TakeCharacters && GiSunWorld.RaysOwnSun;
            int epoch = RtDynEpoch();
            if (epoch != _epoch) { _epoch = epoch; _meshes.Clear(); _atlasGen++; }   // (the native side let its copy of the atlas go too)
            _registeredThisFrame = 0;
            float now = Time.unscaledTime;

            // the characters within reach, nearest first (yours always)
            _near.Clear();
            EFT.GameWorld world = Singleton<EFT.GameWorld>.Instantiated ? Singleton<EFT.GameWorld>.Instance : null;
            float reach = Mathf.Max(GiConfig.RtDynReach.Value, 1f), reach2 = reach * reach;
            if (world != null && people)
                foreach (EFT.Player p in world.AllPlayersEverExisted)
                {
                    if (p == null) continue;
                    float d2 = (((Component)p).transform.position - camPos).sqrMagnitude;
                    if (p.IsYourPlayer) d2 = -1f;
                    else if (d2 > reach2) continue;
                    _near.Add(new KeyValuePair<float, EFT.Player>(d2, p));
                }
            _near.Sort(Nearer);
            int max = Mathf.Clamp(GiConfig.RtDynMax.Value, 1, 64);

            _ni = 2; _nr = 0; _nf = 0;
            int chars = 0, rigid = 0, skinned = 0, verts = 0;
            _packs.Clear();
            _moverCount = 0;
            for (int k = 0; k < _near.Count && chars < max; k++)
            {
                EFT.Player p = _near[k].Value;
                Char c = Entry(p, now);
                bool own = p.IsYourPlayer;
                Push(ref _ints, ref _ni, own ? 1 : 0);
                int partsAt = _ni;
                Push(ref _ints, ref _ni, 0);
                int parts = 0;
                bool hasBounds = false;
                Bounds around = default;
                bool waiting = false;   // (a part whose mesh is not handed over yet: the character keeps the game's shadow until it is)
                bool lower = false;     // a lower level of detail is the one drawn
                foreach (Part part in c.parts)
                    if (part.lod > 0 && part.r != null && part.r.enabled && part.r.isVisible) { lower = true; break; }
                foreach (Part part in c.parts)
                {
                    Renderer r = part.r;
                    if (r == null || part.mesh == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    // a part out of the game's shadow: its mode as the game has it. Its first level of detail counts whether drawn
                    // or not: off-screen, it still casts into view (KeepSkinned) - unless it is kept from drawing on purpose
                    bool taken = _taken.TryGetValue(r.GetInstanceID(), out Taken t);
                    bool drawn = taken || r.isVisible;
                    if (taken ? part.lod > 0 : !drawn && (part.lod > 0 || part.lod == 0 && lower || r.forceRenderingOff)) continue;
                    ShadowCastingMode sm = taken ? t.was : r.shadowCastingMode;
                    // (your first-person body: the shadow-only parts are the whole of you; others: what is drawn)
                    if (own ? sm == ShadowCastingMode.Off : sm == ShadowCastingMode.ShadowsOnly) continue;
                    if (part.skin != null)
                    {
                        int n = part.mesh.vertexCount;
                        if (n <= 0 || verts + n > MaxVerts) continue;
                        if (!Registered(part.mesh, false)) { waiting |= !_meshes.ContainsKey(Key(part.mesh, false)); continue; }
                        SkinnedMeshRenderer s = part.skin;
                        bool skinnedNow = taken || part.lod <= 0 && KeepSkinned(s, frame) || drawn;
                        if ((s.vertexBufferTarget & GraphicsBuffer.Target.Raw) == 0) { s.vertexBufferTarget |= GraphicsBuffer.Target.Raw; waiting = true; continue; }   // (skinned with it from the next frame)
                        if (!skinnedNow) continue;
                        GraphicsBuffer gb = null;
                        try { gb = s.SkinnedBuffer(); } catch (Exception) { }
                        if (gb == null) continue;
                        _toFree.Add(new KeyValuePair<int, GraphicsBuffer>(frame, gb));
                        if (gb.count < n || gb.stride < 12) continue;
                        Transform space = s.rootBone != null ? s.rootBone : s.transform;
                        _packs.Add(new Pack { gb = gb, count = n, stride = gb.stride, first = verts, m = space.localToWorldMatrix });
                        Push(ref _ints, ref _ni, Key(part.mesh, false));
                        Push(ref _ints, ref _ni, verts);
                        Push(ref _ints, ref _ni, n);
                        PushColours(ref _ints, ref _ni, part);
                        verts += n;
                        parts++;
                        skinned++;
                        if (hasBounds) around.Encapsulate(r.bounds); else { around = r.bounds; hasBounds = true; }
                    }
                    else
                    {
                        if (!Registered(part.mesh, true)) { waiting |= !_meshes.ContainsKey(Key(part.mesh, true)); continue; }
                        PushRigid(part, r, own);
                        rigid++;
                        if (hasBounds) around.Encapsulate(r.bounds); else { around = r.bounds; hasBounds = true; }
                    }
                }
                _ints[partsAt] = parts;
                if (4 * chars + 4 > _spheres.Length) Array.Resize(ref _spheres, _spheres.Length * 2);
                _spheres[4 * chars] = around.center.x; _spheres[4 * chars + 1] = around.center.y; _spheres[4 * chars + 2] = around.center.z;
                _spheres[4 * chars + 3] = hasBounds ? around.extents.magnitude + SphereMargin : 0f;
                if (hasBounds && _moverCount < MaxMovers)
                {
                    _movers[_moverCount] = p;
                    Vector3 local = ((Component)p).transform.worldToLocalMatrix.MultiplyPoint3x4(around.center);
                    _moverLocal[_moverCount++] = new Vector4(local.x, local.y, local.z, around.extents.magnitude + SphereMargin);
                }
                chars++;
                if (take && parts > 0 && (!waiting || c.takenFrame == frame - 1))
                {
                    foreach (Part part in c.parts) TakeOut(part, frame, own);
                    c.takenFrame = frame;
                }
            }
            int traced = chars;
            TraceLoot(world, camPos, reach2, now, frame, take, ref chars, ref rigid);
            GiveBack(take ? frame : -1);
            LetRest(frame);
            _ints[0] = chars;
            _ints[1] = rigid;
            for (int i = 0; i < _nr; i++) Push(ref _ints, ref _ni, _rigidInts[i]);
            // after the rigid parts' matrices: each character's bounding sphere
            if (_nf + 4 * chars > _floats.Length) Array.Resize(ref _floats, Mathf.Max(_floats.Length * 2, _nf + 4 * chars));
            Array.Copy(_spheres, 0, _floats, _nf, 4 * chars);
            _nf += 4 * chars;

            // the skinned parts' vertices into the texture, in world space
            if (verts > 0 && EnsureTex((verts + VertsPerRow - 1) / VertsPerRow))
            {
                int kernel = GiAssets.DynPackKernel;
                foreach (Pack pk in _packs)
                {
                    _packP[0] = pk.count; _packP[1] = pk.stride; _packP[2] = pk.first; _packP[3] = 0;
                    rc.SetComputeBufferParam(cs, kernel, IdSrc, pk.gb);
                    rc.SetComputeTextureParam(cs, kernel, IdDst, _tex);
                    rc.SetComputeIntParams(cs, IdP, _packP);
                    rc.SetComputeMatrixParam(cs, IdM, pk.m);
                    rc.DispatchCompute(cs, kernel, (pk.count + 63) / 64, 1, 1);
                }
            }
            else verts = 0;
            Send(rc, slot, verts, _ni, _nf);
            _sentEmpty = false;
            if (_logged == 0 && (skinned > 0 || rigid > 0) || GiConfig.DebugLog.Value && ++_sentFrames % 600 == 0)
            {
                _logged = 1;
                Plugin.MyLog.LogInfo("[TraceSix] Characters traced: " + (people ? "" : "(Trace Characters off) ") + traced + " character(s) within " + reach.ToString("F0") + " m, " + skinned + " skinned part(s) ("
                    + verts + " vertices), " + rigid + " rigid part(s), " + _meshes.Count + " mesh(es) handed over, " + _colours.Count + " colour(s) known, "
                    + _tileOf.Count + " texture tile(s)" + (_atlasFailed ? " (no atlas: average colours only)" : "") + "; " + _taken.Count + " part(s) out of the game's sun shadow.");
            }
            if (_lootTraced > 0 && !_lootLogged || GiConfig.DebugLog.Value && _lootListed > 0 && _sentFrames % 600 == 0)
            {
                _lootLogged = true;
                Plugin.MyLog.LogInfo("[TraceSix] Loose loot traced: " + _lootTraced + " of " + _lootNear.Count + " item(s) within " + reach.ToString("F0") + " m, "
                    + _lootParts + " part(s), " + _lootSpheres + " bounding sphere(s)" + (chars > DynMaxSpheres ? " (more than " + DynMaxSpheres + " with the characters': every ray looks)" : "")
                    + (_lootCut ? "; the nearest only, the instance room used up" : "") + (_lootSkinned > 0 ? "; " + _lootSkinned + " skinned part(s) not traced (they keep the game's shadow)" : "") + ".");
            }
            if (_taken.Count > 0 && !_saidTaken)
            {
                _saidTaken = true;
                int hidden = 0;
                foreach (Taken t in _taken.Values) if (t.how == 2) hidden++;
                Plugin.MyLog.LogInfo("[TraceSix] Characters traced: " + _taken.Count + " part(s) out of the game's sun shadow (" + hidden
                    + " shadow-only ones not drawn), their shadows from the rays.");
            }
            if (_kept.Count > 0 && !_saidKept)
            {
                _saidKept = true;
                Plugin.MyLog.LogInfo("[TraceSix] Characters traced: " + _kept.Count + " part(s) kept moving while nothing draws them, for their lamp shadows.");
            }
        }

        // --- "Trace Loose Loot": the loose loot near you ------------------------------------------------------------------
        // GameWorld.LootItems within Non-Static Reach (not the bodies: Corpse is a LootItem, and they are characters), listed
        // again every LootRescanSeconds, nearest first. Each item's MeshRenderers go over as rigid parts (a mesh once, then a
        // transform a frame, like a character's helmet), and come out of the game's sun shadow the way a character's do (TakeOut,
        // once its meshes are handed over). Skinned loot parts stay out of the rays and keep the game's shadow. The shader skips
        // the characters' top level for a ray passing every character's bounding sphere (DynNear; at most DynMaxSpheres, else
        // every ray looks), so the loot gets spheres too: as characters with no parts of their own (no instance), one a group of
        // items (GroupLoot).
        public static int MaxLootParts = 1500;        // rigid loot parts a frame at most, the nearest items first
        public static float LootRescanSeconds = 2f;   // the loot within reach (and its grouping) listed again this often
        public static float LootCell = 16f;           // m: the items first grouped by cells this size, then joined to fit
        private const int DynMaxSpheres = 8, DynMaxInstances = 2048;   // GISixRT.cpp's kDynMaxSpheres, kDynMaxInst
        private sealed class Loot
        {
            public EFT.Interactive.LootItem item;
            public object itemRef;             // its Item when listed: the parts read again if the object comes back with another
            public Part[] parts;
            public int skinned, group, listed, takenFrame = -10;
        }
        private static readonly Dictionary<int, Loot> _loot = new Dictionary<int, Loot>();
        private static readonly List<Loot> _lootNear = new List<Loot>();
        private static readonly List<KeyValuePair<float, Loot>> _lootSort = new List<KeyValuePair<float, Loot>>();
        private static readonly List<int> _lootDrop = new List<int>();
        private static readonly Comparison<KeyValuePair<float, Loot>> NearerLoot = (a, b) => a.Key.CompareTo(b.Key);
        private static float _lootListedAt = -100f;
        private static int _lootListed, _lootGroups, _lootTraced, _lootParts, _lootSpheres, _lootSkinned;
        private static bool _lootCut, _lootLogged;
        private static bool[] _groupHas = new bool[DynMaxSpheres];
        private static Bounds[] _groupBox = new Bounds[DynMaxSpheres];
        private static readonly Dictionary<long, int> _cellGroup = new Dictionary<long, int>();
        private static float[] _gMin = new float[96], _gMax = new float[96];
        private static int[] _gMap = new int[32], _gCompact = new int[32];
        private static readonly List<int> _alive = new List<int>();

        // After the characters (their parts and spheres in): the loot's rigid parts, then its groups' spheres as characters.
        private static void TraceLoot(EFT.GameWorld world, Vector3 camPos, float reach2, float now, int frame, bool take, ref int chars, ref int rigid)
        {
            _lootTraced = _lootParts = _lootSpheres = 0;
            _lootCut = false;
            if (world == null || !LootOn)
            {
                if (_loot.Count > 0 || _lootNear.Count > 0) { _loot.Clear(); _lootNear.Clear(); _lootGroups = 0; _lootListedAt = -100f; }
                return;
            }
            if (now - _lootListedAt >= LootRescanSeconds) ListLoot(world, camPos, reach2, Mathf.Max(1, DynMaxSpheres - chars), now);
            if (_groupHas.Length < _lootGroups) { _groupHas = new bool[_lootGroups]; _groupBox = new Bounds[_lootGroups]; }
            Array.Clear(_groupHas, 0, _lootGroups);
            // (each character with skinned parts is an instance: room left for the loot's)
            int room = Mathf.Min(MaxLootParts, DynMaxInstances - chars - rigid);
            foreach (Loot l in _lootNear)
            {
                if (l.item == null) continue;
                if (_lootParts + l.parts.Length > room) { _lootCut = true; break; }
                bool hasBounds = false, waiting = false;
                Bounds around = default;
                int parts = 0;
                foreach (Part part in l.parts)
                {
                    Renderer r = part.r;
                    if (r == null || part.mesh == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    bool taken = _taken.TryGetValue(r.GetInstanceID(), out Taken t);
                    if (taken ? part.lod > 0 : !r.isVisible) continue;
                    if ((taken ? t.was : r.shadowCastingMode) == ShadowCastingMode.ShadowsOnly) continue;
                    if (!Registered(part.mesh, true)) { waiting |= !_meshes.ContainsKey(Key(part.mesh, true)); continue; }
                    PushRigid(part, r, false);
                    parts++;
                    if (hasBounds) around.Encapsulate(r.bounds); else { around = r.bounds; hasBounds = true; }
                }
                if (parts == 0) continue;
                rigid += parts;
                _lootParts += parts;
                _lootTraced++;
                int g = l.group;
                if (_groupHas[g]) _groupBox[g].Encapsulate(around); else { _groupBox[g] = around; _groupHas[g] = true; }
                if (take && (!waiting || l.takenFrame == frame - 1))
                {
                    foreach (Part part in l.parts) TakeOut(part, frame, false);
                    l.takenFrame = frame;
                }
            }
            for (int g = 0; g < _lootGroups; g++)
            {
                if (!_groupHas[g]) continue;
                Push(ref _ints, ref _ni, 0);   // (not your own)
                Push(ref _ints, ref _ni, 0);   // (no skinned parts: no instance, only its sphere)
                if (4 * chars + 4 > _spheres.Length) Array.Resize(ref _spheres, _spheres.Length * 2);
                Bounds b = _groupBox[g];
                _spheres[4 * chars] = b.center.x; _spheres[4 * chars + 1] = b.center.y; _spheres[4 * chars + 2] = b.center.z;
                _spheres[4 * chars + 3] = b.extents.magnitude + SphereMargin;
                chars++;
                _lootSpheres++;
            }
        }

        private static void ListLoot(EFT.GameWorld world, Vector3 camPos, float reach2, int slots, float now)
        {
            _lootListedAt = now;
            int stamp = ++_lootListed;
            _lootSort.Clear();
            _lootSkinned = 0;
            var items = world.LootItems;
            for (int i = 0; i < items.Count; i++)
            {
                EFT.Interactive.LootItem li = items.GetByIndex(i);
                if (li == null || li is EFT.Interactive.Corpse) continue;
                float d2 = (((Component)li).transform.position - camPos).sqrMagnitude;
                if (d2 > reach2) continue;
                Loot l = LootEntry(li);
                l.listed = stamp;
                _lootSkinned += l.skinned;
                _lootSort.Add(new KeyValuePair<float, Loot>(d2, l));
            }
            _lootDrop.Clear();
            foreach (KeyValuePair<int, Loot> kv in _loot) if (kv.Value.listed != stamp) _lootDrop.Add(kv.Key);
            foreach (int id in _lootDrop) _loot.Remove(id);
            _lootDrop.Clear();
            _lootSort.Sort(NearerLoot);
            _lootNear.Clear();
            foreach (KeyValuePair<float, Loot> kv in _lootSort) _lootNear.Add(kv.Value);
            _lootSort.Clear();
            GroupLoot(slots);
        }

        // An item's renderers (its levels of detail read as a character's), kept while the object holds the same Item.
        private static Loot LootEntry(EFT.Interactive.LootItem li)
        {
            int id = li.GetInstanceID();
            object item = null;
            try { item = li.Item; } catch (Exception) { }
            if (_loot.TryGetValue(id, out Loot l) && l.item == li && l.itemRef == item) return l;
            l = new Loot { item = li, itemRef = item };
            Transform root = ((Component)li).transform;
            var parts = new List<Part>();
            _lodOf.Clear();
            ReadLods(root);
            _scratch.Clear();
            root.Under(true, _scratch);
            foreach (Renderer r in _scratch)
            {
                if (r is SkinnedMeshRenderer) l.skinned++;
                else AddPart(parts, r);
            }
            _scratch.Clear();
            _lodOf.Clear();
            l.parts = parts.ToArray();
            _loot[id] = l;
            return l;
        }

        // The near items into at most `slots` groups for their spheres: by cells of LootCell m, then the two groups whose joined
        // box has the shortest diagonal joined until they fit. Positions as listed; the spheres themselves come from the parts'
        // bounds every frame.
        private static void GroupLoot(int slots)
        {
            _cellGroup.Clear();
            int k = 0;
            foreach (Loot l in _lootNear)
            {
                Vector3 p = ((Component)l.item).transform.position;
                long key = ((long)Mathf.FloorToInt(p.x / LootCell) & 0x1fffffL) | (((long)Mathf.FloorToInt(p.y / LootCell) & 0x1fffffL) << 21)
                    | (((long)Mathf.FloorToInt(p.z / LootCell) & 0x1fffffL) << 42);
                if (!_cellGroup.TryGetValue(key, out int g))
                {
                    g = k++;
                    _cellGroup[key] = g;
                    if (_gMap.Length < k)
                    {
                        Array.Resize(ref _gMap, k * 2); Array.Resize(ref _gCompact, k * 2);
                        Array.Resize(ref _gMin, k * 6); Array.Resize(ref _gMax, k * 6);
                    }
                    for (int c = 0; c < 3; c++) _gMin[3 * g + c] = _gMax[3 * g + c] = p[c];
                }
                else
                    for (int c = 0; c < 3; c++) { _gMin[3 * g + c] = Mathf.Min(_gMin[3 * g + c], p[c]); _gMax[3 * g + c] = Mathf.Max(_gMax[3 * g + c], p[c]); }
                l.group = g;
            }
            _alive.Clear();
            for (int g = 0; g < k; g++) { _gMap[g] = g; _alive.Add(g); }
            while (_alive.Count > slots)
            {
                int bi = 0, bj = 1;
                float best = float.MaxValue;
                for (int i = 0; i < _alive.Count; i++)
                {
                    int a = 3 * _alive[i];
                    for (int j = i + 1; j < _alive.Count; j++)
                    {
                        int b = 3 * _alive[j];
                        float dx = Mathf.Max(_gMax[a], _gMax[b]) - Mathf.Min(_gMin[a], _gMin[b]);
                        float dy = Mathf.Max(_gMax[a + 1], _gMax[b + 1]) - Mathf.Min(_gMin[a + 1], _gMin[b + 1]);
                        float dz = Mathf.Max(_gMax[a + 2], _gMax[b + 2]) - Mathf.Min(_gMin[a + 2], _gMin[b + 2]);
                        float d = dx * dx + dy * dy + dz * dz;
                        if (d < best) { best = d; bi = i; bj = j; }
                    }
                }
                int ga = _alive[bi], gb = _alive[bj];
                for (int c = 0; c < 3; c++)
                {
                    _gMin[3 * ga + c] = Mathf.Min(_gMin[3 * ga + c], _gMin[3 * gb + c]);
                    _gMax[3 * ga + c] = Mathf.Max(_gMax[3 * ga + c], _gMax[3 * gb + c]);
                }
                for (int g = 0; g < k; g++) if (_gMap[g] == gb) _gMap[g] = ga;
                _alive.RemoveAt(bj);
            }
            for (int i = 0; i < _alive.Count; i++) _gCompact[_alive[i]] = i;
            foreach (Loot l in _lootNear) l.group = _gCompact[_gMap[l.group]];
            _lootGroups = _alive.Count;
        }

        // --- the traced characters out of the game's sun shadow -------------------------------------------------------
        // While the map's sun shadow is the rays' (GiSunWorld.RaysOwnSun), each traced character's parts stop drawing into the
        // game's shadow: a shadow-only part (your first-person body is all of those) is not drawn at all (forceRenderingOff - Off
        // would draw it), any other draws without one. Its skinned parts are skinned off-screen too (updateWhenOffscreen): Unity
        // skins what it draws, and a part no longer drawn for the shadow is not drawn off-screen. Taken once the character's parts
        // are handed over (else no shadow for a few frames); each put back as it was when the character leaves the traced ones,
        // the rays stop owning the sun, or the raid ends. A part the game gives another shadow mode meanwhile is taken from that.
        public static bool TakeCharacters = true;
        // false = your own body's shadow-only parts stay in the game's shadow (if Unity stops skinning a part it does not draw, its
        // traced shadow would stand still)
        public static bool TakeOwnShadowParts = true;
        private sealed class Taken
        {
            public Renderer r;
            public SkinnedMeshRenderer skin;
            public ShadowCastingMode was;      // its mode as the game set it
            public byte how;                   // 1 mode Off, 2 not drawn (forceRenderingOff)
            public bool wasOffscreen;
            public int frame;                  // the last frame it was wanted out
        }
        private static readonly Dictionary<int, Taken> _taken = new Dictionary<int, Taken>();
        private static readonly List<int> _drop = new List<int>();
        private static bool _saidTaken;

        private static void TakeOut(Part part, int frame, bool own)
        {
            Renderer r = part.r;
            if (r == null) return;
            int id = r.GetInstanceID();
            ShadowCastingMode m = r.shadowCastingMode;
            if (!_taken.TryGetValue(id, out Taken t))
            {
                // (a shadow-only part the game already keeps from drawing: left alone)
                if (m == ShadowCastingMode.Off || m == ShadowCastingMode.ShadowsOnly && (r.forceRenderingOff || own && !TakeOwnShadowParts)) return;
                t = new Taken { r = r, skin = part.skin, was = m, wasOffscreen = part.skin != null && part.skin.updateWhenOffscreen && !_kept.Remove(id) };
                _taken[id] = t;
                Apply(t);
            }
            else if (t.how == 1 ? m != ShadowCastingMode.Off : m != ShadowCastingMode.ShadowsOnly || !r.forceRenderingOff)
            {
                // the game changed it meanwhile
                if (t.how == 2 && r.forceRenderingOff) r.forceRenderingOff = false;
                if (m == ShadowCastingMode.Off)
                {
                    if (t.skin != null) t.skin.updateWhenOffscreen = t.wasOffscreen;
                    _taken.Remove(id);
                    return;
                }
                t.was = m;
                Apply(t);
            }
            t.frame = frame;
        }

        private static void Apply(Taken t)
        {
            if (t.was == ShadowCastingMode.ShadowsOnly) { t.r.forceRenderingOff = true; t.how = 2; }
            else { t.r.shadowCastingMode = ShadowCastingMode.Off; t.how = 1; }
            if (t.skin != null) t.skin.updateWhenOffscreen = true;
        }

        // Puts a part back the way it was - if nothing else has changed it since.
        private static void Undo(Taken t)
        {
            Renderer r = t.r;
            if (r == null) return;
            if (t.how == 2) { if (r.forceRenderingOff) r.forceRenderingOff = false; }
            else if (r.shadowCastingMode == ShadowCastingMode.Off) r.shadowCastingMode = t.was;
            if (t.skin != null) t.skin.updateWhenOffscreen = t.wasOffscreen;
        }

        // Every part not wanted out in keepFrame back (-1: all).
        private static void GiveBack(int keepFrame)
        {
            if (_taken.Count == 0) return;
            _drop.Clear();
            foreach (var kv in _taken) if (kv.Value.frame != keepFrame) { Undo(kv.Value); _drop.Add(kv.Key); }
            foreach (int id in _drop) _taken.Remove(id);
            _drop.Clear();
        }

        // --- the traced parts nothing draws ---------------------------------------------------------------------------
        // Unity skins what is drawn. Your own head, chest and gear are shadow-only, and with the lamps' shadow maps off
        // (GiLightPass) and no sun of the rays' (the Lab, the Labyrinth, "Ray-Traced Sun Shadows" off) no shadow map draws them; nor
        // anyone outside the view. The lamps' rays need them all the same: skinned off-screen while they are traced.
        private sealed class Kept { public SkinnedMeshRenderer skin; public int since, frame; }
        private static readonly Dictionary<int, Kept> _kept = new Dictionary<int, Kept>();   // (only those the game doesn't skin off-screen itself)
        private static bool _saidKept;

        // True once it is skinned whether drawn or not (from the frame after the first call).
        private static bool KeepSkinned(SkinnedMeshRenderer s, int frame)
        {
            int id = s.GetInstanceID();
            if (!_kept.TryGetValue(id, out Kept k))
            {
                if (s.updateWhenOffscreen) return true;
                s.updateWhenOffscreen = true;
                _kept[id] = k = new Kept { skin = s, since = frame };
            }
            k.frame = frame;
            return frame > k.since;
        }

        // Every part not kept in keepFrame back as it was (-1: all).
        private static void LetRest(int keepFrame)
        {
            if (_kept.Count == 0) return;
            _drop.Clear();
            foreach (var kv in _kept) if (kv.Value.frame != keepFrame) { if (kv.Value.skin != null) kv.Value.skin.updateWhenOffscreen = false; _drop.Add(kv.Key); }
            foreach (int id in _drop) _kept.Remove(id);
            _drop.Clear();
        }

        // GiRaid, every frame: all back once Record stops running (the ray tracing off, no main camera) or the rays give the
        // game its sun shadow back.
        internal static void Tick()
        {
            if (_taken.Count > 0 && (Time.frameCount - _frame > 2 || !GiSunWorld.RaysOwnSun || !TakeCharacters || !CharactersOn && !LootOn)) GiveBack(-1);
            if (_kept.Count > 0 && (Time.frameCount - _frame > 2 || !CharactersOn)) LetRest(-1);
        }

        // A rigid part into this frame's lists: its mesh, whether it is your own, whether its transform mirrors, its materials,
        // its transform (3 rows).
        private static void PushRigid(Part part, Renderer r, bool own)
        {
            Matrix4x4 m = r.localToWorldMatrix;
            float det = m.m00 * (m.m11 * m.m22 - m.m12 * m.m21) - m.m01 * (m.m10 * m.m22 - m.m12 * m.m20) + m.m02 * (m.m10 * m.m21 - m.m11 * m.m20);
            Push(ref _rigidInts, ref _nr, Key(part.mesh, true));
            Push(ref _rigidInts, ref _nr, own ? 1 : 0);
            Push(ref _rigidInts, ref _nr, det < 0f ? 1 : 0);
            PushColours(ref _rigidInts, ref _nr, part);
            if (_nf + 12 > _floats.Length) Array.Resize(ref _floats, _floats.Length * 2);
            for (int row = 0; row < 3; row++)
                for (int col = 0; col < 4; col++) _floats[_nf++] = m[row, col];
        }

        private static void Send(CommandBuffer rc, int slot, int verts, int nInts, int nFloats)
        {
            if (nInts == 0) { _ints[0] = 0; _ints[1] = 0; nInts = 2; }
            RtSetDynamic(slot, verts > 0 ? _texPtr : IntPtr.Zero, verts, _ints, nInts, _floats, nFloats, _atlasPtr, _atlasGen, TileSize);
            rc.IssuePluginEvent(GiRt.Func, 68 + slot);
        }

        private static void Push(ref int[] a, ref int n, int v)
        {
            if (n == a.Length) Array.Resize(ref a, a.Length * 2);
            a[n++] = v;
        }

        // a part's materials, one per submesh: its average colour, its tile (-1 none yet), its texture's tiling and offset (two
        // halves each)
        private static void PushColours(ref int[] a, ref int n, Part part)
        {
            int subs = part.mesh.subMeshCount;
            Push(ref a, ref n, subs);
            for (int i = 0; i < subs; i++)
            {
                Material mat = part.mats.Length > 0 ? part.mats[Mathf.Min(i, part.mats.Length - 1)] : null;
                Push(ref a, ref n, (int)Colour(mat));
                int tile = TileOf(mat);
                Push(ref a, ref n, tile);
                Vector2 sc = Vector2.one, of = Vector2.zero;
                if (tile >= 0) { sc = mat.GetTextureScale("_MainTex"); of = mat.GetTextureOffset("_MainTex"); }
                Push(ref a, ref n, Halves(sc.x, sc.y));
                Push(ref a, ref n, Halves(of.x, of.y));
            }
        }

        private static int Halves(float x, float y) => (int)((uint)Mathf.FloatToHalf(x) | ((uint)Mathf.FloatToHalf(y) << 16));

        private static int Key(Mesh mesh, bool rigid) => (mesh.GetInstanceID() << 1) | (rigid ? 1 : 0);

        // The mesh handed to the native side (once an epoch, a few a frame); false while it waits its turn or cannot be used.
        private static bool Registered(Mesh mesh, bool rigid)
        {
            int key = Key(mesh, rigid);
            if (_meshes.TryGetValue(key, out bool ok)) return ok;
            if (_registeredThisFrame >= NewMeshesPerFrame) return false;
            _registeredThisFrame++;
            ok = false;
            try
            {
                int subCount = mesh.subMeshCount;
                if (_subs.Length < subCount * 3) _subs = new int[subCount * 3];
                for (int i = 0; i < subCount; i++)
                {
                    SubMeshDescriptor sd = mesh.GetSubMesh(i);
                    bool tris = sd.topology == MeshTopology.Triangles;
                    _subs[3 * i] = sd.indexStart;
                    _subs[3 * i + 1] = tris ? sd.indexCount : 0;
                    _subs[3 * i + 2] = sd.baseVertex;
                }
                IntPtr ib = mesh.IndexPointer();
                int index32 = mesh.indexFormat == IndexFormat.UInt32 ? 1 : 0;
                // its first texture coordinates, where they are in a format the native side reads (as GiRt hands the map's over)
                int ust = mesh.HasVertexAttribute(VertexAttribute.TexCoord0) && mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0) >= 2
                    ? mesh.GetVertexAttributeStream(VertexAttribute.TexCoord0) : -1;
                int uvFormat = 0, uvStride = 0, uvOffset = 0;
                if (ust >= 0)
                {
                    VertexAttributeFormat uf = mesh.GetVertexAttributeFormat(VertexAttribute.TexCoord0);
                    uvFormat = uf == VertexAttributeFormat.Float32 ? 1 : uf == VertexAttributeFormat.Float16 ? 2 : uf == VertexAttributeFormat.UNorm16 ? 3 : 0;
                    uvStride = mesh.GetVertexBufferStride(ust);
                    uvOffset = mesh.GetVertexAttributeOffset(VertexAttribute.TexCoord0);
                }
                if (ib != IntPtr.Zero && subCount > 0)
                {
                    if (!rigid)
                    {
                        IntPtr uvVb = uvFormat > 0 ? mesh.VertexPointer(ust) : IntPtr.Zero;
                        RtDynMesh(key, IntPtr.Zero, 0, 0, 0, ib, index32, mesh.vertexCount, _subs, subCount, uvVb, uvStride, uvOffset, uvVb != IntPtr.Zero ? uvFormat : 0);
                        ok = true;
                    }
                    else if (mesh.HasVertexAttribute(VertexAttribute.Position))
                    {
                        VertexAttributeFormat f = mesh.GetVertexAttributeFormat(VertexAttribute.Position);
                        int stream = mesh.GetVertexAttributeStream(VertexAttribute.Position);
                        IntPtr vb = mesh.VertexPointer(stream);
                        if (vb != IntPtr.Zero && (f == VertexAttributeFormat.Float32 || f == VertexAttributeFormat.Float16))
                        {
                            IntPtr uvVb = uvFormat <= 0 ? IntPtr.Zero : ust == stream ? vb : mesh.VertexPointer(ust);
                            RtDynMesh(key, vb, mesh.GetVertexBufferStride(stream), mesh.GetVertexAttributeOffset(VertexAttribute.Position),
                                f == VertexAttributeFormat.Float32 ? 0 : 1, ib, index32, mesh.vertexCount, _subs, subCount,
                                uvVb, uvStride, uvOffset, uvVb != IntPtr.Zero ? uvFormat : 0);
                            ok = true;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.MyLog.LogWarning("[TraceSix] Trace Non-Static Objects: mesh '" + mesh.name + "' could not be handed over (" + e.GetType().Name + ": " + e.Message + ").");
            }
            _meshes[key] = ok;
            return ok;
        }

        // A character's renderers: its own (under the player) and its held item's, listed again every RescanSeconds or when
        // the held item changes.
        private static Char Entry(EFT.Player p, float now)
        {
            int id = p.GetInstanceID();
            if (!_chars.TryGetValue(id, out Char c)) { c = new Char { player = p }; _chars[id] = c; }
            GameObject hands = null;
            try { hands = p.HandsController != null ? p.HandsController.ControllerGameObject : null; } catch (Exception) { }
            if (now - c.scannedAt < RescanSeconds && hands == c.handsObject) return c;
            c.scannedAt = now;
            c.handsObject = hands;
            var parts = new List<Part>();
            Transform root = ((Component)p).transform;   // (Player hides transform behind its BifacialTransform)
            bool apart = hands != null && !hands.transform.IsChildOf(root);
            _lodOf.Clear();
            ReadLods(root);
            if (apart) ReadLods(hands.transform);
            _scratch.Clear();
            root.Under(true, _scratch);
            foreach (Renderer r in _scratch) AddPart(parts, r);
            if (apart)
            {
                _scratch.Clear();
                hands.Under(true, _scratch);
                foreach (Renderer r in _scratch) AddPart(parts, r);
            }
            _scratch.Clear();
            _lodOf.Clear();
            c.parts = parts.ToArray();
            return c;
        }

        // each renderer's level of detail in the character's LODGroups (the finest it is in)
        private static readonly Dictionary<int, int> _lodOf = new Dictionary<int, int>();
        private static readonly List<LODGroup> _groups = new List<LODGroup>();
        private static void ReadLods(Transform under)
        {
            _groups.Clear();
            under.Under(true, _groups);
            foreach (LODGroup g in _groups)
            {
                LOD[] lods = g.GetLODs();
                for (int l = 0; l < lods.Length; l++)
                {
                    if (lods[l].renderers == null) continue;
                    foreach (Renderer r in lods[l].renderers)
                    {
                        if (r == null) continue;
                        int id = r.GetInstanceID();
                        if (!_lodOf.TryGetValue(id, out int was) || l < was) _lodOf[id] = l;
                    }
                }
            }
            _groups.Clear();
        }

        private static void AddPart(List<Part> parts, Renderer r)
        {
            int lod = _lodOf.TryGetValue(r.GetInstanceID(), out int l) ? l : -1;
            if (r is SkinnedMeshRenderer s)
            {
                if (s.sharedMesh != null) parts.Add(new Part { r = r, skin = s, mesh = s.sharedMesh, mats = r.sharedMaterials, lod = lod });
            }
            else if (r is MeshRenderer)
            {
                MeshFilter mf = r.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null) parts.Add(new Part { r = r, mesh = mf.sharedMesh, mats = r.sharedMaterials, lod = lod });
            }
        }

        private static bool EnsureTex(int rows)
        {
            if (_tex != null && _tex.IsCreated() && _tex.height >= rows) return true;
            int cap = 64;
            while (cap < rows) cap *= 2;
            FreeTex();
            _tex = new RenderTexture(TexCols, cap, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
                { name = "TraceSixRT Character Positions", enableRandomWrite = true, useMipMap = false, autoGenerateMips = false,
                  filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            if (!_tex.Create()) { FreeTex(); return false; }
            _texPtr = _tex.GetNativeTexturePtr();
            return _texPtr != IntPtr.Zero;
        }

        private static void FreeTex()
        {
            if (_tex != null) { _tex.Release(); UnityEngine.Object.Destroy(_tex); }
            _tex = null;
            _texPtr = IntPtr.Zero;
        }

        // Unity's skinned buffers are let go of a few frames on: the render thread may still run the frame that packs them.
        private static void FreeOld(int frame, bool all)
        {
            int keep = 0;
            for (int i = 0; i < _toFree.Count; i++)
            {
                if (all || frame - _toFree[i].Key >= 3) { try { _toFree[i].Value.Dispose(); } catch (Exception) { } }
                else _toFree[keep++] = _toFree[i];
            }
            _toFree.RemoveRange(keep, _toFree.Count - keep);
        }

        //--- colours: each material's texture x tint averaged (RTTILE at 8 x 8, read back), grey until it is in -----------------
        private const int ColourTile = 8;
        private static readonly Dictionary<int, uint> _colours = new Dictionary<int, uint>();
        private static readonly HashSet<int> _colourWanted = new HashSet<int>();
        private static readonly List<Material> _colourQueue = new List<Material>();
        private struct ColourBatch { public AsyncGPUReadbackRequest req; public int[] ids; public RenderTexture rt; }
        private static readonly List<ColourBatch> _colourBatches = new List<ColourBatch>();
        private static Material _tileMat;
        private static int _tilePass = -2;
        private static RenderTexture _tileOne;
        private static MaterialPropertyBlock _mpb;

        private static uint Colour(Material mat)
        {
            if (mat == null) return Grey;
            int id = mat.GetInstanceID();
            if (_colours.TryGetValue(id, out uint c)) return c;
            if (_colourWanted.Add(id)) _colourQueue.Add(mat);
            return Grey;
        }

        private static void PollColours()
        {
            for (int b = _colourBatches.Count - 1; b >= 0; b--)
            {
                ColourBatch cb = _colourBatches[b];
                if (!cb.req.done) continue;
                if (!cb.req.hasError)
                {
                    var data = cb.req.GetData<Color32>();
                    for (int k = 0; k < cb.ids.Length; k++)
                    {
                        float r = 0f, g = 0f, bl = 0f;
                        int n = ColourTile * ColourTile;
                        for (int y = 0; y < ColourTile; y++)
                            for (int x = 0; x < ColourTile; x++)
                            {
                                Color32 t = data[(k * ColourTile + y) * ColourTile + x];
                                r += t.r; g += t.g; bl += t.b;
                            }
                        _colours[cb.ids[k]] = (uint)Mathf.RoundToInt(r / n) | ((uint)Mathf.RoundToInt(g / n) << 8) | ((uint)Mathf.RoundToInt(bl / n) << 16) | 0xff000000u;
                    }
                }
                else foreach (int id in cb.ids) _colours[id] = Grey;
                if (cb.rt != null) { cb.rt.Release(); UnityEngine.Object.Destroy(cb.rt); }
                _colourBatches.RemoveAt(b);
            }
            if (_colourQueue.Count == 0 || _colourBatches.Count > 2) return;
            EnsureTileMat();
            int count = Mathf.Min(_colourQueue.Count, NewColoursPerFrame);
            var ids = new int[count];
            if (_tilePass < 0)
            {
                for (int k = 0; k < count; k++) { Material m = _colourQueue[k]; if (m != null) _colours[m.GetInstanceID()] = Grey; }
                _colourQueue.RemoveRange(0, count);
                return;
            }
            if (_tileOne == null)
            {
                _tileOne = new RenderTexture(ColourTile, ColourTile, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "TraceSixRT Character Colour Tile", hideFlags = HideFlags.DontSave };
                _tileOne.Create();
            }
            var rt = new RenderTexture(ColourTile, ColourTile * count, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear) { name = "TraceSixRT Character Colours", hideFlags = HideFlags.DontSave };
            rt.Create();
            var cmd = new CommandBuffer { name = "TraceSix RT Character Colours" };
            for (int k = 0; k < count; k++)
            {
                Material src = _colourQueue[k];
                ids[k] = src != null ? src.GetInstanceID() : 0;
                SetTileProps(src, ColourTile);
                cmd.SetRenderTarget(_tileOne);
                cmd.DrawProcedural(Matrix4x4.identity, _tileMat, _tilePass, MeshTopology.Triangles, 3, 1, _mpb);
                cmd.CopyTexture(_tileOne, 0, 0, 0, 0, ColourTile, ColourTile, rt, 0, 0, 0, k * ColourTile);
            }
            GiGpuTimer.Run(cmd);
            cmd.Release();
            _colourQueue.RemoveRange(0, count);
            _colourBatches.Add(new ColourBatch { req = AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32), ids = ids, rt = rt });
        }

        private static void EnsureTileMat()
        {
            if (_tilePass != -2) return;
            _tileMat = GiSkyAmbient.NewProbesMaterial();
            _tilePass = _tileMat != null ? _tileMat.FindPass("RTTILE") : -1;
            _mpb = new MaterialPropertyBlock();
        }

        // RTTILE's inputs for a material, as GiRt's atlas draws a plain (unpainted) one: texture x tint, the paint through its mask.
        private static void SetTileProps(Material src, int size)
        {
            Texture tex = MainTex(src);
            Color tint = src != null && src.HasProperty("_Color") ? src.GetColor("_Color") : Color.white;
            if (tint.r + tint.g + tint.b < 0.003f && tex != null) tint = Color.white;   // (a black tint on a textured surface: the game ignores it)
            _mpb.Clear();
            _mpb.SetTexture("_GiTileTex", tex != null ? tex : Texture2D.whiteTexture);
            _mpb.SetColor("_GiTileColor", tint);
            _mpb.SetFloat("_GiTileSize", size);
            Texture mask = VoxelScene.TintMasked(src) ? src.GetTexture("_TintMask") : null;
            _mpb.SetTexture("_GiTileMask", mask != null ? mask : Texture2D.whiteTexture);
            Color paint = mask != null ? src.GetColor("_BaseTintColor") : Color.clear;
            _mpb.SetVector("_GiTileTint", new Vector4(paint.r, paint.g, paint.b, mask != null ? 1f : 0f));
        }

        private static Texture MainTex(Material m) => m != null && m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") as Texture2D : null;

        //--- textures: a tile per textured material in an atlas of their own, drawn a few a frame as they show up ---------------
        // Tiles are TileSize px a side (a character's whole texture in one: about a centimetre a texel on a body); when the
        // atlas is full, a tile no material has used for TileKeepFrames goes to the new one.
        public static int TilesPerFrame = 16;
        public static int TileKeepFrames = 120;
        private const int AtlasSize = 2048, TileSize = 128, AtlasCols = AtlasSize / TileSize, AtlasTiles = AtlasCols * AtlasCols;
        private static RenderTexture _atlas, _atlasOne;
        private static IntPtr _atlasPtr;
        private static int _atlasGen;
        private static bool _atlasFailed;
        private static readonly Dictionary<int, int> _tileOf = new Dictionary<int, int>();   // material id -> tile
        private static readonly int[] _tileOwner = new int[AtlasTiles];                       // tile -> material id (0: free)
        private static readonly int[] _tileUsed = new int[AtlasTiles];                        // the frame a part last used it
        private static readonly List<Material> _tileQueue = new List<Material>();
        private static readonly HashSet<int> _tileWanted = new HashSet<int>();

        // The material's tile, or -1 (no texture, the atlas failed, or not drawn yet - queued).
        private static int TileOf(Material mat)
        {
            if (_atlasFailed || mat == null || MainTex(mat) == null) return -1;
            int id = mat.GetInstanceID();
            if (_tileOf.TryGetValue(id, out int t)) { _tileUsed[t] = _frame; return t; }
            if (_tileWanted.Add(id)) _tileQueue.Add(mat);
            return -1;
        }

        private static void DrawTiles(int frame)
        {
            if (_tileQueue.Count == 0 || _atlasFailed) return;
            EnsureTileMat();
            if (_tilePass < 0) { _atlasFailed = true; return; }
            if (_atlas == null)
            {
                _atlas = new RenderTexture(AtlasSize, AtlasSize, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                    { name = "TraceSixRT Character Textures", useMipMap = false, autoGenerateMips = false, filterMode = FilterMode.Point, hideFlags = HideFlags.DontSave };
                _atlasOne = new RenderTexture(TileSize, TileSize, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                    { name = "TraceSixRT Character Texture Tile", hideFlags = HideFlags.DontSave };
                if (!_atlas.Create() || !_atlasOne.Create() || (_atlasPtr = _atlas.GetNativeTexturePtr()) == IntPtr.Zero)
                {
                    Plugin.MyLog.LogWarning("[TraceSix] Trace Non-Static Objects: the characters' texture atlas could not be made - they keep their average colours.");
                    FreeAtlas();
                    _atlasFailed = true;
                    return;
                }
            }
            var cmd = new CommandBuffer { name = "TraceSix RT Character Textures" };
            int drawn = 0, taken = 0;
            for (; taken < _tileQueue.Count && drawn < TilesPerFrame; taken++)
            {
                Material src = _tileQueue[taken];
                if (src == null) continue;
                int tile = FreeTile(frame);
                if (tile < 0) break;   // (full of tiles still in use: asked again when one frees)
                int id = src.GetInstanceID();
                _tileWanted.Remove(id);
                if (_tileOwner[tile] != 0) _tileOf.Remove(_tileOwner[tile]);
                _tileOwner[tile] = id;
                _tileUsed[tile] = frame;
                _tileOf[id] = tile;
                SetTileProps(src, TileSize);
                cmd.SetRenderTarget(_atlasOne);
                cmd.DrawProcedural(Matrix4x4.identity, _tileMat, _tilePass, MeshTopology.Triangles, 3, 1, _mpb);
                cmd.CopyTexture(_atlasOne, 0, 0, 0, 0, TileSize, TileSize, _atlas, 0, 0, (tile % AtlasCols) * TileSize, (tile / AtlasCols) * TileSize);
                drawn++;
            }
            // (left in the queue when the atlas is full: their wanted marks stay, so they are not queued twice)
            for (int k = 0; k < taken; k++) if (_tileQueue[k] == null || _tileOf.ContainsKey(_tileQueue[k].GetInstanceID())) { _tileQueue.RemoveAt(k); k--; taken--; }
            if (drawn > 0)
            {
                GiGpuTimer.Run(cmd);
                _atlasGen++;
            }
            cmd.Release();
        }

        private static int FreeTile(int frame)
        {
            int oldest = -1;
            for (int t = 0; t < AtlasTiles; t++)
            {
                if (_tileOwner[t] == 0) return t;
                if (frame - _tileUsed[t] > TileKeepFrames && (oldest < 0 || _tileUsed[t] < _tileUsed[oldest])) oldest = t;
            }
            return oldest;
        }

        private static void FreeAtlas()
        {
            if (_atlas != null) { _atlas.Release(); UnityEngine.Object.Destroy(_atlas); }
            if (_atlasOne != null) { _atlasOne.Release(); UnityEngine.Object.Destroy(_atlasOne); }
            _atlas = _atlasOne = null;
            _atlasPtr = IntPtr.Zero;
            _tileOf.Clear();
            _tileQueue.Clear();
            _tileWanted.Clear();
            Array.Clear(_tileOwner, 0, AtlasTiles);
            Array.Clear(_tileUsed, 0, AtlasTiles);
        }

        // The raid is over (the native side drops its meshes with the scene: event 3).
        // For the sun shadow's history (RTSUNTEMPORAL), as the sun's shadow is set up: each character the last Record
        // traced, its sphere where its body is now and the matrix taking a point that moves with the body back to where it was
        // at the last call, so the history of the shadow it casts is read where that shadow fell.
        internal static void SetShadowMotion(CommandBuffer cb)
        {
            int count = 0;
            _rootsNow.Clear();
            for (int i = 0; ShadowMotion && i < _moverCount; i++)
            {
                EFT.Player p = _movers[i];
                if (p == null) continue;
                Matrix4x4 now = ((Component)p).transform.localToWorldMatrix;
                int id = p.GetInstanceID();
                _rootsNow[id] = now;
                Matrix4x4 back = _rootsBefore.TryGetValue(id, out Matrix4x4 was) ? was * now.inverse : Matrix4x4.identity;
                Vector4 l = _moverLocal[i];
                Vector3 c = now.MultiplyPoint3x4(l);
                _sph[count] = new Vector4(c.x, c.y, c.z, l.w);
                for (int row = 0; row < 3; row++) _move[3 * count + row] = back.GetRow(row);
                count++;
            }
            Dictionary<int, Matrix4x4> swap = _rootsBefore;
            _rootsBefore = _rootsNow;
            _rootsNow = swap;
            cb.SetGlobals(IdCharSph, _sph);
            cb.SetGlobals(IdCharMove, _move);
            cb.SetGlobalFloat(IdCharCount, count);
        }

        internal static void NoShadowMotion(CommandBuffer cb) => cb.SetGlobalFloat(IdCharCount, 0f);

        // --- the held item's own motion, for the ray-traced histories -----------------------------------------------------
        // Your hands and gun bob with the walk and sway and tilt with the view - not as the camera or your body's root moves,
        // which is all the histories went by: a smear, or fresh grain, on them while moving. RTTEMPORAL, RTFULLHIST, RTAOTEMPORAL,
        // RTSUNTEMPORAL and RTLAMPTEMPORAL take a point within the held item's box (+ HandsMargin: the hands round it) back by
        // its motion since the last frame (GiHeld), before the camera's. Set once a frame before all of them (GiRt).
        public static bool HandsMotion = true;
        public static float HandsMargin = 0.12f;   // m round the held item's bounds: the hands, the fingers round the grip

        // What your own character holds, or null: a light under it is your weapon light (GiLamps.CopyLamps), its shadows
        // carried by the same motion (TraceSixProbes RTLAMPTEMPORAL, OwnLightWas).
        internal static Transform OwnHeld() => HandsMotion ? GiHeld.Item : null;

        private static int _handsFrame = -10, _handsAnchor;
        private static Matrix4x4 _handsBefore;
        private static readonly Vector4[] _handsMove = new Vector4[3];
        private static readonly int IdHandsC = Shader.PropertyToID("_GiRtHandsC"), IdHandsE = Shader.PropertyToID("_GiRtHandsE"),
            IdHandsMove = Shader.PropertyToID("_GiRtHandsMove");

        internal static void SetHandsMotion()
        {
            int frame = Time.frameCount;
            if (frame == _handsFrame) return;
            bool nextFrame = frame == _handsFrame + 1;
            _handsFrame = frame;
            bool there = HandsMotion && GiHeld.Look() && GiHeld.Has[0];
            int id = there ? GiHeld.Id[0] : 0;
            Matrix4x4 now = there ? GiHeld.Now[0] : Matrix4x4.identity;
            if (there && nextFrame && id == _handsAnchor)
            {
                Matrix4x4 back = _handsBefore * now.inverse;
                for (int row = 0; row < 3; row++) _handsMove[row] = back.GetRow(row);
                Vector3 c = now.MultiplyPoint3x4(GiHeld.BoxCentre), h = GiHeld.BoxHalf, e = Vector3.one * Mathf.Max(HandsMargin - GiHeld.ItemMargin, 0f);
                for (int axis = 0; axis < 3; axis++)
                    e[axis] += Mathf.Abs(now[axis, 0]) * h.x + Mathf.Abs(now[axis, 1]) * h.y + Mathf.Abs(now[axis, 2]) * h.z;
                Shader.SetGlobalVector(IdHandsC, c);
                Shader.SetGlobalVector(IdHandsE, new Vector4(e.x, e.y, e.z, 1f));
                GiUnity.SetGlobals(IdHandsMove, _handsMove);
            }
            else Shader.SetGlobalVector(IdHandsE, Vector4.zero);
            _handsAnchor = id;
            _handsBefore = now;
        }

        internal static void EndRaid()
        {
            GiveBack(-1);
            LetRest(-1);
            Array.Clear(_movers, 0, MaxMovers);
            _moverCount = 0;
            _rootsBefore.Clear();
            _handsAnchor = 0;
            _saidTaken = _saidKept = false;
            FreeOld(0, true);
            _chars.Clear();
            _meshes.Clear();
            _near.Clear();
            _packs.Clear();
            _colours.Clear();
            _colourWanted.Clear();
            _colourQueue.Clear();
            foreach (ColourBatch cb in _colourBatches) if (cb.rt != null) { cb.req.WaitForCompletion(); cb.rt.Release(); UnityEngine.Object.Destroy(cb.rt); }
            _colourBatches.Clear();
            FreeTex();
            FreeAtlas();
            _atlasFailed = false;
            _atlasGen++;
            _epoch = -1;
            _sentEmpty = true;
            _logged = 0;
            _loot.Clear();
            _lootNear.Clear();
            _lootListedAt = -100f;
            _lootGroups = _lootListed = 0;
            _lootLogged = false;
        }
    }
}
