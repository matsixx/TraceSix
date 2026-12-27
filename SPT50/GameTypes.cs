// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

// Game and loader types the shared code uses by one name
global using SPTushonka.Reflection.Patching;
global using LightArray = Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<UnityEngine.Light>;
global using TargetArray = Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<UnityEngine.Rendering.RenderTargetIdentifier>;
global using ScopeUpdater = OpticCameraUpdaterRs;
global using KeyboardShortcut = BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut;
// (the game has old ones of the same names as well)
global using IndoorVolume = RenderStackStructure.StencilShadowsStructure.SceneObjects.StencilShadow;
global using OpeningMark = RenderStackStructure.StencilShadowsStructure.SceneObjects.AnalyticSource;
