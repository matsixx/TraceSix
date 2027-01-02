// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

namespace TraceSix.Source
{
    // SixBench's "Measure TraceSix In Detail" (F:\SPT-SixBench) drives these: ways of running the mod that, each
    // read right after its reference, show what one part of it costs. TraceSix never sets them itself, and SixBench
    // reaches them by name (Steps / Set / About), so neither mod needs the other to load. Never saved.
    public static class GiTest
    {
        public static bool Off;          // the whole mod off (as Enabled off, the setting untouched)
        public static bool Freeze;       // the light volumes keep what they hold: the picture alone
        public static bool PerPixel;     // the picture's lookup for every pixel, whatever Fast Indirect Light says
        public static int Twice;         // one picture stage run a second time: 1 the lookup, 2 the smoothing, 3 the final pass
        public static int Edge = -1;     // the shader's _GiEdge: -1 as set, 2 = edge pixels get nothing
        public static int EyesShare = -1; // Share Light Between Eyes: -1 as set, 0 off, 1 on
        public static bool EdgeOwn;      // edge pixels with no neighbour look up their own, whatever Edge Pixels Always Borrow says
        public static bool StoreyByColumn;   // Seal Far Interiors: a cell past a surface's own ceiling or floor by its column alone, not looked at (_GiStoreySight 0)
        public static bool IndoorAnyCell;    // Seal Far Interiors: an indoor surface no coarse volume answers takes any cell (outdoor too), as before (_GiIndoorAnyCell 1)
        public static bool NoIndoor;     // no interior volumes (every place outdoors - the light is wrong indoors meanwhile)
        public static int VolUpTo;       // the update's stages left out: 1 worked out only, 2 states, 3 + marks, 4 + rays
        public static int VolTwice;      // 2 = the rays shot a second time
        public static int CellHurry;              // traced light cells: 1 = a whole redo every frame, -1 = every other frame, 0 = the first while the light settles
        public static int NoHit;         // where a ray ends: 1 nothing worked out, 2 no sun, 3 no cell read
        public static bool HitFull;      // a ray's end gets the whole lookup, whatever Ray Ends Read The Nearest Cell says
        // The ray-traced light (GiRtCamera), when it lights the picture:
        public static bool RtOff;        // not run (the voxel picture lighting comes back in its place)
        public static bool RtNoTrace;    // no trace: the D3D12 side and the hand-over left out (last frame's hits are lit again)
        public static bool RtNoShade;    // the ray ends not lit (last frame's light goes on through the denoiser)
        public static bool RtNoDenoise;  // no denoiser, whatever Denoise says
        public static bool RtNoApply;    // not put into the picture (nor is anything else)
        public static bool RtNoBounce;   // no second bounce, whatever Traced Second Bounce says
        public static int RtRays;        // rays per traced pixel instead of Rays Per Pixel (0 = as set)
        public static bool RtLate;       // traced after the game's lighting, whatever Trace During Lighting says
        public static bool RtNoVis;      // the cell a ray's end reads not checked, whatever Cell Reads Check Visibility says
        public static bool RtVisNoLimit; // that check with no limit on its rays, whatever Cell Check Ray Limit says
        public static bool RtNoReuse;    // no samples taken over, whatever Reuse Ray Samples says
        // each of the optimisations the other way round
        public static bool RtFullRate, RtFullCells, RtSun1000;
        public static bool RtNoTex;      // hits take the voxels' colour, whatever Ray-Traced Textures says (the atlas stays)
        public static bool RtNoSun;      // no ray-traced sun shadows
        public static bool RtSunSkip;    // the sun rays skip surfaces facing away, whatever the setting says
        public static bool RtSunAll;     // ... or skip none, not even those that get no sun whatever their shadow
        // RTSUNRAYS' _GiRtSunSkipAway: 0 skips the surfaces that get no sun, 1 all that face away, -1 none
        internal static float SunSkip => RtSunAll ? -1f : GiConfig.RtSunSkipAway.Value || RtSunSkip ? 1f : 0f;
        public static bool RtNoSpread;   // no spread samples, whatever Spread Ray Samples says
        public static bool RtOldDenoise; // the earlier denoiser, whatever Variance-Guided Denoising says
        public static bool RtUnguided;   // light rays unguided, whatever Guided Light Rays says
        public static bool RtNoShadowGuide; // the earlier denoiser's blur without the bounce-shadow guide (Keep Bounce Shadows 0)
        public static bool RtEdge8, RtGuideFrames; // the edge fixes each off, whatever the settings say
        public static int LightPass = -1;   // 1 = TraceSix's copy of the game's light pass, 0 = the game's (-1 = as set)
        public static bool RtNoDirectLamps; // no ray-traced direct lamp shadows, whatever the setting says
        public static bool RtNoPanels;      // no ray-traced panel shadows, whatever the setting says
        public static bool RtNoShapes;      // ... no lamps lit by their own shape
        public static bool RtNoShadowDn;    // the ray-traced shadows not denoised, whatever the setting says
        public static bool RtNoLampReuse;   // the lamp choice without ReSTIR DI, whatever the setting says
        public static bool NoHandOver;      // each volume answers out to 2 cells from its window's edge, then the next at once (no hand-over band)
        public static bool NoSight;         // the picture never takes a cell of the other kind because the surface sees it (_GiSight 0)
        public static bool ShowMarkWhy;     // "Show Which Probes Answer": outdoor-marked pixels by why - magenta outside every interior volume, orange nothing overhead, yellow nothing overhead from the shorter way out
        public static bool NoGlow;          // glowing surfaces give no light, whatever the setting says (the glow stays built)
        public static bool RtNoStereo;      // VR: no stereo blend, whatever Stereo Blend In VR says
        public static bool RtNoSteadyEdges; // the picture pixels' light not kept over frames (RTFULLHIST), whatever Steady Edges says
        public static bool NoSnow;          // the light bounces off the ground as if the game's snow weren't on it (GiProbes.UpdateSnow)
        public static bool RtNoFarHold;     // far relief's ray-traced light starts over where a pixel's own face isn't found (RtFarHold off)
        public static bool RtStillPixels;   // the traced pixels in the middle of their blocks, whatever Move Traced Pixels says
        public static bool NearerFacing; // a surface's facing from the nearer pixel of each pair, whatever Accurate Edge Facing says
        public static bool RtNoRefl;     // ReflectSix's off-screen reflection rays not traced (it falls back to the voxels)
        public static bool RtReflOneCell; // a reflection ray's end lit by its one light cell, not the eight round it (RtCellBlend)
        public static bool RtNoGameGlassRefl; // the game's window glass not ray-traced (GiRtGameGlassRefl): its light cells and sky
        public static bool RtNoGlassBehind;   // only the nearest pane ray-traced, not one seen through it
        public static bool RtReflSpotty;      // reflections read the light cells as they are, whatever Smooth Light In Reflections says
        public static bool RtNoGlassDenoise;  // the glass rays' light as each frame traced it (GiRtGlassDenoise off)
        public static bool RtNoLensRays;      // the scope glass mirrors the voxel world (LENSMAP), no traced rays (LENSRAYS)
        public static bool RtNoFogMap;   // no traced sun map for FogSix (its shafts read the game's shadow maps: only the grass)
        public static bool RtTreesStill; // the trees in the rays stand still (no top-level refresh for them)
        public static bool RtNoCharacters; // no characters in the rays (their game sun shadows back)
        public static bool RtNoLoot;       // no loose loot in the rays, (the bench)
        public static bool NoCloth;        // no light through cloth, whatever Light Through Cloth says
        public static bool NoSteady;       // Steady Indirect Light off, whatever it is set to
        public static bool NoVis;          // Cell Visibility neither built nor read (its maps kept)
        public static bool NoNets;         // Even Light on Nets off
        public static bool Height8;        // the light volumes 32 cells high (Detail Height 8), whatever it is set to
        public static bool NoFineAo;       // Fine Voxel AO off: not traced, its copy not rebuilt
        public static bool RtSunPastCutouts; // the sun's rays pass objects with cutouts (leaves, fences: the whole object)
        public static bool RtLightPastCutouts; // the light rays (and the light cells') pass objects with cutouts (the whole object)
        public static float RtLength;          // the light rays' length instead of Ray Length (0 = as set)
        public static int RtShadowRays = -1; // 1 a shadow ray per pixel, 0 one per 2 x 2 (-1 = as Shadow Rays says)
        public static bool RtSunAnyHit;      // Shadow Rays Full: the sun's blocker distance from the first hit found, not the nearest
        public static bool RtSwayUnpaced;    // the tree sway every SwayEvery frames, whatever GiRtTrees.SwayPerSecond says
        public static bool RtGlassWhole;     // the rays' looks for glass go through the whole map's scene, not the glass's own
        public static bool RtNoGlassTint;    // sunlight through the see-through glass untinted, whatever Tinted Sunlight Through Glass says
        // Live knobs (UnityExplorer) for Tinted Sunlight Through Glass: at Glass Transparency 0 the glass's colour taken to
        // the power 1 + GlassSunDeepen (deeper, as thicker glass absorbs more) and the light x GlassSunDarkest (at 1: as it is, x 1);
        // GlassSunGather = how far (picture pixels) a soft-edge pixel whose own sun ray was stopped looks for the lit rays' colour.
        public static float GlassSunDeepen = 2f, GlassSunDarkest = 0.75f, GlassSunGather = 16f;
        public static bool RtFogUnpaced;     // FogSix's sun map every RowsApart frames, whatever GiRtFogMap.RefreshesPerSecond says
        // "See-Through Glass Windows": the game's own opaque glass; the glass without TraceSix's light lookup (the game's
        // sky ambient instead); the glass reading what is behind once (no blur)
        public static bool GlassOff, GlassNoLight, GlassOneTap;
        // the glass's parts one by one: no sun shadow (nothing baked: its sun unshadowed), no screen-space reflection
        // march, no copy of the picture behind it (its own look only - no see-through, no march)
        public static bool GlassNoSun, GlassNoSsr, GlassNoCopy;
        // the glass drawn by Unity among the transparents as it used to be (still see-through; its sun unshadowed);
        // the glass left out of the camera's motion vectors and depth texture
        public static bool GlassOwnDrawOff, GlassNoMv;
        // the game's window glass back on its own shader (Game Window Glass Lit By TraceSix off for the set-up)
        public static bool GameGlassOff;
        // the glass's motion vectors from the projection as the GPU draws into a texture (the game's convention); false =
        // the plain projection (up and down turned round on D3D)
        public static bool GlassMvGpuMatrix = true;
        // no caster kept in front of the ray-shadowed cameras (GiSunWorld.KeepMaskFor): a view with nothing else casting the
        // game's sun shadow gets no shadow mask, and no ray-traced shadow
        public static bool NoSunMaskCaster;
        // ReflectSix's reflections pass the see-through glass as before (its screen-space rays and its ray-traced ones)
        public static bool GlassReflOff;
        // the glass left out of what _CameraDepthTexture holds after it is drawn (the lamp flares behind it show through)
        public static bool GlassNoDepth;
        // the double glass walls (GiGlass.SolidNames materials) see-through too, as before (read at the raid's set-up)
        public static bool GlassDoubleSeeThrough;
        // a pane with a flat window of the building's own within GlassBackReach (m) of it is not made solid (raid set-up)
        public static bool GlassNoBacking;
        public static float GlassBackReach = 0.25f;
        // Live knobs (UnityExplorer): how far apart the glass's light points are on a pane (m; the baked ones are listed at
        // the raid's set-up), how many rows of 1024 baked points a frame for the panes in view, and for the whole map the first time
        public static float GlassLightSpacing = 0.35f;
        public static int GlassBakeRows = 8, GlassBakeFirstRows = 64;
        // Live knob: the smallest piece a pane is cut into for its light, in pixels (0 = GlassLightSpacing at any distance).
        public static float GlassPiecePixels = 12f;
        public static int RtAo = -1;     // "Ambient Occlusion" instead of the setting: 0 none, 1 AOSix's, 2 ray-traced (-1 = as set)
        public static bool Active { get; private set; }

