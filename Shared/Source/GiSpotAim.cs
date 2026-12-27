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
    // "Show Light Lookup Aim": the point "Log Light Lookup Ahead" would log (GiProbes.SpotHit, the game's colliders,
    // which can sit off the visible surface), drawn every frame - a beam from just under the view to it (the view's own line
    // is a dot to the eye) and a stub along that surface's facing. (No on-screen name: TraceSix does not reference IMGUI.)
    // Lines in the transparent queue: drawn after the game's lighting, so neither the voxels nor the light read them.
    internal static class GiSpotAim
    {
        private static GameObject _root;
        private static LineRenderer _beam, _stub;
        private static Material _mat;
        private static bool _saidNoShader;

        internal static void Tick(Camera cam)
        {
            if (!GiConfig.SpotAim.Value || cam == null || !GiProbes.SpotHit(cam, out RaycastHit hit))
            {
                Hide();
                return;
            }
            if (_root == null && !Create()) return;
            _root.SetActive(true);
            Transform view = cam.transform;
            float far = hit.distance;
            Vector3 from = view.position + view.forward * 0.3f - view.up * 0.12f + view.right * 0.08f;
            _beam.SetPosition(0, from);
            _beam.SetPosition(1, hit.point);
            _beam.startWidth = 0.004f;
            _beam.endWidth = 0.002f * far;                          // about as thick on screen at any distance
            _stub.SetPosition(0, hit.point);
            _stub.SetPosition(1, hit.point + hit.normal * (0.012f * far));
            _stub.startWidth = _stub.endWidth = 0.004f * far;
        }

        internal static void Hide()
        {
            if (_root != null) _root.SetActive(false);
        }

        private static bool Create()
        {
            if (_mat == null)
            {
                Shader shader = Shader.Find("Sprites/Default");
                if (shader == null)
                {
                    if (!_saidNoShader) Plugin.MyLog.LogWarning("[TraceSix] Show Light Lookup Aim: no Sprites/Default shader to draw the beam with.");
                    _saidNoShader = true;
                    return false;
                }
                _mat = new Material(shader) { name = "TraceSix Lookup Aim", hideFlags = HideFlags.DontSave };
            }
            _root = new GameObject("TraceSix Lookup Aim");                       // (in the raid's scene: gone with it)
            _beam = Line("Beam", new Color(1f, 0.2f, 1f, 0.9f));
            _stub = Line("Facing", new Color(1f, 1f, 0.1f, 1f));
            return true;
        }

        private static LineRenderer Line(string name, Color colour)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_root.transform, false);
            LineRenderer line = go.AddComponent<LineRenderer>();
            line.sharedMaterial = _mat;
            line.useWorldSpace = true;
            line.positionCount = 2;
            line.numCapVertices = 2;
            line.startColor = line.endColor = colour;
            line.shadowCastingMode = ShadowCastingMode.Off;
            line.receiveShadows = false;
            line.lightProbeUsage = LightProbeUsage.Off;
            line.reflectionProbeUsage = ReflectionProbeUsage.Off;
            return line;
        }
    }
}
