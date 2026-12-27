// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Reflection;
using HarmonyLib;
using RenderStackStructure.Core;
using RenderStackStructure.StencilShadowsStructure;
using TraceSix.Source;
using UnityEngine;

namespace TraceSix.Patches
{
    // The game's renderer runs these for each of its cameras, every frame: before the camera culls, before it draws (this
    // frame's size and projection are set, the game's passes recorded) and after it has drawn.
    internal class GiCameraCullPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.Method(typeof(CameraRenderer), nameof(CameraRenderer.Cull));

        [PatchPostfix]
        private static void Postfix(CameraRenderer __instance)
        {
            Camera camera = __instance.Camera;
            GiSlots.Known(camera, __instance);
            if (GiRaid.Cam != null) GiSkyAmbient.Frame();
            GiPasses.PreCull(camera);
        }
    }

    internal class GiCameraRenderPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.Method(typeof(CameraRenderer), nameof(CameraRenderer.Render));

        [PatchPostfix]
        private static void Postfix(CameraRenderer __instance) => GiPasses.PreRender(__instance.Camera);
    }

    // Unity calls it for every camera, the game's or not.
    internal class GiCameraDrawnPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.Method(typeof(RenderStack), nameof(RenderStack.OnCameraPostRender));

        [PatchPostfix]
        private static void Postfix(Camera camera)
        {
            if (GiSlots.IsGameCamera(camera)) GiPasses.PostRender(camera);
        }
    }

    internal class GiCameraDisposePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() => AccessTools.Method(typeof(CameraRenderer), nameof(CameraRenderer.Dispose));

        [PatchPrefix]
        private static void Prefix(CameraRenderer __instance)
        {
            Camera camera = __instance.Camera;
            GiPasses.Released(camera);
            GiSlots.Forget(camera);
        }
    }

    // The interior mask's depth copied and its target set, before its volumes are drawn (GiNearInterior).
    internal class GiNearInteriorPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.Method(typeof(StencilShadowsRenderer), nameof(StencilShadowsRenderer.InitStencilBuffer));

        [PatchPostfix]
        private static void Postfix(StencilShadowsRenderer __instance) => GiNearInterior.Append(__instance._commandBuffer);
    }
}
