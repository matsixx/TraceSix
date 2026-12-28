// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using UnityEngine;

namespace TraceSix.Source
{
    // The sky's and the sun's light over the last two minutes, one entry a second: what the light cells follow at every turn (the
    // shader's FollowDay, which says why).
    internal static partial class GiProbes
    {
        public static bool followDay = true;             // false = the cells learn of nightfall and daybreak from their rays alone (A/B)

        private const int DayKept = 128;                 // the shader's DAY_KEPT
        private const int DayRound = 256;                // the seconds go round and round (the shader's DAY_ROUND)
        private const float DayDark = 1e-5f;             // linear: less is no light
        private const float DayMost = 64f;               // a cell's part of the light goes up by this much a turn at most
        private const float DaySun = 0.3f;               // the sun's share when both are taken as one brightness (lit ground against the sky)
        private const float JumpTimes = 4f, JumpDegrees = 3f, JumpLeast = 1e-3f, JumpRest = 10f;
        private const int ZoneSecondsMost = 10;          // settings that never stop changing are no zone's

        private struct DaySample
        {
            public Vector3 sky, sun, toSun;
            public float level;
            public bool sameZone;
        }

        private static readonly int IdDay = Shader.PropertyToID("_GiDay"), IdDaySky = Shader.PropertyToID("_GiDaySky"), IdDaySun = Shader.PropertyToID("_GiDaySun");
        private static readonly Vector3[] _daySky = new Vector3[DayKept], _daySun = new Vector3[DayKept];
        private static readonly bool[] _dayLit = new bool[DayKept];   // the sky gives light, in every colour (a colour it lacks has nothing to go up from)
        private static readonly int[] _daySunLit = new int[DayKept];  // how many of the sun's colours give light
        private static readonly Vector4[] _daySkyBy = new Vector4[DayKept], _daySunBy = new Vector4[DayKept];
        private static readonly DaySample[] _daySeen = new DaySample[3];
        private static DaySample _dayWas;
        private static Vector3 _dayTo, _dayLight;        // UpdateSun's: toward the sun, its light (the game's numbers)
        private static int _daySecond, _dayZoneSeconds;  // _daySecond 0 = nothing seen yet
        private static float _dayNext, _dayJumped;
        private static bool _daySkyHidden, _daySunHidden;

        private static void ForgetDay()
        {
            _daySecond = 0;
            _dayNext = 0f;
            _daySkyHidden = _daySunHidden = false;
        }

        // Every redo, after UpdateSun.
        private static void Daylight(Vector3 at)
        {
            float time = Time.unscaledTime;
            if (_daySecond > 0 && time < _dayNext) return;
            _dayNext = time + 1f;

            // The middle one of the last three: lightning is no daylight.
            DaySample seen = SeeDay();
            if (_daySecond == 0) _daySeen[0] = _daySeen[1] = _daySeen[2] = _dayWas = seen;
            _daySeen[0] = _daySeen[1];
            _daySeen[1] = _daySeen[2];
            _daySeen[2] = seen;
            DaySample now = Middle(_daySeen[0], _daySeen[1], _daySeen[2]);
            bool counts = _daySeen[0].sameZone && _daySeen[1].sameZone && _daySeen[2].sameZone;

            int slot = _daySecond & (DayKept - 1), next = (_daySecond + 1) & (DayKept - 1);
            if (_daySecond == 0)
                for (int i = 0; i < DayKept; i++) { _daySky[i] = now.sky; _daySun[i] = now.sun; _dayLit[i] = Least(now.sky) > DayDark; _daySunLit[i] = Colours(now.sun, DayDark); }
            _daySky[next] = Followed(_daySky[slot], _dayWas.sky, now.sky, counts, ref _daySkyHidden);
            _daySun[next] = Followed(_daySun[slot], _dayWas.sun, now.sun, counts, ref _daySunHidden);
            _dayLit[next] = Least(_daySky[next]) > (_dayLit[slot] ? DayDark : 2f * DayDark);
            // (a colour comes in at twice the light it goes out at)
            _daySunLit[next] = Mathf.Clamp(_daySunLit[slot], Colours(_daySun[next], 2f * DayDark), Colours(_daySun[next], DayDark));
            _daySecond++;
            bool jumped = counts && Jumped(_dayWas, now);
            _dayWas = now;

            Vector3 sky = _daySky[next], sun = _daySun[next];
            for (int ago = 0; ago < DayKept; ago++)
            {
                int then = (next - ago) & (DayKept - 1);
                Vector4 bySky = Against(sky, _daySky[then]);
                bySky.w = _dayLit[next] && !_dayLit[then] ? 1f : 0f;
                _daySkyBy[ago] = bySky;
                Vector4 bySun = Against(sun, _daySun[then]);
                bySun.w = _daySunLit[next] > _daySunLit[then] ? 1f : 0f;
                _daySunBy[ago] = bySun;
            }
            GiUnity.SetGlobals(IdDaySky, _daySkyBy);
            GiUnity.SetGlobals(IdDaySun, _daySunBy);
            Shader.SetGlobalVector(IdDay, new Vector4(followDay ? 1f : 0f, _daySecond & (DayRound - 1), Level(sky, sun) * Store, 0f));

            if (!jumped || !followDay || !Ready || time - _dayJumped < JumpRest) return;
            _dayJumped = time;
            RelearnAll(at, "The time of day has jumped");
        }