        // label | set-up | the set-up it is read against. What the label names is (set-up) - (reference).
        private static readonly string[] Plan =
        {
            "the whole mod|as set|off",
            "the picture (the light volumes standing still)|picture only|off",
            "the light volumes' updates|as set|picture only",
            "the picture's quarter-size lookup (run a second time)|picture: lookup twice|picture only",
            "the picture's smoothing (run a second time)|picture: smoothing twice|picture only",
            "the picture's final pass (run a second time)|picture: final pass twice|picture only",
            "the edge pixels as they are (against nothing for them)|picture only|picture: edge pixels nothing",
            "edge pixels doing their own lookups instead (+ = what borrowing saves)|picture: edge pixels own|picture only",
            "every pixel looked up instead (no quarter-size lookup)|picture: every pixel|picture only",
            "the interior volumes (and the lookups that go with them)|picture only|picture: no interiors",
            "cells past a surface's own ceiling or floor looked at (Seal Far Interiors; against its column alone - look under low ceilings, shelves, tables)|picture only|picture: storey by column",
            "an indoor surface no coarse volume answers left dark (Seal Far Interiors; against taking any cell, outdoor ones too - look at far rooms)|picture only|picture: indoor any cell",
            "the see-through glass, all of it (against the game's opaque glass; for the glass rows look at a big window)|as set|glass: game's own",
            "TraceSix's light on the glass, its eight-cell read (against the game's sky ambient there)|as set|glass: no light lookup",
            "the glass's blur, 4 taps of the mip chain (against one tap)|as set|glass: one tap",
            "the glass's sun shadow and sky check (baked at points of the panes, a few rows a frame, and read there; against neither)|as set|glass: no sun shadow",
            "the glass's screen-space reflection march (only with Glass Screen-Space Reflections on; against none: the cells and the sky in its place)|as set|glass: no ssr",
            "the glass's copy of the picture behind it and its see-through reads (against its own look only; no march in either)|glass: no ssr|glass: no copy",
            "the glass in the camera's motion vectors and depth texture (the panes in view drawn once more; against left out)|as set|glass: no motion vectors",
            "the glass drawn by TraceSix before the transparents (against Unity drawing it among them as it used to; see-through either way)|as set|glass: drawn by the game",
            "the game's window glass lit by TraceSix (Game Window Glass Lit By TraceSix; against the game's own shader on it - look at shop fronts or car windows)|as set|glass: game window glass own",
            "light through cloth (with Light Through Cloth above 0: the cloth's glow and its light in the rays; against none - look at sunlit cloth from its shaded side)|as set|cloth: no light through",
            "the update worked out and handed over, nothing run|volumes: nothing run|picture only",
            "the cells' states|volumes: states|volumes: nothing run",
            "the marks|volumes: marks|volumes: states",
            "the rays (their first run in the frame)|volumes: rays|volumes: marks",
            "lighting where the rays end|volumes: rays|volumes: rays, ends unlit",
            "the sun where the rays end|volumes: rays|volumes: rays, no sun",
            "the cell read where the rays end|volumes: rays|volumes: rays, no cell read",
            "the whole lookup at ray ends instead (+ = what the nearest cell saves)|volumes: rays, full lookup|volumes: rays",
            "the fold, the copies and the blend|as set|volumes: rays",
            "the rays shot a second time|volumes: rays twice|as set",
            "Steady Indirect Light (each pixel's light kept over frames: its history pass and the picture drawn from it; against this frame's light alone)|as set|picture: no steady",
            "each eye lit on its own in VR (against Share Light Between Eyes: the right eye taking the left eye's light where it sees the same surface; + = what sharing saves; both eyes drawn)|picture: eyes own light|picture: eyes share light",
            "Cell Visibility (each cell's map of how far its rays went: built after each redo, read in every lookup; against none)|as set|volumes: no visibility",
            "Even Light on Nets (the depth check round every pixel and the nets' own blend; against none)|as set|picture: no nets",
            "Fine Voxel AO (its cones traced for every pixel within about 25 m; against none. Its copies' rebuilds as you move are not in it: stand still)|as set|picture: no fine ao",
            "Detail Height 12 (the light volumes 48 cells high; against 8, 32 high - 0 when it is set to 8; the volumes fill again at each switch)|as set|volumes: height 8",
        };

