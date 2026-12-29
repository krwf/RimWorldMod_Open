using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.Sound;

namespace KRWF.RimKata
{
    // Resolve the optional framework once. Never change its shared Defs or the pawn's equipment.
    internal static class RimKataMiliraApi
    {
        private static Type clipVerb, clipSource, contactListener, recipe, hitEvent, comboWindow;
        private static MethodInfo inspect, start, finish, duration, capture, profile, forItem, setFor,
            resolve, resolveClip, collect, apply, contact, copy, prepareSource, selectTool;
        private static ConstructorInfo request, jobHost, spatial, context;
        private static PropertyInfo ready, usesClip, clipAction, handle, runDuration, currentClip, facing, first, hits;
        private static FieldInfo length, intervals, events, from, to, window, next, tick, worker, hit,
            mode, space, strike, lunge;
        private static Func<Verb, LocalTargetInfo, bool, bool> startOrdinary;
        internal static Func<Pawn, object> CurrentRun;
        internal static Func<object, Pawn> Actor;
        internal static Func<object, bool> CanChain;

        internal static Type Require(string type)
            => RimKataActiveModTypes.Find("AriandelLibrary.AnimFw." + type) ?? throw new TypeLoadException(type);

        internal static void Bind()
        {
            Type execution = Require("Melee.ClipMeleeExecution"), run = Require("Melee.ClipMeleeRun");
            clipVerb = Require("Melee.Verb_ClipMeleeAttackDamage");
            clipSource = Require("Melee.IClipMeleeSource");
            usesClip = Property(clipSource, "UsesClipMelee");
            prepareSource = Method(clipSource, "PrepareClipMelee");
            inspect = Method(execution, "InspectWeapon");
            ready = Property(inspect.ReturnType, "Ready");
            startOrdinary = Method(execution, "TryStartOrdinary").CreateDelegate<Func<Verb, LocalTargetInfo, bool, bool>>();
            CurrentRun = Method(execution, "Current").CreateDelegate<Func<Pawn, object>>();
            start = Method(execution, "Start");
            request = Constructor("Melee.ClipMeleeRequest", 4);
            jobHost = Constructor("Melee.ClipMeleeJobHost", 1);
            finish = Method(jobHost.DeclaringType, "Finish");
            duration = Method(execution, "Duration");
            handle = Property(run, "Handle");
            runDuration = Property(run, "DurationTicks");
            currentClip = Property(handle.PropertyType, "Clip");
            var parameter = Expression.Parameter(typeof(object));
            var active = Expression.Convert(parameter, run);
            Actor = Expression.Lambda<Func<object, Pawn>>(Expression.Property(active, "Pawn"), parameter).Compile();
            CanChain = Expression.Lambda<Func<object, bool>>(Expression.AndAlso(
                Expression.Not(Expression.Property(active, "DirectControl")),
                Expression.AndAlso(Expression.NotEqual(Expression.Property(active, "ActiveCombo"), Expression.Constant(null)),
                    Expression.Property(active, "CanFollowWithAttack"))), parameter).Compile();

            capture = Method(Require("Playback.AnimFacingResolver"), "Capture");
            facing = Property(capture.ReturnType, "Facing");
            Type index = Require("Melee.MeleeDefIndex");
            profile = Method(index, "TryGetProfile");
            forItem = Method(profile.ReturnType, "ForItem");
            setFor = Method(index, "SetFor");
            first = Property(setFor.ReturnType, "FirstAttack");
            clipAction = Property(first.PropertyType, "IsClipMelee");
            resolveClip = Method(first.PropertyType, "TryResolveClip");
            Type clip = Require("Core.AnimClipDef"), interval = Require("Core.AnimIntervalSpec"),
                spec = Require("Core.AnimEventSpec");
            length = Field(clip, "durationTicks");
            intervals = Field(clip, "intervalEvents");
            events = Field(clip, "events");
            from = Field(interval, "startTick");
            to = Field(interval, "endTick");
            window = Field(interval, "worker");
            comboWindow = Require("Core.AnimInterval_ComboWindow");
            next = Field(comboWindow, "next");
            resolve = Method(next.FieldType, "ResolveFor");
            tick = Field(spec, "tick");
            worker = Field(spec, "worker");
            hitEvent = Require("Melee.AnimEvent_Hit");
            hit = Field(hitEvent, "hit");
            mode = Field(hit.FieldType, "selectionMode");
            space = Field(hit.FieldType, "targetSpace");
            strike = Field(hit.FieldType, "strike");
            lunge = Field(hit.FieldType, "playVanillaLunge");
            copy = Method(typeof(object), "MemberwiseClone");
            spatial = Constructor("Playback.AnimActionSpatialState", 5);
            context = Constructor("Core.AnimEventContext", 13);
            collect = Method(Require("Melee.AnimHitTargetResolver"), "CollectTargets");
            selectTool = AccessTools.DeclaredMethod(hit.FieldType, "Select", new[] { typeof(Pawn), typeof(Thing) })
                ?? throw new MissingMethodException(hit.FieldType.FullName, "Select");
            apply = Method(hit.FieldType, "ApplyTargets");
            hits = Property(apply.ReturnType, "Hits");
            contactListener = Require("Melee.IClipMeleeContactListener");
            contact = Method(contactListener, "OnMeleeAttack");
            recipe = Require("Melee.IMeleeStrikeVerb");
        }

