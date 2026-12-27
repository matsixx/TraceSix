// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using UnityEngine;

namespace TraceSix.Source
{
    // Unity's vector and matrix maths in plain C#. From a plugin every one of them - an a + b, a new Vector3 - is a call into the
    // game (slow, boxed, and not allowed on a worker thread), so FitToGame.targets points the compiled calls here:
    // Type_Method takes the place of Type.Method with the same arguments (an instance's own first), Type_new and Type_ctor
    // that of its constructor. Only fields may be used in here.
    internal static class PlainMaths
    {
        //--- Vector2 ---------------------------------------------------------------------------------------------
        public static Vector2 Vector2_new(float x, float y) => new Vector2 { x = x, y = y };
        public static Vector2 Vector2_get_zero() => new Vector2 { x = 0f, y = 0f };
        public static Vector2 Vector2_get_one() => new Vector2 { x = 1f, y = 1f };
        public static Vector2 Vector2_get_up() => new Vector2 { x = 0f, y = 1f };
        public static Vector2 Vector2_get_right() => new Vector2 { x = 1f, y = 0f };
        public static Vector2 Vector2_op_Addition(Vector2 a, Vector2 b) => new Vector2 { x = a.x + b.x, y = a.y + b.y };
        public static Vector2 Vector2_op_Multiply(Vector2 a, float by) => new Vector2 { x = a.x * by, y = a.y * by };
        public static Vector2 Vector2_op_Division(Vector2 a, float by) => new Vector2 { x = a.x / by, y = a.y / by };
        public static Vector2 Vector2_Scale(Vector2 a, Vector2 b) => new Vector2 { x = a.x * b.x, y = a.y * b.y };

