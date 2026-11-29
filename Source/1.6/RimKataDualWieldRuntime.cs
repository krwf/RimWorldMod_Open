using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace KRWF.RimKata
{
    // Adapt DW's own callbacks, not the shared game entry points. An ordinary
    // pawn or a disabled compatibility option still runs the complete DW code.
    internal static class RimKataDualWieldRuntime
    {
        private static AccessTools.FieldRef<Pawn_JobTracker, Pawn> jobPawn;

        internal static void Install(Harmony harmony, Assembly owner)
        {
            jobPawn = AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn");
            var callbackTypes = new HashSet<Type>();
            Type boolRef = typeof(bool).MakeByRefType();
            Type pawnRef = typeof(Pawn).MakeByRefType();
            Type verbRef = typeof(Verb).MakeByRefType();
            Type thingRef = typeof(ThingWithComps).MakeByRefType();
            Type vectorRef = typeof(Vector3).MakeByRefType();
            Type floatRef = typeof(float).MakeByRefType();

            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Ext_Pawn_EquipmentTracker", "TryGetOffHandEquipment",
                typeof(bool), nameof(OffHandPrefix), typeof(Pawn_EquipmentTracker), thingRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Ext_ThingWithComps", "IsOffHand",
                typeof(bool), nameof(IsOffHandPrefix), typeof(ThingWithComps));
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Pawn_EquipmentTracker_AddEquipment", "Postfix",
                typeof(void), nameof(EquipmentCallbackPrefix), typeof(Pawn_EquipmentTracker), typeof(ThingWithComps),
                typeof(ThingOwner<ThingWithComps>).MakeByRefType());
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Ext_Pawn", "TryStartOffHandAttack",
                typeof(void), nameof(PawnCallbackPrefix), typeof(Pawn), typeof(LocalTargetInfo), boolRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Ext_Pawn", "TryGetOffhandAttackVerb",
                typeof(Verb), nameof(OffHandVerbPrefix), typeof(Pawn), typeof(Thing), typeof(bool));
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Ext_Pawn", "TryGetMeleeVerbOffHand",
                typeof(Verb), nameof(OffHandVerbPrefix), typeof(Pawn), typeof(Thing));
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Ext_Verb", "OffhandTryStartCastOn",
                typeof(bool), nameof(OffHandCastPrefix), typeof(Verb), typeof(LocalTargetInfo));

            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Pawn_Tick", "Prefix",
                typeof(void), nameof(PawnCallbackPrefix), typeof(Pawn));
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Pawn_Tick", "Postfix",
                typeof(void), nameof(PawnCallbackPrefix), typeof(Pawn));
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Pawn_TryStartAttack", "Prefix",
                typeof(bool), nameof(PawnAttackPrefix), typeof(Pawn), typeof(LocalTargetInfo), boolRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Pawn_get_CurrentEffectiveVerb", "Postfix",
                typeof(void), nameof(PawnCallbackPrefix), typeof(Pawn), verbRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Verb_TryStartCastOn", "Prefix",
                typeof(bool), nameof(VerbAttackPrefix), typeof(Verb), typeof(LocalTargetInfo), boolRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Pawn_MeleeVerbs_TryMeleeAttack", "Prefix",
                typeof(bool), nameof(MeleeAttackPrefix), typeof(Pawn_MeleeVerbs), typeof(Thing), typeof(Verb),
                typeof(bool), boolRef, pawnRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Pawn_MeleeVerbs_GetUpdatedAvailableVerbsList", "Postfix",
                typeof(void), nameof(MeleeVerbsPrefix), typeof(List<VerbEntry>).MakeByRefType());

            // DW transpilers replace these vanilla operations with helpers. A
            // controlled pawn needs the original operation, not an empty helper.
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Verb_TryCastNextBurstShot", "SetStanceOffHand",
                typeof(void), nameof(SetStancePrefix), typeof(Pawn_StanceTracker), typeof(Stance_Cooldown));
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Verb_MeleeAttack_TryCastShot", "CurrentHandBusy",
                typeof(bool), nameof(BusyPrefix), typeof(Pawn_StanceTracker), typeof(Verb));
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Jobdriver_Wait_CheckForAutoAttack", "FullBodyAndOffHandBusy",
                typeof(bool), nameof(BusyPrefix), typeof(Pawn_StanceTracker));
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Stances.Stance_Warmup_DW_Cancel", "Postfix",
                typeof(void), nameof(JobCleanupPrefix), typeof(Pawn_JobTracker), typeof(JobCondition),
                typeof(bool), typeof(bool), typeof(bool), typeof(bool?));

            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Pawn_RotationTracker_UpdateRotation", "Postfix",
                typeof(void), nameof(PawnFieldCallbackPrefix), typeof(Pawn_RotationTracker), pawnRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.PawnRenderer_RenderPawnAt", "Prefix",
                typeof(void), nameof(PawnFieldCallbackPrefix), typeof(PawnRenderer), pawnRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.PawnRenderer_RenderPawnAt", "Postfix",
                typeof(void), nameof(PawnFieldCallbackPrefix), typeof(PawnRenderer), pawnRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.PawnRenderUtility_DrawEquipmentAndApparelExtras", "PrepareMainHand",
                typeof(void), nameof(MainHandDrawPrefix), typeof(Pawn), typeof(ThingWithComps), typeof(Vector3),
                typeof(float), thingRef, vectorRef, floatRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.PawnRenderUtility_DrawEquipmentAndApparelExtras", "PrepareOffhandDraw",
                typeof(bool), nameof(OffHandDrawPrefix), typeof(Pawn), typeof(ThingWithComps), typeof(Vector3),
                typeof(float), thingRef, vectorRef, floatRef);

            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.VerbProperties_AdjustedCooldown", "Postfix",
                typeof(void), nameof(CooldownPrefix), typeof(VerbProperties), typeof(Thing), typeof(Pawn), floatRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.VerbProperties_AdjustedAccuracy", "Postfix",
                typeof(void), nameof(AccuracyPrefix), typeof(VerbProperties), typeof(Thing), floatRef);
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.Projectile_Launch", "Prefix",
                typeof(void), nameof(ProjectilePrefix), typeof(Thing).MakeByRefType(), vectorRef, typeof(Thing));
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.VerbTracker_CreateVerbTargetCommand", "Postfix",
                typeof(void), nameof(TargetCommandPrefix), typeof(VerbTracker), typeof(Thing), verbRef,
                typeof(Command_VerbTarget).MakeByRefType());
            InstallPrefix(harmony, owner, callbackTypes, "DualWield.Harmony.VerbTracker_GetVerbsCommands_Postfix", "Postfix",
                typeof(void), nameof(VerbCommandsPrefix), typeof(VerbTracker), typeof(IEnumerable<Command>).MakeByRefType());

            // These transpilers call the adapted lookups/helpers directly.
            foreach (string name in new[] { "PawnRenderUtility_DrawCarriedWeapon", "Pawn_DraftController_GetGizmos",
                "ColonistBar_AddOffhandWeapon", "Pawn_EquipmentTracker_AddEquipment", "Pawn_EquipmentTracker_MakeRoomFor" })
                callbackTypes.Add(RequiredType(owner, "DualWield.Harmony." + name));
            RefreshNativeCallers(harmony, callbackTypes);
        }

        private static Type RequiredType(Assembly owner, string name)
            => owner.GetType(name, false) ?? throw new TypeLoadException(name);

        private static void InstallPrefix(Harmony harmony, Assembly owner, HashSet<Type> callbackTypes,
            string typeName, string methodName, Type returns, string prefix, params Type[] parameters)
        {
            Type type = RequiredType(owner, typeName);
            MethodInfo target = AccessTools.DeclaredMethod(type, methodName, parameters);
            if (target == null || target.ReturnType != returns || !target.IsStatic || target.ContainsGenericParameters)
                throw new MissingMethodException("Unsupported Dual Wield integration method: " + typeName + "." + methodName);
            RimKataStartupPatches.Patch(harmony, target,
                prefix: new HarmonyMethod(typeof(RimKataDualWieldRuntime), prefix));
            callbackTypes.Add(type);
        }

        private static void RefreshNativeCallers(Harmony harmony, HashSet<Type> callbackTypes)
        {
            // An existing game wrapper may have inlined a small DW callback.
            // Re-emit only these wrappers after adaptation; retain every owner's
            // patches and their order. This discovery runs once during startup.
            foreach (MethodBase original in new List<MethodBase>(Harmony.GetAllPatchedMethods()))
            {
                Patches info = Harmony.GetPatchInfo(original);
                if (info == null) continue;
                bool affected = false;
                foreach (HarmonyLib.Patch patch in info.Prefixes)
                    affected |= callbackTypes.Contains(patch.PatchMethod.DeclaringType);
                foreach (HarmonyLib.Patch patch in info.Postfixes)
                    affected |= callbackTypes.Contains(patch.PatchMethod.DeclaringType);
                foreach (HarmonyLib.Patch patch in info.Transpilers)
                    affected |= callbackTypes.Contains(patch.PatchMethod.DeclaringType);
                if (affected)
                    RimKataStartupPatches.Patch(harmony, original,
                        transpiler: new HarmonyMethod(typeof(RimKataDualWieldRuntime), nameof(RefreshWrapper)));
            }
        }

        private static IEnumerable<CodeInstruction> RefreshWrapper(IEnumerable<CodeInstruction> instructions) => instructions;

        private static bool Controlled(Pawn pawn)
            => pawn != null && !pawn.Dead && RimKataDualWieldCompat.Controls(pawn);

        private static Pawn EquipmentOwner(Thing weapon)
            => (weapon?.ParentHolder as Pawn_EquipmentTracker)?.pawn;

        private static bool OffHandPrefix(Pawn_EquipmentTracker __0, ref ThingWithComps __1, ref bool __result)
        {
            if (!Controlled(__0?.pawn)) return true;
            __1 = null;
            __result = false;
            return false;
        }

        private static bool IsOffHandPrefix(ThingWithComps __0, ref bool __result)
        {
            if (!Controlled(EquipmentOwner(__0))) return true;
            __result = false;
            return false;
        }

        private static bool PawnCallbackPrefix(Pawn __0) => !Controlled(__0);

        // The DW reorder callback reads its stored flag directly, bypassing
        // IsOffHand. It must not remove an RK-controlled primary during handoff.
        private static bool EquipmentCallbackPrefix(Pawn_EquipmentTracker __0) => !Controlled(__0?.pawn);

        private static bool PawnFieldCallbackPrefix(ref Pawn __1) => !Controlled(__1);

        private static bool OffHandVerbPrefix(Pawn __0, ref Verb __result)
        {
            if (!Controlled(__0)) return true;
            __result = null;
            return false;
        }

        private static bool OffHandCastPrefix(Verb __0, ref bool __result)
        {
            if (!Controlled(__0?.CasterPawn)) return true;
            __result = false;
            return false;
        }

        // These results belong to DW's bool Prefix callbacks, not to the
        // underlying attack. Returning true here lets vanilla/RK continue.
        private static bool PawnAttackPrefix(Pawn __0, ref bool __result)
        {
            if (!Controlled(__0)) return true;
            __result = true;
            return false;
        }

        private static bool VerbAttackPrefix(Verb __0, ref bool __result)
        {
            if (!Controlled(__0?.CasterPawn)) return true;
            __result = true;
            return false;
        }

        private static bool MeleeAttackPrefix(Pawn_MeleeVerbs __0, ref bool __result)
        {
            if (!Controlled(__0?.Pawn)) return true;
            __result = true;
            return false;
        }

        private static bool MeleeVerbsPrefix(ref List<VerbEntry> __0)
        {
            if (__0 == null) return true;
            for (int i = 0; i < __0.Count; i++)
            {
                Pawn pawn = __0[i].verb?.CasterPawn;
                if (pawn != null) return !Controlled(pawn);
            }
            return true;
        }

        private static bool SetStancePrefix(Pawn_StanceTracker __0, Stance_Cooldown __1)
        {
            if (!Controlled(__0?.pawn)) return true;
            __0.SetStance(__1);
            return false;
        }

        private static bool BusyPrefix(Pawn_StanceTracker __0, ref bool __result)
        {
            if (!Controlled(__0?.pawn)) return true;
            __result = __0.FullBodyBusy;
            return false;
        }

        private static bool JobCleanupPrefix(Pawn_JobTracker __0)
            => !Controlled(__0 == null ? null : jobPawn(__0));

        private static bool MainHandDrawPrefix(Pawn __0, ThingWithComps __1, Vector3 __2, float __3,
            ref ThingWithComps __4, ref Vector3 __5, ref float __6)
        {
            if (!Controlled(__0)) return true;
            __4 = __1;
            __5 = __2;
            __6 = __3;
            return false;
        }

        private static bool OffHandDrawPrefix(Pawn __0, ref ThingWithComps __4,
            ref Vector3 __5, ref float __6, ref bool __result)
        {
            if (!Controlled(__0)) return true;
            __4 = null;
            __5 = default(Vector3);
            __6 = 0f;
            __result = false;
            return false;
        }

        private static bool CooldownPrefix(Pawn __2) => !Controlled(__2);

        private static bool AccuracyPrefix(Thing __1) => !Controlled(EquipmentOwner(__1));

        private static bool ProjectilePrefix(ref Thing __0) => !Controlled(__0 as Pawn);

        private static bool TargetCommandPrefix(Thing __1, ref Verb __2)
            => !Controlled(EquipmentOwner(__1) ?? __2?.CasterPawn);

        private static bool VerbCommandsPrefix(VerbTracker __0)
            => !Controlled(EquipmentOwner((__0?.directOwner as CompEquippable)?.parent));
    }
}
