using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using RimWorld;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    internal static class RimKataSquishyMeleeApi
    {
        internal static IDictionary Chains, Actions;
        internal static object Sync;
        internal static int MaxActions;
        internal static MethodInfo AttackPrefix, AttackPostfix, PlayLocked, IsWeaponMotionActive;
        internal static bool DrawUsesChain;
        internal static Func<IList> NewActions;
        internal static Func<object, object> CloneActive, ActiveAnimation;
        internal static Func<object, int> ActiveStart;
        internal static Func<object, int, bool> Over;
        internal static Action<object, int, bool> Supersede;
        internal static Func<bool> HasTrack;
        internal static Func<object[]> SaveTrack;
        internal static Action<object[]> RestoreTrack;

        private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        internal static void Bind(Type attackPatch, Type engine)
        {
            if (attackPatch == null || engine == null || attackPatch.Assembly != engine.Assembly ||
                attackPatch.FullName != "SquishyMelee.Patch_Verb_MeleeAttack" ||
                engine.FullName != "SquishyMelee.MotionEngine")
                throw new InvalidOperationException("Unexpected SQUISHY Melee attack/engine types.");

            Assembly assembly = engine.Assembly;
            Type chain = attackPatch.GetNestedType("Chain", BindingFlags.NonPublic | BindingFlags.Public);
            Type active = engine.GetNestedType("Active", BindingFlags.NonPublic | BindingFlags.Public);
            if (chain == null || !chain.IsValueType || chain.IsEnum || active == null || !active.IsClass)
                throw new InvalidOperationException("Unexpected SQUISHY Melee chain/action types.");

            Type animation = RequiredType(assembly, "SquishyMelee.MotionAnim");
            Type layer = RequiredType(assembly, "SquishyMelee.AnimLayer");
            Type track = RequiredType(assembly, "SquishyMelee.MeleeTrack");
            if (!animation.IsClass || !layer.IsEnum || Enum.GetUnderlyingType(layer) != typeof(int) ||
                !Enum.IsDefined(layer, "Action") || (int)Enum.Parse(layer, "Action") != 0)
                throw new InvalidOperationException("Unexpected SQUISHY Melee animation/layer types.");

            Type list = typeof(List<>).MakeGenericType(active);
            FieldInfo chainsField = RequiredField(attackPatch, "chains",
                typeof(Dictionary<,>).MakeGenericType(typeof(int), chain), true);
            FieldInfo actionsField = RequiredField(engine, "action",
                typeof(Dictionary<,>).MakeGenericType(typeof(Pawn), list), true);
            FieldInfo syncField = RequiredField(engine, "sync", typeof(object), true);
            FieldInfo maxField = RequiredField(engine, "MaxActionsPerPawn", typeof(int), true);
            if (!maxField.IsLiteral)
                throw new InvalidOperationException("SQUISHY Melee action limit is no longer constant.");
            int max = (int)maxField.GetRawConstantValue();
            if (max < 1)
                throw new InvalidOperationException("Invalid SQUISHY Melee action limit.");

            MethodInfo prefix = RequiredMethod(attackPatch, "Prefix", typeof(void), typeof(Verb_MeleeAttack));
            MethodInfo postfix = RequiredMethod(attackPatch, "Postfix", typeof(void),
                typeof(Verb_MeleeAttack), typeof(bool));
            // The public Play overloads converge on a single locked action insertion.
            bool soundApi = active.GetField("impactSound", Instance) != null;
            MethodInfo play = soundApi
                ? RequiredMethod(engine, "PlayLocked", typeof(void),
                    typeof(Pawn), animation, layer, typeof(Vector2), typeof(int), typeof(float),
                    typeof(bool), typeof(bool?), typeof(bool?), typeof(SoundDef), typeof(float))
                : RequiredMethod(engine, "PlayLocked", typeof(void),
                    typeof(Pawn), animation, layer, typeof(Vector2), typeof(int), typeof(float),
                    typeof(bool), typeof(bool?), typeof(bool?));
            MethodInfo motionActive = RequiredMethod(engine, "IsWeaponMotionActive", typeof(bool), typeof(Pawn));
            bool drawUsesChain = attackPatch.GetMethod("SpearOverarmWeight", Static, null,
                new[] { typeof(Pawn) }, null) != null;
            MethodInfo overMethod = RequiredMethod(engine, "Over", typeof(bool), active, typeof(int));

            FieldInfo anim = RequiredField(active, "anim", animation, false);
            FieldInfo start = RequiredField(active, "startTick", typeof(int), false);
            FieldInfo fade = RequiredWritableField(active, "fadeTick", typeof(int), false);
            FieldInfo superseded = RequiredWritableField(active, "superseded", typeof(bool), false);
            FieldInfo supersedeTick = RequiredWritableField(active, "supersedeTick", typeof(int), false);
            var value = Expression.Parameter(typeof(object), "active");
            var tick = Expression.Parameter(typeof(int), "tick");
            var replace = Expression.Parameter(typeof(bool), "replace");
            Expression instance = Expression.Convert(value, active);
            MethodInfo cloneMethod = typeof(object).GetMethod("MemberwiseClone", Instance);
            if (cloneMethod == null || cloneMethod.ReturnType != typeof(object) ||
                cloneMethod.GetParameters().Length != 0)
                throw new MissingMethodException(typeof(object).FullName, "MemberwiseClone");

            Func<IList> newActions = Expression.Lambda<Func<IList>>(
                Expression.Convert(Expression.New(list), typeof(IList))).Compile();
            Expression copy = Expression.Call(instance, cloneMethod);
            if (soundApi)
            {
                // Sample consumes the sound once. Only the original pawn action owns that event.
                FieldInfo sound = RequiredWritableField(active, "impactSound", typeof(SoundDef), false);
                var visual = Expression.Variable(active, "visual");
                copy = Expression.Block(new[] { visual },
                    Expression.Assign(visual, Expression.Convert(copy, active)),
                    Expression.Assign(Expression.Field(visual, sound), Expression.Constant(null, typeof(SoundDef))),
                    Expression.Convert(visual, typeof(object)));
            }
            Func<object, object> clone = Expression.Lambda<Func<object, object>>(copy, value).Compile();
            Func<object, object> readAnimation = Expression.Lambda<Func<object, object>>(
                Expression.Convert(Expression.Field(instance, anim), typeof(object)), value).Compile();
            Func<object, int> readStart = Expression.Lambda<Func<object, int>>(
                Expression.Field(instance, start), value).Compile();
            Func<object, int, bool> over = Expression.Lambda<Func<object, int, bool>>(
                Expression.Call(overMethod, instance, tick), value, tick).Compile();

            // Mirror only the original action-list bookkeeping; motion sampling stays in SQUISHY.
            Expression beginFade = Expression.IfThen(Expression.Equal(Expression.Field(instance, fade),
                Expression.Constant(int.MinValue)), Expression.Assign(Expression.Field(instance, fade), tick));
            Action<object, int, bool> supersede = Expression.Lambda<Action<object, int, bool>>(
                Expression.IfThenElse(replace, beginFade,
                    Expression.IfThen(Expression.Not(Expression.Field(instance, superseded)),
                        Expression.Block(
                            Expression.Assign(Expression.Field(instance, superseded), Expression.Constant(true)),
                            Expression.Assign(Expression.Field(instance, supersedeTick), tick),
                            // The newer engine also starts fading on a normal supersede.
                            soundApi ? beginFade : Expression.Empty()))),
                value, tick, replace).Compile();

            // MeleeTrack is thread-local scratch. Snapshot its actual layout once, including
            // optional hit kind and next-shield state, without touching unrelated static data.
            FieldInfo caster = RequiredWritableField(track, "Caster", typeof(Pawn), true);
            FieldInfo[] fields = track.GetFields(Static);
            var saved = Expression.Parameter(typeof(object[]), "saved");
            var reads = new Expression[fields.Length];
            var writes = new Expression[fields.Length + 1];
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo field = fields[i];
                if (!field.IsDefined(typeof(ThreadStaticAttribute), false) || field.IsLiteral || field.IsInitOnly)
                    throw new InvalidOperationException("Unexpected SQUISHY Melee scratch field: " + field.Name);
                reads[i] = Expression.Convert(Expression.Field(null, field), typeof(object));
                writes[i] = Expression.Assign(Expression.Field(null, field),
                    Expression.Convert(Expression.ArrayIndex(saved, Expression.Constant(i)), field.FieldType));
            }
            writes[fields.Length] = Expression.Empty();
            Func<object[]> saveTrack = Expression.Lambda<Func<object[]>>(
                Expression.NewArrayInit(typeof(object), reads)).Compile();
            Action<object[]> restoreTrack = Expression.Lambda<Action<object[]>>(
                Expression.Block(writes), saved).Compile();
            Func<bool> hasTrack = Expression.Lambda<Func<bool>>(
                Expression.NotEqual(Expression.Field(null, caster),
                    Expression.Constant(null, typeof(Pawn)))).Compile();

            IDictionary chains = chainsField.GetValue(null) as IDictionary;
            IDictionary actions = actionsField.GetValue(null) as IDictionary;
            object sync = syncField.GetValue(null);
            if (chains == null || actions == null || sync == null)
                throw new InvalidOperationException("SQUISHY Melee state was not initialized.");

            // Publish only after every shape check and delegate compilation succeeds.
            Chains = chains;
            Actions = actions;
            Sync = sync;
            MaxActions = max;
            AttackPrefix = prefix;
            AttackPostfix = postfix;
            PlayLocked = play;
            IsWeaponMotionActive = motionActive;
            DrawUsesChain = drawUsesChain;
            NewActions = newActions;
            CloneActive = clone;
            ActiveAnimation = readAnimation;
            ActiveStart = readStart;
            Over = over;
            Supersede = supersede;
            HasTrack = hasTrack;
            SaveTrack = saveTrack;
            RestoreTrack = restoreTrack;
        }

        private static Type RequiredType(Assembly assembly, string name)
        {
            Type type = assembly.GetType(name, false);
            if (type == null) throw new TypeLoadException(name);
            return type;
        }

        private static FieldInfo RequiredField(Type owner, string name, Type type, bool isStatic)
        {
            FieldInfo field = owner.GetField(name, isStatic ? Static : Instance);
            if (field == null || field.FieldType != type || field.IsStatic != isStatic)
                throw new MissingFieldException(owner.FullName, name);
            return field;
        }

        private static FieldInfo RequiredWritableField(Type owner, string name, Type type, bool isStatic)
        {
            FieldInfo field = RequiredField(owner, name, type, isStatic);
            if (field.IsInitOnly || field.IsLiteral)
                throw new InvalidOperationException(owner.FullName + "." + name + " is no longer writable.");
            return field;
        }

        private static MethodInfo RequiredMethod(Type owner, string name, Type result, params Type[] parameters)
        {
            MethodInfo method = owner.GetMethod(name, Static, null, parameters, null);
            if (method == null || !method.IsStatic || method.ContainsGenericParameters || method.ReturnType != result)
                throw new MissingMethodException(owner.FullName, name);
            return method;
        }
    }
}
