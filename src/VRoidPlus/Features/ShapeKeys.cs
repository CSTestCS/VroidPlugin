using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace VRoidPlus
{
    /// <summary>
    /// Clothing shape keys (blend shapes): VRoid's clothing meshes carry them (sleeve length, skirt flare, ...),
    /// but VRoid merges the clothing for export, keeping only the shape they're set to.
    ///  * Scan: writes every non-face mesh's shape keys of the loaded model to a JSON file (names, current
    ///    values, and per-vertex offsets with the vertices' positions), for other tools.
    ///  * Keep in exports: before VRoid writes the file, each merged export mesh gets the shape keys of the
    ///    clothing its vertices came from (matched by position), so the .vrm has them as morph targets.
    /// A shape key moves the mesh relative to the exported shape: at 0 the model looks as it was exported.
    /// </summary>
    internal class ShapeKeys
    {
        public string ScanInfo = "not scanned yet";
        public string ExportInfo = "not used yet";
        /// <summary>Names added to the export meshes by the last export (to check the written file).</summary>
        public readonly List<string> Added = new();

        // ------------------------------------------------------------------ reading Unity's blend shapes

        public class Shape
        {
            public string Name;
            public float Current;                 // SkinnedMeshRenderer weight (0..100)
            public List<(float weight, Vector3[] delta)> Frames = new();
        }

        public class Source
        {
            public SkinnedMeshRenderer Smr;
            public string Model, Part;
            public Vector3[] Verts;               // mesh space, as the mesh is now (base, without the shapes)
            public Matrix4x4 ToRoot;
            public List<Shape> Shapes = new();
        }

        private static bool IsFace(SkinnedMeshRenderer smr) => smr.gameObject.name.StartsWith("Face", StringComparison.Ordinal);

        /// <summary>Unity's GetBlendShapeFrameVertices, for managed or IL2CPP arrays.</summary>
        private static Vector3[] FrameDeltas(Mesh mesh, int shape, int frame, int n)
        {
            var m = typeof(Mesh).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(x => x.Name == "GetBlendShapeFrameVertices" && x.GetParameters().Length == 5);
            if (m == null) throw new MissingMethodException("Mesh.GetBlendShapeFrameVertices");
            object Make(Type t) => t.IsArray ? Array.CreateInstance(t.GetElementType(), n) : Activator.CreateInstance(t, new object[] { new Vector3[n] });
            var ps = m.GetParameters();
            var dv = Make(ps[2].ParameterType); var dn = Make(ps[3].ParameterType); var dt = Make(ps[4].ParameterType);
            m.Invoke(mesh, new object[] { shape, frame, dv, dn, dt });
            if (dv is Vector3[] direct) return direct;
            var a = new Vector3[n];
            for (int i = 0; i < n; i++) a[i] = (Vector3)ListAccess.Get(dv, i);
            return a;
        }

        /// <summary>Unity's AddBlendShapeFrame (positions only), for managed or IL2CPP arrays.</summary>
        private static void AddFrame(Mesh mesh, string name, float weight, Vector3[] delta)
        {
            var m = typeof(Mesh).GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(x => x.Name == "AddBlendShapeFrame" && x.GetParameters().Length == 5);
            if (m == null) throw new MissingMethodException("Mesh.AddBlendShapeFrame");
            var t = m.GetParameters()[2].ParameterType;
            object Arr(Vector3[] a) => t.IsInstanceOfType(a) ? a : Activator.CreateInstance(t, new object[] { a });
            var zero = new Vector3[delta.Length];
            m.Invoke(mesh, new object[] { name, weight, Arr(delta), Arr(zero), Arr(zero) });
        }

        public static List<Source> Read(Animator model)
        {
            var res = new List<Source>();
            foreach (var smr in model.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr == null || IsFace(smr)) continue;
                var mesh = smr.sharedMesh;
                if (mesh == null || !mesh.isReadable || mesh.blendShapeCount == 0) continue;
                var src = new Source { Smr = smr, Model = model.gameObject.name, Part = smr.gameObject.name, Verts = Copy.Vertices(mesh) };
                try { src.ToRoot = ToRootOf(smr.transform, model.transform); } catch { src.ToRoot = Matrix4x4.identity; }
                int n = src.Verts.Length;
                for (int s = 0; s < mesh.blendShapeCount; s++)
                {
                    var sh = new Shape { Name = mesh.GetBlendShapeName(s) };
                    try { sh.Current = smr.GetBlendShapeWeight(s); } catch { }
                    for (int f = 0; f < mesh.GetBlendShapeFrameCount(s); f++)
                        sh.Frames.Add((mesh.GetBlendShapeFrameWeight(s, f), FrameDeltas(mesh, s, f, n)));
                    src.Shapes.Add(sh);
                }
                res.Add(src);
            }
            return res;
        }

        private static Matrix4x4 ToRootOf(Transform t, Transform root) =>
            (Matrix4x4)UnityReflect.Get(root, "worldToLocalMatrix") * (Matrix4x4)UnityReflect.Get(t, "localToWorldMatrix");

        /// <summary>A shape's offset at a weight (0..100), between its frames.</summary>
        private static Vector3 At(Shape sh, int i, float w)
        {
            if (sh.Frames.Count == 0 || w == 0f) return Vector3.zero;
            var (w0, d0) = sh.Frames[0];
            if (w <= w0 || sh.Frames.Count == 1) return d0[i] * (w0 == 0f ? 0f : w / w0);
            for (int f = 1; f < sh.Frames.Count; f++)
            {
                var (w1, d1) = sh.Frames[f];
                if (w <= w1 || f == sh.Frames.Count - 1) { var (wa, da) = sh.Frames[f - 1]; float t = (w - wa) / Math.Max(1e-4f, w1 - wa); return Vector3.Lerp(da[i], d1[i], t); }
            }
            return Vector3.zero;
        }

        // ------------------------------------------------------------------ scan

        /// <summary>Writes the loaded model's clothing shape keys to a JSON file; returns its path.</summary>
        public string Scan()
        {
            var models = Avatar.AllHumanoids().Where(a => a != null).ToList();
            var pick = ClothPhysics.PickModel(out _);
            // The model shown (photo mode's or the editor's) first, then any other with shape keys.
            var order = models.OrderBy(a => a == pick ? 0 : 1).ToList();
            List<Source> sources = null;
            Animator used = null;
            var seen = new List<string>();
            foreach (var a in order)
            {
                List<Source> s;
                try { s = Read(a); } catch (Exception e) { seen.Add($"{a.gameObject.name}: {e.Message}"); continue; }
                seen.Add($"{a.gameObject.name}: {s.Count} meshes with shape keys ({s.Sum(x => x.Shapes.Count)} keys)");
                if (sources == null && s.Count > 0) { sources = s; used = a; }
            }
            if (sources == null) { ScanInfo = "no clothing shape keys found (" + string.Join("; ", seen) + ")"; return null; }

            var sb = new StringBuilder();
            var inv = CultureInfo.InvariantCulture;
            string F(float f) => f.ToString("0.######", inv);
            string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
            sb.Append("{\n");
            sb.Append($"  \"format\": \"VRoidPlus clothing shape keys 1\",\n");
            sb.Append($"  \"plugin\": \"{Plugin.Version}\",\n  \"model\": \"{Esc(used.gameObject.name)}\",\n  \"file\": \"{Esc(ModelFile.Current?.Path)}\",\n  \"scanned\": \"{DateTime.Now:s}\",\n");
            sb.Append("  \"coordinates\": \"metres, in the model's root space with Unity's axes (left-handed, +Z forward). In a VRM 1.0 file that is (-x, y, z); in a VRM 0.x file (x, y, -z) unless the tool already converts.\",\n");
            sb.Append("  \"positions\": \"each vertex as VRoid exports it (the clothing's current shape keys applied), to find the same vertex in an exported .vrm by position\",\n");
            sb.Append("  \"deltas\": \"offset of each moved vertex at the frame's weight (100 = the shape key fully on), same axes; sparse: [vertexIndex, dx, dy, dz]\",\n");
            sb.Append("  \"meshes\": [\n");
            for (int m = 0; m < sources.Count; m++)
            {
                var s = sources[m];
                int n = s.Verts.Length;
                // Positions as exported: base + the shapes at their current values, in root space.
                var pos = new Vector3[n];
                for (int i = 0; i < n; i++)
                {
                    var p = s.Verts[i];
                    foreach (var sh in s.Shapes) if (sh.Current != 0f) p += At(sh, i, sh.Current);
                    pos[i] = s.ToRoot.MultiplyPoint3x4(p);
                }
                sb.Append($"    {{\n      \"part\": \"{Esc(s.Part)}\",\n      \"vertexCount\": {n},\n      \"positions\": [");
                for (int i = 0; i < n; i++) sb.Append(i == 0 ? "" : ",").Append(F(pos[i].x)).Append(',').Append(F(pos[i].y)).Append(',').Append(F(pos[i].z));
                sb.Append("],\n      \"shapeKeys\": [\n");
                for (int k = 0; k < s.Shapes.Count; k++)
                {
                    var sh = s.Shapes[k];
                    sb.Append($"        {{ \"name\": \"{Esc(sh.Name)}\", \"current\": {F(sh.Current)}, \"frames\": [");
                    for (int f = 0; f < sh.Frames.Count; f++)
                    {
                        var (w, d) = sh.Frames[f];
                        sb.Append(f == 0 ? "" : ", ").Append($"{{ \"weight\": {F(w)}, \"deltas\": [");
                        bool first = true;
                        for (int i = 0; i < n; i++)
                        {
                            if (d[i].sqrMagnitude < 1e-14f) continue;
                            var r = s.ToRoot.MultiplyVector(d[i]);
                            sb.Append(first ? "" : ",").Append('[').Append(i).Append(',').Append(F(r.x)).Append(',').Append(F(r.y)).Append(',').Append(F(r.z)).Append(']');
                            first = false;
                        }
                        sb.Append("] }");
                    }
                    sb.Append(" ] }").Append(k < s.Shapes.Count - 1 ? "," : "").Append('\n');
                }
                sb.Append("      ]\n    }").Append(m < sources.Count - 1 ? "," : "").Append('\n');
            }
            sb.Append("  ]\n}\n");
            var dir = Path.Combine(Plugin.DataDir, "shapekeys");
            Directory.CreateDirectory(dir);
            var name = NamedStore.Sanitize(Path.GetFileNameWithoutExtension(ModelFile.Current?.Path ?? "") is string f0 && f0.Length > 0 ? f0 : used.gameObject.name);
            var path = Path.Combine(dir, $"{name}-shapekeys-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.WriteAllText(path, sb.ToString());
            int keys = sources.Sum(x => x.Shapes.Count);
            ScanInfo = $"{keys} shape keys on {sources.Count} meshes ({string.Join(", ", sources.Select(x => $"{x.Part}: {x.Shapes.Count}"))}) saved to {path}";
            Plugin.Logger.LogInfo("Shape keys: " + ScanInfo + " [" + string.Join("; ", seen) + "]");
            return path;
        }

        // ------------------------------------------------------------------ export

        public static bool KeepInExports => Settings.Current.ExportClothingShapeKeys && !Settings.Current.ExportPassThrough;

        /// <summary>Gives the merged meshes of an export copy the shape keys of the clothing they were made from.</summary>
        public void ApplyToExport(GameObject root)
        {
            Added.Clear();
            if (!KeepInExports || root == null) return;
            // The clothing with shape keys: from whichever loaded model has them (not the export copy itself).
            List<Source> sources = null;
            string from = "";
            foreach (var a in Avatar.AllHumanoids().Where(a => a != null && a.gameObject != root && !a.transform.IsChildOf(root.transform))
                                                   .OrderBy(a => a.gameObject.name.StartsWith("PhotoBoothModel") || a.gameObject.name.StartsWith("MeshReductionReference") ? 0 : 1))
            {
                try
                {
                    var s = Read(a);
                    if (s.Count > 0 && (sources == null || s.Sum(x => x.Shapes.Count) > sources.Sum(x => x.Shapes.Count))) { sources = s; from = a.gameObject.name; }
                }
                catch (Exception e) { Plugin.Logger.LogWarning($"Shape keys: couldn't read {a.gameObject.name}: {e.Message}"); }
            }
            if (sources == null) { ExportInfo = $"{DateTime.Now:HH:mm:ss} no clothing shape keys found on the loaded model"; return; }
            var animator = root.GetComponent<Animator>() ?? root.GetComponentInChildren<Animator>(true);
            var rootT = animator != null ? animator.transform : root.transform;
            int meshes = 0, keys = 0;
            var notes = new List<string>();
            // Names used by more than one clothing mesh get the mesh's name in front.
            var counts = sources.SelectMany(s => s.Shapes.Select(sh => sh.Name)).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
            string KeyName(Source s, Shape sh) => counts[sh.Name] > 1 ? $"{s.Part}.{sh.Name}" : sh.Name;
            foreach (var smr in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr == null || IsFace(smr)) continue;
                var mesh = smr.sharedMesh;
                if (mesh == null || !mesh.isReadable) continue;
                try
                {
                    int added = AddTo(smr, mesh, rootT, sources, KeyName, out var note);
                    if (added > 0) { meshes++; keys += added; }
                    notes.Add($"{smr.gameObject.name}: {note}");
                }
                catch (Exception e) { notes.Add($"{smr.gameObject.name}: failed ({e.Message})"); Plugin.Logger.LogWarning("Shape keys export: " + e); }
            }
            ExportInfo = $"{DateTime.Now:HH:mm:ss} {keys} shape keys added to {meshes} export meshes (from '{from}'): {string.Join("; ", notes)}";
            Plugin.Logger.LogInfo("Shape keys: " + ExportInfo);
        }

        private int AddTo(SkinnedMeshRenderer smr, Mesh mesh, Transform root, List<Source> sources, Func<Source, Shape, string> keyName, out string note)
        {
            var verts = Copy.Vertices(mesh);
            int n = verts.Length;
            var toRoot = ToRootOf(smr.transform, root);
            var fromRoot = toRoot.inverse;
            // The export mesh's vertices on a 2 mm grid, in the model's root space.
            const float cell = 0.002f, tol = 0.0003f;
            var grid = new Dictionary<(int, int, int), List<int>>();
            (int, int, int) Cell(Vector3 p) => ((int)Math.Floor(p.x / cell), (int)Math.Floor(p.y / cell), (int)Math.Floor(p.z / cell));
            var rp = new Vector3[n];
            for (int j = 0; j < n; j++)
            {
                rp[j] = toRoot.MultiplyPoint3x4(verts[j]);
                var c = Cell(rp[j]);
                if (!grid.TryGetValue(c, out var l)) grid[c] = l = new List<int>(2);
                l.Add(j);
            }
            // Each export vertex: which clothing vertex it came from.
            var srcOf = new int[n]; var vOf = new int[n];
            for (int j = 0; j < n; j++) srcOf[j] = -1;
            int matched = 0;
            for (int s = 0; s < sources.Count; s++)
            {
                var src = sources[s];
                for (int i = 0; i < src.Verts.Length; i++)
                {
                    var baked = src.Verts[i];
                    foreach (var sh in src.Shapes) if (sh.Current != 0f) baked += At(sh, i, sh.Current);
                    // As exported (current shape key values baked in), or the bare mesh if VRoid didn't bake them.
                    foreach (var p in new[] { src.ToRoot.MultiplyPoint3x4(baked), src.ToRoot.MultiplyPoint3x4(src.Verts[i]) })
                    {
                        var (cx, cy, cz) = Cell(p);
                        bool hit = false;
                        for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++) for (int z = -1; z <= 1; z++)
                            if (grid.TryGetValue((cx + x, cy + y, cz + z), out var l))
                                foreach (var j in l)
                                    if (srcOf[j] < 0 && (rp[j] - p).sqrMagnitude < tol * tol) { srcOf[j] = s; vOf[j] = i; matched++; hit = true; }
                        if (hit) break;
                    }
                }
            }
            if (matched == 0) { note = "no clothing vertices in it"; return 0; }
            var existing = new HashSet<string>();
            for (int k = 0; k < mesh.blendShapeCount; k++) existing.Add(mesh.GetBlendShapeName(k));
            int added = 0;
            for (int s = 0; s < sources.Count; s++)
            {
                var src = sources[s];
                var mine = Enumerable.Range(0, n).Where(j => srcOf[j] == s).ToArray();
                if (mine.Length == 0) continue;
                var r = fromRoot * src.ToRoot;   // clothing mesh space -> export mesh space (directions)
                foreach (var sh in src.Shapes)
                {
                    var name = keyName(src, sh);
                    if (existing.Contains(name)) { if (!Added.Contains(name)) Added.Add(name); continue; }
                    var frames = new List<(float, Vector3[])>();
                    bool any = false;
                    foreach (var (w, d) in sh.Frames)
                    {
                        var delta = new Vector3[n];
                        foreach (var j in mine)
                        {
                            delta[j] = r.MultiplyVector(d[vOf[j]]);
                            if (delta[j].sqrMagnitude > 1e-14f) any = true;
                        }
                        frames.Add((w, delta));
                    }
                    if (!any) continue;   // doesn't move anything that's in this mesh
                    foreach (var (w, delta) in frames.OrderBy(x => x.Item1)) AddFrame(mesh, name, w, delta);
                    existing.Add(name);
                    Added.Add(name);
                    added++;
                }
            }
            note = $"{matched} of {n} vertices are clothing with shape keys, {added} keys added";
            return added;
        }

        /// <summary>After the file is written: how many of the added shape keys it has (glTF morph target names).</summary>
        public string CheckFile(byte[] glb)
        {
            if (Added.Count == 0) return null;
            var root = GlbSprings.ParseJson(glb, out _);
            if (root == null) return null;
            var names = new HashSet<string>();
            foreach (var m in root["meshes"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray())
            {
                foreach (var t in m?["extras"]?["targetNames"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray()) names.Add((string)t);
                foreach (var p in m?["primitives"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray())
                    foreach (var t in p?["extras"]?["targetNames"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray()) names.Add((string)t);
            }
            int found = Added.Count(names.Contains);
            var r = $"{found} of {Added.Count} clothing shape keys are in the file" + (found < Added.Count ? " (VRoid's exporter dropped " + string.Join(", ", Added.Where(a => !names.Contains(a)).Take(8)) + (Added.Count - found > 8 ? ", ..." : "") + ")" : "");
            ExportInfo += "; file: " + r;
            return r;
        }
    }
}
