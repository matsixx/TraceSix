// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "Catch Sun Shadow Flicker" (debug): finds the moments a ray-traced sun shadow drops out for one to three frames and logs
    // what was there. Each frame a 480-wide sample of the rays' starts, their answers and the sun's finished shadow mask is read
    // back; on another thread each sunlit spot is looked up, by its place in the world, in the frames before and after: in the
    // shade there = a flash. Logged: how big, where, which meshes, what had blocked the sun, whether the rays or only the mask
    // had it lit, and what was moved in the ray-traced scene on that frame.
    internal static class GiSunFlicker
    {
        private const int GridW = 480, Kept = 6, MaxEvents = 60, MinTexels = 6;
        private const byte None = 0, Shade = 1, Lit = 2;

        private sealed class Shot
        {
            public int frame, gw, gh, left;
            public bool failed;
            public Vector3 cam, sun;
            public Matrix4x4 vp;
            public float footprint;      // a sample's width per metre of distance
            public ushort[] start, raw, mask;
            public float[] x, y, z;      // the ray starts (world)
            public byte[] rays, seen;    // None / Shade / Lit by the rays' answer, by the finished mask
            public int doors, trees, wind, slots, retaken;
            public int traced, mismatched;   // samples with a ray; of them, answers this frame's starts can't have given
            public float shadowDistance;
        }

        private sealed class Found
        {
            public int frame, length, texels, total, x0, y0, x1, y1;
            public bool byRays;           // the rays' answer flashed (else only the mask did)
            public byte raysThen, maskThen;
            public Vector3 at, sun;
            public string codes;
            public float dist, before, after, moved;
            public Shot shot;
        }

        internal static bool On => GiConfig.SunFlicker != null && GiConfig.SunFlicker.Value;

        private static RenderTexture _start, _raw, _mask;
        private static readonly List<Shot> _ring = new List<Shot>();       // oldest first, read back and decoded
        private static readonly Stack<Shot> _free = new Stack<Shot>();
        private static readonly Queue<Shot> _inFlight = new Queue<Shot>();
        private static readonly ConcurrentQueue<Found> _found = new ConcurrentQueue<Found>();
        private static readonly ConcurrentQueue<string> _notes = new ConcurrentQueue<string>();
        private static readonly List<MeshRenderer> _near = new List<MeshRenderer>();
        private static float[] _half;
        private static int _busy, _events, _shots, _skipped, _lastFrame = -1, _lastLogged = -100, _noMask;
        private static int _mismFrames, _mismNotes;
        private static long _mismSum, _tracedSum;
        private static float _mismWorst;
        private static float _saidAt;
        private static bool _taking, _said;
        private static int _flip;        // 0 not known, 1 the pictures' rows run up the screen, -1 down

        //--- the frame's samples ----------------------------------------------------------------------------------

        // GiRtCamera.OnPreCull, into the sun's buffer before its mask, the rays' answer collected
        internal static void TakeRays(CommandBuffer sb, RenderTexture sunO, RenderTexture sunRaw, int w, int h)
        {
            _taking = false;
            int gh = Mathf.Max(GridW * h / Mathf.Max(w, 1), 8);
            if (_start == null || _start.height != gh || !_start.IsCreated() || !_raw.IsCreated() || !_mask.IsCreated())
            {
                Free();
                _start = GiRtCamera.Target("TraceSix Flicker Starts", GridW, gh, RenderTextureFormat.ARGBHalf);
                _raw = GiRtCamera.Target("TraceSix Flicker Rays", GridW, gh, RenderTextureFormat.RHalf);
                _mask = GiRtCamera.Target("TraceSix Flicker Mask", GridW, gh, RenderTextureFormat.RHalf);
            }
            // (still -1 after the frame: the game drew no shadow mask, so the buffers on the sun never ran)
            RenderTexture was = RenderTexture.active;
            RenderTexture.active = _mask;
            GL.Clear(false, true, new Color(-1f, 0f, 0f, 0f));
            RenderTexture.active = was;
            sb.Blit(sunO, _start);
            sb.Blit(sunRaw, _raw);
            _taking = true;
        }

        // ... into its buffer after the mask, the rays' shadow in (the mask is the active target)
        internal static void TakeMask(CommandBuffer sa)
        {
            if (!_taking) return;
            sa.Blit(BuiltinRenderTextureType.CurrentActive, _mask);
            sa.SetRenderTarget(BuiltinRenderTextureType.CurrentActive);
        }

        // GiRtCamera.OnPostRender
        internal static void Read(Camera cam)
        {
            if (!_taking) return;
            _taking = false;
            int f = Time.frameCount;
            if (_lastFrame >= 0 && f - _lastFrame > 1 && f - _lastFrame <= 20)
                _notes.Enqueue("frames " + (_lastFrame + 1) + "-" + (f - 1) + ": no sun rays at all on them (" + GiSunWorld.MissedWhy + ").");
            _lastFrame = f;
            if (_inFlight.Count > 8) { _skipped++; return; }
            Shot s = _free.Count > 0 ? _free.Pop() : new Shot();
            int gh = _start.height, n = GridW * gh;
            if (s.start == null || s.start.Length != n * 4)
            {
                s.start = new ushort[n * 4]; s.raw = new ushort[n]; s.mask = new ushort[n];
                s.x = new float[n]; s.y = new float[n]; s.z = new float[n];
                s.rays = new byte[n]; s.seen = new byte[n];
            }
            Matrix4x4 proj = cam.projectionMatrix;
            s.frame = f; s.gw = GridW; s.gh = gh; s.left = 3; s.failed = false;
            s.cam = cam.transform.position;
            s.sun = Shader.GetGlobalVector("_GiSunDir");
            s.vp = proj * cam.worldToCameraMatrix;
            s.footprint = 2f / proj.m11 / gh;
            s.doors = GiRt.LastDoorsSent; s.trees = GiRtTrees.LastSent; s.wind = GiRtTrees.LastWind; s.slots = GiRtTrees.LastSlotChanges;
            s.retaken = GiSunWorld.RetakenNow;
            s.shadowDistance = QualitySettings.shadowDistance;
            _inFlight.Enqueue(s);
            AsyncGPUReadback.Request(_start, 0, r => Got(s, r, s.start));
            AsyncGPUReadback.Request(_raw, 0, r => Got(s, r, s.raw));
            AsyncGPUReadback.Request(_mask, 0, r => Got(s, r, s.mask));
        }

        private static void Got(Shot s, AsyncGPUReadbackRequest r, ushort[] into)
        {
            s.left--;
            if (r.hasError) { s.failed = true; return; }
            var data = r.GetData<ushort>();
            if (data.Length != into.Length) { s.failed = true; return; }
            data.CopyTo(into);
        }

        //--- main thread ------------------------------------------------------------------------------------------

        // GiRaid.Update
        internal static void Tick()
        {
            if (!On)
            {
                if (_start != null && _inFlight.Count == 0 && Volatile.Read(ref _busy) == 0) { Free(); _ring.Clear(); _free.Clear(); _lastFrame = -1; _said = false; _events = 0; }
                else while (_inFlight.Count > 0 && _inFlight.Peek().left <= 0) _inFlight.Dequeue();
                return;
            }
            if (!_said)
            {
                _said = true;
                _saidAt = Time.unscaledTime;
                _shots = _skipped = _noMask = _mismFrames = _mismNotes = 0;
                _mismSum = _tracedSum = 0;
                _mismWorst = 0f;
                Plugin.MyLog.LogInfo("[TraceSix] Sun shadow flicker: watching (each time a shadow drops out for a frame to three, a line here; "
                    + MaxEvents + " at most).");
            }
            // one frame at a time on the other thread: the ring is its own while it runs
            if (Volatile.Read(ref _busy) == 0 && _inFlight.Count > 0 && _inFlight.Peek().left <= 0)
            {
                Shot s = _inFlight.Dequeue();
                if (s.failed) _free.Push(s);
                else
                {
                    if (_half == null) MakeHalf();
                    while (_ring.Count >= Kept) { _free.Push(_ring[0]); _ring.RemoveAt(0); }
                    _ring.Add(s);
                    _shots++;
                    Volatile.Write(ref _busy, 1);
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { Look(s); }
                        catch (System.Exception e) { _notes.Enqueue("the search failed: " + e.GetType().Name + " " + e.Message); }
                        finally { Volatile.Write(ref _busy, 0); }
                    });
                }
            }
            while (_notes.TryDequeue(out string note)) if (_events < MaxEvents) Plugin.MyLog.LogInfo("[TraceSix] Sun shadow flicker: " + note);
            while (_found.TryDequeue(out Found hit)) Say(hit);
            if (Time.unscaledTime - _saidAt > 30f)
            {
                _saidAt = Time.unscaledTime;
                Plugin.MyLog.LogInfo("[TraceSix] Sun shadow flicker: " + _shots + " frames looked at (" + _skipped + " not), " + _events + " flash(es) so far, "
                    + _noMask + " frame(s) without a shadow mask; ray answers that don't fit the frame's ray starts: " + _mismSum + " of " + _tracedSum
                    + " samples, in " + _mismFrames + " frame(s), the worst " + _mismWorst.ToString("F1") + "% of a frame's.");
            }
        }

        private static void Say(Found hit)
        {
            if (_events >= MaxEvents || hit.frame - _lastLogged < 10) return;
            _lastLogged = hit.frame;
            _events++;
            Shot s = hit.shot;
            var b = new StringBuilder("[TraceSix] Sun shadow flicker: frame ").Append(hit.frame).Append(", lit for ").Append(hit.length).Append(" frame(s) - ")
                .Append(hit.byRays ? "the RAYS said lit" : "the rays said " + (hit.raysThen == Shade ? "shade" : "nothing") + ", only the finished MASK was lit")
                .Append(hit.byRays ? hit.maskThen == Shade ? " (the mask kept the shadow: not seen)" : hit.maskThen == Lit ? " (and the mask: seen)" : "" : "")
                .Append("; ").Append((100f * hit.texels * 4f / Mathf.Max(hit.total, 1)).ToString("F1")).Append("% of the picture, ")
                .Append((100 * hit.x0 / s.gw)).Append("-").Append(100 * hit.x1 / s.gw).Append("% across ").Append(100 * hit.y0 / s.gh).Append("-")
                .Append(100 * hit.y1 / s.gh).Append("% up, ").Append(hit.dist.ToString("F1")).Append(" m away at ").Append(hit.at.ToString("F2"))
                .Append("; its surface was ").Append((hit.moved * 100f).ToString("F1")).Append(" cm off the frame before's")
                .Append("; start/answer there before, then, after: ").Append(hit.codes).Append("; blocked ").Append(Metres(hit.before)).Append(" up the sun before, ").Append(Metres(hit.after)).Append(" after");
            b.Append(". That frame: ").Append(s.doors).Append(" door part(s) and ").Append(s.trees).Append(" tree(s) moved, ").Append(s.wind)
                .Append(" bent by the wind, ").Append(s.slots).Append(" tree(s) into or out of the wind, ").Append(s.retaken)
                .Append(" mesh(es) taken out of the game's shadow again, shadow distance ").Append(s.shadowDistance.ToString("F0")).Append(" m.");
            b.Append("\n    on: ");
            Names(b, hit.at, 0.15f + 0.01f * hit.dist, false);
            if (hit.before > 0f) { b.Append("\n    blocked by: "); Names(b, hit.at + hit.sun * hit.before, 0.1f + 0.05f * hit.before, true); }
            Plugin.MyLog.LogInfo(b.ToString());
        }

        private static string Metres(float t) => t > 0f ? t.ToString(t < 10f ? "F2" : "F0") + " m" : t == 0f ? "right at the start" : "not at all";

        // The meshes whose bounds hold p, smallest first: the drawn ones round a surface, or the ray-traced scene's at a blocker.
        private static void Names(StringBuilder b, Vector3 p, float slack, bool traced)
        {
            _near.Clear();
            GiSunWorld.Holding(p, slack, traced, _near);
            _near.Sort((l, r) => l.bounds.size.sqrMagnitude.CompareTo(r.bounds.size.sqrMagnitude));
            if (_near.Count == 0) { b.Append("no listed mesh"); return; }
            for (int i = 0; i < _near.Count && i < 5; i++)
            {
                MeshRenderer m = _near[i];
                b.Append(i > 0 ? "; '" : "'").Append(m.name).Append("' (").Append(m.bounds.size.magnitude.ToString("F1")).Append(" m").Append(m.isVisible ? ", drawn" : ", not drawn")
                    .Append(m.enabled ? "" : ", off").Append(m.forceRenderingOff ? ", hidden" : "").Append(GiRtTrees.IsTree(m) ? ", a tree" : "").Append(")");
            }
            if (_near.Count > 5) b.Append("; + ").Append(_near.Count - 5).Append(" more");
            _near.Clear();
        }

        private static void Free()
        {
            foreach (RenderTexture rt in new[] { _start, _raw, _mask }) if (rt != null) { rt.Release(); Object.Destroy(rt); }
            _start = _raw = _mask = null;
            _taking = false;
        }

        //--- the search (its own thread) --------------------------------------------------------------------------

        private static void MakeHalf()
        {
            var t = new float[65536];
            for (int i = 0; i < t.Length; i++) t[i] = Mathf.HalfToFloat((ushort)i);
            _half = t;
        }

        private static void Look(Shot s)
        {
            int n = s.gw * s.gh, surfaces = 0, noMask = 0;
            s.traced = s.mismatched = 0;
            for (int i = 0; i < n; i++)
            {
                float w = _half[s.start[i * 4 + 3]], raw = _half[s.raw[i]], mask = _half[s.mask[i]];
                bool ray = w > 0.5f && w < 1.5f;
                s.x[i] = _half[s.start[i * 4]] + s.cam.x;
                s.y[i] = _half[s.start[i * 4 + 1]] + s.cam.y;
                s.z[i] = _half[s.start[i * 4 + 2]] + s.cam.z;
                s.rays[i] = !ray ? None : raw < -0.5f ? Shade : raw > 0.7f ? Lit : None;
                s.seen[i] = !ray ? None : mask < 0f ? None : mask < 0.3f ? Shade : mask > 0.7f ? Lit : None;
                if (ray) surfaces++;
                // (CSSun: start w 3 = no ray, its answer -0.25; w 1 / 2 = a ray, never -0.25)
                if (w > 0.5)
                {
                    bool skipCode = raw < -0.1f && raw > -0.5f, noRay = w > 2.5f;
                    s.traced++;
                    if (skipCode != noRay) s.mismatched++;
                }
                if (mask < -0.5f) noMask++;
            }
            if (noMask == n)
            {
                Interlocked.Increment(ref _noMask);
                _notes.Enqueue("frame " + s.frame + ": the game drew NO sun shadow mask, so the rays' shadow never went in (shadow distance "
                    + s.shadowDistance.ToString("F0") + " m).");
            }
            if (s.mismatched > 0)
            {
                float share = 100f * s.mismatched / Mathf.Max(s.traced, 1);
                _mismFrames++;
                _mismSum += s.mismatched;
                if (share > _mismWorst) _mismWorst = share;
                if (share > 1f && _mismNotes++ < 20)
                    _notes.Enqueue("frame " + s.frame + ": " + share.ToString("F1") + "% of the ray answers (" + s.mismatched + " of " + s.traced
                        + ") don't fit this frame's ray starts - answers to another frame's.");
            }
            _tracedSum += s.traced;
            if (_flip == 0) _flip = Orient(s);
            if (_flip == 0 || surfaces < 1000) return;
            int c = _ring.Count - 1;
            for (int len = 1; len <= 3; len++)
            {
                int m = c - len, p = m - 1;
                if (p < 0) break;
                if (_ring[c].frame - _ring[p].frame != len + 1 || _ring[p].gh != s.gh) break;   // (a frame between is missing)
                if (Flash(_ring[p], _ring[m], _ring[c], len, true, surfaces)) return;
                if (Flash(_ring[p], _ring[m], _ring[c], len, false, surfaces)) return;
            }
        }

        // Which way the pictures' rows run: each sample's own start must land on it
        private static int Orient(Shot s)
        {
            int up = 0, down = 0;
            for (int y = 2; y < s.gh - 2; y += 7)
                for (int x = 2; x < s.gw - 2; x += 7)
                {
                    int i = y * s.gw + x;
                    if (s.rays[i] == None || !Project(s, s.x[i], s.y[i], s.z[i], 1, out int px, out int py)) continue;
                    if (Mathf.Abs(py - y) <= 2 && Mathf.Abs(px - x) <= 2) up++;
                    if (Mathf.Abs(s.gh - 1 - py - y) <= 2 && Mathf.Abs(px - x) <= 2) down++;
                }
            if (up + down < 50) return 0;
            if (Mathf.Max(up, down) < 2 * Mathf.Min(up, down)) return 0;
            return up > down ? 1 : -1;
        }

        private static bool Project(Shot s, float x, float y, float z, int flip, out int px, out int py)
        {
            Matrix4x4 m = s.vp;
            px = py = 0;
            float w = m.m30 * x + m.m31 * y + m.m32 * z + m.m33;
            if (w < 0.05f) return false;
            float u = (m.m00 * x + m.m01 * y + m.m02 * z + m.m03) / w * 0.5f + 0.5f, v = (m.m10 * x + m.m11 * y + m.m12 * z + m.m13) / w * 0.5f + 0.5f;
            if (flip < 0) v = 1f - v;
            px = (int)(u * s.gw); py = (int)(v * s.gh);
            return u >= 0f && v >= 0f && px < s.gw && py < s.gh;
        }

        // Sample (x, y) and its neighbours all `want` (those without a ray left out)
        private static bool Solid(byte[] st, int gw, int gh, int x, int y, byte want)
        {
            if (x < 1 || y < 1 || x >= gw - 1 || y >= gh - 1 || st[y * gw + x] != want) return false;
            for (int j = -1; j <= 1; j++)
                for (int i = -1; i <= 1; i++)
                {
                    byte v = st[(y + j) * gw + x + i];
                    if (v != None && v != want) return false;
                }
            return true;
        }

        // Where world point (x, y, z) is in shot s: the sample there, only when it is the same surface (-1: not)
        private static int At(Shot s, float x, float y, float z, out int px, out int py)
        {
            if (!Project(s, x, y, z, _flip, out px, out py)) return -1;
            int i = py * s.gw + px;
            float dx = s.x[i] - x, dy = s.y[i] - y, dz = s.z[i] - z;
            float ex = x - s.cam.x, ey = y - s.cam.y, ez = z - s.cam.z;
            float d = Mathf.Sqrt(ex * ex + ey * ey + ez * ez), tol = 0.05f + 4f * s.footprint * d;
            return dx * dx + dy * dy + dz * dz < tol * tol ? i : -1;
        }

        private static readonly List<int> _hits = new List<int>(), _group = new List<int>();
        private static byte[] _mark = new byte[0];

        // Places lit in shot m (and, by the caller's order, for `len` frames) that lay in solid shade in p before and c after
        private static bool Flash(Shot p, Shot m, Shot c, int len, bool byRays, int surfaces)
        {
            byte[] sp = byRays ? p.rays : p.seen, sm = byRays ? m.rays : m.seen, sc = byRays ? c.rays : c.seen;
            int gw = m.gw, gh = m.gh;
            _hits.Clear();
            for (int y = 2; y < gh - 2; y += 2)
                for (int x = 2; x < gw - 2; x += 2)
                {
                    int i = y * gw + x;
                    if (sm[i] != Lit || !Solid(sm, gw, gh, x, y, Lit)) continue;
                    float wx = m.x[i], wy = m.y[i], wz = m.z[i];
                    if (At(p, wx, wy, wz, out int ax, out int ay) < 0 || !Solid(sp, gw, gh, ax, ay, Shade)) continue;
                    if (At(c, wx, wy, wz, out ax, out ay) < 0 || !Solid(sc, gw, gh, ax, ay, Shade)) continue;
                    _hits.Add(i);
                }
            if (_hits.Count < MinTexels) return false;
            // the largest group of them that hang together
            if (_mark.Length != gw * gh) _mark = new byte[gw * gh];
            foreach (int i in _hits) _mark[i] = 1;
            int best = -1, bestN = 0;
            for (int h = 0; h < _hits.Count; h++)
            {
                if (_mark[_hits[h]] != 1) continue;
                int n0 = Grow(_hits[h], gw, gh);
                if (n0 > bestN) { bestN = n0; best = _hits[h]; }
            }
            if (bestN < MinTexels) { foreach (int i in _hits) _mark[i] = 0; return false; }
            foreach (int i in _hits) _mark[i] = 1;
            Grow(best, gw, gh);
            var hit = new Found { frame = m.frame, length = len, texels = bestN, total = surfaces, byRays = byRays, shot = m, sun = m.sun, x0 = gw, y0 = gh };
            double mx = 0, my = 0;
            foreach (int i in _group)
            {
                int x = i % gw, y = i / gw;
                mx += x; my += y;
                hit.x0 = Mathf.Min(hit.x0, x); hit.x1 = Mathf.Max(hit.x1, x);
                hit.y0 = Mathf.Min(hit.y0, y); hit.y1 = Mathf.Max(hit.y1, y);
            }
            mx /= _group.Count; my /= _group.Count;
            int mid = _group[0];
            double near = 1e18;
            foreach (int i in _group)
            {
                double ex = i % gw - mx, ey = i / gw - my;
                if (ex * ex + ey * ey < near) { near = ex * ex + ey * ey; mid = i; }
            }
            foreach (int i in _hits) _mark[i] = 0;
            hit.at = new Vector3(m.x[mid], m.y[mid], m.z[mid]);
            hit.dist = (hit.at - m.cam).magnitude;
            hit.raysThen = m.rays[mid];
            hit.maskThen = m.seen[mid];
            int ip = At(p, hit.at.x, hit.at.y, hit.at.z, out _, out _), ic = At(c, hit.at.x, hit.at.y, hit.at.z, out _, out _);
            hit.codes = Code(p, ip) + ", " + Code(m, mid) + ", " + Code(c, ic);
            hit.before = ip < 0 ? -1f : Blocker(p, ip);
            hit.after = ic < 0 ? -1f : Blocker(c, ic);
            if (ip >= 0)
            {
                // how far the surface lies off the frame before's, along its facing there
                Vector3 o = P(p, ip), n1 = Vector3.Cross(P(p, ip + 1) - o, P(p, ip + gw) - o);
                hit.moved = n1.sqrMagnitude > 1e-12f ? Vector3.Dot(hit.at - o, n1.normalized) : 0f;
            }
            _found.Enqueue(hit);
            return true;
        }

        private static int Grow(int from, int gw, int gh)
        {
            _group.Clear();
            _group.Add(from);
            _mark[from] = 2;
            for (int g = 0; g < _group.Count; g++)
            {
                int x = _group[g] % gw, y = _group[g] / gw;
                for (int j = -4; j <= 4; j += 2)
                    for (int i = -4; i <= 4; i += 2)
                    {
                        int nx = x + i, ny = y + j;
                        if (nx < 0 || ny < 0 || nx >= gw || ny >= gh) continue;
                        int k = ny * gw + nx;
                        if (_mark[k] != 1) continue;
                        _mark[k] = 2;
                        _group.Add(k);
                    }
            }
            return _group.Count;
        }

        private static string Code(Shot s, int i) => i < 0 ? "-" : _half[s.start[i * 4 + 3]].ToString("F0") + "/" + _half[s.raw[i]].ToString("F2");

        private static Vector3 P(Shot s, int i) => i < s.x.Length ? new Vector3(s.x[i], s.y[i], s.z[i]) : Vector3.zero;

        // CSSun's answer (TraceSixProbesRt SunBlocker): how far up the sun the blocker is; -1 = not blocked
        private static float Blocker(Shot s, int i)
        {
            float raw = _half[s.raw[i]];
            return raw < -0.5f ? (Mathf.Pow(2f, Mathf.Floor((-raw - 1f) * 0.5f) / 12f) - 1f) * 0.05f : -1f;
        }
    }
}
