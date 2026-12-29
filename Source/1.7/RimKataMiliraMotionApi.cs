using System;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    // Bind once. No MethodInfo.Invoke or searches through the mod's definitions in Draw.
    internal sealed class RimKataMiliraMotionApi
    {
        internal readonly struct Pose
        {
            public readonly bool present;
            public readonly Matrix4x4 matrix;
            public readonly string attach;
            public readonly float layer;

            public Pose(bool present, Matrix4x4 matrix, string attach, float layer)
            {
                this.present = present;
                this.matrix = matrix;
                this.attach = attach;
                this.layer = layer;
            }
        }

        internal readonly Func<object> NewSampler;
        internal readonly Func<object, object, float, Rot4, bool, object> Sample;
        internal readonly Func<Pawn, object> Current;
        internal readonly Func<float> Alpha;
        internal readonly Func<object, int> Duration;
        internal readonly Func<object, Rot4, float> DefaultLayer;
        internal readonly Func<object, Thing, bool, bool, Matrix4x4> Image;
        internal readonly Func<object, bool> WeaponMirrored;
        internal readonly Func<object, Pose> Root, Body, Weapon, Shoulders;
        private readonly Func<object, bool, Pose> shoulder, elbow, wrist;
        private readonly Func<ThingDef, object> find;
        private readonly Func<object, Thing, object> forItem;
        private readonly Func<object, Vector2?> grip;
        internal readonly Type Animator;
        internal readonly Func<ThingComp, (bool show, bool moving, float rate)> Presentation;
        internal readonly Func<Thing, object, Rot4, bool, (object clip, bool mirror)> Stance;
        internal readonly GraphicData Hand;
        internal readonly Func<bool> HideHands;
        internal readonly Func<object> NewTrail;
        internal readonly Action<object> DisposeTrail;
        internal readonly Func<object, bool> Emitting;
        internal readonly Action<object, object, object, Matrix4x4, bool> DrawTrail;

        private static Type Require(string path) =>
            RimKataActiveModTypes.Find("AriandelLibrary.AnimFw." + path) ?? throw new TypeLoadException(path);

        private static MethodInfo Method(Type type, string name, params Type[] args) =>
            AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.FullName, name);

        internal RimKataMiliraMotionApi()
        {
            Type profile = Require("Melee.MeleeWeaponProfileDef");
            Type snapshot = Require("Core.PlaybackRenderSnapshot");
            Type sampler = Require("Core.AnimLocalPose");
            Type clip = Require("Core.AnimClipDef");
            Type clock = Require("Playback.AnimRenderClock");
            Type rig = Require("Rigging.AnimRigDef");
            var value = Expression.Parameter(typeof(object));
            var item = Expression.Parameter(typeof(Thing));
            var rendered = Expression.Convert(value, snapshot);
            find = Method(Require("Melee.MeleeDefIndex"), "TryGetProfile", typeof(ThingDef))
                .CreateDelegate<Func<ThingDef, object>>();
            forItem = Expression.Lambda<Func<object, Thing, object>>(Expression.Call(
                Expression.Convert(value, profile), Method(profile, "ForItem", typeof(Thing)), item),
                value, item).Compile();
            Image = BindImage(profile, rig);
            grip = Expression.Lambda<Func<object, Vector2?>>(Expression.Call(
                Expression.Convert(value, profile), Method(profile, "TexturePoint", typeof(string)),
                Expression.Constant("MainGrip")), value).Compile();
            Duration = Expression.Lambda<Func<object, int>>(Expression.Field(
                Expression.Convert(value, clip), "durationTicks"), value).Compile();
            Alpha = Method(clock, "get_DisplayAlpha").CreateDelegate<Func<float>>();
            Current = Method(Require("Playback.AnimClipPlayback"), "GetSnapshot", typeof(Pawn))
                .CreateDelegate<Func<Pawn, object>>();
            WeaponMirrored = Expression.Lambda<Func<object, bool>>(
                Expression.Property(rendered, "WeaponMirrored"), value).Compile();
            NewSampler = Expression.Lambda<Func<object>>(Expression.New(sampler)).Compile();
            var source = Expression.Parameter(typeof(object));
            var tick = Expression.Parameter(typeof(float));
            var facing = Expression.Parameter(typeof(Rot4));
            var instances = Expression.Property(Expression.Convert(value, profile), "Instances");
            var first = Expression.Call(instances, Method(instances.Type, "get_Item", typeof(int)), Expression.Constant(0));
            DefaultLayer = Expression.Lambda<Func<object, Rot4, float>>(
                Expression.Call(first, Method(first.Type, "DefaultLayer", typeof(Rot4)), facing), value, facing).Compile();
            var mirror = Expression.Parameter(typeof(bool));
            Sample = Expression.Lambda<Func<object, object, float, Rot4, bool, object>>(
                Expression.Call(Expression.Convert(value, sampler),
                    Method(sampler, "Sample", clip, typeof(float), typeof(Rot4), typeof(bool?)),
                    Expression.Convert(source, clip), tick, facing, Expression.Convert(mirror, typeof(bool?))),
                value, source, tick, facing, mirror).Compile();

            var root = Node(snapshot, null);
            var body = Node(snapshot, "Body");
            var weapon = Node(snapshot, "AL_Weapon");
            var center = Node(snapshot, "AL_ShoulderCenter", Member(rig, "AL_HumanoidShoulders",
                "bones", "AL_ShoulderCenter"));
            Root = snap => root(snap, false);
            Body = snap => body(snap, false);
            Weapon = snap => weapon(snap, false);
            Shoulders = snap => center(snap, false);
            shoulder = ArmBone("AL_ShoulderRight");
            elbow = ArmBone("AL_ElbowRight");
            wrist = ArmBone("AL_HandRight");
            Func<object, bool, Pose> ArmBone(string name) =>
                Node(snapshot, name, Member(rig, "AL_HumanoidGrips", "bones", name));

            // Use the pawn's actual movement and visibility source, but select the clip
            // from the secondary item. Never change the host's primary stance or RNG.
            try
            {
                Animator = Require("Melee.CompMeleeAnimator");
                Presentation = BindPresentation(Animator);
                Stance = BindStance(profile);
            }
            catch (Exception e)
            {
                Log.Message("[RimKata] Milira offhand stance unavailable: " + e.Message);
            }

            // Hands and trails are cosmetic. A change to either should leave the sword usable.
            try
            {
                object slot = Member(rig, "AL_HumanoidSupportArm", "slots", "AnimFw_OffHand");
                HideHands = Method(Require("Rigging.AnimHandSlots"), "get_Hidden").CreateDelegate<Func<bool>>();
                Hand = AccessTools.Field(slot.GetType(), "graphicData").GetValue(slot) as GraphicData;
            }
            catch (Exception) { Hand = null; }
            try
            {
                Type trail = Require("Melee.MeleeBladeTrail");
                var ctor = AccessTools.Constructor(trail, new[] { typeof(string),
                    Require("Melee.MeleeWeaponTrailHost+Submission") });
                NewTrail = Expression.Lambda<Func<object>>(Expression.New(ctor,
                    Expression.Constant("A"), Expression.Default(ctor.GetParameters()[1].ParameterType))).Compile();
                DisposeTrail = Expression.Lambda<Action<object>>(Expression.Call(
                    Expression.Convert(value, trail), Method(trail, "Dispose")), value).Compile();
                Emitting = Expression.Lambda<Func<object, bool>>(Expression.Property(
                    Expression.Property(rendered, "WeaponTrail"), "Enabled"), value).Compile();
                var instance = Expression.Parameter(typeof(object));
                var image = Expression.Parameter(typeof(Matrix4x4));
                Type solve = Require("Draw.AnimNodeSolveContext");
                DrawTrail = Expression.Lambda<Action<object, object, object, Matrix4x4, bool>>(
                    Expression.Call(Expression.Convert(instance, trail),
                        Method(trail, "DrawClip", typeof(float), profile, typeof(Matrix4x4?),
                            Require("Core.AnimWeaponTrailEmission"), typeof(bool), typeof(bool), typeof(bool), solve),
                        Expression.Call(Method(clock, "NowSeconds")), Expression.Convert(source, profile),
                        Expression.Convert(image, typeof(Matrix4x4?)), Expression.Property(rendered, "WeaponTrail"),
                        mirror, Expression.Constant(false), Expression.Constant(true), Expression.Default(solve)),
                    instance, source, value, image, mirror).Compile();
            }
            catch (Exception) { DrawTrail = null; }
        }

        private static Func<ThingComp, (bool, bool, float)> BindPresentation(Type animator)
        {
            var comp = Expression.Parameter(typeof(ThingComp));
            var capture = Method(animator, "CapturePresentation");
            var facts = Expression.Variable(capture.ReturnType);
            var tuple = typeof(ValueTuple<bool, bool, float>).GetConstructor(
                new[] { typeof(bool), typeof(bool), typeof(float) });
            return Expression.Lambda<Func<ThingComp, (bool, bool, float)>>(
                Expression.Block(new[] { facts },
                    Expression.Assign(facts, Expression.Call(Expression.Convert(comp, animator), capture)),
                    Expression.New(tuple, Expression.Field(facts, "ShowWeapon"),
                        Expression.Field(facts, "Moving"), Expression.Field(facts, "MoveRate"))), comp).Compile();
        }

        private static Func<Thing, object, Rot4, bool, (object, bool)> BindStance(Type profile)
        {
            var item = Expression.Parameter(typeof(Thing));
            var basis = Expression.Parameter(typeof(object));
            var facing = Expression.Parameter(typeof(Rot4));
            var moving = Expression.Parameter(typeof(bool));
            var setFor = Method(Require("Melee.MeleeDefIndex"), "SetFor", typeof(Thing), profile);
            var set = Expression.Variable(setFor.ReturnType);
            var stanceFor = AccessTools.DeclaredMethod(set.Type, "StanceFor")
                ?? throw new MissingMethodException(set.Type.FullName, "StanceFor");
            var stance = Expression.Variable(stanceFor.ReturnType);
            var result = typeof(ValueTuple<object, bool>);
            // Milira has one variant per facing. ClipAt also checks loop validity.
            var clip = Expression.Call(stance, Method(stance.Type, "ClipAt", typeof(int)), Expression.Constant(0));
            return Expression.Lambda<Func<Thing, object, Rot4, bool, (object, bool)>>(
                Expression.Block(new[] { set, stance },
                    Expression.Assign(set, Expression.Call(setFor, item, Expression.Convert(basis, profile))),
                    Expression.Condition(Expression.ReferenceEqual(set, Expression.Constant(null, set.Type)),
                        Expression.Default(result), Expression.Block(
                            Expression.Assign(stance, Expression.Call(set, stanceFor, facing, moving,
                                Expression.Default(stanceFor.GetParameters()[2].ParameterType))),
                            Expression.New(result.GetConstructor(new[] { typeof(object), typeof(bool) }),
                                clip, Expression.Property(stance, "Mirror"))))),
                item, basis, facing, moving).Compile();
        }

        // Reuse the library's calibration, including the equipped angle, texture pivot
        // and the independent direction and grip flips. This consumes no live pawn pose.
        private static Func<object, Thing, bool, bool, Matrix4x4> BindImage(Type profile, Type rig)
        {
            Type presentation = Require("Melee.EquipmentPresentation");
            Type data = Require("Draw.AnimWeaponDrawData");
            var input = Expression.Parameter(typeof(object));
            var source = Expression.Convert(input, profile);
            var item = Expression.Parameter(typeof(Thing));
            var facing = Expression.Parameter(typeof(bool));
            var flipped = Expression.Parameter(typeof(bool));
            var settings = Expression.Variable(data);
            var capture = Expression.New(AccessTools.Constructor(presentation,
                new[] { typeof(Thing), rig, profile }), item, Expression.Field(source, "equipmentRig"), source);
            var shape = Expression.Call(Method(Require("Draw.AnimFwWeaponDrawer"), "Geometry",
                typeof(Thing), data.MakeByRefType(), typeof(bool)), item, settings, Expression.Constant(false));
            return Expression.Lambda<Func<object, Thing, bool, bool, Matrix4x4>>(
                Expression.Block(new[] { settings },
                    Expression.Assign(Expression.Field(settings, "scale"), Expression.Constant(Vector2.one)),
                    Expression.Assign(Expression.Field(settings, "worldRotation"), Expression.Constant(Quaternion.identity)),
                    Expression.Assign(Expression.Field(settings, "mirrorFacing"), facing),
                    Expression.Assign(Expression.Field(settings, "weaponMirrored"), flipped),
                    Expression.Call(capture, Method(Require("Draw.AnimWeaponPresentation"), "Apply", data.MakeByRefType()), settings),
                    Expression.Field(shape, "TextureToWorld")), input, item, facing, flipped).Compile();
        }

        private static object Member(Type type, string rig, string list, string name)
        {
            Def def = GenDefDatabase.GetDefSilentFail(type, rig, false);
            if (def != null && AccessTools.Field(type, list)?.GetValue(def) is IEnumerable entries)
                foreach (object entry in entries)
                    if (AccessTools.Field(entry.GetType(), "name")?.GetValue(entry) as string == name)
                        return entry;
            throw new MissingMemberException(rig, name);
        }

        private static Func<object, bool, Pose> Node(Type snapshot, string tag, object bone = null)
        {
            Type key = Require("Core.AnimTargetKey");
            Type sample = Require("Core.BoneSample");
            var input = Expression.Parameter(typeof(object));
            var mirror = Expression.Parameter(typeof(bool));
            var boneSample = Expression.Variable(sample);
            var present = Expression.Variable(typeof(bool));
            object target = tag == null ? AccessTools.Field(key, "Root").GetValue(null)
                : Method(key, "ForTag", typeof(string)).Invoke(null, new object[] { tag });
            var read = Expression.Call(Expression.Convert(input, snapshot),
                Method(snapshot, "TryGetSample", key, sample.MakeByRefType()),
                Expression.Constant(target, key), boneSample);
            Expression matrix = Expression.Call(boneSample, Method(sample, "LocalMatrix"));
            if (bone != null)
            {
                var bind = Require("Rigging.AnimBonePose");
                var procedural = Require("Core.AnimProceduralPose");
                matrix = Expression.Property(Expression.Call(Expression.Constant(bone),
                    Method(bone.GetType(), "SampleLocal", sample, typeof(bool), bind, procedural),
                    boneSample, mirror, Expression.Default(bind), Expression.Default(procedural)), "Matrix");
            }
            var pose = typeof(Pose).GetConstructor(new[] { typeof(bool), typeof(Matrix4x4), typeof(string), typeof(float) });
            return Expression.Lambda<Func<object, bool, Pose>>(Expression.Block(new[] { boneSample, present },
                Expression.Assign(present, read),
                Expression.IfThen(Expression.Not(present), Expression.Assign(boneSample,
                    Expression.Field(null, AccessTools.Field(sample, "Identity")))),
                Expression.New(pose, present, matrix, Expression.Field(boneSample, "attachTag"),
                    Expression.Field(boneSample, "layerOffset"))), input, mirror).Compile();
        }

        internal object Profile(ThingWithComps weapon)
        {
            object def = find(weapon.def);
            return def == null ? null : forItem(def, weapon);
        }

        internal Vector3 Grip(object profile)
        {
            Vector2 p = grip(profile) ?? throw new InvalidOperationException("Missing main grip");
            return new Vector3(p.x, 0f, p.y);
        }

        internal Matrix4x4 Arm(object snapshot, bool mirror)
        {
            Matrix4x4 hand = shoulder(snapshot, mirror).matrix * elbow(snapshot, mirror).matrix
                * wrist(snapshot, mirror).matrix;
            // AL_HandRight inherits rotation and position but not scale.
            hand.SetColumn(0, hand.GetColumn(0).normalized);
            hand.SetColumn(2, hand.GetColumn(2).normalized);
            return hand;
        }
    }
}
