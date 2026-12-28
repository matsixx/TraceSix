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
    // The sun's light and the snow, as SPT 4.1's game has them
    internal static partial class GiProbes
    {
        // The game's one directional light (sun by day, moon by night), handed over by the sky object that
        // drives it (ITODSky.LightObject, which both of the game's skies have; TOD_Sky.Components.LightSource).
        // Called once per raid; a whole-scene search for lights is only the fallback, and never repeats.
        public static void FindSun(Object sky)
        {
            _sun = null;
            string how = "from the sky object";
            try
            {
                _sun = (sky as ITODSky)?.LightObject;
                if (_sun == null && sky is TOD_Sky tod && tod.Components != null) _sun = tod.Components.LightSource;
            }
            catch (System.Exception) { }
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

        // Whether the sky's settings are as at the last call (SPT 5.0's map zones change them).
        private static bool ZoneSame() => true;

        //--- snow --------------------------------------------------------------------------------------------

        // The game paints its snow over the picture (SnowWetRenderer), so the materials and voxels our rays read have none: the
        // shaders lay it on what a ray hits by the game's own values (GISixProbesCore SnowOn). Here: whether there is any, and
        // its colour. (Those values stay set when the season has none: _GiSnow.w is what switches it off.)
        private static readonly int IdSnow = Shader.PropertyToID("_GiSnow");
        private static Texture _snowTexture;
        private static Color _snowColour;

        private static void UpdateSnow()
        {
            SnowWetRenderer snow = null;
            if (!GiTest.NoSnow && Seasons.Controller != null && Seasons.Controller.Status != ESeasonStatus.Summer && EFT.Weather.WeatherController.Instance != null
                && EFT.Weather.WeatherController.Instance.RainController != null)
                snow = EFT.Weather.WeatherController.Instance.RainController._snowWetRenderer;
            if (snow == null || !snow.isActiveAndEnabled || snow.Wetting <= 0f || snow.Opaqueness <= 0f || snow.AlbedoTex == null)
            {
                Shader.SetGlobalVector(IdSnow, Vector4.zero);
                return;
            }
            if (_snowTexture != snow.AlbedoTex)
            {
                _snowTexture = snow.AlbedoTex;
                _snowColour = GiGameGlass.Average(_snowTexture);
                Plugin.LogDetail("[TraceSix] Snow on the ground (" + (snow.WinterShow ? "winter" : "early spring") + "): colour " + _snowColour.r.ToString("F2") + ", "
                    + _snowColour.g.ToString("F2") + ", " + _snowColour.b.ToString("F2") + ", fallen " + snow.Wetting.ToString("F2") + ", from a facing of "
                    + snow.WetAngleMin.ToString("F2") + " to " + snow.WetAngleMax.ToString("F2") + ".");
            }
            Shader.SetGlobalVector(IdSnow, new Vector4(_snowColour.r, _snowColour.g, _snowColour.b, snow.WinterShow ? 1f : 2f));
        }
    }
}
