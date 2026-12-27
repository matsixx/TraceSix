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
    // Names, numbers and words of this SPT version. SPT50 has the same ones.
    internal static class GameValues
    {
        // The marker property the bundle's light pass shader has (another one = an older bundle)
        public const string LightPassMark = "_GISixLightV1";
        // The native part's RtApiVersion (GISixRT.cpp): raised whenever an export's arguments change
        public const int NativeApi = 35;
        // Renderers GiSunWorld goes through in a frame
        public const int SunSweepPerFrame = 1000;

        // "Maps Without Indirect Light"
        public const string DarkMaps = "laboratory,labyrinth";
        internal static bool IsLab(string map) => string.Equals(map, "laboratory", System.StringComparison.OrdinalIgnoreCase);
        internal static bool IsRaidCamera(Camera camera) => camera.name == "FPS Camera";

        // "Real Scope Lens Reflections"
        public const string LensGlass = "For WTT-ContentBackport's scopes: the glass on the eyepiece", LensMaker = "the backport",
            LensNone = "Scopes without the backport's glass are not changed.";

        public const string FarShadowTaken = " and EFT's distant-shadow mask", FarShadowTakenScope = " and EFT's distant-shadow mask for it.",
            FarShadowNone = " (EFT precomputes no distant-shadow mask here: Unity's only)";
        public const string SimpleSky = "the game's simple sky (no TOD_Sky)";
    }
}
