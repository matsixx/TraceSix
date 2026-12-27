// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Unity.IL2CPP;
using UnityEngine;

namespace TraceSix.Source
{
    // Stand-ins, by Unity's own names, for what SPT 4.1's GiRaid has as a MonoBehaviour: its Update every frame, and routines spread
    // over frames that behave as Unity's do (one that waits for another goes on in the frame that one ends in; stopping it leaves
    // the other running; one that fails ends there).
    internal sealed class Coroutine
    {
        internal IEnumerator Work;
        internal bool Ended;
        internal Func<bool> Holds;          // what it waits for: true = not yet
        internal Coroutine Inner, Outer;    // the one it waits for, the one that waits for it
        internal int Round;                 // the frame it last went on in
    }

    internal sealed class WaitForSeconds
    {
        internal readonly float Seconds;
        public WaitForSeconds(float seconds) => Seconds = seconds;
    }

    internal sealed class WaitForSecondsRealtime
    {
        internal readonly float Seconds;
        public WaitForSecondsRealtime(float seconds) => Seconds = seconds;
    }

    internal abstract class GiHost
    {
        private const int MostErrors = 20;
        private readonly List<Coroutine> _running = new List<Coroutine>();
        private Action _update;
        private int _errors, _round;

        internal static void Run<T>(BasePlugin plugin) where T : GiHost, new()
        {
            var host = new T();
            host._update = typeof(T).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic, Type.EmptyTypes).CreateDelegate<Action>(host);
            GiFrames.Host = host;
            plugin.AddComponent<GiFrames>();
        }

        protected virtual void BeforeUpdate() { }

        internal void Frame()
        {
            try
            {
                BeforeUpdate();
                Step();
                AsyncGPUReadback.Tick();
                GiPasses.Tick();
                _update();
            }
            catch (Exception error)
            {
                if (_errors++ < MostErrors) Plugin.MyLog.LogError("[TraceSix] " + error);
            }
        }

        // Runs it to its first yield at once.
        public Coroutine StartCoroutine(IEnumerator work)
        {
            var routine = new Coroutine { Work = work };
            _running.Add(routine);
            Advance(routine);
            return routine;
        }

        public void StopCoroutine(Coroutine routine)
        {
            if (routine == null || routine.Ended) return;
            routine.Ended = true;
            (routine.Work as IDisposable)?.Dispose();
        }

        private void Step()
        {
            _round++;
            int count = _running.Count;   // (one started meanwhile has had its first step)
            for (int i = 0; i < count; i++)
            {
                Coroutine routine = _running[i];
                if (routine.Ended || routine.Inner != null || routine.Round == _round || routine.Holds != null && routine.Holds()) continue;
                Advance(routine);
            }
            _running.RemoveAll(routine => routine.Ended);
        }

        private void Advance(Coroutine routine)
        {
            routine.Round = _round;
            routine.Holds = null;
            routine.Inner = null;
            try
            {
                while (routine.Work.MoveNext())
                {
                    if (routine.Ended) return;   // stopped from inside
                    if (Waits(routine, routine.Work.Current)) return;
                }
                if (routine.Ended) return;
                StopCoroutine(routine);
            }
            catch (Exception error)
            {
                Plugin.MyLog.LogError("[TraceSix] " + error);
                StopCoroutine(routine);
                return;
            }
            Coroutine outer = routine.Outer;
            if (outer != null && !outer.Ended && outer.Inner == routine) Advance(outer);
        }

        // Sets what a routine yielded as what it waits for. False = that is over already: it goes on at once.
        private bool Waits(Coroutine routine, object yielded)
        {
            switch (yielded)
            {
                case IEnumerator work:
                    return Waits(routine, StartCoroutine(work));
                case Coroutine inner:
                    if (inner.Ended) return false;
                    routine.Inner = inner;
                    inner.Outer = routine;
                    return true;
                case WaitForSeconds wait:
                    float end = Time.time + wait.Seconds;
                    routine.Holds = () => Time.time < end;
                    return true;
                case WaitForSecondsRealtime wait:
                    float realEnd = Time.realtimeSinceStartup + wait.Seconds;
                    routine.Holds = () => Time.realtimeSinceStartup < realEnd;
                    return true;
                case AsyncOperation operation:
                    routine.Holds = () => !operation.isDone;
                    return true;
                default:
                    return true;   // (null: the next frame)
            }
        }
    }

    // On an object of BepInEx's: Unity's every-frame message, passed on
    internal class GiFrames : MonoBehaviour
    {
        internal static GiHost Host;

        public GiFrames(IntPtr pointer) : base(pointer) { }

        private void Update() => Host.Frame();
    }

    // The loader's input, as SPT 4.1's has it
    internal static class UnityInput
    {
        internal sealed class Keys
        {
            public bool GetKeyDown(KeyCode key) => Input.GetKeyDown(key);
            public bool GetKey(KeyCode key) => Input.GetKey(key);
        }

        internal static readonly Keys Current = new Keys();
    }
}
