// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using EFT.Weather;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // The game's sky light as TraceSix uses it: what AmbientLight.SetSH is given, less the fake sunlight bounce ToDController
    // bakes into it (GiSkyAmbientPatches call these).
    internal static partial class GiSkyAmbient
    {
        // ToDController.Update completes LAST frame's SH job and hands its result to AmbientLight.SetSH, then schedules
        // this frame's job: the bounce rebuilt from the inputs it schedules with belongs to the SH set next frame.
        private static SphericalHarmonicsL2 scheduledBounce;
        private static float scheduledStrength;
        private static bool haveScheduled, insideTimeOfDayUpdate;

        internal static void TimeOfDayUpdateStarting() => insideTimeOfDayUpdate = true;

        internal static void TimeOfDayUpdateEnded() => insideTimeOfDayUpdate = false;

        // After ToDController.Update scheduled its job: the bounce that job adds, from the same inputs and the same steps
        // (ToDController.ComputeSphericalHarmonicsContainerJob.CalculateSphericalHarmonics).
        internal static void RebuildScheduledBounce(ToDController timeOfDay)
        {
            haveScheduled = false;
            var sky = MonoBehaviourSingleton<TOD_Sky>.Instance;
            Light sun = sky != null && sky.Components != null ? sky.Components.LightSource : null;
            if (timeOfDay == null || sun == null) return;
            float sunHeight = sky.SunDirection.y;
            float fogginess = sky.Atmosphere.Fogginess;
            float cloudiness = WeatherController.Instance != null ? -WeatherController.Instance.WeatherCurve.Cloudiness : 1f;
            float floorLight = Mathf.Lerp(0.003f, 0.25f, Mathf.InverseLerp(0.07f, 1f, sunHeight));
            Color color = ToDController.ContrastColor(sun.color, timeOfDay.AmbientContrast.Evaluate(sunHeight));
            color = ToDController.ContrastColor2(floorLight, color, Mathf.Lerp(1f, 0.3f, fogginess));
            color = ToDController.SaturateColor(color, timeOfDay.AmbientSaturation.Evaluate(sunHeight) * (1f - fogginess));
            color *= timeOfDay.AmbientBrightness.Evaluate(sunHeight);
            color = ToDController.LimitColor(color);
            float intensity = timeOfDay.BounceHarmonicIntensity.Evaluate(sunHeight) * Mathf.Max(1f - (cloudiness + fogginess) * 1.3f, 0f);
            float share = 1f - timeOfDay.HarmonicsDaylight;   // the job blends its whole SH toward EnvironmentColor by this
            var bounce = new SphericalHarmonicsL2();
            SphericalHarmonicsL2JobExtensions.AddDirLightMT(ref bounce, (-sky.SunDirection + Vector3.down).normalized, color, intensity);
            scheduledBounce = bounce * share;
            scheduledStrength = color.maxColorComponent * intensity * share;
            haveScheduled = true;
        }

        // AmbientLight.SetSH: the SH the game lights with from now on, packed as its globals hold it, minus the bounce
        // in it when it came from ToDController (the simple sky of other maps builds its own: left as it is).
        internal static void ShSet(SphericalHarmonicsL2 sh)
        {
            Pack(sh, gameVectors);
            bool remove = removeFakeSunBounce && insideTimeOfDayUpdate && haveScheduled;
            if (remove)
            {
                Pack(scheduledBounce, bounceVectors);
                for (int i = 0; i < gameVectors.Length; i++) gameVectors[i] -= bounceVectors[i];
            }
            gameVectors[6].w = 1f;
            BounceRemoved = remove ? scheduledStrength : 0f;
            haveGame = true;
            if (remove && !loggedBounce)
            {
                loggedBounce = true;
                Plugin.LogDetail("[TraceSix] Sky light: the game's fake sun bounce is taken out of the game's ambient where TraceSix uses it (now "
                    + scheduledStrength.ToString("F3") + " at its brightest channel); the game's own ambient keeps it.");
            }
            CollectProjection();
            RequestCloudSixSky();
            Publish();
            UpdateCloudShadowGate();
        }
    }
}
