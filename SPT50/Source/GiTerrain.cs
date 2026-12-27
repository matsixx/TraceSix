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
    // A terrain's samples and holes (false = one)
    internal static class GiTerrain
    {
        private const int ArrayHeader = 0x20;   // a two-dimensional game array's, in bytes

        internal static unsafe TerrainGrid<float> Heights(TerrainData terrain, int res)
        {
            var array = terrain.GetHeights(0, 0, res, res);
            float[] heights = new ReadOnlySpan<float>((byte*)array.Pointer + ArrayHeader, res * res).ToArray();
            GC.KeepAlive(array);
            return new TerrainGrid<float>(heights, res, res);
        }

        // null: none, or not to be read
        internal static unsafe TerrainGrid<bool> Holes(TerrainData terrain)
        {
            int res = terrain.holesResolution;
            if (res <= 0) return null;
            var solid = new bool[res * res];
            try
            {
                fixed (bool* start = solid)
                {
                    var into = new UnityEngine.Bindings.ManagedSpanWrapper(start, solid.Length);
                    TerrainData.Internal_GetHoles_Injected(terrain.m_CachedPtr, 0, 0, res, res, ref into);
                }
                return new TerrainGrid<bool>(solid, res, res);
            }
            catch (Exception error)
            {
                Plugin.MyLog.LogWarning("[TraceSix] Ray tracing: the terrain's holes could not be read (" + error.Message + "): its tunnel mouths are closed for the rays.");
                return null;
            }
        }
    }

    // A two-dimensional array [row, column]: the game's own have no type on the plugin side.
    internal sealed class TerrainGrid<T>
    {
        private readonly T[] _values;
        private readonly int _rows, _columns;

        public TerrainGrid(T[] values, int rows, int columns)
        {
            _values = values;
            _rows = rows;
            _columns = columns;
        }

        public T this[int row, int column] => _values[row * _columns + column];
        public int GetLength(int dimension) => dimension == 0 ? _rows : _columns;
    }
}
