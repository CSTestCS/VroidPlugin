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

        private static JsonNode Clone(JsonNode n) => n == null ? null : JsonNode.Parse(n.ToJsonString());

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

            var exts = root["extensions"] as JsonObject;
            if (exts == null) root["extensions"] = exts = new JsonObject();
            var sb = exts["VRMC_springBone"] as JsonObject;
            if (sb == null)
            {
                exts["VRMC_springBone"] = sb = new JsonObject { ["specVersion"] = "1.0" };
                var used = root["extensionsUsed"] as JsonArray;
                if (used == null) root["extensionsUsed"] = used = new JsonArray();
                if (!used.Any(u => (string)u == "VRMC_springBone")) used.Add("VRMC_springBone");
            }
            var springs = sb["springs"] as JsonArray;
            if (springs == null) sb["springs"] = springs = new JsonArray();

            var inSpring = new HashSet<int>();
            foreach (var s in springs)
                if (s?["joints"] is JsonArray js) foreach (var j in js) if (j?["node"] != null) inSpring.Add((int)j["node"]);

            // VRoid's skirt spring is the template (settings + colliders); any spring if there's no skirt.
            var template = springs.OfType<JsonObject>().FirstOrDefault(s => ((string)s["name"] ?? "").IndexOf("Skirt", StringComparison.OrdinalIgnoreCase) >= 0)
                        ?? springs.OfType<JsonObject>().FirstOrDefault();
            var tJoint = (template?["joints"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();

            static string Strip(string n) { var i = n.IndexOf("transferable_", StringComparison.Ordinal); return i >= 0 ? n.Substring(i + 13) : n; }
            var ours = new HashSet<int>();
            var patterns = chainRoots.Select(Strip).Distinct().Select(r => new Regex("^" + Regex.Escape(r) + @"(_\d+)?$")).ToList();
            int added = 0;
            for (int i = 0; i < names.Length; i++)
            {
                if (inSpring.Contains(i) || ours.Contains(i)) continue;
                var n = Strip(names[i]);
                if (!patterns.Any(p => p.IsMatch(n))) continue;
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
            info = $"added {added} spring{(added == 1 ? "" : "s")} ({ours.Count} joints) for the plugin's physics chains";
            return ms.ToArray();
        }
    }
}
