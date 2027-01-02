// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using BepInEx.Configuration;

namespace TraceSix.Source
{
    // "Preset": sets the ray tracing switches together, and shows which preset they make up (Custom = none of them) when one is
    // switched by itself. Only the switches: the numbers and everything else stay as they are.
    internal static class GiPresets
    {
        public const string VoxelGi = "Voxel GI", VoxelRtgi = "Voxel RTGI", Rtgi = "RTGI", Recommended = "Recommended RT", Full = "Full RT",
            Medium = "RT Medium", Low = "RT Low", Custom = "Custom";
        public static readonly string[] Names = { VoxelGi, VoxelRtgi, Rtgi, Recommended, Full, Medium, Low, Custom };

        private static ConfigEntry<string> _preset, _last;   // _last: the preset the switches were last in step with (Internal)
        private static ConfigEntry<bool>[] _switches;
        private static ConfigFile _cfg;
        private static bool _busy;

        // Whether a switch is on in a preset with ray tracing
        private static bool On(string preset, ConfigEntry<bool> s)
        {
            switch (preset)
            {
                case VoxelRtgi: return s == GiConfig.RtCells || s == GiConfig.RtTextures;
                case Rtgi: return s == GiConfig.RtApply || s == GiConfig.RtBounce || s == GiConfig.RtLightScopes || s == GiConfig.RtTextures;
                case Recommended: return s != GiConfig.RtApply;
                case Medium: return s != GiConfig.RtSunShadows;
                case Low: return s != GiConfig.RtSunShadows && s != GiConfig.RtDirectLamps && s != GiConfig.RtBounce;
                default: return true;
            }
        }

        // The end of GiConfig.Bind, all settings bound
        internal static void Start(ConfigFile cfg, ConfigEntry<string> preset, ConfigEntry<string> last)
        {
            _cfg = cfg;
            _preset = preset;
            _last = last;
            _switches = new[]
            {
                GiConfig.RtApply, GiConfig.RtBounce, GiConfig.RtCells, GiConfig.RtTextures, GiConfig.RtSunShadows, GiConfig.RtDirectLamps, GiConfig.RtPanels,
                GiConfig.RtChars, GiConfig.RtSway, GiConfig.RtGameGlassRefl, GiConfig.RtLightScopes, GiConfig.RtSunScopes, GiConfig.RtLampScopes
            };
            // (a preset written into the settings file by hand counts; else the switches do)
            if (_preset.Value != _last.Value) Picked(); else Switched();
            _preset.SettingChanged += (s, e) => Picked();
            GiConfig.RtTest.SettingChanged += (s, e) => Switched();
            foreach (ConfigEntry<bool> b in _switches) b.SettingChanged += (s, e) => Switched();
            Plugin.MyLog.LogInfo("[TraceSix] Preset: " + _preset.Value + ".");
        }

        private static void Picked()
        {
            if (_busy) return;
            _busy = true;
            bool save = _cfg.SaveOnConfigSet;
            _cfg.SaveOnConfigSet = false;      // (one write, not one a switch)
            try
            {
                string p = _preset.Value;
                if (p != Custom)
                {
                    GiConfig.RtTest.Value = p != VoxelGi;
                    if (p != VoxelGi) foreach (ConfigEntry<bool> b in _switches) b.Value = On(p, b);
                }
                _last.Value = p;
            }
            finally
            {
                _cfg.SaveOnConfigSet = save;
                _busy = false;
            }
            if (save) _cfg.Save();
        }

        private static void Switched()
        {
            if (_busy) return;
            _busy = true;
            try { _preset.Value = _last.Value = Now(); }
            finally { _busy = false; }
        }

        // The preset the switches make up (without ray tracing they do nothing: Voxel GI, whatever they say)
        private static string Now()
        {
            if (!GiConfig.RtTest.Value) return VoxelGi;
            foreach (string p in Names)
            {
                if (p == VoxelGi || p == Custom) continue;
                bool same = true;
                foreach (ConfigEntry<bool> b in _switches) same &= b.Value == On(p, b);
                if (same) return p;
            }
            return Custom;
        }
    }
}
