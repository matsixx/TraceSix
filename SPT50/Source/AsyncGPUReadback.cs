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
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // Stand-ins, by Unity's own names, for its AsyncGPUReadback: the engine of SPT 5.0 has none.

    // What came back: the asked part's texels, slice by slice
    internal sealed class AsyncGPUReadbackRequest
    {
        public bool done, hasError;
        public int width, height, layerCount;
        internal byte[] bytes;

        public NativeArray<T> GetData<T>(int layer = 0) where T : unmanaged
        {
            int each = bytes.Length / layerCount;
            return new NativeArray<T>(MemoryMarshal.Cast<byte, T>(new ReadOnlySpan<byte>(bytes, layer * each, each)));
        }

        // Nothing to wait for: the copy is on its way to the GPU already, so the texture may go.
        public void WaitForCompletion() { }
    }

    internal readonly ref struct NativeArray<T> where T : unmanaged
    {
        private readonly ReadOnlySpan<T> _values;
        public NativeArray(ReadOnlySpan<T> values) => _values = values;
        public int Length => _values.Length;
        public T this[int index] => _values[index];
        public T[] ToArray() => _values.ToArray();
        public void CopyTo(T[] into) => _values.CopyTo(into);
    }

    // Textures and buffers read back from the GPU a few frames later, without waiting for it, by TraceSix's own native part
    // (native/GISixReadback.h). The answer comes in GiHost.Frame.
    internal static class AsyncGPUReadback
    {
        private const string Dll = "TraceSixRT";
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr RbEventFunc();
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr RbTexture(IntPtr texture, int mip, int x, int width, int y, int height, int z, int depth);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr RbBuffer(IntPtr buffer, int first, int bytes);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int RbState(IntPtr request, out IntPtr bytes, out int size, out int bytesPerTexel, out int format);
        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern void RbFree(IntPtr request);

        private const int EventCopy = 1, EventLook = 2;
        private const int DxgiRgba16Typeless = 9, DxgiRgba16Float = 10, DxgiRgba8First = 27, DxgiRgba8Last = 32,
            DxgiBgra8First = 87, DxgiBgra8Last = 93;
        private const float GiveUpAfter = 20f;   // s: a request in a command buffer that never ran

        private sealed class Waiting
        {
            public IntPtr Native;
            public AsyncGPUReadbackRequest Request;
            public TextureFormat? Want;
            public Action<AsyncGPUReadbackRequest> Then;
            public float Asked;
        }

        private static readonly List<Waiting> _waiting = new List<Waiting>();
        private static bool _tried, _ready, _saidFormat;
        private static IntPtr _func;
        private static CommandBuffer _look, _single;

        public static bool Supported
        {
            get
            {
                if (_tried) return _ready;
                _tried = true;
                if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 || !GiRt.LoadNative()) return false;
                _func = RbEventFunc();
                _look = new CommandBuffer { name = "TraceSix Readback" };
                _look.IssuePluginEventAndData(_func, EventLook, IntPtr.Zero);
                _single = new CommandBuffer { name = "TraceSix Readback Copy" };
                return _ready = _func != IntPtr.Zero;
            }
        }

        // Without a format the texels come as the texture holds them.
        public static AsyncGPUReadbackRequest Request(Texture texture, int mip, Action<AsyncGPUReadbackRequest> then) => Whole(texture, mip, null, then);
        public static AsyncGPUReadbackRequest Request(Texture texture, int mip, TextureFormat want) => Whole(texture, mip, want, null);

        public static AsyncGPUReadbackRequest Request(Texture texture, int mip, int x, int width, int y, int height, int z, int depth, TextureFormat want,
            Action<AsyncGPUReadbackRequest> then) => Part(texture, mip, x, width, y, height, z, depth, want, then);

        public static AsyncGPUReadbackRequest Request(GraphicsBuffer buffer, int bytes, int from) => OfBuffer(Supported ? buffer.GetNativeBufferPtr() : IntPtr.Zero, from, bytes, null);

        public static AsyncGPUReadbackRequest Request(ComputeBuffer buffer, Action<AsyncGPUReadbackRequest> then) =>
            OfBuffer(Supported ? NativeOf(buffer) : IntPtr.Zero, 0, buffer.count * buffer.stride, then);

        // Read at that place in a command buffer that runs once
        public static void RequestAsyncReadback(this CommandBuffer commands, Texture texture, Action<AsyncGPUReadbackRequest> then) =>
            Request(commands, Supported ? NativeOf(texture) : IntPtr.Zero, 0, 0, texture.width, 0, texture.height, 0, 1, null, then, out _);

        // Asking for the native side makes the game wait for its render thread: once for each texture and each buffer. (A texture made
        // anew is another object in TraceSix; the game's buffers come in a new wrapper each time.)
        private sealed class NativeTexture { public IntPtr Pointer; }
        private static readonly ConditionalWeakTable<Texture, NativeTexture> _textures = new ConditionalWeakTable<Texture, NativeTexture>();
        private static readonly Dictionary<(IntPtr, IntPtr), IntPtr> _buffers = new Dictionary<(IntPtr, IntPtr), IntPtr>();

        private static IntPtr NativeOf(Texture texture)
        {
            NativeTexture native = _textures.GetValue(texture, _ => new NativeTexture());
            if (native.Pointer == IntPtr.Zero) native.Pointer = texture.GetNativeTexturePtr();
            return native.Pointer;
        }

        private static IntPtr NativeOf(ComputeBuffer buffer)
        {
            var key = (buffer.Pointer, buffer.m_Ptr);
            if (_buffers.TryGetValue(key, out IntPtr native)) return native;
            if (_buffers.Count > 3) _buffers.Clear();
            return _buffers[key] = buffer.GetNativeBufferPtr();
        }

        private static AsyncGPUReadbackRequest Whole(Texture texture, int mip, TextureFormat? want, Action<AsyncGPUReadbackRequest> then) =>
            Part(texture, mip, 0, Mathf.Max(1, texture.width >> mip), 0, Mathf.Max(1, texture.height >> mip), 0, 1, want, then);

        private static AsyncGPUReadbackRequest Part(Texture texture, int mip, int x, int width, int y, int height, int z, int depth, TextureFormat? want,
            Action<AsyncGPUReadbackRequest> then)
        {
            AsyncGPUReadbackRequest request = Request(null, Supported ? texture.GetNativeTexturePtr() : IntPtr.Zero, mip, x, width, y, height, z, depth, want, then, out IntPtr native);
            Send(native);
            return request;
        }

        private static AsyncGPUReadbackRequest OfBuffer(IntPtr buffer, int from, int bytes, Action<AsyncGPUReadbackRequest> then)
        {
            var request = new AsyncGPUReadbackRequest { width = bytes, height = 1, layerCount = 1 };
            IntPtr native = Supported ? RbBuffer(buffer, from, bytes) : IntPtr.Zero;
            Wait(native, request, null, then);
            Send(native);
            return request;
        }

        private static AsyncGPUReadbackRequest Request(CommandBuffer buffer, IntPtr texture, int mip, int x, int width, int y, int height, int z, int depth,
            TextureFormat? want, Action<AsyncGPUReadbackRequest> then, out IntPtr native)
        {
            var request = new AsyncGPUReadbackRequest { width = width, height = height, layerCount = depth };
            native = Supported ? RbTexture(texture, mip, x, width, y, height, z, depth) : IntPtr.Zero;
            Wait(native, request, want, then);
            if (native != IntPtr.Zero) buffer?.IssuePluginEventAndData(_func, EventCopy, native);
            return request;
        }

        private static void Wait(IntPtr native, AsyncGPUReadbackRequest request, TextureFormat? want, Action<AsyncGPUReadbackRequest> then) =>
            _waiting.Add(new Waiting { Native = native, Request = request, Want = want, Then = then, Asked = Time.realtimeSinceStartup });

        private static void Send(IntPtr native)
        {
            if (native == IntPtr.Zero) return;
            _single.Clear();
            _single.IssuePluginEventAndData(_func, EventCopy, native);
            Graphics.ExecuteCommandBuffer(_single);
        }

        // GiHost.Frame, every frame
        public static void Tick()
        {
            if (_waiting.Count == 0) return;
            int count = _waiting.Count;   // (an answer may ask for the next)
            for (int i = 0; i < count; i++)
            {
                Waiting waiting = _waiting[i];
                if (!Answered(waiting)) continue;
                _waiting[i] = null;
                waiting.Request.done = true;
                try
                {
                    waiting.Then?.Invoke(waiting.Request);
                }
                catch (Exception error)
                {
                    Plugin.MyLog.LogError("[TraceSix] " + error);
                }
            }
            _waiting.RemoveAll(waiting => waiting == null);
            if (_ready && _waiting.Count > 0) Graphics.ExecuteCommandBuffer(_look);
        }

        private static bool Answered(Waiting waiting)
        {
            AsyncGPUReadbackRequest request = waiting.Request;
            if (waiting.Native == IntPtr.Zero)
            {
                request.hasError = true;
                return true;
            }
            int state = RbState(waiting.Native, out IntPtr bytes, out int size, out int bytesPerTexel, out int format);
            if (state == 0)
            {
                // (its memory stays: the event may still come)
                request.hasError = Time.realtimeSinceStartup - waiting.Asked > GiveUpAfter;
                return request.hasError;
            }
            request.hasError = state < 0;
            if (!request.hasError)
            {
                request.bytes = new byte[size];
                Marshal.Copy(bytes, request.bytes, 0, size);
                if (waiting.Want.HasValue) Convert(request, waiting.Want.Value, bytesPerTexel, format);
            }
            RbFree(waiting.Native);
            return true;
        }

        private static void Convert(AsyncGPUReadbackRequest request, TextureFormat want, int bytesPerTexel, int format)
        {
            bool half = format == DxgiRgba16Typeless || format == DxgiRgba16Float;
            bool rgba8 = format >= DxgiRgba8First && format <= DxgiRgba8Last;
            if (want == TextureFormat.RGBAHalf && half || want == TextureFormat.RGBA32 && rgba8) return;
            if (want == TextureFormat.RGBA32 && half)
            {
                ReadOnlySpan<Half> from = MemoryMarshal.Cast<byte, Half>(request.bytes);
                var to = new byte[from.Length];
                for (int i = 0; i < to.Length; i++) to[i] = (byte)(Math.Clamp((float)from[i], 0f, 1f) * 255f + 0.5f);
                request.bytes = to;
                return;
            }
            if (want == TextureFormat.RGBA32 && format >= DxgiBgra8First && format <= DxgiBgra8Last)
            {
                byte[] texels = request.bytes;
                for (int i = 0; i + 3 < texels.Length; i += 4) (texels[i], texels[i + 2]) = (texels[i + 2], texels[i]);
                return;
            }
            request.hasError = true;
            if (_saidFormat) return;
            _saidFormat = true;
            Plugin.MyLog.LogWarning("[TraceSix] Readback: a texture of format " + format + " (" + bytesPerTexel + " bytes a texel) was asked for as " + want + ": not known.");
        }
    }
}
