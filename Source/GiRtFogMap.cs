// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // FogSix's light shafts while the map is out of the game's sun shadow (GiSunWorld): that shadow map would hold only
    // the grass. A sun shadow map traced instead: orthographic along the sun over the camera, Size x Size texels, a ray each
    // straight down the sun from a plane SunMapHeight m toward it (CSSunMap, the native side's extra set 1, riding the main
    // trace's hand-over), x = how far it went before the map or a character stopped it. It reaches FogSix's Shadow Distance
    // (FogSix says it each frame: _FogSixShadowReach / _FogSixShadowFrame) - every point that near the camera falls inside it.
    // FogSix reads it (_TraceSixSunMap*) in place of its cascades. Flat screen only, as the sun's rays.
    internal static class GiRtFogMap
    {
        private const string Dll = "TraceSixRT";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetExtraSun(int set, int slot, IntPtr sunO, IntPtr sunOut, IntPtr sunTint, float[] c);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtSetExtraRide(int set, int slot, int ride);

        private const int Set = 1;
        public static int Size = 1024;               // texels a side: 2 x the reach over this = a texel's width
        public static float RetiltDegrees = 0.25f;   // the sun's direction is held until it has turned this far (no swimming texels)
        public static bool Enabled = true;
        public static int RowsApart = 4;             // a frame where neither the sun nor the texel grid moved traces every Nth row (in turn): 4 at the least
        // ... and more rows apart at a high frame rate: such a map is traced whole about this often a second (what changes in it
        // then is only what moves, and the shafts are soft). 0 = every RowsApart frames, whatever the frame rate.
        public static float RefreshesPerSecond = 7.5f;
        public static int MostRowsApart = 32;
        public static int CentreTexels = 8;          // the map's centre moves in steps of this many texels (4.7 m at FogSix's 300 m reach)
        public static float AlongStep = 8f;          // ... and along the sun in steps of this (m)
        private static bool _held;
        private static int _nFrames, _nWhole, _nCentre, _nReach, _nSun, _nCameOn;
        private static float _sayAt, _saidStep;
        private static float _heldA, _heldB, _heldL, _heldStep;
        private static Vector3 _heldSun;

        private static int _rows = 4, _row;          // this round's rows apart, the row of it this frame traces
        private static RenderTexture _map;
        private static IntPtr _mapPtr;
        private static readonly float[] _c = new float[32];   // (the native side reads 32: kConst)
        private static readonly bool[] _riding = new bool[4];
        private static Vector3 _sun, _lastSun, _lastC;
        private static bool _on, _said, _fresh;
        private static readonly int IdMap = Shader.PropertyToID("_TraceSixSunMap"), IdOn = Shader.PropertyToID("_TraceSixSunMapOn"),
            IdC = Shader.PropertyToID("_TraceSixSunMapC"), IdX = Shader.PropertyToID("_TraceSixSunMapX"),
            IdY = Shader.PropertyToID("_TraceSixSunMapY"), IdZ = Shader.PropertyToID("_TraceSixSunMapZ"),
            IdReach = Shader.PropertyToID("_FogSixShadowReach"), IdAsked = Shader.PropertyToID("_FogSixShadowFrame");

        // GiRtCamera, before the frame is handed over (main = its constants, set by now): this frame's map riding the trace, or none.
        internal static void Prepare(int slot, float[] main, Vector3 camPos, bool can)
        {
            slot &= 3;
            float reach = Shader.GetGlobalFloat(IdReach);
            Light sunL = GiProbes.Sun;
            bool want = can && Enabled && !GiTest.RtNoFogMap && GiRt.Ready && GiSunWorld.RaysOwnSun && reach > 0f && Time.frameCount - Shader.GetGlobalFloat(IdAsked) <= 2f
                        && sunL != null && sunL.isActiveAndEnabled && EnsureMap();
            if (!want)
            {
                Off(slot);
                return;
            }

            Vector3 toSun = -sunL.transform.forward;
            if (_sun == Vector3.zero || Vector3.Angle(toSun, _sun) > RetiltDegrees) _sun = toSun;
            Vector3 s = _sun;
            Vector3 tx = Vector3.Cross(Mathf.Abs(s.y) > 0.99f ? Vector3.right : Vector3.up, s).normalized, ty = Vector3.Cross(s, tx);
            float R = Mathf.Clamp(reach, 10f, 300f), T = 2f * R / Size;
            float H = Mathf.Max(main[20], 100f), L = H + R + 10f;
            // The centre on the texel grid across the sun (the camera moving does not slide the texels), in steps of CentreTexels,
            // and along the sun in steps of AlongStep. Every move of it is the whole map traced anew (a million rays), so it is
            // held until the camera is 3/4 of a step off it: followed exactly along the sun, a camera that moved at all - walking,
            // or its sway standing still - traced the whole map every frame. (FogSix reads its cascades past the map's edge.)
            float step = Mathf.Max(CentreTexels, 1) * T, alongStep = Mathf.Max(AlongStep, 0.01f);
            float da = Vector3.Dot(camPos, tx), db = Vector3.Dot(camPos, ty), dl = Vector3.Dot(camPos, s);
            bool anew = !_held || s != _heldSun || step != _heldStep;
            if (anew || Mathf.Abs(da - _heldA) > 0.75f * step) _heldA = Mathf.Round(da / step) * step;
            if (anew || Mathf.Abs(db - _heldB) > 0.75f * step) _heldB = Mathf.Round(db / step) * step;
            if (anew || Mathf.Abs(dl - _heldL) > 0.75f * alongStep) _heldL = Mathf.Round(dl / alongStep) * alongStep;
            _held = true;
            _heldSun = s;
            _heldStep = step;
            Vector3 C = tx * _heldA + ty * _heldB + s * _heldL;

            Array.Clear(_c, 0, _c.Length);
            _c[0] = s.x; _c[1] = s.y; _c[2] = s.z; _c[3] = 1f;
            _c[4] = Size; _c[5] = Size; _c[6] = Time.frameCount & 0xffff; _c[7] = main[7];   // (Cover: cutouts without a texture)
            _c[8] = C.x; _c[9] = C.y; _c[10] = C.z;
            _c[12] = tx.x * T; _c[13] = tx.y * T; _c[14] = tx.z * T; _c[15] = H;
            _c[16] = ty.x * T; _c[17] = ty.y * T; _c[18] = ty.z * T; _c[19] = L;
            _c[20] = main[20];
            _c[24] = main[24]; _c[25] = main[25]; _c[26] = main[26]; _c[27] = main[27];   // (the materials, as the main trace's)
            _c[29] = 1f;
            // the whole map when it moved (or is new), else a share of its rows: what changes then is only what moves (trees,
            // characters), and the fog's shafts are soft
            bool whole = _fresh || !_on || C != _lastC || s != _lastSun || RowsApart <= 1;
            // (Debug Log: how often the whole map is traced, and what for)
            _nFrames++;
            if (whole)
            {
                _nWhole++;
                if (_fresh || !_on) _nCameOn++;
                else if (s != _lastSun) _nSun++;
                else if (step != _saidStep) _nReach++;
                else if (C != _lastC) _nCentre++;
            }
            _saidStep = step;
            if (GiConfig.DebugLog.Value && Time.unscaledTime >= _sayAt)
            {
                _sayAt = Time.unscaledTime + 5f;
                Plugin.MyLog.LogInfo("[TraceSix] Fog sun map: the whole map traced on " + _nWhole + " of " + _nFrames + " frames (its centre moved "
                    + _nCentre + ", FogSix's reach changed " + _nReach + ", the sun turned " + _nSun + ", it came on " + _nCameOn + "); else every "
                    + _rows + "th row; reach " + R.ToString("F0") + " m, a step " + step.ToString("F1") + " m.");
                _nFrames = _nWhole = _nCentre = _nReach = _nSun = _nCameOn = 0;
            }
            _fresh = false;
            _lastC = C;
            _lastSun = s;
            // (a round's rows apart are fixed when it starts, so every row has its turn in it)
            if (whole) _row = 0;
            else if (_row == 0)
                _rows = RefreshesPerSecond > 0f && !GiTest.RtFogUnpaced && Time.smoothDeltaTime > 0f
                    ? Mathf.Clamp(Mathf.RoundToInt(1f / (Time.smoothDeltaTime * RefreshesPerSecond)), RowsApart, Mathf.Max(MostRowsApart, RowsApart))
                    : RowsApart;
            _c[11] = whole ? -1f : _row;
            _c[22] = Mathf.Max(_rows, 1);
            if (!whole) _row = (_row + 1) % Mathf.Max(_rows, 1);
            RtSetExtraSun(Set, slot, IntPtr.Zero, _mapPtr, IntPtr.Zero, _c);
            RtSetExtraRide(Set, slot, 1);
            _riding[slot] = true;

            // for FogSix: a point q's texel = (dot(q - C, X.xyz) + X.w, dot(q - C, Y.xyz) + Y.w), how far down the sun's ray it is
            // = dot(q - C, Z.xyz) + Z.w; lit where that is short of the map's
            float k = 1f / (T * Size);
            Shader.SetGlobalTexture(IdMap, _map);
            Shader.SetGlobalVector(IdC, new Vector4(C.x, C.y, C.z, R));
            Shader.SetGlobalVector(IdX, new Vector4(tx.x * k, tx.y * k, tx.z * k, 0.5f));
            Shader.SetGlobalVector(IdY, new Vector4(ty.x * k, ty.y * k, ty.z * k, 0.5f));
            Shader.SetGlobalVector(IdZ, new Vector4(-s.x, -s.y, -s.z, H));
            Shader.SetGlobalFloat(IdOn, 1f);
            _on = true;
            if (!_said)
            {
                _said = true;
                Plugin.LogDetail("[TraceSix] FogSix's light shafts: a ray-traced sun shadow map (" + Size + " x " + Size + " rays over " + (2f * R).ToString("F0")
                    + " m, a texel " + (T * 100f).ToString("F0") + " cm), the game's holding only the grass.");
            }
        }

        private static void Off(int slot)
        {
            if (_riding[slot]) { RtSetExtraRide(Set, slot, 0); _riding[slot] = false; }
            if (_on) { _on = false; Shader.SetGlobalFloat(IdOn, 0f); }
        }

        private static bool EnsureMap()
        {
            if (_map != null && _map.IsCreated() && _map.width == Size) return true;
            Free();
            _map = new RenderTexture(Size, Size, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
                { name = "TraceSixRT Fog Sun Map", useMipMap = false, autoGenerateMips = false, filterMode = FilterMode.Point,
                  wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            if (!_map.Create()) { Free(); return false; }
            _fresh = true;
            // (nothing in the way until its first trace is in)
            var cmd = new CommandBuffer { name = "TraceSix Fog Sun Map Clear" };
            cmd.SetRenderTarget(_map);
            cmd.ClearRenderTarget(false, true, new Color(1e6f, 0f, 0f, 0f));
            GiGpuTimer.Run(cmd);
            cmd.Release();
            _mapPtr = _map.GetNativeTexturePtr();
            return _mapPtr != IntPtr.Zero;
        }

        private static void Free()
        {
            if (_map != null) { _map.Release(); UnityEngine.Object.Destroy(_map); }
            _map = null;
            _mapPtr = IntPtr.Zero;
        }

        // The raid is over.
        internal static void EndRaid()
        {
            for (int s = 0; s < 4; s++) Off(s);
            Free();
            _sun = Vector3.zero;
            _held = false;
            _said = false;
        }
    }
}
