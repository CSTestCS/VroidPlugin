using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEngine;

namespace VRoidPlus
{
    /// <summary>
    /// Materials tab: per material see-through, glow, metallic shine and rim light, with optional mask images.
    /// Shown on photo mode's model (VRoid's MToon materials) and written into exports (GlbMaterials).
    /// The editor uses VRoid's own shaders, so the editor view doesn't change. Saved with the .vroid file.
    /// </summary>
    internal class MaterialEdits
    {
        private static ModelFile File => ModelFile.Current;
        public List<MaterialRule> Rules => File.Materials;
        public string Info = "nothing changed";

        public MaterialRule RuleFor(string key) => Rules.FirstOrDefault(r => r.Key == key);

        /// <summary>The rule a material follows: its own, or (settings saved before 0.1.46) its name's shared one.</summary>
        public MaterialRule Effective(string key) => RuleFor(key) ?? (MaterialRule.BaseOf(key) is string b && b != key ? RuleFor(b) : null);

        public MaterialRule Ensure(string key)
        {
            var r = RuleFor(key);
            if (r == null)
            {
                // Starting from the shared rule of older settings, so editing one copy doesn't reset it.
                var shared = Effective(key);
                Rules.Add(r = shared != null ? shared.CopyAs(key) : new MaterialRule { Key = key });
            }
            return r;
        }

        public void Reset(string key) => Rules.RemoveAll(r => r.Key == key);

        /// <summary>Drops rules that change nothing (keeps the saved settings tidy).</summary>
        public void Tidy() => Rules.RemoveAll(r => r.IsEmpty && r.OpacityMask == null && r.GlowMask == null && r.ShineMask == null);

        // ------------------------------------------------------------------ masks

        public static string MaskDir => Path.Combine(Plugin.DataDir, "masks");

        /// <summary>Copies a PNG into the plugin's folder (so moving the original doesn't break the setting).</summary>
        public static string ImportMask(string path, out string error)
        {
            error = null;
            try
            {
                var bytes = System.IO.File.ReadAllBytes(path);
                var png = Png.Decode(bytes);   // fails early on files we can't use
                Directory.CreateDirectory(MaskDir);
                using var sha = SHA1.Create();
                var name = string.Concat(sha.ComputeHash(bytes).Take(10).Select(b => b.ToString("x2"))) + ".png";
                var dst = Path.Combine(MaskDir, name);
                if (!System.IO.File.Exists(dst)) System.IO.File.WriteAllBytes(dst, bytes);
                return dst;
            }
            catch (Exception e) { error = e.Message; return null; }
        }

        public static byte[] ReadMask(string path)
        {
            try { return System.IO.File.Exists(path) ? System.IO.File.ReadAllBytes(path) : null; }
            catch { return null; }
        }

        // ------------------------------------------------------------------ listing

        public static IEnumerable<Material> MaterialsOf(Renderer r)
        {
            IEnumerable list = null;
            try { list = UnityReflect.Get(r, "sharedMaterials") as IEnumerable; } catch { }
            if (list == null) yield break;
            foreach (var o in list) if (o is Material m && m != null) yield return m;
        }

