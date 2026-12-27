// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TraceSix.Source
{
    // With the sun's rays running, the map's meshes the ray tracing sees stop drawing into the game's sun shadow
    // (shadowCastingMode Off, each put back as it was), so the map's sun shadows are the rays' alone - alpha-tested ones and
    // trees too (the trees sway in the rays: GiRtTrees) - and the game's shadow pass draws what the rays cannot see:
    // the grass, and the characters past Non-Static Reach (GiRtDynamic takes the traced ones out). Switched off besides the
    // meshes in the ray-traced scene: their own lower levels of detail (a far
    // object casts through those), the game's shadow-only stand-ins on the world layers, and the far-view stand-ins
    // (left out of the scene; the full-detail meshes they stand in for are in). While a scope renders the game's shadows
    // come back - the scope's picture has none of the rays'. The switch runs 2 ms of a frame at a time.
    // A shadow-only renderer is DISABLED instead: ShadowCastingMode.Off means "drawn, without a shadow", so Off on
    // the game's shadow-only stand-ins draws them - untextured, white, poking through the real meshes. They are nearly all of the map's sun
    // shadow: on Customs 45,901 of them against 400 visible meshes that cast their own.
    // ... and NOT by Renderer.enabled: the game's culling zones (CullingObject._componentsToTurnOff) switch
    // those very components on and off as the player moves from area to area, and a zone turning a stand-in back "on" brings
    // its game shadow back over the rays' one (doubled shadows). Renderer.forceRenderingOff stops it drawing at all and is
    // a flag the game's culling never touches. Besides, while the switch is on, a sweep re-checks the list a slice a frame and
    // takes out again anything the game switched back on (counted in the log); and the game's shadows come back only when the
    // sun's rays have been missing for half a second (or a scope renders) - not on a gap of a frame or two, and why is logged.
    internal static partial class GiSunWorld
    {
        private static readonly List<Renderer> _rs = new List<Renderer>();
        private static readonly List<ShadowCastingMode> _was = new List<ShadowCastingMode>();
        private static readonly List<byte> _how = new List<byte>();   // what the switch did: 0 nothing, 1 mode Off, 2 not drawn (forceRenderingOff)
        private static readonly Dictionary<int, int> _index = new Dictionary<int, int>();   // renderer id -> its place in _rs (Log Surface Ahead)
        private static int _at;                    // _rs[0.._at) are switched off now
        private static bool _listed, _lastWant, _saidList;
        private static int _gen, _wantFrame = -100, _scopeFrame = -100, _scopeTraced = -100;
        private static float _since, _raysSeen = -100f;
        // the sweep: where it is in the list, what it took out again since the last report, and why the sun's rays
        // were last missing (GiRtCamera.OnPreCull)
        private const int SweepPerFrame = GameValues.SunSweepPerFrame;
        private static int _sweep, _retaken, _retakenNow, _inScene;
        private static float _retakenSaid;
        private static string _missed = "no frame of the main camera";
        private static Coroutine _listing;
        private static readonly System.Diagnostics.Stopwatch _sw = new System.Diagnostics.Stopwatch();

        // GiRtCamera.OnPreCull, each frame the sun's buffers go on the light: the mode is RayTracedWorld
        internal static void Want(bool want) { if (want) _wantFrame = Time.frameCount; }

        // The map is (being taken) out of the game's sun shadow: GiRtDynamic takes the traced characters out with it,
        // GiRtFogMap gives FogSix the rays' shadow map
        internal static bool RaysOwnSun => _listed && _at > 0;
        // every listed mesh out: the game's shadow maps hold only what the rays don't trace (GiLightPass keeps the lamps' then)
        internal static bool MapAllOut => _listed && _rs.Count > 0 && _at == _rs.Count;
        // GiRtCamera.OnPreCull, a frame the sun's rays are not traced: why (a constant string: no garbage)
        internal static void Missed(string why) => _missed = why;
        internal static string MissedWhy => _missed;
        // what the last sweep took out again
        internal static int RetakenNow => _retakenNow;

        // (GiSunFlicker) the listed meshes whose bounds, let out by slack, hold p: the ray-traced scene's, or any the camera draws
        internal static void Holding(Vector3 p, float slack, bool traced, List<MeshRenderer> into)
        {
            int n = traced ? Mathf.Min(_inScene, _rs.Count) : _rs.Count;
            for (int i = 0; i < n; i++)
            {
                if (!(_rs[i] is MeshRenderer r) || r == null || (!traced && !r.isVisible)) continue;
                if (r.bounds.SqrDistance(p) <= slack * slack) into.Add(r);
            }
        }
        // GiScopeStamp, each frame the scope's camera renders
        internal static void ScopeRendered() => _scopeFrame = Time.frameCount;
        // Someone aims through a scope: its camera rendered in the last 4 frames (ScopeSix's skipped frames included)
        internal static bool ScopeInUse => Time.frameCount - _scopeFrame <= 4;
        // GiRtScope, each frame the scope traces its own sun rays ("Ray-Traced Sun Shadows In Scopes"): its picture
        // has the rays' shadows then, so the game's are not handed back for it
        internal static void ScopeTraced() => _scopeTraced = Time.frameCount;

        // The raid is over (restore = false: the renderers go with it), or the voxel world is read anew mid-raid.
        internal static void Forget(bool restore)
        {
            _gen++;
            DropKeep();
            _listing = null;
            if (restore)
                while (_at > 0)
                {
                    _at--;
                    Undo(_at);
                }
            _rs.Clear();
            _was.Clear();
            _how.Clear();
            _index.Clear();
            _sweep = _retaken = 0;
            _at = 0;
            _listed = false;
            _saidList = false;
        }

        internal static void Tick(GiHost host)
        {
            int f = Time.frameCount;
            float now = Time.unscaledTime;
            // a scope rendering gives the game's shadows back at once (its picture has none of the rays'); the sun's
            // rays missing only after half a second of it - a gap of a frame or two would hand all ~60,000 meshes' shadows
            // back and take them away again, the shadows doubling while it runs
            // ... unless the scope traces sun rays of its own
            bool scope = f - _scopeFrame <= 2 && f - _scopeTraced > 2;
            if (f - _wantFrame <= 2) _raysSeen = now;
            bool want = !scope && now - _raysSeen < 0.5f;
            if (!RaysOwnSun) HideKeep();
            if (want != _lastWant)
            {
                if (!want && _at > 0)
                    Plugin.LogDetail("[TraceSix] Ray-traced sun: giving the game its sun shadow back - "
                        + (scope ? "a scope is rendering." : "the sun's rays have been missing for half a second (" + _missed + ")."));
                _lastWant = want;
                _since = now;
            }
            // back to the game's shadows at once; over to the rays' after a second of wanting it (a scope raised and
            // lowered, a frame the rays miss, the sun at the horizon)
            bool off = want && Time.unscaledTime - _since >= 1f;
            if (off && !_listed)
            {
                if (_listing == null && host != null) _listing = host.StartCoroutine(List(_gen));
                return;
            }
            if (!_listed) return;
            int target = off ? _rs.Count : 0;
            if (_at == target)
            {
                if (off) Sweep(now);
                return;
            }
            bool wasAll = _at == _rs.Count, wasNone = _at == 0;
            _sw.Restart();
            int k = 0;
            while (_at != target && ((++k & 255) != 0 || _sw.Elapsed.TotalMilliseconds < 2.0))
            {
                if (_at < target)
                {
                    _how[_at] = 0;
                    TakeOut(_at);
                    _at++;
                }
                else
                {
                    _at--;
                    Undo(_at);
                }
            }
            if (_at == target && (target == 0 ? !wasNone : !wasAll))
                Plugin.LogDetail("[TraceSix] Ray-traced sun: " + (target == 0
                    ? "the game's sun shadow draws the map again" + (f - _scopeFrame <= 2 && f - _scopeTraced > 2 ? " (a scope is in use)." : ".")
                    : "the map's meshes are out of the game's sun shadow (" + _rs.Count + " of them)."));
        }

        // Takes entry i out of the game's sun shadow: a shadow-only stand-in is not drawn at all (forceRenderingOff - Off would
        // draw it, white), anything else draws without a shadow. True when it changed something.
        private static bool TakeOut(int i)
        {
            Renderer r = _rs[i];
            if (r == null) return false;
            ShadowCastingMode m = r.shadowCastingMode;
            if (m == ShadowCastingMode.ShadowsOnly)
            {
                if (r.forceRenderingOff) return false;
                r.forceRenderingOff = true;
                _how[i] = 2;
                return true;
            }
            if (m == ShadowCastingMode.Off) return false;
            _was[i] = m;
            r.shadowCastingMode = ShadowCastingMode.Off;
            _how[i] = 1;
            return true;
        }

        // While the map is out of the game's sun shadow: a slice of the list a frame, anything back in it taken out
        // again (the game's culling, or anything else, switching it on); reported every half minute when there was any.
        private static void Sweep(float now)
        {
            int n = _rs.Count;
            _retakenNow = 0;
            if (n == 0) return;
            for (int k = 0; k < SweepPerFrame && k < n; k++)
            {
                if (_sweep >= n) _sweep = 0;
                if (TakeOut(_sweep)) { _retaken++; _retakenNow++; }
                _sweep++;
            }
            if (_retaken > 0 && now - _retakenSaid > 30f)
            {
                _retakenSaid = now;
                Plugin.LogDetail("[TraceSix] Ray-traced sun: " + _retaken + " meshes had their game shadow back (switched on again by the game) and were taken out again.");
                _retaken = 0;
            }
        }

        // Puts entry i back the way the switch found it - if nothing else has changed it since.
        private static void Undo(int i)
        {
            Renderer r = _rs[i];
            if (r == null) return;
            if (_how[i] == 2 && r.forceRenderingOff) r.forceRenderingOff = false;
            else if (_how[i] == 1 && r.shadowCastingMode == ShadowCastingMode.Off) r.shadowCastingMode = _was[i];
            _how[i] = 0;
        }

        //--- the mask's caster -----------------------------------------------------------------------------------
        // Unity draws a light's shadows for a camera - and runs the light's buffers on its shadow mask, which put the rays'
        // shadow in - only when a shadow caster is within that camera's reach of the sun. With the map out of the game's sun shadow
        // only grass, characters and loose things cast: a view with none of them (a scope zoomed onto a bare wall) got no mask, the
        // rays' shadow never went in and the whole picture was lit. So one caster that draws nothing - a triangle of no size, bounds
        // of 20 cm - is kept just in front of each camera the rays shadow, moved there as that camera culls.
        private static GameObject _keep;
        private static MeshRenderer _keepR;
        private static Mesh _keepMesh;
        private static bool _keepTried, _keepSaid;

        // GiRtCamera / GiRtScope, in OnPreCull, the frames they put the rays' shadow in
        internal static void KeepMaskFor(Camera cam)
        {
            if (GiTest.NoSunMaskCaster || !RaysOwnSun || cam == null) { HideKeep(); return; }
            if (_keep == null && !MakeKeep()) return;
            Transform t = cam.transform;
            _keep.transform.position = t.position + t.forward * (cam.nearClipPlane + 0.5f);
            if (!_keepR.enabled) _keepR.enabled = true;
        }

        private static void HideKeep()
        {
            if (_keepR != null && _keepR.enabled) _keepR.enabled = false;
        }

        private static void DropKeep()
        {
            if (_keep != null) Object.Destroy(_keep);
            if (_keepMesh != null) Object.Destroy(_keepMesh);
            _keep = null;
            _keepR = null;
            _keepMesh = null;
            _keepTried = false;
        }

        // Made with the material and layer of a map mesh the switch took out of the game's sun shadow (it cast there: its material
        // has a shadow pass, its layer is one the sun's shadow and the cameras take)
        private static bool MakeKeep()
        {
            if (_keepTried) return false;
            _keepTried = true;
            Renderer from = null;
            for (int i = 0; i < _at && i < _rs.Count && from == null; i++)
            {
                Renderer r = _rs[i];
                if (r == null || _how[i] != 1 || !(r is MeshRenderer)) continue;
                Material m = r.sharedMaterial;
                if (m != null && m.renderQueue < 2450) from = r;
            }
            if (from == null)
            {
                if (!_keepSaid) { _keepSaid = true; Plugin.MyLog.LogWarning("[TraceSix] Ray-traced sun: no map mesh to take a material from for the shadow mask's caster - a view with nothing else casting may show no shadow."); }
                return false;
            }
            _keepMesh = new Mesh { name = "TraceSix Sun Mask Caster", hideFlags = HideFlags.DontSave };
            _keepMesh.vertices = new[] { Vector3.zero, Vector3.zero, Vector3.zero };
            _keepMesh.SetTriangles(new[] { 0, 1, 2 }, 0, false);
            _keepMesh.bounds = new Bounds(Vector3.zero, Vector3.one * 0.2f);
            _keep = new GameObject("TraceSix Sun Mask Caster") { hideFlags = HideFlags.DontSave, layer = from.gameObject.layer };
            _keep.AddComponent<MeshFilter>().sharedMesh = _keepMesh;
            _keepR = _keep.AddComponent<MeshRenderer>();
            _keepR.sharedMaterial = from.sharedMaterial;
            _keepR.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            _keepR.receiveShadows = false;
            _keepR.allowOcclusionWhenDynamic = false;
            _keepR.lightProbeUsage = LightProbeUsage.Off;
            _keepR.reflectionProbeUsage = ReflectionProbeUsage.Off;
            _keepR.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            if (!_keepSaid)
            {
                _keepSaid = true;
                Plugin.LogDetail("[TraceSix] Ray-traced sun: a caster that draws nothing is kept in front of each ray-shadowed camera (layer "
                    + from.gameObject.layer + ", '" + from.sharedMaterial.name + "'), so Unity always makes the shadow mask the rays' shadow goes into.");
            }
            return true;
        }

        // (Log Surface Ahead) what the switch did with a renderer
        internal static string Status(Renderer r)
        {
            if (r == null) return "";
            int id = r.GetInstanceID();
            if (!_index.TryGetValue(id, out int i)) return _listed ? "not in the ray-traced sun's list (its game shadow is left alone)" : "the ray-traced sun's list not made yet";
            string what = _how[i] == 2 ? "not drawn (a shadow-only stand-in)" : _how[i] == 1 ? "drawn without a shadow" : "nothing done (it cast none when switched)";
            return "in the ray-traced sun's list, " + (i < _at ? "taken out: " + what : "not taken out now (the game's shadows are back)");
        }

        private static IEnumerator List(int gen)
        {
            float t0 = Time.realtimeSinceStartup;
            var placed = new HashSet<int>();
            var taken = new HashSet<int>();
            int inScene = 0, lower = 0, proxies = 0, standIns = 0;
            // the meshes in the ray-traced scene
            VoxelScene.EachNear((mesh, l2w, src, glass, fixture, door, r, glow, strip) =>
            {
                if (r == null) return;
                int id = r.GetInstanceID();
                placed.Add(id);
                if (r.shadowCastingMode == ShadowCastingMode.Off || taken.Contains(id)) return;
                taken.Add(id);
                _rs.Add(r);
                inScene++;
            });
            _inScene = _rs.Count;
            yield return null;
            if (gen != _gen) yield break;
            // their lower levels of detail
#if SPT41
            int n = 0;
#else
            var share = new FrameShare();
#endif
            foreach (LODGroup g in GiUnity.FindAll<LODGroup>())
            {
#if SPT41
                if (++n % 1000 == 0) { yield return null; if (gen != _gen) yield break; }
#else
                if (share.Used) { yield return null; share.Next(); if (gen != _gen) yield break; }
#endif
                if (g == null || !g.gameObject.scene.IsValid()) continue;
                LOD[] lods = g.GetLODs();
                if (lods.Length < 2 || lods[0].renderers == null) continue;
                bool seen = false;
                foreach (Renderer r in lods[0].renderers)
                    if (r != null && placed.Contains(r.GetInstanceID())) { seen = true; break; }
                if (!seen) continue;
                for (int l = 1; l < lods.Length; l++)
                {
                    if (lods[l].renderers == null) continue;
                    foreach (Renderer r in lods[l].renderers)
                    {
                        if (r == null || r.shadowCastingMode == ShadowCastingMode.Off || !taken.Add(r.GetInstanceID())) continue;
                        _rs.Add(r);
                        lower++;
                    }
                }
            }
            // the far-view stand-ins, and the game's shadow-only stand-ins on the world's layers and the collision layers
            // whose drawn meshes the rays take (Shadows_Toyota_LOD0, bunker_wall_shadow) - not a player's: in first person your
            // body and gear cast through shadow-only renderers
            foreach (MeshRenderer r in GiUnity.FindAll<MeshRenderer>())
            {
#if SPT41
                if (++n % 4000 == 0) { yield return null; if (gen != _gen) yield break; }
#else
                if (share.Used) { yield return null; share.Next(); if (gen != _gen) yield break; }
#endif
                if (r == null || !r.gameObject.scene.IsValid() || r.shadowCastingMode == ShadowCastingMode.Off) continue;
                int id = r.GetInstanceID();
                if (taken.Contains(id)) continue;
                bool standIn = VoxelScene.IsStandIn(id);
                bool proxy = !standIn && r.shadowCastingMode == ShadowCastingMode.ShadowsOnly
                             && (VoxelScene.IsWorldLayer(r.gameObject.layer) || VoxelScene.IsDrawnOnlyLayer(r.gameObject.layer))
                             && r.GetComponentInParent<EFT.Player>() == null;
                if (!standIn && !proxy) continue;
                taken.Add(id);
                _rs.Add(r);
                if (standIn) standIns++; else proxies++;
            }
            for (int i = _was.Count; i < _rs.Count; i++) { _was.Add(ShadowCastingMode.On); _how.Add(0); }
            _index.Clear();
            for (int i = 0; i < _rs.Count; i++) if (_rs[i] != null) _index[_rs[i].GetInstanceID()] = i;
            _listed = true;
            _listing = null;
            if (!_saidList)
            {
                _saidList = true;
                Plugin.LogDetail("[TraceSix] Ray-traced sun: " + _rs.Count + " meshes to take out of the game's sun shadow - "
                    + inScene + " in the ray-traced scene, " + lower + " lower levels of detail of them, " + proxies + " shadow-only stand-ins, "
                    + standIns + " far-view stand-ins (listed in "
                    + ((Time.realtimeSinceStartup - t0) * 1000f).ToString("F0") + " ms of wall time).");
            }
        }
    }

    // On the scope's camera: GiSunWorld gives the game its shadows back while the scope renders.
    internal class GiScopeStamp : GiCameraPass
    {
        private void OnPreCull() => GiSunWorld.ScopeRendered();
    }
}
