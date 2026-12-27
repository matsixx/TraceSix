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
    internal partial class GiRaid
    {
        // The game's sky object: TOD_Sky on the open maps, EFT.Weather.TODSkySimple on the ones without it (Factory,
        // the Lab). The simple one feeds the same ambient (AmbientLight.SetSH, every frame) and has a directional
        // light of its own, so nothing else differs. It is taken only in a raid's game world, in case the hideout
        // carries one.
        private static Object FindSky()
        {
            Object sky = FindObjectOfType<TOD_Sky>();
            if (sky != null) return sky;
            sky = FindObjectOfType<EFT.Weather.TODSkySimple>();
            if (sky == null) return null;
            EFT.GameWorld world = World();
            return world != null && !(world is HideoutGameWorld) ? sky : null;
        }

        private static bool IsSimpleSky(Object sky) => sky is EFT.Weather.TODSkySimple;
        private static string SkyName(Object sky) => sky.GetType().Name;
    }
}
