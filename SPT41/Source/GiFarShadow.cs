// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using UnityEngine;

namespace TraceSix.Source
{
    // EFT's distant shadows: a mask of their own, which the rays' sun shadows have to go into as well.
    internal partial class GiRtCamera
    {
        private DistantShadow _ds;
        private float _dsNextFind;

        // EFT's distant-shadow mask, when it precomputes one at the picture's size (else null: Unity's mask only).
        private RenderTexture DistantMask(int w, int h)
        {
            if (_ds == null && Time.unscaledTime >= _dsNextFind)
            {
                _dsNextFind = Time.unscaledTime + 5f;
                _ds = UnityEngine.Object.FindObjectOfType<DistantShadow>();
            }
            if (_ds == null || !_ds.PreComputeMask) return null;
            RenderTexture rt = _ds._shadowMaskFull;
            return rt != null && rt.IsCreated() && rt.width == w && rt.height == h ? rt : null;
        }
    }

    internal partial class GiRtScope
    {
        private DistantShadow _ds;
        private float _dsNextFind;

        // EFT's distant-shadow mask of the scope's picture, when it precomputes one at its size (else null)
        private RenderTexture DistantMask(int w, int h)
        {
            if (_ds == null && Time.unscaledTime >= _dsNextFind)
            {
                _dsNextFind = Time.unscaledTime + 5f;
                _ds = UnityEngine.Object.FindObjectOfType<DistantShadow>();
            }
            if (_ds == null || !_ds.PreComputeMask) return null;
            RenderTexture rt = _ds._shadowMaskFullOptic;
            return rt != null && rt.IsCreated() && rt.width == w && rt.height == h ? rt : null;
        }
    }
}
