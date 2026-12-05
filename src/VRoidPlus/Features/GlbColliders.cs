using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace VRoidPlus
{
    /// <summary>
    /// Writes the fitted body colliders into an exported .vrm and gives each spring the colliders its category
    /// needs (skirts: hips and legs, ties/hems: torso, hair: neck, back, shoulders, arms). VRoid's own colliders on
    /// the fitted bones are replaced in those springs; its colliders elsewhere (head, hands) stay.
    /// Works on the VRM 0.x file VRoid writes first and, if needed, on the 1.0 file it converts it to.
    /// Running it twice changes nothing.
    /// </summary>
    internal static class GlbColliders
    {
        public class Spec
        {
            /// <summary>Size multiplier (1 = flush with the body) and detail level (0-2) from the Physics tab.</summary>
            public float Fit = 1f;
            public int Detail = 1;
            /// <summary>Category -> the bones whose colliders its springs get (only enabled categories).</summary>
            public readonly Dictionary<string, HashSet<string>> CatBones = new();
        }

        /// <summary>One fitted sphere: humanoid bone, offset in that bone's own frame (as the file stores it), radius.</summary>
        private struct Sph { public string Bone; public float X, Y, Z, R; }

        /// <summary>Same categories as the Physics tab, from the names of what a spring moves.</summary>
        public static string Category(IEnumerable<string> names)
        {
            var all = string.Join(" ", names.Where(n => n != null));
            bool Has(params string[] words) => words.Any(w => all.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
            if (Has("Jiggle")) return "jiggle";   // the plugin's butt/thigh jiggle: never body collisions
            if (Has("Hair")) return "hair";
            if (Has("Bust", "Breast")) return "bust";
            if (Has("Skirt", "Dress", "Onepiece", "Coat", "Cape", "Robe", "Hem")) return "skirt";
            return "other";
        }

        public static byte[] Apply(byte[] glb, Spec spec, out string info)
        {
            info = "";
            if (spec == null || spec.CatBones.Count == 0) { info = "fitted collisions off"; return null; }
            var root = GlbSprings.ParseJson(glb, out var jsonLen);
            if (root?["nodes"] is not JsonArray nodes) { info = "not a GLB"; return null; }
            var names = nodes.Select(n => (string)n?["name"] ?? "").ToArray();
            var exts = root["extensions"] as JsonObject;
            var human = new Dictionary<string, int>();
            if (exts?["VRMC_vrm"]?["humanoid"]?["humanBones"] is JsonObject hb1)
            {
                foreach (var kv in hb1) if (kv.Value?["node"] != null) human[kv.Key] = (int)kv.Value["node"];
            }
            else if (exts?["VRM"]?["humanoid"]?["humanBones"] is JsonArray hb0)
            {
                foreach (var b in hb0.OfType<JsonObject>()) if (b["bone"] != null && b["node"] != null) human[(string)b["bone"]] = (int)b["node"];
            }
            List<Sph> spheres;
            try { spheres = FitFromFile(glb, jsonLen, root, nodes, names, human, spec, out var fitInfo); info = fitInfo + "; "; }
            catch (Exception e) { info = "couldn't read the body from the file: " + e.Message; return null; }
            var wanted = new HashSet<string>(spec.CatBones.Values.SelectMany(x => x));
            spheres = spheres.Where(x => wanted.Contains(x.Bone)).ToList();
            if (spheres.Count == 0) { info += "nothing fitted"; return null; }
            bool changed;
            string detail;
            if (exts?["VRMC_springBone"] is JsonObject sb) changed = Vrm1(sb, names, human, spheres, spec, out detail);
            else if (exts?["VRM"] is JsonObject vrm0) changed = Vrm0(vrm0, names, human, spheres, spec, out detail);
            else { info += "no spring bone data"; return null; }
            info += detail;
            return changed ? GlbSprings.Rebuild(glb, jsonLen, root) : null;
        }

        // ------------------------------------------------------------------ reading the body from the file

        private static List<Sph> FitFromFile(byte[] glb, int jsonLen, JsonObject root, JsonArray nodes, string[] names,
                                             Dictionary<string, int> human, Spec spec, out string info)
        {
            var res = new List<Sph>();
            info = "";
            var bin = BinChunk(glb, jsonLen);
            if (bin.Count == 0) { info = "no binary data"; return res; }
            // The body: the node called "Body" with a skin (VRoid merges the clothes into it as extra primitives;
            // only the skin primitive is the body).
            int bodyNode = -1;
            for (int i = 0; i < nodes.Count; i++)
                if (nodes[i]?["mesh"] != null && nodes[i]?["skin"] != null && names[i] == "Body") { bodyNode = i; break; }
            if (bodyNode < 0) { info = "no Body mesh"; return res; }
            var mesh = root["meshes"]![(int)nodes[bodyNode]!["mesh"]!]!;
            var skin = root["skins"]![(int)nodes[bodyNode]!["skin"]!]!;
            var materials = root["materials"] as JsonArray;
            var prims = (mesh["primitives"] as JsonArray)!.OfType<JsonObject>().ToList();
            string MatName(JsonObject p) => p["material"] is JsonNode m && materials != null && (int)m < materials.Count ? (string)materials[(int)m]?["name"] ?? "" : "";
            var bodyPrims = prims.Where(p => MatName(p).IndexOf("_SKIN", StringComparison.OrdinalIgnoreCase) >= 0 || MatName(p).IndexOf("Body_", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (bodyPrims.Count == 0) bodyPrims = prims.Take(1).ToList();

            var joints = (skin["joints"] as JsonArray)!.Select(j => (int)j!).ToArray();
            var ibm = skin["inverseBindMatrices"] != null ? ReadFloats(root, bin, (int)skin["inverseBindMatrices"]!, out _) : null;

            // Node hierarchy and rest transforms.
            var parent = Enumerable.Repeat(-1, nodes.Count).ToArray();
            for (int i = 0; i < nodes.Count; i++)
                if (nodes[i]?["children"] is JsonArray ch) foreach (var c in ch) if (c != null && (int)c < parent.Length) parent[(int)c] = i;
            var world = new Affine?[nodes.Count];
            Affine World(int i)
            {
                if (world[i] is Affine w) return w;
                var n = nodes[i]!;
                var t = n["translation"] is JsonArray ta ? new System.Numerics.Vector3((float)ta[0]!, (float)ta[1]!, (float)ta[2]!) : System.Numerics.Vector3.Zero;
                var q = n["rotation"] is JsonArray ra ? new System.Numerics.Quaternion((float)ra[0]!, (float)ra[1]!, (float)ra[2]!, (float)ra[3]!) : System.Numerics.Quaternion.Identity;
                var s = n["scale"] is JsonArray sa ? new System.Numerics.Vector3((float)sa[0]!, (float)sa[1]!, (float)sa[2]!) : System.Numerics.Vector3.One;
                var local = Affine.FromTRS(t, q, s);
                var r = parent[i] >= 0 ? World(parent[i]) * local : local;
                world[i] = r;
                return r;
            }

            // Each humanoid bone's rest frame in mesh space: from the bind matrices, else from the node transforms.
            var jointOf = new Dictionary<int, int>();
            for (int j = 0; j < joints.Length; j++) jointOf[joints[j]] = j;
            Affine? meshToWorld = null;
            var frames = new Dictionary<string, Affine>();
            foreach (var kv in human)
                if (ibm != null && jointOf.TryGetValue(kv.Value, out var j) && ibm.Length >= (j + 1) * 16)
                {
                    var bind = Affine.FromColumnMajor(ibm, j * 16);
                    frames[kv.Key] = bind.Inverse();
                    meshToWorld ??= World(kv.Value) * bind;
                }
            var w2m = (meshToWorld ?? Affine.Identity).Inverse();
            foreach (var kv in human) if (!frames.ContainsKey(kv.Key)) frames[kv.Key] = w2m * World(kv.Value);

            // Each joint's humanoid owner (physics bones like the bust's, and what's under them, don't count).
            var nodeHuman = human.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);
            var jointOwner = new string[joints.Length];
            for (int j = 0; j < joints.Length; j++)
                for (int p = joints[j]; p >= 0; p = parent[p])
                {
                    if (names[p].IndexOf("J_Sec_", StringComparison.Ordinal) >= 0) break;
                    if (nodeHuman.TryGetValue(p, out var hn)) { jointOwner[j] = hn; break; }
                }

            // The body's vertices (only those its triangles use) and their main bone.
            var verts = new List<System.Numerics.Vector3>();
            var owner = new List<string>();
            var seen = new HashSet<(int, int)>();
            var cache = new Dictionary<int, float[]>();
            float[] Get(int acc) { if (!cache.TryGetValue(acc, out var a)) cache[acc] = a = ReadFloats(root, bin, acc, out _); return a; }
            foreach (var p in bodyPrims)
            {
                var attrs = p["attributes"] as JsonObject;
                if (attrs?["POSITION"] == null || attrs["JOINTS_0"] == null || attrs["WEIGHTS_0"] == null || p["indices"] == null) continue;
                int pa = (int)attrs["POSITION"]!;
                var pos = Get(pa); var jn = Get((int)attrs["JOINTS_0"]!); var wt = Get((int)attrs["WEIGHTS_0"]!);
                var ind = Get((int)p["indices"]!);
                foreach (var f in ind)
                {
                    int v = (int)f;
                    if (!seen.Add((pa, v)) || (v + 1) * 3 > pos.Length || (v + 1) * 4 > jn.Length) continue;
                    verts.Add(new System.Numerics.Vector3(pos[v * 3], pos[v * 3 + 1], pos[v * 3 + 2]));
                    int best = 0;
                    for (int k = 1; k < 4; k++) if (wt[v * 4 + k] > wt[v * 4 + best]) best = k;
                    int jj = (int)jn[v * 4 + best];
                    owner.Add(jj >= 0 && jj < jointOwner.Length ? jointOwner[jj] : null);
                }
            }
            if (verts.Count < 100) { info = "the body mesh has too few vertices"; return res; }
            var fitted = BodyFit.Fit(verts.ToArray(), owner.ToArray(), frames, spec.Detail, spec.Fit, out info);
            info = "fitted to the file's body: " + info;
            foreach (var r in fitted) res.Add(new Sph { Bone = r.Bone, X = r.Local.X, Y = r.Local.Y, Z = r.Local.Z, R = r.Radius });
            return res;
        }

        private static ArraySegment<byte> BinChunk(byte[] glb, int jsonLen)
        {
            int at = 20 + jsonLen;
            if (at + 8 > glb.Length) return new ArraySegment<byte>(Array.Empty<byte>());
            int len = (int)BitConverter.ToUInt32(glb, at);
            if (BitConverter.ToUInt32(glb, at + 4) != 0x004E4942 || at + 8 + len > glb.Length) return new ArraySegment<byte>(Array.Empty<byte>());
            return new ArraySegment<byte>(glb, at + 8, len);
        }

        /// <summary>An accessor's values as floats (normalized integers become 0..1, plain integers stay whole).</summary>
        private static float[] ReadFloats(JsonObject root, ArraySegment<byte> bin, int accessor, out int comps)
        {
            var a = root["accessors"]![accessor]!;
            comps = (string)a["type"] switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16, _ => 1 };
            int count = (int)a["count"]!;
            int ct = (int)a["componentType"]!;
            bool norm = a["normalized"] is JsonNode nn && (bool)nn;
            int size = ct switch { 5120 or 5121 => 1, 5122 or 5123 => 2, _ => 4 };
            var res = new float[count * comps];
            if (a["bufferView"] == null) return res;
            var bv = root["bufferViews"]![(int)a["bufferView"]!]!;
            int off = (bv["byteOffset"] is JsonNode bo ? (int)bo : 0) + (a["byteOffset"] is JsonNode ao ? (int)ao : 0);
            int stride = bv["byteStride"] is JsonNode bs ? (int)bs : size * comps;
            var arr = bin.Array!;
            int baseAt = bin.Offset + off;
            for (int i = 0; i < count; i++)
                for (int c = 0; c < comps; c++)
                {
                    int at = baseAt + i * stride + c * size;
                    if (at + size > bin.Offset + bin.Count) return res;
                    float v = ct switch
                    {
                        5126 => BitConverter.ToSingle(arr, at),
                        5125 => BitConverter.ToUInt32(arr, at),
                        5123 => norm ? BitConverter.ToUInt16(arr, at) / 65535f : BitConverter.ToUInt16(arr, at),
                        5122 => norm ? Math.Max(BitConverter.ToInt16(arr, at) / 32767f, -1f) : BitConverter.ToInt16(arr, at),
                        5121 => norm ? arr[at] / 255f : arr[at],
                        5120 => norm ? Math.Max((sbyte)arr[at] / 127f, -1f) : (sbyte)arr[at],
                        _ => 0f,
                    };
                    res[i * comps + c] = v;
                }
            return res;
        }

        private static bool SameRadii(IEnumerable<float> have, IEnumerable<float> want)
        {
            var a = have.ToList(); var b = want.ToList();
            // The 0.x file's fit and the 1.0 file's fit come from the same body: equal to well under a millimetre.
            return a.Count == b.Count && a.Zip(b, (x, y) => Math.Abs(x - y) < 5e-4f).All(x => x);
        }

        private static List<int> Ints(JsonNode n) => (n as JsonArray)?.Where(x => x != null).Select(x => (int)x).ToList() ?? new List<int>();

        /// <summary>New index of every kept item after removing <paramref name="drop"/> from a list of <paramref name="count"/>.</summary>
        private static int[] Remap(int count, HashSet<int> drop)
        {
            var map = new int[count];
            for (int i = 0, n = 0; i < count; i++) map[i] = drop.Contains(i) ? -1 : n++;
            return map;
        }

        // ------------------------------------------------------------------ VRM 0.x

        private static bool Vrm0(JsonObject vrm, string[] names, Dictionary<string, int> bones, List<Sph> spheres, Spec spec, out string info)
        {
            var sec = vrm["secondaryAnimation"] as JsonObject;
            if (sec == null) vrm["secondaryAnimation"] = sec = new JsonObject();
            var cgs = sec["colliderGroups"] as JsonArray;
            if (cgs == null) sec["colliderGroups"] = cgs = new JsonArray();
            var groups = sec["boneGroups"] as JsonArray ?? new JsonArray();

            var ourIdx = new Dictionary<string, int>();
            var fittedNodes = new HashSet<int>();
            int added = 0;
            foreach (var g in spheres.GroupBy(s => s.Bone))
            {
                if (!bones.TryGetValue(g.Key, out var node)) continue;
                fittedNodes.Add(node);
                int found = -1;
                for (int i = 0; i < cgs.Count; i++)
                    if (cgs[i]?["node"] is JsonNode n && (int)n == node &&
                        SameRadii((cgs[i]["colliders"] as JsonArray ?? new JsonArray()).Select(c => (float)c?["radius"]), g.Select(s => s.R)))
                    { found = i; break; }
                if (found < 0)
                {
                    var arr = new JsonArray();
                    foreach (var s in g)
                        arr.Add(new JsonObject { ["offset"] = new JsonObject { ["x"] = s.X, ["y"] = s.Y, ["z"] = s.Z }, ["radius"] = s.R });
                    cgs.Add(new JsonObject { ["node"] = node, ["colliders"] = arr });
                    found = cgs.Count - 1; added++;
                }
                ourIdx[g.Key] = found;
            }
            if (ourIdx.Count == 0) { info = "no humanoid bones to put colliders on (0.x)"; return false; }
            var ours = new HashSet<int>(ourIdx.Values);

            int springs = 0;
            var perCat = new Dictionary<string, int>();
            foreach (var bg in groups.OfType<JsonObject>())
            {
                var label = new List<string> { (string)bg["comment"] };
                label.AddRange(Ints(bg["bones"]).Where(i => i >= 0 && i < names.Length).Select(i => names[i]));
                var cat = Category(label);
                if (!spec.CatBones.TryGetValue(cat, out var want)) continue;
                var before = Ints(bg["colliderGroups"]);
                var keep = before.Where(i => ours.Contains(i) ||
                    !(i >= 0 && i < cgs.Count && cgs[i]?["node"] is JsonNode n && fittedNodes.Contains((int)n)));
                var now = keep.Concat(want.Where(ourIdx.ContainsKey).Select(b => ourIdx[b])).Distinct().ToList();
                if (now.SequenceEqual(before)) continue;
                bg["colliderGroups"] = new JsonArray(now.Select(i => (JsonNode)i).ToArray());
                springs++;
                perCat[cat] = perCat.TryGetValue(cat, out var c) ? c + 1 : 1;
            }

            // VRoid's own groups on the fitted bones that no physics uses any more: out of the file, so other apps
            // don't show (or use) the old oversized spheres.
            var used = new HashSet<int>(groups.OfType<JsonObject>().SelectMany(bg => Ints(bg["colliderGroups"])));
            var drop = new HashSet<int>();
            for (int i = 0; i < cgs.Count; i++)
                if (!ours.Contains(i) && !used.Contains(i) && cgs[i]?["node"] is JsonNode n && fittedNodes.Contains((int)n)) drop.Add(i);
            if (drop.Count > 0)
            {
                var map = Remap(cgs.Count, drop);
                var kept = new JsonArray();
                for (int i = 0; i < cgs.Count; i++) if (map[i] >= 0) kept.Add(GlbSprings.Clone(cgs[i]));
                sec["colliderGroups"] = kept;
                foreach (var bg in groups.OfType<JsonObject>())
                    if (bg["colliderGroups"] != null)
                        bg["colliderGroups"] = new JsonArray(Ints(bg["colliderGroups"]).Where(i => i >= 0 && i < map.Length && map[i] >= 0).Select(i => (JsonNode)map[i]).ToArray());
            }
            info = $"0.x: {added} fitted collider groups added, {springs} physics groups updated ({string.Join(", ", perCat.Select(kv => $"{kv.Value} {kv.Key}"))}), {drop.Count} unused old groups removed";
            return added > 0 || springs > 0 || drop.Count > 0;
        }

        // ------------------------------------------------------------------ VRM 1.0

        private static bool Vrm1(JsonObject sb, string[] names, Dictionary<string, int> bones, List<Sph> spheres, Spec spec, out string info)
        {
            var colliders = sb["colliders"] as JsonArray;
            if (colliders == null) sb["colliders"] = colliders = new JsonArray();
            var cgs = sb["colliderGroups"] as JsonArray;
            if (cgs == null) sb["colliderGroups"] = cgs = new JsonArray();
            var springs = sb["springs"] as JsonArray ?? new JsonArray();

            int NodeOf(int collider) => collider >= 0 && collider < colliders.Count && colliders[collider]?["node"] is JsonNode n ? (int)n : -1;
            float RadiusOf(int collider) => collider >= 0 && collider < colliders.Count && colliders[collider]?["shape"]?["sphere"]?["radius"] is JsonNode r ? (float)r : -1f;

            var ourIdx = new Dictionary<string, int>();
            var fittedNodes = new HashSet<int>();
            int added = 0;
            foreach (var g in spheres.GroupBy(s => s.Bone))
            {
                if (!bones.TryGetValue(g.Key, out var node)) continue;
                fittedNodes.Add(node);
                int found = -1;
                for (int i = 0; i < cgs.Count && found < 0; i++)
                {
                    var cs = Ints(cgs[i]?["colliders"]);
                    if (cs.Count > 0 && cs.All(c => NodeOf(c) == node) && SameRadii(cs.Select(RadiusOf), g.Select(s => s.R))) found = i;
                }
                if (found < 0)
                {
                    var idx = new JsonArray();
                    foreach (var s in g)
                    {
                        colliders.Add(new JsonObject
                        {
                            ["node"] = node,
                            ["shape"] = new JsonObject { ["sphere"] = new JsonObject { ["offset"] = new JsonArray(s.X, s.Y, s.Z), ["radius"] = s.R } },
                        });
                        idx.Add(colliders.Count - 1);
                    }
                    cgs.Add(new JsonObject { ["name"] = "VRoidPlus " + g.Key, ["colliders"] = idx });
                    found = cgs.Count - 1; added++;
                }
                ourIdx[g.Key] = found;
            }
            if (ourIdx.Count == 0) { info = "no humanoid bones to put colliders on (1.0)"; return false; }
            var ours = new HashSet<int>(ourIdx.Values);
            bool OnFittedBone(int group)
            {
                var cs = group >= 0 && group < cgs.Count ? Ints(cgs[group]?["colliders"]) : new List<int>();
                return cs.Count > 0 && cs.All(c => fittedNodes.Contains(NodeOf(c)));
            }

            int changed = 0;
            var perCat = new Dictionary<string, int>();
            foreach (var s in springs.OfType<JsonObject>())
            {
                var label = new List<string> { (string)s["name"] };
                if (s["joints"] is JsonArray js)
                    label.AddRange(js.Select(j => j?["node"] is JsonNode n ? (int)n : -1).Where(i => i >= 0 && i < names.Length).Select(i => names[i]));
                var cat = Category(label);
                if (!spec.CatBones.TryGetValue(cat, out var want)) continue;
                var before = Ints(s["colliderGroups"]);
                var now = before.Where(i => ours.Contains(i) || !OnFittedBone(i))
                                .Concat(want.Where(ourIdx.ContainsKey).Select(b => ourIdx[b])).Distinct().ToList();
                if (now.SequenceEqual(before)) continue;
                s["colliderGroups"] = new JsonArray(now.Select(i => (JsonNode)i).ToArray());
                changed++;
                perCat[cat] = perCat.TryGetValue(cat, out var c) ? c + 1 : 1;
            }

            // VRoid's own groups on the fitted bones that no spring uses any more, and their colliders: removed.
            var used = new HashSet<int>(springs.OfType<JsonObject>().SelectMany(sp => Ints(sp["colliderGroups"])));
            var drop = new HashSet<int>();
            for (int i = 0; i < cgs.Count; i++) if (!ours.Contains(i) && !used.Contains(i) && OnFittedBone(i)) drop.Add(i);
            int droppedColliders = 0;
            if (drop.Count > 0)
            {
                var gmap = Remap(cgs.Count, drop);
                var keptGroups = new List<JsonNode>();
                for (int i = 0; i < cgs.Count; i++) if (gmap[i] >= 0) keptGroups.Add(GlbSprings.Clone(cgs[i]));
                foreach (var sp in springs.OfType<JsonObject>())
                    if (sp["colliderGroups"] != null)
                        sp["colliderGroups"] = new JsonArray(Ints(sp["colliderGroups"]).Where(i => i >= 0 && i < gmap.Length && gmap[i] >= 0).Select(i => (JsonNode)gmap[i]).ToArray());
                // Colliders no remaining group uses.
                var usedC = new HashSet<int>(keptGroups.SelectMany(g => Ints(g["colliders"])));
                var dropC = new HashSet<int>(Enumerable.Range(0, colliders.Count).Where(i => !usedC.Contains(i)));
                var cmap = Remap(colliders.Count, dropC);
                var keptC = new JsonArray();
                for (int i = 0; i < colliders.Count; i++) if (cmap[i] >= 0) keptC.Add(GlbSprings.Clone(colliders[i]));
                foreach (var g in keptGroups)
                    g["colliders"] = new JsonArray(Ints(g["colliders"]).Where(i => i >= 0 && i < cmap.Length && cmap[i] >= 0).Select(i => (JsonNode)cmap[i]).ToArray());
                sb["colliders"] = keptC;
                sb["colliderGroups"] = new JsonArray(keptGroups.ToArray());
                droppedColliders = dropC.Count;
            }
            info = $"1.0: {added} fitted collider groups added, {changed} springs updated ({string.Join(", ", perCat.Select(kv => $"{kv.Value} {kv.Key}"))}), {drop.Count} unused old groups ({droppedColliders} spheres) removed";
            return added > 0 || changed > 0 || drop.Count > 0;
        }
    }
}
