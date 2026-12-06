using System.Collections.Generic;
using FistVR;
using JerryGloves;
using UnityEngine;

namespace GT3PoseKit
{
    // Retention reload: with H3VR's mag palming on, grabbing a second magazine with the hand that already holds one
    // stacks the two (FVRFireArmMagazine m_magChild / m_magParent). While the held magazine has a palmed partner,
    // the hand blends into the magazine's "Retain" pose. GlovesTan3 has no slot for this, so the blend is written
    // into the magazine's Idle / Fore poses for that side and restored when the partner is gone.
    //
    // Insert (two-stage magazine pose), with the 6FingerReload mod: H3VR loads a magazine the instant it touches the
    // magwell, so there is no insertion to pose. 6FingerReload instead puts the magazine "on rails" in the magwell
    // (SixFingerReload.acceptedRailedMag) and slides its visual (Viz) along the magwell as you push, while the real
    // magazine stays at your hand. While on rails the hand blends from Idle (gripping) into the magazine's "Insert"
    // pose (e.g. palm flat on the base), and the hand is latched to the sliding visual so it rides the bottom of
    // the magazine into the gun instead of floating where the magazine really is.
    //
    // The same Insert pose works with the Smooth Manual Mag Insertion mod (motomo.smmi). It also stops the instant
    // load, but instead of a visual it slides the held magazine itself along the magwell, following your hand, while
    // a SmoothMags.MagSlider component is on the magazine. At the snap depth it calls FVRFireArmMagazine.Load, which
    // takes the magazine out of the hand, and removes the component (as does pulling the magazine back out).
    // GlovesTan3 draws the posed hand on the magazine, so the hand already rides it in and needs no latch. While the
    // slider is on the magazine the hand blends into Insert, and when it loads the hand stays on it in the seat hold.
    public partial class PoseKitPlugin
    {
        const float RetainBlendTime = 0.1f;
        BepInEx.Configuration.ConfigEntry<bool> _latchInsert;
        BepInEx.Configuration.ConfigEntry<float> _insertBlend;
        BepInEx.Configuration.ConfigEntry<bool> _insertWhilePalming;
        static System.Reflection.FieldInfo _sfrRailed;   // NGA.SixFingerReload.acceptedRailedMag (static), when installed
        static bool _sfrLooked;
        static System.Type _smmiSlider;                  // SmoothMags.MagSlider (component), when installed
        static bool _smmiLooked;

        void BindInsertConfig()
        {
            _latchInsert = Config.Bind("Magazine", "LatchHandWhenInserting", true, "With 6FingerReload: while a posed magazine is being pushed into the magwell, the hand follows the magazine into the gun (instead of staying where the magazine really is, at your controller). With 6FingerReload or Smooth Manual Mag Insertion: once a magazine you pushed in seats, the hand stays on it in the Inserting pose until you let go of the grip or move your hand away. (With Smooth Manual Mag Insertion the hand always follows the magazine in, because that mod moves the magazine itself.)");
            _insertBlend = Config.Bind("Magazine", "InsertBlendTime", 0.25f, "Seconds the hand takes to change between the holding pose and the Inserting pose as a magazine goes into (or comes back out of) the magwell. 0 = instant.");
            _insertWhilePalming = Config.Bind("Magazine", "InsertWhilePalming", false, "Use the Inserting pose even while you're palming a second magazine. Off: while palming, the hand keeps its palming (Retention) or holding pose as you push the magazine in, so it doesn't let go of the palmed one.");
        }

        // The magazine 6FingerReload has on rails in a magwell right now, if that mod is installed.
        static FVRFireArmMagazine RailedMag()
        {
            if (!_sfrLooked)
            {
                _sfrLooked = true;
                var t = HarmonyLib.AccessTools.TypeByName("NGA.SixFingerReload");
                _sfrRailed = t != null ? HarmonyLib.AccessTools.Field(t, "acceptedRailedMag") : null;
            }
            if (_sfrRailed == null) return null;
            try { return _sfrRailed.GetValue(null) as FVRFireArmMagazine; } catch { return null; }
        }

