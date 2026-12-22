// TraceSix - global illumination for Single Player Tarkov
// Copyright (C) 2026 matsix
//
// This program is free software: you can redistribute it and/or modify it under the terms of the GNU General Public
// License version 3 as published by the Free Software Foundation. It is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
// See LICENSE.txt for the full license, or <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT.Visual;
using UnityEngine;

namespace TraceSix.Source
{
    // What you hold and your arms, as pieces that each move as one: the held item's box, and each arm's hand, forearm and
    // upper arm (its bones). A light history that follows only the camera finds another part of the gun where this part was -
    // the gun moves with the view - and drags its light over it, so the histories take a point on a piece back by the piece's
    // own motion: "Steady Indirect Light" (GiCamera, SteadyLight) all of them, the ray-traced ones the item's (GiRtDynamic.SetHandsMotion).
    internal static class GiHeld
    {
        public static bool On = true;
        public const int Arms = 6, Pieces = 1 + Arms;    // 0: the held item; then left, right: hand, forearm, upper arm
        public static float ItemMargin = 0.02f;          // m round the item's parts
        public static float HandRadius = 0.085f, ForearmRadius = 0.08f, UpperArmRadius = 0.11f;   // m round the bones
        public static float RelistSeconds = 2f;          // the item's parts and the arms' bones looked up again this often
        private const float PartMost = 2f;               // m: a bigger renderer under the item isn't a part of it (a laser, a flash)

        internal static readonly bool[] Has = new bool[Pieces];
        internal static readonly Matrix4x4[] Now = new Matrix4x4[Pieces];          // each piece's place (rotation + position)
        internal static readonly int[] Id = new int[Pieces];                       // which transform it goes by: another one, another piece
        internal static readonly Vector4[] ArmA = new Vector4[Arms], ArmB = new Vector4[Arms];   // each arm piece: end + radius, end
        internal static Vector3 BoxCentre, BoxHalf;      // the item's box, in Now[0]'s space (margin included)
        internal static Vector3 NearCentre;              // a sphere round all of it
        internal static float NearRadius;

        private static int _frame = -1;
        private static float _listedAt = -100f;
        private static EFT.Player _player;
        private static Transform _held, _anchor;
        private static readonly Transform[] _bones = new Transform[8];             // left, right: upper arm, forearm, palm, middle finger's root
        private static readonly string[] BoneNames =
        {
            "Base HumanLUpperarm", "Base HumanLForearm1", "Base HumanLPalm", "Base HumanLDigit31",
            "Base HumanRUpperarm", "Base HumanRForearm1", "Base HumanRPalm", "Base HumanRDigit31",
        };
        private static readonly List<MeshRenderer> _parts = new List<MeshRenderer>();

        // What your own character holds (its HandsController's object), or null
        internal static Transform Item { get { Look(); return _held; } }

        // Where the pieces are this frame (looked up once a frame); false: none.
        internal static bool Look()
        {
            if (_frame == Time.frameCount) return NearRadius > 0f;
            _frame = Time.frameCount;
            NearRadius = 0f;
            for (int k = 0; k < Pieces; k++) Has[k] = false;
            EFT.Player player = On && Singleton<EFT.GameWorld>.Instantiated ? Singleton<EFT.GameWorld>.Instance.MainPlayer : null;
            if (player == null) { Reset(); return false; }
            Transform held = null;
            try { GameObject g = player.HandsController != null ? player.HandsController.ControllerGameObject : null; if (g != null) held = g.transform; }
            catch (Exception) { }   // (hands being changed)
            if (held == ((Component)player).transform) held = null;
            if (player != _player || held != _held || Time.unscaledTime - _listedAt > RelistSeconds)
            {
                _player = player;
                _held = held;
                _listedAt = Time.unscaledTime;
                ListItem();
                ListBones();
            }

            Bounds all = default;
            bool any = false;
            if (_anchor != null && _anchor.gameObject.activeInHierarchy)
            {
                Set(0, _anchor);
                for (int c = 0; c < 8; c++) Add(ref all, ref any, Now[0].MultiplyPoint3x4(BoxCentre + Vector3.Scale(BoxHalf, Corner(c))), 0f);
            }
            for (int side = 0; side < 2; side++)
            {
                Transform upper = _bones[4 * side], fore = _bones[4 * side + 1], palm = _bones[4 * side + 2], finger = _bones[4 * side + 3];
                if (upper == null || fore == null || palm == null) continue;
                Vector3 elbow = fore.position, wrist = palm.position, knuckle = finger != null ? finger.position : wrist;
                Arm(3 * side, palm, wrist, knuckle + 0.5f * (knuckle - wrist), HandRadius, ref all, ref any);
                Arm(3 * side + 1, fore, elbow, wrist, ForearmRadius, ref all, ref any);
                Arm(3 * side + 2, upper, upper.position, elbow, UpperArmRadius, ref all, ref any);
            }
            NearCentre = all.center;
            NearRadius = any ? all.extents.magnitude : 0f;
            return any;
        }