        //--- Vector3 ---------------------------------------------------------------------------------------------
        public static Vector3 Vector3_new(float x, float y, float z) => new Vector3 { x = x, y = y, z = z };
        public static void Vector3_ctor(out Vector3 of, float x, float y, float z) => of = new Vector3 { x = x, y = y, z = z };
        public static Vector3 Vector3_get_zero() => new Vector3 { x = 0f, y = 0f, z = 0f };
        public static Vector3 Vector3_get_one() => new Vector3 { x = 1f, y = 1f, z = 1f };
        public static Vector3 Vector3_get_up() => new Vector3 { x = 0f, y = 1f, z = 0f };
        public static Vector3 Vector3_get_down() => new Vector3 { x = 0f, y = -1f, z = 0f };
        public static Vector3 Vector3_get_right() => new Vector3 { x = 1f, y = 0f, z = 0f };
        public static Vector3 Vector3_get_forward() => new Vector3 { x = 0f, y = 0f, z = 1f };
        public static Vector3 Vector3_op_Addition(Vector3 a, Vector3 b) => new Vector3 { x = a.x + b.x, y = a.y + b.y, z = a.z + b.z };
        public static Vector3 Vector3_op_Subtraction(Vector3 a, Vector3 b) => new Vector3 { x = a.x - b.x, y = a.y - b.y, z = a.z - b.z };
        public static Vector3 Vector3_op_UnaryNegation(Vector3 a) => new Vector3 { x = -a.x, y = -a.y, z = -a.z };
        public static Vector3 Vector3_op_Multiply(Vector3 a, float by) => new Vector3 { x = a.x * by, y = a.y * by, z = a.z * by };
        public static Vector3 Vector3_op_Multiply(float by, Vector3 a) => new Vector3 { x = a.x * by, y = a.y * by, z = a.z * by };
        public static Vector3 Vector3_op_Division(Vector3 a, float by) => new Vector3 { x = a.x / by, y = a.y / by, z = a.z / by };
        public static Vector3 Vector3_Scale(Vector3 a, Vector3 b) => new Vector3 { x = a.x * b.x, y = a.y * b.y, z = a.z * b.z };
        public static Vector3 Vector3_Min(Vector3 a, Vector3 b) => new Vector3 { x = Mathf.Min(a.x, b.x), y = Mathf.Min(a.y, b.y), z = Mathf.Min(a.z, b.z) };
        public static Vector3 Vector3_Max(Vector3 a, Vector3 b) => new Vector3 { x = Mathf.Max(a.x, b.x), y = Mathf.Max(a.y, b.y), z = Mathf.Max(a.z, b.z) };
        public static float Vector3_Dot(Vector3 a, Vector3 b) => a.x * b.x + a.y * b.y + a.z * b.z;
        public static Vector3 Vector3_Cross(Vector3 a, Vector3 b) =>
            new Vector3 { x = a.y * b.z - a.z * b.y, y = a.z * b.x - a.x * b.z, z = a.x * b.y - a.y * b.x };
        public static float Vector3_get_sqrMagnitude(ref Vector3 of) => of.x * of.x + of.y * of.y + of.z * of.z;
        public static float Vector3_get_magnitude(ref Vector3 of) => MathF.Sqrt(of.x * of.x + of.y * of.y + of.z * of.z);
        public static Vector3 Vector3_get_normalized(ref Vector3 of)
        {
            float length = MathF.Sqrt(of.x * of.x + of.y * of.y + of.z * of.z);
            return length > 1e-5f ? new Vector3 { x = of.x / length, y = of.y / length, z = of.z / length } : default;
        }
        public static void Vector3_Normalize(ref Vector3 of) => of = Vector3_get_normalized(ref of);
        public static float Vector3_Distance(Vector3 a, Vector3 b)
        {
            float x = a.x - b.x, y = a.y - b.y, z = a.z - b.z;
            return MathF.Sqrt(x * x + y * y + z * z);
        }
        public static float Vector3_Angle(Vector3 a, Vector3 b)
        {
            float lengths = MathF.Sqrt((a.x * a.x + a.y * a.y + a.z * a.z) * (b.x * b.x + b.y * b.y + b.z * b.z));
            return lengths < 1e-15f ? 0f : MathF.Acos(Mathf.Clamp((a.x * b.x + a.y * b.y + a.z * b.z) / lengths, -1f, 1f)) * Mathf.Rad2Deg;
        }
        public static Vector3 Vector3_ClampMagnitude(Vector3 a, float most)
        {
            float square = a.x * a.x + a.y * a.y + a.z * a.z;
            if (square <= most * most) return a;
            float by = most / MathF.Sqrt(square);
            return new Vector3 { x = a.x * by, y = a.y * by, z = a.z * by };
        }
        public static Vector3 Vector3_Lerp(Vector3 a, Vector3 b, float share)
        {
            share = Mathf.Clamp01(share);
            return new Vector3 { x = a.x + (b.x - a.x) * share, y = a.y + (b.y - a.y) * share, z = a.z + (b.z - a.z) * share };
        }
        public static bool Vector3_op_Equality(Vector3 a, Vector3 b)
        {
            float x = a.x - b.x, y = a.y - b.y, z = a.z - b.z;
            return x * x + y * y + z * z < 9.99999944E-11f;
        }
        public static bool Vector3_op_Inequality(Vector3 a, Vector3 b) => !Vector3_op_Equality(a, b);
        public static float Vector3_get_Item(ref Vector3 of, int axis) => axis == 0 ? of.x : axis == 1 ? of.y : axis == 2 ? of.z : throw new IndexOutOfRangeException();
        public static void Vector3_set_Item(ref Vector3 of, int axis, float value)
        {
            if (axis == 0) of.x = value;
            else if (axis == 1) of.y = value;
            else if (axis == 2) of.z = value;
            else throw new IndexOutOfRangeException();
        }

