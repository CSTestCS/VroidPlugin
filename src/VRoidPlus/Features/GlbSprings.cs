using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace VRoidPlus
{
    /// <summary>
    /// Registers the plugin's physics chains as real VRM 1.0 spring bones (VRMC_springBone) in an exported .vrm.
    /// VRoid's exporter writes every bone, ours included, but builds the spring list from its own data, so our
    /// chains would end up as plain bones that no app moves. This adds one spring per chain, with the same
    /// settings and colliders as VRoid's skirt springs. Works on the finished GLB bytes; nothing is added twice.
    /// </summary>
    internal static class GlbSprings
    {
        private const uint Magic = 0x46546C67;     // "glTF"
        private const uint JsonChunk = 0x4E4F534A; // "JSON"

        /// <summary>The JSON of a GLB file, or null.</summary>
        internal static JsonObject ParseJson(byte[] glb, out int jsonLen)
        {
            jsonLen = 0;
            if (glb == null || glb.Length < 20 || BitConverter.ToUInt32(glb, 0) != Magic) return null;
            jsonLen = (int)BitConverter.ToUInt32(glb, 12);
            if (BitConverter.ToUInt32(glb, 16) != JsonChunk || 20 + jsonLen > glb.Length) return null;
            return JsonNode.Parse(Encoding.UTF8.GetString(glb, 20, jsonLen)) as JsonObject;
        }

        internal static JsonNode Clone(JsonNode n) => n == null ? null : JsonNode.Parse(n.ToJsonString());

        /// <summary>Returns the new file, or null when nothing needed adding. <paramref name="info"/> says what happened.</summary>
        public static byte[] AddChains(byte[] glb, IReadOnlyCollection<string> chainRoots, out string info)
        {
            info = "";
            if (glb == null || glb.Length < 20 || BitConverter.ToUInt32(glb, 0) != Magic) { info = "not a GLB"; return null; }
            if (chainRoots == null || chainRoots.Count == 0) { info = "no plugin chains this session"; return null; }
            int jsonLen = (int)BitConverter.ToUInt32(glb, 12);
            if (BitConverter.ToUInt32(glb, 16) != JsonChunk || 20 + jsonLen > glb.Length) { info = "no JSON chunk"; return null; }
            var root = JsonNode.Parse(Encoding.UTF8.GetString(glb, 20, jsonLen)) as JsonObject;
            if (root?["nodes"] is not JsonArray nodes) { info = "no nodes"; return null; }

            var names = nodes.Select(n => (string)n?["name"] ?? "").ToArray();
            var children = nodes.Select(n => (n?["children"] as JsonArray)?.Select(c => (int)c).ToArray() ?? Array.Empty<int>()).ToArray();
            var parent = Enumerable.Repeat(-1, nodes.Count).ToArray();
            for (int i = 0; i < children.Length; i++) foreach (var c in children[i]) if (c >= 0 && c < parent.Length) parent[c] = i;

            static string Strip(string n) { var i = n.IndexOf("transferable_", StringComparison.Ordinal); return i >= 0 ? n.Substring(i + 13) : n; }
            var patterns = chainRoots.Select(Strip).Distinct().Select(r => new Regex("^" + Regex.Escape(r) + @"(_\d+)?$")).ToList();
            bool IsOurRoot(int i) => patterns.Any(p => p.IsMatch(Strip(names[i])));

            var exts = root["extensions"] as JsonObject;
            if (exts?["VRMC_springBone"] is not JsonObject sb)
            {
                // VRM 0.x (VRoid exports 0.x first and converts it to 1.0 afterwards): add the chains to
                // secondaryAnimation; the conversion then turns them into 1.0 springs like VRoid's own.
                if (exts?["VRM"] is JsonObject vrm0) return AddVrm0(glb, jsonLen, root, vrm0, names, children, IsOurRoot, out info);
                info = "no spring bone data in the file (not a VRM)";
                return null;
            }
            var springs = sb["springs"] as JsonArray;
            if (springs == null) sb["springs"] = springs = new JsonArray();

            var inSpring = new HashSet<int>();
            foreach (var s in springs)
                if (s?["joints"] is JsonArray js) foreach (var j in js) if (j?["node"] != null) inSpring.Add((int)j["node"]);

            // VRoid's skirt spring is the template (settings + colliders); any spring if there's no skirt.
            var template = springs.OfType<JsonObject>()
                .OrderByDescending(s => TemplateScore((string)s["name"], (s["joints"] as JsonArray)?.Select(j => j?["node"] is JsonNode n ? (int)n : -1), names, s["colliderGroups"] is JsonArray cg && cg.Count > 0))
                .FirstOrDefault();
            var tJoint = (template?["joints"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();

            var ours = new HashSet<int>();
            int added = 0;
            for (int i = 0; i < names.Length; i++)
            {
                if (inSpring.Contains(i) || ours.Contains(i)) continue;
                if (!IsOurRoot(i)) continue;
                var n = Strip(names[i]);
                // Walk the chain down: each of our joints has exactly one child (the next joint, then the _end tip).
                var chain = new List<int> { i };
                for (int cur = i; children[cur].Length == 1 && chain.Count < 64;)
                {
                    cur = children[cur][0];
                    if (inSpring.Contains(cur)) break;
                    chain.Add(cur);
                }
                if (chain.Count < 2) continue;

                var joints = new JsonArray();
                for (int k = 0; k < chain.Count; k++)
                {
                    var j = new JsonObject { ["node"] = chain[k] };
                    if (k < chain.Count - 1)   // the last node is the tail: position only, like VRoid's
                    {
                        j["hitRadius"] = Clone(tJoint?["hitRadius"]) ?? 0.02;
                        j["stiffness"] = Clone(tJoint?["stiffness"]) ?? 0.17;
                        j["gravityPower"] = Clone(tJoint?["gravityPower"]) ?? 0;
                        j["gravityDir"] = Clone(tJoint?["gravityDir"]) ?? new JsonArray(0, -1, 0);
                        j["dragForce"] = Clone(tJoint?["dragForce"]) ?? 0.26;
                    }
                    joints.Add(j);
                    ours.Add(chain[k]);
                }
                var spring = new JsonObject
                {
                    ["name"] = n.Contains("Tie") ? "Tie" : n.Contains("TopsHem") ? "TopsHem" : (string)template?["name"] ?? "Skirt",
                    ["joints"] = joints,
                };
                if (template?["colliderGroups"] != null) spring["colliderGroups"] = Clone(template["colliderGroups"]);
                if (template?["center"] != null) spring["center"] = Clone(template["center"]);
                springs.Add(spring);
                added++;
            }
            if (added == 0) { info = "no unregistered plugin chains found in the file"; return null; }

            info = $"added {added} spring{(added == 1 ? "" : "s")} ({ours.Count} joints) for the plugin's physics chains";
            return Rebuild(glb, jsonLen, root);
        }

        private static byte[] AddVrm0(byte[] glb, int jsonLen, JsonObject root, JsonObject vrm0, string[] names, int[][] children, Func<int, bool> isOurRoot, out string info)
        {
            var sec = vrm0["secondaryAnimation"] as JsonObject;
            if (sec == null) vrm0["secondaryAnimation"] = sec = new JsonObject();
            var groups = sec["boneGroups"] as JsonArray;
            if (groups == null) sec["boneGroups"] = groups = new JsonArray();
            if (sec["colliderGroups"] == null) sec["colliderGroups"] = new JsonArray();

            // Every node a group already moves (its roots and everything under them).
            var covered = new HashSet<int>();
            void Cover(int n) { if (n < 0 || n >= children.Length || !covered.Add(n)) return; foreach (var c in children[n]) Cover(c); }
            foreach (var g in groups.OfType<JsonObject>())
                if (g["bones"] is JsonArray bs) foreach (var b in bs) if (b != null) Cover((int)b);

            var template = groups.OfType<JsonObject>()
                .OrderByDescending(g => TemplateScore((string)g["comment"], (g["bones"] as JsonArray)?.Select(b => b != null ? (int)b : -1), names, g["colliderGroups"] is JsonArray cg && cg.Count > 0))
                .FirstOrDefault();
            var roots = new JsonArray();
            int count = 0;
            for (int i = 0; i < names.Length; i++)
            {
                if (covered.Contains(i) || !isOurRoot(i) || children[i].Length == 0) continue;
                roots.Add(i); Cover(i); count++;
            }
            if (count == 0) { info = "no unregistered plugin chains found in the file (0.x)"; return null; }
            var group = new JsonObject
            {
                ["comment"] = "VRoidPlus clothing",
                ["stiffiness"] = Clone(template?["stiffiness"]) ?? 0.5,
                ["gravityPower"] = Clone(template?["gravityPower"]) ?? 0,
                ["gravityDir"] = Clone(template?["gravityDir"]) ?? new JsonObject { ["x"] = 0, ["y"] = -1, ["z"] = 0 },
                ["dragForce"] = Clone(template?["dragForce"]) ?? 0.4,
                ["center"] = Clone(template?["center"]) ?? -1,
                ["hitRadius"] = Clone(template?["hitRadius"]) ?? 0.02,
                ["bones"] = roots,
                ["colliderGroups"] = Clone(template?["colliderGroups"]) ?? new JsonArray(),
            };
            groups.Add(group);
            info = $"added {count} chains to the VRM 0.x physics (template: {(template?["comment"] ?? "none")})";
            return Rebuild(glb, jsonLen, root);
        }

        /// <summary>
        /// Registers the plugin's butt/thigh jiggle bones as springs of their own: their settings (very stiff,
        /// damped, no gravity) and no colliders. Returns the new file, or null when nothing needed adding.
        /// </summary>
        public static byte[] AddJiggle(byte[] glb, IReadOnlyCollection<string> roots, float stiffness, float drag, float hitRadius, out string info)
        {
            info = "";
            var root = ParseJson(glb, out var jsonLen);
            if (root?["nodes"] is not JsonArray nodes) { info = "not a GLB"; return null; }
            if (roots == null || roots.Count == 0) { info = "no jiggle bones"; return null; }
            var names = nodes.Select(n => (string)n?["name"] ?? "").ToArray();
            var children = nodes.Select(n => (n?["children"] as JsonArray)?.Select(c => (int)c).ToArray() ?? Array.Empty<int>()).ToArray();
            var patterns = roots.Distinct().Select(r => new Regex("^" + Regex.Escape(r) + @"(_\d+)?$")).ToList();
            var found = Enumerable.Range(0, names.Length).Where(i => patterns.Any(p => p.IsMatch(names[i])) && children[i].Length > 0).ToList();
            if (found.Count == 0) { info = "the jiggle bones aren't in the file"; return null; }
            var exts = root["extensions"] as JsonObject;
            if (exts?["VRMC_springBone"] is JsonObject sb)
            {
                var springs = sb["springs"] as JsonArray;
                if (springs == null) sb["springs"] = springs = new JsonArray();
                var inSpring = new HashSet<int>(springs.OfType<JsonObject>().SelectMany(sp => (sp["joints"] as JsonArray)?.Select(j => j?["node"] is JsonNode n ? (int)n : -1) ?? Enumerable.Empty<int>()));
                int added = 0;
                foreach (var i in found.Where(i => !inSpring.Contains(i)))
                {
                    var joints = new JsonArray
                    {
                        new JsonObject
                        {
                            ["node"] = i, ["hitRadius"] = hitRadius, ["stiffness"] = stiffness, ["gravityPower"] = 0,
                            ["gravityDir"] = new JsonArray(0, -1, 0), ["dragForce"] = drag,
                        },
                    };
                    for (int cur = i; children[cur].Length == 1 && joints.Count < 8;) { cur = children[cur][0]; joints.Add(new JsonObject { ["node"] = cur }); }
                    if (joints.Count < 2) joints.Add(new JsonObject { ["node"] = children[i][0] });
                    springs.Add(new JsonObject { ["name"] = "VRoidPlus jiggle", ["joints"] = joints });
                    added++;
                }
                if (added == 0) { info = "jiggle already registered (1.0)"; return null; }
                info = $"added {added} jiggle springs (1.0)";
                return Rebuild(glb, jsonLen, root);
            }
            if (exts?["VRM"] is JsonObject vrm0)
            {
                var sec = vrm0["secondaryAnimation"] as JsonObject;
                if (sec == null) vrm0["secondaryAnimation"] = sec = new JsonObject();
                var groups = sec["boneGroups"] as JsonArray;
                if (groups == null) sec["boneGroups"] = groups = new JsonArray();
                if (sec["colliderGroups"] == null) sec["colliderGroups"] = new JsonArray();
                var covered = new HashSet<int>();
                void Cover(int n) { if (n < 0 || n >= children.Length || !covered.Add(n)) return; foreach (var c in children[n]) Cover(c); }
                foreach (var g in groups.OfType<JsonObject>()) if (g["bones"] is JsonArray bs) foreach (var b in bs) if (b != null) Cover((int)b);
                var add = found.Where(i => !covered.Contains(i)).ToList();
                if (add.Count == 0) { info = "jiggle already registered (0.x)"; return null; }
                groups.Add(new JsonObject
                {
                    ["comment"] = "VRoidPlus jiggle",
                    ["stiffiness"] = stiffness, ["gravityPower"] = 0,
                    ["gravityDir"] = new JsonObject { ["x"] = 0, ["y"] = -1, ["z"] = 0 },
                    ["dragForce"] = drag, ["center"] = -1, ["hitRadius"] = hitRadius,
                    ["bones"] = new JsonArray(add.Select(i => (JsonNode)i).ToArray()),
                    ["colliderGroups"] = new JsonArray(),
                });
                info = $"added {add.Count} jiggle bones (0.x)";
                return Rebuild(glb, jsonLen, root);
            }
            info = "no spring bone data";
            return null;
        }

        /// <summary>True for a VRM 1.0 file (spring bones in VRMC_springBone).</summary>
        public static bool IsVrm1(byte[] glb) => (ParseJson(glb, out _)?["extensions"] as JsonObject)?["VRMC_springBone"] != null;

        /// <summary>
        /// Jiggle bones driven by hidden springs (VRM 1.0 only): registers each group of drivers as springs with
        /// its own settings, and gives each driven bone a VRMC_node_constraint pointing at its driver: "roll"
        /// (turn about its own Y only, e.g. the thighs' twist) or "rotation" (the driver's whole deflection,
        /// e.g. the butt). Running it again adds nothing.
        /// </summary>
        public static byte[] AddConstraintRig(byte[] glb, IReadOnlyList<(IReadOnlyCollection<string> drivers, float stiffness, float drag)> springs,
                                              IReadOnlyList<(string dst, string src, string kind, float weight)> links, float hitRadius, out string info)
        {
            info = "";
            if (!IsVrm1(glb)) { info = "not VRM 1.0 (no constraints)"; return null; }
            var cur = glb;
            var notes = new List<string>();
            foreach (var (drivers, stiffness, drag) in springs)
            {
                if (drivers == null || drivers.Count == 0) continue;
                var r = AddJiggle(cur, drivers, stiffness, drag, hitRadius, out var si);
                notes.Add(si);
                if (r != null) cur = r;
            }
            var root = ParseJson(cur, out var jsonLen);
            var nodes = (JsonArray)root["nodes"];
            var names = nodes.Select(n => (string)n?["name"] ?? "").ToArray();
            int Find(string nm)
            {
                var re = new Regex("^" + Regex.Escape(nm) + @"(_\d+)?$");
                for (int i = 0; i < names.Length; i++) if (re.IsMatch(names[i])) return i;
                return -1;
            }
            int added = 0;
            foreach (var (dstName, srcName, kind, weight) in links)
            {
                int dst = Find(dstName), src = Find(srcName);
                if (dst < 0 || src < 0 || nodes[dst] is not JsonObject node) continue;
                var ext = node["extensions"] as JsonObject;
                if (ext == null) node["extensions"] = ext = new JsonObject();
                if (ext["VRMC_node_constraint"] != null) continue;
                var c = new JsonObject { ["source"] = src, ["weight"] = Math.Clamp(weight, 0f, 1f) };
                if (kind == "roll") c["rollAxis"] = "Y";
                ext["VRMC_node_constraint"] = new JsonObject { ["specVersion"] = "1.0", ["constraint"] = new JsonObject { [kind] = c } };
                added++;
            }
            if (added > 0)
            {
                var used = root["extensionsUsed"] as JsonArray;
                if (used == null) root["extensionsUsed"] = used = new JsonArray();
                if (!used.Any(u => (string)u == "VRMC_node_constraint")) used.Add("VRMC_node_constraint");
            }
            notes.Add($"{added} constraints");
            info = string.Join("; ", notes);
            if (added == 0) return ReferenceEquals(cur, glb) ? null : cur;
            return Rebuild(cur, jsonLen, root);
        }

        private static readonly Regex VRoidSkirtBone = new(@"(^|transferable_)J_Sec_[LRC]_Skirt", RegexOptions.Compiled);

        /// <summary>
        /// How well a spring/bone group suits as the template for the plugin's chains: VRoid's own skirt physics
        /// (settings and body colliders). Not a coat's "CoatSkirt" bones, which VRoid gives no colliders and no
        /// drag - copied onto a whole skirt ring, those make it swing wildly through the body.
        /// </summary>
        private static int TemplateScore(string label, IEnumerable<int> nodes, string[] names, bool hasColliders)
        {
            label ??= "";
            if (label == "VRoidPlus clothing" || label == "VRoidPlus jiggle") return -1000;
            int score = 0;
            if (string.Equals(label, "Skirt", StringComparison.OrdinalIgnoreCase)) score += 100;
            else if (label.IndexOf("Skirt", StringComparison.OrdinalIgnoreCase) >= 0) score += 5;
            if (nodes != null && nodes.Any(n => n >= 0 && n < names.Length && VRoidSkirtBone.IsMatch(names[n]))) score += 50;
            if (hasColliders) score += 20;
            return score;
        }

        internal static byte[] Rebuild(byte[] glb, int jsonLen, JsonObject root)
        {
            // Rebuild the GLB with the new JSON (padded with spaces to 4 bytes) and the original remaining chunks.
            var json = Encoding.UTF8.GetBytes(root.ToJsonString());
            int pad = (4 - json.Length % 4) % 4;
            int rest = glb.Length - (20 + jsonLen);
            var outLen = 12 + 8 + json.Length + pad + rest;
            using var ms = new MemoryStream(outLen);
            using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                w.Write(Magic); w.Write(BitConverter.ToUInt32(glb, 4)); w.Write((uint)outLen);
                w.Write((uint)(json.Length + pad)); w.Write(JsonChunk);
                w.Write(json); for (int p = 0; p < pad; p++) w.Write((byte)0x20);
                w.Write(glb, 20 + jsonLen, rest);
            }
            return ms.ToArray();
        }
    }
}
