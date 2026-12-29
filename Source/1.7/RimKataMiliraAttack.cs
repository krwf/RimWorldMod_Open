using System;
using System.Runtime.CompilerServices;
using RimWorld;
using Verse;

namespace KRWF.RimKata
{
    // Primary playback belongs to Ariandel. A secondary clip has no full-body host,
    // so its single contact is delivered by the existing pending Verb tick.
    internal sealed class RimKataMiliraAttack
    {
        private static readonly ConditionalWeakTable<Pawn, RimKataMiliraAttack> attacks = new();
        private System.WeakReference<object> primary;
        internal ThingWithComps Weapon;
        internal Verb_MeleeAttack Contact;
        internal object Set, Clip, Next, Hit, Spatial;
        internal int LinkTick, EventTick, Impact, Ready, Expires;
        internal float Duration;
        internal bool Credited;

        internal static bool Owns(object run)
            => run != null && RimKataMiliraApi.Actor(run) is Pawn actor
                && attacks.TryGetValue(actor, out var state) && state.primary != null
                && state.primary.TryGetTarget(out var previous) && previous == run
                && RimKataEligibilityCache.IsCachedQualifiedPawn(actor);

        internal static void Clear(Pawn pawn) => attacks.Remove(pawn);

        internal static bool TryPrimary(Pawn pawn, Verb verb, LocalTargetInfo target, out int ticks)
        {
            ticks = 0;
            object prior = RimKataMiliraApi.CurrentRun(pawn);
            if (prior != null && (!Owns(prior) || !RimKataMiliraApi.CanChain(prior))) return false;
            if (!RimKataMiliraApi.StartPrimary(pawn, verb, target, prior)) return false;
            object run = RimKataMiliraApi.CurrentRun(pawn);
            if (run != null)
            {
                var state = attacks.GetOrCreateValue(pawn);
                if (state.primary == null) state.primary = new System.WeakReference<object>(run);
                else state.primary.SetTarget(run);
                ticks = RimKataMiliraApi.PrimaryInterval(run);
            }
            return true;
        }

        internal static RimKataMiliraAttack Begin(Pawn pawn, ThingWithComps weapon, LocalTargetInfo target, int now)
        {
            var action = attacks.GetOrCreateValue(pawn);
            if (weapon != action.Weapon) action.Next = null;
            action.Weapon = weapon;
            if (RimKataMiliraApi.Prepare(action, pawn, weapon, target, now)) return action;
            action.Next = null;
            return null;
        }
    }

    internal sealed partial class RimKataNativeAttack
    {
        private RimKataMiliraAttack miliraStrike;
        internal int MiliraRecoveryTicks { get; private set; }

        // CanContinue already checks qualification, the current job, target and cycle.
        // The holder and registry identify the actual weapon even outside a render pass.
        internal bool OwnsSecondaryStrike()
            => cycle != null && cycle == state?.secondaryWeaponCycle && cycle.weapon == weapon
                && weapon != null && !weapon.Destroyed && pawn.equipment?.Primary is ThingWithComps primary
                && primary != weapon && weapon.ParentHolder == pawn.equipment && verb.EquipmentSource == weapon
                && RimKataSecondaryWeaponRegistry.CurrentRegistry?.GetRegistered(pawn) == weapon;