        private static MethodInfo Method(Type type, string name)
            => AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name);
        private static PropertyInfo Property(Type type, string name)
            => AccessTools.Property(type, name) ?? throw new MissingMemberException(type.FullName, name);
        private static FieldInfo Field(Type type, string name)
            => AccessTools.Field(type, name) ?? throw new MissingFieldException(type.FullName, name);
        private static ConstructorInfo Constructor(string name, int count)
            => AccessTools.GetDeclaredConstructors(Require(name)).Find(c => c.GetParameters().Length == count)
                ?? throw new MissingMethodException(name, ".ctor");

        internal static Func<PawnRenderNode, bool> OffHandPredicate()
        {
            var node = Expression.Parameter(typeof(PawnRenderNode));
            Type visual = Require("Draw.PawnRenderNode_AnimVisual");
            var slot = Expression.Property(Expression.Convert(node, visual), "Visual");
            return Expression.Lambda<Func<PawnRenderNode, bool>>(Expression.AndAlso(
                Expression.TypeIs(node, visual), Expression.AndAlso(Expression.NotEqual(slot, Expression.Constant(null)),
                    Expression.Equal(Expression.Field(slot, "name"), Expression.Constant("AnimFw_OffHand")))), node).Compile();
        }

        internal static bool Supports(Verb verb, ThingDef weapon)
            => clipSource.IsInstanceOfType(verb) && (bool)usesClip.GetValue(verb)
                && (bool)ready.GetValue(inspect.Invoke(null, new object[] { weapon }));

        internal static void PrepareSecondarySource(Verb verb) => prepareSource.Invoke(verb, null);

        internal static bool StartPrimary(Pawn pawn, Verb verb, LocalTargetInfo target, object predecessor)
        {
            if (predecessor == null) return startOrdinary(verb, target, false);
            // OrdinaryPredecessor normally requires a vanilla attack toil. Our slot supplies
            // the same predecessor only while the actual combo interval is open.
            object direction = capture.Invoke(null, new object[] { pawn, target, pawn.Rotation });
            object action = request.Invoke(new object[] { verb, target, direction, false });
            object host = jobHost.Invoke(new object[] { pawn });
            bool accepted = false;
            try
            {
                object result = start.Invoke(null, new[] { action, host, null, null, predecessor, null });
                return accepted = result.ToString() == "Started";
            }
            finally
            {
                if (!accepted) finish.Invoke(host, new object[] { false, false });
            }
        }

        internal static int PrimaryInterval(object run)
        {
            object clip = currentClip.GetValue(handle.GetValue(run));
            return Window(clip, (float)runDuration.GetValue(run), out _, out _, out _);
        }

        private static int Window(object clip, float scaled, out object link, out int startTick, out int endTick)
        {
            link = null;
            startTick = 0;
            endTick = 0;
            if (intervals.GetValue(clip) is IList list)
                foreach (object item in list)
                {
                    object action = window.GetValue(item);
                    if (!comboWindow.IsInstanceOfType(action) || next.GetValue(action) is not object follow) continue;
                    link = follow;
                    startTick = (int)from.GetValue(item);
                    float ratio = scaled / (int)length.GetValue(clip);
                    endTick = (int)Math.Ceiling((int)to.GetValue(item) * ratio);
                    return Math.Max(1, (int)Math.Ceiling(startTick * ratio));
                }
            return Math.Max(1, (int)Math.Ceiling(scaled));
        }

