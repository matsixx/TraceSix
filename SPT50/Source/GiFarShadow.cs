// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using RenderStackStructure.DistantShadowsStructure;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    internal static partial class GiSunWorld
    {
        // The game lays its far shadows (a map of the far meshes, drawn from a list of its own: DistantShadows) into the same mask as
        // the near ones. The rays shadow those meshes too, so that part is left out of the mask they are laid into. Answers the
        // shader keyword switched off for it; null = the game draws none now.
        internal static string NoFarShadow(Camera camera, CommandBuffer beforeMask, CommandBuffer afterMask)
        {
            DistantShadowsRenderer far = GiSlots.FeatureOn<DistantShadowsRenderer>(camera);
            if (far == null || !far.IsActive) return null;
            _farKeyword ??= DistantShadowShaderIds.SamplingKeyword;
            beforeMask.DisableShaderKeyword(_farKeyword);
            afterMask.EnableShaderKeyword(_farKeyword);
            return _farKeyword;
        }
        private static string _farKeyword;
    }
}
