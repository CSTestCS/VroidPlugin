using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using static UnityEngine.HumanBodyBones;

namespace VRoidPlus
{
    /// <summary>
    /// Body collisions fitted to the body's actual shape. VRoid gives the body a few rough spheres (three equal
    /// ones per thigh, nothing on the hips or lower legs for skirts). This reads the body mesh - with the body
    /// sliders and thigh squish applied - and places spheres along each bone sized to the body's cross-section
    /// there (wide parts like the hips get several side by side). Each spring then gets the ones it needs:
    /// skirts the hips and legs, ties and hems the torso, hair the neck, back, shoulders and arms.
    /// Used in photo mode and written into exports (GlbColliders). Settings belong to the .vroid file.
    /// The fitting runs once per body change (a few ms); the physics cost is a few thousand distance checks
    /// per frame.
    /// </summary>
    internal class BodyColliders
    {
        public static readonly (string Id, string Label, HumanBodyBones[] Bones)[] Cats =
        {
            ("skirt", "Skirts, dresses & coats", new[] { Hips, Spine, Chest, LeftUpperLeg, RightUpperLeg, LeftLowerLeg, RightLowerLeg }),
            ("other", "Ties, shirt hems & accessories", new[] { Hips, Spine, Chest, UpperChest, LeftUpperLeg, RightUpperLeg }),
            ("hair", "Hair", new[] { Neck, UpperChest, Chest, Spine, LeftUpperArm, RightUpperArm, LeftLowerArm, RightLowerArm }),
        };
        public static readonly string[] DetailLabels = { "Low", "Normal", "High" };
        public const string HolderName = "VRoidPlus_Colliders";

        // ------------------------------------------------------------------ settings (per .vroid file)

        private static ModelFile File => ModelFile.Current;
        public bool IsOn(string cat) => !File.Values.ContainsKey("phys.coll.off." + cat);
        public void SetOn(string cat, bool on)
        {
            if (on) File.Values.Remove("phys.coll.off." + cat); else File.Values["phys.coll.off." + cat] = 1f;
            _next = 0;
        }
        public bool AnyOn => Cats.Any(c => IsOn(c.Id));
        public float Fit => File.Values.TryGetValue("phys.coll.fit", out var v) ? v : 1f;
        public void SetFit(float v)
        {
            if (Mathf.Approximately(v, 1f)) File.Values.Remove("phys.coll.fit"); else File.Values["phys.coll.fit"] = v;
        }
        public int Detail => File.Values.TryGetValue("phys.coll.detail", out var v) ? Math.Clamp((int)Math.Round(v), 0, 2) : 1;
        public void SetDetail(int d)
        {
            d = Math.Clamp(d, 0, 2);
            if (d == 1) File.Values.Remove("phys.coll.detail"); else File.Values["phys.coll.detail"] = d;
        }
        public bool IsDefault => !File.Values.Keys.Any(k => k.StartsWith("phys.coll.", StringComparison.Ordinal));
        public void ResetSettings()
        {
            foreach (var k in File.Values.Keys.Where(k => k.StartsWith("phys.coll.", StringComparison.Ordinal)).ToList()) File.Values.Remove(k);
            _next = 0;
        }

        // ------------------------------------------------------------------ fitting

        /// <summary>A fitted sphere: its bone, its centre in that bone's own frame, its radius.</summary>
        public struct Sphere { public HumanBodyBones Bone; public Vector3 Local; public float Radius; }
        private class ModelFit { public string Key = ""; public List<Sphere> Spheres = new(); public int Version; }
        /// <summary>Per photo mode model: fitted to that model's own body mesh and skeleton.</summary>
        private readonly Dictionary<int, ModelFit> _fits = new();
        public string Info = "not run yet";
        private float _fitDue;
        private int _fitVersion;

        private static SkinnedMeshRenderer BodyOf(Animator a) =>
            a.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(s => s != null && s.gameObject.name == "Body" && s.sharedMesh != null);

