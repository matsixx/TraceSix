// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // The game's extra sky light on hands, gun and loot (its AmbientHighlight)
    internal static partial class GiObjectLight
    {
        // AmbientHighlight records its buffer anew at the end of every frame (OnRenderObject, the game's main camera only), so
        // emptied before a render it is back by itself for the next one this mod does not light.
        private static AmbientHighlight _highlight;
        private static CommandBuffer _highlightBuffer;
        private static Camera _highlightCamera;
        private static bool _highlightSaid;
        private static readonly int[] IdHighlightSh =
        {
            Shader.PropertyToID("_SHAr"), Shader.PropertyToID("_SHAg"), Shader.PropertyToID("_SHAb"),
            Shader.PropertyToID("_SHBr"), Shader.PropertyToID("_SHBg"), Shader.PropertyToID("_SHBb"), Shader.PropertyToID("_SHC")
        };

        // GiHandsHighlightPatch
        internal static void HighlightRecorded(AmbientHighlight highlight, CommandBuffer buffer, Camera camera)
        {
            if (!ReferenceEquals(_highlight, highlight)) _highlightSaid = false;
            _highlight = highlight;
            _highlightBuffer = buffer;
            _highlightCamera = camera;
        }

        private static void TakeHighlightOut(Camera cam)
        {
            if (_highlight == null || _highlightBuffer == null || cam != _highlightCamera) return;   // (its buffers go with it)
            _highlightBuffer.Clear();
            if (_highlightSaid) return;
            _highlightSaid = true;
            var said = new StringBuilder("[TraceSix] The game's extra sky light on hands, gun and loot is taken out:");
            DescribeHighlight(said);
            Plugin.LogDetail(said.ToString());
        }

        // What it would add now for each stencil type it lists, before the surface's colour and the game's interior mask.
        private static void DescribeHighlight(StringBuilder sb)
        {
            MaterialPropertyBlock block = _highlight != null ? _highlight._mpb : null;
            if (block == null || _highlight._highlightSettings == null || !TODSkyProvider.IsAvailable) { sb.Append(" none here"); return; }
            for (int i = 0; i < 7; i++) _sh[i] = block.GetVector(IdHighlightSh[i]);
            string up = Eval(Vector3.up), sideways = Eval(Vector3.forward);
            float sunHeight = -TODSkyProvider.Instance.LightObject.transform.forward.y;
            foreach (AmbientHighlight.HighlightSettings setting in _highlight._highlightSettings)
                sb.Append(' ').Append(setting.StencilTypeToUse).Append(" x ").Append(Mathf.Lerp(setting.HighlightMinMultiplier,
                    setting.HighlightMaxMultiplier, setting.HighlightIntensityCurve.Evaluate(sunHeight)).ToString("F2")).Append(',');
            sb.Append(" of facing up ").Append(up).Append(", sideways ").Append(sideways);
        }
    }
}
