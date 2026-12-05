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

            var springType = ReflectionPath.FindType("VRM.VRMSpringBone");
            if (springType == null) return;
            var springs = Compat.FindComponentsByTypeName("VRM.VRMSpringBone, VRM");

            foreach (var animator in Avatar.AllHumanoids())
            {
                if (animator == null) continue;
                // Only models whose physics VRoid is running (photo mode).
                var modelSprings = springs.Where(c => c != null && c.transform.IsChildOf(animator.transform) && !_ownSprings.Contains(c.gameObject.GetInstanceID())).ToList();
                if (modelSprings.Count == 0) continue;

                Safe.Run("Jiggle", () => UpdateJiggle(animator, springType, modelSprings));
                foreach (var smr in animator.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    if (smr == null || !IsClothingCandidate(smr)) continue;
                    var id = smr.GetInstanceID();
                    var key = KeyOf(smr);
                    var rule = RuleFor(smr);
                    _built.TryGetValue(id, out var built);
                    if (built != null && (rule == null || built.Signature != rule.Signature)) { Undo(built); _built.Remove(id); built = null; }
                    if (rule == null || built != null) continue;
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
            string jig = "";
            if (withJiggle && Features.Jiggle.AnyOn)
            {
                var an = root.GetComponent<Animator>() ?? root.GetComponentInChildren<Animator>(true);
                var st = ReflectionPath.FindType("VRM.VRMSpringBone");
                if (an != null)
                {
                    var sp = st == null ? new List<Component>() :
                        Compat.FindComponentsByTypeName("VRM.VRMSpringBone, VRM").Where(c => c != null && c.transform.IsChildOf(an.transform) && !_ownSprings.Contains(c.gameObject.GetInstanceID())).ToList();
                    Safe.Run("Jiggle (export)", () => UpdateJiggle(an, st, sp));
                    jig = "; jiggle: " + Features.Jiggle.Status;
                }
            }
            if (Rules.Count == 0) return "no clothing physics rules" + jig;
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
                try { var b = Build(smr, rule, animator, springType, springs); if (b != null) { _built[id] = b; added++; } }
                catch (Exception e) { Plugin.Logger.LogWarning($"Cloth physics on export {smr.gameObject.name}: {e.Message}"); }
            }
            return $"clothing physics: {added} items given chains now, {had} already had them{jig}";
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
            _built.TryGetValue(id, out var built);
            if (built != null && built.Signature != sig) { Undo(built); _built.Remove(id); built = null; }
            if (sig == null) { Features.Jiggle.Status = "off"; return; }
            if (built != null) return;
            if (CarriesChains(body))
            {
                _built[id] = new Built { Smr = body, Mesh = body.sharedMesh, Signature = sig };
                Features.Jiggle.Status = "on (copied from another model)";
                return;
            }
            try
            {
                built = BuildJiggle(body, animator, springType, modelSprings, sig);
                _built[id] = built ?? new Built { Smr = body, Mesh = body.sharedMesh, Signature = sig };
            }
            catch (Exception e)
            {
                var msg = (e is System.Reflection.TargetInvocationException t ? t.InnerException ?? e : e).Message;
                Features.Jiggle.Status = "couldn't add jiggle: " + msg;
                Plugin.Logger.LogWarning("Jiggle: " + e);
                _built[id] = new Built { Smr = body, Mesh = body.sharedMesh, Signature = sig };
            }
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
            var specs = new List<(string name, int parent, Vector3 pivot, Vector3 tail, float[] w)>();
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
                    // The buttock: behind the hip joints, on this side, from the waist to the top of the thigh.
                    float hTop = Vector3.Dot(P(iHips) - leg, up) + 0.03f;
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
                        var w = new float[verts.Length];
                        foreach (var v in region) w[v] = J.ButtWeight * Smooth(1f - (verts[v] - c).magnitude / R);
                        var pivot = c + fwd * Math.Min(maxDepth, R) * 0.6f;
                        specs.Add(($"J_Sec_{side}_ButtJiggle", iHips, pivot, -fwd, w));
                    }
                }
                if (J.Thighs)
                {
                    // The thigh: its middle, fading out towards the hip and the knee.
                    var w = new float[verts.Length];
                    int n = 0;
                    for (int v = 0; v < verts.Length; v++)
                    {
                        if (owner[v] != iLeg) continue;
                        float t = Vector3.Dot(verts[v] - leg, legDir) / thigh;
                        float f = Smooth(1f - Math.Abs(t - 0.5f) / 0.38f);
                        if (f <= 0) continue;
                        w[v] = J.ThighWeight * f; n++;
                    }
                    if (n >= 20) specs.Add(($"J_Sec_{side}_ThighJiggle", iLeg, leg + legDir * thigh * 0.25f, legDir, w));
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
            foreach (var sp in specs)
            {
                var parent = bones[sp.parent];
                var pBind = bind[sp.parent];
                var pos = pBind.MultiplyPoint3x4(sp.pivot);
                var go = new GameObject();
                go.name = Unique(sp.name + "1");
                go.transform.SetParent(parent, false);
                go.transform.localPosition = pos;
                go.transform.localRotation = Quaternion.identity;
                var tip = new GameObject();
                tip.name = Unique(sp.name + "2");
                tip.transform.SetParent(go.transform, false);
                tip.transform.localPosition = (pBind.MultiplyPoint3x4(sp.pivot + sp.tail) - pos).normalized * 0.06f;
                tip.transform.localRotation = Quaternion.identity;
                _createdNames.Add(go.name); _createdNames.Add(tip.name);
                built.Created.Add(go);
                roots.Add(go.transform);
                J.Roots.Add(go.name);
                extra.Add((newBones.Count, sp.w));
                newBones.Add(go.transform);
                newBind.Add(UnityReflect.Translation(-pos) * pBind);
            }

            // Re-weight: each jiggle bone takes its share of the vertex; the strongest four influences stay.
            int moved = 0;
            var list = new List<(int i, float w)>(8);
            for (int v = 0; v < verts.Length; v++)
            {
                float take = 0;
                foreach (var e in extra) take += e.w[v];
                if (take <= 1e-4f) continue;
                if (take > 0.6f) take = 0.6f;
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
            J.Status = $"{specs.Count} jiggle bones, {moved} vertices";

            // The spring: very stiff and damped, no gravity, and no collisions at all.
            if (springType == null) return built;
            var holder = new GameObject();
            holder.name = "secondary_Jiggle";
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
            try { UnityReflect.Set(spring, "m_stiffnessForce", J.Stiffness); } catch { }
            try { UnityReflect.Set(spring, "m_dragForce", J.Drag); } catch { }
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
            foreach (var rt in roots) ListAccess.Add(rl, rt);
            rootsProp.SetValue(spring, rl);
            try { UnityReflect.Call(spring, "Setup", true); } catch { }
            return built;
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
            try
            {
                if (b.Smr != null && b.OrigBones != null) Compat.SetBones(b.Smr, b.OrigBones);
                if (b.Mesh != null && b.OrigBind != null) UnityReflect.SetArray(b.Mesh, "bindposes", b.OrigBind);
                if (b.Mesh != null && b.OrigWeights != null) UnityReflect.SetArray(b.Mesh, "boneWeights", b.OrigWeights);
                if (b.Mesh != null) Features.Body.InvalidateSkin(b.Mesh.GetInstanceID());
            }
            catch (Exception e) { Plugin.Logger.LogWarning("Cloth physics undo: " + e.Message); }
            foreach (var go in b.Created) if (go != null) UnityEngine.Object.Destroy(go);
            if (b.Smr != null) Status.Remove(KeyOf(b.Smr));
        }
    }
}
