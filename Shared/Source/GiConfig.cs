// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;

namespace TraceSix.Source
{
    // ConfigurationManager reads these by name: IsAdvanced hides a setting until "Advanced settings" is ticked,
    // Order sorts within a section (higher first), Browsable = false keeps it out of the menu.
    internal sealed class ConfigurationManagerAttributes { public bool? IsAdvanced; public int? Order; public bool? Browsable; }

    // "Show Ray Traced Light": Split = ray-traced on the left half, the voxel light on the right.
    public enum RtViewMode { Off, Full, Split, AmbientOcclusion, Albedo, AlbedoVsGame, Sources, Guided, ShadowGuide, History }
    public enum RtAoMode { Off, ScreenSpace, RayTraced }
    public enum RtShadowRaysMode { Full, Half, Quarter }
    // Debug "Glass View": one term of the see-through glass alone (TraceSixProbes GLASS)
    public enum GlassViewMode { Off, SunShadow, IndirectLight, ProbeAmbient, Reflections, SunLight, Fog, Lamps }
    // Debug "Show Lookup Path" (TraceSixProbes GRIDS, _GiPathView)
    public enum LookupPathMode { Off, Rule, WayOut, Ceiling, Floor, OwnLight, Thin }
    public enum SmoothingTestMode { Normal, NoBlur, NoDetail, NoTurn, StrictSurface }
    // GiObjectLight, the fixed picture loot, bodies, hands and guns reflect: Game = as the game draws it, FollowTheLight = as bright as the light
    // where they are, Remove = taken off (ReflectSix reflects instead), Auto = Remove where ReflectSix draws its reflections, else FollowTheLight
    public enum ObjectReflectionsMode { Auto, Game, FollowTheLight, Remove }

    internal static class GiConfig
    {
        // General
        public static ConfigEntry<string> Preset;        // GiPresets
        public static ConfigEntry<bool> Enabled;
        public static ConfigEntry<KeyboardShortcut> ToggleKey;
        public static ConfigEntry<float> Strength;
        public static ConfigEntry<float> AreaFills;      // GiAreaFills
        public static ConfigEntry<float> PaintedShadows; // GiPaintedShadows
        public static ConfigEntry<bool> SkyFromCloudSix;
        public static ConfigEntry<int> Reach, Height, Layers, Steady;
        public static ConfigEntry<bool> Smooth, Between, Lamps, Moving, Scopes, VrSupport, Glow, CellVis;
        // GiProbes: a light volume update over two frames (its rays, then the rest); false = the whole update every frame
        public static readonly FixedSetting<bool> SplitRedo = new FixedSetting<bool>(true);
        public static readonly FixedSetting<bool> LensMask = new FixedSetting<bool>(true);   // GiCamera: _GiLensMask; false = the pixels the lens never shows lit too
        public static readonly FixedSetting<bool> OpenHoles = new FixedSetting<bool>(true);
        public static ConfigEntry<bool> Strings;         // GiStrings
        public static ConfigEntry<float> StringsStrength;
        public static ConfigEntry<float> ObjShine;       // GiObjectLight
        public static ConfigEntry<float> ClothLight;     // GiCloth
        public static ConfigEntry<bool> FineAo;          // VoxelScene's AO copy + GISixFineAo.cginc
        public static ConfigEntry<float> FineAoStrength;
        public static ConfigEntry<bool> GameGlassTint;   // GiGameGlass
        public static ConfigEntry<bool> RtGameGlassRefl;   // GiRtGameGlassRefl
        public static ConfigEntry<int> RtGameGlassStep;
        public static ConfigEntry<bool> RtGlassDenoise;
        public static ConfigEntry<bool> RtReflSmooth;
        public static ConfigEntry<string> SkipMaps;
        // General: the light cells
        public static readonly FixedSetting<bool> Fills = new FixedSetting<bool>(true);
        public static ConfigEntry<int> CellRays, RayBudget;
        public static ConfigEntry<bool> CellNoise;       // GiProbes: _GiCellNoise
        public static ConfigEntry<bool> SealFar;         // GiCamera: _GiSealFar (GISixProbes Underground, IndirectLight)
        public static readonly FixedSetting<float> GlowGap = new FixedSetting<float>(1f);
        // Always on, out of the menu
        public static readonly FixedSetting<float> GlowInTheDark = new FixedSetting<float>(0f);          // GiGlow: how much of the game's own glow is kept
        public static readonly FixedSetting<bool> ShareEyes = new FixedSetting<bool>(true);              // GiCamera: the right eye takes the left eye's light
        public static readonly FixedSetting<bool> ObjAmbientOff = new FixedSetting<bool>(true);          // GiObjectLight
        public static readonly FixedSetting<ObjectReflectionsMode> ObjRefl = new FixedSetting<ObjectReflectionsMode>(ObjectReflectionsMode.Auto);
        public static readonly FixedSetting<bool> NetLight = new FixedSetting<bool>(true);               // _GiNetBlend (GISixProbes NetBusy)
        public static readonly FixedSetting<bool> RtShapes = new FixedSetting<bool>(true);               // GiLampShapes
        public static readonly FixedSetting<bool> RtLoot = new FixedSetting<bool>(true);                 // GiRtDynamic
        public static readonly FixedSetting<bool> RtGameGlassBehind = new FixedSetting<bool>(true);      // GiRtGameGlassRefl
        // Glass
        public static ConfigEntry<bool> GlassSeeThrough;
        public static ConfigEntry<float> GlassAlpha, GlassTint, GlassFrost;
        public static ConfigEntry<bool> GlassSsr;
        public static ConfigEntry<bool> LensRefl;        // GiLens
        public static ConfigEntry<bool> GameGlassShading;   // GiGameGlassShading
        // Voxel World (advanced: changing one reads the map again or rebuilds a volume)
        public static ConfigEntry<bool> MidVoxels, CoarseFull, ColliderLayer, CullLayer, LampFixtures;
        public static ConfigEntry<int> DrawBudget;
        // Debug
        public static ConfigEntry<bool> VoxelDebug, LightDebug, EdgeDebug, GridDebug, EdgeOwnLookup, ThinNormal;
        public static ConfigEntry<SmoothingTestMode> SmoothTest;
        public static ConfigEntry<bool> AheadNow, OverheadNow, LampsNow, UnderNow, SpotNow, SpotAim, DebugLog, SunFlicker, LampCensusNow, LightPassMark, SunPassOwn, LogGpuTime;
        public static ConfigEntry<GlassViewMode> GlassView;
        public static ConfigEntry<LookupPathMode> PathView;
        public static ConfigEntry<RtViewMode> RtView;
        public static ConfigEntry<bool> RtSurfaceNow, RtCharNow;
        // Ray Tracing (GiRt). RtTest = "Ray Tracing", RtApply = "RT Global Illumination"
        public static ConfigEntry<bool> RtTest, RtApply, RtBounce, RtTextures, RtCells, RtSunShadows, RtDirectLamps, RtPanels, RtSunScopes, RtLampScopes, RtLightScopes, RtGlassSun, RtSteadyEdges, RtMovePixels, RtChars, RtSway;
        // The ray-traced light on the VR camera and its stereo blend: out of the menu (VR keeps the voxel light), the code kept
        public static readonly FixedSetting<bool> RtVr = new FixedSetting<bool>(false), RtStereo = new FixedSetting<bool>(true);
        public static ConfigEntry<RtAoMode> RtAo;
        public static ConfigEntry<RtShadowRaysMode> RtShadowRays;
        public static ConfigEntry<int> RtRays, RtStep, RtScopeStep;
        // Ray Tracing: the rays, the denoiser, the shadows
        public static ConfigEntry<bool> RtHalf, RtReuse, RtGuide, RtDenoise, RtPreBlur, RtStabilize, RtInstantSwitch, RtSunSkipAway, RtShadowDn;
        public static readonly FixedSetting<bool> RtSpread = new FixedSetting<bool>(false);
        public static readonly FixedSetting<bool> RtRelax = new FixedSetting<bool>(false);
        public static readonly FixedSetting<bool> RtLampReuse = new FixedSetting<bool>(true);
        public static ConfigEntry<int> RtHistory, RtReuseHistory, RtCellVisRays, RtTexSize, RtAoRays, RtVoxNew, RtDynMax, RtWindMax;
        public static ConfigEntry<float> RtLength, RtCover, RtSunLen, RtShadowKeep, RtReuseLimit, RtSunSoft, RtAoRadius, RtDynReach, RtTreeReach, RtLampSize, RtWindReach;

