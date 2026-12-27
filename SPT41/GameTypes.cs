// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

// Game and loader types the shared code uses by one name
global using SPT.Reflection.Patching;
global using GiHost = UnityEngine.MonoBehaviour;
global using GiCameraPass = UnityEngine.MonoBehaviour;
global using LightArray = UnityEngine.Light[];
global using TargetArray = UnityEngine.Rendering.RenderTargetIdentifier[];
global using ScopeUpdater = EFT.CameraControl.OpticComponentUpdater;
global using IndoorVolume = StencilShadow;
global using OpeningMark = AnalyticSource;
