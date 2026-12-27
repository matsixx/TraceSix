// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // What TraceSix does for a camera (GiCamera, GiRtCamera ...), here components on it. SPT50 has the same methods.
    internal static class GiPasses
    {
        public static T Get<T>(Camera camera) where T : GiCameraPass => camera.GetComponent<T>();
        public static T Add<T>(Camera camera) where T : GiCameraPass => camera.gameObject.AddComponent<T>();
        public static T AddForeign<T>(Camera camera) where T : GiCameraPass => camera.gameObject.AddComponent<T>();   // (another mod's camera)
        public static void Remove(GiCameraPass pass) => Object.Destroy(pass);
    }

    // Where TraceSix's command buffers go in a camera's render
    internal static class GiSlots
    {
        public static void AddCommandBuffer(Camera camera, CameraEvent cameraEvent, CommandBuffer buffer) => camera.AddCommandBuffer(cameraEvent, buffer);
        public static void RemoveCommandBuffer(Camera camera, CameraEvent cameraEvent, CommandBuffer buffer) => camera.RemoveCommandBuffer(cameraEvent, buffer);
    }
}