        // After a magazine you pushed in seats, the hand that pushed it stays on it in the Insert pose (RE4-style)
        // until you let go of the grip, grab something, move the hand away, or the magazine comes out.
        class SeatHold { public Injected e; public FVRFireArmMagazine mag; public bool left; }
        readonly Dictionary<bool, SeatHold> _seatHold = new Dictionary<bool, SeatHold>();
        const float SeatHoldReach = 0.15f;  // metres the controller may move from the shown wrist before the hand lets go

        bool SeatHolding(Injected e, bool left)
        {
            SeatHold h;
            return _seatHold.TryGetValue(left, out h) && h != null && h.e == e;
        }

        void UpdateSeatHolds(FVRViveHand[] hands)
        {
            foreach (var left in new[] { true, false })
            {
                SeatHold h;
                if (!_seatHold.TryGetValue(left, out h) || h == null) continue;
                var hand = hands[left ? 0 : 1];
                bool keep = hand != null && h.mag != null && h.mag.FireArm != null && h.e.hpi != null
                            && hand.CurrentInteractable == null
                            && (hand.Input.GripPressed || hand.Input.IsGrabbing)
                            && WristNear(h, hand);
                if (!keep) _seatHold.Remove(left);
            }
        }

        // The controller is still near where the glove is shown (its wrist joint on the magazine).
        bool WristNear(SeatHold h, FVRViveHand hand)
        {
            var pose = GetSlot(h.e.hpi, "Idle" + (h.left ? "L" : "R"));
            if (pose == null || pose.Fingers == null || pose.Fingers.Length == 0 || pose.Fingers[0] == null) return false;
            return Vector3.Distance(hand.transform.position, pose.Fingers[0].transform.position) < SeatHoldReach;
        }

        // The glove to show on the seated magazine, posed as its Insert pose (world space), or null.
        internal HandPose SeatHoldPose(bool left)
        {
            SeatHold h;
            if (!_seatHold.TryGetValue(left, out h) || h == null || h.e.hpi == null) return null;
            return GetSlot(h.e.hpi, "Idle" + (left ? "L" : "R"));   // holds the Insert pose while the hold lasts
        }

        // GlovesTan3 finds the pose for a foregrip by searching the whole gun (GetComponentInChildren), and that search
        // also reaches a loaded magazine. On a gun with no poses of its own, grabbing the foregrip put the hand on the
        // loaded magazine's poses, and ejecting the magazine took the hand with it. The search skips inactive objects,
        // so a seated magazine's poses are switched off, except while the seat hold shows the hand on it.
        // MagPoseShowPatch switches them back on the moment the magazine comes out.
        void ShowSeatedMagPoses(Injected e, FVRFireArmMagazine mag)
        {
            bool show = mag.FireArm == null || SeatHolding(e, true) || SeatHolding(e, false);
            if (e.hpi.gameObject.activeSelf != show) e.hpi.gameObject.SetActive(show);
        }

        internal static void ShowMagPoses(FVRFireArmMagazine mag)
        {
            if (mag == null) return;
            var t = HpiParent(mag);
            for (int i = 0; i < t.childCount; i++)
            {
                var c = t.GetChild(i);
                if (c.name == InjectedName && !c.gameObject.activeSelf && c.GetComponent<HandPoseItem>() != null) c.gameObject.SetActive(true);
            }
        }

        static bool IsRailed(FVRFireArmMagazine mag)
        {
            return mag != null && mag.FireArm == null && mag.IsNonPhysForLoad && RailedMag() == mag;
        }

        // Smooth Manual Mag Insertion's slider component type, if that mod is installed. Looked up once, quietly
        // (no "type not found" warning in the log when the mod isn't there).
        static System.Type SmoothSliderType()
        {
            if (!_smmiLooked)
            {
                _smmiLooked = true;
                foreach (var a in System.AppDomain.CurrentDomain.GetAssemblies())
                {
                    System.Type t = null;
                    try { t = a.GetType("SmoothMags.MagSlider", false); } catch { }
                    if (t != null && typeof(Component).IsAssignableFrom(t)) { _smmiSlider = t; break; }
                }
            }
            return _smmiSlider;
        }

        // Smooth Manual Mag Insertion is sliding this (not yet loaded) magazine into a magwell right now.
        static bool IsSmoothSliding(FVRFireArmMagazine mag)
        {
            var t = SmoothSliderType();
            if (t == null || mag == null || mag.FireArm != null) return false;
            try
            {
                var c = mag.GetComponent(t) as Behaviour;
                return c != null && c.enabled;
            }
            catch { return false; }
        }