        //--- Vector4 ---------------------------------------------------------------------------------------------
        public static Vector4 Vector4_new(float x, float y, float z, float w) => new Vector4 { x = x, y = y, z = z, w = w };
        public static void Vector4_ctor(out Vector4 of, float x, float y, float z, float w) => of = new Vector4 { x = x, y = y, z = z, w = w };
        public static Vector4 Vector4_get_zero() => default;
        public static Vector4 Vector4_get_one() => new Vector4 { x = 1f, y = 1f, z = 1f, w = 1f };
        public static Vector4 Vector4_op_Implicit(Vector3 a) => new Vector4 { x = a.x, y = a.y, z = a.z, w = 0f };
        public static Vector3 Vector4_op_Implicit(Vector4 a) => new Vector3 { x = a.x, y = a.y, z = a.z };
        public static Vector4 Vector4_op_Addition(Vector4 a, Vector4 b) => new Vector4 { x = a.x + b.x, y = a.y + b.y, z = a.z + b.z, w = a.w + b.w };
        public static Vector4 Vector4_op_Subtraction(Vector4 a, Vector4 b) => new Vector4 { x = a.x - b.x, y = a.y - b.y, z = a.z - b.z, w = a.w - b.w };
        public static Vector4 Vector4_op_Multiply(Vector4 a, float by) => new Vector4 { x = a.x * by, y = a.y * by, z = a.z * by, w = a.w * by };
        public static Vector4 Vector4_op_Division(Vector4 a, float by) => new Vector4 { x = a.x / by, y = a.y / by, z = a.z / by, w = a.w / by };
        public static bool Vector4_op_Inequality(Vector4 a, Vector4 b)
        {
            float x = a.x - b.x, y = a.y - b.y, z = a.z - b.z, w = a.w - b.w;
            return !(x * x + y * y + z * z + w * w < 9.99999944E-11f);
        }
        public static float Vector4_Dot(Vector4 a, Vector4 b) => a.x * b.x + a.y * b.y + a.z * b.z + a.w * b.w;
        public static float Vector4_get_magnitude(ref Vector4 of) => MathF.Sqrt(of.x * of.x + of.y * of.y + of.z * of.z + of.w * of.w);
        public static Vector4 Vector4_Min(Vector4 a, Vector4 b) =>
            new Vector4 { x = Mathf.Min(a.x, b.x), y = Mathf.Min(a.y, b.y), z = Mathf.Min(a.z, b.z), w = Mathf.Min(a.w, b.w) };
        public static Vector4 Vector4_Max(Vector4 a, Vector4 b) =>
            new Vector4 { x = Mathf.Max(a.x, b.x), y = Mathf.Max(a.y, b.y), z = Mathf.Max(a.z, b.z), w = Mathf.Max(a.w, b.w) };
        public static Vector4 Vector4_Lerp(Vector4 a, Vector4 b, float share)
        {
            share = Mathf.Clamp01(share);
            return new Vector4 { x = a.x + (b.x - a.x) * share, y = a.y + (b.y - a.y) * share, z = a.z + (b.z - a.z) * share, w = a.w + (b.w - a.w) * share };
        }
        public static float Vector4_get_Item(ref Vector4 of, int axis) =>
            axis == 0 ? of.x : axis == 1 ? of.y : axis == 2 ? of.z : axis == 3 ? of.w : throw new IndexOutOfRangeException();
        public static void Vector4_set_Item(ref Vector4 of, int axis, float value)
        {
            if (axis == 0) of.x = value;
            else if (axis == 1) of.y = value;
            else if (axis == 2) of.z = value;
            else if (axis == 3) of.w = value;
            else throw new IndexOutOfRangeException();
        }