        // What the mod goes by: the settings, unless SixBench's detail run (GiTest) is overriding them.
        public static bool On => Enabled.Value && !GiTest.Off && !GiHideout.Away;
        public static bool Smoothed => Smooth.Value;
        public static bool Quartered => Smoothed && !GiTest.PerPixel;   // (always on but for the bench's per-pixel row)
        public static bool Flashing => Quartered && Moving.Value && Lamps.Value;

        private static ConfigDescription Basic(string text, int order, AcceptableValueBase values = null) =>
            new ConfigDescription(text, values, new ConfigurationManagerAttributes { Order = 1000 + order });   // above the advanced ones
        private static ConfigDescription Advanced(string text, int order, AcceptableValueBase values = null) =>
            new ConfigDescription(text, values, new ConfigurationManagerAttributes { IsAdvanced = true, Order = order });
        // A setting that is not in the menu: its value fixed in code (UnityExplorer can still change Value, for testing)
        public sealed class FixedSetting<T>
        {
            public T Value { get; set; }
            public FixedSetting(T value) { Value = value; }
        }
        private static ConfigDescription Hidden(string text) =>
            new ConfigDescription(text, null, new ConfigurationManagerAttributes { Browsable = false });

        // The sections, numbered so the menu lists them in this order
        private const string G = "1. General", R = "2. Ray Tracing", L = "3. Glass", W = "4. Voxel World", D = "5. Debug";

