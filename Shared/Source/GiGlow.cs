// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace TraceSix.Source
{
    // What the game's map shines with by itself where no light falls, kept as much as GiConfig.GlowInTheDark says (0 = none of it).
    //   1. The flat part of its ambient pass, on every pixel: (brightness of the surface's colour)^2 x (0.05 + fog or night vision)
    // x (1 - |sun direction's height|). Pale concrete, asphalt and paper stand out with it. GameAmbient hands the pass a sun
    // direction that leaves the wanted share (FlatSun), around the renders this mod lights.
    //   2. Decals (road lines, posters, graffiti, rust streaks, the broken edges of concrete): a share of their own picture,
    // _EmissionColor x its alpha. Its colour is scaled; its alpha stays: how far the decal covers the light already on the surface.
    // Left alone: what stands for lamplight or is a lit sign (by its name, or as bright as no paint is), and the painted shadows
    // (GiPaintedShadows has those).
    //   3. Props: a reflection of a fixed daylight photo (_Cube x _ReflectColor; plain grey where none is set), as bright at
    // midnight as at noon. It follows the daylight: untouched from the light of a low sun on. Not on maps without a sky, and not on
    // loot, bodies and hands (GiObjectLight).
    // Night vision goggles keep the first: it is all they show of a dark night.
    internal static class GiGlow
    {
        private const string Decal = "Decal/Ultra Deferred Decal Of God 3000";
        private const float Lit = 0.4f;       // _EmissionColor x its alpha from which on a decal is a light itself
        private const float Day = 0.08f;      // the game's sky light on upward surfaces (display numbers) from which on it is day
        private const int PerFrame = 100;     // materials written a frame
        private static readonly int IdEmission = Shader.PropertyToID("_EmissionColor"), IdReflect = Shader.PropertyToID("_ReflectColor"),
            IdCube = Shader.PropertyToID("_Cube"), IdStencilType = Shader.PropertyToID("_StencilType"), IdNightVision = Shader.PropertyToID("_NightVisionOn");

        internal static readonly int IdSun = Shader.PropertyToID("_SunDirection");

        private sealed class Group
        {
            public int id, next;
            public float want = 1f;
            public readonly List<(Material mat, Color theirs)> mats = new List<(Material mat, Color theirs)>();

            public void Want(float share)
            {
                if (share == want) return;
                want = share;
                next = 0;
            }

            public void Write(int most)
            {
                for (; next < mats.Count && most > 0; next++, most--)
                {
                    (Material mat, Color c) = mats[next];
                    if (mat != null) mat.SetColor(id, new Color(c.r * want, c.g * want, c.b * want, c.a));
                }
            }
        }

        private static readonly Group _decals = new Group { id = IdEmission }, _props = new Group { id = IdReflect };

        private static float Keep => GiConfig.On ? Mathf.Clamp01(GiConfig.GlowInTheDark.Value) : 1f;

        // At the raid's set-up, every material there is (GiPaintedShadows.Collect).
        public static void Look(Material m, string name)
        {
            Shader shader = m.shader;
            if (shader == null) return;
            string of = shader.name;
            if (of.StartsWith(Decal, StringComparison.Ordinal))
            {
                if (!m.HasProperty(IdEmission)) return;
                Color c = m.GetColor(IdEmission);
                float glow = Brightest(c) * c.a;
                if (glow > 0f && !IsLight(name, glow)) _decals.mats.Add((m, c));
            }
            else if (of.StartsWith("p0/Reflective/", StringComparison.Ordinal) || of.StartsWith("Legacy Shaders/Reflective/", StringComparison.Ordinal))
            {
                if (!m.HasProperty(IdReflect) || !m.HasProperty(IdCube) || m.HasProperty(IdStencilType) && m.GetFloat(IdStencilType) != 0f) return;
                Color c = m.GetColor(IdReflect);
                if (Brightest(c) > 0f) _props.mats.Add((m, c));
            }
        }

        public static void Looked()
        {
            Plugin.LogDetail("[TraceSix] Glow in the dark: " + _decals.mats.Count + " decal materials glow by themselves, " + _props.mats.Count
                + " materials reflect a fixed picture of daylight (kept: " + GiConfig.GlowInTheDark.Value + ").");
        }

        internal static bool IsLight(string name, float glow)
        {
            if (glow >= Lit) return true;
            string n = name.ToLowerInvariant().Replace("lighthouse", "").Replace("lighter", "");
            return n.Contains("light") && !n.Contains("drip");
        }

        // The raid is over: as the game has them.
        public static void Reset()
        {
            foreach (Group g in new[] { _decals, _props })
            {
                g.Want(1f);
                g.Write(int.MaxValue);
                g.mats.Clear();
                g.next = 0;
            }
        }

        public static void Tick()
        {
            float keep = Keep;
            _decals.Want(keep);
            _decals.Write(PerFrame);
            _props.Want(GiRaid.NoSkyMap ? 1f : Mathf.Lerp(Daylight(), 1f, keep));
            _props.Write(PerFrame);
        }

        // 0 at night .. 1 by day, in steps: a new one is written to every prop.
        private static float Daylight()
        {
            float x = Mathf.Min(GiSkyAmbient.GameUp() / Day, 1f);
            return Mathf.Round(x * x * 32f) / 32f;
        }

        // For the game's ambient pass: the sun direction with which its flat part is as strong as wanted. Only its height counts there.
        public static bool FlatSun(out Vector4 sun)
        {
            sun = Shader.GetGlobalVector(IdSun);
            float keep = Keep;
            if (keep >= 1f || Shader.GetGlobalFloat(IdNightVision) > 0.5f) return false;
            sun = new Vector4(0f, 1f - keep * (1f - Mathf.Abs(sun.y)), 0f, 0f);
            return true;
        }

        private static float Brightest(Color c) => Mathf.Max(c.r, Mathf.Max(c.g, c.b));
    }
}