        //--- Vector3Int, Vector2Int ------------------------------------------------------------------------------
        public static Vector3Int Vector3Int_new(int x, int y, int z) => new Vector3Int { m_X = x, m_Y = y, m_Z = z };
        public static void Vector3Int_ctor(out Vector3Int of, int x, int y, int z) => of = new Vector3Int { m_X = x, m_Y = y, m_Z = z };
        public static Vector3Int Vector3Int_get_zero() => default;
        public static int Vector3Int_get_x(ref Vector3Int of) => of.m_X;
        public static int Vector3Int_get_y(ref Vector3Int of) => of.m_Y;
        public static int Vector3Int_get_z(ref Vector3Int of) => of.m_Z;
        public static int Vector3Int_get_Item(ref Vector3Int of, int axis) => axis == 0 ? of.m_X : axis == 1 ? of.m_Y : axis == 2 ? of.m_Z : throw new IndexOutOfRangeException();
        public static void Vector3Int_set_Item(ref Vector3Int of, int axis, int value)
        {
            if (axis == 0) of.m_X = value;
            else if (axis == 1) of.m_Y = value;
            else if (axis == 2) of.m_Z = value;
            else throw new IndexOutOfRangeException();
        }
        public static int Vector3Int_get_sqrMagnitude(ref Vector3Int of) => of.m_X * of.m_X + of.m_Y * of.m_Y + of.m_Z * of.m_Z;
        public static Vector3 Vector3Int_op_Implicit(Vector3Int a) => new Vector3 { x = a.m_X, y = a.m_Y, z = a.m_Z };
        public static Vector3Int Vector3Int_op_Addition(Vector3Int a, Vector3Int b) => new Vector3Int { m_X = a.m_X + b.m_X, m_Y = a.m_Y + b.m_Y, m_Z = a.m_Z + b.m_Z };
        public static Vector3Int Vector3Int_op_Subtraction(Vector3Int a, Vector3Int b) => new Vector3Int { m_X = a.m_X - b.m_X, m_Y = a.m_Y - b.m_Y, m_Z = a.m_Z - b.m_Z };
        public static Vector3Int Vector3Int_op_Multiply(Vector3Int a, int by) => new Vector3Int { m_X = a.m_X * by, m_Y = a.m_Y * by, m_Z = a.m_Z * by };
        public static bool Vector3Int_op_Equality(Vector3Int a, Vector3Int b) => a.m_X == b.m_X && a.m_Y == b.m_Y && a.m_Z == b.m_Z;
        public static bool Vector3Int_op_Inequality(Vector3Int a, Vector3Int b) => a.m_X != b.m_X || a.m_Y != b.m_Y || a.m_Z != b.m_Z;
        public static Vector2Int Vector2Int_new(int x, int y) => new Vector2Int { m_X = x, m_Y = y };
        public static Vector2Int Vector2Int_get_zero() => default;
        public static int Vector2Int_get_x(ref Vector2Int of) => of.m_X;
        public static int Vector2Int_get_y(ref Vector2Int of) => of.m_Y;

        //--- Color -----------------------------------------------------------------------------------------------
        public static Color Color_new(float r, float g, float b, float a) => new Color { r = r, g = g, b = b, a = a };
        public static Color Color_get_clear() => default;
        public static Color Color_get_black() => new Color { r = 0f, g = 0f, b = 0f, a = 1f };
        public static Color Color_get_white() => new Color { r = 1f, g = 1f, b = 1f, a = 1f };
        public static Color Color_op_Multiply(Color c, float by) => new Color { r = c.r * by, g = c.g * by, b = c.b * by, a = c.a * by };
        public static float Color_get_maxColorComponent(ref Color of) => Mathf.Max(of.r, of.g, of.b);
        public static Color Color32_op_Implicit(Color32 c) => new Color { r = c.r / 255f, g = c.g / 255f, b = c.b / 255f, a = c.a / 255f };

