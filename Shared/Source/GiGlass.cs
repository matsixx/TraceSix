// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // "See-Through Glass Windows": the map's glass that BSG turned into opaque walls - a material named glass on one
    // of the game's solid 'p0/Reflective/...' shaders (the glass-block walls, 'Factory_glass_tiles_*') - drawn with TraceSix's glass
    // (TraceSixGlass.shader: the game's own look for them, lit as its light pass lights it, see-through and blurred by
    // "Glass Transparency" / "Glass Frost" - TraceSixProbes' GLASS pass) from the raid's
    // set-up, the game's shader and queue put back when it is switched off and when the raid ends.
    // GiGlassCamera draws the panes in a camera's view itself, before the transparents (Visible), and their sun and sky
    // openness are baked at points of the panes, a few rows a frame (Bake). Originals kept by instance id,
    // not by Material (a static reference would keep a finished raid's map loaded). The same glass goes into the ray-traced scene
    // as see-through, tinted geometry (VoxelScene.Add -> GiRt.Place; "Sunlight Through Glass Is Tinted").
    internal static class GiGlass
    {
        private struct Orig { public Shader shader; public int queue; }
        private static readonly Dictionary<int, Orig> _orig = new Dictionary<int, Orig>();
        private static readonly int IdTint = Shader.PropertyToID("_GiGlassTint"), IdFrost = Shader.PropertyToID("_GiGlassFrost"),
            IdAlpha = Shader.PropertyToID("_GiGlassAlpha"), IdGi = Shader.PropertyToID("_GiGlassGi"), IdOneTap = Shader.PropertyToID("_GiGlassOneTap"),
            IdView = Shader.PropertyToID("_GiGlassView"), IdSsr = Shader.PropertyToID("_GiGlassSsr"), IdDeep = Shader.PropertyToID("_GiGlassDeep"),
            IdGSunDir = Shader.PropertyToID("_GiGlassSunDir"), IdGSunCol = Shader.PropertyToID("_GiGlassSunCol"), IdTess = Shader.PropertyToID("_GiGlassTess"),
            IdEnv = Shader.PropertyToID("_GiGlassEnv"), IdEnvHdr = Shader.PropertyToID("_GiGlassEnv_HDR"), IdEnvOn = Shader.PropertyToID("_GiGlassEnvOn"),
            IdTriInfo = Shader.PropertyToID("_GiGlassTriInfo"), IdPts = Shader.PropertyToID("_GiGlassPts"), IdBake = Shader.PropertyToID("_GiGlassBake"),
            IdBakeW = Shader.PropertyToID("_GiGlassBakeW"), IdBakeOn = Shader.PropertyToID("_GiGlassBakeOn"), IdBakeSky = Shader.PropertyToID("_GiGlassBakeSky"),
            IdBakeCam = Shader.PropertyToID("_GiGlassBakeCam"), IdWorldSun = Shader.PropertyToID("_GiSunDir"),
            IdBakeRowSpan = Shader.PropertyToID("_GiGlassBakeRows"),
            IdSkyMap = Shader.PropertyToID("_SsrSkyReflMap"), IdSkyOn = Shader.PropertyToID("_GiSkyReflOn"), IdSkyMaxLod = Shader.PropertyToID("_GiSkyReflMaxLod");
        private static bool _wasOn, _inRaid;
        // the setting, or SixBench's detail run measuring the game's own glass against it (GiTest.GlassOff)
        private static bool Wanted => GiConfig.GlassSeeThrough.Value && !GiTest.GlassOff;
        // The panes drawn with TraceSix's glass: their renderer, the bounds of their part of its mesh, and that part as Unity draws
        // it (a static batch's combined mesh and the renderer's place in it; else the mesh and the renderer's transform) - what
        // GiGlassCamera draws. Scene objects: dropped when the glass goes back or the raid ends.
        internal sealed class Pane
        {
            public Renderer r; public int sub; public Bounds b;
            public Mesh mesh; public int meshSub; public bool batched; public Material mat;
            // its triangles in Tris (BuildTris): first corner, corners, mirrored (their second and third swapped there), all read
            public int ptStart, ptCount; public bool flip, whole;
            // its baked points (BuildBake): first triangle in the triangles' list (-1: none), its rows of the bake texture, the row
            // the next bake starts at; the last frame a camera had it in view
            public int tri0 = -1, row0, rows, bakeAt, seen = -1000;
            // where the camera and the sun were when its points were last all baked in view (zero: never), and for the round under way
            public Vector3 bakedCam, bakedSun, roundCam, roundSun;
            // drawn solid (its material's kind, or a flat window of the building's own in its opening)
            public bool solid;
        }
        private static readonly List<Pane> _panes = new List<Pane>();
        private static readonly Plane[] _planes = new Plane[6], _planes2 = new Plane[6];

        private static bool InFrustum(Plane[] planes, Vector3 c, Vector3 e)
        {
            for (int k = 0; k < 6; k++)
            {
                Vector3 n = planes[k].normal;
                if (n.x * c.x + n.y * c.y + n.z * c.z + planes[k].distance + Mathf.Abs(n.x) * e.x + Mathf.Abs(n.y) * e.y + Mathf.Abs(n.z) * e.z < 0f) return false;
            }
            return true;
        }

        internal static bool Active => _inRaid && _orig.Count > 0 && GiAssets.Glass != null;

        // A pane as GiGlassCamera draws it
        internal struct Shown { public Mesh mesh; public Matrix4x4 m; public Material mat; public int sub, tri0; public float d; public bool solid; }
        private sealed class NearestFirst : IComparer<Shown>
        {
            public int Compare(Shown a, Shown b) => a.d.CompareTo(b.d);
        }
        private static readonly NearestFirst Nearest = new NearestFirst();

        // The panes in a camera's view - inside the eye's frustum (plain C#) and drawn by Unity this frame (isVisible, a call into
        // the engine, asked only of the ones inside: the right level of detail, not culled) - nearest first. nearEye = the nearest
        // glass's view depth: the picture nearer than that is in front of all the glass.
        // (In stereo both eyes' frustums are given and a pane inside either is drawn for each: nothing dropped at an eye's edge
        // whichever eye a callback says it is; the shader drops the triangles out of the eye's own view.)
        internal static void Visible(Camera cam, Matrix4x4 viewProj, Matrix4x4 otherEye, bool twoEyes, List<Shown> list, out float nearEye)
        {
            list.Clear();
            nearEye = float.MaxValue;
            if (_panes.Count == 0) return;
            GiUnity.Planes(viewProj, _planes);
            if (twoEyes) GiUnity.Planes(otherEye, _planes2);
            Transform ct = cam.transform;
            Vector3 cp = ct.position, cf = ct.forward;
            int frame = Time.frameCount;
            for (int i = 0; i < _panes.Count; i++)
            {
                Pane p = _panes[i];
                Vector3 c = p.b.center, e = p.b.extents;
                bool inside = InFrustum(_planes, c, e) || (twoEyes && InFrustum(_planes2, c, e));
                if (!inside || p.mesh == null || p.mat == null || p.r == null || !p.r.isVisible) continue;
                p.seen = frame;
                float dx = Mathf.Max(Mathf.Abs(cp.x - c.x) - e.x, 0f), dy = Mathf.Max(Mathf.Abs(cp.y - c.y) - e.y, 0f), dz = Mathf.Max(Mathf.Abs(cp.z - c.z) - e.z, 0f);
                float eye = Vector3.Dot(c - cp, cf) - (Mathf.Abs(cf.x) * e.x + Mathf.Abs(cf.y) * e.y + Mathf.Abs(cf.z) * e.z);
                if (eye < nearEye) nearEye = eye;
                list.Add(new Shown
                {
                    mesh = p.mesh, m = p.batched ? Matrix4x4.identity : p.r.localToWorldMatrix, mat = p.mat, sub = p.meshSub,
                    tri0 = p.tri0, d = dx * dx + dy * dy + dz * dz, solid = p.solid
                });
            }
            if (list.Count > 1) list.Sort(Nearest);
        }

        // Drawn with TraceSix's see-through glass this raid: in the ray-traced scene as see-through geometry, every ray passing
        // it and the sun's taking its colour (GiRt.Place; GISixRTTrace GlassThrough)
        internal static bool SeeThrough(Material m) => Active && m != null && m.shader == GiAssets.Glass;

        // Every pane's triangles in ONE GPU buffer, in the world, three corners each - made once at the raid's set-up (the panes
        // are the map's: they do not move). The glass sun map draws it (GLASSSUNMAP: one draw, the GPU throwing away what is out of
        // its reach), and the glass's baked points are cut from it (BuildBake).
        internal static GraphicsBuffer Tris;
        internal static int TriVerts;

        internal sealed class MeshRead { public Vector3[] v; public int[] idx; public string why; }

        // A mesh's positions, and its index buffer as the GPU holds it. The game's map meshes are not readable: read back from
        // the GPU (as GiProbes reads them for the rooms' boxes).
        internal static MeshRead ReadMesh(Mesh mesh)
        {
            var mr = new MeshRead();
            if (mesh.isReadable) { mr.v = mesh.vertices.Copied(); return mr; }   // (its indices: GetIndices, submesh by submesh)
            if (!mesh.HasVertexAttribute(VertexAttribute.Position)) { mr.why = "no positions"; return mr; }
            int stream = mesh.GetVertexAttributeStream(VertexAttribute.Position), off = mesh.GetVertexAttributeOffset(VertexAttribute.Position);
            VertexAttributeFormat fmt = mesh.GetVertexAttributeFormat(VertexAttribute.Position);
            bool half = fmt == VertexAttributeFormat.Float16;
            if ((fmt != VertexAttributeFormat.Float32 && !half) || mesh.GetVertexAttributeDimension(VertexAttribute.Position) < 3) { mr.why = "positions kept as " + fmt; return mr; }
            int nv = mesh.vertexCount, stride;
            byte[] raw;
            GraphicsBuffer vb = mesh.VertexBuffer(stream);
            if (vb == null) { mr.why = "no vertex buffer on the GPU"; return mr; }
            try
            {
                stride = vb.stride;
                raw = new byte[vb.count * stride];
                vb.Read(raw);
            }
            finally { vb.Dispose(); }
            if (stride < off + (half ? 6 : 12) || raw.Length < nv * stride) { mr.why = "a vertex buffer smaller than its mesh says"; return mr; }
            var v = new Vector3[nv];
            for (int i = 0; i < nv; i++)
            {
                int at = i * stride + off;
                v[i] = half
                    ? new Vector3(Mathf.HalfToFloat(System.BitConverter.ToUInt16(raw, at)), Mathf.HalfToFloat(System.BitConverter.ToUInt16(raw, at + 2)), Mathf.HalfToFloat(System.BitConverter.ToUInt16(raw, at + 4)))
                    : new Vector3(System.BitConverter.ToSingle(raw, at), System.BitConverter.ToSingle(raw, at + 4), System.BitConverter.ToSingle(raw, at + 8));
            }
            GraphicsBuffer ib = mesh.IndexBuffer();
            if (ib == null) { mr.why = "no index buffer on the GPU"; return mr; }
            try
            {
                if (mesh.indexFormat == IndexFormat.UInt16)
                {
                    var small = new ushort[ib.count];
                    ib.Read(small);
                    mr.idx = new int[small.Length];
                    for (int i = 0; i < small.Length; i++) mr.idx[i] = small[i];
                }
                else
                {
                    mr.idx = new int[ib.count];
                    ib.Read(mr.idx);
                }
            }
            finally { ib.Dispose(); }
            mr.v = v;
            return mr;
        }

        // Submesh k's corners, three a triangle, as places in mr.v. False = not readable (why).
        internal static bool SubTriangles(Mesh mesh, int k, MeshRead mr, List<int> sub, ref string why)
        {
            sub.Clear();
            SubMeshDescriptor sd = mesh.GetSubMesh(k);
            if (sd.topology != MeshTopology.Triangles) { why = why ?? "not triangles"; return false; }
            if (mr.v == null) { why = why ?? mr.why; return false; }
            if (mesh.isReadable) { sub.AddRange(mesh.GetIndices(k, true).Copied()); return true; }
            int end = sd.indexStart + sd.indexCount;
            if (mr.idx == null || end > mr.idx.Length) { why = why ?? "an index buffer smaller than its submeshes"; return false; }
            for (int i = sd.indexStart; i < end; i++) sub.Add(mr.idx[i] + sd.baseVertex);
            return true;
        }

        // A pane's triangles in the world (three corners each, appended to into, mirrored ones turned back round): 0 read, 1 not
        // readable (why), 2 its triangles are not where its renderer is (the mesh read wrong). whole: every triangle as Unity draws it.
        private static int PaneTriangles(Pane p, Dictionary<Mesh, MeshRead> reads, List<int> sub, List<Vector3> into, out bool flip, out bool whole, ref string why)
        {
            flip = false;
            whole = false;
            var r = p.r as MeshRenderer;
            MeshFilter mf = r != null ? r.GetComponent<MeshFilter>() : null;
            Mesh mesh = mf != null ? mf.sharedMesh : null;
            if (mesh == null) return 1;
            // a static batch's mesh is the combined one, the renderer's part of it starting at subMeshStartIndex
            bool batched = r.isPartOfStaticBatch;
            int k = batched ? r.subMeshStartIndex + p.sub : p.sub;
            if (k < 0 || k >= mesh.subMeshCount) { why = why ?? "a submesh past its mesh's"; return 1; }
            if (!reads.TryGetValue(mesh, out MeshRead mr)) { mr = ReadMesh(mesh); reads[mesh] = mr; }
            if (!SubTriangles(mesh, k, mr, sub, ref why)) return 1;
            // into the world: a static batch's vertices are there already (the map's batches are made when it is built; one
            // combined at run time, relative to a root, fails the bounds check below), a pane of its own goes through its
            // transform - mirrored, its triangles turned back round (as Unity does when it draws it)
            Matrix4x4 m = batched ? Matrix4x4.identity : r.localToWorldMatrix;
            flip = !batched && m.determinant < 0f;
            Bounds b = p.b;
            b.Expand(0.2f);
            int start = into.Count, nt = 0, miss = 0, nvx = mr.v.Length;
            bool left = sub.Count % 3 != 0;   // (a triangle left out: the pane's triangles no longer count as Unity draws them)
            for (int i = 0; i + 2 < sub.Count; i += 3)
            {
                int a = sub[i], c = sub[i + 1], e = sub[i + 2];
                nt++;
                if ((uint)a >= (uint)nvx || (uint)c >= (uint)nvx || (uint)e >= (uint)nvx) { miss++; left = true; continue; }
                Vector3 pa = m.MultiplyPoint3x4(mr.v[a]), pc = m.MultiplyPoint3x4(mr.v[c]), pe = m.MultiplyPoint3x4(mr.v[e]);
                if (!b.Contains(pa) || !b.Contains(pc) || !b.Contains(pe)) miss++;
                into.Add(pa);
                if (flip) { into.Add(pe); into.Add(pc); } else { into.Add(pc); into.Add(pe); }
            }
            // triangles that are not where the renderer is: the mesh read wrong - left out, not drawn somewhere else
            if (nt == 0 || miss * 10 > nt)
            {
                into.RemoveRange(start, into.Count - start);
                return 2;
            }
            whole = !left;
            return 0;
        }

        // GiGameGlass: a pane of the game's coloured glass (submesh sub of r), and the triangles of a list of them appended
        // to pts - done(its index, the points it added) for each one read
        internal static Pane NewPane(MeshRenderer r, int sub, Material m) => new Pane { r = r, sub = sub, b = PaneBounds(r, sub), mat = m };

        internal static void TrianglesOf(List<Pane> panes, List<Vector3> pts, System.Action<int, int> done, ref int used, ref int unread, ref int outside, ref string why)
        {
            var reads = new Dictionary<Mesh, MeshRead>();
            var sub = new List<int>();
            for (int i = 0; i < panes.Count; i++)
            {
                int start = pts.Count;
                int got = PaneTriangles(panes[i], reads, sub, pts, out bool _, out bool _, ref why);
                if (got == 1) { unread++; continue; }
                if (got == 2) { outside++; continue; }
                used++;
                done(i, pts.Count - start);
            }
        }

        private static void BuildTris(Dictionary<Mesh, MeshRead> reads)
        {
            ReleaseTris();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var pts = new List<Vector3>();
            var sub = new List<int>();
            int used = 0, unread = 0, outside = 0, batchedN = 0;
            string why = null;
            foreach (Pane p in _panes)
            {
                p.ptCount = 0;
                p.whole = false;
                int start = pts.Count;
                int got = PaneTriangles(p, reads, sub, pts, out bool flip, out bool whole, ref why);
                if (got == 1) { unread++; continue; }
                if (got == 2) { outside++; continue; }
                used++;
                if (p.batched) batchedN++;
                p.ptStart = start;
                p.ptCount = pts.Count - start;
                p.flip = flip;
                p.whole = whole;
            }
            if (pts.Count > 0)
            {
                Tris = new GraphicsBuffer(GraphicsBuffer.Target.Structured, pts.Count, 12);
                Tris.Upload(pts);
                TriVerts = pts.Count;
            }
            Plugin.LogDetail("[TraceSix] See-Through Glass Windows: " + used + " of " + _panes.Count + " panes (" + batchedN + " static-batched) in one GPU buffer, "
                + pts.Count / 3 + " triangles (" + pts.Count * 12 / 1024 + " KB, " + reads.Count + " meshes read in " + sw.ElapsedMilliseconds + " ms)"
                + (unread > 0 ? "; " + unread + " not readable" + (why != null ? " (" + why + ")" : "") : "")
                + (outside > 0 ? "; " + outside + " left out: their triangles are not where their renderer is" : "") + ".");
            BuildBake(pts);
        }

        //--- solid panes ----------------------------------------------------------------------------------------------
        // The double glass walls - a row of blocks with a second glass face behind it (a hole in the front shows the back) -
        // were solid in the game when its glass was see-through, and it culls what is behind them as behind a wall. Told by their
        // material, read from the map files for two of them: Customs' 'Window_glass_block_01_A_500-150' (solid) is
        // 'glass_tiles', 'custom_Abandoned_Lab_exterior' (see-through) is 'Factory_glass_tiles_04'. Drawn with TraceSix's glass all
        // the same, solid (_GiGlassSolid): no picture through them, the light on their far side coming through instead; the light
        // passes them as it passes the see-through glass.
        public static string SolidNames = "glass_tiles";   // material names (comma-separated, whole names, any case)
        private static readonly int IdSolid = Shader.PropertyToID("_GiGlassSolid");

        // The game's flat frosted windows (Customs: 'windows_factory_pedrila', panes in dark frames): TraceSix's glass too, solid but
        // lit through, light passing them. Their texture has no mortar in its alpha (~1, 0 on the broken holes) and no specular
        // colour: the glass is told from the frame by brightness (_GiGlassFramed), the hue from the texture alone. Read at the
        // raid's set-up ("" = none).
        public static string FramedNames = "windows_factory_pedrila";   // material names (comma-separated, whole names, any case)
        private static readonly int IdFramed = Shader.PropertyToID("_GiGlassFramed");

        private static bool FramedKind(Material m)
        {
            if (m == null || string.IsNullOrEmpty(FramedNames)) return false;
            foreach (string n in FramedNames.Split(','))
                if (string.Equals(n.Trim(), m.name, System.StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // A pane with a flat window of the building's own in its opening - the game's far view of the window, always drawn
        // (Customs' storage building: 'windows_factory_pedrila' within a centimetre of the glass-block windows) - is a double wall
        // too: solid, whatever its material. Found by the pane's own triangles: from the largest ones' centres, along their facing
        // (GiTest.GlassBackReach each way), against the opaque window / glass surfaces of other renderers there; backed when they
        // cover half the pane.
        private static bool BackingMaterial(Material m) =>
            m != null && (FramedKind(m) || m.renderQueue < 2450 && m.shader != GiAssets.Glass && !IsGlass(m)
            && (m.name.IndexOf("window", System.StringComparison.OrdinalIgnoreCase) >= 0 || m.name.IndexOf("glass", System.StringComparison.OrdinalIgnoreCase) >= 0));

        private static bool RayTri(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, float tMax)
        {
            Vector3 e1 = b - a, e2 = c - a, pv = Vector3.Cross(d, e2);
            float det = Vector3.Dot(e1, pv);
            if (Mathf.Abs(det) < 1e-9f) return false;
            float inv = 1f / det;
            Vector3 tv = o - a;
            float u = Vector3.Dot(tv, pv) * inv;
            if (u < 0f || u > 1f) return false;
            Vector3 qv = Vector3.Cross(tv, e1);
            float v = Vector3.Dot(d, qv) * inv;
            if (v < 0f || u + v > 1f) return false;
            float t = Vector3.Dot(e2, qv) * inv;
            return t >= -tMax && t <= tMax;
        }

        private static bool Backed(List<Vector3> pane, List<Vector3> backs)
        {
            int n = pane.Count / 3;
            if (n == 0 || backs.Count < 3) return false;
            // the pane's largest triangles (at most 24), by area
            var order = new List<KeyValuePair<float, int>>(n);
            for (int i = 0; i < n; i++)
                order.Add(new KeyValuePair<float, int>(Vector3.Cross(pane[3 * i + 1] - pane[3 * i], pane[3 * i + 2] - pane[3 * i]).magnitude, i));
            order.Sort((x, y) => y.Key.CompareTo(x.Key));
            float reach = Mathf.Max(GiTest.GlassBackReach, 0.01f), covered = 0f, total = 0f;
            for (int k = 0; k < order.Count && k < 24; k++)
            {
                int i = order[k].Value;
                Vector3 a = pane[3 * i], b = pane[3 * i + 1], c = pane[3 * i + 2];
                Vector3 nrm = Vector3.Cross(b - a, c - a);
                if (nrm.sqrMagnitude < 1e-12f) continue;
                nrm.Normalize();
                Vector3 o = (a + b + c) / 3f;
                total += order[k].Key;
                for (int j = 0; j + 2 < backs.Count; j += 3)
                    if (RayTri(o, nrm, backs[j], backs[j + 1], backs[j + 2], reach)) { covered += order[k].Key; break; }
            }
            return total > 0f && covered >= 0.5f * total;
        }

        private static bool SolidKind(Material m)
        {
            if (GiTest.GlassDoubleSeeThrough || string.IsNullOrEmpty(SolidNames)) return false;
            foreach (string n in SolidNames.Split(','))
                if (string.Equals(n.Trim(), m.name, System.StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static void ReleaseTris()
        {
            Tris?.Release();
            Tris = null;
            TriVerts = 0;
            ReleaseBake();
        }

        //--- the glass's baked sun and sky --------------------------------------------------------------------------
        // How much sun reaches the glass and how open its mirror direction is to the sky do not depend on where the eye is,
        // and change slowly (the sun's course, the voxel world filling in). They were marched through the voxel world for every
        // other glass pixel, every frame and for each eye (GiGlassSun). Now: every pane's triangles cut to points GiTest.GlassLightSpacing apart
        // (n steps an edge: (n + 1)(n + 2) / 2 points a triangle, in the world), each a texel of one small texture, each pane on rows
        // of its own; TraceSixProbes' GLASSBAKE fills a few rows a frame - the panes in view whose sun or distance has changed since
        // theirs (Stale); with none, one row a frame, of the panes in view (a door, voxels that came in since) and of the rest of the
        // map by turns - and GLASS reads a point's three nearest at the pane's tessellated points (by the triangle's place in the draw:
        // GiGlassCamera hands each draw its pane's first triangle). The same in both eyes, whatever the picture's size.
        private struct GlassPt { public Vector3 p; public uint n; }
        private const int BakeW = 1024;
        private const int MostPts = 3000000;
        private static GraphicsBuffer _ptsBuf, _infoBuf;
        private static RenderTexture _bake;
        private static Material _bakeMat;
        private static int _bakePass = -2, _bakeRows, _bakeRow, _bakeFirstLeft, _bakePane;
        private static CommandBuffer _bakeCb;
        private static bool _bakeOn;

        private static int Steps(Vector3 a, Vector3 c, Vector3 e, float spacing)
        {
            float longest = Mathf.Sqrt(Mathf.Max((c - a).sqrMagnitude, Mathf.Max((e - c).sqrMagnitude, (a - e).sqrMagnitude)));
            return Mathf.Clamp(Mathf.CeilToInt(longest / spacing), 1, 63);
        }

        private static void BuildBake(List<Vector3> tris)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // the spacing: as asked, wider while the points would be more than the most
            float spacing = Mathf.Max(GiTest.GlassLightSpacing, 0.1f);
            for (int tries = 0; tries < 12; tries++)
            {
                long total = 0;
                foreach (Pane p in _panes)
                {
                    if (!p.whole) continue;
                    for (int i = p.ptStart; i + 2 < p.ptStart + p.ptCount; i += 3)
                    {
                        int n = Steps(tris[i], tris[i + 1], tris[i + 2], spacing);
                        total += (n + 1) * (n + 2) / 2;
                    }
                }
                if (total <= MostPts) break;
                spacing *= 1.3f;
            }
            var info = new List<uint>();
            var pt = new List<GlassPt>();
            int row = 0, panes = 0;
            foreach (Pane p in _panes)
            {
                p.tri0 = -1;
                p.rows = p.bakeAt = 0;
                p.bakedCam = p.bakedSun = Vector3.zero;
                if (!p.whole || p.ptCount < 3) continue;
                p.tri0 = info.Count;
                p.row0 = row;
                int first = pt.Count;
                for (int i = p.ptStart; i + 2 < p.ptStart + p.ptCount; i += 3)
                {
                    // (the corners in the mesh's own order: a mirrored pane's second and third were swapped in Tris)
                    Vector3 a = tris[i], c = p.flip ? tris[i + 2] : tris[i + 1], e = p.flip ? tris[i + 1] : tris[i + 2];
                    int n = Steps(a, c, e, spacing);
                    Vector3 nrm = Vector3.Cross(c - a, e - a);
                    nrm = nrm.sqrMagnitude > 1e-20f ? nrm.normalized : Vector3.up;
                    uint packed = (uint)Mathf.RoundToInt((nrm.x * 0.5f + 0.5f) * 1023f) | ((uint)Mathf.RoundToInt((nrm.y * 0.5f + 0.5f) * 1023f) << 10)
                                  | ((uint)Mathf.RoundToInt((nrm.z * 0.5f + 0.5f) * 1023f) << 20) | (1u << 30);
                    info.Add(((uint)pt.Count << 6) | (uint)n);
                    Vector3 ac = (c - a) / n, ae = (e - a) / n;
                    for (int j = 0; j <= n; j++)
                        for (int k = 0; k <= n - j; k++)
                            pt.Add(new GlassPt { p = a + ac * k + ae * j, n = packed });
                }
                p.rows = (pt.Count - first + BakeW - 1) / BakeW;
                for (int k = pt.Count - first; k < p.rows * BakeW; k++) pt.Add(default);
                row += p.rows;
                panes++;
            }
            if (info.Count == 0 || row > SystemInfo.maxTextureSize) return;
            _ptsBuf = new GraphicsBuffer(GraphicsBuffer.Target.Structured, pt.Count, 16);
            _ptsBuf.Upload(pt);
            _infoBuf = new GraphicsBuffer(GraphicsBuffer.Target.Structured, info.Count, 4);
            _infoBuf.Upload(info);
            _bake = new RenderTexture(BakeW, row, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                { name = "TraceSix Glass Sun And Sky", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
            if (!_bake.Create()) { ReleaseBake(); return; }
            RenderTexture active = RenderTexture.active;
            Graphics.SetRenderTarget(_bake);
            GL.Clear(false, true, Color.clear);   // (a = 0: not baked yet - the glass takes the sun unshadowed until it is)
            RenderTexture.active = active;
            _bakeRows = row;
            _bakeRow = _bakePane = 0;
            _bakeFirstLeft = row;
            Shader.SetGlobalBuffer(IdTriInfo, _infoBuf);
            Shader.SetGlobalBuffer(IdPts, _ptsBuf);
            Shader.SetGlobalTexture(IdBake, _bake);
            Shader.SetGlobalFloat(IdBakeW, BakeW);
            Plugin.LogDetail("[TraceSix] See-Through Glass Windows: the sun and the sky's openness on the glass baked at " + pt.Count
                + " texels for " + info.Count + " triangles of " + panes + " panes, points " + spacing.ToString("F2") + " m apart (" + row + " rows of " + BakeW + ", "
                + (pt.Count * 16 / 1048576) + " MB of points, " + (row * BakeW * 4 / 1048576) + " MB baked; listed in " + sw.ElapsedMilliseconds + " ms).");
        }

        private static void ReleaseBake()
        {
            if (_bakeOn) Shader.SetGlobalFloat(IdBakeOn, 0f);
            _bakeOn = false;
            _ptsBuf?.Release();
            _infoBuf?.Release();
            _ptsBuf = _infoBuf = null;
            if (_bake != null) { _bake.Release(); Object.Destroy(_bake); }
            _bake = null;
            _bakeRows = 0;
        }

        private static void BakeRows(int row0, int count)
        {
            _bakeCb.SetGlobalVector(IdBakeRowSpan, new Vector4(row0, row0 + count, _bakeRows, 0f));
            _bakeCb.DrawProcedural(Matrix4x4.identity, _bakeMat, _bakePass, MeshTopology.Triangles, 6);
        }

        // A pane whose bake no longer holds: the sun has turned half a degree since, or the camera has moved by a quarter of its
        // distance to it, 3 m at least (nearer, the voxels its points are marched through are finer).
        private static bool Stale(Pane p, Vector3 cam, Vector3 sun)
        {
            if ((p.bakedSun - sun).sqrMagnitude > 7.6e-5f) return true;
            float step = Mathf.Max(3f, 0.25f * Mathf.Sqrt(p.b.SqrDistance(cam)));
            return (p.bakedCam - cam).sqrMagnitude > step * step;
        }

        // Up to budget rows of the panes in view, in turn: the stale ones, or any. False: none to bake.
        private static bool BakeSeen(int budget, bool staleOnly, Vector3 cam, Vector3 sun)
        {
            int n = _panes.Count, next = _bakePane, frame = Time.frameCount;
            bool any = false;
            for (int k = 0; k < n && budget > 0; k++)
            {
                int pi = (_bakePane + k) % n;
                Pane p = _panes[pi];
                if (p.tri0 < 0 || p.rows <= 0 || frame - p.seen > 2 || staleOnly && !Stale(p, cam, sun)) continue;
                if (p.bakeAt == 0) { p.roundCam = cam; p.roundSun = sun; }
                int take = Mathf.Min(budget, p.rows - p.bakeAt);
                BakeRows(p.row0 + p.bakeAt, take);
                any = true;
                p.bakeAt += take;
                budget -= take;
                next = pi;
                if (p.bakeAt < p.rows) continue;
                p.bakeAt = 0;
                p.bakedCam = p.roundCam;
                p.bakedSun = p.roundSun;
                next = pi + 1;
            }
            _bakePane = n > 0 ? next % n : 0;
            return any;
        }

        // A frame's share of the bake (GiGlass.Tick)
        private static void Bake()
        {
            // (the marches are through the voxel world: with TraceSix's light off, or SixBench measuring the glass without them,
            // the glass takes the sun unshadowed - as it did without GiGlassSun)
            bool want = Active && _bake != null && _bake.IsCreated() && GiConfig.On && GiProbes.Ready && !GiTest.GlassNoSun && GiAssets.Probes != null;
            if (want && _bakePass == -2)
            {
                _bakeMat = GiSkyAmbient.NewProbesMaterial();
                _bakePass = _bakeMat != null ? _bakeMat.FindPass("GLASSBAKE") : -1;
            }
            want = want && _bakePass >= 0;
            if (want != _bakeOn)
            {
                _bakeOn = want;
                Shader.SetGlobalFloat(IdBakeOn, want ? 1f : 0f);
            }
            if (!want) return;
            bool sky = Shader.GetGlobalTexture(IdSkyMap) != null;
            Vector4 sunDir = Shader.GetGlobalVector(IdWorldSun);
            if (sunDir.w < 0.5f && !sky && _bakeFirstLeft <= 0) return;   // (nothing a march would tell)
            Camera cam = GiRaid.Cam != null ? GiRaid.Cam : Camera.main;
            if (_bakeCb == null) _bakeCb = new CommandBuffer { name = "TraceSix Glass: Its Sun And Sky" };
            _bakeCb.Clear();
            _bakeCb.SetRenderTarget(_bake);
            _bakeCb.SetGlobalFloat(IdBakeSky, sky ? 1f : 0f);
            Vector3 cp = cam != null ? cam.transform.position : Vector3.zero;
            _bakeCb.SetGlobalVector(IdBakeCam, new Vector4(cp.x, cp.y, cp.z, 0f));
            if (_bakeFirstLeft > 0)
            {
                // the first time round: the whole map's glass, quickly (nothing shown unbaked for long)
                int take = Mathf.Min(Mathf.Min(Mathf.Max(GiTest.GlassBakeFirstRows, 1), _bakeFirstLeft), _bakeRows - _bakeRow);
                BakeRows(_bakeRow, take);
                _bakeRow = (_bakeRow + take) % _bakeRows;
                _bakeFirstLeft -= take;
            }
            else if (!BakeSeen(Mathf.Max(GiTest.GlassBakeRows, 1), true, cp, sunDir) && ((Time.frameCount & 1) != 0 || !BakeSeen(1, false, cp, sunDir)))
            {
                BakeRows(_bakeRow, 1);
                _bakeRow = (_bakeRow + 1) % _bakeRows;
            }
            GiGpuTimer.Run(_bakeCb);
        }

        // The world bounds of submesh j of a renderer (the whole renderer's when that is not to be had: static batches)
        private static Bounds PaneBounds(MeshRenderer r, int j)
        {
            MeshFilter mf = r.GetComponent<MeshFilter>();
            Mesh mesh = mf != null ? mf.sharedMesh : null;
            if (mesh == null || r.isPartOfStaticBatch || j >= mesh.subMeshCount) return r.bounds;
            Bounds lb = mesh.GetSubMesh(j).bounds;
            Matrix4x4 m = r.localToWorldMatrix;
            var wb = new Bounds(m.MultiplyPoint3x4(lb.center), Vector3.zero);
            for (int k = 0; k < 8; k++)
                wb.Encapsulate(m.MultiplyPoint3x4(lb.center + Vector3.Scale(lb.extents, new Vector3((k & 1) != 0 ? 1f : -1f, (k & 2) != 0 ? 1f : -1f, (k & 4) != 0 ? 1f : -1f))));
            return wb;
        }

        // Glass the game draws as a solid wall: named glass, on one of its solid reflective shaders, with a colour texture -
        // or already drawn with ours.
        // The glass-block walls only ('glass_tiles', 'Factory_glass_tiles_04': named glass_tile): the glass's look is
        // built for their texture (the mortar from its alpha). Lamp covers ('Old_Bunker_Light_Glass_Materials'), 'glass_dust' and
        // eyewear frames on the map were swapped too (by the name "glass"): more panes to cull and draw, and not windows.
        internal static bool IsGlass(Material m)
        {
            if (m == null || m.shader == null) return false;
            if (GiAssets.Glass != null && m.shader == GiAssets.Glass) return true;
            if (m.name.IndexOf("glass_tile", System.StringComparison.OrdinalIgnoreCase) < 0 && !FramedKind(m)) return false;
            string sn = m.shader.name;
            if (!sn.StartsWith("p0/Reflective/") || sn.Contains("Transparent")) return false;
            if (m.renderQueue >= 2500) return false;
            return m.HasProperty("_MainTex") && m.GetTexture("_MainTex") != null;
        }

        //--- the glass sun map ---------------------------------------------------------------------------------------
        // "Tinted Sunlight Through Glass" where the sun's own rays do not colour the sun (Ray Tracing or its sun shadows off,
        // VR): every pane (Tris) drawn as the sun sees it, orthographic over the camera, into an RFloat map: per texel the greatest
        // height toward the sun of the glass over it (TraceSixProbes GLASSSUNMAP, BlendOp Max). TraceSixLight takes the glass's colour
        // (_GiGlassHue: its materials' own, no texture) into the sun below glass (GlassSunMapAt). Drawn again when the camera has gone
        // a step off its centre or the sun has turned; one draw of the glass each time.
        // The game's coloured glass (GiGameGlass) too, and a second map of the same texels (GLASSSUNTINT, multiplied in):
        // rgb the tints of the game's glass over a texel (1 none), a = 0 where TraceSix's glass is over it (its colour: _GiGlassHue).
        public static int SunMapSize = 1024;
        public static float SunMapReach = 48f;       // m across the sun each way: a texel 9 cm
        public static float SunMapHeight = 300f;     // m toward / away from the sun from the camera the map holds
        private static RenderTexture _map, _mapTint;
        private static Material _mapMat;
        private static int _mapPass = -2, _mapTintPass = -1, _mapDrawnGame = -1;
        private static CommandBuffer _mapCb;
        private static GraphicsBuffer _noTint;   // (bound when only TraceSix's glass is drawn: its tint is _GiGlassTintOne)
        private static bool _mapOn, _mapDrawn;
        private static Vector3 _mapSun, _mapDrawnSun, _mapC, _mapDrawnC;
        private static Vector3 _hue = new Vector3(0.7f, 1f, 0.83f);
        private static readonly int IdMap = Shader.PropertyToID("_GiGlassSunMap"), IdMapOn = Shader.PropertyToID("_GiGlassSunMapOn"),
            IdMapC = Shader.PropertyToID("_GiGlassSunMapC"), IdMapX = Shader.PropertyToID("_GiGlassSunMapX"),
            IdMapY = Shader.PropertyToID("_GiGlassSunMapY"), IdMapS = Shader.PropertyToID("_GiGlassSunMapS"),
            IdHue = Shader.PropertyToID("_GiGlassHue"), IdTrisMap = Shader.PropertyToID("_GiGlassTris"),
            IdMapTint = Shader.PropertyToID("_GiGlassSunTint"), IdTriTint = Shader.PropertyToID("_GiGlassTriTint"),
            IdTintOne = Shader.PropertyToID("_GiGlassTintOne");

        private static void SunMapOff(bool free)
        {
            if (_mapOn) Shader.SetGlobalFloat(IdMapOn, 0f);
            _mapOn = false;
            _mapDrawn = false;
            if (!free) return;
            if (_map != null) { _map.Release(); Object.Destroy(_map); }
            if (_mapTint != null) { _mapTint.Release(); Object.Destroy(_mapTint); }
            _map = _mapTint = null;
            _noTint?.Release();
            _noTint = null;
        }

        private static void SunMap()
        {
            Light sun = GiProbes.Sun;
            Camera cam = GiRaid.Cam != null ? GiRaid.Cam : Camera.main;
            bool ours = Active && Tris != null, game = GiGameGlass.Tris != null;
            bool want = (ours || game) && GiConfig.RtGlassSun.Value && !GiTest.RtNoGlassTint && GiAssets.Probes != null
                        && sun != null && sun.isActiveAndEnabled && cam != null;
            if (want && _mapPass == -2)
            {
                _mapMat = GiSkyAmbient.NewProbesMaterial();
                _mapPass = _mapMat != null ? _mapMat.FindPass("GLASSSUNMAP") : -1;
                _mapTintPass = _mapMat != null ? _mapMat.FindPass("GLASSSUNTINT") : -1;
            }
            if (!want || _mapPass < 0) { SunMapOff(false); return; }
            if (_mapTintPass < 0) game = false;   // (a bundle without GLASSSUNTINT: TraceSix's glass alone, as before)
            if (!ours && !game) { SunMapOff(false); return; }
            if (_map == null || !_map.IsCreated() || _map.width != SunMapSize || _mapTint == null || !_mapTint.IsCreated())
            {
                SunMapOff(true);
                _map = new RenderTexture(SunMapSize, SunMapSize, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear)
                    { name = "TraceSix Glass Sun Map", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
                _mapTint = new RenderTexture(SunMapSize, SunMapSize, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                    { name = "TraceSix Glass Sun Tint", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.DontSave };
                if (!_map.Create() || !_mapTint.Create()) { SunMapOff(true); return; }
            }
            Vector3 toSun = -sun.transform.forward;
            if (_mapSun == Vector3.zero || Vector3.Angle(toSun, _mapSun) > 0.25f) _mapSun = toSun;
            Vector3 s = _mapSun;
            Vector3 tx = Vector3.Cross(Mathf.Abs(s.y) > 0.99f ? Vector3.right : Vector3.up, s).normalized, ty = Vector3.Cross(s, tx);
            float R = Mathf.Max(SunMapReach, 4f), step = 2f * R / SunMapSize * 32f;
            Vector3 p = cam.transform.position;
            // the centre in steps of 32 texels across the sun and 8 m along it, moved when the camera is 3/4 of a step off it
            float a = Vector3.Dot(p, tx), b = Vector3.Dot(p, ty), l = Vector3.Dot(p, s);
            float ca = Vector3.Dot(_mapC, tx), cb = Vector3.Dot(_mapC, ty), cl = Vector3.Dot(_mapC, s);
            bool anew = !_mapDrawn || s != _mapDrawnSun;
            if (anew || Mathf.Abs(a - ca) > 0.75f * step) ca = Mathf.Round(a / step) * step;
            if (anew || Mathf.Abs(b - cb) > 0.75f * step) cb = Mathf.Round(b / step) * step;
            if (anew || Mathf.Abs(l - cl) > 6f) cl = Mathf.Round(l / 8f) * 8f;
            _mapC = tx * ca + ty * cb + s * cl;
            float k = 1f / (2f * R);
            var vc = new Vector4(_mapC.x, _mapC.y, _mapC.z, R);
            var vx = new Vector4(tx.x * k, tx.y * k, tx.z * k, 0.5f);
            var vy = new Vector4(ty.x * k, ty.y * k, ty.z * k, 0.5f);
            var vs = new Vector4(s.x, s.y, s.z, Mathf.Max(SunMapHeight, 10f));
            Shader.SetGlobalVector(IdMapC, vc);
            Shader.SetGlobalVector(IdMapX, vx);
            Shader.SetGlobalVector(IdMapY, vy);
            Shader.SetGlobalVector(IdMapS, vs);
            Shader.SetGlobalVector(IdHue, new Vector4(_hue.x, _hue.y, _hue.z, 1f));
            Shader.SetGlobalTexture(IdMap, _map);
            Shader.SetGlobalTexture(IdMapTint, _mapTint);
            int gameNow = game ? GiGameGlass.Version : -1;
            if (!_mapDrawn || _mapC != _mapDrawnC || s != _mapDrawnSun || gameNow != _mapDrawnGame)
            {
                if (_mapCb == null) _mapCb = new CommandBuffer { name = "TraceSix Glass Sun Map" };
                if (_noTint == null)
                {
                    _noTint = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 1, 16);
                    _noTint.Upload(new[] { Vector4.one });
                }
                _mapCb.Clear();
                _mapCb.SetRenderTarget(_map);
                _mapCb.ClearRenderTarget(false, true, Color.clear);
                if (ours) { _mapCb.SetGlobalBuffer(IdTrisMap, Tris); _mapCb.DrawProcedural(Matrix4x4.identity, _mapMat, _mapPass, MeshTopology.Triangles, TriVerts); }
                if (game) { _mapCb.SetGlobalBuffer(IdTrisMap, GiGameGlass.Tris); _mapCb.DrawProcedural(Matrix4x4.identity, _mapMat, _mapPass, MeshTopology.Triangles, GiGameGlass.TriVerts); }
                // the tints: TraceSix's glass marks a = 0 (rgb 1), the game's multiply in their own
                _mapCb.SetRenderTarget(_mapTint);
                _mapCb.ClearRenderTarget(false, true, Color.white);
                if (ours && _mapTintPass >= 0)
                {
                    _mapCb.SetGlobalBuffer(IdTrisMap, Tris);
                    _mapCb.SetGlobalBuffer(IdTriTint, _noTint);
                    _mapCb.SetGlobalVector(IdTintOne, new Vector4(1f, 1f, 1f, 1f));
                    _mapCb.DrawProcedural(Matrix4x4.identity, _mapMat, _mapTintPass, MeshTopology.Triangles, TriVerts);
                }
                if (game)
                {
                    _mapCb.SetGlobalBuffer(IdTrisMap, GiGameGlass.Tris);
                    _mapCb.SetGlobalBuffer(IdTriTint, GiGameGlass.Tint);
                    _mapCb.SetGlobalVector(IdTintOne, Vector4.zero);
                    _mapCb.DrawProcedural(Matrix4x4.identity, _mapMat, _mapTintPass, MeshTopology.Triangles, GiGameGlass.TriVerts);
                }
                GiGpuTimer.Run(_mapCb);
                _mapDrawn = true;
                _mapDrawnC = _mapC;
                _mapDrawnSun = s;
                _mapDrawnGame = gameNow;
            }
            if (!_mapOn) Shader.SetGlobalFloat(IdMapOn, 1f);
            _mapOn = true;
        }

        // GiRaid.SetUpRaid (before the meshes are read)
        internal static void Apply()
        {
            _inRaid = true;
            _wasOn = Wanted;
            if (!_wasOn || !GiAssets.Load() || GiAssets.Glass == null) return;
            _panes.Clear();   // (read again - GiRaid's re-reads, the setting switched on: the swapped materials are found again by IsGlass)
            var mats = new List<Material>();
            var names = new Dictionary<string, int>();
            int swapped = 0, hued = 0;
            Vector3 hueSum = Vector3.zero;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // every pane of glass the game draws as a solid wall
            var all = new List<Pane>();
            foreach (MeshRenderer r in GiUnity.FindAll<MeshRenderer>())
            {
                // the map's own meshes only: gear and loot keep the game's look (eyewear -
                // 'Glasses_Duduma', 'glasses_6B34_static' - and a magazine's window would match too)
                if (r == null || !VoxelScene.IsMapGeometry(r.gameObject)) continue;
                r.Materials(mats);
                for (int j = 0; j < mats.Count; j++)
                {
                    Material m = mats[j];
                    if (m == null || !IsGlass(m)) continue;
                    MeshFilter mf = r.GetComponent<MeshFilter>();
                    Mesh mesh = mf != null ? mf.sharedMesh : null;
                    int subs = mesh != null ? mesh.subMeshCount : 1;
                    // (a static batch's mesh is the combined one, the renderer's part of it starting at subMeshStartIndex)
                    bool batched = r.isPartOfStaticBatch;
                    int sub = Mathf.Min(j, Mathf.Max(0, subs - 1));
                    int meshSub = batched ? r.subMeshStartIndex + sub : sub;
                    if (mesh != null && (meshSub < 0 || meshSub >= mesh.subMeshCount)) mesh = null;
                    all.Add(new Pane { r = r, sub = sub, b = PaneBounds(r, j), mesh = mesh, meshSub = meshSub, batched = batched, mat = m });
                }
            }
            // the opaque window / glass surfaces of other renderers (the building's flat windows) round each pane
            var backers = new List<Pane>();
            if (!GiTest.GlassNoBacking)
                foreach (MeshRenderer r in GiUnity.FindAll<MeshRenderer>())
                {
                    if (r == null || r.shadowCastingMode == ShadowCastingMode.ShadowsOnly || !VoxelScene.IsMapGeometry(r.gameObject)) continue;
                    r.Materials(mats);
                    for (int j = 0; j < mats.Count; j++)
                    {
                        if (!BackingMaterial(mats[j])) continue;
                        MeshFilter mf = r.GetComponent<MeshFilter>();
                        Mesh mesh = mf != null ? mf.sharedMesh : null;
                        int subs = mesh != null ? mesh.subMeshCount : 1;
                        backers.Add(new Pane { r = r, sub = Mathf.Min(j, Mathf.Max(0, subs - 1)), b = PaneBounds(r, j), mat = mats[j], batched = r.isPartOfStaticBatch });
                    }
                }
            var reads = new Dictionary<Mesh, MeshRead>();
            var backTris = new Dictionary<Pane, List<Vector3>>();
            var paneTri = new List<Vector3>();
            var near = new List<Vector3>();
            var subIdx = new List<int>();
            string why = null;
            int backed = 0;
            var backedBy = new Dictionary<string, int>();
            foreach (Pane p in all)
            {
                if (backers.Count == 0) break;
                if (FramedKind(p.mat)) continue;   // (solid already)
                Bounds pb = p.b;
                pb.Expand(2f * Mathf.Max(GiTest.GlassBackReach, 0.01f));
                near.Clear();
                string by = null;
                foreach (Pane bk in backers)
                {
                    if (bk.r == p.r || !bk.b.Intersects(pb)) continue;
                    if (!backTris.TryGetValue(bk, out List<Vector3> bt))
                    {
                        bt = new List<Vector3>();
                        if (PaneTriangles(bk, reads, subIdx, bt, out _, out _, ref why) != 0) bt.Clear();
                        backTris[bk] = bt;
                    }
                    int before = near.Count;
                    for (int t = 0; t + 2 < bt.Count; t += 3)
                    {
                        // (only the triangles round the pane)
                        if (!pb.Contains(bt[t]) && !pb.Contains(bt[t + 1]) && !pb.Contains(bt[t + 2])) continue;
                        near.Add(bt[t]); near.Add(bt[t + 1]); near.Add(bt[t + 2]);
                    }
                    if (near.Count > before && by == null) by = bk.mat.name;
                }
                if (near.Count == 0) continue;
                paneTri.Clear();
                if (PaneTriangles(p, reads, subIdx, paneTri, out _, out _, ref why) != 0 || !Backed(paneTri, near)) continue;
                p.solid = true;
                backed++;
                if (by != null) backedBy[by] = backedBy.TryGetValue(by, out int k0) ? k0 + 1 : 1;
            }
            int solidPanes = 0;
            var solidNames = new Dictionary<string, int>();
            foreach (Pane p in all)
            {
                Material m = p.mat;
                int id = m.GetInstanceID();
                bool framed = FramedKind(m);
                bool solid = SolidKind(m) || framed && !GiTest.GlassDoubleSeeThrough;
                p.solid = p.solid || solid;
                if (m.shader != GiAssets.Glass && !_orig.ContainsKey(id))
                {
                    _orig[id] = new Orig { shader = m.shader, queue = m.renderQueue };
                    m.shader.Hold();
                    m.shader = GiAssets.Glass;
                    m.renderQueue = 3000;
                    swapped++;
                    // (the sun map's hue: the glass blocks' - a framed window's has no specular colour)
                    if (!framed)
                    {
                        Color col = m.HasProperty("_Color") ? m.GetColor("_Color") : Color.white;
                        Color spec = m.HasProperty("_SpecColor") ? m.GetColor("_SpecColor") : Color.white;
                        var hue = new Vector3(col.r * spec.r, col.g * spec.g, col.b * spec.b);
                        hueSum += hue / Mathf.Max(Mathf.Max(hue.x, hue.y), Mathf.Max(hue.z, 1e-3f));
                        hued++;
                    }
                    names[m.name] = names.TryGetValue(m.name, out int k) ? k + 1 : 1;
                }
                m.SetFloat(IdSolid, solid ? 1f : 0f);
                m.SetFloat(IdFramed, framed ? 1f : 0f);
                if (p.solid)
                {
                    solidPanes++;
                    if (solid) solidNames[m.name] = 1;
                }
                _panes.Add(p);
            }
            var bb = new System.Text.StringBuilder();
            foreach (var kv in backedBy) bb.Append(bb.Length > 0 ? ", " : "").Append(kv.Key).Append(" x").Append(kv.Value);
            var sb = new System.Text.StringBuilder();
            foreach (var kv in names) sb.Append(sb.Length > 0 ? ", " : "").Append(kv.Key);
            var sn = new System.Text.StringBuilder();
            foreach (var kv in solidNames) sn.Append(sn.Length > 0 ? ", " : "").Append(kv.Key);
            if (hued > 0) _hue = hueSum / hued;
            Plugin.LogDetail("[TraceSix] See-Through Glass Windows: " + swapped + " glass materials the game draws as solid walls are drawn as glass"
                + (swapped > 0 ? " (" + sb + ")" : "") + ", " + _panes.Count + " panes - " + (_panes.Count - solidPanes) + " see-through, " + solidPanes
                + " solid but lit through (the double walls and framed windows" + (sn.Length > 0 ? ": " + sn : "") + (backed > 0 ? "; " + backed + " panes with a flat window of the building's own in their opening: " + bb : "")
                + ")" + (GiTest.GlassDoubleSeeThrough ? "; GiTest: every pane see-through" : "") + " (" + sw.ElapsedMilliseconds + " ms" + (why != null ? "; some not readable: " + why : "") + ").");
            BuildTris(reads);
            _mapDrawn = false;   // (the sun map drawn again with them)
        }

        // GiRaid.EndRaid, or the setting switched off
        internal static void Restore(bool raidOver)
        {
            if (raidOver) _inRaid = false;
            _panes.Clear();
            ReleaseTris();
            SunMapOff(true);

            if (_orig.Count == 0) return;
            int back = 0;
            foreach (Material m in GiUnity.FindAll<Material>())
            {
                if (m == null || !_orig.TryGetValue(m.GetInstanceID(), out Orig o)) continue;
                if (m.shader == GiAssets.Glass && o.shader != null) { m.shader = o.shader; m.renderQueue = o.queue; m.SetFloat(IdSolid, 0f); m.SetFloat(IdFramed, 0f); back++; }
            }
#if SPT50
            foreach (Orig o in _orig.Values) o.shader.LetGo();
#endif
            _orig.Clear();
            Plugin.LogDetail("[TraceSix] See-Through Glass Windows: " + back + " glass materials back on the game's own shader.");
        }

        // GiRaid.Update: the setting switched during a raid (GiRaid then reads the map again: the voxels and the ray-traced scene take
        // the glass when they are built)
        internal static void Tick()
        {
            Shader.SetGlobalFloat(IdTint, Mathf.Clamp01(GiConfig.GlassTint.Value));
            Shader.SetGlobalFloat(IdFrost, Mathf.Clamp01(GiConfig.GlassFrost.Value));
            // the glass's own look giving way to what is behind; TraceSix's light on it while its volumes are up
            Shader.SetGlobalFloat(IdAlpha, Mathf.Clamp01(GiConfig.GlassAlpha.Value));
            // light through the glass: deeper and a little darker the less transparent it is (the light cells' rays, CELLSHADE)
            Shader.SetGlobalVector(IdDeep, new Vector4(Mathf.Max(GiTest.GlassSunDeepen, 0f), Mathf.Clamp01(GiTest.GlassSunDarkest), 0f, 0f));
            Shader.SetGlobalFloat(IdGi, GiConfig.On && GiProbes.Ready && !GiTest.GlassNoLight ? 1f : 0f);
            Shader.SetGlobalFloat(IdOneTap, GiTest.GlassOneTap ? 1f : 0f);   // (GiTest)
            Shader.SetGlobalFloat(IdSsr, GiConfig.GlassSsr.Value && !GiTest.GlassNoSsr ? 1f : 0f);   // "Glass Screen-Space Reflections"
            // the sun for the glass (its own: GiGlassCamera draws the pane, Unity's light values are not set up for it,
            // and TraceSix's are only kept up while its light is on)
            Light sunLight = GiProbes.Sun != null ? GiProbes.Sun : RenderSettings.sun;
            bool lit = sunLight != null && sunLight.isActiveAndEnabled && sunLight.intensity > 0.001f;
            Vector3 toSun = lit ? -sunLight.transform.forward : Vector3.up;
            Color sunCol = lit ? sunLight.color * sunLight.intensity : Color.black;
            Shader.SetGlobalVector(IdGSunDir, new Vector4(toSun.x, toSun.y, toSun.z, lit ? 1f : 0f));
            Shader.SetGlobalVector(IdGSunCol, new Vector4(sunCol.r, sunCol.g, sunCol.b, 0f));
            // the pane's light points: this far apart, an edge cut into 64 at most
            Shader.SetGlobalVector(IdTess, new Vector4(Mathf.Max(GiTest.GlassLightSpacing, 0.1f), 64f, Mathf.Max(GiTest.GlassPiecePixels, 0f), 0f));
#if SPT41
            // the scene's default reflection probe: what the glass reflects where no light cell is (Unity's own probe for the
            // renderer is not set up for a pane GiGlassCamera draws)
            Texture env = ReflectionProbe.defaultTexture;
            bool envOn = env != null && env.dimension == TextureDimension.Cube;
            if (envOn)
            {
                Shader.SetGlobalTexture(IdEnv, env);
                Shader.SetGlobalVector(IdEnvHdr, ReflectionProbe.defaultTextureHDRDecodeValues);
            }
            Shader.SetGlobalFloat(IdEnvOn, envOn ? 1f : 0f);
#else
            Shader.SetGlobalFloat(IdEnvOn, 0f);   // (no reflection probe to be had: where no light cell is, the glass reflects the sky ambient)
#endif
            // CloudSix's sky map (published as a global while its sky runs): what the glass reflects where its
            // mirror direction is open to the sky
            Texture sky = Shader.GetGlobalTexture(IdSkyMap);
            Shader.SetGlobalFloat(IdSkyOn, sky != null ? 1f : 0f);
            Shader.SetGlobalFloat(IdSkyMaxLod, sky != null ? Mathf.Max(0, sky.mipmapCount - 1) : 0f);
            Shader.SetGlobalFloat(IdView, (float)GiConfig.GlassView.Value);   // (Debug)
            // the glass materials' hue (w 1: known), for the sun map and the ray-traced reflections of the glass (RTREFLSHADE)
            Shader.SetGlobalVector(IdHue, Active ? new Vector4(_hue.x, _hue.y, _hue.z, 1f) : Vector4.zero);
            SunMap();
            Bake();
            bool on = Wanted;
            if (on == _wasOn) return;
            _wasOn = on;
            if (!_inRaid) return;
            if (on) Apply(); else Restore(false);
        }
    }
}
