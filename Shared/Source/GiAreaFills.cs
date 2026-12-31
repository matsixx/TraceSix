// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using UnityEngine;

namespace TraceSix.Source
{
#if SPT50
    // (the game has two of each; its maps use these)
    using AreaLight = RenderStackStructure.Features.CustomLights.AreaLight;
    using BaseLight = RenderStackStructure.Features.CustomLights.BaseLight;
    using TubeLight = RenderStackStructure.Features.CustomLights.TubeLight;
#endif

    // "Map Fill Lights": the area and tube lights a map's artists put up to stand for bounced light (m_Ambient; the Lab has over
    // 500, hardly any other map has some). They cast no shadow and shine through walls, over the light this mod works out for the
    // same rooms. Dimmed through the game's own culling script (IntensityMultiplier, which the game itself leaves at 1); at 0 the
    // game doesn't draw them at all.
    internal static class GiAreaFills
    {
        private const int PerFrame = 24;
        private static CullingAdvancedLightObject[] _fills = new CullingAdvancedLightObject[0];
        private static int _cursor;
        private static float _is = 1f;

        // At the raid's set-up.
        public static void Collect()
        {
            Reset();
            var found = new System.Collections.Generic.List<CullingAdvancedLightObject>();
            int lights = 0;
            foreach (CullingAdvancedLightObject o in GiUnity.FindInScenes<CullingAdvancedLightObject>(true))
            {
                BaseLight l = o._light;
                if (l == null) continue;
                lights++;
                AreaLight area = l as AreaLight;
                TubeLight tube = area == null ? l as TubeLight : null;
                if (area != null ? area.m_Ambient : tube != null && tube.m_Ambient) found.Add(o);
            }
            _fills = found.ToArray();
            if (lights > 0) Plugin.LogDetail("[TraceSix] Area and tube lights: " + lights + ", " + _fills.Length + " of them fill lights (Map Fill Lights: " + GiConfig.AreaFills.Value + ").");
        }

        // The raid is over, or the mod goes off: as the game has them.
        public static void Reset()
        {
            Set(1f);
            _fills = new CullingAdvancedLightObject[0];
            _cursor = 0;
        }

        // Every frame in a raid. A few again each frame: a light the game switches off and on again starts at 1.
        public static void Tick()
        {
            if (_fills.Length == 0) return;
            float want = GiConfig.On ? Mathf.Clamp01(GiConfig.AreaFills.Value) : 1f;
            if (want != _is) { Set(want); return; }
            if (want == 1f) return;
            for (int i = 0; i < PerFrame && i < _fills.Length; i++)
            {
                if (_cursor >= _fills.Length) _cursor = 0;
                CullingAdvancedLightObject o = _fills[_cursor++];
                if (o != null) o.IntensityMultiplier = want;
            }
        }

        // (the game's script takes it over within 20 of its updates)
        private static void Set(float share)
        {
            if (share != _is) foreach (CullingAdvancedLightObject o in _fills) if (o != null) o.IntensityMultiplier = share;
            _is = share;
        }
    }
}
