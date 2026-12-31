// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "Ray-Traced Light Cells": the light cells' rays (GiProbes' update) traced on the D3D12 side against the map's real
    // triangles instead of marched through the voxels - probes lit by hardware rays, as AC Shadows' DDGI. Flat screen and VR alike:
    // it needs the ray-traced scene, not the per-pixel rays. In the update's command buffer, in TRACE's place: CELLRAYS lays the
    // rays out as TRACE's target, the native side's extra set 3 (CSRefl, gVis.z = 2: the map alone) finds their ends, CELLSHADE
    // lights them into TRACE's target; the fold and all after it are unchanged.
    internal static class GiRtCells
    {
        private const string Dll = "TraceSixRT";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void RtSetExtraRefl(int set, int slot, IntPtr o, IntPtr d, IntPtr hit, IntPtr pick, IntPtr cell, IntPtr col, float[] c);

        private const int Set = 3;
        public static float RayLength = 500f;   // m: a ray meeting nothing within it reads the sky (the voxel march: its window's edge)
        public static float Cone = 0.05f;       // rad: how blurred a hit's texture is read (a cell takes the colour round there, not a texel)
        // Visibility (CELLPLANE / CellPlaneSees): each cell keeps the plane of the nearest wall its rays met, and lights no point
        // behind it - no light through walls thinner than a cell. Reach: how near the wall must be (cells); Support: rays that
        // must land on it (fewer = posts and leaves count as walls); Soft: the fade behind it (cells, smaller = harder edge).
        public static bool Visibility = true;
        public static float PlaneReach = 1.5f, PlaneSoft = 0.1f;
        public static int PlaneSupport = 3;

        private static RenderTexture _o, _d, _hit, _pick, _cell, _alb;
        private static IntPtr _oP, _dP, _hitP, _pickP, _cellP, _albP;
        private static readonly RenderTargetIdentifier[] _mrt = new RenderTargetIdentifier[2];
        private static readonly float[] _c = new float[32];   // (the native side reads 32: kConst)
        private static Material _mat;
        private static int _passRays = -1, _passShade = -1, _passTrace = -1, _passPlane = -1, _slot;
        private static bool _said, _saidMissing, _saidNoPlane, _planeFresh;
        private static RenderTexture _plane, _planeRT;
        private static readonly int IdPlane = Shader.PropertyToID("_GiCellPlane"), IdPlaneOn = Shader.PropertyToID("_GiCellPlaneOn"),
            IdPlaneSoft = Shader.PropertyToID("_GiCellPlaneSoft"), IdPlaneReach = Shader.PropertyToID("_GiCellPlaneReach"),
            IdPlaneSupport = Shader.PropertyToID("_GiCellPlaneSupport");
        private static readonly int IdSunDir = Shader.PropertyToID("_GiSunDir"), IdRef = Shader.PropertyToID("_GiCellRayRef"),
            IdO = Shader.PropertyToID("_GiCellRayO"), IdD = Shader.PropertyToID("_GiCellRayD"), IdHit = Shader.PropertyToID("_GiCellHit"),
            IdAlb = Shader.PropertyToID("_GiCellAlb"), IdPathGlass = Shader.PropertyToID("_GiCellPathGlass"),
            IdSunGlass = Shader.PropertyToID("_GiCellSunGlass");

        internal static bool Wanted => GiConfig.RtCells.Value && GiConfig.RtTest.Value && !GiTest.RtOff && GiRt.Ready && GiRt.Func != IntPtr.Zero;

        // In TRACE's place (the slab's states made, RAYMARK's stencil on ray): Start hands the rays over, Finish waits for them and
        // lights their ends - the next frame in a redo over two frames, when they are long done. False = not this time: TRACE
        // marches them.
        internal static bool Start(CommandBuffer cb, Material mat, RenderTexture ray, Vector3 camPos)
        {
            if (!Wanted || !Ensure(mat, ray))
            {
                Shader.SetGlobalFloat(IdPlaneOn, 0f);
                return false;
            }
            int slot = _slot++ & 3;
            Vector4 sun = Shader.GetGlobalVector(IdSunDir);   // (GiProbes.UpdateSun, this update's)
            bool tex = GiRt.AtlasTile > 0 && GiConfig.RtTextures.Value && !GiTest.RtNoTex;
            Array.Clear(_c, 0, _c.Length);
            _c[0] = sun.x; _c[1] = sun.y; _c[2] = sun.z; _c[3] = sun.w;
            _c[4] = ray.width; _c[5] = ray.height; _c[6] = Time.frameCount & 0xffff; _c[7] = GiConfig.RtCover.Value;
            _c[8] = camPos.x; _c[9] = camPos.y; _c[10] = camPos.z;
            _c[18] = 2f;                                       // gVis.z: the cells' rays (the map alone); no lamp picks, no cell checks
            _c[20] = GiConfig.RtSunLen.Value;
            _c[24] = Cone; _c[25] = Cone; _c[26] = tex ? GiRt.AtlasTile : 0f; _c[27] = GiRt.AtlasCols;
            // gSunP.y bit 4 (as CSSun's): the glass on each ray's way and on its hit's sun's way, into _pick / _cell (CELLSHADE)
            _c[29] = (tex && GiConfig.RtGlassSun.Value && !GiTest.RtNoGlassTint && GiRt.GlassParts > 0 ? 4f : 0f)
                   + (tex && GiCloth.AnyLight ? 1024f : 0f);   // bit 1024: "Light Through Cloth" (SunHit; told by the tile)
            _c[30] = GiRt.LightCutoutBits();                   // gSunP.z: SixBench's light rays past cutouts
            RtSetExtraRefl(Set, slot, _oP, _dP, _hitP, _pickP, _cellP, _albP, _c);

            GiGpuTimer.Pass(cb, GiProbes.RedoTimed, "rays: RT cells, their starts");
            cb.SetGlobalVector(IdRef, new Vector4(camPos.x, camPos.y, camPos.z, RayLength));
            _mrt[0] = _o;
            _mrt[1] = _d;
            cb.SetRenderTarget(_mrt, _o);
            cb.DrawProcedural(Matrix4x4.identity, mat, _passRays, MeshTopology.Triangles, 3);
            cb.SetRenderTarget(_hit);
            cb.ClearRenderTarget(false, true, new Color(-2f, 0f, 0f, 0f));   // (unanswered: CELLSHADE marches it through the voxels)
            cb.IssuePluginEvent(GiRt.Func, 60 + slot);
            _started = slot;
            _ref = new Vector4(camPos.x, camPos.y, camPos.z, RayLength);
            return true;
        }

        private static int _started;
        private static Vector4 _ref;

        internal static void Finish(CommandBuffer cb, Material mat, RenderTexture ray, string timed)
        {
            GiGpuTimer.Pass(cb, timed, "rays: RT cells, traced on the D3D12 side (waited for)");
            cb.IssuePluginEvent(GiRt.Func, 64 + _started);
            GiGpuTimer.Pass(cb, timed, "rays: RT cells, lit where they ended");
            cb.SetGlobalVector(IdRef, _ref);
            cb.SetGlobalTexture(IdO, _o);
            cb.SetGlobalTexture(IdD, _d);
            cb.SetGlobalTexture(IdHit, _hit);
            cb.SetGlobalTexture(IdAlb, _alb);
            cb.SetGlobalTexture(IdPathGlass, _pick);
            cb.SetGlobalTexture(IdSunGlass, _cell);
            if (GiProbes.RayDist != null) cb.SetRenderTarget(GiMrt.Of(ray, GiProbes.RayDist), ray);   // (and how far each went: "Cell Visibility")
            else cb.SetRenderTarget(ray);
            cb.DrawProcedural(Matrix4x4.identity, mat, _passShade, MeshTopology.Triangles, 3);
            GiGpuTimer.Pass(cb, timed, "rays: RT cells, planes");
            cb.SetGlobalFloat(IdPlaneOn, Visibility && Planes(cb, mat, ray) ? 1f : 0f);
            if (GiConfig.DebugLog.Value && _check == null && ++_checkRuns >= CheckEvery) { _checkRuns = 0; Check(cb, mat, ray); }
            if (!_said && GiConfig.DebugLog.Value)   // (Debug Log ticked mid-raid still gets it)
            {
                _said = true;
                Plugin.LogDetail("[TraceSix] Ray-Traced Light Cells: the light cells' rays traced against the map's triangles (" + ray.width + " x " + ray.height
                    + " ray slots an update, " + RayLength.ToString("F0") + " m long).");
            }
        }

        // Debug Log: every CheckEvery updates, what the cells' rays brought back read back and set against the voxel march on the
        // same rays (TRACE drawn once more into _cmp, no stencil): how many the D3D12 side answered, and how far apart the two are.
        public static int CheckEvery = 600;
        private static int _checkRuns = CheckEvery - 60;
        private static RenderTexture _cmp;
        private sealed class CellCheck { public ushort[] o, hit, rt, vox; public int left = 4, w, h; }
        private static CellCheck _check;

        private static void Check(CommandBuffer cb, Material mat, RenderTexture ray)
        {
            if (_passTrace < 0) return;
            if (!Created(_cmp) || _cmp.width != ray.width || _cmp.height != ray.height)
            {
                if (_cmp != null) { _cmp.Release(); UnityEngine.Object.Destroy(_cmp); }
                _cmp = Target("TraceSixRT Cell Ray Check", ray.width, ray.height, RenderTextureFormat.ARGBHalf);
                if (_cmp == null) return;
            }
            var k = new CellCheck { w = ray.width, h = ray.height };
            _check = k;
            cb.SetRenderTarget(_cmp);
            cb.ClearRenderTarget(false, true, Color.clear);
            cb.DrawProcedural(Matrix4x4.identity, mat, _passTrace, MeshTopology.Triangles, 3);
            cb.RequestAsyncReadback(_o, r => Got(k, r, 0));
            cb.RequestAsyncReadback(_hit, r => Got(k, r, 1));
            cb.RequestAsyncReadback(ray, r => Got(k, r, 2));
            cb.RequestAsyncReadback(_cmp, r => Got(k, r, 3));
        }

        private static void Got(CellCheck k, AsyncGPUReadbackRequest r, int which)
        {
            if (k != _check) return;
            if (r.hasError)
            {
                _check = null;
                Plugin.LogDetail("[TraceSix] Ray-Traced Light Cells check: a read-back failed.");
                return;
            }
            ushort[] px = r.GetData<ushort>().ToArray();
            if (which == 0) k.o = px; else if (which == 1) k.hit = px; else if (which == 2) k.rt = px; else k.vox = px;
            if (--k.left > 0) return;
            _check = null;
            Report(k);
        }

        private static float Lum(ushort[] px, int at) =>
            0.3f * Mathf.HalfToFloat(px[at]) + 0.6f * Mathf.HalfToFloat(px[at + 1]) + 0.1f * Mathf.HalfToFloat(px[at + 2]);

        // (the shader's DayOfSky)
        private static bool OfSky(ushort a) => Mathf.HalfToFloat(a) >= 1f && Mathf.HalfToFloat(a) < 2f;

        private static void Report(CellCheck k)
        {
            int laid = 0, hit = 0, sky = 0, unanswered = 0, odd = 0, skyRt = 0, skyVox = 0;
            double rt = 0.0, vox = 0.0, apart = 0.0, dist = 0.0;
            int n = k.w * k.h * 4;
            if (k.o.Length < n || k.hit.Length < n || k.rt.Length < n || k.vox.Length < n) return;
            for (int at = 0; at < n; at += 4)
            {
                if (Mathf.HalfToFloat(k.o[at + 3]) < 0.5f) continue;
                laid++;
                float t = Mathf.HalfToFloat(k.hit[at]);
                if (t >= 0f) { hit++; dist += t; }
                else if (t == -1f) sky++;
                else if (t < -1.5f) unanswered++;
                else odd++;
                float a = Lum(k.rt, at), v = Lum(k.vox, at);
                rt += a; vox += v; apart += Math.Abs(a - v);
                if (OfSky(k.rt[at + 3])) skyRt++;
                if (OfSky(k.vox[at + 3])) skyVox++;
            }
            if (laid == 0) { Plugin.LogDetail("[TraceSix] Ray-Traced Light Cells check: no cell shot rays in that update."); return; }
            Plugin.LogDetail("[TraceSix] Ray-Traced Light Cells check: " + laid + " rays laid out; the D3D12 side answered " + (hit + sky)
                + " (" + hit + " hit, mean " + (hit > 0 ? dist / hit : 0.0).ToString("F1") + " m; " + sky + " reached the sky), " + unanswered
                + " unanswered (marched through the voxels instead)" + (odd > 0 ? ", " + odd + " with an odd hit value" : "")
                + ". Light along them: hardware rays " + (rt / laid).ToString("F3") + " (" + (100.0 * skyRt / laid).ToString("F0") + "% sky), the voxel march "
                + (vox / laid).ToString("F3") + " (" + (100.0 * skyVox / laid).ToString("F0") + "% sky); per ray they differ by "
                + (vox > 0.0 ? 100.0 * apart / vox : 0.0).ToString("F0") + "% of the voxel mean.");
        }

        // The cells' nearest walls (CELLPLANE), from this update's hits; the volume is the light volumes' grid, one texel a cell.
        private static bool Planes(CommandBuffer cb, Material mat, RenderTexture ray)
        {
            if (_passPlane < 0)
            {
                if (!_saidNoPlane)
                {
                    _saidNoPlane = true;
                    Plugin.MyLog.LogWarning("[TraceSix] Ray-Traced Light Cells: the shader bundle has no CELLPLANE pass (an older Assets folder?) - no visibility, light still comes through thin walls.");
                }
                return false;
            }
            RenderTexture amb = GiProbes.LightVolume;
            if (amb == null) return false;
            int w = GiProbes.CellsX, h = amb.height, d = GiProbes.CellsZ;
            if (!Created(_plane) || _plane.width != w || _plane.height != h || _plane.volumeDepth != d)
            {
                if (_plane != null) { _plane.Release(); UnityEngine.Object.Destroy(_plane); }
                _plane = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                {
                    name = "TraceSixRT Cell Planes", dimension = TextureDimension.Tex3D, volumeDepth = d, enableRandomWrite = true,
                    filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave
                };
                if (!_plane.Create()) { UnityEngine.Object.Destroy(_plane); _plane = null; return false; }
                _planeFresh = true;
            }
            int tw = ray.width / 8, th = ray.height / 4;                        // one texel a cell of the slab (RAY_W x RAY_H rays)
            if (!Created(_planeRT) || _planeRT.width != tw || _planeRT.height != th)
            {
                if (_planeRT != null) { _planeRT.Release(); UnityEngine.Object.Destroy(_planeRT); }
                _planeRT = Target("TraceSixRT Cell Planes Pass", tw, th, RenderTextureFormat.ARGB32);
                if (_planeRT == null) return false;
            }
            if (_planeFresh)
            {
                _planeFresh = false;
                cb.SetRenderTarget(_plane, 0, CubemapFace.Unknown, -1);
                cb.ClearRenderTarget(false, true, Color.clear);                  // (w 0 = never written: CellPlaneSees passes it)
            }
            cb.SetGlobalFloat(IdPlaneReach, PlaneReach);
            cb.SetGlobalFloat(IdPlaneSupport, PlaneSupport);
            cb.SetGlobalFloat(IdPlaneSoft, PlaneSoft);
            cb.SetRenderTarget(_planeRT);
            cb.SetRandomWriteTarget(6, _plane);
            cb.DrawProcedural(Matrix4x4.identity, mat, _passPlane, MeshTopology.Triangles, 3);
            cb.ClearRandomWriteTargets();
            cb.SetGlobalTexture(IdPlane, _plane);
            return true;
        }

        private static bool Ensure(Material mat, RenderTexture ray)
        {
            if (mat != _mat)
            {
                _mat = mat;
                _passRays = mat != null ? mat.FindPass("CELLRAYS") : -1;
                _passShade = mat != null ? mat.FindPass("CELLSHADE") : -1;
                _passTrace = mat != null ? mat.FindPass("TRACE") : -1;
                _passPlane = mat != null ? mat.FindPass("CELLPLANE") : -1;
            }
            if (_passRays < 0 || _passShade < 0)
            {
                if (!_saidMissing)
                {
                    _saidMissing = true;
                    Plugin.MyLog.LogWarning("[TraceSix] Ray-Traced Light Cells: the shader bundle has no CELLRAYS / CELLSHADE pass (an older Assets folder?) - the voxel march.");
                }
                return false;
            }
            int w = ray.width, h = ray.height;
            if (Created(_o) && Created(_d) && Created(_hit) && Created(_pick) && Created(_cell) && Created(_alb) && _o.width == w && _o.height == h) return true;
            Free();
            _o = Target("TraceSixRT Cell Ray Starts", w, h, RenderTextureFormat.ARGBHalf);   // (not Float: AMD won't share RGBA32F to D3D12; starts are camera-relative)
            _d = Target("TraceSixRT Cell Ray Directions", w, h, RenderTextureFormat.ARGBHalf);
            _hit = Target("TraceSixRT Cell Ray Hits", w, h, RenderTextureFormat.ARGBHalf);
            // (the kernel's lamp and cell-read outputs; for the cells' rays: the glass on the ray's way and on its hit's sun's way)
            _pick = Target("TraceSixRT Cell Ray Glass", w, h, RenderTextureFormat.ARGBHalf);
            _cell = Target("TraceSixRT Cell Ray Sun Glass", w, h, RenderTextureFormat.ARGBHalf);
            _alb = Target("TraceSixRT Cell Ray Colours", w, 2 * h, RenderTextureFormat.ARGB32);   // (the lower half: the hits' glow)
            if (!Created(_o) || !Created(_d) || !Created(_hit) || !Created(_pick) || !Created(_cell) || !Created(_alb)) { Free(); return false; }
            _oP = _o.GetNativeTexturePtr(); _dP = _d.GetNativeTexturePtr(); _hitP = _hit.GetNativeTexturePtr();
            _pickP = _pick.GetNativeTexturePtr(); _cellP = _cell.GetNativeTexturePtr(); _albP = _alb.GetNativeTexturePtr();
            return _oP != IntPtr.Zero && _dP != IntPtr.Zero && _hitP != IntPtr.Zero && _pickP != IntPtr.Zero && _cellP != IntPtr.Zero && _albP != IntPtr.Zero;
        }

        private static bool Created(RenderTexture rt) => rt != null && rt.IsCreated();

        // The cells' walls as the picture reads them (null while it does not), for "Log Light Lookup Ahead".
        internal static RenderTexture PlaneVolume => Wanted && Visibility && Created(_plane) ? _plane : null;

        private static RenderTexture Target(string name, int w, int h, RenderTextureFormat f)
        {
            var rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear)
                { name = name, useMipMap = false, autoGenerateMips = false, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            if (!rt.Create()) { UnityEngine.Object.Destroy(rt); return null; }
            return rt;
        }

        private static void Free()
        {
            foreach (RenderTexture rt in new[] { _o, _d, _hit, _pick, _cell, _alb, _cmp, _plane, _planeRT })
                if (rt != null) { rt.Release(); UnityEngine.Object.Destroy(rt); }
            _o = _d = _hit = _pick = _cell = _alb = _cmp = _plane = _planeRT = null;
            Shader.SetGlobalFloat(IdPlaneOn, 0f);
            _check = null;
            _oP = _dP = _hitP = _pickP = _cellP = _albP = IntPtr.Zero;
        }

        // The raid is over (after the native side's release event: it lets go of its shared copies first).
        internal static void EndRaid()
        {
            Free();
            _said = false;
        }
    }
}