        class RetainWatch
        {
            public FVRFireArmMagazine mag;
            public float weight;
            public float insert;  // Insert pose weight
            public bool left;
            public bool latched;                        // hand pose point following the sliding visual
            public bool wasInserting;                   // held while being pushed in last frame (to see it seat)
            public Vector3 hpiPos; public Quaternion hpiRot = Quaternion.identity;   // its own local pose
            public Vector3 vizPos; public Quaternion vizRot = Quaternion.identity;   // the visual's resting local pose
        }

        readonly Dictionary<int, RetainWatch> _retainWatch = new Dictionary<int, RetainWatch>();
        float _retainWatchCleanup;

        static bool HasPalmedPartner(FVRFireArmMagazine mag)
        {
            return mag != null && (mag.GetMagChild() != null || mag.GetMagParent() != null);
        }

        void UpdateRetention()
        {
            var mm = GM.CurrentMovementManager;
            if (mm == null || mm.Hands == null || mm.Hands.Length < 2) return;
            UpdateSeatHolds(mm.Hands);

            foreach (var e in _injected)
            {
                if (e.target != "mag" || e.hpi == null || e.parent == null || e.set == null || e.set.magazine == null) continue;
                int key = e.hpi.GetInstanceID();
                RetainWatch w;
                if (!_retainWatch.TryGetValue(key, out w))
                {
                    var m = e.parent.GetComponentInParent<FVRFireArmMagazine>();
                    if (m == null) continue;
                    w = new RetainWatch { mag = m };
                    _retainWatch[key] = w;
                }
                var mag = w.mag;
                if (mag == null) continue;

                bool held = mag.IsHeld && mag.m_hand != null;
                bool left = held && mag.m_hand == mm.Hands[0]; // GlovesTan3's glove-to-hand mapping
                string side = left ? "L" : "R";

                // While the VR editor has this magazine's Retention slot selected, hold the pose so you can see it.
                bool preview = held && _vrPanel != null && _vrPanel.activeInHierarchy && _vrTarget == "mag"
                               && _vrSlot == "Retain" + side && _vrSet != null && SetKey(_vrSet) == SetKey(e.set);

                bool palming = HasPalmedPartner(mag);
                bool want = held && (preview || palming)
                            && FindPose(MagPoses(e.set.magazine, e.magId), "Retain" + side) != null;

                // Insert: by distance to the magwell (or held fully while the VR editor shows the Insert slot).
                bool insertPreview = held && _vrPanel != null && _vrPanel.activeInHierarchy && _vrTarget == "mag"
                                     && _vrSlot == "Insert" + side && _vrSet != null && SetKey(_vrSet) == SetKey(e.set);
                bool railed = IsRailed(mag);                       // 6FingerReload: its visual slides in
                bool sliding = held && IsSmoothSliding(mag);       // Smooth Manual Mag Insertion: the magazine slides in
                // While palming a second magazine, keep the palming/holding pose (unless InsertWhilePalming): the Insert
                // pose would let go of the palmed one. H3VR then hands you the palmed one when this one loads, so
                // there's no seat hold either.
                bool inserting = (railed || sliding) && (!palming || _insertWhilePalming.Value);
                // Just seated after you pushed it in: keep that hand on it in the Insert pose.
                string pushSide = w.left ? "L" : "R";
                if (w.wasInserting && !held && mag.FireArm != null && _latchInsert.Value
                    && FindPose(MagPoses(e.set.magazine, e.magId), "Insert" + pushSide) != null)
                    _seatHold[w.left] = new SeatHold { e = e, mag = mag, left = w.left };
                w.wasInserting = inserting && held;
                bool seatHold = SeatHolding(e, w.left);
                ShowSeatedMagPoses(e, mag);

                float insertWant = 0f;
                if (held && FindPose(MagPoses(e.set.magazine, e.magId), "Insert" + side) != null)
                    insertWant = insertPreview || (inserting && !preview) ? 1f : 0f;
                // Seated: hold the Insert pose. If it seated before the blend finished, the blend carries on (no snap).
                if (seatHold) insertWant = 1f;
                // Only 6FingerReload needs the latch: Smooth Manual Mag Insertion moves the magazine (and so the hand) itself.
                UpdateLatch(e, w, mag, railed && held && _latchInsert.Value);

                // Hand changed while blended: put the old side back first.
                if ((w.weight > 0f || w.insert > 0f) && held && w.left != left) { ApplyRetainBlend(e, w.left, 0f, 0f); w.weight = 0f; w.insert = 0f; }
                if (held) w.left = left;

                float before = w.weight, beforeIns = w.insert;
                w.weight = preview ? 1f : Mathf.MoveTowards(w.weight, want ? 1f : 0f, Time.deltaTime / RetainBlendTime);
                // Blends over InsertBlendTime (eased by the SmoothStep below).
                float insertBlend = _insertBlend.Value;
                w.insert = insertPreview ? 1f
                         : insertBlend <= 0f ? insertWant
                         : Mathf.MoveTowards(w.insert, insertWant, Time.deltaTime / insertBlend);
                // Write while blending, and once more on reaching 0 so the saved poses are restored exactly.
                if (w.weight > 0f || before > 0f || w.insert > 0f || beforeIns > 0f)
                    ApplyRetainBlend(e, w.left, Mathf.SmoothStep(0f, 1f, w.weight), Mathf.SmoothStep(0f, 1f, w.insert));
            }

            if (Time.time > _retainWatchCleanup)
            {
                _retainWatchCleanup = Time.time + 5f;
                var dead = new List<int>();
                foreach (var kv in _retainWatch) if (kv.Value.mag == null) dead.Add(kv.Key);
                foreach (var k in dead) _retainWatch.Remove(k);
            }
        }

