// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // Several render targets at once without a new array a call: CommandBuffer.SetRenderTarget copies them into the buffer as it
    // is called, so one array of each length serves every call.
    internal static class GiMrt
    {
        private static readonly RenderTargetIdentifier[] _two = new RenderTargetIdentifier[2], _three = new RenderTargetIdentifier[3],
            _four = new RenderTargetIdentifier[4], _eight = new RenderTargetIdentifier[8];

        internal static RenderTargetIdentifier[] Of(RenderTargetIdentifier a, RenderTargetIdentifier b)
        {
            _two[0] = a; _two[1] = b;
            return _two;
        }

        internal static RenderTargetIdentifier[] Of(RenderTargetIdentifier a, RenderTargetIdentifier b, RenderTargetIdentifier c)
        {
            _three[0] = a; _three[1] = b; _three[2] = c;
            return _three;
        }

        internal static RenderTargetIdentifier[] Of(RenderTargetIdentifier a, RenderTargetIdentifier b, RenderTargetIdentifier c, RenderTargetIdentifier d)
        {
            _four[0] = a; _four[1] = b; _four[2] = c; _four[3] = d;
            return _four;
        }

        internal static RenderTargetIdentifier[] Of(RenderTargetIdentifier a, RenderTargetIdentifier b, RenderTargetIdentifier c, RenderTargetIdentifier d,
                                                    RenderTargetIdentifier e, RenderTargetIdentifier f, RenderTargetIdentifier g, RenderTargetIdentifier h)
        {
            _eight[0] = a; _eight[1] = b; _eight[2] = c; _eight[3] = d; _eight[4] = e; _eight[5] = f; _eight[6] = g; _eight[7] = h;
            return _eight;
        }
    }
}
