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
    // "Own Light Pass": TraceSix's copy of the game's deferred light pass (TraceSixLight.shader, decoded from the game's
    // Hidden/Internal-DeferredShadingEFT - the same math in all its variants) swapped in as Unity's deferred shading shader, the
    // step before ray-traced lamp visibility is multiplied into the lamps' direct light. On its own it must change nothing.
    // Also: the lamp census (what the game draws and how many shadow maps that takes) and the detail run's lamp-shadow switch.
    internal static class GiLightPass
    {
        private static readonly int IdMark = Shader.PropertyToID("_GiLightPassMark"), IdVisOn = Shader.PropertyToID("_GiLampVisOn");
        private static bool _visWarned;
        private static Shader _game;
        private static BuiltinShaderMode _gameMode;
        private static bool _gameRead, _on, _warned;

        public static bool Active => _on;
        // _GiLampVisOn as Tick set it this frame (GiRtScope sets it for its own picture and puts this back after)
        internal static float VisOn { get; private set; }

        // GiRtCamera: the lamps' rays back after a skip - their share is made before this frame's lighting
        internal static void ShareThisFrame()
        {
            if (!_on || !GiAssets.LightVis || VisOn > 0.5f) return;
            VisOn = 1f;
            Shader.SetGlobalFloat(IdVisOn, 1f);
        }

        // GiRaid.Update, every frame (menus too: the swap is the game's for every camera)
        public static void Tick()
        {
            // (the lamps' ray-traced shadows need the copy: it is where the share is laid into the lamps' light). Only while they can
            // run - not in VR, not without Ray Tracing / Ray-Traced Direct Lamp Shadows: the game's own pass there (the copy's cost
            // against it is not known; every lamp and the sun, each eye). Mark Own Light Pass keeps it, to see the copy.
            bool own = GiTest.LightPass == 1
                || GiTest.LightPass < 0 && (GiConfig.RtTest.Value && GiConfig.RtDirectLamps.Value && GiRt.PictureRays || GiConfig.LightPassMark.Value);
            bool want = own && GiConfig.Enabled.Value && GiAssets.Load() && GiAssets.Light != null;
            if (own && GiConfig.Enabled.Value && GiAssets.Light == null && !_warned)
            {
                _warned = true;
                Plugin.MyLog.LogWarning("[TraceSix] Ray-Traced Direct Lamp Shadows: the tracesix bundle has no copy of the light pass (it is older than this DLL). Rebuild the bundle; the game's own is used.");
            }
            if (want != _on) Swap(want);
            Shader.SetGlobalFloat(IdMark, _on && GiConfig.LightPassMark.Value ? 1f : 0f);
            // the share made last frame (GiRtCamera), laid into the lamps' light this frame
            VisOn = _on && GiAssets.LightVis && GiRt.LampVisFrame >= Time.frameCount - 1 ? 1f : 0f;
            Shader.SetGlobalFloat(IdVisOn, VisOn);
            if (_on && GiConfig.RtTest.Value && GiAssets.Light != null && !GiAssets.LightVis && !_visWarned)
            {
                _visWarned = true;
                Plugin.MyLog.LogWarning("[TraceSix] Ray-traced lamp shadows: the tracesix bundle's copy of the light pass is older than this DLL (no V2). Rebuild the bundle.");
            }
            LampsByRays();
        }

        // While the rays shadow the lamps (their share laid into the lamps' light): the game's shadow maps of the lamps the
        // rays know (GiLamps) off, and its fill lights (...GI) dark - but for one that is all that is lit of its lamp, or whose
        // lit lights fall well short of its reach (StandsIn, FillReach) or shine past what it lights (Spills):
        // the rays bounce the lamp's own light. A fill goes dark by a black cube cookie (zero light in the light pass and in
        // forward), not by switching it off: the game's lamp groups switch Lights on and off themselves, and its faders set
        // intensity. Taken over after a second of the share, given back half a second after it stops (and for SixBench's
        // no-lamp-shadows run). A slice of the lamps a frame, so what the game switches back is taken again.
        public static float TakeAfter = 1f, GiveBackAfter = 0.5f;
        public static int LampsPerFrame = 64;
        private static readonly Dictionary<Light, LightShadows> _lampShadows = new Dictionary<Light, LightShadows>();
        private static readonly Dictionary<Light, Texture> _fillCookies = new Dictionary<Light, Texture>();
        private static readonly HashSet<Light> _owned = new HashSet<Light>();   // every lamp the slice has reached (not IR)

        private static bool _raysOwn, _shareWas, _kept;
        // While the map's meshes are out of the game's shadows (GiSunWorld), the lamps keep the game's shadow maps: those then hold only
        // what the rays don't trace (your character with Trace Characters off, those past its reach, the grass), multiplied with the
        // rays' share in the light pass. False: the maps off whenever the rays shadow the lamps.
        public static bool CharacterLampShadows = true;
        private static float _shareSince, _shareSeen = -100f;
        private static int _lampAt;

        internal static bool RaysOwnLamps => _raysOwn;
        internal static bool IsDark(Texture cookie) => _darkCookie != null && cookie == _darkCookie;

        // A camera that traces no lamp rays of its own (the scope's, GiRtScope) while the rays own the lamps: the game's
        // shadow maps of the lamps taken back while it renders - on before it culls, off after it rendered. False: nothing given.
        internal static bool LendMaps()
        {
            if (!_raysOwn) return false;
            foreach (var kv in _lampShadows)
                if (kv.Key != null && kv.Key.shadows == LightShadows.None) kv.Key.shadows = kv.Value;
            return true;
        }

        internal static void EndLend()
        {
            if (!_raysOwn || _kept) return;   // (given back meanwhile: theirs again)
            foreach (var kv in _lampShadows)
                if (kv.Key != null) kv.Key.shadows = LightShadows.None;
        }

        private static void LampsByRays()
        {
            float now = Time.unscaledTime;
            // (frames the rays skipped, no lamp reaching the view, count: the lamps stay theirs, no game shadow map comes back)
            bool share = _on && GiAssets.LightVis && (GiRt.LampVisFrame >= Time.frameCount - 2 || GiRt.LampIdleFrame >= Time.frameCount - 2);
            if (share && !_shareWas) _shareSince = now;
            _shareWas = share;
            if (share) _shareSeen = now;
            bool want = _raysOwn ? now - _shareSeen < GiveBackAfter : share && now - _shareSince >= TakeAfter;
            if (!want)
            {
                if (_raysOwn) GiveLampsBack();
                return;
            }
            bool keep = CharacterLampShadows && GiSunWorld.MapAllOut;
            if (keep != _kept && _raysOwn)
            {
                if (keep) KeepLampMaps();
                else Plugin.LogDetail("[TraceSix] Ray-traced lamp shadows: the map is back in the game's shadows, the lamps' shadow maps off again.");
            }
            _kept = keep && _raysOwn;
            if (!_raysOwn)
            {
                _raysOwn = true;
                _kept = keep;
                if (keep) KeepLampMaps();
                _lampAt = 0;
                Plugin.LogDetail("[TraceSix] Ray-traced lamp shadows: the game's lamp shadow maps off, its fill lights beside a lit lamp that reaches as far dark.");
            }
            int count = GiLamps.LampCount;
            for (int k = 0; k < LampsPerFrame && k < count; k++)
            {
                if (_lampAt >= count) _lampAt = 0;
                Light l = GiLamps.LampLight(_lampAt++, out bool fill, out bool standsIn, out bool ir);
                if (l == null || ir) continue;
                _owned.Add(l);
                if (!_kept && l.shadows != LightShadows.None)
                {
                    if (!_lampShadows.ContainsKey(l)) _lampShadows[l] = l.shadows;
                    l.shadows = LightShadows.None;
                }
                if (!fill) continue;
                bool dark = _fillCookies.TryGetValue(l, out Texture was);
                if (!standsIn)
                {
                    if (l.cookie == DarkCookie) continue;
                    _fillCookies[l] = l.cookie;   // (anew when the game changed the cookie meanwhile)
                    l.cookie = DarkCookie;
                }
                else if (dark)
                {
                    if (l.cookie == DarkCookie) l.cookie = was;
                    _fillCookies.Remove(l);
                }
            }
        }

#if SPT41
        private static Cubemap _darkCookie;
        private static Cubemap DarkCookie
        {
            get
            {
                if (_darkCookie != null) return _darkCookie;
                _darkCookie = new Cubemap(1, TextureFormat.RGBA32, false) { name = "TraceSix fill light off", hideFlags = HideFlags.DontSave };
                for (int f = 0; f < 6; f++) _darkCookie.SetPixel((CubemapFace)f, 0, 0, Color.clear);
                _darkCookie.Apply(false, true);
                return _darkCookie;
            }
        }
#else
        private static RenderTexture _darkCookie;
        private static RenderTexture DarkCookie
        {
            get
            {
                if (_darkCookie != null && _darkCookie.IsCreated()) return _darkCookie;
                if (_darkCookie == null)
                    _darkCookie = new RenderTexture(1, 1, 0, RenderTextureFormat.ARGB32) { name = "TraceSix fill light off", dimension = TextureDimension.Cube, hideFlags = HideFlags.DontSave };
                _darkCookie.Create();
                var clear = new CommandBuffer();
                for (int face = 0; face < 6; face++)
                {
                    clear.SetRenderTarget(new RenderTargetIdentifier(_darkCookie, 0, (CubemapFace)face, 0));
                    clear.ClearRenderTarget(false, true, Color.clear);
                }
                Graphics.ExecuteCommandBuffer(clear);
                clear.Dispose();
                return _darkCookie;
            }
        }
#endif

        // GiLampFaderPatch: the game's lamp fader (CullingLightObject.UpdateCullingObject) turns a lamp's shadow map back on as the
        // camera moves within its shadow fade distance (12 - 17 m by default). A lamp the rays own goes back to none at once, not at
        // its turn in the slice: the game's VolumetricLight draws a lamp with a shadow map inside that map's pass (LightEvent.
        // AfterShadowMap) and one without on its own, and switching between the two every few frames flickered its light cone.
        internal static void FaderSetShadows(Light l)
        {
            if (!_raysOwn || _kept || l == null || l.shadows == LightShadows.None || !_owned.Contains(l)) return;
            if (!_lampShadows.ContainsKey(l)) _lampShadows[l] = l.shadows;
            l.shadows = LightShadows.None;
        }

        // The lamps' shadow maps the slice took, back (the game's fader turns them on and off by distance from here on)
        private static void KeepLampMaps()
        {
            int shadows = 0;
            foreach (var kv in _lampShadows)
                if (kv.Key != null && kv.Key.shadows == LightShadows.None) { kv.Key.shadows = kv.Value; shadows++; }
            _lampShadows.Clear();
            Plugin.LogDetail("[TraceSix] Ray-traced lamp shadows: the map is out of the game's shadows, so the lamps keep their shadow maps for what "
                + "the rays don't trace (" + shadows + " given back).");
        }

        // Every lamp the way it was - if nothing else has changed it since.
        private static void GiveLampsBack()
        {
            _raysOwn = false;
            _kept = false;
            int shadows = 0, fills = 0;
            foreach (var kv in _lampShadows)
                if (kv.Key != null && kv.Key.shadows == LightShadows.None) { kv.Key.shadows = kv.Value; shadows++; }
            foreach (var kv in _fillCookies)
                if (kv.Key != null && kv.Key.cookie == _darkCookie) { kv.Key.cookie = kv.Value; fills++; }
            _lampShadows.Clear();
            _fillCookies.Clear();
            _owned.Clear();
            Plugin.LogDetail("[TraceSix] Ray-traced lamp shadows stopped: " + shadows + " lamp shadow map(s) and " + fills + " fill light(s) given back to the game.");
        }

        private static void Swap(bool own)
        {
            if (!_gameRead)
            {
                _gameRead = true;
                _game = GraphicsSettings.GetCustomShader(BuiltinShaderType.DeferredShading);
                _gameMode = GraphicsSettings.GetShaderMode(BuiltinShaderType.DeferredShading);
                Plugin.LogDetail("[TraceSix] The game's deferred light pass: '" + (_game != null ? _game.name : "none") + "' (" + _gameMode + ").");
            }
            if (own)
            {
                GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, BuiltinShaderMode.UseCustom);
                GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, GiAssets.Light);
            }
            else
            {
                GraphicsSettings.SetCustomShader(BuiltinShaderType.DeferredShading, _game);
                GraphicsSettings.SetShaderMode(BuiltinShaderType.DeferredShading, _gameMode);
            }
            _on = own;
            Plugin.LogDetail("[TraceSix] Light pass: " + (own ? "the lamps and the sun are drawn by TraceSix's copy of the game's light pass (Ray-Traced Direct Lamp Shadows)." : "the game's own draws them."));
        }

        // "Log Lamp Census": the lamps of the map, and the ones the game draws for this camera right now - lit (its fade by
        // distance leaves the far ones at 0) and touching the view - by kind, with how many render a shadow map (a point
        // light's is the scene drawn six times, a spot's once) and how many have a cookie.
        public static void Census(Camera cam)
        {
            if (cam == null) return;
            Plane[] frustum = GiUnity.Planes(cam);
            Vector3 eye = cam.transform.position;
            int[] all = new int[2], allShadow = new int[2], allCookie = new int[2];
            int[] drawn = new int[2], drawnShadow = new int[2], drawnSoft = new int[2], drawnCookie = new int[2], drawnInside = new int[2];
            int ir = 0, directional = 0;
            var near = new List<KeyValuePair<float, string>>();
            foreach (Light l in GiUnity.FindInScenes<Light>())
            {
                if (l == null) continue;
                if (l.type == LightType.Directional) { if (l.isActiveAndEnabled && l.intensity > 0f) directional++; continue; }
                if (l.type != LightType.Point && l.type != LightType.Spot) continue;
                int k = l.type == LightType.Spot ? 1 : 0;
                all[k]++;
                if (l.shadows != LightShadows.None) allShadow[k]++;
                if (l.cookie != null) allCookie[k]++;
                if (!l.isActiveAndEnabled || l.intensity <= 0.01f) continue;
                Color c = l.color;
                if (c.r > 0f && c.g <= 0f && c.b <= 0f) { ir++; continue; }   // the game's infrared lights (night vision only)
                var b = new Bounds(l.transform.position, Vector3.one * (2f * l.range));
                if (!GeometryUtility.TestPlanesAABB(frustum, b)) continue;
                drawn[k]++;
                float d = Vector3.Distance(eye, l.transform.position);
                if (d < l.range) drawnInside[k]++;
                if (l.cookie != null) drawnCookie[k]++;
                if (l.shadows != LightShadows.None)
                {
                    drawnShadow[k]++;
                    if (l.shadows == LightShadows.Soft) drawnSoft[k]++;
                    near.Add(new KeyValuePair<float, string>(d, "'" + l.name + "' (" + l.type + ", " + d.ToString("F1") + " m, range " + l.range.ToString("F1")
                        + ", " + l.shadows + ", resolution " + (l.shadowCustomResolution > 0 ? l.shadowCustomResolution.ToString() : l.shadowResolution.ToString()) + ")"));
                }
            }
            near.Sort((a, b2) => a.Key.CompareTo(b2.Key));
            var sb = new System.Text.StringBuilder();
            sb.Append("[TraceSix] Lamp census: in the map ").Append(all[0]).Append(" point lights (").Append(allShadow[0]).Append(" with shadows, ").Append(allCookie[0])
              .Append(" with a cookie) and ").Append(all[1]).Append(" spot lights (").Append(allShadow[1]).Append(" with shadows, ").Append(allCookie[1]).Append(" with a cookie). ")
              .Append("Drawn for this view now (lit and touching the view): ").Append(drawn[0]).Append(" point (").Append(drawnShadow[0]).Append(" with a shadow map, ")
              .Append(drawnSoft[0]).Append(" soft; ").Append(drawnCookie[0]).Append(" with a cookie; ").Append(drawnInside[0]).Append(" with you inside their range) and ")
              .Append(drawn[1]).Append(" spot (").Append(drawnShadow[1]).Append(" with a shadow map, ").Append(drawnSoft[1]).Append(" soft; ").Append(drawnCookie[1])
              .Append(" with a cookie; ").Append(drawnInside[1]).Append(" with you inside their range) - shadow-map renders of the scene this frame: about ")
              .Append(drawnShadow[0] * 6 + drawnShadow[1]).Append(" (a point light's six faces, a spot's one). ").Append(directional).Append(" sun / moon light(s); ")
              .Append(ir).Append(" infrared lights left out (night vision only). TraceSix's copy of the light pass: ").Append(_on ? "in use" : "off").Append(".");
            Plugin.MyLog.LogInfo(sb.ToString());
            for (int i = 0; i < near.Count && i < 12; i++) Plugin.MyLog.LogInfo("[TraceSix]   shadowed lamp drawn now: " + near[i].Value);
        }
    }
}
