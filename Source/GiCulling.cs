// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using Koenigz.PerfectCulling;
using Koenigz.PerfectCulling.EFT;
using UnityEngine;

namespace TraceSix.Source
{
    // What the game's own culling has switched off FOR NOW, as against what is not part of the level.
    // The game culls by zone (DisablerCullingObject and what derives from it: the player is inside a trigger or
    // is not) and by distance (CullingObject). Either one holds a list of components it disables and a list of whole
    // GameObjects it deactivates. Its baked visibility (PerfectCulling) disables the renderers that cannot be seen from
    // where the camera is. The voxel world, the window markers and the lamps are collected ONCE, as the
    // raid loads, so what a zone the player is not standing in has deactivated at that moment must still be
    // taken: Present() tells switched off for now from not part of the level.
    internal static class GiCulling
    {
        private static readonly HashSet<int> _objects = new HashSet<int>();      // GameObjects a culling list deactivates
        private static readonly HashSet<int> _components = new HashSet<int>();   // components a culling list disables
        // Which zones list a mesh renderer: its latest entry in _listings, each pointing at the one before (-1 = none)
        private static readonly List<DisablerCullingObject> _zones = new List<DisablerCullingObject>();
        private static readonly Dictionary<int, int> _latest = new Dictionary<int, int>();
        private static readonly List<(int zone, int before)> _listings = new List<(int, int)>();
        private const int ByDistance = -1;        // (in place of a zone) listed by a distance culler
        public static int Cullers;

        public static void Collect()
        {
            _objects.Clear();
            _components.Clear();
            DropZones();
            Cullers = 0;
            try
            {
                foreach (CullingObject o in Resources.FindObjectsOfTypeAll<CullingObject>())     // derived types too
                {
                    if (o == null || !o.gameObject.scene.IsValid()) continue;
                    Cullers++;
                    Take(o._gameObjectsToTurnOff, o._componentsToTurnOff, null, ByDistance);
                }
                foreach (DisablerCullingObject o in Resources.FindObjectsOfTypeAll<DisablerCullingObject>())
                {
                    if (o == null || !o.gameObject.scene.IsValid()) continue;
                    Cullers++;
                    _zones.Add(o);
                    Take(o._gameObjectsToTurnOff, o._componentsToTurnOff, o._compsToTurnOffWhoIgnoreInversedColliders, _zones.Count - 1);
                }
            }
            catch (System.Exception e) { Plugin.MyLog.LogWarning("[TraceSix] Culling lists failed: " + e.GetType().Name + ": " + e.Message); }
            int listed = _components.Count, baked = 0, off = 0;
            try
            {
                foreach (PerfectCullingCrossSceneGroup o in Resources.FindObjectsOfTypeAll<PerfectCullingCrossSceneGroup>())
                    if (o != null && o.gameObject.scene.IsValid()) TakeBaked(o.bakeGroups, ref baked, ref off);
                foreach (PerfectCullingCrossSceneContent o in Resources.FindObjectsOfTypeAll<PerfectCullingCrossSceneContent>())
                    if (o != null && o.gameObject.scene.IsValid()) TakeBaked(o.BakeGroups, ref baked, ref off);
            }
            catch (System.Exception e) { Plugin.MyLog.LogWarning("[TraceSix] The baked visibility's lists failed: " + e.GetType().Name + ": " + e.Message); }
            Plugin.LogDetail("[TraceSix] Culling: " + Cullers + " of the game's culling zones and distance cullers found; between them they deactivate "
                + _objects.Count + " objects and disable " + listed + " components when the player is elsewhere. Its baked visibility switches "
                + baked + " more renderers, " + off + " of them off right now.");
        }

        // The renderers were on when their lists were baked: one that is off now is only out of sight.
        private static void TakeBaked(PerfectCullingBakeGroup[] groups, ref int baked, ref int off)
        {
            if (groups == null) return;
            foreach (PerfectCullingBakeGroup g in groups)
            {
                if (g?.renderers == null) continue;
                foreach (Renderer r in g.renderers)
                {
                    if (r == null || !_components.Add(r.GetInstanceID())) continue;
                    baked++;
                    if (!r.enabled) off++;
                }
            }
        }

        // Once the map's meshes are read (OnlyFromElsewhere's last user), and at the raid's end: nothing of the map is held on to.
        public static void DropZones()
        {
            _zones.Clear();
            _latest.Clear();
            _listings.Clear();
        }

        private static void Take(List<GameObject> gos, List<Component> cs, List<Component> cs2, int zone)
        {
            if (gos != null) foreach (GameObject g in gos) if (g != null) _objects.Add(g.GetInstanceID());
            TakeComponents(cs, zone);
            TakeComponents(cs2, zone);
        }

        private static void TakeComponents(List<Component> cs, int zone)
        {
            if (cs == null) return;
            foreach (Component c in cs)
            {
                if (c == null) continue;
                int id = c.GetInstanceID();
                _components.Add(id);
                if (!(c is MeshRenderer)) continue;
                _listings.Add((zone, _latest.TryGetValue(id, out int before) ? before : -1));
                _latest[id] = _listings.Count - 1;
            }
        }

        // Is this object part of the level as it stands: active, or inactive only because every inactive object
        // on the way up from it is one a culling list deactivates?
        public static bool Present(GameObject go)
        {
            if (go.activeInHierarchy) return true;
            for (Transform t = go.transform; t != null; t = t.parent)
                if (!t.gameObject.activeSelf && !_objects.Contains(t.gameObject.GetInstanceID())) return false;
            return true;
        }

        // Is this component one a culling list disables (so "disabled" does not mean "off")?
        public static bool Culls(Component c) => _components.Contains(c.GetInstanceID());

        // Is this a stand-in the game shows only while the player is somewhere else: outside the trigger boxes of every
        // zone that lists it, so gone by the time one stands at it? Interchange's 'fake_roof' sheets hide the mall's inside
        // from the parking lot; taken as a roof they kept the sun and sky out of every skylight. Farther than SkylineFrom
        // from its zones it is the skyline, which is there for good as far as the light goes.
        private const float SkylineFrom = 250f;
        public static bool OnlyFromElsewhere(Renderer r, Bounds b)
        {
            if (!_latest.TryGetValue(r.GetInstanceID(), out int at)) return false;
            float nearest = float.MaxValue;
            for (; at >= 0; at = _listings[at].before)
            {
                if (_listings[at].zone == ByDistance) return false;
                DisablerCullingObject zone = _zones[_listings[at].zone];
                if (zone == null || zone._colliders == null || (zone._inverseColliders != null && zone._inverseColliders.Count > 0)) return false;
                foreach (Collider c in zone._colliders)
                {
                    if (c == null) continue;
                    if (!(c is BoxCollider box)) return false;
                    nearest = Mathf.Min(nearest, Gap(box, b));
                }
            }
            return nearest > 0.01f && nearest < SkylineFrom;
        }

        // How far a world box lies from a trigger box, measured along the trigger's own axes (0 = they touch).
        private static float Gap(BoxCollider box, Bounds b)
        {
            Transform t = box.transform;
            Bounds q = VoxelScene.TransformBounds(b, t.worldToLocalMatrix);
            Vector3 gap = Vector3.zero, scale = t.lossyScale;
            for (int i = 0; i < 3; i++)
                gap[i] = Mathf.Max(0f, Mathf.Abs(q.center[i] - box.center[i]) - q.extents[i] - 0.5f * Mathf.Abs(box.size[i])) * Mathf.Abs(scale[i]);
            return gap.magnitude;
        }
    }
}