        // When the ray-traced light lights the picture, the voxel picture's own stages do not run: their rows
        // (the lookup, the smoothing, the final pass, the edge pixels, every pixel, the interiors) give way to these.
        private static readonly string[] PlanRt =
        {
            "the ray-traced light, all of it (against the voxel picture lighting it replaces)|as set|rt: off",
            "the trace (the D3D12 side and the hand-over between the two)|as set|rt: no trace",
            "lighting where the traced rays end|as set|rt: no shading",
            "the denoiser|as set|rt: no denoiser",
            "the stereo blend between the eyes (VR only; against each eye's own light)|as set|rt: no stereo blend",
            "Steady Edges, each screen pixel's light kept over frames (against this frame's alone)|as set|rt: no steady edges",
            "Move Traced Pixels, the traced pixel moving round its block (against always its middle)|as set|rt: traced pixels still",
            "the ray-traced light put into the picture|as set|rt: not applied",
            "the traced second bounce|as set|rt: no second bounce",
            "a second ray per traced pixel|rt: 2 rays|as set",
            "two more rays per traced pixel (4 against 2)|rt: 4 rays|rt: 2 rays",
            "tracing after the game's lighting instead (both without the sun's rays, which need tracing during it; + = what tracing during it saves)|rt: traced after lighting|rt: no sun shadows",
            "checking the cell each ray end reads|as set|rt: cell reads unchecked",
            "the cell check with no limit on its rays instead (+ = what Cell Check Ray Limit saves)|rt: cell check unlimited|as set",
            "reusing ray samples (ReSTIR GI)|as set|rt: no reuse",
            "tracing every pixel every frame instead (+ = what half-rate tracing saves)|rt: full rate|as set",
            "the light cells kept up as for the voxel light (+ = what lighter cells save)|rt: full cells|as set",
            "1 km sun rays instead (+ = what the shorter ones save)|rt: sun 1000|as set",
            "the ray-traced AO instead of AOSix's on the ray-traced light|rt: ao traced|rt: ao screen",
            "tracing ReflectSix's off-screen reflection rays (against its voxel march; ReflectSix's own passes not in it)|as set|rt: no reflections",
            "the reflections' ends lit by the eight light cells round them (against the one cell)|as set|rt: reflections one cell",
            "the game's window glass reflections ray-traced (against its light cells and sky)|as set|rt: no game glass reflections",
            "glass behind glass ray-traced too (against only the nearest pane)|as set|rt: no glass behind glass",
            "Smooth Light In Reflections (against the light cells as they are)|as set|rt: reflections spotty",
            "the glass's ray-traced reflections denoised (against each frame's rays as they are)|as set|rt: no glass denoise",
            "the scope glass's reflections ray-traced (Real Scope Lens Reflections; against the voxel world)|as set|rt: no lens rays",
            "hits coloured and cut out by their materials' textures|as set|rt: no textures",
            "leaves, fences and other cutouts in the light rays (whole objects with any; against the rays passing them: the most any saving on them could give)|as set|rt: light rays past cutouts",
            "25 m light rays instead of Ray Length (- = what shorter ones save; the light cells answer past them)|rt: ray length 25|as set",
            "the ray-traced sun (its shadow rays and FogSix's traced sun map; against the game's sun shadow maps, back without them)|as set|rt: no sun shadows",
            "leaves, fences and other cutouts in the sun's rays (whole objects with any; against the rays passing them)|as set|rt: sun past cutouts",
            "a shadow ray per pixel for the sun and the lamps (Shadow Rays Full, with its penumbra filter; against Quarter, one per 2 x 2)|rt: shadow rays full|rt: shadow rays quarter",
            "the sun's nearest blocker for the penumbra filter (against the first hit found; + = what finding the nearest costs)|rt: shadow rays full|rt: shadow rays full, first hit",
            "FogSix's traced sun map (against none: its shafts then read the game's shadow maps, which hold only the grass)|as set|rt: no fog sun map",
            "the trees swaying in the rays (the top level refreshed every frame; against the trees standing still)|as set|rt: trees still",
            "the tree sway held to 30 updates a second (against every other frame; - = what that saves)|as set|rt: trees every other frame",
            "FogSix's sun map traced whole about 7 times a second (against every 4 frames; - = what that saves)|as set|rt: fog map every 4 frames",
            "light through the glass tinted (the sun's rays and the light cells' rays looking for glass on their way, against none; look at a sunlit glass-block window)|as set|rt: glass sunlight untinted",
            "the rays' looks for glass going through the whole map instead of the glass's own scene (+ = what its own scene saves)|rt: glass in the whole map|as set",
            "characters in the rays (every ray's second look, at them; against none, their game sun shadows back)|as set|rt: no characters",
            "loose loot in the rays (against none: its game sun shadows back)|as set|rt: no loose loot",
            "sun rays skipping surfaces facing away from the sun (- = what the skip saves)|rt: sun skips facing away|as set",
            "sun rays skipping the surfaces that get no sunlight anyway (- = what the skip saves)|as set|rt: sun from every surface",
            "spread ray samples (the lasting spatial samples; against borrowing a neighbour for one frame)|as set|rt: no spread",
            "the variance-guided denoiser (ReLAX's structure; against the earlier one)|as set|rt: old denoiser",
            "guided light rays (the map of where the light comes from; only with the setting on)|as set|rt: unguided",
            "the bounce-shadow guide in the earlier denoiser's blur (Keep Bounce Shadows as set; against 0)|rt: old denoiser|rt: old denoiser, no shadow guide",
            "full history at edges (against 8 frames there)|as set|rt: edge history 8",
            "accurate edge facing (4 more depth reads a surface; against the nearer pixel)|as set|facing by the nearer pixel",
            "TraceSix's copy of the game's light pass with the lamps' rays in it (against the game's own pass, its lamp shadow maps and fill lights)|light pass: own|light pass: game",
            "glowing surfaces' light (the light rays' glow reads in the voxels and at ray-traced hits; against none)|as set|glow off",
            "ray-traced lamp shadows (the lamps' shadow rays and their share; against the game's lamp shadow maps and fill lights, back without them)|as set|rt: no direct lamp shadows",
            "ray-traced shadow denoiser (the sun's and the lamps' filter passes; against none)|as set|rt: no shadow denoiser",
            "lamp choice by ReSTIR DI (its reservoir passes; against the kernel's own pick)|as set|rt: no lamp reuse",
            "the guide's tolerance from its grain (against by its frames)|rt: old denoiser|rt: old denoiser, guide by frames",
        };

