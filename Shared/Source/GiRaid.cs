// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections;
using BepInEx;
using BepInEx.Configuration;
using Comfort.Common;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TraceSix.Source
{
    // The raid's lifecycle, every frame: waits for a raid's sky and camera, reads its world once (SetUpRaid),
    // puts the light passes on its cameras, ticks the voxel world / lamps / probes, and lets the map go when the
    // raid is over.
    internal partial class GiRaid : GiHost
    {
        private Coroutine _pending, _lateSetUp;
        private bool _setUp;   // this raid's world has been read (done at raid start if the mod is on, else when it is switched on)
        private int _sources = -1;  // the settings that choose what is voxelised, as the map was last read with
        // (32: the see-through glass - a pane on TraceSix's glass is left out of the voxels and goes into the ray-traced scene as glass)
        private const int GlassSource = 32;
        private static int Sources => (GiConfig.CoarseFull.Value ? 1 : 0) | (GiConfig.ColliderLayer.Value ? 2 : 0) | (GiConfig.CullLayer.Value ? 4 : 0) | (GiConfig.LampFixtures.Value ? 16 : 0)
                                      | (GiConfig.GlassSeeThrough.Value ? GlassSource : 0);
        private int _raidSky;
        private int _leftAlone;   // the sky object of a raid on a map in "Maps Without Indirect Light": said once
        private Object _sky;   // the raid's sky object (FindSky): gone with its scenes = the raid is over
        private Camera _cam, _scopeCam;
        private float _nextScopeFind, _nextCamFind;
        private readonly System.Diagnostics.Stopwatch _sw = new System.Diagnostics.Stopwatch();

        // The raid's camera: the game's 'FPS Camera'. Camera.main is that on the flat screen, but in VR (SPT-VR) the
        // main menu's camera is tagged MainCamera too and can still be the main one when the raid is set up
        // (taken, the light volumes centre out in the empty menu scene and the rays trace for a camera no one sees). Camera.main only when it is no stereo camera.
        internal static Camera Cam;

        // Factory, the Lab and the Labyrinth never get the ray-traced sun shadows (they break those
        // maps); the lamps' shadow rays go on as they do at night, with the sun's part off.
        internal static bool NoSunMap;
        private static bool IsNoSunMap(string map) =>
            map.StartsWith("factory", System.StringComparison.OrdinalIgnoreCase) || IsNoSkyMap(map);

        // The Lab and the Labyrinth lie in one interior volume each, which keeps the game's sky light out of the whole map. Behind
        // their walls and ceilings there is nothing, not even other rooms: a sky (and a sun) would light them through every gap.
        // The hideout has neither.
        internal static bool NoSkyMap;
        private static bool IsNoSkyMap(string map) =>
            GameValues.IsLab(map) || map == GiHideout.Map || string.Equals(map, "labyrinth", System.StringComparison.OrdinalIgnoreCase);

        private static Camera FindRaidCamera()
        {
            foreach (Camera c in Camera.allCameras)
                if (c != null && GameValues.IsRaidCamera(c)) return c;
            if (GiHideout.On) return null;   // (the menu is drawn instead)
            Camera m = Camera.main;
            return m != null && !m.Stereo() ? m : null;
        }

        private static Camera FindScopeCamera()
        {
            foreach (ScopeUpdater comp in GiUnity.FindAll<ScopeUpdater>())
            {
                if (comp == null || !comp.gameObject.scene.IsValid()) continue;
                Camera cam = comp.GetComponent<Camera>();
#if SPT50
                if (cam == null) cam = comp._opticCamera;
#endif
                if (cam != null) return cam;
            }
            return null;
        }
        private float _typicalMs, _prevOwnMs, _lastSpikeLog;
        private string _prevStep;

#if SPT41
        private void Awake()
        {
            SceneManager.sceneLoaded += (s, m) =>
            {
                if (_pending != null) StopCoroutine(_pending);
                _pending = StartCoroutine(WaitForRaid());
            };
        }
#endif

        // Asked of the input itself: KeyboardShortcut.IsDown() is false while any other key is held (W).
        private static bool ToggleDown()
        {
            KeyboardShortcut k = GiConfig.ToggleKey.Value;
            if (k.MainKey == KeyCode.None || !UnityInput.Current.GetKeyDown(k.MainKey)) return false;
            foreach (KeyCode m in k.Modifiers) if (!UnityInput.Current.GetKey(m)) return false;
            return true;
        }

        private bool _warmed;
        private float _dropWarmAt;

        private void Update()
        {
            GiGpuTimer.Tick();
            GiStartup.Frame();
            if (GiHideout.Back(_cam)) _cam = null;
            // The shaders made ready once, a few seconds after the game has started (the menu): see GiAssets.WarmUp.
            if (!_warmed && Time.unscaledTime > 5f && _raidSky == 0)
            {
                _warmed = true;
                GiAssets.WarmUp();
                _dropWarmAt = Time.unscaledTime + 2f;
            }
            if (_dropWarmAt > 0f && Time.unscaledTime > _dropWarmAt)
            {
                _dropWarmAt = 0f;
                GiAssets.DropWarmUp();
            }
            if (!GiTest.Active && ToggleDown())
            {
                GiConfig.Enabled.Value = !GiConfig.Enabled.Value;
                Plugin.MyLog.LogInfo("[TraceSix] Toggle key: indirect light " + (GiConfig.Enabled.Value ? "on" : "off") + ".");
            }
            GameAmbient.Sync();
            GiObjectLight.Tick();
            GiCloth.Tick();
            GiSunFlicker.Tick();
            GiRt.Tick(this, _raidSky, _setUp && _pending == null && _lateSetUp == null && !GiHideout.Away);
            GiLightPass.Tick();
            GiGlass.Tick();
            GiLens.Tick();
            GiGameGlassShading.Tick();
            if (_raidSky == 0) return;
            if (_sky == null)
            {
                EndRaid();
                return;
            }
            if (GiHideout.Away)
            {
                // (what else is drawn with the same materials gets them as the game has them)
                GiAreaFills.Tick();
                GiLampFaces.Tick();
                GiPaintedShadows.Tick();
                GiGlow.Tick();
                return;
            }
            if (_cam == null)
            {
                if (GiHideout.On && Time.unscaledTime < _nextCamFind) return;
                _nextCamFind = Time.unscaledTime + 0.25f;
                _cam = FindRaidCamera();
                Cam = _cam;
                if (_cam == null) return;
                if (GiPasses.Get<GiDebugView>(_cam) == null) GiPasses.Add<GiDebugView>(_cam);
                if (GiPasses.Get<GiCamera>(_cam) == null) GiPasses.Add<GiCamera>(_cam);
                if (GiPasses.Get<GiRtCamera>(_cam) == null) GiPasses.Add<GiRtCamera>(_cam);
                if (GiPasses.Get<GiGlassCamera>(_cam) == null) GiPasses.Add<GiGlassCamera>(_cam);
            }
            // The scope's camera gets the same light pass (GiCamera.Scope). It is the game's, made with the
            // raid's cameras; looked for now and then until found, by the component the game puts on it.
            // Sun Shadow Mode = RayTracedWorld needs it too: while the scope renders, the game's shadows come back.
            bool rtWorld = GiConfig.RtTest.Value;
            // the scope traces its own sun rays (GiRtScope)
            bool scopeSun = GiConfig.RtTest.Value && !NoSunMap;
            if ((GiConfig.Scopes.Value || rtWorld || scopeSun || GiConfig.GlassSeeThrough.Value || GiConfig.LensRefl.Value) && _scopeCam == null && Time.unscaledTime >= _nextScopeFind)
            {
                _nextScopeFind = Time.unscaledTime + 3f;
                _scopeCam = FindScopeCamera();
#if SPT50
                _scope = _scopeCam;
#endif
                if (_scopeCam != null && GiPasses.Get<GiScopeStamp>(_scopeCam) == null) GiPasses.Add<GiScopeStamp>(_scopeCam);
            }
            if (_scopeCam != null && GiConfig.Scopes.Value && GiPasses.Get<GiCamera>(_scopeCam) == null) GiPasses.Add<GiCamera>(_scopeCam).Scope = true;
            // its lamp shadows too (maps without a sun included)
            if (_scopeCam != null && rtWorld && GiPasses.Get<GiRtScope>(_scopeCam) == null) GiPasses.Add<GiRtScope>(_scopeCam);
            // its bounced light from the rays too ("Ray-Traced Light In Scopes": GiRtCamera.ScopeLightOn says when)
            if (_scopeCam != null && rtWorld && GiConfig.Scopes.Value && GiPasses.Get<GiRtCamera>(_scopeCam) == null) GiPasses.Add<GiRtCamera>(_scopeCam).Scope = true;
            if (_scopeCam != null && GiPasses.Get<GiGlassCamera>(_scopeCam) == null) GiPasses.Add<GiGlassCamera>(_scopeCam);
            GiSunWorld.Tick(this);
            GiRtDynamic.Tick();
            if (GiConfig.AheadNow.Value)
            {
                GiConfig.AheadNow.Value = false;
                VoxelScene.Ahead(_cam);
            }
            if (GiConfig.OverheadNow.Value)
            {
                GiConfig.OverheadNow.Value = false;
                VoxelScene.Overhead(_cam);
            }
            if (GiConfig.LampsNow.Value)
            {
                GiConfig.LampsNow.Value = false;
                GiLamps.Near(_cam);
            }
            if (GiConfig.LampCensusNow.Value)
            {
                GiConfig.LampCensusNow.Value = false;
                GiLightPass.Census(_cam);
            }
            if (GiConfig.RtSurfaceNow.Value)
            {
                GiConfig.RtSurfaceNow.Value = false;
                GiRt.Surface(_cam);
            }
            if (GiConfig.RtCharNow.Value)
            {
                GiConfig.RtCharNow.Value = false;
                StartCoroutine(GiCharProbe.Run());
            }
            // Switched on during a raid entered with it off: read the world now.
            if (!_setUp && GiConfig.Enabled.Value && _pending == null && _lateSetUp == null)
                _lateSetUp = StartCoroutine(SetUpLate("Switched on during the raid: reading the map now."));
            // What is voxelised has been changed: read the map again with it, and let the light fill again from
            // nothing (what the other voxel world lit would linger for many redos).
            if (_setUp && GiConfig.Enabled.Value && Sources != _sources && _pending == null && _lateSetUp == null)
            {
                bool glass = ((Sources ^ _sources) & GlassSource) != 0;
                VoxelScene.Reset();
                GiLamps.Reset();
                GiProbes.Refill();
                if (glass) GiRt.Rebuild();   // (the ray-traced scene takes the glass when it is built)
                _lateSetUp = StartCoroutine(SetUpLate("What is voxelised has been changed (full detail for the coarse voxels: " + (GiConfig.CoarseFull.Value ? "on" : "off")
                    + ", collider-layer geometry: " + (GiConfig.ColliderLayer.Value ? "on" : "off") + ", lamp fixtures: " + (GiConfig.LampFixtures.Value ? "in" : "left out")
                    + ", see-through glass: " + (GiConfig.GlassSeeThrough.Value ? "on" : "off") + "): reading the map again" + (glass ? ", and building the ray-traced scene again" : "")
                    + ". The indirect light drops out for some seconds and comes back."));
            }
            // (the light of before stays while the rooms are read, and then turns into the new one)
            if (_setUp && GiConfig.Enabled.Value && _pending == null && _lateSetUp == null && GiHideout.Changed())
            {
                VoxelScene.Reset();
                GiLamps.Reset();
                GiRt.Rebuild();
                _lateSetUp = StartCoroutine(SetUpLate("The hideout has changed: reading it again."));
            }
            GiProbes.SetGrid(GiConfig.Reach.Value * 4, GiTest.Height8 ? 32 : GiConfig.Height.Value * 4);
            GiProbes.SetSlab(GiConfig.Layers.Value);
            if (GiConfig.UnderNow.Value)
            {
                GiConfig.UnderNow.Value = false;
                GiProbes.Under(_cam);
            }
            if (GiConfig.SpotNow.Value)
            {
                GiConfig.SpotNow.Value = false;
                GiProbes.Spot(_cam);
            }
            GiSpotAim.Tick(_cam);                                                // "Show Light Lookup Aim"
            bool watch = GiConfig.DebugLog.Value;
            if (watch) Watch();
            _sw.Restart();
            GiLampGroups.Tick();
            GiAreaFills.Tick();
            GiLampFaces.Tick();
            GiPaintedShadows.Tick();
            GiGlow.Tick();
            GiLamps.ShapeStep();
            GiPanels.Tick();
            VoxelScene.Tick(_cam);
            GiLamps.Tick(_cam);
            GiProbes.Tick(_cam);
            GiStrings.Tick(_cam);
            GiLens.DrawMap(_cam.transform.position);
            if (VoxelScene.StepLevel >= 0)
                GiStartup.Note((VoxelScene.StepLevel >= VoxelScene.AoLevel ? "fine AO cascade " + (VoxelScene.StepLevel - VoxelScene.AoLevel) : "voxel volume " + VoxelScene.StepLevel) + (VoxelScene.StepKind == 1 ? " started" : VoxelScene.StepKind == 2 ? " drawn into" : " finished"));
            if (watch)
            {
                _prevOwnMs = (float)_sw.Elapsed.TotalMilliseconds;
                _prevStep = VoxelScene.LastStep;
            }
        }

        // Debug Log: when a frame takes far longer than the recent ones, say what this mod did in it. The
        // frame time Unity reports now is the frame before this one, so it goes with what the last Update
        // recorded. Main-thread time only: what the GPU spent on this mod's draws is not in it.
        private void Watch()
        {
            float ms = Time.unscaledDeltaTime * 1000f;
            if (_typicalMs > 0f && ms > Mathf.Max(2f * _typicalMs, _typicalMs + 12f) && Time.unscaledTime - _lastSpikeLog > 0.25f)
            {
                _lastSpikeLog = Time.unscaledTime;
                Plugin.MyLog.LogInfo("[TraceSix] Frame spike: " + ms.ToString("F0") + " ms (typical " + _typicalMs.ToString("F0") + "). This mod in that frame: "
                    + _prevOwnMs.ToString("F1") + " ms on the main thread, " + (_prevStep ?? "probes only") + GiRt.SpikeNote() + ".");
            }
            _typicalMs = _typicalMs <= 0f ? ms : Mathf.Lerp(_typicalMs, Mathf.Min(ms, 2f * _typicalMs), 0.05f);
        }

        // Raid maps load as many additive scenes; this restarts on each one, then waits for the sky and the
        // player camera before taking the list of meshes to voxelise.
        // Without end: a long loading screen (the map's sky loaded, the player's camera not yet) must not leave the whole raid
        // without the mod. After 5 min it looks every 5 s.
        // The game world first, a static read: the sky search walks every object in the scene, and in the menu - where this
        // waits forever - it would run every 2 s, a small stutter each time.
        private IEnumerator WaitForRaid()
        {
            yield return new WaitForSeconds(5f);
            for (int i = 0; ; i++)
            {
                Object sky = RaidReady() ? FindStage() : null;
                if (sky != null && Camera.main != null)
                {
                    if (sky.GetInstanceID() == _raidSky || sky.GetInstanceID() == _leftAlone) break;
                    bool hideout = GiHideout.Entered;
                    if (!hideout) yield return new WaitForSeconds(6f);   // late-streaming map pieces
                    else
                        do yield return new WaitForSeconds(0.5f);
                        while (!GiHideout.Still());
                    if (hideout != GiHideout.Entered || sky == null || Camera.main == null || !RaidReady()) continue;
                    LogRaidStartTest("wait loop, about to read the map");
                    // A map the mod is told to keep off: nothing is set up, and the game lights it as it does
                    // without the mod.
                    string map = hideout ? GiHideout.Map : MapId();
                    if (LeftAlone(map))
                    {
                        _leftAlone = sky.GetInstanceID();
                        Plugin.MyLog.LogInfo("[TraceSix] Map '" + map + "' is in \"Maps Without Indirect Light\": the mod stays off for this raid.");
                        break;
                    }
                    NoSunMap = IsNoSunMap(map);
                    NoSkyMap = IsNoSkyMap(map);
                    Plugin.MyLog.LogInfo("[TraceSix] Map '" + map + "'." + (NoSunMap ? " No ray-traced sun shadows on this map: the game's own stay." : ""));
                    _raidSky = sky.GetInstanceID();
                    _sky = sky;
                    if (hideout) GiHideout.Begin();
                    else GiHideout.End();
                    _cam = null;
                    _scopeCam = null;
                    _setUp = false;
                    _rereads = 0;
                    VoxelScene.Reset();
                    GiProbes.Reset();
                    GiLamps.Reset();
                    if (NoSkyMap)
                        Plugin.MyLog.LogInfo("[TraceSix] No sky light and no sun on this map, as in the game: its lamps and glowing surfaces light it.");
                    else if (IsSimpleSky(sky))
                        Plugin.MyLog.LogInfo("[TraceSix] This map has " + GameValues.SimpleSky + ": its ambient is taken as the sky light, as on the open maps.");
                    if (!NoSkyMap) GiProbes.FindSun(sky);
                    if (GiConfig.Enabled.Value) yield return StartCoroutine(SetUpRaid());
                    else GiStartup.Begin(true);   // off: the raid start's frames only, the baseline for a hitch
                    break;
                }
                SayMissing(sky);
                float until = Time.time + (i < 150 ? 2f : 5f);
                do yield return new WaitForSeconds(0.5f);
                while (Time.time < until && !GiHideout.Entered);
            }
            _pending = null;
        }

        // The raid is over: let go of its map. The list of what is voxelised holds every mesh of the map and
        // every material on them (and through those their textures), and the voxel materials hold the textures
        // too. The game frees a map with Resources.UnloadUnusedAssets when it returns to the menu, and that
        // leaves alone whatever a static field still reaches: kept until the next raid's set-up, the
        // whole map stays in memory in the menu, and beside the next map while that one loads.
        private void EndRaid()
        {
            string what = GiHideout.On ? "The hideout is left" : "The raid is over";
            _raidSky = 0;
            _sky = null;
            _cam = null;
            Cam = null;
            GiHideout.End();
            NoSunMap = false;
            NoSkyMap = false;
            _scopeCam = null;
#if SPT50
            _scope = null;
#endif
            _setUp = false;
            if (_lateSetUp != null) { StopCoroutine(_lateSetUp); _lateSetUp = null; }
            if (_reread != null) { StopCoroutine(_reread); _reread = null; }
            VoxelScene.Reset();
            GiProbes.Reset();
            GiLamps.Reset();
            GiLampGroups.Reset();
            GiAreaFills.Reset();
            GiLampFaces.Reset();
            GiPaintedShadows.Reset();
            GiGlow.Reset();
            GiPanels.Reset();
            GiEmission.Reset();
            GiHeld.Reset();
            GiGlass.Restore(true);
            GiLens.Restore();
            GiGameGlassShading.Restore(true);
            GiRt.EndRaid();
            Plugin.LogDetail("[TraceSix] " + what + ": the map's meshes, materials and lamps are let go of.");
            StartCoroutine(FreeUnused());
        }

        // The game's own pass over unused assets may have run before the lists were dropped: once more, after
        // its tear-down has had a moment.
        private IEnumerator FreeUnused()
        {
            yield return new WaitForSecondsRealtime(3f);
            if (_raidSky == 0) yield return Resources.UnloadUnusedAssets();
        }

        // The raid's world, read once: the game's ambient (SPT 4.1), its culling lists, the openings, the interior
        // volumes, the lamps, the meshes. Each scene search in a frame of its own (all in one frame = one
        // long hitch some seconds into the raid), timed for the start-up report (GiStartup).
        private IEnumerator SetUpRaid()
        {
            _setUp = true;
            _sources = Sources;
            GiHideout.Reading();
            GiStartup.Begin();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (!GiAssets.Load()) yield break;
            GiStartup.Step("the shaders", sw);
            yield return null;
            sw.Restart();
#if SPT41
            GameAmbient.Locate();
            GiStartup.Step("the game's ambient", sw);
            yield return null;
            sw.Restart();
#endif
            GiCulling.Collect();     // first: the rest asks it what is only culled for now
            GiStartup.Step("the culling lists", sw);
            yield return null;
            sw.Restart();
            VoxelScene.CollectHoles();
            GiStartup.Step("the door and window markers", sw);
            yield return null;
            sw.Restart();
            GiProbes.CollectIndoor();
            GiStartup.Step("the interior volumes", sw);
            yield return null;
            sw.Restart();
            GiLamps.Collect();
            GiLampGroups.Collect();  // what is switched on and off by the group
            GiAreaFills.Collect();
            GiEmission.Begin();      // the lights' places, for which glowing surfaces give light
            GiLampFaces.Collect();
            GiStartup.Step("the lamps", sw);
            yield return null;
            sw.Restart();
            GiPaintedShadows.Collect();
            GiPanels.Collect();
            GiLamps.ShapesBegin();
            GiStartup.Step("the glowing panels", sw);
            yield return null;
            sw.Restart();
            GiGlass.Apply();         // before the meshes: the glass goes into the ray tracing see-through
            GiLens.Begin();          // the scopes' eyepiece glass
            GiGameGlassShading.Begin();   // the game's window glass on TraceSix's shader
            GiStartup.Step("the glass", sw);
            yield return null;
            sw.Restart();
            yield return StartCoroutine(VoxelScene.Collect());
            GiStartup.Step("the meshes (over many frames)", sw);
            GiEmission.Log();
            if (VoxelScene.SourceCount < FewMeshes && _rereads < MostRereads && _reread == null)
            {
                _rereads++;
                _reread = StartCoroutine(ReadAgain(VoxelScene.SourceCount));
            }
        }

        // The raid-start hook (GiRaidStartTestPatch) and the wait loop: the hook's time for the start-up report, and with
        // Debug Log what is ready at that moment. Never throws: the hook runs inside the game's own raid start.
        private static float _raidStartHookTime = -1f;
        internal static float RaidStartHookTime => _raidStartHookTime;

        internal static void LogRaidStartTest(string moment)
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                bool atHook = moment.StartsWith("OnGameStarted");
                if (atHook)
                    _raidStartHookTime = now;
                if (!GiConfig.DebugLog.Value) return;   // the reading below searches every mesh in the scene
                string sinceHook = _raidStartHookTime < 0f ? "no hook yet" : (now - _raidStartHookTime).ToString("F1") + " s after the hook";

                EFT.GameWorld world = World();
                string worldType = world != null ? world.Class() : "none";
                string map = world != null ? world.LocationId ?? "" : "";
                bool player = world != null && world.MainPlayer != null;
                Object sky = FindStage();
                Camera mainCamera = Camera.main;

                int meshes = GiUnity.FindInScenes<MeshRenderer>().Length;
                int terrains = Terrain.activeTerrains.Length;

                Plugin.LogDetail("[TraceSix] Raid start test, " + moment + ": game time " + now.ToString("F1") + " s (" + sinceHook + "); world " + worldType
                    + ", map '" + map + "', player " + (player ? "yes" : "no") + ", sky " + (sky != null ? SkyName(sky) : "none")
                    + ", camera " + (mainCamera != null ? mainCamera.name : "none") + ", " + meshes + " active meshes, " + terrains + " terrains, "
                    + SceneManager.sceneCount + " scenes, ready for the loop's check: " + (RaidReady() && sky != null && mainCamera != null ? "yes" : "no") + ".");
            }
            catch (System.Exception e)
            {
                Plugin.MyLog.LogWarning("[TraceSix] Raid start test, " + moment + ": " + e.Message);
            }
        }

        // The raid's map as the game names it (GameWorld.LocationId: "bigmap", "laboratory", "Labyrinth" ...).
        private static string MapId()
        {
            try
            {
                EFT.GameWorld world = World();
                return world != null ? world.LocationId ?? "" : "";
            }
            catch (System.Exception) { return ""; }
        }

        // The game world the game registers (Singleton<GameWorld>): a static read, no scene search. Null in the menu.
        private static EFT.GameWorld World() => Singleton<EFT.GameWorld>.Instantiated ? Singleton<EFT.GameWorld>.Instance : null;

        // The raid is really there: its game world, with the map's name and the player in it. The sky and a camera are no sign
        // of it: in VR the headset camera is there all through the loading, and a Fika client's map loads late - read too
        // early, the map is one mesh and the whole raid is lit through an empty voxel world (light through every wall).
        private static bool RaidReady()
        {
            try
            {
                EFT.GameWorld world = World();
                return world != null && world.MainPlayer != null && (GiHideout.Entered || !string.IsNullOrEmpty(world.LocationId));
            }
            catch (System.Exception) { return false; }
        }

        // What the map stands and falls with: the sky's object (the hideout has none)
        private static Object FindStage() => GiHideout.Entered ? GiHideout.Stage() : FindSky();

        // Debug Log: there is a game world, and the map isn't read yet. What is missing, said when it changes.
        private string _missing;
        private void SayMissing(Object sky)
        {
            EFT.GameWorld world = GiConfig.DebugLog.Value ? World() : null;
            if (world == null) return;
            string missing = world.MainPlayer == null ? "the player" : !RaidReady() ? "the map's name" : sky == null ? (GiHideout.Entered ? "the hideout's rooms" : "the sky") : "the camera";
            missing = world.Class() + ", waiting for " + missing;
            if (missing == _missing) return;
            _missing = missing;
            Plugin.LogDetail("[TraceSix] Game world " + missing + ".");
        }

        // ... and if a map is read and holds almost no meshes all the same (still streaming in), it is read again a little
        // later, a few times, instead of lighting the raid with an empty voxel world.
        private const int FewMeshes = 100, MostRereads = 5;
        private int _rereads;
        private Coroutine _reread;

        private IEnumerator ReadAgain(int found)
        {
            Plugin.MyLog.LogWarning("[TraceSix] Only " + found + " meshes found on this map: it is probably still loading. Reading it again in 10 s ("
                + _rereads + " of " + MostRereads + ").");
            int raid = _raidSky;
            yield return new WaitForSecondsRealtime(10f);
            _reread = null;                                  // (cleared first: the set-up below may start the next one)
            if (raid == _raidSky && _setUp && GiConfig.Enabled.Value)
            {
                VoxelScene.Reset();
                GiLamps.Reset();
                GiProbes.Refill();
                yield return StartCoroutine(SetUpRaid());
            }
        }

        private static bool LeftAlone(string map)
        {
            if (string.IsNullOrEmpty(map)) return false;
            foreach (string s in GiConfig.SkipMaps.Value.Split(','))
                if (string.Equals(s.Trim(), map, System.StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private IEnumerator SetUpLate(string why)
        {
            Plugin.MyLog.LogInfo("[TraceSix] " + why);
            yield return StartCoroutine(SetUpRaid());
            _lateSetUp = null;
        }
    }
}
