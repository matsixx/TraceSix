// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Reflection;
using HarmonyLib;
using TraceSix.Source;

namespace TraceSix.Patches
{
    // A weapon coming into someone's hands. Its lights are the lights that move, and a bot's did not exist when the
    // map's lights were collected - nothing else says so short of searching the whole scene again and again.
    // FirearmController.Spawn runs for the player and for every bot, at the raid's start, on a weapon switch and when
    // a weapon is taken up again (FogSix registers its weapon lights at the same place).
    internal class GiWeaponSpawnPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
#if SPT41
            AccessTools.Method(typeof(EFT.Player.FirearmController), nameof(EFT.Player.FirearmController.Spawn), new[] { typeof(float), typeof(System.Action) });
#else
            AccessTools.Method(typeof(EFT.Player.FirearmController), nameof(EFT.Player.FirearmController.Spawn));
#endif

        [PatchPostfix]
        private static void Postfix(EFT.Player.FirearmController __instance)
        {
            try { GiLamps.RegisterWeapon(__instance.WeaponRoot); }
            catch (System.Exception) { }
            GiLens.Changed();   // its scope's glass
        }
    }
}
