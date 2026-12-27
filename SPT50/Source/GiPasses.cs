// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes;
using RenderStackStructure.Core;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // Something TraceSix does for one camera, around each of its renders: here the stand-in for the component it is on SPT 4.1, with
    // the same private messages (Awake, OnPreCull, OnPreRender, OnPostRender, OnDisable, OnDestroy). GiPasses calls them.
    internal abstract class GiCameraPass
    {
        internal Camera On;
        internal int Errors;
        internal Action PreCull, PreRender, PostRender, Disabled, Destroyed;

        internal void Begin(Camera camera)
        {
            On = camera;
            PreCull = Message("OnPreCull");
            PreRender = Message("OnPreRender");
            PostRender = Message("OnPostRender");
            Disabled = Message("OnDisable");
            Destroyed = Message("OnDestroy");
            Message("Awake")?.Invoke();
        }

        private Action Message(string name) =>
            GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes)?.CreateDelegate<Action>(this);

        // The camera, or another pass on it
        protected T GetComponent<T>() where T : class => typeof(T) == typeof(Camera) ? (T)(object)On : GiPasses.Find<T>(On);

        protected bool isActiveAndEnabled => On.isActiveAndEnabled;

        protected static void Destroy(UnityEngine.Object thing) => UnityEngine.Object.Destroy(thing);
    }

    // The game's own cameras are driven by its renderer (GiRenderStackPatches); another mod's camera (TraceSixApi) by a
    // GiForeignCamera on it. SPT41 has Get, Add, AddForeign and Remove too.
    internal static class GiPasses
    {
        private sealed class CameraPasses
        {
            public Camera Camera;
            public bool Active;
            public readonly List<GiCameraPass> Passes = new List<GiCameraPass>();
        }

        private const int MostErrors = 20;
        private static readonly Dictionary<IntPtr, CameraPasses> All = new Dictionary<IntPtr, CameraPasses>();
        private static readonly List<IntPtr> _gone = new List<IntPtr>();

        public static T Get<T>(Camera camera) where T : GiCameraPass => Find<T>(camera);

        internal static T Find<T>(Camera camera) where T : class
        {
            if (camera == null || !All.TryGetValue(camera.Pointer, out CameraPasses on)) return null;
            foreach (GiCameraPass pass in on.Passes)
                if (pass is T wanted) return wanted;
            return null;
        }

        public static T Add<T>(Camera camera) where T : GiCameraPass, new()
        {
            if (!All.TryGetValue(camera.Pointer, out CameraPasses on))
                All[camera.Pointer] = on = new CameraPasses { Camera = camera, Active = camera.isActiveAndEnabled };
            var pass = new T();
            on.Passes.Add(pass);
            pass.Begin(camera);
            return pass;
        }

        public static T AddForeign<T>(Camera camera) where T : GiCameraPass, new()
        {
            if (!GiSlots.IsGameCamera(camera)) GiForeignCamera.Drive(camera);
            return Add<T>(camera);
        }

        public static void Remove(GiCameraPass pass)
        {
            foreach (KeyValuePair<IntPtr, CameraPasses> entry in All)
            {
                if (!entry.Value.Passes.Remove(pass)) continue;
                End(pass);
                if (entry.Value.Passes.Count == 0) All.Remove(entry.Key);
                return;
            }
        }

        // Before a camera culls, before it draws, after it has drawn
        public static void PreCull(Camera camera) => Each(camera, pass => pass.PreCull);
        public static void PreRender(Camera camera) => Each(camera, pass => pass.PreRender);
        public static void PostRender(Camera camera) => Each(camera, pass => pass.PostRender);

        private static void Each(Camera camera, Func<GiCameraPass, Action> message)
        {
            if (!All.TryGetValue(camera.Pointer, out CameraPasses on)) return;
            on.Active = true;
            for (int i = 0; i < on.Passes.Count; i++)
            {
                GiCameraPass pass = on.Passes[i];
                if (pass.Errors >= MostErrors) continue;
                try
                {
                    message(pass)?.Invoke();
                }
                catch (Exception error)
                {
                    Failed(pass, error);
                }
            }
        }

        // Every frame: the cameras switched off since, and the ones gone.
        public static void Tick()
        {
            _gone.Clear();
            foreach (KeyValuePair<IntPtr, CameraPasses> entry in All)
            {
                CameraPasses on = entry.Value;
                if (on.Camera.Gone())
                {
                    _gone.Add(entry.Key);
                    continue;
                }
                bool active = on.Camera.isActiveAndEnabled;
                if (on.Active && !active)
                    foreach (GiCameraPass pass in on.Passes) Try(pass, pass.Disabled);
                on.Active = active;
            }
            foreach (IntPtr camera in _gone) Drop(camera);
        }

        // The game is about to let go of this camera's renderer: the passes and their buffers go first.
        public static void Released(Camera camera)
        {
            if (!ReferenceEquals(camera, null)) Drop(camera.Pointer);
        }

        private static void Drop(IntPtr camera)
        {
            if (!All.Remove(camera, out CameraPasses on)) return;
            foreach (GiCameraPass pass in on.Passes) End(pass);
        }

        private static void End(GiCameraPass pass)
        {
            Try(pass, pass.Disabled);
            Try(pass, pass.Destroyed);
        }

        private static void Try(GiCameraPass pass, Action message)
        {
            try
            {
                message?.Invoke();
            }
            catch (Exception error)
            {
                Plugin.MyLog.LogWarning("[TraceSix] Clean-up of " + pass.GetType().Name + ": " + error.Message);
            }
        }

        private static void Failed(GiCameraPass pass, Exception error)
        {
            pass.Errors++;
            Plugin.MyLog.LogError("[TraceSix] " + pass.GetType().Name + " on '" + pass.On.name + "': " + error);
            Try(pass, pass.Disabled);
            if (pass.Errors >= MostErrors)
                Plugin.MyLog.LogError("[TraceSix] " + pass.GetType().Name + ": too many errors, off for this camera.");
        }
    }

    // Where TraceSix's command buffers go in a camera's render. The game puts its passes in named slots (RenderStack
    // injection points) and keeps the order inside one camera event itself, so a buffer of ours goes in a slot too; on a
    // camera the game's renderer does not run, straight on the camera event.
    internal static class GiSlots
    {
        // The slot that comes last among those of its camera event which must run before ours
        private static readonly Dictionary<CameraEvent, string> SlotOf = new Dictionary<CameraEvent, string>
        {
            { CameraEvent.BeforeReflections, "StaticDecals" },
            { CameraEvent.BeforeLighting, "StencilShadows" },
            { CameraEvent.AfterLighting, "AmbientLight" },
            { CameraEvent.BeforeImageEffectsOpaque, "BeforeImageEffectsOpaque" },
            { CameraEvent.AfterImageEffectsOpaque, "TubeLights" },
            { CameraEvent.AfterForwardAlpha, "AfterForwardAlpha" },
            { CameraEvent.AfterEverything, "AfterEverything" },
        };

        private sealed class GameCamera
        {
            public CameraRenderer Renderer;
            public FeatureContext Context;
            public readonly Dictionary<Type, object> Features = new Dictionary<Type, object>();
            public readonly Dictionary<string, InjectionPoint> Points = new Dictionary<string, InjectionPoint>();
        }

        private static readonly Dictionary<IntPtr, GameCamera> GameCameras = new Dictionary<IntPtr, GameCamera>();

        // Every render of a camera of the game's renderer
        public static void Known(Camera camera, CameraRenderer renderer)
        {
            if (GameCameras.TryGetValue(camera.Pointer, out GameCamera known) && known.Renderer.Pointer == renderer.Pointer) return;
            GameCameras[camera.Pointer] = new GameCamera { Renderer = renderer, Context = renderer._context };
        }

        public static void Forget(Camera camera)
        {
            if (!ReferenceEquals(camera, null)) GameCameras.Remove(camera.Pointer);
        }

        public static bool IsGameCamera(Camera camera) => camera != null && GameCameras.ContainsKey(camera.Pointer);

        // The game's renderer of this camera; null for another mod's camera.
        public static FeatureContext ContextOf(Camera camera) =>
            camera != null && GameCameras.TryGetValue(camera.Pointer, out GameCamera of) ? of.Context : null;

        // What the game's renderer runs on this camera (its ambient, its reflections ...); null = not on this one.
        public static T FeatureOn<T>(Camera camera) where T : Il2CppObjectBase
        {
            if (camera == null || !GameCameras.TryGetValue(camera.Pointer, out GameCamera of)) return null;
            if (of.Features.TryGetValue(typeof(T), out object known)) return (T)known;
            T found = null;
            var all = of.Renderer._renderers;
            for (int i = 0; i < all.Count && found == null; i++) found = all[i].TryCast<T>();
            of.Features[typeof(T)] = found;
            return found;
        }

        public static void AddCommandBuffer(Camera camera, CameraEvent cameraEvent, CommandBuffer buffer)
        {
            if (!GameCameras.TryGetValue(camera.Pointer, out GameCamera of))
            {
                camera.AddCommandBuffer(cameraEvent, buffer);
                return;
            }
            string name = buffer.name;
            of.Context.AddCommandBuffer(Point(of, SlotOf[cameraEvent]), buffer);
            buffer.name = name;   // (the game puts its own mark before it each time)
        }

        public static void RemoveCommandBuffer(Camera camera, CameraEvent cameraEvent, CommandBuffer buffer)
        {
            if (GameCameras.TryGetValue(camera.Pointer, out GameCamera of))
                of.Context.RemoveCommandBuffer(Point(of, SlotOf[cameraEvent]), buffer);
            else
                camera.RemoveCommandBuffer(cameraEvent, buffer);
        }

        // What the game's renderer draws in a slot of this camera (the first buffer there); null = nothing.
        public static CommandBuffer DrawnIn(Camera camera, string slot)
        {
            if (camera == null || !GameCameras.TryGetValue(camera.Pointer, out GameCamera of)) return null;
            foreach (var entry in of.Context._renderOrderManager._map)
            {
                if (entry.Key.name != slot) continue;
                var drawn = entry.Value._containers;   // (every slot of the same camera event)
                for (int i = 0; i < drawn.Count; i++)
                    if (drawn[i].Point.Pointer == entry.Key.Pointer) return drawn[i].Buffer;
                return null;
            }
            return null;
        }

        private static InjectionPoint Point(GameCamera of, string slot)
        {
            if (of.Points.TryGetValue(slot, out InjectionPoint known)) return known;
            foreach (var entry in of.Context._renderOrderManager._map)
                if (entry.Key.name == slot) return of.Points[slot] = entry.Key;
            throw new InvalidOperationException("the game's render slot '" + slot + "' was not found");
        }
    }
}
