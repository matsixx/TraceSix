// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using TraceSix.Patches;
using TraceSix.Source;

namespace TraceSix
{
    // Global illumination for SPT: a voxel copy of the world (VoxelScene), light probes that trace through it
    // (GiProbes), and the pass that lights the picture from them in place of the game's flat ambient
    // (GiCamera, GameAmbient); hardware ray tracing beside it (GiRt). The raid's lifecycle is GiRaid.
    [BepInPlugin("com.matsix.tracesix", "TraceSix", ModVersion.Text)]
    public class Plugin : BasePlugin
    {
        public static ManualLogSource MyLog;

        // Set-up and per-raid detail (counts, contents, what is attached where): only with Debug Log on. Warnings, errors
        // and notices that something is off go out always.
        internal static void LogDetail(string message)
        {
            if (GiConfig.DebugLog != null && GiConfig.DebugLog.Value) MyLog.LogInfo(message);
        }

        public override void Load()
        {
            MyLog = Log;
            GiConfig.Bind(Config);
            new GiCameraCullPatch().Enable();
            new GiCameraRenderPatch().Enable();
            new GiCameraDrawnPatch().Enable();
            new GiCameraDisposePatch().Enable();
            Hook(new GiWeaponSpawnPatch(), "Weapon lights", "lights on weapons taken up during the raid give no bounced light.");
            Hook(new GiRaidStartTestPatch(), "Raid start test", "no raid start in the start-up report.");
            Hook(new GiLampSwitchPatch(), "Lamps switched by the game are not seen at once", "their light fades at the usual pace.");
            Hook(new GiLampFaderPatch(), "Lamp fader", "with ray-traced lamp shadows, the game's lamp light cones can flicker as you move.");
            Hook(new GiNearInteriorPatch(), "Interior mask", "the game's interior edge can still cut across the gun.");
            Hook(new GiLensSightPatch(), "Scope lenses", "a scope made during the raid gets TraceSix's lens at the next weapon taken up.");
            GiHost.Run<GiRaid>(this);
            MyLog.LogInfo("TraceSix loaded");
        }

        // A hook the light works without
        private static void Hook(ModulePatch patch, string what, string without)
        {
            try
            {
                patch.Enable();
            }
            catch (System.Exception error)
            {
                MyLog.LogWarning("[TraceSix] " + what + ": no hook (" + error.Message + "): " + without);
            }
        }
    }
}