        internal static bool Prepare(RimKataMiliraAttack action, Pawn pawn, ThingWithComps weapon,
            LocalTargetInfo target, int now)
        {
            object basis = profile.Invoke(null, new object[] { weapon.def });
            if (basis == null) return false;
            object set = setFor.Invoke(null, new object[] { weapon, basis });
            if (set == null) return false;
            object direction = capture.Invoke(null, new object[] { pawn, target, pawn.Rotation });
            object spec = null;
            if (action.Next != null && action.Set == set && now >= action.Ready && now < action.Expires)
            {
                object view = forItem.Invoke(basis, new object[] { weapon });
                spec = resolve.Invoke(action.Next, new object[] { action.Clip, action.LinkTick, view, null });
            }
            spec ??= first.GetValue(set);
            object[] selection = { facing.GetValue(direction), null, false };
            if (spec == null || !(bool)clipAction.GetValue(spec)
                || !(bool)resolveClip.Invoke(spec, selection) || selection[1] == null) return false;
            object clip = selection[1];
            if (events.GetValue(clip) is not IList timeline) return false;
            object contactSpec = null;
            int eventTick = 0;
            foreach (object item in timeline)
            {
                object entry = worker.GetValue(item);
                if (!hitEvent.IsInstanceOfType(entry)) continue;
                // Unsupported multi-contact clips must not be truncated or applied twice.
                if (contactSpec != null) return false;
                eventTick = (int)tick.GetValue(item);
                contactSpec = hit.GetValue(entry);
            }
            int ticks = (int)length.GetValue(clip);
            if (contactSpec == null || ticks <= 0 || eventTick < 0 || eventTick > ticks) return false;
            float scaled = (float)duration.Invoke(null, new object[] { pawn, weapon, clip });
            if (!float.IsFinite(scaled) || scaled <= 0) return false;
            action.Set = set;
            action.Clip = clip;
            action.Hit = copy.Invoke(contactSpec, null);
            lunge.SetValue(action.Hit, false);
            action.Spatial = spatial.Invoke(new object[] { pawn, target, direction, null, false });
            action.EventTick = eventTick;
            action.Duration = scaled;
            action.Credited = false;
            action.Impact = now + (int)Math.Ceiling(scaled * eventTick / ticks);
            action.Ready = now + Window(clip, scaled, out action.Next, out action.LinkTick, out int until);
            action.Expires = now + until;
            RimKataMiliraMotion.Begin(pawn, weapon, (Rot4)selection[0], scaled, clip, (bool)selection[2]);
            return true;
        }

        internal static void Impact(RimKataMiliraAttack action, Pawn pawn, ThingWithComps weapon,
            Verb_MeleeAttack verb, Thing target)
        {
            object ctx = context.Invoke(new object[] { pawn, action.Clip, pawn.Map, pawn.Position.ToVector3Shifted(),
                (float)action.EventTick, null, action.Spatial, null, null, null, null, null, null });
            // AnimEvent_Hit selects the tool at contact (first, random or highest).
            // Without an owning full-body run its default lookup would select Primary.
            object data = action.Hit;
            if (selectTool.Invoke(data, new object[] { pawn, weapon }) is not Verb_MeleeAttack tool
                || tool.CasterPawn != pawn || tool.EquipmentSource != weapon) return;
            action.Contact = tool;
            var victims = new List<Thing>();
            collect.Invoke(null, new[] { ctx, mode.GetValue(data), space.GetValue(data), strike.GetValue(data),
                victims, target, true, true });
            object tally = apply.Invoke(data, new object[] { ctx, pawn, tool, null, target, victims });
            if (weapon.Destroyed || weapon.ParentHolder != pawn.equipment) return;
            bool landed = (int)hits.GetValue(tally) > 0;
            if (landed && pawn.Spawned && clipVerb.IsInstanceOfType(tool) && !recipe.IsInstanceOfType(tool)
                && !weapon.def.meleeHitSound.NullOrUndefined())
                weapon.def.meleeHitSound.PlayOneShot(new TargetInfo(pawn.Position, pawn.Map));
            foreach (ThingComp comp in weapon.AllComps)
                if (contactListener.IsInstanceOfType(comp)) contact.Invoke(comp, new object[] { landed });
        }
    }
}
