using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using Verse;
using Verse.Sound;

namespace KRWF.RimKata
{
    internal static class RimKataSimpleSidearmsUI
    {
        private static Type gizmoType;
        private static Func<Pawn, List<ThingWithComps>, ThingComp, Gizmo> create;
        private static Func<ThingComp, IEnumerable> memories;
        private static Func<object, int> interaction;
        private static Func<object, ThingWithComps> interactionWeapon;
        private static Func<object, object> interactionType;
        private static Func<object, bool> duplicate;
        private static Func<object, List<ThingWithComps>> carriedWeapons, carriedRanged, carriedMelee;
        private static Func<object, ThingDef> pairDef, pairStuff;
        private static Action<object, int> setInteraction;
        private static Action<object, ThingWithComps> setWeapon;
        private static Action<object, ThingDef, ThingDef> setType;
        private static Action<object, bool> setDuplicate, setOffhand;
        private static Action<Gizmo, int, Event> handle;
        private static Func<float> readWidth;
        private static Action<float> writeWidth;
        private static int none, weaponChoice, unmemorisedChoice, memoryChoice, unarmedChoice;
        private static int rangedChoice, skillChoice, meleeChoice;
        private static bool installed;
        private static readonly ConditionalWeakTable<Pawn, Width> widths = new ConditionalWeakTable<Pawn, Width>();

        private sealed class Width { internal float value = 75f; }

        internal static bool Apply(Type memory, Type assignment)
        {
            var harmony = new Harmony("krwf.rimkata.simplesidearms.ui");
            try
            {
                Bind(memory);
                Type owner = memory.Assembly.GetType("PeteTimesSix.SimpleSidearms.Intercepts.Pawn_GetGizmos_Postfix");
                MethodInfo postfix = AccessTools.DeclaredMethod(owner, "Postfix",
                    new[] { typeof(IEnumerable<Gizmo>), typeof(Pawn) });
                if (postfix?.ReturnType != typeof(IEnumerable<Gizmo>))
                    throw new MissingMethodException(owner?.FullName, "Postfix");
                RimKataStartupPatches.Patch(harmony, postfix,
                    postfix: new HarmonyMethod(typeof(RimKataSimpleSidearmsUI), nameof(AddCompanions)));
                if (!RimKataSimpleSidearmsPickup.Apply(memory))
                    throw new InvalidOperationException("Simple Sidearms secondary pickup could not be connected.");
                installed = true;
                return true;
            }
            catch (Exception exception)
            {
                installed = false;
                harmony.UnpatchAll(harmony.Id);
                Log.Warning("[RimKata] Simple Sidearms secondary weapon panel was not applied.\n" + exception);
                return false;
            }
        }

