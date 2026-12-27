// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using EFT.Weather;
using RenderStackStructure.Core;
using RenderStackStructure.PbrSkyStructure;
using RenderStackStructure.StaticSkyStructure;
using UnityEngine;

namespace TraceSix.Source
{
    // The game's sky, sun and weather: features of its renderer. PbrSky on the open maps, StaticSky on the ones without a
    // sky of their own (Factory, the Lab).
    internal static class GiSky
    {
        private static RenderStack _of;
        internal static PbrSky Open { get; private set; }
        internal static StaticSky Simple { get; private set; }

        internal static bool Found
        {
            get
            {
                Look();
                return Open != null || Simple != null;
            }
        }

        internal static string Name => !Found ? "none" : Open != null ? "PbrSky" : "StaticSky";

        // The sun's light; at night the moon's
        internal static Light Sun => !Found ? null : Open != null ? Open.Sun : Simple.Sun;

        // World space, toward it
        internal static Vector3 SunDirection => !Found ? Vector3.up : Open != null ? Open.SunDirection : Simple.SunDirection;
        internal static Vector3 MoonDirection => Found && Open != null ? Open.MoonDirection : Vector3.down;

        // One renderer per map; it keeps its features for its whole life.
        private static void Look()
        {
            RenderStack now = RenderStackInstance.Instance;
            if (now != null && _of != null && now.Pointer == _of.Pointer) return;
            _of = now;
            Open = null;
            Simple = null;
            if (now == null) return;
            var features = now._features._features;
            for (int i = 0; i < features.Count; i++)
            {
                IFeature feature = features[i];
                if (Open == null) Open = feature.TryCast<PbrSky>();
                if (Simple == null) Simple = feature.TryCast<StaticSky>();
            }
        }

        // The game's renderer has no such feature on this map = null
        internal static T Feature<T>() where T : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase
        {
            RenderStack now = RenderStackInstance.Instance;
            if (now == null) return null;
            var features = now._features._features;
            for (int i = 0; i < features.Count; i++)
            {
                T found = features[i].TryCast<T>();
                if (found != null) return found;
            }
            return null;
        }
    }
}
