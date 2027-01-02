// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using UnityEngine;

namespace TraceSix.Source
{
    // The map's lamps, for the light volumes' rays: where a ray ends on a surface, that surface is also lit by
    // the lamps in reach of it (TraceSixProbes: LampLight), so their light bounces as the sun's does.
    // The reference (Yudintsev 2019) gets lamps into the voxel scene by lighting G-buffer samples with the
    // engine's own light list. A mod has the lit frame, not that list - and the frame carries the sun, the
    // highlights and only what is on screen. So the list is kept here, and what a lamp reaches is tested through
    // the voxels: the game's lamps cast no shadows (3 of ~610 on Customs).
    // No scanning after the raid has loaded (a weapon's lights are announced: GiWeaponSpawnPatch). Reading a light is an
    // engine call, so every light's values are cached and a slice of the map's lights is re-read each frame
    // (FogSix's cost model: 6,862 lights on Streets). The picture does not wait on this: the light volumes take
    // far longer to settle anyway.
    internal static partial class GiLamps
    {
        public const int Max = 64;                 // the lamps the traced lamp shadows know: the D3D12 side's list (kMaxLamps)
        private const int Slots = 128;             // the shader's arrays (LAMPS): those, then more that are bounced only
        private const int GroupOf = 8;             // (LAMPGROUP)
        // Lights re-read per frame. At 64 the lamp tick took 0.09 ms of main-thread time a frame; a lamp that is switched changes the light volumes
        // over many seconds anyway, so a few seconds until it is noticed costs nothing.
        private const int ReadPerFrame = 16;
        private const float MovedSq = 0.25f;       // a light seen more than 0.5 m from where it was is not a lamp

        private sealed class Lamp
        {
            public Light light;
            public CullingLightObject fader;       // the game's CullingLightObject on it, if any
            public float fadeFrom, fadeTo;         // the camera distances it fades the lamp between (0 = it doesn't)
            public float share;                    // of its light, while on the list in use (ListFade)
            public bool spot, on, enabled, moves, gone, read;
            public bool rtLit;                     // a moving light: lit as PickMoving last saw it ("Instant Light Switches")
            public bool ir;                        // an infrared light (the game's IkLight): there only through night vision
            public Vector3 pos, fwd;
            public float range, cosHalf, power;    // power = its intensity, not faded by distance
            public float start;                    // a spot's: how far along its axis its light starts (StartOf; a moving one's: Front)
            public bool fronted;                   // a moving spot's start has been measured
            public Vector3 shift;                  // a point light's: from inside a wall or a prop out of it (GiBuriedLamps)
            public Color col;                      // colour x intensity, as the game's light pass takes it
            public Vector3 up;                     // a spot's, for its cookie
            public Texture2D cookie;               // a spot's (the game's light pass shapes its beam by the alpha)
            public GiLampMasks.Mask mask;          // a point light's cube cookie, null = none
            public Quaternion turn;                // ..., which way the cube is turned
            public bool fill;                      // by its name the artists' stand-in for bounced light (IsFill)
            public Lamp[] mates;                   // a fill light's: the other lights of its lamp (same parent), the real ones
            public bool spill;                     // a fill that lights what its lamp's beam leaves out (Spills)
            public bool own;                       // a lone fill that is a glowing surface's own light (GiEmission): lit and bounced like a lamp
            public bool cellsOn;                   // on or off as the light cells last learned it (Switched)
            public float flipAt;                   // when it was first seen the other way (0 = not)
            public string name;                    // (for the log: a destroyed Light has none to ask)
            public bool saidOff;                   // its LampController switched it off (Announced): off whatever the Light says
            public Shape shape;                    // a spot's: the tube or flat panel it stands in (GiLampShapes), null = none
            public Lamp host;                      // a point light's: the lamp lit by its shape that it only helps (Helpers), null = none
            public float hotUntil;                 // read every frame until then (Announced: it is fading in)
            public bool flickers;                  // its brightness changes from read to read: read every frame (Flickers)
            public float rawWas, readAt, steadyAt; // its brightness as last read, when, and when it last changed
        }

        // A fill light is bounced (Bounce Fill Lights off) only while it is all that is lit of its lamp: the game
        // switches some lamps' real lights off (Customs in the morning: 'Plafond_lamp_05_source_on'
        // - its MainSpot and Cookie objects inactive, only the PointGI on) and the glow the player sees around the
        // bulb is then the fill's alone; skipped, the lamp bounced nothing. Next to a lit real light it stays out
        // (that light's bounce is worked out here; the fill stands for the same light). A fill with no other
        // light beside it (a stand-in placed on its own) stays out too - unless it is what a glowing surface lights
        // its surroundings with (own: Interchange's 'tRendGI' under a storefront's purple ceiling).
        // GiLightPass while the rays own the lamps: lamp i's light (null: gone), and whether it is the game's fill light,
        // all that is lit of its lamp now, an infrared one
        internal static int LampCount => _all.Count;
        internal static Light LampLight(int i, out bool fill, out bool standsIn, out bool ir)
        {
            Lamp k = _all[i];
            fill = k.fill;
            standsIn = k.fill && StandsIn(k);
            ir = k.ir;
            return k.gone ? null : k.light;
        }

        // While the rays own the lamps, a fill also stands in when no lit real light of its lamp reaches FillReach of
        // its range: some of the game's wall lamps pair a short cookie light at the cage with a fill that lights the room -
        // that fill is the lamp's light, not a bounce. 0 = any lit mate darkens the fill.
        public static float FillReach = 0.75f;
        private static bool StandsIn(Lamp k)
        {
            if (k.own) return true;
            if (k.mates == null || k.mates.Length == 0) return false;
            if (k.spill && GiLightPass.RaysOwnLamps) return true;
            float reach = GiLightPass.RaysOwnLamps ? k.range * FillReach : 0f;
            foreach (Lamp m in k.mates) if (m.on && !m.gone && m.range >= reach) return false;
            return true;
        }

        // A floodlight on the ground, a lamp aimed at a wall: the fill in front of it is the light it throws beside its beam, on the
        // floor before it. It stays lit, shadowed and bounced like any lamp, where the beams of its lamp that would darken it reach
        // less than SpillShare of what lies below it (a ceiling lamp's reach all of it).
        public static float SpillShare = 0.5f;
        private const int SpillPoints = 48;
        private struct Beam { public Vector3 at, way; public float range, cos; }
        private static readonly List<Beam> _spillBy = new List<Beam>();
        private static bool Spills(Lamp k)
        {
            if (k.light == null || k.mates == null) return false;
            float reach = k.light.range, half = 0.5f * reach;
            _spillBy.Clear();
            foreach (Lamp m in k.mates)
            {
                if (m.light == null || m.light.range < reach * FillReach) continue;
                Transform s = m.light.transform;
                _spillBy.Add(new Beam { at = s.position, way = s.forward, range = m.light.range, cos = m.spot ? Mathf.Cos(0.5f * m.light.spotAngle * Mathf.Deg2Rad) : -2f });
            }
            if (_spillBy.Count == 0) return false;
            Vector3 at = k.light.transform.position;
            int reached = 0;
            for (int i = 0; i < SpillPoints; i++)
            {
                float down = 0.2f + 0.8f * (i + 0.5f) / SpillPoints, turn = i * 2.399963f, side = Mathf.Sqrt(1f - down * down);
                Vector3 p = at + half * new Vector3(side * Mathf.Cos(turn), -down, side * Mathf.Sin(turn));
                foreach (Beam b in _spillBy)
                {
                    Vector3 to = p - b.at;
                    float far = to.magnitude;
                    if (far > b.range || Vector3.Dot(to, b.way) < b.cos * far) continue;
                    reached++;
                    break;
                }
            }
            return reached < SpillShare * SpillPoints;
        }

        // The game's lamps come in pairs or threes: the lamp's real light ('MainSpot', 'Cookie': a spot with a
        // cookie) and a shadowless point light named ...GI ('BaseGI', 'PointGI', 'GI', '..._source_GI') that
        // stands for what the lamp would bounce around the room (read on Customs). Counted as a lamp
        // here, that stand-in is bounced a second time on top of the bounce this mod works out.
        private static readonly System.Text.RegularExpressions.Regex FillName = new System.Text.RegularExpressions.Regex("(?<![A-Z])GI(?![A-Za-z])");
        private static bool IsFill(Light l) => l.type == LightType.Point && FillName.IsMatch(l.name);

        // The spots' cookies for the shader: one slice each of a small array, copied in the first time a lamp
        // with that cookie is in use (they are compressed, single-channel or not readable: the GPU converts).
        private const int CookieSize = 64, CookieSlices = 48;
        private static Texture2DArray _cookies;
        private static readonly Dictionary<int, int> _cookieSlice = new Dictionary<int, int>();
        private static bool _cookiesFull, _cookiesFailed;
        private static readonly Vector4[] _up = new Vector4[Slots];
        private static readonly int IdUp = Shader.PropertyToID("_GiLampUp"), IdCookies = Shader.PropertyToID("_GiLampCookies");

