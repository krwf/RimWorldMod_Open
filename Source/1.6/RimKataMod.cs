using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    [StaticConstructorOnStartup]
    public static class RimKataBootstrap
    {
        static RimKataBootstrap()
        {
            try { Initialize(); }
            finally { LongEventHandler.ExecuteWhenFinished(RimKataStartupDiagnostics.Complete); }
        }

        private static void Initialize()
        {
            RimKataActiveModTypes.Initialize();
            RimKataProfileTransport.Initialize();
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                using (RimKataStartupDiagnostics.Measure("preparation", "profiles_and_weapons"))
                {
                    if (!RimKataProfileTransport.IsReceived)
                    {
                        bool equipmentChanged = RimKataEquipmentOwnership.Initialize();
                        if (!equipmentChanged || RimKataMod.SaveEquipmentCleanup()) RimKataEquipmentOwnership.CommitCleanup();
                    }
                    if (!RimKataMod.EnsureProfilesInitialized())
                    {
                        RimKataPreparedWeaponData.RefreshDefinitions();
                    }
                }
            });
            LongEventHandler.ExecuteWhenFinished(() => Run("preparation", "activation", () => RimKataActivationSettings.Apply()));
            Harmony harmony;
            try
            {
                harmony = new Harmony("krwf.rimkata");
            }
            catch (Exception exception)
            {
                Log.Error("[RimKata] Could not create the Harmony instance.\n" + exception);
                return;
            }

            try
            {
                RunCompatibility("compat_immersive_warfare", "SmartCombat.StackVisuals",
                    () => RimKataImmersiveWarfareCompat.Initialize(harmony));
                RimKataStartupPatches.Apply(harmony, Assembly.GetExecutingAssembly());
            }
            catch (Exception exception)
            {
                Log.Error("[RimKata] Core Harmony patching failed; initialization will continue.\n" + exception);
            }

            try
            {
                Run("discovery", "projectile_targets", () => Patch_Projectile_Impact_Context.Apply(harmony));
            }
            catch (Exception exception)
            {
                Log.Error("[RimKata] Projectile.Impact patch discovery failed; initialization will continue.\n" + exception);
            }

            LongEventHandler.ExecuteWhenFinished(() =>
            {
                Run("preparation", "weapon_render_setup", () => RimKataWeaponRenderProbe.Initialize(harmony));
                RimKataEquipmentMemory.Flush();
            });
            LongEventHandler.ExecuteWhenFinished(() => Run("preparation", "strength", RimKataStrengthUtility.Initialize));
            LongEventHandler.ExecuteWhenFinished(() =>
                Run("discovery", "door_panels", () => RimKataDoorPanelRoute.Initialize(harmony)));
            try
            {
                RunCompatibility("compat_ce_equipment", "CombatExtended.CompAmmoUser", () => RimKataCombatExtendedCompat.Apply(harmony));
            }
            catch (Exception exception)
            {
                Log.Error("[RimKata] CE secondary ammo integration failed.\n" + exception);
            }

            ApplyCombatExtended(harmony, RimKataCombatExtendedFire.Apply, "firing");
            ApplyCombatExtended(harmony, h => RimKataCombatExtendedMelee.Apply(h), "melee defense");
            ApplyCombatExtended(harmony, RimKataCombatExtendedProjectiles.Apply, "projectiles");
            ApplyCombatExtended(harmony, RimKataCombatExtendedDirectionalFire.Apply, "directional firing");
            ApplyCombatExtended(harmony, RimKataCombatExtendedGroundPose.Apply, "ground-pose firing");
            RunCompatibility("compat_dynamic_anime", "DynamicAnimeCombat.Core.CombatMechanics", RimKataDynamicAnimeCombatCompat.Apply);
            RunCompatibility("compat_ink", "NinjaCombat.DamageReactions", RimKataInkCombatCompat.Apply);
            RunCompatibility("compat_run_and_gun", "RunAndGun.Harmony.Verb_TryStartCastOn",
                () => RimKataRunAndGunCompat.Apply(harmony));
            RunCompatibility("compat_rebound", "ProjectileInversion.API", RimKataReboundCompat.Apply);
            RunCompatibility("compat_pocketsand", "PocketSand.JobDriver_Equip", RimKataPocketSandCompat.Apply);
            RunCompatibility("compat_simple_sidearms", "SimpleSidearms.rimworld.CompSidearmMemory", RimKataSimpleSidearmsCompat.Apply);
            Run("discovery", "compat_roe_equipment", () => RimKataRulesOfEngagementEquipment.Apply(harmony));
            Run("discovery", "compat_roe_moving_fire", () => RimKataRulesOfEngagementMovingFire.Apply(harmony));
            Run("discovery", "compat_dual_wield", () => RimKataDualWieldCompat.Apply(harmony));
            RunCompatibility("compat_monolyn", "ASEL.CompAbilityEffect_WeaponCodex", RimKataMonolynCompat.Apply);
            LongEventHandler.ExecuteWhenFinished(() => RunCompatibility("compat_perspective_shift",
                "PerspectiveShift.Avatar", () => RimKataPerspectiveShiftCompat.Apply(harmony)));
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                try { RunCompatibility("compat_muzzle_flash", "MuzzleFlash.MuzzleFlashUtility", () => RimKataMuzzleFlashCompat.Apply(harmony)); }
                catch (Exception exception)
                { Log.Error("[RimKata] Muzzle Flash ground-pose integration failed.\n" + exception); }
            });
            try
            {
                RunCompatibility("compat_melee_animation", "AM.AnimRenderer", () => RimKataMeleeAnimationCompat.Apply(harmony));
            }
            catch (Exception exception)
            {
                Log.Error("[RimKata] Melee Animation rendering integration failed.\n" + exception);
            }
            RunCompatibility("compat_squishy_melee", "SquishyMelee.Patch_Verb_MeleeAttack",
                () => RimKataSquishyMeleeCompat.Apply(harmony));
            RunCompatibility("compat_milira_race", "Milira.MiliraPawnFlyer",
                () => RimKataMiliraRace.Apply(harmony));
            RunCompatibility("compat_milira_imperium", "MiliraImperium.CompAbilityEffect_AfterimageSlash",
                () => RimKataMiliraOdachi.Apply(harmony));
            LongEventHandler.ExecuteWhenFinished(() =>
            {
                try { Run("preparation", "weapon_execution", () => RimKataWeaponExecutionRuntime.Initialize(harmony)); }
                catch (Exception exception)
                { Log.Warning("[RimKata] Automatic weapon execution preparation failed. " + exception); }
            });
            LongEventHandler.ExecuteWhenFinished(() =>
                Run("discovery", "compat_multiplayer", () => RimKataMultiplayerCompat.Initialize(harmony)));
        }

        private static void ApplyCombatExtended(Harmony harmony, Action<Harmony> apply, string component)
        {
            try { RunCompatibility("compat_ce_" + component, "CombatExtended.Verb_LaunchProjectileCE", () => apply(harmony)); }
            catch (Exception exception)
            {
                Log.Error("[RimKata] CE " + component + " integration failed.\n" + exception);
            }
        }

        private static void Run(string category, string stage, Action action)
        {
            using (RimKataStartupDiagnostics.Measure(category, stage)) action();
        }

        private static void RunCompatibility(string stage, string requiredType, Action action)
        {
            bool available;
            using (RimKataStartupDiagnostics.Measure("discovery", "active_mod_detection"))
                available = RimKataActiveModTypes.Find(requiredType) != null;
            RimKataStartupDiagnostics.Detail(stage, available ? "active" : "skipped (required type not in active mods)");
            RimKataStartupDiagnostics.Count(available ? "compatibility_entered" : "compatibility_skipped");
            if (available) Run("discovery", stage, action);
        }
    }

    public sealed class RimKataMod : Mod
    {
        private sealed class RuntimeSettingsSnapshot
        {
            private readonly RimKataSettingsProfile scalarSettings;
            private readonly bool enableFriendlyPawnEffects;
            private readonly bool enableHostilePawnEffects;
            private readonly bool enableRimKataA;
            private readonly bool enableRimKataP;
            private readonly bool enableRimKataI;
            private readonly bool enableRimKataG;
            private readonly bool enableSerumDependency;
            private readonly bool enableShootingLevel, enableMeleeLevel;
            private readonly int shootingLevelRequirement, meleeLevelRequirement;
            private readonly RimKataSkillActivationRule[] skillActivationRules;
            private readonly RimKataStatActivationRule[] statActivationRules;
            private readonly bool showDebugGizmo;
            private readonly bool roeDualWieldCompatEnabled, roeMovingFireCompatEnabled, dualWieldCompatEnabled;
            private readonly float aiSecondaryWeaponChancePercent;
            private readonly string activeProfileId;
            private readonly string[] enabledWeaponDefNames;
            private readonly string[] enabledRangedArmorDefNames;
            private readonly string[] enabledMeleeArmorDefNames;
            private readonly string[] twoHandWeaponDefNames;
            private readonly string[] oneHandWeaponOverrideDefNames;

            private RuntimeSettingsSnapshot(RimKataSettings settings)
            {
                scalarSettings = RimKataSettingsProfile.Capture(settings);
                enableFriendlyPawnEffects = settings?.enableFriendlyPawnEffects ?? true;
                enableHostilePawnEffects = settings?.enableHostilePawnEffects ?? true;
                enableRimKataA = settings?.enableRimKataA ?? true;
                enableRimKataP = settings?.enableRimKataP ?? true;
                enableRimKataI = settings?.enableRimKataI ?? true;
                enableRimKataG = settings?.enableRimKataG ?? true;
                enableSerumDependency = settings?.enableSerumDependency ?? true;
                enableShootingLevel = settings?.enableShootingLevel == true;
                enableMeleeLevel = settings?.enableMeleeLevel == true;
                shootingLevelRequirement = settings?.shootingLevelRequirement ?? 0;
                meleeLevelRequirement = settings?.meleeLevelRequirement ?? 0;
                skillActivationRules = settings?.skillActivationRules?.OrderBy(rule => rule?.defName, StringComparer.Ordinal)
                    .Select(rule => rule?.Copy()).ToArray();
                statActivationRules = settings?.statActivationRules?.OrderBy(rule => rule?.key, StringComparer.Ordinal)
                    .Select(rule => rule?.Copy()).ToArray();
                showDebugGizmo = settings?.showDebugGizmo == true;
                roeDualWieldCompatEnabled = settings?.roeDualWieldCompatEnabled != false;
                dualWieldCompatEnabled = settings?.dualWieldCompatEnabled != false;
                roeMovingFireCompatEnabled = settings?.roeMovingFireCompatEnabled != false;
                aiSecondaryWeaponChancePercent = settings?.aiSecondaryWeaponChancePercent ?? 0f;
                activeProfileId = settings?.ActiveProfileId;
                enabledWeaponDefNames = CaptureList(settings?.enabledWeaponDefNames);
                enabledRangedArmorDefNames = CaptureList(settings?.enabledRangedArmorDefNames);
                enabledMeleeArmorDefNames = CaptureList(settings?.enabledMeleeArmorDefNames);
                twoHandWeaponDefNames = CaptureList(settings?.twoHandWeaponDefNames);
                oneHandWeaponOverrideDefNames = CaptureList(settings?.oneHandWeaponOverrideDefNames);
            }

            public static RuntimeSettingsSnapshot Capture(RimKataSettings settings)
            {
                return new RuntimeSettingsSnapshot(settings);
            }

            public bool Matches(RimKataSettings settings)
            {
                return settings != null
                    && scalarSettings.Matches(settings)
                    && enableFriendlyPawnEffects == settings.enableFriendlyPawnEffects
                    && enableHostilePawnEffects == settings.enableHostilePawnEffects
                    && enableRimKataA == settings.enableRimKataA
                    && enableRimKataP == settings.enableRimKataP
                    && enableRimKataI == settings.enableRimKataI
                    && enableRimKataG == settings.enableRimKataG
                    && enableSerumDependency == settings.enableSerumDependency
                    && enableShootingLevel == settings.enableShootingLevel
                    && enableMeleeLevel == settings.enableMeleeLevel
                    && shootingLevelRequirement == settings.shootingLevelRequirement
                    && meleeLevelRequirement == settings.meleeLevelRequirement
                    && SkillRulesMatch(skillActivationRules, settings.skillActivationRules)
                    && StatRulesMatch(statActivationRules, settings.statActivationRules)
                    && showDebugGizmo == settings.showDebugGizmo
                    && roeDualWieldCompatEnabled == settings.roeDualWieldCompatEnabled
                    && dualWieldCompatEnabled == settings.dualWieldCompatEnabled
                    && roeMovingFireCompatEnabled == settings.roeMovingFireCompatEnabled
                    && aiSecondaryWeaponChancePercent == settings.aiSecondaryWeaponChancePercent
                    && string.Equals(activeProfileId, settings.ActiveProfileId, StringComparison.Ordinal)
                    && EquipmentMatches(settings);
            }

            public bool EquipmentMatches(RimKataSettings settings)
            {
                return settings != null
                    && ListMatches(enabledWeaponDefNames, settings.enabledWeaponDefNames)
                    && ListMatches(enabledRangedArmorDefNames, settings.enabledRangedArmorDefNames)
                    && ListMatches(enabledMeleeArmorDefNames, settings.enabledMeleeArmorDefNames)
                    && ListMatches(twoHandWeaponDefNames, settings.twoHandWeaponDefNames)
                    && ListMatches(oneHandWeaponOverrideDefNames, settings.oneHandWeaponOverrideDefNames);
            }

            public void RestoreValues(RimKataSettings settings)
            {
                scalarSettings.ApplyTo(settings);
                settings.enableFriendlyPawnEffects = enableFriendlyPawnEffects;
                settings.enableHostilePawnEffects = enableHostilePawnEffects;
                settings.aiSecondaryWeaponChancePercent = aiSecondaryWeaponChancePercent;
            }

            internal void RestoreUnchangedValues(RimKataSettings settings, RuntimeSettingsSnapshot beforeChange)
            {
                // All three captures have the same sorted profile keys. Only the child
                // window's changes may advance the main window's cancellation baseline.
                List<string> baseline = scalarSettings.CopyEntries();
                List<string> before = beforeChange.scalarSettings.CopyEntries();
                List<string> after = RimKataSettingsProfile.Capture(settings).CopyEntries();
                for (int i = 0; i < after.Count; i++)
                    if (after[i] == before[i]) after[i] = baseline[i];
                RimKataSettingsProfile.FromEntries(after).ApplyTo(settings);
                if (settings.enableFriendlyPawnEffects == beforeChange.enableFriendlyPawnEffects)
                    settings.enableFriendlyPawnEffects = enableFriendlyPawnEffects;
                if (settings.enableHostilePawnEffects == beforeChange.enableHostilePawnEffects)
                    settings.enableHostilePawnEffects = enableHostilePawnEffects;
                if (settings.aiSecondaryWeaponChancePercent == beforeChange.aiSecondaryWeaponChancePercent)
                    settings.aiSecondaryWeaponChancePercent = aiSecondaryWeaponChancePercent;
            }

            private static string[] CaptureList(List<string> values)
            {
                return values == null
                    ? null
                    : values.OrderBy(value => value, StringComparer.Ordinal).ToArray();
            }

            private static bool SkillRulesMatch(RimKataSkillActivationRule[] snapshot, List<RimKataSkillActivationRule> current)
            {
                if (snapshot == null || current == null) return snapshot == null && current == null;
                if (snapshot.Length != current.Count) return false;
                RimKataSkillActivationRule[] values = current.OrderBy(rule => rule?.defName, StringComparer.Ordinal).ToArray();
                for (int i = 0; i < snapshot.Length; i++)
                {
                    RimKataSkillActivationRule before = snapshot[i], after = values[i];
                    if (before == null || after == null)
                    {
                        if (before != after) return false;
                    }
                    else if (!string.Equals(before.defName, after.defName, StringComparison.Ordinal)
                        || before.enabled != after.enabled || before.requiredLevel != after.requiredLevel) return false;
                }
                return true;
            }

            private static bool StatRulesMatch(RimKataStatActivationRule[] snapshot, List<RimKataStatActivationRule> current)
            {
                if (snapshot == null || current == null) return snapshot == null && current == null;
                if (snapshot.Length != current.Count) return false;
                RimKataStatActivationRule[] values = current.OrderBy(rule => rule?.key, StringComparer.Ordinal).ToArray();
                for (int i = 0; i < snapshot.Length; i++)
                {
                    RimKataStatActivationRule before = snapshot[i], after = values[i];
                    if (before == null || after == null)
                    {
                        if (before != after) return false;
                    }
                    else if (!string.Equals(before.key, after.key, StringComparison.Ordinal)
                        || before.enabled != after.enabled || before.comparison != after.comparison
                        || before.value != after.value) return false;
                }
                return true;
            }

            private static bool ListMatches(string[] snapshot, List<string> current)
            {
                if (snapshot == null || current == null)
                {
                    return snapshot == null && current == null;
                }

                if (snapshot.Length != current.Count)
                {
                    return false;
                }

                string[] currentValues = CaptureList(current);
                for (int i = 0; i < snapshot.Length; i++)
                {
                    if (!string.Equals(snapshot[i], currentValues[i], StringComparison.Ordinal))
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        private static RimKataMod instance;
        private readonly RimKataSettingsUiBuffers uiBuffers = new RimKataSettingsUiBuffers();
        private Vector2 scrollPosition;
        private RuntimeSettingsSnapshot settingsBeforeEdit;
        private bool applyingChildSettings;
        private bool childSettingsSaveRequested;
        private bool confirmSettingsOnClose;
        private bool profilesInitializationAttempted;

        public static RimKataSettings Settings { get; private set; }
        internal static RimKataProfileStore Profiles { get; private set; }

        public RimKataMod(ModContentPack content) : base(content)
        {
            RimKataStartupDiagnostics.Begin();
            using (RimKataStartupDiagnostics.Measure("preparation", "mod_setup"))
            {
                instance = this;
                RimKataProfileTransport.Configure(content);
                Settings = GetSettings<RimKataSettings>();
                RimKataEquipmentMemory.ConfigureRoot(content.RootDir);
                RimKataAllowedWeaponStore.ConfigureRoot(content.RootDir);
                RimKataAllowedWeaponStore.InstallCaptureHook();
                RimKataDoorCache.ConfigureRoot(content.RootDir);
                Profiles = new RimKataProfileStore(content.RootDir, RimKataProfileTransport.IsReceived);
                if (RimKataProfileTransport.Ready) Profiles.Prepare(Settings);
                uiBuffers.SyncFrom(Settings);
            }
        }

        public override string SettingsCategory()
        {
            return "KRWF_RimKata_SettingsCategory".Translate();
        }

        public override void DoSettingsWindowContents(Rect inRect)
        {
            if (RimKataMultiplayerCompat.IsSessionActive || RimKataProfileTransport.IsReceived)
            {
                Widgets.Label(inRect, "KRWF_RimKata_MultiplayerSettingsLocked".Translate());
                return;
            }
            if (!profilesInitializationAttempted)
            {
                EnsureProfilesInitialized();
            }

            if (settingsBeforeEdit == null)
            {
                settingsBeforeEdit = RuntimeSettingsSnapshot.Capture(Settings);
                RimKataSettingsWindowSafety.ShowPending();
            }
            RimKataSettingsDrawer.Draw(inRect, Settings, uiBuffers, ref scrollPosition);
        }

        internal void BeginSettingsWindow()
        {
            confirmSettingsOnClose = false;
            settingsBeforeEdit = null;
            uiBuffers.SyncFrom(Settings);
        }

        internal void PrepareSettingsWindowClose()
        {
            if (!confirmSettingsOnClose && settingsBeforeEdit != null)
            {
                bool friendlyBefore = Settings.enableFriendlyPawnEffects;
                bool hostileBefore = Settings.enableHostilePawnEffects;
                RuntimeSettingsSnapshot discardedValues = RuntimeSettingsSnapshot.Capture(Settings);
                settingsBeforeEdit.RestoreValues(Settings);
                settingsBeforeEdit = discardedValues;
                uiBuffers.SyncFrom(Settings);
                if (friendlyBefore != Settings.enableFriendlyPawnEffects
                    || hostileBefore != Settings.enableHostilePawnEffects)
                {
                    RimKataEligibilityCache.RefreshPermissions();
                    RimKataColonistBarWeaponCache.RefreshAll();
                }
            }

            confirmSettingsOnClose = false;
        }

        internal void DrawSettingsWindowButtons(Rect inRect, Window window)
        {
            const float buttonHeight = 30f;
            const float buttonGap = 8f;
            string closeLabel = "Close".Translate();
            string confirmLabel = "Confirm".Translate();
            float closeWidth = Mathf.Max(90f, Text.CalcSize(closeLabel).x + 28f);
            float confirmWidth = Mathf.Max(90f, Text.CalcSize(confirmLabel).x + 28f);
            float scale = Mathf.Min(1f, Mathf.Max(0f, inRect.width - buttonGap) / (closeWidth + confirmWidth));
            closeWidth *= scale;
            confirmWidth *= scale;
            float x = inRect.x + (inRect.width - closeWidth - buttonGap - confirmWidth) * 0.5f;
            Rect closeRect = new Rect(x, inRect.yMax - buttonHeight, closeWidth, buttonHeight);
            if (Widgets.ButtonText(closeRect, closeLabel))
            {
                window.Close();
            }
            else if (Widgets.ButtonText(new Rect(closeRect.xMax + buttonGap, closeRect.y, confirmWidth, buttonHeight), confirmLabel))
            {
                confirmSettingsOnClose = true;
                window.Close();
            }
        }

        internal void EndSettingsWindow()
        {
            confirmSettingsOnClose = false;
            settingsBeforeEdit = null;
        }

        private void PersistSettings()
        {
            if (RimKataProfileTransport.IsReceived) return;
            if (applyingChildSettings)
            {
                childSettingsSaveRequested = true;
                return;
            }
            Settings.SanitizeGeneProbabilityRules();
            Settings.SanitizeStrengthRules();
            Settings.SanitizePersonalActivation();
            Settings.SanitizeStatActivationRules();
            if (Profiles?.IsInitialized == true)
            {
                try
                {
                    Profiles.SaveCurrent(Settings);
                }
                catch (Exception exception) when (!RimKataSettingsWindowSafety.IsGuiExit(exception))
                {
                    ShowProfileError(exception);
                }
            }

            base.WriteSettings();
        }

        public override void WriteSettings()
        {
            if (RimKataProfileTransport.IsReceived) return;
            PersistSettings();
            bool settingsChanged = settingsBeforeEdit != null
                && !settingsBeforeEdit.Matches(Settings);
            RimKataTargetAccess.Rebuild();
            if (settingsBeforeEdit != null && !settingsBeforeEdit.EquipmentMatches(Settings))
            {
                RimKataEquipmentUtility.InvalidateCaches();
            }
            if (settingsChanged)
            {
                RimKataWeaponSlotUtility.NotifyCombatFeaturesChanged();
            }

            settingsBeforeEdit = null;
            RimKataEquipmentMemory.Flush();
        }

        internal static bool EnsureProfilesInitialized()
        {
            if (!RimKataProfileTransport.Ready) return false;
            if (instance != null && Profiles != null && Profiles.IsReceived != RimKataProfileTransport.IsReceived)
                Profiles = new RimKataProfileStore(instance.Content.RootDir, RimKataProfileTransport.IsReceived);
            if (Profiles?.IsInitialized == true)
            {
                return true;
            }

            if (instance == null || Profiles == null)
            {
                return false;
            }

            instance.profilesInitializationAttempted = true;
            try
            {
                Profiles.Initialize(Settings);
                if (Profiles.NeedsPersistence && !RimKataProfileTransport.IsReceived) instance.SaveBaseSettings();
                instance.uiBuffers.SyncFrom(Settings);
                ApplyCombatFeatureSettingsChange();
                return true;
            }
            catch (Exception exception) when (!RimKataSettingsWindowSafety.IsGuiExit(exception))
            {
                ShowProfileError(exception);
                return false;
            }
        }

        internal static bool SaveEquipmentCleanup()
        {
            // The equipment lists are global; cleanup must not save or switch a combat profile.
            if (instance == null || RimKataProfileTransport.IsReceived) return false;
            try
            {
                instance.uiBuffers.SyncFrom(Settings);
                instance.SaveBaseSettings();
                return true;
            }
            catch (Exception exception) when (!RimKataSettingsWindowSafety.IsGuiExit(exception))
            {
                RimKataSettingsWindowSafety.Report("equipment cleanup save", exception);
                return false;
            }
        }

        private void SaveBaseSettings()
        {
            if (!RimKataProfileTransport.IsReceived) base.WriteSettings();
        }

        internal static void ReloadMultiplayerProfiles(RimKataSettings settings)
        {
            // Host activation and local restoration deserialize the same ModSettings object.
            // Rebind its profile catalog once at that boundary, never from a combat getter.
            if (instance == null || !ReferenceEquals(settings, Settings)
                || Profiles?.IsInitialized != true || !RimKataMultiplayerCompat.Active) return;
            var replacement = new RimKataProfileStore(instance.Content.RootDir, RimKataProfileTransport.IsReceived);
            replacement.Initialize(settings);
            Profiles = replacement;
            instance.uiBuffers.SyncFrom(settings);
            RimKataActivationSettings.Apply();
            ApplyEligibilitySettingsChange();
            ApplyCombatFeatureSettingsChange();
        }

        private static void ShowProfileError(Exception exception)
        {
            RimKataSettingsWindowSafety.Report("profile initialization or save", exception);
        }

        internal static void ApplyCombatFeatureSettingsChange(bool refreshEquipment = true)
        {
            RimKataTargetAccess.Rebuild();
            // Profiles change runtime settings, not the shared equipment catalog.
            if (refreshEquipment)
            {
                RimKataEquipmentUtility.InvalidateCaches();
            }
            RimKataFeatureAccess.PrepareSettingsChange();
            RimKataStrengthUtility.NotifySettingsChanged(false);
            RimKataEligibilityCache.RefreshFeatureSettings();
            RimKataWeaponSlotUtility.NotifyCombatFeaturesChanged(refreshEligibility: false);
            RimKataRulesOfEngagementEquipment.RefreshParticipants();
            RimKataDualWieldCompat.RefreshParticipants();
            RimKataCrawlFireUtility.NotifySettingsChanged();
            RefreshSettingsSnapshot();
        }

        internal static void CommitListSettings()
        {
            ApplyCombatFeatureSettingsChange();
            instance?.PersistSettings();
            RimKataEquipmentMemory.Flush();
        }

        internal static void CommitGeneProbabilitySettings()
        {
            instance?.PersistSettings();
            RefreshSettingsSnapshot();
        }

        internal static void ApplyEligibilitySettingsChange()
        {
            RimKataTargetAccess.Rebuild();
            RimKataEquipmentUtility.InvalidateCaches();
            RimKataEligibilityCache.RefreshSettings();
            RimKataStrengthUtility.NotifySettingsChanged(false);
            RimKataWeaponSlotUtility.NormalizeAllSpawnedLoadouts();
            RefreshSettingsSnapshot();
        }

        internal static void CommitChildSettings(Action apply)
        {
            RimKataMod mod = instance;
            if (mod?.settingsBeforeEdit == null || mod.applyingChildSettings)
            {
                apply();
                return;
            }

            RuntimeSettingsSnapshot baseline = mod.settingsBeforeEdit;
            RuntimeSettingsSnapshot before = RuntimeSettingsSnapshot.Capture(Settings);
            bool completed = false;
            mod.applyingChildSettings = true;
            mod.childSettingsSaveRequested = false;
            try
            {
                apply();
                completed = true;
            }
            finally
            {
                mod.applyingChildSettings = false;
                bool save = mod.childSettingsSaveRequested;
                mod.childSettingsSaveRequested = false;
                if (completed)
                {
                    RuntimeSettingsSnapshot edited = RuntimeSettingsSnapshot.Capture(Settings);
                    try
                    {
                        baseline.RestoreUnchangedValues(Settings, before);
                        mod.settingsBeforeEdit = RuntimeSettingsSnapshot.Capture(Settings);
                        if (save) mod.PersistSettings();
                    }
                    finally
                    {
                        // Keep the parent's pending input visible even if the child save fails.
                        edited.RestoreValues(Settings);
                    }
                }
            }
        }

        internal static void RefreshSettingsSnapshot()
        {
            if (instance?.settingsBeforeEdit != null && !instance.applyingChildSettings)
            {
                instance.settingsBeforeEdit = RuntimeSettingsSnapshot.Capture(Settings);
            }
        }
    }

    [HarmonyPatch(typeof(Dialog_ModSettings), MethodType.Constructor, typeof(Mod))]
    public static class Patch_DialogModSettings_RimKataWindowBehavior
    {
        public static void Postfix(Dialog_ModSettings __instance, Mod mod)
        {
            if (mod is RimKataMod rimKataMod)
            {
                __instance.resizeable = true;
                __instance.draggable = false;
                __instance.doCloseX = false;
                __instance.doCloseButton = false;
                __instance.closeOnAccept = false;
                rimKataMod.BeginSettingsWindow();
            }
        }
    }

    [HarmonyPatch(typeof(Dialog_ModSettings), nameof(Dialog_ModSettings.DoWindowContents))]
    public static class Patch_DialogModSettings_RimKataButtons
    {
        public static void Postfix(Dialog_ModSettings __instance, Mod ___mod, Rect inRect)
        {
            if (___mod is RimKataMod rimKataMod)
            {
                rimKataMod.DrawSettingsWindowButtons(inRect, __instance);
                GUI.DragWindow(new Rect(0f, 0f, __instance.windowRect.width, 35f));
            }
        }
    }

    [HarmonyPatch(typeof(Dialog_ModSettings), nameof(Dialog_ModSettings.PreClose))]
    public static class Patch_DialogModSettings_RimKataConfirm
    {
        public static void Prefix(Mod ___mod)
        {
            if (___mod is RimKataMod rimKataMod)
                rimKataMod.PrepareSettingsWindowClose();
        }

        public static Exception Finalizer(Mod ___mod, Exception __exception)
        {
            if (!(___mod is RimKataMod rimKataMod) || RimKataSettingsWindowSafety.IsGuiExit(__exception))
                return __exception;

            rimKataMod.EndSettingsWindow();
            if (__exception != null)
                RimKataSettingsWindowSafety.Report("main settings close", __exception);
            // PreClose runs before WindowStack removes the window, including on Cancel/ESC.
            return null;
        }
    }

    [HarmonyPatch(typeof(Dialog_ModSettings), nameof(Dialog_ModSettings.InitialSize), MethodType.Getter)]
    public static class Patch_DialogModSettings_RimKataInitialSize
    {
        public static void Postfix(Mod ___mod, ref Vector2 __result)
        {
            if (___mod is RimKataMod)
            {
                __result = RimKataSettingsDrawer.RecommendedWindowSize();
            }
        }
    }
}
