using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;
#if IL2CPP
using Il2CppInterop.Runtime.InteropTypes.Arrays;
#endif

namespace VRoidPlus
{
    /// <summary>
    /// Hooks VRoid's VRM 1.0 exporter (used by "Export VRM" and by VRoid Hub upload):
    ///  * UniVRM10.ModelExporter.Export(settings, arrayManager, root) - before the exporter reads the model,
    ///    the body settings (sliders, thigh squish, bulges, seams) and the clothing physics chains are applied to
    ///    it on the spot, so they can't be missed by an export that finishes within a frame.
    ///  * UniGLTF.ExportingGltfData.ToGlbBytes() - the finished file: the plugin's physics chains are registered
    ///    as VRM spring bones, so other apps simulate them like VRoid's own.
    /// </summary>
    internal static class ExportHooks
    {
        public static string Info = "not installed yet";
        public static string LastExport = "no export yet";
        /// <summary>SHA-1 of the last file the plugin edited (to tell whether an upload sent it).</summary>
        public static string LastOutputHash;

        public static string Hash(byte[] b)
        {
            using var sha = System.Security.Cryptography.SHA1.Create();
            return string.Concat(sha.ComputeHash(b).Select(x => x.ToString("x2")));
        }
        private static bool _tried;

        public static void Install()
        {
            if (_tried) return;
            _tried = true;
            var notes = new System.Collections.Generic.List<string>();
            Harmony harmony;
            try { harmony = new Harmony(Plugin.Guid + ".export"); }
            catch (Exception e) { Info = "Harmony unavailable: " + e.Message; Plugin.Logger.LogError(Info); return; }
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            void Hook(string type, string method, Func<MethodInfo, bool> match, string prefix, string postfix, string label)
            {
                try
                {
                    var t = ReflectionPath.FindType(type);
                    var ms = t?.GetMethods(Any).Where(m => m.Name == method && match(m)).ToList() ?? new List<MethodInfo>();
                    if (ms.Count == 0) { notes.Add(label + " not found"); return; }
                    foreach (var m in ms)
                        harmony.Patch(m,
                            prefix: prefix == null ? null : new HarmonyMethod(typeof(ExportHooks).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)),
                            postfix: postfix == null ? null : new HarmonyMethod(typeof(ExportHooks).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic)));
                    notes.Add(label + " on" + (ms.Count > 1 ? $" x{ms.Count}" : ""));
                }
                catch (Exception e)
                {
                    notes.Add($"{label} failed: {e.Message}");
                    Plugin.Logger.LogError($"Export hook {label}: {e}");
                }
            }
            bool TakesGo(MethodInfo m, string name) => m.GetParameters().Any(p => p.Name == name && p.ParameterType == typeof(GameObject));