        /// <summary>
        /// Every material of a model with its key. VRoid gives all the materials of one item the same name (a
        /// one-piece's four parts are all "..._Onepiece_00_CLOTH", each with its own texture), and only numbers
        /// them _01, _02, ... when it writes the file. So a name used by several materials gets a number per
        /// material: "mat:name#2". The number follows the main texture once seen (TexOrder), else the order
        /// the materials come in.
        /// </summary>
        public static List<(Material mat, string key, string label)> Keyed(GameObject model)
        {
            var mats = new List<Material>();
            var seen = new HashSet<int>();
            foreach (var r in model.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (r != null)
                    foreach (var m in MaterialsOf(r))
                        if (seen.Add(m.GetInstanceID())) mats.Add(m);
            var res = new List<(Material, string, string)>();
            foreach (var g in mats.GroupBy(m => MaterialRule.KeyOfName(m.name)))
            {
                var list = g.ToList();
                if (list.Count == 1) { res.Add((list[0], g.Key, g.Key.Substring(4))); continue; }
                var order = TexOrder.TryGetValue(g.Key, out var o) ? o : null;
                var used = new HashSet<int>();
                var num = new int[list.Count];
                // Numbers already tied to a texture first, then the rest in order.
                if (order != null)
                    for (int i = 0; i < list.Count; i++)
                    {
                        var t = MainTexName(list[i]);
                        int at = t == null ? -1 : order.IndexOf(t);
                        if (at >= 0 && used.Add(at + 1)) num[i] = at + 1;
                    }
                int next = 1;
                for (int i = 0; i < list.Count; i++)
                {
                    if (num[i] != 0) continue;
                    while (used.Contains(next)) next++;
                    num[i] = next; used.Add(next);
                }
                // Remember which texture has which number (so photo mode, the editor and exports agree).
                var tie = order ?? new List<string>();
                for (int i = 0; i < list.Count; i++)
                {
                    var t = MainTexName(list[i]);
                    if (t == null || tie.Contains(t)) continue;
                    while (tie.Count < num[i]) tie.Add(null);
                    if (tie[num[i] - 1] == null) tie[num[i] - 1] = t;
                }
                TexOrder[g.Key] = tie;
                for (int i = 0; i < list.Count; i++)
                {
                    var t = MainTexName(list[i]);
                    res.Add((list[i], g.Key + "#" + num[i], $"{g.Key.Substring(4)}  (part {num[i]} of {list.Count}{(string.IsNullOrEmpty(t) ? "" : ", texture " + t)})"));
                }
            }
            return res;
        }

        /// <summary>Per shared name: which main texture is number 1, 2, ... (by texture name).</summary>
        private static readonly Dictionary<string, List<string>> TexOrder = new();

        private static string MainTexName(Material m)
        {
            try
            {
                var t = m.HasProperty("_MainTex") ? m.GetTexture("_MainTex") : null;
                return t != null && !string.IsNullOrEmpty(t.name) ? t.name : null;
            }
            catch { return null; }
        }

        /// <summary>The model's materials by key, with a readable label.</summary>
        public static List<(string key, string label)> List(Animator model)
        {
            var res = new Dictionary<string, string>();
            foreach (var (_, key, label) in Keyed(model.gameObject))
                if (!res.ContainsKey(key)) res[key] = label;
            return res.OrderBy(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).ToList();
        }

        // ------------------------------------------------------------------ exports

        private readonly List<(Material mat, string name)> _renamed = new();

        /// <summary>
        /// Before VRoid writes a model: materials sharing a name are renamed the way VRoid itself numbers them
        /// in the file (name_01, name_02, ...), but with our numbers, so the file's names say which part is which.
        /// Put back with RestoreNames once the file is written.
        /// </summary>
        public void TagForExport(GameObject root)
        {
            RestoreNames();
            if (root == null || Settings.Current.ExportPassThrough) return;
            foreach (var (m, key, _) in Keyed(root))
            {
                int hash = key.LastIndexOf('#');
                if (hash < 0 || !int.TryParse(key.Substring(hash + 1), out var n)) continue;
                var old = m.name;
                var baseName = key.Substring(4, hash - 4);
                m.name = baseName + "_" + n.ToString("D2") + (old.EndsWith(" (Instance)", StringComparison.Ordinal) ? " (Instance)" : "");
                _renamed.Add((m, old));
            }
            if (_renamed.Count > 0) Plugin.Logger.LogInfo($"Materials: numbered {_renamed.Count} materials that share a name for the export");
        }

        public void RestoreNames()
        {
            foreach (var (m, name) in _renamed) try { if (m != null) m.name = name; } catch { }
            _renamed.Clear();
        }

        // ------------------------------------------------------------------ photo mode preview

        private class Orig
        {
            public Material Mat;
            public int Queue;
            public readonly Dictionary<string, float> Floats = new();
            public readonly Dictionary<string, Color> Colors = new();
            public readonly Dictionary<string, Texture> Textures = new();
            public readonly Dictionary<string, bool> Keywords = new();
            public string Applied;
        }

        private readonly Dictionary<int, Orig> _orig = new();
        private float _next;
        private Texture2D _matcap;
        private readonly Dictionary<string, Texture2D> _texCache = new();

        private static readonly string[] FloatProps = { "_BlendMode", "_AlphaMode", "_SrcBlend", "_DstBlend", "_ZWrite", "_TransparentWithZWrite", "_AlphaToMask", "_RimFresnelPower", "_RimLift", "_RimLightingMix" };
        private static readonly string[] ColorProps = { "_Color", "_EmissionColor", "_RimColor", "_MatcapColor" };
        private static readonly string[] TexProps = { "_EmissionMap", "_SphereAdd", "_MatcapTex", "_RimTex", "_RimTexture" };
        private static readonly string[] Keywords = { "_ALPHABLEND_ON", "_ALPHATEST_ON", "_ALPHAPREMULTIPLY_ON", "_MTOON_EMISSIVEMAP", "_MTOON_RIMMAP" };

        public void Changed() => _next = 0;

        public void Update()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;
            if (_renamed.Count > 0) return;   // an export is being written with numbered names
            foreach (var k in _orig.Where(kv => kv.Value.Mat == null).Select(kv => kv.Key).ToList()) _orig.Remove(k);
            var photo = Avatar.AllHumanoids().Where(a => a != null && a.gameObject.name == "PhotoBoothModel").ToList();
            if (photo.Count == 0) { Info = Rules.Any(r => !r.IsEmpty) ? "shown in photo mode and in exports" : "nothing changed"; return; }
            int shown = 0;
            var errors = new List<string>();
            foreach (var model in photo)
                foreach (var (m, key, _) in Keyed(model.gameObject))
                {
                    {
                        var rule = Effective(key);
                        var id = m.GetInstanceID();
                        _orig.TryGetValue(id, out var o);
                        var want = rule == null || rule.IsEmpty ? null : rule.Signature;
                        if (o == null && want == null) continue;
                        if (o != null && o.Applied == want) { if (want != null) shown++; continue; }
                        try
                        {
                            if (o == null) _orig[id] = o = Snapshot(m);
                            Restore(o);
                            if (want != null) { Apply(m, rule); shown++; }
                            o.Applied = want;
                            if (want == null) _orig.Remove(id);
                        }
                        catch (Exception e)
                        {
                            if (o != null) o.Applied = want;   // don't retry every half second
                            errors.Add((e.InnerException ?? e).Message);
                        }
                    }
                }
            Info = errors.Count > 0 ? "couldn't change a material in photo mode: " + errors[0]
                 : shown > 0 ? $"{shown} material{(shown == 1 ? "" : "s")} changed in photo mode (and in exports)" : "nothing changed";
        }