        //--- Matrix4x4 -------------------------------------------------------------------------------------------
        public static Matrix4x4 Matrix4x4_get_identity() => new Matrix4x4 { m00 = 1f, m11 = 1f, m22 = 1f, m33 = 1f };
        public static Matrix4x4 Matrix4x4_Translate(Vector3 by) => new Matrix4x4 { m00 = 1f, m11 = 1f, m22 = 1f, m33 = 1f, m03 = by.x, m13 = by.y, m23 = by.z };
        public static Matrix4x4 Matrix4x4_Scale(Vector3 by) => new Matrix4x4 { m00 = by.x, m11 = by.y, m22 = by.z, m33 = 1f };
        public static Matrix4x4 Matrix4x4_op_Multiply(Matrix4x4 a, Matrix4x4 b) => new Matrix4x4
        {
            m00 = a.m00 * b.m00 + a.m01 * b.m10 + a.m02 * b.m20 + a.m03 * b.m30,
            m01 = a.m00 * b.m01 + a.m01 * b.m11 + a.m02 * b.m21 + a.m03 * b.m31,
            m02 = a.m00 * b.m02 + a.m01 * b.m12 + a.m02 * b.m22 + a.m03 * b.m32,
            m03 = a.m00 * b.m03 + a.m01 * b.m13 + a.m02 * b.m23 + a.m03 * b.m33,
            m10 = a.m10 * b.m00 + a.m11 * b.m10 + a.m12 * b.m20 + a.m13 * b.m30,
            m11 = a.m10 * b.m01 + a.m11 * b.m11 + a.m12 * b.m21 + a.m13 * b.m31,
            m12 = a.m10 * b.m02 + a.m11 * b.m12 + a.m12 * b.m22 + a.m13 * b.m32,
            m13 = a.m10 * b.m03 + a.m11 * b.m13 + a.m12 * b.m23 + a.m13 * b.m33,
            m20 = a.m20 * b.m00 + a.m21 * b.m10 + a.m22 * b.m20 + a.m23 * b.m30,
            m21 = a.m20 * b.m01 + a.m21 * b.m11 + a.m22 * b.m21 + a.m23 * b.m31,
            m22 = a.m20 * b.m02 + a.m21 * b.m12 + a.m22 * b.m22 + a.m23 * b.m32,
            m23 = a.m20 * b.m03 + a.m21 * b.m13 + a.m22 * b.m23 + a.m23 * b.m33,
            m30 = a.m30 * b.m00 + a.m31 * b.m10 + a.m32 * b.m20 + a.m33 * b.m30,
            m31 = a.m30 * b.m01 + a.m31 * b.m11 + a.m32 * b.m21 + a.m33 * b.m31,
            m32 = a.m30 * b.m02 + a.m31 * b.m12 + a.m32 * b.m22 + a.m33 * b.m32,
            m33 = a.m30 * b.m03 + a.m31 * b.m13 + a.m32 * b.m23 + a.m33 * b.m33,
        };
        public static Vector3 Matrix4x4_MultiplyPoint3x4(ref Matrix4x4 of, Vector3 p) => new Vector3
        {
            x = of.m00 * p.x + of.m01 * p.y + of.m02 * p.z + of.m03,
            y = of.m10 * p.x + of.m11 * p.y + of.m12 * p.z + of.m13,
            z = of.m20 * p.x + of.m21 * p.y + of.m22 * p.z + of.m23,
        };
        public static Vector3 Matrix4x4_MultiplyVector(ref Matrix4x4 of, Vector3 p) => new Vector3
        {
            x = of.m00 * p.x + of.m01 * p.y + of.m02 * p.z,
            y = of.m10 * p.x + of.m11 * p.y + of.m12 * p.z,
            z = of.m20 * p.x + of.m21 * p.y + of.m22 * p.z,
        };
        public static unsafe float Matrix4x4_get_Item(ref Matrix4x4 of, int row, int column)
        {
            if ((uint)row > 3 || (uint)column > 3) throw new IndexOutOfRangeException();
            fixed (Matrix4x4* start = &of) return ((float*)start)[row + column * 4];
        }
        public static unsafe Vector4 Matrix4x4_GetColumn(ref Matrix4x4 of, int column)
        {
            if ((uint)column > 3) throw new IndexOutOfRangeException();
            fixed (Matrix4x4* start = &of) return ((Vector4*)start)[column];
        }
        public static unsafe void Matrix4x4_SetColumn(ref Matrix4x4 of, int column, Vector4 value)
        {
            if ((uint)column > 3) throw new IndexOutOfRangeException();
            fixed (Matrix4x4* start = &of) ((Vector4*)start)[column] = value;
        }
        public static unsafe Vector4 Matrix4x4_GetRow(ref Matrix4x4 of, int row)
        {
            if ((uint)row > 3) throw new IndexOutOfRangeException();
            fixed (Matrix4x4* start = &of)
            {
                float* of4 = (float*)start + row;
                return new Vector4 { x = of4[0], y = of4[4], z = of4[8], w = of4[12] };
            }
        }
        public static float Matrix4x4_get_determinant(ref Matrix4x4 of)
        {
            Pairs(ref of, out Six top, out Six low);
            return (float)Determinant(ref top, ref low);
        }
        public static Matrix4x4 Matrix4x4_get_inverse(ref Matrix4x4 of)
        {
            Pairs(ref of, out Six s, out Six c);
            double all = Determinant(ref s, ref c);
            if (all == 0.0) return default;
            double by = 1.0 / all;
            return new Matrix4x4
            {
                m00 = (float)((of.m11 * c.F - of.m12 * c.E + of.m13 * c.D) * by),
                m01 = (float)((-of.m01 * c.F + of.m02 * c.E - of.m03 * c.D) * by),
                m02 = (float)((of.m31 * s.F - of.m32 * s.E + of.m33 * s.D) * by),
                m03 = (float)((-of.m21 * s.F + of.m22 * s.E - of.m23 * s.D) * by),
                m10 = (float)((-of.m10 * c.F + of.m12 * c.C - of.m13 * c.B) * by),
                m11 = (float)((of.m00 * c.F - of.m02 * c.C + of.m03 * c.B) * by),
                m12 = (float)((-of.m30 * s.F + of.m32 * s.C - of.m33 * s.B) * by),
                m13 = (float)((of.m20 * s.F - of.m22 * s.C + of.m23 * s.B) * by),
                m20 = (float)((of.m10 * c.E - of.m11 * c.C + of.m13 * c.A) * by),
                m21 = (float)((-of.m00 * c.E + of.m01 * c.C - of.m03 * c.A) * by),
                m22 = (float)((of.m30 * s.E - of.m31 * s.C + of.m33 * s.A) * by),
                m23 = (float)((-of.m20 * s.E + of.m21 * s.C - of.m23 * s.A) * by),
                m30 = (float)((-of.m10 * c.D + of.m11 * c.B - of.m12 * c.A) * by),
                m31 = (float)((of.m00 * c.D - of.m01 * c.B + of.m02 * c.A) * by),
                m32 = (float)((-of.m30 * s.D + of.m31 * s.B - of.m32 * s.A) * by),
                m33 = (float)((of.m20 * s.D - of.m21 * s.B + of.m22 * s.A) * by),
            };
        }