        internal static void Reset()
        {
            _player = null;
            _held = _anchor = null;
            _listedAt = -100f;
            NearRadius = 0f;
            Array.Clear(_bones, 0, _bones.Length);
            _parts.Clear();
        }

        // The item's rigid parts: the biggest is what it goes by (kept while it is there), and the box round all of them.
        private static void ListItem()
        {
            _parts.Clear();
            if (_held != null) _held.GetComponentsInChildren(false, _parts);
            float biggest = 0f;
            Transform big = null;
            bool kept = false;
            for (int k = _parts.Count - 1; k >= 0; k--)
            {
                MeshRenderer r = _parts[k];
                MeshFilter f = r.GetComponent<MeshFilter>();
                if (!r.enabled || f == null || f.sharedMesh == null || r.bounds.size.magnitude > PartMost) { _parts.RemoveAt(k); continue; }
                if (r.transform == _anchor) kept = true;
                Vector3 s = Vector3.Scale(f.sharedMesh.bounds.size, r.transform.lossyScale);
                float size = Mathf.Abs(s.x * s.y * s.z);
                if (size > biggest) { biggest = size; big = r.transform; }
            }
            if (!kept) _anchor = big;
            if (_anchor == null) return;
            Matrix4x4 toAnchor = Matrix4x4.TRS(_anchor.position, _anchor.rotation, Vector3.one).inverse;
            Bounds box = default;
            bool any = false;
            foreach (MeshRenderer r in _parts)
            {
                Bounds b = r.GetComponent<MeshFilter>().sharedMesh.bounds;
                Matrix4x4 m = toAnchor * r.localToWorldMatrix;
                for (int c = 0; c < 8; c++) Add(ref box, ref any, m.MultiplyPoint3x4(b.center + Vector3.Scale(b.extents, Corner(c))), 0f);
            }
            BoxCentre = box.center;
            BoxHalf = box.extents + Vector3.one * ItemMargin;
            _parts.Clear();
        }

        // The arms' bones, from the arms drawn in first person (the character's Hands skin).
        private static void ListBones()
        {
            Array.Clear(_bones, 0, _bones.Length);
            EFT.PlayerBody body = _player.PlayerBody;
            if (body == null || !body.BodySkins.TryGetValue(EFT.EBodyModelPart.Hands, out LoddedSkin skin) || skin == null) return;
            foreach (Renderer r in skin.GetRenderers())
            {
                if (!(r is SkinnedMeshRenderer s)) continue;
                foreach (Transform bone in s.bones)
                {
                    if (bone == null) continue;
                    int k = Array.IndexOf(BoneNames, bone.name);
                    if (k >= 0) _bones[k] = bone;
                }
            }
            // (a bone the arms' mesh has no weight on: its place in the skeleton)
            for (int side = 0; side < 2; side++)
            {
                if (_bones[4 * side + 1] == null && _bones[4 * side + 2] != null) _bones[4 * side + 1] = Above(_bones[4 * side + 2], BoneNames[4 * side + 1]);
                if (_bones[4 * side] == null && _bones[4 * side + 1] != null) _bones[4 * side] = Above(_bones[4 * side + 1], BoneNames[4 * side]);
            }
        }

