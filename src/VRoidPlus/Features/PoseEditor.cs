using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using VRoidPlus.Fbx;

namespace VRoidPlus
{
    /// <summary>
    /// Pose editor additions:
    ///  * "Show Controller" starts switched off every time the pose editor opens.
    ///  * Load an .fbx (static pose or animation). It plays like VRoid's built-in animations: play/pause only,
    ///    the pose can't be edited while it is loaded.
    /// </summary>
    internal class PoseEditor
    {
        // ------------------------------------------------ Show Controller default off

        private readonly HashSet<int> _visibleToggles = new();
        private float _nextToggleScan;
        public string LastToggleInfo = "Not seen yet - open the pose editor.";

        private void UpdateShowControllerToggle()
        {
            if (Time.unscaledTime < _nextToggleScan) return;
            _nextToggleScan = Time.unscaledTime + 0.4f;
            var labels = Settings.Current.ShowControllerLabels ?? Array.Empty<string>();

            var nowVisible = new HashSet<int>();
            foreach (var toggle in Compat.FindComponentsByTypeName("UnityEngine.UI.Toggle, UnityEngine.UI"))
            {
                if (toggle == null || !toggle.gameObject.activeInHierarchy) continue;
                var text = Compat.GetLabelText(toggle);
                var goName = toggle.gameObject.name;
                bool match = labels.Any(l => !string.IsNullOrEmpty(l) &&
                    (text.IndexOf(l, StringComparison.OrdinalIgnoreCase) >= 0 || goName.IndexOf(l.Replace(" ", ""), StringComparison.OrdinalIgnoreCase) >= 0));
                if (!match) continue;

                int id = toggle.GetInstanceID();
                nowVisible.Add(id);
                if (_visibleToggles.Contains(id)) continue; // already handled while it stays on screen

                // Just appeared (the pose editor was opened): switch it off once. The user can turn it back on.
                if ((Settings.Current.ShowControllerDefaultOff || Playing) && Compat.TrySetToggle(toggle, false, out var was))
                    LastToggleInfo = $"Found '{(text.Length > 0 ? text : goName)}' (was {(was ? "on" : "off")}) - set off.";
            }
            _visibleToggles.Clear();
            foreach (var id in nowVisible) _visibleToggles.Add(id);
        }

        /// <summary>While an FBX is loaded, keep the controllers hidden (the pose isn't editable then).</summary>
        private void ForceControllersOff()
        {
            foreach (var toggle in Compat.FindComponentsByTypeName("UnityEngine.UI.Toggle, UnityEngine.UI"))
            {
                if (toggle == null || !toggle.gameObject.activeInHierarchy) continue;
                var text = Compat.GetLabelText(toggle);
                if (Settings.Current.ShowControllerLabels.Any(l => text.IndexOf(l, StringComparison.OrdinalIgnoreCase) >= 0))
                    Compat.TrySetToggle(toggle, false, out _);
            }
        }

        // ------------------------------------------------ FBX playback

        public FbxScene Scene;
        public Retargeter Retarget;
        public string FilePath;
        public int TakeIndex;
        public double Time0;
        public bool Paused;
        public string Status = "";
        private float _nextForceOff;

        /// <summary>The head is left to VRoid only when "Let photo mode control the head" is ticked.</summary>
        private bool FreeHead => Settings.Current.FbxFreeHead;

        /// <summary>Paused animation, or a static pose (nothing to play): the pose is being held.</summary>
        public bool Holding => Loaded && (Paused || Take == null || Take.Length <= 0);

        public bool Loaded => Scene != null && Retarget != null;
        public bool Playing => Loaded && !Paused;
        public FbxTake Take => Loaded && Scene.Takes.Count > 0 ? Scene.Takes[Mathf.Clamp(TakeIndex, 0, Scene.Takes.Count - 1)] : null;

