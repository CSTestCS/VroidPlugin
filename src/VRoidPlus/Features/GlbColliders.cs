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
            /// <summary>VRM humanoid bone name ("hips", "leftUpperLeg"...), offset from the bone in the model's
            /// axes (Unity: x right, y up, z forward; bones are axis-aligned in VRoid's exports), radius.</summary>
            public readonly List<(string Bone, float X, float Y, float Z, float R)> Spheres = new();
            /// <summary>Category -> the bones whose colliders its springs get (only enabled categories).</summary>
            public readonly Dictionary<string, HashSet<string>> CatBones = new();
        }

        /// <summary>Same categories as the Physics tab, from the names of what a spring moves.</summary>
        public static string Category(IEnumerable<string> names)
        {
            var all = string.Join(" ", names.Where(n => n != null));
            bool Has(params string[] words) => words.Any(w => all.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);
            if (Has("Hair")) return "hair";
            if (Has("Bust", "Breast")) return "bust";
            if (Has("Skirt", "Dress", "Onepiece", "Coat", "Cape", "Robe", "Hem")) return "skirt";
            return "other";
        }

        public static byte[] Apply(byte[] glb, Spec spec, out string info)
        {
            info = "";
            if (spec == null || spec.Spheres.Count == 0 || spec.CatBones.Count == 0) { info = "fitted collisions off"; return null; }
            var root = GlbSprings.ParseJson(glb, out var jsonLen);
            if (root?["nodes"] is not JsonArray nodes) { info = "not a GLB"; return null; }
            var names = nodes.Select(n => (string)n?["name"] ?? "").ToArray();
            var exts = root["extensions"] as JsonObject;
            bool changed;
            if (exts?["VRMC_springBone"] is JsonObject sb) changed = Vrm1(exts, sb, names, spec, out info);
            else if (exts?["VRM"] is JsonObject vrm0) changed = Vrm0(vrm0, names, spec, out info);
            else { info = "no spring bone data"; return null; }
            return changed ? GlbSprings.Rebuild(glb, jsonLen, root) : null;
        }

        private static bool SameRadii(IEnumerable<float> have, IEnumerable<float> want)
        {
            var a = have.ToList(); var b = want.ToList();
            return a.Count == b.Count && a.Zip(b, (x, y) => Math.Abs(x - y) < 1e-5f).All(x => x);
        }

        private static List<int> Ints(JsonNode n) => (n as JsonArray)?.Where(x => x != null).Select(x => (int)x).ToList() ?? new List<int>();

        // ------------------------------------------------------------------ VRM 0.x (Z is reversed)

        private static bool Vrm0(JsonObject vrm, string[] names, Spec spec, out string info)
        {
            var bones = new Dictionary<string, int>();
            if (vrm["humanoid"]?["humanBones"] is JsonArray hb)
                foreach (var b in hb.OfType<JsonObject>())
                    if (b["bone"] != null && b["node"] != null) bones[(string)b["bone"]] = (int)b["node"];
            var sec = vrm["secondaryAnimation"] as JsonObject;
            if (sec == null) vrm["secondaryAnimation"] = sec = new JsonObject();
            var cgs = sec["colliderGroups"] as JsonArray;
            if (cgs == null) sec["colliderGroups"] = cgs = new JsonArray();
            var groups = sec["boneGroups"] as JsonArray ?? new JsonArray();

            var ourIdx = new Dictionary<string, int>();
            var fittedNodes = new HashSet<int>();
            int added = 0;
            foreach (var g in spec.Spheres.GroupBy(s => s.Bone))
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
                        arr.Add(new JsonObject { ["offset"] = new JsonObject { ["x"] = s.X, ["y"] = s.Y, ["z"] = -s.Z }, ["radius"] = s.R });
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
            info = $"0.x: {added} fitted collider groups added, {springs} physics groups updated ({string.Join(", ", perCat.Select(kv => $"{kv.Value} {kv.Key}"))})";
            return added > 0 || springs > 0;
        }

        // ------------------------------------------------------------------ VRM 1.0 (X is reversed)

        private static bool Vrm1(JsonObject exts, JsonObject sb, string[] names, Spec spec, out string info)
        {
            var bones = new Dictionary<string, int>();
            if (exts["VRMC_vrm"]?["humanoid"]?["humanBones"] is JsonObject hb)
                foreach (var kv in hb)
                    if (kv.Value?["node"] != null) bones[kv.Key] = (int)kv.Value["node"];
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
            foreach (var g in spec.Spheres.GroupBy(s => s.Bone))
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
                            ["shape"] = new JsonObject { ["sphere"] = new JsonObject { ["offset"] = new JsonArray(-s.X, s.Y, s.Z), ["radius"] = s.R } },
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
            info = $"1.0: {added} fitted collider groups added, {changed} springs updated ({string.Join(", ", perCat.Select(kv => $"{kv.Value} {kv.Key}"))})";
            return added > 0 || changed > 0;
        }
    }
}