        // The slice a cookie is in, -1 = none (no room left, or the copy failed: the lamp is taken as a plain cone).
        private static int CookieSlice(Texture2D cookie)
        {
            if (cookie == null || _cookiesFailed) return -1;
            if (_cookieSlice.TryGetValue(cookie.GetInstanceID(), out int slice)) return slice;
            if (_cookies == null)
            {
                _cookies = new Texture2DArray(CookieSize, CookieSize, CookieSlices, TextureFormat.RGBA32, false, true)
                    { name = "TraceSix Lamp Cookies", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
                Shader.SetGlobalTexture(IdCookies, _cookies);
            }
            slice = _cookieSlice.Count;
            if (slice >= CookieSlices)
            {
                if (!_cookiesFull) Plugin.MyLog.LogWarning("[TraceSix] Lamps: more than " + CookieSlices + " different cookies among the lamps in use; the rest are taken as plain cones.");
                _cookiesFull = true;
                return -1;
            }
            bool ok;
            try { ok = GiUnity.Convert(cookie, 0, _cookies, slice); }
            catch (System.Exception) { ok = false; }
            if (!ok)
            {
                _cookiesFailed = true;
                Plugin.MyLog.LogWarning("[TraceSix] Lamps: a cookie ('" + cookie.name + "', " + cookie.graphicsFormat + ") could not be copied for the shader; spots are taken as plain cones.");
                return -1;
            }
            _cookieSlice[cookie.GetInstanceID()] = slice;
            return slice;
        }

        private static readonly List<Lamp> _all = new List<Lamp>();
        private static readonly Vector4[] _pos = new Vector4[Slots];   // xyz = where, w = 1 / range^2
        private static readonly Vector4[] _col = new Vector4[Slots];
        private static readonly Vector4[] _dir = new Vector4[Slots];   // spot: axis, cos of half its angle; point: w = -2
        // The still lamps that count most (Weight) take the first MaxStill slots; the next MaxFlash are kept for the moving
        // lights the ray tracing lights with (CopyLamps) - left out of _GiLampCount, so the light volumes never take them in.
        // The still lamps after the first MaxStill come behind those (_GiLampMore).
        private const int MaxStill = Max - MaxFlash, MaxBest = Slots - MaxFlash;
        private static readonly Lamp[] _best = new Lamp[MaxBest];
        private static readonly float[] _bestKey = new float[MaxBest];
        private static int _more;                  // of _best, past the first _count
        private static int _cursor, _count, _logged, _loggedCount = -1;

        // GiRt (Ray-Traced Lamp Shadows): the lamps in use as the shader has them, 16 floats each (_GiLampPos,
        // _GiLampDir, _GiLampCol, _GiLampUp), for the D3D12 side to pick from. Returns how many.
        // After the still ones: the lit moving spots nearest the camera (a flashlight on a gun, other players'),
        // as they are this frame - written into the shader's arrays at the same places too (RTSHADE's LampAt reads the
        // lamp the D3D12 side picked by its index), but not counted in _GiLampCount.
        internal static int CopyLamps(float[] dst, Vector3 cam)
        {
            int n = Mathf.Min(_count, MaxStill);
            int m = PickMoving(cam);
            Renumber(n, m);
            // your own weapon light's place in the list + 1 (0 none): its shadows' history is carried by the gun's motion
            int own = 0;
            Transform held = m > 0 ? GiRtDynamic.OwnHeld() : null;
            if (held != null)
                for (int j = 0; j < m && own == 0; j++)
                    if (_rtMove[j].light != null && _rtMove[j].light.transform.IsChildOf(held)) own = n + j + 1;
            Shader.SetGlobalFloat(IdOwnLamp, own);
            for (int j = 0; j < m; j++)
            {
                Lamp k = _rtMove[j];
                int i = n + j;
                _pos[i] = new Vector4(k.pos.x, k.pos.y, k.pos.z, 1f / (k.range * k.range));
                _col[i] = new Vector4(k.col.r, k.col.g, k.col.b, k.start);
                _dir[i] = new Vector4(k.fwd.x, k.fwd.y, k.fwd.z, k.cosHalf);
                int slice = CookieSlice(k.cookie);
                _up[i] = slice < 0 ? Vector4.zero : new Vector4(k.up.x, k.up.y, k.up.z, InAlpha(k.cookie) ? slice + 1 : -(slice + 1));
            }
            if (m > 0 || _rtMoveShown > 0)
            {
                GiUnity.SetGlobals(IdPos, _pos);
                GiUnity.SetGlobals(IdCol, _col);
                GiUnity.SetGlobals(IdDir, _dir);
                GiUnity.SetGlobals(IdUp, _up);
            }
            _rtMoveShown = m;
            ShowTraced(n, m);
            for (int i = 0; i < n + m; i++)
            {
                Vector4 p = _pos[i], d = _dir[i], c = _col[i], u = _up[i];
                int o = i * 16;
                dst[o] = p.x; dst[o + 1] = p.y; dst[o + 2] = p.z; dst[o + 3] = p.w;
                dst[o + 4] = d.x; dst[o + 5] = d.y; dst[o + 6] = d.z; dst[o + 7] = d.w;
                dst[o + 8] = c.x; dst[o + 9] = c.y; dst[o + 10] = c.z; dst[o + 11] = c.w;
                dst[o + 12] = u.x; dst[o + 13] = u.y; dst[o + 14] = u.z; dst[o + 15] = u.w;
            }
            if (m > _rtMoveLogged)
            {
                _rtMoveLogged = m;
                Plugin.LogDetail("[TraceSix] Ray tracing: " + m + " moving light" + (m == 1 ? "" : "s") + " lit by the traced rays now (room for " + MaxFlash
                    + "); the nearest '" + _rtMove[0].light.name + "' " + (_rtMove[0].pos - cam).magnitude.ToString("F1") + " m from the camera.");
            }
            return n + m;
        }

        // TraceSixLight (_GiLampTraced): which of the game's Lights are in that list, by their own place and range as they are
        // now (a lamp taken out of a wall is listed elsewhere: GiBuriedLamps). The light pass lays the rays' share into these
        // alone; the lamps past the list are drawn as the game draws them.
        private static readonly Vector4[] _traced = new Vector4[Max];
        private static readonly int IdTraced = Shader.PropertyToID("_GiLampTraced"), IdTracedOn = Shader.PropertyToID("_GiLampTracedOn");

        private static void ShowTraced(int still, int moving)
        {
            for (int i = 0; i < Max; i++)
            {
                Light l = i < still ? _best[i].light : i < still + moving ? _rtMove[i - still].light : null;
                if (l == null) { _traced[i] = Vector4.zero; continue; }
                Vector3 p = l.transform.position;
                _traced[i] = new Vector4(p.x, p.y, p.z, 1f / Mathf.Max(l.range * l.range, 1e-4f));
            }
            GiUnity.SetGlobals(IdTraced, _traced);
            Shader.SetGlobalFloat(IdTracedOn, 1f);
        }

        // The list the shaders hold now (the still lamps, then the moving ones CopyLamps last placed - a slot the still
        // lamps' pick has cleared since gives no light) into dst as CopyLamps packs it, for a camera that traces lamp rays of its own
        // (GiRtScope): the D3D12 side's lamp numbers then match its shaders'. The count.
        internal static int PackShown(float[] dst)
        {
            int count = Mathf.Min(Mathf.Min(_count, MaxStill) + _rtMoveShown, Max);
            for (int i = 0; i < count; i++)
            {
                Vector4 p = _pos[i], d = _dir[i], c = _col[i], u = _up[i];
                int o = i * 16;
                dst[o] = p.x; dst[o + 1] = p.y; dst[o + 2] = p.z; dst[o + 3] = p.w;
                dst[o + 4] = d.x; dst[o + 5] = d.y; dst[o + 6] = d.z; dst[o + 7] = d.w;
                dst[o + 8] = c.x; dst[o + 9] = c.y; dst[o + 10] = c.z; dst[o + 11] = c.w;
                dst[o + 12] = u.x; dst[o + 13] = u.y; dst[o + 14] = u.z; dst[o + 15] = u.w;
            }
            return count;
        }

        // "Reuse Lamp Choices" (ReSTIR DI): last frame's list slot of each lamp -> this frame's (-1 gone). The still lamps
        // are re-picked and re-sorted every half second, the moving ones every frame, so a reservoir's lamp index from last frame
        // must be renumbered before it is reused (TraceSixProbes RTLAMPRIS, _GiLampRemap). By the lamp itself, not its place.
        private static readonly Lamp[] _slotNow = new Lamp[Max], _slotBefore = new Lamp[Max];
        internal static readonly float[] Remap = new float[Max];

        private static void Renumber(int n, int m)
        {
            for (int i = 0; i < Max; i++)
            {
                _slotBefore[i] = _slotNow[i];
                _slotNow[i] = i < n ? _best[i] : i < n + m ? _rtMove[i - n] : null;
            }
            for (int i = 0; i < Max; i++)
            {
                Remap[i] = -1f;
                Lamp k = _slotBefore[i];
                if (k == null) continue;
                for (int j = 0; j < n + m; j++)
                    if (ReferenceEquals(_slotNow[j], k)) { Remap[i] = j; break; }
            }
        }

        // "Instant Light Switches": the lights that switched on or off a moment ago - a lamp's LampController (Announced)
        // or a flashlight (PickMoving) - for the ray-traced light round them (GiRt -> _GiRtSwitch): xyz = where, w = how far its
        // light reaches (its range x 1.25 + 1 m: the bounce carries a little past it). Kept for SwitchOff / SwitchOn seconds (a
        // lamp switched on fades in), four at a time (a new one takes the free or the oldest slot).
        private const float SwitchOff = 0.25f, SwitchOn = 0.5f;
        private static readonly Vector4[] _switch = new Vector4[4], _switchNow = new Vector4[4];
        private static readonly float[] _switchUntil = new float[4];
        private static void NoteSwitch(Vector3 at, float range, float keep)
        {
            int slot = 0;
            for (int i = 1; i < 4; i++) if (_switchUntil[i] < _switchUntil[slot]) slot = i;
            _switch[slot] = new Vector4(at.x, at.y, at.z, range * 1.25f + 1f);
            _switchUntil[slot] = Time.unscaledTime + keep;
        }
        // A flashlight that switches counts when it is your own, or it or what it shines on can be seen from here: not a bot's on
        // another floor or behind a wall (bots switch theirs often, and their range takes in the whole place).
        private static int _solid = -1, _sightLogged;
        private static bool InSight(Light l, Vector3 cp, float distSq)
        {
            if (distSq < 4f) return true;
            if (_solid == -1)
            {
                _solid = 0;
                foreach (string name in new[] { "HighPolyCollider", "Terrain" })
                {
                    int layer = LayerMask.NameToLayer(name);
                    if (layer >= 0) _solid |= 1 << layer;
                }
            }
            Vector3 p = l.transform.position, f = l.transform.forward;
            Vector3 lit = Physics.Raycast(p, f, out RaycastHit hit, l.range, _solid, QueryTriggerInteraction.Ignore) ? hit.point + hit.normal * 0.1f : p + f * l.range;
            bool seen = !Physics.Linecast(cp, p, _solid, QueryTriggerInteraction.Ignore) || !Physics.Linecast(cp, lit, _solid, QueryTriggerInteraction.Ignore);
            if (_sightLogged < 20 && GiConfig.DebugLog.Value)
            {
                _sightLogged++;
                Plugin.LogDetail("[TraceSix] A flashlight went " + (l.isActiveAndEnabled ? "on" : "off") + ": '" + l.name + "' " + Mathf.Sqrt(distSq).ToString("F0")
                    + " m away, " + (seen ? "in sight." : "out of sight: the light here is not started over."));
            }
            return seen;
        }
        internal static Vector4[] SwitchesNow(bool on)
        {
            float now = Time.unscaledTime;
            for (int i = 0; i < 4; i++) _switchNow[i] = on && _switchUntil[i] > now ? _switch[i] : Vector4.zero;
            return _switchNow;
        }

        // The lit moving spots nearest the camera, read now (the same as Flash takes, whatever Moving Lights says).
        private static readonly Lamp[] _rtMove = new Lamp[MaxFlash];
        private static readonly float[] _rtMoveKey = new float[MaxFlash];
        private static int _rtMoveShown, _rtMoveLogged;
        // GiRtCamera: whether a lit lamp the rays shadow (the still ones in use, a lit moving spot within FlashReach) reaches into
        // the view - its reach + margin crossing every plane.
        internal static bool AnyReaching(Plane[] planes, Vector3 cp, float margin)
        {
            if (!_collected) return false;
            int n = Mathf.Min(_count, MaxStill);
            for (int i = 0; i < n; i++)
            {
                Lamp k = _best[i];
                if (k != null && !k.gone && k.on && Reaches(planes, k.pos, k.range + margin)) return true;
            }
            for (int i = 0; i < _moving.Count; i++)
            {
                Lamp k = _moving[i];
                Light l = k.light;
                if (l == null || !k.spot || !l.isActiveAndEnabled || k.ir && l.intensity <= 0.01f) continue;
                Vector3 p = l.transform.position;
                if ((p - cp).sqrMagnitude <= FlashReach * FlashReach && Reaches(planes, p, l.range + margin)) return true;
            }
            return false;
        }

        private static bool Reaches(Plane[] planes, Vector3 p, float r)
        {
            for (int j = 0; j < planes.Length; j++) if (planes[j].GetDistanceToPoint(p) < -r) return false;
            return true;
        }

        private static int PickMoving(Vector3 cp)
        {
            if (!_collected) return 0;
            RegisterAgain();
            int n = 0;
            for (int i = _moving.Count - 1; i >= 0; i--)
            {
                Lamp k = _moving[i];
                Light l = k.light;
                if (l == null) { k.gone = true; k.on = false; _moving.RemoveAt(i); continue; }
                bool litNow = k.spot && l.isActiveAndEnabled && !(k.ir && l.intensity <= 0.01f);
                float key = (l.transform.position - cp).sqrMagnitude;
                // "Instant Light Switches": switched on or off since the last frame, within its own reach of the camera
                if (litNow != k.rtLit)
                {
                    k.rtLit = litNow;
                    float reach = l.range * 1.25f + 1f;
                    if (key < reach * reach && InSight(l, cp, key)) NoteSwitch(l.transform.position, l.range, SwitchOff);
                }
                if (!litNow) continue;
                if (key > FlashReach * FlashReach || (n == MaxFlash && key >= _rtMoveKey[MaxFlash - 1])) continue;
                int at = n < MaxFlash ? n++ : MaxFlash - 1;
                while (at > 0 && _rtMoveKey[at - 1] > key) { _rtMoveKey[at] = _rtMoveKey[at - 1]; _rtMove[at] = _rtMove[at - 1]; at--; }
                _rtMoveKey[at] = key;
                _rtMove[at] = k;
            }
            int lit = 0;
            for (int i = 0; i < n; i++)
            {
                Lamp k = _rtMove[i];
                Read(k);
                if (!k.on) continue;
                if (!k.fronted) { k.fronted = true; k.start = Front(k); }
                _rtMove[lit++] = k;
            }
            return lit;
        }

        // Weapons registered a moment ago, looked at again (RegisterWeapon).
        private static void RegisterAgain()
        {
            for (int i = _again.Count - 1; i >= 0; i--)
            {
                if (Time.unscaledTime < _again[i].Value) continue;
                if (_again[i].Key != null) Register(_again[i].Key);
                _again.RemoveAt(i);
            }
        }
        private static float _pickAt, _logAt;
        private static Vector3 _pickPos;

        // The lights that move (a weapon's or a helmet's flashlight): not for the light volumes, which follow a
        // change over a minute. The lit spots among them nearest the camera are read every frame and their
        // first bounce is worked out on its own (TraceSixProbes: FlashLight).
        public const int MaxFlash = 4;             // the shader's FLASH_LIGHTS
        private const float FlashReach = 80f;      // how far from the camera such a light is still followed
        private static readonly List<Lamp> _moving = new List<Lamp>();
        private static readonly Dictionary<int, Lamp> _byLight = new Dictionary<int, Lamp>();
        private static readonly List<Light> _found = new List<Light>();
        private static readonly List<KeyValuePair<Transform, float>> _again = new List<KeyValuePair<Transform, float>>();
        private static readonly Lamp[] _flash = new Lamp[MaxFlash];
        private static readonly float[] _flashKey = new float[MaxFlash];
        private static readonly Vector4[] _fPos = new Vector4[MaxFlash], _fCol = new Vector4[MaxFlash], _fDir = new Vector4[MaxFlash], _fUp = new Vector4[MaxFlash];
        private static int _flashCount, _flashLogged = -1;
        private static bool _collected;

        // The game fades every lamp by the camera's distance to it and puts it out beyond that (CullingLightObject:
        // Light.intensity = the lamp's own x a fade, 0 past its fade distance, 50 - 80 m unless set otherwise).
        // Read here, that faded value makes a lamp's bounce grow as the player walks up to it, and whole
        // groups come on at once. What the lamp IS: its own intensity (getMaxIntensityFinal) x what its
        // switch and flicker make of it (IntensityMultiplier), lit while IsLightEnabled and its Light component
        // is enabled - whatever the distance (the fade is by intensity; it never disables the Light).
        // An infrared light stays enabled; its IkLight sets Light.intensity as each camera is about to cull, to 0
        // unless that camera's night vision is on. So for these the intensity of the moment is the switch (Moves).

        private static readonly int IdPos = Shader.PropertyToID("_GiLampPos");
        private static readonly int IdOwnLamp = Shader.PropertyToID("_GiRtOwnLamp");
        private static readonly int IdCol = Shader.PropertyToID("_GiLampCol");
        private static readonly int IdDir = Shader.PropertyToID("_GiLampDir");
        private static readonly int IdCount = Shader.PropertyToID("_GiLampCount"), IdMore = Shader.PropertyToID("_GiLampMore"), IdGroup = Shader.PropertyToID("_GiLampGroup");
        private static readonly int IdFlashPos = Shader.PropertyToID("_GiFlashPos"), IdFlashCol = Shader.PropertyToID("_GiFlashCol"),
            IdFlashDir = Shader.PropertyToID("_GiFlashDir"), IdFlashUp = Shader.PropertyToID("_GiFlashUp"), IdFlashCount = Shader.PropertyToID("_GiFlashCount");
        private static readonly int[] IdFlashCookie = { Shader.PropertyToID("_GiFlashCookie0"), Shader.PropertyToID("_GiFlashCookie1"),
            Shader.PropertyToID("_GiFlashCookie2"), Shader.PropertyToID("_GiFlashCookie3") };

        public static void Reset()
        {
            _all.Clear();
            _started = _buried = 0;
            _moving.Clear();
            _byLight.Clear();
            _again.Clear();
            System.Array.Clear(_best, 0, _best.Length);     // these keep lamps (their lights, their cookies) too
            System.Array.Clear(_flash, 0, _flash.Length);
            System.Array.Clear(_switchUntil, 0, _switchUntil.Length);
            _collected = false;
            _cookieSlice.Clear();                            // the next map's cookies are other textures
            GiLampMasks.Reset();
            ShapesReset();
            _cookiesFull = false;
            _cursor = _count = _more = _logged = _flashCount = _rtMoveShown = _rtMoveLogged = _wokeLogged = _flickLogged = _sightLogged = 0;
            _hot.Clear();
            _flick.Clear();
            _loggedCount = _flashLogged = -1;
            _pickAt = _logAt = 0f;
            Shader.SetGlobalFloat(IdCount, 0f);
            Shader.SetGlobalFloat(IdMore, 0f);
            Shader.SetGlobalFloat(IdFlashCount, 0f);
        }

        // Where the map's lamps stood as the raid loaded, lit or switched off for now (GiEmission: a glowing surface with one
        // on it is that lamp's, and its light is the lamp's). Not one the level has put away (Ground Zero's '..._source_off'
        // groups) or that has no light to give. lone: the fill lights with no real light of their lamp within LoneGap.
        internal struct LoneFill { public int at; public Vector3 pos; public float range, power; }
        private const float LoneGap = 3f;
        internal static void Places(List<Vector3> lamps, List<LoneFill> lone)
        {
            for (int i = 0; i < _all.Count; i++)
            {
                Lamp k = _all[i];
                if (k.moves || !Gives(k)) continue;
                if (k.fill && !Paired(k)) lone.Add(new LoneFill { at = i, pos = k.pos, range = k.range, power = k.col.maxColorComponent });
                else lamps.Add(k.pos);
            }
        }

        private static bool Gives(Lamp k) => k.light != null && !k.gone && k.range > 0.5f && k.col.maxColorComponent > 0.01f && GiCulling.Present(k.light.gameObject);

        private static bool Paired(Lamp k)
        {
            if (k.mates == null) return false;
            foreach (Lamp m in k.mates) if ((m.pos - k.pos).sqrMagnitude < LoneGap * LoneGap && Gives(m)) return true;
            return false;
        }

        // A lone fill (its place in Places) is a glowing surface's own light.
        internal static void OwnLight(int at) => _all[at].own = true;

        // Once, while the raid loads: every point and spot light of the map, also the ones the game has
        // switched off or whose building is not loaded in yet (they come on as the player gets near).
        public static void Collect()
        {
            Reset();
            int point = 0, spot = 0, on = 0, cookie = 0, shadows = 0, faders = 0, shown = 0, fills = 0, fillsOn = 0, cubes = 0, spotCookies = 0;
            var ranges = new List<float>();
            var powers = new List<float>();
            foreach (Light l in GiUnity.FindInScenes<Light>(true))
            {
                if (l == null || (l.type != LightType.Point && l.type != LightType.Spot)) continue;
                var k = new Lamp { light = l, spot = l.type == LightType.Spot, fill = IsFill(l) };
                k.fader = l.GetComponent<CullingLightObject>();
                if (k.fader != null) faders++;
                Read(k);
                if (k.fill) fills++;
                _all.Add(k);
                _byLight[l.GetInstanceID()] = k;
                if (l.isActiveAndEnabled && l.intensity > 0.01f) shown++;
                if (k.spot) spot++; else point++;
                if (l.cookie != null) cookie++;
                if (l.shadows != LightShadows.None) shadows++;
                if (!k.on) continue;
                on++;
                if (k.fill) fillsOn++;
                if (k.spot && k.cookie != null) spotCookies++;
                if (!k.spot && l.cookie != null) cubes++;
                ranges.Add(k.range);
                powers.Add(k.power);
            }
            // Each fill light's lamp: the other lights under the same parent (a lamp's PointGI beside its MainSpot
            // and Cookie). Their on / off is read again as they come round (Read, ReadPerFrame a frame).
            var byParent = new Dictionary<Transform, List<Lamp>>();
            foreach (Lamp k in _all)
            {
                Transform parent = k.light != null ? k.light.transform.parent : null;
                if (parent == null) continue;
                if (!byParent.TryGetValue(parent, out List<Lamp> g)) byParent[parent] = g = new List<Lamp>();
                g.Add(k);
            }
            int standIns = 0, spills = 0;
            foreach (List<Lamp> g in byParent.Values)
                foreach (Lamp k in g)
                {
                    if (!k.fill) continue;
                    var m = new List<Lamp>();
                    foreach (Lamp o in g) if (o != k && !o.fill) m.Add(o);
                    k.mates = m.ToArray();
                    if (Spills(k)) { k.spill = true; spills++; }
                    if (k.on && StandsIn(k)) standIns++;
                }
            _collected = true;
            ranges.Sort();
            powers.Sort();
            Plugin.LogDetail("[TraceSix] Lamps: " + point + " point and " + spot + " spot lights in the map, " + faders + " of them faded by distance by the game. "
                + on + " are lit (whatever the distance); the game shows " + shown + " of all lights right now (" + cookie + " with a cookie, " + shadows + " casting shadows)."
                + (on > 0 ? " Of the lit ones - range: median " + ranges[on / 2].ToString("F1") + " m, largest " + ranges[on - 1].ToString("F1")
                    + " m; intensity: median " + powers[on / 2].ToString("F2") + ", largest " + powers[on - 1].ToString("F2") + "." : "")
                + " Of the lit ones " + spotCookies + " are spots shaped by a cookie (read), " + cubes + " point lights shaped by a cube cookie (read) and "
                + fillsOn + " the game's own fill lights by name (...GI; " + fills + " in the map): " + (GiConfig.Fills.Value ? "bounced like any lamp (the setting)."
                    : standIns + " of them bounced, being all that is lit of their lamp (its real light switched off by the game), the rest not; " + spills + " in the map light what their lamp's beam leaves out and stay lit with Ray-Traced Direct Lamp Shadows.")
                + " The game works in " + QualitySettings.activeColorSpace + " colour space.");
            Plugin.LogDetail("[TraceSix] Lamps in a fixture: for " + _started + " spots the light starts ahead of the game's Light, clear of the lamp's own fixture, housing or glowing screen (at least " + StartStep + " m where the game's light casts no shadows, never more than 3 m or a third of its reach). "
                + _buried + " lamps stand inside a wall, a ceiling or a prop of the map and shine from outside it.");
        }

        private static void Read(Lamp k)
        {
            Light l = k.light;
            if (l == null)
            {
                if (k.read && k.cellsOn && !k.moves) Woke(k, "was destroyed (shot out)");
                k.gone = true;
                k.on = false;
                return;
            }
            Vector3 p = l.transform.position;
            if (k.read && !k.moves && (p - k.pos).sqrMagnitude > MovedSq) Moves(k);   // a weapon light, a vehicle: for good
            bool first = !k.read;
            k.read = true;
            if (first)
            {
                k.name = l.name;
                if (k.fader != null && l.GetComponent<CullingLightObjectInverse>() == null) { k.fadeFrom = k.fader._fadeStartDistance; k.fadeTo = k.fader._fadeEndDistance; }
            }
            k.pos = p;
            k.range = l.range;
            // Switched on = its Light component is enabled (disabled by a culling list is not switched off).
            // A room's light switch (ControlledLampGroup) puts its lamps out by disabling the Light and nothing
            // else: the lamp's own controller goes on saying on (IsLightEnabled) and restores its intensity.
            k.enabled = l.enabled || GiCulling.Culls(l);
            bool lit = k.enabled && !k.saidOff;
            float raw;
            if (k.fader != null)
            {
                raw = k.fader.getMaxIntensityFinal() * k.fader.IntensityMultiplier;
                lit &= k.fader.IsLightEnabled;
            }
            else raw = l.intensity;
            Flickers(k, raw, first);
            k.col = l.color * k.power;
            k.on = lit && GiCulling.Present(l.gameObject) && k.range > 0.5f && k.col.maxColorComponent > 0.01f;
            Switched(k, first);
            if (!k.spot)
            {
                if (first && l.shadows == LightShadows.None && GiBuriedLamps.Shift(k.pos, out k.shift)) _buried++;
                Texture cube = l.cookie;
                if (GiLightPass.IsDark(cube)) return;   // (the mod's own, on a fill light: the lamp's stays known)
                k.mask = GiLampMasks.Of(cube);
                if (k.mask != null) k.turn = l.transform.rotation;
                return;
            }
            k.fwd = l.transform.forward;
            k.up = l.transform.up;
            if (first) k.start = StartOf(k);
            k.cookie = l.cookie as Texture2D;
            k.cosHalf = Mathf.Cos(Mathf.Clamp(l.spotAngle, 1f, 170f) * 0.5f * Mathf.Deg2Rad);
            Shaped(k);
        }

        // A flickering lamp: its LampController sets its brightness every frame (VisualUpdate ->
        // CullingLightObject.IntensityMultiplier / Light.intensity). Read round the map 16 a frame, it was caught at one
        // moment of its flicker every 2 - 4 s on Customs and held there: the bounce light jumped to a new brightness every
        // few seconds, standing still ("a random bright light pulses"). The bounce shows what the light did over its
        // own history (the ray-traced light's frames, the cells' redos), so a flicker is taken as its average: a lamp
        // seen changing is read every frame and its brightness eased over FlickerTime. Back to the round once it has
        // held still for 5 s (a fade-in at the power switch). A steady lamp is taken as it is.
        private const float FlickerTime = 0.5f;
        private static readonly List<Lamp> _flick = new List<Lamp>();
        private static int _flickLogged;
        private static void Flickers(Lamp k, float raw, bool first)
        {
            float now = Time.unscaledTime;
            if (first || k.moves) k.power = raw;
            else
            {
                if (Mathf.Abs(raw - k.rawWas) > 0.02f * Mathf.Max(k.rawWas, 0.05f))
                {
                    k.steadyAt = now;
                    if (!k.flickers)
                    {
                        k.flickers = true;
                        _flick.Add(k);
                        if (_flickLogged < 10 && Camera.main != null && (k.pos - Camera.main.transform.position).sqrMagnitude < 900f)
                        {
                            _flickLogged++;
                            Plugin.LogDetail("[TraceSix] A lamp is flickering or fading: '" + k.name + "' at " + k.pos.ToString("F1")
                                + " - its light is now read every frame and eased over " + FlickerTime + " s.");
                        }
                    }
                }
                else if (k.flickers && now - k.steadyAt > 5f) k.flickers = false;   // (Tick drops it from the list)
                k.power = Mathf.Lerp(k.power, raw, 1f - Mathf.Exp(-(now - k.readAt) / FlickerTime));
            }
            k.rawWas = raw;
            k.readAt = now;
        }

        // Where a spot's light starts: at the far side of its own fixture. The game sets a lamp's Light where
        // the beam looks right and lets it shine through the fixture (these lights cast no shadows): the mall's
        // hanging lamp on Interchange ('shopping_mall_angle_lamp_lum_ceiling') has its spot at the ceiling,
        // 2.3 m ABOVE the panel and tubes one sees, pointing down. Taken at the Light, every top hanging in
        // that 2.3 m - the lamp's own panel, the props beside it - was lit from a metre away and lit the
        // ceiling. The light of a lamp that hangs under the ceiling starts under the ceiling.
        //   The fixture = the meshes under the lamp's EFT.Interactive.LampController that the spot's axis
        // passes through; its far side = their farthest corner along that axis. Never more than 3 m or a third
        // of the lamp's reach: a lamp post in one mesh with its arm would otherwise push it to the ground.
        //   A spot that casts no shadows in the game shines through whatever it was placed in, so nobody noticed the ones set
        // inside something. On top of the fixture rule those start clear of
        //   - a fixture their axis just misses (Interchange's 'adik' shop: the lights sit up to 0.76 m above the ceiling, half
        //     of them a few cm beside their tube): its meshes up to BesideAxis off the axis (FixtureEnd);
        //   - without a LampController, the glowing thing they were placed with (Ground Zero's lobby screens have theirs 0.9 m
        //     behind the picture, in the wall) or the housing the light sits in (OwnMeshes);
        //   - the first StartStep of anything: a ceiling's skin, a socket, the lamp's glass;
        //   - the wall or ceiling the few listed in GiBuriedLamps are deep inside of.
        private const float StartStep = 0.2f;
        private const float BesideAxis = 0.3f;
        private static int _started, _buried;
        private static float StartOf(Lamp k)
        {
            if (k.light == null) return 0f;
            bool shinesThrough = k.light.shadows == LightShadows.None;
            float most = Mathf.Min(3f, k.range / 3f);
            Vector3 f = k.fwd, side = Vector3.Cross(f, Mathf.Abs(f.y) < 0.9f ? Vector3.up : Vector3.right).normalized, across = Vector3.Cross(f, side);
            Component fixture = k.light.GetComponentInParent<EFT.Interactive.LampController>(true);
            float start = fixture != null ? FixtureEnd(k, fixture, f, side, across, most, shinesThrough) : shinesThrough ? OwnMeshes(k, f, side, across, most) : 0f;
            if (shinesThrough)
            {
                start = Mathf.Max(start, Mathf.Min(StartStep, k.range / 3f));
                float buried = GiBuriedLamps.Start(k.pos);
                if (buried > 0f) { _buried++; start = Mathf.Max(start, buried); }
            }
            if (start > 0f) _started++;
            return start;
        }

        // Where a flashlight's light leaves it: the game sets the Light up to 12 cm behind the lens, and the few that cast shadows
        // (Zenit 2DS, UltraFire WF-501B, Armytek Predator) blocked the middle of their own beam for the traced shadow rays.
        private const float FrontMost = 0.25f;
        private static float Front(Lamp k)
        {
            Component device = k.light.GetComponentInParent<TacticalComboVisualController>(true);
            if (device == null) return 0f;
            Vector3 f = k.fwd, side = Vector3.Cross(f, Mathf.Abs(f.y) < 0.9f ? Vector3.up : Vector3.right).normalized, across = Vector3.Cross(f, side);
            float far = 0f;
            foreach (MeshFilter mf in device.GetComponentsInChildren<MeshFilter>(true))
                if (mf.sharedMesh != null && OffAxis(k, mf, f, side, across, out _, out float d1) <= 0f) far = Mathf.Max(far, d1);
            return Mathf.Min(far, FrontMost);
        }

        private static float FixtureEnd(Lamp k, Component fixture, Vector3 f, Vector3 side, Vector3 across, float most, bool shinesThrough)
        {
            float on = 0f, beside = 0f;
            foreach (MeshFilter mf in fixture.GetComponentsInChildren<MeshFilter>(true))
            {
                if (mf.sharedMesh == null || mf.GetComponent<MeshRenderer>() == null) continue;
                float off = OffAxis(k, mf, f, side, across, out _, out float d1);
                if (off <= 0f) on = Mathf.Max(on, d1);
                if (off <= BesideAxis) beside = Mathf.Max(beside, d1);
            }
            on = Mathf.Min(on, most);
            if (on > 0.05f) return on;
            // (a short one washes the wall beside it: moved, it would start behind that wall)
            return shinesThrough && k.range >= 3f && beside > 0.005f ? Mathf.Min(beside, most) + 0.05f : 0f;
        }

        // How far the spot's axis passes from the mesh's box (0 = through it), which lies from d0 to d1 along it.
        private static float OffAxis(Lamp k, MeshFilter mf, Vector3 f, Vector3 side, Vector3 across, out float d0, out float d1)
        {
            Bounds b = mf.sharedMesh.bounds;
            Matrix4x4 l2w = mf.transform.localToWorldMatrix;
            float s0 = float.MaxValue, s1 = float.MinValue, a0 = float.MaxValue, a1 = float.MinValue;
            d0 = float.MaxValue;
            d1 = float.MinValue;
            for (int c = 0; c < 8; c++)
            {
                Vector3 w = l2w.MultiplyPoint3x4(b.center + Vector3.Scale(b.extents, new Vector3((c & 1) != 0 ? 1f : -1f, (c & 2) != 0 ? 1f : -1f, (c & 4) != 0 ? 1f : -1f))) - k.pos;
                float d = Vector3.Dot(w, f), s = Vector3.Dot(w, side), a = Vector3.Dot(w, across);
                d0 = Mathf.Min(d0, d); d1 = Mathf.Max(d1, d);
                s0 = Mathf.Min(s0, s); s1 = Mathf.Max(s1, s);
                a0 = Mathf.Min(a0, a); a1 = Mathf.Max(a1, a);
            }
            return Mathf.Max(0f, Mathf.Max(Mathf.Max(s0, -s1), Mathf.Max(a0, -a1)));
        }

        // How far along its axis a shadowless spot leaves the meshes placed with it (under the same parent, or one object
        // further down): a screen or a lit poster it shines through, no thicker than 2 m, or the housing it sits in.
        private const int GroupMost = 40;   // a parent of more objects is a part of the map, not the thing the light belongs to
        private const float HousingMost = 3f;
        private static readonly List<Material> _screenMats = new List<Material>();
        private static float OwnMeshes(Lamp k, Vector3 f, Vector3 side, Vector3 across, float most)
        {
            Transform p = k.light.transform.parent;
            if (p == null || p.childCount > GroupMost) return 0f;
            float far = Through(k, p, f, side, across, most);
            for (int i = 0; i < p.childCount; i++)
            {
                Transform c = p.GetChild(i);
                far = Mathf.Max(far, Through(k, c, f, side, across, most));
                for (int j = 0; j < c.childCount && c.childCount <= GroupMost; j++) far = Mathf.Max(far, Through(k, c.GetChild(j), f, side, across, most));
            }
            return far;
        }

        private static float Through(Lamp k, Transform t, Vector3 f, Vector3 side, Vector3 across, float most)
        {
            MeshFilter mf = t.GetComponent<MeshFilter>();
            MeshRenderer r = mf != null ? t.GetComponent<MeshRenderer>() : null;
            if (r == null || mf.sharedMesh == null) return 0f;
            float off = OffAxis(k, mf, f, side, across, out float d0, out float d1), end = 0f;
            Bounds b = VoxelScene.TransformBounds(mf.sharedMesh.bounds, t.localToWorldMatrix);
            if (Mathf.Max(b.size.x, Mathf.Max(b.size.y, b.size.z)) <= HousingMost)
            {
                b.Expand(0.1f);
                if (b.Contains(k.pos)) end = Mathf.Min(d1 + 0.02f, most);
            }
            if (off > 0f || d1 <= 0.05f || d1 - d0 > 2f || d1 > most) return end;
            r.Materials(_screenMats);
            foreach (Material m in _screenMats) if (GiEmission.Of(m) != null) return Mathf.Max(end, d1 + 0.05f);   // (just clear of the picture: a flat screen's box ends in it)
            return end;
        }

        // A still lamp that has gone out or come on: the light cells round it are woken (GiProbes.WakeLamp), or
        // its bounce fades over minutes. Only once it has stayed so for a second: a blinking lamp wakes nothing.
        private static void Switched(Lamp k, bool first)
        {
            if (first || k.moves || k.ir) { k.cellsOn = k.on; k.flipAt = 0f; return; }
            if (k.on == k.cellsOn) { k.flipAt = 0f; return; }
            if (k.flipAt <= 0f) { k.flipAt = Time.unscaledTime; return; }
            if (Time.unscaledTime - k.flipAt < 1f) return;
            k.cellsOn = k.on;
            k.flipAt = 0f;
            Woke(k, k.on ? "came on" : "went out");
        }

        // The game has switched a lamp (LampController.Switch, GiLampSwitchPatch: shot out, a light switch, the
        // power, the time of day) - told the frame it happens. Read round the map 16 a frame, the lamps took 2 - 4 s to
        // come to it (Customs: 3889 lights) and the cells went on getting its light meanwhile, where a door near the
        // camera is looked at every 0.1 s ("a door updates it instantly, why can't the light going out"). Off: out of
        // the lamps in use and its cells woken, this frame. On: it fades in over a second or so - read every frame for
        // a while, and Switched wakes its cells once it has been lit for a second.
        private static readonly List<Lamp> _hot = new List<Lamp>();
        public static void Announced(Light[] lights, bool on, string why)
        {
            if (!_collected || lights == null || !GiConfig.On || !GiConfig.Lamps.Value) return;
            foreach (Light l in lights)
            {
                if (l == null || !_byLight.TryGetValue(l.GetInstanceID(), out Lamp k) || k.gone || k.moves || k.ir) continue;
                k.saidOff = !on;
                _pickAt = 0f;                                    // the lamps in use picked again this frame
                if (on != k.on) NoteSwitch(k.pos, k.range, on ? SwitchOn : SwitchOff);   // ("Instant Light Switches"; one that was not lit changes nothing)
                if (on)
                {
                    k.hotUntil = Time.unscaledTime + 5f;
                    if (!_hot.Contains(k)) _hot.Add(k);
                    continue;
                }
                k.on = false;
                k.flipAt = 0f;
                if (!k.cellsOn) continue;
                k.cellsOn = false;
                Woke(k, why);
            }
        }

        // (one line each, 20 a raid)
        private static int _wokeLogged;
        private static void Woke(Lamp k, string what)
        {
            string done = GiProbes.WakeLamp(k.pos, k.range);
            if (done == null || _wokeLogged >= 20) return;
            _wokeLogged++;
            Plugin.LogDetail("[TraceSix] A lamp " + what + ": '" + k.name + "' at " + k.pos.ToString("F1") + ", reach " + k.range.ToString("F1")
                + " m - " + done + ".");
        }

        private static bool InAlpha(Texture cookie) => GiUnity.HasAlpha(cookie.graphicsFormat);

        private static void Moves(Lamp k)
        {
            if (k.moves) return;
            k.moves = true;
            _moving.Add(k);
            if (k.light == null) return;
            EFT.Visual.IkLight ir = k.light.GetComponentInParent<EFT.Visual.IkLight>(true);
            k.ir = ir != null && GiUnity.Same(ir.Light, k.light);
        }

        // A weapon has come into someone's hands (GiWeaponSpawnPatch): its lights move, and one a bot brings into the
        // raid was not there when the map's lights were collected. Looked at again two seconds on, in case the
        // weapon's parts were not all in place yet.
        public static void RegisterWeapon(Transform root)
        {
            if (!_collected || root == null) return;
            Register(root);
            _again.Add(new KeyValuePair<Transform, float>(root, Time.unscaledTime + 2f));
        }

        private static void Register(Transform root)
        {
            root.Under(true, _found);
            foreach (Light l in _found)
            {
                if (l == null || (l.type != LightType.Point && l.type != LightType.Spot)) continue;
                if (!_byLight.TryGetValue(l.GetInstanceID(), out Lamp k))
                {
                    k = new Lamp { light = l, spot = l.type == LightType.Spot };
                    k.fader = l.GetComponent<CullingLightObject>();
                    Read(k);
                    _all.Add(k);
                    _byLight[l.GetInstanceID()] = k;
                }
                Moves(k);
            }
            _found.Clear();
        }

        // Every frame, as the picture's camera is about to render: the lit moving spots nearest it, as they
        // are right now.
        public static void Flash(Camera cam, bool wanted)
        {
            int n = 0;
            if (wanted && GiConfig.Lamps.Value && _collected)
            {
                RegisterAgain();
                Vector3 cp = cam.transform.position;
                for (int i = _moving.Count - 1; i >= 0; i--)
                {
                    Lamp k = _moving[i];
                    Light l = k.light;
                    if (l == null) { k.gone = true; k.on = false; _moving.RemoveAt(i); continue; }
                    if (!k.spot || !l.isActiveAndEnabled || (k.ir && l.intensity <= 0.01f)) continue;
                    float key = (l.transform.position - cp).sqrMagnitude;
                    if (key > FlashReach * FlashReach || (n == MaxFlash && key >= _flashKey[MaxFlash - 1])) continue;
                    int at = n < MaxFlash ? n++ : MaxFlash - 1;
                    while (at > 0 && _flashKey[at - 1] > key) { _flashKey[at] = _flashKey[at - 1]; _flash[at] = _flash[at - 1]; at--; }
                    _flashKey[at] = key;
                    _flash[at] = k;
                }
                int lit = 0;
                for (int i = 0; i < n; i++)
                {
                    Lamp k = _flash[i];
                    if (k == null || k.light == null) continue;   // (gone since the pass above: the raid-start asset unload)
                    Read(k);
                    if (!k.on) continue;
                    _fPos[lit] = new Vector4(k.pos.x, k.pos.y, k.pos.z, 1f / (k.range * k.range));
                    // Its cookie shapes the beam (w of the colour: 1 = read from alpha, 2 = from red, where the
                    // texture has no alpha); w of "up" = the mip at which one texel is a ray's share of it (16
                    // rays across).
                    Texture cookie = k.light.cookie;
                    Vector3 up = k.light.transform.up;
                    _fCol[lit] = new Vector4(k.col.r, k.col.g, k.col.b, cookie == null ? 0f : InAlpha(cookie) ? 1f : 2f);
                    _fDir[lit] = new Vector4(k.fwd.x, k.fwd.y, k.fwd.z, k.cosHalf);
                    _fUp[lit] = new Vector4(up.x, up.y, up.z, cookie != null ? Mathf.Max(0f, Mathf.Log(cookie.width / 16f, 2f)) : 0f);
                    Shader.SetGlobalTexture(IdFlashCookie[lit], cookie != null ? cookie : Texture2D.whiteTexture);
                    _flash[lit++] = k;
                }
                n = lit;
            }
            _flashCount = n;
            if (n > 0)
            {
                GiUnity.SetGlobals(IdFlashPos, _fPos);
                GiUnity.SetGlobals(IdFlashCol, _fCol);
                GiUnity.SetGlobals(IdFlashDir, _fDir);
                GiUnity.SetGlobals(IdFlashUp, _fUp);
            }
            Shader.SetGlobalFloat(IdFlashCount, n);
            // The first time a moving light is followed, and whenever more are than ever before in this raid.
            if (n <= _flashLogged || _flash[0] == null) return;
            _flashLogged = n;
            Plugin.LogDetail("[TraceSix] Moving lights: " + n + " followed now (room for " + MaxFlash + "), of " + _moving.Count
                + " lights known to move; the nearest is " + (_flash[0].pos - cam.transform.position).magnitude.ToString("F1") + " m from the camera.");
        }

        // Debug: the lamps around the camera, as the game has them and as this mod takes them.
        public static void Near(Camera cam)
        {
            Vector3 eye = cam.transform.position;
            var near = new List<Lamp>();
            foreach (Lamp k in _all)
                if (!k.gone && k.light != null && (k.light.transform.position - eye).sqrMagnitude < 15f * 15f) near.Add(k);
            near.Sort((x, y) => (x.light.transform.position - eye).sqrMagnitude.CompareTo((y.light.transform.position - eye).sqrMagnitude));
            var sb = new System.Text.StringBuilder();
            sb.Append("[TraceSix] Lamps within 15 m of the camera at ").Append(eye.ToString("F1")).Append(", looking ").Append(cam.transform.forward.ToString("F2"))
              .Append(": ").Append(near.Count).Append(" (").Append(_count + _more).Append(" lamps are in use for the indirect light right now).");
            for (int i = 0; i < near.Count && i < 14; i++)
            {
                Lamp k = near[i];
                Light l = k.light;
                Vector3 lp = l.transform.position;
                string path = l.name;
                Transform t = l.transform.parent;
                for (int up = 0; up < 3 && t != null; up++, t = t.parent) path = t.name + "/" + path;
                bool used = System.Array.IndexOf(_best, k, 0, _count + _more) >= 0;
                string moving = System.Array.IndexOf(_flash, k, 0, _flashCount) >= 0 ? "IN USE as a moving light (its first bounce, every frame)"
                    : !k.spot ? "left out (it moves, and only moving spots are followed)"
                    : k.ir && l.intensity <= 0.01f ? "left out (infrared: there only through night vision)"
                    : !GiConfig.Flashing ? "left out (it moves, and Moving Lights is off or cannot run)"
                    : "it moves: not among the " + MaxFlash + " nearest lit ones";
                string why = k.on ? "" : !GiCulling.Present(l.gameObject) ? " (its object is not in the level right now)"
                    : !k.enabled ? " (switched off in the game: its Light component is disabled)"
                    : k.fader != null && !k.fader.IsLightEnabled ? " (its lamp is switched off or broken)"
                    : k.range <= 0.5f ? " (no reach)" : " (no intensity)";
                sb.Append("\n  ").Append((lp - eye).magnitude.ToString("F1")).Append(" m: '").Append(path).Append("' at ").Append(lp.ToString("F1"))
                  .Append(l.type == LightType.Spot ? " - SPOT, cone " + l.spotAngle.ToString("F0") + " deg, pointing " + l.transform.forward.ToString("F2") : " - POINT (the game lights every direction")
                  .Append(l.type == LightType.Spot ? "" : l.cookie != null ? ", shaped by its cookie)" : ")")
                  .Append(", range ").Append(l.range.ToString("F1")).Append(" m, intensity ").Append(l.intensity.ToString("F2")).Append(" now / ").Append(k.power.ToString("F2")).Append(" unfaded")
                  .Append(", colour ").Append(l.color.ToString("F2"))
                  .Append(l.cookie != null ? ", cookie '" + l.cookie.name + "' (" + l.cookie.Class() + " " + l.cookie.width + " px, " + l.cookie.graphicsFormat
                      + (InAlpha(l.cookie) ? ", read from alpha)" : ", read from red)") : ", no cookie")
                  .Append(l.shadows != LightShadows.None ? ", casts shadows" : ", no shadows")
                  .Append(k.fader != null ? ", faded by the game with distance" : "")
                  .Append(". For the indirect light: ").Append(!k.on ? "NOT LIT" + why : k.moves ? moving
                      : k.fill && (!GiConfig.Fills.Value || GiLightPass.RaysOwnLamps) && !StandsIn(k) ? "NOT BOUNCED: by its name the game's own fill light (" + (GiLightPass.RaysOwnLamps ? "dark while the rays own the lamps)" : "Bounce Fill Lights is off)")
                        + (k.mates != null && k.mates.Length > 0 ? ", and its lamp's real light is on and reaches about as far" : ", standing on its own")
                      : k.fill && (!GiConfig.Fills.Value || GiLightPass.RaysOwnLamps) ? (used ? "IN USE" : "lit, not among those in use") + " - a fill light, " + (k.own ? "bounced as a glowing surface's own light" : "bounced as its lamp's light (all that is lit of it, or its lit lights reach less far)")
                      : used ? "IN USE" : "lit, not among those in use")
                  .Append(k.spot ? (k.cookie != null && _cookieSlice.ContainsKey(k.cookie.GetInstanceID()) ? ", taken as a spot shaped by its cookie" : k.cookie != null ? ", taken as a spot; its cookie is read once the lamp is in use" : ", taken as a spot with the stock soft rim")
                      : k.mask == null ? ", taken as a point light, every direction alike" : !k.mask.ready ? ", its cube cookie is being read"
                      : k.mask.tile != null ? ", taken as a spot of its cube cookie's beam" : ", taken as a point light, every direction alike, of the " + (k.mask.even * 100f).ToString("F1") + " % its cube cookie lets through").Append('.');
            }
            if (near.Count > 14) sb.Append("\n  ... ").Append(near.Count - 14).Append(" more");
            Plugin.MyLog.LogInfo(sb.ToString());
        }

        // A point light with a cube cookie: a spot of the cookie's beam, or as much light every way as the cookie lets through.
        private static void Masked(int i, Lamp k)
        {
            GiLampMasks.Mask m = k.mask;
            int slice = m.tile != null ? CookieSlice(m.tile) : -1;
            float share = slice < 0 ? m.even : m.gain;
            _col[i] = new Vector4(k.col.r * share, k.col.g * share, k.col.b * share, 0f);
            if (slice < 0) return;
            Vector3 axis = k.turn * m.axis, up = k.turn * m.up;
            _dir[i] = new Vector4(axis.x, axis.y, axis.z, m.cosHalf);
            _up[i] = new Vector4(up.x, up.y, up.z, slice + 1);
        }

        // How much a lamp counts for the picture from cp, where more are lit than there is room for: the light it sends out, by the
        // size of its reach as seen from there, as far as the game still shows it at that distance (never quite nothing: a map
        // with few lamps has room for all). Height counts FloorApart times: what stands on another floor is mostly behind one.
        private const float FloorApart = 2f, ListFade = 0.35f, Unseen = 0.02f;
        private static float Weight(Lamp k, Vector3 cp)
        {
            Vector3 d = k.pos - cp;
            float flat = d.x * d.x + d.z * d.z, up = d.y * d.y, reach = k.range * k.range;
            float w = k.col.maxColorComponent * Mathf.Min(1f, reach / Mathf.Max(flat + up * FloorApart * FloorApart, 0.01f));
            if (k.spot) w *= 0.5f * (1f - k.cosHalf);
            else if (k.mask != null) w *= k.mask.even;
            if (k.fadeTo <= 0f) return w;
            float from = k.fadeFrom * k.fadeFrom, t = Mathf.Clamp01((flat + up - from) / Mathf.Max(k.fadeTo * k.fadeTo - from, 1f));
            return w * Mathf.Max(Unseen, 1f - t * t * (3f - 2f * t));
        }

        // Lamps a to b of the list in use (its order by weight ends here) sorted so that each GroupOf of them stand close together:
        // cut across their longest way until so few are left. The shader passes over a group whose light doesn't come near.
        private static readonly float[] _along = new float[MaxBest];
        private static readonly Vector4[] _group = new Vector4[Slots / GroupOf];
        private static void Together(int a, int b)
        {
            if (b - a <= GroupOf) return;
            Vector3 lo = _best[a].pos, hi = lo;
            for (int i = a + 1; i < b; i++) { lo = Vector3.Min(lo, _best[i].pos); hi = Vector3.Max(hi, _best[i].pos); }
            Vector3 size = hi - lo;
            int axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
            for (int i = a; i < b; i++) _along[i] = _best[i].pos[axis];
            System.Array.Sort(_along, _best, a, b - a);
            int cut = a + ((b - a) / 2 + GroupOf - 1) / GroupOf * GroupOf;
            Together(a, cut);
            Together(cut, b);
        }

        // The still lamps in slots from .. from + GroupOf - 1: their middle, and how far from it their light reaches, squared
        private static Vector4 Reach(int from, int n)
        {
            int a = from < Max ? from : from - MaxFlash, b = Mathf.Min(a + GroupOf, from < Max ? Mathf.Min(n, MaxStill) : n);
            if (a >= b) return Vector4.zero;
            Vector3 lo = _best[a].pos + _best[a].shift, hi = lo;
            for (int i = a + 1; i < b; i++) { Vector3 p = _best[i].pos + _best[i].shift; lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p); }
            Vector3 mid = (lo + hi) * 0.5f;
            float far = 0f;
            for (int i = a; i < b; i++) far = Mathf.Max(far, (_best[i].pos + _best[i].shift - mid).magnitude + _best[i].range);
            return new Vector4(mid.x, mid.y, mid.z, far * far);
        }

