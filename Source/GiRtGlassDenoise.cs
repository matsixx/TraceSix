// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "Denoise Glass Reflections": the light of the glass rays (GiRtGameGlassRefl: the game's windows and the held gun's scope glass)
    // picks one lamp and one point of the sun a frame. Kept over frames and smoothed here before the glass reads it, as ReflectSix
    // does its own rays' - which it can't do for these: it works on the picture's surfaces, and glass is not one of them.
    // The passes: GISixGlassDenoise.cginc (RTGLASSKEEP, RTGLASSSMOOTH).
    internal static class GiRtGlassDenoise
    {
        public static float Frames = 24f;   // the most frames a ray's light is kept over

        private static readonly RenderTexture[] _light = new RenderTexture[2], _info = new RenderTexture[2];
        private static RenderTexture _out;
        private static int _cur, _lastFrame = -10;
        private static Material _mat;
        private static int _keep = -1, _smooth = -1;
        private static Matrix4x4 _prevW2V, _prevGlass;
        private static Vector4 _prevUV;
        private static Vector3 _prevCam;
        private static bool _hadGlass;
        private static readonly int IdLight = Shader.PropertyToID("_GiGlassDnLight"), IdO = Shader.PropertyToID("_GiGlassDnO"),
            IdD = Shader.PropertyToID("_GiGlassDnD"), IdHist = Shader.PropertyToID("_GiGlassDnHist"), IdInfo = Shader.PropertyToID("_GiGlassDnInfo"),
            IdGrid = Shader.PropertyToID("_GiGlassDnGrid"), IdP = Shader.PropertyToID("_GiGlassDnP"), IdMove = Shader.PropertyToID("_GiGlassDnMove"),
            IdUV = Shader.PropertyToID("_GiGlassDnUV"), IdPrevUV = Shader.PropertyToID("_GiGlassDnPrevUV"), IdW2V = Shader.PropertyToID("_GiGlassDnW2V"),
            IdPrevW2V = Shader.PropertyToID("_GiGlassDnPrevW2V"), IdLensMove = Shader.PropertyToID("_GiGlassDnLensMove");

        // light: RTREFLSHADE's out; o, d: the rays handed over (the glass's from row on, layers x gh of them); glass: the scope
        // glass's pose, when it has rays this frame. Returns the smoothed light (from row 0), or null: not done.
        internal static RenderTexture Run(CommandBuffer cb, Material mat, RenderTexture light, RenderTexture o, RenderTexture d, int row, int gw, int gh,
                                          int layers, Vector3 cam, Matrix4x4 w2v, Matrix4x4 proj, Matrix4x4? glass)
        {
            if (!GiConfig.RtGlassDenoise.Value || GiTest.RtNoGlassDenoise || mat == null) { Free(); return null; }
            if (mat != _mat) { _mat = mat; _keep = mat.FindPass("RTGLASSKEEP"); _smooth = mat.FindPass("RTGLASSSMOOTH"); }
            if (_keep < 0 || _smooth < 0 || !Ensure(gw, gh * layers)) return null;
            bool had = _lastFrame == Time.frameCount - 1;
            Vector4 uv = GiRtCamera.UVToView(proj);
            int prev = _cur;
            _cur = 1 - _cur;
            cb.SetGlobalTexture(IdLight, light);
            cb.SetGlobalTexture(IdO, o);
            cb.SetGlobalTexture(IdD, d);
            cb.SetGlobalVector(IdGrid, new Vector4(gw, gh, row, layers));
            cb.SetGlobalVector(IdP, new Vector4(Mathf.Clamp(Frames, 1f, 60f), had ? 1f : 0f, GiRtGameGlassRefl.RayLength, 0f));
            cb.SetGlobalVector(IdMove, had ? cam - _prevCam : Vector3.zero);
            cb.SetGlobalVector(IdUV, uv);
            cb.SetGlobalVector(IdPrevUV, had ? _prevUV : uv);
            cb.SetGlobalMatrix(IdW2V, w2v);
            cb.SetGlobalMatrix(IdPrevW2V, had ? _prevW2V : w2v);
            // (a point of the glass from this camera -> the world -> the glass -> where the glass was -> from the last camera)
            cb.SetGlobalMatrix(IdLensMove, had && _hadGlass && glass.HasValue
                ? Matrix4x4.Translate(-_prevCam) * _prevGlass * glass.Value.inverse * Matrix4x4.Translate(cam) : Matrix4x4.identity);
            cb.SetGlobalTexture(IdHist, _light[prev]);
            cb.SetGlobalTexture(IdInfo, _info[prev]);
            cb.SetRenderTarget(GiMrt.Of(_light[_cur], _info[_cur]), _light[_cur]);
            cb.DrawProcedural(Matrix4x4.identity, mat, _keep, MeshTopology.Triangles, 3);
            cb.SetGlobalTexture(IdHist, _light[_cur]);
            cb.SetGlobalTexture(IdInfo, _info[_cur]);
            cb.SetRenderTarget(_out);
            cb.DrawProcedural(Matrix4x4.identity, mat, _smooth, MeshTopology.Triangles, 3);
            _prevW2V = w2v;
            _prevUV = uv;
            _prevCam = cam;
            _hadGlass = glass.HasValue;
            if (_hadGlass) _prevGlass = glass.Value;
            _lastFrame = Time.frameCount;
            return _out;
        }

        private static bool Ensure(int w, int h)
        {
            if (_out != null && _out.IsCreated() && _light[0].IsCreated() && _light[1].IsCreated() && _info[0].IsCreated() && _info[1].IsCreated()
                && _out.width == w && _out.height == h) return true;
            Free();
            for (int i = 0; i < 2; i++)
            {
                _light[i] = GiRtCamera.Target("TraceSixRT Glass Light Kept " + i, w, h, RenderTextureFormat.ARGBHalf);
                _info[i] = GiRtCamera.Target("TraceSixRT Glass Light Info " + i, w, h, RenderTextureFormat.ARGBHalf);
            }
            _out = GiRtCamera.Target("TraceSixRT Glass Light", w, h, RenderTextureFormat.ARGBHalf);
            _lastFrame = -10;
            return _out.IsCreated();
        }

        internal static void Free()
        {
            if (_out == null) return;
            foreach (RenderTexture rt in new[] { _light[0], _light[1], _info[0], _info[1], _out })
                if (rt != null) { rt.Release(); Object.Destroy(rt); }
            _light[0] = _light[1] = _info[0] = _info[1] = _out = null;
            _lastFrame = -10;
        }
    }
}
