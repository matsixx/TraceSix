// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using UnityEngine;

namespace TraceSix.Source
{
    // "Painted Shadows": the dark see-through sheets a map's artists laid under vents, pipes and furniture to stand for shadows
    // (materials decal_shdw_*; about 1,900 sheets on the Lab, hardly any elsewhere). They cover the surface's colour as far as
    // _Color's alpha says and the light already on it (its glow, the ambient light) as far as _EmissionColor's does: the few materials
    // they share get the setting's share of both.
    internal static class GiPaintedShadows
    {
        private const string Name = "decal_shdw";
        private static readonly List<(Material mat, int id, Color theirs)> _found = new List<(Material mat, int id, Color theirs)>();
        private static readonly int[] _ids = { Shader.PropertyToID("_Color"), Shader.PropertyToID("_EmissionColor") };
        private static float _is = 1f;

        // At the raid's set-up. (What glows by itself in the same round: GiGlow.)
        public static void Collect()
        {
            Reset();
            GiGlow.Reset();
            int count = 0;
            foreach (Material m in GiUnity.FindAll<Material>())
            {
                string name = m.name;
                if (name.IndexOf(Name, System.StringComparison.OrdinalIgnoreCase) < 0)
                {
                    GiGlow.Look(m, name);
                    continue;
                }
                count++;
                foreach (int id in _ids) if (m.HasProperty(id)) _found.Add((m, id, m.GetColor(id)));
            }
            if (count > 0) Plugin.LogDetail("[TraceSix] Painted shadows: " + count + " materials (Painted Shadows: " + GiConfig.PaintedShadows.Value + ").");
            GiGlow.Looked();
        }

        // The raid is over, or the mod goes off: as the game has them.
        public static void Reset()
        {
            Set(1f);
            _found.Clear();
        }

        public static void Tick()
        {
            float want = GiConfig.On ? Mathf.Clamp01(GiConfig.PaintedShadows.Value) : 1f;
            if (want != _is) Set(want);
        }

        private static void Set(float share)
        {
            if (share != _is)
                foreach ((Material mat, int id, Color theirs) in _found)
                    if (mat != null) mat.SetColor(id, new Color(theirs.r, theirs.g, theirs.b, theirs.a * share));
            _is = share;
        }
    }
}