        private static Orig Snapshot(Material m)
        {
            var o = new Orig { Mat = m, Queue = m.renderQueue };
            foreach (var p in FloatProps) if (m.HasProperty(p)) o.Floats[p] = m.GetFloat(p);
            foreach (var p in ColorProps) if (m.HasProperty(p)) o.Colors[p] = m.GetColor(p);
            foreach (var p in TexProps) if (m.HasProperty(p)) o.Textures[p] = m.GetTexture(p);
            foreach (var k in Keywords) o.Keywords[k] = m.IsKeywordEnabled(k);
            return o;
        }

        private static void Restore(Orig o)
        {
            var m = o.Mat;
            foreach (var kv in o.Floats) m.SetFloat(kv.Key, kv.Value);
            foreach (var kv in o.Colors) m.SetColor(kv.Key, kv.Value);
            foreach (var kv in o.Textures) m.SetTexture(kv.Key, kv.Value);
            foreach (var kv in o.Keywords) { if (kv.Value) m.EnableKeyword(kv.Key); else m.DisableKeyword(kv.Key); }
            m.renderQueue = o.Queue;
        }

        private void Apply(Material m, MaterialRule r)
        {
            bool mtoon10 = m.HasProperty("_AlphaMode") || m.HasProperty("_MatcapTex");
            if (r.Opacity < 0.999f)
            {
                // A mask needs the texture rebuilt: that happens in exports; here the whole material fades.
                if (m.HasProperty("_Color")) { var c = m.GetColor("_Color"); c.a *= r.Opacity; m.SetColor("_Color", c); }
                if (mtoon10) { Set(m, "_AlphaMode", 2); Set(m, "_TransparentWithZWrite", 0); }
                else Set(m, "_BlendMode", 2);
                Set(m, "_SrcBlend", 5); Set(m, "_DstBlend", 10); Set(m, "_ZWrite", 0); Set(m, "_AlphaToMask", 0);
                m.DisableKeyword("_ALPHATEST_ON"); m.DisableKeyword("_ALPHAPREMULTIPLY_ON"); m.EnableKeyword("_ALPHABLEND_ON");
                m.renderQueue = 3000;
            }
            if (r.Glow > 0.001f && m.HasProperty("_EmissionColor"))
            {
                m.SetColor("_EmissionColor", new Color(r.GlowColor[0] * r.Glow, r.GlowColor[1] * r.Glow, r.GlowColor[2] * r.Glow, 1));
                Texture map = r.GlowMask != null ? Tex(r.GlowMask) : null;
                if (map == null && m.HasProperty("_MainTex")) map = m.GetTexture("_MainTex");
                if (map != null && m.HasProperty("_EmissionMap")) { m.SetTexture("_EmissionMap", map); m.EnableKeyword("_MTOON_EMISSIVEMAP"); }
            }
            if (r.Shine > 0.001f)
            {
                var tint = new Color(r.ShineColor[0] * r.Shine, r.ShineColor[1] * r.Shine, r.ShineColor[2] * r.Shine, 1);
                if (m.HasProperty("_MatcapTex"))
                {
                    m.SetTexture("_MatcapTex", Matcap());
                    if (m.HasProperty("_MatcapColor")) m.SetColor("_MatcapColor", tint);
                    if (r.ShineMask != null && m.HasProperty("_RimTex")) { var t = Tex(r.ShineMask); if (t != null) { m.SetTexture("_RimTex", t); m.EnableKeyword("_MTOON_RIMMAP"); } }
                }
                else if (m.HasProperty("_SphereAdd")) m.SetTexture("_SphereAdd", TintedMatcap(tint));
            }
            if (r.Rim > 0.001f && m.HasProperty("_RimColor"))
            {
                m.SetColor("_RimColor", new Color(r.RimColor[0] * r.Rim, r.RimColor[1] * r.Rim, r.RimColor[2] * r.Rim, 1));
                Set(m, "_RimFresnelPower", 4); Set(m, "_RimLift", 0); Set(m, "_RimLightingMix", 1);
            }
        }

