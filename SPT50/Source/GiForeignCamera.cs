// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace TraceSix.Source
{
    // On another mod's camera (TraceSixApi), which the game's renderer does not run: Unity's own messages drive its passes.
    internal class GiForeignCamera : MonoBehaviour
    {
        private Camera _cam;

        public GiForeignCamera(IntPtr pointer) : base(pointer) { }

        [HideFromIl2Cpp]
        internal static void Drive(Camera camera)
        {
            if (!ClassInjector.IsTypeRegisteredInIl2Cpp<GiForeignCamera>()) ClassInjector.RegisterTypeInIl2Cpp<GiForeignCamera>();
            if (camera.GetComponent<GiForeignCamera>() == null) camera.gameObject.AddComponent<GiForeignCamera>()._cam = camera;
        }

        private void OnPreCull()
        {
            if (Drives()) GiPasses.PreCull(_cam);
        }

        private void OnPreRender()
        {
            if (Drives()) GiPasses.PreRender(_cam);
        }

        private void OnPostRender()
        {
            if (Drives()) GiPasses.PostRender(_cam);
        }

        [HideFromIl2Cpp]
        private bool Drives() => _cam != null && !GiSlots.IsGameCamera(_cam);
    }
}