        private string WantKey(Animator a, SkinnedMeshRenderer body) =>
            $"{a.GetInstanceID()}|{body.sharedMesh.GetInstanceID()}|{Features.Body.ShapeKey}|{Fit:F2}|{Detail}";

        /// <summary>Inverse of an affine matrix (rotation/scale + translation), without Unity's native call.</summary>
        internal static Matrix4x4 Inverse(Matrix4x4 m)
        {
            var a = ToAffine(m).Inverse();
            var r = Matrix4x4.identity;
            r.m00 = a.X.X; r.m10 = a.X.Y; r.m20 = a.X.Z;
            r.m01 = a.Y.X; r.m11 = a.Y.Y; r.m21 = a.Y.Z;
            r.m02 = a.Z.X; r.m12 = a.Z.Y; r.m22 = a.Z.Z;
            r.m03 = a.T.X; r.m13 = a.T.Y; r.m23 = a.T.Z;
            return r;
        }

        private static Affine ToAffine(Matrix4x4 m) => new Affine
        {
            X = new System.Numerics.Vector3(m.m00, m.m10, m.m20),
            Y = new System.Numerics.Vector3(m.m01, m.m11, m.m21),
            Z = new System.Numerics.Vector3(m.m02, m.m12, m.m22),
            T = new System.Numerics.Vector3(m.m03, m.m13, m.m23),
        };

        private static readonly Dictionary<string, HumanBodyBones> ByVrmName =
            Enum.GetValues(typeof(HumanBodyBones)).Cast<HumanBodyBones>().Where(b => b != LastBone).ToDictionary(VrmName, b => b);

        /// <summary>
        /// Fits the spheres to this model's own body mesh, in its bind pose (the shape it's skinned from), and
        /// keeps each sphere in its bone's own frame - so it follows the bone however the model is posed.
        /// </summary>
        private ModelFit FitNow(Animator a, SkinnedMeshRenderer body)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var fit = new ModelFit();
            var mesh = body.sharedMesh;
            var verts = Copy.Vertices(mesh);
            var weights = Copy.BoneWeights(mesh);
            var bind = Copy.BindPoses(mesh);
            var bones = body.bones;
            if (weights.Length != verts.Length || bind.Length != bones.Length) { Info = "the body mesh's skin data doesn't line up"; return fit; }
            var human = new Dictionary<int, HumanBodyBones>();
            for (var b = Hips; b < LastBone; b++) { var t = a.GetBoneTransform(b); if (t != null) human[t.GetInstanceID()] = b; }

            // Each mesh bone's humanoid owner (physics bones like the bust's, and what's under them, don't count),
            // and each humanoid bone's rest frame in mesh space.
            var owner = new string[bones.Length];
            var frames = new Dictionary<string, Affine>();
            for (int i = 0; i < bones.Length; i++)
            {
                if (bones[i] == null) continue;
                if (human.TryGetValue(bones[i].GetInstanceID(), out var own)) frames[VrmName(own)] = ToAffine(bind[i]).Inverse();
                for (var p = bones[i]; p != null; p = p.parent)
                {
                    if (p.name.IndexOf("J_Sec_", StringComparison.Ordinal) >= 0) break;
                    if (human.TryGetValue(p.GetInstanceID(), out var hb)) { owner[i] = VrmName(hb); break; }
                }
            }
            // Bones the body isn't skinned to (rare): where they are now, relative to the mesh.
            Matrix4x4? w2m = null;
            foreach (var kv in human)
            {
                var name = VrmName(kv.Value);
                if (frames.ContainsKey(name)) continue;
                w2m ??= (Matrix4x4)UnityReflect.Get(body.transform, "worldToLocalMatrix");
                frames[name] = ToAffine(w2m.Value * (Matrix4x4)UnityReflect.Get(a.GetBoneTransform(kv.Value), "localToWorldMatrix"));
            }

