using System;
using System.Runtime.CompilerServices;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    // The offhand owns a local sampler, never a second action on the pawn's animation host.
    // In particular, sampling a frame must not dispatch hits, claim the body or advance a combo.
    internal static class RimKataMiliraMotion
    {
        private sealed class Swing
        {
            internal ThingWithComps weapon;
            internal ThingComp animator;
            internal object sampler, profile, clip, trail, snapshot;
            internal int start, lastTick;
            internal float duration, length, sampledAt, phase, rate;
            internal Rot4 facing;
            internal bool mirror, moving, failed, skipHand, skipTrail;
            internal Matrix4x4 image, flipped;
            internal Vector3 grip;
            internal Material hand;
            internal Color handColor;
        }

        private static readonly ConditionalWeakTable<Pawn, Swing> Swings = new();
        private static RimKataMiliraMotionApi api;

        internal static bool Bind()
        {
            try
            {
                api = new RimKataMiliraMotionApi();
                return true;
            }
            catch (Exception e)
            {
                Log.Message("[RimKata] Milira offhand animation API unavailable: " + e.Message);
                return false;
            }
        }

        internal static void Clear(Pawn pawn)
        {
            if (pawn == null || !Swings.TryGetValue(pawn, out Swing s)) return;
            Swings.Remove(pawn);
            try
            {
                if (s.trail != null) api.DisposeTrail(s.trail);
                (s.sampler as IDisposable)?.Dispose();
            }
            catch (Exception e) { Report(pawn, e); }
        }

        private static Swing ForWeapon(Pawn pawn, ThingWithComps weapon)
        {
            if (Swings.TryGetValue(pawn, out Swing s))
            {
                if (s.weapon == weapon) return s;
                Clear(pawn);
            }
            s = Swings.GetValue(pawn, static _ => new Swing());
            s.weapon = weapon;
            if (api.Stance != null)
                foreach (var comp in pawn.AllComps)
                    if (api.Animator.IsInstanceOfType(comp))
                    {
                        s.animator = comp;
                        break;
                    }
            return s;
        }

        private static bool SetClip(Swing s, object profile, object clip, Rot4 facing, bool mirror, float duration)
        {
            s.clip = s.snapshot = null;
            if (clip == null || profile == null) return false;
            int length = api.Duration(clip);
            if (length <= 0) return false;
            s.sampler ??= api.NewSampler();
            if (s.profile != profile || s.mirror != mirror)
            {
                s.image = api.Image(profile, s.weapon, mirror, false);
                s.flipped = api.Image(profile, s.weapon, mirror, true);
                s.grip = api.Grip(profile);
                s.profile = profile;
            }
            s.start = s.lastTick = Find.TickManager.TicksGame;
            s.phase = 0f;
            s.duration = duration;
            s.length = length;
            s.mirror = mirror;
            s.facing = facing;
            s.failed = false;
            s.clip = clip;
            return true;
        }

        internal static void Begin(Pawn pawn, ThingWithComps weapon, Rot4 facing,
            float durationTicks, object clip, bool mirror)
        {
            if (pawn == null || api == null) return;
            if (weapon == null || clip == null || durationTicks <= 0)
            {
                Clear(pawn);
                return;
            }
            try
            {
                SetClip(ForWeapon(pawn, weapon), api.Profile(weapon), clip, facing, mirror, durationTicks);
            }
            catch (Exception e)
            {
                Clear(pawn);
                Report(pawn, e);
            }
        }

        internal static bool Active(Pawn pawn, ThingWithComps weapon)
            => TrySwing(pawn, weapon, out _);

        private static bool TrySwing(Pawn pawn, ThingWithComps weapon, out Swing swing)
        {
            swing = null;
            return api != null && pawn != null && weapon != null && !weapon.Destroyed
                && Swings.TryGetValue(pawn, out swing) && swing.weapon == weapon
                && swing.clip != null && !swing.failed && swing.duration > 0f
                && (uint)(Find.TickManager.TicksGame - swing.start) <= Mathf.CeilToInt(swing.duration);
        }

        // Only a live attack freezes facing. A loop follows the pawn and the library's
        // move rate, advancing once per game tick even when drawn more than once.
        private static bool TryStance(Swing s, Rot4 facing, int now)
        {
            if (s.animator == null || s.failed) return false;
            var facts = api.Presentation(s.animator);
            if (!facts.show)
            {
                s.clip = s.snapshot = null;
                return false;
            }
            if (s.duration > 0f || s.clip == null || s.facing != facing || s.moving != facts.moving)
            {
                object profile = api.Profile(s.weapon);
                if (profile == null) return false;
                var stance = api.Stance(s.weapon, profile, facing, facts.moving);
                if (!SetClip(s, profile, stance.clip, facing, stance.mirror, 0f)) return false;
                s.moving = facts.moving;
            }
            if (s.lastTick != now)
            {
                s.phase = (s.phase + Math.Max(0, now - s.lastTick) * s.rate) % s.length;
                s.lastTick = now;
            }
            s.rate = facts.rate;
            return true;
        }

        internal static bool TryDraw(Pawn pawn, ThingWithComps weapon, Vector3 root,
            Rot4 facing, float bodyAltitude)
        {
            if (api == null || pawn == null || weapon == null || weapon.Destroyed) return false;
            bool submitted = false;
            Swing s = null;
            try
            {
                int now = Find.TickManager.TicksGame;
                bool attacking = TrySwing(pawn, weapon, out s);
                if (!attacking)
                {
                    if (api.Stance == null) return false;
                    s = ForWeapon(pawn, weapon);
                    if (!TryStance(s, facing, now)) return false;
                }
                float sampleTick = attacking
                    ? s.length * Mathf.Clamp01((now - s.start + api.Alpha()) / s.duration)
                    : (s.phase + api.Alpha() * s.rate) % s.length;
                if (s.snapshot == null || sampleTick != s.sampledAt)
                {
                    s.snapshot = api.Sample(s.sampler, s.clip, sampleTick, s.facing, s.mirror);
                    s.sampledAt = sampleTick;
                }
                object snapshot = s.snapshot;
                var driver = api.Weapon(snapshot);
                if (!driver.present) return false;

                // Absolute weapon tracks drive the hands by IK. Attached tracks instead use
                // the authored shoulder/elbow/wrist transforms. Neither owns the live torso.
                Matrix4x4 local;
                if (string.IsNullOrEmpty(driver.attach))
                    local = (api.Body(snapshot).matrix * api.Shoulders(snapshot).matrix).inverse * driver.matrix;
                else if (driver.attach == "AL_HandRight")
                    local = api.Arm(snapshot, s.mirror) * driver.matrix;
                else return false;

                object live = api.Current(pawn);
                Matrix4x4 shoulder = live == null ? Matrix4x4.identity
                    : api.Root(live).matrix * api.Body(live).matrix * api.Shoulders(live).matrix;
                // Mirror across the attack axis, not the target's world X coordinate.
                bool horizontal = s.facing.IsHorizontal;
                Matrix4x4 side = Matrix4x4.Scale(horizontal
                    ? new Vector3(1f, 1f, -1f) : new Vector3(-1f, 1f, 1f));
                Matrix4x4 item = Matrix4x4.Translate(root) * shoulder * side * local;
                Matrix4x4 image = item * (api.WeaponMirrored(snapshot) ? s.flipped : s.image);
                // An omitted AL layer is NaN (including some of the shared idle tracks).
                float layer = float.IsFinite(driver.layer) ? driver.layer : api.DefaultLayer(s.profile, facing);
                image.m13 = bodyAltitude + PawnRenderUtility.AltitudeForLayer(layer);
                image = RimKataGroundPoseRender.TransformEquipment(pawn, image);
                float det = image.m00 * image.m22 - image.m02 * image.m20;
                if (!float.IsFinite(det) || Mathf.Abs(det) < 1e-6f ||
                    !float.IsFinite(image.m03) || !float.IsFinite(image.m13) || !float.IsFinite(image.m23)) return false;
                Material material = weapon.Graphic?.MatSingleFor(weapon);
                if (material == null) return false;
                Matrix4x4 draw = image;
                if (det < 0f) draw.SetColumn(0, -draw.GetColumn(0));
                Graphics.DrawMesh(det < 0f ? MeshPool.plane10Flip : MeshPool.plane10, draw, material, 0);
                submitted = true;
                if (!s.skipHand && api.Hand != null)
                {
                    try { DrawHand(pawn, s, image); }
                    catch (Exception e) { s.skipHand = true; Report(pawn, e); }
                }
                if (!s.skipTrail && api.DrawTrail != null)
                {
                    try
                    {
                        if (s.trail == null && api.Emitting(snapshot)) s.trail = api.NewTrail();
                        if (s.trail != null)
                            api.DrawTrail(s.trail, s.profile, snapshot, image, det < 0f);
                    }
                    catch (Exception e) { s.skipTrail = true; Report(pawn, e); }
                }
                return true;
            }
            catch (Exception e)
            {
                if (s != null) s.failed = true;
                Report(pawn, e);
                return submitted;
            }
        }

        private static void DrawHand(Pawn pawn, Swing s, Matrix4x4 image)
        {
            if (api.HideHands()) return;
            Color color = pawn.story?.SkinColor ?? pawn.DrawColor;
            if (s.hand == null || color != s.handColor)
            {
                s.handColor = color;
                s.hand = api.Hand.Graphic.GetColoredVersion(ShaderDatabase.Cutout,
                    color, Color.white).MatSingleFor(pawn);
            }
            Vector3 position = image.MultiplyPoint3x4(s.grip);
            position.y += PawnRenderUtility.AltitudeForLayer(1f);
            Vector2 size = api.Hand.drawSize;
            Graphics.DrawMesh(MeshPool.plane10, Matrix4x4.TRS(position, Quaternion.identity,
                new Vector3(size.x, 1f, size.y)), s.hand, 0);
        }

        private static void Report(Pawn pawn, Exception e) =>
            Log.WarningOnce("[RimKata] Milira secondary animation unavailable for " + pawn.ThingID
                + ": " + e.GetBaseException().Message, pawn.thingIDNumber ^ 0x745BEDA);
    }
}
