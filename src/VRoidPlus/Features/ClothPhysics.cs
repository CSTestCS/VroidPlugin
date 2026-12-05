using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace VRoidPlus
{
    public class ClothPhysicsRule
    {
        /// <summary>The clothing item's stable key (its material name, see ClothPhysics.KeyOf).</summary>
        public string Mesh = "";
        /// <summary>"skirt" (ring of chains), "hem" (ring of chains on a top's lower part), "hanging" (one chain: tie, ribbon...).</summary>
        public string Kind = "skirt";
        public int Chains = 12;
        public int Joints = 4;
        /// <summary>How much of the item moves, from its bottom edge up (0..1).</summary>
        public float Reach = 1f;

        public string Signature => $"{Kind}|{Chains}|{Joints}|{Reach:F2}";
    }

    /// <summary>
    /// Adds physics bones to clothing in photo mode (where VRoid runs VRM spring bones): new bone chains are
    /// placed in the item (a ring of chains for skirts/dresses and shirt hems, one chain for ties and other hanging
    /// items), the moving part of the mesh is re-weighted to them, and a VRM spring bone drives them using the same
    /// physics settings and colliders as VRoid's own skirt physics, so the body still pushes them away.
    /// Rules are stored with the .vroid file (ModelFile).
    /// </summary>
    internal class ClothPhysics
    {
        public static readonly (string Id, string Label)[] Kinds =
        {
            ("off", "Off"), ("skirt", "Skirt / dress"), ("hem", "Shirt hem"), ("hanging", "Tie / hanging item"),
        };

        public List<ClothPhysicsRule> Rules => ModelFile.Current.ClothPhysics;
        public ClothPhysicsRule RuleFor(string mesh) => Rules.FirstOrDefault(r => r.Mesh == mesh);

        /// <summary>The rule for an item. A rule saved under the old per-copy object name moves to the stable key.</summary>
        public ClothPhysicsRule RuleFor(SkinnedMeshRenderer smr)
        {
            var key = KeyOf(smr);
            var r = RuleFor(key);
            if (r != null) return r;
            r = RuleFor(smr.gameObject.name);
            if (r != null) r.Mesh = key;
            return r;
        }

        public readonly Dictionary<string, string> Status = new();   // item key -> what happened

        private static readonly Dictionary<int, string> _keys = new();

        /// <summary>
        /// A key for a clothing item that is the same on every copy of the model. VRoid names each copy's mesh
        /// object with a new id (e.g. "N00_007_02_Tops_01_CLOTH (0982...)" in the editor, another id in photo
        /// mode and export), but the material keeps the item's name, so settings follow the item everywhere.
        /// </summary>
        public static string KeyOf(SkinnedMeshRenderer smr)
        {
            var id = smr.GetInstanceID();
            if (_keys.TryGetValue(id, out var k)) return k;
            string mat = null;
            try { mat = (UnityReflect.Get(smr, "sharedMaterial") as UnityEngine.Object)?.name; } catch { }
            if (!string.IsNullOrEmpty(mat))
            {
                mat = mat.Replace(" (Instance)", "").Replace("(Clone)", "").Trim();
                k = "mat:" + mat;
            }
            else k = smr.gameObject.name;
            if (_keys.Count > 5000) _keys.Clear();
            return _keys[id] = k;
        }

        /// <summary>Full names of every bone this feature created this session (to recognise copies that already carry them).</summary>
        private static readonly HashSet<string> _createdNames = new();
        /// <summary>Names of the first joint of each chain this session; the export hook registers these as springs.</summary>
        public static readonly HashSet<string> ChainRoots = new();

        private class Built
        {
            public SkinnedMeshRenderer Smr;
            public Mesh Mesh;
            public string Signature;
            public Transform[] OrigBones;
            public Matrix4x4[] OrigBind;
            public BoneWeight[] OrigWeights;
            public readonly List<GameObject> Created = new();
            /// <summary>Other meshes this build changed too (clothing over the jiggle areas).</summary>
            public readonly List<Built> Also = new();
            /// <summary>Jiggle bones driven by a hidden spring: a thigh twist bone copies its driver's turn about its
            /// own Y only (roll); a butt bone copies its driver's whole spring deflection (rotation).</summary>
            public readonly List<(Transform bone, Transform driver, Quaternion restBone, Quaternion restDriver, bool roll)> Twists = new();
        }

        /// <summary>Every frame: the thigh jiggle bones take the twist (only) of their spring drivers, limited.</summary>
        private void ApplyTwists()
        {
            if (_jiggles.Count == 0) return;
            var J = Features.Jiggle;
            float gain = J.TwistGain, max = Jiggle.MaxTwist * Mathf.Deg2Rad;
            foreach (var b in _jiggles.Values)
                foreach (var (bone, driver, rest, restDriver, roll) in b.Twists)
                {
                    if (bone == null || driver == null) continue;
                    var q = driver.localRotation;
                    // The driver's turn since rest, in its rest frame: conj(rest) * q.
                    var d = Mul(Conj(restDriver), q);
                    if (!roll)
                    {
                        // Butt: the spring's deflection only (the driver hangs on the thigh, so a swinging leg
                        // sets it wobbling; the bone itself stays on the pelvis and never follows the leg).
                        // Softly limited to about 2 cm of travel at the bone's reach: a violent swing would
                        // otherwise slide the cheek far round the curve of the body and flatten it.
                        bone.localRotation = Mul(rest, SoftLimit(d, ButtTravel / Jiggle.ButtReach));
                        continue;
                    }
                    // Thigh: its twist about Y only, limited.
                    float ang = 2f * (float)Math.Atan2(d.y, d.w);
                    if (ang > Math.PI) ang -= 2f * (float)Math.PI; else if (ang < -Math.PI) ang += 2f * (float)Math.PI;
                    ang = Math.Clamp(ang * gain, -max, max);
                    bone.localRotation = Mul(rest, new Quaternion(0f, (float)Math.Sin(ang / 2), 0f, (float)Math.Cos(ang / 2)));
                }
        }

        /// <summary>How far (m) the butt bone's tip may swing, at most; reached smoothly (tanh).</summary>
        public const float ButtTravel = 0.02f;

        private static Quaternion SoftLimit(Quaternion d, float lim)
        {
            if (d.w < 0f) d = new Quaternion(-d.x, -d.y, -d.z, -d.w);
            float s = (float)Math.Sqrt(d.x * d.x + d.y * d.y + d.z * d.z);
            if (s < 1e-6f) return d;
            float ang = 2f * (float)Math.Atan2(s, d.w);
            float a2 = lim * (float)Math.Tanh(ang / lim);
            float k = (float)Math.Sin(a2 / 2) / s;
            return new Quaternion(d.x * k, d.y * k, d.z * k, (float)Math.Cos(a2 / 2));
        }

        private static Quaternion Conj(Quaternion q) => new(-q.x, -q.y, -q.z, q.w);
        private static Quaternion Mul(Quaternion a, Quaternion b) => new(
            a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
            a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
            a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w,
            a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z);
        /// <summary>The rotation part of a (rigid) matrix.</summary>
        private static Quaternion QuatOf(Matrix4x4 m)
        {
            var x = new Vector3(m.m00, m.m10, m.m20).normalized; var y = new Vector3(m.m01, m.m11, m.m21).normalized; var z = new Vector3(m.m02, m.m12, m.m22).normalized;
            float tr = x.x + y.y + z.z;
            Quaternion q;
            if (tr > 0) { float s = (float)Math.Sqrt(tr + 1f) * 2f; q = new Quaternion((y.z - z.y) / s, (z.x - x.z) / s, (x.y - y.x) / s, 0.25f * s); }
            else if (x.x > y.y && x.x > z.z) { float s = (float)Math.Sqrt(1f + x.x - y.y - z.z) * 2f; q = new Quaternion(0.25f * s, (y.x + x.y) / s, (z.x + x.z) / s, (y.z - z.y) / s); }
            else if (y.y > z.z) { float s = (float)Math.Sqrt(1f + y.y - x.x - z.z) * 2f; q = new Quaternion((y.x + x.y) / s, 0.25f * s, (z.y + y.z) / s, (z.x - x.z) / s); }
            else { float s = (float)Math.Sqrt(1f + z.z - x.x - y.y) * 2f; q = new Quaternion((z.x + x.z) / s, (z.y + y.z) / s, 0.25f * s, (x.y - y.x) / s); }
            float n = (float)Math.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            return new Quaternion(q.x / n, q.y / n, q.z / n, q.w / n);
        }

        /// <summary>The rotation turning +Y onto <paramref name="to"/> (unit).</summary>
        private static Quaternion YTo(Vector3 to)
        {
            float dot = to.y;
            if (dot < -0.9999f) return new Quaternion(1f, 0f, 0f, 0f);
            // cross(up, to) = (to.z, 0, -to.x)
            var q = new Quaternion(to.z, 0f, -to.x, 1f + dot);
            float n = (float)Math.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
            return new Quaternion(q.x / n, q.y / n, q.z / n, q.w / n);
        }
        private static Vector3 Rotate(Quaternion q, Vector3 v)
        {
            var r = Mul(Mul(q, new Quaternion(v.x, v.y, v.z, 0f)), Conj(q));
            return new Vector3(r.x, r.y, r.z);
        }
        /// <summary>Inverse of the local transform T(pos)*R: R^-1 * T(-pos) (multiply a parent's bind by it).</summary>
        private static Matrix4x4 InvLocal(Vector3 pos, Quaternion rot)
        {
            var c = Conj(rot);
            var ex = Rotate(c, new Vector3(1, 0, 0)); var ey = Rotate(c, new Vector3(0, 1, 0)); var ez = Rotate(c, new Vector3(0, 0, 1));
            var m = Matrix4x4.identity;
            m.m00 = ex.x; m.m10 = ex.y; m.m20 = ex.z;
            m.m01 = ey.x; m.m11 = ey.y; m.m21 = ey.z;
            m.m02 = ez.x; m.m12 = ez.y; m.m22 = ez.z;
            var t = Rotate(c, -pos);
            m.m03 = t.x; m.m13 = t.y; m.m23 = t.z;
            return m;
        }

        /// <summary>Butt/thigh jiggle per body mesh (kept apart: it goes on top of the clothing chains, so it's
        /// always taken off first).</summary>
        private readonly Dictionary<int, Built> _jiggles = new();
        private static readonly HashSet<string> _jiggleNames = new();

        private void DropJiggles(Transform model = null)
        {
            foreach (var kv in _jiggles.ToList())
            {
                var b = kv.Value;
                if (model != null && b.Smr != null && !b.Smr.transform.IsChildOf(model)) continue;
                foreach (var go in b.Created) if (go != null) { try { go.SetActive(false); go.transform.SetParent(null, false); } catch { } }
                Undo(b);
                _jiggles.Remove(kv.Key);
            }
        }

        private readonly Dictionary<int, Built> _built = new();
        /// <summary>Spring holder objects this feature made (excluded when looking for VRoid's own springs).</summary>
        private readonly HashSet<int> _ownSprings = new();
        private float _next;

        private static readonly string[] NotClothing = { "Body", "Face", "Head", "Hand", "Foot", "Ear", "EyeExtra", "BaseHair" };

        public static bool IsClothingCandidate(SkinnedMeshRenderer smr)
        {
            var n = smr.gameObject.name;
            return !NotClothing.Contains(n) && !n.StartsWith("HairStrand", StringComparison.Ordinal) && !n.StartsWith("VRoidPlus", StringComparison.Ordinal);
        }

        public static string Label(SkinnedMeshRenderer smr)
        {
            string mat = null;
            try { mat = (UnityReflect.Get(smr, "sharedMaterial") as UnityEngine.Object)?.name; } catch { }
            var n = smr.gameObject.name;
            var shortName = n.Length > 10 ? n.Substring(0, 8) + "…" : n;
            return string.IsNullOrEmpty(mat) ? shortName : $"{mat}  ({shortName})";
        }

        /// <summary>Photo mode's model (where physics runs), or the editor model to pick items from.</summary>
        public static Animator PickModel(out bool physicsRunning)
        {
            var photo = Avatar.AllHumanoids().FirstOrDefault(a => a != null && a.gameObject.name == "PhotoBoothModel");
            physicsRunning = photo != null;
            return photo ?? Avatar.Animator;
        }

        public void SetRule(string mesh, string kind)
        {
            var r = RuleFor(mesh);
            if (kind == "off") { Rules.RemoveAll(x => x.Mesh == mesh); }
            else if (r == null)
            {
                Rules.Add(new ClothPhysicsRule
                {
                    Mesh = mesh, Kind = kind,
                    Chains = kind == "hanging" ? 1 : 12, Joints = 4, Reach = kind == "hem" ? 0.35f : 1f,
                });
            }
            else
            {
                r.Kind = kind;
                if (kind == "hanging") r.Chains = 1; else if (r.Chains < 3) r.Chains = 12;
                if (kind == "hem" && r.Reach > 0.6f) r.Reach = 0.35f;
            }
            _next = 0;
        }

        public void Changed() => _next = Time.unscaledTime + 0.4f;   // rebuild shortly after a slider settles

        // ------------------------------------------------------------------ update

        // ------------------------------------------------------------------ VRoid's screens
        // VRoid copies photo mode's model when it opens the export/upload screen (its preview) and rebuilds things
        // when that screen or photo mode closes. Extra bones and re-skinned meshes there broke that step (the
        // untextured model and "Now loading 0%" when going back to the editor), so the chains are only on the model
        // while photo mode itself is shown, and for the moment of an actual export.

        private bool _inExportScreen, _outside;
        private float _pausedUntil, _exportUntil;
        private int _leftModel;

        private bool Blocked => _inExportScreen || _outside || Time.unscaledTime < _pausedUntil;

        /// <summary>Takes every chain off photo mode's model now (the mesh gets its own bones and weights back).</summary>
        public void Release(string why)
        {
            int n = 0;
            DropJiggles();
            foreach (var b in _built.Values)
            {
                if (b.OrigBones == null && b.Created.Count == 0) continue;
                // Out of the model this frame (Destroy only happens at the end of the frame).
                foreach (var go in b.Created) if (go != null) { try { go.SetActive(false); go.transform.SetParent(null, false); } catch { } }
                Undo(b);
                n++;
            }
            _built.Clear();
            _ownSprings.Clear();
            _exportUntil = 0;
            if (n > 0) Plugin.Logger.LogInfo($"Cloth physics: took the chains off {n} item{(n == 1 ? "" : "s")} ({why})");
        }

        public void EnterExportScreen() { Release("export/upload screen opening"); _inExportScreen = true; }
        public void LeaveExportScreen() { Release("export/upload screen closing"); _inExportScreen = false; _pausedUntil = Time.unscaledTime + 3f; }
        public void LeavePhotoMode()
        {
            Release("photo mode closing");
            _outside = true;
            var photo = Avatar.AllHumanoids().FirstOrDefault(a => a != null && a.gameObject.name == "PhotoBoothModel");
            _leftModel = photo != null ? photo.GetInstanceID() : 0;
        }
        public void EnterPhotoMode() { _outside = false; _inExportScreen = false; _pausedUntil = Time.unscaledTime + 1f; }

        /// <summary>An export/upload starts from <paramref name="model"/>: chains on it until the file is written.</summary>
        public string BuildForExportStart(GameObject model)
        {
            var r = BuildForExport(model, true);
            _exportUntil = Time.unscaledTime + 180f;
            return r;
        }

        /// <summary>The export wrote its file: take the chains off again shortly.</summary>
        public void ExportWritten() { if (_exportUntil > 0) _exportUntil = Math.Min(_exportUntil, Time.unscaledTime + 2f); }

        public void Update()
        {
            Safe.Run("Jiggle twist", ApplyTwists);
            if (_exportUntil > 0 && Time.unscaledTime > _exportUntil && (_inExportScreen || _outside)) Release("export finished");
            if (_outside && _leftModel != 0)
            {
                // Fallback if the "photo mode opened" hook is missed: a new photo mode model means it's open again.
                var photo = Avatar.AllHumanoids().FirstOrDefault(a => a != null && a.gameObject.name == "PhotoBoothModel");
                if (photo != null && photo.GetInstanceID() != _leftModel) { _outside = false; _pausedUntil = Time.unscaledTime + 1f; }
            }
            if (Blocked) return;
            if (Time.unscaledTime < _next) return;
            _next = Time.unscaledTime + 0.5f;

            // Forget meshes that are gone (photo mode closed).
            foreach (var k in _built.Where(kv => kv.Value.Smr == null || kv.Value.Mesh == null).Select(kv => kv.Key).ToList()) _built.Remove(k);
            foreach (var k in _jiggles.Where(kv => kv.Value.Smr == null || kv.Value.Mesh == null).Select(kv => kv.Key).ToList()) _jiggles.Remove(k);

            var springType = ReflectionPath.FindType("VRM.VRMSpringBone");
            if (springType == null) return;
            var springs = Compat.FindComponentsByTypeName("VRM.VRMSpringBone, VRM");

            foreach (var animator in Avatar.AllHumanoids())
            {
                if (animator == null) continue;
                // Only models whose physics VRoid is running (photo mode).
                var modelSprings = springs.Where(c => c != null && c.transform.IsChildOf(animator.transform) && !_ownSprings.Contains(c.gameObject.GetInstanceID())).ToList();
                if (modelSprings.Count == 0) continue;

                foreach (var smr in animator.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    if (smr == null || !IsClothingCandidate(smr)) continue;
                    var id = smr.GetInstanceID();
                    var key = KeyOf(smr);
                    var rule = RuleFor(smr);
                    _built.TryGetValue(id, out var built);
                    if (built != null && (rule == null || built.Signature != rule.Signature)) { DropJiggles(animator.transform); Undo(built); _built.Remove(id); built = null; }
                    if (rule == null || built != null) continue;
                    DropJiggles(animator.transform);   // the jiggle goes back on after the chains (it re-weights the clothing too)
                    // A copy of a model that already has the chains (VRoid clones its export model): it carries
                    // them already, adding them again would double them.
                    if (CarriesChains(smr))
                    {
                        _built[id] = new Built { Smr = smr, Mesh = smr.sharedMesh, Signature = rule.Signature };
                        Status[key] = "has the physics chains (copied from another model)";
                        continue;
                    }
                    try
                    {
                        built = Build(smr, rule, animator, springType, modelSprings);
                        if (built != null) _built[id] = built;
                    }
                    catch (Exception e)
                    {
                        var msg = (e is System.Reflection.TargetInvocationException t ? t.InnerException ?? e : e).Message;
                        Status[key] = "couldn't add physics: " + msg;
                        Plugin.Logger.LogWarning($"Cloth physics on {smr.gameObject.name}: {e}");
                        _built[id] = new Built { Smr = smr, Mesh = smr.sharedMesh, Signature = rule.Signature };   // don't retry every half second
                    }
                }
                Safe.Run("Jiggle", () => UpdateJiggle(animator, springType, modelSprings));
            }
        }

        // ------------------------------------------------------------------ build / undo

        private static bool CarriesChains(SkinnedMeshRenderer smr)
        {
            if (_createdNames.Count == 0) return false;
            foreach (var b in smr.bones) if (b != null && _createdNames.Contains(b.name)) return true;
            return false;
        }

        /// <summary>
        /// Called by the export hook right before VRoid's VRM exporter reads <paramref name="root"/>: adds the
        /// chains to its clothing now if they aren't there yet (the per-frame update may not have run on it).
        /// </summary>
        public string BuildForExport(GameObject root, bool withJiggle = false)
        {
            if (root == null) return "no model";
            var animator = root.GetComponent<Animator>() ?? root.GetComponentInChildren<Animator>(true);
            if (animator == null) return "no humanoid";
            var springType = ReflectionPath.FindType("VRM.VRMSpringBone");
            var springs = springType == null ? new List<Component>() :
                Compat.FindComponentsByTypeName("VRM.VRMSpringBone, VRM").Where(c => c != null && c.transform.IsChildOf(animator.transform) && !_ownSprings.Contains(c.gameObject.GetInstanceID())).ToList();
            int added = 0, had = 0;
            foreach (var smr in animator.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr == null || !IsClothingCandidate(smr)) continue;
                var rule = RuleFor(smr);
                if (rule == null) continue;
                var id = smr.GetInstanceID();
                if (_built.ContainsKey(id) || CarriesChains(smr)) { had++; continue; }
                DropJiggles(animator.transform);
                try { var b = Build(smr, rule, animator, springType, springs); if (b != null) { _built[id] = b; added++; } }
                catch (Exception e) { Plugin.Logger.LogWarning($"Cloth physics on export {smr.gameObject.name}: {e.Message}"); }
            }
            string jig = "";
            if (withJiggle && Features.Jiggle.AnyOn)
            {
                Safe.Run("Jiggle (export)", () => UpdateJiggle(animator, springType, springs));
                jig = "; jiggle: " + Features.Jiggle.Status;
            }
            return (Rules.Count == 0 ? "no clothing physics rules" : $"clothing physics: {added} items given chains now, {had} already had them") + jig;
        }

        private Built Build(SkinnedMeshRenderer smr, ClothPhysicsRule rule, Animator animator, Type springType, List<Component> modelSprings)
        {
            var mesh = smr.sharedMesh;
            if (mesh == null) return null;
            var name = KeyOf(smr);
            var bonesSrc = smr.bones;
            var bones = new Transform[bonesSrc.Length];
            for (int i = 0; i < bones.Length; i++) bones[i] = bonesSrc[i];
            var verts = Copy.Vertices(mesh);
            var weights = Copy.BoneWeights(mesh);
            var bind = Copy.BindPoses(mesh);
            if (weights.Length != verts.Length || bind.Length != bones.Length) { Status[name] = "this mesh's skin data doesn't line up"; return null; }

            // Skeleton bits.
            var human = new Dictionary<int, HumanBodyBones>();
            for (var b = HumanBodyBones.Hips; b < HumanBodyBones.LastBone; b++) { var t = animator.GetBoneTransform(b); if (t != null) human[t.GetInstanceID()] = b; }
            Transform Owner(Transform t) { for (var p = t; p != null; p = p.parent) if (human.ContainsKey(p.GetInstanceID())) return p; return null; }
            var hips = animator.GetBoneTransform(HumanBodyBones.Hips);
            var spine = animator.GetBoneTransform(HumanBodyBones.Spine);
            var chest = animator.GetBoneTransform(HumanBodyBones.Chest);
            if (hips == null || spine == null) { Status[name] = "no hips/spine bones"; return null; }

            var allowed = new HashSet<int>();
            switch (rule.Kind)
            {
                case "skirt":
                    foreach (var hb in new[] { HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.LeftUpperLeg, HumanBodyBones.RightUpperLeg })
                    { var t = animator.GetBoneTransform(hb); if (t != null) allowed.Add(t.GetInstanceID()); }
                    break;
                case "hem":
                    foreach (var hb in new[] { HumanBodyBones.Hips, HumanBodyBones.Spine, HumanBodyBones.Chest, HumanBodyBones.UpperChest })
                    { var t = animator.GetBoneTransform(hb); if (t != null) allowed.Add(t.GetInstanceID()); }
                    break;
            }

            // Dominant bone of each vertex -> its humanoid owner; pick the vertices this rule moves.
            var ownerOf = new Transform[verts.Length];
            var counts = new Dictionary<int, (Transform t, int n)>();
            for (int v = 0; v < verts.Length; v++)
            {
                var w = weights[v];
                int bi = w.boneIndex0; float bw = w.weight0;
                if (w.weight1 > bw) { bi = w.boneIndex1; bw = w.weight1; }
                if (w.weight2 > bw) { bi = w.boneIndex2; bw = w.weight2; }
                if (w.weight3 > bw) { bi = w.boneIndex3; }
                var o = bi >= 0 && bi < bones.Length && bones[bi] != null ? Owner(bones[bi]) : null;
                ownerOf[v] = o;
                if (o != null) { var oid = o.GetInstanceID(); counts[oid] = (o, counts.TryGetValue(oid, out var c) ? c.n + 1 : 1); }
            }
            bool InRegion(int v) => rule.Kind == "hanging" || (ownerOf[v] != null && allowed.Contains(ownerOf[v].GetInstanceID()));

            // The bone the chains hang from, and its local frame (bind space).
            Transform parent = rule.Kind == "skirt" ? hips : rule.Kind == "hem" ? (chest ?? spine) : counts.Values.OrderByDescending(x => x.n).Select(x => x.t).FirstOrDefault() ?? hips;
            int pIndex = -1;
            var pid = parent.GetInstanceID();
            for (int i = 0; i < bones.Length; i++) if (bones[i] != null && bones[i].GetInstanceID() == pid) { pIndex = i; break; }
            Matrix4x4 pBind;
            if (pIndex >= 0) pBind = bind[pIndex];
            else pBind = (Matrix4x4)UnityReflect.Get(parent, "worldToLocalMatrix") * (Matrix4x4)UnityReflect.Get(smr.transform, "localToWorldMatrix");
            var head = animator.GetBoneTransform(HumanBodyBones.Head);
            var bodyUpW = head != null ? head.position - hips.position : spine.position - hips.position;
            Vector3 up = rule.Kind == "hanging" ? parent.InverseTransformDirection(bodyUpW)
                       : rule.Kind == "skirt" ? spine.localPosition : parent.InverseTransformDirection(spine.position - hips.position);
            if (up.sqrMagnitude < 1e-10f) up = Vector3.up;
            up.Normalize();
            var l = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg); var r = animator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
            if (l == null || r == null) { Status[name] = "no leg bones"; return null; }
            var right = Vector3.ProjectOnPlane(parent.InverseTransformDirection(r.position - l.position), up).normalized;
            // Unity's Cross(right, up) is the direction the body faces.
            var fwd = new Vector3(right.y * up.z - right.z * up.y, right.z * up.x - right.x * up.z, right.x * up.y - right.y * up.x).normalized;

            // Region in the parent's space.
            var q = new Vector3[verts.Length];
            float hMin = float.MaxValue, hMax = float.MinValue;
            int regionCount = 0;
            for (int v = 0; v < verts.Length; v++)
            {
                q[v] = pBind.MultiplyPoint3x4(verts[v]);
                if (!InRegion(v)) continue;
                var h = Vector3.Dot(q[v], up);
                hMin = Mathf.Min(hMin, h); hMax = Mathf.Max(hMax, h);
                regionCount++;
            }
            if (regionCount < 8 || hMax - hMin < 1e-4f) { Status[name] = "nothing to move on this item for that type"; return null; }
            float hTop = hMin + Mathf.Clamp(rule.Reach, 0.1f, 1f) * (hMax - hMin);
            int J = Math.Clamp(rule.Joints, 2, 10);
            int N = rule.Kind == "hanging" ? 1 : Math.Clamp(rule.Chains, 3, 32);
            float dh = (hTop - hMin) / (J - 1);

            float Angle(Vector3 p) { var x = Vector3.Dot(p, right); var z = Vector3.Dot(p, fwd); return (float)Math.Atan2(x, z); }   // 0 = front, radians
            float AngleDiffDeg(float aRad, float bRad)
            {
                var d = (aRad - bRad) * (180.0 / Math.PI);
                d = ((d % 360) + 540) % 360 - 180;
                return (float)Math.Abs(d);
            }
            Vector3 Horizontal(Vector3 p) => p - up * Vector3.Dot(p, up);

            // Joint positions (parent space).
            var pos = new Vector3[N, J];
            for (int j = 0; j < J; j++)
            {
                float h = hTop - dh * j;
                if (N == 1)
                {
                    var sum = Vector3.zero; int n = 0;
                    for (int v = 0; v < verts.Length; v++)
                        if (InRegion(v) && Mathf.Abs(Vector3.Dot(q[v], up) - h) <= dh * 0.75f) { sum += Horizontal(q[v]); n++; }
                    pos[0, j] = up * h + (n > 0 ? sum / n : Vector3.zero);
                    continue;
                }
                float avgAll = 0; int nAll = 0;
                for (int v = 0; v < verts.Length; v++)
                    if (InRegion(v) && Mathf.Abs(Vector3.Dot(q[v], up) - h) <= dh * 0.75f) { avgAll += Horizontal(q[v]).magnitude; nAll++; }
                avgAll = nAll > 0 ? avgAll / nAll : 0.1f;
                for (int k = 0; k < N; k++)
                {
                    float th = (float)(2 * Math.PI * k / N);
                    float sumR = 0; int n = 0;
                    for (int v = 0; v < verts.Length; v++)
                    {
                        if (!InRegion(v) || Mathf.Abs(Vector3.Dot(q[v], up) - h) > dh * 0.75f) continue;
                        if (AngleDiffDeg(Angle(q[v]), th) > 180f / N) continue;
                        sumR += Horizontal(q[v]).magnitude; n++;
                    }
                    float radius = n > 0 ? sumR / n : avgAll;
                    pos[k, j] = up * h + (fwd * (float)Math.Cos(th) + right * (float)Math.Sin(th)) * radius;
                }
            }

            // Create the chains under the parent bone; joint frames share the parent's orientation, so a joint's
            // bind pose is the parent's bind pose moved to the joint.
            var built = new Built { Smr = smr, Mesh = mesh, Signature = rule.Signature, OrigBones = bones, OrigBind = bind, OrigWeights = weights };
            // Names follow VRoid's physics bones (e.g. "<item>.transferable_J_Sec_R_SkirtSide1", "..._end"), so
            // apps that look for VRoid's physics bones recognise them in exported VRMs.
            var part = rule.Kind == "hanging" ? "Tie" : rule.Kind == "hem" ? "TopsHem" : "Skirt";
            var prefix = ItemPrefix(bones, weights);
            var chainNames = new string[N];
            var used = new Dictionary<string, int>();
            for (int k = 0; k < N; k++)
            {
                var (side, dir) = N == 1 ? ("C", "") : SideAndDirection((float)(2 * Math.PI * k / N));
                var baseName = $"J_Sec_{side}_{part}{dir}";
                used[baseName] = used.TryGetValue(baseName, out var c) ? c + 1 : 1;
                chainNames[k] = baseName;
            }
            var counter = new Dictionary<string, int>();
            for (int k = 0; k < N; k++)
            {
                var b = chainNames[k];
                if (used[b] > 1) { counter[b] = counter.TryGetValue(b, out var c) ? c + 1 : 1; chainNames[k] = b + counter[b]; }
            }
            // Names already used on this character, so no new bone repeats one of VRoid's.
            var taken = new HashSet<string>();
            foreach (var t in animator.GetComponentsInChildren<Transform>(true)) if (t != null) taken.Add(t.name);
            string Unique(string n)
            {
                var candidate = n; int i = 2;
                while (taken.Contains(candidate)) candidate = $"{n}_{i++}";
                taken.Add(candidate);
                return candidate;
            }
            var newBones = new List<Transform>(bones);
            var newBind = new List<Matrix4x4>(bind);
            var roots = new List<Transform>();
            var jointIndex = new int[N, J];
            for (int k = 0; k < N; k++)
            {
                Transform prev = parent;
                Vector3 prevPos = Vector3.zero;
                for (int j = 0; j < J; j++)
                {
                    var go = new GameObject();
                    go.name = Unique($"{prefix}{chainNames[k]}{(chainNames[k].Length > 0 && char.IsDigit(chainNames[k][chainNames[k].Length - 1]) ? "_" : "")}{j + 1}");
                    var t = go.transform;
                    t.SetParent(prev, false);
                    t.localPosition = pos[k, j] - prevPos;
                    t.localRotation = Quaternion.identity;
                    if (j == 0) { roots.Add(t); built.Created.Add(go); ChainRoots.Add(go.name); }
                    _createdNames.Add(go.name);
                    jointIndex[k, j] = newBones.Count;
                    newBones.Add(t);
                    newBind.Add(UnityReflect.Translation(-pos[k, j]) * pBind);
                    prev = t; prevPos = pos[k, j];
                }
                // VRoid ends every physics chain with an unweighted "_end" tip bone.
                var tip = new GameObject();
                tip.name = Unique(prev.name + "_end");
                _createdNames.Add(tip.name);
                tip.transform.SetParent(prev, false);
                var lastSeg = J >= 2 ? pos[k, J - 1] - pos[k, J - 2] : -up * 0.03f;
                tip.transform.localPosition = lastSeg;
                tip.transform.localRotation = Quaternion.identity;
            }

            // Re-weight the moving part: between the two nearest chains around the item and the two nearest joints
            // along them. Vertices above the reach keep their weights, so the top edge stays on the body.
            var newWeights = (BoneWeight[])weights.Clone();
            int moved = 0;
            for (int v = 0; v < verts.Length; v++)
            {
                if (!InRegion(v)) continue;
                var h = Vector3.Dot(q[v], up);
                if (h > hTop) continue;
                float u = Mathf.Clamp((hTop - h) / dh, 0f, J - 1 - 1e-4f);
                int j0 = (int)Math.Floor(u), j1 = Math.Min(j0 + 1, J - 1);
                float s = u - j0;
                int k0 = 0, k1 = 0; float t = 0;
                if (N > 1)
                {
                    var a = Angle(q[v]); if (a < 0) a += (float)(2 * Math.PI);
                    var f = a / (float)(2 * Math.PI) * N;
                    k0 = (int)Math.Floor(f) % N; k1 = (k0 + 1) % N; t = f - (float)Math.Floor(f);
                }
                newWeights[v] = UnityReflect.MakeBoneWeight(
                    jointIndex[k0, j0], (1 - t) * (1 - s), jointIndex[k0, j1], (1 - t) * s,
                    jointIndex[k1, j0], t * (1 - s), jointIndex[k1, j1], t * s);
                moved++;
            }

            // Apply to the mesh (through reflection: setters VRoid's build may lack fail with a message).
            Compat.SetBones(smr, newBones.ToArray());
            UnityReflect.SetArray(mesh, "bindposes", newBind.ToArray());
            UnityReflect.SetArray(mesh, "boneWeights", newWeights);
            Features.Body.InvalidateSkin(mesh.GetInstanceID());

            // Drive the chains with a VRM spring bone set up like VRoid's own skirt physics (same colliders).
            // (A model being exported may have no VRM 0.x springs: the export hook registers the chains there.)
            Status[name] = $"{N} chain{(N == 1 ? "" : "s")} x {J} joints, {moved} vertices moving";
            if (springType == null || modelSprings == null || modelSprings.Count == 0) return built;
            var template = modelSprings.FirstOrDefault(c => SpringRootNames(c).IndexOf("Skirt", StringComparison.OrdinalIgnoreCase) >= 0) ?? modelSprings[0];
            var tw = Compat.CastTo(template, springType);
            var holder = new GameObject();
            holder.name = $"secondary_{prefix}{part}";
            _ownSprings.Add(holder.GetInstanceID());
            holder.transform.SetParent(animator.transform, false);
            built.Created.Add(holder);
            var spring = UnityReflect.AddComponent(holder, springType);
            foreach (var p in new[] { "m_stiffnessForce", "m_gravityPower", "m_gravityDir", "m_dragForce", "m_center", "m_hitRadius", "ColliderGroups", "m_updateType" })
            {
                try { UnityReflect.Set(spring, p, UnityReflect.Get(tw, p)); } catch { }
            }
            var rootsProp = springType.GetProperty("RootBones");
            var list = Activator.CreateInstance(rootsProp!.PropertyType);
            foreach (var rt in roots) ListAccess.Add(list, rt);
            rootsProp.SetValue(spring, list);
            try { UnityReflect.Call(spring, "Setup", true); } catch { }

            return built;
        }

        // ------------------------------------------------------------------ butt / thigh jiggle

        private void UpdateJiggle(Animator animator, Type springType, List<Component> modelSprings)
        {
            var body = animator.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(x => x != null && x.gameObject.name == "Body" && x.sharedMesh != null);
            if (body == null) return;
            var id = body.GetInstanceID();
            var sig = Features.Jiggle.Signature;
            _jiggles.TryGetValue(id, out var built);
            if (built != null && built.Signature != sig) { Undo(built); _jiggles.Remove(id); built = null; }
            if (sig == null) { Features.Jiggle.Status = "off"; return; }
            if (built != null) return;
            if (_jiggleNames.Count > 0 && body.bones.Any(b => b != null && _jiggleNames.Contains(b.name)))
            {
                _jiggles[id] = new Built { Smr = body, Mesh = body.sharedMesh, Signature = sig };
                Features.Jiggle.Status = "on (copied from another model)";
                return;
            }
            try
            {
                built = BuildJiggle(body, animator, springType, modelSprings, sig);
                _jiggles[id] = built ?? new Built { Smr = body, Mesh = body.sharedMesh, Signature = sig };
            }
            catch (Exception e)
            {
                var msg = (e is System.Reflection.TargetInvocationException t ? t.InnerException ?? e : e).Message;
                Features.Jiggle.Status = "couldn't add jiggle: " + msg;
                Plugin.Logger.LogWarning("Jiggle: " + e);
                _jiggles[id] = new Built { Smr = body, Mesh = body.sharedMesh, Signature = sig };
            }
        }

        /// <summary>Averages a per-vertex weight with its mesh neighbours <paramref name="passes"/> times (only where
        /// <paramref name="allowed"/>; vertices split at UV seams count as one), then scales it back to its peak.</summary>
        private static float[] SpreadWeights(float[] w, Mesh mesh, Vector3[] verts, Func<int, bool> allowed, int passes)
        {
            int[] tris;
            try { tris = UnityReflect.GetArray<int>(mesh, "triangles"); } catch { return w; }
            if (tris == null || tris.Length == 0) return w;
            var id = new int[verts.Length];
            var keyOf = new Dictionary<(int, int, int), int>();
            for (int v = 0; v < verts.Length; v++)
            {
                var p = verts[v];
                var k = ((int)Math.Round(p.x * 1e5), (int)Math.Round(p.y * 1e5), (int)Math.Round(p.z * 1e5));
                if (!keyOf.TryGetValue(k, out var i)) keyOf[k] = i = keyOf.Count;
                id[v] = i;
            }
            int n = keyOf.Count;
            var nb = new HashSet<int>[n];
            for (int i = 0; i < n; i++) nb[i] = new HashSet<int>();
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                if (a >= verts.Length || b >= verts.Length || c >= verts.Length) continue;
                a = id[a]; b = id[b]; c = id[c];
                nb[a].Add(b); nb[a].Add(c); nb[b].Add(a); nb[b].Add(c); nb[c].Add(a); nb[c].Add(b);
            }
            var ok = new bool[n];
            var cur = new float[n];
            for (int v = 0; v < verts.Length; v++) { if (allowed(v)) ok[id[v]] = true; cur[id[v]] = Math.Max(cur[id[v]], w[v]); }
            float peak = cur.Length > 0 ? cur.Max() : 0f;
            if (peak <= 0f) return w;
            for (int pass = 0; pass < passes; pass++)
            {
                var next = (float[])cur.Clone();
                for (int i = 0; i < n; i++)
                {
                    if (!ok[i] || nb[i].Count == 0) continue;
                    float sum = 0; foreach (var j in nb[i]) sum += cur[j];
                    next[i] = 0.5f * cur[i] + 0.5f * sum / nb[i].Count;
                }
                cur = next;
            }
            float top = cur.Max();
            var res = new float[verts.Length];
            for (int v = 0; v < verts.Length; v++) res[v] = ok[id[v]] || w[v] > 0 ? Math.Min(peak, cur[id[v]] * peak / top) : 0f;
            return res;
        }

        private static Vector3 Cross(Vector3 a, Vector3 b) => new(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);

        /// <summary>Each vertex's share of the surface as a vector (outward normal times a third of its triangles' area).</summary>
        private static Vector3[] VertexAreas(Mesh mesh, int count)
        {
            var va = new Vector3[count];
            int[] tris;
            try { tris = UnityReflect.GetArray<int>(mesh, "triangles"); } catch { return va; }
            if (tris == null) return va;
            var verts = Copy.Vertices(mesh);
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                if (a >= count || b >= count || c >= count) continue;
                var n = Cross(verts[b] - verts[a], verts[c] - verts[a]) / 6f;
                va[a] += n; va[b] += n; va[c] += n;
            }
            return va;
        }

        private static float Smooth(float x) { x = Math.Clamp(x, 0f, 1f); return x * x * (3 - 2 * x); }

        private Built BuildJiggle(SkinnedMeshRenderer smr, Animator animator, Type springType, List<Component> modelSprings, string sig)
        {
            var J = Features.Jiggle;
            var mesh = smr.sharedMesh;
            var bonesSrc = smr.bones;
            var bones = new Transform[bonesSrc.Length];
            for (int i = 0; i < bones.Length; i++) bones[i] = bonesSrc[i];
            var verts = Copy.Vertices(mesh);
            var weights = Copy.BoneWeights(mesh);
            var bind = Copy.BindPoses(mesh);
            if (weights.Length != verts.Length || bind.Length != bones.Length) { J.Status = "the body's skin data doesn't line up"; return null; }

            int IndexOf(HumanBodyBones hb)
            {
                var t = animator.GetBoneTransform(hb);
                if (t == null) return -1;
                var tid = t.GetInstanceID();
                for (int i = 0; i < bones.Length; i++) if (bones[i] != null && bones[i].GetInstanceID() == tid) return i;
                return -1;
            }
            int iHips = IndexOf(HumanBodyBones.Hips), iSpine = IndexOf(HumanBodyBones.Spine);
            int iL = IndexOf(HumanBodyBones.LeftUpperLeg), iR = IndexOf(HumanBodyBones.RightUpperLeg);
            int iLk = IndexOf(HumanBodyBones.LeftLowerLeg), iRk = IndexOf(HumanBodyBones.RightLowerLeg);
            if (iHips < 0 || iSpine < 0 || iL < 0 || iR < 0 || iLk < 0 || iRk < 0) { J.Status = "the body isn't skinned to the hips and legs"; return null; }
            // Bone positions at rest, in mesh space.
            var rest = new Dictionary<int, Matrix4x4>();
            Vector3 P(int i) { if (!rest.TryGetValue(i, out var m)) rest[i] = m = BodyColliders.Inverse(bind[i]); return new Vector3(m.m03, m.m13, m.m23); }
            var up = (P(iSpine) - P(iHips)).normalized;
            var right = Vector3.ProjectOnPlane(P(iR) - P(iL), up).normalized;   // towards the character's right
            var fwd = new Vector3(right.y * up.z - right.z * up.y, right.z * up.x - right.x * up.z, right.x * up.y - right.y * up.x).normalized;
            if (up.sqrMagnitude < 0.5f || right.sqrMagnitude < 0.5f) { J.Status = "couldn't tell which way the body faces"; return null; }

            // Each vertex's main humanoid bone (as a bone index of this mesh), physics bones excluded.
            var human = new Dictionary<int, int>();
            foreach (var hi in new[] { iHips, iL, iR }) human[bones[hi].GetInstanceID()] = hi;
            var ownerIdx = new int[bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                ownerIdx[i] = -1;
                for (var p = bones[i]; p != null; p = p.parent)
                {
                    if (p.name.IndexOf("J_Sec_", StringComparison.Ordinal) >= 0) break;
                    if (human.TryGetValue(p.GetInstanceID(), out var hi)) { ownerIdx[i] = hi; break; }
                    if (p == animator.transform) break;
                }
            }
            int Owner(BoneWeight w)
            {
                int bi = w.boneIndex0; float bw = w.weight0;
                if (w.weight1 > bw) { bi = w.boneIndex1; bw = w.weight1; }
                if (w.weight2 > bw) { bi = w.boneIndex2; bw = w.weight2; }
                if (w.weight3 > bw) { bi = w.boneIndex3; }
                return bi >= 0 && bi < ownerIdx.Length ? ownerIdx[bi] : -1;
            }
            var owner = new int[verts.Length];
            for (int v = 0; v < verts.Length; v++) owner[v] = Owner(weights[v]);

            // The jiggle bones: (parent index, pivot in mesh space, tail direction in mesh space, per-vertex weight).
            // Thigh specs twist: tail = the thigh's axis, drv = where the hidden spring driver points (sideways).
            // Butt specs: drvParent = the thigh the hidden spring driver hangs on.
            var specs = new List<(string name, int parent, Vector3 pivot, Vector3 tail, float[] w, Vector3 drv, int drvParent)>();
            foreach (var (side, iLeg, iKnee) in new[] { ("L", iL, iLk), ("R", iR, iRk) })
            {
                var leg = P(iLeg);
                var legDir = P(iKnee) - leg;
                float thigh = legDir.magnitude;
                if (thigh < 0.05f) continue;
                legDir /= thigh;
                float sideSign = side == "R" ? 1f : -1f;
                if (J.Butt)
                {
                    // The buttock: behind the hip joints, on this side, from the top of the thigh up to the navel's
                    // height (the spine joint, where VRoid's waist is).
                    float hTop = Vector3.Dot(P(iSpine) - leg, up);
                    var region = new List<int>();
                    for (int v = 0; v < verts.Length; v++)
                    {
                        if (owner[v] != iHips && owner[v] != iLeg) continue;
                        var d = verts[v] - leg;
                        float h = Vector3.Dot(d, up);
                        if (h > hTop || h < -0.45f * thigh) continue;
                        if (Vector3.Dot(verts[v] - P(iHips), right) * sideSign < 0.01f) continue;
                        if (Vector3.Dot(d, fwd) > -0.01f) continue;
                        region.Add(v);
                    }
                    if (region.Count >= 20)
                    {
                        float maxDepth = region.Max(v => -Vector3.Dot(verts[v] - leg, fwd));
                        var bulge = region.Where(v => -Vector3.Dot(verts[v] - leg, fwd) > 0.55f * maxDepth).ToList();
                        var c = Vector3.zero; foreach (var v in bulge) c += verts[v]; c /= Math.Max(bulge.Count, 1);
                        var dists = region.Select(v => (verts[v] - c).magnitude).OrderBy(x => x).ToList();
                        float R = Math.Clamp(dists[(int)(0.6f * (dists.Count - 1))], 0.04f, 0.12f);
                        // A wide, soft falloff (the upper butt moves too), faded out smoothly at the area's edges
                        // (the hip joints' plane, the midline, the waist) so there's no crease where it stops.
                        float fall = R * 1.6f;
                        float midX = Vector3.Dot(P(iHips), right);
                        // Upwards the falloff reaches all the way to the top of the buttock (the navel line).
                        float ch = Vector3.Dot(c - leg, up);
                        float above = Math.Max(hTop - ch, fall * 0.6f);
                        var w = new float[verts.Length];
                        foreach (var v in region)
                        {
                            var d = verts[v] - leg;
                            float h = Vector3.Dot(d, up);
                            float edge = Smooth((-Vector3.Dot(d, fwd) - 0.01f) / 0.05f)
                                       * Smooth(((Vector3.Dot(verts[v], right) - midX) * sideSign - 0.01f) / 0.03f)
                                       * Smooth((hTop - h) / 0.03f)
                                       * Smooth((h + 0.45f * thigh) / 0.05f);
                            var dc = verts[v] - c;
                            float dv = Vector3.Dot(dc, up);
                            float dvn = dv > 0 ? dv / above : dv / fall;
                            var flat = dc - up * dv;
                            float e = (float)Math.Sqrt(dvn * dvn + flat.sqrMagnitude / (fall * fall));
                            w[v] = J.ButtWeight * Smooth(1f - e) * edge;
                        }
                        // VRoid's body mesh is coarse here (a few cm between vertices), so on its own the weight would
                        // drop from full to nothing across a single edge, a hard line. Spread it over the mesh a
                        // few times (pelvis and this thigh, up to just above the navel line) and keep the peak.
                        w = SpreadWeights(w, mesh, verts, v => (owner[v] == iHips || owner[v] == iLeg) && Vector3.Dot(verts[v] - leg, up) <= hTop + 0.02f, 3);
                        // Keep the volume: the bone (pivot far inside, tip near the buttock's centre) points along
                        // the moving skin's average outward direction S, so every way the spring can swing slides
                        // the skin along the surface instead of pushing it in or out; and the line it lies on is
                        // placed so the slight turn doesn't push skin in or out either (zero net moment). Before,
                        // a short bone pivoting inside the buttock sank the upper part in on every swing.
                        float reach = Math.Max(maxDepth + 0.08f, Jiggle.ButtReach);
                        var area = VertexAreas(mesh, verts.Length);
                        Vector3 S = Vector3.zero, M = Vector3.zero;
                        for (int v = 0; v < verts.Length; v++) { if (w[v] <= 0) continue; S += area[v] * w[v]; M += Cross(verts[v], area[v]) * w[v]; }
                        Vector3 pivot, tail;
                        var Sh = S.sqrMagnitude > 1e-12f ? S.normalized : Vector3.zero;
                        if (Vector3.Dot(Sh, -fwd) > 0.5f)
                        {
                            var Mp = M - Sh * Vector3.Dot(M, Sh);
                            var q = Cross(S, Mp) / Vector3.Dot(S, S);
                            var onLine = q + Sh * Vector3.Dot(c - q, Sh);
                            if ((onLine - c).magnitude > R) onLine = c;   // something odd: stay at the centre
                            pivot = onLine - Sh * reach;
                            tail = Sh * reach;
                        }
                        else { pivot = c + fwd * reach; tail = -fwd * reach; }
                        specs.Add(($"J_Sec_{side}_ButtJiggle", iHips, pivot, tail, w, Vector3.zero, iLeg));
                    }
                }
                if (J.Thighs)
                {
                    // The thigh: its middle, fading out towards the hip and the knee. It only twists (about the
                    // thigh's own axis), so the weights can be high without bending the leg.
                    var w = new float[verts.Length];
                    int n = 0;
                    for (int v = 0; v < verts.Length; v++)
                    {
                        if (owner[v] != iLeg) continue;
                        float t = Vector3.Dot(verts[v] - leg, legDir) / thigh;
                        float f = Smooth(1f - Math.Abs(t - 0.5f) / 0.38f);
                        if (f <= 0) continue;
                        w[v] = Jiggle.ThighWeight * f; n++;
                    }
                    if (n >= 20) specs.Add(($"J_Sec_{side}_ThighJiggle", iLeg, leg + legDir * thigh * 0.5f, legDir, w, Vector3.ProjectOnPlane(right * sideSign, legDir).normalized, iLeg));
                }
            }
            if (specs.Count == 0) { J.Status = "no butt/thigh area found on the body"; return null; }

            // Create the bones: each a child of its body bone, turned like it (so its bind pose is the parent's,
            // moved to the pivot), with an unweighted tip the spring swings.
            var built = new Built { Smr = smr, Mesh = mesh, Signature = sig, OrigBones = bones, OrigBind = bind, OrigWeights = weights };
            var taken = new HashSet<string>();
            foreach (var t in animator.GetComponentsInChildren<Transform>(true)) if (t != null) taken.Add(t.name);
            string Unique(string nm) { var c = nm; int k = 2; while (taken.Contains(c)) c = $"{nm}_{k++}"; taken.Add(c); return c; }
            var newBones = new List<Transform>(bones);
            var newBind = new List<Matrix4x4>(bind);
            var newWeights = (BoneWeight[])weights.Clone();
            var roots = new List<Transform>();
            var extra = new List<(int bone, float[] w)>();
            var drivers = new List<Transform>();
            var buttDrivers = new List<Transform>();
            var locals = new List<Matrix4x4>();
            Transform Make(string nm, Transform parent, Vector3 lp, Quaternion lr)
            {
                var g = new GameObject();
                g.name = Unique(nm);
                g.transform.SetParent(parent, false);
                g.transform.localPosition = lp;
                g.transform.localRotation = lr;
                _jiggleNames.Add(g.name);
                return g.transform;
            }
            foreach (var sp in specs)
            {
                var parent = bones[sp.parent];
                var pBind = bind[sp.parent];
                var pos = pBind.MultiplyPoint3x4(sp.pivot);
                Vector3 Dir(Vector3 d) => (pBind.MultiplyPoint3x4(sp.pivot + d) - pos).normalized;   // mesh direction -> parent space
                Transform bone;
                Quaternion rot;
                if (sp.drv == Vector3.zero)
                {
                    // Butt: the skinned bone sits on the pelvis (with an unweighted tip, so VRM 0.x exports can
                    // make it a plain spring). Its hidden driver - same place, same world orientation - hangs on
                    // the thigh and is the spring: hip and leg movement both set it wobbling, and the bone copies
                    // only that wobble (its deflection), so the cheek never swings along with the leg.
                    rot = Quaternion.identity;
                    float len = Math.Max(sp.tail.magnitude, 0.06f);
                    bone = Make(sp.name + "1", parent, pos, rot);
                    Make(sp.name + "2", bone, Dir(sp.tail) * len, Quaternion.identity);
                    roots.Add(bone);
                    J.Roots.Add(bone.name);
                    var tBind = bind[sp.drvParent];
                    var dpos = tBind.MultiplyPoint3x4(sp.pivot);
                    var drot = QuatOf(tBind * BodyColliders.Inverse(pBind));     // the pelvis's orientation, seen from the thigh
                    var drv = Make(sp.name + "Driver1", bones[sp.drvParent], dpos, drot);
                    var tdir = (tBind.MultiplyPoint3x4(sp.pivot + sp.tail) - dpos).normalized * len;
                    Make(sp.name + "Driver2", drv, Rotate(Conj(drot), tdir), Quaternion.identity);
                    built.Created.Add(drv.gameObject);
                    buttDrivers.Add(drv);
                    J.ButtDrivers.Add(drv.name);
                    J.ButtLinks[bone.name] = drv.name;
                    built.Twists.Add((bone, drv, rot, drot, false));
                }
                else
                {
                    // Thigh: the skinned bone's Y is the thigh's axis; a hidden driver at the same spot (same rest)
                    // swings out sideways, and the bone copies only its twist about Y (ApplyTwists / exports:
                    // a VRM 1.0 roll constraint).
                    rot = YTo(Dir(sp.tail));
                    bone = Make(sp.name + "1", parent, pos, rot);
                    var drv = Make(sp.name + "Driver1", parent, pos, rot);
                    Make(sp.name + "Driver2", drv, Rotate(Conj(rot), Dir(sp.drv)) * 0.08f, Quaternion.identity);
                    built.Created.Add(drv.gameObject);
                    drivers.Add(drv);
                    J.Drivers.Add(drv.name);
                    J.Twists[bone.name] = drv.name;
                    built.Twists.Add((bone, drv, rot, rot, true));
                }
                built.Created.Add(bone.gameObject);
                extra.Add((newBones.Count, sp.w));
                newBones.Add(bone);
                var inv = InvLocal(pos, rot);
                locals.Add(inv);
                newBind.Add(inv * pBind);
            }

            // Re-weight: each jiggle bone takes its share of the vertex; the strongest four influences stay.
            int moved = 0;
            var list = new List<(int i, float w)>(8);
            for (int v = 0; v < verts.Length; v++)
            {
                float take = 0;
                foreach (var e in extra) take += e.w[v];
                if (take <= 1e-4f) continue;
                if (take > 0.95f) take = 0.95f;
                var bw = weights[v];
                list.Clear();
                float keep = 1f - take;
                if (bw.weight0 > 0) list.Add((bw.boneIndex0, bw.weight0 * keep));
                if (bw.weight1 > 0) list.Add((bw.boneIndex1, bw.weight1 * keep));
                if (bw.weight2 > 0) list.Add((bw.boneIndex2, bw.weight2 * keep));
                if (bw.weight3 > 0) list.Add((bw.boneIndex3, bw.weight3 * keep));
                float sumE = 0; foreach (var e in extra) sumE += e.w[v];
                foreach (var e in extra) if (e.w[v] > 0) list.Add((e.bone, take * e.w[v] / sumE));
                list.Sort((a, b) => b.w.CompareTo(a.w));
                while (list.Count > 4) list.RemoveAt(list.Count - 1);
                while (list.Count < 4) list.Add((0, 0f));
                float total = list[0].w + list[1].w + list[2].w + list[3].w;
                if (total <= 0) continue;
                newWeights[v] = UnityReflect.MakeBoneWeight(list[0].i, list[0].w / total, list[1].i, list[1].w / total, list[2].i, list[2].w / total, list[3].i, list[3].w / total);
                moved++;
            }
            Compat.SetBones(smr, newBones.ToArray());
            UnityReflect.SetArray(mesh, "bindposes", newBind.ToArray());
            UnityReflect.SetArray(mesh, "boneWeights", newWeights);
            Features.Body.InvalidateSkin(mesh.GetInstanceID());
            int clothes = 0;
            try { clothes = JiggleClothing(animator, smr, verts, bones, iHips, specs.Select((x, k) => (x.parent, locals[k], x.w)).ToList(), newBones.Skip(bones.Length).ToList(), bind, built); }
            catch (Exception e) { Plugin.Logger.LogWarning("Jiggle on clothing: " + e.Message); }
            J.Status = $"{specs.Count} jiggle bones, {moved} body vertices, {clothes} clothing item{(clothes == 1 ? "" : "s")} following";

            // The springs: stiff and damped, no gravity, and no collisions at all.
            if (springType == null) return built;
            void Spring(string name, List<Transform> rts, float stiffness, float drag)
            {
                if (rts.Count == 0) return;
                var holder = new GameObject();
                holder.name = name;
                _ownSprings.Add(holder.GetInstanceID());
                holder.transform.SetParent(animator.transform, false);
                built.Created.Add(holder);
                var spring = UnityReflect.AddComponent(holder, springType);
                var template = modelSprings?.FirstOrDefault();
                if (template != null)
                {
                    var tw = Compat.CastTo(template, springType);
                    foreach (var p in new[] { "m_center", "m_updateType" }) { try { UnityReflect.Set(spring, p, UnityReflect.Get(tw, p)); } catch { } }
                }
                try { UnityReflect.Set(spring, "m_stiffnessForce", stiffness); } catch { }
                try { UnityReflect.Set(spring, "m_dragForce", drag); } catch { }
                try { UnityReflect.Set(spring, "m_gravityPower", 0f); } catch { }
                try { UnityReflect.Set(spring, "m_hitRadius", Jiggle.HitRadius); } catch { }
                try
                {
                    var cg = springType.GetProperty("ColliderGroups");
                    if (cg != null) cg.SetValue(spring, cg.PropertyType.IsArray ? Array.CreateInstance(cg.PropertyType.GetElementType()!, 0) : Activator.CreateInstance(cg.PropertyType, new object[] { 0L }));
                }
                catch { }
                var rootsProp = springType.GetProperty("RootBones");
                var rl = Activator.CreateInstance(rootsProp!.PropertyType);
                foreach (var rt in rts) ListAccess.Add(rl, rt);
                rootsProp.SetValue(spring, rl);
                try { UnityReflect.Call(spring, "Setup", true); } catch { }
            }
            Spring("secondary_Jiggle", buttDrivers, J.ButtStiffness, J.ButtDrag);
            Spring("secondary_ThighTwist", drivers, J.ThighStiffness, J.ThighDrag);
            return built;
        }

        /// <summary>
        /// Clothing over the jiggle areas (bottoms, skirts, tights...) moves with them: each clothing vertex gets
        /// the jiggle share of the nearest body vertex, fading out when the cloth is further than a few cm from
        /// the skin. Returns how many items changed.
        /// </summary>
        private int JiggleClothing(Animator animator, SkinnedMeshRenderer body, Vector3[] bodyVerts, Transform[] bodyBones, int iHips,
                                   List<(int parent, Matrix4x4 invLocal, float[] w)> specs, List<Transform> jiggleBones, Matrix4x4[] bodyBind, Built built)
        {
            // Body vertices in the hips' bind space (shared by every mesh of the model), only those near the areas.
            var hipsBind = bodyBind[iHips];
            var near = new List<int>();
            for (int v = 0; v < bodyVerts.Length; v++) foreach (var sp in specs) if (sp.w[v] > 0) { near.Add(v); break; }
            if (near.Count == 0) return 0;
            const float cell = 0.03f, full = 0.02f, none = 0.06f;
            var grid = new Dictionary<(int, int, int), List<int>>();
            var hp = new Vector3[bodyVerts.Length];
            (int, int, int) Key(Vector3 p) => ((int)Math.Floor(p.x / cell), (int)Math.Floor(p.y / cell), (int)Math.Floor(p.z / cell));
            // All body vertices go in the grid (so cloth far from the areas finds a body vertex with no jiggle).
            for (int v = 0; v < bodyVerts.Length; v++)
            {
                hp[v] = hipsBind.MultiplyPoint3x4(bodyVerts[v]);
                var k = Key(hp[v]);
                if (!grid.TryGetValue(k, out var l)) grid[k] = l = new List<int>();
                l.Add(v);
            }
            var lo = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue); var hi = -lo;
            foreach (var v in near) { lo = Vector3.Min(lo, hp[v]); hi = Vector3.Max(hi, hp[v]); }
            lo -= Vector3.one * none; hi += Vector3.one * none;

            int items = 0;
            var hipsT = bodyBones[iHips];
            foreach (var smr in animator.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr == null || smr == body || !IsClothingCandidate(smr) || smr.sharedMesh == null) continue;
                var mesh = smr.sharedMesh;
                var bonesSrc = smr.bones;
                var bones = new Transform[bonesSrc.Length];
                for (int i = 0; i < bones.Length; i++) bones[i] = bonesSrc[i];
                int Find(Transform t) { if (t == null) return -1; var id = t.GetInstanceID(); for (int i = 0; i < bones.Length; i++) if (bones[i] != null && bones[i].GetInstanceID() == id) return i; return -1; }
                int ch = Find(hipsT);
                if (ch < 0) continue;
                var parents = specs.Select(sp => Find(bodyBones[sp.parent])).ToArray();
                if (parents.Any(x => x < 0)) continue;
                Vector3[] verts; BoneWeight[] weights; Matrix4x4[] bind;
                try { verts = Copy.Vertices(mesh); weights = Copy.BoneWeights(mesh); bind = Copy.BindPoses(mesh); } catch { continue; }
                if (weights.Length != verts.Length || bind.Length != bones.Length) continue;
                var cHips = bind[ch];
                var share = new float[verts.Length, specs.Count];
                int moved = 0;
                for (int v = 0; v < verts.Length; v++)
                {
                    var p = cHips.MultiplyPoint3x4(verts[v]);
                    if (p.x < lo.x || p.y < lo.y || p.z < lo.z || p.x > hi.x || p.y > hi.y || p.z > hi.z) continue;
                    var (kx, ky, kz) = Key(p);
                    int best = -1; float bd = float.MaxValue;
                    for (int x = kx - 2; x <= kx + 2; x++) for (int y = ky - 2; y <= ky + 2; y++) for (int z = kz - 2; z <= kz + 2; z++)
                        if (grid.TryGetValue((x, y, z), out var l)) foreach (var b in l) { var d = (hp[b] - p).sqrMagnitude; if (d < bd) { bd = d; best = b; } }
                    if (best < 0) continue;
                    float dist = (float)Math.Sqrt(bd);
                    float f = dist <= full ? 1f : Smooth(1f - (dist - full) / (none - full));
                    if (f <= 0) continue;
                    bool any = false;
                    for (int e = 0; e < specs.Count; e++) { share[v, e] = specs[e].w[best] * f; if (share[v, e] > 1e-4f) any = true; }
                    if (any) moved++;
                }
                if (moved == 0) continue;

                // Same jiggle bones, bound to this mesh like its own parent bones.
                var newBones = new List<Transform>(bones);
                var newBind = new List<Matrix4x4>(bind);
                var idx = new int[specs.Count];
                for (int e = 0; e < specs.Count; e++)
                {
                    idx[e] = newBones.Count;
                    newBones.Add(jiggleBones[e]);
                    newBind.Add(specs[e].invLocal * bind[parents[e]]);
                }
                var newWeights = (BoneWeight[])weights.Clone();
                var list = new List<(int i, float w)>(8);
                for (int v = 0; v < verts.Length; v++)
                {
                    float take = 0;
                    for (int e = 0; e < specs.Count; e++) take += share[v, e];
                    if (take <= 1e-4f) continue;
                    float scale = take > 0.95f ? 0.95f / take : 1f;
                    var bw = weights[v];
                    float keep = 1f - take * scale;
                    list.Clear();
                    if (bw.weight0 > 0) list.Add((bw.boneIndex0, bw.weight0 * keep));
                    if (bw.weight1 > 0) list.Add((bw.boneIndex1, bw.weight1 * keep));
                    if (bw.weight2 > 0) list.Add((bw.boneIndex2, bw.weight2 * keep));
                    if (bw.weight3 > 0) list.Add((bw.boneIndex3, bw.weight3 * keep));
                    for (int e = 0; e < specs.Count; e++) if (share[v, e] > 0) list.Add((idx[e], share[v, e] * scale));
                    list.Sort((a, b) => b.w.CompareTo(a.w));
                    while (list.Count > 4) list.RemoveAt(list.Count - 1);
                    while (list.Count < 4) list.Add((0, 0f));
                    float total = list[0].w + list[1].w + list[2].w + list[3].w;
                    if (total <= 0) continue;
                    newWeights[v] = UnityReflect.MakeBoneWeight(list[0].i, list[0].w / total, list[1].i, list[1].w / total, list[2].i, list[2].w / total, list[3].i, list[3].w / total);
                }
                built.Also.Add(new Built { Smr = smr, Mesh = mesh, OrigBones = bones, OrigBind = bind, OrigWeights = weights });
                Compat.SetBones(smr, newBones.ToArray());
                UnityReflect.SetArray(mesh, "bindposes", newBind.ToArray());
                UnityReflect.SetArray(mesh, "boneWeights", newWeights);
                Features.Body.InvalidateSkin(mesh.GetInstanceID());
                items++;
            }
            return items;
        }

        /// <summary>
        /// The item-id prefix VRoid gives every bone of an item ("&lt;itemId&gt;.transferable_"), taken from the
        /// mesh's existing bones, so the new bones look exactly like VRoid's own in exported VRMs.
        /// </summary>
        private static string ItemPrefix(Transform[] bones, BoneWeight[] weights)
        {
            const string marker = ".transferable_";
            // The item's own bones: the ones its vertices are weighted to most (the bone list holds every item's
            // bones, so the first one is usually another item's, e.g. hair).
            var use = new int[bones.Length];
            void Add(int i, float w) { if (w > 0 && i >= 0 && i < use.Length) use[i]++; }
            foreach (var w in weights) { Add(w.boneIndex0, w.weight0); Add(w.boneIndex1, w.weight1); Add(w.boneIndex2, w.weight2); Add(w.boneIndex3, w.weight3); }
            int best = -1;
            for (int i = 0; i < bones.Length; i++)
                if (use[i] > 0 && bones[i] != null && bones[i].name.IndexOf(marker, StringComparison.Ordinal) > 0 && (best < 0 || use[i] > use[best])) best = i;
            if (best >= 0) { var n = bones[best].name; return n.Substring(0, n.IndexOf(marker, StringComparison.Ordinal) + marker.Length); }
            foreach (var b in bones)
            {
                if (b == null) continue;
                var i = b.name.IndexOf(marker, StringComparison.Ordinal);
                if (i > 0) return b.name.Substring(0, i + marker.Length);
            }
            return "";
        }

        /// <summary>VRoid-style side letter and direction word for a chain at an angle around the body (0 = front).</summary>
        private static (string side, string dir) SideAndDirection(float angleRad)
        {
            var x = Math.Sin(angleRad); var z = Math.Cos(angleRad);
            var side = x > 0.2 ? "R" : x < -0.2 ? "L" : "C";
            var dir = z > 0.5 ? "Front" : z < -0.5 ? "Back" : "Side";
            return (side, dir);
        }

        private static string SpringRootNames(Component spring)
        {
            try
            {
                var w = Compat.CastTo(spring, ReflectionPath.FindType("VRM.VRMSpringBone"));
                var roots = UnityReflect.Get(w, "RootBones");
                var names = new List<string>();
                for (int i = 0; i < ListAccess.Count(roots); i++) if (ListAccess.Get(roots, i) is Transform t && t != null) names.Add(t.name);
                return string.Join(" ", names);
            }
            catch { return ""; }
        }

        private void Undo(Built b)
        {
            for (int i = b.Also.Count - 1; i >= 0; i--) Undo(b.Also[i]);
            try
            {
                if (b.Smr != null && b.OrigBones != null) Compat.SetBones(b.Smr, b.OrigBones);
                if (b.Mesh != null && b.OrigBind != null) UnityReflect.SetArray(b.Mesh, "bindposes", b.OrigBind);
                if (b.Mesh != null && b.OrigWeights != null) UnityReflect.SetArray(b.Mesh, "boneWeights", b.OrigWeights);
                if (b.Mesh != null) Features.Body.InvalidateSkin(b.Mesh.GetInstanceID());
            }
            catch (Exception e) { Plugin.Logger.LogWarning("Cloth physics undo: " + e.Message); }
            foreach (var go in b.Created) if (go != null) UnityEngine.Object.Destroy(go);
            if (b.Smr != null && b.Signature != null) Status.Remove(KeyOf(b.Smr));
        }
    }
}