        public void LoadFbx(string path)
        {
            Unload();
            try
            {
                var scene = FbxScene.Load(path);
                var rt = new Retargeter(scene);
                var animator = Avatar.Animator;
                if (animator == null) throw new InvalidOperationException("No avatar found in the scene.");
                rt.Attach(animator);
                Scene = scene; Retarget = rt; FilePath = path; TakeIndex = 0; Time0 = 0; Paused = false;
                var take = Take;
                Status = $"Loaded {Path.GetFileName(path)}: {rt.MappedCount} humanoid bones, " +
                         (take != null && take.Length > 0 ? $"{Scene.Takes.Count} animation(s), {take.Length:F1}s" : "static pose");
                ForceControllersOff();
            }
            catch (Exception e)
            {
                Status = "Could not load: " + e.Message;
                Plugin.Logger.LogError(e);
                Unload(false);
            }
        }

        /// <summary>One retargeter per model copy (editor model, photo mode models), keyed by instance id.</summary>
        private readonly Dictionary<int, Retargeter> _perModel = new();
        private float _nextReattach;

        public void Unload(bool clearStatus = true)
        {
            Retarget?.Release();
            foreach (var r in _perModel.Values) r.Release();
            _perModel.Clear();
            Scene = null; Retarget = null; FilePath = null;
            if (clearStatus) Status = "";
        }

        public void Update()
        {
            UpdateShowControllerToggle();
            if (!Loaded) return;
            if (!Paused)
            {
                var take = Take;
                var len = take?.Length ?? 0;
                Time0 += Time.unscaledDeltaTime;
                if (len > 0 && Time0 > len) Time0 = Settings.Current.FbxLoop ? Time0 % len : len;
            }
            // With the head left to VRoid ("Let photo mode control the head"), stop hiding VRoid's controllers
            // while the pose is held (paused, or a still pose), so the head can be posed with them.
            bool editingPaused = Holding && Settings.Current.FbxFreeHead;
            if (!editingPaused && Time.unscaledTime > _nextForceOff) { _nextForceOff = Time.unscaledTime + 1f; ForceControllersOff(); }
        }

        /// <summary>Runs after VRoid's animator/pose has been applied, so the FBX pose wins.</summary>
        public void LateUpdate()
        {
            if (!Loaded) return;
            // While VRoid switches screens (editor <-> photo mode) the model is briefly gone. Keep the FBX loaded
            // for the whole session and pick the model up again when it's back.
            var main = Avatar.Animator;
            if (main == null) return;
            if (!Retarget.IsAttachedTo(main))
            {
                if (Time.unscaledTime < _nextReattach) return;
                _nextReattach = Time.unscaledTime + 0.25f;
                // VRoid rebuilt or switched the model (new skeleton): follow it instead of losing the pose.
                try
                {
                    var rt = new Retargeter(Scene);
                    rt.Attach(main);
                    Retarget = rt;
                }
                catch (Exception e) { Plugin.Logger.LogWarning("FBX re-attach: " + e.Message); return; }
            }
            Retarget.Apply(Take, Time0, Settings.Current.FbxApplyRootMotion, FreeHead, Settings.Current.FbxFreeFingers, Settings.Current.FbxMirror);

            // Photo mode shows its own copies of the model: drive those too.
            var alive = new HashSet<int>();
            foreach (var a in Avatar.AllHumanoids())
            {
                if (a == null || a == main) continue;
                var id = a.GetInstanceID();
                alive.Add(id);
                if (!_perModel.TryGetValue(id, out var rt) || !rt.IsAttachedTo(a))
                {
                    try { rt = new Retargeter(Scene); rt.Attach(a); _perModel[id] = rt; }
                    catch (Exception e) { Plugin.Logger.LogWarning("FBX on " + a.name + ": " + e.Message); continue; }
                }
                rt.Apply(Take, Time0, Settings.Current.FbxApplyRootMotion, FreeHead, Settings.Current.FbxFreeFingers, Settings.Current.FbxMirror);
            }
            foreach (var gone in _perModel.Keys.Where(k => !alive.Contains(k)).ToList()) _perModel.Remove(gone);
        }
    }
}
