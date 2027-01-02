// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using System.Text;
using BepInEx;
#if SPT41
using BepInEx.Bootstrap;
#else
using BepInEx.Unity.IL2CPP;
using RenderStackStructure.SsrStructure;
#endif
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // Loot, bodies and hands bring light of their own into the picture. Their shaders (p0/Reflective/Bumped Specular
    // SMap and kin: about 90% of the loot, weapon and gear materials) write two terms into the light buffer while the G-buffer
    // is drawn, before any lamp: a reflection of a FIXED cubemap on the material (_Cube x _ReflectColor - patron_cubemap_metall,
    // or an outdoor photo such as rain_1k_blurred) and Unity's ambient (RenderSettings, which LevelSettings sets for every
    // camera) x their colour. GameAmbient takes out only the game's screen ambient, so in a room this mod leaves dark they glow.
    // At BeforeLighting, on the pixels their material marks (stencil bits 0-1 = _StencilType: 1 characters, 2 hands - loot keeps
    // its in-hands material; 0 = the map, left alone, so its lamp fixtures and signs keep their glow; BSG's Hidden/SSAOMask makes
    // the same test, its deferred decals the reverse):
    //   "Remove Game Ambient From Objects": the ambient term taken back out (OBJAMB, or within OBJSAVE / OBJCLEAR).
    //   "Object Reflections": the rest as the game draws it (Game); moved aside (OBJSAVE) and added back by the apply passes
    //   (ObjectLight) as bright as this mod's light there is against the open sky's (FollowTheLight); or taken out (Remove:
    //   OBJCLEAR, or OBJAMB keeping the ambient alone). Auto = Remove in a picture ReflectSix reflects in - it traces these
    //   pixels too, by the gloss their material also writes into the G-buffer (GBuffer1), so the fixed picture would come on
    //   top of the real reflection - and FollowTheLight elsewhere, where the fixed picture is all they reflect. On a map without
    //   a sky (GiRaid.NoSkyMap) there is nothing to measure it against and it would stay at full strength: Remove there.
    //   "Matte Object Reflections": ReflectSix leaves out what is rougher than its Smoothness Cutoff, which most gun parts are.
    //   They show the light around them as their material's own shine instead (GISixObjectLight.cginc), added by the same
    //   passes: OBJSAVE then marks these pixels whether their own light is kept or not.
    // A third term comes after the lighting: the game's AmbientHighlight, the sky's light once more (x up to 1.7 by the sun's
    // height) on the pixels of the stencil types its scene lists (hands by default: your hands and gun, loot). Its light sits
    // in a property block, out of GameAmbient's reach: "Remove Game Ambient From Objects" empties its command buffer instead.
    // Not RenderSettings itself: blacking it out takes the ambient off smoke, particles and other see-through effects too,
    // which this mod's light never reaches.
    // Only around a render this mod lights: Begin next to GameAmbient.Zero, End next to GameAmbient.Restore.
    internal static partial class GiObjectLight
    {
        private const CameraEvent Evt = CameraEvent.BeforeLighting;
        private const int ModeAmbient = 1, ModeFollow = 2, ModeRemove = 4, ModeShine = 8;
        private static readonly int IdOn = Shader.PropertyToID("_GiObjOn"), IdSrc = Shader.PropertyToID("_GiObjSrc"),
            IdLight = Shader.PropertyToID("_GiObjLight"), IdShine = Shader.PropertyToID("_GiObjShine");
        private static readonly int[] IdSh =
        {
            Shader.PropertyToID("_GiObjSHAr"), Shader.PropertyToID("_GiObjSHAg"), Shader.PropertyToID("_GiObjSHAb"),
            Shader.PropertyToID("_GiObjSHBr"), Shader.PropertyToID("_GiObjSHBg"), Shader.PropertyToID("_GiObjSHBb"), Shader.PropertyToID("_GiObjSHC")
        };
        private static readonly Vector4[] _sh = new Vector4[7];

        // looked / scope / scattering, reflects: what ReflectSixReflects needs of the camera, looked up once
        // light: the texture of ModeFollow / ModeShine. Its own, not a temporary: Unity hands a temporary's memory on to the next
        // buffer that asks for one of the same size once its camera event is over, long before the apply passes read it
#if SPT41
        private class CamState { public CommandBuffer cb; public RenderTexture light; public int mode, frame = -1, w, h; public bool looked, scope; public Behaviour scattering; }
#else
        private class CamState { public CommandBuffer cb; public RenderTexture light; public int mode, frame = -1, w, h; public bool looked, scope, reflects; }
#endif
        private static readonly Dictionary<Camera, CamState> _cams = new Dictionary<Camera, CamState>();
        private static readonly List<Camera> _drop = new List<Camera>();
        private static readonly HashSet<string> _said = new HashSet<string>();
        private static Material _mat;
        private static int _passAmb = -1, _passSave = -1, _passClear = -1;
        private static bool _saidMissing;

        // ReflectSix's own settings, read through BepInEx (looked for until its plugin has started)
        private const string ReflectSixId = "com.matsix.reflectsix";
        private static bool _r6Looked;
        private static ConfigEntry<bool> _r6Enabled, _r6Scopes, _r6NoGameSsr;
        private static ConfigEntry<float> _r6Cutoff;
        private const float ReflectSixCutoff = 0.7f;   // (its default)

        // Before the camera renders (OnPreRender), when this mod's light goes into its picture. Every render (each eye's, in VR;
        // GiCamera and GiRtCamera may both call it for one): the switches are set anew each time, End having cleared them.
        internal static void Begin(Camera cam)
        {
            if (cam == null) return;
            if (!_cams.TryGetValue(cam, out CamState c)) _cams[cam] = c = new CamState();
            c.frame = Time.frameCount;
            if (GiConfig.ObjAmbientOff.Value) TakeHighlightOut(cam);
            int mode = ModeFor(cam, c);
            if (mode == 0 || !Ready())
            {
                Detach(cam, c);
                Shader.SetGlobalVector(IdOn, Vector4.zero);
                return;
            }
            int w = cam.pixelWidth, h = cam.pixelHeight;
            if (c.cb == null) c.cb = new CommandBuffer { name = "TraceSix Object Light" };
            if (c.mode != mode || c.w != w || c.h != h)
            {
                if (c.mode != 0) GiSlots.RemoveCommandBuffer(cam, Evt, c.cb);
                Build(c, mode, w, h);
                GiSlots.AddCommandBuffer(cam, Evt, c.cb);
                c.mode = mode;
                c.w = w;
                c.h = h;
                // (a scope's camera starts anew with every aim: each camera and choice said once)
                string says = "'" + cam.name + "': " + Says(mode);
                if (_said.Add(says)) Plugin.LogDetail("[TraceSix] Loot, bodies and hands on " + says + ".");
            }
            // Unity's ambient probe as it is for this camera's render (LevelSettings set it in the camera's pre-cull)
            GiSkyAmbient.Pack(RenderSettings.ambientProbe, _sh);
            for (int i = 0; i < 7; i++) Shader.SetGlobalVector(IdSh[i], _sh[i]);
            Shader.SetGlobalVector(IdOn, new Vector4((mode & ModeAmbient) != 0 ? 1f : 0f, (mode & (ModeFollow | ModeShine)) != 0 ? 1f : 0f,
                (mode & ModeRemove) != 0 ? 1f : 0f, 0f));
            if ((mode & ModeShine) == 0)
            {
                Shader.SetGlobalVector(IdShine, Vector4.zero);
                return;
            }
            // (ReflectSix takes the game's sky reflection off what it does not trace, with its "Disable Tarkov SSR Render")
            bool reflects = ReflectSixReflects(cam, c), noSky = reflects && (_r6NoGameSsr == null || _r6NoGameSsr.Value);
            Shader.SetGlobalVector(IdShine, new Vector4(GiConfig.ObjShine.Value, !reflects ? 9f : _r6Cutoff != null ? _r6Cutoff.Value : ReflectSixCutoff,
                noSky ? 0f : Mathf.Clamp01(GameAmbient.SkyReflection(cam)), 0f));
        }

        // After the camera has rendered: a camera that did not Begin reads nothing of this.
        internal static void End() => Shader.SetGlobalVector(IdOn, Vector4.zero);

        // Every frame: off cameras that no longer Begin (the camera gone, switched off, no longer lit by this mod).
        internal static void Tick()
        {
            if (_cams.Count == 0) return;
            _drop.Clear();
            foreach (KeyValuePair<Camera, CamState> kv in _cams)
                if (kv.Key == null || Time.frameCount - kv.Value.frame > 2) _drop.Add(kv.Key);
            foreach (Camera cam in _drop) Drop(cam);
        }

        private static int ModeFor(Camera cam, CamState c)
        {
            int mode = (GiConfig.ObjAmbientOff.Value ? ModeAmbient : 0) | (GiConfig.ObjShine.Value > 0f && GiConfig.ObjRefl.Value != ObjectReflectionsMode.Game ? ModeShine : 0);
            switch (GiConfig.ObjRefl.Value)
            {
                case ObjectReflectionsMode.FollowTheLight: return mode | (GiRaid.NoSkyMap ? ModeRemove : ModeFollow);
                case ObjectReflectionsMode.Remove: return mode | ModeRemove;
                case ObjectReflectionsMode.Auto: return mode | (GiRaid.NoSkyMap || ReflectSixReflects(cam, c) ? ModeRemove : ModeFollow);
                default: return mode;
            }
        }

#if SPT41
        // Does ReflectSix draw its reflections in this camera's picture? On a camera with the game's TOD_Scattering (its hook is
        // that component's image effect) while its "Enabled" is on; in a scope's picture only with its "Reflections In Scopes"
        // (a scope = a camera with OpticComponentUpdater, ReflectSix's own test).
        private static bool ReflectSixReflects(Camera cam, CamState c)
        {
            if (!ReflectSixOn) return false;
            if (!c.looked)
            {
                c.looked = true;
                c.scattering = cam.GetComponent<TOD_Scattering>();
                c.scope = cam.GetComponent<EFT.CameraControl.OpticComponentUpdater>() != null;
            }
            return c.scattering != null && c.scattering.isActiveAndEnabled && (!c.scope || _r6Scopes != null && _r6Scopes.Value);
        }
#else
        // Does ReflectSix draw its reflections in this camera's picture? On a camera the game reflects on (its
        // ScreenSpaceReflectionsRenderer) while ReflectSix's "Enabled" is on; in a scope's picture only with its
        // "Reflections In Scopes".
        private static bool ReflectSixReflects(Camera cam, CamState c)
        {
            if (!ReflectSixOn) return false;
            if (!c.looked)
            {
                c.looked = true;
                c.reflects = GiSlots.FeatureOn<ScreenSpaceReflectionsRenderer>(cam) != null;
                c.scope = GiRaid.IsScope(cam);
            }
            return c.reflects && (!c.scope || _r6Scopes != null && _r6Scopes.Value);
        }
#endif

        // ReflectSix installed and its "Enabled" on
        internal static bool ReflectSixOn
        {
            get
            {
                if (!_r6Looked)
                {
#if SPT41
                    if (!Chainloader.PluginInfos.TryGetValue(ReflectSixId, out PluginInfo pi)) _r6Looked = true;
                    else if (pi.Instance != null)
                    {
                        _r6Looked = true;
                        pi.Instance.Config.TryGetEntry("General", "Enabled", out _r6Enabled);
                        pi.Instance.Config.TryGetEntry("General", "Reflections In Scopes", out _r6Scopes);
                        pi.Instance.Config.TryGetEntry("General", "Disable Tarkov SSR Render", out _r6NoGameSsr);
                        pi.Instance.Config.TryGetEntry("Look", "Smoothness Cutoff", out _r6Cutoff);
#else
                    if (!IL2CPPChainloader.Instance.Plugins.TryGetValue(ReflectSixId, out PluginInfo pi)) _r6Looked = true;
                    else if (pi.Instance is BasePlugin plugin)
                    {
                        _r6Looked = true;
                        plugin.Config.TryGetEntry("General", "Enabled", out _r6Enabled);
                        plugin.Config.TryGetEntry("General", "Reflections In Scopes", out _r6Scopes);
                        plugin.Config.TryGetEntry("General", "Disable Tarkov SSR Render", out _r6NoGameSsr);
                        plugin.Config.TryGetEntry("Look", "Smoothness Cutoff", out _r6Cutoff);
#endif
                        if (_r6Enabled == null)
                            Plugin.MyLog.LogWarning("[TraceSix] ReflectSix's Enabled setting was not found: \"Object Reflections\" Auto takes its reflections as off (FollowTheLight).");
                    }
                }
                return _r6Enabled != null && _r6Enabled.Value;
            }
        }

        private static void Detach(Camera cam, CamState c)
        {
            if (c.mode != 0 && c.cb != null) GiSlots.RemoveCommandBuffer(cam, Evt, c.cb);
            c.mode = 0;
            FreeLight(c);
        }

        private static void FreeLight(CamState c)
        {
            if (c.light == null) return;
            c.light.Release();
            Object.Destroy(c.light);
            c.light = null;
        }

        private static void Drop(Camera cam)
        {
            if (!_cams.TryGetValue(cam, out CamState c)) return;
            if (cam != null) Detach(cam, c);
            c.cb?.Release();
            FreeLight(c);
            _cams.Remove(cam);
        }

        private static bool Ready()
        {
            if (_mat != null) return _passAmb >= 0 && _passSave >= 0 && _passClear >= 0;
            if (GiAssets.Probes == null) return false;
            _mat = GiSkyAmbient.NewProbesMaterial();
            _passAmb = _mat.FindPass("OBJAMB");
            _passSave = _mat.FindPass("OBJSAVE");
            _passClear = _mat.FindPass("OBJCLEAR");
            bool ok = _passAmb >= 0 && _passSave >= 0 && _passClear >= 0;
            if (!ok && !_saidMissing)
            {
                _saidMissing = true;
                Plugin.MyLog.LogWarning("[TraceSix] The tracesix bundle lacks OBJAMB / OBJSAVE / OBJCLEAR: loot, bodies and hands keep the game's own light. Rebuild the bundle.");
            }
            return ok;
        }

        // ModeAmbient alone, or ModeRemove without it = OBJAMB (the ambient out; the ambient alone kept). ModeRemove with it =
        // OBJCLEAR (nothing kept, nothing read). ModeFollow = the light moved aside (less the ambient with ModeAmbient) for the
        // apply passes. ModeShine = OBJSAVE too, for its mark (with ModeRemove nothing but the mark). OBJAMB / OBJSAVE read a copy
        // of the light buffer (a subtraction in place could go below 0 in a float target). The stencil tests are in the passes.
        private static void Build(CamState c, int mode, int w, int h)
        {
            CommandBuffer cb = c.cb;
            cb.Clear();
            bool aside = (mode & (ModeFollow | ModeShine)) != 0;
            if (c.light != null && (!aside || c.light.width != w || c.light.height != h)) FreeLight(c);
            if ((mode & ModeRemove) != 0 && (mode & ModeAmbient) != 0 && (mode & ModeShine) == 0)
            {
                cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                cb.DrawProcedural(Matrix4x4.identity, _mat, _passClear, MeshTopology.Triangles, 3);
                return;
            }
            const RenderTextureFormat F = RenderTextureFormat.ARGBHalf;
            cb.GetTemporaryRT(IdSrc, w, h, 0, FilterMode.Point, F, RenderTextureReadWrite.Linear);
            cb.Blit(BuiltinRenderTextureType.CameraTarget, IdSrc);
            if (!aside)
            {
                cb.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                cb.DrawProcedural(Matrix4x4.identity, _mat, _passAmb, MeshTopology.Triangles, 3);
                cb.ReleaseTemporaryRT(IdSrc);
                return;
            }
            if (c.light == null)
            {
                c.light = new RenderTexture(w, h, 0, F, RenderTextureReadWrite.Linear)
                    { name = "TraceSix Object Light", filterMode = FilterMode.Point, hideFlags = HideFlags.DontSave };
                c.light.Create();
            }
            cb.SetRenderTarget(c.light);
            cb.ClearRenderTarget(false, true, Color.clear);
            cb.SetRenderTarget(GiMrt.Of(c.light, BuiltinRenderTextureType.CameraTarget), BuiltinRenderTextureType.CameraTarget);
            cb.DrawProcedural(Matrix4x4.identity, _mat, _passSave, MeshTopology.Triangles, 3);
            cb.SetGlobalTexture(IdLight, c.light);   // (read by the apply passes at AfterLighting)
            cb.ReleaseTemporaryRT(IdSrc);
        }

        private static string Says(int mode) =>
            ((mode & ModeAmbient) != 0 ? "Unity's ambient taken out of them" : "Unity's ambient left on them") + ", their own reflections " + Reflections(mode)
            + (GiConfig.ObjRefl.Value == ObjectReflectionsMode.Auto ? ((mode & ModeRemove) != 0 ? (GiRaid.NoSkyMap ? " (Auto: a map without a sky)" : " (Auto: ReflectSix reflects here)") : " (Auto: no ReflectSix reflections here)") : "");

        private static string Reflections(int mode) =>
            ((mode & ModeRemove) != 0 ? "taken off" : (mode & ModeFollow) != 0 ? "as bright as the light where they are" : "as the game draws them") + ((mode & ModeShine) != 0 ? ", their matte parts shine by the light around them" : "");

        // For "Log Surface Ahead": Unity's ambient as the game last set it, as the objects' shaders evaluate it (display numbers),
        // and what each camera does with their reflections.
        internal static void Describe(StringBuilder sb)
        {
            GiSkyAmbient.Pack(RenderSettings.ambientProbe, _sh);
            LightProbes probes = LightmapSettings.lightProbes;
            sb.Append("\n  Unity's ambient on loot, bodies and hands (").Append(RenderSettings.ambientMode).Append(", baked light probes ")
              .Append(probes != null ? probes.count : 0).Append("): facing up ").Append(Eval(Vector3.up)).Append(", sideways ").Append(Eval(Vector3.forward))
              .Append(", down ").Append(Eval(Vector3.down)).Append(GiConfig.ObjAmbientOff.Value ? " - taken out of them" : " - left on them")
              .Append(". The game's extra sky light on them:");
            DescribeHighlight(sb);
            sb.Append(GiConfig.ObjAmbientOff.Value ? " - taken out" : " - left on them").Append(". Their own reflections (").Append(GiConfig.ObjRefl.Value).Append("):");
            int cams = 0;
            foreach (KeyValuePair<Camera, CamState> kv in _cams)
            {
                if (kv.Key == null) continue;
                sb.Append(cams++ == 0 ? " '" : ", '").Append(kv.Key.name).Append("' ").Append(Reflections(kv.Value.mode));
            }
            if (cams == 0) sb.Append(" no camera lit yet");
            if (_r6Looked) sb.Append("; ReflectSix ").Append(_r6Enabled == null ? "not there" : _r6Enabled.Value ? "on" : "off");
            sb.Append('.');
        }

        private static string Eval(Vector3 n)
        {
            var a = new Vector4(n.x, n.y, n.z, 1f);
            var b = new Vector4(n.x * n.y, n.y * n.z, n.z * n.z, n.z * n.x);
            float c = n.x * n.x - n.y * n.y;
            var rgb = new float[3];
            for (int ch = 0; ch < 3; ch++)
            {
                float sh = Vector4.Dot(_sh[ch], a) + Vector4.Dot(_sh[3 + ch], b) + _sh[6][ch] * c;
                rgb[ch] = Mathf.Max(1.055f * Mathf.Pow(Mathf.Max(sh, 0f), 0.416667f) - 0.055f, 0f);
            }
            return "(" + rgb[0].ToString("F3") + ", " + rgb[1].ToString("F3") + ", " + rgb[2].ToString("F3") + ")";
        }
    }
}
