# TraceSix

Global illumination for Single Player Tarkov. TraceSix replaces Tarkov's flat ambient light with light that
actually bounces: sunlight, skylight and lamp light bounce off surfaces and light the rooms and streets around
them. With a GPU that supports it, it can also ray trace that light and the shadows against the map's real
geometry. Works on flatscreen and in VR (in VR the picture keeps the voxel light: the ray tracing is flatscreen only).

Support my work on Ko-fi: https://ko-fi.com/matsix

## Features

- Bounced light from the sun, the sky and the map's lamps, in place of the game's flat ambient
- Flashlights and weapon lights bounce their light too, yours and other players'
- Glowing surfaces (signs, screens, billboards, lit logos) light what is around them, and so do the Christmas string lights
- Sunlit cloth (tents, tarps, awnings, flags, camo nets) lets part of the sun through, in its own colour
- Fine contact shading in tight spots (between shelves, under tables, under low roofs) from a detailed copy of the world around you
- Doors and windows the game marks open let daylight into the rooms behind them
- The game's windows and car windows are lit by the same light, and its coloured glass tints the light through it
- See-through glass-block windows: what is behind them shows through, blurred and tinted
- The hideout is lit the same way, and follows its upgrades, decorations and light levels
- Loot, bodies, your hands and gun lit like the walls around them, without the game's flat ambient on top
- The glass on a scope's eyepiece reflects the real surroundings (SPT 4.1: on the scopes of WTT-ContentBackport)
- Scopes show the same lighting as the world around them
- Hardware ray tracing (off by default): bounced light, sun and lamp shadows and ambient occlusion traced against the real geometry, with the characters near you and the swaying trees (bent by the wind) in the ray-traced scene, reflections in the game's windows, and the same light through scopes
- The ray-traced light is denoised the way NVIDIA's ReBLUR does it (a blur before and after the history, a stabilized result), areas that just came into view start from the voxel light instead of a single ray, and a lamp or flashlight switching on or off shows in the bounced light within a few frames
- Off-screen reflection rays for ReflectSix
- Compatible with VR

## Requirements

- SPT 4.1 or SPT 5.0. Each has its own download; the files of one don't work in the other.
- Ray tracing (off by default, turn on Ray Tracing; without it you get the voxel light): a GPU and driver with DirectX ray tracing tier 1.1, about 1 GB of free video memory. Tested on an AMD RX 9070 XT; players report it working on an AMD RX 7900 XTX and on NVIDIA cards down to an RTX 3080 10 GB.

## Install

1. Extract the release into your SPT folder. You should end up with:
   ```
   BepInEx/plugins/TraceSix/TraceSix.dll
   BepInEx/plugins/TraceSix/Assets/tracesix
   BepInEx/plugins/TraceSix/native/TraceSixRT.dll
   ```
2. Launch the game.

Press **Insert** in a raid to switch the bounced light off and on and compare.

## Settings