            // The model: VRoid exports VRM 0.x (VRM.VRMExporter, which copies the model in gltfExporter.Prepare)
            // and converts the result to 1.0. The 1.0 exporter is hooked too in case a version uses it directly.
            Hook("VRM.VRMBoneNormalizer", "Execute", m => TakesGo(m, "go"), nameof(ExportGoPrefix), null, "normalize");
            Hook("VRM.VRMBoneNormalizer", "ExecuteAsync", m => TakesGo(m, "go"), nameof(ExportGoPrefix), null, "normalize (async)");
            Hook("VRM.VRMExporter", "Export", m => m.IsStatic && TakesGo(m, "go"), nameof(ExportGoPrefix), null, "VRM 0.x export");
            Hook("UniGLTF.gltfExporter", "Prepare", m => TakesGo(m, "go"), nameof(ExportGoPrefix), null, "glTF prepare");
            Hook("UniVRM10.ModelExporter", "Export", m => !m.IsStatic && TakesGo(m, "root"), nameof(ModelExportPrefix), null, "VRM 1.0 export");
            // VRoid's screens: photo mode's model is left as VRoid made it whenever VRoid copies or rebuilds it.
            const string Photo = "VRoidStudio.GUI.AvatarEditor.PhotoBooth.PhotoBoothViewModel";
            Hook(Photo, "OnEnterExportEditMode", m => m.GetParameters().Length == 0, nameof(EnterExportPrefix), null, "export screen open");
            Hook(Photo, "OnEnterUploadEditMode", m => m.GetParameters().Length == 0, nameof(EnterExportPrefix), null, "upload screen open");
            Hook(Photo, "OnLeaveExportEditMode", m => m.GetParameters().Length == 0, nameof(LeaveExportPrefix), null, "export screen close");
            Hook(Photo, "OnLeaveUploadEditMode", m => m.GetParameters().Length == 0, nameof(LeaveExportPrefix), null, "upload screen close");
            Hook(Photo, "OnEditorWindowModeLeave", m => m.GetParameters().Length == 0, nameof(LeavePhotoPrefix), null, "photo mode close");
            Hook(Photo, "OnEditorWindowModeEnter", m => m.GetParameters().Length == 0, null, nameof(EnterPhotoPostfix), "photo mode open");
            // The export itself starts from photo mode's model: the chains go on it for that moment.
            Hook("VRoidStudio.Exporter.VRoidStudioExportUtil", "ExportAsVRM0", m => TakesGo(m, "targetGameObject"), nameof(ExportStartPrefix), null, "export start (0.x)");
            Hook("VRoidStudio.Exporter.VRoidStudioExportUtil", "ExportAsVRM1", m => TakesGo(m, "targetGameObject"), nameof(ExportStartPrefix), null, "export start (1.0)");
#if IL2CPP
            UploadCheck.Install(harmony);
            // The file: the 0.x file as it's written, and the 1.0 file the conversion produces.
            Hook("UniGLTF.ExportingGltfData", "ToGlbBytes", m => m.GetParameters().Length == 0, null, nameof(BytesPostfix), "file write");
            Hook("UniVRM10.MigrationVrm", "Migrate", m => m.IsStatic && m.ReturnType == typeof(Il2CppStructArray<byte>), null, nameof(MigratePostfix), "1.0 conversion");
#endif
            Info = string.Join(", ", notes);
            Plugin.Logger.LogInfo("Export hooks: " + Info);
        }

        private static void EnterExportPrefix()
        {
            Plugin.Logger.LogInfo("VRoid: export/upload screen opening");
            UploadCheck.Note("export/upload screen opening");
            Safe.Run("Export screen open", () => { Features.Cloth.EnterExportScreen(); Features.Colliders.Hold(true); });
        }

        private static void LeaveExportPrefix()
        {
            Plugin.Logger.LogInfo("VRoid: export/upload screen closing");
            UploadCheck.Note("export/upload screen closing");
            Safe.Run("Export screen close", () => { Features.Cloth.LeaveExportScreen(); Features.Colliders.Hold(false); Features.Materials.RestoreNames(); });
        }

        private static void LeavePhotoPrefix()
        {
            Plugin.Logger.LogInfo("VRoid: photo mode closing");
            Safe.Run("Photo mode close", () => { Features.Cloth.LeavePhotoMode(); Features.Colliders.Hold(true); });
        }

        private static void EnterPhotoPostfix()
        {
            Plugin.Logger.LogInfo("VRoid: photo mode opened" + (InUploadScreen ? " (inside the VRoid Hub upload screen: plugin physics stay off)" : ""));
            if (InUploadScreen) { UploadCheck.Note("photo mode opened inside the upload screen: plugin physics kept off the model"); Safe.Run("Upload screen photo mode", () => { Features.Cloth.EnterExportScreen(); Features.Colliders.Hold(true); }); return; }
            Safe.Run("Photo mode open", () => { Features.Cloth.EnterPhotoMode(); Features.Colliders.Hold(false); });
        }

        /// <summary>
        /// VRoid 2.17 uploads to VRoid Hub from its own screen, which shows photo mode inside it (the old
        /// photo mode upload hooks don't fire). While it's open the plugin's clothing physics, jiggle and fitted
        /// collisions stay off VRoid's model, as on the export screen; an upload still gets them in its file.
        /// </summary>
        public static bool InUploadScreen;

        public static void UploadScreen(bool open)
        {
            InUploadScreen = open;
            Plugin.Logger.LogInfo("VRoid: VRoid Hub upload screen " + (open ? "opening" : "closing"));
            if (open) Safe.Run("Upload screen open", () => { Features.Cloth.EnterExportScreen(); Features.Colliders.Hold(true); });
            else Safe.Run("Upload screen close", () => { Features.Cloth.LeaveExportScreen(); Features.Colliders.Hold(false); Features.Materials.RestoreNames(); });
        }

        // VRoidStudioExportUtil.ExportAsVRM0/1(viewModel, GameObject targetGameObject, ...): photo mode's model.
        private static void ExportStartPrefix(GameObject targetGameObject)
        {
            if (targetGameObject == null) return;
            UploadCheck.Note($"export starts from '{targetGameObject.name}'{(Settings.Current.ExportPassThrough ? " - pass-through: left alone" : "")}");
            if (Settings.Current.ExportPassThrough) return;
            Safe.Run("Export start", () =>
            {
                var r = Features.Cloth.BuildForExportStart(targetGameObject);
                Plugin.Logger.LogInfo($"Export starting from '{targetGameObject.name}': {r}");
            });
        }

        // ModelExporter.Export(GltfExportSettings settings, INativeArrayManager arrayManager, GameObject root)
        // (Harmony matches the parameter by its name, "root" in VRoid's build.)
        private static void ExportGoPrefix(GameObject go) => ModelExportPrefix(go);

        /// <summary>Until when the file hooks may change exported files (set when a real export starts).</summary>
        private static DateTime _armedUntil = DateTime.MinValue;
        private static int _lastRoot;
        private static int _lastFrame = -1;

        private static void ModelExportPrefix(GameObject root)
        {
            try
            {
                if (root == null) return;
                // VRoid is about to read/copy a model: put photo mode's collisions back to VRoid's own for a moment.
                Safe.Run("Export collisions suspend", () => Features.Colliders.Suspend(3f));
                // The same model can pass several hooks in a row (export, then its copy step): once per frame.
                if (root.GetInstanceID() == _lastRoot && Time.frameCount == _lastFrame) return;
                _lastRoot = root.GetInstanceID(); _lastFrame = Time.frameCount;
                Plugin.Logger.LogInfo($"Export: VRoid is exporting '{root.name}'");
                // Only a real export/upload gets its file changed; VRoid's own internal copies are left alone.
                var n = root.name;
                bool internalCopy = n.StartsWith("PreviewModelOrigin", StringComparison.Ordinal) || n.StartsWith("CurrentModelOrigin", StringComparison.Ordinal) ||
                                    n.StartsWith("PhotoBoothModel", StringComparison.Ordinal) || n.StartsWith("MeshReductionReference", StringComparison.Ordinal);
                UploadCheck.Note($"VRoid reads model '{n}' ({(internalCopy ? "VRoid's own copy: left alone" : Settings.Current.ExportPassThrough ? "export - pass-through: left alone" : "export: plugin changes applied")})");
                if (Settings.Current.ExportPassThrough) return;
                if (!internalCopy) _armedUntil = DateTime.UtcNow.AddSeconds(30);
                if (internalCopy) return;
                // Shape first (the clothing chains change skin weights, the shape is made with VRoid's weights).
                Safe.Run("Export feet", () => Features.Feet.ApplyTo(root));   // before the reshape, so the toe foot gets it too
                Safe.Run("Export reshape", () => Features.Body.ReshapeForExport(root));
                Safe.Run("Export material names", () => Features.Materials.TagForExport(root));
                Safe.Run("Export shape keys", () => Features.ShapeKeys.ApplyToExport(root));
                string cloth = "";
                Safe.Run("Export clothing physics", () => cloth = Features.Cloth.BuildForExport(root));
                LastExport = $"{DateTime.Now:HH:mm:ss} '{root.name}': {Features.Body.ExportInfo}; {cloth}";
                UploadCheck.Note("model changes: " + LastExport);
                Plugin.Logger.LogInfo("Export: " + cloth);
            }
            catch (Exception e) { Plugin.Logger.LogError("Export prefix: " + e); }
        }

#if IL2CPP
        // The 1.0 conversion is the last step of an export: after it, stop changing files (a 2 s grace covers the
        // conversion's own nested call).
        private static void MigratePostfix(ref Il2CppStructArray<byte> __result)
        {
            BytesPostfix(ref __result);
            var end = DateTime.UtcNow.AddSeconds(2);
            if (_armedUntil > end) _armedUntil = end;
        }

        private static void BytesPostfix(ref Il2CppStructArray<byte> __result)
        {
            try
            {
                if (__result == null) return;
                // Not during a real export (VRoid also writes VRM data for its own use): leave it alone.
                if (Settings.Current.ExportPassThrough || DateTime.UtcNow > _armedUntil) return;
                Safe.Run("Export written", Features.Cloth.ExportWritten);
                Safe.Run("Export material names back", Features.Materials.RestoreNames);
                if (Features.ShapeKeys.Added.Count > 0)
                {
                    var written = ToManaged(__result);
                    Safe.Run("Export shape keys check", () =>
                    {
                        var r = Features.ShapeKeys.CheckFile(written);
                        if (r != null) { UploadCheck.Note("clothing shape keys: " + r); Plugin.Logger.LogInfo("Export file shape keys: " + r); }
                    });
                }
                var spec = Features.Colliders.ExportSpec();
                if (ClothPhysics.ChainRoots.Count == 0 && spec.CatBones.Count == 0 && Features.Jiggle.Roots.Count == 0 && Features.Jiggle.Twists.Count == 0 && !Features.Materials.Rules.Any(r => !r.IsEmpty)) return;
                var bytes = ToManaged(__result);
                if (GlbSprings.ParseJson(bytes, out _) == null) return;   // not a glTF file
                bool changed = false;
                if (ClothPhysics.ChainRoots.Count > 0)
                {
                    var withChains = GlbSprings.AddChains(bytes, ClothPhysics.ChainRoots, out var info);
                    Plugin.Logger.LogInfo($"Export file ({bytes.Length / 1024} KB): {info}");
                    LastExport += "; file: " + info;
                    if (withChains != null) { bytes = withChains; changed = true; }
                }
                if (Features.Jiggle.Roots.Count > 0 || Features.Jiggle.Twists.Count > 0)
                {
                    var j = Features.Jiggle;
                    byte[] withJiggle;
                    string jinfo;
                    if (GlbSprings.IsVrm1(bytes))
                    {
                        // Springs on the hidden drivers; the skinned bones follow them through constraints.
                        var springs = new List<(IReadOnlyCollection<string>, float, float)>
                        {
                            (j.ButtDrivers, j.ButtStiffness, j.ButtDrag),
                            (j.Drivers, j.ThighStiffness, j.ThighDrag),
                        };
                        var links = j.ButtLinks.Select(kv => (kv.Key, kv.Value, "rotation", 1f))
                            .Concat(j.Twists.Select(kv => (kv.Key, kv.Value, "roll", j.TwistGain))).ToList();
                        withJiggle = GlbSprings.AddConstraintRig(bytes, springs, links, Jiggle.HitRadius, out jinfo);
                    }
                    else
                    {
                        // VRM 0.x has no constraints: the butt bones themselves become springs (pelvis movement
                        // only), and the thighs stay still (a plain spring would bend them).
                        string bi = "no butt jiggle";
                        withJiggle = j.Roots.Count > 0 ? GlbSprings.AddJiggle(bytes, j.Roots, j.ButtStiffness, j.ButtDrag, Jiggle.HitRadius, out bi) : null;
                        jinfo = bi + "; VRM 0.x: no thigh twist, butt moves with the pelvis only";
                    }
                    Plugin.Logger.LogInfo("Export file jiggle: " + jinfo);
                    LastExport += "; jiggle: " + jinfo;
                    if (withJiggle != null) { bytes = withJiggle; changed = true; }
                }
                // After the chains, so they get the fitted colliders too.
                var withColliders = GlbColliders.Apply(bytes, spec, out var cinfo);
                Plugin.Logger.LogInfo($"Export file collisions: {cinfo}");
                LastExport += "; collisions: " + cinfo;
                if (withColliders != null) { bytes = withColliders; changed = true; }
                if (Features.Materials.Rules.Any(r => !r.IsEmpty))
                {
                    var withMats = GlbMaterials.Apply(bytes, Features.Materials.Rules, MaterialEdits.ReadMask, out var minfo);
                    Plugin.Logger.LogInfo("Export file materials: " + minfo);
                    LastExport += "; materials: " + minfo;
                    if (withMats != null) { bytes = withMats; changed = true; }
                }
                if (changed) { __result = ToIl2Cpp(bytes); LastOutputHash = Hash(bytes); }
                UploadCheck.Note($"file written ({bytes.Length / 1024} KB): {(changed ? "plugin edited it" : "plugin left it as it was")}");
            }
            catch (Exception e) { Plugin.Logger.LogError("Export file hook: " + e); }
        }

        // An IL2CPP array is a header of 4 pointers (class, monitor, bounds, length) followed by the elements.
        private static IntPtr Data(Il2CppStructArray<byte> a) => IntPtr.Add(a.Pointer, 4 * IntPtr.Size);

        internal static byte[] ToManaged(Il2CppStructArray<byte> a)
        {
            var bytes = new byte[a.Length];
            Marshal.Copy(Data(a), bytes, 0, bytes.Length);
            return bytes;
        }

        private static Il2CppStructArray<byte> ToIl2Cpp(byte[] bytes)
        {
            var a = new Il2CppStructArray<byte>(bytes.Length);
            Marshal.Copy(bytes, 0, Data(a), bytes.Length);
            return a;
        }
#endif
    }
}