        private static readonly string[] VoxelPictureRows =
        {
            "picture: lookup twice", "picture: smoothing twice", "picture: final pass twice", "picture: edge pixels nothing",
            "picture: edge pixels own", "picture: every pixel", "picture: no interiors", "picture: storey by column", "picture: indoor any cell", "picture: no steady",
            "picture: eyes own light", "picture: eyes share light",
        };

        // With the rays on and RT Global Illumination off the voxel light lights the picture and the rays draw the shadows and
        // the reflections: the voxel picture's rows stay, and PlanRt's rows between these set-ups are read as well (the rest
        // are the light rays', which do not run).
        private static readonly string[] TraceOnlySetUps =
        {
            "as set", "rt: no trace", "rt: no reflections", "rt: reflections one cell", "rt: no game glass reflections", "rt: no glass behind glass", "rt: no glass denoise", "rt: reflections spotty", "rt: no lens rays", "rt: no textures", "rt: no sun shadows", "rt: sun past cutouts",
            "rt: shadow rays full", "rt: shadow rays quarter", "rt: shadow rays full, first hit", "rt: no fog sun map",
            "rt: trees still", "rt: trees every other frame", "rt: fog map every 4 frames", "rt: glass sunlight untinted", "rt: glass in the whole map", "rt: no characters", "rt: no loose loot", "rt: sun skips facing away", "rt: sun from every surface", "rt: sun 1000", "light pass: own",
            "light pass: game", "glow off", "rt: no direct lamp shadows", "rt: no shadow denoiser", "rt: no lamp reuse",
            "facing by the nearer pixel",
        };
        private const string TraceOnlyAll =
            "the ray tracing beside the voxel light, all of it (the sun's and the lamps' shadows, the reflections' and the light cells' rays; against the game's own shadows and the voxel rays)|as set|rt: off";

