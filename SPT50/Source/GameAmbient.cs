// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using RenderStackStructure.AmbientLightStructure;
using UnityEngine;

namespace TraceSix.Source
{
    // The game's own indirect light is one flat term: its "Custom Ambient" pass adds sky SH x surface
    // colour to every pixel. The probe light replaces that term, so it has to be off while the probes light
    // the picture. The pass reads the SH as shader globals (_SHAr.. _SHC); a value set on its MATERIAL takes
    // precedence over a global, so zeros on the material switch the term off and leave the rest of the pass
    // (reflections) alone, whichever shader the material runs (the game's or AOSix's port). Its flat part on pale surfaces goes the
    // same way, by the sun direction it reads (GiGlow).
    //
    // Each camera has a material of its own. A value once set on a material cannot be unset: from then on its copy has to
    // follow the globals, which Sync() does every frame.
    internal static class GameAmbient
    {
        private static readonly int[] Ids =
        {
            Shader.PropertyToID("_SHAr"), Shader.PropertyToID("_SHAg"), Shader.PropertyToID("_SHAb"),
            Shader.PropertyToID("_SHBr"), Shader.PropertyToID("_SHBg"), Shader.PropertyToID("_SHBb"), Shader.PropertyToID("_SHC")
        };

        private static readonly int IdReflection = Shader.PropertyToID("_ReflectionIntensity");
        private static bool _logged;
        private static readonly Dictionary<IntPtr, Material> _touched = new Dictionary<IntPtr, Material>();
        private static readonly List<IntPtr> _gone = new List<IntPtr>();
        private static readonly Vector4[] _now = new Vector4[7];

        // Before a camera this mod lights renders.
        public static void Zero(Camera camera)
        {
            Material material = GiSlots.FeatureOn<AmbientLightRenderer>(camera)?._screenAmbientMaterial;
            if (material == null) return;
            _touched[material.Pointer] = material;
            foreach (int id in Ids) material.SetVector(id, Vector4.zero);
            if (GiGlow.FlatSun(out Vector4 sun)) material.SetVector(GiGlow.IdSun, sun);
            if (_logged) return;
            _logged = true;
            Plugin.LogDetail("[TraceSix] Game ambient: sky term of '" + material.shader.name + "' is replaced by the probe light on '" + camera.name + "'.");
        }

        // How strongly the game adds its sky reflection in this camera's picture (1 with its SSR on, else by how wet it is).
        public static float SkyReflection(Camera camera)
        {
            Material material = GiSlots.FeatureOn<AmbientLightRenderer>(camera)?._screenAmbientMaterial;
            return material == null ? 0f : material.GetFloat(IdReflection);
        }

        // After it has rendered.
        public static void Restore() => Sync();

        // Every frame: materials this has ever written to carry the game's current values.
        public static void Sync()
        {
            if (_touched.Count == 0) return;
            for (int i = 0; i < Ids.Length; i++) _now[i] = Shader.GetGlobalVector(Ids[i]);
            Vector4 sun = Shader.GetGlobalVector(GiGlow.IdSun);
            _gone.Clear();
            foreach (KeyValuePair<IntPtr, Material> entry in _touched)
            {
                if (entry.Value.Gone())
                {
                    _gone.Add(entry.Key);
                    continue;
                }
                for (int i = 0; i < Ids.Length; i++) entry.Value.SetVector(Ids[i], _now[i]);
                entry.Value.SetVector(GiGlow.IdSun, sun);
            }
            foreach (IntPtr key in _gone) _touched.Remove(key);
        }
    }
}
