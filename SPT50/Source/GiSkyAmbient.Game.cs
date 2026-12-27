// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using RenderStackStructure.AmbientLightStructure;
using RenderStackStructure.PbrSkyStructure;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // The game's sky light as TraceSix uses it: what its globals hold, less the fake sunlight bounce its sky (PbrSky) bakes into it.
    internal static partial class GiSkyAmbient
    {
        private static int seenFrame = -1;

        // Once a frame, before the first camera renders: the SH the game lights with now, as its globals hold it, minus the
        // bounce in it (the simple sky of other maps builds its own: left as it is).
        internal static void Frame()
        {
            if (Time.frameCount == seenFrame) return;
            seenFrame = Time.frameCount;
            for (int i = 0; i < gameVectors.Length; i++) gameVectors[i] = Shader.GetGlobalVector(ShIds[i]);
            float strength = 0f;
            if (removeFakeSunBounce && FakeBounce(bounceVectors, out strength))
                for (int i = 0; i < gameVectors.Length; i++) gameVectors[i] -= bounceVectors[i];
            gameVectors[6].w = 1f;
            BounceRemoved = strength;
            haveGame = true;
            if (strength > 0f && !loggedBounce)
            {
                loggedBounce = true;
                Plugin.LogDetail("[TraceSix] Sky light: the game's fake sun bounce is taken out of the game's ambient where TraceSix uses it (now "
                    + strength.ToString("F3") + " at its brightest channel); the game's own ambient keeps it.");
            }
            CollectProjection();
            RequestCloudSixSky();
            Publish();
            UpdateCloudShadowGate();
        }

        // What the sun bounce adds to the sky's SH: the game's own sum of its sky lights, with the bounce and without.
        private static unsafe bool FakeBounce(Vector4[] packed, out float strength)
        {
            strength = 0f;
            PbrSky sky = GiSky.Found ? GiSky.Open : null;
            void* result = sky != null ? sky._harmonicsResult.m_Buffer : null;
            if (result == null) return false;
            PbrSkyAmbient ambient = *(PbrSkyAmbient*)result;
            if (ambient.Bounce.maxColorComponent <= 0f) return false;
            PbrSkySettings settings = sky._lighting._current;
            SphericalHarmonicsL2 with = settings.Overrides.Apply(ref ambient, settings.IndoorBlend, settings.IndoorColor).FullSH;
            ambient.Bounce = Color.clear;
            SphericalHarmonicsL2 without = settings.Overrides.Apply(ref ambient, settings.IndoorBlend, settings.IndoorColor).FullSH;
            Pack(with, packed);
            Pack(without, scratchVectors);
            for (int i = 0; i < packed.Length; i++) packed[i] -= scratchVectors[i];
            for (int channel = 0; channel < 3; channel++) strength = Mathf.Max(strength, packed[channel].w);
            return true;
        }
    }
}