        private static void Bind(Type memory)
        {
            gizmoType = memory.Assembly.GetType("SimpleSidearms.rimworld.Gizmo_SidearmsList", true);
            FieldInfo remembered = AccessTools.Field(memory, "rememberedWeapons");
            if (remembered == null || !remembered.FieldType.IsGenericType
                || remembered.FieldType.GetGenericTypeDefinition() != typeof(List<>))
                throw new MissingFieldException(memory.FullName, "rememberedWeapons");
            Type pair = remembered.FieldType.GetGenericArguments()[0];
            ConstructorInfo pairConstructor = pair.GetConstructor(new[] { typeof(ThingDef), typeof(ThingDef) });
            ConstructorInfo constructor = gizmoType.GetConstructor(new[]
                { typeof(Pawn), typeof(List<ThingWithComps>), remembered.FieldType, memory });
            MethodInfo handler = AccessTools.DeclaredMethod(gizmoType, "handleInteraction");
            ParameterInfo[] parameters = handler?.GetParameters();
            if (constructor == null || pairConstructor == null || parameters?.Length != 2
                || !parameters[0].ParameterType.IsEnum || parameters[1].ParameterType != typeof(Event)
                || handler.ReturnType != typeof(void) || !typeof(Gizmo).IsAssignableFrom(gizmoType))
                throw new InvalidOperationException("Simple Sidearms weapon panel API changed.");
            Type interactionEnum = parameters[0].ParameterType;
            none = EnumValue(interactionEnum, "None");
            rangedChoice = EnumValue(interactionEnum, "SelectorRanged");
            skillChoice = EnumValue(interactionEnum, "SelectorSkill");
            meleeChoice = EnumValue(interactionEnum, "SelectorMelee");
            weaponChoice = EnumValue(interactionEnum, "Weapon");
            unmemorisedChoice = EnumValue(interactionEnum, "UnmemorisedWeapon");
            memoryChoice = EnumValue(interactionEnum, "WeaponMemory");
            unarmedChoice = EnumValue(interactionEnum, "Unarmed");

            var pawn = Expression.Parameter(typeof(Pawn), "pawn");
            var carried = Expression.Parameter(typeof(List<ThingWithComps>), "carried");
            var comp = Expression.Parameter(typeof(ThingComp), "memory");
            Expression typedMemory = Expression.Convert(comp, memory);
            create = Expression.Lambda<Func<Pawn, List<ThingWithComps>, ThingComp, Gizmo>>(
                Expression.Convert(Expression.New(constructor, pawn, carried,
                    Expression.Field(typedMemory, remembered), typedMemory), typeof(Gizmo)), pawn, carried, comp).Compile();
            memories = Expression.Lambda<Func<ThingComp, IEnumerable>>(
                Expression.Convert(Expression.Field(typedMemory, remembered), typeof(IEnumerable)), comp).Compile();

            interaction = Getter<int>(gizmoType, "interactedWith");
            interactionWeapon = Getter<ThingWithComps>(gizmoType, "interactionWeapon");
            interactionType = Getter<object>(gizmoType, "interactionWeaponType");
            duplicate = Getter<bool>(gizmoType, "interactionWeaponIsDuplicate");
            carriedWeapons = Getter<List<ThingWithComps>>(gizmoType, "carriedWeapons");
            carriedRanged = Getter<List<ThingWithComps>>(gizmoType, "carriedRangedWeapons");
            carriedMelee = Getter<List<ThingWithComps>>(gizmoType, "carriedMeleeWeapons");
            pairDef = Getter<ThingDef>(pair, "thing");
            pairStuff = Getter<ThingDef>(pair, "stuff");
            setInteraction = Setter<int>(gizmoType, "interactedWith");
            setWeapon = Setter<ThingWithComps>(gizmoType, "interactionWeapon");
            setDuplicate = Setter<bool>(gizmoType, "interactionWeaponIsDuplicate");
            setOffhand = Setter<bool>(gizmoType, "interactionAsOffhand");
            var instance = Expression.Parameter(typeof(object), "instance");
            var def = Expression.Parameter(typeof(ThingDef), "def");
            var stuff = Expression.Parameter(typeof(ThingDef), "stuff");
            MemberExpression pairField = Expression.Field(Expression.Convert(instance, gizmoType), "interactionWeaponType");
            setType = Expression.Lambda<Action<object, ThingDef, ThingDef>>(
                Expression.Assign(pairField, Expression.Condition(Expression.Equal(def, Expression.Constant(null, typeof(ThingDef))),
                    Expression.Default(pairField.Type), Expression.Convert(Expression.New(pairConstructor, def, stuff), pairField.Type))),
                instance, def, stuff).Compile();
            var gizmo = Expression.Parameter(typeof(Gizmo), "gizmo");
            var choice = Expression.Parameter(typeof(int), "choice");
            var input = Expression.Parameter(typeof(Event), "input");
            handle = Expression.Lambda<Action<Gizmo, int, Event>>(
                Expression.Call(Expression.Convert(gizmo, gizmoType), handler, Expression.Convert(choice, interactionEnum), input),
                gizmo, choice, input).Compile();
            FieldInfo width = AccessTools.Field(gizmoType, "lastFrameWidth");
            if (width?.FieldType != typeof(float) || !width.IsStatic)
                throw new MissingFieldException(gizmoType.FullName, "lastFrameWidth");
            readWidth = Expression.Lambda<Func<float>>(Expression.Field(null, width)).Compile();
            var newWidth = Expression.Parameter(typeof(float), "width");
            writeWidth = Expression.Lambda<Action<float>>(Expression.Assign(Expression.Field(null, width), newWidth), newWidth).Compile();
        }

