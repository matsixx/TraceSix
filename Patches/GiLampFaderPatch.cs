// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Reflection;
using HarmonyLib;
using SPT.Reflection.Patching;
using TraceSix.Source;

namespace TraceSix.Patches
{
    // The game's lamp fader has just set a lamp's light and shadow map for the camera's distance: while the rays shadow the
    // lamps, its shadow map stays off (GiLightPass.FaderSetShadows). CullingLightObjectInverse's override never touches shadows.
    internal class GiLampFaderPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.DeclaredMethod(typeof(CullingLightObject), nameof(CullingLightObject.UpdateCullingObject), new[] { typeof(float), typeof(float) });

        [PatchPostfix]
        private static void Postfix(CullingLightObject __instance)
        {
            if (GiLightPass.RaysOwnLamps) GiLightPass.FaderSetShadows(__instance._light);
        }
    }
}
