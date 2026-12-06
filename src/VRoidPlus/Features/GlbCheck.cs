using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace VRoidPlus
{
    /// <summary>
    /// Checks a .vrm (GLB) file for problems that would make another program (VRoid Hub, UniVRM) refuse it,
    /// and lists what VRoid Plus added to it. Used on the file VRoid uploads to VRoid Hub (UploadCheck).
    /// </summary>
    internal static class GlbCheck
    {
        public static string Analyze(byte[] glb)
        {
            var sb = new StringBuilder();
            var problems = new List<string>();
            void P(string s) { if (problems.Count < 40) problems.Add(s); }
            if (glb == null || glb.Length < 20) return "  no file (empty)";
            sb.AppendLine($"  size {glb.Length / 1024} KB");
            if (BitConverter.ToUInt32(glb, 0) != 0x46546C67) return sb + "  PROBLEM: not a GLB file (no 'glTF' header)";
            if (BitConverter.ToUInt32(glb, 4) != 2) P($"GLB version {BitConverter.ToUInt32(glb, 4)} (expected 2)");
            if (BitConverter.ToUInt32(glb, 8) != glb.Length) P($"GLB header length {BitConverter.ToUInt32(glb, 8)} != file length {glb.Length}");
            int jsonLen = (int)BitConverter.ToUInt32(glb, 12);
            if (BitConverter.ToUInt32(glb, 16) != 0x4E4F534A) P("first chunk isn't JSON");
            if (jsonLen % 4 != 0) P($"JSON chunk length {jsonLen} isn't a multiple of 4");
            if (20 + jsonLen > glb.Length) return sb + "  PROBLEM: JSON chunk runs past the end of the file";
            int binAt = 20 + jsonLen, binLen = 0;
            if (binAt + 8 <= glb.Length)
            {
                binLen = (int)BitConverter.ToUInt32(glb, binAt);
                if (BitConverter.ToUInt32(glb, binAt + 4) != 0x004E4942) P("second chunk isn't BIN");
                if (binLen % 4 != 0) P($"BIN chunk length {binLen} isn't a multiple of 4");
                if (binAt + 8 + binLen != glb.Length) P($"BIN chunk ends at {binAt + 8 + binLen}, file is {glb.Length} bytes");
            }
            JsonObject root;
            try { root = JsonNode.Parse(Encoding.UTF8.GetString(glb, 20, jsonLen).TrimEnd(' ', '\0')) as JsonObject; }
            catch (Exception e) { return sb + "  PROBLEM: the JSON doesn't parse: " + e.Message; }
            if (root == null) return sb + "  PROBLEM: the JSON isn't an object";

            var ext = root["extensions"] as JsonObject;
            bool v0 = ext?["VRM"] != null, v1 = ext?["VRMC_vrm"] != null;
            sb.AppendLine($"  format: {(v1 ? "VRM 1.0" : v0 ? "VRM 0.x" : "plain glTF (no VRM data!)")}{(v0 && v1 ? " + 0.x data" : "")}, generator '{(string)root["asset"]?["generator"]}'");
            var used = (root["extensionsUsed"] as JsonArray)?.Select(x => (string)x).ToHashSet() ?? new HashSet<string>();
            var required = (root["extensionsRequired"] as JsonArray)?.Select(x => (string)x).ToList() ?? new List<string>();
            sb.AppendLine($"  extensionsUsed: {string.Join(", ", used)}{(required.Count > 0 ? "; required: " + string.Join(", ", required) : "")}");
            // Every extension in the file must be listed in extensionsUsed.
            var present = new HashSet<string>();
            void Collect(JsonNode n)
            {
                if (n is JsonObject o)
                {
                    if (o["extensions"] is JsonObject e) foreach (var kv in e) present.Add(kv.Key);
                    foreach (var kv in o) if (kv.Key != "extensions") Collect(kv.Value);
                    if (o["extensions"] is JsonObject e2) foreach (var kv in e2) Collect(kv.Value);
                }
                else if (n is JsonArray a) foreach (var x in a) Collect(x);
            }
            Collect(root);
            foreach (var e in present)
                if (!used.Contains(e))
                {
                    if (e == "VRM") sb.AppendLine("  note: 'VRM' (0.x data) isn't in extensionsUsed - VRoid's own 0.x files are like this, harmless");
                    else P($"extension {e} is used but not in extensionsUsed");
                }
            foreach (var e in required) if (!present.Contains(e)) P($"extension {e} is required but not used");

            var nodes = root["nodes"] as JsonArray ?? new JsonArray();
            int N = nodes.Count;
            bool NodeOk(JsonNode i) => i is JsonValue v && v.TryGetValue<int>(out var k) && k >= 0 && k < N;
            string Name(int i) => i >= 0 && i < N ? (string)nodes[i]?["name"] ?? $"#{i}" : $"#{i}";

            // buffers / views / accessors
            var buffers = root["buffers"] as JsonArray ?? new JsonArray();
            if (buffers.Count != 1) P($"{buffers.Count} buffers (VRoid writes 1)");
            long bufLen = buffers.Count > 0 ? (long?)buffers[0]?["byteLength"] ?? 0 : 0;
            if (bufLen > binLen) P($"buffer byteLength {bufLen} > BIN chunk {binLen}");
            var views = root["bufferViews"] as JsonArray ?? new JsonArray();
            for (int i = 0; i < views.Count; i++)
            {
                var v = views[i];
                long off = (long?)v?["byteOffset"] ?? 0, len = (long?)v?["byteLength"] ?? 0;
                if (off + len > bufLen) P($"bufferView {i} runs past the buffer ({off}+{len} > {bufLen})");
            }
            var accessors = root["accessors"] as JsonArray ?? new JsonArray();
            for (int i = 0; i < accessors.Count; i++)
            {
                var a = accessors[i];
                if (a?["bufferView"] is not JsonNode bvn) continue;
                int bv = (int)bvn;
                if (bv < 0 || bv >= views.Count) { P($"accessor {i} uses missing bufferView {bv}"); continue; }
                int comp = ((int?)a["componentType"] ?? 5126) switch { 5120 or 5121 => 1, 5122 or 5123 => 2, _ => 4 };
                int nComp = ((string)a["type"]) switch { "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT4" => 16, "MAT3" => 9, "MAT2" => 4, _ => 1 };
                long count = (long?)a["count"] ?? 0, off = (long?)a["byteOffset"] ?? 0;
                long stride = (long?)views[bv]?["byteStride"] ?? comp * nComp;
                long need = count == 0 ? 0 : off + stride * (count - 1) + comp * nComp;
                if (need > ((long?)views[bv]?["byteLength"] ?? 0)) P($"accessor {i} reads past its bufferView ({need} > {(long?)views[bv]?["byteLength"]})");
                if (off % comp != 0) P($"accessor {i} byteOffset {off} isn't aligned to {comp}");
            }

            // node tree
            var parent = new int[N];
            for (int i = 0; i < N; i++) parent[i] = -1;
            for (int i = 0; i < N; i++)
                if (nodes[i]?["children"] is JsonArray ch)
                    foreach (var c in ch)
                    {
                        if (!NodeOk(c)) { P($"node '{Name(i)}' has a missing child {c}"); continue; }
                        int k = (int)c;
                        if (parent[k] >= 0) P($"node '{Name(k)}' has two parents ('{Name(parent[k])}' and '{Name(i)}')");
                        else parent[k] = i;
                    }
            for (int i = 0; i < N; i++)
            {
                int steps = 0, p = parent[i];
                while (p >= 0 && steps++ <= N) p = parent[p];
                if (steps > N) { P($"node '{Name(i)}' is in a loop of parents"); break; }
            }
            var dup = nodes.Select((n, i) => (string)n?["name"] ?? "").Where(s => s.Length > 0).GroupBy(s => s).Where(g => g.Count() > 1).Select(g => $"{g.Key} x{g.Count()}").ToList();
            if (dup.Count > 0) P($"{dup.Count} node names are used more than once (UniVRM needs unique bone names): {string.Join(", ", dup.Take(10))}");
            foreach (var s in root["scenes"] as JsonArray ?? new JsonArray())
                foreach (var n in s?["nodes"] as JsonArray ?? new JsonArray())
                    if (!NodeOk(n)) P($"scene lists a missing node {n}");
                    else if (parent[(int)n] >= 0) P($"scene root '{Name((int)n)}' also has a parent");
            int si = 0;
            foreach (var s in root["skins"] as JsonArray ?? new JsonArray())
            {
                foreach (var j in s?["joints"] as JsonArray ?? new JsonArray()) if (!NodeOk(j)) P($"skin {si} has a missing joint {j}");
                si++;
            }
            for (int i = 0; i < N; i++)
            {
                var n = nodes[i];
                foreach (var key in new[] { "translation", "rotation", "scale" })
                    if (n?[key] is JsonArray arr && arr.Any(x => x == null || double.IsNaN((double)x) || double.IsInfinity((double)x))) P($"node '{Name(i)}' has an invalid {key}");
                if (n?["rotation"] is JsonArray r && r.Count == 4)
                {
                    double l = Math.Sqrt(r.Sum(x => (double)x * (double)x));
                    if (Math.Abs(l - 1) > 0.01) P($"node '{Name(i)}' rotation isn't unit length ({l:F3})");
                }
            }

            // springs and colliders
            int ours = 0;
            var added = new List<string>();
            if (ext?["VRMC_springBone"] is JsonObject sp)
            {
                var colliders = sp["colliders"] as JsonArray ?? new JsonArray();
                for (int i = 0; i < colliders.Count; i++) if (!NodeOk(colliders[i]?["node"])) P($"spring collider {i} has a missing node");
                var groups = sp["colliderGroups"] as JsonArray ?? new JsonArray();
                for (int g = 0; g < groups.Count; g++)
                {
                    foreach (var c in groups[g]?["colliders"] as JsonArray ?? new JsonArray())
                        if (c == null || (int)c < 0 || (int)c >= colliders.Count) P($"collider group {g} lists a missing collider {c}");
                    if (((string)groups[g]?["name"] ?? "").StartsWith("VRoidPlus")) ours++;
                }
                var springs = sp["springs"] as JsonArray ?? new JsonArray();
                int ourSprings = 0, joints = 0;
                for (int s = 0; s < springs.Count; s++)
                {
                    var js = springs[s]?["joints"] as JsonArray ?? new JsonArray();
                    joints += js.Count;
                    if (((string)springs[s]?["name"] ?? "").StartsWith("VRoidPlus")) ourSprings++;
                    int prev = -1;
                    foreach (var j in js)
                    {
                        if (!NodeOk(j?["node"])) { P($"spring {s} has a missing joint node"); prev = -1; continue; }
                        int k = (int)j["node"];
                        if (prev >= 0 && parent[k] != prev) P($"spring '{(string)springs[s]?["name"]}': joint '{Name(k)}' isn't a child of the joint before it ('{Name(prev)}')");
                        prev = k;
                    }
                    foreach (var g in springs[s]?["colliderGroups"] as JsonArray ?? new JsonArray())
                        if (g == null || (int)g < 0 || (int)g >= groups.Count) P($"spring {s} lists a missing collider group {g}");
                    if (springs[s]?["center"] is JsonNode c && !NodeOk(c)) P($"spring {s} has a missing center node");
                }
                sb.AppendLine($"  springs: {springs.Count} ({joints} joints, {colliders.Count} colliders, {groups.Count} collider groups)");
                if (ourSprings > 0) added.Add($"{ourSprings} spring(s)");
            }
            if (ext?["VRM"]?["secondaryAnimation"] is JsonObject sa)
            {
                var cgs = sa["colliderGroups"] as JsonArray ?? new JsonArray();
                for (int g = 0; g < cgs.Count; g++) if (!NodeOk(cgs[g]?["node"])) P($"0.x collider group {g} has a missing node");
                var bgs = sa["boneGroups"] as JsonArray ?? new JsonArray();
                int ourGroups = 0;
                for (int b = 0; b < bgs.Count; b++)
                {
                    foreach (var n in bgs[b]?["bones"] as JsonArray ?? new JsonArray()) if (!NodeOk(n)) P($"0.x spring group {b} has a missing bone {n}");
                    foreach (var c in bgs[b]?["colliderGroups"] as JsonArray ?? new JsonArray())
                        if (c == null || (int)c < 0 || (int)c >= cgs.Count) P($"0.x spring group {b} lists a missing collider group {c}");
                    if (((string)bgs[b]?["comment"] ?? "").StartsWith("VRoidPlus")) ourGroups++;
                }
                sb.AppendLine($"  0.x springs: {bgs.Count} groups, {cgs.Count} collider groups");
                if (ourGroups > 0) added.Add($"{ourGroups} 0.x spring group(s)");
            }
            if (ours > 0) added.Add($"{ours} collider group(s)");
            int constraints = 0;
            for (int i = 0; i < N; i++)
            {
                var c = nodes[i]?["extensions"]?["VRMC_node_constraint"]?["constraint"] as JsonObject;
                if (c == null) continue;
                constraints++;
                foreach (var kv in c)
                {
                    var src = kv.Value?["source"];
                    if (!NodeOk(src)) P($"constraint on '{Name(i)}' has a missing source");
                    else if ((int)src == i) P($"constraint on '{Name(i)}' uses itself as source");
                }
            }
            if (constraints > 0) added.Add($"{constraints} node constraint(s)");
            int jiggleNodes = nodes.Count(n => ((string)n?["name"] ?? "").Contains("Jiggle"));
            if (jiggleNodes > 0) added.Add($"{jiggleNodes} jiggle bone(s)");
            int ourMats = (root["materials"] as JsonArray ?? new JsonArray()).Count(m => m?["extras"]?["VRoidPlus"] != null || ((string)m?["name"] ?? "").Contains("VRoidPlus"));
            int ourImages = (root["images"] as JsonArray ?? new JsonArray()).Count(m => ((string)m?["name"] ?? "").Contains("VRoidPlus"));
            if (ourImages > 0) added.Add($"{ourImages} image(s) (material masks/shine)");
            if (ourMats > 0) added.Add($"{ourMats} material(s) marked");
            sb.AppendLine($"  {N} nodes, {(root["meshes"] as JsonArray)?.Count ?? 0} meshes, {(root["materials"] as JsonArray)?.Count ?? 0} materials, {(root["images"] as JsonArray)?.Count ?? 0} images");
            sb.AppendLine("  added by VRoid Plus: " + (added.Count > 0 ? string.Join(", ", added) : "nothing found"));
            sb.AppendLine(problems.Count == 0 ? "  structure: no problems found" : $"  PROBLEMS ({problems.Count}):");
            foreach (var p in problems) sb.AppendLine("    - " + p);
            return sb.ToString().TrimEnd();
        }
    }
}