        public static string[] Steps()
        {
            bool light = GiRt.Applying;
            if (!light && !GiRt.Tracing) return (string[])Plan.Clone();
            var rows = new System.Collections.Generic.List<string>();
            foreach (string row in Plan)
            {
                string[] f = row.Split('|');
                if (light && (System.Array.IndexOf(VoxelPictureRows, f[1]) >= 0 || System.Array.IndexOf(VoxelPictureRows, f[2]) >= 0)) continue;
                rows.Add(row);
                if (f[1] != "as set" || f[2] != "picture only") continue;   // after "the light volumes' updates"
                if (light) { rows.AddRange(PlanRt); continue; }
                rows.Add(TraceOnlyAll);
                foreach (string rt in PlanRt)
                {
                    string[] g = rt.Split('|');
                    if (System.Array.IndexOf(TraceOnlySetUps, g[1]) >= 0 && System.Array.IndexOf(TraceOnlySetUps, g[2]) >= 0) rows.Add(rt);
                }
            }
            return rows.ToArray();
        }

        public static void Set(string setUp)
        {
            Off = Freeze = PerPixel = EdgeOwn = NoIndoor = HitFull = StoreyByColumn = IndoorAnyCell = false;
            RtOff = RtNoTrace = RtNoShade = RtNoDenoise = RtNoApply = RtNoBounce = RtLate = RtNoVis = RtNoReuse = false;
            RtFullRate = RtFullCells = RtSun1000 = false;
            RtAo = -1;
            LightPass = -1;
            RtNoDirectLamps = RtNoPanels = RtNoShapes = RtNoShadowDn = RtNoLampReuse = NoGlow = RtNoStereo = RtNoSteadyEdges = RtStillPixels = RtNoFarHold = NoSnow = false;
            GlassOff = GlassNoLight = GlassOneTap = GameGlassOff = false;
            GlassNoSun = GlassNoSsr = GlassNoCopy = GlassOwnDrawOff = GlassNoMv = false;
            RtSunSkip = RtSunAll = RtVisNoLimit = false;
            NoCloth = false;
            NoSteady = NoVis = NoNets = Height8 = NoFineAo = false;
            RtNoFogMap = RtTreesStill = RtNoCharacters = RtNoLoot = RtSunPastCutouts = RtSunAnyHit = RtSwayUnpaced = RtFogUnpaced = RtNoGlassTint = RtGlassWhole = false;
            RtLightPastCutouts = false;
            RtLength = 0f;
            RtShadowRays = -1;
            RtNoRefl = RtReflOneCell = RtNoGameGlassRefl = RtNoGlassBehind = RtReflSpotty = RtNoGlassDenoise = RtNoLensRays = RtNoTex = RtNoSun = RtNoSpread = RtOldDenoise = RtUnguided = RtNoShadowGuide = RtEdge8 = RtGuideFrames = NearerFacing = false;
            Twice = VolUpTo = VolTwice = NoHit = RtRays = 0;
            CellHurry = 0;
            Edge = -1;
            EyesShare = -1;
            switch (setUp)
            {
                case "off": Off = true; break;
                case "picture only": Freeze = true; break;
                case "picture: lookup twice": Freeze = true; Twice = 1; break;
                case "picture: smoothing twice": Freeze = true; Twice = 2; break;
                case "picture: final pass twice": Freeze = true; Twice = 3; break;
                case "picture: edge pixels nothing": Freeze = true; Edge = 2; break;
                case "picture: edge pixels own": Freeze = true; EdgeOwn = true; break;
                case "picture: every pixel": Freeze = true; PerPixel = true; break;
                case "picture: no interiors": Freeze = true; NoIndoor = true; break;
                case "picture: storey by column": Freeze = true; StoreyByColumn = true; break;
                case "picture: indoor any cell": Freeze = true; IndoorAnyCell = true; break;
                case "volumes: nothing run": VolUpTo = 1; break;
                case "volumes: states": VolUpTo = 2; break;
                case "volumes: marks": VolUpTo = 3; break;
                case "volumes: rays": VolUpTo = 4; break;
                case "volumes: rays, ends unlit": VolUpTo = 4; NoHit = 1; break;
                case "volumes: rays, no sun": VolUpTo = 4; NoHit = 2; break;
                case "volumes: rays, no cell read": VolUpTo = 4; NoHit = 3; break;
                case "volumes: rays, full lookup": VolUpTo = 4; HitFull = true; break;
                case "volumes: rays twice": VolTwice = 2; break;
                case "picture: no steady": NoSteady = true; break;
                case "picture: eyes own light": Freeze = true; EyesShare = 0; break;
                case "picture: eyes share light": Freeze = true; EyesShare = 1; break;
                case "volumes: no visibility": NoVis = true; break;
                case "picture: no nets": NoNets = true; break;
                case "picture: no fine ao": NoFineAo = true; break;
                case "volumes: height 8": Height8 = true; break;
                case "rt: off": RtOff = true; break;
                case "rt: no trace": RtNoTrace = true; break;
                case "rt: no shading": RtNoShade = true; break;
                case "rt: no denoiser": RtNoDenoise = true; break;
                case "rt: not applied": RtNoApply = true; break;
                case "rt: no second bounce": RtNoBounce = true; break;
                case "rt: 2 rays": RtRays = 2; break;
                case "rt: 4 rays": RtRays = 4; break;
                case "rt: traced after lighting": RtLate = true; break;
                case "rt: cell reads unchecked": RtNoVis = true; break;
                case "rt: cell check unlimited": RtVisNoLimit = true; break;
                case "rt: no reuse": RtNoReuse = true; break;
                case "rt: full rate": RtFullRate = true; break;
                case "rt: full cells": RtFullCells = true; break;
                case "rt: sun 1000": RtSun1000 = true; break;
                case "rt: ao screen": RtAo = 1; break;
                case "rt: ao traced": RtAo = 2; break;
                case "rt: no reflections": RtNoRefl = true; break;
                case "rt: reflections one cell": RtReflOneCell = true; break;
                case "rt: no game glass reflections": RtNoGameGlassRefl = true; break;
                case "rt: no glass behind glass": RtNoGlassBehind = true; break;
                case "rt: no lens rays": RtNoLensRays = true; break;
                case "rt: no glass denoise": RtNoGlassDenoise = true; break;
                case "rt: reflections spotty": RtReflSpotty = true; break;
                case "rt: no textures": RtNoTex = true; break;
                case "rt: no sun shadows": RtNoSun = true; break;
                case "rt: sun past cutouts": RtSunPastCutouts = true; break;
                case "rt: light rays past cutouts": RtLightPastCutouts = true; break;
                case "rt: ray length 25": RtLength = 25f; break;
                case "rt: shadow rays full": RtShadowRays = 1; break;
                case "rt: shadow rays quarter": RtShadowRays = 0; break;
                case "rt: shadow rays full, first hit": RtShadowRays = 1; RtSunAnyHit = true; break;
                case "rt: no fog sun map": RtNoFogMap = true; break;
                case "rt: trees still": RtTreesStill = true; break;
                case "rt: trees every other frame": RtSwayUnpaced = true; break;
                case "rt: fog map every 4 frames": RtFogUnpaced = true; break;
                case "rt: glass sunlight untinted": RtNoGlassTint = true; break;
                case "rt: glass in the whole map": RtGlassWhole = true; break;
                case "rt: no characters": RtNoCharacters = true; break;
                case "rt: no loose loot": RtNoLoot = true; break;
                case "cloth: no light through": NoCloth = true; break;
                case "rt: sun skips facing away": RtSunSkip = true; break;
                case "rt: sun from every surface": RtSunAll = true; break;
                case "rt: no spread": RtNoSpread = true; break;
                case "rt: old denoiser": RtOldDenoise = true; break;
                case "rt: unguided": RtUnguided = true; break;
                case "rt: old denoiser, no shadow guide": RtOldDenoise = RtNoShadowGuide = true; break;
                case "rt: edge history 8": RtEdge8 = true; break;
                case "facing by the nearer pixel": NearerFacing = true; break;
                case "light pass: own": LightPass = 1; break;
                case "light pass: game": LightPass = 0; break;
                case "rt: no direct lamp shadows": RtNoDirectLamps = true; break;
                case "rt: no panel shadows": RtNoPanels = true; break;
                case "rt: no shaped lamps": RtNoShapes = true; break;
                case "rt: no shadow denoiser": RtNoShadowDn = true; break;
                case "rt: no lamp reuse": RtNoLampReuse = true; break;
                case "glow off": NoGlow = true; break;
                case "no snow": NoSnow = true; break;
                case "rt: no stereo blend": RtNoStereo = true; break;
                case "rt: no steady edges": RtNoSteadyEdges = true; break;
                case "rt: traced pixels still": RtStillPixels = true; break;
                case "rt: old denoiser, guide by frames": RtOldDenoise = RtGuideFrames = true; break;
                case "glass: game's own": GlassOff = true; break;
                case "glass: no light lookup": GlassNoLight = true; break;
                case "glass: one tap": GlassOneTap = true; break;
                case "glass: no sun shadow": GlassNoSun = true; break;
                case "glass: no ssr": GlassNoSsr = true; break;
                case "glass: no copy": GlassNoSsr = GlassNoCopy = true; break;
                case "glass: no motion vectors": GlassNoMv = true; break;
                case "glass: drawn by the game": GlassOwnDrawOff = true; break;
                case "glass: game window glass own": GameGlassOff = true; break;
            }
            Active = setUp != "as set";
            GiProbes.AskIndoor(!NoIndoor);
            GiProbes.Restart();                 // nothing half done under the last set-up is carried on
        }

