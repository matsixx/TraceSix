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
    // The moment the game says the raid has started (Fika calls it too): the start-up report's zero (GiStartup), and with
    // Debug Log what is ready then, to compare with when the wait loop (GiRaid.WaitForRaid) reads the map.
    internal class GiRaidStartTestPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.Method(typeof(EFT.GameWorld), nameof(EFT.GameWorld.OnGameStarted));

        [PatchPostfix]
        private static void Postfix()
        {
            GiRaid.LogRaidStartTest("OnGameStarted hook");
        }
    }
}
