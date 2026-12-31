// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // Puts the probe light into the main camera's picture: surface colour x probe light is added to the lit
    // scene at AfterLighting, the same place and the same way the game adds its own ambient, whose sky term is
    // switched off for this camera while this runs (GameAmbient). Lamps, the sun, fog, transparents and
    // post-processing are untouched.
    // VR (Voxel Light In VR): OnPreRender runs once an eye, and each eye's own view, projection and
    // position go into _cbEye, which runs just before the light pass. The pass keeps nothing between frames, so
    // the eyes share everything else; the moving lights' bounce points (no view in them) are made in the first eye.
    //
    // One of these sits on the scope's camera too (Scope): without it a scope shows the game's flat ambient,
    // so what is seen through it is lit differently from what is around it. The light volumes are the same
    // ones - only this per-picture part runs again, at the scope picture's size. Everything the pass needs
    // is set per camera just before that camera renders, and the game's ambient material is one for all of
    // its cameras (AmbientLight.ManualOnRenderObject), so nothing here is special to the main camera but:
    // no debug views in a scope, no fade-in each time it is raised, no moving lights (the heavy part).
    internal class GiCamera : GiCameraPass
    {
        public bool Scope;
        // (API) a camera another mod owns (TraceSixApi.AttachTo): a scope's pass, whatever "Indirect Light In Scopes" says
        public bool External;
        // the scope's ray-traced light ("Ray-Traced Light In Scopes", the GiRtCamera beside this one), looked for now and then
        private GiRtCamera _rtScope;
        private float _rtScopeFind;
        private bool _said;
        private Camera _cam;
        private CommandBuffer _cbLook, _cbLight, _cbView, _cbEye;
        private Material _mat;
        private bool _lightOn, _stereo, _saidVr;
        private int _view;   // 0 none, else the debug pass shown
        private float _since = -1f;
        private const CameraEvent LookEvt = CameraEvent.BeforeLighting, LightEvt = CameraEvent.AfterLighting;
        private const CameraEvent ViewEvt = CameraEvent.BeforeImageEffectsOpaque;   // see GiDebugView for why this event
        private const int PassApply = 3, PassLightOnly = 4, PassGrids = 5;
        // Smoothing (TraceSixProbes.shader): the light on its own, a quarter-size copy, the filter, the picture.
        private const int PassGi = 6, PassDown = 7, PassBlur = 8, PassApplySmooth = 9, PassLightOnlySmooth = 10;
        private static readonly int IdRaw = Shader.PropertyToID("_GiRaw"), IdQ0 = Shader.PropertyToID("_GiQuarter0"), IdQ1 = Shader.PropertyToID("_GiQuarter1"),
            IdGuide = Shader.PropertyToID("_GiGuide"), IdSrc = Shader.PropertyToID("_GiSmoothSrc"), IdDir = Shader.PropertyToID("_GiBlurDir"),
            IdXp = Shader.PropertyToID("_GiXp"), IdXn = Shader.PropertyToID("_GiXn"), IdYp = Shader.PropertyToID("_GiYp"),
            IdYn = Shader.PropertyToID("_GiYn"), IdZp = Shader.PropertyToID("_GiZp"), IdZn = Shader.PropertyToID("_GiZn");
        private bool _smooth, _fast, _flash, _borrowAll, _noBlur;
        private int _rt;   // the ray-traced light lights the picture: 1 = this pass list still made (the split view shows it), 2 = none of it
        private int _w, _h, _twice, _passQuarter, _passFlashPts, _passFlashSum, _passApplyEdge = -1;
        // SixBench's detail run (GiTest.Twice): a stage's second run goes into buffers of its own.
        private static readonly int[] IdSpare = { Shader.PropertyToID("_GiSpare0"), Shader.PropertyToID("_GiSpare1"), Shader.PropertyToID("_GiSpare2"),
            Shader.PropertyToID("_GiSpare3"), Shader.PropertyToID("_GiSpare4"), Shader.PropertyToID("_GiSpare5"), Shader.PropertyToID("_GiSpare6"), Shader.PropertyToID("_GiSpare7") };
        // Moving lights (GiLamps.Flash, the shader's FlashLight): their bounce points, a row per light, and a
        // summary of each row.
        private const int FlashRays = 256;      // the shader's FLASH_GROUPS x FLASH_EACH
        private RenderTexture _flashA, _flashB, _flashSum;
        // "Steady Indirect Light": each eye's history - the smoothed light + its frame count, and its eye depth - two of
        // each, written in turn (one read while the other is written). _cbSteady runs after _cbLight: the history pass,
        // then the picture from it.
        private CommandBuffer _cbSteady;
        private readonly RenderTexture[,] _steadyLight = new RenderTexture[2, 2], _steadyDepth = new RenderTexture[2, 2];
        private readonly Matrix4x4[] _steadyW2V = new Matrix4x4[2];
        private readonly Vector4[] _steadyUV = new Vector4[2];
        private readonly int[] _steadyFrame = { -10, -10 };
        private readonly int[] _steadySlot = new int[2];   // per eye: the target its last build wrote
        private readonly GiHeld.Kept[] _steadyHeld = { new GiHeld.Kept(), new GiHeld.Kept() };   // ... where the gun and your arms were in it
        private int _passSteady = -1, _passSteadyEdge = -1, _passApplySteady = -1;
        private bool _steady, _saidSteady;
        // "Share Light Between Eyes" (VR, the right eye when the left was lit this frame): the left eye's Steady history taken
        // where it sees the same surface (STEADYSHARE); the right eye's own lookups only in the blocks with a pixel the left
        // eye can't see (GAPMASK -> GIQUARTER), the rest of its chain only for those pixels.
        private bool _share, _saidShare;
        private bool _timed;   // _cbLight built with GiGpuTimer's pass markers
        private bool _raysWait;   // ... and the smoothing before the lighting (BuildLight)
        private static readonly int IdLensMask = Shader.PropertyToID("_GiLensMask");
        private const string LookTimed = "TraceSix Light Lookup", LightTimed = "TraceSix Light", SteadyTimed = "TraceSix Light Steady";   // (GiGpuTimer: the buffers' names)
        private int _passGapMask = -1, _passSteadyShare = -1;
        private static readonly int IdShareLight = Shader.PropertyToID("_GiShareLight"), IdShareDepth = Shader.PropertyToID("_GiShareDepth"),
            IdShareW2V = Shader.PropertyToID("_GiShareW2V"), IdShareUV = Shader.PropertyToID("_GiShareUV"),
            IdShareOn = Shader.PropertyToID("_GiShareOn"), IdShareGap = Shader.PropertyToID("_GiShareGap");
        private static readonly int IdQJit = Shader.PropertyToID("_GiQJit"), IdSteadyPrev = Shader.PropertyToID("_GiSteadyPrev"),
            IdSteadyPrevD = Shader.PropertyToID("_GiSteadyPrevD"), IdSteadyNow = Shader.PropertyToID("_GiSteadyNow"),
            IdSteadyW2V = Shader.PropertyToID("_GiSteadyPrevW2V"), IdSteadyUV = Shader.PropertyToID("_GiSteadyPrevUV"),
            IdSteadyParams = Shader.PropertyToID("_GiSteadyParams"), IdSteadyOn = Shader.PropertyToID("_GiSteadyOn");
        // The quarter-size sample's spot in its 4 x 4 block, frame by frame (a 4 x 4 Bayer order: each quarter of the
        // block, then each pixel, as far apart as can be from the last).
        private static readonly int[] JitX = { 0, 2, 2, 0, 1, 3, 3, 1, 1, 3, 3, 1, 0, 2, 2, 0 }, JitY = { 0, 2, 0, 2, 1, 3, 1, 3, 0, 2, 0, 2, 1, 3, 1, 3 };

        private void Awake() => _cam = GetComponent<Camera>();
        private void OnDisable() => Detach();

        private void OnDestroy()
        {
            Detach();
            _cbLook?.Release();
            _cbLight?.Release();
            _cbView?.Release();
            _cbEye?.Release();
            _cbSteady?.Release();
            _cbLook = _cbLight = _cbView = _cbEye = _cbSteady = null;
            DropSteady();
            foreach (RenderTexture rt in new[] { _flashA, _flashB, _flashSum })
                if (rt != null) { rt.Release(); Destroy(rt); }
            _flashA = _flashB = _flashSum = null;
            foreach (RenderTexture rt in _kept.Values)
                if (rt != null) { rt.Release(); Destroy(rt); }
            _kept.Clear();
            if (_mat != null) Destroy(_mat);
            _mat = null;
        }

        // (the eye's values first: the same event's buffers run in the order added)
        private void AddLookup()
        {
            GiSlots.AddCommandBuffer(_cam, LookEvt, _cbEye);
            GiSlots.AddCommandBuffer(_cam, LookEvt, _cbLook);
        }

        // GiRtCamera has just added its rays at the same event: the lookup after them, to run while they are traced
        internal void LookupAfterRays()
        {
            if (!_lightOn) return;
            GiSlots.RemoveCommandBuffer(_cam, LookEvt, _cbEye);
            GiSlots.RemoveCommandBuffer(_cam, LookEvt, _cbLook);
            AddLookup();
        }

        // The lookup's targets: written before the lighting, read after it. (A command buffer's temporary ones are gone by then.)
        private readonly Dictionary<int, RenderTexture> _kept = new Dictionary<int, RenderTexture>();

        private RenderTexture Kept(CommandBuffer cb, int id, int w, int h, RenderTextureFormat format)
        {
            if (!_kept.TryGetValue(id, out RenderTexture rt) || rt == null || rt.width != w || rt.height != h)
            {
                if (rt != null) { rt.Release(); Destroy(rt); }
                _kept[id] = rt = new RenderTexture(w, h, 0, format, RenderTextureReadWrite.Linear)
                    { name = "TraceSix Light Quarter", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
                rt.Create();
            }
            cb.SetGlobalTexture(id, rt);
            return rt;
        }

        private static RenderTexture FlashTarget(string name, int w, int h)
        {
            var rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
                { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            rt.Create();
            Shader.SetGlobalTexture(name, rt);
            return rt;
        }

        private void Detach()
        {
            if (_lightOn && _cam != null && _cbEye != null) GiSlots.RemoveCommandBuffer(_cam, LookEvt, _cbEye);
            if (_lightOn && _cam != null && _cbLook != null) GiSlots.RemoveCommandBuffer(_cam, LookEvt, _cbLook);
            if (_lightOn && _cam != null && _cbLight != null) GiSlots.RemoveCommandBuffer(_cam, LightEvt, _cbLight);
            if (_lightOn && _cam != null && _cbSteady != null) GiSlots.RemoveCommandBuffer(_cam, LightEvt, _cbSteady);
            if (_view != 0 && _cam != null && _cbView != null) GiSlots.RemoveCommandBuffer(_cam, ViewEvt, _cbView);
            _lightOn = false;
            _view = 0;
        }

        private void OnPreRender()
        {
            bool wanted = GiConfig.On && GiProbes.Ready && GiAssets.Probes != null && (!Scope || External || GiConfig.Scopes.Value);
            bool stereo = _cam.Stereo();
            // VR: the corners of an eye's picture its lens never shows hold the headset's mask ~1 cm from the eye, no surface: not
            // lit (the shader's NothingAt; 0.5 = nearer than twice the near plane, as SPT-VR tells the mask). 0 = no mask.
            float lensMask = stereo && GiConfig.LensMask.Value ? 0.5f : 0f;
            Shader.SetGlobalFloat(IdLensMask, lensMask);
            bool on = wanted && (!stereo || (!Scope && GiConfig.VrSupport.Value)) && _cam.allowHDR && _cam.actualRenderingPath == RenderingPath.DeferredShading;
            if (!on)
            {
                // A scope that cannot take the pass: say why, once (the main camera is known to).
                if (Scope && wanted && !_said)
                {
                    _said = true;
                    Plugin.MyLog.LogWarning("[TraceSix] " + (External ? "The camera '" : "The scope camera '") + _cam.name + "' does not get the indirect light: HDR " + _cam.allowHDR
                        + ", rendering path " + _cam.actualRenderingPath + ", stereo " + _cam.Stereo() + " (needs HDR, DeferredShading, no stereo).");
                }
                Detach();
                _since = -1f;
                return;
            }
            if (_mat == null)
            {
                _mat = GiSkyAmbient.NewProbesMaterial();
                _passQuarter = _mat.FindPass("GIQUARTER");
                _passFlashPts = _mat.FindPass("FLASHPTS");
                _passFlashSum = _mat.FindPass("FLASHSUM");
                _passApplyEdge = _mat.FindPass("APPLYEDGE");
                _passSteady = _mat.FindPass("STEADY");
                _passSteadyEdge = _mat.FindPass("STEADYEDGE");
                _passApplySteady = _mat.FindPass("APPLYSTEADY");
                _passGapMask = _mat.FindPass("GAPMASK");
                _passSteadyShare = _mat.FindPass("STEADYSHARE");
            }
            bool smooth = GiConfig.Smoothed, fast = GiConfig.Quartered, flash = !Scope && GiConfig.Flashing;
            // borrowAll: no pixel does a lookup of its own (Edge Pixels Always Borrow) - the final pass without one
            // (APPLYEDGE); else those lookups are done inside the final pass (APPLYSMOOTH).
            bool edgeOwn = GiConfig.EdgeOwnLookup.Value;
            bool borrowAll = fast && _passApplyEdge >= 0 && !GiTest.EdgeOwn && !edgeOwn;
            if (flash && (_flashA == null || !_flashA.IsCreated() || !_flashB.IsCreated() || !_flashSum.IsCreated()))
            {
                foreach (RenderTexture rt in new[] { _flashA, _flashB, _flashSum })
                    if (rt != null) { rt.Release(); Destroy(rt); }
                _flashA = FlashTarget("_GiFlashA", FlashRays, GiLamps.MaxFlash);
                _flashB = FlashTarget("_GiFlashB", FlashRays, GiLamps.MaxFlash);
                _flashSum = FlashTarget("_GiFlashSum", GiLamps.MaxFlash, 2);
                _cbLook?.Clear();
                _cbLight?.Clear();
                _flash = false;                 // the pass list names the targets: made anew below
            }
            // VR: which eye this is (0 = the first drawn, and flat screen)
            int eyeIdx = stereo && _cam.stereoActiveEye == Camera.MonoOrStereoscopicEye.Right ? 1 : 0;
            // The main camera says which moving lights are followed, every frame; a scope's picture goes without.
            // (VR: the first eye; the second reads the same bounce points)
            if (Scope) Shader.SetGlobalFloat("_GiFlashCount", 0f);
            else if (eyeIdx == 0) GiLamps.Flash(_cam, flash);
            int w = _cam.pixelWidth, h = _cam.pixelHeight, qw = Mathf.Max(1, w / 4), qh = Mathf.Max(1, h / 4);
            int twice = Scope ? 0 : GiTest.Twice;
            // The ray-traced light lights the picture (GiRt.Applying, last frame's word): the last pass is its
            // (RTAPPLY); the rest is made only for "Show Ray Traced Light"'s split, whose other half is this light.
            if (Scope && !External && _rtScope == null && GiConfig.RtTest.Value && Time.unscaledTime >= _rtScopeFind)
            {
                _rtScopeFind = Time.unscaledTime + 2f;
                _rtScope = GetComponent<GiRtCamera>();
            }
            int rtMode = Scope ? (!External && _rtScope != null && _rtScope.ScopeLightOn() ? 2 : 0)
                       : !GiRt.Applying ? 0 : GiConfig.RtView.Value == RtViewMode.Split ? 1 : 2;
            bool noBlur = GiConfig.SmoothTest.Value == SmoothingTestMode.NoBlur;
            // "Steady Indirect Light": while the voxel light lights the picture, smoothed
            int steadyFrames = GiTest.NoSteady ? 0 : GiConfig.Steady.Value;
            bool steadyPasses = _passSteady >= 0 && _passSteadyEdge >= 0 && _passApplySteady >= 0;
            if (smooth && steadyFrames > 0 && !steadyPasses && !_saidSteady)
            {
                _saidSteady = true;
                Plugin.MyLog.LogWarning("[TraceSix] Steady Indirect Light: the shader bundle has no STEADY / APPLYSTEADY pass (an older Assets folder?) - the light is not steadied.");
            }
            bool steady = smooth && steadyFrames > 0 && rtMode == 0 && steadyPasses && SteadyTargets(eyeIdx, w, h);
            if (!steady) DropSteady();
            // "Share Light Between Eyes": the right eye, the left eye's history made this frame (not with alternate eyes drawing
            // one eye a frame); not in SixBench's detail runs (each stage measured as it runs for one eye)
            bool shareWanted = GiTest.EyesShare >= 0 ? GiTest.EyesShare == 1 : GiConfig.ShareEyes.Value;
            bool sharePasses = _passGapMask >= 0 && _passSteadyShare >= 0;
            bool share = stereo && eyeIdx == 1 && shareWanted && sharePasses && steady && fast && borrowAll && twice == 0
                && _steadyFrame[0] == Time.frameCount;
            if (stereo && shareWanted && !_saidShare)
            {
                _saidShare = true;
                if (!sharePasses) Plugin.MyLog.LogWarning("[TraceSix] Share Light Between Eyes: the shader bundle has no GAPMASK / STEADYSHARE pass (an older Assets folder?) - each eye is lit on its own.");
                else if (!steady || !fast || !borrowAll) Plugin.MyLog.LogWarning("[TraceSix] Share Light Between Eyes needs Steady Indirect Light (and Edge Pixels Own Lookup off) - each eye is lit on its own.");
                else Plugin.LogDetail("[TraceSix] Share Light Between Eyes: the right eye takes the left eye's light where it sees the same surface, and looks it up itself only where it can't.");
            }
            bool raysWait = !Scope && GiRtCamera.LampsWaited;
            if (_cbLight == null || smooth != _smooth || fast != _fast || flash != _flash || borrowAll != _borrowAll || twice != _twice || w != _w || h != _h || rtMode != _rt
                || noBlur != _noBlur || steady != _steady || share != _share || raysWait != _raysWait
                || stereo != _stereo || GiGpuTimer.On != _timed)
            {
                if (_cbLight == null)
                {
                    _cbLook = new CommandBuffer { name = LookTimed };
                    _cbLight = new CommandBuffer { name = LightTimed };
                }
                // (VR: the moving lights' passes go in _cbEye, the first eye's only)
                _noBlur = noBlur;   // (read by BuildLight)
                BuildLight(smooth, fast, flash && !stereo, borrowAll, twice, w, h, qw, qh, rtMode, steady, share, raysWait);
                _raysWait = raysWait;
                _timed = GiGpuTimer.On;
                _share = share;
                _steady = steady;
                _stereo = stereo;
                _rt = rtMode;
                _twice = twice;
                _smooth = smooth;
                _fast = fast;
                _flash = flash;
                _borrowAll = borrowAll;
                _w = w;
                _h = h;
            }
            if (_cbEye == null) _cbEye = new CommandBuffer { name = "TraceSix Light Eye" };
            if (_cbSteady == null) _cbSteady = new CommandBuffer { name = "TraceSix Light Steady" };
            if (!_lightOn)
            {
                AddLookup();
                GiPasses.Get<GiRtCamera>(_cam)?.WaitLast();
                GiSlots.AddCommandBuffer(_cam, LightEvt, _cbLight);
                GiSlots.AddCommandBuffer(_cam, LightEvt, _cbSteady);
                _lightOn = true;
                _since = Time.unscaledTime;
                if (Scope) GiStartup.Note(External ? "another mod's camera's light pass switched on" : "the scope's light pass switched on");
                else GiStartup.LightOn();
                // A scope's camera is switched on and off with every aim: said the first time only.
                if (!Scope || !_said)
                    Plugin.LogDetail("[TraceSix] Probe light attached to '" + _cam.name + "'" + (External ? " (another mod's camera)" : Scope ? " (the scope)" : "") + " at " + LightEvt + " (" + w + "x" + h
                        + (smooth ? ", smoothed at " + qw + "x" + qh + (fast ? ", looked up at that size" : ", looked up for every pixel") : ", not smoothed")
                        + (steady ? ", steadied over " + steadyFrames + " frames" : "") + ").");
                _said = true;
            }
            if (stereo && !_saidVr)
            {
                _saidVr = true;
                Plugin.LogDetail("[TraceSix] Probe light in VR: each eye of '" + _cam.name + "' lit on its own (" + w + "x" + h + " an eye"
                    + (rtMode == 2 ? "; the ray-traced light lights the picture for now" : "") + ").");
            }
            bool edges = !Scope && GiConfig.EdgeDebug.Value && smooth;
            bool path = GiConfig.PathView.Value != LookupPathMode.Off;
            int view = Scope ? 0 : GiConfig.GridDebug.Value || path ? PassGrids : (GiConfig.LightDebug.Value || edges ? (smooth ? PassLightOnlySmooth : PassLightOnly) : 0);
            if (view != _view)
            {
                if (_cbView == null) _cbView = new CommandBuffer { name = "TraceSix Light View" };
                if (_view != 0) GiSlots.RemoveCommandBuffer(_cam, ViewEvt, _cbView);
                if (view != 0)
                {
                    _cbView.Clear();
                    _cbView.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                    _cbView.DrawProcedural(Matrix4x4.identity, _mat, view, MeshTopology.Triangles, 3);
                    GiSlots.AddCommandBuffer(_cam, ViewEvt, _cbView);
                }
                _view = view;
            }

            Matrix4x4 proj = _cam.projectionMatrix, toWorld = _cam.cameraToWorldMatrix;
            Vector3 camPos = _cam.transform.position;
            if (stereo)
            {
                // the eye's own: its frustum is off-centre, its position its view's origin
                var eye = eyeIdx == 1 ? Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left;
                proj = _cam.GetStereoProjectionMatrix(eye);
                toWorld = _cam.GetStereoViewMatrix(eye).inverse;
                camPos = toWorld.MultiplyPoint3x4(Vector3.zero);
            }
            var uvToView = new Vector4(2f / proj.m00, 2f / proj.m11, (proj.m02 - 1f) / proj.m00, (proj.m12 - 1f) / proj.m11);
            Shader.SetGlobalVector("_GiUVToView", uvToView);
            Shader.SetGlobalMatrix("_GiViewToWorld", toWorld);
            Shader.SetGlobalVector("_GiCamPos", camPos);
            Shader.SetGlobalFloat("_GiSight", GiTest.NoSight ? 0f : 1f);
            Shader.SetGlobalFloat("_GiMarkWhy", GiTest.ShowMarkWhy ? 1f : 0f);
            Shader.SetGlobalFloat("_GiPathView", Scope ? 0f : (float)GiConfig.PathView.Value);
            Shader.SetGlobalFloat("_GiSealFar", GiConfig.SealFar.Value ? 1f : 0f);       // Seal Far Interiors
            Shader.SetGlobalFloat("_GiStoreySight", GiTest.StoreyByColumn ? 0f : 1f);
            Shader.SetGlobalFloat("_GiIndoorAnyCell", GiTest.IndoorAnyCell ? 1f : 0f);   // Seal Far Interiors: no any-cell fallback indoors
            Shader.SetGlobalFloat("_GiWayOut", 1f);
            Shader.SetGlobalFloat("_GiFast", fast ? 1f : 0f);
            // the last pass's depth test: 5 = "farther than what is there", so the sky's pixels are not shaded
            _mat.SetFloat("_GiSkyTest", 5f);
            Shader.SetGlobalFloat("_GiEdge", GiTest.Edge >= 0 ? GiTest.Edge : edgeOwn ? 0f : 1f);   // 0: no near-neighbour borrowing either
            Shader.SetGlobalFloat("_GiEdgeShow", edges ? 1f : 0f);
            Shader.SetGlobalFloat("_GiEdgeWide", 1f);
            Shader.SetGlobalFloat("_GiNetBlend", GiConfig.NetLight.Value && !GiTest.NoNets ? 1f : 0f);
            Shader.SetGlobalFloat("_GiEdgeAll", borrowAll ? 1f : 0f);
            Shader.SetGlobalFloat("_GiFacingFit", !GiTest.NearerFacing ? 1f : 0f);
            Shader.SetGlobalFloat("_GiThinNormal", GiConfig.ThinNormal.Value ? 1f : 0f);
            Shader.SetGlobalFloat("_GiSmoothTest", (float)GiConfig.SmoothTest.Value);
            Shader.SetGlobalVector("_GiScreen", new Vector4(1f / _cam.pixelWidth, 1f / _cam.pixelHeight, 0f, 0f));
            var quarter = new Vector4(w / (float)qw, h / (float)qh, 0.5f * qh * proj.m11, 0f);
            Shader.SetGlobalVector("_GiQuarter", quarter);
            // the quarter-size sample's spot in its block: steadied, a different one each frame; else the middle
            int jit = Time.frameCount & 15;
            var qJit = steady ? new Vector4((JitX[jit] + 0.5f) * quarter.x * 0.25f, (JitY[jit] + 0.5f) * quarter.y * 0.25f, 0f, 0f)
                              : new Vector4(0.5f * quarter.x, 0.5f * quarter.y, 0f, 0f);
            Shader.SetGlobalVector(IdQJit, qJit);
            Shader.SetGlobalFloat(IdSteadyOn, steady ? 1f : 0f);
            // The probes take over from the plain sky ambient over a second and a half, not in one frame (a
            // scope's picture at once: its camera is switched on anew with every aim).
            float taken = Scope ? 1f : Mathf.Clamp01((Time.unscaledTime - _since) / 1.5f);
            var apply = new Vector4(taken, GiConfig.Strength.Value, 0f, 0f);
            Shader.SetGlobalVector("_GiApply", apply);
            // VR: the eye's values in the eye's own buffer too, just before the light pass (as the RT's
            // per-eye buffers carry theirs); then the first eye's moving-light passes
            _cbEye.Clear();
            if (stereo && rtMode != 2)
            {
                _cbEye.SetGlobalVector("_GiUVToView", uvToView);
                _cbEye.SetGlobalMatrix("_GiViewToWorld", toWorld);
                _cbEye.SetGlobalVector("_GiCamPos", camPos);
                _cbEye.SetGlobalVector("_GiScreen", new Vector4(1f / w, 1f / h, 0f, 0f));
                _cbEye.SetGlobalVector("_GiQuarter", quarter);
                _cbEye.SetGlobalVector(IdQJit, qJit);
                _cbEye.SetGlobalFloat(IdSteadyOn, steady ? 1f : 0f);
                _cbEye.SetGlobalVector("_GiApply", apply);
                _cbEye.SetGlobalFloat(IdLensMask, lensMask);
                if (share)
                {
                    // the left eye's history, as its build this frame left it
                    _cbEye.SetGlobalTexture(IdShareLight, _steadyLight[0, _steadySlot[0]]);
                    _cbEye.SetGlobalTexture(IdShareDepth, _steadyDepth[0, _steadySlot[0]]);
                    _cbEye.SetGlobalMatrix(IdShareW2V, _steadyW2V[0]);
                    _cbEye.SetGlobalVector(IdShareUV, _steadyUV[0]);
                }
                if (flash && eyeIdx == 0)
                {
                    _cbEye.SetRenderTarget(GiMrt.Of(_flashA, _flashB), _flashA);
                    _cbEye.DrawProcedural(Matrix4x4.identity, _mat, _passFlashPts, MeshTopology.Triangles, 3);
                    _cbEye.SetRenderTarget(_flashSum);
                    _cbEye.DrawProcedural(Matrix4x4.identity, _mat, _passFlashSum, MeshTopology.Triangles, 3);
                }
            }
            _cbSteady.Clear();
            if (steady) BuildSteady(eyeIdx, steadyFrames, borrowAll, toWorld.inverse, uvToView, share);
            // For other mods: the frame in which this light is in the picture. AOSix's bounce light then reaches
            // only as far as its AO does - beyond that, the surfaces it would gather from are in this light already.
            Shader.SetGlobalFloat("_GiLitFrame", Time.frameCount);
            // AOSix: its reach shrinks where Fine Voxel AO shades (the same FineAoWeight from _GiAoBox / _GiAoFade).
            if (VoxelScene.FineAoOn) Shader.SetGlobalFloat("_GiFineAoFrame", Time.frameCount);
#if SPT41
            GameAmbient.Zero();
#else
            GameAmbient.Zero(_cam);
#endif
            GiObjectLight.Begin(_cam);   // loot, bodies and hands
            GiCloth.Begin(_cam);         // cloth the sun comes through
        }

        // The light pass. Smoothed: the light into a buffer of its own, a quarter-size copy of it with the
        // surfaces it lies on, the filter across and down twice over, then the picture. The buffers are the
        // camera's temporary ones: they live until it has finished, so the debug view later in the frame can
        // still read them.
        // fast: the lookup is done at quarter size in the first place (the smoothing reads no more than that),
        // and keeps the light for each way along each axis for the picture pass to work out every pixel's own
        // detail from.
        // flash: the moving lights' bounce points first, for the quarter-size lookup to gather from.
        // borrowAll: no pixel does a lookup of its own, so the last pass is the one without (APPLYEDGE).
        // twice (SixBench's detail run): one stage is done a second time into spare buffers, for what it costs.
        // steady: the picture is drawn from the history (_cbSteady), not here.
        // share ("Share Light Between Eyes", the right eye): first which blocks have a pixel the left eye can't see; the
        // quarter-size lookup only for those.
        // The lookup (_cbLook) runs before the game lights the frame: however small the picture, its slowest pixels take 0.2 ms,
        // which the lighting now goes on beside - or the ray-traced shadows' rays (raysWait: GiRtCamera), the smoothing with it.
        private void BuildLight(bool smooth, bool fast, bool flash, bool borrowAll, int twice, int w, int h, int qw, int qh, int rt, bool steady, bool share, bool raysWait)
        {
            const RenderTextureFormat F = RenderTextureFormat.ARGBHalf;
            CommandBuffer look = _cbLook, cb = _cbLight;
            look.Clear();
            cb.Clear();
            if (rt == 2) return;
            if (flash)
            {
                GiGpuTimer.Pass(look, LookTimed, "moving lights' points");
                look.SetRenderTarget(GiMrt.Of(_flashA, _flashB), _flashA);
                look.DrawProcedural(Matrix4x4.identity, _mat, _passFlashPts, MeshTopology.Triangles, 3);
                look.SetRenderTarget(_flashSum);
                look.DrawProcedural(Matrix4x4.identity, _mat, _passFlashSum, MeshTopology.Triangles, 3);
            }
            if (smooth)
            {
                RenderTexture q0 = Kept(look, IdQ0, qw, qh, F), q1 = Kept(look, IdQ1, qw, qh, F), guide = Kept(look, IdGuide, qw, qh, F);
                if (fast)
                {
                    var targets = new RenderTargetIdentifier[]
                    {
                        q0, guide, Kept(look, IdXp, qw, qh, F), Kept(look, IdXn, qw, qh, F), Kept(look, IdYp, qw, qh, F),
                        Kept(look, IdYn, qw, qh, F), Kept(look, IdZp, qw, qh, F), Kept(look, IdZn, qw, qh, F)
                    };
                    if (share)
                    {
                        RenderTexture gap = Kept(look, IdShareGap, qw, qh, RenderTextureFormat.RHalf);
                        GiGpuTimer.Pass(look, LookTimed, "share: where the left eye can't see");
                        look.SetRenderTarget(gap);
                        look.DrawProcedural(Matrix4x4.identity, _mat, _passGapMask, MeshTopology.Triangles, 3);
                    }
                    look.SetGlobalFloat(IdShareOn, share ? 1f : 0f);   // (every list sets it: a global outlives the buffer)
                    GiGpuTimer.Pass(look, LookTimed, "quarter-size lookup");
                    look.SetRenderTarget(targets, q0);
                    look.DrawProcedural(Matrix4x4.identity, _mat, _passQuarter, MeshTopology.Triangles, 3);
                    if (twice == 1)
                    {
                        var spare = new RenderTargetIdentifier[8];
                        for (int i = 0; i < 8; i++)
                        {
                            look.GetTemporaryRT(IdSpare[i], qw, qh, 0, FilterMode.Point, F, RenderTextureReadWrite.Linear);
                            spare[i] = IdSpare[i];
                        }
                        look.SetRenderTarget(spare, IdSpare[0]);
                        look.DrawProcedural(Matrix4x4.identity, _mat, _passQuarter, MeshTopology.Triangles, 3);
                    }
                }
                else
                {
                    RenderTexture each = Kept(look, IdRaw, w, h, F);
                    GiGpuTimer.Pass(look, LookTimed, "lookup for every pixel, then down");
                    look.SetRenderTarget(each);
                    look.DrawProcedural(Matrix4x4.identity, _mat, PassGi, MeshTopology.Triangles, 3);
                    look.SetRenderTarget(GiMrt.Of(q0, guide), q0);
                    look.DrawProcedural(Matrix4x4.identity, _mat, PassDown, MeshTopology.Triangles, 3);
                    if (twice == 1)
                    {
                        look.GetTemporaryRT(IdSpare[0], w, h, 0, FilterMode.Point, F, RenderTextureReadWrite.Linear);
                        look.SetRenderTarget(IdSpare[0]);
                        look.DrawProcedural(Matrix4x4.identity, _mat, PassGi, MeshTopology.Triangles, 3);
                    }
                }
                CommandBuffer bl = raysWait ? look : cb;   // (its time hides in the wait for the rays; else after the lighting, the lookup long done)
                GiGpuTimer.Pass(bl, raysWait ? LookTimed : LightTimed, "smoothing (4 passes)");
                for (int i = 0; i < (_noBlur ? 0 : 2); i++)
                {
                    bl.SetGlobalTexture(IdSrc, q0);
                    bl.SetGlobalVector(IdDir, new Vector4(1f, 0f, 0f, 0f));
                    bl.SetRenderTarget(q1);
                    bl.DrawProcedural(Matrix4x4.identity, _mat, PassBlur, MeshTopology.Triangles, 3);
                    bl.SetGlobalTexture(IdSrc, q1);
                    bl.SetGlobalVector(IdDir, new Vector4(0f, 1f, 0f, 0f));
                    bl.SetRenderTarget(q0);
                    bl.DrawProcedural(Matrix4x4.identity, _mat, PassBlur, MeshTopology.Triangles, 3);
                }
                if (twice == 2 && !_noBlur)
                {
                    // the same four passes again, across and down twice over, between two spare buffers
                    bl.GetTemporaryRT(IdSpare[0], qw, qh, 0, FilterMode.Point, F, RenderTextureReadWrite.Linear);
                    bl.GetTemporaryRT(IdSpare[1], qw, qh, 0, FilterMode.Point, F, RenderTextureReadWrite.Linear);
                    for (int i = 0; i < 4; i++)
                    {
                        bl.SetGlobalTexture(IdSrc, i == 0 ? new RenderTargetIdentifier(q0) : IdSpare[(i + 1) & 1]);
                        bl.SetGlobalVector(IdDir, (i & 1) == 0 ? new Vector4(1f, 0f, 0f, 0f) : new Vector4(0f, 1f, 0f, 0f));
                        bl.SetRenderTarget(IdSpare[i & 1]);
                        bl.DrawProcedural(Matrix4x4.identity, _mat, PassBlur, MeshTopology.Triangles, 3);
                    }
                }
                bl.SetGlobalTexture(IdSrc, q0);
            }
            int last = !smooth ? PassApply : borrowAll ? _passApplyEdge : PassApplySmooth;
            if (twice == 3)
            {
                cb.GetTemporaryRT(IdSpare[0], w, h, 0, FilterMode.Point, F, RenderTextureReadWrite.Linear);
                cb.SetRenderTarget(IdSpare[0]);
                cb.DrawProcedural(Matrix4x4.identity, _mat, last, MeshTopology.Triangles, 3);
            }
            GiGpuTimer.PassEnd(look);
            look.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);   // (the camera's own target again for the game's lighting)
            GiGpuTimer.PassEnd(cb);
            if (rt != 0 || steady) return;
            GiGpuTimer.Pass(cb, LightTimed, "the picture (no Steady)");
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, _mat, last, MeshTopology.Triangles, 3);
            GiGpuTimer.PassEnd(cb);
        }

        // "Steady Indirect Light", this eye: the smoothed light blended with its history (reprojected by the view the
        // history was made with; the gun and your arms by their own motion too), then the picture from the new history.
        // Rebuilt every eye, every frame (the targets swap; VR: the eyes' own).
        // share: the left eye's history where it sees the same surface (STEADYSHARE; the share textures set in _cbEye).
        private void BuildSteady(int eye, int frames, bool edge, Matrix4x4 worldToView, Vector4 uvToView, bool share)
        {
            // Each eye swaps its own two targets, and keeps a history up to 4 frames old: SPT-VR's alternate eyes draw an eye
            // every other frame, always on the same frame parity.
            int before = _steadySlot[eye], now = before ^ 1;
            int sinceBuilt = Time.frameCount - _steadyFrame[eye];
            bool kept = sinceBuilt >= 1 && sinceBuilt <= 4;
            CommandBuffer cb = _cbSteady;
            cb.SetGlobalTexture(IdSteadyPrev, _steadyLight[eye, before]);
            cb.SetGlobalTexture(IdSteadyPrevD, _steadyDepth[eye, before]);
            cb.SetGlobalMatrix(IdSteadyW2V, _steadyW2V[eye]);
            cb.SetGlobalVector(IdSteadyUV, _steadyUV[eye]);
            cb.SetGlobalVector(IdSteadyParams, new Vector4(kept ? 1f : 0f, frames, 0f, 0f));
            _steadyHeld[eye].Send(cb, kept, frames);
            GiGpuTimer.Pass(cb, SteadyTimed, share ? "history (right eye: the left eye's where it sees the same)" : "history: last frames' light carried over");
            cb.SetRenderTarget(GiMrt.Of(_steadyLight[eye, now], _steadyDepth[eye, now]), _steadyLight[eye, now]);
            cb.DrawProcedural(Matrix4x4.identity, _mat, share ? _passSteadyShare : edge ? _passSteadyEdge : _passSteady, MeshTopology.Triangles, 3);
            cb.SetGlobalTexture(IdSteadyNow, _steadyLight[eye, now]);
            cb.SetGlobalFloat(IdSteadyOn, 1f);
            GiGpuTimer.Pass(cb, SteadyTimed, "the picture: light on the surfaces, AO");
            cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, _mat, _passApplySteady, MeshTopology.Triangles, 3);
            GiGpuTimer.PassEnd(cb);
            _steadyW2V[eye] = worldToView;
            _steadyUV[eye] = uvToView;
            _steadyFrame[eye] = Time.frameCount;
            _steadySlot[eye] = now;
        }

        // This eye's history targets at the picture's size (made anew, and so empty, when it changes). False: none.
        private bool SteadyTargets(int eye, int w, int h)
        {
            for (int k = 0; k < 2; k++)
            {
                RenderTexture l = _steadyLight[eye, k], d = _steadyDepth[eye, k];
                if (l != null && d != null && l.IsCreated() && d.IsCreated() && l.width == w && l.height == h) continue;
                ReleaseRT(ref _steadyLight[eye, k]);
                ReleaseRT(ref _steadyDepth[eye, k]);
                _steadyLight[eye, k] = SteadyRT("TraceSix Steady Light", w, h, RenderTextureFormat.ARGBHalf);
                _steadyDepth[eye, k] = SteadyRT("TraceSix Steady Depth", w, h, RenderTextureFormat.RHalf);
                _steadyFrame[eye] = -10;
                if (!_steadyLight[eye, k].IsCreated() || !_steadyDepth[eye, k].IsCreated())
                {
                    if (!_saidSteady) Plugin.MyLog.LogWarning("[TraceSix] Steady Indirect Light: its " + w + "x" + h + " history could not be made - the light is not steadied.");
                    _saidSteady = true;
                    DropSteady();
                    return false;
                }
            }
            return true;
        }

        private static RenderTexture SteadyRT(string name, int w, int h, RenderTextureFormat f)
        {
            var rt = new RenderTexture(w, h, 0, f, RenderTextureReadWrite.Linear)
                { name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            rt.Create();
            return rt;
        }

        private static void ReleaseRT(ref RenderTexture rt)
        {
            if (rt == null) return;
            rt.Release();
            Destroy(rt);
            rt = null;
        }

        private void DropSteady()
        {
            for (int e = 0; e < 2; e++)
            {
                for (int k = 0; k < 2; k++)
                {
                    ReleaseRT(ref _steadyLight[e, k]);
                    ReleaseRT(ref _steadyDepth[e, k]);
                }
                _steadyFrame[e] = -10;
            }
        }

        private void OnPostRender()
        {
            GameAmbient.Restore();
            GiObjectLight.End();
        }
    }
}
