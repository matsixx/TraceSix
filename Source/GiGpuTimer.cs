// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "Log GPU Time": the GPU's own time (D3D11 timestamps, native/GISixRTTimer.h) of each of TraceSix's command buffers and
    // of spans of the raid camera's render (its G-buffer, its light pass, the whole render), each eye in VR. Frame times read
    // on the CPU (SixBench) move in the headset's frame rate steps; these don't. The camera's buffers named "TraceSix..."
    // are bracketed by marker buffers, put back in place whenever the camera's lists change; Graphics.ExecuteCommandBuffer
    // runs are timed through Run. Spans include whatever else runs inside them (other mods' buffers at those events).
    // GetCommandBuffers hands back new C# objects each call: buffers are told apart by NAME, never by reference (by reference
    // the markers went unrecognised and were added again every frame).
    internal static class GiGpuTimer
    {
        private const string Dll = "TraceSixRT";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr RtTimerEventFunc();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int RtTimerSetup(IntPtr anyResource);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RtTimerOn(int on);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int RtTimerRead([Out] double[] ms, [Out] int[] runs, int n, out int dropped);

        private const int MaxSections = 64;   // = the native kSections
        private const int MaxPerEvent = 64;   // more on one camera event = something is piling up: the timer stops
        private const string MarkerPrefix = "GPU Timer: ";
        private const float LogEvery = 10f;
        private const string Whole = "the camera's whole render, BeforeGBuffer to AfterEverything (TraceSix's passes in it included)",
            GBuffer = "the game's G-buffer (its surfaces drawn)",
            Lighting = "the light pass: the game's lamps, sun and their shadow maps (BeforeLighting to AfterLighting)";

        private static bool _tried, _ready, _on, _halted;   // (_halted: the guard stopped it; cleared with the setting off)
        private static IntPtr _func;
        private static CommandBuffer _boundary;
        private static int _whole, _gbuffer, _lighting;
        private static readonly List<string> _names = new List<string>();
        private static readonly Dictionary<string, int> _ids = new Dictionary<string, int>();
        private static readonly List<CommandBuffer> _begin = new List<CommandBuffer>(), _end = new List<CommandBuffer>();
        private static readonly List<CommandBuffer> _want = new List<CommandBuffer>();
        private static readonly double[] _ms = new double[MaxSections];
        private static readonly int[] _runs = new int[MaxSections];
        private static readonly CameraEvent[] Events = (CameraEvent[])Enum.GetValues(typeof(CameraEvent));
        private static Camera _cam;
        private static float _nextLog;
        // Passes inside a block (Pass / PassEnd): "<block> / <pass>", listed under the block, not added to the total twice
        private const string PassSep = " / ";
        private static readonly HashSet<int> _passes = new HashSet<int>();
        private static readonly Dictionary<CommandBuffer, int> _openPass = new Dictionary<CommandBuffer, int>();

        public static bool On => _on;

        // GiRaid.Update, every frame, first: the frame's boundary, then the camera's buffers bracketed.
        public static void Tick()
        {
            bool want = GiConfig.LogGpuTime.Value;
            if (!want) _halted = false;
            if (want && !_tried) Setup();
            want &= _ready && !_halted;
            if (want != _on)
            {
                _on = want;
                RtTimerOn(want ? 1 : 0);
                if (want)
                {
                    RtTimerRead(_ms, _runs, MaxSections, out _);
                    _nextLog = Time.unscaledTime + LogEvery;
                    Plugin.MyLog.LogInfo("[TraceSix] Log GPU Time on: a line every " + LogEvery + " s.");
                }
                else
                {
                    Unwrap(_cam);
                    _cam = null;
                }
            }
            if (!_on) return;
            Graphics.ExecuteCommandBuffer(_boundary);
            Camera cam = GiRaid.Cam;
            if (cam != _cam)
            {
                Unwrap(_cam);
                _cam = cam;
            }
            if (cam != null && !Wrap(cam))
            {
                Plugin.MyLog.LogWarning("[TraceSix] Log GPU Time: more than " + MaxPerEvent + " buffers on one of '" + cam.name
                    + "''s events: its markers taken off and the timer stopped (turn the setting off and on to start again).");
                Unwrap(cam);
                _cam = null;
                _on = false;
                _halted = true;
                RtTimerOn(0);
                return;
            }
            if (Time.unscaledTime >= _nextLog)
            {
                _nextLog = Time.unscaledTime + LogEvery;
                Report();
            }
        }

        // A pass inside a block, while building its buffer: ends the pass open in cb (if any) and starts this one. The block's
        // own name: its camera buffer's, or for a Run "<buffer> (<caller>)". Buffers built while the timer is off get none.
        public static void Pass(CommandBuffer cb, string block, string pass)
        {
            PassEnd(cb);
            if (!_on) return;
            int id = Section(block + PassSep + pass);
            if (id < 0) return;
            _passes.Add(id);
            cb.IssuePluginEvent(_func, 1 + 2 * id);
            _openPass[cb] = id;
        }

        public static void PassEnd(CommandBuffer cb)
        {
            if (!_openPass.TryGetValue(cb, out int id)) return;
            _openPass.Remove(cb);
            cb.IssuePluginEvent(_func, 2 + 2 * id);
        }

        // In place of Graphics.ExecuteCommandBuffer for TraceSix's own runs: timed under the buffer's name and its caller's.
        public static void Run(CommandBuffer cb, [CallerMemberName] string caller = "")
        {
            int id = _on ? Section(cb.name + " (" + caller + ")") : -1;
            if (id >= 0) Graphics.ExecuteCommandBuffer(_begin[id]);
            Graphics.ExecuteCommandBuffer(cb);
            if (id >= 0) Graphics.ExecuteCommandBuffer(_end[id]);
        }

        private static void Setup()
        {
            _tried = true;
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            {
                Plugin.MyLog.LogWarning("[TraceSix] Log GPU Time: D3D11 only (the game runs " + SystemInfo.graphicsDeviceType + ").");
                return;
            }
            try
            {
                if (!GiRt.LoadNative())
                {
                    Plugin.MyLog.LogWarning("[TraceSix] Log GPU Time: needs native/TraceSixRT.dll of this TraceSix (see the line above). Off.");
                    return;
                }
                _func = RtTimerEventFunc();
                var rt = new RenderTexture(4, 4, 0, RenderTextureFormat.ARGB32) { name = "GPU Timer: device", hideFlags = HideFlags.DontSave };
                rt.Create();
                int ok = RtTimerSetup(rt.GetNativeTexturePtr());
                rt.Release();
                UnityEngine.Object.Destroy(rt);
                if (_func == IntPtr.Zero || ok != 1)
                {
                    Plugin.MyLog.LogWarning("[TraceSix] Log GPU Time: the game's D3D11 device wasn't found. Off.");
                    return;
                }
                _boundary = new CommandBuffer { name = "GPU Timer: frame" };
                _boundary.IssuePluginEvent(_func, 0);
                _whole = Section(Whole);
                _gbuffer = Section(GBuffer);
                _lighting = Section(Lighting);
                _ready = true;
            }
            catch (EntryPointNotFoundException)
            {
                Plugin.MyLog.LogWarning("[TraceSix] Log GPU Time: native/TraceSixRT.dll is older than this TraceSix (no timer in it). Off.");
            }
            catch (Exception e)
            {
                Plugin.MyLog.LogWarning("[TraceSix] Log GPU Time: " + e.GetType().Name + ": " + e.Message + ". Off.");
            }
        }

        // A section's id and its two marker buffers (made once a name); -1 past MaxSections.
        private static int Section(string name)
        {
            if (_ids.TryGetValue(name, out int id)) return id;
            if (_names.Count >= MaxSections) return -1;
            id = _names.Count;
            _names.Add(name);
            _ids[name] = id;
            var begin = new CommandBuffer { name = MarkerPrefix + name + " begins" };
            begin.IssuePluginEvent(_func, 1 + 2 * id);
            var end = new CommandBuffer { name = MarkerPrefix + name + " ends" };
            end.IssuePluginEvent(_func, 2 + 2 * id);
            _begin.Add(begin);
            _end.Add(end);
            return id;
        }

        private static bool IsMarker(CommandBuffer b) => b.name != null && b.name.StartsWith(MarkerPrefix, StringComparison.Ordinal);

        // Each event's list as it should be: TraceSix's buffers between their markers, the spans' markers first / last at their
        // events. Put back (all removed, added again in order) only when the names differ. false = a list past MaxPerEvent.
        private static bool Wrap(Camera cam)
        {
            foreach (CameraEvent evt in Events)
            {
                CommandBuffer[] have = cam.GetCommandBuffers(evt);
                if (have.Length > MaxPerEvent) return false;
                _want.Clear();
                if (evt == CameraEvent.BeforeGBuffer) _want.Add(_begin[_whole]);
                if (evt == CameraEvent.AfterGBuffer) _want.Add(_end[_gbuffer]);
                if (evt == CameraEvent.AfterLighting) _want.Add(_end[_lighting]);
                foreach (CommandBuffer b in have)
                {
                    if (IsMarker(b)) continue;
                    int id = b.name != null && b.name.StartsWith("TraceSix", StringComparison.Ordinal) ? Section(b.name) : -1;
                    if (id >= 0) _want.Add(_begin[id]);
                    _want.Add(b);
                    if (id >= 0) _want.Add(_end[id]);
                }
                if (evt == CameraEvent.BeforeGBuffer) _want.Add(_begin[_gbuffer]);
                if (evt == CameraEvent.BeforeLighting) _want.Add(_begin[_lighting]);
                if (evt == CameraEvent.AfterEverything) _want.Add(_end[_whole]);
                if (Same(have, _want)) continue;
                foreach (CommandBuffer b in have) cam.RemoveCommandBuffer(evt, b);
                foreach (CommandBuffer b in _want) cam.AddCommandBuffer(evt, b);
            }
            return true;
        }

        private static bool Same(CommandBuffer[] have, List<CommandBuffer> want)
        {
            if (have.Length != want.Count) return false;
            for (int i = 0; i < have.Length; i++)
                if (have[i].name != want[i].name) return false;
            return true;
        }

        private static void Unwrap(Camera cam)
        {
            if (cam == null) return;
            foreach (CameraEvent evt in Events)
                foreach (CommandBuffer b in cam.GetCommandBuffers(evt))
                    if (IsMarker(b)) cam.RemoveCommandBuffer(evt, b);
        }

        // One line: the frames read since the last, each section's average a frame (heaviest first) and how often it ran.
        private static void Report()
        {
            int frames = RtTimerRead(_ms, _runs, MaxSections, out int dropped);
            if (frames <= 0)
            {
                Plugin.MyLog.LogInfo("[TraceSix] GPU time: no frame read back in the last " + LogEvery + " s" + (dropped > 0 ? " (" + dropped + " thrown away)" : "") + ".");
                return;
            }
            var order = new List<int>();
            double own = 0;
            for (int i = 0; i < _names.Count; i++)
            {
                if (_runs[i] == 0 || _passes.Contains(i)) continue;
                order.Add(i);
                if (i != _whole && i != _gbuffer && i != _lighting) own += _ms[i];
            }
            order.Sort((a, b) => _ms[b].CompareTo(_ms[a]));
            var c = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append("[TraceSix] GPU time a frame (average of ").Append(frames).Append(" frames");
            if (dropped > 0) sb.Append(", ").Append(dropped).Append(" not read");
            sb.Append("; TraceSix ").Append(GiConfig.On ? "on" : "off").Append(", camera '").Append(_cam != null ? _cam.name : "none").Append("'")
              .Append(_cam != null ? ", " + _cam.pixelWidth + "x" + _cam.pixelHeight + (_cam.stereoEnabled ? " an eye (VR)" : "") : "").Append("): TraceSix's own passes ").Append((own / frames).ToString("0.00", c)).Append(" ms");
            var inside = new List<int>();
            foreach (int i in order)
            {
                Line(sb, "\n    ", _names[i], i, frames);
                // its passes, heaviest first
                inside.Clear();
                string block = _names[i] + PassSep;
                foreach (int k in _passes)
                    if (_runs[k] > 0 && _names[k].StartsWith(block, StringComparison.Ordinal)) inside.Add(k);
                inside.Sort((a, b) => _ms[b].CompareTo(_ms[a]));
                foreach (int k in inside) Line(sb, "\n          ", _names[k].Substring(block.Length), k, frames);
            }
            Plugin.MyLog.LogInfo(sb.ToString());
        }

        private static void Line(StringBuilder sb, string indent, string name, int i, int frames)
        {
            var c = CultureInfo.InvariantCulture;
            sb.Append(indent).Append((_ms[i] / frames).ToString("0.00", c)).Append(" ms  ").Append(name)
              .Append("  (x").Append(((double)_runs[i] / frames).ToString("0.#", c)).Append(" a frame)");
        }
    }
}