        private static void Set(Material m, string p, float v) { if (m.HasProperty(p)) m.SetFloat(p, v); }

        // ------------------------------------------------------------------ textures for the preview

        private Texture2D Matcap() => _matcap != null ? _matcap : (_matcap = FromPng(Png.MetalMatcap().Encode(), "VRoidPlus metal matcap"));

        private Texture2D TintedMatcap(Color tint)
        {
            var key = $"matcap {tint.r:F2} {tint.g:F2} {tint.b:F2}";
            if (_texCache.TryGetValue(key, out var t) && t != null) return t;
            var img = Png.MetalMatcap();
            for (int i = 0; i < img.Rgba.Length; i += 4) { img.Rgba[i] = (byte)(img.Rgba[i] * Mathf.Clamp01(tint.r)); img.Rgba[i + 1] = (byte)(img.Rgba[i + 1] * Mathf.Clamp01(tint.g)); img.Rgba[i + 2] = (byte)(img.Rgba[i + 2] * Mathf.Clamp01(tint.b)); }
            return _texCache[key] = FromPng(img.Encode(), "VRoidPlus " + key);
        }

        private Texture2D Tex(string maskPath)
        {
            if (_texCache.TryGetValue(maskPath, out var t) && t != null) return t;
            var bytes = ReadMask(maskPath);
            return _texCache[maskPath] = bytes == null ? null : FromPng(bytes, "VRoidPlus mask");
        }

        /// <summary>A texture from PNG bytes (Unity's image loader, found at runtime).</summary>
        private static Texture2D FromPng(byte[] bytes, string name)
        {
            var tex = new Texture2D(2, 2);
            tex.name = name;
            tex.hideFlags = HideFlags.DontUnloadUnusedAsset;
            var t = ReflectionPath.FindType("UnityEngine.ImageConversion");
            var load = t?.GetMethods().FirstOrDefault(x => x.Name == "LoadImage" && x.GetParameters().Length == 2);
            if (load == null) throw new MissingMethodException("ImageConversion.LoadImage isn't available in this VRoid build");
            var pt = load.GetParameters()[1].ParameterType;
            object arg = pt.IsInstanceOfType(bytes) ? bytes : Activator.CreateInstance(pt, new object[] { bytes });
            load.Invoke(null, new object[] { tex, arg });
            return tex;
        }
    }
}
