// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using UnityEngine;

namespace TraceSix.Source
{
    // "Game Window Glass Lit By TraceSix": the game's see-through window glass - its transparent windows and car windows on
    // 'Global Fog/Transparent Reflective Specular', or on FogSix's port of it when FogSix's Volumetric Glass took them first - drawn
    // during a raid with TraceSix's shader (GISixGameGlass.shader -> TraceSixProbes' GAMEGLASS / GAMEGLASSADD). The game's shader
    // lights the glass with the sky's light probes, the sky's reflection and the reflection probes wherever it is, and in ray-traced
    // mode its sun shadow map holds the grass only (GiSunWorld): a car's windows glowed in a dark garage. TraceSix's lights each
    // pixel of it from the light volumes (GiProbes' glass grid: a filtered read or two) and a sun shadow map (the game's, or with the rays owning the sun the ray-traced
    // one), the lamps the game's way, and fogs it from FogSix's volume at the pane. Not GiGameGlass (the coloured game glass in the rays and the voxels) nor GiGlass (the solid glass made see-through).
    // The materials' own values are kept; their shader and queue go back when the setting is switched off and at the raid's end.
    // Found by a scan over the loaded materials when the raid is set up and a few times after (what loads late).
    internal static class GiGameGlassShading
    {
        private static readonly string[] TakenShaders = { "Global Fog/Transparent Reflective Specular", "FogSix/Glass/Transparent Reflective Specular" };
        private const string Canary = "_GISixGameGlassCanary";
        private static readonly float[] RescanAfter = { 3f, 15f, 60f };   // s after the set-up

        private struct Swapped { public Material mat; public Shader shader; public int queue; }
        // Held only for the raid (dropped by Restore), as GiLens does.
        private static readonly List<Swapped> _swapped = new List<Swapped>();
        private static readonly HashSet<int> _done = new HashSet<int>();
        private static readonly Dictionary<int, bool> _isTaken = new Dictionary<int, bool>();   // per shader object
        private static bool _inRaid, _dirty, _broken, _warned;
        private static float _since;
        private static int _rescans;
        private static readonly int IdGi = Shader.PropertyToID("_GiGameGlassGi"), IdRaySun = Shader.PropertyToID("_GiGameGlassRaySun");

        private static bool Wanted => GiConfig.GameGlassShading.Value && GiAssets.GameGlass != null && !_broken && !GiTest.GameGlassOff;

        // the game's window glass is on TraceSix's shader now (GiRtGameGlassRefl: its rays are read only by that shader)
        internal static bool On => _inRaid && Wanted && _swapped.Count > 0;

        // m is window glass this class draws with TraceSix's shader (swapped already, or to be)
        internal static bool Draws(Material m)
        {
            if (m == null || m.shader == null) return false;
            return (GiAssets.GameGlass != null && m.shader == GiAssets.GameGlass) || System.Array.IndexOf(TakenShaders, m.shader.name) >= 0;
        }

        // GiRaid.SetUpRaid
        internal static void Begin()
        {
            _inRaid = true;
            _dirty = true;
            _since = Time.unscaledTime;
            _rescans = 0;
        }

        // GiRaid.Update
        internal static void Tick()
        {
            bool wanted = _inRaid && Wanted;
            if (!wanted && _swapped.Count > 0) Restore(false);
            // (TraceSix's light on the glass only once the light volumes and their glass grid are up; else the game's light, FogSix's fog still)
            Shader.SetGlobalFloat(IdGi, wanted && GiConfig.On && GiProbes.Ready && GiProbes.GlassReady ? 1f : 0f);
            Shader.SetGlobalFloat(IdRaySun, GiSunWorld.RaysOwnSun ? 1f : 0f);
            if (!wanted) return;
            if (_rescans < RescanAfter.Length && Time.unscaledTime - _since >= RescanAfter[_rescans])
            {
                _rescans++;
                _dirty = true;
            }
            if (!_dirty) return;
            _dirty = false;
            Scan();
        }

        private static void Scan()
        {
            int before = _swapped.Count;
            foreach (Material m in GiUnity.FindAll<Material>())
            {
                if (m == null || !_done.Add(m.GetInstanceID())) continue;
                Shader s = m.shader;
                if (s == null) continue;
                int sid = s.GetInstanceID();
                if (!_isTaken.TryGetValue(sid, out bool taken)) _isTaken[sid] = taken = System.Array.IndexOf(TakenShaders, s.name) >= 0;
                if (!taken) continue;
                int queue = m.renderQueue;   // (a swap resets it to the shader's)
                m.shader = GiAssets.GameGlass;
                m.renderQueue = queue;
                // a shader whose compiled data did not make it into the bundle has no properties in the player: the game's back
                if (!m.HasProperty(Canary))
                {
                    m.shader = s;
                    m.renderQueue = queue;
                    _broken = true;
                    Plugin.MyLog.LogError("[TraceSix] Game Window Glass Lit By TraceSix: its shader has no usable data in the game (the bundle?). The game's window glass stays as it is.");
                    Restore(false);
                    return;
                }
                _swapped.Add(new Swapped { mat = m, shader = s, queue = queue });
                s.Hold();
            }
            if (_swapped.Count > before)
                Plugin.LogDetail("[TraceSix] Game Window Glass Lit By TraceSix: " + (_swapped.Count - before) + " window glass materials on TraceSix's glass (" + _swapped.Count + " in all).");
        }

        // GiRaid.EndRaid (raidOver), or the setting switched off
        internal static void Restore(bool raidOver)
        {
            if (raidOver) _inRaid = false;
            int back = 0;
            for (int i = 0; i < _swapped.Count; i++)
            {
                Swapped w = _swapped[i];
                w.shader.LetGo();
                if (w.mat == null || w.shader == null || w.mat.shader != GiAssets.GameGlass) continue;
                w.mat.shader = w.shader;
                w.mat.renderQueue = w.queue;
                back++;
            }
            if (_swapped.Count > 0) Plugin.LogDetail("[TraceSix] Game Window Glass Lit By TraceSix: " + back + " window glass materials back on their own shader.");
            _swapped.Clear();
            _done.Clear();
            _isTaken.Clear();
            _dirty = _inRaid;   // switched back on mid-raid: found again
            Shader.SetGlobalFloat(IdGi, 0f);
        }

        // GiAssets.Load: the bundle has no such shader (older) or the GPU can't draw it
        internal static void Unavailable(string why)
        {
            if (_warned) return;
            _warned = true;
            Plugin.MyLog.LogWarning("[TraceSix] Game Window Glass Lit By TraceSix is off: " + why);
        }
    }
}
