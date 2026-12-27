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
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "Light Through Cloth": sunlit cloth lets part of the sun through, diffused. Tarkov draws cloth as an opaque wall,
    // so under a tent, an awning or Interchange's stage cloth the light was as under a roof.
    //   Which materials: the game's cloth shader (Cloth/ClothShader, _backface; its swaying water, moss and hanging wires are
    // not cloth) and, on the solid shaders (p0/...), cloth by its material name - every other tent, tarp, awning, umbrella,
    // curtain, flag and camo net is drawn with the same shaders as walls. Read from the meshes VoxelScene reads (so whatever a
    // raid loads from bundles is seen too).
    //   Three parts, one setting (the share of the sun on the far side that comes through):
    //   - the cloth's own shaded side glows (CLOTHGLOW + CLOTHADD after the lighting, every render this mod lights: each eye in
    //     VR), the sun on its far side from the ray-traced sun shadow where it ran this frame, else the voxels;
    //   - the ray-traced light's rays (light rays, light cells, ReflectSix's): a hit on a cloth's shaded side carries the sun on
    //     its far side (GISixRTTrace SunHit, gSunP.y bit 1024; the cloth flag on its material tile - so with Ray-Traced Textures);
    //   - the voxel light's rays: a voxel that is mostly cloth is marked (GISixVoxelize bit 31), CellRay the same.
    // Sun only: the sky through cloth is not added (its far side's sky light would need a second look up per hit).
    internal static class GiCloth
    {
        private const CameraEvent Evt = CameraEvent.AfterLighting;
        // m + share of the depth: how far the picture's surface may be from the cloth as this pass draws it (Cloth/ClothShader
        // sways in the wind; the copy drawn here does not)
        public static float DepthSlack = 0.1f, DepthSlackPerMetre = 0.01f;
        public static float Reach = 150f;   // m: cloth farther than this does not glow (its light in the rays stays)
        private static readonly int IdLight = Shader.PropertyToID("_GiClothLight"), IdRtSun = Shader.PropertyToID("_GiClothRtSun"),
            IdSlack = Shader.PropertyToID("_GiClothSlack"), IdTex = Shader.PropertyToID("_GiClothTex");

        //--- which materials are cloth ---------------------------------------------------------------------------------------
        private static readonly Dictionary<int, bool> _isCloth = new Dictionary<int, bool>();
        private static readonly HashSet<string> NotClothShader = new HashSet<string> { "water", "moss", "wire", "wires", "dirt", "billboard" };
        private static readonly HashSet<string> ClothWord = new HashSet<string>
        {
            "awning", "awnings", "umbrella", "umbrellas", "parasol", "curtain", "curtains", "drape", "drapes", "drapery",
            "flag", "flags", "cloth", "canvas", "fabric", "banner", "banners", "tarpaulin"
        };
        // camo only as a net (camo paint is on crates and vehicles too)
        private static readonly HashSet<string> CamoWord = new HashSet<string> { "camo", "camoflage", "camouflage", "maskirovka" };
        private static readonly HashSet<string> NetWord = new HashSet<string> { "net", "nets", "netting" };
        private static readonly string[] ClothStart = { "tent", "tarp" };
        private static readonly HashSet<string> NotCloth = new HashSet<string>
        {
            "armor", "armour", "leather", "chair", "chairs", "sofa", "seat", "seats", "carpet", "rug", "flagstone", "flagstones",
            "clothes", "pole", "poles", "frame", "metal", "rope", "ropes", "stand", "tennis",
            // cloth lying on or over something solid: heaps, a body's sheet, covered boxes, tablecloths, loot
            "heap", "heaps", "thrown", "corbse", "corpse", "box", "boxes", "barrel", "barrels", "pallet", "pallets", "table",
            "napkin", "napkins", "sponge", "item", "barter", "trash", "ring", "rings"
        };
        private static readonly List<string> _words = new List<string>();

        // Cloth that lets sunlight through: the game's cloth shader, or a solid shader with a cloth name. Not glass, not see-through.
        internal static bool IsCloth(Material m)
        {
            if (m == null || m.shader == null) return false;
            int id = m.GetInstanceID();
            if (_isCloth.TryGetValue(id, out bool yes)) return yes;
            yes = Classify(m);
            _isCloth[id] = yes;
            return yes;
        }

        private static bool Classify(Material m)
        {
            if (m.renderQueue >= 2500 || GiGlass.SeeThrough(m)) return false;
            string shader = m.shader.name;
            Words(m.name);
            if (shader.StartsWith("Cloth/"))
            {
                foreach (string w in _words) if (NotClothShader.Contains(w)) return false;
                return true;
            }
            if (!shader.StartsWith("p0/")) return false;
            bool cloth = false, camo = false, net = false;
            foreach (string w in _words)
            {
                if (NotCloth.Contains(w)) return false;
                if (ClothWord.Contains(w)) cloth = true;
                camo |= CamoWord.Contains(w);
                net |= NetWord.Contains(w);
                foreach (string s in ClothStart) if (w.StartsWith(s)) cloth = true;
            }
            return cloth || camo && net;
        }

        // A material name in lower-case words: split at anything not a letter and where lower case turns to upper
        // ("Military_tent_02" -> military, tent; "ScenePropTent" -> scene, prop, tent).
        private static void Words(string name)
        {
            _words.Clear();
            var sb = new StringBuilder();
            char prev = ' ';
            foreach (char ch in name)
            {
                bool letter = char.IsLetter(ch);
                if (!letter || (char.IsUpper(ch) && char.IsLower(prev)))
                {
                    if (sb.Length > 0) { _words.Add(sb.ToString()); sb.Length = 0; }
                }
                if (letter) sb.Append(char.ToLowerInvariant(ch));
                prev = ch;
            }
            if (sb.Length > 0) _words.Add(sb.ToString());
        }

        //--- the cloth renderers (VoxelScene's meshes) ------------------------------------------------------------------------
        private struct Piece { public Renderer r; public int sub; }
        private static readonly List<Piece> _pieces = new List<Piece>();
        private static readonly HashSet<int> _seen = new HashSet<int>();
        private static readonly Dictionary<string, int> _found = new Dictionary<string, int>();
        private static bool _reported;

        // A drawn mesh VoxelScene takes (mats = its solid materials by submesh, null for the rest).
        internal static void Consider(Renderer r, Material[] mats)
        {
            if (r == null || mats == null || !_seen.Add(r.GetInstanceID())) return;
            for (int i = 0; i < mats.Length; i++)
            {
                if (!IsCloth(mats[i])) continue;
                _pieces.Add(new Piece { r = r, sub = i });
                string key = mats[i].name + " (" + mats[i].shader.name + ")";
                _found.TryGetValue(key, out int n);
                _found[key] = n + 1;
            }
        }

        // A new raid (VoxelScene.Reset)
        internal static void Clear()
        {
            _pieces.Clear();
            _near.Clear();
            _seen.Clear();
            _found.Clear();
            _isCloth.Clear();
            _reported = false;
        }

        // After the map's meshes are read: what was taken for cloth (Debug Log)
        internal static void Report()
        {
            if (_reported) return;
            _reported = true;
            if (_found.Count == 0) { Plugin.LogDetail("[TraceSix] Light Through Cloth: no cloth found in this map."); return; }
            var sb = new StringBuilder("[TraceSix] Light Through Cloth: ").Append(_pieces.Count).Append(" pieces of cloth, ")
                .Append(_found.Count).Append(" materials: ");
            var list = new List<KeyValuePair<string, int>>(_found);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            for (int i = 0; i < list.Count; i++) sb.Append(i > 0 ? ", " : "").Append(list[i].Key).Append(" x").Append(list[i].Value);
            Plugin.LogDetail(sb.Append('.').ToString());
        }

        internal static int Pieces => _pieces.Count;

        // The share that comes through (0 = off), as the shaders read it
        internal static float Light => GiTest.NoCloth ? 0f : Mathf.Clamp01(GiConfig.ClothLight.Value);
        // The rays' "a hit on its shaded side gets the sun on its far side" (gSunP.y bit 1024)
        internal static bool AnyLight => Light > 0f;

        //--- the glow on the picture -----------------------------------------------------------------------------------------
        private class CamState { public CommandBuffer cb; public int frame = -1, built = -1; public bool on; }
        private static readonly Dictionary<Camera, CamState> _cams = new Dictionary<Camera, CamState>();
        private static readonly List<Camera> _drop = new List<Camera>();
        private static Material _mat;
        private static int _passGlow = -1, _passAdd = -1, _passSunRays = -1;
        private static readonly List<Piece> _near = new List<Piece>();
        private static int _nearFrame = -1;
        private static bool _saidMissing;

        // Before the camera renders, next to GiObjectLight.Begin (each eye's render in VR). The cloth near it, drawn once a frame.
        internal static void Begin(Camera cam)
        {
            if (cam == null) return;
            if (!_cams.TryGetValue(cam, out CamState c)) _cams[cam] = c = new CamState();
            c.frame = Time.frameCount;
            bool want = Light > 0f && _pieces.Count > 0 && Shader.GetGlobalVector("_GiSunDir").w > 0.5f && Ready()
                && _passGlow >= 0 && _passAdd >= 0;
            if (!want) { Detach(cam, c); return; }
            if (c.cb == null) c.cb = new CommandBuffer { name = "TraceSix Light Through Cloth" };
            if (c.built != Time.frameCount)
            {
                c.built = Time.frameCount;
                Build(c.cb, cam.transform.position);
            }
            if (!c.on)
            {
                GiSlots.AddCommandBuffer(cam, Evt, c.cb);
                c.on = true;
            }
        }

        // Every frame (GiRaid): the share for the shaders, and off cameras that no longer Begin.
        internal static void Tick()
        {
            Shader.SetGlobalFloat(IdLight, Light);
            Shader.SetGlobalFloat(IdRtSun, 0f);   // (GiRt's sun mask buffer sets it again for the render it runs in)
            Shader.SetGlobalVector(IdSlack, new Vector4(Mathf.Max(DepthSlack, 0f), Mathf.Max(DepthSlackPerMetre, 0f), 0f, 0f));
            if (_cams.Count == 0) return;
            _drop.Clear();
            foreach (KeyValuePair<Camera, CamState> kv in _cams)
                if (kv.Key == null || Time.frameCount - kv.Value.frame > 2) _drop.Add(kv.Key);
            foreach (Camera cam in _drop)
            {
                CamState c = _cams[cam];
                if (cam != null) Detach(cam, c);
                c.cb?.Release();
                _cams.Remove(cam);
            }
        }

        private static void Detach(Camera cam, CamState c)
        {
            if (c.on && c.cb != null) GiSlots.RemoveCommandBuffer(cam, Evt, c.cb);
            c.on = false;
        }

        // The material and its passes, once (false = no bundle yet).
        private static bool Ready()
        {
            if (_mat != null) return true;
            if (GiAssets.Probes == null) return false;
            _mat = GiSkyAmbient.NewProbesMaterial();
            _passGlow = _mat.FindPass("CLOTHGLOW");
            _passAdd = _mat.FindPass("CLOTHADD");
            _passSunRays = _mat.FindPass("CLOTHSUNRAYS");
            if ((_passGlow < 0 || _passAdd < 0) && !_saidMissing)
            {
                _saidMissing = true;
                Plugin.MyLog.LogWarning("[TraceSix] The tracesix bundle lacks CLOTHGLOW / CLOTHADD: cloth does not glow where the sun comes through it. Rebuild the bundle.");
            }
            return true;
        }

        // _GiClothRtSun: set by GiRt's sun mask buffer when this render's ray-traced sun shadow is there; cleared after.
        private static void Build(CommandBuffer cb, Vector3 at)
        {
            cb.Clear();
            BuildCloth(cb, at);
            cb.SetGlobalFloat(IdRtSun, 0f);
        }

        // GiRt, right after RTSUNRAYS into the same texture: that leaves out surfaces that get no sunlight, but cloth turned from
        // the sun shows what falls on its far side - its rays back
        internal static void SunRays(CommandBuffer cb, Vector3 at)
        {
            if (Light <= 0f || _pieces.Count == 0 || !Ready() || _passSunRays < 0) return;
            foreach (Piece p in Near(at)) cb.DrawRenderer(p.r, _mat, p.sub, _passSunRays);
        }

        // The cloth within Reach that Unity drew last frame (its LOD level in view), looked up once a frame
        private static List<Piece> Near(Vector3 at)
        {
            if (_nearFrame == Time.frameCount) return _near;
            _nearFrame = Time.frameCount;
            _near.Clear();
            float reach2 = Reach * Reach;
            foreach (Piece p in _pieces)
            {
                Renderer r = p.r;
                if (r == null || !r.enabled || !r.isVisible || !r.gameObject.activeInHierarchy) continue;
                if (r.bounds.SqrDistance(at) <= reach2) _near.Add(p);
            }
            return _near;
        }

        // That cloth into a texture of its own (the brightest where cloth lies over cloth), then added to the picture.
        private static void BuildCloth(CommandBuffer cb, Vector3 at)
        {
            cb.GetTemporaryRT(IdTex, -1, -1, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            cb.SetRenderTarget(IdTex);
            cb.ClearRenderTarget(false, true, Color.clear);
            foreach (Piece p in Near(at)) cb.DrawRenderer(p.r, _mat, p.sub, _passGlow);
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, _mat, _passAdd, MeshTopology.Triangles, 3);
            cb.ReleaseTemporaryRT(IdTex);
        }

        internal static void Describe(StringBuilder sb)
        {
            sb.Append("Light Through Cloth: ").Append(Light.ToString("F2")).Append(" of the sun, ").Append(_pieces.Count).Append(" pieces of cloth in the map");
            int on = 0;
            foreach (CamState c in _cams.Values) if (c.on) on++;
            sb.Append(", glowing on ").Append(on).Append(" camera(s).");
        }
    }
}
