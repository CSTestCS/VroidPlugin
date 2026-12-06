using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace VRoidPlus
{
    /// <summary>
    /// Watches VRoid Hub uploads, for the diagnostics: every step of VRoid's export/upload the plugin sees (and
    /// what it changed), the exact file VRoid sends to VRoid Hub (saved and checked by GlbCheck), and VRoid Hub's
    /// reply when it fails (HTTP status and the server's error message). Only reads; never changes anything.
    /// </summary>
    internal static class UploadCheck
    {
        public static string Hooks = "not installed";
        public static string LastFileReport = "no upload seen yet";
        private static readonly List<string> _log = new();
        private static readonly object _lock = new();

        public static string UploadFile => Path.Combine(Plugin.DataDir, "diagnostics", "last-upload.vrm");

        public static void Note(string s)
        {
            lock (_lock)
            {
                _log.Add($"{DateTime.Now:HH:mm:ss.fff} {s}");
                if (_log.Count > 120) _log.RemoveAt(0);
            }
            Plugin.Logger.LogInfo("Upload check: " + s);
        }

        public static string Log { get { lock (_lock) return _log.Count == 0 ? "  (nothing yet)" : string.Join("\n", _log.Select(l => "  " + l)); } }

        public static void Install(Harmony harmony)
        {
            var notes = new List<string>();
            const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            HarmonyMethod H(string name) => new(typeof(UploadCheck).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
            void Methods(string type, string[] names, string prefix, string postfix, string label)
            {
                try
                {
                    var t = ReflectionPath.FindType(type);
                    var ms = t?.GetMethods(Any).Where(m => names.Contains(m.Name)).ToList() ?? new List<MethodInfo>();
                    if (ms.Count == 0) { notes.Add(label + " not found"); return; }
                    foreach (var m in ms) harmony.Patch(m, prefix: prefix == null ? null : H(prefix), postfix: postfix == null ? null : H(postfix));
                    notes.Add($"{label} on x{ms.Count}");
                }
                catch (Exception e) { notes.Add($"{label} failed: {e.Message}"); Plugin.Logger.LogError($"Upload check {label}: {e}"); }
            }
            Methods("Pixiv.VroidSdk.Api.UploadApi", new[] { "PostCharacterModelsVersions", "PostCharacterModels", "PostCharactersModels", "PutCharacterModels" }, nameof(UploadCallPrefix), null, "upload API");
            Methods("Pixiv.VroidSdk.Api.DataModel.ApiErrorFormat", new[] { "set_code", "set_message" }, null, nameof(ApiErrorPostfix), "Hub error");
            Methods("VRoid.Studio.HubUploadScreen.ViewModel", new[] { "OnScreenActivate", "OnScreenDeactivate", "GoBack" }, nameof(ScreenPrefix), null, "upload screen");
            try
            {
                var t = ReflectionPath.FindType("Pixiv.VroidSdk.Networking.HttpRequestFailedException");
                var cs = t?.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(c => c.GetParameters().Length == 1 && c.GetParameters()[0].Name == "response").ToList() ?? new List<ConstructorInfo>();
                foreach (var c in cs) harmony.Patch(c, postfix: H(nameof(HttpFailedPostfix)));
                notes.Add(cs.Count > 0 ? "HTTP failure on" : "HTTP failure not found");
            }
            catch (Exception e) { notes.Add("HTTP failure failed: " + e.Message); Plugin.Logger.LogError("Upload check HTTP: " + e); }
            Hooks = string.Join(", ", notes);
            Plugin.Logger.LogInfo("Upload check hooks: " + Hooks);
        }

        private static void ScreenPrefix(MethodBase __originalMethod)
        {
            try { Note("VRoid Hub upload screen: " + __originalMethod?.Name); } catch { }
        }

        private static void UploadCallPrefix(MethodBase __originalMethod, object requestParams)
        {
            try
            {
                var name = __originalMethod?.Name ?? "?";
                Note($"VRoid calls VRoid Hub: {name}{(Settings.Current.ExportPassThrough ? " (pass-through on: the plugin left this export alone)" : "")}");
                if (requestParams == null) return;
                object file = null;
                try { file = UnityReflect.Get(requestParams, "model_file"); } catch { }
#if IL2CPP
                if (file is Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte> arr)
                {
                    var bytes = ExportHooks.ToManaged(arr);
                    try { Directory.CreateDirectory(Path.GetDirectoryName(UploadFile)); File.WriteAllBytes(UploadFile, bytes); } catch (Exception e) { Note("couldn't save the uploaded file: " + e.Message); }
                    string report;
                    try { report = GlbCheck.Analyze(bytes); } catch (Exception e) { report = "  check failed: " + e.Message; }
                    var same = ExportHooks.LastOutputHash != null && ExportHooks.LastOutputHash == ExportHooks.Hash(bytes);
                    LastFileReport = $"{DateTime.Now:HH:mm:ss} file sent with {name} ({(same ? "the plugin's last edited export file" : ExportHooks.LastOutputHash == null ? "the plugin didn't edit any file in this session" : "not the file the plugin last edited")}):\n{report}";
                    Note($"file sent: {bytes.Length / 1024} KB, saved as last-upload.vrm; {(report.Contains("PROBLEMS") ? "PROBLEMS found (see Upload check)" : "no structural problems")}");
                }
#endif
            }
            catch (Exception e) { Plugin.Logger.LogWarning("Upload check (call): " + e.Message); }
        }

        private static void ApiErrorPostfix(MethodBase __originalMethod, string value)
        {
            try { Note($"VRoid Hub error {(__originalMethod?.Name == "set_code" ? "code" : "message")}: {Cut(value, 600)}"); } catch { }
        }

        private static void HttpFailedPostfix(object response)
        {
            try
            {
                if (response == null) { Note("VRoid Hub request failed (no response)"); return; }
                string G(string p) { try { return UnityReflect.Get(response, p)?.ToString(); } catch { return "?"; } }
                Note($"VRoid Hub request FAILED: HTTP {G("StatusCode")}, network error {G("IsNetworkError")}, HTTP error {G("IsHttpError")}, message '{Cut(G("RawErrorMessage"), 300)}', reply: {Cut(G("Text"), 1500)}");
            }
            catch (Exception e) { Plugin.Logger.LogWarning("Upload check (HTTP): " + e.Message); }
        }

        private static string Cut(string s, int n) => s == null ? "" : s.Length <= n ? s : s.Substring(0, n) + "...";
    }
}
