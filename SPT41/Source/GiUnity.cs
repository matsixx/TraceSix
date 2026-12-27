// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TraceSix.Source
{
    // Engine calls the shared code makes that need another way in one of the SPT versions: SPT50 has the same methods. Here each is
    // Unity's own call and nothing else.
    internal static class GiUnity
    {
        //--- objects ---------------------------------------------------------------------------------------------
        // Every object of a type that is loaded, switched off ones and assets included / that is in a loaded scene
        public static T[] FindAll<T>() where T : Object => Resources.FindObjectsOfTypeAll<T>();
        public static T[] FindInScenes<T>() where T : Object => Object.FindObjectsOfType<T>();
        public static T[] FindInScenes<T>(bool switchedOffToo) where T : Object => Object.FindObjectsOfType<T>(switchedOffToo);
        public static T FindOne<T>() where T : Object => Object.FindObjectOfType<T>();
        public static T[] LoadAll<T>(AssetBundle bundle) where T : Object => bundle.LoadAllAssets<T>();

        // The components of a type on this object and everything under it, in place of what the list held
        public static void Under<T>(this Component root, bool switchedOffToo, List<T> into) => root.GetComponentsInChildren(switchedOffToo, into);
        public static void Under<T>(this GameObject root, bool switchedOffToo, List<T> into) => root.GetComponentsInChildren(switchedOffToo, into);

        // Its own class, for the log
        public static string Class(this object thing) => thing.GetType().Name;
        public static bool Same(object a, object b) => ReferenceEquals(a, b);

        // The game's shaders and materials TraceSix swaps out and puts back later: SPT 5.0 would free them meanwhile.
        [Conditional("SPT50")] public static void Hold(this Object thing) { }
        [Conditional("SPT50")] public static void LetGo(this Object thing) { }

        //--- arrays and lists the game hands over -------------------------------------------------------------------
        public static T[] Copied<T>(this T[] from) => from;
        public static List<T> Listed<T>(this List<T> from) => from;
        public static int PlaceIn<T>(T[] array, T thing) => System.Array.IndexOf(array, thing);
        public static void Materials(this Renderer renderer, List<Material> into) => renderer.GetSharedMaterials(into);

        // Sky light: channel (rgb), coefficient (0 - 8)
        public static float At(this ref SphericalHarmonicsL2 sh, int channel, int coefficient) => sh[channel, coefficient];
        public static void Put(this ref SphericalHarmonicsL2 sh, int channel, int coefficient, float value) => sh[channel, coefficient] = value;

        //--- cameras -------------------------------------------------------------------------------------------------
        public static bool Stereo(this Camera camera) => camera.stereoEnabled;
        public static Plane[] Planes(Camera camera) => GeometryUtility.CalculateFrustumPlanes(camera);
        public static void Planes(Matrix4x4 viewProjection, Plane[] into) => GeometryUtility.CalculateFrustumPlanes(viewProjection, into);

        //--- to the GPU -----------------------------------------------------------------------------------------------
        public static void Upload<T>(this ComputeBuffer buffer, T[] data) where T : struct => buffer.SetData(data);
        public static void Upload<T>(this ComputeBuffer buffer, List<T> data) where T : struct => buffer.SetData(data);
        public static void Upload<T>(this ComputeBuffer buffer, T[] data, int from, int to, int count) where T : struct => buffer.SetData(data, from, to, count);
        public static void Upload<T>(this GraphicsBuffer buffer, T[] data) where T : struct => buffer.SetData(data);
        public static void Upload<T>(this GraphicsBuffer buffer, List<T> data) where T : struct => buffer.SetData(data);
        public static void Upload<T>(this GraphicsBuffer buffer, T[] data, int from, int to, int count) where T : struct => buffer.SetData(data, from, to, count);
        public static void Upload<T>(this Texture2D texture, T[] data) where T : struct => texture.SetPixelData(data, 0);

        public static void SetGlobals(int id, Vector4[] values) => Shader.SetGlobalVectorArray(id, values);
        public static void SetGlobals(string name, Matrix4x4[] values) => Shader.SetGlobalMatrixArray(name, values);
        public static void SetGlobals(this CommandBuffer commands, int id, Vector4[] values) => commands.SetGlobalVectorArray(id, values);
        public static void SetGlobals(this CommandBuffer commands, int id, float[] values) => commands.SetGlobalFloatArray(id, values);
        public static void SetGlobals(this CommandBuffer commands, string name, Matrix4x4[] values) => commands.SetGlobalMatrixArray(name, values);

        public static void Indices(this Mesh mesh, List<int> indices, MeshTopology topology, int submesh, bool bounds) => mesh.SetIndices(indices, topology, submesh, bounds);

        //--- back from the GPU, waiting for it -------------------------------------------------------------------------
        public static void Read<T>(this GraphicsBuffer buffer, T[] into) where T : struct => buffer.GetData(into);
        // A mesh's own buffers (Dispose them), and as D3D knows them for the native side
        public static GraphicsBuffer VertexBuffer(this Mesh mesh, int stream) => mesh.GetVertexBuffer(stream);
        public static GraphicsBuffer IndexBuffer(this Mesh mesh) => mesh.GetIndexBuffer();
        public static GraphicsBuffer SkinnedBuffer(this SkinnedMeshRenderer skin) => skin.GetVertexBuffer();
        public static System.IntPtr VertexPointer(this Mesh mesh, int stream) => mesh.GetNativeVertexBufferPtr(stream);
        public static System.IntPtr IndexPointer(this Mesh mesh) => mesh.GetNativeIndexBufferPtr();
        public static bool Valid(this ComputeBuffer buffer) => buffer.IsValid();

        //--- what the GPU can do ----------------------------------------------------------------------------------------
        public static bool CanWrite(RenderTextureFormat format) => SystemInfo.SupportsRandomWriteOnRenderTextureFormat(format);
        public static bool CanBlend(RenderTextureFormat format) => SystemInfo.SupportsBlendingOnRenderTextureFormat(format);
        public static bool HasAlpha(GraphicsFormat format) => GraphicsFormatUtility.HasAlphaChannel(format);
        // false = it could not be converted
        public static bool Convert(Texture from, int fromSlice, Texture to, int toSlice) => Graphics.ConvertTexture(from, fromSlice, to, toSlice);
    }
}
