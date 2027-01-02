// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using RenderStackStructure.Features.CustomLights;
using UnityEngine;

namespace TraceSix.Source
{
    // The game's area and tube lights on TraceSix's shaders, as SPT 5.0's game has them: one material for all of a kind, drawn all at
    // once or one by one (our shaders have the passes of both ways). The draws are recorded once and kept: recorded again with the
    // shader of now.
    internal static partial class GiPanels
    {
        private static Material _areaMat, _tubeMat;
        private static Shader _areaTheirs, _tubeTheirs;
        private static int _nextTry;
        private static readonly int IdStencil = Shader.PropertyToID("_StencilValue");

        private static void Dress(bool on)
        {
            if (!on)
            {
                if (_areasOn && _areaMat != null && _areaTheirs != null) PutAreas(GiSky.Feature<AreaLightFeature>(), _areaTheirs);
                if (_tubesOn && _tubeMat != null && _tubeTheirs != null) PutTubes(GiSky.Feature<TubeLightFeature>(), _tubeTheirs);
                _areasOn = _tubesOn = false;
                _areaMat = _tubeMat = null;
                _areaTheirs = _tubeTheirs = null;
                _nextTry = 0;
                return;
            }
            bool areas = _panels.Count > _tubeCount, tubes = _tubeCount > 0;
            _areasOn &= _areaMat != null;
            _tubesOn &= _tubeMat != null;
            if (_areasOn == areas && _tubesOn == tubes || Time.frameCount < _nextTry) return;
            _nextTry = Time.frameCount + 60;
            _whyNot = null;
            if (areas && !_areasOn)
            {
                AreaLightFeature f = GiSky.Feature<AreaLightFeature>();
                if (f == null) _whyNot = "the game's renderer has no area lights";
                else if (f._material == null) _whyNot = "the game's area lights have no material";
                else
                {
                    _areaMat = f._material;
                    _areaTheirs = _areaMat.shader;
                    PutAreas(f, GiAssets.Panel);
                    _areasOn = true;
                }
            }
            if (tubes && !_tubesOn)
            {
                TubeLightFeature f = GiSky.Feature<TubeLightFeature>();
                if (f == null) _whyNot = "the game's renderer has no tube lights";
                else if (f._material == null) _whyNot = "the game's tube lights have no material";
                else
                {
                    _tubeMat = f._material;
                    _tubeTheirs = _tubeMat.shader;
                    PutTubes(f, GiAssets.Tube);
                    _tubesOn = true;
                }
            }
        }

        private static void PutAreas(AreaLightFeature f, Shader shader)
        {
            Put(_areaMat, shader);
            // (the tables it was given: neither shader names them among its properties)
            _areaMat.SetTexture(AreaLightFeature.TransformInvDiffuseId, AreaLightFeature._transformInvTextureDiffuse);
            _areaMat.SetTexture(AreaLightFeature.TransformInvSpecularId, AreaLightFeature._transformInvTextureSpecular);
            _areaMat.SetTexture(AreaLightFeature.AmpDiffAmpSpecFresnelId, AreaLightFeature._ampDiffAmpSpecFresnel);
            var all = f?._renderers;
            for (int i = 0; all != null && i < all.Count; i++) all[i]._hasRecorded = false;
        }

        private static void PutTubes(TubeLightFeature f, Shader shader)
        {
            Put(_tubeMat, shader);
            var all = f?._renderers;
            for (int i = 0; all != null && i < all.Count; i++) all[i]._hasRecorded = false;
        }

        private static void Put(Material mat, Shader shader)
        {
            bool instancing = mat.enableInstancing;
            mat.shader = shader;
            mat.enableInstancing = instancing;
            mat.SetFloat(IdStencil, 192f);   // (for the drawing one by one: the game sets it once, when it makes the material)
        }

        // For the log: what draws them, and whether that has been recorded since the swap.
        private static string How()
        {
            string s = "";
            if (_areasOn)
            {
                AreaLightFeature f = GiSky.Feature<AreaLightFeature>();
                int drawn = 0;
                for (int i = 0; f != null && i < f._renderers.Count; i++) if (f._renderers[i]._hasRecorded) drawn++;
                s += " Panels: " + Class(f?._drawer) + ", " + drawn + " of " + f?._renderers.Count + " cameras, " + (_areaMat.shader == GiAssets.Panel ? "our shader" : "ANOTHER shader") + ".";
            }
            if (_tubesOn)
            {
                TubeLightFeature f = GiSky.Feature<TubeLightFeature>();
                int drawn = 0;
                for (int i = 0; f != null && i < f._renderers.Count; i++) if (f._renderers[i]._hasRecorded) drawn++;
                s += " Tubes: " + Class(f?._drawer) + ", " + drawn + " of " + f?._renderers.Count + " cameras, " + (_tubeMat.shader == GiAssets.Tube ? "our shader" : "ANOTHER shader") + ".";
            }
            return s;
        }

        private static string Class(IIl2CppObjectBase o) => o == null ? "drawn by nothing" : "drawn by " + Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(IL2CPP.il2cpp_object_get_class(o.Pointer)));
    }
}
