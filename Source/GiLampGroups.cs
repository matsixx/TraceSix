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
    // The game's switched groups (ControlledLampGroup): lamps and glowing meshes with one switch - a room's lights, the winter
    // event's market, dark until its generator runs. Off, the game blacks out the meshes' glow per object (a property block);
    // their materials still say lit. So what glows here asks its group: the string lights (GiStrings), the voxels (VoxelScene)
    // and the ray-traced scene (GiRt), and each is told when a group is switched. The group's Lights are GiLamps' own business.
    // A mesh's group is a number from 1; 0 = in none.
    internal static class GiLampGroups
    {
        private static ControlledLampGroup[] _groups = new ControlledLampGroup[0];
        private static bool[] _on = new bool[0];
        private static readonly Dictionary<int, int> _of = new Dictionary<int, int>();   // a renderer's instance ID -> its group

        // At the raid's set-up, before the meshes are read.
        public static void Collect()
        {
            Reset();
            _groups = Object.FindObjectsOfType<ControlledLampGroup>(true);
            _on = new bool[_groups.Length];
            int off = 0;
            for (int i = 0; i < _groups.Length; i++)
            {
                _on[i] = Lit(_groups[i]);
                if (!_on[i]) off++;
                if (_groups[i]._meshRenderers == null) continue;
                foreach (MeshRenderer r in _groups[i]._meshRenderers) if (r != null) _of[r.GetInstanceID()] = i + 1;
            }
            if (_groups.Length > 0)
                Plugin.LogDetail("[TraceSix] Switched light groups: " + _groups.Length + " with " + _of.Count + " meshes; " + off + " are off now: their meshes give no light until they are switched on.");
        }

        public static void Reset()
        {
            _groups = new ControlledLampGroup[0];
            _on = new bool[0];
            _of.Clear();
        }

        public static int Of(MeshRenderer r) => _of.Count > 0 && r != null && _of.TryGetValue(r.GetInstanceID(), out int group) ? group : 0;

        public static bool On(int group) => group <= 0 || group > _on.Length || _on[group - 1];

        // One that has not started yet has switched nothing: its meshes are drawn as their materials say.
        private static bool Lit(ControlledLampGroup g) => g._materialInitialEmissionMap.Count == 0 || g._currentLightState;

        // Every frame.
        public static void Tick()
        {
            for (int i = 0; i < _groups.Length; i++)
            {
                if (_groups[i] == null) continue;
                bool on = Lit(_groups[i]);
                if (on == _on[i]) continue;
                _on[i] = on;
                Plugin.LogDetail("[TraceSix] The light group '" + _groups[i].name.Trim() + "' was switched " + (on ? "on" : "off") + ".");
                GiStrings.Switched(i + 1);
                VoxelScene.Switched(i + 1);   // (the ray-traced scene looks for itself: GiRt.FollowDoors)
            }
        }
    }
}