        private static int EnumValue(Type type, string name) => Convert.ToInt32(Enum.Parse(type, name));

        private static Func<object, T> Getter<T>(Type type, string name)
        {
            var instance = Expression.Parameter(typeof(object), "instance");
            return Expression.Lambda<Func<object, T>>(Expression.Convert(
                Expression.Field(Expression.Convert(instance, type), name), typeof(T)), instance).Compile();
        }

        private static Action<object, T> Setter<T>(Type type, string name)
        {
            var instance = Expression.Parameter(typeof(object), "instance");
            var value = Expression.Parameter(typeof(T), "value");
            MemberExpression field = Expression.Field(Expression.Convert(instance, type), name);
            return Expression.Lambda<Action<object, T>>(Expression.Assign(field,
                Expression.Convert(value, field.Type)), instance, value).Compile();
        }

        private static void AddCompanions(Pawn __1, ref IEnumerable<Gizmo> __result)
        {
            if (installed && __result != null && RimKataSimpleSidearmsSecondary.Available(__1))
                __result = WithCompanions(__1, __result);
        }

        private static IEnumerable<Gizmo> WithCompanions(Pawn pawn, IEnumerable<Gizmo> source)
        {
            bool added = false;
            foreach (Gizmo gizmo in source)
            {
                bool nativePanel = gizmo?.GetType() == gizmoType;
                if (nativePanel)
                {
                    // These three lists belong to this freshly built native panel.
                    // Keep other patches' labels and fields; filter only actual RK
                    // secondary reservations, without changing SS's carry limits.
                    RemoveReserved(pawn, carriedWeapons(gizmo));
                    RemoveReserved(pawn, carriedRanged(gizmo));
                    RemoveReserved(pawn, carriedMelee(gizmo));
                }
                yield return gizmo;
                if (added || !nativePanel) continue;
                added = true;
                ThingComp memory = RimKataSimpleSidearmsSecondary.Memory(pawn);
                if (memory == null) continue;
                Gizmo companion;
                using (RimKataSimpleSidearmsSecondary.Enter(pawn))
                    companion = create(pawn, RimKataSimpleSidearmsSecondary.CarriedWeapons(pawn), memory);
                if (companion is Command command) command.defaultLabel += " [RimKata]";
                companion.Order = gizmo.Order;
                yield return new SecondaryPanel(pawn, companion, widths.GetOrCreateValue(pawn));
            }
        }

        private static void RemoveReserved(Pawn pawn, List<ThingWithComps> weapons)
        {
            for (int i = weapons.Count - 1; i >= 0; i--)
                if (RimKataSimpleSidearmsSecondary.IsReserved(pawn, weapons[i])) weapons.RemoveAt(i);
        }

