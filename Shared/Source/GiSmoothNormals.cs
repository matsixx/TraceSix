// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace TraceSix.Source
{
    // One normal across the shallow bends of a list of triangles (a windshield, a round showcase made of flat pieces), so that a
    // mirror ray turns gradually over it instead of jumping at every edge. A corner's normal is the mean of the faces that meet
    // there and are bent less than Bend against its own, by their size: a narrow bevel follows the pane it edges, never the
    // pane the bevel. The two sides of a sheet and real corners stay apart.
    internal static class GiSmoothNormals
    {
        private const float CosBend = 0.819f;   // 35 degrees

        // The triangles' points followed by as many normals, worked out off the main thread (no engine calls there)
        internal static Task<Vector3[]> Start(List<Vector3> triangles)
        {
            Vector3[] points = triangles.ToArray();
            return Task.Run(() => WithNormals(points));
        }

        private static Vector3[] WithNormals(Vector3[] pts)
        {
            int n = pts.Length;
            var all = new Vector3[2 * n];
            System.Array.Copy(pts, all, n);
            // each face's normal, as long as twice its area
            var face = new System.Numerics.Vector3[n / 3];
            for (int f = 0; f < face.Length; f++)
            {
                System.Numerics.Vector3 a = At(pts, 3 * f);
                face[f] = System.Numerics.Vector3.Cross(At(pts, 3 * f + 1) - a, At(pts, 3 * f + 2) - a);
            }
            // the corners at one place, chained
            int size = 1024;
            while (size < 2 * n) size *= 2;
            var first = new int[size];
            var next = new int[n];
            for (int i = 0; i < size; i++) first[i] = -1;
            for (int i = 0; i < n; i++)
            {
                int h = Slot(pts[i], size);
                next[i] = first[h];
                first[h] = i;
            }
            for (int i = 0; i < n; i++)
            {
                System.Numerics.Vector3 own = face[i / 3], sum = own;
                float length = own.Length();
                if (length < 1e-12f) { all[n + i].y = 1f; continue; }
                for (int k = first[Slot(pts[i], size)]; k >= 0; k = next[k])
                {
                    if (k / 3 == i / 3 || !Same(pts[k], pts[i])) continue;
                    System.Numerics.Vector3 other = face[k / 3];
                    if (System.Numerics.Vector3.Dot(own, other) > CosBend * length * other.Length()) sum += other;
                }
                sum /= sum.Length();
                all[n + i].x = sum.X;
                all[n + i].y = sum.Y;
                all[n + i].z = sum.Z;
            }
            return all;
        }

        private static System.Numerics.Vector3 At(Vector3[] pts, int i) => new System.Numerics.Vector3(pts[i].x, pts[i].y, pts[i].z);

        // (points of one mesh or batch that meet are the same numbers, or a rounding apart)
        private static bool Same(Vector3 a, Vector3 b)
            => System.Math.Abs(a.x - b.x) < 5e-4f && System.Math.Abs(a.y - b.y) < 5e-4f && System.Math.Abs(a.z - b.z) < 5e-4f;

        private static int Slot(Vector3 p, int size)
        {
            unchecked
            {
                int x = (int)System.Math.Round(p.x * 200f), y = (int)System.Math.Round(p.y * 200f), z = (int)System.Math.Round(p.z * 200f);
                uint h = (uint)(x * 73856093 ^ y * 19349663 ^ z * 83492791);
                return (int)((h ^ h >> 15) & (uint)(size - 1));
            }
        }
    }
}
