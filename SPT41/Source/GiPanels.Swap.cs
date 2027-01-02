// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using UnityEngine;

namespace TraceSix.Source
{
    // The game's area and tube lights on TraceSix's shaders, as SPT 4.1's game has them: each light its own material
    internal static partial class GiPanels
    {
        private static readonly Dictionary<Panel, Shader> _theirs = new Dictionary<Panel, Shader>();

        private static void Dress(bool on)
        {
            if (on == Dressed) return;
            if (on)
            {
                foreach (Panel p in _panels)
                {
                    if (p.Area != null) { _theirs[p] = p.Area.m_ProxyShader; Put(p, GiAssets.Panel); }
                    else if (p.Tube != null) { _theirs[p] = p.Tube.m_ProxyShader; Put(p, GiAssets.Tube); }
                }
            }
            else
            {
                foreach (KeyValuePair<Panel, Shader> l in _theirs) Put(l.Key, l.Value);
                _theirs.Clear();
            }
            _areasOn = _tubesOn = on;
        }

        private static string How() => "";

        // (a light not yet switched on makes its material from m_ProxyShader when it is)
        private static void Put(Panel p, Shader shader)
        {
            if (p.Area != null)
            {
                p.Area.m_ProxyShader = shader;
                if (p.Area.m_ProxyMaterial != null) p.Area.m_ProxyMaterial.shader = shader;
            }
            else if (p.Tube != null)
            {
                p.Tube.m_ProxyShader = shader;
                if (p.Tube.m_ProxyMaterial != null) p.Tube.m_ProxyMaterial.shader = shader;
            }
        }
    }
}