        private bool TryMiliraAttack()
        {
            if (miliraStrike == null && (verb is not Verb_MeleeAttack || cycle == null || state == null
                || closeFireMelee || reactiveMotion != null || subdueState != null || kickAttack != null
                || huntingSession != null || weapon != verb.EquipmentSource
                || !RimKataMiliraCompat.Weapon(weapon))) return false;
            int now = Find.TickManager.TicksGame;
            if (miliraStrike != null && now < miliraStrike.Impact) return true;
            bool primary = weapon == pawn.equipment?.Primary;
            if (primary ? miliraStrike != null || cycle != state.primaryWeaponCycle : !OwnsSecondaryStrike())
            {
                Cancel();
                return true;
            }
            if (miliraStrike == null)
            {
                try
                {
                    if (!RimKataMiliraApi.Supports(verb, weapon.def)) return false;
                    if (!primary)
                    {
                        using (new RimKataWeaponEffectStats.Scope(verb, verb))
                        {
                            RimKataMiliraApi.PrepareSecondarySource(verb);
                            if (!OwnsSecondaryStrike() || !verb.IsStillUsableBy(pawn) || !verb.IsUsableOn(target.Thing))
                            {
                                Cancel();
                                return true;
                            }
                            miliraStrike = RimKataMiliraAttack.Begin(pawn, weapon, target, now);
                        }
                        if (miliraStrike == null) return false;
                        if (now < miliraStrike.Impact) return true;
                    }
                }
                catch (Exception error)
                {
                    Log.WarningOnce("[RimKata] Milira clip unavailable for " + weapon.def + ": " + error,
                        122412 + weapon.def.shortHash);
                    return false;
                }
            }
            Started = true;
            if (!BeginExecution()) return true;
            try
            {
                if (miliraStrike == null)
                {
                    HasFired = RimKataMiliraAttack.TryPrimary(pawn, verb, target, out int duration);
                    if (HasFired && duration > 0)
                        MiliraRecoveryTicks = Math.Max(1, RimKataCombatMath.ApplyApparelCooldown(verb, pawn, duration));
                }
                else if (!primary && miliraStrike.Weapon == weapon)
                {
                    // Never replay a partially delivered contact through vanilla.
                    HasFired = true;
                    MiliraRecoveryTicks = Math.Max(1, RimKataCombatMath.ApplyApparelCooldown(
                        verb, pawn, miliraStrike.Ready - now));
                    // Keep the interval aligned with a shortened post-impact recovery.
                    // Otherwise every early swing would restart the first clip.
                    miliraStrike.Ready = now + MiliraRecoveryTicks;
                    RimKataMiliraApi.Impact(miliraStrike, pawn, weapon, (Verb_MeleeAttack)verb, target.Thing);
                    pawn.Notify_UsedVerb(pawn, verb);
                    pawn.health.Notify_UsedVerb(verb, target);
                    weapon.Notify_UsedWeapon(pawn);
                }
            }
            catch (Exception error)
            {
                Log.WarningOnce("[RimKata] Milira attack interrupted for " + weapon.def + ": " + error,
                    1224130 + weapon.def.shortHash);
            }
            finally
            {
                Exception error = EndExecutionScopes();
                if (error != null) Log.ErrorOnce("[RimKata] Milira scope cleanup: " + error, 1224131);
                try { CompleteRequest(!HasFired); }
                finally { MiliraRecoveryTicks = 0; }
            }
            return true;
        }

        internal bool CreditMiliraHit(Pawn caster, Pawn victim, Verb_MeleeAttack contact)
        {
            if (miliraStrike == null || miliraStrike.Contact != contact
                || !Executing || caster != pawn || victim == null) return false;
            // A detached strike has no ClipMeleeRun. Restore its once-per-clip training
            // limit while preserving ordinary melee threat for each affected pawn.
            if (!miliraStrike.Credited && !victim.Downed && victim.GetPosture() == PawnPosture.Standing
                && !victim.IsColonyMech && caster.skills != null)
            {
                miliraStrike.Credited = true;
                caster.skills.Learn(SkillDefOf.Melee, 200f * miliraStrike.Duration / 60f);
            }
            if ((caster.MentalStateDef != MentalStateDefOf.SocialFighting
                || victim.MentalStateDef != MentalStateDefOf.SocialFighting)
                && caster.story?.traits?.DisableHostilityFrom(victim) != true)
            {
                victim.mindState.meleeThreat = caster;
                victim.mindState.lastMeleeThreatHarmTick = Find.TickManager.TicksGame;
            }
            return true;
        }

        private void ReleaseMiliraStrike()
        {
            if (!HasFired)
            {
                miliraStrike.Next = null;
                RimKataMiliraMotion.Clear(pawn);
            }
            miliraStrike.Spatial = miliraStrike.Hit = null;
            miliraStrike.Contact = null;
            miliraStrike = null;
        }
    }
}
