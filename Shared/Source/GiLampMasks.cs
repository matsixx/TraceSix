using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // Point lights shaped by a cube cookie. The game's light pass multiplies their light by the cube's alpha, and most of the cube is
    // dark: the Lab's work lights let 4.5 % through, its glow sticks 14.5 %, the exit signs 11 %.
    //   The shaders' lamp table (GiLamps) has no cubes. A cube that is mostly one beam goes in as a spot, with a cookie of its own drawn
    // from the cube; any other as an even light of the cube's mean. Read back from the GPU once a cookie (they are not readable).
    internal static class GiLampMasks
    {
        internal sealed class Mask
        {
            public bool ready;            // false: still being read, the lamp waits
            public float even = 1f;       // the share of the light that gets through, over all directions
            public Texture2D tile;        // a beam's cookie, null = no beam
            public Vector3 axis, up;      // a beam's, in the light's own space
            public float cosHalf, gain;   // gain: makes up for what lies outside the beam's cone
            public bool Dark => even < 0.002f;
        }

        private const int Size = 64;                               // texels a side, of a face and of a beam's cookie
        private const float Whole = 0.9f, Most = 0.75f;            // a beam: the narrowest cone with this much of the light, else the widest with that
        private static readonly int[] Halves = { 30, 40, 50, 60, 70, 75 };
        private static readonly Dictionary<int, Mask> _masks = new Dictionary<int, Mask>();
        private static int _raid;

        public static void Reset()
        {
            _raid++;
            foreach (Mask m in _masks.Values) if (m.tile != null) Object.Destroy(m.tile);
            _masks.Clear();
        }

        // null = not a cube.
        public static Mask Of(Texture cookie)
        {
            if (cookie == null || cookie.dimension != TextureDimension.Cube) return null;
            if (_masks.TryGetValue(cookie.GetInstanceID(), out Mask m)) return m;
            _masks[cookie.GetInstanceID()] = m = new Mask();
            Begin(cookie, m);
            return m;
        }

        private static void Begin(Texture cookie, Mask m)
        {
            string name = cookie.name;
            bool alpha = GiUnity.HasAlpha(cookie.graphicsFormat);
            int raid = _raid, left = 6;
            bool failed = false;
            var faces = new byte[6][];
            var copies = new Texture2D[6];
            Texture2D flat = null;   // a face as it is: the engine converts a cube's face into another cube only
            try
            {
                var cube = cookie as Cubemap;
                if (cube == null) throw new System.InvalidOperationException("it is drawn by the game");
                flat = new Texture2D(cube.width, cube.width, cube.format, false, true) { name = "TraceSix Lamp Mask Copy", hideFlags = HideFlags.DontSave };
                var copy = new CommandBuffer { name = "TraceSix Lamp Mask" };
                for (int f = 0; f < 6; f++)
                {
                    int face = f;
                    copies[f] = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true) { name = "TraceSix Lamp Mask Face", hideFlags = HideFlags.DontSave };
                    copy.Clear();
                    copy.CopyTexture(cube, f, 0, flat, 0, 0);
                    Graphics.ExecuteCommandBuffer(copy);
                    if (!GiUnity.Convert(flat, 0, copies[f], 0)) throw new System.InvalidOperationException("its format " + cookie.graphicsFormat + " could not be converted");
                    AsyncGPUReadback.Request(copies[f], 0, r =>
                    {
                        if (r.hasError) failed = true;
                        else
                        {
                            var d = r.GetData<byte>();
                            var got = new byte[Size * Size * 4];
                            for (int i = 0; i < got.Length && i < d.Length; i++) got[i] = d[i];
                            faces[face] = got;
                        }
                        Object.Destroy(copies[face]);
                        if (--left > 0 || m.ready) return;
                        if (failed) Unread(name, m, "the GPU did not answer");
                        else if (raid == _raid) Make(name, m, faces, alpha);
                    });
                }
                copy.Dispose();
            }
            catch (System.Exception e) { Unread(name, m, e.Message); }
            finally { if (flat != null) Object.Destroy(flat); }
        }

        private static void Unread(string name, Mask m, string why)
        {
            m.ready = true;
            Plugin.MyLog.LogWarning("[TraceSix] Lamps: the cube cookie '" + name + "' could not be read (" + why + "); its lamps are taken as lighting every way alike.");
        }

        private static void Make(string name, Mask m, byte[][] faces, bool alpha)
        {
            // (a one-channel texture may come back in alpha whatever its format says)
            for (int f = 0; f < 6 && !alpha; f++) for (int i = 3; i < faces[f].Length && !alpha; i += 4) alpha = faces[f][i] < 255;
            int channel = alpha ? 3 : 0;
            float all = 0f, sphere = 0f;
            Vector3 lobe = Vector3.zero;
            for (int f = 0; f < 6; f++)
                for (int y = 0; y < Size; y++)
                    for (int x = 0; x < Size; x++)
                    {
                        Vector3 d = Towards(f, x, y, out float solid);
                        float e = faces[f][(y * Size + x) * 4 + channel] / 255f * solid;
                        sphere += solid;
                        all += e;
                        lobe += d * e;
                    }
            m.even = all / sphere;
            float inside = 0f;
            int half = 0;
            if (!m.Dark && lobe.magnitude > 1e-4f * all)
            {
                m.axis = lobe.normalized;
                var within = new float[Halves.Length];
                var cos = new float[Halves.Length];
                for (int h = 0; h < Halves.Length; h++) cos[h] = Mathf.Cos(Halves[h] * Mathf.Deg2Rad);
                for (int f = 0; f < 6; f++)
                    for (int y = 0; y < Size; y++)
                        for (int x = 0; x < Size; x++)
                        {
                            float c = Vector3.Dot(Towards(f, x, y, out float solid), m.axis);
                            float e = faces[f][(y * Size + x) * 4 + channel] / 255f * solid;
                            for (int h = 0; h < Halves.Length; h++) if (c >= cos[h]) within[h] += e;
                        }
                for (int h = 0; h < Halves.Length && half == 0; h++)
                    if (within[h] >= (h < Halves.Length - 1 ? Whole : Most) * all) { half = Halves[h]; inside = within[h] / all; m.cosHalf = cos[h]; }
            }
            if (half > 0) Beam(m, faces, channel, inside, Mathf.Tan(half * Mathf.Deg2Rad));
            m.ready = true;
            Plugin.LogDetail("[TraceSix] Lamps: the cube cookie '" + name + "' lets " + (m.even * 100f).ToString("F1") + " % of a lamp's light through: "
                + (m.tile != null ? "taken as a beam of " + half * 2 + " degrees, " + (inside * 100f).ToString("F0") + " % of it." : "taken as that much light every way alike."));
        }

        // The beam's cookie, as the shader reads a spot's (LampAt): across = cross(up, axis), v along cross(axis, across), its square's
        // side at the cone's edge.
        private static void Beam(Mask m, byte[][] faces, int channel, float inside, float tan)
        {
            const int Fine = 3;
            Vector3 other = Mathf.Abs(m.axis.y) < 0.9f ? Vector3.up : Vector3.forward;
            m.up = (other - m.axis * Vector3.Dot(other, m.axis)).normalized;
            Vector3 across = Vector3.Cross(m.up, m.axis).normalized, along = Vector3.Cross(m.axis, across);
            var px = new Color32[Size * Size];
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    float sum = 0f;
                    for (int s = 0; s < Fine * Fine; s++)
                    {
                        float a = (x + (s % Fine + 0.5f) / Fine) / Size * 2f - 1f, b = (y + (s / Fine + 0.5f) / Fine) / Size * 2f - 1f;
                        if (a * a + b * b < 1f) sum += Through(faces, channel, m.axis + across * (a * tan) + along * (b * tan));
                    }
                    byte v = (byte)Mathf.Clamp(sum / (Fine * Fine) + 0.5f, 0f, 255f);
                    px[y * Size + x] = new Color32(v, v, v, v);
                }
            m.tile = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true) { name = "TraceSix Lamp Mask Beam", hideFlags = HideFlags.DontSave };
            m.tile.SetPixels32(px);
            m.tile.Apply(false, false);
            m.gain = 1f / inside;
        }

        // The direction of a face's texel (row 0 = the top, as D3D has cube faces) and its solid angle, not scaled.
        private static Vector3 Towards(int face, int x, int y, out float solid)
        {
            float u = (x + 0.5f) / Size * 2f - 1f, v = (y + 0.5f) / Size * 2f - 1f;
            float r = 1f / Mathf.Sqrt(1f + u * u + v * v);
            solid = r * r * r;
            switch (face)
            {
                case 0: return new Vector3(1f, -v, -u) * r;
                case 1: return new Vector3(-1f, -v, u) * r;
                case 2: return new Vector3(u, 1f, v) * r;
                case 3: return new Vector3(u, -1f, -v) * r;
                case 4: return new Vector3(u, -v, 1f) * r;
                default: return new Vector3(-u, -v, -1f) * r;
            }
        }

        // The cube towards d, 0 - 255, blended between the texels of its face.
        private static float Through(byte[][] faces, int channel, Vector3 d)
        {
            float ax = Mathf.Abs(d.x), ay = Mathf.Abs(d.y), az = Mathf.Abs(d.z), u, v, most;
            int f;
            if (ax >= ay && ax >= az) { f = d.x > 0f ? 0 : 1; most = ax; u = d.x > 0f ? -d.z : d.z; v = -d.y; }
            else if (ay >= az) { f = d.y > 0f ? 2 : 3; most = ay; u = d.x; v = d.y > 0f ? d.z : -d.z; }
            else { f = d.z > 0f ? 4 : 5; most = az; u = d.z > 0f ? d.x : -d.x; v = -d.y; }
            float x = Mathf.Clamp((u / most * 0.5f + 0.5f) * Size - 0.5f, 0f, Size - 1f), y = Mathf.Clamp((v / most * 0.5f + 0.5f) * Size - 0.5f, 0f, Size - 1f);
            int x0 = (int)x, y0 = (int)y, x1 = Mathf.Min(x0 + 1, Size - 1), y1 = Mathf.Min(y0 + 1, Size - 1);
            byte[] t = faces[f];
            float top = Mathf.Lerp(t[(y0 * Size + x0) * 4 + channel], t[(y0 * Size + x1) * 4 + channel], x - x0);
            float low = Mathf.Lerp(t[(y1 * Size + x0) * 4 + channel], t[(y1 * Size + x1) * 4 + channel], x - x0);
            return Mathf.Lerp(top, low, y - y0);
        }
    }
}
