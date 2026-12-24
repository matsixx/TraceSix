// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace TraceSix.Source
{
    // The New Year event lays glowing pictures over Interchange's dead monitors, 2.9 mm in front of the detailed monitor's
    // screen. Its simpler model, drawn from about a metre (x the LOD bias), has no recessed screen: a flat front, 1.7 mm in
    // FRONT of the picture, so the monitor seemed to switch on only as one walked up to it. The picture goes ahead of both.
    // It keeps its own drawing distance, which is the monitor's.
    internal static class GiEventScreens
    {
        private const float Ahead = 0.004f;                                             // metres, at the monitor's own scale
        private static readonly Vector3 Facing = new Vector3(-0.0873f, -0.9962f, 0f);   // the four picture meshes', in their own space
        private static readonly HashSet<int> _moved = new HashSet<int>();               // once each, however often the map is read
        public static int Moved;

        public static void Consider(MeshRenderer r, Mesh mesh, List<Material> mats)
        {
            if (mats.Count != 1 || mats[0] == null || mesh.vertexCount != 4 || r.isPartOfStaticBatch) return;
            if (!mesh.name.StartsWith("Xmass_poster_oli_", StringComparison.Ordinal)
                || !mats[0].name.EndsWith("_emissive", StringComparison.Ordinal) || !_moved.Add(r.GetInstanceID())) return;
            r.transform.position = r.transform.TransformPoint(Facing * Ahead);
            Moved++;
        }
    }
}
