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
    // "See-Through Glass Windows" on a camera (the raid's and the scope's): TraceSix draws the glass itself, as a wall that
    // shows what is behind it. It was drawn by Unity among the transparents: after the upscaler's "picture without transparents"
    // was kept (FSR's reactive mask then tells it not to trust its history there), and never in the depth texture or the motion
    // vectors (its pixels were moved as whatever is behind them moves). In a headset - the head always moving, a temporal upscaler
    // on every pixel - the mortar lines and ribs shook. Each frame a pane is in this camera's view (each eye's, in multi-pass):
    //   1. right after the opaque image effects (the fog is on the picture), the picture is copied at half size with its mips
    //      (HDRP's colour pyramid; TraceSixProbes' GLASSDOWN: Call of Duty: Advanced Warfare's 13-tap downsample, the first level
    //      leaving out what is nearer than the nearest pane - a gun in front of a window is not blurred into the glass);
    //   2. the panes in view are drawn, nearest first (the hidden ones' pixels fail the depth test), with the glass's own material
    //      (TraceSixProbes' GLASS) - before the transparents and before anything keeps the picture without them. Unity's own draw
    //      of the glass among the transparents then makes nothing (_GiGlassStage);
    //   3. right after them the same panes go into the camera's motion vectors (GLASSMVTEST): the glass's own motion where it is
    //      the nearest thing, for the upscaler; after the scene (OnPostRender) into its depth texture too, for an upscaler that
    //      runs after it (VR).
    // It replaces GiGlassBlur (the copy, made before the transparents) and GiGlassSun (a half-size draw of all the map's glass
    // with two voxel-world marches per pixel, every frame and for each eye - now baked: GiGlass.Bake).
    //   With ReflectSix: its reflections are made at the opaque image effects, before the glass is drawn - the picture and the depth
    // texture it reads hold no glass, and its rays showed what is behind a pane. So before them (BeforeImageEffectsOpaque) the
    // picture's depth with the panes in it is made for its rays to stop at (GLASSREFLBASE / GLASSREFLDEPTH: _GiGlassReflDepth),
    // and after the glass is drawn the picture with it is kept (half size, mips: _GiGlassPic) - next frame, what a ray stopped at a
    // pane shows (where that point was in it: _GiGlassPicW2V).
    internal class GiGlassCamera : GiCameraPass
    {
        private const int Levels = 6;   // (the glass reads up to about mip 4.4: a 3 % blur of a 1440-line picture)
        private const CameraEvent DrawEvt = CameraEvent.AfterImageEffectsOpaque, AfterEvt = CameraEvent.AfterForwardAlpha,
            ReflEvt = CameraEvent.BeforeImageEffectsOpaque;
        private Camera _cam;
        private CommandBuffer _draw, _after, _mv, _refl;
        private Material _mat;
        private int _passDown = -2, _passMv = -1, _passMvTest = -1, _passReflBase = -1, _passReflDepth = -1, _passDepthCopy = -1, _passDepthRaw = -1;
        private bool _on, _reflOn, _saidDraw, _saidDepth, _saidRefl;
        // (ReflectSix) each eye's last picture with the glass in it (half size, mips), the view it was taken through, its frame
        private readonly RenderTexture[] _pic = new RenderTexture[2];
        // each eye's copy of the depth texture with the panes in it (raw device depth), which takes _CameraDepthTexture's name after
        // the glass is drawn (a texture of its own, not a temporary: C# readers of the global - an upscaler bridge - get an object)
        private readonly RenderTexture[] _depthWith = new RenderTexture[2];
        private bool _saidDepthWith;
        private readonly Matrix4x4[] _picW2V = new Matrix4x4[2];
        private readonly int[] _picFrame = { -10, -10 };
        private static bool ReflectSixRuns => GiObjectLight.ReflectSixOn;   // (installed and its Enabled on: else nothing reads what is kept for it)
        private int _mvSaid;
        // this eye's matrices this frame (OnPreRender)
        private Matrix4x4 _eyeView, _eyeProj, _curVp, _lastVp;
        // this eye's panes this frame, nearest first (OnPreRender)
        private readonly List<GiGlass.Shown> _shown = new List<GiGlass.Shown>();
        // each eye's projection x view of the frame before, and the frame it is of
        private readonly Matrix4x4[] _prevVp = new Matrix4x4[2];
        private readonly int[] _prevFrame = { -10, -10 };
        private static readonly int IdBlur = Shader.PropertyToID("_GiGlassBlur"), IdOn = Shader.PropertyToID("_GiGlassBlurOn"),
            IdSrc = Shader.PropertyToID("_GiGlassDownSrc"), IdKaris = Shader.PropertyToID("_GiGlassDownKaris"),
            IdNear = Shader.PropertyToID("_GiGlassDownNear"), IdFull = Shader.PropertyToID("_GiGlassDownFull"),
            IdStage = Shader.PropertyToID("_GiGlassStage"), IdPaneTri = Shader.PropertyToID("_GiGlassPaneTri"),
            IdMvCur = Shader.PropertyToID("_GiGlassMvCur"), IdMvPrev = Shader.PropertyToID("_GiGlassMvPrev"),
            IdCamMv = Shader.PropertyToID("_CameraMotionVectorsTexture"), IdCamDepth = Shader.PropertyToID("_CameraDepthTexture"),
            IdMvDepth = Shader.PropertyToID("_GiGlassMvDepth"),
            IdReflDepth = Shader.PropertyToID("_GiGlassReflDepth"), IdReflOn = Shader.PropertyToID("_GiGlassReflOn"),
            IdPic = Shader.PropertyToID("_GiGlassPic"), IdPicOn = Shader.PropertyToID("_GiGlassPicOn"), IdPicW2V = Shader.PropertyToID("_GiGlassPicW2V");
        private static readonly int[] IdLevel = new int[Levels];
        // a pane's own solid flag over its material's (a see-through material's pane with a flat window in its opening)
        private static MaterialPropertyBlock _solidOn, _solidOff;
        private static MaterialPropertyBlock SolidOn { get { if (_solidOn == null) { _solidOn = new MaterialPropertyBlock(); _solidOn.SetFloat("_GiGlassSolid", 1f); } return _solidOn; } }
        private static MaterialPropertyBlock SolidOff { get { if (_solidOff == null) { _solidOff = new MaterialPropertyBlock(); _solidOff.SetFloat("_GiGlassSolid", 0f); } return _solidOff; } }

        static GiGlassCamera()
        {
            for (int k = 0; k < Levels; k++) IdLevel[k] = Shader.PropertyToID("_GiGlassBlurLevel" + (k + 1));
        }

        private void Awake() => _cam = GetComponent<Camera>();
        private void OnDisable() => Detach();

        private void OnDestroy()
        {
            Detach();
            _draw?.Release();
            _after?.Release();
            _refl?.Release();
            _refl = null;
            for (int e = 0; e < 2; e++)
            {
                if (_pic[e] != null) { _pic[e].Release(); Destroy(_pic[e]); }
                _pic[e] = null;
                if (_depthWith[e] != null) { _depthWith[e].Release(); Destroy(_depthWith[e]); }
                _depthWith[e] = null;
            }
            _mv?.Release();
            _draw = _after = _mv = null;
            if (_mat != null) Destroy(_mat);
            _mat = null;
        }

        private void Detach()
        {
            if (_on && _cam != null)
            {
                GiSlots.RemoveCommandBuffer(_cam, DrawEvt, _draw);
                GiSlots.RemoveCommandBuffer(_cam, AfterEvt, _after);
            }
            if (_reflOn && _cam != null) GiSlots.RemoveCommandBuffer(_cam, ReflEvt, _refl);
            _reflOn = false;
            _refl?.Clear();
            _on = false;
            // (the buffers hold the panes' meshes and materials: let go of them with the raid's)
            _draw?.Clear();
            _after?.Clear();
            _shown.Clear();
        }

        // The eye being drawn (multi-pass draws each on its own, these callbacks once an eye)
        private bool Stereo(out Camera.StereoscopicEye eye)
        {
            eye = _cam.stereoActiveEye == Camera.MonoOrStereoscopicEye.Right ? Camera.StereoscopicEye.Right : Camera.StereoscopicEye.Left;
            return _cam.Stereo() && _cam.stereoActiveEye != Camera.MonoOrStereoscopicEye.Mono;
        }

        private void OnPreRender()
        {
            _shown.Clear();
            // this eye's projection x view, unjittered (as the game's own motion vectors: Hidden/Internal-MotionVectorsEFT's
            // _NonJitteredVP and _PreviousVP), and the frame before's
            bool stereo = Stereo(out Camera.StereoscopicEye eye);
            int e = stereo && eye == Camera.StereoscopicEye.Right ? 1 : 0;
            _eyeView = stereo ? _cam.GetStereoViewMatrix(eye) : _cam.worldToCameraMatrix;
            _eyeProj = stereo ? _cam.GetStereoNonJitteredProjectionMatrix(eye) : _cam.nonJitteredProjectionMatrix;
            // The motion's matrix as the GPU draws into a texture (flipped upside down on D3D): the game's _NonJitteredVP /
            // _PreviousVP are (its camera motion pass: the uv it reads the depth at = 1 - (NDC.y + 1) / 2 only with the flipped
            // matrix). The plain one gave the glass's motion with its up and down turned round: the upscaler moved its history the
            // wrong way on every head bob.
            _curVp = (GiTest.GlassMvGpuMatrix ? GL.GetGPUProjectionMatrix(_eyeProj, true) : _eyeProj) * _eyeView;
            // From this eye's last drawing, as Unity's camera motion: 2 frames back when SPT-VR's alternate eyes skip it
            // (zero glass motion there = the upscaler's history dragged on the panes). Longer: no motion known.
            int sinceDrawn = Time.frameCount - _prevFrame[e];
            _lastVp = sinceDrawn >= 1 && sinceDrawn <= 4 ? _prevVp[e] : _curVp;
            _prevVp[e] = _curVp;
            _prevFrame[e] = Time.frameCount;
            // (VR: with VR Support. Off: the glass is Unity's, among the transparents, its own look only - as on any other camera)
            bool want = GiGlass.Active && (!_cam.Stereo() || GiConfig.VrSupport.Value);
            float nearEye = 0f;
            if (want)
            {
                if (_cam.Stereo())
                    GiGlass.Visible(_cam, _cam.GetStereoProjectionMatrix(Camera.StereoscopicEye.Left) * _cam.GetStereoViewMatrix(Camera.StereoscopicEye.Left),
                        _cam.GetStereoProjectionMatrix(Camera.StereoscopicEye.Right) * _cam.GetStereoViewMatrix(Camera.StereoscopicEye.Right), true, _shown, out nearEye);
                else GiGlass.Visible(_cam, _cam.projectionMatrix * _cam.worldToCameraMatrix, Matrix4x4.identity, false, _shown, out nearEye);
            }
            // (GiTest.GlassOwnDrawOff: the picture behind is still copied here, but Unity draws the glass among the transparents as
            // it used to - to see what drawing it before them changes)
            bool own = !GiTest.GlassOwnDrawOff;
            if (_shown.Count == 0)
            {
                if (_on) Detach();
                return;
            }
            if (_passDown == -2 && GiAssets.Probes != null)
            {
                _mat = GiSkyAmbient.NewProbesMaterial();
                _passDown = _mat.FindPass("GLASSDOWN");
                _passMv = _mat.FindPass("GLASSMV");
                _passMvTest = _mat.FindPass("GLASSMVTEST");
                _passReflBase = _mat.FindPass("GLASSREFLBASE");
                _passReflDepth = _mat.FindPass("GLASSREFLDEPTH");
                _passDepthCopy = _mat.FindPass("GLASSDEPTHCOPY");
                _passDepthRaw = _mat.FindPass("GLASSDEPTHRAW");
            }
            if (_draw == null)
            {
                _draw = new CommandBuffer { name = "TraceSix Glass: The Picture Behind, Then The Glass" };
                _after = new CommandBuffer { name = "TraceSix Glass: Release" };
                _refl = new CommandBuffer { name = "TraceSix Glass: The Depth With The Glass, For ReflectSix" };
                _mv = new CommandBuffer { name = "TraceSix Glass: Its Motion Vectors And Depth" };
            }
            int fw = _cam.pixelWidth, fh = _cam.pixelHeight, w = Mathf.Max(1, fw / 2), h = Mathf.Max(1, fh / 2);
            int levels = 0;
            while (levels < Levels && (w >> (levels + 1)) >= 2 && (h >> (levels + 1)) >= 2) levels++;
            bool copy = !GiTest.GlassNoCopy && _passDown >= 0 && levels > 0;
            _draw.Clear();
            _after.Clear();
            // (ReflectSix) the depth with the panes in it, for its rays; the picture with the glass of the frame before, for what they
            // show. (Recorded before this frame's copy below changes what is kept.)
            bool refl = own && ReflectSixRuns && !GiTest.GlassReflOff && _passReflBase >= 0 && _passReflDepth >= 0;
            _refl.Clear();
            if (refl)
            {
                _refl.GetTemporaryRT(IdReflDepth, fw, fh, 24, FilterMode.Point, RenderTextureFormat.RFloat);
                _refl.SetRenderTarget(IdReflDepth);
                _refl.ClearRenderTarget(true, false, Color.clear);
                _refl.DrawProcedural(Matrix4x4.identity, _mat, _passReflBase, MeshTopology.Triangles, 3);
                for (int i = 0; i < _shown.Count; i++)
                {
                    GiGlass.Shown s = _shown[i];
                    _refl.DrawMesh(s.mesh, s.m, _mat, s.sub, _passReflDepth);
                }
                _refl.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                _refl.SetGlobalFloat(IdReflOn, 1f);
                int sincePic = Time.frameCount - _picFrame[e];   // (2 when SPT-VR's alternate eyes skip this eye)
                bool picOk = _pic[e] != null && _pic[e].IsCreated() && sincePic >= 1 && sincePic <= 4;
                if (picOk)
                {
                    _refl.SetGlobalTexture(IdPic, _pic[e]);
                    _refl.SetGlobalMatrix(IdPicW2V, _picW2V[e]);
                }
                _refl.SetGlobalFloat(IdPicOn, picOk ? 1f : 0f);
                _after.ReleaseTemporaryRT(IdReflDepth);
                _after.SetGlobalFloat(IdReflOn, 0f);
                _after.SetGlobalFloat(IdPicOn, 0f);
            }
            if (refl != _reflOn)
            {
                if (refl) GiSlots.AddCommandBuffer(_cam, ReflEvt, _refl);
                else
                {
                    GiSlots.RemoveCommandBuffer(_cam, ReflEvt, _refl);
                    for (int k = 0; k < 2; k++)
                    {
                        if (_pic[k] != null) { _pic[k].Release(); Destroy(_pic[k]); }
                        _pic[k] = null;
                        _picFrame[k] = -10;
                    }
                }
                _reflOn = refl;
                if (refl && !_saidRefl)
                {
                    _saidRefl = true;
                    Plugin.LogDetail("[TraceSix] See-Through Glass Windows on '" + _cam.name + "': ReflectSix's reflections stop at the glass and show it"
                        + " (the depth with the panes in it before its pass, the picture with the glass kept for the next frame at " + w + "x" + h + ").");
                }
            }
            if (copy)
            {
                GiGpuTimer.Pass(_draw, _draw.name, "the copy behind the glass (half size + its blurred levels)");
                // (with an alpha: each level under the first keeps how much of a texel is behind the glass)
                var desc = new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGBHalf, 0) { useMipMap = true, autoGenerateMips = false, msaaSamples = 1, mipCount = levels + 1 };
                _draw.GetTemporaryRT(IdBlur, desc, FilterMode.Trilinear);   // (a temporary is also set as the global of its name)
                _draw.Blit(BuiltinRenderTextureType.CameraTarget, IdBlur);
                // each level from the one above, into a texture of its own (a mip of the texture being read cannot be drawn into),
                // then copied into its mip
                var ld = new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGBHalf, 0) { msaaSamples = 1 };
                // (the nearest pane's view depth, a little short: the eyes are a few centimetres off the camera's own place)
                float near = nearEye - 0.08f;
                _draw.SetGlobalVector(IdFull, new Vector4(fw, fh, 0f, 0f));
                for (int k = 1; k <= levels; k++)
                {
                    ld.width = Mathf.Max(1, w >> k);
                    ld.height = Mathf.Max(1, h >> k);
                    _draw.GetTemporaryRT(IdLevel[k - 1], ld, FilterMode.Bilinear);
                    _draw.SetGlobalTexture(IdSrc, k == 1 ? IdBlur : IdLevel[k - 2]);
                    _draw.SetGlobalFloat(IdKaris, k == 1 ? 1f : 0f);
                    _draw.SetGlobalFloat(IdNear, k == 1 && near > _cam.nearClipPlane ? near : 0f);
                    _draw.SetRenderTarget(IdLevel[k - 1]);
                    _draw.DrawProcedural(Matrix4x4.identity, _mat, _passDown, MeshTopology.Triangles, 3);
                    _draw.CopyTexture(IdLevel[k - 1], 0, 0, IdBlur, 0, k);
                }
                for (int k = 1; k <= levels; k++) _draw.ReleaseTemporaryRT(IdLevel[k - 1]);
                _draw.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);   // (the camera's own target again for the glass)
                _after.ReleaseTemporaryRT(IdBlur);
            }
            _draw.SetGlobalFloat(IdOn, copy ? 1f : 0f);
            if (own)
            {
                GiGpuTimer.Pass(_draw, _draw.name, "the panes (the glass's shader, its screen-space reflections)");
                _draw.SetGlobalFloat(IdStage, 1f);
                for (int i = 0; i < _shown.Count; i++)
                {
                    GiGlass.Shown s = _shown[i];
                    _draw.SetGlobalFloat(IdPaneTri, s.tri0);
                    _draw.DrawMesh(s.mesh, s.m, s.mat, s.sub, 0, s.solid ? SolidOn : SolidOff);
                }
                _draw.SetGlobalFloat(IdStage, 2f);
                // The glass's own motion where it is the nearest thing, into the camera's motion vectors - here, not after the scene:
                // the flatscreen upscaler runs at BeforeImageEffects, and the glass, drawn before the transparents, is no longer
                // "reactive" to it (it takes its history there). With the motion of what is behind it, that history slid with the
                // background and the glass moved with every head bob. Depth: a buffer of its own (the nearest pane), the picture's
                // surfaces in front of the glass left out by the depth texture (GLASSMVTEST). (The depth texture itself cannot be
                // bound here: BuiltinRenderTextureType.Depth is "not found" on this camera - the bind fails and the draw lands in the
                // picture.)
                if (MotionWanted(stereo, fw, fh))
                {
                    GiGpuTimer.Pass(_draw, _draw.name, "the panes' motion vectors (for the upscaler)");
                    _draw.GetTemporaryRT(IdMvDepth, fw, fh, 24, FilterMode.Point, RenderTextureFormat.Depth);
                    _draw.SetRenderTarget(new RenderTargetIdentifier(BuiltinRenderTextureType.MotionVectors), new RenderTargetIdentifier(IdMvDepth));
                    _draw.ClearRenderTarget(true, false, Color.clear);
                    _draw.SetGlobalMatrix(IdMvCur, _curVp);
                    _draw.SetGlobalMatrix(IdMvPrev, _lastVp);
                    for (int i = 0; i < _shown.Count; i++)
                    {
                        GiGlass.Shown s = _shown[i];
                        _draw.DrawMesh(s.mesh, s.m, _mat, s.sub, _passMvTest);
                    }
                    _draw.ReleaseTemporaryRT(IdMvDepth);
                    _draw.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);   // (the camera's own target again for the transparents)
                }
                // The lamp flares (the game's MultiFlare, at AfterForwardAlpha) are hidden by what _CameraDepthTexture holds - the glass
                // is not in it, and they showed through the panes. The depth texture itself cannot be drawn into here
                // (BuiltinRenderTextureType.Depth is "not found" on this camera): a copy of it with the panes in it takes its name for
                // the rest of this camera's frame (what reads it after - the flares, the transparents, the image effects, an upscaler -
                // sees the glass, as OnPostRender's write gave the image effects before).
                if (!GiTest.GlassNoDepth && _passDepthCopy >= 0 && _passDepthRaw >= 0 && EnsureDepthWith(e, fw, fh))
                {
                    GiGpuTimer.Pass(_draw, _draw.name, "the depth with the panes in it (full size: lamp flares behind glass)");
                    _draw.SetRenderTarget(_depthWith[e]);
                    _draw.ClearRenderTarget(true, false, Color.clear);
                    _draw.DrawProcedural(Matrix4x4.identity, _mat, _passDepthCopy, MeshTopology.Triangles, 3);
                    for (int i = 0; i < _shown.Count; i++)
                    {
                        GiGlass.Shown s = _shown[i];
                        _draw.DrawMesh(s.mesh, s.m, _mat, s.sub, _passDepthRaw);
                    }
                    _draw.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                    _draw.SetGlobalTexture(IdCamDepth, _depthWith[e]);
                    if (!_saidDepthWith)
                    {
                        _saidDepthWith = true;
                        Plugin.LogDetail("[TraceSix] See-Through Glass Windows on '" + _cam.name + "': after the glass is drawn, the depth texture's name points at a "
                            + fw + "x" + fh + " copy of it with the panes in it (the lamp flares behind the glass are hidden by it).");
                    }
                }
                // (ReflectSix) the picture with the glass in it, kept for the next frame's reflections
                if (refl && EnsurePic(e, w, h))
                {
                    GiGpuTimer.Pass(_draw, _draw.name, "the picture with the glass, kept for ReflectSix");
                    _draw.Blit(BuiltinRenderTextureType.CameraTarget, _pic[e]);
                    _draw.GenerateMips(_pic[e]);
                    _draw.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                    _picW2V[e] = _eyeView;
                    _picFrame[e] = Time.frameCount;
                }
            }
            GiGpuTimer.PassEnd(_draw);
            _after.SetGlobalFloat(IdOn, 0f);
            _after.SetGlobalFloat(IdStage, 0f);
            if (!_on)
            {
                GiSlots.AddCommandBuffer(_cam, DrawEvt, _draw);
                GiSlots.AddCommandBuffer(_cam, AfterEvt, _after);
                _on = true;
            }
            if (!_saidDraw)
            {
                _saidDraw = true;
                Plugin.LogDetail("[TraceSix] See-Through Glass Windows: '" + _cam.name + (own ? "' draws the glass itself before the transparents (" : "' leaves the glass to Unity, among the transparents (") + _shown.Count
                    + " panes in view now), behind it a " + w + "x" + h + " copy of the picture with " + levels + " blur levels"
                    + (copy ? "" : " - NOT made" + (_passDown < 0 ? " (the tracesix bundle has no GLASSDOWN pass)" : "")) + ".");
            }
        }

        // An eye's copy of the depth texture with the panes in it: raw device depth, a depth buffer of its own for the panes' test
        private bool EnsureDepthWith(int e, int w, int h)
        {
            RenderTexture rt = _depthWith[e];
            if (rt != null && rt.IsCreated() && rt.width == w && rt.height == h) return true;
            if (rt != null) { rt.Release(); Destroy(rt); }
            rt = new RenderTexture(w, h, 24, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
                { name = "TraceSix Glass: The Depth Texture With It (" + (e == 0 ? "left / flat" : "right") + ")", filterMode = FilterMode.Point,
                  wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            _depthWith[e] = rt;
            return rt.Create();
        }

        // (ReflectSix) an eye's kept picture at half size with its mips
        private bool EnsurePic(int e, int w, int h)
        {
            RenderTexture rt = _pic[e];
            if (rt != null && rt.IsCreated() && rt.width == w && rt.height == h) return true;
            if (rt != null) { rt.Release(); Destroy(rt); }
            rt = new RenderTexture(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
                { name = "TraceSix Glass: The Picture With It (" + (e == 0 ? "left / flat" : "right") + ")", useMipMap = true, autoGenerateMips = false,
                  filterMode = FilterMode.Trilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            _pic[e] = rt;
            _picFrame[e] = -10;
            return rt.Create();
        }

        // The glass's motion can be written into this camera's motion vectors now
        private bool MotionWanted(bool stereo, int w, int h)
        {
            if (GiTest.GlassNoMv || _passMvTest < 0) return false;
            if ((_cam.depthTextureMode & DepthTextureMode.MotionVectors) == 0)
            {
                if (_mvSaid != 1) SayMv(1, "the camera makes no motion vectors (no upscaler or temporal anti-aliasing on it)");
                return false;
            }
            // (a stereo camera that does not say which eye this is: the glass cannot be put where that eye sees it)
            if (_cam.Stereo() && !stereo)
            {
                if (_mvSaid != 6) SayMv(6, "the camera is stereo and does not say which eye is being drawn");
                return false;
            }
            // (the global is last frame's here: its size is what is checked)
            var mvTex = Shader.GetGlobalTexture(IdCamMv);
            if (mvTex == null || mvTex.width != w || mvTex.height != h)
            {
                if (_mvSaid != 2) SayMv(2, "its motion vector texture is " + (mvTex == null ? "not there (yet)" : mvTex.width + "x" + mvTex.height + ", not the camera's " + w + "x" + h));
                return false;
            }
            if (_mvSaid != 4) SayMv(4, null, "the glass is in its motion vectors (" + w + "x" + h + "), written right after the glass is drawn - before the upscaler reads them");
            return true;
        }

        // After the scene, before the image effects: the glass into the depth texture (and its motion vectors again) for an
        // upscaler that runs after it (VR: in OnRenderImage).
        // The textures are the engine's own, asked for here - where they are this camera's, this eye's, of this frame.
        private void OnPostRender()
        {
            if (!GiGlass.Active) return;
            bool stereo = Stereo(out Camera.StereoscopicEye eye);
            Matrix4x4 view = _eyeView, proj = _eyeProj, cur = _curVp, prev = _lastVp;   // (this eye's, from OnPreRender)
            if (_shown.Count == 0 || _mv == null || GiTest.GlassNoMv || _passMv < 0) return;
            if ((_cam.depthTextureMode & DepthTextureMode.MotionVectors) == 0 || (_cam.Stereo() && !stereo)) return;
            int w = _cam.pixelWidth, h = _cam.pixelHeight;
            var mvTex = Shader.GetGlobalTexture(IdCamMv) as RenderTexture;
            var depthTex = Shader.GetGlobalTexture(IdCamDepth) as RenderTexture;
            if (mvTex == null || !mvTex.IsCreated() || mvTex.width != w || mvTex.height != h) return;
            // the depth texture as the depth: the glass in front of the picture's surfaces, the nearest of it, written into it (and
            // its motion again, the same values). Not a depth format: left as it is.
            bool intoDepth = depthTex != null && depthTex.IsCreated() && depthTex.width == w && depthTex.height == h
                             && (depthTex.format == RenderTextureFormat.Depth || depthTex.format == RenderTextureFormat.Shadowmap);
            if (!_saidDepth)
            {
                _saidDepth = true;
                Plugin.LogDetail("[TraceSix] See-Through Glass Windows on '" + _cam.name + "': " + (intoDepth ? "the glass is put in its depth texture (" + depthTex.format + ") after the scene"
                    : "the glass is NOT put in its depth texture (" + (depthTex == null ? "none" : depthTex.width + "x" + depthTex.height + " " + depthTex.format) + ")") + ".");
            }
            if (!intoDepth) return;
            _mv.Clear();
            _mv.SetRenderTarget(new RenderTargetIdentifier(mvTex), new RenderTargetIdentifier(depthTex));
            _mv.SetViewProjectionMatrices(view, proj);
            _mv.SetGlobalMatrix(IdMvCur, cur);
            _mv.SetGlobalMatrix(IdMvPrev, prev);
            for (int i = 0; i < _shown.Count; i++)
            {
                GiGlass.Shown s = _shown[i];
                _mv.DrawMesh(s.mesh, s.m, _mat, s.sub, _passMv);
            }
            RenderTexture active = RenderTexture.active;
            GiGpuTimer.Run(_mv);
            RenderTexture.active = active;
        }

        // (once per state: what is said changes when an upscaler is switched on or off)
        private void SayMv(int state, string why, string done = null)
        {
            if (_mvSaid == state) return;
            _mvSaid = state;
            Plugin.LogDetail("[TraceSix] See-Through Glass Windows on '" + _cam.name + "': " + (done ?? "the glass is NOT in the camera's motion vectors: " + why) + ".");
        }
    }
}