            var nv = new System.Numerics.Vector3[verts.Length];
            var vOwner = new string[verts.Length];
            for (int v = 0; v < verts.Length; v++)
            {
                nv[v] = new System.Numerics.Vector3(verts[v].x, verts[v].y, verts[v].z);
                var w = weights[v];
                int bi = w.boneIndex0; float bw = w.weight0;
                if (w.weight1 > bw) { bi = w.boneIndex1; bw = w.weight1; }
                if (w.weight2 > bw) { bi = w.boneIndex2; bw = w.weight2; }
                if (w.weight3 > bw) { bi = w.boneIndex3; }
                vOwner[v] = bi >= 0 && bi < owner.Length ? owner[bi] : null;
            }
            var res = BodyFit.Fit(nv, vOwner, frames, Detail, Fit, out var info);
            foreach (var r in res)
                if (ByVrmName.TryGetValue(r.Bone, out var hb))
                    fit.Spheres.Add(new Sphere { Bone = hb, Local = new Vector3(r.Local.X, r.Local.Y, r.Local.Z), Radius = r.Radius });
            fit.Version = ++_fitVersion;
            Info = $"{info} (fitted in {sw.ElapsedMilliseconds} ms)";
            return fit;
        }

        // ------------------------------------------------------------------ photo mode

        private static Type _springType, _groupType, _sphereType;
        private float _next;
        private readonly Dictionary<int, object[]> _origGroups = new();    // spring id -> VRoid's own collider groups
        private readonly Dictionary<int, string> _applied = new();          // spring id -> what was applied
        private readonly Dictionary<int, object> _ourGroups = new();        // holder object id -> our group component
        private readonly Dictionary<(int model, HumanBodyBones bone), (Transform holder, Transform bone)> _holders = new();

        /// <summary>Every frame (LateUpdate): our collider holders take their bone's place, like children would.</summary>
        public void Follow()
        {
            if (_holders.Count == 0) return;
            List<(int, HumanBodyBones)> gone = null;
            foreach (var kv in _holders)
            {
                var (holder, bone) = kv.Value;
                if (holder == null || bone == null) { (gone ??= new()).Add(kv.Key); continue; }
                holder.position = bone.position;
                holder.rotation = bone.rotation;
            }
            if (gone == null) return;
            foreach (var k in gone)
            {
                var h = _holders[k].holder;
                if (h != null) UnityEngine.Object.Destroy(h.gameObject);
                _holders.Remove(k);
            }
        }

        private void DropHolders()
        {
            foreach (var (h, _) in _holders.Values) if (h != null) UnityEngine.Object.Destroy(h.gameObject);
            _holders.Clear();
            _ourGroups.Clear();
            _groupFit.Clear();
        }
        private readonly Dictionary<int, int> _groupFit = new();            // our group component id -> fit version
        public int SpringsUsing;

        private float _suspendUntil;

        /// <summary>Puts VRoid's own collisions back on photo mode's model for a while (VRoid is copying/exporting).</summary>
        public void Suspend(float seconds)
        {
            _suspendUntil = Time.unscaledTime + seconds;
            if (_origGroups.Count == 0) return;
            foreach (var m in Avatar.AllHumanoids().Where(x => x != null && x.gameObject.name == "PhotoBoothModel")) Apply(m, true);
            _applied.Clear();
        }

        private bool _held;

        /// <summary>VRoid's export/upload screen is open or photo mode is closing: VRoid's own collisions only
        /// (VRoid copies the model's physics there; the fitted ones still go into exported files).</summary>
        public void Hold(bool on)
        {
            if (on) { Suspend(0f); _held = true; }
            else { _held = false; _suspendUntil = Time.unscaledTime + 1f; }
        }