        // The 2 x 2 determinants of the upper two rows and of the lower two, over the column pairs 01 02 03 12 13 23
        private struct Six { public double A, B, C, D, E, F; }

        private static void Pairs(ref Matrix4x4 of, out Six top, out Six low)
        {
            double m00 = of.m00, m01 = of.m01, m02 = of.m02, m03 = of.m03, m10 = of.m10, m11 = of.m11, m12 = of.m12, m13 = of.m13;
            double m20 = of.m20, m21 = of.m21, m22 = of.m22, m23 = of.m23, m30 = of.m30, m31 = of.m31, m32 = of.m32, m33 = of.m33;
            top = new Six { A = m00 * m11 - m10 * m01, B = m00 * m12 - m10 * m02, C = m00 * m13 - m10 * m03,
                            D = m01 * m12 - m11 * m02, E = m01 * m13 - m11 * m03, F = m02 * m13 - m12 * m03 };
            low = new Six { A = m20 * m31 - m30 * m21, B = m20 * m32 - m30 * m22, C = m20 * m33 - m30 * m23,
                            D = m21 * m32 - m31 * m22, E = m21 * m33 - m31 * m23, F = m22 * m33 - m32 * m23 };
        }

        private static double Determinant(ref Six s, ref Six c) => s.A * c.F - s.B * c.E + s.C * c.D + s.D * c.C - s.E * c.B + s.F * c.A;

