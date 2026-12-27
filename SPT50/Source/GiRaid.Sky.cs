// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace TraceSix.Source
{
    internal partial class GiRaid
    {
        // The sky is a feature of the game's renderer, not an object of the raid: the raid's game world stands for it.
        private static Object FindSky() => GiSky.Found ? World() : null;
        private static bool IsSimpleSky(Object sky) => GiSky.Open == null;
        private static string SkyName(Object sky) => GiSky.Name;

        // The scope's camera, as the shared code found it last
        private static Camera _scope;
        internal static bool IsScope(Camera camera) => camera != null && _scope != null && camera.Pointer == _scope.Pointer;

        // Raid maps load as many additive scenes: the wait starts again with each one.
        private int _scenes;
        private float _nextLook;

        protected override void BeforeUpdate()
        {
            int scenes = SceneManager.sceneCount;
            bool more = scenes > _scenes;
            _scenes = scenes;
            if (!more)
            {
                // (a raid whose scenes replaced others one for one)
                if (_raidSky != 0 || _pending != null || Time.unscaledTime < _nextLook) return;
                _nextLook = Time.unscaledTime + 5f;
                if (!RaidReady() || World().GetInstanceID() == _leftAlone) return;
            }
            StopCoroutine(_pending);
            _pending = StartCoroutine(WaitForRaid());
        }
    }
}
