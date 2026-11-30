using System;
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
        private static bool _tried;

        public static void Install()
        {
            if (_tried) return;
            _tried = true;
            var notes = new System.Collections.Generic.List<string>();
            try
            {
                var harmony = new Harmony(Plugin.Guid + ".export");
                var me = ReflectionPath.FindType("UniVRM10.ModelExporter")?.GetMethod("Export", BindingFlags.Instance | BindingFlags.Public);
                if (me != null)
                {
                    harmony.Patch(me, prefix: new HarmonyMethod(typeof(ExportHooks).GetMethod(nameof(ModelExportPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
                    notes.Add("model hook on");
                }
                else notes.Add("ModelExporter.Export not found");
#if IL2CPP
                var tg = ReflectionPath.FindType("UniGLTF.ExportingGltfData")?.GetMethod("ToGlbBytes", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (tg != null)
                {
                    harmony.Patch(tg, postfix: new HarmonyMethod(typeof(ExportHooks).GetMethod(nameof(ToGlbPostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                    notes.Add("file hook on");
                }
                else notes.Add("ExportingGltfData.ToGlbBytes not found");
#endif
            }
            catch (Exception e)
            {
                notes.Add("failed: " + e.Message);
                Plugin.Logger.LogError("Export hooks: " + e);
            }
            Info = string.Join(", ", notes);
            Plugin.Logger.LogInfo("Export hooks: " + Info);
        }

        // ModelExporter.Export(GltfExportSettings settings, INativeArrayManager arrayManager, GameObject root)
        // (Harmony matches the parameter by its name, "root" in VRoid's build.)
        private static void ModelExportPrefix(GameObject root)
        {
            try
            {
                if (root == null) return;
                Plugin.Logger.LogInfo($"Export: VRoid is exporting '{root.name}'");
                // Shape first (the clothing chains change skin weights, the shape is made with VRoid's weights).
                Safe.Run("Export reshape", () => Features.Body.ReshapeForExport(root));
                string cloth = "";
                Safe.Run("Export clothing physics", () => cloth = Features.Cloth.BuildForExport(root));
                LastExport = $"{DateTime.Now:HH:mm:ss} '{root.name}': {Features.Body.ExportInfo}; {cloth}";
                Plugin.Logger.LogInfo("Export: " + cloth);
            }
            catch (Exception e) { Plugin.Logger.LogError("Export prefix: " + e); }
        }

#if IL2CPP
        private static void ToGlbPostfix(ref Il2CppStructArray<byte> __result)
        {
            try
            {
                if (__result == null || ClothPhysics.ChainRoots.Count == 0) return;
                var bytes = ToManaged(__result);
                var fixedBytes = GlbSprings.AddChains(bytes, ClothPhysics.ChainRoots, out var info);
                Plugin.Logger.LogInfo($"Export file ({bytes.Length / 1024} KB): {info}");
                LastExport += "; file: " + info;
                if (fixedBytes == null) return;
                __result = ToIl2Cpp(fixedBytes);
            }
            catch (Exception e) { Plugin.Logger.LogError("Export file hook: " + e); }
        }

        // An IL2CPP array is a header of 4 pointers (class, monitor, bounds, length) followed by the elements.
        private static IntPtr Data(Il2CppStructArray<byte> a) => IntPtr.Add(a.Pointer, 4 * IntPtr.Size);

        private static byte[] ToManaged(Il2CppStructArray<byte> a)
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
