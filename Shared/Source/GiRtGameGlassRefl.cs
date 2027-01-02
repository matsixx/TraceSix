// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "Ray-Traced Game Glass Reflections": what the game's window glass mirrors (GAMEGLASS, GiGameGlassShading) traced
    // against the map's real triangles instead of read from the light cells and the sky. Flat screen with Ray Tracing.
    // - Every pane's triangles in ONE GPU buffer, made at the raid's set-up from the map's finest detail (VoxelScene).
    //   Behind them a normal for each corner, one across shallow bends (GiSmoothNormals, worked out on another thread): with the
    //   triangles' own a curved windshield mirrors in pieces.
    // - Each frame ONE draw of that buffer at 1 / Game Glass Reflection Pixel Step of the picture's size (GAMEGLASSRAYS): the nearest pane the picture
    //   shows (its drawn side only), a mirror ray off it. "Ray-Traced Glass Behind Glass": a second draw, the nearest pane behind
    //   that one, in the rows under the first.
    // - Those rays go under ReflectSix's in the reflection rays GiRt hands over: the same CSRefl dispatch and hand-over (none of
    //   their own), their ends lit by RTREFLSHADE with ReflectSix's.
    // - GAMEGLASS reads the four nearest that start on its own pane (the first layer, then the second), a miss = the sky; where none does, the light cells and the
    //   sky as before. Read only on the camera that traced them, between its trace and its transparents (_GiGameGlassRt.x).
    // - Their light is denoised before it is read (GiRtGlassDenoise).
    // - The held gun's scope glass (GiLens, "Real Scope Lens Reflections") gets its rays the same way: its renderers drawn
    //   (LENSRAYS) into the first layer after the panes, read by LENS; on a map with no panes the rows are made for it alone.
    internal static class GiRtGameGlassRefl
    {
        public static float RayLength = 300f;   // m: a ray meeting nothing within it shows the sky (as ReflectSix's)

        private static readonly List<GiGlass.Pane> _panes = new List<GiGlass.Pane>();
        private static readonly HashSet<long> _paneIds = new HashSet<long>();
        private static GraphicsBuffer _tris;
        private static Task<Vector3[]> _smoothing;
        private static bool _smooth;   // the normals are in _tris
        private static int _triVerts, _gw, _gh, _placed;   // (_placed: the layers placed this frame)
        private static RenderTexture _o, _d;   // (_o carries the draw's depth buffer: the nearest pane wins)
        private static Material _mat;
        private static int _pass = -1, _lensPass = -1;
        private static bool _saidMissing, _saidLensMissing, _said, _saidLens;
        private static bool _mapRead;   // _panes is whole
        private static bool _panesNow, _lensNow;   // (this frame: the panes' rays wanted, the scope glass's)
        // With no glass wanting rays the rows stay a while, empty, and as long as the held gun has scope glass: making the ray
        // textures anew each time a scope is raised stalls both devices
        private const int KeepFrames = 600;
        private static int _wantedAt = -KeepFrames;
        private static RenderTexture _emptyIn;   // the ray starts whose rows were emptied for that
        private static readonly int IdTris = Shader.PropertyToID("_GiGameGlassTris"), IdRayCam = Shader.PropertyToID("_GiGameGlassRayCam"),
            IdRayGrid = Shader.PropertyToID("_GiGameGlassRayGrid"), IdRt = Shader.PropertyToID("_GiGameGlassRt"),
            IdRtCam = Shader.PropertyToID("_GiGameGlassRtCam"), IdRtLight = Shader.PropertyToID("_GiGameGlassRtLight"),
            IdRtStart = Shader.PropertyToID("_GiGameGlassRtStart"), IdRayLayer = Shader.PropertyToID("_GiGameGlassRayLayer"),
            IdRayFront = Shader.PropertyToID("_GiGameGlassRayFront");

        // VoxelScene.Reset (a new raid, and the end of one)
        internal static void Clear()
        {
            _panes.Clear();
            _paneIds.Clear();
            _mapRead = false;
            _tris?.Release();
            _tris = null;
            _triVerts = 0;
            _smoothing = null;
            _smooth = false;
            FreeTargets();
            Shader.SetGlobalVector(IdRt, Vector4.zero);
            _said = false;
        }

        // VoxelScene.Add, for submesh sub of a renderer drawn at its finest detail and seen in the picture
        internal static void Consider(MeshRenderer r, int sub, Material m)
        {
            if (!GiGameGlassShading.Draws(m)) return;
            if (_paneIds.Add((long)r.GetInstanceID() * 64 + sub)) _panes.Add(GiGlass.NewPane(r, sub, m));
        }

        // VoxelScene, once the map is read
        internal static void Build()
        {
            _mapRead = true;
            Ready();
        }

        // GiRt.Tick, every frame it traces: the buffer is made when it is first needed (Ray Tracing or this setting switched on
        // during the raid too)
        internal static void Ready()
        {
            if (_mapRead && _panes.Count > 0 && GiConfig.RtTest.Value && GiConfig.RtGameGlassRefl.Value) Make();
            if (_smoothing != null && _smoothing.IsCompleted) TakeNormals();
        }

        private static void TakeNormals()
        {
            if (_smoothing.Exception == null)
            {
                Vector3[] all = _smoothing.Result;
                _tris?.Release();
                _tris = new GraphicsBuffer(GraphicsBuffer.Target.Structured, all.Length, 12);
                _tris.Upload(all);
                _smooth = true;
            }
            else Plugin.MyLog.LogWarning("[TraceSix] Ray-Traced Game Glass Reflections: no smooth normals, every triangle mirrors as a flat one: " + _smoothing.Exception.InnerException);
            _smoothing = null;
        }

        // The panes' triangles into the buffer
        private static void Make()
        {
            _tris?.Release();
            _tris = null;
            _triVerts = 0;
            _smoothing = null;
            _smooth = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var pts = new List<Vector3>();
            int used = 0, unread = 0, outside = 0;
            string why = null;
            GiGlass.TrianglesOf(_panes, pts, (at, count) => { }, ref used, ref unread, ref outside, ref why);
            if (pts.Count > 0)
            {
                _tris = new GraphicsBuffer(GraphicsBuffer.Target.Structured, pts.Count, 12);
                _tris.Upload(pts);
                _triVerts = pts.Count;
                _smoothing = GiSmoothNormals.Start(pts);
            }
            Plugin.LogDetail("[TraceSix] Ray-Traced Game Glass Reflections: " + used + " of " + _panes.Count + " window glass panes in one GPU buffer, "
                + pts.Count / 3 + " triangles (" + sw.ElapsedMilliseconds + " ms)"
                + (unread > 0 ? "; " + unread + " not readable" + (why != null ? " (" + why + ")" : "") : "")
                + (outside > 0 ? "; " + outside + " left out: their triangles are not where their renderer is" : "") + ".");
            _panes.Clear();   // (the buffer holds them now)
            _paneIds.Clear();
        }

        // GiRt, flat screen and not the scope: glass rays wanted this frame - the panes' (the bundle's pass, the panes, the
        // setting) or the scope glass's in view (GiLens)
        internal static bool Want(Material mat, Vector3 camPos)
        {
            _panesNow = _lensNow = false;
            if (mat == null) return false;
            if (mat != _mat)
            {
                _mat = mat;
                _pass = mat.FindPass("GAMEGLASSRAYS");
                _lensPass = mat.FindPass("LENSRAYS");
            }
            _panesNow = _tris != null && GiConfig.RtGameGlassRefl.Value && !GiTest.RtNoGameGlassRefl && GiGameGlassShading.On;
            if (_panesNow && _pass < 0)
            {
                _panesNow = false;
                if (!_saidMissing)
                {
                    _saidMissing = true;
                    Plugin.MyLog.LogWarning("[TraceSix] Ray-Traced Game Glass Reflections: the shader bundle has no GAMEGLASSRAYS pass (an older Assets folder?) - the light cells and the sky.");
                }
            }
            _lensNow = GiLens.RaysWanted(camPos);
            if (_lensNow && _lensPass < 0)
            {
                _lensNow = false;
                if (!_saidLensMissing)
                {
                    _saidLensMissing = true;
                    Plugin.MyLog.LogWarning("[TraceSix] Real Scope Lens Reflections: the shader bundle has no LENSRAYS pass (an older Assets folder?) - the scope glass mirrors the voxel world.");
                }
            }
            if (_panesNow || _lensNow)
            {
                _wantedAt = Time.frameCount;
                return true;
            }
            return _lensPass >= 0 && GiLens.Held || _o != null && Time.frameCount - _wantedAt < KeepFrames;
        }

        // picture pixels per ray, each way ("Game Glass Reflection Pixel Step")
        private static int Step => Mathf.Clamp(GiConfig.RtGameGlassStep.Value, 1, 8);

        // The rays' grid for a picture of w x h
        internal static int GridW(int w) => (w + Step - 1) / Step;
        internal static int GridH(int h) => (h + Step - 1) / Step;

        // the pane behind the nearest one too ("Ray-Traced Glass Behind Glass")
        private static int Layers => _panesNow && GiConfig.RtGameGlassBehind.Value && !GiTest.RtNoGlassBehind ? 2 : 1;

        // the rows the rays take under ReflectSix's
        internal static int Rows(int h) => GridH(h) * Layers;

        // Into GiRt's ray buffer before its hand-over: the rays placed and copied into rows row .. of the reflection rays
        internal static void Place(CommandBuffer rc, RenderTexture o, RenderTexture d, int row, Vector3 camPos, int w, int h)
        {
            int gw = GridW(w), gh = GridH(h);
            _placed = 0;
            bool any = _panesNow || _lensNow;
            if (!any && _emptyIn != null && _emptyIn == o) return;
            if (!Ensure(gw, gh)) return;
            _emptyIn = any ? null : o;
            int layers = row + gh * Layers <= o.height ? Layers : 1;
            if (_tris != null) rc.SetGlobalBuffer(IdTris, _tris);
            rc.SetGlobalVector(IdRayCam, new Vector4(camPos.x, camPos.y, camPos.z, RayLength));
            rc.SetGlobalVector(IdRayGrid, new Vector4(gw, gh, w, h));
            for (int layer = 0; layer < layers; layer++)
            {
                // (the second: only what lies behind the first's starts, read from where they were copied)
                if (layer > 0) rc.SetGlobalTexture(IdRayFront, o);
                rc.SetGlobalVector(IdRayLayer, new Vector4(layer, row, _smooth ? _triVerts : 0f, 0f));
                rc.SetRenderTarget(GiMrt.Of(_o, _d), _o);
                rc.ClearRenderTarget(true, true, Color.clear);   // (o.w 0 = no ray: CSRefl and RTREFLSHADE skip it)
                if (_panesNow) rc.DrawProcedural(Matrix4x4.identity, _mat, _pass, MeshTopology.Triangles, _triVerts);
                if (layer == 0 && _lensNow) GiLens.DrawRays(rc, _mat, _lensPass);
                rc.CopyTexture(_o, 0, 0, 0, 0, gw, gh, o, 0, 0, 0, row + layer * gh);
                rc.CopyTexture(_d, 0, 0, 0, 0, gw, gh, d, 0, 0, 0, row + layer * gh);
            }
            if (!any) return;
            _placed = layers;
            if (_lensNow) GiLens.RaysPlaced();
            if (_lensNow && !_saidLens)
            {
                _saidLens = true;
                Plugin.LogDetail("[TraceSix] Real Scope Lens Reflections: " + GiLens.RaysInView + " scope glass(es) in view get traced mirror rays (one per "
                    + Step + " x " + Step + " pixels, dark where none reaches).");
            }
            if (_panesNow && !_said)
            {
                _said = true;
                Plugin.LogDetail("[TraceSix] Ray-Traced Game Glass Reflections: " + gw + " x " + gh + " mirror rays at most (one per " + Step + " x " + Step
                    + " pixels of glass, up to " + RayLength.ToString("F0") + " m), " + (layers > 1 ? "twice (the pane behind the nearest too), " : "")
                    + "traced with ReflectSix's rays (no hand-over of their own).");
            }
        }

        // GiRt, after its reflection rays are lit (light: RTREFLSHADE's out; starts, dirs: the rays handed over): denoised, for
        // GAMEGLASS and LENS
        internal static void Publish(CommandBuffer cb, RenderTexture light, RenderTexture starts, RenderTexture dirs, int row, Vector3 camPos,
                                     Matrix4x4 w2v, Matrix4x4 proj)
        {
            if (_gw <= 0 || _placed <= 0) return;   // (nothing placed)
            RenderTexture smooth = GiRtGlassDenoise.Run(cb, _mat, light, starts, dirs, row, _gw, _gh, _placed, camPos, w2v, proj,
                _lensNow ? GiLens.GlassPose : (Matrix4x4?)null);
            cb.SetGlobalTexture(IdRtLight, smooth != null ? smooth : light);
            cb.SetGlobalTexture(IdRtStart, starts);
            cb.SetGlobalVector(IdRtCam, new Vector4(camPos.x, camPos.y, camPos.z, _placed));
            cb.SetGlobalVector(IdRt, new Vector4(smooth != null ? 2f : 1f, row, _gw, _gh));
        }

        // GiRt's buffer after the camera's transparents: no other camera reads this one's rays
        internal static void Unpublish(CommandBuffer cb) => cb.SetGlobalVector(IdRt, Vector4.zero);

        private static bool Ensure(int gw, int gh)
        {
            if (_o != null && _o.IsCreated() && _d != null && _d.IsCreated() && _gw == gw && _gh == gh) return true;
            FreeTargets();
            _o = new RenderTexture(gw, gh, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                { name = "TraceSixRT Game Glass Ray Starts", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            _d = GiRtCamera.Target("TraceSixRT Game Glass Ray Directions", gw, gh, RenderTextureFormat.ARGBHalf);
            if (!_o.Create() || !_d.IsCreated()) { FreeTargets(); return false; }
            _gw = gw;
            _gh = gh;
            return true;
        }

        private static void FreeTargets()
        {
            foreach (RenderTexture rt in new[] { _o, _d })
                if (rt != null) { rt.Release(); Object.Destroy(rt); }
            _o = _d = null;
            _emptyIn = null;
            _gw = _gh = 0;
            GiRtGlassDenoise.Free();
        }
    }
}
