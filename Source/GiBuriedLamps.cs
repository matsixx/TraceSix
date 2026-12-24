// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using UnityEngine;

namespace TraceSix.Source
{
    // The lamps the game's maps have deep inside a wall, a ceiling or a prop. They cast no shadows in the game, which lights
    // straight through; TraceSix's rays end at what they are in. Too deep for a rule that would not also move the lamps set
    // right in front of a wall to light it, so they are listed by place, read from the game's scene files (SPT 4.1.7).
    // A lamp a map no longer has there matches nothing.
    internal static class GiBuriedLamps
    {
        private const float Near = 0.03f;

        // Spots: where (x, y, z) and how far along its axis its light starts.
        private static readonly float[] Spots =
        {
            // Interchange
            37.23f, 45.63f, -100.84f, 1.4f,  37.23f, 45.63f, -7.72f, 1.4f,  -41.06f, 45.63f, -20.79f, 1.4f,  45.47f, 45.63f, -95.98f, 1.4f,
            -41.06f, 45.63f, -88.25f, 1.4f,  96.22f, 37.5f, -13.88f, 0.6f,  99.08f, 40.7f, 65.13f, 0.5f,  91.15f, 40.7f, 46.66f, 0.5f,
            89.8f, 40.7f, 57.49f, 0.5f,  68.77f, 27.96f, -176.97f, 0.7f,  99.08f, 40.7f, 38.47f, 0.5f,  96.22f, 37.5f, -16.76f, 0.7f,
            // Streets
            -26.59f, 12.35f, -55.12f, 0.3f,  -138.44f, 4.16f, -12.74f, 0.6f,  -102.26f, 7.93f, -36.14f, 0.4f,  113.06f, 9.06f, -41.26f, 0.6f,
            54.34f, 4.91f, -23.83f, 0.7f,  65.33f, 8.7f, -122.95f, 0.3f,  65.33f, 8.71f, -130.99f, 0.3f,  57.25f, 8.73f, -134.58f, 1.4f,
            47.03f, 4.91f, -23.83f, 0.7f,  127.24f, 3.79f, -64.5f, 0.3f,  130f, 3.79f, -64.5f, 0.3f,  -49.26f, 3.45f, 163.18f, 0.4f,
            -120.92f, 3.01f, 67.32f, 0.8f,  -173.95f, 9.34f, 81.82f, 0.4f,  -142.88f, 5.83f, 296.92f, 0.3f,  -213.46f, 4.3f, 312.71f, 0.3f,
            -230.17f, 8.22f, 279.55f, 0.4f,  117.37f, 12.45f, 136.88f, 1.1f,  142.35f, 2.86f, 39.21f, 0.8f,  155.83f, 2.88f, 39.2f, 0.8f,
            146.86f, 2.9f, 39.21f, 0.9f,  151.41f, 2.88f, 39.2f, 0.8f,  274.1f, -2.21f, 88.44f, 0.3f,  164.74f, 6.9f, 304.97f, 0.7f,
            166.34f, 6.9f, 294.31f, 0.7f,  145.1f, 6.9f, 305.09f, 0.7f,  271.65f, 9.72f, 352.09f, 0.6f,  119.89f, 5.93f, 291.29f, 0.3f,
            44.01f, 4.92f, 401.28f, 0.3f,
            // Ground Zero
            123.55f, 28.11f, 292.75f, 0.3f,  122.37f, 32.54f, 295.75f, 0.6f,  115.99f, 32.44f, 292.6f, 0.5f,  128.64f, 26.09f, 108.56f, 0.7f,
            121.14f, 25.98f, 116.06f, 0.7f,  109.64f, 26.13f, 116.34f, 0.9f,  128.86f, 26.51f, 96.92f, 1.4f,  121.14f, 25.32f, 116.06f, 0.7f,
            128.64f, 25.32f, 108.56f, 0.7f,  128.86f, 26.26f, 96.89f, 1.2f,  109.64f, 26.26f, 116.31f, 1f,  106.92f, 32.63f, 184.62f, 1f,
            116.18f, 27.11f, -12.84f, 0.5f,  115.79f, 27.11f, -12.84f, 0.5f,  -32.88f, 34.38f, 77.05f, 0.9f,  -30.47f, 26.39f, 54.4f, 1f,
            -20.7f, 31.26f, 56.97f, 0.5f,  -30.47f, 26.39f, 10.49f, 1f,  -43.73f, 35.72f, 58.26f, 1.2f,  6.93f, 36.82f, 330.5f, 0.6f,
            86.62f, 15f, -7.57f, 0.9f,  76.91f, 14.86f, 42.27f, 0.7f,
            // Lighthouse
            -51.4f, 12.33f, -1390.3f, 1.6f,  -51.25f, 13.37f, -1390.28f, 1.3f,
        };