        private static DaySample SeeDay()
        {
            var seen = new DaySample { sky = Linear(SkyAmbientUp()), sun = Linear(_dayLight), toSun = _dayTo, sameZone = ZoneSame() };
            if (seen.sameZone) _dayZoneSeconds = 0;
            else if (++_dayZoneSeconds > ZoneSecondsMost) seen.sameZone = true;
            seen.level = Level(seen.sky, seen.sun);
            return seen;
        }

        private static DaySample Middle(DaySample a, DaySample b, DaySample c)
        {
            if (a.level > b.level) (a, b) = (b, a);
            return c.level <= a.level ? a : c.level >= b.level ? b : c;
        }

        // What the cells are told, a second on: up or down as the light has gone (was -> now) - except in a second in which a zone
        // of the map changed what the camera is shown of it (counts false). hidden = a zone shows none of it at all.
        private static Vector3 Followed(Vector3 told, Vector3 was, Vector3 now, bool counts, ref bool hidden)
        {
            bool wasLight = Bright(was) > DayDark, isLight = Bright(now) > DayDark;
            if (!counts)
            {
                if (isLight) hidden = false;
                else if (wasLight) hidden = true;
                return told;
            }
            if (hidden)
            {
                hidden = !isLight;
                return told;
            }
            if (!wasLight) return now;
            return new Vector3(Followed(told.x, was.x, now.x), Followed(told.y, was.y, now.y), Followed(told.z, was.z, now.z));
        }

        private static float Followed(float told, float was, float now) => was > DayDark ? told * now / was : now;

        private static Vector4 Against(Vector3 now, Vector3 then) => new Vector4(Against(now.x, then.x), Against(now.y, then.y), Against(now.z, then.z), 0f);
        private static float Against(float now, float then) => then > DayDark ? Mathf.Min(now / then, DayMost) : 1f;

        // The time was set (a test tool, a mod): more than any cloud or sunset does in a second.
        private static bool Jumped(DaySample was, DaySample now)
        {
            float low = Mathf.Min(was.level, now.level), high = Mathf.Max(was.level, now.level);
            if (high > JumpLeast && high > JumpTimes * low) return true;
            return Mathf.Min(Bright(was.sun), Bright(now.sun)) > JumpLeast && Vector3.Angle(was.toSun, now.toSun) > JumpDegrees;
        }

        private static float Bright(Vector3 light) => 0.3f * light.x + 0.6f * light.y + 0.1f * light.z;
        private static float Least(Vector3 light) => Mathf.Min(light.x, Mathf.Min(light.y, light.z));
        private static int Colours(Vector3 light, float over) => (light.x > over ? 1 : 0) + (light.y > over ? 1 : 0) + (light.z > over ? 1 : 0);
        private static float Level(Vector3 sky, Vector3 sun) => Bright(sky) + DaySun * Bright(sun);
        // (the shader's ToLinear)
        private static Vector3 Linear(Vector3 shown) => new Vector3(Linear(shown.x), Linear(shown.y), Linear(shown.z));
        private static float Linear(float shown) => Mathf.Pow(Mathf.Max(shown, 0f), 2.2f);
    }
}
