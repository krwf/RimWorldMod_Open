using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    // Only the geometric calculation and its mesh factory run during preparation.
    // Neither DrawAt nor another mod's drawing/Comp callbacks are replayed.
    internal sealed class RimKataDoorPanelRoute
    {
        private static readonly Dictionary<Type, RimKataDoorPanelRoute> routes = new Dictionary<Type, RimKataDoorPanelRoute>();
        internal static RimKataDoorPanelRoute For(Building_Door door)
            => routes.TryGetValue(door.GetType(), out var route) ? route : null;

        private static readonly MethodInfo draw = AccessTools.Method(typeof(Graphics), nameof(Graphics.DrawMesh),
            new[] { typeof(Mesh), typeof(Vector3), typeof(Quaternion), typeof(Material), typeof(int) });
        private static readonly Type[] panelArgs = { typeof(Thing), typeof(Vector3), typeof(float) };
        private static readonly Type rectOut = typeof(Rect).MakeByRefType(), uvOut = typeof(Vector2).MakeByRefType();
        private static bool Signature(MethodInfo method, Type result, params Type[] parameters)
            => method.IsStatic && method.ReturnType == result && !method.ContainsGenericParameters
                && method.GetParameters().Select(p => p.ParameterType).SequenceEqual(parameters);

        private MethodInfo calculate, makeMesh;
        private Func<int, Rot4, float> northOffset;
        private Func<Thing, Material> material;
        private bool takesWidth;
        internal int Count;
        internal string Failure;
        private readonly Dictionary<(int width, int panel), RimKataDoorGeometry> shapes =
            new Dictionary<(int, int), RimKataDoorGeometry>();

        internal static void Initialize(Harmony harmony)
        {
            var visited = new HashSet<Type>();
            var observed = new HashSet<MethodInfo>();
            foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
            {
                Type type = def.thingClass;
                if (type == null || !typeof(Building_Door).IsAssignableFrom(type) || !visited.Add(type)) continue;
                try
                {
                    var root = AccessTools.Method(type, "DrawAt", new[] { typeof(Vector3), typeof(bool) });
                    if (root == null || root.DeclaringType.Assembly == typeof(Building_Door).Assembly) continue;
                    var route = new RimKataDoorPanelRoute();
                    MethodInfo leaf = route.Trace(root);
                    if (leaf == null) continue;
                    routes.Add(type, route);
                    if (route.Failure != null || !observed.Add(leaf)) continue;
                    // Do not patch Graphics, Mesh, Thing or the base door renderer globally.
                    harmony.Patch(leaf, transpiler: new HarmonyMethod(typeof(RimKataDoorPanelRoute), nameof(Observe)));
                }
                catch (Exception ex)
                {
                    Log.Warning("[RimKata] Door panel discovery skipped for " + type.FullName + ": " + ex.Message);
                }
            }
        }

        private static List<CodeInstruction> Body(MethodInfo method)
            => Harmony.GetPatchInfo(method)?.Transpilers.Count > 0
                ? PatchProcessor.GetCurrentInstructions(method) : PatchProcessor.GetOriginalInstructions(method);

        // Follow the open fraction into a panel pass, not the neighbouring frame, shadow or shield.
        private MethodInfo Trace(MethodInfo root)
        {
            var code = Body(root);
            if (code.Count > 512) return null;
            for (int i = 4; i < code.Count; i++)
            {
                if (!(code[i].operand is MethodInfo pass) || !Signature(pass, typeof(void), panelArgs)
                    || !(code[i - 1].operand is MethodInfo pct) || pct.Name != "get_OpenPct"
                    || !typeof(Building_Door).IsAssignableFrom(pct.DeclaringType)
                    || code[i - 2].opcode != OpCodes.Ldarg_0 || code[i - 4].opcode != OpCodes.Ldarg_0) continue;
                var body = Body(pass);
                if (!body.Any(c => c.Calls(draw))) continue;
                Failure = "Unverified custom panel geometry.";
                if (body.Count > 512 || !TracePosition(code, i - 3) || !TraceMesh(body)) return pass;
                var checkedMethods = new HashSet<MethodInfo>();
                if (!Pure(calculate, checkedMethods) || !Pure(makeMesh, checkedMethods)
                    || (northOffset != null && !Pure(northOffset.Method, checkedMethods))
                    || (material != null && !Pure(material.Method, checkedMethods))) return pass;
                Failure = null;
                return pass;
            }
            return null;
        }

        private bool TracePosition(List<CodeInstruction> code, int load)
        {
            if (code[load].opcode == OpCodes.Ldarg_1) return true;
            int local = Local(code[load]);
            if (local < 0) return false;
            int store = code.FindLastIndex(load, c => Local(c, true) == local);
            if (store < 11 || code[store - 11].opcode != OpCodes.Ldarg_1
                || !(code[store - 10].operand is MethodInfo direction) || direction.Name != "get_forward"
                || code[store - 9].opcode != OpCodes.Ldarg_0 || !(code[store - 8].operand is FieldInfo def) || def.Name != "def"
                || !(code[store - 7].operand is FieldInfo size) || size.Name != "size"
                || !(code[store - 6].operand is FieldInfo width) || width.Name != "x" || code[store - 5].opcode != OpCodes.Ldarg_0
                || !(code[store - 4].operand is MethodInfo rot) || rot.Name != "get_Rotation"
                || !(code[store - 3].operand is MethodInfo offset) || !Signature(offset, typeof(float), typeof(int), typeof(Rot4))
                || !(code[store - 2].operand is MethodInfo mul) || mul.Name != "op_Multiply"
                || !(code[store - 1].operand is MethodInfo add) || add.Name != "op_Addition") return false;
            northOffset = (Func<int, Rot4, float>)offset.CreateDelegate(typeof(Func<int, Rot4, float>));
            return true;
        }

        private static int Local(CodeInstruction c, bool store = false)
        {
            int n = c.opcode.Value - (store ? OpCodes.Stloc_0.Value : OpCodes.Ldloc_0.Value);
            if ((uint)n <= 3) return n;
            if (c.opcode != (store ? OpCodes.Stloc : OpCodes.Ldloc)
                && c.opcode != (store ? OpCodes.Stloc_S : OpCodes.Ldloc_S)) return -1;
            return Index(c);
        }

        private static int Index(CodeInstruction c) => c.operand is LocalBuilder b ? b.LocalIndex : Convert.ToInt32(c.operand);
        private static bool Address(CodeInstruction c, int index)
            => (c.opcode == OpCodes.Ldloca_S || c.opcode == OpCodes.Ldloca) && Index(c) == index;

        // Work backwards from the actual draw arguments. Both the cached mesh and
        // the freshly built mesh must feed the same local at this call site.
        private bool TraceMesh(List<CodeInstruction> code)
        {
            int end = code.FindIndex(c => c.Calls(draw));
            if (end < 6 || code.Count(c => c.Calls(draw)) != 1 || code[end - 1].opcode != OpCodes.Ldc_I4_0) return false;
            int altitude = code.FindIndex(c => c.operand is MethodInfo m && m.DeclaringType == typeof(Altitudes)
                && m.Name == nameof(Altitudes.AltitudeFor));
            if (altitude < 1 || altitude >= end || !code[altitude - 1].LoadsConstant((int)AltitudeLayer.DoorMoveable)) return false;
            int mat = end - 2;
            int matSlot = Local(code[mat]);
            if (matSlot >= 0) mat = code.FindLastIndex(mat, c => Local(c, true) == matSlot) - 1;
            if (mat < 1 || !(code[mat].operand is MethodInfo source)) return false;
            if (Signature(source, typeof(Material), typeof(Thing)) && code[mat - 1].opcode == OpCodes.Ldarg_0)
                material = (Func<Thing, Material>)source.CreateDelegate(typeof(Func<Thing, Material>));
            else if (source.Name != nameof(Graphic.MatAt) || !typeof(Graphic).IsAssignableFrom(source.DeclaringType)) return false;

            int identity = code.FindLastIndex(end, c => c.operand is MethodInfo m && m.DeclaringType == typeof(Quaternion)
                && m.Name == "get_identity");
            if (identity < 2 || code[identity - 1].opcode != OpCodes.Ldarg_1) return false;
            int meshSlot = Local(code[identity - 2]);
            if (meshSlot < 0) return false;
            int factory = code.FindLastIndex(identity, c => Local(c, true) == meshSlot) - 1;
            if (factory < 4 || !(code[factory].operand is MethodInfo build)) return false;
            int numOut;
            if (Signature(build, typeof(Mesh), typeof(Rect), typeof(Vector2), typeof(Vector2)))
            { Count = 2; numOut = 3; }
            else if (Signature(build, typeof(Mesh), typeof(Rect), typeof(Rect)))
            { Count = 1; numOut = 2; }
            else return false;
            int calc = code.FindLastIndex(factory - numOut, c => c.operand is MethodInfo m && m.ReturnType == typeof(bool));
            if (calc < numOut || !(code[calc].operand is MethodInfo measure)) return false;
            for (int j = 0; j < numOut; j++)
                if (!Address(code[calc - numOut + j], Local(code[factory - numOut + j]))) return false;
            takesWidth = Signature(measure, typeof(bool), typeof(int), typeof(Rot4), typeof(bool),
                typeof(float), rectOut, uvOut, uvOut);
            if (Count == 2 ? !takesWidth && !Signature(measure, typeof(bool), typeof(Rot4), typeof(bool),
                    typeof(float), rectOut, uvOut, uvOut)
                : !Signature(measure, typeof(bool), typeof(Rot4), typeof(float), rectOut, rectOut)) return false;

            // The closed input must really be zero at the calculator, including
            // passes which round the opening fraction for their mesh cache.
            int fraction = calc - numOut - 1;
            if (fraction < 2) return false;
            if (code[fraction].opcode == OpCodes.Div)
            {
                if (fraction < 5) return false;
                int step = Local(code[fraction - 3]);
                if (step < 0 || code[fraction - 2].opcode != OpCodes.Conv_R4
                    || !(code[fraction - 1].operand is float scale) || !(scale > 0f)) return false;
                int store = code.FindLastIndex(fraction, c => Local(c, true) == step);
                if (store < 5 || code[store - 5].opcode != OpCodes.Ldarg_2
                    || !code[store - 4].Calls(AccessTools.Method(typeof(Mathf), nameof(Mathf.Clamp01)))
                    || !scale.Equals(code[store - 3].operand) || code[store - 2].opcode != OpCodes.Mul
                    || !code[store - 1].Calls(AccessTools.Method(typeof(Mathf), nameof(Mathf.RoundToInt)))) return false;
                fraction -= 3;
            }
            else if (code[fraction].opcode != OpCodes.Ldarg_2) return false;
            if (Count == 2)
            {
                if (fraction < 5) return false;
                int panel = Local(code[fraction - 3]);
                int limit = code.FindIndex(end, c => c.opcode == OpCodes.Blt || c.opcode == OpCodes.Blt_S);
                if (panel < 0 || !code[fraction - 2].LoadsConstant(1) || code[fraction - 1].opcode != OpCodes.Ceq
                    || limit < end + 2 || Local(code[limit - 2]) != panel || !code[limit - 1].LoadsConstant(2)) return false;
                fraction -= 3;
            }
            if (fraction < 2 || code[fraction - 2].opcode != OpCodes.Ldarg_0
                || !(code[fraction - 1].operand is MethodInfo rotation) || rotation.Name != "get_Rotation") return false;

            int hit = code.FindIndex(c => c.operand is MethodInfo m && m.Name == "TryGetValue"
                && m.DeclaringType == typeof(Dictionary<int, Mesh>));
            if (hit >= 0 && (hit >= calc || hit < 1 || !Address(code[hit - 1], meshSlot)
                || !code.Skip(factory + 2).Take(identity - factory - 2).Any(c => c.operand is MethodInfo m
                    && m.DeclaringType == typeof(Dictionary<int, Mesh>) && m.Name == "Add"))) return false;
            calculate = measure;
            makeMesh = build;
            return true;
        }

        // A small, bounded whitelist for preparation. No invocation of the pass,
        // cache mutation, loading a map, random values, delegates or graphics submissions.
        private static bool Pure(MethodInfo method, HashSet<MethodInfo> seen, int depth = 0)
        {
            if (depth > 10 || seen.Count >= 40 || !method.IsStatic || method.GetMethodBody() == null
                || Harmony.GetPatchInfo(method)?.Owners.Count > 0) return false;
            if (seen.Contains(method)) return true;
            var body = Body(method);
            if (body.Count == 0 || body.Count > 512) return false;
            var labels = new HashSet<Label>();
            foreach (var ci in body)
            {
                labels.UnionWith(ci.labels);
                if (ci.operand is Label target && labels.Contains(target)
                    || ci.operand is Label[] targets && targets.Any(labels.Contains)) return false;
                if (ci.opcode == OpCodes.Stsfld || ci.opcode == OpCodes.Calli
                    || ci.opcode == OpCodes.Ldsflda || ci.opcode == OpCodes.Ldftn || ci.opcode == OpCodes.Jmp) return false;
                if (ci.operand is FieldInfo field)
                {
                    // Array initializers use an RVA field token. Geometry helpers
                    // can also mirror components of their own Vector2 values.
                    if (ci.opcode == OpCodes.Ldtoken && (field.Attributes & FieldAttributes.HasFieldRVA) != 0) continue;
                    if (field.IsStatic && field.DeclaringType != typeof(ShaderDatabase)
                        && !(field.DeclaringType == typeof(Rot4) && field.FieldType == typeof(Rot4))) return false;
                    if (ci.opcode == OpCodes.Stfld && field.DeclaringType != typeof(Vector2)) return false;
                }
                if (!(ci.operand is MethodBase call)) continue;
                var t = call.DeclaringType;
                if (t == typeof(Vector2) || t == typeof(Vector3) || t == typeof(Rot4) || t == typeof(Rect)
                    || t == typeof(Mathf) || t == typeof(Math)
                    || (t == typeof(string) && call.Name == "Concat")
                    || (t == typeof(System.Runtime.CompilerServices.RuntimeHelpers) && call.Name == "InitializeArray")
                    || (t == typeof(Mesh) && (call.IsConstructor || call.Name == "set_name" || call.Name == "set_vertices"
                        || call.Name == "set_uv" || call.Name == "set_triangles" || call.Name == "RecalculateNormals"
                        || call.Name == "RecalculateBounds"))
                    || (t == typeof(UnityEngine.Object) && call.Name == "set_name")
                    || (t == typeof(Thing) && (call.Name == "get_Rotation" || call.Name == "get_Graphic"
                        || call.Name == "get_DrawColor" || call.Name == "get_DrawColorTwo"))
                    || (t == typeof(GraphicDatabase) && call.Name == "Get")
                    || (t == typeof(Graphic) && (call.Name == "MatAt" || call.Name == "get_MatSingle"))) continue;
                if (!(call is MethodInfo next) || t != method.DeclaringType || !Pure(next, seen, depth + 1)) return false;
            }
            seen.Add(method);
            return true;
        }

        // Some directional material selectors read Thing.Rotation instead of taking
        // a Rot4. Expose only appearance data, without turning a live building.
        private sealed class Appearance : Thing
        {
            private readonly Graphic graphic;
            private readonly Color color, second;
            public override Graphic Graphic => graphic;
            public override Color DrawColor => color;
            public override Color DrawColorTwo => second;
            internal Appearance(Building_Door door)
            {
                def = door.def;
                graphic = door.Graphic;
                color = door.DrawColor;
                second = door.DrawColorTwo;
                Rotation = Rot4.North;
            }
        }

        internal Material MaterialFor(Building_Door door)
            => material == null ? door.Graphic.MatAt(Rot4.North, door) : material(new Appearance(door));

        internal RimKataDoorGeometry Shape(int width, int panel)
        {
            var key = (width, panel);
            if (shapes.TryGetValue(key, out var existing)) return existing;
            Rot4 rotation = Rot4.North;
            object[] args = Count == 1 ? new object[] { rotation, 0f, null, null }
                : takesWidth ? new object[] { width, rotation, panel == 1, 0f, null, null, null }
                : new object[] { rotation, panel == 1, 0f, null, null, null };
            if (!(bool)calculate.Invoke(null, args)) throw new InvalidOperationException("Missing closed door panel.");
            object[] values = new object[Count == 1 ? 2 : 3];
            Array.Copy(args, args.Length - values.Length, values, 0, values.Length);
            var offset = Vector3.forward * (northOffset?.Invoke(width, rotation) ?? 0f);
            var shape = RimKataDoorGeometry.FromMesh((Mesh)makeMesh.Invoke(null, values), offset);
            shapes.Add(key, shape);
            return shape;
        }

        // A local per pass, never a global "currently drawing" flag. The original
        // call is submitted even if comparison fails. No hook in Graphics itself.
        private static IEnumerable<CodeInstruction> Observe(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
        {
            var codes = instructions.ToList();
            if (codes.Count(c => c.Calls(draw)) != 1 || codes.Any(c => c.blocks.Count != 0)) return codes;
            var state = generator.DeclareLocal(typeof(RimKataBreachDoorSnapshot.Observation));
            var result = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_2),
                CodeInstruction.Call(typeof(RimKataDoorCache), nameof(RimKataDoorCache.ObserveClosed)),
                new CodeInstruction(OpCodes.Stloc, state)
            };
            foreach (var code in codes)
            {
                bool submit = code.Calls(draw);
                if (submit || code.opcode == OpCodes.Ret)
                {
                    var load = new CodeInstruction(OpCodes.Ldloca, state);
                    load.labels.AddRange(code.labels);
                    code.labels.Clear();
                    result.Add(load);
                    result.Add(CodeInstruction.Call(typeof(RimKataBreachDoorSnapshot.Observation),
                        submit ? nameof(RimKataBreachDoorSnapshot.Observation.Draw) : nameof(RimKataBreachDoorSnapshot.Observation.End)));
                    if (submit) continue;
                }
                result.Add(code);
            }
            return result;
        }
    }
}
