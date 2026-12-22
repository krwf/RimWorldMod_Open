using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml;
using RimWorld;
using UnityEngine;
using Verse;

namespace KRWF.RimKata
{
    // The same mesh is reused by all colours of a closed panel. The saved recipe
    // remains self-contained even if the mod which built it has been removed.
    internal sealed class RimKataDoorGeometry
    {
        private static readonly Dictionary<string, RimKataDoorGeometry> prepared = new Dictionary<string, RimKataDoorGeometry>();
        internal readonly Mesh mesh;
        internal readonly Vector3 offset;
        private readonly Vector3[] vertices;
        private readonly Vector2[] uv;
        private readonly int[] triangles;
        private readonly string position, points, texture, indices;

        private RimKataDoorGeometry(Mesh mesh, Vector3 offset)
        {
            if (!mesh || !mesh.isReadable || mesh.subMeshCount != 1 || mesh.vertexCount < 3 || mesh.vertexCount > 64)
                throw new FormatException("Unsupported door mesh.");
            this.mesh = mesh;
            this.offset = offset;
            vertices = mesh.vertices;
            uv = mesh.uv;
            triangles = mesh.triangles;
            if (uv.Length != vertices.Length || triangles.Length < 3 || triangles.Length > 384
                || triangles.Length % 3 != 0 || triangles.Any(i => (uint)i >= vertices.Length)) throw new FormatException();
            position = Point(offset);
            points = string.Join(",", vertices.Select(Point));
            texture = string.Join(",", uv.Select(v => Number(v.x) + "," + Number(v.y)));
            indices = string.Join(",", triangles.Select(i => i.ToString(CultureInfo.InvariantCulture)));
        }

        private static string Point(Vector3 v) => Number(v.x) + "," + Number(v.y) + "," + Number(v.z);
        private static string Number(float f) => Math.Abs(f) <= 256f ? f.ToString("R", CultureInfo.InvariantCulture)
            : throw new FormatException("Invalid door coordinate.");
        private static string Key(string p, string v, string u, string t) => p + "|" + v + "|" + u + "|" + t;

        internal static RimKataDoorGeometry FromMesh(Mesh mesh, Vector3 offset)
        {
            var shape = new RimKataDoorGeometry(mesh, offset);
            string key = Key(shape.position, shape.points, shape.texture, shape.indices);
            prepared[key] = shape;
            return shape;
        }

        internal void Write(XmlElement layer)
        {
            layer.SetAttribute("offset", position);
            layer.SetAttribute("vertices", points);
            layer.SetAttribute("uv", texture);
            layer.SetAttribute("triangles", indices);
        }

        internal static RimKataDoorGeometry Read(XmlElement layer)
        {
            string p = layer.GetAttribute("offset"), v = layer.GetAttribute("vertices"),
                u = layer.GetAttribute("uv"), t = layer.GetAttribute("triangles");
            if (p.Length > 96 || v.Length > 4096 || u.Length > 4096 || t.Length > 1536) throw new FormatException();
            string key = Key(p, v, u, t);
            if (prepared.TryGetValue(key, out var known)) return known;
            var restored = RimKataDoorCache.Current?.restoredShapes;
            if (restored != null && restored.TryGetValue(key, out known)) return known;
            float[] ReadPoints(string s) => Array.ConvertAll(s.Split(','), item =>
            {
                float f = float.Parse(item, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (!(Math.Abs(f) <= 256f)) throw new FormatException();
                return f;
            });
            float[] pos = ReadPoints(p), coords = ReadPoints(v), tex = ReadPoints(u);
            int[] tri = Array.ConvertAll(t.Split(','), s => int.Parse(s, NumberStyles.None, CultureInfo.InvariantCulture));
            int count = coords.Length / 3;
            if (pos.Length != 3 || coords.Length % 3 != 0 || count < 3 || count > 64 || tex.Length != count * 2
                || tri.Length < 3 || tri.Length > 384 || tri.Length % 3 != 0 || tri.Any(i => (uint)i >= count)) throw new FormatException();
            var verts = new Vector3[count];
            var map = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                verts[i] = new Vector3(coords[3*i], coords[3*i+1], coords[3*i+2]);
                map[i] = new Vector2(tex[2*i], tex[2*i+1]);
            }
            var mesh = new Mesh { vertices = verts, uv = map, triangles = tri };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            var result = new RimKataDoorGeometry(mesh, new Vector3(pos[0], pos[1], pos[2]));
            if (restored != null) restored[key] = result;
            return result;
        }

        internal bool Matches(Mesh actual)
        {
            if (!actual || !actual.isReadable || actual.vertexCount != vertices.Length || actual.subMeshCount != 1) return false;
            var pointsNow = actual.vertices;
            var map = actual.uv;
            if (map.Length != uv.Length || !triangles.SequenceEqual(actual.triangles)) return false;
            for (int i = 0; i < vertices.Length; i++)
                if (vertices[i] != pointsNow[i] || uv[i] != map[i]) return false;
            return true;
        }
    }

    public sealed partial class RimKataBreachDoorSnapshot
    {
        private int verification;
        internal struct Observation
        {
            private RimKataBreachDoorSnapshot expected;
            private Building_Door door;
            private int next;
            internal Observation(RimKataBreachDoorSnapshot snapshot, Building_Door door)
            {
                this.door = door;
                expected = snapshot;
                next = 0;
            }

            public static void Draw(Mesh mesh, Vector3 position, Quaternion rotation, Material material,
                int layer, ref Observation sample)
            {
                Graphics.DrawMesh(mesh, position, rotation, material, layer);
                if (sample.expected == null || sample.next < 0) return;
                try
                {
                    var item = sample.expected.layers[sample.next++];
                    // Subtracting large world coordinates loses fractional panel offsets.
                    var origin = sample.door.DrawPos + item.geometry.offset;
                    if (layer != 0 || rotation != Quaternion.identity || position.x != origin.x || position.z != origin.z
                        || !Mathf.Approximately(position.y, AltitudeLayer.DoorMoveable.AltitudeFor())
                        || !item.geometry.Matches(mesh) || !item.appearance.Matches(material)) sample.next = -1;
                }
                catch (Exception) { sample.next = -1; }
            }

            public static void End(ref Observation sample)
            {
                if (sample.expected == null || sample.next == 0) return;
                bool match = sample.next == sample.expected.layers.Length;
                sample.expected.verification = match ? 1 : -1;
                if (!match) RimKataDoorCache.Current?.ReportMismatch(sample.door);
            }
        }

        internal Observation BeginObservation(Building_Door door)
            => verification == 0 && layers?[0].geometry != null ? new Observation(this, door) : default;

        private bool ResolveGeometry(XmlDocument render)
        {
            XmlNodeList nodes = render.SelectNodes("/RimKataDoorRender/layer[@rotation='"
                + SourceRotation.AsInt.ToString(CultureInfo.InvariantCulture) + "']");
            if (nodes.Count == 0 || nodes.Count > 16) return false;
            var parts = new PanelLayer[nodes.Count];
            for (int i = 0; i < nodes.Count; i++)
            {
                var node = (XmlElement)nodes[i];
                var sample = node["material"];
                if (sample == null || sample.GetAttribute("rotation") != node.GetAttribute("rotation")) return false;
                var mat = ResolveMaterial(sample);
                if (mat == null) return false;
                parts[i] = new PanelLayer { material = mat, geometry = RimKataDoorGeometry.Read(node),
                    appearance = new RimKataDoorCache.MaterialState(mat, Color.white) };
            }
            layers = parts;
            return true;
        }
    }
}