        internal static void ExecuteInteraction(Pawn pawn, int choice, int weaponIndex, string weaponId,
            ThingDef type, ThingDef stuff, bool isDuplicate, int button)
        {
            if (!installed || !RimKataSimpleSidearmsSecondary.Available(pawn) || (button != 0 && button != 1)) return;
            if (choice != rangedChoice && choice != skillChoice && choice != meleeChoice
                && choice != weaponChoice && choice != unmemorisedChoice && choice != memoryChoice && choice != unarmedChoice) return;
            ThingComp memory = RimKataSimpleSidearmsSecondary.Memory(pawn);
            List<ThingWithComps> carried = RimKataSimpleSidearmsSecondary.CarriedWeapons(pawn);
            ThingWithComps weapon = null;
            if (weaponId != null)
            {
                if (weaponIndex >= 0 && pawn.inventory?.innerContainer != null
                    && weaponIndex < pawn.inventory.innerContainer.Count)
                    weapon = pawn.inventory.innerContainer[weaponIndex] as ThingWithComps;
                else if (weaponIndex == -1)
                    weapon = RimKataWeaponSlotUtility.SecondaryWeapon(pawn);
                if (weapon?.GetUniqueLoadID() != weaponId) return;
            }
            if ((choice == weaponChoice || choice == unmemorisedChoice)
                && (weapon == null || weapon.Destroyed || !carried.Contains(weapon))) return;
            if (choice == memoryChoice && !HasMemory(memory, type, stuff)) return;
            RimKataSimpleSidearmsSecondary.MarkUsed(pawn);
            using (RimKataSimpleSidearmsSecondary.Enter(pawn))
            {
                Gizmo gizmo = create(pawn, carried, memory);
                setInteraction(gizmo, choice);
                setWeapon(gizmo, weapon);
                setType(gizmo, type, stuff);
                setDuplicate(gizmo, isDuplicate);
                // This panel already owns RimKata's secondary slot. Never route an
                // offhand-of-offhand request into another dual-wielding mod.
                setOffhand(gizmo, false);
                handle(gizmo, choice, new Event { type = EventType.MouseUp, button = button });
            }
        }

        private static bool HasMemory(ThingComp memory, ThingDef type, ThingDef stuff)
        {
            if (memory == null || type == null) return false;
            foreach (object pair in memories(memory))
                if (pairDef(pair) == type && pairStuff(pair) == stuff) return true;
            return false;
        }

        private sealed class SecondaryPanel : Gizmo
        {
            private readonly Pawn pawn;
            private readonly Gizmo native;
            private readonly Width width;

            internal SecondaryPanel(Pawn pawn, Gizmo native, Width width)
            {
                this.pawn = pawn;
                this.native = native;
                this.width = width;
                Order = native.Order;
            }

            public override float GetWidth(float maxWidth) => width.value;
            public override bool GroupsWith(Gizmo other) => false;

            public override GizmoResult GizmoOnGUI(Vector2 topLeft, float maxWidth, GizmoRenderParms parms)
            {
                float previous = readWidth();
                try
                {
                    writeWidth(width.value);
                    using (RimKataSimpleSidearmsSecondary.Enter(pawn))
                    {
                        GizmoResult result = native.GizmoOnGUI(topLeft, maxWidth, parms);
                        width.value = readWidth();
                        return result;
                    }
                }
                finally { writeWidth(previous); }
            }

            public override void GizmoUpdateOnMouseover()
            {
                using (RimKataSimpleSidearmsSecondary.Enter(pawn)) native.GizmoUpdateOnMouseover();
            }

            public override void ProcessInput(Event ev)
            {
                if (ev == null) return;
                int choice = interaction(native);
                if (choice == none || (ev.button != 0 && ev.button != 1)) return;
                ThingWithComps weapon = interactionWeapon(native);
                object type = interactionType(native);
                if (native is Command command && command.activateSound != null) command.activateSound.PlayOneShotOnCamera();
                bool weaponInput = choice == weaponChoice || choice == unmemorisedChoice;
                int index = weaponInput && weapon?.holdingOwner == pawn.inventory?.innerContainer
                    ? pawn.inventory.innerContainer.IndexOf(weapon) : -1;
                RimKataMultiplayerCommands.SidearmsSecondaryInteraction(pawn, choice, index,
                    weaponInput ? weapon?.GetUniqueLoadID() : null,
                    type == null ? null : pairDef(type)?.defName, type == null ? null : pairStuff(type)?.defName, duplicate(native), ev.button);
                setInteraction(native, none);
            }
        }
    }
}
