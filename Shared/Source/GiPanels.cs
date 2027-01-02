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
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
#if SPT50
    // (the game has two of each; its maps use these)
    using AreaLight = RenderStackStructure.Features.CustomLights.AreaLight;
    using TubeLight = RenderStackStructure.Features.CustomLights.TubeLight;
#endif

    // "Ray-Traced Panel Shadows": the lit area lights (the glowing ceiling panels, most of the Lab's) and tube lights; the game gives
    // them no shadow at all. Each frame a shadow ray or two for one pixel of every 2 x 2, toward a random point of one of them picked
    // by how much it lights the pixel (RTPANRAYS), traced with the main trace (the native side's extra set 5), gathered into the
    // share of their light that gets through (RTPANTEMPORAL, filtered by RTSHADOWDN). TraceSix's copies of the game's area and
    // tube light shaders multiply it in (GiPanels.Swap.cs of each SPT version). The fill lights (m_Ambient) and the negative ones stay
    // as they are. The main picture only.
    //   "Tube And Panel Lamps": the lamps GiLamps found to stand in a tube or a flat panel (AddLamp) are in the same list, their shadows in
    // the same share. Their light is drawn here (Draw, GISixShape.shader) after the game's lighting, whose light pass leaves them out.
    internal static partial class GiPanels
    {
        private const string Dll = "TraceSixRT";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void RtSetExtraRefl(int set, int slot, IntPtr o, IntPtr d, IntPtr hit, IntPtr pick, IntPtr cell, IntPtr col, float[] c);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetExtraRide(int set, int slot, int ride);

        private const int Set = 5, Rows = 20;    // Rows: per panel in _GiPanels (RTPANRAYS says what they are)
        private const int PerFrame = 100;        // panels whose brightness is read again in a frame
        public static int Most = 128;            // panels a frame's rays choose from: those in view that light most
        public static int RaysPerPixel = 1;
        public static float HeldFrames = 16f;

        internal sealed class Panel
        {
            public AreaLight Area;
            public TubeLight Tube;
            public Light Lamp;                  // (one of the three)
            public bool IsTube, IsLamp;
            public Vector4 Spot;                 // a lamp's: the Light's place, 1 / its range squared
            public readonly List<Vector4> Helpers = new List<Vector4>();   // ... and those of the weak lights that go out with it (GiLamps.Helpers)
            public Vector3 Mid, X, Y, Z;         // the box it lights: its middle and half its sides
            public float Size, Power;            // its area, its brightness now (0: off)
        }

        private static readonly List<Panel> _panels = new List<Panel>();
        private static readonly List<Vector4> _data = new List<Vector4>();
        private static ComputeBuffer _all, _near;
        private static Vector2[] _picks = new Vector2[0];
        private static float[] _scores = new float[0];
        private static int _cursor, _count, _tubeCount, _lampCount, _lit;
        private static bool _lampsOn;            // the lamps are lit by their shape
        private static Material _lampMat;
        private static ComputeBuffer _lampLit;
        private const int MostOut = 256;         // (GISixLight's _GiShapedAt)
        private static Vector4[] _lampNow = new Vector4[0], _lampAt = new Vector4[0];
        private static int _out;                 // lights of the game's left out of the picture
        private static bool _areasOn, _tubesOn;  // the game's area / tube lights draw with our shader
        private static string _whyNot;           // ... or why they don't
        private static float _tellAt;

        private static RenderTexture _rayO, _rayD, _raw;
        private static readonly RenderTexture[] _hist = new RenderTexture[2], _m2 = new RenderTexture[2];
        internal static readonly RenderTexture[] Filtered = new RenderTexture[2];
        private static IntPtr _pRayO, _pRayD, _pRaw;
        private static int _cur, _hadFrame = -9;
        private static readonly bool[] _riding = new bool[4];
        private static Vector4 _p, _grid;
        private static readonly int IdPanels = Shader.PropertyToID("_GiPanels"), IdPick = Shader.PropertyToID("_GiPanelPick"), IdP = Shader.PropertyToID("_GiPanelP"),
            IdGrid = Shader.PropertyToID("_GiPanelGrid"), IdRayO = Shader.PropertyToID("_GiPanelRayO"), IdRayD = Shader.PropertyToID("_GiPanelRayD"),
            IdRaw = Shader.PropertyToID("_GiPanelRaw"), IdHist = Shader.PropertyToID("_GiPanelHist"), IdM2Hist = Shader.PropertyToID("_GiPanelM2Hist"),
            IdLit = Shader.PropertyToID("_GiShapeLit"), IdShare = Shader.PropertyToID("_GiShapeShare"), IdOut = Shader.PropertyToID("_GiShapedAt"), IdOutCount = Shader.PropertyToID("_GiShapedCount"), IdShapeSlice = Shader.PropertyToID("_GiShapeSlice"),
            IdVis = Shader.PropertyToID("_GiPanelVis"), IdCam = Shader.PropertyToID("_GiPanelCam"), IdSize = Shader.PropertyToID("_GiPanelSize");

        internal static int Count => _panels.Count;
        internal static int InUse => _count;

        //--- the map's panels ----------------------------------------------------------------------------------------------

        // At the raid's set-up.
        public static void Collect()
        {
            Reset();
            foreach (AreaLight l in GiUnity.FindInScenes<AreaLight>(true))
            {
                if (l.m_Ambient || l.m_Negative) continue;
#if SPT41
                // (one with a shadow map of the game's, or that draws a mesh of its own in place of its box: as the game has it)
                if (l.m_Shadows || l.ShadowRendererToDraw != null) continue;
#endif
                Shape(l, out Vector2 size, out Bounds box, out Matrix4x4 proj);
                // (the game gives it a scale of its own of 1 when it is first switched on)
                Transform t = l.transform;
                Matrix4x4 toWorld = Matrix4x4.TRS(t.localPosition, t.localRotation, Vector3.one);
                if (t.parent != null) toWorld = t.parent.localToWorldMatrix * toWorld;
                Matrix4x4 toLocal = toWorld.inverse;
                bool planes = l.ShadowCube != null && l.ShadowCube.gameObject.activeInHierarchy, inverted = l.InvertedShadowCube != null && l.InvertedShadowCube.gameObject.activeInHierarchy;
                Panel p = Add(toWorld, toLocal, size, box, l.m_Spot, proj * toLocal, l.m_Hardness, l.m_Angle, planes ? l.ShadowCube.transform : null, l.ShadowFeather, inverted ? l.InvertedShadowCube.transform : null, l.InvertedShadowFeather);
                p.Area = l;
                Look(p);
            }
            if (GiAssets.Tube != null)
                foreach (TubeLight l in GiUnity.FindInScenes<TubeLight>(true))
                {
                    if (l.m_Ambient || l.m_Negative) continue;
#if SPT41
                    if (l.ShadowRendererToDraw != null) continue;
#endif
                    Transform t = l.transform;
                    bool planes = l.ShadowCube != null && l.ShadowCube.gameObject.activeInHierarchy, inverted = l.InvertedShadowCube != null && l.InvertedShadowCube.gameObject.activeInHierarchy;
                    Panel p = AddTube(t.position, t.up, l.m_Length, l.m_Radius, l.m_Range, planes ? l.ShadowCube.transform : null, l.ShadowFeather, inverted ? l.InvertedShadowCube.transform : null, l.InvertedShadowFeather);
                    p.Tube = l;
                    Look(p);
                }
            Upload();
            _tellAt = Time.unscaledTime + 15f;
        }

        // Its size, the box it lights and a spot's projection from what the map stores (AreaLight.CalculateSize, GetFrustumBounds and
        // GetProjectionMatrix: one the game hasn't switched on yet doesn't know them)
        private static void Shape(AreaLight l, out Vector2 size, out Bounds box, out Matrix4x4 proj)
        {
            size = new Vector2(Mathf.Max(l.length * l.size, 0.001f), Mathf.Max(l.size, 0.001f));
            float depth = Mathf.Max(l.depth, 0f), tan = Mathf.Tan(l.m_Angle * 0.5f * Mathf.Deg2Rad), near = l.m_Angle == 0f ? 0f : size.y * 0.5f / tan;
            Vector3 clip = l.m_ClipBoxSize;
            proj = Matrix4x4.identity;
            if (!l.m_Spot)
            {
                clip = new Vector3(Mathf.Max(clip.x, size.x), Mathf.Max(clip.y, size.y), Mathf.Max(clip.z, depth));
                box = new Bounds(new Vector3(0f, 0f, 0.5f * clip.z), clip);
                return;
            }
            if (l.m_Angle == 0f)
            {
                box = new Bounds(Vector3.zero, new Vector3(size.x, size.y, depth));
                proj = Matrix4x4.Ortho(-0.5f * size.x, 0.5f * size.x, -0.5f * size.y, 0.5f * size.y, 0f, -depth);
                return;
            }
            float high = (near + depth) * tan * 2f;
            box = new Bounds(new Vector3(0f, 0f, 0.5f * depth), new Vector3(size.x * high / size.y, high, depth));
            Matrix4x4 from = Matrix4x4.identity;
            from.SetColumn(3, new Vector4(0f, 0f, near, 1f));
            proj = Matrix4x4.Perspective(l.m_Angle, size.x / size.y, near, near + depth) * Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * from;
        }

        private static void Look(Panel p)
        {
            p.Power = 0f;
            Vector4 c;
            if (p.IsLamp)
            {
                if (p.Lamp == null || !p.Lamp.isActiveAndEnabled) return;
                Color now = p.Lamp.color;
                p.Power = Mathf.Max((0.22f * now.r + 0.707f * now.g + 0.071f * now.b) * p.Lamp.intensity, 0f);
                return;
            }
            if (p.IsTube)
            {
                if (p.Tube == null || !p.Tube.isActiveAndEnabled || p.Tube.m_Intensity <= 0f) return;
                c = p.Tube.GetColor();
            }
            else
            {
                if (p.Area == null || !p.Area.isActiveAndEnabled || p.Area.m_Intensity <= 0f) return;
                c = p.Area.GetColor();
            }
            p.Power = Mathf.Max(0.22f * c.x + 0.707f * c.y + 0.071f * c.z, 0f);
        }

        // A panel facing +z of toWorld, size metres; box = what it lights, in its own space.
        internal static Panel Add(Matrix4x4 toWorld, Matrix4x4 toLocal, Vector2 size, Bounds box, bool spot, Matrix4x4 proj, float hardness, float angle,
            Transform planes, float feather, Transform inverted, float invertedFeather)
        {
            Vector3 Corner(float x, float y) => toWorld.MultiplyPoint3x4(new Vector3(size.x * x, size.y * y, 0.01f) * 0.5f);
            Vector3 b = box.size, c0 = Corner(1f, 1f), ex = Corner(1f, -1f) - c0, ey = Corner(-1f, 1f) - c0;
            // (the clip box as the game has it: it starts at the panel, whatever its bounds' middle)
            Matrix4x4 clip = spot ? proj : Matrix4x4.Ortho(-0.5f * b.x, 0.5f * b.x, -0.5f * b.y, 0.5f * b.y, 0f, -b.z) * toLocal;
            _data.Add(new Vector4(c0.x, c0.y, c0.z, (planes != null ? 1f : 0f) + (inverted != null ? 2f : 0f)));
            _data.Add(new Vector4(ex.x, ex.y, ex.z, hardness));
            _data.Add(new Vector4(ey.x, ey.y, ey.z, spot ? 2f * (float)Math.Atan(0.5f * angle) / Mathf.PI : 0f));
            for (int i = 0; i < 4; i++) _data.Add(clip.GetRow(i));
            _data.Add(new Vector4(feather, invertedFeather, 0f, 0f));
            AddPlanes(planes);
            AddPlanes(inverted);
            var p = new Panel { Mid = toWorld.MultiplyPoint3x4(new Vector3(0f, 0f, 0.5f * b.z)), X = toWorld.MultiplyVector(new Vector3(0.5f * b.x, 0f, 0f)),
                Y = toWorld.MultiplyVector(new Vector3(0f, 0.5f * b.y, 0f)), Z = toWorld.MultiplyVector(new Vector3(0f, 0f, 0.5f * b.z)),
                Size = ex.magnitude * ey.magnitude };
            _panels.Add(p);
            return p;
        }

        // A tube: its middle, the way it runs, metres (TubeLight.CalculateDefaultValues).
        internal static Panel AddTube(Vector3 mid, Vector3 up, float length, float radius, float range, Transform planes, float feather, Transform inverted, float invertedFeather)
        {
            length = Mathf.Max(length, 0f);
            radius = Mathf.Max(radius, 0.001f);
            float reach = Mathf.Max(Mathf.Max(range, 0f) + radius + 0.5f * (length - radius), 0.01f);
            Vector3 end = mid - up * (0.5f * length), along = up * length;
            _data.Add(new Vector4(end.x, end.y, end.z, 4f + (planes != null ? 1f : 0f) + (inverted != null ? 2f : 0f)));
            _data.Add(new Vector4(along.x, along.y, along.z, 1f / (reach * reach)));
            _data.Add(new Vector4(radius, 0f, 0f, 0f));
            for (int i = 0; i < 4; i++) _data.Add(Vector4.zero);
            _data.Add(new Vector4(feather, invertedFeather, 0f, 0f));
            AddPlanes(planes);
            AddPlanes(inverted);
            // (Size: the panel that would light as much halfway to its reach)
            var p = new Panel { IsTube = true, Mid = mid, X = new Vector3(reach, 0f, 0f), Y = new Vector3(0f, reach, 0f), Z = new Vector3(0f, 0f, reach), Size = 0.06f * reach * reach };
            _panels.Add(p);
            _tubeCount++;
            return p;
        }

        // A lamp lit from the rectangle it glows from (corner c, sides ex and ey), shining along n; gain = its light straight ahead against its
        // spotlight's. It fades with the distance as the game's lights do. own = the spotlight's range.
        internal static Panel AddLamp(Light lamp, Vector3 c, Vector3 ex, Vector3 ey, Vector3 n, Vector3 at, float range, float gain, float own)
        {
            float area = ex.magnitude * ey.magnitude;
            _data.Add(new Vector4(c.x, c.y, c.z, 8f));
            _data.Add(new Vector4(ex.x, ex.y, ex.z, 1f / (range * range)));
            _data.Add(new Vector4(ey.x, ey.y, ey.z, Mathf.PI * range * range / (25f * area)));
            _data.Add(new Vector4(n.x, n.y, n.z, gain));
            _data.Add(new Vector4(at.x, at.y, at.z, 0f));
            for (int i = 5; i < Rows; i++) _data.Add(Vector4.zero);
            Vector3 u = ex.normalized, v = ey.normalized;
            var p = new Panel { IsLamp = true, Lamp = lamp, Mid = at + n * (0.5f * range), X = u * range, Y = v * range, Z = n * (0.5f * range), Size = gain * range * range / 25f,
                Spot = new Vector4(at.x, at.y, at.z, 1f / (own * own)) };
            _panels.Add(p);
            _lampCount++;
            Look(p);
            return p;
        }

        // A cube's six faces: outward, and how far along (AreaLight.FillShadowCubePlanes)
        private static void AddPlanes(Transform cube)
        {
            if (cube == null)
            {
                for (int i = 0; i < 6; i++) _data.Add(Vector4.zero);
                return;
            }
            Vector3 at = cube.position, s = cube.lossyScale;
            void Face(Vector3 n, float side) => _data.Add(new Vector4(n.x, n.y, n.z, Vector3.Dot(at, n) + 0.5f * side));
            Face(-cube.forward, s.z);
            Face(cube.forward, s.z);
            Face(-cube.right, s.x);
            Face(cube.right, s.x);
            Face(-cube.up, s.y);
            Face(cube.up, s.y);
        }

        internal static void Upload()
        {
            _all?.Release();
            _near?.Release();
            _lampLit?.Release();
            _all = _near = _lampLit = null;
            if (_panels.Count == 0) return;
            _all = new ComputeBuffer(_data.Count, 16);
            _all.Upload(_data.ToArray());
            _near = new ComputeBuffer(Mathf.Max(Most, 1), 8);
            _picks = new Vector2[Mathf.Max(Most, 1)];
            _scores = new float[_picks.Length];
            _lampNow = new Vector4[_picks.Length];
            _lampAt = new Vector4[MostOut];
            _lampLit = new ComputeBuffer(_picks.Length, 16);
        }

        // The raid is over, or the mod goes off.
        public static void Reset()
        {
            Dress(false);
            _panels.Clear();
            _data.Clear();
            Upload();
            _cursor = _count = _tubeCount = _lampCount = _lit = 0;
            _lampsOn = false;
            Shader.SetGlobalFloat(IdOutCount, 0f);
            Shader.SetGlobalFloat(IdShapeSlice, GiLamps.NoSlice);
            _tellAt = 0f;
            _whyNot = null;
            for (int s = 0; s < 4; s++) Off(s);
            Free();
        }

        // Every frame in a raid: a few panels' brightness again (the game fades them by distance and switches them), and the game's
        // area lights on our shader while their shadows are traced.
        public static void Tick()
        {
            if (_panels.Count == 0) return;
            bool want = Wanted;
            LampsTick();
            if (Dressed) Shader.SetGlobalVector(IdCam, Vector4.zero);   // (this frame's share comes with this frame's rays, or there is none)
            Dress(want);
            if (_tellAt > 0f && Time.unscaledTime >= _tellAt) Tell(want);
            if (!want && !_lampsOn) return;
            for (int i = 0; i < PerFrame && i < _panels.Count; i++)
            {
                if (_cursor >= _panels.Count) _cursor = 0;
                Look(_panels[_cursor++]);
            }
        }

        // Whether the lamps are lit by their shape from this frame on
        private static void LampsTick()
        {
            _lampsOn = LampsWanted;
            GiLamps.ShapesLit(_lampsOn);
        }

        // Once a raid, some seconds in: whether they are traced, in the log.
        private static void Tell(bool want)
        {
            _tellAt = 0f;
            int lit = 0;
            foreach (Panel p in _panels) if (p.Power > 0f && !p.IsLamp) lit++;
            if (_lampCount > 0) Plugin.MyLog.LogInfo("[TraceSix] Tube And Panel Lamps: " + _lampCount + " lamps on this map; " + (_lampsOn ? _lit + " in view, lit by their shape." : "switched off, or ray-traced lamp shadows are not running."));
            if (_panels.Count == _lampCount) return;
            string there = "[TraceSix] Ray-Traced Panel Shadows: " + (_panels.Count - _tubeCount - _lampCount) + " glowing panels and " + _tubeCount + " tubes on this map, " + lit + " of them lit now; ";
            if (!want) Plugin.MyLog.LogInfo(there + "switched off.");
            else if (!Dressed) Plugin.MyLog.LogWarning(there + "NOT traced: " + (_whyNot ?? "the game's lights could not be taken over") + ".");
            else Plugin.MyLog.LogInfo(there + (Time.frameCount - _hadFrame <= 2 ? "traced, " + _count + " in view (" + _rayO.width + "x" + _rayO.height + " rays)." : "none in view.") + (_whyNot != null ? " Left as the game draws them: " + _whyNot + "." : "") + How());
        }

        private static bool Dressed => _areasOn || _tubesOn;
        private static bool RaysRun => GiConfig.On && GiConfig.RtTest.Value && !GiTest.RtOff && GiRt.Ready && GiRt.PictureRays;
        private static bool Wanted => RaysRun && GiConfig.RtPanels.Value && !GiTest.RtNoPanels && GiAssets.Panel != null;
        private static bool LampsWanted => _lampCount > 0 && RaysRun && GiConfig.RtShapes.Value && !GiTest.RtNoShapes && GiConfig.RtDirectLamps.Value && GiLightPass.Active;

        //--- a frame's rays (GiRtCamera) -----------------------------------------------------------------------------------

        // Before the frame is handed over (c = the main trace's constants): whether the panels' rays ride it.
        internal static bool Prepare(int slot, float[] c, Vector3 camPos, Plane[] view, int w, int h, bool can)
        {
            slot &= 3;
            _count = 0;
            _lit = 0;
            bool on = can && (Dressed || _lampsOn) && _panels.Count > 0 && Pick(camPos, view) && Ensure(w, h);
            if (!on)
            {
                Off(slot);
                if (Time.frameCount - _hadFrame > 600) Free();
                return false;
            }
            RtSetExtraRefl(Set, slot, _pRayO, _pRayD, _pRaw, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, c);
            RtSetExtraRide(Set, slot, 1);
            _riding[slot] = true;
            return true;
        }

        private static void Off(int slot)
        {
            if (_riding[slot]) { RtSetExtraRide(Set, slot, 0); _riding[slot] = false; }
        }

        // The panels whose light is in the picture, the ones that light most if there are too many
        private static bool Pick(Vector3 camPos, Plane[] view)
        {
            int n = 0, worst = 0;
            for (int i = 0; i < _panels.Count; i++)
            {
                Panel p = _panels[i];
                if (p.Power <= 0f && !p.IsLamp || !(p.IsLamp ? _lampsOn : p.IsTube ? _tubesOn : _areasOn) || !InView(p, view)) continue;
                // (a lamp that comes on is lit by its shape from its first frame, not by the game until Tick has come round to it)
                if (p.Power <= 0f)
                {
                    Look(p);
                    if (p.Power <= 0f) continue;
                }
                // (from the middle of its box: how much it lights there)
                float score = p.Power * p.Size / Mathf.Max((p.Mid - camPos).sqrMagnitude, 1f);
                int at = n;
                if (n < _picks.Length) n++;
                else if (score <= _scores[worst]) continue;
                else at = worst;
                _picks[at] = new Vector2(i, p.Power);
                _scores[at] = score;
                if (n < _picks.Length) continue;
                worst = 0;
                for (int k = 1; k < n; k++) if (_scores[k] < _scores[worst]) worst = k;
            }
            _count = n;
            if (n == 0) return false;
            if (_lampsOn) LampsNow(n);
            _near.Upload(_picks, 0, 0, n);
            return true;
        }

        // The lamps among them as they are this frame (one may flicker, or have gone out since it was looked at)
        private static void LampsNow(int n)
        {
            for (int i = 0; i < n; i++)
            {
                Panel p = _panels[(int)_picks[i].x];
                if (!p.IsLamp) continue;
                Look(p);
                _picks[i].y = p.Power;
                if (p.Power <= 0f || _lit >= _lampNow.Length) continue;
                Color c = p.Lamp.color * p.Lamp.intensity;
                _lampAt[_lit] = p.Spot;
                _lampNow[_lit++] = new Vector4(c.r, c.g, c.b, _picks[i].x);
            }
            _out = _lit;
            for (int i = 0; i < _lit; i++)
                foreach (Vector4 at in _panels[(int)_lampNow[i].w].Helpers)
                    if (_out < MostOut) _lampAt[_out++] = at;
            if (_lit > 0) _lampLit.Upload(_lampNow, 0, 0, _lit);
        }

        // Before the lamps' rays are chosen and the game's lighting (rays: this frame's trace carries theirs): both leave out the lamps drawn here.
        internal static void Before(CommandBuffer b, bool rays)
        {
            if (!rays) _lit = 0;
            if (_lampCount == 0) return;
            if (_lit > 0) b.SetGlobals(IdOut, _lampAt);
            b.SetGlobalFloat(IdOutCount, _lit > 0 ? _out : 0f);
            b.SetGlobalFloat(IdShapeSlice, _lit > 0 ? GiLamps.ShapeSlice : GiLamps.NoSlice);
        }

        // After it, the share published: their light, into the picture.
        internal static void Draw(CommandBuffer b)
        {
            if (_lampCount == 0) return;
            b.SetGlobalFloat(IdOutCount, 0f);   // (this picture's alone)
            b.SetGlobalFloat(IdShapeSlice, GiLamps.NoSlice);
            if (_lit == 0) return;
            if (_lampMat == null) _lampMat = new Material(GiAssets.Shape) { hideFlags = HideFlags.HideAndDontSave };
            GiGpuTimer.Pass(b, b.name, "tube and panel lamps");
            b.SetGlobalBuffer(IdPanels, _all);
            b.SetGlobalBuffer(IdLit, _lampLit);
            b.SetGlobalFloat(IdShare, 1f);
            b.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            b.DrawProcedural(Matrix4x4.identity, _lampMat, 0, MeshTopology.Triangles, 36, _lit);
        }

        private static bool InView(Panel p, Plane[] view)
        {
            for (int i = 0; i < view.Length; i++)
            {
                Vector3 n = view[i].normal;
                float reach = Mathf.Abs(Vector3.Dot(n, p.X)) + Mathf.Abs(Vector3.Dot(n, p.Y)) + Mathf.Abs(Vector3.Dot(n, p.Z));
                if (Vector3.Dot(n, p.Mid) + view[i].distance < -reach) return false;
            }
            return true;
        }

        private static bool Ensure(int w, int h)
        {
            int rays = Mathf.Clamp(RaysPerPixel, 1, 4), rw = (w + 1) / 2 * rays, rh = (h + 1) / 2;
            if (GiRtCamera.Created(_rayO) && GiRtCamera.Created(_rayD) && GiRtCamera.Created(_raw) && GiRtCamera.Created(_hist[0]) && GiRtCamera.Created(_hist[1])
                && GiRtCamera.Created(_m2[0]) && GiRtCamera.Created(_m2[1]) && _rayO.width == rw && _rayO.height == rh && _hist[0].width == w && _hist[0].height == h) return true;
            Free();
            _rayO = GiRtCamera.Target("TraceSixRT Panel Ray Starts", rw, rh, RenderTextureFormat.ARGBHalf);
            _rayD = GiRtCamera.Target("TraceSixRT Panel Ray Directions", rw, rh, RenderTextureFormat.ARGBHalf);
            _raw = GiRtCamera.Target("TraceSixRT Panels Traced", rw, rh, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++) _hist[i] = GiRtCamera.Target("TraceSixRT Panel Shadow " + i, w, h, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++) _m2[i] = GiRtCamera.Target("TraceSixRT Panel Shadow Moments " + i, w, h, RenderTextureFormat.RHalf);
            if (_rayO == null || _rayD == null || _raw == null || _hist[0] == null || _hist[1] == null || _m2[0] == null || _m2[1] == null) return false;
            // (nothing in the way until its first rays are in)
            var cmd = new CommandBuffer { name = "TraceSix Panel Shadows Clear" };
            cmd.SetRenderTarget(_raw);
            cmd.ClearRenderTarget(false, true, Color.white);
            GiGpuTimer.Run(cmd);
            cmd.Release();
            _pRayO = _rayO.GetNativeTexturePtr();
            _pRayD = _rayD.GetNativeTexturePtr();
            _pRaw = _raw.GetNativeTexturePtr();
            _hadFrame = -9;
            return _pRayO != IntPtr.Zero && _pRayD != IntPtr.Zero && _pRaw != IntPtr.Zero;
        }

        private static void Free()
        {
            void Let(ref RenderTexture rt)
            {
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
                rt = null;
            }
            Let(ref _rayO);
            Let(ref _rayD);
            Let(ref _raw);
            for (int i = 0; i < 2; i++) { Let(ref _hist[i]); Let(ref _m2[i]); Let(ref Filtered[i]); }
            _pRayO = _pRayD = _pRaw = IntPtr.Zero;
        }

        // The rays made (with the other rays of the frame).
        internal static void Rays(CommandBuffer b, Material mat, int pass, bool hasPrev)
        {
            GiGpuTimer.Pass(b, b.name, "panel rays made");
            int phase = Time.frameCount & 3, rays = Mathf.Clamp(RaysPerPixel, 1, 4);
            _p = new Vector4(phase == 1 || phase == 2 ? 1f : 0f, phase == 1 || phase == 3 ? 1f : 0f, Time.frameCount & 1023, _count);
            _grid = new Vector4(_rayO.width / rays, _rayO.height, rays, hasPrev && Time.frameCount - _hadFrame <= 1 ? HeldFrames : 0f);
            b.SetGlobalBuffer(IdPanels, _all);
            b.SetGlobalBuffer(IdPick, _near);
            b.SetGlobalVector(IdP, _p);
            b.SetGlobalVector(IdGrid, _grid);
            b.SetRenderTarget(GiMrt.Of(_rayO, _rayD), _rayO);
            b.DrawProcedural(Matrix4x4.identity, mat, pass, MeshTopology.Triangles, 3);
        }

        // Their answers in: this frame's share, unfiltered (m2 = its second moments, RTSHADOWDN's).
        internal static RenderTexture Gather(CommandBuffer b, Material mat, int pass, out RenderTexture m2)
        {
            GiGpuTimer.Pass(b, b.name, "panel shadows: history");
            int was = _cur;
            _cur ^= 1;
            b.SetGlobalVector(IdP, _p);
            b.SetGlobalVector(IdGrid, _grid);
            b.SetGlobalTexture(IdRayO, _rayO);
            b.SetGlobalTexture(IdRayD, _rayD);
            b.SetGlobalTexture(IdRaw, _raw);
            b.SetGlobalTexture(IdHist, _hist[was]);
            b.SetGlobalTexture(IdM2Hist, _m2[was]);
            b.SetRenderTarget(GiMrt.Of(_hist[_cur], _m2[_cur]), _hist[_cur]);
            b.DrawProcedural(Matrix4x4.identity, mat, pass, MeshTopology.Triangles, 3);
            _hadFrame = Time.frameCount;
            m2 = _m2[_cur];
            return _hist[_cur];
        }

        // For the area and tube lights drawn after it (GISixPanel.shader, GISixTube.shader): this camera's.
        internal static void Publish(CommandBuffer b, RenderTexture share, Vector3 camPos)
        {
            b.SetGlobalTexture(IdVis, share);
            b.SetGlobalVector(IdSize, new Vector4(share.width, share.height, 0f, 0f));
            b.SetGlobalVector(IdCam, new Vector4(camPos.x, camPos.y, camPos.z, 1f));
        }

        // Nothing traced for this frame: the lights as the game draws them.
        internal static void None(CommandBuffer b) => b.SetGlobalVector(IdCam, Vector4.zero);
    }
}
