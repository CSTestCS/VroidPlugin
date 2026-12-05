using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace VRoidPlus
{
    /// <summary>
    /// "Toes under bodysuits": VRoid swaps the foot for a toeless sock-shaped mesh whenever an item it treats as
    /// socks is worn (full-body suits included). This keeps a copy of the real foot (with toes) from whenever
    /// VRoid shows it on the editor model, and, when turned on, puts it back in place of the sock foot. The
    /// copy is bound to the model's own foot bones, so it follows the current skeleton; Foot Size and the other
    /// body sliders still apply to it. Saved per .vroid file (the switch) and on disk (the foot copy).
    /// </summary>
    internal class FootSwap
    {
        private static ModelFile File => ModelFile.Current;
        public bool On => File.Values.ContainsKey("foot.toes");
        public void Set(bool on) { if (on) File.Values["foot.toes"] = 1f; else File.Values.Remove("foot.toes"); _next = 0; }

        public string Status = "off";

        /// <summary>Below this many vertices a foot counts as the sock shape (VRoid's toe foot has ~1200, the sock ~500).</summary>
        private const int MinToeVerts = 800;

        private class Capture
        {
            public Vector3[] V, N;
            public Vector4[] T;
            public Vector2[] UV;
            public int[] Tris;
            public BoneWeight[] W;
            public Matrix4x4[] Bind;
            public string[] Bones;
            public string Name;
            public int Print;
        }

        private Capture _cap;
        private string _capFile;           // which saved copy _cap came from / goes to
        private Mesh _built;               // the toe foot made from _cap (shared by every model it's put on)
        private readonly HashSet<int> _ours = new();   // instance ids of meshes this feature made
        private float _next;

        private static string Dir => Path.Combine(Plugin.DataDir, "feet");
        private static string KeyFile(string vroidPath) =>
            Path.Combine(Dir, (vroidPath == null ? "unsaved" : Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(vroidPath.ToLowerInvariant()))).Substring(0, 16)) + ".foot");
        private static string LastFile => Path.Combine(Dir, "last.foot");

        private static bool IsSource(Animator a)
        {
            var n = a.gameObject.name;
            return n.StartsWith("CurrentModelOrigin", StringComparison.Ordinal) || n == "PreviewModelOrigin";
        }

        public void Update()
        {
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;
            if (!Avatar.Found) return;
            foreach (var a in Avatar.AllHumanoids())
            {
                if (a == null || !IsSource(a)) continue;
                foreach (var smr in Feet(a)) Visit(smr, a);
            }
        }

        /// <summary>Called by the export hook before VRoid reads <paramref name="root"/>.</summary>
        public void ApplyTo(GameObject root)
        {
            if (root == null || !On) return;
            var a = root.GetComponent<Animator>() ?? root.GetComponentInChildren<Animator>(true);
            if (a == null) return;
            foreach (var smr in Feet(a)) Visit(smr, a, captureAllowed: false);
        }

        private static IEnumerable<SkinnedMeshRenderer> Feet(Animator a) =>
            a.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => s != null && s.gameObject.name == "Foot" && s.sharedMesh != null);

        private void Visit(SkinnedMeshRenderer smr, Animator a, bool captureAllowed = true)
        {
            var mesh = smr.sharedMesh;
            if (_ours.Contains(mesh.GetInstanceID())) { Status = "toes shown (VRoid's sock foot replaced)"; return; }
            int n = mesh.vertexCount;
            if (n >= MinToeVerts)
            {
                if (captureAllowed && mesh.isReadable) Keep(mesh, smr);
                Status = On ? "VRoid shows the toes itself (nothing to replace)" : "off";
                return;
            }
            // The sock foot.
            if (!On) { Status = _cap != null || HasSaved() ? "off (a toe foot is saved)" : "off"; return; }
            var cap = Load();
            if (cap == null) { Status = "no toe foot saved yet: take the sock/bodysuit item off once (so VRoid shows the toes), then put it back"; return; }
            try { Put(smr, a, cap); Status = "toes shown (VRoid's sock foot replaced)"; }
            catch (Exception e) { Status = "couldn't swap the foot: " + e.Message; Plugin.Logger.LogWarning("Foot swap: " + e); }
        }

        private bool HasSaved() => System.IO.File.Exists(KeyFile(File.Path)) || System.IO.File.Exists(LastFile);

        /// <summary>Keeps a copy of a toe foot (its un-reshaped vertices), if it changed.</summary>
        private void Keep(Mesh mesh, SkinnedMeshRenderer smr)
        {
            var verts = Features.Body.OriginalOf(mesh);
            int print = Print(verts);
            var path = KeyFile(File.Path);
            if (_cap != null && _cap.Print == print && _capFile == path) return;
            var bones = smr.bones;
            var cap = new Capture
            {
                V = verts,
                N = UnityReflect.GetArray<Vector3>(mesh, "normals"),
                T = UnityReflect.GetArray<Vector4>(mesh, "tangents"),
                UV = UnityReflect.GetArray<Vector2>(mesh, "uv"),
                Tris = UnityReflect.GetArray<int>(mesh, "triangles"),
                W = Copy.BoneWeights(mesh),
                Bind = Copy.BindPoses(mesh),
                Bones = new string[bones.Length],
                Name = mesh.name,
                Print = print,
            };
            for (int i = 0; i < bones.Length; i++) cap.Bones[i] = bones[i] != null ? bones[i].name : "";
            if (cap.W.Length != cap.V.Length || cap.Bind.Length != cap.Bones.Length || cap.Tris == null || cap.Tris.Length == 0) return;
            _cap = cap; _capFile = path; _built = null;
            try { Directory.CreateDirectory(Dir); Save(cap, path); Save(cap, LastFile); }
            catch (Exception e) { Plugin.Logger.LogWarning("Foot swap: couldn't save the toe foot: " + e.Message); }
        }

        private Capture Load()
        {
            var path = KeyFile(File.Path);
            if (_cap != null && (_capFile == path || _capFile == LastFile)) return _cap;
            foreach (var f in new[] { path, LastFile })
            {
                try { if (System.IO.File.Exists(f)) { _cap = Read(f); _capFile = f; _built = null; return _cap; } }
                catch (Exception e) { Plugin.Logger.LogWarning($"Foot swap: couldn't read {f}: {e.Message}"); }
            }
            return null;
        }

        private void Put(SkinnedMeshRenderer smr, Animator a, Capture cap)
        {
            // The model's bones by name (the copy's bones are found again on whatever model it goes on).
            var byName = new Dictionary<string, Transform>();
            foreach (var t in a.GetComponentsInChildren<Transform>(true)) if (t != null && !byName.ContainsKey(t.name)) byName[t.name] = t;
            var bones = new Transform[cap.Bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                if (!byName.TryGetValue(cap.Bones[i], out bones[i])) throw new Exception($"the model has no bone '{cap.Bones[i]}'");
            }
            if (_built == null)
            {
                var m = new Mesh();
                m.name = cap.Name;
                m.vertices = cap.V;
                if (cap.N != null && cap.N.Length == cap.V.Length) UnityReflect.SetArray(m, "normals", cap.N);
                if (cap.UV != null && cap.UV.Length == cap.V.Length) UnityReflect.SetArray(m, "uv", cap.UV);
                if (cap.T != null && cap.T.Length == cap.V.Length) UnityReflect.SetArray(m, "tangents", cap.T);
                UnityReflect.SetArray(m, "triangles", cap.Tris);
                UnityReflect.SetArray(m, "boneWeights", cap.W);
                UnityReflect.SetArray(m, "bindposes", cap.Bind);
                m.RecalculateBounds();
                _built = m;
                _ours.Add(m.GetInstanceID());
            }
            Compat.SetBones(smr, bones);
            smr.sharedMesh = _built;
            Features.Body.MarkDirty();   // body sliders (Foot Size...) apply to it too
        }

        private static int Print(Vector3[] v)
        {
            var h = new HashCode();
            h.Add(v.Length);
            int step = Math.Max(1, v.Length / 97);
            for (int i = 0; i < v.Length; i += step) { h.Add(v[i].x); h.Add(v[i].y); h.Add(v[i].z); }
            return h.ToHashCode();
        }

        // ------------------------------------------------------------------ file format

        private static void Save(Capture c, string path)
        {
            using var w = new BinaryWriter(System.IO.File.Create(path));
            w.Write("VRoidPlusFoot1"); w.Write(c.Name ?? ""); w.Write(c.Print);
            w.Write(c.V.Length);
            foreach (var p in c.V) { w.Write(p.x); w.Write(p.y); w.Write(p.z); }
            bool hasN = c.N != null && c.N.Length == c.V.Length; w.Write(hasN);
            if (hasN) foreach (var p in c.N) { w.Write(p.x); w.Write(p.y); w.Write(p.z); }
            bool hasT = c.T != null && c.T.Length == c.V.Length; w.Write(hasT);
            if (hasT) foreach (var p in c.T) { w.Write(p.x); w.Write(p.y); w.Write(p.z); w.Write(p.w); }
            bool hasUV = c.UV != null && c.UV.Length == c.V.Length; w.Write(hasUV);
            if (hasUV) foreach (var p in c.UV) { w.Write(p.x); w.Write(p.y); }
            w.Write(c.Tris.Length); foreach (var t in c.Tris) w.Write(t);
            foreach (var b in c.W)
            {
                w.Write(b.boneIndex0); w.Write(b.weight0); w.Write(b.boneIndex1); w.Write(b.weight1);
                w.Write(b.boneIndex2); w.Write(b.weight2); w.Write(b.boneIndex3); w.Write(b.weight3);
            }
            w.Write(c.Bones.Length);
            for (int i = 0; i < c.Bones.Length; i++)
            {
                w.Write(c.Bones[i]);
                var m = c.Bind[i];
                for (int k = 0; k < 16; k++) w.Write(m[k]);
            }
        }

        private static Capture Read(string path)
        {
            using var r = new BinaryReader(System.IO.File.OpenRead(path));
            if (r.ReadString() != "VRoidPlusFoot1") throw new InvalidDataException("not a saved foot");
            var c = new Capture { Name = r.ReadString(), Print = r.ReadInt32() };
            int n = r.ReadInt32();
            c.V = new Vector3[n]; for (int i = 0; i < n; i++) c.V[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            if (r.ReadBoolean()) { c.N = new Vector3[n]; for (int i = 0; i < n; i++) c.N[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); }
            if (r.ReadBoolean()) { c.T = new Vector4[n]; for (int i = 0; i < n; i++) c.T[i] = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); }
            if (r.ReadBoolean()) { c.UV = new Vector2[n]; for (int i = 0; i < n; i++) c.UV[i] = new Vector2(r.ReadSingle(), r.ReadSingle()); }
            int nt = r.ReadInt32(); c.Tris = new int[nt]; for (int i = 0; i < nt; i++) c.Tris[i] = r.ReadInt32();
            c.W = new BoneWeight[n];
            for (int i = 0; i < n; i++)
                c.W[i] = UnityReflect.MakeBoneWeight(r.ReadInt32(), r.ReadSingle(), r.ReadInt32(), r.ReadSingle(), r.ReadInt32(), r.ReadSingle(), r.ReadInt32(), r.ReadSingle());
            int nb = r.ReadInt32();
            c.Bones = new string[nb]; c.Bind = new Matrix4x4[nb];
            for (int i = 0; i < nb; i++)
            {
                c.Bones[i] = r.ReadString();
                var m = new Matrix4x4();
                for (int k = 0; k < 16; k++) m[k] = r.ReadSingle();
                c.Bind[i] = m;
            }
            return c;
        }
    }
}
