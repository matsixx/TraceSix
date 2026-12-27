// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppInterop.Runtime.Runtime;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TraceSix.Source
{
    // Engine calls the shared code makes that need another way in one of the SPT versions: SPT41 has the same methods, there Unity's
    // own calls. In this one the game's code is native and a plugin sees its objects through wrappers.
    internal static class GiUnity
    {
        private const int CachedPointer = 0x10;                 // UnityEngine.Object.m_CachedPtr
        private const int ArrayHeader = 4;                      // an il2cpp array's header, in pointers

        //--- what the build puts in place of plain C# (FitToGame.targets) -------------------------------------------
        // "is" and "as": a wrapper is one of the DECLARED type, so C#'s own never find a derived one (a Renderer that is a
        // MeshRenderer). This asks the game's object itself.
        public static T AsGame<T>(object thing) where T : Il2CppObjectBase => thing is Il2CppObjectBase known ? known.TryCast<T>() : null;
        // new Dictionary / HashSet with the game's objects as keys
        public static Dictionary<TKey, TValue> Table<TKey, TValue>() where TKey : Il2CppObjectBase => new Dictionary<TKey, TValue>(SameObject<TKey>.Test);
        public static HashSet<T> Set<T>() where T : Il2CppObjectBase => new HashSet<T>(SameObject<T>.Test);

        //--- objects ---------------------------------------------------------------------------------------------
        // Unity's own "is it gone" test, without the call into the game (for loops over thousands of objects).
        public static unsafe bool Gone(this Object thing) =>
            ReferenceEquals(thing, null) || *(IntPtr*)(thing.Pointer + CachedPointer) == IntPtr.Zero;

        // Every object of a type that is loaded, switched off ones and assets included / that is in a loaded scene
        public static T[] FindAll<T>() where T : Object => Typed<T>(Resources.FindObjectsOfTypeAll(TypeOf<T>.Type));
        public static T[] FindInScenes<T>() where T : Object => FindInScenes<T>(false);
        public static T[] FindInScenes<T>(bool switchedOffToo) where T : Object => Typed<T>(Object.FindObjectsOfType(TypeOf<T>.Type, switchedOffToo));
        public static T FindOne<T>() where T : Object
        {
            T[] found = FindInScenes<T>();
            return found.Length > 0 ? found[0] : null;
        }

        // (kept: Unity can't see that a plugin still uses them and would free them as the map changes)
        public static T[] LoadAll<T>(AssetBundle bundle) where T : Object
        {
            T[] loaded = Typed<T>(bundle.LoadAllAssets(TypeOf<T>.Type));
            foreach (T thing in loaded) thing.Kept();
            return loaded;
        }

        private static class TypeOf<T> where T : Il2CppObjectBase
        {
            public static readonly Il2CppSystem.Type Type = Il2CppType.Of<T>();
        }

        // The components of a type on this object and everything under it, in place of what the list held
        public static void Under<T>(this Component root, bool switchedOffToo, List<T> into) where T : Component =>
            root.GetComponentsInChildren(TypeOf<T>.Type, switchedOffToo).Fill<Component, T>(into);
        public static void Under<T>(this GameObject root, bool switchedOffToo, List<T> into) where T : Component => root.transform.Under(switchedOffToo, into);

        // Its own class, for the log (GetType() gives the declared one)
        public static string Class(this Il2CppSystem.Object thing) => thing.GetIl2CppType().Name;
        public static bool Same(Il2CppObjectBase a, Il2CppObjectBase b) =>
            ReferenceEquals(a, b) || !ReferenceEquals(a, null) && !ReferenceEquals(b, null) && a.Pointer == b.Pointer;

        // For shaders, meshes, materials and textures TraceSix makes or loads: never freed as unused.
        public static T Kept<T>(this T thing) where T : Object
        {
            if (thing != null) thing.hideFlags |= HideFlags.DontUnloadUnusedAsset;
            return thing;
        }

        // The game's shaders and materials TraceSix swaps out and puts back later: kept until as many LetGo as Hold. One that was kept
        // already (by the game or another mod) stays as it is.
        private static readonly Dictionary<IntPtr, int> _held = new Dictionary<IntPtr, int>();
        public static void Hold(this Object thing)
        {
            if (thing == null) return;
            if (!_held.TryGetValue(thing.Pointer, out int times) && (thing.hideFlags & HideFlags.DontUnloadUnusedAsset) != 0) return;
            _held[thing.Pointer] = times + 1;
            thing.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        }

        public static void LetGo(this Object thing)
        {
            if (ReferenceEquals(thing, null) || !_held.TryGetValue(thing.Pointer, out int times)) return;
            if (times > 1)
            {
                _held[thing.Pointer] = times - 1;
                return;
            }
            _held.Remove(thing.Pointer);
            if (thing != null) thing.hideFlags &= ~HideFlags.DontUnloadUnusedAsset;
        }

        //--- arrays and lists the game hands over -------------------------------------------------------------------
        // An array of plain values, copied in one go (reading it value by value is slow)
        public static T[] Copied<T>(this Il2CppStructArray<T> from) where T : unmanaged => from == null ? null : from.AsSpan().ToArray();

        public static List<T> Listed<T>(this Il2CppSystem.Collections.Generic.List<T> from) where T : Il2CppObjectBase
        {
            var list = new List<T>();
            if (from == null) return list;
            int count = from.Count;
            from._items.Cast<Il2CppReferenceArray<T>>().Fill<T, T>(list);
            if (list.Count > count) list.RemoveRange(count, list.Count - count);
            return list;
        }

        // Where in the array it stands (-1: nowhere)
        public static unsafe int PlaceIn<T>(Il2CppReferenceArray<T> array, T thing) where T : Il2CppObjectBase
        {
            IntPtr* items = (IntPtr*)array.Pointer + ArrayHeader;
            int count = array.Length;
            for (int i = 0; i < count; i++)
                if (items[i] == thing.Pointer) return i;
            return -1;
        }

        // A renderer's materials, slot by slot (null where one is missing), in place of what the list held
        public static void Materials(this Renderer renderer, List<Material> into) => renderer.sharedMaterials.Fill<Material, Material>(into);

        private static unsafe void Fill<TFrom, T>(this Il2CppReferenceArray<TFrom> from, List<T> into) where TFrom : Il2CppObjectBase where T : Il2CppObjectBase
        {
            into.Clear();
            if (from == null) return;
            int count = from.Length;
            IntPtr* items = (IntPtr*)from.Pointer + ArrayHeader;
            for (int i = 0; i < count; i++) into.Add(items[i] != IntPtr.Zero ? Il2CppObjectPool.Get<T>(items[i]) : null);
            GC.KeepAlive(from);
        }

        private static unsafe T[] Typed<T>(Il2CppReferenceArray<Object> from) where T : Object
        {
            if (from == null) return Array.Empty<T>();
            int count = from.Length;
            var typed = new T[count];
            IntPtr* items = (IntPtr*)from.Pointer + ArrayHeader;
            for (int i = 0; i < count; i++)
                if (items[i] != IntPtr.Zero) typed[i] = Il2CppObjectPool.Get<T>(items[i]);
            GC.KeepAlive(from);
            return typed;
        }

        // Sky light: channel (rgb), coefficient (0 - 8)
        public static unsafe float At(this ref SphericalHarmonicsL2 sh, int channel, int coefficient)
        {
            fixed (SphericalHarmonicsL2* start = &sh) return ((float*)start)[channel * 9 + coefficient];
        }

        public static unsafe void Put(this ref SphericalHarmonicsL2 sh, int channel, int coefficient, float value)
        {
            fixed (SphericalHarmonicsL2* start = &sh) ((float*)start)[channel * 9 + coefficient] = value;
        }

        //--- cameras -------------------------------------------------------------------------------------------------
        // Drawn for the headset's eyes? (Camera.stereoEnabled answers wrongly in this game.)
        public static bool Stereo(this Camera camera) => camera.stereoActiveEye != Camera.MonoOrStereoscopicEye.Mono;

        // The six planes of a view
        private static Il2CppStructArray<Plane> _sixPlanes;
        public static Plane[] Planes(Camera camera)
        {
            var planes = new Plane[6];
            Planes(camera.projectionMatrix * camera.worldToCameraMatrix, planes);
            return planes;
        }

        public static void Planes(Matrix4x4 viewProjection, Plane[] into)
        {
            _sixPlanes ??= new Il2CppStructArray<Plane>(6);
            GeometryUtility.CalculateFrustumPlanes(viewProjection, _sixPlanes);
            _sixPlanes.AsSpan().CopyTo(into);
        }

        //--- to the GPU -----------------------------------------------------------------------------------------------
        public static void Upload<T>(this ComputeBuffer buffer, T[] data) where T : unmanaged => buffer.Upload(data, 0, 0, data.Length);
        public static void Upload<T>(this GraphicsBuffer buffer, T[] data) where T : unmanaged => buffer.Upload(data, 0, 0, data.Length);

        public static unsafe void Upload<T>(this ComputeBuffer buffer, T[] data, int from, int to, int count) where T : unmanaged
        {
            if (count == 0) return;
            fixed (T* start = data) buffer.InternalSetNativeData((IntPtr)start, from, to, count, sizeof(T));
        }

        public static unsafe void Upload<T>(this GraphicsBuffer buffer, T[] data, int from, int to, int count) where T : unmanaged
        {
            if (count == 0) return;
            fixed (T* start = data) buffer.InternalSetNativeData((IntPtr)start, from, to, count, sizeof(T));
        }

        public static unsafe void Upload<T>(this ComputeBuffer buffer, List<T> data) where T : unmanaged
        {
            fixed (T* start = CollectionsMarshal.AsSpan(data))
                if (data.Count > 0) buffer.InternalSetNativeData((IntPtr)start, 0, 0, data.Count, sizeof(T));
        }

        public static unsafe void Upload<T>(this GraphicsBuffer buffer, List<T> data) where T : unmanaged
        {
            fixed (T* start = CollectionsMarshal.AsSpan(data))
                if (data.Count > 0) buffer.InternalSetNativeData((IntPtr)start, 0, 0, data.Count, sizeof(T));
        }

        // Into a texture's largest level (Apply still to come)
        public static unsafe void Upload<T>(this Texture2D texture, T[] data) where T : unmanaged
        {
            fixed (T* start = data) texture.SetPixelDataImpl((IntPtr)start, 0, sizeof(T), data.Length, 0);
        }

        // A C# array of a fixed size for a call that takes the game's kind: one game array for each, filled anew every time
        private static readonly ConditionalWeakTable<object, object> _gameArrays = new ConditionalWeakTable<object, object>();
        private static Il2CppStructArray<T> ForGame<T>(T[] values) where T : unmanaged
        {
            if (!_gameArrays.TryGetValue(values, out object kept)) _gameArrays.Add(values, kept = new Il2CppStructArray<T>(values.Length));
            var array = Unsafe.As<Il2CppStructArray<T>>(kept);
            values.CopyTo(array.AsSpan());
            return array;
        }

        // Shader-wide, at once (this game's Shader class has no calls for these two)
        private static CommandBuffer _atOnce;
        private static CommandBuffer AtOnce()
        {
            _atOnce ??= new CommandBuffer { name = "TraceSix Arrays" };
            _atOnce.Clear();
            return _atOnce;
        }

        public static void SetGlobals(int id, Vector4[] values)
        {
            AtOnce().SetGlobals(id, values);
            Graphics.ExecuteCommandBuffer(_atOnce);
        }

        public static void SetGlobals(string name, Vector4[] values) => SetGlobals(Id(name), values);

        public static void SetGlobals(string name, Matrix4x4[] values)
        {
            AtOnce().SetGlobals(name, values);
            Graphics.ExecuteCommandBuffer(_atOnce);
        }

        public static void SetGlobals(this CommandBuffer commands, int id, Vector4[] values) => commands.SetGlobalVectorArray(id, ForGame(values));
        public static void SetGlobals(this CommandBuffer commands, int id, float[] values) => commands.SetGlobalFloatArray(id, ForGame(values));
        public static void SetGlobals(this CommandBuffer commands, string name, Vector4[] values) => commands.SetGlobals(Id(name), values);
        public static void SetGlobals(this CommandBuffer commands, string name, Matrix4x4[] values) => commands.SetGlobalMatrixArray(Id(name), ForGame(values));

        private static readonly Dictionary<string, int> _ids = new Dictionary<string, int>();
        private static int Id(string name) => _ids.TryGetValue(name, out int id) ? id : _ids[name] = Shader.PropertyToID(name);

        public static void Indices(this Mesh mesh, List<int> indices, MeshTopology topology, int submesh, bool bounds) =>
            mesh.SetIndices(indices.ToArray(), topology, submesh, bounds);

        //--- back from the GPU, waiting for it -------------------------------------------------------------------------
        public static unsafe void Read<T>(this GraphicsBuffer buffer, T[] into) where T : unmanaged
        {
            if (into.Length == 0) return;
            fixed (T* start = into)
            {
                var bytes = new UnityEngine.Bindings.ManagedSpanWrapper(start, into.Length * sizeof(T));
                GraphicsBuffer.InternalGetData_Injected(buffer.m_Ptr, ref bytes, 0, 0, into.Length, sizeof(T));
            }
        }

        // A mesh's own buffers (null: it has none; Dispose them). Never by GetVertexBuffer / GetIndexBuffer: this game lacks them, and
        // the mod loader's stand-ins wrap the engine's pointer as if it were a game object - reading from that crashes the game, past
        // any catch. Here a game object of its own gets the pointer.
        public static GraphicsBuffer VertexBuffer(this Mesh mesh, int stream) => BufferOf(mesh, (engine, at) => Mesh.GetVertexBufferImpl_Injected(engine, at), stream);
        public static GraphicsBuffer IndexBuffer(this Mesh mesh) => BufferOf(mesh, (engine, _) => Mesh.GetIndexBufferImpl_Injected(engine));
        public static GraphicsBuffer SkinnedBuffer(this SkinnedMeshRenderer skin) => BufferOf(skin, (engine, _) => SkinnedMeshRenderer.GetVertexBufferImpl_Injected(engine));
        private static GraphicsBuffer BufferOf(Object thing, Func<IntPtr, int, IntPtr> ask, int stream = 0)
        {
            if (thing.Gone()) return null;
            IntPtr buffer;
            try { buffer = ask(thing.m_CachedPtr, stream); }
            catch (Exception) { return null; }   // (the engine throws where there is none)
            if (buffer == IntPtr.Zero) return null;
            return new GraphicsBuffer(IL2CPP.il2cpp_object_new(Il2CppClassPointerStore<GraphicsBuffer>.NativeClassPtr)) { m_Ptr = buffer };
        }

        // ... as D3D knows them, for the native side
        public static IntPtr VertexPointer(this Mesh mesh, int stream) => PointerOf(mesh.VertexBuffer(stream));
        public static IntPtr IndexPointer(this Mesh mesh) => PointerOf(mesh.IndexBuffer());
        private static IntPtr PointerOf(GraphicsBuffer buffer)
        {
            if (buffer == null) return IntPtr.Zero;
            IntPtr pointer = buffer.GetNativeBufferPtr();
            buffer.Dispose();
            return pointer;
        }

        public static bool Valid(this ComputeBuffer buffer) => buffer.m_Ptr != IntPtr.Zero;

        //--- what the GPU can do ----------------------------------------------------------------------------------------
        // (the game has no calls for the first two; every GPU it runs on can)
        public static bool CanWrite(RenderTextureFormat format) => true;
        public static bool CanBlend(RenderTextureFormat format) => true;
        public static bool HasAlpha(GraphicsFormat format) => GraphicsFormatUtility.GetAlphaComponentCount(format) > 0;
        // false = it could not be converted. (Here a failure is thrown: the answer cannot be relied on in this game.)
        public static bool Convert(Texture from, int fromSlice, Texture to, int toSlice)
        {
            Graphics.ConvertTexture(from, fromSlice, to, toSlice);
            return true;
        }
    }

    // Long lists read over many frames: how much of a frame one may take.
    internal sealed class FrameShare
    {
        private const float Most = 6f;   // ms
        private readonly System.Diagnostics.Stopwatch _since = System.Diagnostics.Stopwatch.StartNew();

        // true once a frame's share is used up: yield, then go on
        public bool Used
        {
            get
            {
                if (_since.Elapsed.TotalMilliseconds < Most) return false;
                _since.Reset();
                return true;
            }
        }

        public void Next() => _since.Start();
    }

    // The game's objects as keys: told apart by the object they stand for, not by the wrapper.
    internal sealed class SameObject<T> : IEqualityComparer<T> where T : Il2CppObjectBase
    {
        public static readonly SameObject<T> Test = new SameObject<T>();
        public bool Equals(T a, T b) => ReferenceEquals(a, b) || !ReferenceEquals(a, null) && !ReferenceEquals(b, null) && a.Pointer == b.Pointer;
        public int GetHashCode(T of) => of.Pointer.GetHashCode();
    }
}
