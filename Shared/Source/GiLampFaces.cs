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
#if SPT50
    // (the game has two of each; its maps use these)
    using AreaLight = RenderStackStructure.Features.CustomLights.AreaLight;
#endif

    // The face an area light draws of itself (m_RenderSource: the Lab's bench lamps, light strips, lit shelves). They all share one
    // material, and it glows in the green of the Lab's TerraGroup signs. The lamp's own colour, m_SourceColor x its brightness, goes over
    // it as a property block: nothing that reads materials (GiEmission) knows it, and SPT 5.0 doesn't show it. So each colour gets a
    // copy of the material here, for the face and for the light it gives.
    internal static class GiLampFaces
    {
        private static readonly int IdEmission = Shader.PropertyToID("_EmissionColor");
        // SPT 5.0 takes the colour as it is stored, 4.1 through gamma -> linear
        internal static bool AsStored =
#if SPT50
            true;
#else
            false;
#endif

        private sealed class Copy { public Material mat; public Color own, theirs; }
        private sealed class Face { public AreaLight light; public MeshRenderer drawn; public Material theirs, drawnWith; }

        private static readonly List<Copy> _copies = new List<Copy>();
        private static readonly List<Face> _faces = new List<Face>();
        private static bool _own = true;   // the copies have the lamps' colours

        // At the raid's set-up, after GiEmission.Begin and before the meshes are read.
        public static void Collect()
        {
            Reset();
            // the game fades these lights by distance: their brightness close by
            var full = new Dictionary<int, float>();
            foreach (CullingAdvancedLightObject o in GiUnity.FindInScenes<CullingAdvancedLightObject>(true))
                if (o._light != null && o._maxLightIntensity > 0f) full[o._light.GetInstanceID()] = o._maxLightIntensity;
            var known = new Dictionary<string, Copy>();
            foreach (AreaLight l in GiUnity.FindInScenes<AreaLight>(true))
            {
                if (!l.m_RenderSource) continue;
                MeshRenderer r = l.GetComponent<MeshRenderer>();
                if (r == null) continue;
                // (either can be empty: the surface's until the lamp is first switched on, the lamp's on 4.1's bench lamps)
                Material drawnWith = r.sharedMaterial, theirs = drawnWith != null ? drawnWith : l.SourceMaterial;
                if (theirs == null || !theirs.HasProperty(IdEmission)) continue;
                Color own = Own(l.m_SourceColor, full.TryGetValue(l.GetInstanceID(), out float power) ? power : l.m_Intensity);
                float peak = own.maxColorComponent, most = theirs.GetColor(IdEmission).maxColorComponent;
                if (peak <= 0f || most <= 0f) continue;
                if (peak > most) { own *= most / peak; own.a = 1f; }   // (never brighter than the material: a few tiny lamps are 10x that)
                string key = theirs.GetInstanceID() + own.ToString("F2");
                if (!known.TryGetValue(key, out Copy c))
                {
                    c = new Copy { mat = new Material(theirs) { name = theirs.name + " (TraceSix)", hideFlags = HideFlags.DontSave }, own = own, theirs = theirs.GetColor(IdEmission) };
                    c.mat.SetColor(IdEmission, own);
                    GiEmission.Of(c.mat);   // (read now: the copy shows the game's colour while the mod is off)
                    known[key] = c;
                    _copies.Add(c);
                }
                _faces.Add(new Face { light = l, drawn = r, theirs = l.SourceMaterial, drawnWith = theirs });
                l.SourceMaterial = c.mat;
                r.sharedMaterial = c.mat;
            }
            if (_faces.Count > 0) Plugin.LogDetail("[TraceSix] Lamps that draw a face of their own: " + _faces.Count + ", in " + _copies.Count + " colours.");
        }

        private static Color Own(Color c, float power) => new Color(Stored(c.r) * power, Stored(c.g) * power, Stored(c.b) * power, 1f);
        private static float Stored(float x) => AsStored ? x : x <= 0.04045f ? x / 12.92f : Mathf.Pow((x + 0.055f) / 1.055f, 2.4f);

        // Every frame in a raid: with the mod off as the game draws them.
        public static void Tick()
        {
            if (GiConfig.On == _own) return;
            _own = GiConfig.On;
            foreach (Copy c in _copies) if (c.mat != null) c.mat.SetColor(IdEmission, _own ? c.own : c.theirs);
        }

        // The raid is over: as the game has them.
        public static void Reset()
        {
            foreach (Face f in _faces)
            {
                if (f.light != null) f.light.SourceMaterial = f.theirs;
                if (f.drawn != null) f.drawn.sharedMaterial = f.drawnWith;
            }
            foreach (Copy c in _copies) if (c.mat != null) Object.Destroy(c.mat);
            _faces.Clear();
            _copies.Clear();
            _own = true;
        }
    }
}