        // Point lights: where (x, y, z) and the way out.
        private static readonly float[] Points =
        {
            // Interchange
            84.07f, 27.04f, -101.59f, 0f, 0.1f, 0f,  22.82f, 26.83f, -291.4f, 0f, -0.1f, 0f,  84.07f, 26.99f, -13.72f, 0f, 0.1f, 0f,
            85.5f, 40.24f, 59.73f, 0f, 0f, -0.1f,
            // Streets
            -26.34f, 8.82f, -40.99f, 0f, 0.14f, -0.14f,  -119.76f, 7.78f, -27.8f, 0f, -0.2f, 0f,  -50.76f, 5.72f, -36.5f, 0.1f, 0f, 0f,
            -130.84f, 12.29f, -10.25f, 0f, 0.07f, -0.07f,  -52.48f, 9.04f, -49.98f, 0.14f, 0.14f, 0f,  -149.49f, 12.3f, -6.98f, 0f, 0.07f, 0.07f,
            -53.01f, 5.86f, -36.37f, 0.1f, 0f, 0f,  -12.86f, 4.52f, -33.74f, -0.07f, -0.07f, 0f,  -41.64f, 4.79f, -54.29f, 0f, -0.07f, -0.07f,
            -81.8f, 7.69f, -36.82f, 0f, 0f, 0.1f,  -120.18f, 7.48f, -29.76f, 0f, -0.14f, 0.14f,  -13.78f, 4.61f, -47.68f, 0f, 0f, 0.1f,
            -55.66f, 9.05f, -60.11f, 0f, -0.14f, -0.14f,  -52.41f, 4.56f, -50.02f, 0.14f, 0.14f, 0f,  -26.88f, 8.82f, -35.39f, -0.14f, 0.14f, 0f,
            -13f, 4.52f, -41.25f, 0f, 0f, 0.1f,  -34.18f, 4.26f, -41.07f, 0.06f, 0.06f, -0.06f,  109.25f, 6.79f, -27.2f, 0f, 0f, 0.1f,
            -175.42f, 5.9f, 375.55f, 0f, 0f, -0.1f,  -187.45f, 5.31f, 424.87f, 0f, 0.07f, 0.07f,  -245.9f, 4.39f, 236.33f, 0.12f, -0.12f, 0.12f,
            -197.17f, 4.6f, 246.77f, 0.06f, -0.06f, -0.06f,  -230.17f, 7.41f, 279.55f, -0.07f, 0.07f, 0f,
            43.66f, 12.96f, 207.21f, 0.07f, 0f, -0.07f,  155.1f, 3.98f, 211.44f, -0.07f, 0.07f, 0f,  44.2f, 6.9f, 199.56f, 0f, 0.07f, 0.07f,
            169.71f, 2.66f, 307.65f, -0.1f, 0f, 0f,  232.37f, 9.2f, 397.76f, 0f, -0.1f, 0f,  136.86f, 8.9f, 374.45f, 0.06f, -0.06f, -0.06f,
            169.71f, 2.66f, 296.91f, -0.07f, -0.07f, 0f,  140f, 2.67f, 302.87f, -0.21f, 0.21f, 0f,  57.25f, 5.77f, 338.08f, -0.06f, 0.06f, 0.06f,
            60.46f, 5.77f, 338.08f, 0f, 0.1f, 0f,
            // Ground Zero
            43.62f, 23.58f, 158.42f, 0f, 0.1f, 0f,  16.02f, 41.13f, 264.15f, 0f, 0.3f, 0f,  99.94f, 23.05f, 220.05f, -0.14f, 0f, 0.14f,
            121.92f, 24.75f, 149.62f, 0f, 0.07f, 0.07f,  206.66f, 17.45f, 109.58f, 0.06f, 0.06f, 0.06f,  180.76f, 22.29f, 37.97f, 0f, 0.07f, -0.07f,
            22.87f, 24.98f, -59.69f, -0.06f, 0.06f, -0.06f,  -20.16f, 24.96f, -57.68f, 0f, 0f, 0.1f,  21.31f, 24.98f, -30.53f, -0.1f, 0f, 0f,
            52.75f, 23.75f, 30.05f, 0f, 0f, 0.1f,  49.15f, 24.99f, -57.02f, -0.07f, 0f, -0.07f,  72.78f, 15.28f, 76.37f, 0.06f, 0.06f, -0.06f,
            189.25f, 17.54f, 68.13f, 0f, 0.1f, 0f,  189.82f, 17.54f, 67.67f, 0f, 0.1f, 0f,  223.82f, 17.18f, 84.17f, 0.07f, 0.07f, 0f,
            41.18f, 24.12f, -86.61f, 0f, 0.1f, 0f,  -19.71f, 24.12f, 110.96f, 0f, 0.1f, 0f,  72.34f, 24.14f, 106.51f, 0f, 0.1f, 0f,
            41.43f, 24.12f, -87.3f, 0.07f, 0.07f, 0f,  71.96f, 24.14f, 105.88f, 0f, 0.1f, 0f,  -20.42f, 24.12f, 110.79f, 0f, 0.07f, -0.07f,
            // Customs
            295.97f, 25f, -241.43f, 0f, -0.5f, 0f,  180.17f, 0.84f, 156.6f, 0f, 0.1f, 0f,
            // Factory
            35.52f, 4.49f, 42.98f, 0f, 0f, -0.1f,  24.1f, 1.72f, 41.95f, 0.28f, 0.28f, 0f,  56.52f, -1.6f, -29.01f, 0.1f, 0f, 0f,
            35.52f, 4.02f, 42.98f, 0f, 0f, -0.1f,  27.78f, 14.25f, -4.67f, -0.49f, -0.49f, 0f,  13.66f, 6.1f, 39.03f, -0.14f, 0.14f, 0f,
            // Laboratory
            -121.39f, 0.32f, -305.49f, 0f, 0.1f, 0f,  -121.39f, 0.32f, -312.2f, 0f, 0.1f, 0f,  -121.39f, 0.32f, -323.52f, 0f, 0.1f, 0f,
            -232.21f, 3.99f, -343.11f, 0f, -0.1f, 0f,  -148.91f, 1.44f, -298.3f, 0.07f, 0.07f, 0f,  -132.46f, 0.32f, -323.52f, 0f, 0.1f, 0f,
            -117.96f, -1.49f, -354.56f, 0.1f, 0f, 0f,
            // Labyrinth
            14.24f, 3.07f, 47.08f, -0.1f, 0f, 0f,  -30.3f, 1.54f, -18.19f, -0.07f, 0f, 0.07f,
            // Woods
            -615.95f, 9.29f, 126.74f, 0f, 0f, -0.1f,  445.33f, -14.22f, 67.89f, 0f, 0.1f, 0f,
            // Shoreline
            -303.67f, -56.06f, 607.63f, 0f, 0f, 0.1f,
        };

        public static float Start(Vector3 at)
        {
            int i = Find(Spots, 4, at);
            return i < 0 ? 0f : Spots[i + 3];
        }

        public static bool Shift(Vector3 at, out Vector3 shift)
        {
            int i = Find(Points, 6, at);
            shift = i < 0 ? Vector3.zero : new Vector3(Points[i + 3], Points[i + 4], Points[i + 5]);
            return i >= 0;
        }

        private static int Find(float[] list, int stride, Vector3 at)
        {
            for (int i = 0; i < list.Length; i += stride)
                if (Mathf.Abs(list[i] - at.x) < Near && Mathf.Abs(list[i + 1] - at.y) < Near && Mathf.Abs(list[i + 2] - at.z) < Near) return i;
            return -1;
        }
    }
}