        //--- Bounds, Plane, Quaternion ---------------------------------------------------------------------------
        public static Bounds Bounds_new(Vector3 center, Vector3 size) => new Bounds { m_Center = center, m_Extents = new Vector3 { x = size.x * 0.5f, y = size.y * 0.5f, z = size.z * 0.5f } };
        public static void Bounds_ctor(out Bounds of, Vector3 center, Vector3 size) => of = Bounds_new(center, size);
        public static Vector3 Bounds_get_center(ref Bounds of) => of.m_Center;
        public static void Bounds_set_center(ref Bounds of, Vector3 value) => of.m_Center = value;
        public static Vector3 Bounds_get_extents(ref Bounds of) => of.m_Extents;
        public static Vector3 Bounds_get_size(ref Bounds of) => new Vector3 { x = of.m_Extents.x * 2f, y = of.m_Extents.y * 2f, z = of.m_Extents.z * 2f };
        public static Vector3 Bounds_get_min(ref Bounds of) => Vector3_op_Subtraction(of.m_Center, of.m_Extents);
        public static Vector3 Bounds_get_max(ref Bounds of) => Vector3_op_Addition(of.m_Center, of.m_Extents);
        public static void Bounds_Encapsulate(ref Bounds of, Vector3 point)
        {
            Vector3 least = Vector3_Min(Bounds_get_min(ref of), point), most = Vector3_Max(Bounds_get_max(ref of), point);
            of.m_Extents = Vector3_op_Multiply(Vector3_op_Subtraction(most, least), 0.5f);
            of.m_Center = Vector3_op_Addition(least, of.m_Extents);
        }
        public static void Bounds_Encapsulate(ref Bounds of, Bounds other)
        {
            Bounds_Encapsulate(ref of, Bounds_get_min(ref other));
            Bounds_Encapsulate(ref of, Bounds_get_max(ref other));
        }
        public static void Bounds_Expand(ref Bounds of, float by) => of.m_Extents = new Vector3 { x = of.m_Extents.x + by * 0.5f, y = of.m_Extents.y + by * 0.5f, z = of.m_Extents.z + by * 0.5f };
        public static bool Bounds_Contains(ref Bounds of, Vector3 point) =>
            MathF.Abs(point.x - of.m_Center.x) <= of.m_Extents.x && MathF.Abs(point.y - of.m_Center.y) <= of.m_Extents.y
            && MathF.Abs(point.z - of.m_Center.z) <= of.m_Extents.z;
        public static bool Bounds_Intersects(ref Bounds of, Bounds other) =>
            MathF.Abs(other.m_Center.x - of.m_Center.x) <= of.m_Extents.x + other.m_Extents.x
            && MathF.Abs(other.m_Center.y - of.m_Center.y) <= of.m_Extents.y + other.m_Extents.y
            && MathF.Abs(other.m_Center.z - of.m_Center.z) <= of.m_Extents.z + other.m_Extents.z;
        public static float Bounds_SqrDistance(ref Bounds of, Vector3 point)
        {
            float x = Mathf.Max(MathF.Abs(point.x - of.m_Center.x) - of.m_Extents.x, 0f), y = Mathf.Max(MathF.Abs(point.y - of.m_Center.y) - of.m_Extents.y, 0f),
                  z = Mathf.Max(MathF.Abs(point.z - of.m_Center.z) - of.m_Extents.z, 0f);
            return x * x + y * y + z * z;
        }
        public static Vector3 Bounds_ClosestPoint(ref Bounds of, Vector3 point) => Vector3_Min(Vector3_Max(point, Bounds_get_min(ref of)), Bounds_get_max(ref of));
        public static Vector3 Plane_get_normal(ref Plane of) => of.m_Normal;
        public static float Plane_get_distance(ref Plane of) => of.m_Distance;
        public static float Plane_GetDistanceToPoint(ref Plane of, Vector3 point) => Vector3_Dot(of.m_Normal, point) + of.m_Distance;
        public static Quaternion Quaternion_new(float x, float y, float z, float w) => new Quaternion { x = x, y = y, z = z, w = w };
        public static Quaternion Quaternion_get_identity() => new Quaternion { w = 1f };
    }
}