        private static Transform Above(Transform t, string name)
        {
            for (t = t.parent; t != null; t = t.parent) if (t.name == name) return t;
            return null;
        }

        private static void Set(int piece, Transform by)
        {
            Has[piece] = true;
            Now[piece] = Matrix4x4.TRS(by.position, by.rotation, Vector3.one);
            Id[piece] = by.GetInstanceID();
        }

        private static void Arm(int k, Transform by, Vector3 a, Vector3 b, float radius, ref Bounds all, ref bool any)
        {
            Set(1 + k, by);
            ArmA[k] = new Vector4(a.x, a.y, a.z, radius);
            ArmB[k] = b;
            Add(ref all, ref any, a, radius);
            Add(ref all, ref any, b, radius);
        }

        private static Vector3 Corner(int c) => new Vector3((c & 1) * 2 - 1, (c & 2) - 1, (c >> 2) * 2 - 1);

        private static void Add(ref Bounds all, ref bool any, Vector3 at, float radius)
        {
            var b = new Bounds(at, Vector3.one * (2f * radius));
            if (any) all.Encapsulate(b); else { all = b; any = true; }
        }

        // --- one history's own last frame of the pieces (an eye's: it may be drawn every other frame only) ---------------
        internal sealed class Kept
        {
            public static float TurnKept = 20f;      // degrees: the frames a piece turns this far in are all it keeps (its light turns with it)
            public static float FewestFrames = 4f;

            private readonly Matrix4x4[] _was = new Matrix4x4[Pieces];
            private readonly int[] _id = new int[Pieces];   // (0: it wasn't there)
            private readonly Vector4[] _arms = new Vector4[2 * Arms], _move = new Vector4[3 * Pieces], _box = new Vector4[4];
            private static readonly int IdNear = Shader.PropertyToID("_GiHeldNear"), IdBox = Shader.PropertyToID("_GiHeldBox"),
                IdArms = Shader.PropertyToID("_GiHeldArms"), IdMove = Shader.PropertyToID("_GiHeldMove"), IdFrames = Shader.PropertyToID("_GiHeldFrames");
            private readonly float[] _frames = new float[Pieces];

            // For SteadyLight, in cb: the pieces, where each was when this history was last written, and how many frames each
            // keeps (frames at most; 1 for a piece that wasn't there then). kept: the history has a last frame.
            internal void Send(UnityEngine.Rendering.CommandBuffer cb, bool kept, float frames)
            {
                bool any = Look();
                cb.SetGlobalVector(IdNear, new Vector4(NearCentre.x, NearCentre.y, NearCentre.z, any ? NearRadius : -1f));
                for (int k = 0; k < Pieces; k++)
                {
                    _frames[k] = 0f;   // (none)
                    int was = _id[k];
                    _id[k] = any && Has[k] ? Id[k] : 0;
                    if (_id[k] == 0) continue;
                    bool same = kept && was == _id[k];
                    Matrix4x4 back = same ? _was[k] * Now[k].inverse : Matrix4x4.identity;
                    for (int row = 0; row < 3; row++) _move[3 * k + row] = back.GetRow(row);
                    _frames[k] = same ? Mathf.Clamp(TurnKept / Mathf.Max(Quaternion.Angle(_was[k].rotation, Now[k].rotation), 0.01f), Mathf.Min(FewestFrames, frames), frames) : 1f;
                    _was[k] = Now[k];
                }
                if (!any) return;
                Matrix4x4 toItem = Now[0].inverse;
                for (int row = 0; row < 3; row++)
                {
                    Vector4 r = Has[0] ? toItem.GetRow(row) : Vector4.zero;
                    r.w -= BoxCentre[row];
                    _box[row] = r;
                }
                _box[3] = BoxHalf;
                for (int k = 0; k < Arms; k++) { _arms[2 * k] = ArmA[k]; _arms[2 * k + 1] = ArmB[k]; }
                cb.SetGlobalVectorArray(IdBox, _box);
                cb.SetGlobalVectorArray(IdArms, _arms);
                cb.SetGlobalVectorArray(IdMove, _move);
                cb.SetGlobalFloatArray(IdFrames, _frames);
            }
        }
    }
}
