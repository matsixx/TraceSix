// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace TraceSix.Source
{
    // "Tinted Light Through Game Glass": the game's own coloured window glass - drawn see-through by the game, after the
    // opaque world (Interchange's dome, Streets' and Ground Zero's blue panes, Labs' green) - is left out of the voxels and the rays
    // as all glass is (VoxelScene.Solid), so light came through it clear. Taken in as see-through glass like GiGlass's panes:
    // - the ray-traced scene (VoxelScene.Add -> GiRt.Place; its tile marked the game's, [3i + 1].y: no mortar, its opacity is how
    //   much of its colour the light takes, and it never stops a reflection ray - GISixRTTrace GlassThrough / GlassHit),
    // - the voxels' glass volume (VoxelScene.VoxGlassMat, GISixVoxelize _GiGlassVox 2),
    // - the glass sun map (its triangles and their tint: GiGlass.SunMap, GISixProbes GLASSSUNTINT).
    // Grey glass is left clear: a material is taken only when its colour (_Color x its texture's average) has a hue.
    internal static class GiGameGlass
    {
        public static float MinSaturation = 0.12f;   // (brightest - dimmest) / brightest channel of that colour; below = grey, left clear
        public static float MinBrightness = 0.02f;   // a colour this dark has no hue to read (Shoreline's black 'glass_tone')

        private struct Info { public bool takes; public Color hue; public float strength; }
        private static readonly Dictionary<int, Info> _info = new Dictionary<int, Info>();
        private static readonly Dictionary<string, string> _taken = new Dictionary<string, string>();
        private static readonly List<GiGlass.Pane> _panes = new List<GiGlass.Pane>();
        private static readonly HashSet<long> _paneIds = new HashSet<long>();
        private static readonly List<Color> _paneTint = new List<Color>();
        private static bool _on, _onKnown;
        private static Texture2D _read;

        // the sun map's triangles (3 corners each, in the world) and each triangle's tint (rgb the light through it, a = 1)
        internal static GraphicsBuffer Tris, Tint;
        internal static int TriVerts;
        internal static int Version;   // bumped when the buffers change (GiGlass.SunMap draws again)

        // A material of the game's coloured glass was met this raid: the voxels' glass volume is wanted
        internal static bool Any => _on && _taken.Count > 0;

        // VoxelScene.Reset (a new raid, and the end of one): the setting is read once a raid - the scene is built with it
        internal static void Clear()
        {
            _onKnown = false;
            _on = false;
            _info.Clear();
            _taken.Clear();
            _panes.Clear();
            _paneIds.Clear();
            _paneTint.Clear();
            Release();
        }

        private static void Release()
        {
            Tris?.Release();
            Tint?.Release();
            Tris = Tint = null;
            TriVerts = 0;
            Version++;
        }

        // Is m the game's coloured see-through glass?
        internal static bool Takes(Material m)
        {
            if (!_onKnown) Decide();
            if (!_on || m == null || m.shader == null) return false;
            int id = m.GetInstanceID();
            if (!_info.TryGetValue(id, out Info i))
            {
                i = Classify(m);
                _info[id] = i;
                if (i.takes && !_taken.ContainsKey(m.name))
                    _taken[m.name] = "hue " + i.hue.r.ToString("0.00") + "/" + i.hue.g.ToString("0.00") + "/" + i.hue.b.ToString("0.00")
                                     + ", opacity " + i.strength.ToString("0.00");
            }
            return i.takes;
        }

        // The setting, once a raid - and only with the shaders that know the game's glass (GLASSSUNTINT comes in the same build
        // as the voxelizer's and the ray tracing's: an older bundle beside this DLL would take it for TraceSix's frosted glass)
        private static void Decide()
        {
            if (GiAssets.Probes == null) return;   // (not loaded yet: asked again)
            _onKnown = true;
            _on = false;
            if (!GiConfig.GameGlassTint.Value) return;
            var probe = new Material(GiAssets.Probes) { hideFlags = HideFlags.DontSave };
            _on = probe.FindPass("GLASSSUNTINT") >= 0;
            Object.Destroy(probe);
            if (!_on) Plugin.MyLog.LogWarning("[TraceSix] Tinted Light Through Game Glass: off - the shader bundle is older than this DLL.");
        }

        // How much of its colour the light takes (its _Color's alpha; the ray tracing x the texture's alpha per texel)
        internal static float Strength(Material m) => m != null && _info.TryGetValue(m.GetInstanceID(), out Info i) ? i.strength : 1f;

        private static Info Classify(Material m)
        {
            var i = new Info();
            if (GiGlass.IsGlass(m)) return i;   // (GiGlass's own panes)
            // drawn see-through by the game: the transparent queue, or a transparent shader (FogSix moves the game's solid-shader
            // window glass into the opaque queue: that glass is drawn solid and stays out)
            if (m.renderQueue < 2450 && m.shader.name.IndexOf("Transparent", System.StringComparison.OrdinalIgnoreCase) < 0) return i;
            string n = m.name.ToLowerInvariant();
            if (!(n.Contains("glass") || n.Contains("galss") || n.Contains("steklo"))) return i;
            if (n.Contains("shard") || n.Contains("pile")) return i;   // (the broken bits on the floor)
            Color c = m.HasProperty("_Color") ? m.GetColor("_Color") : Color.white;
            Texture t = m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : null;
            Color avg = t != null ? Average(t) : Color.white;
            float r = c.r * avg.r, g = c.g * avg.g, b = c.b * avg.b;
            float hi = Mathf.Max(r, Mathf.Max(g, b)), lo = Mathf.Min(r, Mathf.Min(g, b));
            if (hi < MinBrightness || (hi - lo) / hi < MinSaturation) return i;
            i.takes = true;
            i.hue = new Color(r / hi, g / hi, b / hi, 1f);
            i.strength = Mathf.Clamp01(c.a);
            return i;
        }

        // A texture's average colour: drawn small (the GPU takes the mip that fits) and read back. Once per material, at the read
        // of the map.
        internal static Color Average(Texture t)
        {
            const int size = 32;
            RenderTexture rt = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32);
            RenderTexture was = RenderTexture.active;
            try
            {
                Graphics.Blit(t, rt);
                RenderTexture.active = rt;
                if (_read == null) _read = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave };
                _read.ReadPixels(new Rect(0, 0, size, size), 0, 0, false);
                Color32[] px = _read.GetPixels32().Copied();
                float r = 0f, g = 0f, b = 0f, a = 0f;
                foreach (Color32 p in px) { r += p.r; g += p.g; b += p.b; a += p.a; }
                float k = 1f / (255f * px.Length);
                return new Color(r * k, g * k, b * k, a * k);
            }
            catch (System.Exception) { return Color.white; }
            finally
            {
                RenderTexture.active = was;
                RenderTexture.ReleaseTemporary(rt);
            }
        }

        // VoxelScene.Add, for submesh sub of a renderer drawn at its finest detail: its triangles go into the sun map
        internal static void Consider(MeshRenderer r, int sub, Material m)
        {
            if (!Takes(m)) return;
            long key = (long)r.GetInstanceID() * 64 + sub;
            if (!_paneIds.Add(key)) return;
            _info.TryGetValue(m.GetInstanceID(), out Info i);
            _panes.Add(GiGlass.NewPane(r, sub, m));
            // the light through it: its colour by its opacity (the texture's alpha is in the ray tracing's colour only)
            Color h = i.hue;
            _paneTint.Add(new Color(Mathf.Lerp(1f, h.r, i.strength), Mathf.Lerp(1f, h.g, i.strength), Mathf.Lerp(1f, h.b, i.strength), 1f));
        }

        // VoxelScene, once the map is read: the panes' triangles into the sun map's buffers; the materials taken into the log
        internal static void Build()
        {
            Release();
            if (!_on) return;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var pts = new List<Vector3>();
            var tint = new List<Vector4>();
            int used = 0, unread = 0, outside = 0;
            string why = null;
            GiGlass.TrianglesOf(_panes, pts, (at, count) =>
            {
                Color c = _paneTint[at];
                for (int k = 0; k < count / 3; k++) tint.Add(new Vector4(c.r, c.g, c.b, 1f));
            }, ref used, ref unread, ref outside, ref why);
            if (pts.Count > 0)
            {
                Tris = new GraphicsBuffer(GraphicsBuffer.Target.Structured, pts.Count, 12);
                Tris.Upload(pts);
                Tint = new GraphicsBuffer(GraphicsBuffer.Target.Structured, tint.Count, 16);
                Tint.Upload(tint);
                TriVerts = pts.Count;
            }
            var sb = new StringBuilder("[TraceSix] Tinted Light Through Game Glass: ").Append(_taken.Count).Append(" coloured glass materials");
            foreach (KeyValuePair<string, string> e in _taken) sb.Append("\n  ").Append(e.Key).Append(" (").Append(e.Value).Append(')');
            sb.Append("\n  sun map: ").Append(used).Append(" of ").Append(_panes.Count).Append(" panes, ").Append(pts.Count / 3).Append(" triangles (")
              .Append(sw.ElapsedMilliseconds).Append(" ms)");
            if (unread > 0) sb.Append("; ").Append(unread).Append(" not readable").Append(why != null ? " (" + why + ")" : "");
            if (outside > 0) sb.Append("; ").Append(outside).Append(" left out: their triangles are not where their renderer is");
            Plugin.LogDetail(sb.ToString());
        }

        internal static void Describe(StringBuilder sb)
        {
            sb.Append("Tinted light through game glass: ");
            if (!_on) { sb.Append("off"); return; }
            sb.Append(_taken.Count).Append(" coloured materials, ").Append(TriVerts / 3).Append(" triangles in the sun map");
        }
    }
}