Open the in-game configuration manager (F12) or edit `BepInEx/config/com.matsix.tracesix.cfg`. Every setting
explains itself in the menu. The normal view has the main switches and what costs the most frames; tick
**Advanced settings** in F12 for everything else (see [Advanced settings](#advanced-settings)).

### Presets

**Preset**, at the top, sets the ray tracing switches together. Everything else stays as you set it. Change a switch by itself
and it shows the preset your switches now make up, or Custom.

| Preset | Ray tracing |
|---|---|
| Voxel GI (default) | None: the voxel light and the game's own shadows. |
| Voxel RTGI | Only Ray-Traced Light Cells. |
| RTGI | Only RT Global Illumination (in scopes too) and Traced Second Bounce. |
| Recommended RT | Everything except RT Global Illumination. |
| Full RT | Everything. |
| RT Medium | Everything except Ray-Traced Sun Shadows. |
| RT Low | Everything except Ray-Traced Sun Shadows, Ray-Traced Direct Lamp Shadows and Traced Second Bounce. |

### 1. General

| Setting | Default | What it does |
|---|---|---|
| Preset | Voxel GI | Sets the ray tracing switches together (see [Presets](#presets)). |
| Enabled | On | Off restores the game's own lighting. |
| Toggle Key | Insert | Switches Enabled off and on to compare. |
| Strength | 1.2 | How bright the bounced light is. 1 = exactly what the game's sun and sky give. |
| Detail Reach | 24 | How far around you the finest light reaches, in metres (16 = cheaper). |
| Detail Height | 12 | How far above and below you the finest light reaches, in metres (8 = cheaper). |
| Light Update Rate | 1 | How much of the light is recalculated every frame. Lower is cheaper but settles slower. |
| Indirect Light In Scopes | On | Scopes get the bounced light. |
| Fine Voxel AO | On | Contact shading in tight spots near you (voxel light only; the ray-traced light sees these already). |

### 2. Ray Tracing

| Setting | Default | What it does |
|---|---|---|
| Ray Tracing | Off | Hardware ray tracing. On a GPU without it the mod uses the voxel light. The game pauses for a few seconds once, when a raid starts, while the map is read in. |
| RT Global Illumination | On | The bounced light comes from the rays instead of the voxel lookup. |
| Pixel Step | 3 | Rays are traced from one pixel in every N x N. Higher = cheaper, softer. |
| Rays Per Pixel | 1 | More = less grain, about the whole cost again per ray. No more than fit a texture are traced (Pixel Step 3: 7 at 1080 lines, 5 at 1440, 3 at 2160). |
| Traced Second Bounce | On | The second bounce is traced too: less light through thin walls, at a noticeable cost. |
| Ray-Traced Light Cells | On | The light cells (the light in VR and wherever the rays don't answer) are traced too: less light through thin walls. |
| Ray-Traced Sun Shadows | On | Sun shadows traced as far as you can see, from small and thin things too. |
| Ray-Traced Direct Lamp Shadows | On | Lamp light is shadowed by the real geometry, so it no longer goes through walls and floors. Lamps that are a tube or a flat panel light the room from their whole length or face, with soft shadows and their real shape in shiny floors. |
| Ray-Traced Panel Shadows | On | Soft shadows for the glowing light panels and light tubes (most ceiling lights of the Lab), which have none in the game. Flat screen only, about 1 ms where they are in view. |
| Shadow Rays | Half | The ray-traced sun and lamp shadows: a ray from every pixel (Full), from every other one (Half) or from one in four (Quarter: moving shadows smear). |
| Trace Swaying Trees | On | Trees sway with the wind in the ray-traced scene, so their shadows move with them. Off = they stand still in the rays: cheaper, but their shadows don't sway. |
| Ray-Traced Game Glass Reflections | On | The game's windows reflect what the rays find. Needs Game Window Glass Lit By TraceSix. |
| Ray-Traced Light In Scopes | On | The scope's picture traces its own bounced light. |

All of these need Ray Tracing. In VR only Ray-Traced Light Cells applies of them; the rest is flatscreen only.

### Advanced settings

The defaults are what the mod is tuned for. These change how the light looks, trade quality for frames on your PC, or
show what the light is doing.

**1. General**

| Setting | Default | What it does |
|---|---|---|
| Sky Light From CloudSix | On | With CloudSix, the sky's light follows CloudSix's sky: its clouds, dusk and night. |
| Lamp Light | On | The map's lamps bounce their light too. |
| Map Fill Lights | 0.3 | How much is left of the soft, shadowless lights a map has to stand for bounced light (nearly all on the Lab). 1 = as in the game, 0 = none. |
| Painted Shadows | 1 | How dark the game's painted-on shadows are, the dark smudges under vents, pipes and furniture (nearly all on the Lab). 1 = as in the game, 0 = none. |
| Moving Lights | On | Flashlights bounce their light too. |
| VR Support | On | Runs the mod in VR. |
| Maps Without Indirect Light | (empty) | Maps the mod stays off on, by the game's own names, separated by commas (for example laboratory,labyrinth). The hideout is `hideout`. |
| Glowing Surfaces Give Light | On | Signs, screens and other glowing surfaces light what is around them. |
| String Lights Give Light | On | The Christmas string lights light what is around them, while they are lit. |
| String Lights Strength | 1 | How bright that light is. |
| Matte Object Reflections | 1 | How strongly matte guns, gear and loot show the light around them as a soft shine. 0 = off. |
| Light Through Cloth | 0.8 | How much sun gets through sunlit cloth. 0 = cloth stops light like a wall. |
| Fine Voxel AO Strength | 0.5 | How dark Fine Voxel AO makes them. |

**2. Ray Tracing**

| Setting | Default | What it does |
|---|---|---|
| Move Traced Pixels | Off | The traced pixel moves round its block, so thin things (cables, railings) get their own light. |
| Steady Edges | On | Object edges and thin things flicker much less. One full-screen pass, about 90 MB of video memory at 1440p. |
| Ray-Traced Textures | On | Rays take the real colour of what they hit, and leaves and fences stop them only where solid. |
| Tinted Sunlight Through Glass | On | Light through the see-through glass-block windows takes the glass's colour. |
| Tinted Light Through Game Glass | On | The game's coloured windows (Interchange's dome, Streets' blue panes) colour the light through them. |
| Trace Characters | On | Characters near you (Non-Static Reach) cast ray-traced shadows and show in the ray-traced light. Off = the game's own shadows for them (from lamps only while Ray-Traced Sun Shadows is on), and the time rebuilding them every frame saved. |
| Game Glass Reflection Pixel Step | 2 | One reflection ray per N x N pixels of glass, scope glass too. 4 = softer, about a quarter of the rays. |
| Smooth Light In Reflections | On | Ray-traced reflections show the bounced light evenly instead of in spots. |
| Denoise Glass Reflections | On | Averages each glass ray's light over frames and smooths what is still grainy. |
| Scope Pixel Step | 4 | Pixel Step for the scope's picture. 2 = sharper, about twice the cost. |
| Ray-Traced Sun Shadows In Scopes | On | The scope's picture traces its own sun shadows. |
| Ray-Traced Lamp Shadows In Scopes | On | The scope's picture traces its own lamp shadows. |
| Ambient Occlusion | ScreenSpace | Contact shading on top of the ray-traced light. ScreenSpace uses AOSix. |

The two Tinted ... Glass settings work in every light mode and in VR.

**3. Glass**

| Setting | Default | What it does |
|---|---|---|
| Game Window Glass Lit By TraceSix | On | The game's windows and car windows lit by TraceSix's light, so they stay dark in a dark garage and the sun no longer lights them through walls. |
| See-Through Glass Windows | On | Glass-block windows show what is behind them. |
| Glass Transparency | 0.2 | How much of what is behind them shows through. |
| Glass Tint | 0.6 | How much of the glass's colour what is behind them takes. |
| Glass Frost | 0.4 | How blurred what is behind them is. |
| Glass Screen-Space Reflections | On | The see-through glass also mirrors what is on screen. |
| Real Scope Lens Reflections | On | The glass on the eyepiece of the scope on the gun in your hands reflects the real surroundings instead of a fixed picture: ray-traced with Ray Tracing (flatscreen), else through the voxel world. On SPT 4.1 this works on the scopes of WTT-ContentBackport. |

**5. Debug**

| Setting | Default | What it does |
|---|---|---|
| Debug Log | Off | Writes the raid set-up and the ray tracing's GPU time and video memory to the log. Turn it on when reporting a problem. |

And the finer ones, which explain themselves in the menu:

- **1. General**: the light cells - Smooth / Steady Indirect Light, In-Between Detail, Cell Visibility, Rays Per Cell,
  Calm Noisy Light Cells, Seal Far Interiors, Light Ray Budget.
- **2. Ray Tracing**:
  - what is in the ray-traced scene: **Non-Static Reach** (how far from you characters and loot are traced, 40 m),
    **Non-Static Max Characters** (16), **Swaying Tree Reach** (60 m), **Tree Wind Reach** (25 m),
    **Tree Wind Max Trees** (24);
  - the rays: Ray Length, Sun Ray Length, **Half-Rate Tracing**, Ray-Traced Texture Size, Leaf Cover, Ray-Traced AO
    Radius / Rays;
  - the sample reuse and the denoiser: Reuse Ray Samples / History / Brightness Limit, Denoise, Pre-Blur, Instant Light
    Switches, Stabilize Output, Guided Light Rays, Voxel Light For New Pixels, History Frames, Keep Bounce Shadows, Cell Check Ray Limit;
  - the shadows: Denoise Ray-Traced Shadows, Lamp Size, Sun Shadow Softness, Sun Rays Skip Surfaces
    Facing Away.
- **4. Voxel World**: what the light's copy of the world is built from, and how fast it rebuilds (Voxel Draws Per
  Frame).
- **5. Debug**: views that replace the picture with one part of the light (the voxel world, the indirect light alone,
  the ray-traced light, which light volume answers, the lookup path, the glass), and one-shot logs for a bug report
  (lamps near you, the light lookup under you or ahead, a surface's ray-traced colour, your character's meshes), and
  **Log GPU Time**: what each part of the mod costs on your GPU, every 10 seconds, and **Catch Sun Shadow Flicker**: a ray-traced
  sun shadow that flashes off for a frame or three, logged (where, which meshes, what blocked the sun) - it costs frame time, keep it off.

## Performance

If you need frames back:

- Lower your upscaler's quality, like Balanced to Performance. This helps the most, there are fewer pixels to light.
- Turn off **Ray Tracing** to use the voxel light and the game's own shadows.
- Lower **Light Update Rate**, **Detail Reach** or **Detail Height**.
- With ray tracing on, raise **Pixel Step** to 4, set **Shadow Rays** to Quarter, or turn off
  **Traced Second Bounce** or **Ray-Traced Textures** (Advanced).
- In busy raids or forests, turn off **Trace Swaying Trees**, or (Advanced) **Trace Characters**, or lower
  **Non-Static Reach** / **Non-Static Max Characters** (Advanced).
- With the voxel light, turn off **Fine Voxel AO**.
- In VR every eye is drawn on its own, so the mod costs about twice what it does on flatscreen.

## Compatibility

- **ReflectSix:** reflection rays that leave the screen continue through TraceSix's world: through its voxels, or with ray tracing on (flatscreen), traced against the real geometry, so they show what they hit. With ReflectSix, loot, bodies, hands and guns reflect their real surroundings.
- **AOSix:** use 2.0.2 or newer: it makes room for Fine Voxel AO, an older one darkens the corners near you twice. With ray tracing lighting the picture, Ambient Occlusion = ScreenSpace lays AOSix's AO on top. AOSix's own bounce light is limited to its AO radius so near light isn't counted twice.
- **FogSix:** with ray tracing on, its sun shafts use TraceSix's traced sun shadows (FogSix 1.0.2 or newer; with an older one the shafts come through walls).
- **CloudSix:** the sky's light follows CloudSix's sky (Sky Light From CloudSix).
- **WTT-ContentBackport (SPT 4.1):** its scope lenses reflect the real surroundings (Real Scope Lens Reflections).
- **SPT-VR:** supported. In VR the picture keeps the voxel light; Ray-Traced Light Cells works there too.

## Known limitations

- The ray-traced light, sun and lamp shadows, AO and reflections are flatscreen only. In VR (and its scope) the bounced light comes from the voxel light.
- Factory, the Lab and the Labyrinth never use ray-traced sun shadows. Those maps keep the game's own sun shadows.
- The Lab and the Labyrinth get no sky light, as in the game: their lamps and glowing surfaces light them.
- In the ray-traced scene: loose loot within 40 m, and with Trace Characters the characters there (16 at most); no grass.
- When you walk into a new area the bounced light takes a moment to settle.

## Troubleshooting

If ray tracing ever freezes or crashes your game, TraceSix switches it off for the rest of the session and writes a GPU
report to `BepInEx/plugins/TraceSix/native/TraceSixRT-gpu-report.txt`. Please include that file and
`BepInEx/LogOutput.log` when you report it.

## Building from source

```sh
dotnet build TraceSix.sln -c Release
```

This builds both versions: `bin/Release/SPT41/TraceSix.dll` and `bin/Release/SPT50/TraceSix.dll`. `Shared` holds the code
both use, `SPT41` and `SPT50` what differs. Nothing is copied into a game unless you add `-p:DeployMod=true`.

The SPT 5.0 project reads its references from the SPT 5.0 folder set as `GameFolder` in `SPT50/TraceSix.SPT50.csproj`. Start
that game once first. Its code is native, so after compiling the build changes a few things plain C# can't do there
(`SPT50/FitToGame.targets` says which).

The SPT 4.1 project references the game's DLLs from a local `libs/` folder that isn't in the repository. Copy these
into it from your SPT install:

- From `EscapeFromTarkov_Data/Managed`: `Assembly-CSharp.dll` (publicized), `Comfort.dll`, `Comfort.Unity.dll`, `UnityEngine.dll`, `UnityEngine.CoreModule.dll`, `UnityEngine.PhysicsModule.dll`, `UnityEngine.TerrainModule.dll`, `UnityEngine.AssetBundleModule.dll`
- From `BepInEx/core`: `0Harmony.dll`, `BepInEx.dll`
- From `BepInEx/plugins/spt`: `spt-reflection.dll`

The shaders ship compiled in the `tracesix` bundle in each release, and the ray tracing ships as the prebuilt
`native/TraceSixRT.dll` (`native/build.bat` builds it for each version). Their shader source isn't part of this repository.

## Credits

- Y. Ouyang et al., "ReSTIR GI: Path Resampling for Real-Time Path Tracing" (HPG 2021).
- B. Bitterli et al., "Spatiotemporal reservoir resampling for real-time ray tracing with dynamic direct lighting" (SIGGRAPH 2020).
- NVIDIA's ReLAX and ReBLUR denoisers (NRD), whose structure the ray-traced light's denoiser follows.
- G. Boissé et al. (AMD), "GI-1.0: A Fast and Scalable Two-Level Radiance Caching Scheme for Real-Time Global Illumination", for starting newly revealed areas from a world-space cache.
- Z. Majercik et al. (NVIDIA), "Dynamic Diffuse Global Illumination with Ray-Traced Irradiance Fields" (JCGT 2019), for the light cells' visibility test.
- H. Philippi, J. R. Frisvad and H. W. Jensen, "Practical temporal and stereoscopic filtering for real-time ray tracing" (EGSR 2023), for the VR stereo blend.

## License

Copyright (C) 2026 matsix

The code in this repository is free software: you can redistribute it and/or modify it under the terms of the GNU
General Public License version 3 as published by the Free Software Foundation.

It is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the GNU General Public License for more details.

You should have received a copy of the GNU General Public License along with it in `LICENSE.txt`. If not, see
<https://www.gnu.org/licenses/>.
