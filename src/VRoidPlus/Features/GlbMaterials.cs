using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace VRoidPlus
{
    /// <summary>One material's adjustments (Materials tab). Saved with the .vroid file.</summary>
    public class MaterialRule
    {
        /// <summary>Stable key: "mat:" + the material's name (see ClothPhysics.KeyOf).</summary>
        public string Key = "";
        /// <summary>1 = as VRoid made it; lower = see-through.</summary>
        public float Opacity = 1f;
        /// <summary>Glow: 0 = none. The material glows in its own texture's colours, tinted by GlowColor.</summary>
        public float Glow = 0f;
        public float[] GlowColor = { 1f, 1f, 1f };
        /// <summary>Metallic shine: 0 = none (a reflective "matcap" added on top).</summary>
        public float Shine = 0f;
        public float[] ShineColor = { 1f, 1f, 1f };
        /// <summary>Rim light: 0 = none.</summary>
        public float Rim = 0f;
        public float[] RimColor = { 1f, 1f, 1f };
        /// <summary>Mask images (stored copies, PNG): white = the effect applies, black = it doesn't.</summary>
        public string OpacityMask, GlowMask, ShineMask;

        public bool IsEmpty => Opacity >= 0.999f && Glow <= 0.001f && Shine <= 0.001f && Rim <= 0.001f;

        public string Signature =>
            $"{Opacity:F3}|{Glow:F3}|{string.Join(",", GlowColor.Select(c => c.ToString("F3")))}|{Shine:F3}|{string.Join(",", ShineColor.Select(c => c.ToString("F3")))}|" +
            $"{Rim:F3}|{string.Join(",", RimColor.Select(c => c.ToString("F3")))}|{OpacityMask}|{GlowMask}|{ShineMask}";

        /// <summary>"mat:name#2" -> "mat:name" (the key every copy of a shared name had before 0.1.46).</summary>
        public static string BaseOf(string key)
        {
            int h = key.LastIndexOf('#');
            return h > 4 ? key.Substring(0, h) : key;
        }

        public MaterialRule CopyAs(string key) => new MaterialRule
        {
            Key = key, Opacity = Opacity, Glow = Glow, GlowColor = (float[])GlowColor.Clone(), Shine = Shine, ShineColor = (float[])ShineColor.Clone(),
            Rim = Rim, RimColor = (float[])RimColor.Clone(), OpacityMask = OpacityMask, GlowMask = GlowMask, ShineMask = ShineMask,
        };

        /// <summary>
        /// The rule for a material in an exported file. VRoid writes the copies of a shared name as name_01,
        /// name_02, ...: those are "mat:name#1", "#2", ... (or the shared "mat:name" rule of older settings).
        /// </summary>
        public static MaterialRule ForFileName(IEnumerable<MaterialRule> rules, string fileName)
        {
            var key = KeyOfName(fileName);
            var r = rules.FirstOrDefault(x => x.Key == key);
            if (r != null) return r;
            var m = System.Text.RegularExpressions.Regex.Match(key, @"^(.*)_(\d{2,3})$");
            if (!m.Success) return null;
            int n = int.Parse(m.Groups[2].Value);
            return rules.FirstOrDefault(x => x.Key == m.Groups[1].Value + "#" + n) ?? rules.FirstOrDefault(x => x.Key == m.Groups[1].Value);
        }

        public static string KeyOfName(string materialName)
        {
            var m = (materialName ?? "").Replace(" (Instance)", "").Replace("(Clone)", "").Trim();
            return "mat:" + m;
        }
    }

    /// <summary>
    /// Writes the Materials tab's adjustments into an exported .vrm: see-through (alpha blend), glow (emission),
    /// metallic shine (MToon matcap) and rim light, with masks baked into new textures. Works on the VRM 0.x file
    /// VRoid writes first (MToon 0.x properties) and on the 1.0 file it converts it to (VRMC_materials_mtoon).
    /// Running it twice changes nothing more.
    /// </summary>
    internal static class GlbMaterials
    {
        private const string Tag = "VRoidPlus";

        public static byte[] Apply(byte[] glb, IReadOnlyList<MaterialRule> rules, Func<string, byte[]> readMask, out string info)
        {
            info = "";
            var active = rules?.Where(r => r != null && !r.IsEmpty).ToList() ?? new List<MaterialRule>();
            if (active.Count == 0) { info = "no material changes"; return null; }
            var root = GlbSprings.ParseJson(glb, out var jsonLen);
            if (root?["materials"] is not JsonArray mats) { info = "no materials"; return null; }
            var bin = new MemoryStream();
            int binAt = 20 + jsonLen;
            int binLen = 0;
            if (binAt + 8 <= glb.Length && BitConverter.ToUInt32(glb, binAt + 4) == 0x004E4942)
            {
                binLen = (int)BitConverter.ToUInt32(glb, binAt);
                bin.Write(glb, binAt + 8, binLen);
            }
            var ctx = new Ctx { Root = root, Bin = bin, Glb = glb, BinOffset = binAt + 8, ReadMask = readMask };
            var vrm0Props = root["extensions"]?["VRM"]?["materialProperties"] as JsonArray;
            int done = 0;
            var notes = new List<string>();
            for (int i = 0; i < mats.Count; i++)
            {
                if (mats[i] is not JsonObject m) continue;
                var key = MaterialRule.KeyOfName((string)m["name"]);
                var rule = MaterialRule.ForFileName(active, (string)m["name"]);
                if (rule == null) continue;
                var p0 = vrm0Props?.OfType<JsonObject>().FirstOrDefault(x => MaterialRule.KeyOfName((string)x["name"]) == key);
                try { ApplyOne(ctx, m, p0, rule, notes); done++; }
                catch (Exception e) { notes.Add($"{key.Substring(4)}: {e.Message}"); }
            }
            if (done == 0) { info = "none of the adjusted materials are in the file" + (notes.Count > 0 ? " (" + string.Join("; ", notes) + ")" : ""); return null; }
            info = $"adjusted {done} material{(done == 1 ? "" : "s")}" + (notes.Count > 0 ? " (" + string.Join("; ", notes) + ")" : "");
            return Write(glb, jsonLen, root, bin.ToArray());
        }

        private class Ctx
        {
            public JsonObject Root;
            public MemoryStream Bin;
            public byte[] Glb;
            public int BinOffset;
            public Func<string, byte[]> ReadMask;
            public readonly Dictionary<int, Png> Decoded = new();
            public readonly Dictionary<string, Png> Masks = new();
            public int? MatcapTex;
        }

        // ------------------------------------------------------------------ one material

        private static void ApplyOne(Ctx c, JsonObject m, JsonObject p0, MaterialRule r, List<string> notes)
        {
            var name = (string)m["name"] ?? "";
            var pbr = m["pbrMetallicRoughness"] as JsonObject;
            if (pbr == null) m["pbrMetallicRoughness"] = pbr = new JsonObject();
            var mtoon = m["extensions"]?["VRMC_materials_mtoon"] as JsonObject;
            int? baseTex = pbr["baseColorTexture"]?["index"] is JsonNode bt ? (int)bt : null;
            var p0f = p0?["floatProperties"] as JsonObject;
            var p0v = p0?["vectorProperties"] as JsonObject;
            var p0t = p0?["textureProperties"] as JsonObject;
            if (p0 != null && p0f == null) p0["floatProperties"] = p0f = new JsonObject();
            if (p0 != null && p0v == null) p0["vectorProperties"] = p0v = new JsonObject();
            if (p0 != null && p0t == null) p0["textureProperties"] = p0t = new JsonObject();
            // The 0.x main texture (it's what the conversion to 1.0 reads).
            if (baseTex == null && p0t?["_MainTex"] is JsonNode mt) baseTex = (int)mt;

            // --- see-through
            if (r.Opacity < 0.999f)
            {
                var mask = Mask(c, r.OpacityMask, notes);
                if (mask != null && baseTex is int bi && !IsOurs(c, bi))
                {
                    var src = Decode(c, bi);
                    if (src != null)
                    {
                        var img = new Png(src.Width, src.Height);
                        Array.Copy(src.Rgba, img.Rgba, img.Rgba.Length);
                        for (int y = 0; y < img.Height; y++)
                            for (int x = 0; x < img.Width; x++)
                            {
                                float k = mask.MaskAt(x, y, img.Width, img.Height);
                                int o = (y * img.Width + x) * 4 + 3;
                                img.Rgba[o] = (byte)Math.Round(img.Rgba[o] * (1f - k * (1f - r.Opacity)));
                            }
                        var nt = AddTexture(c, img, $"{Tag} {name} opacity", bi);
                        SetTex(pbr, "baseColorTexture", nt);
                        if (mtoon?["shadeMultiplyTexture"] != null && (int)mtoon["shadeMultiplyTexture"]!["index"]! == bi) SetTex(mtoon, "shadeMultiplyTexture", nt);
                        if (p0t != null) { p0t["_MainTex"] = nt; if (p0t["_ShadeTexture"] is JsonNode st && (int)st == bi) p0t["_ShadeTexture"] = nt; }
                        baseTex = nt;
                    }
                }
                else if (mask == null)
                {
                    var f = pbr["baseColorFactor"] as JsonArray ?? new JsonArray(1, 1, 1, 1);
                    f[3] = r.Opacity;
                    pbr["baseColorFactor"] = GlbSprings.Clone(f);
                    if (p0v != null) { var col = p0v["_Color"] as JsonArray ?? new JsonArray(1, 1, 1, 1); col[3] = r.Opacity; p0v["_Color"] = GlbSprings.Clone(col); }
                }
                m["alphaMode"] = "BLEND";
                m.Remove("alphaCutoff");
                if (mtoon != null) { mtoon["transparentWithZWrite"] = false; mtoon["renderQueueOffsetNumber"] = 0; }
                if (p0 != null)
                {
                    p0f!["_BlendMode"] = 2; p0f["_SrcBlend"] = 5; p0f["_DstBlend"] = 10; p0f["_ZWrite"] = 0; p0f["_AlphaToMask"] = 0;
                    p0["renderQueue"] = 3000;
                    p0["keywordMap"] = new JsonObject { ["_ALPHABLEND_ON"] = true };
                    var tags = p0["tagMap"] as JsonObject ?? new JsonObject();
                    tags["RenderType"] = "Transparent";
                    p0["tagMap"] = GlbSprings.Clone(tags);
                }
            }

            // --- glow: the material's own colours (masked), tinted
            if (r.Glow > 0.001f)
            {
                int? glowTex = baseTex;
                var mask = Mask(c, r.GlowMask, notes);
                if (mask != null && baseTex is int bi)
                {
                    glowTex = FindOurs(c, $"{Tag} {name} glow");
                    if (glowTex == null)
                    {
                        var src = Decode(c, bi);
                        if (src != null)
                        {
                            var img = new Png(src.Width, src.Height);
                            for (int y = 0; y < img.Height; y++)
                                for (int x = 0; x < img.Width; x++)
                                {
                                    float k = mask.MaskAt(x, y, img.Width, img.Height);
                                    int o = (y * img.Width + x) * 4;
                                    img.Rgba[o] = (byte)(src.Rgba[o] * k); img.Rgba[o + 1] = (byte)(src.Rgba[o + 1] * k); img.Rgba[o + 2] = (byte)(src.Rgba[o + 2] * k);
                                    img.Rgba[o + 3] = 255;
                                }
                            glowTex = AddTexture(c, img, $"{Tag} {name} glow", bi);
                        }
                    }
                }
                var e = r.GlowColor.Select(x => Math.Clamp(x * r.Glow, 0f, 1f)).ToArray();
                m["emissiveFactor"] = new JsonArray(e[0], e[1], e[2]);
                if (glowTex is int gt) SetTex(m, "emissiveTexture", gt);
                if (p0v != null) p0v["_EmissionColor"] = new JsonArray(e[0], e[1], e[2], 1);
                if (p0t != null && glowTex is int gt0) p0t["_EmissionMap"] = gt0;
            }

            // --- metallic shine (matcap) and rim light
            if (r.Shine > 0.001f)
            {
                var tint = r.ShineColor.Select(x => Math.Clamp(x * r.Shine, 0f, 1f)).ToArray();
                if (mtoon != null)
                {
                    c.MatcapTex ??= FindOurs(c, $"{Tag} metal matcap") ?? AddTexture(c, Png.MetalMatcap(), $"{Tag} metal matcap", null);
                    SetTex(mtoon, "matcapTexture", c.MatcapTex.Value);
                    mtoon["matcapFactor"] = new JsonArray(tint[0], tint[1], tint[2]);
                    var mask = Mask(c, r.ShineMask, notes);
                    if (mask != null)
                    {
                        // MToon masks the matcap (and the rim) with one texture.
                        var mt2 = FindOurs(c, $"{Tag} {name} shine mask");
                        if (mt2 == null)
                        {
                            var img = new Png(mask.Width, mask.Height);
                            for (int y = 0; y < img.Height; y++)
                                for (int x = 0; x < img.Width; x++)
                                {
                                    var v = (byte)(mask.MaskAt(x, y, img.Width, img.Height) * 255);
                                    int o = (y * img.Width + x) * 4;
                                    img.Rgba[o] = img.Rgba[o + 1] = img.Rgba[o + 2] = v; img.Rgba[o + 3] = 255;
                                }
                            mt2 = AddTexture(c, img, $"{Tag} {name} shine mask", null);
                        }
                        SetTex(mtoon, "rimMultiplyTexture", mt2.Value);
                    }
                }
                if (p0t != null)
                {
                    // MToon 0.x adds the matcap as is (no strength, no mask): the strength is baked into it.
                    var label = $"{Tag} metal matcap {tint[0]:F2} {tint[1]:F2} {tint[2]:F2}";
                    var t0 = FindOurs(c, label);
                    if (t0 == null)
                    {
                        var img = Png.MetalMatcap();
                        for (int i = 0; i < img.Rgba.Length; i += 4)
                            for (int ch = 0; ch < 3; ch++) img.Rgba[i + ch] = (byte)(img.Rgba[i + ch] * tint[ch]);
                        t0 = AddTexture(c, img, label, null);
                    }
                    p0t["_SphereAdd"] = t0.Value;
                }
            }
            if (r.Rim > 0.001f)
            {
                var rc = r.RimColor.Select(x => Math.Clamp(x * r.Rim, 0f, 1f)).ToArray();
                if (mtoon != null)
                {
                    mtoon["parametricRimColorFactor"] = new JsonArray(rc[0], rc[1], rc[2]);
                    mtoon["parametricRimFresnelPowerFactor"] = 4;
                    mtoon["parametricRimLiftFactor"] = 0;
                    mtoon["rimLightingMixFactor"] = 1;
                }
                if (p0v != null) p0v["_RimColor"] = new JsonArray(rc[0], rc[1], rc[2], 1);
                if (p0f != null) { p0f["_RimFresnelPower"] = 4; p0f["_RimLift"] = 0; p0f["_RimLightingMix"] = 1; }
            }
        }

        // ------------------------------------------------------------------ textures

        private static void SetTex(JsonObject owner, string prop, int tex)
        {
            var o = owner[prop] as JsonObject;
            if (o == null) owner[prop] = o = new JsonObject();
            o["index"] = tex;
        }

        private static Png Mask(Ctx c, string path, List<string> notes)
        {
            if (string.IsNullOrEmpty(path)) return null;
            if (c.Masks.TryGetValue(path, out var m)) return m;
            try
            {
                var bytes = c.ReadMask?.Invoke(path);
                m = bytes == null ? null : Png.Decode(bytes);
                if (m == null) notes.Add("a mask file is missing: " + Path.GetFileName(path));
            }
            catch (Exception e) { notes.Add($"mask {Path.GetFileName(path)}: {e.Message}"); m = null; }
            c.Masks[path] = m;
            return m;
        }

        private static string ImageName(Ctx c, int tex)
        {
            var src = c.Root["textures"]?[tex]?["source"];
            return src == null ? "" : (string)c.Root["images"]?[(int)src]?["name"] ?? "";
        }

        private static bool IsOurs(Ctx c, int tex) => ImageName(c, tex).StartsWith(Tag, StringComparison.Ordinal);

        /// <summary>A texture this already added (an earlier pass, or the 0.x file the 1.0 file was made from).</summary>
        private static int? FindOurs(Ctx c, string name)
        {
            if (c.Root["textures"] is not JsonArray texs) return null;
            for (int i = 0; i < texs.Count; i++) if (ImageName(c, i) == name) return i;
            return null;
        }

        private static Png Decode(Ctx c, int tex)
        {
            if (c.Decoded.TryGetValue(tex, out var p)) return p;
            p = null;
            var src = c.Root["textures"]?[tex]?["source"];
            var img = src == null ? null : c.Root["images"]?[(int)src];
            if (img?["bufferView"] is JsonNode bvn)
            {
                var bv = c.Root["bufferViews"]![(int)bvn]!;
                int off = bv["byteOffset"] is JsonNode bo ? (int)bo : 0, len = (int)bv["byteLength"]!;
                var bytes = new byte[len];
                Array.Copy(c.Glb, c.BinOffset + off, bytes, 0, len);
                if (Png.IsPng(bytes)) p = Png.Decode(bytes);
            }
            c.Decoded[tex] = p;
            return p;
        }

        /// <summary>Appends a PNG to the binary chunk as a new image + texture (same sampler as <paramref name="like"/>).</summary>
        private static int AddTexture(Ctx c, Png img, string name, int? like)
        {
            var bytes = img.Encode();
            while (c.Bin.Length % 4 != 0) c.Bin.WriteByte(0);
            int off = (int)c.Bin.Length;
            c.Bin.Write(bytes, 0, bytes.Length);
            var root = c.Root;
            var bvs = root["bufferViews"] as JsonArray; if (bvs == null) root["bufferViews"] = bvs = new JsonArray();
            bvs.Add(new JsonObject { ["buffer"] = 0, ["byteOffset"] = off, ["byteLength"] = bytes.Length });
            var imgs = root["images"] as JsonArray; if (imgs == null) root["images"] = imgs = new JsonArray();
            imgs.Add(new JsonObject { ["name"] = name, ["mimeType"] = "image/png", ["bufferView"] = bvs.Count - 1 });
            var texs = root["textures"] as JsonArray; if (texs == null) root["textures"] = texs = new JsonArray();
            var t = new JsonObject { ["source"] = imgs.Count - 1 };
            if (like is int l && texs[l]?["sampler"] is JsonNode s) t["sampler"] = GlbSprings.Clone(s);
            texs.Add(t);
            return texs.Count - 1;
        }

        private static byte[] Write(byte[] glb, int jsonLen, JsonObject root, byte[] bin)
        {
            if (root["buffers"] is JsonArray bufs && bufs.Count > 0 && bufs[0] is JsonObject b0) b0["byteLength"] = bin.Length;
            else root["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length });
            var json = Encoding.UTF8.GetBytes(root.ToJsonString());
            int jpad = (4 - json.Length % 4) % 4, bpad = (4 - bin.Length % 4) % 4;
            int total = 12 + 8 + json.Length + jpad + 8 + bin.Length + bpad;
            using var ms = new MemoryStream(total);
            using (var w = new BinaryWriter(ms, Encoding.UTF8, true))
            {
                w.Write(0x46546C67u); w.Write(BitConverter.ToUInt32(glb, 4)); w.Write((uint)total);
                w.Write((uint)(json.Length + jpad)); w.Write(0x4E4F534Au);
                w.Write(json); for (int i = 0; i < jpad; i++) w.Write((byte)0x20);
                w.Write((uint)(bin.Length + bpad)); w.Write(0x004E4942u);
                w.Write(bin); for (int i = 0; i < bpad; i++) w.Write((byte)0);
            }
            return ms.ToArray();
        }
    }
}