        public void Update()
        {
            if (_held || Time.unscaledTime < _suspendUntil) return;
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;
            _springType ??= ReflectionPath.FindType("VRM.VRMSpringBone");
            _groupType ??= ReflectionPath.FindType("VRM.VRMSpringBoneColliderGroup");
            _sphereType ??= ReflectionPath.FindType("VRM.VRMSpringBoneColliderGroup+SphereCollider") ?? _groupType?.GetNestedType("SphereCollider");
            if (_springType == null || _groupType == null || _sphereType == null) { Info = "VRoid's spring bone types not found"; return; }

            var photo = Avatar.AllHumanoids().Where(x => x != null && x.gameObject.name == "PhotoBoothModel").ToList();
            if (!AnyOn)
            {
                foreach (var m in photo) Apply(m, true);
                if (_holders.Count > 0) DropHolders();
                Info = "off";
                return;
            }
            foreach (var k in _fits.Keys.Where(k => !photo.Any(m => m.GetInstanceID() == k)).ToList()) _fits.Remove(k);
            foreach (var m in photo)
            {
                var body = BodyOf(m);
                if (body == null) { Info = "no Body mesh on the photo mode model"; continue; }
                var key = WantKey(m, body);
                _fits.TryGetValue(m.GetInstanceID(), out var have);
                if (have == null || have.Key != key)
                {
                    // Let the body sliders finish reshaping first; then fit once.
                    if (_fitDue == 0) _fitDue = Time.unscaledTime + 1.2f;
                    if (Time.unscaledTime < _fitDue) { if (have == null) continue; }
                    else { have = FitNow(m, body); have.Key = key; _fits[m.GetInstanceID()] = have; _fitDue = 0; }
                }
                if (have.Spheres.Count > 0) Apply(m, false);
            }
        }

        private void Apply(Animator model, bool restore)
        {
            var springs = Compat.FindComponentsByTypeName("VRM.VRMSpringBone, VRM")
                .Where(c => c != null && c.transform.IsChildOf(model.transform)).ToList();
            if (springs.Count == 0) return;
            Dictionary<HumanBodyBones, object> ours = restore ? new() : EnsureGroups(model);
            var fittedBones = new HashSet<int>();
            foreach (var hb in ours.Keys) { var t = model.GetBoneTransform(hb); if (t != null) fittedBones.Add(t.GetInstanceID()); }
            var stamp = restore ? "restore" : $"{(_fits.TryGetValue(model.GetInstanceID(), out var fv) ? fv.Version : 0)}|{string.Join(",", Cats.Select(c => IsOn(c.Id) ? 1 : 0))}";
            int using_ = 0;
            foreach (var c in springs)
            {
                int id = c.GetInstanceID();
                var w = Compat.CastTo(c, _springType);
                if (w == null) continue;
                var cat = PhysicsTuning.CategoryOf(w);
                var st = stamp + "|" + cat;
                // The bust and the plugin's jiggle bones never get body collisions (they'd be pushed around).
                bool on = !restore && cat != "bust" && cat != "jiggle" && Cats.Any(x => x.Id == cat) && IsOn(cat);
                if (on) using_++;
                if (_applied.TryGetValue(id, out var was) && was == st) continue;
                if (restore && !_origGroups.ContainsKey(id)) continue;
                try
                {
                    if (!_origGroups.ContainsKey(id)) _origGroups[id] = ReadGroups(w);
                    var orig = _origGroups[id];
                    object[] list = orig;
                    if (on)
                    {
                        var bones = Cats.First(x => x.Id == cat).Bones;
                        list = orig.Where(g => g is Component gc && gc != null && gc.gameObject.name != HolderName && !fittedBones.Contains(gc.transform.GetInstanceID()))
                                   .Concat(bones.Where(ours.ContainsKey).Select(b => ours[b])).ToArray();
                    }
                    WriteGroups(w, list);
                    Features.Physics.Resetup(c);
                    _applied[id] = st;
                }
                catch (Exception e) { Info = "couldn't change a spring's collisions: " + (e.InnerException ?? e).Message; }
            }
            SpringsUsing = using_;
            if (!restore && _fits.TryGetValue(model.GetInstanceID(), out var mf) && mf.Spheres.Count > 0)
                Info = $"{mf.Spheres.Count} fitted spheres on {ours.Count} bones, used by {using_} of {springs.Count} springs in photo mode";
        }