        public static void Bind(ConfigFile cfg)
        {
            // A new version starts from its own defaults (as CloudSix does): the settings file is emptied when
            // the version it was written by is not this one, so a retuned default or a renamed setting leaves
            // no old value behind. Every release does this.
            string currentVersion = BepInEx.MetadataHelper.GetMetadata(typeof(Plugin)).Version.ToString();
            var version = cfg.Bind("Internal", "ConfigVersion", "", Hidden("Do not modify"));
            if (version == null || version.Value != currentVersion)
            {
                cfg.Clear();
                System.IO.File.WriteAllText(cfg.ConfigFilePath, "");
                cfg.Reload();
                version = cfg.Bind("Internal", "ConfigVersion", currentVersion, Hidden("Do not modify"));
                version.Value = currentVersion;
                cfg.Save();
                Plugin.MyLog.LogInfo($"Config reset for version {currentVersion}");
            }
            bool save = cfg.SaveOnConfigSet;
            cfg.SaveOnConfigSet = false;

            //--- 1. General ----------------------------------------------------------------------------------
            Preset = cfg.Bind(G, "Preset", GiPresets.VoxelGi, Basic(
                "Sets all the ray tracing switches at once.\n"
                + "Voxel GI: no ray tracing.\n"
                + "Voxel RTGI: only Ray-Traced Light Cells.\n"
                + "RTGI: only RT Global Illumination and its second bounce.\n"
                + "Recommended RT: everything except RT Global Illumination.\n"
                + "Full RT: everything.\n"
                + "RT Medium: everything except sun shadows.\n"
                + "RT Low: everything except sun shadows, lamp shadows and the second bounce.\n"
                + "Custom: your own mix.", 102, new AcceptableValueList<string>(GiPresets.Names)));
            Enabled = cfg.Bind(G, "Enabled", true, Basic(
                "Turns TraceSix on or off.", 101));
            ToggleKey = cfg.Bind(G, "Toggle Key", new KeyboardShortcut(UnityEngine.KeyCode.Insert), Basic(
                "The key that turns TraceSix on and off while you play, to compare.", 100));
            Strength = cfg.Bind(G, "Strength", 1.2f, Basic(
                "How bright the bounced light is.", 99, new AcceptableValueRange<float>(0f, 3f)));
            SkyFromCloudSix = cfg.Bind(G, "Sky Light From CloudSix", true, Advanced(
                "With CloudSix: the light from the sky comes from CloudSix's sky as you see it - its clouds, dusk and night - "
                + "instead of the game's own ambient, which stays bright until the sun is well down and knows nothing of the "
                + "clouds - at the brightness the sky is shown at. Needs CloudSix's SkyDome mode, custom sky and Publish Sky "
                + "For Reflections; without them, or with this off, the game's ambient is used (its fake sun bounce taken out "
                + "either way).", 98));
            Reach = cfg.Bind(G, "Detail Reach", 24, Basic(
                "How far around you the light has its full detail, in metres. Lower = better fps.", 97, new AcceptableValueList<int>(16, 24)));
            Height = cfg.Bind(G, "Detail Height", 12, Basic(
                "How far above and below you the light has its full detail, in metres. Lower = better fps.", 96, new AcceptableValueList<int>(8, 12)));
            Layers = cfg.Bind(G, "Light Update Rate", 1, Basic(
                "How quickly the light catches up when something changes. Higher = quicker, but lower fps.", 95, new AcceptableValueList<int>(1, 2, 4, 8)));
            Lamps = cfg.Bind(G, "Lamp Light", true, Advanced(
                "The map's lamps bounce their light too, and walls between a lamp and a surface block it. Off = sun and sky "
                + "only. The lamps' own direct light is the game's either way.", 94));
            AreaFills = cfg.Bind(G, "Map Fill Lights", 0.3f, Advanced(
                "How much is left of the soft lights a map was given to stand for bounced light. They cast no shadows and shine through "
                + "walls, on top of the bounced light of this mod. Nearly all of them are on the Lab. Lower = darker corners and clearer "
                + "shadows there. 1 = as the game has them, 0 = none (saves up to 1 ms there).", 93, new AcceptableValueRange<float>(0f, 1f)));
            PaintedShadows = cfg.Bind(G, "Painted Shadows", 1f, Advanced(
                "How dark the game's painted-on shadows are: the dark smudges under vents, pipes, lamps and furniture that are there whether "
                + "something casts a shadow or not. Nearly all of them are on the Lab. Lower them when Ray-Traced Panel Shadows draws the "
                + "real ones. 1 = as the game has them, 0 = none.", 93, new AcceptableValueRange<float>(0f, 1f)));
            Moving = cfg.Bind(G, "Moving Lights", true, Advanced(
                "Flashlights bounce their light too - yours and the nearest few others that are on - following the light "
                + "every frame. Costs something only while such a light is on near you. Needs Lamp Light.", 93));
            Scopes = cfg.Bind(G, "Indirect Light In Scopes", true, Basic(
                "Bounced light in your scope's picture too.", 92));
            VrSupport = cfg.Bind(G, "VR Support", true, Advanced(
                "Runs the mod in VR (SPT-VR): the bounced light, each eye drawn on its own - about twice the flat screen's "
                + "cost. VR keeps the voxel light (the ray-traced light is flat screen only); Ray-Traced Light Cells works in VR "
                + "too. Off = the game's own lighting in VR.", 91));
            SkipMaps = cfg.Bind(G, "Maps Without Indirect Light", "", Advanced(
                "Maps the mod stays off on, by the game's own map names, separated by commas, for example laboratory,labyrinth,hideout "
                + "(the log names the map at the start of every raid). Empty = on everywhere. Read when a raid starts or the hideout is entered.", 89));
            Glow = cfg.Bind(G, "Glowing Surfaces Give Light", true, Advanced(
                "Glowing surfaces that have no lamp of their own - signs, screens, billboards, lit logos, Factory's daylit "
                + "windows - give light too, bounced onto what is around them, as bright as the game draws them. The glow of "
                + "a lamp's own fixture is left to that lamp's light. Switches at once; which surfaces glow is worked out "
                + "when a raid starts.", 88));
            Strings = cfg.Bind(G, "String Lights Give Light", true, Advanced(
                "The Christmas string lights give light: every bulb that is lit lights what is right beside it in its own colour, "
                + "and all of them together light the area around them. No shadows from them up close. Does nothing on a map "
                + "without them.", 88));
            StringsStrength = cfg.Bind(G, "String Lights Strength", 1f, Advanced(
                "How bright the light from string lights is. 1 = what their glow gives.", 88, new AcceptableValueRange<float>(0f, 5f)));
            ObjShine = cfg.Bind(G, "Matte Object Reflections", 1f, Advanced(
                "Loot, bodies, and your hands and gun: matte metal and plastic reflect too, only blurred. How strongly the light "
                + "around them shows as that soft shine - dark in a dark place, nothing extra in full dark. 1 = what the material "
                + "asks for, 0 = off (matte guns look almost black in shade). Parts smooth enough for ReflectSix get its real "
                + "reflections instead.", 86, new AcceptableValueRange<float>(0f, 2f)));
            ClothLight = cfg.Bind(G, "Light Through Cloth", 0.8f, Advanced(
                "Sunlit cloth - tents, tarps, awnings, umbrellas, curtains, flags, camo nets - lets part of the sun through: "
                + "its shaded side glows in the cloth's colour, and that light falls on what is under or behind it. How much "
                + "of the sun on its sunlit side comes through. 0 = off (cloth stops light like a wall). Every light mode, "
                + "flat screen and VR; with ray-traced light, Ray-Traced Textures must be on for the rays to tell cloth apart. "
                + "The cloth found is listed in the log when a raid starts (with Debug Log on).", 85, new AcceptableValueRange<float>(0f, 1f)));
            FineAo = cfg.Bind(G, "Fine Voxel AO", true, Basic(
                "Soft shading in corners and tight spots near you. Only used while RT Global Illumination is off.", 83));
            FineAoStrength = cfg.Bind(G, "Fine Voxel AO Strength", 0.5f, Advanced(
                "How dark Fine Voxel AO makes shut-in places. 0 = none.", 82, new AcceptableValueRange<float>(0f, 1f)));
            Smooth =cfg.Bind(G, "Smooth Indirect Light", true, Advanced(
                "Smooths the light along each surface before it goes on the picture, hiding the blocky edges of the light "
                + "cells. Off = the cells as they are.", 81));
            Steady = cfg.Bind(G, "Steady Indirect Light", 16, Advanced(
                "With Smooth Indirect Light: each pixel's indirect light is averaged over this many frames, following the "
                + "camera's moves, while the light is looked up at a different spot of each 4 x 4 pixel block every frame. "
                + "Far surfaces (a ribbed ceiling, slats) stop flickering as you move. Fewer frames = the light follows "
                + "changes (a moving flashlight's bounce) sooner. 0 = off: one fixed spot a block, nothing kept. Video "
                + "memory: 20 bytes a pixel (75 MB at 2560 x 1440), for each eye in VR.", 80, new AcceptableValueList<int>(0, 4, 8, 16)));
            Between = cfg.Bind(G, "In-Between Detail", true, Advanced(
                "A level of 1 m light cells between the 0.5 m ones around you and the 2 m ones further out, so the light "
                + "gets coarser in two small steps instead of one large one. No frame-time cost, about a third more video "
                + "memory. Off = three levels.", 79));
            CellVis = cfg.Bind(G, "Cell Visibility", true, Advanced(
                "Each light cell keeps how far its rays went in each direction, and a surface takes no light from a cell "
                + "whose rays say something is in the way from there (the space above a hanging ceiling, the far side of a "
                + "thin wall or slats). Video memory: 64 bytes a cell (50 MB at Detail Reach 16, 110 MB at 24, a third "
                + "less at Detail Height 8). Off = only the cells' own tests of what is open.", 78));
            CellRays = cfg.Bind(G, "Rays Per Cell", 16, Advanced(
                "How many rays a light cell sends each time it updates. 32 doubles their cost, and is a little calmer in "
                + "places lit from many directions at once.", 77, new AcceptableValueList<int>(16, 32)));
            CellNoise = cfg.Bind(G, "Calm Noisy Light Cells", true, Advanced(
                "Where a light cell's updates disagree a lot - a dark room or garage lit through a few openings, where only a "
                + "few of its rays reach the bright outside - each update counts for less, down to a quarter, so the bounced "
                + "light there stops boiling. The time of day, clouds over the sun, a lamp switched and a door moved are "
                + "still followed at once. Off = every cell takes the same share of each update.", 76));
            SealFar = cfg.Bind(G, "Seal Far Interiors", true, Advanced(
                "Light cells in the empty space under the map count as solid ground; an indoor surface takes no light from cells "
                + "of another storey (a floor or ceiling between them) - where that leaves it no 8 m cell, the 2 m cells light it, past "
                + "their reach those your line of sight to it passes - and, where no light cell can answer, none from the open sky "
                + "(nor does a ray-traced ray ending in the air indoors). Fixes far underground areas (a garage past the 2 m cells' "
                + "reach) lit like daylight by cells under the map, by the floor above or by the sky. Off = those cells live, and "
                + "such surfaces take cells across floors, then any cell, then the sky.", 75));
            RayBudget = cfg.Bind(G, "Light Ray Budget", 45, Advanced(
                "At most this many in a hundred of the light cells updated in a frame send their rays; the rest wait for "
                + "their next turn. Caps the cost in cluttered places, which then settle a little slower. Cells that have "
                + "just come into reach always send theirs. 100 = no cap.", 74, new AcceptableValueList<int>(100, 60, 45, 30)));

            //--- 3. Glass ------------------------------------------------------------------------------------
            GameGlassShading = cfg.Bind(L, "Game Window Glass Lit By TraceSix", true, Advanced(
                "The game's own see-through windows and car windows drawn with TraceSix's glass: lit by TraceSix's light as the walls "
                + "round them are (a car's windows in a dark garage stay dark, the sky shows in them only where the light comes from "
                + "it), and with FogSix their fog is FogSix's at the glass - none where FogSix draws none, and a window near you takes "
                + "the room's fog as the wall beside it does. Off = the game's window shader (or FogSix's Volumetric Glass).", 100));
            GlassSeeThrough = cfg.Bind(L, "See-Through Glass Windows", true, Advanced(
                "Makes the glass-block windows the game draws as solid walls see-through: what is behind them shows "
                + "through, blurred and tinted by the glass, while the mortar between the blocks stays solid. Off = the "
                + "game's solid look. Switched during a raid, the map is read again: the indirect light drops out for some seconds.", 99));
            GlassAlpha = cfg.Bind(L, "Glass Transparency", 0.2f, Advanced(
                "See-Through Glass Windows: how much of what is behind the glass shows through - and, with Tinted Sunlight Through "
                + "Glass, how deep the colour of the sunlight through it is (lower = deeper). 0 = the game's solid look, 1 = only what is behind it (its reflections stay).", 98, new AcceptableValueRange<float>(0f, 1f)));
            GlassTint = cfg.Bind(L, "Glass Tint", 0.6f, Advanced(
                "See-Through Glass Windows: how much of the glass's own colour what is behind it (and the sunlight through "
                + "it) takes. 0 = clear glass, 1 = the full colour.", 97, new AcceptableValueRange<float>(0f, 1f)));
            GlassFrost = cfg.Bind(L, "Glass Frost", 0.4f, Advanced(
                "See-Through Glass Windows: how blurred what is seen through the glass is. 0 = clear, 1 = strongly frosted.", 96,
                new AcceptableValueRange<float>(0f, 1f)));
            GlassSsr = cfg.Bind(L, "Glass Screen-Space Reflections", true, Advanced(
                "See-Through Glass Windows: the glass also mirrors what is on screen where its reflection meets it (looking along a "
                + "glass wall); each eye sees its own in VR. Off = it reflects the light around "
                + "it and the sky.", 95));
            LensRefl = cfg.Bind(L, "Real Scope Lens Reflections", true, Advanced(
                GameValues.LensGlass + " mirrors the real surroundings, lit by TraceSix's light, "
                + "instead of the fixed picture " + GameValues.LensMaker + " gives it. Only on the gun in your hands. With Ray Tracing (flat screen) "
                + "it traces its reflection against the real geometry (one ray per Game Glass Reflection Pixel Step); in VR or "
                + "without Ray Tracing it looks through TraceSix's voxel world. Off = " + GameValues.LensMaker + "'s own look. "
                + GameValues.LensNone, 94));

            //--- 2. Ray Tracing ------------------------------------------------------------------------------
            RtTest = cfg.Bind(R, "Ray Tracing", false, Basic(
                "Turns on the ray-traced scene that all the ray tracing options below need.", 101));
            RtApply = cfg.Bind(R, "RT Global Illumination", true, Basic(
                "Bounced light made with ray tracing. Off = the voxel light.", 100));
            RtStep = cfg.Bind(R, "Pixel Step", 3, Basic(
                "One light ray for every N x N pixels. Higher = better fps, but softer light.", 99, new AcceptableValueRange<int>(1, 4)));
            RtSteadyEdges = cfg.Bind(R, "Steady Edges", true, Advanced(
                "Each screen pixel keeps its ray-traced light over the last frames where the traced pixels only land on its "
                + "surface some of the time - object edges and things thinner than Pixel Step - so those flicker much less, also at "
                + "a higher Pixel Step. The rest of the picture follows the light as before. Costs one full-screen "
                + "pass and about 90 MB of video memory at 1440p (twice that in VR). Only for RT Global Illumination. Off = each "
                + "pixel takes this frame's light alone.", 97));
            RtMovePixels = cfg.Bind(R, "Move Traced Pixels", false, Advanced(
                "The traced pixel moves to another spot of its Pixel Step block every frame, so over a few frames every screen "
                + "pixel gets rays of its own: thin things (cables, railings, window bars) take their own light instead of the "
                + "surface behind them, and a still picture at a higher Pixel Step comes closer to Pixel Step 1. Needs Steady "
                + "Edges, which keeps each pixel's own light between the frames that trace it. No extra cost. Off = always the "
                + "middle of the block.", 98));
            RtRays = cfg.Bind(R, "Rays Per Pixel", 1, Basic(
                "Light rays for each traced pixel. More = less noise, but much lower fps.", 96, new AcceptableValueRange<int>(1, 16)));
            RtBounce = cfg.Bind(R, "Traced Second Bounce", true, Basic(
                "Traces the light's second bounce too. Less light leaks through walls, but lower fps.", 95));
            RtTextures = cfg.Bind(R, "Ray-Traced Textures", true, Advanced(
                "Rays take the real colour of the textures they hit, and leaves, fences and grates stop rays only where they "
                + "are solid. Off = the voxels' coarser colours. About 100 MB of video memory at the default Ray-Traced "
                + "Texture Size. Takes effect at the next raid.", 94));
            RtCells = cfg.Bind(R, "Ray-Traced Light Cells", true, Basic(
                "Ray tracing for the voxel light: less of it leaks through walls. Works in VR too.", 93));
            RtSunShadows = cfg.Bind(R, "Ray-Traced Sun Shadows", true, Basic(
                "Sun shadows made with ray tracing. Off = the game's own.", 92));
            RtDirectLamps = cfg.Bind(R, "Ray-Traced Direct Lamp Shadows", true, Basic(
                "Lamp shadows made with ray tracing, so lamps don't shine through walls. Off = the game's own.", 91));
            RtPanels = cfg.Bind(R, "Ray-Traced Panel Shadows", true, Basic(
                "Shadows for glowing light panels and tubes, which have none in the game. Mostly on the Lab.", 91));
            // GiRtDynamic: the characters (and their give-back to the game's sun shadow); GiRtTrees: the sway and wind
            RtChars = cfg.Bind(R, "Trace Characters", true, Advanced(
                "The characters within Non-Static Reach of you (Non-Static Max Characters at most, yours always) in the ray-traced "
                + "scene: they cast their sun and lamp shadows from the rays and show in the ray-traced light and reflections. Off = "
                + "the game's own shadows for them (from lamps only while the sun's shadows are ray-traced: with those off, and where "
                + "there is no sun, they cast no lamp shadow at all), and the time spent rebuilding them every frame saved. Needs Ray Tracing.", 90));
            RtSway = cfg.Bind(R, "Trace Swaying Trees", true, Basic(
                "Ray-traced tree shadows sway with the wind. Off = they stand still, for better fps.", 89));
            // GiRtDynamic's loose loot
            RtSunScopes = cfg.Bind(R, "Ray-Traced Sun Shadows In Scopes", true, Advanced(
                "The scope's picture traces its own sun shadows, so what you see through a scope is shadowed like what is "
                + "around it. Needs Ray-Traced Sun Shadows. Off = the game's sun shadows while a scope is in use.", 80));
            RtLampScopes = cfg.Bind(R, "Ray-Traced Lamp Shadows In Scopes", true, Advanced(
                "The scope's picture traces its own lamp shadows, so lamps light what you see through a scope as they light what is "
                + "around it. Needs Ray-Traced Direct Lamp Shadows. Off = the game's own lamp shadow maps while the scope renders "
                + "(it draws them for every lamp it sees).", 79));
            RtGlassSun = cfg.Bind(R, "Tinted Sunlight Through Glass", true, Advanced(
                "Light through the see-through glass-block windows takes the glass's colour (as much as Glass Tint says) - deeper and "
                + "a little darker the lower Glass Transparency is: the sunlight coming in, and the bounced light and sky light the "
                + "windows let in, in every light mode, flat screen and VR. With ray-traced sun shadows the mortar between the blocks "
                + "casts its shadow too. Needs See-Through Glass Windows. Off = the light comes through clear.", 87));
            GameGlassTint = cfg.Bind(R, "Tinted Light Through Game Glass", true, Advanced(
                "The game's own coloured windows - Interchange's glass dome, the blue panes of Streets and Ground Zero, the green "
                + "glass in the Labs - colour the light through them as the see-through glass-block windows do: the sunlight coming in "
                + "and the bounced light, in every light mode, flat screen and VR (the more see-through the pane, the paler its colour). "
                + "Grey glass stays clear. Needs Tinted Sunlight Through Glass; works without See-Through Glass Windows. The glass "
                + "found is listed in the log when a raid starts (with Debug Log on). Takes effect at the next raid. Off = the light "
                + "comes through the game's glass clear.", 86));
            RtGameGlassRefl = cfg.Bind(R, "Ray-Traced Game Glass Reflections", true, Basic(
                "Windows and car windows reflect what is really around them.", 85));
            RtGameGlassStep = cfg.Bind(R, "Game Glass Reflection Pixel Step", 2, Advanced(
                "Ray-Traced Game Glass Reflections and the scope glass of Real Scope Lens Reflections: one ray per N x N pixels of "
                + "glass. 2 = sharper reflections at about four times the rays of 4, 8 = a quarter of them, softer. Only pixels "
                + "showing glass get rays.", 84, new AcceptableValueRange<int>(1, 8)));
            RtReflSmooth = cfg.Bind(R, "Smooth Light In Reflections", true, Advanced(
                "The bounced light on what a ray-traced reflection shows (ReflectSix's, the windows', the scope glass's) comes from "
                + "the light cells, and each cell is a little too bright or too dark: spots in the reflection. On = averaged over "
                + "the cells along the surface, about a metre round each point. Off = the cells as they are.", 83));
            RtGlassDenoise = cfg.Bind(R, "Denoise Glass Reflections", true, Advanced(
                "Ray-Traced Game Glass Reflections and the scope glass of Real Scope Lens Reflections: each ray's light is averaged "
                + "over frames and smoothed where it is still grainy, as ReflectSix does its own. Off = each frame's rays as they are.", 83));
            RtLightScopes = cfg.Bind(R, "Ray-Traced Light In Scopes", true, Basic(
                "Ray-traced bounced light in your scope's picture too. Needs RT Global Illumination.", 82));
            RtScopeStep = cfg.Bind(R, "Scope Pixel Step", 4, Advanced(
                "Pixel Step for the scope's picture (Ray-Traced Light In Scopes): rays from one pixel in every N x N of it. "
                + "4 = about half the cost of 2, softer.", 81, new AcceptableValueRange<int>(1, 4)));
            RtAo = cfg.Bind(R, "Ambient Occlusion", RtAoMode.ScreenSpace, Advanced(
                "Fine contact shading on top of the ray-traced light, for what is smaller than its rays resolve (seams, the "
                + "gap under a crate, where an object meets the floor). ScreenSpace = AOSix's AO (needs AOSix), which also "
                + "covers bots and loot. RayTraced = short rays from every pixel: no screen-space halos, but only the map casts "
                + "it. Off = none.", 78));
            RtDynReach = cfg.Bind(R, "Non-Static Reach", 40f, Advanced(
                "How far from you characters (bots, players, bodies, yours; with Trace Characters) and loose loot are ray-traced, "
                + "in metres: in the reflections, and casting "
                + "their sun and lamp shadows from the rays. Farther = more characters a frame; past it they keep the game's shadow.", 77,
                new AcceptableValueRange<float>(5f, 150f)));
            RtDynMax = cfg.Bind(R, "Non-Static Max Characters", 16, Advanced(
                "The most characters ray-traced at once, the nearest first (yours always); the rest keep the game's shadow.", 76,
                new AcceptableValueRange<int>(1, 64)));
            RtTreeReach = cfg.Bind(R, "Swaying Tree Reach", 60f, Advanced(
                "How far from you trees sway with the wind in the ray-traced scene (their shadows too), in metres. Farther trees "
                + "stand still in it. Within Tree Wind Reach the nearest trees bend branch by branch instead.", 75,
                new AcceptableValueRange<float>(10f, 200f)));
            RtWindReach = cfg.Bind(R, "Tree Wind Reach", 25f, Advanced(
                "How far from you trees bend with the game's wind branch by branch, their leaves fluttering, in the ray-traced scene "
                + "(their shadows too), in metres. Past it they sway as a whole. 0 = none: the leaves keep still in the rays.", 74,
                new AcceptableValueRange<float>(0f, 60f)));
            RtWindMax = cfg.Bind(R, "Tree Wind Max Trees", 24, Advanced(
                "The most trees bent by the wind at once, the nearest first; the rest sway as a whole. More costs a little GPU time "
                + "each (their vertices moved and their ray-tracing structure refitted every other frame).", 73,
                new AcceptableValueRange<int>(1, 32)));
            RtLength = cfg.Bind(R, "Ray Length", 200f, Advanced(
                "How far each ray looks, in metres. Past that, the light comes from the light cells, which are coarser and less steady: with "
                + "short rays, places far from their windows and openings are too dark and their light wanders.", 72,
                new AcceptableValueRange<float>(1f, 200f)));
            RtHalf = cfg.Bind(R, "Half-Rate Tracing", true, Advanced(
                "Each frame only half of the traced pixels trace a new ray, in a checkerboard that swaps every frame; the "
                + "others take their light from the rays around them. Halves the tracing cost. Off = calmer light on ceilings and "
                + "in dim rooms, where few rays find any. Needs Denoise and Pre-Blur, or Reuse Ray Samples.", 71));
            RtReuse = cfg.Bind(R, "Reuse Ray Samples", false, Advanced(
                "ReSTIR GI: each traced pixel keeps the best of what its rays found, and takes over better finds from its "
                + "last frame and from a neighbour (only where a ray confirms nothing is in the way). Neighbours then share the "
                + "same finds, and the light boils: soft patches that wander over ceilings and dim walls. Off = every ray counts "
                + "for itself, which is calmer and costs no more.", 70));
            RtReuseHistory = cfg.Bind(R, "Reuse History", 20, Advanced(
                "Reuse Ray Samples: how many frames a kept sample may stand for. More = calmer light, but a rare bright find "
                + "lingers as a blotch around it. Fewer = blotches clear faster, a little more grain.", 69,
                new AcceptableValueRange<int>(1, 32)));
            RtGuide = cfg.Bind(R, "Guided Light Rays", true, Advanced(
                "Aims the bounced light's rays at where the light comes from: each part of the picture keeps a small map of the "
                + "light its rays found in every direction over the last frames, and its next rays follow it. The average light "
                + "stays the same; less grain and fewer blotches where the light comes in through a window or a doorway. For RT "
                + "Global Illumination. Off = the rays go out evenly.", 67));
            RtReuseLimit = cfg.Bind(R, "Reuse Brightness Limit", 10f, Advanced(
                "Reuse Ray Samples: a sample taken over from a neighbour is left out where it would count more than this many "
                + "times brighter or darker here (corners, where objects meet the floor). Lower = fewer bright specks there, "
                + "a little less light shared.", 68, new AcceptableValueRange<float>(1.5f, 10f)));
            RtDenoise = cfg.Bind(R, "Denoise", true, Advanced(
                "Keeps each traced pixel's light over the frames before and blurs it along its own surface. Off = the raw "
                + "rays of each frame (for comparison).", 66));
            RtPreBlur = cfg.Bind(R, "Pre-Blur", true, Advanced(
                "Denoise: each frame's light is blurred along its surface before it goes into the history (NVIDIA ReBLUR's "
                + "pre-pass). A lucky bright ray no longer becomes a patch that sits, drifts and jumps - the boiling in dim "
                + "rooms. Off = the history takes each frame's rays as they are.", 65));
            RtInstantSwitch = cfg.Bind(R, "Instant Light Switches", true, Advanced(
                "Denoise: when a lamp or a flashlight switches on or off near you, the bounce light round it follows within a "
                + "few frames instead of fading over about a second - where its light really changed, the history starts over, "
                + "and the kept ray samples count for little for a moment. That area is a little grainier for a quarter of a "
                + "second. Off = the history fades to the new light at its usual pace.", 64));
            RtStabilize = cfg.Bind(R, "Stabilize Output", true, Advanced(
                "Denoise: the finished light is also averaged over the last frames (NVIDIA ReBLUR's temporal stabilization), "
                + "which calms the fine shimmer the blur leaves. It may only differ from the frame's own light by about the "
                + "grain, so a real change (a door, a lamp shot out) still shows at once. Off = each frame's denoised light "
                + "as it is.", 63));
            RtVoxNew = cfg.Bind(R, "Voxel Light For New Pixels", 0, Advanced(
                "Denoise: a surface that has just come into view (turning, walking backwards, a door opening) starts from the "
                + "voxel light there, counted as this many frames, instead of from a single ray - the blotchy edges while you "
                + "turn. The ray-traced light takes over as frames come in. Higher = smoother new areas, but they show the voxel "
                + "light longer (in dim rooms it can be a little brighter or flatter). 0 = off.", 62, new AcceptableValueRange<int>(0, 16)));
            RtHistory = cfg.Bind(R, "History Frames", 32, Advanced(
                "How many frames of light a traced pixel keeps. More = smoother, but light that changes (a door opening, a "
                + "cloud over the sun) takes longer to follow.", 61, new AcceptableValueRange<int>(4, 64)));
            RtShadowKeep = cfg.Bind(R, "Keep Bounce Shadows", 1f, Advanced(
                "How much the blur keeps the shadows bounced light casts (under a table, "
                + "behind a crate, in corners). 0 = none kept. Higher = crisper bounce shadows, a little more grain along "
                + "walls and in corners.", 60, new AcceptableValueRange<float>(0f, 1f)));
            RtCellVisRays = cfg.Bind(R, "Cell Check Ray Limit", 1, Advanced(
                "The most short rays a ray's end casts to find a light cell it can really see (which keeps light from leaking "
                + "through thin walls). Past the limit that point takes no cell light: a little darker in clutter, never a "
                + "leak. Higher = brighter in clutter, costs more there. 0 = no limit.", 59, new AcceptableValueRange<int>(0, 20)));
            RtShadowRays = cfg.Bind(R, "Shadow Rays", RtShadowRaysMode.Half, Basic(
                "Quality of the ray-traced sun and lamp shadows. Half and Quarter = better fps, but rougher shadows.", 91));
            RtShadowDn = cfg.Bind(R, "Denoise Ray-Traced Shadows", true, Advanced(
                "The ray-traced sun and lamp shadows are filtered where they are still noisy - penumbras, spots lit by several lamps, "
                + "the light of a moving flashlight - as AMD's FidelityFX shadow denoiser does it: each pixel keeps track of how much its "
                + "shadow jumps about, the sun's keeps up to 32 frames where it is steady, and it is blurred along its own surface only "
                + "where it still jumps, so sharp shadow edges stay sharp. With Shadow Rays Full the sun's shadow has a filter of its "
                + "own and this filters the lamps' only. Off = the shadows as accumulated.", 57));
            RtSunLen = cfg.Bind(R, "Sun Ray Length", 400f, Advanced(
                "How far a ray toward the sun looks for something in the way, in metres.", 56, new AcceptableValueRange<float>(50f, 2000f)));
            RtLampSize = cfg.Bind(R, "Lamp Size", 1f, Advanced(
                "The ray-traced lamp shadows: how big a lamp is (its radius, in cm). The game's lamps are points with no size, which "
                + "casts perfectly hard shadows; a real bulb has a size, so a shadow is sharp where it meets what casts it and softer "
                + "the further it falls. 0 = hard; more = softer, but a wide soft edge flickers (one ray a pixel). 1 = a small bulb.", 55, new AcceptableValueRange<float>(0f, 50f)));
            RtSunSoft = cfg.Bind(R, "Sun Shadow Softness", 0.27f, Advanced(
                "The sun's size in degrees: how quickly a shadow softens away from what casts it. 0.27 = the real sun; more "
                + "= softer.", 54, new AcceptableValueRange<float>(0f, 3f)));
            RtSunSkipAway = cfg.Bind(R, "Sun Rays Skip Surfaces Facing Away", false, Advanced(
                "Surfaces that get no sunlight are always skipped. This also skips what the game lights although it faces away "
                + "from the sun, mostly leaves: a little cheaper, but leaves lit from behind go dark and the sunny sides of trees "
                + "speckle.", 53));
            RtTexSize = cfg.Bind(R, "Ray-Traced Texture Size", 128, Advanced(
                "Ray-Traced Textures: the size of each material's copy, in pixels. 128 = about 100 MB of video memory on a "
                + "big map; 64 = a quarter of that, slightly blurrier ray-traced reflections. Takes effect at the next raid.", 52,
                new AcceptableValueList<int>(32, 64, 128, 256)));
            RtCover = cfg.Bind(R, "Leaf Cover", 0.5f, Advanced(
                "With Ray-Traced Textures off: the chance that a ray hitting leaves, grates or fences is stopped. 0 = "
                + "see-through, 1 = solid.", 51, new AcceptableValueRange<float>(0f, 1f)));
            RtAoRadius = cfg.Bind(R, "Ray-Traced AO Radius", 0.3f, Advanced(
                "Ambient Occlusion = RayTraced: how far its rays look, in metres. Longer = wider shading.", 50,
                new AcceptableValueRange<float>(0.05f, 1.5f)));
            RtAoRays = cfg.Bind(R, "Ray-Traced AO Rays", 1, Advanced(
                "Ambient Occlusion = RayTraced: rays from each pixel per frame. More = less grain while moving, about the "
                + "whole cost again per ray.", 49, new AcceptableValueRange<int>(1, 8)));

            //--- 4. Voxel World (advanced): what the light is traced through ---------------------------------
            MidVoxels = cfg.Bind(W, "One-Metre Voxels", true, Advanced(
                "A copy of the world in 1 m voxels, 128 m across, between the 0.5 m one around you and the 2 m one beyond: "
                + "what lies 25 - 50 m away (the far end of a corridor, the rooms across a hall) is lit through finer voxels. "
                + "About 25 MB of video memory, and one more volume rebuilt as you move (every 13 m or so).", 100));
            CoarseFull = cfg.Bind(W, "Coarse Voxels From Full Detail", true, Advanced(
                "The coarser voxel volumes (2 m and 8 m) are built from the same full-detail models as the detailed one. "
                + "Off = from each object's simpler models where it has them, which can lack interior ceilings: a hall then "
                + "looks roofless to the light until the detailed voxels reach it. Changing it during a raid reads the map "
                + "again (the light drops out for some seconds).", 99));
            ColliderLayer = cfg.Bind(W, "Voxelise Collider-Layer Geometry", true, Advanced(
                "The voxel world also takes the visible meshes the game keeps on its collision layer - Interchange's parking "
                + "roof and floor are there. Off = left out: the garage is then open to the hall above for the light. "
                + "Changing it during a raid reads the map again.", 98));
            CullLayer = cfg.Bind(W, "Voxelise Culling-Layer Geometry", true, Advanced(
                "The voxel world also takes the visible meshes the game keeps on its culling layer - on Reserve every wall, "
                + "floor and ceiling of the underground. Off = left out: Reserve's bunkers are then open to the sky for the "
                + "light. Changing it during a raid reads the map again.", 97));
            LampFixtures = cfg.Bind(W, "Lamp Fixtures In The Voxel World", true, Advanced(
                "The lamps' own meshes (shade, panel, pole) are part of the light's copy of the world. Off = left out (the "
                + "game lets a lamp's light shine through its own fixture; kept in, a hanging lamp's panel can catch its own "
                + "light). Changing it during a raid reads the map again.", 96));
            DrawBudget = cfg.Bind(W, "Voxel Draws Per Frame", 400, Advanced(
                "How many meshes are drawn into a voxel volume per frame while it rebuilds. Higher finishes a rebuild in fewer "
                + "frames and costs more in each of them.", 95, new AcceptableValueRange<int>(50, 4000)));

            //--- 5. Debug (advanced): views and read-outs ----------------------------------------------------
            VoxelDebug = cfg.Bind(D, "Show Voxel World", false, Advanced(
                "Replaces the picture with the voxel copy of the world the light is traced through. Untinted = the fine "
                + "volume (64 m), bluish = the middle one (256 m), reddish = the coarse one (1 km).", 100));
            LightDebug = cfg.Bind(D, "Show Indirect Light Only", false, Advanced(
                "Replaces the picture with the bounced light alone, as it falls on white surfaces: no textures, no sun, no "
                + "lamps.", 99));
            RtView = cfg.Bind(D, "Show Ray Traced Light", RtViewMode.Off, Advanced(
                "With Ray Tracing on: replaces the picture with the ray-traced light alone, on white surfaces (keep Show "
                + "Indirect Light Only off with it). Split = ray-traced on the left half, the voxel light on the right. "
                + "AmbientOcclusion = the AO laid on the ray-traced light, white = none. Albedo = the colour the ray tracing "
                + "takes for each surface (faint stripes = the voxels' colour; magenta = not in the ray-traced scene: the gun, "
                + "bots, grass) - the light starts over when you leave it. AlbedoVsGame = that on the left, the game's surface "
                + "colour on the right. Sources = each pixel's own ray by where its light came from: red the sun, green the "
                + "lamps, blue the rest (light cells, second bounce). Guided (with Guided Light Rays on) = "
                + "green where there is a map of the light, yellow where the ray was aimed by it, black = none. ShadowGuide = Keep Bounce Shadows' guide. History = the frames each "
                + "pixel's light holds: white = History Frames, black = none, red = under 4.", 98));
            EdgeDebug = cfg.Bind(D, "Show Edge Pixels", false, Advanced(
                "The bounced light alone, with the pixels marked that found no neighbour on their own surface in the "
                + "quarter-size lookup: green = it took a near neighbour's light, yellow = it borrowed with none near.", 97));
            EdgeOwnLookup = cfg.Bind(D, "Edge Pixels Own Lookup", false, Advanced(
                "A pixel with no quarter-size lookup on its own surface (a thin rim, a far sliver) does its own lookup "
                + "instead of borrowing its neighbours' light. Steadier on thin things, but those lookups cost: see it in "
                + "the full picture (the bounced-light-alone views always borrow).", 96));
            ThinNormal = cfg.Bind(D, "Thin Strips Use Surface Normal", false, Advanced(
                "A strip only a pixel or two wide (a far lip or edge) can't have its facing read from the depth of the pixels "
                + "beside it: it comes out bent toward what is behind, and its light is looked up on the wrong side. On = such "
                + "pixels take the game's own surface normal. Every light mode.", 95));
            SmoothTest = cfg.Bind(D, "Smoothing Test", SmoothingTestMode.Normal, Advanced(
                "Smooth Indirect Light with one part left out, to find which one does something. NoBlur = the quarter-size "
                + "light as looked up, not spread across and down; NoDetail = without the bumped-vs-flat factor (up to 4x); "
                + "NoTurn = neighbours' light not turned to the pixel's facing; StrictSurface = only neighbours on the pixel's "
                + "own plane, facing within 15 degrees (normally up to 40, with room for bent panels).", 94));
            GridDebug = cfg.Bind(D, "Show Which Probes Answer", false, Advanced(
                "Replaces the picture with where each pixel's light comes from: green = the 0.5 m light volume, blue-green = "
                + "the 1 m one, yellow = the 2 m one, red = the 8 m one, blue = none of them (plain sky ambient). Darker = "
                + "the surface counts as indoors.", 93));
            PathView = cfg.Bind(D, "Show Lookup Path", LookupPathMode.Off, Advanced(
                "Replaces the picture with how each pixel's light lookup went. Rule = the rule that let in the cell of the volume "
                + "answering most (2 m striped across, 8 m diagonally): green a step along the surface's facing, cyan along the line "
                + "of sight (both on its own storey), yellow past its own ceiling or floor and seen, magenta the other kind "
                + "(indoor / outdoor) and seen; red, orange, purple the same three from the cells around; white no storey test "
                + "(marked outdoors, or Seal Far Interiors off); blue the 2 m volume handed back; brown any cell; dim green the 0.5 m "
                + "volume; dark grey none. WayOut = how far the way out along the surface's facing is open, Ceiling / Floor = how "
                + "far above / below it its storey's ceiling / floor was found: black 0, red 0.5 m, yellow 1 m, green 2 m, white "
                + "4 m, blue none (open, or marked outdoors), magenta = on the wrong side of the surface. OwnLight = the bounced light "
                + "with every pixel's own lookup, at full size: nothing shared between pixels as the picture does. Thin = OwnLight "
                + "with the pixels Thin Strips Use Surface Normal takes in magenta.", 92));
            GlassView = cfg.Bind(D, "Glass View", GlassViewMode.Off, Advanced(
                "See-Through Glass Windows: the glass shows one part of its light alone. SunShadow = the sun's shadow on it "
                + "(white lit, black shadowed; red = no sample of a pane there, magenta = none made this frame); "
                + "IndirectLight = the bounced light on it; ProbeAmbient = the light probes' ambient; Reflections = its "
                + "reflections; SunLight = the sun's light on it; Fog = the fog put on it (black = none). Also the game's window glass "
                + "with Game Window Glass Lit By TraceSix (IndirectLight = TraceSix's light on it, ProbeAmbient = the game's, Lamps = the "
                + "lamps' light on it). Off = the glass.", 91));
            LightPassMark = cfg.Bind(D, "Mark Own Light Pass", false, Advanced(
                "The lamps' direct light (not the sun's) drawn in green, to see that "
                + "TraceSix's copy of the game's light pass is the one in use. Leave off.", 90));
            SunPassOwn = cfg.Bind(D, "Sun Rays Pass Their Own Object", true, Advanced(
                "A test for the ray-traced sun's flicker (a whole object black for a moment): a sun ray that meets the inside "
                + "of an object within a few centimetres of where it starts passes through it. If the flicker stops with this "
                + "on, the object's level of detail was the cause. (A single-sided wall or roof met from behind that close "
                + "then lets the sun through.)", 89));
            AheadNow = cfg.Bind(D, "Log What The Voxels Hold Ahead", false, Advanced(
                "Tick while looking at something (a window, a doorway): writes to the log what a light ray from where you "
                + "stand meets along your view in the voxel world, with the meshes there (unticks itself).", 88));
            OverheadNow = cfg.Bind(D, "Log What Is Overhead", false, Advanced(
                "Tick while aiming at a surface: writes to the log whether the voxel world has something overhead there, and "
                + "which meshes are there, in the voxel world or left out of it (unticks itself).", 87));
            LampsNow = cfg.Bind(D, "Log Lamps Near Me", false, Advanced(
                "Tick while standing near a lamp: writes to the log every lamp within 15 m - spot or point, its cone, range, "
                + "cookie, and how the bounced light takes it (unticks itself).", 86));
            LampCensusNow = cfg.Bind(D, "Log Lamp Census", false, Advanced(
                "Tick in a raid: writes to the log how many lamps the map has, how many the game draws for your view now, how "
                + "many of those render a shadow map, and the nearest shadowed ones by name (unticks itself).", 85));
            UnderNow = cfg.Bind(D, "Log Light Lookup Under Me", false, Advanced(
                "Tick while standing where the floor under you is lit wrongly (a doorway): writes to the log how the light "
                + "lookup goes for that floor, step by step (unticks itself).", 84));
            SpotNow = cfg.Bind(D, "Log Light Lookup Ahead", false, Advanced(
                "Tick while aiming at a surface some way off that is lit wrongly: writes to the log which cell each light "
                + "volume gives it and why the others are refused, what that cell holds, and which meshes around it are "
                + "missing from the voxel world (unticks itself).", 83));
            SpotAim = cfg.Bind(D, "Show Light Lookup Aim", false, Advanced(
                "Draws where Log Light Lookup Ahead would look: a pink beam from just under your view to the point, and a "
                + "short yellow stub showing which way that surface faces. The lookup goes by the game's collision, which can "
                + "sit a little off the surface you see.", 82));
            RtSurfaceNow = cfg.Bind(D, "Log Surface Ahead", false, Advanced(
                "With Ray Tracing on, tick while aiming at a surface whose ray-traced colour (Show Ray Traced Light = "
                + "AlbedoVsGame) differs from the game's: writes to the log its meshes' materials, shaders and vertex "
                + "colours, and the materials the ray tracing took for them (unticks itself).", 81));
            RtCharNow = cfg.Bind(D, "Log Character Meshes", false, Advanced(
                "With Ray Tracing on, tick in a raid: writes to the log your character's meshes and what their vertex buffers "
                + "hold, and whether this driver can share a buffer between the ray tracing and the game (unticks itself).", 80));
            LogGpuTime = cfg.Bind(D, "Log GPU Time", false, Advanced(
                "Every 10 seconds, the GPU's own time for each of TraceSix's passes and for the camera's G-buffer, light pass and "
                + "whole render (each eye in VR), measured on the GPU: the headset's frame rate steps don't touch it, as they do "
                + "frame times. Press the toggle key between two lines to compare with TraceSix off. Needs native/TraceSixRT.dll.", 79));
            DebugLog = cfg.Bind(D, "Debug Log", false, Advanced(
                "Log each raid's set-up in detail (what was found, built and attached, the sky and cloud-shadow sources, a "
                + "start-up report with the longest frames), every voxel volume rebuild (meshes, frames, time), now and then what "
                + "the light volumes hold, and every 300 frames the ray tracing's GPU time and video memory.", 77));

            SunFlicker = cfg.Bind(D, "Catch Sun Shadow Flicker", false, Advanced(
                "Writes to the log each time a ray-traced sun shadow disappears from something for one to three frames: where, which "
                + "meshes, what had blocked the sun, and what changed on that frame. Costs some frame time while on.", 76));

            GiPresets.Start(cfg, Preset, cfg.Bind("Internal", "LastPreset", GiPresets.VoxelGi, Hidden("Do not modify")));
            Tidy(cfg);
            cfg.SaveOnConfigSet = save;
            cfg.Save();
        }

        // What no setting reads any more (removed ones) is dropped from the file.
        private static void Tidy(ConfigFile cfg)
        {
            PropertyInfo pi = typeof(ConfigFile).GetProperty("OrphanedEntries", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (!(pi?.GetValue(cfg) is Dictionary<ConfigDefinition, string> orphans)) return;
            if (orphans.Count == 0) return;
            Plugin.MyLog?.LogInfo("[TraceSix] Settings: " + orphans.Count + " that nothing reads any more removed from the settings file.");
            orphans.Clear();
        }
    }
}
