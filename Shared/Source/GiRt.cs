// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // Hardware ray-traced indirect light (route B; native/TraceSixRT.cpp does the D3D12 part). Phase 0
    // measured the trace; phase 1 lights the rays' ends; phase 2 denoises it. Switched on in a raid ("Ray Tracing Test",
    // "Trace Rays"): this mod's own list of full-detail meshes (the voxel world's) plus the terrain, made into
    // triangles here, is handed to the native side, which reads their triangles off the GPU and builds the ray
    // tracing structures in one go on the render thread - the game stops for that, once a raid. Then every frame
    // GiRtCamera makes rays from the picture, the native side traces them, and TraceSix's own pass lights where
    // they ended. The picture is untouched: "Show Ray Traced Light" shows it.
    internal static class GiRt
    {
        private const string Dll = "TraceSixRT";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr RtGetRenderEventFunc();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int RtStatus();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int RtApiVersion();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetVerbose(int on);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtGlassWhole(int on);
        // The native exports this DLL calls, as they are now: a TraceSixRT.dll left over from an older build would read
        // the arguments wrongly (a pointer taken for a count), so one that does not say this number is not used.
        private const int ApiVersion = GameValues.NativeApi;
        private const int TileFloats = 12;   // per atlas tile in the table: tiling / offset; cutoff, alpha-tested, painted, glass; glow tile, glow strength, 1 = a strip's (only reflections see it), 0
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int RtSceneReady();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void RtSetScene(MeshDesc[] meshes, int meshCount, int[] subs, int subCount, int[] instMesh, float[] instMat, int[] instFlags, int instCount);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void RtSetWindMeshes(int[] desc, int descInts, int[] kinds, int kindCount);   // before RtSetScene
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void RtSetVariants(int[] varMesh, int[] varFirst, int varCount, int[] varTiles, int tileCount, int[] instVar, int instCount);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void RtSetFrame(int slot, IntPtr rayO, IntPtr rayD, IntPtr rayV, IntPtr open, IntPtr[] outs, float[] c, float[] lamps);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetAo(int slot, IntPtr aoO, IntPtr aoN, IntPtr ao);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetRefl(int slot, IntPtr reflO, IntPtr reflD, IntPtr hit, IntPtr pick, IntPtr cell, IntPtr col);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetExtra(int slot, IntPtr alb, IntPtr sunO, IntPtr sunOut, IntPtr lampO, IntPtr sunTint);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetScope(int slot, IntPtr sunO, IntPtr sunOut, IntPtr sunTint, float[] c);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetScopeLamps(int slot, IntPtr lampO, float[] lamps, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void RtSetScopeLight(int slot, IntPtr rayO, IntPtr rayD, IntPtr rayV, IntPtr open, IntPtr[] outs, float[] c, float[] lamps, int count);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetMaterials(IntPtr atlas, IntPtr atlasLow, int tileSize, int cols, float[] tiles, int tileCount);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int RtPopLog(byte[] buf, int cap);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtUpdateInstances(int count, int[] index, float[] mats);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int RtGetStats(float[] stats, int n);
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr LoadLibrary(string path);

        // As the native MeshDesc (pack 4).
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct MeshDesc
        {
            public IntPtr vb, ib;
            public int stride, posOffset, posFormat, vertexCount, index32, firstSub, subCount;
            public int uvStride, uvOffset, uvFormat;   // the texture coordinate: 0 = none, 1 float32, 2 float16, 3 unorm16
            public IntPtr uvVb;                        //   and its stream's buffer
            public int colStride, colOffset, colFormat; // the vertex colour (painted materials' layer weights): 0 = none,
            public IntPtr colVb;                        //   1 unorm8, 2 float32, 3 float16, 4 unorm16; and its stream's buffer
        }

        // One tile of the material atlas: a material and which of its colour textures - -1 = _MainTex x _Color (or
        // _Color alone), 0..2 = a painted material's layer _MainTexN x _ColorN.
        // glass: see-through, tints the sun. layer -2 = the material's GLOW tile (GiEmission; RTGLOWTILE);
        // glow1 = on a colour tile, its glow tile + 1 (0 = it does not glow)
        private struct TileSrc { public Material mat; public int layer; public bool glass, game, cloth, strip; public int glow1; }

        private static bool _tried, _loaded, _ready, _building, _saidStatus;
        private static IntPtr _func;
        private static int _raid, _builtFor;
        private static int _gen;   // raised when the scene is let go of: a build started before it stops
        private static readonly byte[] _buf = new byte[2048];
        // The terrain as triangles: meshes of this mod's own, kept until the raid is over (the build reads them on
        // the render thread).
        private static readonly List<Mesh> _terrain = new List<Mesh>();

        // "Ray-Traced Textures": the materials' atlas and its eighth-size copy, held until the native side has
        // copied them at the build (then let go); the tile size and tiles a row it was made with (0 = none this raid).
        private static RenderTexture _atlas, _atlasLow;
        internal static int AtlasTile, AtlasCols;
        // gSunP.z's light-ray part: 2 = the light rays (and the light cells') leave out objects with cutouts (SixBench's test).
        internal static float LightCutoutBits() { return GiTest.RtLightPastCutouts ? 2f : 0f; }
        // "Log Surface Ahead": the materials each mesh's first use handed the ray tracing, by mesh id (names and
        // ids only - nothing here keeps the map's assets alive past the raid)
        private static readonly Dictionary<int, string> _firstMats = new Dictionary<int, string>();
        // ... and which of its submeshes the ray-traced scene really holds (decals and non-solid ones are left out)
        private static readonly Dictionary<int, bool[]> _tracedSolid = new Dictionary<int, bool[]>();
        // The doors' parts in the scene: their instance index, their transform, the matrix last handed over.
        // Each frame those that moved go to the native side, which refreshes the top level in place before the trace:
        // a door opening lets the rays (and the sun and lamps) through its doorway as it swings.
        private struct DoorPart { public int index; public Transform t; public Matrix4x4 sent; }
        private static readonly List<DoorPart> _doors = new List<DoorPart>();
        // A mesh whose glow the game switches (GiLampGroups) is in the scene twice, with its glow and without; the copy that is not
        // so at the time is kept far below the map.
        private struct SwitchedPart { public int lit, dark, group; public bool on; public Matrix4x4 at; }
        private static readonly List<SwitchedPart> _switched = new List<SwitchedPart>();
        private static readonly Matrix4x4 FarBelow = Matrix4x4.Translate(new Vector3(0f, -1000f, 0f));
        private static int[] _doorIdx = new int[16];
        private static float[] _doorMat = new float[16 * 12];

        public static IntPtr Func => _func;
        public static bool Ready => _loaded && _ready;
        // No rays this session: the native part is missing or gave up
        internal static bool Broken => _tried && !_loaded || _saidStatus;
        // the rays may light the picture and own its shadows (GiRtScope): not in VR (GiConfig.RtVr, fixed off), where the scene
        // is read in for the light cells alone (Ray-Traced Light Cells) and every eye keeps the game's shadows
        internal static bool PictureRays
        {
            get { Camera rc = GiRaid.Cam; return rc == null || !rc.Stereo() || (GiConfig.VrSupport.Value && GiConfig.RtVr.Value); }
        }
        // The ray-traced light lights the picture this frame (GiRtCamera): GiCamera leaves its own last pass out.
        public static bool Applying;
        // The rays run on the picture's camera this frame (the sun's, the lamps', the reflections'; the light rays only while
        // Applying): GiTest's rows for them
        public static bool Tracing;
        // See-through glass parts in the ray-traced scene (this raid's build): the sun's rays can take their colour
        internal static int GlassParts;
        // the frame whose share of the lamps' light that gets through (RTLAMPTEMPORAL) was last made: GiLightPass lays it
        // into the lamps' light the frame after
        public static int LampVisFrame = -10;
        // the last frame the lamps' rays were wanted but skipped, no lit lamp reaching the view (GiLightPass keeps the lamps meanwhile)
        public static int LampIdleFrame = -10;
        // the main picture's share and the camera it was made with, as last handed to the light pass: GiRtScope puts them
        // back after its own picture's lighting
        internal static RenderTexture LampVisTex;
        internal static Matrix4x4 LampVisW2V;
        internal static Vector4 LampVisUV;

        // (GiGpuTimer: the same DLL)
        internal static bool LoadNative() => Load();

        private static bool Load()
        {
            if (_tried) return _loaded;
            _tried = true;
            try
            {
                string path = Path.Combine(Path.GetDirectoryName(typeof(GiRt).Assembly.Location), "native", Dll + ".dll");
                if (!File.Exists(path))
                {
                    Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: " + path + " is missing.");
                    return false;
                }
                if (LoadLibrary(path) == IntPtr.Zero)
                {
                    Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: " + path + " did not load (error " + Marshal.GetLastWin32Error() + ").");
                    return false;
                }
                int api = -1;
                try { api = RtApiVersion(); } catch (EntryPointNotFoundException) { }
                if (api != ApiVersion)
                {
                    Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: " + path + " is from another build (its version " + api + ", this one needs " + ApiVersion
                        + "): copy the TraceSixRT.dll that came with this TraceSix into that folder. Off until then.");
                    return false;
                }
                _func = RtGetRenderEventFunc();
                _loaded = _func != IntPtr.Zero;
            }
            catch (Exception e) { Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: the native part failed to load: " + e.GetType().Name + ": " + e.Message); }
            return _loaded;
        }

        // Every frame from GiRaid.Update. raid = the raid's id (0 = none), worldRead = its meshes have been listed.
        private static int _saidVrSkip, _verbose;   // (_verbose: what the native side was last told; it starts at 0)
        private static bool _glassWhole;   // the same, for GiTest.RtGlassWhole
        public static void Tick(GiHost host, int raid, bool worldRead)
        {
            _raid = raid;
            if (!_loaded) { if (!GiConfig.RtTest.Value || raid == 0) return; }
            else
            {
                // the native side's every-300-frames GPU time / video memory lines: only with Debug Log
                int verbose = GiConfig.DebugLog.Value ? 1 : 0;
                if (verbose != _verbose) { _verbose = verbose; RtSetVerbose(verbose); }
                if (GiTest.RtGlassWhole != _glassWhole) { _glassWhole = GiTest.RtGlassWhole; RtGlassWhole(_glassWhole ? 1 : 0); }
                Drain();
                // (_builtFor: a scene let go of mid-raid still reads ready until the render thread has dropped it)
                _ready = _builtFor != 0 && RtSceneReady() != 0;
                if (!_ready && _builtFor == raid && raid != 0) GiStartup.Note("the ray-traced scene building (render thread: the game waits)");
                int status = RtStatus();
                if (status < 0 && !_saidStatus)
                {
                    _saidStatus = true;
                    Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: off (native status " + status + ", the reason is in the line above).");
                }
                if (status < 0) return;
                // the doors and trees moved in the scene only while something traces it (it stays built with Ray Tracing or TraceSix
                // switched off mid-raid); what moved meanwhile is sent the frame they come back on, before its trace
                bool tracing = _ready && GiConfig.RtTest.Value && !GiTest.RtOff && GiConfig.On;
                if (tracing) FollowDoors();
                if (tracing) GiRtGameGlassRefl.Ready();
                if (tracing) { Camera tc = GiRaid.Cam != null ? GiRaid.Cam : Camera.main; if (tc != null) GiRtTrees.Follow(tc.transform.position); }
                if (_ready && _atlas != null) ReleaseAtlas();   // (the native side has its own copy now)
            }
            if (!GiConfig.RtTest.Value || raid == 0 || !worldRead || _building || _builtFor == raid || VoxelScene.Collecting) return;
            // in VR the rays run only for the light cells, "Ray-Traced Light Cells" (PictureRays false: the picture keeps the cells' light
            // and the game's shadows), or with GiConfig.RtVr (fixed off): without them the map is not read in (the pause and the ~1 GB).
            // Turned on mid-raid, it is read in then.
            Camera rc = GiRaid.Cam;
            if (rc != null && rc.Stereo() && !(GiConfig.VrSupport.Value && (GiConfig.RtVr.Value || GiConfig.RtCells.Value)))
            {
                if (_saidVrSkip != raid)
                {
                    _saidVrSkip = raid;
                    Plugin.MyLog.LogInfo("[TraceSix] Ray tracing: VR, and Ray-Traced Light Cells is off - the map is not read in for the rays; VR keeps the voxel light.");
                }
                return;
            }
            if (!Load()) { _builtFor = raid; return; }
            _building = true;
            host.StartCoroutine(Build(raid));
        }

        // The door parts that moved since last handed over (a few hundredths of a millimetre or a turn of that order
        // count): to the native side, for the next trace.
        // Only doors within DoorReach of the camera: on Streets the bots open doors all over the map, and each
        // moving door costs a refresh of the whole top level; a far one is caught up once the player comes near.
        // A far one goes by where it was last sent (asking the game for all of them costs far more); one in 64 a frame is
        // asked anyway, for a door on something that travels.
        public static float DoorReach = 60f;
        internal static int LastDoorsSent;
        private static int _doorTurn;
        private static void FollowDoors()
        {
            int n = 0;
            Camera cam = GiRaid.Cam != null ? GiRaid.Cam : Camera.main;   // (in VR Camera.main can be the menu's)
            Vector3 cp = cam != null ? cam.transform.position : Vector3.zero;
            float reach2 = DoorReach * DoorReach;
            bool Far(Matrix4x4 at) => cam != null && (new Vector3(at.m03, at.m13, at.m23) - cp).sqrMagnitude > reach2;
            _doorTurn = (_doorTurn + 1) & 63;
            for (int i = 0; i < _doors.Count; i++)
            {
                DoorPart d = _doors[i];
                if (((i & 63) != _doorTurn && Far(d.sent)) || d.t == null) continue;
                Matrix4x4 m = d.t.localToWorldMatrix;
                if (Far(m)) continue;
                bool moved = false;
                for (int e = 0; e < 12 && !moved; e++) moved = Mathf.Abs(m[e >> 2, e & 3] - d.sent[e >> 2, e & 3]) > 1e-4f;
                if (!moved) continue;
                d.sent = m;
                _doors[i] = d;
                Send(d.index, m);
            }
            for (int i = 0; i < _switched.Count; i++)
            {
                SwitchedPart p = _switched[i];
                bool on = GiLampGroups.On(p.group);
                if (on == p.on) continue;
                p.on = on;
                _switched[i] = p;
                Send(p.lit, on ? p.at : FarBelow * p.at);
                Send(p.dark, on ? FarBelow * p.at : p.at);
            }
            if (n > 0) RtUpdateInstances(n, _doorIdx, _doorMat);
            LastDoorsSent = n;

            void Send(int index, Matrix4x4 m)
            {
                if (n == _doorIdx.Length)
                {
                    System.Array.Resize(ref _doorIdx, n * 2);
                    System.Array.Resize(ref _doorMat, n * 2 * 12);
                }
                _doorIdx[n] = index;
                for (int r = 0; r < 3; r++)
                    for (int c = 0; c < 4; c++) _doorMat[n * 12 + r * 4 + c] = m[r, c];
                n++;
            }
        }

        // For the frame-spike line (Debug Log): what the ray tracing did around then.
        private static readonly float[] _stats = new float[24];
        internal static string SpikeNote()
        {
            if (!_loaded) return "";
            try { RtGetStats(_stats, 24); } catch { return ""; }
            return "; ray tracing: " + LastDoorsSent + " door part(s) sent, the trace's render-thread time " + _stats[15].ToString("F1")
                + " ms, " + _stats[16].ToString("F0") + " door refreshes so far";
        }


        // rayV = the reuse rays' ends (zero = none), open = which cells hold light (zero = no cell reads checked). Then event
        // 16 + slot starts the trace, 20 + slot collects it.
        public static void SetFrame(int slot, IntPtr rayO, IntPtr rayD, IntPtr rayV, IntPtr open, IntPtr[] outs, float[] c, float[] lamps) => RtSetFrame(slot, rayO, rayD, rayV, open, outs, c, lamps);
        // "Ambient Occlusion" = RayTraced: the AO rays' starts and normals, and where the AO goes (zero = none)
        public static void SetAo(int slot, IntPtr aoO, IntPtr aoN, IntPtr ao) => RtSetAo(slot, aoO, aoN, ao);
        // ReflectSix's off-screen reflection rays and where their ends go (zero = none)
        public static void SetRefl(int slot, IntPtr reflO, IntPtr reflD, IntPtr hit, IntPtr pick, IntPtr cell, IntPtr col) => RtSetRefl(slot, reflO, reflD, hit, pick, cell, col);
        // the light rays' hit colours out; the sun's shadow rays in and its shadow out (zero = none)
        public static void SetExtra(int slot, IntPtr alb, IntPtr sunO, IntPtr sunOut, IntPtr lampO, IntPtr sunTint) => RtSetExtra(slot, alb, sunO, sunOut, lampO, sunTint);
        // the scope's sun rays (GiRtScope): events 28 / 32 + slot
        public static void SetScope(int slot, IntPtr sunO, IntPtr sunOut, IntPtr sunTint, float[] c) => RtSetScope(slot, sunO, sunOut, sunTint, c);
        // the scope's lamp shadow rays (GiRtScope; IntPtr.Zero / 0 = none) and the lamp list they pick from
        public static void SetScopeLamps(int slot, IntPtr lampO, float[] lamps, int count) => RtSetScopeLamps(slot, lampO, lamps, count);
        // "Ray-Traced Light In Scopes": the scope camera's light rays (GiRtCamera.Scope), traced by events 72 / 76 + slot
        public static void SetScopeLight(int slot, IntPtr rayO, IntPtr rayD, IntPtr rayV, IntPtr open, IntPtr[] outs, float[] c, float[] lamps, int count)
            => RtSetScopeLight(slot, rayO, rayD, rayV, open, outs, c, lamps, count);
        public const int ScopeLightIssue = 72, ScopeLightCollect = 76;
        // (the native side's extra sets 1 - 3 - the glass's sun and reflection rays, RtSetExtraSun / RtSetExtraRefl /
        // RtSetExtraRide - are no longer used: the glass has no ray tracing)

        // "Cell Reads Check Visibility": which light cells hold light, for the D3D12 side (TraceSixProbes CELLOPEN: a texel
        // per cell of each of the 4 volumes' windows, and a row with the windows themselves). Each job draws it afresh
        // just before its trace, from the volumes that job's lighting reads.
        private static RenderTexture _open;
        private static IntPtr _openPtr;
        public static IntPtr OpenPtr => _openPtr;
        public static RenderTexture OpenCells()
        {
            int w = GiProbes.CellsX * GiProbes.CellsZ, h = GiProbes.CellsY * 4 + 1;
            if (_open == null || !_open.IsCreated() || _open.width != w || _open.height != h)
            {
                if (_open != null) { _open.Release(); UnityEngine.Object.Destroy(_open); }
                _open = new RenderTexture(w, h, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
                    { name = "TraceSixRT Open Cells", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
                _open.Create();
                _openPtr = _open.GetNativeTexturePtr();
            }
            return _open;
        }

        // The raid is over: the native side lets go of its structures (event 3: on the render thread, after the
        // frames that may still trace), and the terrain meshes go.
        public static void EndRaid()
        {
            if (_loaded && _builtFor != 0) GL.IssuePluginEvent(_func, 3);
            _gen++;
            _builtFor = 0;
            _ready = false;
            _doors.Clear();
            _switched.Clear();
            GiRtTrees.Clear();
            _firstMats.Clear();
            _tracedSolid.Clear();
            GiSunWorld.Forget(false);   // (the map's renderers go with the raid)
            GiRtDynamic.EndRaid();
            GiRtFogMap.EndRaid();
            GiRtCells.EndRaid();
            foreach (Mesh m in _terrain) if (m != null) UnityEngine.Object.Destroy(m);
            _terrain.Clear();
            ReleaseAtlas();
            AtlasTile = AtlasCols = 0;
        }

        // Something the scene is built with changed mid-raid (GiRaid: the see-through glass): let go of as at the raid's end;
        // Tick builds it again once the map has been read again.
        internal static void Rebuild() => EndRaid();

        // "Log Surface Ahead": everything about the meshes under the crosshair that decides their colour - each
        // material's shader, keywords and properties, what the renderer overrides per object (a property block), the mesh's
        // vertex colours, and which materials the ray tracing took for that mesh (its first use). For surfaces whose
        // ray-traced colour differs from the game's.
        // "Log Character Meshes": the native side's buffer-sharing test, on the render thread (event 40).
        internal static void ProbeShareBuffer()
        {
            if (!_loaded) { Plugin.MyLog.LogInfo("[TraceSixRT] Buffer sharing: the native part is not loaded."); return; }
            GL.IssuePluginEvent(_func, 40);
        }

        // Under the point: the traced terrain's height (the same samples and triangles as TerrainMesh) and every collider
        // straight down from 1 m above it - a ground mesh between a road and the terrain shows here.
        private static void AppendGround(StringBuilder sb, Vector3 p)
        {
            foreach (Terrain t in Terrain.activeTerrains)
            {
                TerrainData td = t != null ? t.terrainData : null;
                if (td == null) continue;
                Vector3 pos = t.transform.position, size = td.size;
                float u = (p.x - pos.x) / size.x, v = (p.z - pos.z) / size.z;
                if (u < 0f || u > 1f || v < 0f || v > 1f) continue;
                int res = td.heightmapResolution, step = Mathf.Max(1, (res - 1) / 1024), cells = Mathf.Max((res - 1) / step, 1);
                float gx = u * (res - 1) / step, gz = v * (res - 1) / step;
                int cx = Mathf.Min((int)gx, cells - 1), cz = Mathf.Min((int)gz, cells - 1);
                float fx = Mathf.Clamp01(gx - cx), fz = Mathf.Clamp01(gz - cz);
                int x0 = Mathf.Min(cx * step, res - 1), x1 = Mathf.Min((cx + 1) * step, res - 1), z0 = Mathf.Min(cz * step, res - 1), z1 = Mathf.Min((cz + 1) * step, res - 1);
                float h00 = td.GetHeight(x0, z0), h10 = td.GetHeight(x1, z0), h01 = td.GetHeight(x0, z1), h11 = td.GetHeight(x1, z1);
                float h = fx + fz <= 1f ? h00 + (h10 - h00) * fx + (h01 - h00) * fz : h11 + (h01 - h11) * (1f - fx) + (h10 - h11) * (1f - fz);
                float y = h + pos.y;
                sb.Append("\n  TERRAIN '").Append(t.name).Append("': the traced terrain here at y ").Append(y.ToString("F3"))
                  .Append(" - the hit point is ").Append(((p.y - y) * 100f).ToString("F1")).Append(" cm above it");
            }
            var below = Physics.RaycastAll(p + Vector3.up, Vector3.down, 3f, ~0, QueryTriggerInteraction.Ignore).Copied();
            System.Array.Sort(below, (a, b) => a.distance.CompareTo(b.distance));
            sb.Append("\n  COLLIDERS straight down from 1 m above it:");
            if (below.Length == 0) sb.Append(" none within 3 m");
            foreach (RaycastHit h in below)
                sb.Append("\n    '").Append(PathOf(h.collider.transform)).Append("' (").Append(h.collider.Class()).Append(", layer ")
                  .Append(LayerMask.LayerToName(h.collider.gameObject.layer)).Append(") at y ").Append(h.point.y.ToString("F3"));
        }

        private static bool InTracedScene(Renderer r)
        {
            Mesh m = r is MeshRenderer ? r.GetComponent<MeshFilter>()?.sharedMesh : r is SkinnedMeshRenderer sk ? sk.sharedMesh : null;
            if (m == null || !_tracedSolid.TryGetValue(m.GetInstanceID(), out bool[] s)) return false;
            foreach (bool k in s) if (k) return true;
            return false;
        }

        // A renderer the game is not drawing reports no bounds: its mesh's box, placed where its object is.
        private static bool MeshWorldBounds(Renderer r, out Bounds b)
        {
            b = default;
            Mesh m = r is MeshRenderer ? r.GetComponent<MeshFilter>()?.sharedMesh : r is SkinnedMeshRenderer sk ? sk.sharedMesh : null;
            if (m == null) return false;
            Bounds local = m.bounds;
            Matrix4x4 l2w = r.transform.localToWorldMatrix;
            b = new Bounds(l2w.MultiplyPoint3x4(local.center), Vector3.zero);
            for (int c = 0; c < 8; c++)
                b.Encapsulate(l2w.MultiplyPoint3x4(local.center + Vector3.Scale(local.extents, new Vector3((c & 1) == 0 ? -1 : 1, (c & 2) == 0 ? -1 : 1, (c & 4) == 0 ? -1 : 1))));
            return true;
        }

        internal static void Surface(Camera cam)
        {
            Vector3 ro = cam.transform.position, rd = cam.transform.forward;
            // the nearest collider past your own body and gun - not the map's invisible border walls or trigger boxes (Lighthouse's
            // stand in front of the rocks by the sea)
            Collider col = null;
            float dist = 300f;
            int seen = ~0, border = LayerMask.NameToLayer("LevelBorder"), triggers = LayerMask.NameToLayer("Triggers");
            if (border >= 0) seen &= ~(1 << border);
            if (triggers >= 0) seen &= ~(1 << triggers);
            foreach (RaycastHit h in Physics.RaycastAll(ro, rd, 300f, seen, QueryTriggerInteraction.Ignore))
                if (h.distance > 0.8f && h.distance < dist) { dist = h.distance; col = h.collider; }
            bool hitSome = col != null;
            Vector3 p = ro + rd * dist;
            var sb = new StringBuilder();
            sb.Append("[TraceSix] Surface ahead: ");
            if (hitSome) sb.Append("collider '").Append(col.name).Append("' at ").Append(dist.ToString("F1")).Append(" m (").Append(p.ToString("F1")).Append(')');
            else sb.Append("no collider within 300 m: the meshes the view passes through");
            // the renderers there: those whose box takes the hit point (or, with no collider hit, the view ray), smallest first
            var found = new List<Renderer>();
            var ray = new Ray(ro, rd);
            // also those the game is not drawing now, if the ray-traced scene holds them (an invisible surface the rays meet);
            // what the scene holds is looked for a little wider round the point. Those first, then the smallest.
            foreach (Renderer r in GiUnity.FindInScenes<Renderer>(true))
            {
                if (r == null || !(r is MeshRenderer || r is SkinnedMeshRenderer)) continue;
                bool drawn = r.enabled && r.gameObject.activeInHierarchy && !r.forceRenderingOff;
                bool traced = InTracedScene(r);
                if (!drawn && !traced) continue;
                Bounds b;
                if (drawn) b = r.bounds;
                else if (!MeshWorldBounds(r, out b)) continue;
                b.Expand(traced ? 1.0f : 0.3f);
                if (hitSome ? !b.Contains(p) : !b.IntersectRay(ray)) continue;
                found.Add(r);
            }
            // the hit collider's own renderer before them (on its object, or drawing its mesh): the largest there, it was
            // left off the list
            Mesh colMesh = (col as MeshCollider)?.sharedMesh;
            int Rank(Renderer r)
            {
                if (hitSome && (r.gameObject == col.gameObject
                                || colMesh != null && r is MeshRenderer && r.GetComponent<MeshFilter>()?.sharedMesh == colMesh)) return 0;
                return InTracedScene(r) ? 1 : 2;
            }
            found.Sort((a, b) =>
            {
                int ka = Rank(a), kb = Rank(b);
                return ka != kb ? ka.CompareTo(kb) : Vol(a.bounds).CompareTo(Vol(b.bounds));
            });
            const int listed = 16;
            if (found.Count == 0) sb.Append("\n  no renderer there.");
            if (hitSome) AppendGround(sb, p);
            var block = new MaterialPropertyBlock();
            for (int n = 0; n < found.Count && n < listed; n++)
            {
                Renderer r = found[n];
                sb.Append("\n  RENDERER '").Append(PathOf(r.transform)).Append("' (").Append(r.Class()).Append(", layer ")
                  .Append(LayerMask.LayerToName(r.gameObject.layer)).Append(", ").Append(r.bounds.size.ToString("F1")).Append(" m)");
                // its sun shadow: as the game has it, the game's culling, RayTracedWorld
                sb.Append("\n    shadow ").Append(r.shadowCastingMode).Append(", ").Append(r.enabled ? "enabled" : "DISABLED")
                  .Append(r.forceRenderingOff ? ", not drawn (forceRenderingOff)" : "")
                  .Append(r.gameObject.activeInHierarchy ? "" : ", its object INACTIVE")
                  .Append(GiCulling.Culls(r) ? ", switched on and off by the game's culling zones" : "")
                  .Append("; ").Append(GiSunWorld.Status(r));
                Mesh mesh = r is MeshRenderer ? r.GetComponent<MeshFilter>()?.sharedMesh : r is SkinnedMeshRenderer sk ? sk.sharedMesh : null;
                if (mesh != null)
                {
                    sb.Append("\n    mesh '").Append(mesh.name).Append("' #").Append(mesh.GetInstanceID()).Append(", ").Append(mesh.subMeshCount).Append(" submeshes, ")
                      .Append(mesh.vertexCount).Append(" vertices, ").Append(mesh.isReadable ? "readable" : "NOT readable");
                    if (mesh.HasVertexAttribute(VertexAttribute.Color))
                    {
                        sb.Append(", vertex colours ").Append(mesh.GetVertexAttributeFormat(VertexAttribute.Color)).Append('x').Append(mesh.GetVertexAttributeDimension(VertexAttribute.Color));
                        if (mesh.isReadable)
                        {
                            Color32[] cs = mesh.colors32.Copied();
                            if (cs != null && cs.Length > 0)
                            {
                                Vector4 sum = Vector4.zero, lo = Vector4.one * 255f, hi = Vector4.zero;
                                foreach (Color32 c in cs)
                                {
                                    var v = new Vector4(c.r, c.g, c.b, c.a);
                                    sum += v;
                                    lo = Vector4.Min(lo, v);
                                    hi = Vector4.Max(hi, v);
                                }
                                sb.Append(" (mean ").Append((sum / cs.Length).ToString("F0")).Append(", min ").Append(lo.ToString("F0")).Append(", max ").Append(hi.ToString("F0")).Append(" of 255)");
                            }
                        }
                    }
                    else sb.Append(", no vertex colours");
                    sb.Append("\n    ray tracing took: ").Append(_firstMats.TryGetValue(mesh.GetInstanceID(), out string took) ? took : "(this mesh is not in the ray-traced scene)");
                    if (_tracedSolid.TryGetValue(mesh.GetInstanceID(), out bool[] inScene))
                    {
                        var kept = new List<int>();
                        for (int k = 0; k < inScene.Length; k++) if (inScene[k]) kept.Add(k);
                        sb.Append("\n    in the ray-traced scene: ").Append(kept.Count == 0 ? "NONE of its submeshes (left out: decals / not solid)"
                            : "submesh " + string.Join(", ", kept) + (kept.Count < inScene.Length ? " (the rest left out)" : ""));
                    }
                }
                Material[] mats = r.sharedMaterials;
                // what the renderer overrides per object, for all its materials and for each one
                bool any = false;
                r.GetPropertyBlock(block);
                string all = BlockText(block, mats);
                if (all.Length > 0) { any = true; sb.Append("\n    PROPERTY BLOCK (all materials):").Append(all); }
                for (int k = 0; k < mats.Length; k++)
                {
                    r.GetPropertyBlock(block, k);
                    string t = BlockText(block, mats);
                    if (t.Length > 0) { any = true; sb.Append("\n    PROPERTY BLOCK (material ").Append(k).Append("):").Append(t); }
                }
#if SPT41
                if (!any) sb.Append("\n    no property block (HasPropertyBlock ").Append(r.HasPropertyBlock()).Append(')');
#else
                if (!any) sb.Append("\n    no property block");
#endif
                for (int k = 0; k < mats.Length; k++)
                {
                    Material m = mats[k];
                    if (m == null) { sb.Append("\n    material ").Append(k).Append(": none"); continue; }
                    Shader sh = m.shader;
                    sb.Append("\n    material ").Append(k).Append(": '").Append(m.name).Append("' #").Append(m.GetInstanceID()).Append(", shader '").Append(sh.name)
                      .Append("', queue ").Append(m.renderQueue).Append(", colour kind ").Append(VoxelScene.ColourKind(m))
                      .Append(", keywords [").Append(string.Join(" ", m.shaderKeywords)).Append(']');
                    sb.Append("\n      ");
#if SPT41
                    for (int i = 0; i < sh.GetPropertyCount(); i++)
                    {
                        string name = sh.GetPropertyName(i);
                        switch (sh.GetPropertyType(i))
                        {
                            case ShaderPropertyType.Color:
                            case ShaderPropertyType.Vector:
                                sb.Append(name).Append('=').Append(m.GetVector(name).ToString("F2")).Append(' ');
                                break;
                            case ShaderPropertyType.Float:
                            case ShaderPropertyType.Range:
                                sb.Append(name).Append('=').Append(m.GetFloat(name).ToString("0.##")).Append(' ');
                                break;
                            case ShaderPropertyType.Texture:
                                Texture tx = m.GetTexture(name);
                                if (tx != null) sb.Append(name).Append("='").Append(tx.name).Append("' ").Append(tx.width).Append('x').Append(tx.height)
                                                  .Append(' ').Append(m.GetTextureScale(name).ToString("F2")).Append(m.GetTextureOffset(name).ToString("F2")).Append(' ');
                                break;
                        }
                    }
#else
                    foreach (string name in m.GetPropertyNames(MaterialPropertyType.Vector))
                        sb.Append(name).Append('=').Append(m.GetVector(name).ToString("F2")).Append(' ');
                    foreach (string name in m.GetPropertyNames(MaterialPropertyType.Float))
                        sb.Append(name).Append('=').Append(m.GetFloat(name).ToString("0.##")).Append(' ');
                    foreach (string name in m.GetPropertyNames(MaterialPropertyType.Texture))
                    {
                        Texture tx = m.GetTexture(name);
                        if (tx != null) sb.Append(name).Append("='").Append(tx.name).Append("' ").Append(tx.width).Append('x').Append(tx.height)
                                          .Append(' ').Append(m.GetTextureScale(name).ToString("F2")).Append(m.GetTextureOffset(name).ToString("F2")).Append(' ');
                    }
#endif
                }
            }
            if (found.Count > listed) sb.Append("\n  ... ").Append(found.Count - listed).Append(" more renderers there (larger).");
            // which meshes there the light's world (voxels and the ray-traced scene) took, and why the rest are out
            GiObjectLight.Describe(sb);   // the game's ambient on loot, bodies and hands
            sb.Append('\n');
            GiCloth.Describe(sb);
            sb.Append('\n');
            GiGameGlass.Describe(sb);
            if (hitSome) VoxelScene.Explain(new[] { p }, sb);
            Plugin.MyLog.LogInfo(sb.ToString());
        }

        private static float Vol(Bounds b) => b.size.x * b.size.y * b.size.z;

        private static string PathOf(Transform t)
        {
            string s = t.name;
            for (int i = 0; i < 3 && t.parent != null; i++) { t = t.parent; s = t.name + "/" + s; }
            return s;
        }

        // A property block's values for the properties of the renderer's shaders (a block cannot list itself).
        private static string BlockText(MaterialPropertyBlock b, Material[] mats)
        {
#if SPT41
            if (b.isEmpty) return "";
#endif
            var sb = new StringBuilder();
            var seen = new HashSet<string>();
            foreach (Material m in mats)
            {
                if (m == null) continue;
#if SPT41
                Shader sh = m.shader;
                for (int i = 0; i < sh.GetPropertyCount(); i++)
                {
                    string name = sh.GetPropertyName(i);
                    if (!seen.Add(name)) continue;
                    if (b.HasColor(name)) sb.Append(' ').Append(name).Append('=').Append(b.GetColor(name).ToString("F2"));
                    else if (b.HasVector(name)) sb.Append(' ').Append(name).Append('=').Append(b.GetVector(name).ToString("F2"));
                    else if (b.HasFloat(name)) sb.Append(' ').Append(name).Append('=').Append(b.GetFloat(name).ToString("0.##"));
                    else if (b.HasTexture(name)) { Texture tx = b.GetTexture(name); sb.Append(' ').Append(name).Append("='").Append(tx != null ? tx.name : "null").Append('\''); }
                }
#else   // (one the block does not set is 0)
                foreach (string name in m.GetPropertyNames(MaterialPropertyType.Vector))
                    if (seen.Add(name) && b.GetVector(name) != Vector4.zero) sb.Append(' ').Append(name).Append('=').Append(b.GetVector(name).ToString("F2"));
                foreach (string name in m.GetPropertyNames(MaterialPropertyType.Float))
                    if (seen.Add(name) && b.GetFloat(name) != 0f) sb.Append(' ').Append(name).Append('=').Append(b.GetFloat(name).ToString("0.##"));
                foreach (string name in m.GetPropertyNames(MaterialPropertyType.Texture))
                    if (seen.Add(name) && b.GetTexture(name) != null) sb.Append(' ').Append(name).Append("='").Append(b.GetTexture(name).name).Append('\'');
#endif
            }
            return sb.Length > 0 ? sb.ToString() : " (values for none of its shaders' properties)";
        }

        private static void ReleaseAtlas()
        {
            foreach (RenderTexture rt in new[] { _atlas, _atlasLow })
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            _atlas = _atlasLow = null;
        }

        // The materials' atlas for the ray tracing: a tile per material (its colour texture at the mip that fits x its
        // tint, as the voxels take it; and its alpha), tile t at column t % cols, row t / cols; then an eighth-size copy (three
        // halvings: each tile stays inside its own cell). Drawn tile by tile into a tile-sized target and copied into place, a
        // few hundred a frame. Out: the tile table, 8 floats a tile (tiling, offset; cutoff, alpha-tested, 0, 0).
        private static int tinted;   // tiles drawn with a TINTMASK paint mask, for the log
        private static int clothCuts;   // tiles cut by the cloth shader's own test (VoxelScene.ClothCut), for the log
        private static IEnumerator BuildAtlas(List<TileSrc> mats, int tile, Action<int, int, float[]> done)
        {
            int cols = Mathf.Max(1, 4096 / tile), maxRows = Mathf.Max(1, 8192 / tile);
            int count = Mathf.Min(mats.Count, cols * maxRows);
            // (a painted material's three layers stay together; and a colour tile with its glow tile)
            while (count > 0 && count < mats.Count && (mats[count].layer > 0 || mats[count].layer == -2)) count--;
            int rows = (count + cols - 1) / cols;
            tinted = 0; clothCuts = 0;
            var mat = GiSkyAmbient.NewProbesMaterial();
            int pass = mat.FindPass("RTTILE"), glowPass = mat.FindPass("RTGLOWTILE");
            if (count == 0 || pass < 0) { UnityEngine.Object.Destroy(mat); done(0, 0, null); yield break; }
            ReleaseAtlas();
            RenderTexture Make(string name, int w, int h)
            {
                var rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                    { name = name, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
                rt.Create();
                return rt;
            }
            _atlas = Make("TraceSixRT Material Atlas", cols * tile, rows * tile);
            RenderTexture one = Make("TraceSixRT Material Tile", tile, tile);
            var data = new float[count * TileFloats];
            var cb = new CommandBuffer { name = "TraceSix RT Atlas" };
            var mpb = new MaterialPropertyBlock();
            for (int t = 0; t < count; t++)
            {
                Material src = mats[t].mat;
                int layer = mats[t].layer;
                if (layer == -2)
                {
                    // a glow tile: the glow over its peak (the colour tile's entry carries the peak)
                    GiEmission.Glow g = GiEmission.Of(src);
                    mpb.SetTexture("_GiTileTex", g != null && g.tex0 != null ? g.tex0 : Texture2D.whiteTexture);
                    mpb.SetTexture("_GiTileTex1", g != null && g.tex1 != null ? g.tex1 : Texture2D.whiteTexture);
                    mpb.SetTexture("_GiTileTex2", g != null && g.tex2 != null ? g.tex2 : Texture2D.whiteTexture);
                    float pk = g != null ? Mathf.Max(g.peak, 1e-4f) : 1f;
                    mpb.SetVector("_GiTileGlow0", g != null ? g.col0 / pk : Vector4.zero);
                    mpb.SetVector("_GiTileGlow1", g != null ? g.col1 / pk : Vector4.zero);
                    mpb.SetVector("_GiTileGlow2", g != null ? g.col2 / pk : Vector4.zero);
                    mpb.SetVector("_GiTileST1", g != null ? g.st1 : new Vector4(1f, 1f, 0f, 0f));
                    mpb.SetVector("_GiTileST2", g != null ? g.st2 : new Vector4(1f, 1f, 0f, 0f));
                    mpb.SetFloat("_GiTileSize", tile);
                    cb.SetRenderTarget(one);
                    if (glowPass >= 0) cb.DrawProcedural(Matrix4x4.identity, mat, glowPass, MeshTopology.Triangles, 3, 1, mpb);
                    else cb.ClearRenderTarget(false, true, Color.clear);
                    cb.CopyTexture(one, 0, 0, 0, 0, tile, tile, _atlas, 0, 0, (t % cols) * tile, (t / cols) * tile);
                    data[t * TileFloats] = 1f; data[t * TileFloats + 1] = 1f;
                    data[t * TileFloats + 8] = -1f;
                    continue;
                }
                string texProp = layer < 0 ? VoxelScene.ColourTexProp(src) : "_MainTex" + layer, colProp = layer < 0 ? VoxelScene.ColourTintProp(src) : "_Color" + layer;
                Texture tex = src != null && src.HasProperty(texProp) ? src.GetTexture(texProp) as Texture2D : null;
                Color tint = src != null && src.HasProperty(colProp) ? src.GetColor(colProp) : Color.white;
                if (tint.r + tint.g + tint.b < 0.003f && tex != null) tint = Color.white;   // (a black tint on a textured surface: the game ignores it, as VoxMat; without a texture it is the colour)
                Vector2 sc = tex != null ? src.GetTextureScale(texProp) : Vector2.one, of = tex != null ? src.GetTextureOffset(texProp) : Vector2.zero;
                mpb.SetTexture("_GiTileTex", tex != null ? tex : Texture2D.whiteTexture);
                mpb.SetColor("_GiTileColor", tint);
                mpb.SetFloat("_GiTileSize", tile);
                // TINTMASK: the paint laid over through its mask, as the game does (VoxelScene.TintMasked)
                Texture mask = layer < 0 && VoxelScene.TintMasked(src) ? src.GetTexture("_TintMask") : null;
                mpb.SetTexture("_GiTileMask", mask != null ? mask : Texture2D.whiteTexture);
                Color paint = mask != null ? src.GetColor("_BaseTintColor") : Color.clear;
                mpb.SetVector("_GiTileTint", new Vector4(paint.r, paint.g, paint.b, mask != null ? 1f : 0f));
                if (mask != null) tinted++;
                // the cloth shader's own cut (VoxelScene.ClothCut): RTTILE's alpha = the share the game keeps, cutoff 0.5 below
                bool clothCut = layer < 0 && src != null && VoxelScene.ClothCut(src);
                mpb.SetTexture("_GiTileCutMask", clothCut ? VoxelScene.ClothMask(src) : Texture2D.whiteTexture);
                mpb.SetVector("_GiTileCut", clothCut ? new Vector4(1f, src.GetFloat("_CutOff"), VoxelScene.ClothMaskScale(src), tint.a) : Vector4.zero);
                if (clothCut) clothCuts++;
                cb.SetRenderTarget(one);
                cb.DrawProcedural(Matrix4x4.identity, mat, pass, MeshTopology.Triangles, 3, 1, mpb);
                cb.CopyTexture(one, 0, 0, 0, 0, tile, tile, _atlas, 0, 0, (t % cols) * tile, (t / cols) * tile);
                bool glassTile = mats[t].glass;
                bool cut = !glassTile && layer < 0 && src != null && VoxelScene.Cutout(src);
                int f = t * TileFloats;
                data[f] = sc.x; data[f + 1] = sc.y; data[f + 2] = of.x; data[f + 3] = of.y;
                // the game's coloured glass (GiGameGlass): x its opacity (x the texel's alpha in GlassThrough), y 1 = the game's -
                // no mortar, never stops a reflection ray
                bool gameGlass = glassTile && mats[t].game;
                data[f + 4] = gameGlass ? GiGameGlass.Strength(src) : glassTile ? 1f : clothCut ? 0.5f
                             : cut ? (src.HasProperty("_Cutoff") ? src.GetFloat("_Cutoff") : 0.5f) : 0f;
                data[f + 5] = cut || gameGlass ? 1f : 0f;
                data[f + 6] = layer == 0 ? 1f : 0f;   // (a painted material's first layer: the kernel mixes it with the next two)
                data[f + 7] = glassTile ? 1f : 0f;    // glass: every ray passes it, the sun's takes its colour (x: all of it)
                // its glow tile (-1 none, or past what the atlas holds) and the glow's strength (the tile x it)
                int gt = mats[t].glow1 - 1;
                GiEmission.Glow gl = gt >= 0 && gt < count ? GiEmission.Of(src) : null;
                data[f + 8] = gl != null ? gt : -1f;
                data[f + 9] = gl != null ? gl.peak : 0f;
                data[f + 10] = gl != null && mats[t].strip ? 1f : 0f;
                // glass (never glows): yzw = its specular colour - the green the game gives the glass, taken into its hue as the
                // picture's glass takes it (GlassThrough)
                if (glassTile && src != null)
                {
                    Color glassSpec = gameGlass ? Color.clear : src.HasProperty("_SpecColor") ? src.GetColor("_SpecColor") : Color.white;   // (clear: none)
                    data[f + 9] = glassSpec.r; data[f + 10] = glassSpec.g; data[f + 11] = glassSpec.b;
                }
                // cloth (GiCloth; never glass): a hit on its side turned from the sun gets the sun on its far side (GISixRTTrace SunHit)
                else if (mats[t].cloth) data[f + 11] = 1f;
                if ((t & 255) == 255)
                {
                    GiGpuTimer.Run(cb);
                    cb.Clear();
                    yield return null;
                }
            }
            GiGpuTimer.Run(cb);
            cb.Release();
            // the eighth-size copy: three halvings, each a 2 x 2 average (bilinear exactly between texels)
            RenderTexture a = Make("TraceSixRT Atlas Half", cols * tile / 2, rows * tile / 2), b = Make("TraceSixRT Atlas Quarter", cols * tile / 4, rows * tile / 4);
            _atlasLow = Make("TraceSixRT Material Atlas Small", cols * tile / 8, rows * tile / 8);
            Graphics.Blit(_atlas, a);
            Graphics.Blit(a, b);
            Graphics.Blit(b, _atlasLow);
            foreach (RenderTexture rt in new[] { a, b, one }) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            UnityEngine.Object.Destroy(mat);
            done(count, cols, data);
        }

        private static void Drain()
        {
            int n;
            while ((n = RtPopLog(_buf, _buf.Length)) > 0) Plugin.MyLog.LogInfo(Encoding.UTF8.GetString(_buf, 0, n));
        }

        // A terrain as one mesh of triangles from its heightmap, about a metre apart at most (every sample up to
        // 1025 a side), its holes (tunnel and bunker mouths) left open. The voxel world takes the terrain from the
        // heightmap texture instead (VoxelScene): there is no mesh of it to read.
        private static Mesh TerrainMesh(Terrain t, out int triangles)
        {
            triangles = 0;
            TerrainData td = t.terrainData;
            int res = td.heightmapResolution;
            int step = Mathf.Max(1, (res - 1) / 1024), n = (res - 1) / step + 1;
#if SPT41
            float[,] h = td.GetHeights(0, 0, res, res);
            bool[,] solid = null;
            try { solid = td.GetHoles(0, 0, td.holesResolution, td.holesResolution); } catch (Exception) { }
#else
            TerrainGrid<float> h = GiTerrain.Heights(td, res);
            TerrainGrid<bool> solid = GiTerrain.Holes(td);
#endif
            Vector3 size = td.size;
            var v = new Vector3[n * n];
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    int si = Mathf.Min(i * step, res - 1), sj = Mathf.Min(j * step, res - 1);
                    v[j * n + i] = new Vector3(si / (float)(res - 1) * size.x, h[sj, si] * size.y, sj / (float)(res - 1) * size.z);
                }
            var idx = new List<int>((n - 1) * (n - 1) * 6);
            int hw = solid != null ? solid.GetLength(1) : 0, hh = solid != null ? solid.GetLength(0) : 0;
            for (int j = 0; j < n - 1; j++)
                for (int i = 0; i < n - 1; i++)
                {
                    if (solid != null && hw > 0 && hh > 0)
                    {
                        bool hole = false;
                        for (int b = 0; b < step && !hole; b++)
                            for (int a = 0; a < step && !hole; a++)
                                hole = !solid[Mathf.Min(j * step + b, hh - 1), Mathf.Min(i * step + a, hw - 1)];
                        if (hole) continue;
                    }
                    int c0 = j * n + i, c1 = c0 + 1, c2 = c0 + n, c3 = c2 + 1;
                    idx.Add(c0); idx.Add(c2); idx.Add(c1);
                    idx.Add(c1); idx.Add(c2); idx.Add(c3);
                }
            triangles = idx.Count / 3;
            var mesh = new Mesh { name = "TraceSixRT Terrain", indexFormat = IndexFormat.UInt32, hideFlags = HideFlags.DontSave };
            mesh.vertices = v;
            mesh.Indices(idx, MeshTopology.Triangles, 0, false);
            mesh.UploadMeshData(true);
            return mesh;
        }

        // The voxel world's full-detail meshes and the terrain: one entry per mesh (its solid submeshes, as
        // voxelised, each marked alpha-tested or not), one instance per placed copy. Then each mesh's GPU buffers
        // and layout - asking Unity for a mesh's native buffer waits on the render thread, so that part is spread
        // over frames (4 ms of each).
        private static IEnumerator Build(int raid)
        {
            int gen = _gen;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var index = new Dictionary<Mesh, int>();
            var meshes = new List<Mesh>();
            var solid = new List<bool[]>();
            var cut = new List<bool[]>();
            var instMesh = new List<int>();
            var instMat = new List<float>();
            var instFlags = new List<int>();   // 1 = part of a lamp's own fixture: lamp shadow rays look past it; 4 = has cutouts (SixBench's test)
            // "Ray-Traced Textures": each submesh's material tile (at the mesh's first use, as its cutouts), the
            // materials in tile order - those whose colour is a texture x tint, or a tint alone; the painted 3-layer ones
            // (mixed by vertex colour) and the terrain keep the voxels' colour
            bool textures = GiConfig.RtTextures.Value;
            var tileOf = new List<int[]>();
            var tileIndex = new Dictionary<long, int>();
            var tileMats = new List<TileSrc>();
            int painted = 0, glowTiles = 0;
            // glow: the copy that glows (a glow tile of its own after its colour tile); the same material on a mesh
            // beside a lamp or in a fixture takes the copy that does not - a tile entry of its own, a variant where it differs
            // strip: its glow is lit by GiStrings - its tile is the reflections' only
            int TileFor(Material mat, bool glow, bool strip)
            {
                if (!textures || mat == null) return -1;
                int kind = VoxelScene.ColourKind(mat);   // (0 tint only, 1 _MainTex, 2 three painted layers; 3 decals: left out)
                if (kind != 0 && kind != 1 && kind != 2) return -1;
                bool game = GiGameGlass.Takes(mat);   // the game's coloured glass: see-through like ours
                bool isGlass = game || GiGlass.IsGlass(mat);
                bool glows = (glow || strip) && kind != 2 && !isGlass && GiEmission.Of(mat) != null;
                long key = (long)mat.GetInstanceID() * 4 + (!glows ? 0 : strip ? 2 : 1);
                if (tileIndex.TryGetValue(key, out int t)) return t;
                t = tileMats.Count;
                tileIndex[key] = t;
                if (kind == 2)
                {
                    for (int layer = 0; layer < 3; layer++) tileMats.Add(new TileSrc { mat = mat, layer = layer, cloth = GiCloth.IsCloth(mat) });
                    painted++;
                }
                else
                {
                    tileMats.Add(new TileSrc { mat = mat, layer = -1, glass = isGlass, game = game, cloth = !isGlass && GiCloth.IsCloth(mat),
                                               glow1 = glows ? t + 2 : 0, strip = glows && strip });
                    if (glows) { tileMats.Add(new TileSrc { mat = mat, layer = -2 }); glowTiles++; }
                }
                return t;
            }
            int fixtures = 0;
            int decals = 0;
            // copies of a mesh placed with other materials than its first copy (a red dumpster beside a blue one):
            // each set of tiles is a variant - its own geometry-table rows on the native side, the mesh's geometry
            var instVar = new List<int>();
            var varMesh = new List<int>();
            var varTiles = new List<int[]>();
            var varIndex = new Dictionary<string, int>();
            int varCopies = 0;
            _doors.Clear();
            _switched.Clear();
            GiRtTrees.Clear();
            var windKinds = new Dictionary<int, int[]>();   // a swaying tree's mesh -> its submeshes' kinds, for the wind
            _firstMats.Clear();
            _tracedSolid.Clear();
            int glassParts = 0;
            // a submesh's material for the ray tracing: the solid one, or the glass (see-through: only with the atlas -
            // without a tile the kernel could not tell it from a leaf)
            Material Part(Material[] src, Material[] glass, int k)
            {
                if (src != null && k < src.Length && src[k] != null) return src[k];
                return textures && glass != null && k < glass.Length ? glass[k] : null;
            }
            void Place(Mesh mesh, Matrix4x4 l2w, Material[] src, Material[] glass, bool fixture, Transform door, MeshRenderer rend, ulong glow, ulong strip)
            {
                if (door != null) _doors.Add(new DoorPart { index = instMesh.Count, t = door, sent = l2w });
                else GiRtTrees.Consider(instMesh.Count, rend, mesh, l2w);
                if (!index.TryGetValue(mesh, out int i))
                {
                    i = meshes.Count;
                    index[mesh] = i;
                    meshes.Add(mesh);
                    solid.Add(new bool[mesh.subMeshCount]);
                    cut.Add(new bool[mesh.subMeshCount]);
                    tileOf.Add(new int[mesh.subMeshCount]);
                    // (the first use of a mesh says which of its submeshes are alpha-tested, and their materials' tiles)
                    for (int k = 0; k < mesh.subMeshCount; k++) tileOf[i][k] = -1;
                    var took = new StringBuilder();
                    for (int k = 0; src != null && k < src.Length && k < mesh.subMeshCount; k++)
                    {
                        Material e = Part(src, glass, k);
                        bool g = e != null && src[k] == null;
                        cut[i][k] = g || (e != null && VoxelScene.Cutout(e));
                        tileOf[i][k] = TileFor(e, GiEmission.Bit(glow, k), GiEmission.Bit(strip, k));
                        took.Append(k > 0 ? ", " : "").Append(e != null ? e.name + " #" + e.GetInstanceID() + (g ? " GLASS" : "") : "none")
                            .Append(" (tile ").Append(tileOf[i][k]).Append(')');
                    }
                    _firstMats[mesh.GetInstanceID()] = took.ToString();
                    _tracedSolid[mesh.GetInstanceID()] = solid[i];
                }
                if (rend != null && !windKinds.ContainsKey(i) && GiRtTrees.IsTree(rend)) windKinds[i] = GiRtTrees.Kinds(src, mesh.subMeshCount);
                bool[] s = solid[i];
                bool hasGlass = false;
                for (int k = 0; k < s.Length; k++)
                {
                    bool isGlass = (src == null || k >= src.Length || src[k] == null) && Part(src, glass, k) != null && tileOf[i][k] >= 0;
                    if (isGlass) { if (!s[k]) glassParts++; s[k] = true; hasGlass = true; continue; }
                    if (src != null && (k >= src.Length || src[k] == null)) continue;
                    // Painted decals (roads, sidewalks) are left out: a sheet laid a little above the ground, while
                    // the depth the game leaves there is at or below the ground (POMSix's road stamp sinks the edges,
                    // where it clips the tessellated / carved terrain shows) - rays started under the sheet and hit its
                    // underside at once (black patches on the roads that moved with the player). The ground under a
                    // decal stops the rays; its colour is still in the voxels.
                    if (src != null && VoxelScene.PaintedDecal(src[k])) { decals++; continue; }
                    s[k] = true;
                }
                // this copy's own tiles, if its materials differ from the first copy's
                int v = -1;
                if (textures && src != null)
                {
                    int[] mine = null;
                    for (int k = 0; k < src.Length && k < mesh.subMeshCount; k++)
                    {
                        Material e = Part(src, glass, k);
                        int t = e != null ? TileFor(e, GiEmission.Bit(glow, k), GiEmission.Bit(strip, k)) : -1;
                        if (mine == null && t != tileOf[i][k]) mine = (int[])tileOf[i].Clone();
                        if (mine != null) mine[k] = t;
                    }
                    if (mine != null)
                    {
                        string key = i + ":" + string.Join(",", mine);
                        if (!varIndex.TryGetValue(key, out v)) { v = varMesh.Count; varIndex[key] = v; varMesh.Add(i); varTiles.Add(mine); }
                        varCopies++;
                    }
                }
                instVar.Add(v);
                instMesh.Add(i);
                bool hasCut = false;
                for (int k = 0; k < s.Length; k++) hasCut |= s[k] && cut[i][k];
                // 8 = holds see-through glass: its own instance mask bit (0x10), so the sun's look for glass (GlassThrough) visits no leaf
                instFlags.Add((fixture ? 1 : 0) | (hasCut ? 4 : 0) | (hasGlass ? 8 : 0));
                if (fixture) fixtures++;
                for (int r = 0; r < 3; r++)
                    for (int c = 0; c < 4; c++) instMat.Add(l2w[r, c]);
            }
            VoxelScene.EachNear((mesh, l2w, src, glass, fixture, door, rend, glow, strip) =>
            {
                int group = (glow | strip) != 0 && door == null ? GiLampGroups.Of(rend) : 0;
                if (group == 0) { Place(mesh, l2w, src, glass, fixture, door, rend, glow, strip); return; }
                bool on = GiLampGroups.On(group);
                _switched.Add(new SwitchedPart { lit = instMesh.Count, dark = instMesh.Count + 1, group = group, on = on, at = l2w });
                Place(mesh, on ? l2w : FarBelow * l2w, src, glass, fixture, null, null, glow, strip);
                Place(mesh, on ? FarBelow * l2w : l2w, src, glass, fixture, null, null, 0UL, 0UL);
            });
            if (_switched.Count > 0) Plugin.LogDetail("[TraceSix] Ray tracing: " + _switched.Count + " glowing meshes the game switches are in the scene lit and unlit.");
            GlassParts = glassParts;
            if (glassParts > 0) Plugin.LogDetail("[TraceSix] Ray tracing: " + glassParts + " glass parts of meshes are in the scene as see-through, tinting the sun's light.");
            double listMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();

            foreach (Mesh m in _terrain) if (m != null) UnityEngine.Object.Destroy(m);
            _terrain.Clear();
            int terrainTris = 0;
            foreach (Terrain t in Terrain.activeTerrains)
            {
                if (t == null || t.terrainData == null) continue;
                try
                {
                    Mesh tm = TerrainMesh(t, out int tris);
                    _terrain.Add(tm);
                    terrainTris += tris;
                    Place(tm, Matrix4x4.Translate(t.transform.position), null, null, false, null, null, 0UL, 0UL);
                }
                catch (Exception e) { Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: terrain '" + t.name + "' could not be made into triangles: " + e.GetType().Name + ": " + e.Message); }
            }
            double terrainMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            yield return null;

            var descs = new MeshDesc[meshes.Count];
            var windDesc = new List<int>();
            var windKindList = new List<int>();
            var listedK = new List<int>[meshes.Count];   // each mesh's submeshes in the order they are listed, for the variants
            var subs = new List<int>();
            int noPos = 0, oddFormat = 0, notTriangles = 0, cutouts = 0, frames = 1;
            var slice = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < meshes.Count; i++)
            {
                if (slice.ElapsedMilliseconds >= 4)
                {
                    yield return null;
                    frames++;
                    slice.Restart();
                    if (_raid != raid || _gen != gen) { _building = false; yield break; }
                }
                Mesh m = meshes[i];
                if (m == null) continue;
                int stream = m.GetVertexAttributeStream(VertexAttribute.Position);
                if (stream < 0) { noPos++; continue; }
                VertexAttributeFormat f = m.GetVertexAttributeFormat(VertexAttribute.Position);
                int dim = m.GetVertexAttributeDimension(VertexAttribute.Position);
                int pf = dim < 3 ? -1 : f == VertexAttributeFormat.Float32 ? 0 : f == VertexAttributeFormat.Float16 ? 1 : -1;
                if (pf < 0) { oddFormat++; continue; }
                var d = new MeshDesc
                {
                    stride = m.GetVertexBufferStride(stream),
                    posOffset = m.GetVertexAttributeOffset(VertexAttribute.Position),
                    posFormat = pf,
                    vertexCount = m.vertexCount,
                    index32 = m.indexFormat == IndexFormat.UInt32 ? 1 : 0,
                    firstSub = subs.Count / 5,   // (5 ints a submesh, the last its material tile)
                };
                bool[] s = solid[i];
                bool terrain = _terrain.Contains(m);
                for (int k = 0; k < s.Length; k++)
                {
                    if (!s[k]) continue;
                    SubMeshDescriptor sd = m.GetSubMesh(k);
                    if (sd.topology != MeshTopology.Triangles) { notTriangles++; continue; }
                    subs.Add(sd.indexStart);
                    subs.Add(sd.indexCount);
                    subs.Add(sd.baseVertex);
                    subs.Add((cut[i][k] ? 1 : 0) | (terrain ? 2 : 0));   // 2: one-sided (the native side says why)
                    subs.Add(tileOf[i][k]);                               // (its material's tile: -1 none - limited below to the atlas's)
                    (listedK[i] ??= new List<int>()).Add(k);
                    if (cut[i][k]) cutouts++;
                    d.subCount++;
                }
                if (d.subCount == 0) continue;
                d.vb = m.VertexPointer(stream);
                d.ib = m.IndexPointer();
                // its texture coordinates (the first set), where they are in a format the native side reads
                int ust = textures ? m.GetVertexAttributeStream(VertexAttribute.TexCoord0) : -1;
                if (ust >= 0 && m.GetVertexAttributeDimension(VertexAttribute.TexCoord0) >= 2)
                {
                    VertexAttributeFormat uf = m.GetVertexAttributeFormat(VertexAttribute.TexCoord0);
                    d.uvFormat = uf == VertexAttributeFormat.Float32 ? 1 : uf == VertexAttributeFormat.Float16 ? 2 : uf == VertexAttributeFormat.UNorm16 ? 3 : 0;
                    if (d.uvFormat > 0)
                    {
                        d.uvOffset = m.GetVertexAttributeOffset(VertexAttribute.TexCoord0);
                        d.uvStride = m.GetVertexBufferStride(ust);
                        d.uvVb = ust == stream ? d.vb : m.VertexPointer(ust);
                    }
                }
                // its vertex colours (a painted material's layer weights)
                int cst = textures ? m.GetVertexAttributeStream(VertexAttribute.Color) : -1;
                if (cst >= 0 && m.GetVertexAttributeDimension(VertexAttribute.Color) >= 3)
                {
                    VertexAttributeFormat cf = m.GetVertexAttributeFormat(VertexAttribute.Color);
                    int cdim = m.GetVertexAttributeDimension(VertexAttribute.Color);
                    d.colFormat = cdim != 4 ? 0 : cf == VertexAttributeFormat.UNorm8 ? 1 : cf == VertexAttributeFormat.Float32 ? 2
                                : cf == VertexAttributeFormat.Float16 ? 3 : cf == VertexAttributeFormat.UNorm16 ? 4 : 0;
                    if (d.colFormat > 0)
                    {
                        d.colOffset = m.GetVertexAttributeOffset(VertexAttribute.Color);
                        d.colStride = m.GetVertexBufferStride(cst);
                        d.colVb = cst == stream ? d.vb : cst == ust ? d.uvVb : m.VertexPointer(cst);
                    }
                }
                descs[i] = d;
                if (windKinds.TryGetValue(i, out int[] kindOf)) GiRtTrees.Describe(i, m, stream, kindOf, listedK[i], windDesc, windKindList);
            }
            double ptrMs = sw.Elapsed.TotalMilliseconds;
            // the materials' atlas (drawn here over a few frames; the native side copies it at the build)
            int tileCount = 0, tileCols = 0, tileSize = Mathf.Clamp(GiConfig.RtTexSize.Value, 32, 256);
            float[] tileData = null;
            sw.Restart();
            if (textures && tileMats.Count > 0 && GiAssets.Probes != null)
            {
                IEnumerator e = BuildAtlas(tileMats, tileSize, (n, c, data) => { tileCount = n; tileCols = c; tileData = data; });
                while (e.MoveNext()) yield return e.Current;   // (run inside this coroutine, frame by frame)
            }
            if (_raid != raid || _gen != gen) { ReleaseAtlas(); _building = false; yield break; }
            double atlasMs = sw.Elapsed.TotalMilliseconds;
            if (tileCount < tileMats.Count)   // (past what the atlas holds: the voxels' colour)
                for (int q = 4; q < subs.Count; q += 5) if (subs[q] >= tileCount) subs[q] = -1;
            AtlasTile = tileCount > 0 ? tileSize : 0;
            AtlasCols = tileCols;
            RtSetMaterials(_atlas != null ? _atlas.GetNativeTexturePtr() : IntPtr.Zero, _atlasLow != null ? _atlasLow.GetNativeTexturePtr() : IntPtr.Zero,
                tileSize, tileCols, tileData ?? new float[TileFloats], tileCount);
            if (tileCount > 0)
                Plugin.LogDetail("[TraceSix] Ray tracing: " + tileCount + " tiles drawn into the atlas (" + tileIndex.Count + " materials, " + painted + " of them painted: three layers each; " + tinted + " painted through a tint mask; "
                    + clothCuts + " cut by the cloth shader's own test; " + glowTiles + " glowing: a glow tile each; "
                    + tileSize + " px a tile, " + _atlas.width + "x" + _atlas.height
                    + ", " + atlasMs.ToString("F0") + " ms over frames)" + (tileCount < tileMats.Count ? "; " + (tileMats.Count - tileCount) + " more did not fit (the voxels' colour for those)" : "") + ".");
            // the variants' tiles, one per listed submesh of their mesh (past what the atlas holds: none)
            var varFirst = new int[varMesh.Count];
            var varFlat = new List<int>();
            for (int v = 0; v < varMesh.Count; v++)
            {
                varFirst[v] = varFlat.Count;
                List<int> ks = listedK[varMesh[v]];
                if (ks != null) foreach (int k in ks) { int t = varTiles[v][k]; varFlat.Add(t >= tileCount ? -1 : t); }
            }
            RtSetVariants(varMesh.ToArray(), varFirst, varMesh.Count, varFlat.ToArray(), varFlat.Count, instVar.ToArray(), instVar.Count);
            if (varMesh.Count > 0)
                Plugin.LogDetail("[TraceSix] Ray tracing: " + varCopies + " placed copies have other materials than their mesh's first copy (" + varMesh.Count
                    + " material variants: their own colours, the mesh's geometry).");
            RtSetWindMeshes(windDesc.ToArray(), windDesc.Count, windKindList.ToArray(), windKindList.Count);
            if (windDesc.Count > 0)
            {
                int leaves = 0, fronds = 0;
                foreach (int k in windKindList) { if (k == 2) leaves++; else if (k == 1) fronds++; }
                Plugin.LogDetail("[TraceSix] Ray tracing: " + windDesc.Count / 17 + " swaying trees' meshes go over for the wind (" + windKindList.Count
                    + " submeshes: " + leaves + " leaves, " + fronds + " fronds, the rest branches).");
            }
            RtSetScene(descs, descs.Length, subs.ToArray(), subs.Count / 5, instMesh.ToArray(), instMat.ToArray(), instFlags.ToArray(), instMesh.Count);
            GL.IssuePluginEvent(_func, 1);
            Plugin.LogDetail("[TraceSix] Ray tracing: " + meshes.Count + " meshes (" + _terrain.Count + " of them terrain, " + (terrainTris / 1e6f).ToString("F2") + " million triangles), "
                + instMesh.Count + " placed (" + fixtures + " of them lamp fixtures: lamp shadow rays look past those), " + cutouts + " submeshes alpha-tested, " + decals + " placed road / sidewalk decal submeshes left out (the ground under them stops the rays), handed to the native side (the list " + listMs.ToString("F0") + " ms; the terrain "
                + terrainMs.ToString("F0") + " ms; the meshes' GPU buffers " + ptrMs.ToString("F0") + " ms over " + frames + " frames; left out: " + noPos + " without positions, "
                + oddFormat + " with positions in another format, " + notTriangles + " submeshes not of triangles); " + _doors.Count + " of the placed meshes are parts of doors, lockers, trunks and containers, followed as they swing. It builds on the render thread now: the game stops for that, once.");
            _builtFor = raid;
            _building = false;
        }
    }

    // The per-frame part, on the main camera, after the lighting (G-buffer and depth done, the light volumes
    // current), where the voxel light goes into the picture: RTRAYS makes the rays from the picture, the native
    // side traces them (event 16 + slot), RTSHADE lights where they ended; the denoiser (after ReBLUR) carries
    // each traced pixel's light over from the frames before where its surface was then (RTTEMPORAL; for what
    // moves with the view - the gun - the same traced pixel) and blurs it along its own surface, twice (RTBLUR);
    // "Light The Picture" adds it to the picture in place of the voxel light (RTAPPLY). "Show Ray Traced Light"
    // puts it over the picture (RTVIEW) where this mod's other debug views go.
    internal partial class GiRtCamera : GiCameraPass
    {
        // "Ray-Traced Light In Scopes": this one sits on the scope's camera (GiRaid). Only the light rays (the scope's sun and
        // lamp shadow rays are GiRtScope's): no AO rays, reflections, fog map, debug views or characters of its own; its own trace set
        // on the D3D12 side (events 72 / 76 + slot); what the main picture owns (GiRt.Applying, the lamp list's order) left alone.
        public bool Scope;
        // the frames the voxel light counts as for a pixel with no history - every pixel each time the scope is raised (RTTEMPORAL's
        // "Voxel Light For New Pixels", at least this in the scope; live). 0 = the setting's alone.
        public static float ScopeVoxNew = 8f;
        private bool _scopeBroken;
        private int _scopeLastFrame = -10;
        // The scope's drawn frames: ScopeSix skips some, and the turns its rays take (half-rate checkerboard, traced spot) must
        // advance on every frame it draws, not on the game's frame number.
        private int _scopeDrawn;
        private int RaysFrame => Scope ? _scopeDrawn : Time.frameCount;
        private float _frameTime = 0.01f;   // a slow mean, seconds
        private readonly IntPtr[] _pOutScope = new IntPtr[6];   // (the light set's outputs: _pOut's five, then the hit colours)
        private Camera _cam;
        private CommandBuffer _cbTrace, _cbLate, _cbRays, _cbWait;
        private CommandBuffer _cbGlassOff;   // after the transparents: the game glass's rays unread by other cameras
        private const CameraEvent GlassOffEvt = CameraEvent.AfterForwardAlpha;
        private readonly CommandBuffer[] _cbBoth = new CommandBuffer[2], _cbOne = new CommandBuffer[1];   // (the frame's globals go to these)
        private Material _mat;
        private int _passRays = -1, _passShade = -1, _passTemporal = -1, _passBlur = -1, _passView = -1, _passApply = -1, _passOpen = -1;
        private int _passAoRays = -1, _passAoTemporal = -1, _passAoBlur = -1, _passReflShade = -1;
        private int _passSunRays = -1, _passSunTemporal = -1, _passSunApply = -1;
        private bool _traceOn, _said;
        private RenderTexture _rayO, _rayD, _rayV, _hit, _bounce, _pick, _pick2, _cell, _raw, _hitD, _blur, _final, _pre;
        // "Variance-Guided Denoising" (NVIDIA ReLAX's structure): the temporal pass's light before the clamp, the fast
        // history and the moments (this frame's and the last), the variance (RTATROUS's ping-pong)
        private RenderTexture _tmpLight;
        private RenderTexture[] _fast, _mom;
        private readonly RenderTexture[] _var = new RenderTexture[2];
        private int _passClamp = -1, _passAtrous = -1;
        // "Reuse Ray Samples" (ReSTIR GI): this frame's and the last frame's kept samples (RTSHADE)
        private RenderTexture[] _resA, _resB, _resC;
        // "Spread Ray Samples": each traced pixel's lasting spread sample (point + W, light + M; its facing in _resC.zw)
        private RenderTexture[] _resD, _resE;
        // How far a neighbour a pixel may take a sample from can be, in traced pixels. (How many frames' worth a kept
        // sample may stand for: the setting Reuse History.)
        public static float ReuseRadius = 8f;
        // "Shadow Rays" Full's sun filter (live): the blur's radius / the penumbra's half-width; the most pixels it reaches;
        // how far round a pixel blocked rays are looked for (pixels: a wider penumbra may be missed from its lit side); frames held
        // (more = smoother soft edges, a softer moving one); how far the held frames may stray from the blur (in its own spread)
        public static float SunPenumbraScale = 1f, SunPenumbraMaxBlur = 32f, SunBlockerSearch = 12f, SunHeldFrames = 8f, SunHeldClamp = 2f;
        // Full and Half (live): where the sun's shadow has long been the same all round, a ray only every fourth frame
        public static bool SunSaveRays = true;
        // how many frames running a solid sun shadow must be gone from a surface before it goes (live; scopes too; 0 = at
        // once): the rays now and then say lit for a frame on a whole object in the shade
        public static float SunHoldFrames = 3f;
        // the lamps' shadow: the most frames the two exact lamps' share is held over (live; more = smoother lamp penumbras,
        // a little lag at a moving one's soft edge); 0 = 4 with Shadow Rays Full, 6 Quarter
        public static float LampHeldFrames = 0f;
        // "Ambient Occlusion" = RayTraced, per picture pixel: the AO rays' starts and normals (RTAORAYS), the
        // D3D12 side's AO, this frame's and the last frame's accumulated AO, the blurred AO. Made only while in use.
        private RenderTexture _aoO, _aoN, _aoRaw, _aoFinal;
        private readonly RenderTexture[] _aoHist = new RenderTexture[2];
        private IntPtr _pAoO, _pAoN, _pAoRaw;
        private bool _hadAo;
        // ReflectSix's off-screen reflection rays (its textures, made by its RTRAYS pass at AfterReflections), their
        // ends from the D3D12 side, and what each shows (RTREFLSHADE) - published for ReflectSix as _GiRtRefl.
        private RenderTexture _reflSrcO, _reflSrcD, _reflHit, _reflPick, _reflCell, _reflOut, _reflAlb;
        private IntPtr _pReflO, _pReflD, _pReflHit, _pReflPick, _pReflCell, _pReflAlb;
        // with the game glass's mirror rays (GiRtGameGlassRefl): the rays handed over are ours - ReflectSix's copied into
        // rows 0 .. _reflTop, the glass's under them - one CSRefl dispatch for both. ReflectSix's rows are kept _reflKeep frames
        // after its rays stop coming (no reallocation, no new share on the D3D12 side, for a frame it skips).
        private RenderTexture _reflRowsO, _reflRowsD;
        private IntPtr _pReflRowsO, _pReflRowsD;
        private int _reflTop, _reflTopW, _reflNoSsr;
        private const int ReflKeep = 30;
        // each light ray's hit colour from its material (the D3D12 side's; RTSHADE)
        private RenderTexture _alb;
        private IntPtr _pAlb;
        // "Ray-Traced Sun Shadows": the sun rays (RTSUNRAYS, one per 2 x 2) and the D3D12 side's shadow for them, the
        // accumulated shadow per picture pixel (this frame's and the last); the sun light's two command buffers - collect +
        // accumulate before its shadow mask, the shadow into the mask after - on the light only through this camera's culling
        // (OnPreCull to OnPreRender: Unity takes a light's buffers when it culls). _sunFrame: OnPreCull put them on this frame;
        // _sunP: this frame's half of the 2 x 2 and whether the history starts over; _sunCur: the history's ping-pong.
        private RenderTexture _sunO, _sunRaw;
        private RenderTexture _sunTint;   // (CSSun's GlassThrough: rgb = what glass lets through toward the sun, 1 = clear)
        private readonly RenderTexture[] _sunHist = new RenderTexture[2];
        private IntPtr _pSunO, _pSunRaw, _pSunTint;
        private bool _tintFrame;   // (decided in OnPreCull with the sun's buffers: the glass's colour traced this frame)
        private CommandBuffer _cbSunBefore, _cbSunAfter;
        private Light _sunLight;
        private bool _hadSun, _saidSun, _sunFrame;
        private Vector4 _sunP;
        private bool _shadowFull, _shadowHalf;   // "Shadow Rays" Full / Half this frame (OnPreCull)
        private int _sunCur;
        private bool _wasAlbView;   // the albedo view last frame: the light's history starts over on either side of it
        // "Ray-Traced Direct Lamp Shadows": the picture's lamp shadow rays (RTLAMPRAYS: one per 2 x 2, the sun rays'
        // pixel of it; their ends come back in the sun's output, yzw) and per picture pixel the share of the lamps' light that
        // gets through (RTLAMPTEMPORAL; this frame's and the last) - which TraceSix's copy of the game's light pass lays into the
        // lamps' light a frame later. Decided in OnPreCull with the sun's (_lampFrame).
        private RenderTexture _lampO;
        private readonly RenderTexture[] _lampHist = new RenderTexture[2];
        // "Denoise Ray-Traced Shadows": the lamps' share's second moment (RTLAMPTEMPORAL's second target; this frame's
        // and the last), and RTSHADOWDN's two targets for the sun's and the lamps' (its three passes ping-pong, the last into [0])
        private readonly RenderTexture[] _lampM2 = new RenderTexture[2], _sunDn = new RenderTexture[2], _lampDn = new RenderTexture[2];
        private int _passShadowDn = -1;
        // "Reuse Lamp Choices" (ReSTIR DI): per traced pixel the reservoir made this frame (RTLAMPRIS) and the kept ones
        // after their shadow ray (RTLAMPRESFIN, ping-pong; _lampResIdx = the one the next RTLAMPRIS reads), RTLAMPRIS's (lamp 1,
        // lamp 2, rho, kappa), and the traced 2 x 2 pixel of the frame the kept ones were made in
        private RenderTexture _lampResCur, _lampInfo;
        private readonly RenderTexture[] _lampResHist = new RenderTexture[2];
        private int _passLampRis = -1, _passLampSel = -1, _passLampResFin = -1, _lampResIdx;
        private bool _hadLampRes;
        private Vector2 _lampResP;
        private IntPtr _pLampO;
        private int _passLampRays = -1, _passLampTemporal = -1, _passPanelRays = -1, _passPanelTemporal = -1, _lampCur;
        // the lamps' share made before the lighting this frame (OnPreRender); ReSTIR DI's kept-reservoir index, the
        // frame's sun pixel and whether it ran - taken over only after this frame's rays pass has read last frame's (ApplyLampState)
        private bool _lampEarly, _pendHadRes;
        private int _pendResIdx = -1;
        private Vector2 _pendResP;
        private bool _lampFrame, _hadLamp, _saidLamp, _lampIdle, _saidIdle;
        // No lit lamp in use reaching into the view: the lamps' rays, their share and the early hand-over (the game's lighting
        // waiting for the rays) skipped that frame. LampViewMargin (m) widens each lamp's reach for the test.
        public static bool SkipLampsOutOfView = true;
        public static float LampViewMargin = 2f;
        private static readonly Plane[] _viewPlanes = new Plane[6];
        // EFT's distant-shadow mask (DistantShadow._shadowMaskFull, when it precomputes one): the rays' shadow goes in there too

        // this frame's and the last frame's: the surface points and facings, and the accumulated light
        private RenderTexture[] _geoP, _geoN, _accum;
        private RenderTexture[] _stab;   // "Stabilize Output": the stabilized light, this frame's and the last
        // VR: each eye traced on its own (tracing once for both, or only the second eye's gaps, leaves seams where the eyes see
        // different things). What carries over from frame to frame is kept per eye
        // (the arrays above are the current eye's - UseEye at the start of each eye's OnPreRender); the rays, their ends and the
        // denoiser's scratch both eyes use in turn (each eye's trace is collected before the other eye starts; the D3D12 side's
        // shared copies stay the same ones).
        private sealed class EyeHist
        {
            public readonly RenderTexture[] geoP = new RenderTexture[2], geoN = new RenderTexture[2], accum = new RenderTexture[2],
                fast = new RenderTexture[2], mom = new RenderTexture[2], resA = new RenderTexture[2], resB = new RenderTexture[2],
                resC = new RenderTexture[2], resD = new RenderTexture[2], resE = new RenderTexture[2],
                stab = new RenderTexture[2];   // "Stabilize Output"
            public int cur;
            public bool hasPrev, wasDenoised, wasAlbView, wasStab, lightRan;
            public Matrix4x4 prevW2V;
            public Vector4 prevUV;
            // "Stereo Blend In VR": this eye's denoised light as its last render left it, with that render's surface
            // points and facings (its geoP / geoN of then - kept until its next render writes the other of the pair) and camera
            public RenderTexture light, lightGeoP, lightGeoN;
            public Matrix4x4 lightW2V;
            public Vector4 lightUV;
            public int lightFrame = -10;
            public RenderTexture[][] All => new[] { geoP, geoN, accum, fast, mom, resA, resB, resC, resD, resE, stab };
            // "Steady Edges" (RTFULLHIST): the light at the picture's size and each pixel's depth, this frame's and the last (made
            // apart from the grid's: only while the setting is on); fullWas = this eye's last render wrote them
            public readonly RenderTexture[] full = new RenderTexture[2], fullD = new RenderTexture[2];
            public bool fullWas;
            // "Guided Light Rays": where the light comes from, per tile of the grid (RTGUIDEKEEP / ADD; only while the setting is on)
            public readonly RenderTexture[] guide = new RenderTexture[2];
            // ("Move Traced Pixels") where in its block each traced pixel sits: this render, the one before, and the stereo
            // blend's last render of this eye
            public Vector2Int spot, prevSpot, lightSpot;
        }
        private readonly EyeHist[] _eyes = { new EyeHist(), new EyeHist() };
        // the stereo blend: its pass and its output (one: the eyes render one after the other)
        private int _passStereo = -1;
        private int _passPre = -1;   // RTPREBLUR, "Pre-Blur" (not in the bundle: none)
        // RTSTABILIZE, "Stabilize Output" (not in the bundle: none); its most frames, its box (in spreads of the unblurred
        // history over the 5 x 5) and the box's floor (a share of the light)
        private int _passStab = -1;
        private const float StabFrames = 16f, StabBox = 2f, StabFloor = 0.02f;
        // "Steady Edges" (RTFULLHIST, not in an older bundle: none) and the most frames a picture pixel keeps
        private int _passFull = -1;
        private const float FullFrames = 16f;
        private static readonly int IdFullP = Shader.PropertyToID("_GiRtFullP"), IdFull = Shader.PropertyToID("_GiRtFull"),
            IdFullHist = Shader.PropertyToID("_GiRtFullHist"), IdFullHistD = Shader.PropertyToID("_GiRtFullHistD");
        // "Guided Light Rays": its two passes; a tile's side in traced pixels, its directions' side too (the shader's GUIDE_TILE)
        private int _passGuideKeep = -1, _passGuideAdd = -1;
        private const int GuideTile = 16;
        private static readonly bool GuideOk = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RGFloat)
            && GiUnity.CanBlend(RenderTextureFormat.RGFloat);
        private static readonly int IdGuideMap = Shader.PropertyToID("_GiRtGuideMap"), IdGuideRays = Shader.PropertyToID("_GiRtGuideRays");
        // ("Move Traced Pixels") the traced pixels' spot in their blocks: _GiRtJit this frame (xy) and last (zw), _GiRtJitOther the
        // other eye's at its last stereo blend (xy) and z = moving
        private static readonly int IdJit = Shader.PropertyToID("_GiRtJit"), IdJitOther = Shader.PropertyToID("_GiRtJitOther");
        // the order a traced pixel visits the spots of its block in, per Pixel Step (each spot's turn, row by row: ordered dither,
        // each next spot far from the ones before)
        private static readonly int[][] SpotTurns = { new[] { 0 }, new[] { 0, 2, 3, 1 }, new[] { 0, 7, 3, 6, 5, 2, 4, 1, 8 },
            new[] { 0, 8, 2, 10, 12, 4, 14, 6, 3, 11, 1, 9, 15, 7, 13, 5 } };

        // ("Move Traced Pixels") this frame's spot. Half-rate tracing takes the grid's pixels by checkerboard on the frame's
        // parity: the spot moves on every second frame then, so each grid pixel is traced on every spot.
        private static Vector2Int TracedSpot(int step, bool half, int frame)
        {
            if (step <= 1) return Vector2Int.zero;
            int turn = (half ? frame >> 1 : frame) % (step * step);
            int at = System.Array.IndexOf(SpotTurns[step - 1], turn);
            return new Vector2Int(at % step, at / step);
        }
        private static readonly int IdNoFarHold = Shader.PropertyToID("_GiRtNoFarHold");
        private static readonly int IdStabRef = Shader.PropertyToID("_GiRtStabRef"), IdStabHist = Shader.PropertyToID("_GiRtStabHist"),
            IdStab = Shader.PropertyToID("_GiRtStab");
        // "Voxel Light For New Pixels" (RTTEMPORAL): how many frames the voxel light counts as for a pixel with no history
        private static readonly int IdVoxNew = Shader.PropertyToID("_GiRtVoxNew");
        // "Instant Light Switches": the lights that just switched (GiLamps) and how the light round them is let go of - the
        // change in a pixel's light (a share of the brighter) that starts its history over, the frames it keeps then, the most a
        // kept ray sample stands for there
        private static readonly int IdSwitch = Shader.PropertyToID("_GiRtSwitch"), IdSwitchP = Shader.PropertyToID("_GiRtSwitchP");
        private const float SwitchChange = 0.5f, SwitchKeep = 2f, SwitchM = 2f;
        private RenderTexture _stereoOut;
        private static readonly int IdStereoSrc = Shader.PropertyToID("_GiRtStereoSrc"), IdOtherLight = Shader.PropertyToID("_GiRtOtherLight"),
            IdOtherGeoP = Shader.PropertyToID("_GiRtOtherGeoP"), IdOtherGeoN = Shader.PropertyToID("_GiRtOtherGeoN"),
            IdOtherW2V = Shader.PropertyToID("_GiRtOtherW2V"), IdOtherUV = Shader.PropertyToID("_GiRtOtherUV"),
            IdStereoVar = Shader.PropertyToID("_GiRtStereoVar"), IdStereo = Shader.PropertyToID("_GiRtStereo");
        private int _eye;
        private bool _stereo;
        // Asked once per texture: GetNativeTexturePtr waits on the render thread.
        private IntPtr _pRayO, _pRayD, _pRayV;
        private readonly IntPtr[] _pOut = new IntPtr[5];   // the hit, the second bounce, the two lamp picks, the cell read (the native side's outputs)
        private readonly float[] _lamps = new float[GiLamps.Max * 16];
        private int _w, _h, _step, _rays, _cur;
        private bool _lightSized;                // the light rays' buffers are at Pixel Step's size (else TokenGrid)
        private const int TokenGrid = 8;
        private const int HitBands = 6;          // pictures one above the other in the hit colours' texture, for each ray
        private const float RetryAfter = 10f;
        private float _retryAt;                  // textures that could not be made are tried again then: till then no ray tracing here
        private int _saidRays;
        private readonly float[] _c = new float[32];   // (the native side reads 32: kConst)
        // the last frame's camera (the denoiser finds where each surface point was on its picture)
        private bool _hasPrev, _wasDenoised, _wasStab, _lightRan;
        private Matrix4x4 _prevW2V;
        private Vector4 _prevUV;
        // VR (SPT-VR, MultiPass: each eye a render of its own, OnPreRender before each - as the VR mod's AO and jitter
        // use it): each eye traced, shaded and denoised as the flat screen is, with its own view, projection and position
        private bool _ambientZeroed, _saidVr, _saidVrOff;
        private const CameraEvent TraceEvt = CameraEvent.AfterLighting, LateEvt = CameraEvent.BeforeImageEffectsOpaque;   // (the view: see GiDebugView)
        // "Trace During Lighting": where the rays are made and the trace started. Not BeforeReflections: EFT puts its
        // water (and GPU Instancer its data) into the G-buffer there (AOSix's notes); by BeforeLighting it is whole.
        private const CameraEvent RaysEvt = CameraEvent.BeforeLighting;
        private static readonly int IdGrid = Shader.PropertyToID("_GiRtGrid"), IdParams = Shader.PropertyToID("_GiRtParams"),
            IdRayO = Shader.PropertyToID("_GiRtRayO"), IdRayD = Shader.PropertyToID("_GiRtRayD"), IdHit = Shader.PropertyToID("_GiRtHit"),
            IdRaw = Shader.PropertyToID("_GiRtRaw"), IdGeoP = Shader.PropertyToID("_GiRtGeoP"), IdGeoN = Shader.PropertyToID("_GiRtGeoN"),
            IdGeoPPrev = Shader.PropertyToID("_GiRtGeoPPrev"), IdGeoNPrev = Shader.PropertyToID("_GiRtGeoNPrev"), IdHist = Shader.PropertyToID("_GiRtHist"),
            IdHitD = Shader.PropertyToID("_GiRtHitD"), IdSrc = Shader.PropertyToID("_GiRtSrc"), IdBlur = Shader.PropertyToID("_GiRtBlur"),
            IdFastHist = Shader.PropertyToID("_GiRtFastHist"), IdMomHist = Shader.PropertyToID("_GiRtMomHist"), IdFastCur = Shader.PropertyToID("_GiRtFastCur"),
            IdMomCur = Shader.PropertyToID("_GiRtMomCur"), IdVar = Shader.PropertyToID("_GiRtVar"), IdRelax = Shader.PropertyToID("_GiRtRelax"),
            IdAtrous = Shader.PropertyToID("_GiRtAtrous"), IdWMax = Shader.PropertyToID("_GiRtWMax"), IdGuide = Shader.PropertyToID("_GiRtGuide"), IdViewDbg = Shader.PropertyToID("_GiRtViewDbg"), IdShadowG = Shader.PropertyToID("_GiRtShadowG"), IdEdge = Shader.PropertyToID("_GiRtEdge"),
            IdDen = Shader.PropertyToID("_GiRtDen"), IdPrevUV = Shader.PropertyToID("_GiRtPrevUV"), IdPrevW2V = Shader.PropertyToID("_GiRtPrevW2V"),
            IdLight = Shader.PropertyToID("_GiRtLight"), IdSunDir = Shader.PropertyToID("_GiSunDir"), IdCamPos = Shader.PropertyToID("_GiRtCamPos"),
            IdBounce = Shader.PropertyToID("_GiRtBounce"), IdPick = Shader.PropertyToID("_GiRtPick"), IdPick2 = Shader.PropertyToID("_GiRtPick2"), IdOpt = Shader.PropertyToID("_GiRtOpt"),
            IdCell = Shader.PropertyToID("_GiRtCell"), IdReuse = Shader.PropertyToID("_GiRtReuse"),
            IdResA = Shader.PropertyToID("_GiRtResA"), IdResB = Shader.PropertyToID("_GiRtResB"), IdResC = Shader.PropertyToID("_GiRtResC"),
            IdResD = Shader.PropertyToID("_GiRtResD"), IdResE = Shader.PropertyToID("_GiRtResE"),
            IdFast = Shader.PropertyToID("_GiRtFast"), IdAo = Shader.PropertyToID("_GiRtAo"), IdAoRaw = Shader.PropertyToID("_GiRtAoRaw"),
            IdAoHist = Shader.PropertyToID("_GiRtAoHist"), IdAoTex = Shader.PropertyToID("_GiRtAoTex"), IdRtLitFrame = Shader.PropertyToID("_GiRtLitFrame"),
            IdRtFrame = Shader.PropertyToID("_GiRtFrame"), IdSsrRayO = Shader.PropertyToID("_SsrRtRayO"), IdSsrRayD = Shader.PropertyToID("_SsrRtRayD"),
            IdSsrRayFrame = Shader.PropertyToID("_SsrRtRayFrame"), IdReflO = Shader.PropertyToID("_GiRtReflO"), IdReflD = Shader.PropertyToID("_GiRtReflD"),
            IdReflHit = Shader.PropertyToID("_GiRtReflHit"), IdReflPick = Shader.PropertyToID("_GiRtReflPick"), IdReflCell = Shader.PropertyToID("_GiRtReflCell"),
            IdRefl = Shader.PropertyToID("_GiRtRefl"), IdReflFrame = Shader.PropertyToID("_GiRtReflFrame"), IdReflBlend = Shader.PropertyToID("_GiRtReflBlend"),
            IdGlassOn = Shader.PropertyToID("_GiRtGlassOn"), IdSunTint = Shader.PropertyToID("_GiSunTint"), IdSunTintP = Shader.PropertyToID("_GiSunTintP"), IdSunTintQ = Shader.PropertyToID("_GiSunTintQ"),
            IdAlb = Shader.PropertyToID("_GiRtAlb"), IdReflAlb = Shader.PropertyToID("_GiRtReflAlb"), IdSunRaw = Shader.PropertyToID("_GiRtSunRaw"),
            IdSunHist = Shader.PropertyToID("_GiRtSunHist"), IdSunTex = Shader.PropertyToID("_GiRtSunTex"), IdSunP = Shader.PropertyToID("_GiRtSunP"),
            IdSunGrid = Shader.PropertyToID("_GiRtSunGrid"), IdSunPen = Shader.PropertyToID("_GiRtSunPen"), IdSunPenB = Shader.PropertyToID("_GiRtSunPenB"), IdSunHold = Shader.PropertyToID("_GiRtSunHold"), IdSunStart = Shader.PropertyToID("_GiRtSunStart"), IdGiSunDir = Shader.PropertyToID("_GiSunDir"), IdDebug = Shader.PropertyToID("_GiRtDebug"),
            IdLampHist = Shader.PropertyToID("_GiRtLampHist"), IdLampP = Shader.PropertyToID("_GiRtLampP"), IdLampVis = Shader.PropertyToID("_GiLampVis"),
            IdLampVisW2V = Shader.PropertyToID("_GiLampVisW2V"), IdLampVisUV = Shader.PropertyToID("_GiLampVisUV"), IdLampVisSize = Shader.PropertyToID("_GiLampVisSize"),
            IdSunSkipAway = Shader.PropertyToID("_GiRtSunSkipAway"), IdSunSave = Shader.PropertyToID("_GiRtSunSave"), IdClothRtSun = Shader.PropertyToID("_GiClothRtSun"),
            IdShDn = Shader.PropertyToID("_GiRtShDn"), IdLampM2Hist = Shader.PropertyToID("_GiRtLampM2Hist"), IdDnSrc = Shader.PropertyToID("_GiDnSrc"),
            IdDnM2 = Shader.PropertyToID("_GiDnM2"), IdDnP = Shader.PropertyToID("_GiDnP"), IdLampTop3 = Shader.PropertyToID("_GiRtLampTop3"),
            IdLampTotal = Shader.PropertyToID("_GiRtLampTotal"), IdLampRemap = Shader.PropertyToID("_GiLampRemap"), IdLampResP = Shader.PropertyToID("_GiRtLampResP"),
            IdLampResCur = Shader.PropertyToID("_GiRtLampResCur"), IdLampResHist = Shader.PropertyToID("_GiRtLampResHist"), IdLampInfo = Shader.PropertyToID("_GiRtLampInfoTex");

        private void Awake()
        {
            _cam = GetComponent<Camera>();
            UseEye(0);
        }

        private void OnDisable() => Detach();

        // the eye whose render comes next: its histories and last camera into the fields (0 = the left eye - and the
        // flat screen's - 1 the right)
        private void UseEye(int e)
        {
            _eye = e;
            EyeHist h = _eyes[e];
            _geoP = h.geoP; _geoN = h.geoN; _accum = h.accum; _fast = h.fast; _mom = h.mom; _stab = h.stab;
            _resA = h.resA; _resB = h.resB; _resC = h.resC; _resD = h.resD; _resE = h.resE;
            _cur = h.cur; _hasPrev = h.hasPrev; _wasDenoised = h.wasDenoised; _wasAlbView = h.wasAlbView; _wasStab = h.wasStab; _lightRan = h.lightRan;
            _prevW2V = h.prevW2V; _prevUV = h.prevUV;
        }

        // ... and what this eye's render leaves for its next one
        private void KeepEye()
        {
            EyeHist h = _eyes[_eye];
            h.cur = _cur; h.hasPrev = _hasPrev; h.wasDenoised = _wasDenoised; h.wasAlbView = _wasAlbView; h.wasStab = _wasStab; h.lightRan = _lightRan;
            h.prevW2V = _prevW2V; h.prevUV = _prevUV;
        }

        private void OnDestroy()
        {
            Detach();
            _cbTrace?.Release();
            _cbLate?.Release();
            _cbRays?.Release();
            _cbWait?.Release();
            _cbTrace = _cbLate = _cbRays = _cbWait = null;
            _cbSunBefore?.Release();
            _cbSunAfter?.Release();
            _cbSunBefore = _cbSunAfter = null;
            FreeTargets();
            if (_mat != null) Destroy(_mat);
            _mat = null;
        }

        // The sun light's command buffers come off after this camera's render (they are the light's, run for every camera).
        private void OnPostRender()
        {
            DetachSun();
            if (!Scope) GiSunFlicker.Read(_cam);
            // VR: GiCamera does not run there - the game's ambient was taken out for this eye's render here
            if (_ambientZeroed)
            {
                GameAmbient.Restore();
                GiObjectLight.End();
            }
            _ambientZeroed = false;
        }

        // The lamps' rays waited for before the lighting (this frame or the last)
        private static int _waitedAt = -10;
        internal static bool LampsWaited => Time.frameCount - _waitedAt <= 1;

        // GiCamera has just added its lookup at the rays' event: the wait for the rays after it
        internal void WaitLast()
        {
            if (!_traceOn) return;
            GiSlots.RemoveCommandBuffer(_cam, RaysEvt, _cbWait);
            GiSlots.AddCommandBuffer(_cam, RaysEvt, _cbWait);
        }

        private void DetachSun()
        {
            if (_sunLight != null)
            {
                if (_cbSunBefore != null) _sunLight.RemoveCommandBuffer(LightEvent.BeforeScreenspaceMask, _cbSunBefore);
                if (_cbSunAfter != null) _sunLight.RemoveCommandBuffer(LightEvent.AfterScreenspaceMask, _cbSunAfter);
            }
            _sunLight = null;
        }

        private void Detach()
        {
            DetachSun();
            if (_traceOn && _cam != null)
            {
                GiSlots.RemoveCommandBuffer(_cam, TraceEvt, _cbTrace);
                GiSlots.RemoveCommandBuffer(_cam, LateEvt, _cbLate);
                GiSlots.RemoveCommandBuffer(_cam, RaysEvt, _cbRays);
                GiSlots.RemoveCommandBuffer(_cam, RaysEvt, _cbWait);
                if (_cbGlassOff != null) GiSlots.RemoveCommandBuffer(_cam, GlassOffEvt, _cbGlassOff);
            }
            _traceOn = false;
            _hasPrev = false;
            foreach (EyeHist e in _eyes) e.hasPrev = false;
            if (!Scope) GiRt.Applying = GiRt.Tracing = false;   // frames were missed: what the history holds is no longer last frame's
        }

        private void FreeTargets()
        {
            foreach (RenderTexture rt in new[] { _rayO, _rayD, _rayV, _hit, _bounce, _pick, _pick2, _cell, _raw, _hitD, _blur, _final, _pre, _tmpLight, _var[0], _var[1] })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _rayO = _rayD = _rayV = _hit = _bounce = _pick = _pick2 = _cell = _raw = _hitD = _blur = _final = _pre = null;
            _tmpLight = _var[0] = _var[1] = null;
            foreach (EyeHist e in _eyes)
                foreach (RenderTexture[] pair in e.All)
                    for (int i = 0; i < 2; i++)
                    {
                        if (pair[i] != null) { pair[i].Release(); Destroy(pair[i]); }
                        pair[i] = null;
                    }
            foreach (EyeHist e in _eyes) { FreeFull(e); FreeGuide(e); }
            foreach (EyeHist e in _eyes)
            {
                if (e.light != null) { e.light.Release(); Destroy(e.light); }
                e.light = e.lightGeoP = e.lightGeoN = null;
                e.lightFrame = -10;
            }
            if (_stereoOut != null) { _stereoOut.Release(); Destroy(_stereoOut); }
            _stereoOut = null;
            FreeAo();
            FreeRefl();
            FreeSun();
            FreeLamp();
            if (_alb != null) { _alb.Release(); Destroy(_alb); }
            _alb = null;
            _pAlb = IntPtr.Zero;
            _pRayO = _pRayD = _pRayV = IntPtr.Zero;
            for (int i = 0; i < _pOut.Length; i++) _pOut[i] = IntPtr.Zero;
            for (int i = 0; i < _pOutScope.Length; i++) _pOutScope[i] = IntPtr.Zero;
        }

        private void FreeAo()
        {
            foreach (RenderTexture rt in new[] { _aoO, _aoN, _aoRaw, _aoFinal, _aoHist[0], _aoHist[1] })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _aoO = _aoN = _aoRaw = _aoFinal = _aoHist[0] = _aoHist[1] = null;
            _pAoO = _pAoN = _pAoRaw = IntPtr.Zero;
            _hadAo = false;
        }

        private void FreeRefl()
        {
            foreach (RenderTexture rt in new[] { _reflHit, _reflPick, _reflCell, _reflOut, _reflAlb })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _reflHit = _reflPick = _reflCell = _reflOut = _reflAlb = null;
            _reflSrcO = _reflSrcD = null;     // (ReflectSix's: not ours to free)
            _pReflO = _pReflD = _pReflHit = _pReflPick = _pReflCell = _pReflAlb = IntPtr.Zero;
            FreeReflRows();
        }

        private void FreeReflRows()
        {
            foreach (RenderTexture rt in new[] { _reflRowsO, _reflRowsD })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _reflRowsO = _reflRowsD = null;
            _pReflRowsO = _pReflRowsD = IntPtr.Zero;
            _reflTop = _reflTopW = 0;
            _reflSrcO = _reflSrcD = null;     // (the pointers handed over were ours: ReflectSix's are fetched again)
        }

        private void FreeLamp()
        {
            foreach (RenderTexture rt in new[] { _lampO, _lampHist[0], _lampHist[1], _lampM2[0], _lampM2[1], _lampDn[0], _lampDn[1],
                                                 _lampResCur, _lampInfo, _lampResHist[0], _lampResHist[1] })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _lampO = _lampHist[0] = _lampHist[1] = _lampM2[0] = _lampM2[1] = _lampDn[0] = _lampDn[1] = null;
            _lampResCur = _lampInfo = _lampResHist[0] = _lampResHist[1] = null;
            _hadLampRes = false;
            _pLampO = IntPtr.Zero;
            _hadLamp = false;
        }

        // the lamps' shadow rays, one per 2 x 2 of the picture (half floats: the only kind the D3D12 side can share), and
        // the per-pixel share of their light that gets through
        private bool EnsureLamp(int w, int h)
        {
            int sw = _shadowFull ? w : (w + 1) / 2, sh = _shadowFull || _shadowHalf ? h : (h + 1) / 2;
            if (Created(_lampO) && Created(_lampHist[0]) && Created(_lampHist[1]) && Created(_lampM2[0]) && Created(_lampM2[1])
                && _lampO.width == sw * 2 && _lampO.height == sh && _lampHist[0].width == w && _lampHist[0].height == h) return true;
            FreeLamp();
            // twice as wide: the left half the ray starts (RTLAMPRAYS), the right half the lamps RTLAMPSEL chose for them
            // (Reuse Lamp Choices) - one texture to the D3D12 side as before, no new hand-over
            _lampO = Target("TraceSixRT Lamp Ray Starts", sw * 2, sh, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++) _lampHist[i] = Target("TraceSixRT Lamp Shadow " + i, w, h, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++) _lampM2[i] = Target("TraceSixRT Lamp Shadow Moments " + i, w, h, RenderTextureFormat.RHalf);
            _pLampO = _lampO.GetNativeTexturePtr();
            return true;
        }

        // The lamps' ray-traced shadows: the bundle's two passes, and TraceSix's copy of the light pass in use with the
        // part that lays the share into the lamps' light (its V2)
        private bool LampsInView()
        {
            GiUnity.Planes(_cam.cullingMatrix, _viewPlanes);
            return GiLamps.AnyReaching(_viewPlanes, _cam.transform.position, LampViewMargin);
        }

        private bool LampsWanted() => GiConfig.RtDirectLamps.Value && !GiTest.RtNoDirectLamps && _passLampRays >= 0 && _passLampTemporal >= 0
                                      && GiAssets.LightVis && GiLightPass.Active;

        private void FreeSun()
        {
            foreach (RenderTexture rt in new[] { _sunO, _sunRaw, _sunHist[0], _sunHist[1], _sunDn[0], _sunDn[1], _sunTint })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _sunO = _sunRaw = _sunHist[0] = _sunHist[1] = _sunDn[0] = _sunDn[1] = _sunTint = null;
            _pSunO = _pSunRaw = _pSunTint = IntPtr.Zero;
            _hadSun = false;
        }

        // The sun shadow's textures: its rays and their shadow one per 2 x 2 of the picture, the accumulated shadow per pixel.
        private bool EnsureSun(int w, int h)
        {
            int sw = _shadowFull ? w : (w + 1) / 2, sh = _shadowFull || _shadowHalf ? h : (h + 1) / 2;
            bool ok = Created(_sunO) && Created(_sunRaw) && Created(_sunHist[0]) && Created(_sunHist[1]) && _sunO.width == sw && _sunO.height == sh
                      && _sunHist[0].width == w && _sunHist[0].height == h;
            if (ok) return true;
            FreeSun();
            _sunO = Target("TraceSixRT Sun Ray Starts", sw, sh, RenderTextureFormat.ARGBHalf);
            _sunRaw = Target("TraceSixRT Sun Traced", sw, sh, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++) _sunHist[i] = Target("TraceSixRT Sun Shadow " + i, w, h, RenderTextureFormat.ARGBHalf);
            _pSunO = _sunO.GetNativeTexturePtr();
            _pSunRaw = _sunRaw.GetNativeTexturePtr();
            return true;
        }

        // "Tinted Sunlight Through Glass": the colour along each sun ray (CSSun's GlassThrough, the sun rays' size), for the light
        // pass's sun (TraceSixLight SunTint). Wanted while see-through glass is in the ray-traced scene.
        private bool SunTintWanted() => GlassWanted() && !_cam.Stereo();   // (the sun's rays: flat screen only)
        // the glass in the scene with its colours (its tiles need the atlas), the setting on
        private static bool GlassWanted() => GiConfig.RtGlassSun.Value && !GiTest.RtNoGlassTint && GiRt.GlassParts > 0 && GiConfig.RtTextures.Value;

        private bool EnsureSunTint()
        {
            if (_sunO == null) return false;
            if (Created(_sunTint) && _sunTint.width == _sunO.width && _sunTint.height == _sunO.height) return true;
            if (_sunTint != null) { _sunTint.Release(); Destroy(_sunTint); }
            _sunTint = Target("TraceSixRT Sun Through Glass", _sunO.width, _sunO.height, RenderTextureFormat.ARGBHalf);
            _pSunTint = _sunTint != null ? _sunTint.GetNativeTexturePtr() : IntPtr.Zero;
            return _pSunTint != IntPtr.Zero;
        }

        // "Denoise Ray-Traced Shadows": RTSHADOWDN's two targets at the picture's size (made when first wanted)
        private static bool EnsureDn(RenderTexture[] pp, string name, int w, int h)
        {
            if (Created(pp[0]) && Created(pp[1]) && pp[0].width == w && pp[0].height == h) return true;
            for (int i = 0; i < 2; i++)
            {
                if (pp[i] != null) { pp[i].Release(); Destroy(pp[i]); }
                pp[i] = Target(name + " " + i, w, h, RenderTextureFormat.ARGBHalf);
            }
            return Created(pp[0]) && Created(pp[1]);
        }

        private bool ShadowDnWanted() => GiConfig.RtShadowDn.Value && !GiTest.RtNoShadowDn && _passShadowDn >= 0;

        // "Shadow Rays": Full = a sun and a lamp shadow ray per pixel, Half = every other pixel (a checkerboard that swaps every
        // frame, its rays packed in half the width), Quarter = one per 2 x 2 (SixBench's rows override it)
        private static bool ShadowRaysHalf() => GiTest.RtShadowRays < 0 && GiConfig.RtShadowRays.Value == RtShadowRaysMode.Half;
        private static bool ShadowRaysFull() => GiTest.RtShadowRays >= 0 ? GiTest.RtShadowRays == 1 : GiConfig.RtShadowRays.Value == RtShadowRaysMode.Full;

        // (0.24.115 / 0.24.155) The lamps' shadow rays (collected) into the share of the lamps' light that gets through, per pixel,
        // into b: the accumulation, ReSTIR DI's kept reservoirs, the denoiser; and that share with the camera it was made with,
        // for TraceSix's copy of the light pass. The state the next frame's rays pass reads is taken over by ApplyLampState.
        private void LampShare(CommandBuffer b, int w, int h, bool lampRes, Vector4 sunP, Matrix4x4 w2v, Matrix4x4 proj)
        {
            GiGpuTimer.Pass(b, b.name, "lamp shadows: choices kept, history");
            int lprev = _lampCur;
            _lampCur ^= 1;
            b.SetGlobalVector(IdSunP, sunP);
            b.SetGlobalVector(IdSunGrid, new Vector4(_sunO.width, _sunO.height, 0f, 0f));
            b.SetGlobalTexture(IdSunRaw, _sunRaw);
            b.SetGlobalVector(IdLampP, new Vector4(!_hasPrev || !_hadLamp ? 1f : 0f, Mathf.Max(LampHeldFrames, 0f), 0f, 0f));
            b.SetGlobalTexture(IdLampHist, _lampHist[lprev]);
            b.SetGlobalTexture(IdLampM2Hist, _lampM2[lprev]);
            bool ldn = ShadowDnWanted();
            b.SetGlobalFloat(IdShDn, ldn ? 1f : 0f);
            // ReSTIR DI: this frame's reservoirs kept for the next, each one's W zeroed where its lamp turned out blocked
            _pendHadRes = lampRes;
            _pendResIdx = -1;
            if (lampRes)
            {
                int rcur = _lampResIdx ^ 1;
                b.SetGlobalTexture(IdLampResCur, _lampResCur);
                b.SetRenderTarget(_lampResHist[rcur]);
                b.DrawProcedural(Matrix4x4.identity, _mat, _passLampResFin, MeshTopology.Triangles, 3);
                b.SetGlobalTexture(IdLampInfo, _lampInfo);
                _pendResIdx = rcur;
                _pendResP = new Vector2(sunP.x, sunP.y);
            }
            // which kind of lamp answer the kernel gave: 0 one random pick, 1 two + one of the rest (bit 8), 2 ReSTIR DI (bit 16)
            b.SetGlobalFloat(IdLampTop3, lampRes ? 2f : GiAssets.LampTop3 ? 1f : 0f);
            b.SetRenderTarget(GiMrt.Of(_lampHist[_lampCur], _lampM2[_lampCur]), _lampHist[_lampCur]);
            b.DrawProcedural(Matrix4x4.identity, _mat, _passLampTemporal, MeshTopology.Triangles, 3);
            // filtered for the light pass; the history stays as accumulated
            RenderTexture lampVis = _lampHist[_lampCur];
            if (ldn && EnsureDn(_lampDn, "TraceSixRT Lamp Shadow Denoised", w, h))
            {
                GiGpuTimer.Pass(b, b.name, "lamp shadows: filter");
                ShadowDn(b, _lampHist[_lampCur], _lampM2[_lampCur], _lampDn, true);
                lampVis = _lampDn[0];
            }
            b.SetGlobalTexture(IdLampVis, lampVis);
            b.SetGlobalMatrix(IdLampVisW2V, w2v);
            b.SetGlobalVector(IdLampVisUV, UVToView(proj));
            b.SetGlobalVector(IdLampVisSize, new Vector4(lampVis.width, lampVis.height, 0f, 0f));
            GiRt.LampVisFrame = Time.frameCount;
            GiRt.LampVisTex = lampVis;
            GiRt.LampVisW2V = w2v;
            GiRt.LampVisUV = UVToView(proj);
        }

        // ReSTIR DI's state for the next frame - after this frame's rays pass (OnPreRender) has read the last frame's
        private void ApplyLampState()
        {
            if (_pendResIdx >= 0) { _lampResIdx = _pendResIdx; _lampResP = _pendResP; }
            _hadLampRes = _pendHadRes;
            _pendResIdx = -1;
        }

        // "Reuse Lamp Choices": the bundle has the passes and the switch is on
        private bool LampRestirWanted() => GiConfig.RtLampReuse.Value && !GiTest.RtNoLampReuse && GiAssets.LampRestir
                                           && _passLampRis >= 0 && _passLampSel >= 0 && _passLampResFin >= 0;

        // Its textures at the traced grid's size: the reservoirs (32-bit: W spans orders of magnitude) and the lamps' choice
        private bool EnsureLampRes(int sw, int sh)
        {
            if (Created(_lampResCur) && Created(_lampInfo) && Created(_lampResHist[0]) && Created(_lampResHist[1])
                && _lampResCur.width == sw && _lampResCur.height == sh) return true;
            foreach (RenderTexture rt in new[] { _lampResCur, _lampInfo, _lampResHist[0], _lampResHist[1] })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _lampResCur = Target("TraceSixRT Lamp Reservoirs", sw, sh, RenderTextureFormat.ARGBFloat);
            _lampInfo = Target("TraceSixRT Lamp Choice", sw, sh, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++) _lampResHist[i] = Target("TraceSixRT Lamp Reservoirs Kept " + i, sw, sh, RenderTextureFormat.ARGBFloat);
            _hadLampRes = false;
            return Created(_lampResCur) && Created(_lampInfo) && Created(_lampResHist[0]) && Created(_lampResHist[1]);
        }

        // Three passes of RTSHADOWDN (steps 1, 2, 4 pixels): src (a temporal pass's output) -> pp[0] -> pp[1] -> pp[0]. m2: the
        // lamps' second moments (null: the sun's, in src's w); keepW: carry src's w through (the lamps' "some lamp lights it").
        private void ShadowDn(CommandBuffer b, RenderTexture src, RenderTexture m2, RenderTexture[] pp, bool keepW)
        {
            if (m2 != null) b.SetGlobalTexture(IdDnM2, m2);
            RenderTexture from = src;
            for (int i = 0; i < 3; i++)
            {
                RenderTexture to = pp[i == 1 ? 1 : 0];
                b.SetGlobalTexture(IdDnSrc, from);
                b.SetGlobalVector(IdDnP, new Vector4(1 << i, i == 0 ? 1f : 0f, m2 == null ? 1f : 0f, keepW ? 1f : 0f));
                b.SetRenderTarget(to);
                b.DrawProcedural(Matrix4x4.identity, _mat, _passShadowDn, MeshTopology.Triangles, 3);
                from = to;
            }
        }


        // ReflectSix's ray textures (their native pointers asked once per texture) and ours for their ends, at their size.
        // o / d: ReflectSix's rays this frame (null: none); gw x gh: the game glass's (0: none) - then the rays handed over are ours
        private bool EnsureRefl(RenderTexture o, RenderTexture d, int gw, int gh)
        {
            int w, h;
            if (gw <= 0)
            {
                if (_reflRowsO != null) FreeReflRows();
                if (o == null) return false;
                if (o != _reflSrcO) { _reflSrcO = o; _pReflO = o.GetNativeTexturePtr(); }
                if (d != _reflSrcD) { _reflSrcD = d; _pReflD = d.GetNativeTexturePtr(); }
                w = o.width;
                h = o.height;
            }
            else
            {
                bool keep = _reflNoSsr < ReflKeep && Created(_reflRowsO);
                int tw = o != null ? o.width : keep ? _reflTopW : 0, th = o != null ? o.height : keep ? _reflTop : 0;
                w = Mathf.Max(tw, gw);
                h = th + gh;
                if (!Created(_reflRowsO) || !Created(_reflRowsD) || _reflRowsO.width != w || _reflRowsO.height != h || _reflTop != th)
                {
                    FreeReflRows();
                    _reflRowsO = Target("TraceSixRT Reflection Ray Starts", w, h, RenderTextureFormat.ARGBHalf);
                    _reflRowsD = Target("TraceSixRT Reflection Ray Directions", w, h, RenderTextureFormat.ARGBHalf);
                    if (!Created(_reflRowsO) || !Created(_reflRowsD)) { FreeReflRows(); return false; }
                    _pReflRowsO = _reflRowsO.GetNativeTexturePtr();
                    _pReflRowsD = _reflRowsD.GetNativeTexturePtr();
                    _reflTop = th;
                    _reflTopW = tw;
                }
                _pReflO = _pReflRowsO;
                _pReflD = _pReflRowsD;
            }
            bool ok = Created(_reflHit) && Created(_reflPick) && Created(_reflCell) && Created(_reflOut) && Created(_reflAlb) && _reflHit.width == w && _reflHit.height == h;
            if (ok) return true;
            foreach (RenderTexture rt in new[] { _reflHit, _reflPick, _reflCell, _reflOut, _reflAlb })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _reflHit = Target("TraceSixRT Reflection Ends", w, h, RenderTextureFormat.ARGBHalf);
            _reflPick = Target("TraceSixRT Reflection Lamps", w, h, RenderTextureFormat.ARGBHalf);
            _reflCell = Target("TraceSixRT Reflection Cells", w, h, RenderTextureFormat.ARGBHalf);
            _reflOut = Target("TraceSixRT Reflections", w, h, RenderTextureFormat.ARGBHalf);
            _reflAlb = Target("TraceSixRT Reflection Colours", w, h * 2, RenderTextureFormat.ARGB32);   // the lower half: the glow
            _pReflAlb = _reflAlb.GetNativeTexturePtr();
            _pReflHit = _reflHit.GetNativeTexturePtr();
            _pReflPick = _reflPick.GetNativeTexturePtr();
            _pReflCell = _reflCell.GetNativeTexturePtr();
            return true;
        }

        // The ray-traced AO's textures at the picture's size (made on first use, again when the size changes).
        private bool EnsureAo(int w, int h)
        {
            bool ok = Created(_aoO) && Created(_aoN) && Created(_aoRaw) && Created(_aoFinal) && Created(_aoHist[0]) && Created(_aoHist[1])
                      && _aoO.width == w && _aoO.height == h;
            if (ok) return true;
            FreeAo();
            _aoO = Target("TraceSixRT AO Ray Starts", w, h, RenderTextureFormat.ARGBHalf);
            _aoN = Target("TraceSixRT AO Normals", w, h, RenderTextureFormat.ARGBHalf);
            _aoRaw = Target("TraceSixRT AO Traced", w, h, RenderTextureFormat.ARGBHalf);
            _aoFinal = Target("TraceSixRT AO", w, h, RenderTextureFormat.RHalf);
            for (int i = 0; i < 2; i++) _aoHist[i] = Target("TraceSixRT AO Accumulated " + i, w, h, RenderTextureFormat.ARGBHalf);
            _pAoO = _aoO.GetNativeTexturePtr();
            _pAoN = _aoN.GetNativeTexturePtr();
            _pAoRaw = _aoRaw.GetNativeTexturePtr();
            return true;
        }

        internal static RenderTexture Target(string name, int w, int h, RenderTextureFormat f)
        {
            var rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear)
                { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            rt.Create();
            return rt;
        }

        internal static bool Created(RenderTexture rt) => rt != null && rt.IsCreated();

        private bool AllCreated()
        {
            foreach (RenderTexture rt in new[] { _rayO, _rayD, _rayV, _hit, _bounce, _pick, _pick2, _cell, _raw, _hitD, _blur, _final, _pre, _tmpLight, _var[0], _var[1], _alb })
                if (!Created(rt)) return false;
            for (int e = 0; e < (_stereo ? 2 : 1); e++)
                foreach (RenderTexture[] pair in _eyes[e].All)
                    if (!Created(pair[0]) || !Created(pair[1])) return false;
            return true;
        }

        // ("Steady Edges") this eye's picture-size light history (made on first use, again when the size changes)
        private bool EnsureFull(EyeHist e, int w, int h)
        {
            if (Created(e.full[0]) && Created(e.full[1]) && Created(e.fullD[0]) && Created(e.fullD[1]) && e.full[0].width == w && e.full[0].height == h)
                return true;
            FreeFull(e);
            string tag = _stereo ? (e == _eyes[1] ? " (right)" : " (left)") : "";
            for (int i = 0; i < 2; i++)
            {
                e.full[i] = Target("TraceSixRT Picture Light " + i + tag, w, h, RenderTextureFormat.ARGBHalf);
                e.fullD[i] = Target("TraceSixRT Picture Depth " + i + tag, w, h, RenderTextureFormat.RGHalf);   // (g: own light kept)
            }
            return true;
        }

        private static void FreeFull(EyeHist e)
        {
            for (int i = 0; i < 2; i++)
            {
                if (e.full[i] != null) { e.full[i].Release(); Destroy(e.full[i]); }
                if (e.fullD[i] != null) { e.fullD[i].Release(); Destroy(e.fullD[i]); }
                e.full[i] = e.fullD[i] = null;
            }
            e.fullWas = false;
        }

        // ("Guided Light Rays") this eye's maps, whole tiles over the grid (made on first use, empty; again when the grid changes)
        private static void EnsureGuide(EyeHist e, int gw, int gh)
        {
            int w = (gw + GuideTile - 1) / GuideTile * GuideTile, h = (gh + GuideTile - 1) / GuideTile * GuideTile;
            if (Created(e.guide[0]) && Created(e.guide[1]) && e.guide[0].width == w && e.guide[0].height == h) return;
            FreeGuide(e);
            RenderTexture was = RenderTexture.active;
            for (int i = 0; i < 2; i++)
            {
                e.guide[i] = Target("TraceSixRT Light Directions " + i, w, h, RenderTextureFormat.RGFloat);
                RenderTexture.active = e.guide[i];
                GL.Clear(false, true, Color.clear);
            }
            RenderTexture.active = was;
        }

        private static void FreeGuide(EyeHist e)
        {
            for (int i = 0; i < 2; i++)
            {
                if (e.guide[i] != null) { e.guide[i].Release(); Destroy(e.guide[i]); }
                e.guide[i] = null;
            }
        }

        // the stereo blend's textures at the traced grid's size: the shared output, and this eye's kept light
        private bool EnsureStereo(EyeHist me, int gw, int gh)
        {
            if (!Created(_stereoOut) || _stereoOut.width != gw || _stereoOut.height != gh)
            {
                if (_stereoOut != null) { _stereoOut.Release(); Destroy(_stereoOut); }
                _stereoOut = Target("TraceSixRT Stereo Blended Light", gw, gh, RenderTextureFormat.ARGBHalf);
            }
            if (!Created(me.light) || me.light.width != gw || me.light.height != gh)
            {
                if (me.light != null) { me.light.Release(); Destroy(me.light); }
                me.light = Target("TraceSixRT Eye Light " + (me == _eyes[0] ? "(left)" : "(right)"), gw, gh, RenderTextureFormat.ARGBHalf);
                me.lightFrame = -10;
            }
            return Created(_stereoOut) && Created(me.light);
        }

        // GiCamera's _GiUVToView for a projection: view.xy = (uv * xy + zw) * depth.
        internal static Vector4 UVToView(Matrix4x4 p) => new Vector4(2f / p.m00, 2f / p.m11, (p.m02 - 1f) / p.m00, (p.m12 - 1f) / p.m11);

        // The rays' ends are lit from the light volumes: the indirect light must be running on this camera.
        // a stereo camera too, with GiConfig.RtVr (fixed off)
        private bool RtOn() => Scope ? ScopeLightOn()
                               : Time.unscaledTime >= _retryAt && GiConfig.RtTest.Value && !GiTest.RtOff && GiRt.Ready && GiConfig.On && GiProbes.Ready && GiAssets.Probes != null
                                 && (!_cam.Stereo() || GiConfig.VrSupport.Value && GiConfig.RtVr.Value) && _cam.allowHDR && _cam.actualRenderingPath == RenderingPath.DeferredShading;

        // "Ray-Traced Light In Scopes": the scope's rays light its picture this frame - only while the main picture is lit by
        // rays (GiRt.Applying; never in VR) and the scope has its light pass (Indirect Light In Scopes). The scope's GiCamera asks the
        // same in the same frame, and leaves its own last pass out then.
        internal bool ScopeLightOn() =>
            Scope && isActiveAndEnabled && !_scopeBroken && Time.unscaledTime >= _retryAt && _cam != null && GiConfig.RtLightScopes.Value && GiConfig.Scopes.Value && GiRt.Applying
            && GiConfig.RtTest.Value && !GiTest.RtOff && !GiTest.RtLate && !GiTest.RtNoTrace && GiRt.Ready && GiRt.PictureRays && GiConfig.On
            && GiProbes.Ready && GiAssets.Probes != null && !_cam.Stereo() && _cam.allowHDR && _cam.actualRenderingPath == RenderingPath.DeferredShading;

        // "Ray-Traced Sun Shadows": Unity takes a light's command buffers when it culls - EFT's ContactShadows puts
        // its own on in OnPreCull and takes them off in OnPreRender for that reason. Put on in OnPreRender
        // they are never taken: the sun rays are traced and nothing collects them. So the sun's two buffers are made
        // and put on the light here (OnPreRender takes them off, and gives the trace what was decided here).
        private void OnPreCull()
        {
            _sunFrame = false;
            _lampFrame = false;
            _lampEarly = false;
            _lampIdle = false;
            if (Scope) return;   // (the scope's sun and lamp shadow rays: GiRtScope)
            if (_mat == null || _passSunRays < 0 || _passSunTemporal < 0 || _passSunApply < 0 || !RtOn())
            {
                GiSunWorld.Missed("the ray tracing is not running this frame");
                return;
            }
            // VR: the light only for now - the sun's and the lamps' rays (their masks, their histories per eye) are
            // flat screen only; the game's own shadows stay
            if (_cam.Stereo())
            {
                GiSunWorld.Missed("VR: the sun's rays are flat screen only for now");
                return;
            }
            GiRtDynamic.SetHandsMotion();   // before both shadows' histories (the lamps' in the rays' buffer, the sun's at its mask)
            Light sunL = GiProbes.Sun;
            int w = _cam.pixelWidth, h = _cam.pixelHeight;
            _shadowFull = ShadowRaysFull();
            _shadowHalf = ShadowRaysHalf();
            bool sunOn = GiConfig.RtSunShadows.Value && !GiTest.RtNoSun && !GiTest.RtLate && !GiRaid.NoSunMap
                       && sunL != null && sunL.isActiveAndEnabled && sunL.shadows != LightShadows.None
                       && Shader.GetGlobalVector(IdGiSunDir).w > 0.5f && EnsureSun(w, h);
            // why not, for RayTracedWorld's log when it gives the game its shadows back
            if (!sunOn)
                GiSunWorld.Missed(!GiConfig.RtSunShadows.Value ? "Ray-Traced Sun Shadows is off"
                    : GiTest.RtNoSun ? "SixBench switched the sun's rays off"
                    : GiTest.RtLate ? "SixBench traces after the lighting"
                    : GiRaid.NoSunMap ? "this map never has ray-traced sun shadows (Factory, the Lab, the Labyrinth)"
                    : sunL == null ? "no sun light found"
                    : !sunL.isActiveAndEnabled ? "the sun light is switched off"
                    : sunL.shadows == LightShadows.None ? "the game gave the sun light no shadows"
                    : Shader.GetGlobalVector(IdGiSunDir).w <= 0.5f ? "the sun is down or lights nothing"
                    : "its textures could not be made");
            // the lamps' shadow rays go through the sun's (its textures, its pixel of each 2 x 2, its D3D12 kernel) - at
            // night too, with the sun's part off
            bool lampWant = LampsWanted();
            _lampIdle = lampWant && SkipLampsOutOfView && !LampsInView();
            bool lampOn = lampWant && !_lampIdle && EnsureSun(w, h) && EnsureLamp(w, h);
            if (_lampIdle)
            {
                GiRt.LampIdleFrame = Time.frameCount;
                if (!_saidIdle)
                {
                    _saidIdle = true;
                    Plugin.LogDetail("[TraceSix] Ray-traced lamp shadows: no lit lamp reaches the view - their rays skipped until one does.");
                }
            }
            // (back from a skip: this frame's share is made before the lighting, so the lamps take it at once)
            else if (lampOn && !GiTest.RtLate && !GiTest.RtNoTrace) GiLightPass.ShareThisFrame();
            if (!sunOn && !lampOn) return;
            int slot = Time.frameCount & 3, sunPhase = Time.frameCount & 3;   // (OnPreRender's slot: the same frame)
            _sunP = new Vector4((sunPhase == 1 || sunPhase == 2) ? 1f : 0f, (sunPhase == 1 || sunPhase == 3) ? 1f : 0f, (!_hasPrev || !_hadSun) ? 1f : 0f,
                                _shadowFull ? 1f : _shadowHalf ? 2f + (Time.frameCount & 1) : 0f);
            _lampFrame = lampOn;
            if (!sunOn) return;
            int prev = _sunCur;
            _sunCur ^= 1;
            // Before the sun's shadow mask is drawn (the game has drawn its shadow maps meanwhile, the sun rays traced
            // beside that), D3D11 collects it (24 + slot) and RTSUNTEMPORAL accumulates it per pixel; after the mask is
            // drawn, RTSUNAPPLY puts it in (the darker of the two) - and into EFT's distant-shadow mask when it has one.
            if (_cbSunBefore == null) _cbSunBefore = new CommandBuffer { name = "TraceSix RT Sun Collect" };
            if (_cbSunAfter == null) _cbSunAfter = new CommandBuffer { name = "TraceSix RT Sun Into The Mask" };
            CommandBuffer sb = _cbSunBefore, sa = _cbSunAfter;
            sb.Clear();
            if (!GiTest.RtNoTrace) sb.IssuePluginEvent(GiRt.Func, 24 + slot);
            sb.SetGlobalVector(IdSunP, _sunP);
            sb.SetGlobalVector(IdSunGrid, new Vector4(_sunO.width, _sunO.height, 0f, 0f));
            sb.SetGlobalTexture(IdSunRaw, _sunRaw);
            sb.SetGlobalTexture(IdSunStart, _sunO);   // (RTSUNTEMPORAL: an answer that isn't to these starts)
            sb.SetGlobalTexture(IdSunHist, _sunHist[prev]);
            // the glass's colour for the light pass's sun (reset after the lighting: the scope's light pass reads none of it)
            _tintFrame = SunTintWanted() && EnsureSunTint();
            if (_tintFrame) sb.SetGlobalTexture(IdSunTint, _sunTint);
            sb.SetGlobalVector(IdSunTintP, new Vector4(_tintFrame ? 1f : 0f, _shadowFull ? 1f : _shadowHalf ? 3f : 2f, Mathf.Clamp01(GiConfig.GlassTint.Value),
                                                    Mathf.Clamp01(GiConfig.GlassAlpha.Value)));
            sb.SetGlobalVector(IdSunTintQ, new Vector4(Mathf.Max(GiTest.GlassSunDeepen, 0f), Mathf.Clamp01(GiTest.GlassSunDarkest),
                                                      Mathf.Max(GiTest.GlassSunGather, 1f), 0f));
            if (_shadowFull || _shadowHalf)
            {
                // Full's and Half's penumbra filter (RTSUNTEMPORAL's FullRes): a pixel's size per metre of depth = the picture's height at
                // 1 m / its height in pixels
                Matrix4x4 pj = _cam.projectionMatrix;
                sb.SetGlobalVector(IdSunPen, new Vector4(Mathf.Tan(Mathf.Clamp(GiConfig.RtSunSoft.Value, 0f, 3f) * Mathf.Deg2Rad), 2f / pj.m11 / h,
                                                         Mathf.Max(SunPenumbraMaxBlur, 1f), Mathf.Max(SunHeldFrames, 1f)));
                sb.SetGlobalVector(IdSunPenB, new Vector4(Mathf.Max(SunPenumbraScale, 0f), Mathf.Max(SunBlockerSearch, 1f), Mathf.Max(SunHeldClamp, 0f),
                                                          Time.frameCount & 1023));
            }
            sb.SetGlobalFloat(IdSunHold, Mathf.Clamp(SunHoldFrames, 0f, 20f));
            bool dn = ShadowDnWanted();
            sb.SetGlobalFloat(IdShDn, dn ? 1f : 0f);
            GiRtDynamic.SetShadowMotion(sb);
            sb.SetRenderTarget(_sunHist[_sunCur]);
            sb.DrawProcedural(Matrix4x4.identity, _mat, _passSunTemporal, MeshTopology.Triangles, 3);
            // filtered for the mask; the history stays as accumulated. Full: its own filter is in RTSUNTEMPORAL
            if (dn && !_shadowFull && !_shadowHalf && EnsureDn(_sunDn, "TraceSixRT Sun Shadow Denoised", w, h))
            {
                ShadowDn(sb, _sunHist[_sunCur], null, _sunDn, false);
                sb.SetGlobalTexture(IdSunTex, _sunDn[0]);
            }
            else sb.SetGlobalTexture(IdSunTex, _sunHist[_sunCur]);
            bool watch = GiSunFlicker.On;
            if (watch) GiSunFlicker.TakeRays(sb, _sunO, _sunRaw, w, h);
            sa.Clear();
            GiSunWorld.Want(true);   // (the sun's buffers go on: they replace the game's shadow of the map)
            // GiCloth's glow reads this render's ray-traced sun shadow (GiCloth.SunRays gave the cloth its rays); its own buffer
            // clears the switch after
            sa.SetGlobalFloat(IdClothRtSun, 1f);
            sa.DrawProcedural(Matrix4x4.identity, _mat, _passSunApply, MeshTopology.Triangles, 3);   // (into the mask: the active target)
            if (watch) GiSunFlicker.TakeMask(sa);
#if SPT41
            RenderTexture far = DistantMask(w, h);
            if (far != null)
            {
                sa.SetRenderTarget(far);
                // (EFT draws its distant shadow from a list of the map's meshes made once, so switching their shadows off leaves
                // it - its part goes, the rays' takes it over)
                sa.ClearRenderTarget(false, true, Color.white);
                sa.DrawProcedural(Matrix4x4.identity, _mat, _passSunApply, MeshTopology.Triangles, 3);
            }
#else
            var far = GiSunWorld.NoFarShadow(_cam, sb, sa);
#endif
            DetachSun();
            sunL.AddCommandBuffer(LightEvent.BeforeScreenspaceMask, sb);
            sunL.AddCommandBuffer(LightEvent.AfterScreenspaceMask, sa);
            _sunLight = sunL;
            _sunFrame = true;
            GiSunWorld.KeepMaskFor(_cam);   // (else a view with nothing else casting gets no shadow mask)
            if (!_saidSun)
            {
                _saidSun = true;
                Plugin.LogDetail("[TraceSix] Ray tracing: sun shadows ray-traced (" + _sunO.width + "x" + _sunO.height + " rays, " + (_shadowFull ? "one per pixel" : _shadowHalf ? "every other pixel" : "one per 2 x 2") + ") into the shadow mask of '" + sunL.name + "'"
                    + (far != null ? GameValues.FarShadowTaken : GameValues.FarShadowNone) + ", put on the light at culling.");
            }
        }

        private void OnPreRender()
        {
            bool on = RtOn();
            if (on && _mat == null)
            {
                _mat = GiSkyAmbient.NewProbesMaterial();
                _passRays = _mat.FindPass("RTRAYS");
                _passShade = _mat.FindPass("RTSHADE");
                _passTemporal = _mat.FindPass("RTTEMPORAL");
                _passBlur = _mat.FindPass("RTBLUR");
                _passClamp = _mat.FindPass("RTHISTCLAMP");   // ("Variance-Guided Denoising": without them, the earlier denoiser)
                _passAtrous = _mat.FindPass("RTATROUS");
                _passView = _mat.FindPass("RTVIEW");
                _passApply = _mat.FindPass("RTAPPLY");
                _passOpen = _mat.FindPass("CELLOPEN");   // ("Cell Reads Check Visibility": without it, not checked)
                _passAoRays = _mat.FindPass("RTAORAYS");   // ("Ambient Occlusion" = RayTraced: without them, not traced)
                _passAoTemporal = _mat.FindPass("RTAOTEMPORAL");
                _passAoBlur = _mat.FindPass("RTAOBLUR");
                _passReflShade = _mat.FindPass("RTREFLSHADE");   // (ReflectSix's off-screen reflections: without it, none)
                _passSunRays = _mat.FindPass("RTSUNRAYS");         // ("Ray-Traced Sun Shadows": without them, none)
                _passSunTemporal = _mat.FindPass("RTSUNTEMPORAL");
                _passSunApply = _mat.FindPass("RTSUNAPPLY");
                _passShadowDn = _mat.FindPass("RTSHADOWDN");      // ("Denoise Ray-Traced Shadows": without it, the shadows as accumulated)
                _passLampRis = _mat.FindPass("RTLAMPRIS");        // ("Reuse Lamp Choices": without these, the kernel picks the rest itself)
                _passLampSel = _mat.FindPass("RTLAMPSEL");
                _passLampResFin = _mat.FindPass("RTLAMPRESFIN");
                _passLampRays = _mat.FindPass("RTLAMPRAYS");       // ("Ray-Traced Direct Lamp Shadows": without them, none)
                _passLampTemporal = _mat.FindPass("RTLAMPTEMPORAL");
                _passPanelRays = _mat.FindPass("RTPANRAYS");       // ("Ray-Traced Panel Shadows": without them, none)
                _passPanelTemporal = _mat.FindPass("RTPANTEMPORAL");
                _passPre = _mat.FindPass("RTPREBLUR");
                _passGuideKeep = _mat.FindPass("RTGUIDEKEEP");
                _passGuideAdd = _mat.FindPass("RTGUIDEADD");
                _passStab = _mat.FindPass("RTSTABILIZE");
                _passStereo = _mat.FindPass("RTSTEREO");
                _passFull = _mat.FindPass("RTFULLHIST");          // ("Stereo Blend In VR": without it, each eye's own light)
                _mat.SetFloat("_GiSkyTest", 5f);   // (RTAPPLY, as GiCamera's last pass: not the sky's pixels)
                if (_passRays < 0 || _passShade < 0 || _passTemporal < 0 || _passBlur < 0 || _passView < 0 || _passApply < 0)
                {
                    _scopeBroken = Scope;
                    Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: the tracesix bundle lacks one of its passes (RTRAYS / RTSHADE / RTTEMPORAL / RTBLUR / RTVIEW / RTAPPLY). Rebuild the bundle.");
                }
            }
            if (_cam.Stereo() && !on && !_saidVrOff && GiConfig.VrSupport.Value && GiConfig.RtVr.Value && GiConfig.RtTest.Value && GiRt.Ready)
            {
                _saidVrOff = true;
                Plugin.MyLog.LogWarning("[TraceSix] Ray tracing in VR: not on the VR camera '" + _cam.name + "' - HDR " + _cam.allowHDR + ", rendering path "
                    + _cam.actualRenderingPath + " (needs HDR, DeferredShading), the light volumes " + (GiProbes.Ready ? "up" : "not up") + ".");
            }
            if (!on || _passRays < 0 || _passShade < 0 || _passTemporal < 0 || _passBlur < 0 || _passView < 0 || _passApply < 0)
            {
                Detach();
                return;
            }
            // the light's and its AO's histories take your hands' motion too (once a frame: OnPreCull's call, which in VR
            // stops before it, or this one)
            if (!Scope) GiRtDynamic.SetHandsMotion();
            // (the scope: a gap longer than ScopeSix's skipped frames (up to 2) - its camera switched off between aims - and its
            // history starts over)
            if (Scope && Time.frameCount - _scopeLastFrame > 4) Detach();
            if (Scope)
            {
                _scopeLastFrame = Time.frameCount;
                _scopeDrawn++;
            }
            // VR: this eye's histories in
            bool stereo = _cam.Stereo();
            var eye = _cam.stereoActiveEye == Camera.MonoOrStereoscopicEye.Right ? Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left;
            int eyeIdx = stereo && eye == Camera.StereoscopicEye.Right ? 1 : 0;
            UseEye(eyeIdx);
            // For ReflectSix: the rays run on this camera this frame - it makes its off-screen reflection rays for them
            // (flat screen only: in VR it keeps its voxel march)
            if (!stereo && !Scope) Shader.SetGlobalFloat(IdRtFrame, Time.frameCount);
            // The light rays only while something shows them: with RT Global Illumination off (and no debug view) the
            // picture is the voxel light's, and they were traced, lit and denoised for nothing. The sun's, the lamps', the
            // reflections' and the extra sets' rays run without them (c[29] + 128: the D3D12 side skips CSMain). Their buffers
            // are then a token size: at Pixel Step's size they held 100+ MB (and their D3D12 copies) for nothing.
            RtViewMode view = Scope ? RtViewMode.Off : GiConfig.RtView.Value;   // (no debug views in a scope)
            bool apply = Scope || GiConfig.RtApply.Value;
            bool lightRays = apply || view != RtViewMode.Off;
            int w = _cam.pixelWidth, h = _cam.pixelHeight;
            int step = lightRays ? Mathf.Clamp(Scope ? GiConfig.RtScopeStep.Value : GiConfig.RtStep.Value, 1, 4) : 1;
            int rays = !lightRays ? 1 : GiTest.RtRays > 0 ? GiTest.RtRays : Mathf.Clamp(GiConfig.RtRays.Value, 1, 16);   // (GiTest: SixBench's detail run)
            // (the hit colours' texture is the tallest: no more rays than fit it)
            int tallest = SystemInfo.maxTextureSize / HitBands;
            while (lightRays && (h + step - 1) / step > tallest) step++;
            int gw = lightRays ? (w + step - 1) / step : TokenGrid, gh = lightRays ? (h + step - 1) / step : TokenGrid;
            int asked = rays;
            rays = Mathf.Min(rays, Mathf.Max(tallest / gh, 1));
            if (rays < asked && _saidRays != rays)
            {
                _saidRays = rays;
                Plugin.MyLog.LogInfo("[TraceSix] Ray tracing: Rays Per Pixel " + asked + " is more than fits a texture with " + gw + "x" + gh + " pixels traced: " + rays + " traced.");
            }
            if (!AllCreated() || w != _w || h != _h || step != _step || rays != _rays || stereo != _stereo || lightRays != _lightSized)
            {
                _lightSized = lightRays;
                _stereo = stereo;
                Detach();   // the buffers name the textures: made anew below
                FreeTargets();
                _rayO = Target("TraceSixRT Ray Starts", gw, gh * rays, RenderTextureFormat.ARGBHalf);   // camera-relative: 32-bit RGBA will not share with D3D12
                _rayD = Target("TraceSixRT Ray Directions", gw, gh * rays, RenderTextureFormat.ARGBHalf);
                _rayV = Target("TraceSixRT Reuse Ray Ends", gw, gh * rays, RenderTextureFormat.ARGBHalf);
                _hit = Target("TraceSixRT Ray Ends", gw, gh * rays, RenderTextureFormat.ARGBHalf);
                _bounce = Target("TraceSixRT Second Bounce", gw, gh * rays, RenderTextureFormat.ARGBHalf);
                _pick = Target("TraceSixRT Lamp Picks", gw, gh * rays, RenderTextureFormat.ARGBHalf);
                _pick2 = Target("TraceSixRT Second Lamp Picks", gw, gh * rays, RenderTextureFormat.ARGBHalf);
                _cell = Target("TraceSixRT Cell Reads", gw, gh * rays, RenderTextureFormat.ARGBHalf);
                // the second band: the hits' glow; bands 2 - 5: the glass on the rays' ways (TraceSixProbes RtGlassAt)
                _alb = Target("TraceSixRT Hit Colours", gw, gh * rays * HitBands, RenderTextureFormat.ARGB32);
                _raw = Target("TraceSixRT Raw Light", gw, gh, RenderTextureFormat.ARGBHalf);
                _hitD = Target("TraceSixRT Ray Lengths", gw, gh, RenderTextureFormat.RHalf);
                _blur = Target("TraceSixRT Blurred Once", gw, gh, RenderTextureFormat.ARGBHalf);
                _final = Target("TraceSixRT Light", gw, gh, RenderTextureFormat.ARGBHalf);
                _pre = Target("TraceSixRT Pre-Blurred Light", gw, gh, RenderTextureFormat.ARGBHalf);   // "Pre-Blur"
                _tmpLight = Target("TraceSixRT Accumulated Unclamped", gw, gh, RenderTextureFormat.ARGBHalf);
                for (int i = 0; i < 2; i++) _var[i] = Target("TraceSixRT Variance " + i, gw, gh, RenderTextureFormat.RHalf);
                // the histories: each eye's in VR
                for (int e = 0; e < (stereo ? 2 : 1); e++)
                {
                    EyeHist eh = _eyes[e];
                    string tag = stereo ? (e == 0 ? " (left)" : " (right)") : "";
                    for (int i = 0; i < 2; i++)
                    {
                        eh.geoP[i] = Target("TraceSixRT Surface Points " + i + tag, gw, gh, RenderTextureFormat.ARGBFloat);
                        eh.geoN[i] = Target("TraceSixRT Surface Facings " + i + tag, gw, gh, RenderTextureFormat.ARGBHalf);
                        eh.accum[i] = Target("TraceSixRT Accumulated " + i + tag, gw, gh, RenderTextureFormat.ARGBHalf);
                        eh.fast[i] = Target("TraceSixRT Fast History " + i + tag, gw, gh, RenderTextureFormat.ARGBHalf);
                        eh.mom[i] = Target("TraceSixRT Moments " + i + tag, gw, gh, RenderTextureFormat.ARGBHalf);
                        eh.resA[i] = Target("TraceSixRT Kept Sample Points " + i + tag, gw, gh, RenderTextureFormat.ARGBFloat);
                        eh.resB[i] = Target("TraceSixRT Kept Sample Light " + i + tag, gw, gh, RenderTextureFormat.ARGBHalf);
                        eh.resC[i] = Target("TraceSixRT Kept Sample Facings " + i + tag, gw, gh, RenderTextureFormat.ARGBHalf);
                        eh.resD[i] = Target("TraceSixRT Spread Sample Points " + i + tag, gw, gh, RenderTextureFormat.ARGBFloat);
                        eh.resE[i] = Target("TraceSixRT Spread Sample Light " + i + tag, gw, gh, RenderTextureFormat.ARGBHalf);
                        eh.stab[i] = Target("TraceSixRT Stabilized Light " + i + tag, gw, gh, RenderTextureFormat.ARGBHalf);
                    }
                    eh.hasPrev = false;
                }
                _w = w;
                _h = h;
                _step = step;
                _rays = rays;
                if (!AllCreated())
                {
                    FreeTargets();
                    _retryAt = Time.unscaledTime + RetryAfter;
                    Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: its textures (" + gw + "x" + gh + ", " + rays + " ray(s) each) could not be made on '" + _cam.name
                        + "' - video memory full? Off there, tried again in " + RetryAfter.ToString("0") + " s.");
                    return;
                }
                _pAlb = _alb.GetNativeTexturePtr();
                _pRayO = _rayO.GetNativeTexturePtr();
                _pRayD = _rayD.GetNativeTexturePtr();
                _pRayV = _rayV.GetNativeTexturePtr();
                _pOut[0] = _hit.GetNativeTexturePtr();
                _pOut[1] = _bounce.GetNativeTexturePtr();
                _pOut[2] = _pick.GetNativeTexturePtr();
                _pOut[3] = _pick2.GetNativeTexturePtr();
                _pOut[4] = _cell.GetNativeTexturePtr();
                for (int i = 0; i < 5; i++) _pOutScope[i] = _pOut[i];
                _pOutScope[5] = _pAlb;
                _hasPrev = false;
                _said = false;
            }

            Vector3 pos = _cam.transform.position;
            Matrix4x4 proj = _cam.projectionMatrix, w2v = _cam.worldToCameraMatrix;
            // VR: the eye's own view and projection (an eye's frustum is off-centre), its position from its view
            if (stereo) EyeCamera(eye, out proj, out w2v, out pos);
            float len = GiTest.RtLength > 0f ? GiTest.RtLength : GiConfig.RtLength.Value, cover = GiConfig.RtCover.Value;
            bool denoise = GiConfig.RtDenoise.Value && !GiTest.RtNoDenoise;
            // the albedo view replaces the light rays with the camera's: what was kept from them is no history
            bool albView = view == RtViewMode.Albedo || view == RtViewMode.AlbedoVsGame;
            if (albView != _wasAlbView) _hasPrev = false;
            _wasAlbView = albView;
            bool lightPrev = _hasPrev && _lightRan;   // (their histories are last frame's only if they ran then)
            // The history is used when last frame ran the denoiser with this camera's buffers (else it starts over).
            bool reset = !lightPrev || !_wasDenoised;
            int prev = _cur;
            _cur ^= 1;

            // This frame's parameters into a slot of their own: the render thread reads them when it gets to the
            // event, which can be a frame after this.
            int slot = stereo ? ((Time.frameCount & 1) << 1) | eyeIdx : Time.frameCount & 3;   // (VR: a slot per eye)
            Vector4 sun = Shader.GetGlobalVector(IdSunDir);
            _c[0] = sun.x; _c[1] = sun.y; _c[2] = sun.z; _c[3] = sun.w;
            _c[4] = gw; _c[5] = gh * rays; _c[6] = RaysFrame & 0xffff; _c[7] = cover;   // (the checkerboard's parity: as _GiRtParams.y)
            _c[8] = pos.x; _c[9] = pos.y; _c[10] = pos.z; _c[11] = 0f;   // the ray starts are kept relative to this
            bool lampShadows = true, bounce = GiConfig.RtBounce.Value && !GiTest.RtNoBounce;
            // (the scope: the list the shaders hold now - CopyLamps picks and renumbers it, once a frame, for the main picture)
            int lamps = !lampShadows || !GiConfig.Lamps.Value ? 0 : Scope ? GiLamps.PackShown(_lamps) : GiLamps.CopyLamps(_lamps, pos);
            _c[11] = lamps;
            _c[12] = lampShadows ? 1f : 0f; _c[13] = bounce ? 1f : 0f; _c[14] = len;
            _c[15] = GiConfig.SunPassOwn.Value ? 1f : 0f;   // (a test: CSSun's BlockedSun)
            bool vis = !GiTest.RtNoVis && _passOpen >= 0;
            RenderTexture open = vis ? GiRt.OpenCells() : null;
            bool reuse = lightRays && GiConfig.RtReuse.Value && !GiTest.RtNoReuse;
            // half the pixels traced a frame: the others take the light of the rays round them (Pre-Blur) or their kept samples (the reuse)
            bool half = GiConfig.RtHalf.Value && (reuse || denoise && GiConfig.RtPreBlur.Value && _passPre >= 0) && !GiTest.RtFullRate && lightPrev;
            _c[16] = vis ? 1f : 0f; _c[17] = reuse ? 1f : 0f; _c[18] = half ? 1f : 0f;
            _c[19] = GiTest.RtVisNoLimit ? 0f : Mathf.Clamp(GiConfig.RtCellVisRays.Value, 0, 20);   // SeenCell's most check rays
            _c[20] = GiTest.RtSun1000 ? 1000f : GiConfig.RtSunLen.Value;
            // "Ambient Occlusion": AOSix's (it shortens its reach on _GiRtLitFrame) or the ray-traced one
            RtAoMode aoMode = GiTest.RtAo >= 0 ? (RtAoMode)GiTest.RtAo : GiConfig.RtAo.Value;
            bool rtAo = lightRays && !stereo && !Scope && aoMode == RtAoMode.RayTraced && _passAoRays >= 0 && _passAoTemporal >= 0 && _passAoBlur >= 0 && EnsureAo(w, h);
            if (!rtAo && _aoO != null) FreeAo();
            float aoRadius = Mathf.Clamp(GiConfig.RtAoRadius.Value, 0.05f, 1.5f);
            _c[21] = rtAo ? 1f : 0f; _c[22] = aoRadius; _c[23] = Mathf.Clamp(GiConfig.RtAoRays.Value, 1, 8);
            // materials: a light ray's cone (its bounce is soft: mostly the small atlas), a reflection ray's (about a
            // pixel), the tile size (0 = hits take the voxels' colour) and tiles a row
            bool tex = GiRt.AtlasTile > 0 && GiConfig.RtTextures.Value && !GiTest.RtNoTex;
            _c[24] = albView ? 0.0015f : 0.05f;   // (the albedo view's rays: as sharp as a reflection's)
            _c[25] = 0.0015f; _c[26] = tex ? GiRt.AtlasTile : 0f; _c[27] = GiRt.AtlasCols;
            // the sun's shadow: traced with the light rays (so they must start before the game's lighting), into the
            // sun's shadow mask - only while the sun is up and the game gives it shadows
            // decided in OnPreCull, where the sun's buffers went on the light; off it now, culling has taken them (and
            // no other camera's culling takes them)
            bool sunOn = _sunFrame && _sunO != null;
            bool lampOn = _lampFrame && _sunO != null && _lampO != null;   // decided in OnPreCull with the sun's
            bool tintOn = sunOn && _tintFrame && _sunTint != null;
            _tintFrame = false;
            // "Tinted Sunlight Through Glass" in the light rays (RT Global Illumination) too
            bool glassBands = lightRays && GlassWanted();
            // "Reuse Lamp Choices": the lamp choice by ReSTIR DI (this frame's rays pass, its kernel bit, the share's decode)
            bool lampRes = lampOn && LampRestirWanted() && EnsureLampRes(_lampO.width / 2, _lampO.height);
            _sunFrame = _lampFrame = false;
            DetachSun();
            if (!sunOn && !lampOn && !_lampIdle && _sunO != null) FreeSun();   // (kept while the lamps' rays only wait for a lamp)
            if (!lampOn && !_lampIdle && _lampO != null) FreeLamp();
            // (c[29]: what the D3D12 side's sun kernel runs - 1 the sun, 2 the lamps' shadow rays , 3 both)
            _c[28] = Mathf.Clamp(GiConfig.RtSunSoft.Value, 0f, 3f) * Mathf.Deg2Rad; _c[29] = (sunOn ? 1f : 0f) + (lampOn ? 2f : 0f) + (tintOn ? 4f : 0f)
                + (lampRes ? 16f : lampOn && GiAssets.LampTop3 ? 8f : 0f)   // 8: the two lamps that light each point most + one of the rest, each with a shadow ray; 16: the lamps RTLAMPRIS chose (ReSTIR DI)
                + (sunOn && (_shadowFull || _shadowHalf) ? (GiTest.RtSunAnyHit ? 96f : 32f) : 0f)   // 32: each blocked sun ray's blocker distance ("Shadow Rays" Full; + 64: the first hit found)
                + (lightRays ? 0f : 128f)   // 128: no light rays this frame
                + (glassBands ? 256f : 0f)   // 256: the glass on the light rays' ways into the hit colours' bands 2 - 5
                + (GiCloth.AnyLight ? 1024f : 0f);   // 1024: "Light Through Cloth" - a cloth hit's shaded side gets the sun on its far side
            // (gSunP.z: SixBench's cutout tests; w: Lamp Size)
            _c[30] = (GiTest.RtSunPastCutouts ? 1f : 0f) + GiRt.LightCutoutBits();
            _c[31] = Mathf.Clamp(GiConfig.RtLampSize.Value, 0f, 50f) * 0.01f;   // "Lamp Size": the lamps' radius (m) for their shadow rays
            bool sunRays = sunOn || lampOn;
            if (!Scope)
            {
                GiRt.SetExtra(slot, _pAlb, sunRays ? _pSunO : IntPtr.Zero, sunRays ? _pSunRaw : IntPtr.Zero, lampOn ? _pLampO : IntPtr.Zero, tintOn ? _pSunTint : IntPtr.Zero);
                GiRt.SetAo(slot, rtAo ? _pAoO : IntPtr.Zero, rtAo ? _pAoN : IntPtr.Zero, rtAo ? _pAoRaw : IntPtr.Zero);
            }
            Vector4 sunP = _sunP;
            // ReflectSix's off-screen reflection rays, when it made them for this frame or the last (its pass runs
            // at AfterReflections, before the trace is started): traced with these, their ends lit by RTREFLSHADE
            var reflO = Shader.GetGlobalTexture(IdSsrRayO) as RenderTexture;
            var reflD = Shader.GetGlobalTexture(IdSsrRayD) as RenderTexture;
            float reflAt = Shader.GetGlobalFloat(IdSsrRayFrame);
            bool reflCan = !stereo && !Scope && !GiTest.RtNoRefl && _passReflShade >= 0;
            bool ssr = reflCan && reflAt > 0f && Time.frameCount - reflAt <= 1f
                       && Created(reflO) && Created(reflD) && reflO.width == reflD.width && reflO.height == reflD.height;
            // the game glass's and the scope glass's mirror rays under ReflectSix's (GiRtGameGlassRefl)
            bool glassRefl = reflCan && GiRtGameGlassRefl.Want(_mat, pos);
            _reflNoSsr = ssr ? 0 : _reflNoSsr + 1;
            bool refl = (ssr || glassRefl) && EnsureRefl(ssr ? reflO : null, ssr ? reflD : null,
                glassRefl ? GiRtGameGlassRefl.GridW(w) : 0, glassRefl ? GiRtGameGlassRefl.Rows(h) : 0);
            if (!refl && _reflOut != null) FreeRefl();
            if (!Scope) GiRt.SetRefl(slot, refl ? _pReflO : IntPtr.Zero, refl ? _pReflD : IntPtr.Zero, refl ? _pReflHit : IntPtr.Zero,
                refl ? _pReflPick : IntPtr.Zero, refl ? _pReflCell : IntPtr.Zero, refl ? _pReflAlb : IntPtr.Zero);
            if (refl && ssr) Shader.SetGlobalFloat(IdReflFrame, Time.frameCount);
            // ReflectSix's rays stop at the see-through glass and show it (CSRefl, c[29] + 512; RTREFLSHADE) - it is see-through
            // to every other ray
            if (refl && GiRt.GlassParts > 0 && GiGlass.Active && !GiTest.GlassReflOff) _c[29] += 512f;
            // which cells hold light: the light rays' cell check and the reflections' (CSRefl)
            if (!lightRays && !refl)
            {
                vis = false;
                open = null;
                _c[16] = 0f;
            }
            bool panels = false;   // "Ray-Traced Panel Shadows" (GiPanels), riding this trace
            if (Scope)
                GiRt.SetScopeLight(slot, _pRayO, _pRayD, reuse ? _pRayV : IntPtr.Zero, open != null ? GiRt.OpenPtr : IntPtr.Zero, _pOutScope, _c, _lamps, lamps);
            else
            {
                // FogSix's sun shadow map, riding this trace (its constants from these)
                GiRtFogMap.Prepare(slot, _c, pos, !stereo && !GiTest.RtNoTrace);
                bool panelsCan = !stereo && !GiTest.RtNoTrace && _passPanelRays >= 0 && _passPanelTemporal >= 0;
                if (panelsCan) GiUnity.Planes(_cam.cullingMatrix, _viewPlanes);
                panels = GiPanels.Prepare(slot, _c, pos, _viewPlanes, w, h, panelsCan);
                GiRt.SetFrame(slot, _pRayO, _pRayD, reuse ? _pRayV : IntPtr.Zero, open != null ? GiRt.OpenPtr : IntPtr.Zero, _pOut, _c, _lamps);
            }

            if (_cbTrace == null) _cbTrace = new CommandBuffer { name = "TraceSix RT" };
            if (_cbRays == null) _cbRays = new CommandBuffer { name = "TraceSix RT Rays" };
            if (_cbWait == null) _cbWait = new CommandBuffer { name = "TraceSix RT Shadows" };
            CommandBuffer cb = _cbTrace;
            cb.Clear();
            _cbRays.Clear();
            _cbWait.Clear();
            cb.SetGlobalVector(IdSunTintP, Vector4.zero);   // (the sun's light pass has drawn: no other camera's takes this tint)
            // "Trace During Lighting": the rays (they need only depth and normals) made and the trace started before
            // the game lights the frame, so the GPU traces on its compute queue while it lights it; collected after
            // lighting, where the light is needed. Off: both after lighting, back to back, as before.
            bool early = !GiTest.RtLate;
            CommandBuffer rc = early ? _cbRays : cb;
            if (!Scope) GiPanels.Before(rc, panels && early);
            var grid = new Vector4(gw, gh, step, rays);
            // "Move Traced Pixels": the traced pixel moves round its block from frame to frame - only with Steady Edges, which keeps
            // a pixel's own light between the frames that trace it; else the block's middle, as before
            EyeHist se = _eyes[_eye], so = _eyes[_eye ^ 1];
            bool moving = lightRays && step > 1 && GiConfig.RtMovePixels.Value && !GiTest.RtStillPixels
                          && GiConfig.RtSteadyEdges.Value && !GiTest.RtNoSteadyEdges && _passFull >= 0;
            se.prevSpot = se.spot;
            se.spot = moving ? TracedSpot(step, half, RaysFrame) : new Vector2Int(step / 2, step / 2);
            var jit = new Vector4(se.spot.x, se.spot.y, se.prevSpot.x, se.prevSpot.y);
            var jitOther = new Vector4(so.lightSpot.x, so.lightSpot.y, moving ? 1f : 0f, 0f);
            var camPos = new Vector4(pos.x, pos.y, pos.z, 0f);
            var parms = new Vector4(len, RaysFrame & 0xffff, reset ? 1f : 0f, GiConfig.RtView.Value == RtViewMode.Split ? 1f : 0f);
            // ("Reuse Ray Samples": the last frame's kept samples, its surface points and its camera are read by RTRAYS as
            // well as RTSHADE; w = 1: no last frame to take them from)
            var reuseV = new Vector4(reuse ? 1f : 0f, Mathf.Clamp(GiConfig.RtReuseHistory.Value, 1, 32), ReuseRadius, lightPrev ? 0f : 1f);
            // x half-rate; y "Steadier New Pixels"; z "Reuse Brightness Limit" (RTRAYS picks the same
            // neighbours as RTSHADE, so both buffers get it)
            // w "Spread Ray Samples": the most frames a spread sample stands for - twice Reuse History (0 = off)
            // "Variance-Guided Denoising" (NVIDIA ReLAX's structure): needs the bundle's two passes; with it, the
            // most W a kept sample may stand for is 32 (NVIDIA: an energy increase of no more than 20 - 30 x), else 160
            bool relax = denoise && GiConfig.RtRelax.Value && !GiTest.RtOldDenoise && _passClamp >= 0 && _passAtrous >= 0;
            var fast = new Vector4(half ? 1f : 0f, 1f, Mathf.Clamp(GiConfig.RtReuseLimit.Value, 1.5f, 10f),
                                   GiConfig.RtSpread.Value && !GiTest.RtNoSpread ? 2f * Mathf.Clamp(GiConfig.RtReuseHistory.Value, 1, 32) : 0f);
            // "Keep Bounce Shadows" (the earlier denoiser's blur): its strength, and the guide's reach - the guide is
            // kept while the setting is on or ShadowGuide shows it
            float keep = denoise && !relax && !GiTest.RtNoShadowGuide ? Mathf.Clamp01(GiConfig.RtShadowKeep.Value) : 0f;
            var shadowG = new Vector4(keep, keep > 0f || view == RtViewMode.ShadowGuide ? Mathf.Min(1.5f, len) : 0f, 0f, 0f);
            // at objects' edges: the most frames of a neighbour's history (8 = the bench's); how many times more frames light that rests
            // may keep, about two seconds of them, 3 to 11; the guide's tolerance from its grain
            _frameTime = Mathf.Lerp(_frameTime, Mathf.Clamp(Time.unscaledDeltaTime, 0.002f, 0.05f), 0.02f);
            float rest = Mathf.Clamp(2f / (_frameTime * Mathf.Clamp(GiConfig.RtHistory.Value, 4, 64)), 4f, 12f) - 1f;
            var edge = new Vector4(!GiTest.RtEdge8 ? 1000f : 8f, rest,
                                   !GiTest.RtGuideFrames ? 1f : 0f, 0f);
            // "Guided Light Rays" (not for the albedo view: its rays are the camera's)
            bool guide = lightRays && GiConfig.RtGuide.Value && !GiTest.RtUnguided && !albView && fast.w <= 0f && GuideOk && _passGuideKeep >= 0 && _passGuideAdd >= 0;
            EyeHist ge = _eyes[_eye];
            if (guide) EnsureGuide(ge, gw, gh);
            else if (ge.guide[0] != null) FreeGuide(ge);
            _cbBoth[0] = _cbRays; _cbBoth[1] = cb; _cbOne[0] = cb;
            foreach (CommandBuffer b in early ? _cbBoth : _cbOne)
            {
                b.SetGlobalVector(IdGrid, grid);
                b.SetGlobalVector(IdJit, jit);
                b.SetGlobalVector(IdJitOther, jitOther);
                b.SetGlobalVector(IdShadowG, shadowG);
                b.SetGlobalVector(IdEdge, edge);
                b.SetGlobalVector(IdCamPos, camPos);
                b.SetGlobalVector(IdParams, parms);
                b.SetGlobalVector(IdReuse, reuseV);
                b.SetGlobalVector(IdFast, fast);
                b.SetGlobalFloat(IdWMax, relax ? 32f : 160f);
                b.SetGlobalFloat(IdGlassOn, glassBands ? 1f : 0f);
                b.SetGlobalFloat(IdGuide, guide ? 1f : 0f);
                if (guide) b.SetGlobalTexture(IdGuideMap, ge.guide[prev]);
                b.SetGlobalFloat(IdDebug, view == RtViewMode.AlbedoVsGame ? 2f : albView ? 1f : 0f);
                b.SetGlobalVector(IdPrevUV, _prevUV);
                b.SetGlobalMatrix(IdPrevW2V, _prevW2V);
                b.SetGlobalTexture(IdGeoPPrev, _geoP[prev]);
                b.SetGlobalTexture(IdGeoNPrev, _geoN[prev]);
                b.SetGlobalTexture(IdResA, _resA[prev]);
                b.SetGlobalTexture(IdResB, _resB[prev]);
                b.SetGlobalTexture(IdResC, _resC[prev]);
                b.SetGlobalTexture(IdResD, _resD[prev]);
                b.SetGlobalTexture(IdResE, _resE[prev]);
                if (stereo) EyeGlobals(b, w, h, proj, w2v, pos);
            }
            // a traced pixel's size per metre of distance: the picture's height at 1 m / its height in traced pixels
            cb.SetGlobalVector(IdDen, new Vector4(Mathf.Clamp(GiConfig.RtHistory.Value, 4, 64), 2f / proj.m11 / gh, 0f, 1f));
            cb.SetGlobalFloat(IdNoFarHold, GiTest.RtNoFarHold ? 1f : 0f);
            cb.SetGlobalVector(IdPrevUV, _prevUV);
            cb.SetGlobalMatrix(IdPrevW2V, _prevW2V);
            // the rays, and the trace started
            if (lightRays)
            {
                GiGpuTimer.Pass(rc, rc.name, "light rays made");
                rc.SetRenderTarget(GiMrt.Of(_rayO, _rayD, _rayV), _rayO);
                rc.DrawProcedural(Matrix4x4.identity, _mat, _passRays, MeshTopology.Triangles, 3);
            }
            if (open != null)
            {
                rc.SetRenderTarget(open);   // which cells hold light: those the picture reads
                rc.DrawProcedural(Matrix4x4.identity, _mat, _passOpen, MeshTopology.Triangles, 3);
            }
            if (rtAo)
            {
                GiGpuTimer.Pass(rc, rc.name, "AO rays made");
                rc.SetRenderTarget(GiMrt.Of(_aoO, _aoN), _aoO);   // the AO rays, one per picture pixel
                rc.DrawProcedural(Matrix4x4.identity, _mat, _passAoRays, MeshTopology.Triangles, 3);
            }
            if (sunOn)
            {
                rc.SetGlobalVector(IdSunP, sunP);
                GiGpuTimer.Pass(rc, rc.name, "sun rays made");
                rc.SetGlobalFloat(IdSunSkipAway, GiTest.SunSkip);
                // where the shadow has long been the same all round, a ray only every fourth frame (Full and Half; the glass's colour
                // needs every lit ray)
                bool save = SunSaveRays && !Scope && (_shadowFull || _shadowHalf) && sunP.z < 0.5f;
                rc.SetGlobalVector(IdSunSave, new Vector4(save ? 1f : 0f, Time.frameCount & 3, SunTintWanted() ? 0f : 1f, 0f));
                if (save) rc.SetGlobalTexture(IdSunHist, _sunHist[_sunCur ^ 1]);
                rc.SetRenderTarget(_sunO);                                                 // the sun's rays, one per 2 x 2
                rc.DrawProcedural(Matrix4x4.identity, _mat, _passSunRays, MeshTopology.Triangles, 3);
                if (!Scope) GiCloth.SunRays(rc, pos);
            }
            if (lampOn)
            {
                GiGpuTimer.Pass(rc, rc.name, "lamp rays: starts");
                int lw = _lampO.width / 2, lh = _lampO.height;
                rc.SetGlobalVector(IdSunP, sunP);
                rc.SetRenderTarget(_lampO);                                                // the lamps' shadow rays, the same pixel of each 2 x 2
                rc.SetViewport(new Rect(0f, 0f, lw, lh));                                 // (its left half)
                rc.DrawProcedural(Matrix4x4.identity, _mat, _passLampRays, MeshTopology.Triangles, 3);
                if (lampRes)
                {
                    // ReSTIR DI: each traced pixel's reservoir (fresh + last frame's round where it was), then the three
                    // lamps it chose into the right half for the kernel
                    GiGpuTimer.Pass(rc, rc.name, "lamp rays: lamps chosen");
                    rc.SetGlobalFloat(IdLampTotal, lamps);
                    rc.SetGlobals(IdLampRemap, GiLamps.Remap);
                    rc.SetGlobalVector(IdLampResP, new Vector4(_hadLampRes && _hasPrev ? 1f : 0f, _lampResP.x, _lampResP.y, 0f));
                    rc.SetGlobalVector(IdSunGrid, new Vector4(lw, lh, 0f, 0f));
                    rc.SetGlobalTexture(IdLampResHist, _lampResHist[_lampResIdx]);
                    rc.SetRenderTarget(GiMrt.Of(_lampResCur, _lampInfo), _lampResCur);
                    rc.DrawProcedural(Matrix4x4.identity, _mat, _passLampRis, MeshTopology.Triangles, 3);
                    rc.SetGlobalTexture(IdLampResCur, _lampResCur);
                    rc.SetGlobalTexture(IdLampInfo, _lampInfo);
                    rc.SetRenderTarget(_lampO);
                    rc.SetViewport(new Rect(lw, 0f, lw, lh));
                    rc.DrawProcedural(Matrix4x4.identity, _mat, _passLampSel, MeshTopology.Triangles, 3);
                }
            }
            if (panels) GiPanels.Rays(rc, _mat, _passPanelRays, _hasPrev);
            // the reflection rays handed over are ours with the game glass's: ReflectSix's copied into the top rows, the
            // glass's placed under them
            if (refl && _reflRowsO != null)
            {
                if (ssr)
                {
                    rc.CopyTexture(reflO, 0, 0, 0, 0, reflO.width, reflO.height, _reflRowsO, 0, 0, 0, 0);
                    rc.CopyTexture(reflD, 0, 0, 0, 0, reflD.width, reflD.height, _reflRowsD, 0, 0, 0, 0);
                }
                GiRtGameGlassRefl.Place(rc, _reflRowsO, _reflRowsD, _reflTop, pos, w, h);
            }
            GiGpuTimer.Pass(rc, rc.name, "trace handed over");
            rc.SetRenderTarget(_raw);   // (the ray textures unbound before the native side copies them)
            // "Trace Non-Static Objects": this frame's characters, packed and handed over before the trace
            if (!GiTest.RtNoTrace && !Scope) GiRtDynamic.Record(rc, pos);
            if (!GiTest.RtNoTrace) rc.IssuePluginEvent(GiRt.Func, (Scope ? GiRt.ScopeLightIssue : 16) + slot);
            // the lamps' shadow share made now, before the game lights the frame: the sun's and the lamps' rays (one
            // list, signalled before the light rays') collected here - D3D11 waits for them - so every lamp the game draws gets
            // THIS frame's. (Made after the lighting for the next frame, what was not on screen then has no shadow: a strip along
            // the edge on every turn. Made at the sun's mask it is too late: Unity seems to draw the lamps before that.) The sun's own collect at its mask then finds its rays already in.
            _lampEarly = false;
            // (a buffer of its own: the voxel light's lookup runs between the two, while the rays are traced - GiCamera)
            if (early) GiGpuTimer.PassEnd(rc);
            if (lampOn && early && !GiTest.RtNoTrace)
            {
                GiGpuTimer.Pass(_cbWait, _cbWait.name, "sun and lamp rays traced (waited for)");
                _cbWait.IssuePluginEvent(GiRt.Func, 24 + slot);
                LampShare(_cbWait, w, h, lampRes, sunP, w2v, proj);
                GiGpuTimer.PassEnd(_cbWait);
                _lampEarly = true;
                if (!Scope) _waitedAt = Time.frameCount;
            }
            if (early) rc.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);   // (the camera's own target again for the game's lighting, as AOSix leaves it)
            if (_lampEarly) _cbWait.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            // ... and collected: D3D11 waits for it here
            GiGpuTimer.Pass(cb, cb.name, "light rays traced (waited for)");
            if (!GiTest.RtNoTrace) cb.IssuePluginEvent(GiRt.Func, (Scope ? GiRt.ScopeLightCollect : 20) + slot);
            // the panels' share, before the game draws them (its area lights come after the lighting)
            if (panels)
            {
                RenderTexture share = GiPanels.Gather(cb, _mat, _passPanelTemporal, out RenderTexture m2);
                if (ShadowDnWanted() && EnsureDn(GiPanels.Filtered, "TraceSixRT Panel Shadow Denoised", w, h))
                {
                    GiGpuTimer.Pass(cb, cb.name, "panel shadows: filter");
                    ShadowDn(cb, share, m2, GiPanels.Filtered, true);
                    share = GiPanels.Filtered[0];
                }
                GiPanels.Publish(cb, share, pos);
                GiPanels.Draw(cb);
            }
            else if (!Scope) GiPanels.None(cb);
            // "Ray-Traced Direct Lamp Shadows": the lamps' picks into the share of the lamps' light that gets through, per
            // pixel (LampShare) - made before the lighting with the rays (above), else (SixBench's "traced after
            // lighting") here, after the lighting, for the next frame's light pass
            if (lampOn)
            {
                if (!_lampEarly) LampShare(cb, w, h, lampRes, sunP, w2v, proj);
                ApplyLampState();
                if (!_saidLamp)
                {
                    _saidLamp = true;
                    Plugin.LogDetail("[TraceSix] Ray tracing: direct lamp shadows ray-traced (" + (_lampO.width / 2) + "x" + _lampO.height + (lampRes ? ", lamps chosen by ReSTIR DI" : "")
                        + " rays: the two lamps that light each point most traced exactly, one ray for the rest), laid into the lamps' light by TraceSix's copy of the light pass - "
                        + (_lampEarly ? "this frame's (made before the game lights the frame)" : "the frame after") + ".");
                }
            }
            _lampEarly = false;
            _hadLamp = lampOn;
            // their ends lit, denoised and blended between the eyes - only when the light rays ran
            bool stab = false;
            if (lightRays)
            {
                GiGpuTimer.Pass(cb, cb.name, "their ends lit, samples reused");
                // their ends lit; this frame's surface points and facings
                cb.SetGlobalTexture(IdRayO, _rayO);
                cb.SetGlobalTexture(IdRayD, _rayD);
                cb.SetGlobalTexture(IdHit, _hit);
                cb.SetGlobalTexture(IdBounce, _bounce);
                cb.SetGlobalTexture(IdPick, _pick);
                cb.SetGlobalTexture(IdPick2, _pick2);
                cb.SetGlobalTexture(IdCell, _cell);
                cb.SetGlobalTexture(IdAlb, _alb);
                cb.SetGlobalVector(IdOpt, new Vector4(lampShadows ? 1f : 0f, bounce ? 1f : 0f, len, 0f));
                bool instant = GiConfig.RtInstantSwitch.Value;
                cb.SetGlobals(IdSwitch, GiLamps.SwitchesNow(instant));
                cb.SetGlobalVector(IdSwitchP, new Vector4(instant ? 1f : 0f, SwitchChange, SwitchKeep, SwitchM));
                cb.SetRenderTarget(GiMrt.Of(_raw, _geoP[_cur], _geoN[_cur], _resA[_cur], _resB[_cur], _resC[_cur], _resD[_cur], _resE[_cur]), _raw);
                if (!GiTest.RtNoShade) cb.DrawProcedural(Matrix4x4.identity, _mat, _passShade, MeshTopology.Triangles, 3);
                cb.SetGlobalTexture(IdRaw, _raw);
                cb.SetGlobalTexture(IdGeoP, _geoP[_cur]);
                cb.SetGlobalTexture(IdGeoN, _geoN[_cur]);
                if (guide)
                {
                    GiGpuTimer.Pass(cb, cb.name, "map for the guided rays");
                    // the map of where the light comes from: last frame's carried over, this frame's rays added
                    cb.SetGlobalTexture(IdGuideRays, _resD[_cur]);
                    cb.SetRenderTarget(ge.guide[_cur]);
                    cb.DrawProcedural(Matrix4x4.identity, _mat, _passGuideKeep, MeshTopology.Triangles, 3);
                    cb.DrawProcedural(Matrix4x4.identity, _mat, _passGuideAdd, MeshTopology.Points, gw * gh);
                }
                // the light the picture takes, as the denoiser leaves it, and its variance (ReLAX's only)
                RenderTexture lightTex = _raw, stereoVar = null;
                if (denoise)
                {
                    GiGpuTimer.Pass(cb, cb.name, "pre-blur, history");
                    // carried over from the frames before
                    cb.SetGlobalTexture(IdGeoPPrev, _geoP[prev]);
                    cb.SetGlobalTexture(IdGeoNPrev, _geoN[prev]);
                    cb.SetGlobalTexture(IdHist, _accum[prev]);
                    cb.SetGlobalTexture(IdFastHist, _fast[prev]);
                    cb.SetGlobalTexture(IdMomHist, _mom[prev]);
                    cb.SetGlobalVector(IdRelax, new Vector4(relax ? 1f : 0f, relax ? 6f : 12f, 2f, 2f));   // (ReLAX's defaults: 6 fast frames, 2 sigma, phi 2; without it they only tell RTTEMPORAL whether the light rests)
                    cb.SetGlobalVector(IdVoxNew, new Vector4(Scope ? Mathf.Max(GiConfig.RtVoxNew.Value, ScopeVoxNew) : GiConfig.RtVoxNew.Value, 0f, 0f, 0f));
                    // "Pre-Blur", NVIDIA ReBLUR's pre-pass (RTPREBLUR): this frame's light blurred along its surfaces before
                    // the temporal pass takes it in - RTTEMPORAL then reads it as the frame's light, its 3 x 3 too
                    if (GiConfig.RtPreBlur.Value && _passPre >= 0)
                    {
                        cb.SetRenderTarget(_pre);
                        cb.DrawProcedural(Matrix4x4.identity, _mat, _passPre, MeshTopology.Triangles, 3);
                        cb.SetGlobalTexture(IdRaw, _pre);
                    }
                    if (relax)
                    {
                        // ReLAX: the temporal pass (long + fast history, moments), the long one held to the fast one's colour
                        // box (+ history fix, variance) - which is what next frame takes over - then the a-trous filter, 5 runs
                        cb.SetRenderTarget(GiMrt.Of(_tmpLight, _hitD, _fast[_cur], _mom[_cur]), _tmpLight);
                        cb.DrawProcedural(Matrix4x4.identity, _mat, _passTemporal, MeshTopology.Triangles, 3);
                        cb.SetGlobalTexture(IdHitD, _hitD);
                        cb.SetGlobalTexture(IdSrc, _tmpLight);
                        cb.SetGlobalTexture(IdFastCur, _fast[_cur]);
                        cb.SetGlobalTexture(IdMomCur, _mom[_cur]);
                        cb.SetRenderTarget(GiMrt.Of(_accum[_cur], _var[0]), _accum[_cur]);
                        cb.DrawProcedural(Matrix4x4.identity, _mat, _passClamp, MeshTopology.Triangles, 3);
                        RenderTexture inL = _accum[_cur], inV = _var[0];
                        for (int it = 0; it < 5; it++)
                        {
                            RenderTexture outL = (it & 1) == 0 ? _blur : _final, outV = (it & 1) == 0 ? _var[1] : _var[0];
                            cb.SetGlobalTexture(IdSrc, inL);
                            cb.SetGlobalTexture(IdVar, inV);
                            cb.SetGlobalVector(IdAtrous, new Vector4(1 << it, it, 0f, 0f));
                            cb.SetRenderTarget(GiMrt.Of(outL, outV), outL);
                            cb.DrawProcedural(Matrix4x4.identity, _mat, _passAtrous, MeshTopology.Triangles, 3);
                            inL = outL;
                            inV = outV;
                        }
                        cb.SetGlobalTexture(IdLight, inL);
                        lightTex = inL;
                        stereoVar = inV;
                    }
                    else
                    {
                        cb.SetRenderTarget(GiMrt.Of(_accum[_cur], _hitD, _fast[_cur], _mom[_cur]), _accum[_cur]);
                        cb.DrawProcedural(Matrix4x4.identity, _mat, _passTemporal, MeshTopology.Triangles, 3);
                        cb.SetGlobalTexture(IdHitD, _hitD);
                        cb.SetGlobalTexture(IdMomCur, _mom[_cur]);   // the bounce-shadow guide (z), for RTBLUR and ShadowGuide
                        cb.SetGlobalTexture(IdFastCur, _fast[_cur]);   // its a = the real frames, RTBLUR's history fix
                        GiGpuTimer.Pass(cb, cb.name, "blur");
                        // blurred along its surface, twice
                        cb.SetGlobalTexture(IdSrc, _accum[_cur]);
                        cb.SetGlobalVector(IdBlur, new Vector4(1f, 0f, 0f, 0f));
                        cb.SetRenderTarget(_blur);
                        cb.DrawProcedural(Matrix4x4.identity, _mat, _passBlur, MeshTopology.Triangles, 3);
                        cb.SetGlobalTexture(IdSrc, _blur);
                        cb.SetGlobalVector(IdBlur, new Vector4(0.5f, 1f, 0f, 0f));
                        cb.SetRenderTarget(_final);
                        cb.DrawProcedural(Matrix4x4.identity, _mat, _passBlur, MeshTopology.Triangles, 3);
                        cb.SetGlobalTexture(IdLight, _final);
                        lightTex = _final;
                    }
                    // "Stabilize Output", ReBLUR's temporal stabilization (RTSTABILIZE): the denoised light averaged over the
                    // frames before in a history of its own, held to within the grain of this frame's - for the picture only
                    stab = GiConfig.RtStabilize.Value && _passStab >= 0;
                    if (stab)
                    {
                        GiGpuTimer.Pass(cb, cb.name, "stabilized");
                        cb.SetGlobalTexture(IdSrc, lightTex);
                        cb.SetGlobalTexture(IdStabRef, _accum[_cur]);
                        cb.SetGlobalTexture(IdStabHist, _stab[prev]);
                        cb.SetGlobalVector(IdStab, new Vector4(StabFrames, StabBox, !reset && _wasStab ? 1f : 0f, StabFloor));
                        cb.SetRenderTarget(_stab[_cur]);
                        cb.DrawProcedural(Matrix4x4.identity, _mat, _passStab, MeshTopology.Triangles, 3);
                        cb.SetGlobalTexture(IdLight, _stab[_cur]);
                        lightTex = _stab[_cur];
                    }
                }
                else cb.SetGlobalTexture(IdLight, _raw);
                // "Stereo Blend In VR": Philippi, Frisvad & Jensen 2023 (EGSR) - this eye's denoised light blended with the
                // other eye's, reprojected, by their Eq. 4 (RTSTEREO), after the denoiser and for display only (the history stays
                // this eye's own). The left eye is drawn first: it takes the right eye's light of the frame before, the right eye
                // the left's of this frame; what changed in between counts as a difference, which the weight turns down by itself.
                if (stereo)
                {
                    EyeHist me = _eyes[_eye], other = _eyes[_eye ^ 1];
                    bool sb = GiConfig.RtStereo.Value && !GiTest.RtNoStereo && _passStereo >= 0 && EnsureStereo(me, gw, gh);
                    if (sb)
                    {
                        cb.CopyTexture(lightTex, me.light);
                        if (Created(other.light) && other.lightGeoP != null && other.lightGeoN != null && other.lightFrame >= Time.frameCount - 1)
                        {
                            cb.SetGlobalTexture(IdStereoSrc, lightTex);
                            cb.SetGlobalTexture(IdStereoVar, stereoVar != null ? stereoVar : _var[0]);
                            cb.SetGlobalVector(IdStereo, new Vector4(stereoVar != null ? 1f : 0f, 0.5f, 0f, 0f));
                            cb.SetGlobalTexture(IdOtherLight, other.light);
                            cb.SetGlobalTexture(IdOtherGeoP, other.lightGeoP);
                            cb.SetGlobalTexture(IdOtherGeoN, other.lightGeoN);
                            cb.SetGlobalMatrix(IdOtherW2V, other.lightW2V);
                            cb.SetGlobalVector(IdOtherUV, other.lightUV);
                            cb.SetRenderTarget(_stereoOut);
                            cb.DrawProcedural(Matrix4x4.identity, _mat, _passStereo, MeshTopology.Triangles, 3);
                            cb.SetGlobalTexture(IdLight, _stereoOut);
                        }
                        me.lightGeoP = _geoP[_cur];
                        me.lightGeoN = _geoN[_cur];
                        me.lightW2V = w2v;
                        me.lightUV = UVToView(proj);
                        me.lightSpot = me.spot;
                        me.lightFrame = Time.frameCount;
                    }
                    else me.lightFrame = -10;
                }
            }
            else if (stereo) _eyes[_eye].lightFrame = -10;
            // the AO laid on it: x = none / AOSix's / ray-traced; the ray-traced one kept over frames and blurred
            // (VR: no AOSix there - none; the scope: AOSix's when it runs there, as the voxel light's passes take it)
            cb.SetGlobalVector(IdAo, new Vector4(rtAo ? 2f : (Scope ? aoMode != RtAoMode.Off : aoMode == RtAoMode.ScreenSpace && !stereo) ? 1f : 0f, aoRadius,
                rtAo && (!_hasPrev || !_hadAo) ? 1f : 0f, GiConfig.RtView.Value == RtViewMode.AmbientOcclusion ? 1f : 0f));
            if (rtAo)
            {
                GiGpuTimer.Pass(cb, cb.name, "AO");
                cb.SetGlobalTexture(IdAoRaw, _aoRaw);
                cb.SetGlobalTexture(IdAoHist, _aoHist[prev]);
                cb.SetRenderTarget(_aoHist[_cur]);
                cb.DrawProcedural(Matrix4x4.identity, _mat, _passAoTemporal, MeshTopology.Triangles, 3);
                cb.SetGlobalTexture(IdAoHist, _aoHist[_cur]);
                cb.SetRenderTarget(_aoFinal);
                cb.DrawProcedural(Matrix4x4.identity, _mat, _passAoBlur, MeshTopology.Triangles, 3);
                cb.SetGlobalTexture(IdAoTex, _aoFinal);
            }
            _hadAo = rtAo;
            // (the sun's two buffers: made in OnPreCull)
            _hadSun = sunOn;
            // what ReflectSix's off-screen reflection rays show, for its world pass to read (_GiRtRefl)
            if (refl)
            {
                GiGpuTimer.Pass(cb, cb.name, "reflection rays lit");
                cb.SetGlobalTexture(IdReflO, _reflRowsO != null ? _reflRowsO : reflO);
                cb.SetGlobalTexture(IdReflD, _reflRowsD != null ? _reflRowsD : reflD);
                cb.SetGlobalTexture(IdReflHit, _reflHit);
                cb.SetGlobalTexture(IdReflPick, _reflPick);
                cb.SetGlobalTexture(IdReflCell, _reflCell);
                cb.SetGlobalTexture(IdReflAlb, _reflAlb);
                // (their ends lit by the eight cells round them; 2: by those along the surface)
                cb.SetGlobalFloat(IdReflBlend, GiTest.RtReflOneCell ? 0f : GiConfig.RtReflSmooth.Value && !GiTest.RtReflSpotty ? 2f : 1f);
                cb.SetRenderTarget(_reflOut);
                cb.DrawProcedural(Matrix4x4.identity, _mat, _passReflShade, MeshTopology.Triangles, 3);
                cb.SetGlobalTexture(IdRefl, _reflOut);
                if (_reflRowsO != null) GiRtGameGlassRefl.Publish(cb, _reflOut, _reflRowsO, _reflRowsD, _reflTop, pos, w2v, proj);
            }
            // "Steady Edges" (RTFULLHIST): each picture pixel's light kept over frames where the traced pixels lie on its surface only
            // some frames (edges, things thinner than Pixel Step); RTAPPLY and RTVIEW read it
            EyeHist fe = _eyes[_eye];
            bool full = lightRays && GiConfig.RtSteadyEdges.Value && !GiTest.RtNoSteadyEdges && _passFull >= 0 && EnsureFull(fe, w, h);
            if (!full && fe.full[0] != null) FreeFull(fe);
            cb.SetGlobalVector(IdFullP, new Vector4(FullFrames, full && lightPrev && fe.fullWas ? 1f : 0f, full ? 1f : 0f, denoise ? 1f : 0f));
            if (full)
            {
                GiGpuTimer.Pass(cb, cb.name, "steady edges");
                cb.SetGlobalTexture(IdFullHist, fe.full[prev]);
                cb.SetGlobalTexture(IdFullHistD, fe.fullD[prev]);
                cb.SetRenderTarget(GiMrt.Of(fe.full[_cur], fe.fullD[_cur]), fe.full[_cur]);
                cb.DrawProcedural(Matrix4x4.identity, _mat, _passFull, MeshTopology.Triangles, 3);
                cb.SetGlobalTexture(IdFull, fe.full[_cur]);
            }
            fe.fullWas = full;
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            GiGpuTimer.Pass(cb, cb.name, "the picture");
            // into the picture, in place of the voxel light's last pass (GiCamera leaves it out: GiRt.Applying)
            if (apply && !GiTest.RtNoApply) cb.DrawProcedural(Matrix4x4.identity, _mat, _passApply, MeshTopology.Triangles, 3);
            GiGpuTimer.PassEnd(cb);
            // VR: GiCamera, which takes the game's own ambient out of the picture in flat screen, does not run there -
            // so here, for this eye's render (back in OnPostRender)
            if (stereo && apply && !GiTest.RtNoApply)
            {
#if SPT41
                GameAmbient.Zero();
#else
                GameAmbient.Zero(_cam);
#endif
                GiObjectLight.Begin(_cam);   // loot, bodies and hands
                GiCloth.Begin(_cam);         // cloth the sun comes through
                _ambientZeroed = true;
            }
            if (!Scope)
            {
                GiRt.Applying = apply;
                GiRt.Tracing = true;
                // For AOSix: these rays light the picture this frame - its AO then reaches only Radius Under Ray-Traced GI
                if (apply) Shader.SetGlobalFloat(IdRtLitFrame, Time.frameCount);
            }

            // the view, where this mod's other debug views go
            if (_cbLate == null) _cbLate = new CommandBuffer { name = "TraceSix RT View" };
            CommandBuffer late = _cbLate;
            late.Clear();
            late.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            if (stereo) EyeGlobals(late, w, h, proj, w2v, pos);
            // the diagnostics: Sources / Guided
            late.SetGlobalFloat(IdViewDbg, GiConfig.RtView.Value == RtViewMode.Sources ? 1f : GiConfig.RtView.Value == RtViewMode.Guided ? 2f
                : GiConfig.RtView.Value == RtViewMode.ShadowGuide ? 3f : GiConfig.RtView.Value == RtViewMode.History ? 4f : 0f);
            if (view != RtViewMode.Off) late.DrawProcedural(Matrix4x4.identity, _mat, _passView, MeshTopology.Triangles, 3);
            if (!_traceOn)
            {
                GiSlots.AddCommandBuffer(_cam, RaysEvt, _cbRays);
                GiPasses.Get<GiCamera>(_cam)?.LookupAfterRays();
                GiSlots.AddCommandBuffer(_cam, RaysEvt, _cbWait);
                GiSlots.AddCommandBuffer(_cam, TraceEvt, _cbTrace);
                GiSlots.AddCommandBuffer(_cam, LateEvt, _cbLate);
                if (_cbGlassOff == null)
                {
                    _cbGlassOff = new CommandBuffer { name = "TraceSix RT Game Glass Off" };
                    GiRtGameGlassRefl.Unpublish(_cbGlassOff);
                }
                GiSlots.AddCommandBuffer(_cam, GlassOffEvt, _cbGlassOff);
                _traceOn = true;
                if (!_said)
                    Plugin.LogDetail("[TraceSix] Ray tracing: tracing from '" + _cam.name + "'" + (Scope ? " (the scope: Ray-Traced Light In Scopes)" : "") + " (" + w + "x" + h + ", "
                        + (lightRays ? "one pixel in " + step + " each way: " + gw + "x" + gh + " traced, " + rays + " ray" + (rays == 1 ? "" : "s")
                            + " each; denoiser " + (denoise ? "on" : "off") : "light rays' buffers " + gw + "x" + gh + ", unused") + "; "
                        + (apply ? "lighting the picture" : lightRays ? "not lighting the picture (a debug view shows it)"
                            : "NOT traced: RT Global Illumination is off, the voxel light lights the picture; the sun's, the lamps' and the reflections' rays still run") + "; traced "
                        + (early ? "while the game lights the frame" : "after the game's lighting") + ").");
                _said = true;
            }
            _prevW2V = w2v;
            _prevUV = UVToView(proj);
            _hasPrev = true;
            _wasDenoised = denoise;
            _wasStab = stab;
            _lightRan = lightRays;
            if (stereo && !_saidVr)
            {
                _saidVr = true;
                Plugin.LogDetail("[TraceSix] Ray tracing in VR: each eye of '" + _cam.name + "' traced on its own (" + w + "x" + h + " an eye, " + gw + "x" + gh
                    + " traced). The light only: sun / lamp shadows, ray-traced AO and ReflectSix's ray-traced reflections stay flat screen.");
            }
            KeepEye();
        }

        // VR: an eye's own camera - its view and projection from the stereo getters, its position from its view
        private void EyeCamera(Camera.StereoscopicEye eye, out Matrix4x4 proj, out Matrix4x4 w2v, out Vector3 pos)
        {
            proj = _cam.GetStereoProjectionMatrix(eye);
            w2v = _cam.GetStereoViewMatrix(eye);
            pos = w2v.inverse.MultiplyPoint3x4(Vector3.zero);
        }

        // VR: what the passes read of a camera - GiCamera sets it in flat screen (Shader globals from the mono camera);
        // in VR it does not run, so each eye's own values go into its buffers (as GiRtScope's)
        private static readonly int IdScreen = Shader.PropertyToID("_GiScreen"), IdUVToView = Shader.PropertyToID("_GiUVToView"),
            IdViewToWorld = Shader.PropertyToID("_GiViewToWorld"), IdGiCamPos = Shader.PropertyToID("_GiCamPos"),
            IdFacingFit = Shader.PropertyToID("_GiFacingFit"), IdThinNormal = Shader.PropertyToID("_GiThinNormal"), IdApply = Shader.PropertyToID("_GiApply"), IdSight = Shader.PropertyToID("_GiSight"),
            IdMarkWhy = Shader.PropertyToID("_GiMarkWhy"),
            IdWayOut = Shader.PropertyToID("_GiWayOut");

        private static void EyeGlobals(CommandBuffer b, int w, int h, Matrix4x4 proj, Matrix4x4 w2v, Vector3 pos)
        {
            b.SetGlobalVector(IdScreen, new Vector4(1f / w, 1f / h, 0f, 0f));
            b.SetGlobalVector(IdUVToView, UVToView(proj));
            b.SetGlobalMatrix(IdViewToWorld, w2v.inverse);
            b.SetGlobalVector(IdGiCamPos, new Vector4(pos.x, pos.y, pos.z, 0f));
            b.SetGlobalFloat(IdFacingFit, !GiTest.NearerFacing ? 1f : 0f);
            b.SetGlobalFloat(IdThinNormal, GiConfig.ThinNormal.Value ? 1f : 0f);
            b.SetGlobalVector(IdApply, new Vector4(1f, GiConfig.Strength.Value, 0f, 0f));
            b.SetGlobalFloat(IdSight, GiTest.NoSight ? 0f : 1f);
            b.SetGlobalFloat(IdMarkWhy, GiTest.ShowMarkWhy ? 1f : 0f);
            b.SetGlobalFloat(IdWayOut, 1f);
        }
    }
}