        private object[] ReadGroups(object spring)
        {
            var arr = UnityReflect.Get(spring, "ColliderGroups");
            if (arr is not IEnumerable e) return Array.Empty<object>();
            return e.Cast<object>().Where(x => x != null).ToArray();
        }

        private void WriteGroups(object spring, object[] groups)
        {
            var p = spring.GetType().GetProperty("ColliderGroups");
            var typed = Array.CreateInstance(_groupType, groups.Length);
            for (int i = 0; i < groups.Length; i++) typed.SetValue(Compat.CastTo(groups[i], _groupType), i);
            p!.SetValue(spring, p.PropertyType.IsAssignableFrom(typed.GetType()) ? typed : Activator.CreateInstance(p.PropertyType, new object[] { typed }));
        }

        /// <summary>Our collider group on each fitted bone of a model (made once, updated when the fit changes).</summary>
        private Dictionary<HumanBodyBones, object> EnsureGroups(Animator model)
        {
            var res = new Dictionary<HumanBodyBones, object>();
            if (!_fits.TryGetValue(model.GetInstanceID(), out var mf)) return res;
            foreach (var g in mf.Spheres.GroupBy(s => s.Bone))
            {
                var bone = model.GetBoneTransform(g.Key);
                if (bone == null) continue;
                // The holder lives outside the model (VRoid copies and rebuilds its models and doesn't expect
                // extra objects in the skeleton) and follows the bone every frame (Follow).
                var hkey = (model.GetInstanceID(), g.Key);
                if (!_holders.TryGetValue(hkey, out var hb) || hb.holder == null)
                {
                    var go = new GameObject();
                    go.name = HolderName;
                    go.hideFlags = HideFlags.HideAndDontSave;
                    UnityEngine.Object.DontDestroyOnLoad(go);
                    hb = (go.transform, bone);
                    _holders[hkey] = hb;
                }
                hb.bone = bone;
                _holders[hkey] = hb;
                var holder = hb.holder;
                holder.position = bone.position;
                holder.rotation = bone.rotation;
                var hid = holder.gameObject.GetInstanceID();
                if (!_ourGroups.TryGetValue(hid, out var comp) || comp == null || (comp is Component cc && cc == null))
                    _ourGroups[hid] = comp = UnityReflect.AddComponent(holder.gameObject, _groupType);
                var cid = ((Component)comp).GetInstanceID();
                if (!_groupFit.TryGetValue(cid, out var ver) || ver != mf.Version)
                {
                    var items = g.ToList();
                    var arr = Array.CreateInstance(_sphereType, items.Count);
                    for (int i = 0; i < items.Count; i++)
                    {
                        var sc = Activator.CreateInstance(_sphereType);
                        UnityReflect.Set(sc, "Offset", items[i].Local);
                        UnityReflect.Set(sc, "Radius", items[i].Radius);
                        arr.SetValue(sc, i);
                    }
                    var p = comp.GetType().GetProperty("Colliders");
                    p!.SetValue(comp, p.PropertyType.IsAssignableFrom(arr.GetType()) ? arr : Activator.CreateInstance(p.PropertyType, new object[] { arr }));
                    _groupFit[cid] = mf.Version;
                }
                res[g.Key] = comp;
            }
            return res;
        }

        // ------------------------------------------------------------------ export

        private static string VrmName(HumanBodyBones b) { var n = b.ToString(); return char.ToLowerInvariant(n[0]) + n.Substring(1); }

        /// <summary>What GlbColliders needs for an export (it fits the spheres to the exported body itself).</summary>
        public GlbColliders.Spec ExportSpec()
        {
            var spec = new GlbColliders.Spec { Fit = Fit, Detail = Detail };
            if (!AnyOn) return spec;
            foreach (var c in Cats.Where(c => IsOn(c.Id))) spec.CatBones[c.Id] = new HashSet<string>(c.Bones.Select(VrmName));
            return spec;
        }
    }
}
