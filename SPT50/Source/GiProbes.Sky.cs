// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using RenderStackStructure.PbrSkyStructure;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // The sun's light and the snow, as SPT 5.0's game has them
    internal static partial class GiProbes
    {
        // The game's one directional light (sun by day, moon by night), handed over by the sky that drives it.
        // Called once per raid; a whole-scene search for lights is only the fallback, and never repeats.
        public static void FindSun(Object sky)
        {
            _sun = GiSky.Sun;
            string how = "from the sky";
            if (_sun == null)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                foreach (Light l in GiUnity.FindInScenes<Light>())
                    if (l.type == LightType.Directional && (_sun == null || l.intensity > _sun.intensity)) _sun = l;
                how = "by a scene search, " + sw.Elapsed.TotalMilliseconds.ToString("F1") + " ms";
            }
            if (_sun != null) Plugin.LogDetail("[TraceSix] Sun light: '" + _sun.name + "' (" + how + ").");
            else Plugin.MyLog.LogInfo("[TraceSix] No sun light found: the volumes get sky light only.");
        }

        // Zones of a map can change the sky's settings and the sun while the camera is in them (the game's volumes). False = that
        // has changed since the last call: what the light does then is not the time of day's doing.
        private static PbrSkySettings _zoneSky;
        private static SunSettings _zoneSun;
        private struct SunSettings { public float power; public Color sun, light; }

        private static bool ZoneSame()
        {
            PbrSky sky = GiSky.Found ? GiSky.Open : null;
            if (sky == null) return true;
            PbrSkySettings skyNow = sky._lighting._current;
            SkyVolumeValues sun = sky._sky;
            var sunNow = new SunSettings { power = sun.SunIntensity._current, sun = sun.SunColor._current, light = sun.LightColor._current };
            bool same = Same(ref skyNow, ref _zoneSky) && Same(ref sunNow, ref _zoneSun);
            _zoneSky = skyNow;
            _zoneSun = sunNow;
            return same;
        }

        private static unsafe bool Same<T>(ref T a, ref T b) where T : unmanaged
        {
            fixed (T* one = &a, two = &b) return System.MemoryExtensions.SequenceEqual(new System.ReadOnlySpan<byte>(one, sizeof(T)), new System.ReadOnlySpan<byte>(two, sizeof(T)));
        }

        //--- snow --------------------------------------------------------------------------------------------

        // Snow is painted over the picture, so the materials and voxels our rays read have none: the shaders lay it on what a
        // ray hits by the rule of the game's snow shader (GISixProbesCore SnowOn). SPT 5.0 has that shader but does not run it.
        // A mod that does (Seasons Restored) draws in the camera's "Snow" slot, the snow's values on a material of its own: they
        // are passed on from there. (What keeps snow off, the map of roofs, is the game's and global.)
        private const string SnowShader = "Hidden/Snowy";
        private const float SnowLookEvery = 1f;
        private static readonly int IdSnow = Shader.PropertyToID("_GiSnow");
        private static readonly int IdSnowFallen = Shader.PropertyToID("_SurfaceSnowIntensity"), IdSnowOpaque = Shader.PropertyToID("_Opaqueness");
        private static readonly int IdSnowSpring = Shader.PropertyToID("_SpringSnowFactor"), IdSnowNoise = Shader.PropertyToID("_NoiseMap");
        private static readonly int IdSnowFrom = Shader.PropertyToID("_WetAngleMin"), IdSnowTo = Shader.PropertyToID("_WetAngleMax");
        private static readonly int[] IdSnowOthers = { Shader.PropertyToID("_SurfaceSnowBias"), Shader.PropertyToID("_SurfaceWetFactor"), Shader.PropertyToID("_SnowTransition") };
        private static float _nextSnowLook;
        private static System.IntPtr _snowDrawn;     // the slot's buffer _snowMaterial was looked for with
        private static Material _snowMaterial;       // null: none, or not one we know
        private static Color _snowColour;

        private static void UpdateSnow(Camera cam)
        {
            if (Time.unscaledTime < _nextSnowLook) return;
            _nextSnowLook = Time.unscaledTime + SnowLookEvery;
            CommandBuffer drawn = GiTest.NoSnow ? null : GiSlots.DrawnIn(cam, "Snow");
            if (drawn == null)
            {
                _snowDrawn = System.IntPtr.Zero;
                _snowMaterial = null;
            }
            else if (drawn.Pointer != _snowDrawn || (!ReferenceEquals(_snowMaterial, null) && _snowMaterial.Gone()))
            {
                _snowDrawn = drawn.Pointer;
                FindSnow();
            }
            float fallen = ReferenceEquals(_snowMaterial, null) ? 0f : _snowMaterial.GetFloat(IdSnowFallen);
            if (fallen <= 0f)
            {
                Shader.SetGlobalVector(IdSnow, Vector4.zero);
                return;
            }
            Shader.SetGlobalFloat(IdSnowFallen, fallen);
            Shader.SetGlobalFloat(IdSnowOpaque, _snowMaterial.GetFloat(IdSnowOpaque));
            Shader.SetGlobalFloat(IdSnowFrom, _snowMaterial.GetFloat(IdSnowFrom));
            Shader.SetGlobalFloat(IdSnowTo, _snowMaterial.GetFloat(IdSnowTo));
            foreach (int id in IdSnowOthers) Shader.SetGlobalFloat(id, _snowMaterial.GetFloat(id));
            bool winter = _snowMaterial.IsKeywordEnabled("WINTER_SNOW");
            if (!winter) Shader.SetGlobalVector(IdSnowSpring, _snowMaterial.GetVector(IdSnowSpring));
            Shader.SetGlobalVector(IdSnow, new Vector4(_snowColour.r, _snowColour.g, _snowColour.b, winter ? 1f : 2f));
        }

        private static bool HasSnowValues(Material m)
        {
            foreach (int id in IdSnowOthers) if (!m.HasProperty(id)) return false;
            return m.HasProperty(IdSnowFallen) && m.HasProperty(IdSnowOpaque) && m.HasProperty(IdSnowFrom) && m.HasProperty(IdSnowTo)
                && (m.IsKeywordEnabled("WINTER_SNOW") || m.HasProperty(IdSnowSpring));
        }

        // The material the snow is drawn with. Its textures cannot be asked for (the shader does not list them): they are the
        // game's own, found by name.
        private static void FindSnow()
        {
            _snowMaterial = null;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var isSnow = new Dictionary<System.IntPtr, bool>();
            foreach (Material m in GiUnity.FindAll<Material>())
            {
                Shader s = m.shader;
                if (s == null) continue;
                if (!isSnow.TryGetValue(s.Pointer, out bool snow)) isSnow[s.Pointer] = snow = s.name == SnowShader;
                if (!snow || !HasSnowValues(m) || m.GetFloat(IdSnowFallen) <= 0f) continue;
                _snowMaterial = m;
                break;
            }
            if (ReferenceEquals(_snowMaterial, null))
            {
                Plugin.MyLog.LogInfo("[TraceSix] This map has snow drawn in a way TraceSix does not know: its light bounces as if off bare ground.");
                return;
            }
            Texture2D colours = null, noise = null;
            foreach (Texture2D t in GiUnity.FindAll<Texture2D>())
            {
                string n = t.name;
                if (n == "Snow_03_d") colours = t;
                else if (n == "Noise_01_02_03") noise = t;
            }
            _snowColour = colours != null ? GiGameGlass.Average(colours) : new Color(0.85f, 0.85f, 0.85f);   // (as the snow shader samples it)
            Shader.SetGlobalTexture(IdSnowNoise, noise != null ? noise : Texture2D.grayTexture);
            Plugin.LogDetail("[TraceSix] Snow on the ground (" + (_snowMaterial.IsKeywordEnabled("WINTER_SNOW") ? "winter" : "early spring") + "): colour "
                + _snowColour.r.ToString("F2") + ", " + _snowColour.g.ToString("F2") + ", " + _snowColour.b.ToString("F2") + (colours == null ? " (its texture was not found)" : "")
                + ", fallen " + _snowMaterial.GetFloat(IdSnowFallen).ToString("F2") + ", from a facing of " + _snowMaterial.GetFloat(IdSnowFrom).ToString("F2") + " to "
                + _snowMaterial.GetFloat(IdSnowTo).ToString("F2") + (noise == null ? ", its patches unknown" : "") + " (found in " + sw.ElapsedMilliseconds + " ms).");
        }

        // A new raid
        private static void ForgetSnow()
        {
            _snowDrawn = System.IntPtr.Zero;
            _snowMaterial = null;
            _nextSnowLook = 0f;
        }
    }
}
