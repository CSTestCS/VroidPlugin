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

        public class Sphere { public HumanBodyBones Bone; public Vector3 Center; public float Radius; }
        /// <summary>Spheres in the source model's root space at rest.</summary>
        public List<Sphere> Spheres = new();
        public readonly Dictionary<HumanBodyBones, Vector3> BonePos = new();
        public string Info = "not run yet";
        private string _fitKey = "";
        private float _fitDue;
        private int _fitVersion;

        private static SkinnedMeshRenderer BodyOf(Animator a) =>
            a.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(s => s != null && s.gameObject.name == "Body" && s.sharedMesh != null);

        private string WantKey(Animator a, SkinnedMeshRenderer body) =>
            $"{a.GetInstanceID()}|{body.sharedMesh.GetInstanceID()}|{Features.Body.ShapeKey}|{Fit:F2}|{Detail}";

        /// <summary>Fits now if the body changed (used right before an export).</summary>
        public void EnsureFitted()
        {
            var a = Avatar.Animator;
            if (a == null || !AnyOn) return;
            var body = BodyOf(a);
            if (body == null) return;
            var key = WantKey(a, body);
            if (key != _fitKey) { FitNow(a, body); _fitKey = key; _fitDue = 0; }
        }

        /// <summary>Inverse of an affine matrix (rotation/scale + translation), without Unity's native call.</summary>
        internal static Matrix4x4 Inverse(Matrix4x4 m)
        {
            float a00 = m.m00, a01 = m.m01, a02 = m.m02, a10 = m.m10, a11 = m.m11, a12 = m.m12, a20 = m.m20, a21 = m.m21, a22 = m.m22;
            float det = a00 * (a11 * a22 - a12 * a21) - a01 * (a10 * a22 - a12 * a20) + a02 * (a10 * a21 - a11 * a20);
            var r = new Matrix4x4();
            if (Math.Abs(det) < 1e-12f) { r.m00 = r.m11 = r.m22 = r.m33 = 1; return r; }
            r.m00 = (a11 * a22 - a12 * a21) / det; r.m01 = (a02 * a21 - a01 * a22) / det; r.m02 = (a01 * a12 - a02 * a11) / det;
            r.m10 = (a12 * a20 - a10 * a22) / det; r.m11 = (a00 * a22 - a02 * a20) / det; r.m12 = (a02 * a10 - a00 * a12) / det;
            r.m20 = (a10 * a21 - a11 * a20) / det; r.m21 = (a01 * a20 - a00 * a21) / det; r.m22 = (a00 * a11 - a01 * a10) / det;
            r.m03 = -(r.m00 * m.m03 + r.m01 * m.m13 + r.m02 * m.m23);
            r.m13 = -(r.m10 * m.m03 + r.m11 * m.m13 + r.m12 * m.m23);
            r.m23 = -(r.m20 * m.m03 + r.m21 * m.m13 + r.m22 * m.m23);
            r.m33 = 1;
            return r;
        }

        private static Matrix4x4 MeshToRoot(SkinnedMeshRenderer smr, Transform root) =>
            (Matrix4x4)UnityReflect.Get(root, "worldToLocalMatrix") * (Matrix4x4)UnityReflect.Get(smr.transform, "localToWorldMatrix");

        /// <summary>
        /// Each humanoid bone's frame at rest, in the model's root space, from the skinned meshes' bind poses
        /// (so it's right even while the model is posed).
        /// </summary>
        private static Dictionary<int, Matrix4x4> RestFrames(Animator a)
        {
            var want = new HashSet<int>();
            for (var b = Hips; b < LastBone; b++) { var t = a.GetBoneTransform(b); if (t != null) want.Add(t.GetInstanceID()); }
            var res = new Dictionary<int, Matrix4x4>();
            var smrs = a.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => s != null && s.sharedMesh != null)
                        .OrderByDescending(s => s.gameObject.name == "Body").ToList();
            foreach (var smr in smrs)
            {
                var bones = smr.bones;
                var bind = Copy.BindPoses(smr.sharedMesh);
                if (bind.Length != bones.Length) continue;
                Matrix4x4? m2r = null;
                for (int i = 0; i < bones.Length; i++)
                {
                    var t = bones[i];
                    if (t == null) continue;
                    var id = t.GetInstanceID();
                    if (!want.Contains(id) || res.ContainsKey(id)) continue;
                    m2r ??= MeshToRoot(smr, a.transform);
                    res[id] = m2r.Value * Inverse(bind[i]);
                }
                if (res.Count >= want.Count) break;
            }
            return res;
        }

        private static IEnumerable<(HumanBodyBones a, HumanBodyBones b, bool torso)> Segments(Animator an)
        {
            var chain = new[] { Hips, Spine, Chest, UpperChest, Neck, Head }.Where(b => an.GetBoneTransform(b) != null).ToList();
            for (int i = 0; i + 1 < chain.Count; i++) yield return (chain[i], chain[i + 1], chain[i] != Neck);
            foreach (var (x, y) in new[] { (LeftUpperLeg, LeftLowerLeg), (RightUpperLeg, RightLowerLeg), (LeftLowerLeg, LeftFoot), (RightLowerLeg, RightFoot),
                                           (LeftUpperArm, LeftLowerArm), (RightUpperArm, RightLowerArm), (LeftLowerArm, LeftHand), (RightLowerArm, RightHand) })
                if (an.GetBoneTransform(x) != null && an.GetBoneTransform(y) != null) yield return (x, y, false);
        }

        private void FitNow(Animator a, SkinnedMeshRenderer body)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var mesh = body.sharedMesh;
            var verts = Copy.Vertices(mesh);
            var weights = Copy.BoneWeights(mesh);
            var bones = body.bones;
            if (weights.Length != verts.Length) { Info = "the body mesh's skin data doesn't line up"; Spheres = new List<Sphere>(); return; }
            var human = new Dictionary<int, HumanBodyBones>();
            for (var b = Hips; b < LastBone; b++) { var t = a.GetBoneTransform(b); if (t != null) human[t.GetInstanceID()] = b; }
            var rest = RestFrames(a);
            BonePos.Clear();
            foreach (var kv in human)
            {
                var t = a.GetBoneTransform(kv.Value);
                BonePos[kv.Value] = rest.TryGetValue(kv.Key, out var m) ? new Vector3(m.m03, m.m13, m.m23) : ((Matrix4x4)UnityReflect.Get(a.transform, "worldToLocalMatrix")).MultiplyPoint3x4(t.position);
            }
            // Each mesh bone's humanoid owner; physics bones (bust...) and anything under them don't count.
            var owner = new int[bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                owner[i] = -1;
                for (var p = bones[i]; p != null; p = p.parent)
                {
                    if (p.name.StartsWith("J_Sec_", StringComparison.Ordinal)) break;
                    if (human.TryGetValue(p.GetInstanceID(), out var hb)) { owner[i] = (int)hb; break; }
                }
            }
            var m2r = MeshToRoot(body, a.transform);
            var pts = new Dictionary<HumanBodyBones, List<Vector3>>();
            for (int v = 0; v < verts.Length; v++)
            {
                var w = weights[v];
                int bi = w.boneIndex0; float bw = w.weight0;
                if (w.weight1 > bw) { bi = w.boneIndex1; bw = w.weight1; }
                if (w.weight2 > bw) { bi = w.boneIndex2; bw = w.weight2; }
                if (w.weight3 > bw) { bi = w.boneIndex3; }
                if (bi < 0 || bi >= owner.Length || owner[bi] < 0) continue;
                var hb = (HumanBodyBones)owner[bi];
                if (!pts.TryGetValue(hb, out var list)) pts[hb] = list = new List<Vector3>();
                list.Add(m2r.MultiplyPoint3x4(verts[v]));
            }
            var result = new List<Sphere>();
            foreach (var (ba, bb, torso) in Segments(a))
                if (pts.TryGetValue(ba, out var list) && BonePos.ContainsKey(ba) && BonePos.ContainsKey(bb))
                    FitSegment(ba, BonePos[ba], BonePos[bb], torso, list, result);
            Spheres = result;
            _fitVersion++;
            Info = $"{result.Count} fitted spheres on {result.Select(s => s.Bone).Distinct().Count()} bones (fitted in {sw.ElapsedMilliseconds} ms)";
        }

        private static float Pct(List<float> sorted, float p) => sorted[Math.Clamp((int)(p * (sorted.Count - 1)), 0, sorted.Count - 1)];

        private void FitSegment(HumanBodyBones bone, Vector3 a, Vector3 b, bool torso, List<Vector3> pts, List<Sphere> outList)
        {
            var axis = b - a;
            float L = axis.magnitude;
            if (L < 1e-4f) return;
            var d = axis / L;
            var u = Vector3.ProjectOnPlane(Vector3.right, d);
            if (u.sqrMagnitude < 0.1f) u = Vector3.ProjectOnPlane(Vector3.forward, d);
            u.Normalize();
            var v = Vector3.Cross(d, u);
            float lo = torso ? -0.6f * L : 0f, hi = L;

            var sel = new List<(float t, float x, float y)>(pts.Count);
            foreach (var p in pts)
            {
                var q = p - a;
                float t = Vector3.Dot(q, d);
                if (t < lo || t > hi) continue;
                sel.Add((t, Vector3.Dot(q, u), Vector3.Dot(q, v)));
            }
            if (sel.Count < 20) return;
            var ts = sel.Select(s => s.t).OrderBy(x => x).ToList();
            float tmin = Pct(ts, 0.02f), tmax = Pct(ts, 0.98f);
            var radial = sel.Select(s => (float)Math.Sqrt(s.x * s.x + s.y * s.y)).OrderBy(x => x).ToList();
            float r0 = Math.Max(Pct(radial, 0.5f), 0.01f);
            int detail = Detail;
            float spacing = r0 * new[] { 1.6f, 1.0f, 0.7f }[detail];
            int cap = torso ? new[] { 2, 3, 5 }[detail] : new[] { 3, 5, 8 }[detail];
            int n = Math.Clamp((int)Math.Ceiling((tmax - tmin) / Math.Max(spacing, 0.005f)), 1, cap);
            float step = (tmax - tmin) / n;
            float fit = Fit;
            for (int k = 0; k < n; k++)
            {
                float tc = tmin + (k + 0.5f) * step;
                float win = Math.Max(step * 0.75f, 0.01f);
                var xs = new List<float>(); var ys = new List<float>();
                foreach (var s in sel) if (Math.Abs(s.t - tc) <= win) { xs.Add(s.x); ys.Add(s.y); }
                if (xs.Count < 20) continue;
                xs.Sort(); ys.Sort();
                float x5 = Pct(xs, 0.05f), x95 = Pct(xs, 0.95f), y5 = Pct(ys, 0.05f), y95 = Pct(ys, 0.95f);
                float w = (x95 - x5) / 2, h = (y95 - y5) / 2;
                var c = a + d * tc + u * ((x95 + x5) / 2) + v * ((y95 + y5) / 2);
                float major = Math.Max(w, h), minor = Math.Min(w, h);
                // A thin sliver at the end of the bone's range (only an edge of the body): skip it.
                if (minor < 0.005f || minor < 0.35f * r0) continue;
                if (torso && major > 1.3f * minor)
                {
                    // Wide cross-section (hips, waist, chest): several spheres side by side, each as thick as the body is deep.
                    var e = w >= h ? u : v;
                    int m = Math.Clamp((int)Math.Round(major / minor), 2, new[] { 2, 3, 4 }[detail]);
                    for (int j = 0; j < m; j++)
                    {
                        float s = -(major - minor) + 2 * (major - minor) * j / (m - 1);
                        outList.Add(new Sphere { Bone = bone, Center = c + e * s, Radius = minor * fit });
                    }
                }
                else outList.Add(new Sphere { Bone = bone, Center = c, Radius = (w + h) / 2 * fit });
            }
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

            var src = Avatar.Animator;
            if (src == null) return;
            var photo = Avatar.AllHumanoids().Where(x => x != null && x.gameObject.name == "PhotoBoothModel").ToList();
            if (!AnyOn)
            {
                foreach (var m in photo) Apply(m, true);
                if (_holders.Count > 0) DropHolders();
                Info = "off";
                return;
            }
            var body = BodyOf(src);
            if (body == null) { Info = "no Body mesh on the character"; return; }
            var key = WantKey(src, body);
            if (key != _fitKey)
            {
                // Let the body sliders finish reshaping first; then fit once.
                if (_fitDue == 0) _fitDue = Time.unscaledTime + 1.2f;
                if (Time.unscaledTime >= _fitDue) { FitNow(src, body); _fitKey = key; _fitDue = 0; }
            }
            if (Spheres.Count == 0) return;
            foreach (var m in photo) Apply(m, false);
        }

        private void Apply(Animator model, bool restore)
        {
            var springs = Compat.FindComponentsByTypeName("VRM.VRMSpringBone, VRM")
                .Where(c => c != null && c.transform.IsChildOf(model.transform)).ToList();
            if (springs.Count == 0) return;
            Dictionary<HumanBodyBones, object> ours = restore ? new() : EnsureGroups(model);
            var fittedBones = new HashSet<int>();
            foreach (var hb in ours.Keys) { var t = model.GetBoneTransform(hb); if (t != null) fittedBones.Add(t.GetInstanceID()); }
            var stamp = restore ? "restore" : $"{_fitVersion}|{string.Join(",", Cats.Select(c => IsOn(c.Id) ? 1 : 0))}";
            int using_ = 0;
            foreach (var c in springs)
            {
                int id = c.GetInstanceID();
                var w = Compat.CastTo(c, _springType);
                if (w == null) continue;
                var cat = PhysicsTuning.CategoryOf(w);
                var st = stamp + "|" + cat;
                bool on = !restore && cat != "bust" && IsOn(cat);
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
            if (!restore && Spheres.Count > 0)
                Info = $"{Spheres.Count} fitted spheres on {ours.Count} bones, used by {using_} of {springs.Count} springs in photo mode";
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
            Dictionary<int, Matrix4x4> rest = null;
            foreach (var g in Spheres.GroupBy(s => s.Bone))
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
                if (!_groupFit.TryGetValue(cid, out var ver) || ver != _fitVersion)
                {
                    rest ??= RestFrames(model);
                    var frame = rest.TryGetValue(bone.GetInstanceID(), out var f) ? f
                        : (Matrix4x4)UnityReflect.Get(model.transform, "worldToLocalMatrix") * (Matrix4x4)UnityReflect.Get(bone, "localToWorldMatrix");
                    var inv = Inverse(frame);
                    var items = g.ToList();
                    var arr = Array.CreateInstance(_sphereType, items.Count);
                    for (int i = 0; i < items.Count; i++)
                    {
                        var sc = Activator.CreateInstance(_sphereType);
                        UnityReflect.Set(sc, "Offset", inv.MultiplyPoint3x4(items[i].Center));
                        UnityReflect.Set(sc, "Radius", items[i].Radius);
                        arr.SetValue(sc, i);
                    }
                    var p = comp.GetType().GetProperty("Colliders");
                    p!.SetValue(comp, p.PropertyType.IsAssignableFrom(arr.GetType()) ? arr : Activator.CreateInstance(p.PropertyType, new object[] { arr }));
                    _groupFit[cid] = _fitVersion;
                }
                res[g.Key] = comp;
            }
            return res;
        }

        // ------------------------------------------------------------------ export

        private static string VrmName(HumanBodyBones b) { var n = b.ToString(); return char.ToLowerInvariant(n[0]) + n.Substring(1); }

        /// <summary>What GlbColliders writes into an export: offsets from each bone in the model's axes.</summary>
        public GlbColliders.Spec ExportSpec()
        {
            var spec = new GlbColliders.Spec();
            if (!AnyOn) return spec;
            // VRM files have the model facing +Z (Unity axes). If this model faces the other way in its own
            // space (right leg at -X), turn the offsets around so front stays front.
            bool flip = BonePos.TryGetValue(LeftUpperLeg, out var l) && BonePos.TryGetValue(RightUpperLeg, out var r) && r.x < l.x;
            foreach (var s in Spheres)
            {
                if (!BonePos.TryGetValue(s.Bone, out var bp)) continue;
                var o = s.Center - bp;
                if (flip) o = new Vector3(-o.x, o.y, -o.z);
                spec.Spheres.Add((VrmName(s.Bone), o.x, o.y, o.z, s.Radius));
            }
            foreach (var c in Cats.Where(c => IsOn(c.Id))) spec.CatBones[c.Id] = new HashSet<string>(c.Bones.Select(VrmName));
            return spec;
        }
    }
}