        // For the run's header: what the numbers were taken with.
        public static string About()
        {
            return "detail reach " + GiConfig.Reach.Value + " m, light update rate " + GiConfig.Layers.Value + ", rays per cell " + GiConfig.CellRays.Value
                + ", lamp light " + (GiConfig.Lamps.Value ? "on" : "off")
                + ", " + GiConfig.Enabled.Value.ToString().ToLowerInvariant() + " enabled; "
                + (GiRt.Applying ? "ray-traced light lighting the picture (" + GiConfig.RtRays.Value + " ray per traced pixel, one pixel in " + GiConfig.RtStep.Value
                   + " each way, second bounce " + (GiConfig.RtBounce.Value ? "on" : "off")
                   + ", denoiser " + (GiConfig.RtDenoise.Value ? "on" : "off") + ", cell check ray limit " + GiConfig.RtCellVisRays.Value
                   + ", ray samples reused " + (GiConfig.RtReuse.Value ? "on" : "off") + ", half-rate " + (GiConfig.RtHalf.Value ? "on" : "off")
                   + ", light rays " + GiConfig.RtLength.Value.ToString("F0") + " m"
                   + ", sun rays " + GiConfig.RtSunLen.Value.ToString("F0") + " m); "
                   : GiRt.Tracing ? "rays beside the voxel light (shadow rays " + GiConfig.RtShadowRays.Value + ", sun shadows "
                   + (GiConfig.RtSunShadows.Value ? "on" : "off") + ", lamp shadows " + (GiConfig.RtDirectLamps.Value ? "on" : "off")
                   + ", sun rays " + GiConfig.RtSunLen.Value.ToString("F0") + " m); " : "")
                + GiProbes.BudgetSummary();
        }
    }
}
