// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using Comfort.Common;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "Real Scope Lens Reflections": WTT-ContentBackport's scopes add a glass disc on the eyepiece ('*_glass_LOD0', shader
    // 'CW FX/OpticLens', shipped in each scope's bundle) that mirrors a fixed cubemap. On the gun in YOUR hands that glass is drawn
    // with TraceSix's lens (GISixLens.shader -> TraceSixProbes' LENS pass); every other scope (loot, bots, the guns on your back)
    // keeps the backport's. Not the game's own lens: OpticSight.LensRenderer is the scope's 'linza'.
    // A scope's material is shared by every copy of that scope: the held gun's glass gets copies of its own, taken off again when
    // the gun leaves your hands (the weapon goes back to the game's pool), the setting is switched off or the raid ends.
    // The glass sits on the eyepiece, just in front of the game's lens picture, which is drawn over it afterwards (SSAAPropagator):
    // while a scope is in use, glass within AimedGlassNear of the camera is the one aimed through - never seen, so left with the cubemap,
    // and nothing is traced or drawn for it.
    // What it mirrors: with Ray Tracing (flat screen, the main camera) traced mirror rays like the game's window glass
    // (GiRtGameGlassRefl, LENSRAYS), dark where none reaches. Else the LENSMAP pass draws what is round the scope into a small
    // picture once a frame - the voxel world lit with TraceSix's light -, which both eyes' glass reads. LENSMAP never runs beside the
    // rays: the game's device has hung on that march when it was part of the glass itself.
    internal static class GiLens
    {
        private const string BackportShader = "CW FX/OpticLens";
        private const float RescanGap = 0.5f;
        // Camera to the farthest point of the aimed scope's glass, over the backport's scopes: 17 cm (Trihawk, glass at the front)
        private const float AimedGlassNear = 0.20f, AimedGlassFar = 0.25f;

        // The small picture: directions a side (the whole sphere; the domed glass mirrors about half of it)
        public static int MapSide = 192;
        private static RenderTexture _map;
        private static bool _mapDrawn, _mapDark;   // (_mapDark: cleared, for the rays)
        // Frames in a row the rays should have lit the glass and did not; past UnlitMost LENSMAP takes over
        private const int UnlitMost = 30;
        private static int _unlit;
        private static int _mapPass = -1;
        private static Material _mapMat;
        private static CommandBuffer _mapCb;

        private struct Glass { public Renderer r; public int slot, sub; public Material theirs, ours; }
        private static readonly List<Glass> _glass = new List<Glass>(), _inView = new List<Glass>();
        private static Transform _gun;   // the weapon _glass was read from
        // per shader object (each scope bundle ships its own copy of the backport's shader): is it the backport's lens
        private static readonly Dictionary<int, bool> _isLens = new Dictionary<int, bool>();
        private static bool _inRaid, _dirty, _warned, _on;
        private static float _nextScan;
        private static readonly List<Renderer> _scratch = new List<Renderer>();
        private static readonly List<Material> _mats = new List<Material>();
        private static readonly int IdOn = Shader.PropertyToID("_GiLensOn"), IdParams = Shader.PropertyToID("_GiLensParams"),
                                    IdMap = Shader.PropertyToID("_GiLensMap"), IdMapAt = Shader.PropertyToID("_GiLensMapAt"), IdOpacity = Shader.PropertyToID("_SwitchToSight");

        // m: glass farther than this gets no rays (the gun put down in front of you, a free camera)
        public static float RayReach = 10f;

        // GiRaid.SetUpRaid
        internal static void Begin()
        {
            _inRaid = true;
            _dirty = true;
            _unlit = 0;
            _nextScan = 0f;
        }

        // A scope or a weapon was made (GiLensSightPatch, GiWeaponSpawnPatch): the gun in hands is read again
        internal static void Changed() { if (_inRaid) _dirty = true; }

        private static bool IsBackportLens(Material m)
        {
            Shader s = m != null ? m.shader : null;
            if (s == null || s == GiAssets.Lens) return false;
            int sid = s.GetInstanceID();
            if (!_isLens.TryGetValue(sid, out bool lens)) _isLens[sid] = lens = s.name == BackportShader;
            return lens;
        }

        // The gun in your hands (its WeaponRoot: SPT-VR parents that off the hands' object), or null
        private static Transform HeldGun()
        {
            if (!Singleton<EFT.GameWorld>.Instantiated) return null;
            EFT.Player me = Singleton<EFT.GameWorld>.Instance.MainPlayer;
            if (me == null || !(me.HandsController is EFT.Player.FirearmController gun) || gun == null) return null;
            try { return gun.WeaponRoot; }
            catch (System.Exception) { return null; }   // (a gun being made or put away)
        }

        // GiRtGameGlassRefl, each frame it may place rays: the glass to give them (drawn, near enough, not faded out); true if any
        internal static bool RaysWanted(Vector3 camPos)
        {
            _inView.Clear();
            if (!_on || GiTest.RtNoLensRays) return false;
            float reach2 = RayReach * RayReach;
            bool aiming = GiSunWorld.ScopeInUse;
            foreach (Glass g in _glass)
            {
                if (g.r == null || g.ours == null) continue;
                if (!g.r.enabled || !g.r.isVisible || !g.r.gameObject.activeInHierarchy) continue;
                if (g.ours.GetFloat(IdOpacity) < 0.004f) continue;   // (LENS discards it too)
                Bounds b = g.r.bounds;
                if ((b.ClosestPoint(camPos) - camPos).sqrMagnitude > reach2 || (aiming && AimedThrough(b, camPos))) continue;
                _inView.Add(g);
            }
            return _inView.Count > 0;
        }

        // All of the glass nearer than what LENS and LENSRAYS leave out while a scope is in use
        private static bool AimedThrough(Bounds b, Vector3 camPos)
        {
            Vector3 d = b.center - camPos, e = b.extents;
            return new Vector3(Mathf.Abs(d.x) + e.x, Mathf.Abs(d.y) + e.y, Mathf.Abs(d.z) + e.z).sqrMagnitude < AimedGlassNear * AimedGlassNear;
        }

        // The gun in your hands has scope glass: its rays' textures stay made while it does (GiRtGameGlassRefl)
        internal static bool Held => _on && _glass.Count > 0 && !GiTest.RtNoLensRays;

        // GiRtGameGlassRefl, a frame the glass got its rays
        internal static void RaysPlaced() => _unlit = 0;

        // The glass is lit by traced rays, not by LENSMAP (nor while the ray-traced scene is still being built)
        private static bool RaysLight => GiConfig.RtTest.Value && !GiTest.RtOff && !GiTest.RtNoLensRays && !GiRt.Broken && GiRt.PictureRays && _unlit < UnlitMost;

        internal static int RaysInView => _inView.Count;

        // Where the gun's glass is (all of it moves as one): for the reflections' history (GiRtGameGlassRefl)
        internal static Matrix4x4 GlassPose
        {
            get
            {
                Renderer r = _inView[0].r;
                Transform t = r is SkinnedMeshRenderer s && s.rootBone != null ? s.rootBone : r.transform;
                return Matrix4x4.TRS(t.position, t.rotation, Vector3.one);
            }
        }

        // GiRtGameGlassRefl.Place: the glass RaysWanted picked, into the ray target bound
        internal static void DrawRays(CommandBuffer rc, Material mat, int pass)
        {
            foreach (Glass g in _inView) rc.DrawRenderer(g.r, mat, g.sub, pass);
        }

        // GiRaid.Update
        internal static void Tick()
        {
            bool wanted = _inRaid && GiConfig.LensRefl.Value && GiAssets.Lens != null;
            // (TraceSix's light on what the glass mirrors only once the light volumes are up; else the cubemap)
            _on = wanted && GiConfig.On && GiProbes.Ready;
            if (!_on) _mapDrawn = false;
            SetGlobals();
            Transform gun = wanted ? HeldGun() : null;
            if (gun != _gun || (gun == null && _glass.Count > 0))
            {
                PutBack();
                _gun = gun;
                _dirty = gun != null;
                _nextScan = 0f;
            }
            // (whatever fades the backport's material fades ours)
            foreach (Glass g in _glass)
                if (g.ours != null && g.theirs != null && g.theirs.HasProperty(IdOpacity)) g.ours.SetFloat(IdOpacity, g.theirs.GetFloat(IdOpacity));
            if (_gun == null || !_dirty || Time.unscaledTime < _nextScan) return;
            _dirty = false;
            _nextScan = Time.unscaledTime + RescanGap;
            Take();
        }

        private static void SetGlobals()
        {
            Shader.SetGlobalFloat(IdOn, _on && _mapDrawn ? 1f : 0f);
            bool aiming = GiSunWorld.ScopeInUse;
            Shader.SetGlobalVector(IdParams, new Vector4(160f, 0.02f, aiming ? AimedGlassNear : 0f, aiming ? AimedGlassFar : 0f));
        }

        // GiRaid.Update, after the light volumes' own update: what is round the gun's scope glass, while it is seen
        internal static void DrawMap(Vector3 camPos)
        {
            if (!_on || _glass.Count == 0 || GiAssets.Probes == null) return;
            bool rays = RaysLight, aiming = GiSunWorld.ScopeInUse;
            if (rays && !GiRt.Ready) return;
            float best = float.MaxValue;
            Vector3 at = Vector3.zero;
            foreach (Glass g in _glass)
            {
                if (g.r == null || g.ours == null || !g.r.enabled || !g.r.gameObject.activeInHierarchy) continue;
                if (_mapDrawn && !g.r.isVisible) continue;
                if (g.ours.GetFloat(IdOpacity) < 0.004f) continue;   // (LENS discards it too)
                Bounds b = g.r.bounds;
                if (aiming && AimedThrough(b, camPos)) continue;
                float d = (b.center - camPos).magnitude;
                if (d < best) { best = d; at = b.center; }
            }
            if (best == float.MaxValue) return;
            if (rays)
            {
                if (best < RayReach) _unlit++;
                if (_mapDrawn && _mapDark) return;
            }
            else if (_mapMat == null)
            {
                _mapMat = new Material(GiAssets.Probes) { hideFlags = HideFlags.HideAndDontSave };
                _mapPass = _mapMat.FindPass("LENSMAP");
            }
            if (!rays && _mapPass < 0) return;
            if (_mapCb == null) _mapCb = new CommandBuffer { name = "TraceSix Scope Lens" };
            int side = Mathf.Clamp(MapSide, 16, 512);
            if (_map != null && _map.width != side + 2) DropMap();
            if (_map == null)
            {
                _map = new RenderTexture(side + 2, side + 2, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                    { name = "TraceSix Scope Lens Surroundings", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
            }
            if (!_map.IsCreated() && !_map.Create()) return;
            Shader.SetGlobalTexture(IdMap, _map);
            Shader.SetGlobalVector(IdMapAt, new Vector4(at.x, at.y, at.z, side));
            _mapCb.Clear();
            _mapCb.SetRenderTarget(_map);
            if (rays) _mapCb.ClearRenderTarget(false, true, Color.clear);
            else _mapCb.DrawProcedural(Matrix4x4.identity, _mapMat, _mapPass, MeshTopology.Triangles, 3);
            GiGpuTimer.Run(_mapCb);
            _mapDrawn = true;
            _mapDark = rays;
        }

        private static void DropMap()
        {
            if (_map != null) { _map.Release(); Object.Destroy(_map); _map = null; }
            _mapDrawn = false;
        }

        // the gun's glass onto copies of its materials with TraceSix's lens (what has one already is left)
        private static void Take()
        {
            for (int k = _glass.Count - 1; k >= 0; k--)
                if (_glass[k].r == null || !_glass[k].r.transform.IsChildOf(_gun)) { PutBack(_glass[k]); _glass.RemoveAt(k); }   // (a scope taken off the gun)
            _scratch.Clear();
            _gun.Under(true, _scratch);
            int before = _glass.Count;
            foreach (Renderer r in _scratch)
            {
                Mesh mesh = null;
                if (r is SkinnedMeshRenderer s) mesh = s.sharedMesh;
                else if (r is MeshRenderer) { MeshFilter mf = r.GetComponent<MeshFilter>(); if (mf != null) mesh = mf.sharedMesh; }
                if (mesh == null || mesh.subMeshCount == 0) continue;
                r.Materials(_mats);
                Material[] slots = null;
                for (int i = 0; i < _mats.Count; i++)
                {
                    if (!IsBackportLens(_mats[i])) continue;
                    int queue = _mats[i].renderQueue;
                    var ours = new Material(_mats[i]) { shader = GiAssets.Lens, renderQueue = queue, hideFlags = HideFlags.DontSave };
                    _glass.Add(new Glass { r = r, slot = i, sub = Mathf.Min(i, mesh.subMeshCount - 1), theirs = _mats[i], ours = ours });
                    _mats[i].Hold();
                    if (slots == null) slots = _mats.ToArray();
                    slots[i] = ours;
                }
                if (slots != null) r.sharedMaterials = slots;
            }
            _scratch.Clear();
            _mats.Clear();
            if (_glass.Count > before)
                Plugin.LogDetail("[TraceSix] Real Scope Lens Reflections: " + (_glass.Count - before) + " scope glass(es) of the gun in your hands on TraceSix's lens.");
        }

        private static void PutBack(Glass g)
        {
            if (g.r != null && g.theirs != null)
            {
                Material[] slots = g.r.sharedMaterials;
                if (g.slot < slots.Length && slots[g.slot] != null && slots[g.slot].shader == GiAssets.Lens)
                {
                    slots[g.slot] = g.theirs;
                    g.r.sharedMaterials = slots;
                }
            }
            if (g.ours != null) Object.Destroy(g.ours);
            g.theirs.LetGo();
        }

        private static void PutBack()
        {
            foreach (Glass g in _glass) PutBack(g);
            _glass.Clear();
            _inView.Clear();
        }

        // GiRaid.EndRaid
        internal static void Restore()
        {
            _inRaid = false;
            _on = false;
            PutBack();
            DropMap();
            _gun = null;
            _isLens.Clear();
            Shader.SetGlobalFloat(IdOn, 0f);
        }

        // GiAssets.Load: the bundle has no lens (older) or the GPU can't draw it
        internal static void Unavailable(string why)
        {
            if (_warned) return;
            _warned = true;
            Plugin.MyLog.LogWarning("[TraceSix] Real Scope Lens Reflections is off: " + why);
        }
    }
}
