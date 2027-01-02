// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using Comfort.Common;
using EFT.CameraControl;
using EFT.Hideout;
using UnityEngine;

namespace TraceSix.Source
{
    // The hideout as a map: a game world, a player and a camera as in a raid, no sky and no sun. What is its own:
    //  - It stays loaded behind the menus and the traders' rooms until a raid starts: Away. Each time it is shown again the game
    //    makes it a new camera.
    //  - Its rooms change while one is in it (an area built, a new floor, another light level): Changed, GiRaid reads the map again.
    //  - Where no lamp reaches, Unity's flat ambient lights it: every material adds it itself, so there is no pass for GameAmbient to
    //    empty. It is taken out of the level's settings, from where the game sets it for each camera.
    internal static class GiHideout
    {
        public const string Map = "hideout";
        private const float LookEvery = 1f, AwayEvery = 0.25f;

        private static HideoutController _home;
        private static readonly List<GameObject> _parts = new List<GameObject>();   // each level of each area
        private static readonly List<Transform> _points = new List<Transform>();    // what the floor, walls and ceiling are hung on
        private static int _seen, _read;
        private static float _nextLook, _nextAway;
        private static LevelSettings _level;     // not null: its flat light is taken out
        private static Color _flat;

        // The map that is read in is the hideout / ... and something else is on the screen
        internal static bool On { get; private set; }
        internal static bool Away { get; private set; }

        // (asked of the player: with FIKA on SPT 5.0 the hideout's world is of a raid's kind)
        internal static bool Entered
        {
            get
            {
                EFT.GameWorld world = World;
                EFT.Player you = world != null ? world.MainPlayer : null;
                return you != null && you is EFT.HideoutPlayer;
            }
        }

        private static EFT.GameWorld World => Singleton<EFT.GameWorld>.Instantiated ? Singleton<EFT.GameWorld>.Instance : null;

        // The object that stands for the hideout as the sky does for a raid's map: gone with its scene. Null until its areas are built
        // up as the player has them.
        public static Object Stage()
        {
            if (_home == null)
            {
                _home = GiUnity.FindOne<HideoutController>();
                _parts.Clear();
                _points.Clear();
                if (_home == null) return null;
                foreach (HideoutAreaLevel level in GiUnity.FindInScenes<HideoutAreaLevel>(true)) _parts.Add(level.gameObject);
                foreach (HideoutAreaDefaultLevel level in GiUnity.FindInScenes<HideoutAreaDefaultLevel>(true)) _parts.Add(level.gameObject);
                HideoutCustomizationItemsInstaller installer = _home.CustomizationItemsInstaller;
                if (installer != null)
                    foreach (HideoutCustomizationItemModelSpawnPoint point in new[] { installer._floorPoint, installer._wallPoint, installer._ceilingPoint })
                        if (point != null) _points.Add(point.transform);
            }
            return _home._lightInitialized ? _home : null;
        }

        // Nothing has changed since the last call (the coverings come from files of their own, a little after the rooms)
        public static bool Still()
        {
            int was = _seen;
            _seen = Look();
            return _seen == was;
        }

        // GiRaid: this map is read in from now on
        public static void Begin() => On = true;

        // ... its rooms as they are now
        public static void Reading()
        {
            if (On) _read = _seen = Look();
        }

        // Are the rooms other than they were read, and still? (looked at once a second)
        public static bool Changed()
        {
            if (!On || Time.unscaledTime < _nextLook) return false;
            _nextLook = Time.unscaledTime + LookEvery;
            return Still() && _seen != _read;
        }

        private static int Look()
        {
            if (_home == null) return 0;
            int all = (int)_home._currentLightingLevel;
            foreach (GameObject part in _parts) all = all * 31 + (part != null && part.activeInHierarchy ? 1 : 0);
            foreach (Transform point in _points)
            {
                if (point == null) continue;
                int count = point.childCount;
                all = all * 31 + count;
                for (int i = 0; i < count; i++)
                {
                    Transform child = point.GetChild(i);
                    all = all * 31 + (child.gameObject.activeSelf ? child.GetInstanceID() : 1);
                }
            }
            return all;
        }

        // GiRaid, every frame, before anything asks GiConfig.On. True: it is on the screen again, with another camera.
        public static bool Back(Camera camera)
        {
            if (!On) return false;
            bool was = Away;
            if (Time.unscaledTime >= _nextAway)
            {
                _nextAway = Time.unscaledTime + AwayEvery;
                // (the game puts this on the player while the hideout is shown, and takes it off as it is left)
                Away = !Entered || World.MainPlayer.GetComponent<PlayerCameraController>() == null;
            }
            Ambient(!Away && camera != null && GiConfig.On && GiProbes.Ready && (GiConfig.VrSupport.Value || !camera.Stereo()));
            return was && !Away;
        }

        // ours: this mod's light is in the picture
        private static void Ambient(bool ours)
        {
            if (ours == (_level != null)) return;
            if (ours)
            {
                _level = Singleton<LevelSettings>.Instantiated ? Singleton<LevelSettings>.Instance : null;
                if (_level == null) return;
                _flat = _level.SkyColor;
                Put(Color.black);
            }
            else
            {
                Put(_flat);
                _level = null;
            }
        }

        private static void Put(Color colour)
        {
            _level.SkyColor = colour;
            if (!Singleton<LevelSettings>.Instantiated || Singleton<LevelSettings>.Instance != _level) return;   // (a trader's room has its own)
            RenderSettings.ambientSkyColor = colour;
            RenderSettings.ambientLight = colour;
        }

        public static void End()
        {
            if (_level != null) _level.SkyColor = _flat;
            _level = null;
            _home = null;
            _parts.Clear();
            _points.Clear();
            _nextLook = _nextAway = 0f;
            On = Away = false;
        }
    }
}
