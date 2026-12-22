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
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Patches
{
    // The game has just recorded its extra sky light on the hands and gun for the next frame (GiObjectLight takes it out).
    internal class GiHandsHighlightPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.DeclaredMethod(typeof(AmbientHighlight), nameof(AmbientHighlight.UpdateAmbientBuffer), new[] { typeof(CommandBuffer), typeof(Camera) });

        [PatchPostfix]
        private static void Postfix(AmbientHighlight __instance, CommandBuffer ambientBuffer, Camera currentCamera) =>
            GiObjectLight.HighlightRecorded(__instance, ambientBuffer, currentCamera);
    }
}
