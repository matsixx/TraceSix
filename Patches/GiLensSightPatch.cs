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
    // A scope made: if it went onto the gun in your hands, GiLens takes its glass (it looks at the gun again).
    internal class GiLensSightPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.Method(typeof(EFT.CameraControl.OpticSight), nameof(EFT.CameraControl.OpticSight.Awake));

        [PatchPostfix]
        private static void Postfix() => GiLens.Changed();
    }
}