        internal static PalmedMag FindPalmed(MagazinePoses m, string side)
        {
            return m != null ? FindPalmed(m.palmed, side) : null;
        }

        internal static PalmedMag FindPalmed(PalmedMag[] list, string side)
        {
            if (list != null) foreach (var p in list) if (p != null && p.side == side) return p;
            return null;
        }

        // The saved palmed-magazine placement for a held magazine, or null to leave H3VR's own.
        internal PalmedMag PalmedFor(FVRFireArmMagazine held)
        {
            var mm = GM.CurrentMovementManager;
            if (held == null || held.m_hand == null || mm == null || mm.Hands == null || mm.Hands.Length < 2) return null;
            string side = held.m_hand == mm.Hands[0] ? "L" : "R";
            var set = FindMagazineSet(held);
            return set != null ? FindPalmedFor(set.magazine, MagItemId(held), side) : null;
        }

        // While the magazine is on rails, keep the hand pose point at the same place on the sliding visual as it has
        // on the magazine at rest; put it back afterwards. GlovesTan3 draws the posed hand at that point.
        void UpdateLatch(Injected e, RetainWatch w, FVRFireArmMagazine mag, bool want)
        {
            var hpi = e.hpi != null ? e.hpi.transform : null;
            var viz = mag.Viz;
            if (hpi == null || viz == null || viz == mag.transform || viz.parent == null) want = false;
            if (!want)
            {
                if (w.latched && hpi != null) { hpi.localPosition = w.hpiPos; hpi.localRotation = w.hpiRot; }
                w.latched = false;
                // Remember where the visual sits normally (relative to its parent), to know how far it has slid.
                if (viz != null && viz != mag.transform && !mag.IsNonPhysForLoad) { w.vizPos = viz.localPosition; w.vizRot = viz.localRotation; }
                return;
            }
            if (!w.latched) { w.hpiPos = hpi.localPosition; w.hpiRot = hpi.localRotation; w.latched = true; }
            // The pose point's place relative to the resting visual, in the parent's space...
            var vp = viz.parent;
            var inv = Quaternion.Inverse(w.vizRot);
            var hpiInParent = HpiInVizParent(hpi, vp, w);
            var relRot = inv * hpiInParent.Value;
            var relPos = inv * (hpiInParent.Key - w.vizPos);
            // ...applied to where the visual is now.
            hpi.position = viz.position + viz.rotation * Vector3.Scale(relPos, vp.lossyScale);
            hpi.rotation = viz.rotation * relRot;
        }

