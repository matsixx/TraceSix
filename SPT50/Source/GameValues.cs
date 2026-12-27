// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using UnityEngine;

namespace TraceSix.Source
{
    // Names, numbers and words of this SPT version. SPT41 has the same ones.
    internal static class GameValues
    {
        // The marker property the bundle's light pass shader has (another one = an older bundle): the game's leaves and grass as
        // SPT 5.0 lights them
        public const string LightPassMark = "_GISixLight5";
        // The native part's RtApiVersion (GISixRT.cpp): raised whenever an export's arguments change
        public const int NativeApi = 36;
        // Renderers GiSunWorld goes through in a frame
        public const int SunSweepPerFrame = 250;

        // "Maps Without Indirect Light"
        public const string DarkMaps = "laboratory,laboratory_dark,laboratory_event,labyrinth";
        internal static bool IsLab(string map) => map.StartsWith("laboratory", StringComparison.OrdinalIgnoreCase);
        internal static bool IsRaidCamera(Camera camera) => camera.name.StartsWith("FPS Camera", StringComparison.Ordinal);   // ('FPS Camera RS')

        // "Real Scope Lens Reflections"
        public const string LensGlass = "The glass on a scope's eyepiece", LensMaker = "the game",
            LensNone = "Scopes without such a glass are not changed.";

        public const string FarShadowTaken = " in place of the game's, its far shadows too", FarShadowTakenScope = " in place of the game's, its far shadows too.",
            FarShadowNone = " (the game draws no far shadows here)";
        public const string SimpleSky = "the game's simple sky";
    }
}
