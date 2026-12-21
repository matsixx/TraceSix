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
using UnityEngine.Rendering;

namespace TraceSix.Patches
{
    // AmbientLight.InitStencilBuffer: the interior mask's depth copied and its target set - before its volumes are drawn
    // (GiNearInterior).
    internal class GiNearInteriorPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.Method(typeof(AmbientLight), nameof(AmbientLight.InitStencilBuffer));

        [PatchPostfix]
        private static void Postfix(CommandBuffer commandBuffer)
        {
            GiNearInterior.Append(commandBuffer);
        }
    }
}