        // Every frame in a raid.
        public static void Tick(Camera cam)
        {
            if (!GiConfig.On || !GiConfig.Lamps.Value || _all.Count == 0)
            {
                if (_count != 0) { _count = _more = 0; Shader.SetGlobalFloat(IdCount, 0f); Shader.SetGlobalFloat(IdMore, 0f); }
                _pickAt = 0f;
                return;
            }
            for (int i = _hot.Count - 1; i >= 0; i--)
            {
                Lamp k = _hot[i];
                if (k.gone || Time.unscaledTime > k.hotUntil) { _hot.RemoveAt(i); continue; }
                Read(k);
            }
            for (int i = _flick.Count - 1; i >= 0; i--)
            {
                Lamp k = _flick[i];
                if (k.gone || !k.flickers) { _flick.RemoveAt(i); continue; }
                if (k.readAt < Time.unscaledTime) Read(k);   // (not twice a frame with _hot)
            }
            for (int i = 0; i < ReadPerFrame && i < _all.Count; i++)
            {
                if (_cursor >= _all.Count) _cursor = 0;
                Lamp k = _all[_cursor++];
                if (!k.gone) Read(k);
            }
            Vector3 cp = cam.transform.position;
            if (Time.unscaledTime < _pickAt && (cp - _pickPos).sqrMagnitude < 16f) return;
            _pickAt = Time.unscaledTime + 0.5f;
            _pickPos = cp;

            // The MaxBest lit, still ones that count most from here (Weight).
            int n = 0, lit = 0, moving = 0;
            float next = 0f;   // the first one left out
            for (int i = 0; i < _all.Count; i++)
            {
                Lamp k = _all[i];
                if (k.gone || !k.on) continue;
                if (k.moves) { moving++; continue; }
                if (k.mask != null && (!k.mask.ready || k.mask.Dark)) continue;
                if (k.fill && (!GiConfig.Fills.Value || GiLightPass.RaysOwnLamps) && !StandsIn(k)) continue;   // the artists' stand-in for bounce: not bounced again (StandsIn)
                if (Helps(k)) continue;
                lit++;
                float key = Weight(k, cp);
                if (n == MaxBest)
                {
                    float last = _bestKey[MaxBest - 1];
                    next = Mathf.Max(next, Mathf.Min(key, last));
                    if (key <= last) continue;
                }
                int at = n < MaxBest ? n++ : MaxBest - 1;
                while (at > 0 && _bestKey[at - 1] < key) { _bestKey[at] = _bestKey[at - 1]; _best[at] = _best[at - 1]; at--; }
                _bestKey[at] = key;
                _best[at] = k;
            }
            // the last ones on the list come and go by degrees
            for (int j = 0; j < n; j++) _best[j].share = next <= 0f ? 1f : Mathf.Clamp01((_bestKey[j] / next - 1f) / ListFade);
            Together(0, Mathf.Min(n, MaxStill));
            Together(MaxStill, n);
            for (int i = 0; i < Slots; i++)
            {
                int j = i < MaxStill ? i : i < Max ? n : i - MaxFlash;
                if (j >= n) { _pos[i] = _col[i] = _up[i] = Vector4.zero; _dir[i] = new Vector4(0f, 0f, 0f, -2f); continue; }
                Lamp k = _best[j];
                _pos[i] = new Vector4(k.pos.x + k.shift.x, k.pos.y + k.shift.y, k.pos.z + k.shift.z, 1f / (k.range * k.range));
                _col[i] = new Vector4(k.col.r, k.col.g, k.col.b, k.spot ? k.start : 0f);
                _dir[i] = k.spot ? new Vector4(k.fwd.x, k.fwd.y, k.fwd.z, k.cosHalf) : new Vector4(0f, 0f, 0f, -2f);
                // a spot's cookie: its slice + 1, negative where the texture keeps it in red (no alpha channel)
                int slice = k.spot ? CookieSlice(k.cookie) : -1;
                _up[i] = slice < 0 ? Vector4.zero : new Vector4(k.up.x, k.up.y, k.up.z, InAlpha(k.cookie) ? slice + 1 : -(slice + 1));
                if (k.mask != null) Masked(i, k);
                _col[i].x *= k.share; _col[i].y *= k.share; _col[i].z *= k.share;
            }
            for (int g = 0; g < _group.Length; g++) _group[g] = Reach(g * GroupOf, n);
            _count = Mathf.Min(n, MaxStill);
            _more = n - _count;
            GiUnity.SetGlobals(IdPos, _pos);
            GiUnity.SetGlobals(IdCol, _col);
            GiUnity.SetGlobals(IdDir, _dir);
            GiUnity.SetGlobals(IdUp, _up);
            GiUnity.SetGlobals(IdGroup, _group);
            if (_cookies != null) Shader.SetGlobalTexture(IdCookies, _cookies);
            Shader.SetGlobalFloat(IdCount, _count);
            Shader.SetGlobalFloat(IdMore, _more);
            ShowTraced(_count, 0);   // (the moving ones' slots are empty until CopyLamps)

            // Whenever the number in use has changed (at most every 10 s, 40 lines a raid): how many lamps there
            // are where the player is NOW. (One line early in the raid says nothing about the room you are in later.)
            if (n == _loggedCount || _logged >= 40 || Time.unscaledTime < _logAt) return;
            _logAt = Time.unscaledTime + 10f;
            _loggedCount = n;
            _logged++;
            int close = 0;
            float far = 0f;
            for (int i = 0; i < n; i++)
            {
                float ends = (_best[i].pos - cp).magnitude - _best[i].range;
                if (ends < 30f) close++;
                far = Mathf.Max(far, ends);
            }
            Plugin.LogDetail("[TraceSix] Lamps in use: " + n + " of the " + lit + " lit, still ones (room for " + MaxBest + "); " + close
                + " of them reach to within 30 m of the camera" + (n > 0 ? ", the farthest ends " + far.ToString("F0") + " m away" : "")
                + "; " + moving + " lit lights move (Moving Lights follows the nearest spots among them).");
        }
    }
}
