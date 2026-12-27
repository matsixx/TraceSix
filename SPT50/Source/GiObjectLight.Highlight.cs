// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Text;
using RenderStackStructure.AmbientHighlightStructure;
using UnityEngine;

namespace TraceSix.Source
{
    // The game's extra sky light on hands, gun and loot (its AmbientHighlight)
    internal static partial class GiObjectLight
    {
        // The game records it anew every frame (its main camera only), just before this mod's passes start: emptied then, it is
        // back by itself for the next render this mod does not light.
        private static AmbientHighlightRenderer _highlight;
        private static readonly int[] IdHighlightSh =
        {
            Shader.PropertyToID("_SHAr"), Shader.PropertyToID("_SHAg"), Shader.PropertyToID("_SHAb"),
            Shader.PropertyToID("_SHBr"), Shader.PropertyToID("_SHBg"), Shader.PropertyToID("_SHBb"), Shader.PropertyToID("_SHC")
        };

        private static void TakeHighlightOut(Camera cam)
        {
            AmbientHighlightRenderer highlight = GiSlots.FeatureOn<AmbientHighlightRenderer>(cam);
            if (highlight == null) return;
            highlight._commandBuffer.Clear();
            if (_highlight != null && _highlight.Pointer == highlight.Pointer) return;
            _highlight = highlight;
            var said = new StringBuilder("[TraceSix] The game's extra sky light on hands, gun and loot is taken out:");
            DescribeHighlight(said);
            Plugin.LogDetail(said.ToString());
        }

        // What it would add now for each stencil type it lists, before the surface's colour and the game's interior mask.
        private static void DescribeHighlight(StringBuilder sb)
        {
            var settings = _highlight?._feature?.Profile?._highlightSettings;
            if (settings == null) { sb.Append(" none here"); return; }
            MaterialPropertyBlock block = _highlight._propertyBlock;
            for (int i = 0; i < 7; i++) _sh[i] = block.GetVector(IdHighlightSh[i]);
            string up = Eval(Vector3.up), sideways = Eval(Vector3.forward);
            float sunHeight = _highlight._feature.SunHeight;
            foreach (HighlightSettings setting in settings)
                sb.Append(' ').Append(setting.StencilTypeToUse.ToString()).Append(" x ").Append(Mathf.Lerp(setting.HighlightMinMultiplier,
                    setting.HighlightMaxMultiplier, setting.HighlightIntensityCurve.Evaluate(sunHeight)).ToString("F2")).Append(',');
            sb.Append(" of facing up ").Append(up).Append(", sideways ").Append(sideways);
        }
    }
}