        // The pose point's resting pose expressed in the visual's parent space.
        static KeyValuePair<Vector3, Quaternion> HpiInVizParent(Transform hpi, Transform vizParent, RetainWatch w)
        {
            var parent = hpi.parent;
            if (parent == null || parent == vizParent) return new KeyValuePair<Vector3, Quaternion>(w.hpiPos, w.hpiRot);
            var worldPos = parent.TransformPoint(w.hpiPos);
            var worldRot = parent.rotation * w.hpiRot;
            return new KeyValuePair<Vector3, Quaternion>(vizParent.InverseTransformPoint(worldPos), Quaternion.Inverse(vizParent.rotation) * worldRot);
        }

        // Blend this side's magazine poses toward Retain, then Insert, by weight (0, 0 restores the saved poses exactly).
        void ApplyRetainBlend(Injected e, bool left, float weight, float insert)
        {
            string side = left ? "L" : "R";
            var data = MagPoses(e.set.magazine, e.magId);
            var rp = FindPose(data, "Retain" + side);
            var ip = FindPose(data, "Insert" + side);
            if (rp == null) weight = 0f;
            if (ip == null) insert = 0f;
            if (rp == null && ip == null) return;
            foreach (var kind in new[] { "Idle", "Fore" })
            {
                var hp = GetSlot(e.hpi, kind + side);
                var pd = FindPose(data, kind + side) ?? FindPose(data, "Idle" + side);
                if (hp == null || hp.Fingers == null || pd == null) continue;
                int n = Mathf.Min(hp.Fingers.Length, pd.joints.Length);
                if (rp != null) n = Mathf.Min(n, rp.joints.Length);
                if (ip != null) n = Mathf.Min(n, ip.joints.Length);
                for (int i = 0; i < n; i++)
                {
                    if (hp.Fingers[i] == null) continue;
                    var t = hp.Fingers[i].transform;
                    var pos = pd.joints[i].Pos; var rot = pd.joints[i].Rot;
                    if (rp != null && weight > 0f) { pos = Vector3.Lerp(pos, rp.joints[i].Pos, weight); rot = Quaternion.Slerp(rot, rp.joints[i].Rot, weight); }
                    if (ip != null && insert > 0f) { pos = Vector3.Lerp(pos, ip.joints[i].Pos, insert); rot = Quaternion.Slerp(rot, ip.joints[i].Rot, insert); }
                    t.localPosition = pos;
                    t.localRotation = rot;
                }
            }
        }
    }

    // H3VR places a palmed magazine in FVRFireArmMagazine.FVRFixedUpdate by pivot-locking it beside the held one
    // (same rotation), then FVRPhysicalObject.FU moves it there. Just before FU runs, swap in the saved placement.
    [HarmonyLib.HarmonyPatch(typeof(FVRPhysicalObject), "FU")]
    static class PalmedMagPatch
    {
        public static PoseKitPlugin Plugin;

        static void Prefix(FVRPhysicalObject __instance)
        {
            var mag = __instance as FVRFireArmMagazine;
            if (mag == null || Plugin == null || !mag.IsPivotLocked) return;
            var held = mag.GetMagParent();
            if (held == null || !held.IsHeld) return;
            var pm = Plugin.PalmedFor(held);
            if (pm == null) return;
            var hr = held.transform.rotation;
            mag.PivotLockPos = mag.PivotLockPos + hr * pm.Pos;
            mag.PivotLockRot = hr * Quaternion.Euler(pm.Euler);
        }
    }

    // A magazine's poses are switched off while it's seated (see ShowSeatedMagPoses). Switch them back on as it
    // comes out, before a hand that pulls it out with the magazine release is given it in the same moment.
    [HarmonyLib.HarmonyPatch]
    static class MagPoseShowPatch
    {
        static IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            foreach (var name in new[] { "Release", "ReleaseFromSecondarySlot", "ReleaseFromAttachableFireArm" })
            {
                var m = HarmonyLib.AccessTools.Method(typeof(FVRFireArmMagazine), name);
                if (m != null) yield return m;
            }
        }

        static void Postfix(FVRFireArmMagazine __instance)
        {
            PoseKitPlugin.ShowMagPoses(__instance);
        }
    }
}
