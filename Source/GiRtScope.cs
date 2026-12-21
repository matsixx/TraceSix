// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "Ray-Traced Sun Shadows In Scopes": the scope's camera traces sun rays of its own, the main camera's sun path at
    // the scope picture's size - RTSUNRAYS (one per 2 x 2) at its BeforeLighting with the D3D12 side's CSSun started on a list of
    // its own (event 28 + slot), collected before its sun's shadow mask (32 + slot) and kept over frames per pixel (RTSUNTEMPORAL,
    // its own history), put into its mask after (RTSUNAPPLY) - and into EFT's distant-shadow mask for the scope
    // (DistantShadow._shadowMaskFullOptic) when it has one. Everything the passes read of a camera is set in these buffers (the
    // scope may have no GiCamera of its own). While it traces, GiSunWorld keeps the map out of the game's sun shadow
    // (RayTracedWorld) instead of handing it back for the scope. The sun light's buffers go on in OnPreCull and come off in
    // OnPreRender, as GiRtCamera's: Unity takes a light's buffers when a camera culls.
    // "Ray-Traced Lamp Shadows In Scopes": the lamps' shadow rays too (RTLAMPRAYS at its size, the same CSSun dispatch,
    // the lamp list its shaders hold: GiLamps.PackShown), collected at once and kept over frames (RTLAMPTEMPORAL, its own history)
    // as the share TraceSix's light pass lays into the lamps' light while the scope's picture is lit - the main picture's share is
    // of what the main camera saw, where the scope's picture is behind the scope. Put back after its lighting. Independent of the
    // sun (night, maps without a sun). A scope that traces no lamp rays while the rays own the lamps gets the game's lamp shadow
    // maps back while it renders (GiLightPass.LendMaps).
    internal class GiRtScope : MonoBehaviour
    {
        private Camera _cam;
        private Material _mat;
        private int _passSunRays = -1, _passSunTemporal = -1, _passSunApply = -1, _passLampRays = -1, _passLampTemporal = -1;
        private CommandBuffer _cbRays, _cbSunBefore, _cbSunAfter, _cbAfter;
        private readonly CommandBuffer[] _cbAll = new CommandBuffer[3];
        private bool _camOn, _hadSun, _hadLamp, _hasPrev, _said, _saidLamp, _saidOff, _saidLend, _lent;
        private Light _sunLight;
        private RenderTexture _sunO, _sunRaw, _lampO;
        private readonly RenderTexture[] _sunHist = new RenderTexture[2], _lampHist = new RenderTexture[2], _lampM2 = new RenderTexture[2];
        private IntPtr _pSunO, _pSunRaw, _pLampO;
        private int _cur, _lampCur;
        // the frames it draws (ScopeSix skips some): the 2 x 2's pixel turns on these, so each of the four gets its rays
        private int _drawn;
        private Matrix4x4 _prevW2V;
        private Vector4 _prevUV;
        private readonly float[] _c = new float[32];   // (the native side reads 32: kConst)
        private readonly float[] _lamps = new float[GiLamps.Max * 16];
        private const CameraEvent RaysEvt = CameraEvent.BeforeLighting, AfterEvt = CameraEvent.AfterLighting;
        // EFT's distant-shadow mask for the scope's picture (it keeps one per camera: the main one is GiRtCamera's)
        private DistantShadow _ds;
        private float _dsNextFind;
        private static readonly int IdScreen = Shader.PropertyToID("_GiScreen"), IdUVToView = Shader.PropertyToID("_GiUVToView"),
            IdViewToWorld = Shader.PropertyToID("_GiViewToWorld"), IdGiCamPos = Shader.PropertyToID("_GiCamPos"),
            IdRtCamPos = Shader.PropertyToID("_GiRtCamPos"), IdFacingFit = Shader.PropertyToID("_GiFacingFit"),
            IdSunDir = Shader.PropertyToID("_GiSunDir"), IdSunP = Shader.PropertyToID("_GiRtSunP"), IdSunHold = Shader.PropertyToID("_GiRtSunHold"), IdSunGrid = Shader.PropertyToID("_GiRtSunGrid"),
            IdSunRaw = Shader.PropertyToID("_GiRtSunRaw"), IdSunHist = Shader.PropertyToID("_GiRtSunHist"), IdSunTex = Shader.PropertyToID("_GiRtSunTex"),
            IdSunSkipAway = Shader.PropertyToID("_GiRtSunSkipAway"),
            IdPrevUV = Shader.PropertyToID("_GiRtPrevUV"), IdPrevW2V = Shader.PropertyToID("_GiRtPrevW2V"),
            IdLampHist = Shader.PropertyToID("_GiRtLampHist"), IdLampM2Hist = Shader.PropertyToID("_GiRtLampM2Hist"), IdLampP = Shader.PropertyToID("_GiRtLampP"),
            IdShDn = Shader.PropertyToID("_GiRtShDn"), IdLampTop3 = Shader.PropertyToID("_GiRtLampTop3"),
            IdLampVis = Shader.PropertyToID("_GiLampVis"), IdLampVisW2V = Shader.PropertyToID("_GiLampVisW2V"),
            IdLampVisUV = Shader.PropertyToID("_GiLampVisUV"), IdLampVisSize = Shader.PropertyToID("_GiLampVisSize"),
            IdVisOn = Shader.PropertyToID("_GiLampVisOn");

        private void Awake() => _cam = GetComponent<Camera>();
        // (a scope's camera is switched off between aims: its history starts over with the next)
        private void OnDisable() => Detach();

        private void OnDestroy()
        {
            Detach();
            foreach (CommandBuffer b in new[] { _cbRays, _cbSunBefore, _cbSunAfter, _cbAfter }) b?.Release();
            _cbRays = _cbSunBefore = _cbSunAfter = _cbAfter = null;
            FreeSun();
            FreeLamp();
            if (_mat != null) Destroy(_mat);
            _mat = null;
        }

        private void OnPreRender() => DetachSun();

        private void OnPostRender()
        {
            DetachSun();
            EndLend();
        }

        private void DetachSun()
        {
            if (_sunLight != null)
            {
                if (_cbSunBefore != null) _sunLight.RemoveCommandBuffer(LightEvent.BeforeScreenspaceMask, _cbSunBefore);
                if (_cbSunAfter != null) _sunLight.RemoveCommandBuffer(LightEvent.AfterScreenspaceMask, _cbSunAfter);
            }
            _sunLight = null;
        }

        private void EndLend()
        {
            if (_lent) GiLightPass.EndLend();
            _lent = false;
        }

        private void Detach()
        {
            DetachSun();
            EndLend();
            if (_camOn && _cam != null)
            {
                _cam.RemoveCommandBuffer(RaysEvt, _cbRays);
                _cam.RemoveCommandBuffer(AfterEvt, _cbAfter);
            }
            _camOn = false;
            _hasPrev = false;
        }

        private void FreeSun()
        {
            foreach (RenderTexture rt in new[] { _sunO, _sunRaw, _sunHist[0], _sunHist[1] })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _sunO = _sunRaw = _sunHist[0] = _sunHist[1] = null;
            _pSunO = _pSunRaw = IntPtr.Zero;
            _hadSun = false;
            _hasPrev = false;
        }

        private void FreeLamp()
        {
            foreach (RenderTexture rt in new[] { _lampO, _lampHist[0], _lampHist[1], _lampM2[0], _lampM2[1] })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _lampO = _lampHist[0] = _lampHist[1] = _lampM2[0] = _lampM2[1] = null;
            _pLampO = IntPtr.Zero;
            _hadLamp = false;
        }

        // GiRtCamera.EnsureSun's, at the scope picture's size (_sunRaw holds the lamps' answers too)
        private bool EnsureSun(int w, int h)
        {
            int sw = (w + 1) / 2, sh = (h + 1) / 2;
            bool ok = GiRtCamera.Created(_sunO) && GiRtCamera.Created(_sunRaw) && GiRtCamera.Created(_sunHist[0]) && GiRtCamera.Created(_sunHist[1])
                      && _sunO.width == sw && _sunO.height == sh && _sunHist[0].width == w && _sunHist[0].height == h;
            if (ok) return true;
            FreeSun();
            _sunO = GiRtCamera.Target("TraceSixRT Scope Sun Ray Starts", sw, sh, RenderTextureFormat.ARGBHalf);
            _sunRaw = GiRtCamera.Target("TraceSixRT Scope Sun Traced", sw, sh, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++) _sunHist[i] = GiRtCamera.Target("TraceSixRT Scope Sun Shadow " + i, w, h, RenderTextureFormat.ARGBHalf);
            _pSunO = _sunO.GetNativeTexturePtr();
            _pSunRaw = _sunRaw.GetNativeTexturePtr();
            return true;
        }

        // GiRtCamera.EnsureLamp's at the scope picture's size: one ray per 2 x 2 (no lamp reuse: just the starts), the share per pixel
        private bool EnsureLamp(int w, int h)
        {
            int sw = (w + 1) / 2, sh = (h + 1) / 2;
            if (GiRtCamera.Created(_lampO) && GiRtCamera.Created(_lampHist[0]) && GiRtCamera.Created(_lampHist[1]) && GiRtCamera.Created(_lampM2[0])
                && GiRtCamera.Created(_lampM2[1]) && _lampO.width == sw && _lampO.height == sh && _lampHist[0].width == w && _lampHist[0].height == h) return true;
            FreeLamp();
            _lampO = GiRtCamera.Target("TraceSixRT Scope Lamp Ray Starts", sw, sh, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++) _lampHist[i] = GiRtCamera.Target("TraceSixRT Scope Lamp Shadow " + i, w, h, RenderTextureFormat.ARGBHalf);
            for (int i = 0; i < 2; i++) _lampM2[i] = GiRtCamera.Target("TraceSixRT Scope Lamp Shadow Moments " + i, w, h, RenderTextureFormat.RHalf);
            _pLampO = _lampO.GetNativeTexturePtr();
            return true;
        }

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

        // The main camera's conditions for rays (GiRtCamera.RtOn)
        private bool RaysWanted() =>
            GiConfig.RtTest.Value && !GiTest.RtOff && GiRt.Ready && GiRt.PictureRays && GiConfig.On && GiProbes.Ready && GiAssets.Probes != null
            && !_cam.stereoEnabled && _cam.allowHDR && _cam.actualRenderingPath == RenderingPath.DeferredShading && !GiTest.RtLate;

        // ... its sun's, and the setting
        private bool SunWanted(Light sunL) =>
            GiConfig.RtSunShadows.Value && GiConfig.RtSunScopes.Value && !GiTest.RtNoSun && !GiRaid.NoSunMap
            && sunL != null && sunL.isActiveAndEnabled && sunL.shadows != LightShadows.None && Shader.GetGlobalVector(IdSunDir).w > 0.5f
            && _passSunRays >= 0 && _passSunTemporal >= 0 && _passSunApply >= 0;

        // ... its lamps' (their share made this frame or the last, laid into the light by TraceSix's light pass), and the setting
        private bool LampWanted() =>
            GiConfig.RtLampScopes.Value && GiRt.LampVisFrame >= Time.frameCount - 2 && GiLightPass.Active && GiAssets.LightVis
            && _passLampRays >= 0 && _passLampTemporal >= 0;

        private void OnPreCull()
        {
            DetachSun();
            EndLend();
            Light sunL = GiProbes.Sun;
            bool rays = RaysWanted();
            if (rays && _mat == null)
            {
                _mat = GiSkyAmbient.NewProbesMaterial();
                _passSunRays = _mat.FindPass("RTSUNRAYS");
                _passSunTemporal = _mat.FindPass("RTSUNTEMPORAL");
                _passSunApply = _mat.FindPass("RTSUNAPPLY");
                _passLampRays = _mat.FindPass("RTLAMPRAYS");
                _passLampTemporal = _mat.FindPass("RTLAMPTEMPORAL");
            }
            bool sunOn = rays && SunWanted(sunL), lampOn = rays && LampWanted();
            int w = _cam.pixelWidth, h = _cam.pixelHeight;
            if ((sunOn || lampOn) && (w < 4 || h < 4 || !EnsureSun(w, h) || (lampOn && !EnsureLamp(w, h))))
            {
                if (!_saidOff)
                {
                    _saidOff = true;
                    Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: the scope's rays cannot run (its picture is " + w + "x" + h + "): the scope keeps the game's shadows.");
                }
                sunOn = lampOn = false;
            }
            int lampCount = lampOn ? GiLamps.PackShown(_lamps) : 0;
            if (lampCount == 0) lampOn = false;
            bool traced = sunOn || lampOn;
            // (no lamp rays of its own while the rays own the lamps: the game's shadow maps of them while it renders)
            bool lend = !lampOn && GiLightPass.RaysOwnLamps;
            if (!sunOn && !lampOn && _sunO != null) FreeSun();
            if (!lampOn && _lampO != null) FreeLamp();
            if (!traced && !lend)
            {
                if (_camOn) Detach();
                return;
            }

            Vector3 pos = _cam.transform.position;
            Matrix4x4 proj = _cam.projectionMatrix, w2v = _cam.worldToCameraMatrix;
            _drawn++;
            int slot = Time.frameCount & 3, phase = _drawn & 3;
            var sunP = new Vector4((phase == 1 || phase == 2) ? 1f : 0f, (phase == 1 || phase == 3) ? 1f : 0f, (!_hasPrev || !_hadSun) ? 1f : 0f, 0f);
            var screen = new Vector4(1f / w, 1f / h, 0f, 0f);
            Vector4 uvToView = GiRtCamera.UVToView(proj);
            bool top3 = GiAssets.LampTop3;

            if (traced)
            {
                // CSSun's constants (GiRtCamera's: the sun, the seed, Cover, the camera and the lamps it picks from, the ray length, the
                // materials, the sun's size, what runs - c[29]: 1 the sun, 2 the lamps, 8 the two that light a point most + one of the
                // rest -, the cutouts, the lamps' size; RayTracedWorld's keep-out)
                Vector4 sun = Shader.GetGlobalVector(IdSunDir);
                Array.Clear(_c, 0, _c.Length);
                _c[0] = sun.x; _c[1] = sun.y; _c[2] = sun.z; _c[3] = sun.w;
                _c[4] = _sunRaw.width; _c[5] = _sunRaw.height; _c[6] = _drawn & 0xffff; _c[7] = GiConfig.RtCover.Value;
                _c[8] = pos.x; _c[9] = pos.y; _c[10] = pos.z; _c[11] = lampOn ? lampCount : 0f;
                _c[14] = GiConfig.RtLength.Value;
                _c[15] = GiConfig.SunPassOwn.Value ? 1f : 0f;   // (a test: CSSun's BlockedSun)
                _c[20] = GiTest.RtSun1000 ? 1000f : GiConfig.RtSunLen.Value;
                bool tex = GiRt.AtlasTile > 0 && GiConfig.RtTextures.Value && !GiTest.RtNoTex;
                _c[24] = 0.05f; _c[25] = 0.0015f; _c[26] = tex ? GiRt.AtlasTile : 0f; _c[27] = GiRt.AtlasCols;
                _c[28] = Mathf.Clamp(GiConfig.RtSunSoft.Value, 0f, 3f) * Mathf.Deg2Rad;
                _c[29] = (sunOn ? 1f : 0f) + (lampOn ? 2f : 0f) + (lampOn && top3 ? 8f : 0f);
                _c[30] = (GiTest.RtSunPastCutouts ? 1f : 0f) + GiRt.LightCutoutBits();
                _c[31] = Mathf.Clamp(GiConfig.RtLampSize.Value, 0f, 50f) * 0.01f;
                GiRt.SetScope(slot, sunOn ? _pSunO : IntPtr.Zero, _pSunRaw, IntPtr.Zero, _c);
                GiRt.SetScopeLamps(slot, lampOn ? _pLampO : IntPtr.Zero, _lamps, lampOn ? lampCount : 0);
            }

            if (_cbRays == null) _cbRays = new CommandBuffer { name = "TraceSix RT Scope Rays" };
            if (_cbAfter == null) _cbAfter = new CommandBuffer { name = "TraceSix RT Scope Lamp Share Put Back" };
            if (_cbSunBefore == null) _cbSunBefore = new CommandBuffer { name = "TraceSix RT Scope Sun Collect" };
            if (_cbSunAfter == null) _cbSunAfter = new CommandBuffer { name = "TraceSix RT Scope Sun Into The Mask" };
            CommandBuffer rc = _cbRays, sb = _cbSunBefore, sa = _cbSunAfter, ra = _cbAfter;
            _cbAll[0] = rc; _cbAll[1] = sb; _cbAll[2] = sa;
            // what the passes read of a camera: this one's
            Matrix4x4 v2w = _cam.cameraToWorldMatrix;
            var camPos = new Vector4(pos.x, pos.y, pos.z, 0f);
            float facingFit = !GiTest.NearerFacing ? 1f : 0f;
            foreach (CommandBuffer b in _cbAll)
            {
                b.Clear();
                b.SetGlobalVector(IdScreen, screen);
                b.SetGlobalVector(IdUVToView, uvToView);
                b.SetGlobalMatrix(IdViewToWorld, v2w);
                b.SetGlobalVector(IdGiCamPos, camPos);
                b.SetGlobalVector(IdRtCamPos, camPos);
                b.SetGlobalFloat(IdFacingFit, facingFit);
                b.SetGlobalVector(IdSunP, sunP);
            }
            ra.Clear();

            // the rays (before the game lights the scope's picture), and the trace started
            if (sunOn)
            {
                rc.SetGlobalFloat(IdSunSkipAway, GiTest.SunSkip);
                rc.SetRenderTarget(_sunO);
                rc.DrawProcedural(Matrix4x4.identity, _mat, _passSunRays, MeshTopology.Triangles, 3);
            }
            if (lampOn)
            {
                rc.SetRenderTarget(_lampO);
                rc.DrawProcedural(Matrix4x4.identity, _mat, _passLampRays, MeshTopology.Triangles, 3);
            }
            if (traced)
            {
                rc.SetRenderTarget(_sunRaw);   // (the ray textures unbound before the native side copies them)
                if (!GiTest.RtNoTrace) rc.IssuePluginEvent(GiRt.Func, 28 + slot);
            }
            if (lampOn)
            {
                // collected now (D3D11 waits for it: the game draws the lamps before the sun's mask), the share kept per pixel over
                // frames and laid into the lamps' light by the light pass for this picture; the sun's collect below then finds it in
                if (!GiTest.RtNoTrace) rc.IssuePluginEvent(GiRt.Func, 32 + slot);
                int lprev = _lampCur;
                _lampCur ^= 1;
                rc.SetGlobalVector(IdSunGrid, new Vector4(_sunRaw.width, _sunRaw.height, 0f, 0f));
                rc.SetGlobalTexture(IdSunRaw, _sunRaw);
                rc.SetGlobalVector(IdPrevUV, _prevUV);
                rc.SetGlobalMatrix(IdPrevW2V, _prevW2V);
                GiRtDynamic.NoShadowMotion(rc);
                rc.SetGlobalVector(IdLampP, new Vector4(!_hasPrev || !_hadLamp ? 1f : 0f, Mathf.Max(GiRtCamera.LampHeldFrames, 0f), 0f, 0f));
                rc.SetGlobalTexture(IdLampHist, _lampHist[lprev]);
                rc.SetGlobalTexture(IdLampM2Hist, _lampM2[lprev]);
                rc.SetGlobalFloat(IdShDn, 0f);
                rc.SetGlobalFloat(IdLampTop3, top3 ? 1f : 0f);
                rc.SetRenderTarget(GiMrt.Of(_lampHist[_lampCur], _lampM2[_lampCur]), _lampHist[_lampCur]);
                rc.DrawProcedural(Matrix4x4.identity, _mat, _passLampTemporal, MeshTopology.Triangles, 3);
                rc.SetGlobalTexture(IdLampVis, _lampHist[_lampCur]);
                rc.SetGlobalMatrix(IdLampVisW2V, w2v);
                rc.SetGlobalVector(IdLampVisUV, uvToView);
                rc.SetGlobalVector(IdLampVisSize, new Vector4(w, h, 0f, 0f));
                rc.SetGlobalFloat(IdVisOn, 1f);
                // ... and the main picture's put back after this picture's lighting
                RenderTexture mainVis = GiRt.LampVisTex;
                if (mainVis != null)
                {
                    ra.SetGlobalTexture(IdLampVis, mainVis);
                    ra.SetGlobalMatrix(IdLampVisW2V, GiRt.LampVisW2V);
                    ra.SetGlobalVector(IdLampVisUV, GiRt.LampVisUV);
                    ra.SetGlobalVector(IdLampVisSize, new Vector4(mainVis.width, mainVis.height, 0f, 0f));
                }
            }
            else rc.SetGlobalFloat(IdVisOn, 0f);   // (the game's maps shadow the lamps here; the main picture's share is not of this picture)
            ra.SetGlobalFloat(IdVisOn, GiLightPass.VisOn);
            if (traced) rc.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);

            if (sunOn)
            {
                // collected before the sun's shadow mask, kept per pixel over frames; into the mask after
                int prev = _cur;
                _cur ^= 1;
                if (!GiTest.RtNoTrace) sb.IssuePluginEvent(GiRt.Func, 32 + slot);
                sb.SetGlobalVector(IdSunGrid, new Vector4(_sunO.width, _sunO.height, 0f, 0f));
                sb.SetGlobalTexture(IdSunRaw, _sunRaw);
                sb.SetGlobalTexture(IdSunHist, _sunHist[prev]);
                sb.SetGlobalFloat(IdSunHold, Mathf.Clamp(GiRtCamera.SunHoldFrames, 0f, 20f));
                sb.SetGlobalVector(IdPrevUV, _prevUV);
                sb.SetGlobalMatrix(IdPrevW2V, _prevW2V);
                GiRtDynamic.NoShadowMotion(sb);
                sb.SetRenderTarget(_sunHist[_cur]);
                sb.DrawProcedural(Matrix4x4.identity, _mat, _passSunTemporal, MeshTopology.Triangles, 3);
                sb.SetGlobalTexture(IdSunTex, _sunHist[_cur]);
                sa.DrawProcedural(Matrix4x4.identity, _mat, _passSunApply, MeshTopology.Triangles, 3);   // (into the mask: the active target)
                RenderTexture far = DistantMask(w, h);
                if (far != null)
                {
                    sa.SetRenderTarget(far);
                    sa.ClearRenderTarget(false, true, Color.white);
                    sa.DrawProcedural(Matrix4x4.identity, _mat, _passSunApply, MeshTopology.Triangles, 3);
                }
                sunL.AddCommandBuffer(LightEvent.BeforeScreenspaceMask, sb);
                sunL.AddCommandBuffer(LightEvent.AfterScreenspaceMask, sa);
                _sunLight = sunL;
                GiSunWorld.Want(true);
                GiSunWorld.ScopeTraced();
                GiSunWorld.KeepMaskFor(_cam);   // (else a scope view with nothing else casting gets no shadow mask)
                if (!_said)
                {
                    _said = true;
                    Plugin.LogDetail("[TraceSix] Ray tracing: the scope '" + _cam.name + "' traces its own sun rays (" + _sunO.width + "x" + _sunO.height
                        + " rays for its " + w + "x" + h + " picture) into its shadow mask" + (far != null ? " and EFT's distant-shadow mask for it." : "."));
                }
            }
            if (!_camOn)
            {
                _cam.AddCommandBuffer(RaysEvt, _cbRays);
                _cam.AddCommandBuffer(AfterEvt, _cbAfter);
                _camOn = true;
            }
            if (lampOn && !_saidLamp)
            {
                _saidLamp = true;
                Plugin.LogDetail("[TraceSix] Ray tracing: the scope '" + _cam.name + "' traces its own lamp shadow rays (" + _lampO.width + "x" + _lampO.height
                    + " for its " + w + "x" + h + " picture, " + lampCount + " lamps" + (top3 ? ", the two that light each point most + one of the rest" : "")
                    + "), laid into the lamps' light while it is lit.");
            }
            if (lend)
            {
                _lent = GiLightPass.LendMaps();
                if (_lent && !_saidLend)
                {
                    _saidLend = true;
                    Plugin.LogDetail("[TraceSix] Ray-traced lamp shadows: the scope '" + _cam.name + "' traces no lamp rays of its own ("
                        + (!GiConfig.RtLampScopes.Value ? "Ray-Traced Lamp Shadows In Scopes off" : !rays ? "no rays for it" : "no lamps listed")
                        + "): the game's lamp shadow maps are back while it renders.");
                }
            }
            _hadSun = sunOn;
            _hadLamp = lampOn;
            _prevW2V = w2v;
            _prevUV = uvToView;
            _hasPrev = traced;
        }
    }
}
