using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace VRoidPlus
{
    /// <summary>
    /// The VRoid Plus window, drawn on top of VRoid's own UI with the Ui helper (explicit rectangles,
    /// no GUILayout: VRoid's Unity build has most of GUILayout stripped). Plain ASCII labels are used
    /// because Unity's built-in font has few symbols.
    /// </summary>
    internal class MainWindow
    {
        private bool _open;
        private Rect _rect;
        private bool _dragging, _resizing;
        private Vector2 _dragOffset;
        private int _tab;
        private float _scroll, _contentHeight;
        private readonly string[] _tabs = { "Face Sets", "Hair Merge", "Hair Anchors", "Body", "Accessories", "Pose", "Physics", "Materials", "Setup" };

        private const float TitleH = 24f, TabRowH = 24f, Pad = 8f;

        public MainWindow()
        {
            var s = Settings.Current;
            _rect = new Rect(s.WindowX, s.WindowY, Mathf.Max(380, s.WindowW), Mathf.Max(300, s.WindowH));
        }

        // ------------------------------------------------------------------ frame

        public void OnGUI()
        {
            var e = Event.current;
            HandleHotkeys(e);

            var launcher = new Rect(6, Screen.height - 30, 84, 24);
            if (GUI.Button(launcher, _open ? "VRoid+ [x]" : "VRoid+")) SetOpen(!_open);
            if (!_open) { BlockVRoidInput(false); return; }

            HandleDragAndResize(e);
            _rect.width = Mathf.Clamp(_rect.width, 380, Mathf.Max(380, Screen.width - 10));
            _rect.height = Mathf.Clamp(_rect.height, 300, Mathf.Max(300, Screen.height - 10));
            _rect.x = Mathf.Clamp(_rect.x, 0, Mathf.Max(0, Screen.width - 80));
            _rect.y = Mathf.Clamp(_rect.y, 0, Mathf.Max(0, Screen.height - 40));
            bool mouseOver = e != null && _rect.Contains(e.mousePosition);
            BlockVRoidInput(mouseOver);

            Ui.Panel(_rect);

            // Title bar (drag area) and close button.
            var title = new Rect(_rect.x + Pad, _rect.y + 2, _rect.width - 2 * Pad - 30, TitleH);
            Ui.Begin(title, 0);
            Ui.Label($"VRoid Plus {Plugin.Version}  -  {Settings.Current.ToggleKey} to hide, drag here to move", Ui.Bold);
            Ui.End();
            if (GUI.Button(new Rect(_rect.xMax - Pad - 26, _rect.y + 3, 26, 20), "x")) { SetOpen(false); return; }

            // Tabs: two rows of buttons.
            float tabY = _rect.y + TitleH + 4;
            float tabW = (_rect.width - 2 * Pad - 3 * 3) / 4f;
            for (int i = 0; i < _tabs.Length; i++)
            {
                int row = i / 4, col = i % 4;
                var r = new Rect(_rect.x + Pad + col * (tabW + 3), tabY + row * (TabRowH + 3), tabW, TabRowH);
                if (GUI.Button(r, i == _tab ? "> " + _tabs[i] + " <" : _tabs[i])) { _tab = i; _picker = null; _scroll = 0; }
            }

            // Scrollable content.
            float top = tabY + ((_tabs.Length + 3) / 4) * (TabRowH + 3) + 6;
            var view = new Rect(_rect.x + Pad, top, _rect.width - 2 * Pad - 14, _rect.yMax - top - Pad);
            if (mouseOver && e.type == EventType.ScrollWheel) { _scroll += e.delta.y * 24f; e.Use(); }
            _scroll = Mathf.Clamp(_scroll, 0, Mathf.Max(0, _contentHeight - view.height));

            Ui.Begin(view, _scroll);
            DrawDiagnosticsBanner();
            if (_picker != null) DrawBonePicker();
            else
            {
                switch (_tab)
                {
                    case 0: DrawFaceSets(); break;
                    case 1: DrawHairMerge(); break;
                    case 2: DrawAnchors(Features.HairAnchors, "hair group"); break;
                    case 3: DrawBody(); break;
                    case 4: DrawAnchors(Features.AccessoryAnchors, "accessory"); break;
                    case 5: DrawPose(); break;
                    case 6: DrawPhysics(); break;
                    case 7: DrawMaterials(); break;
                    case 8: DrawSetup(); break;
                }
            }
            _contentHeight = Ui.End() + 10;
            DrawScrollBar(view);

            // Resize grip (bottom-right corner).
            GUI.Box(new Rect(_rect.xMax - 14, _rect.yMax - 14, 14, 14), "");
        }

        private void DrawScrollBar(Rect view)
        {
            if (_contentHeight <= view.height) return;
            var track = new Rect(view.xMax + 4, view.y, 10, view.height);
            GUI.Box(track, "");
            float frac = view.height / _contentHeight;
            float h = Mathf.Max(20, track.height * frac);
            float y = track.y + (track.height - h) * (_scroll / Mathf.Max(1, _contentHeight - view.height));
            GUI.Box(new Rect(track.x, y, track.width, h), "");
            // Click on the track to jump.
            var e = Event.current;
            if (e != null && e.type == EventType.MouseDown && track.Contains(e.mousePosition))
            {
                _scroll = (e.mousePosition.y - track.y) / track.height * _contentHeight - view.height / 2;
                e.Use();
            }
        }

        private void HandleHotkeys(Event e)
        {
            if (e == null) return;
            if (_recordingKey && e.type == EventType.KeyDown && e.keyCode != KeyCode.None && !Hotkey.IsModifier(e.keyCode))
            {
                if (e.keyCode != KeyCode.Escape)
                {
                    var h = new Hotkey { Key = e.keyCode, Ctrl = e.control, Shift = e.shift, Alt = e.alt };
                    Settings.Current.ToggleKey = h.ToString();
                    Settings.Save();
                }
                _recordingKey = false;
                e.Use();
            }
            else if (Settings.Toggle.Matches(e) && !Ui.IsTyping) { SetOpen(!_open); e.Use(); }
        }

        private void SetOpen(bool open)
        {
            _open = open;
            if (!open) { BlockVRoidInput(false); SaveWindow(); }
        }

        private void SaveWindow()
        {
            var s = Settings.Current;
            s.WindowX = _rect.x; s.WindowY = _rect.y; s.WindowW = _rect.width; s.WindowH = _rect.height;
            Settings.Save();
        }

        private void HandleDragAndResize(Event e)
        {
            if (e == null) return;
            var titleBar = new Rect(_rect.x, _rect.y, _rect.width - 40, TitleH + 2);
            var grip = new Rect(_rect.xMax - 18, _rect.yMax - 18, 18, 18);
            if (e.type == EventType.MouseDown && grip.Contains(e.mousePosition)) { _resizing = true; _dragOffset = new Vector2(_rect.xMax, _rect.yMax) - e.mousePosition; e.Use(); }
            else if (e.type == EventType.MouseDown && titleBar.Contains(e.mousePosition)) { _dragging = true; _dragOffset = e.mousePosition - _rect.position; e.Use(); }
            else if (e.type == EventType.MouseUp && (_dragging || _resizing)) { _dragging = _resizing = false; SaveWindow(); }
            else if (e.type == EventType.MouseDrag && _dragging) { _rect.position = e.mousePosition - _dragOffset; e.Use(); }
            else if (e.type == EventType.MouseDrag && _resizing)
            {
                var corner = e.mousePosition + _dragOffset;
                _rect.width = corner.x - _rect.x; _rect.height = corner.y - _rect.y;
                e.Use();
            }
        }

        // While the mouse is over this window, VRoid's buttons underneath shouldn't react to clicks.
        private bool _blocking;
        private readonly List<Behaviour> _disabledEventSystems = new();

        private void BlockVRoidInput(bool block)
        {
            if (block == _blocking) return;
            _blocking = block;
            if (block)
            {
                foreach (var c in Compat.FindComponentsByTypeName("UnityEngine.EventSystems.EventSystem, UnityEngine.UI"))
                {
                    var b = Compat.As<Behaviour>(c);
                    if (b != null && b.enabled) { b.enabled = false; _disabledEventSystems.Add(b); }
                }
            }
            else
            {
                foreach (var b in _disabledEventSystems) if (b != null) b.enabled = true;
                _disabledEventSystems.Clear();
            }
        }

        // ------------------------------------------------------------------ helpers

        private static void Text(string s) => Ui.Label(s, Ui.Wrap);
        private static void Hint(string s) => Ui.Label(s, Ui.Small);
        private static void Header(string s) => Ui.Header(s);

        private string _confirm;

        /// <summary>Delete needs two clicks.</summary>
        private bool DeleteButton(string id)
        {
            bool armed = _confirm == id;
            if (!Ui.Button(armed ? "Sure?" : "Delete", 60)) return false;
            if (armed) { _confirm = null; return true; }
            _confirm = id;
            return false;
        }

        private static void Status(string s) { if (!string.IsNullOrEmpty(s)) { Ui.Space(4); Text(">> " + s); } }

        // ------------------------------------------------------------------ diagnostics

        private string _diagStatus;

        private void DrawDiagnosticsBanner()
        {
            if (!Settings.Current.ShowDiagnosticsBanner) return;
            Ui.Label("Help fit VRoid Plus to your VRoid: open a model and press the button. It saves a ZIP on your Desktop to send to the developer. It only reads; nothing in VRoid is changed.", Ui.Small);
            Ui.BeginRow(0);
            DiagnosticsButton();
            if (Ui.Button("Hide (still in Setup tab)", 180)) { Settings.Current.ShowDiagnosticsBanner = false; Settings.Save(); }
            Ui.EndRow();
            Status(_diagStatus);
            Ui.Space(8);
        }

        private void DiagnosticsButton()
        {
            if (!Ui.Button("Save diagnostics ZIP", 170)) return;
            try { _diagStatus = "Saved: " + Diagnostics.Capture(); }
            catch (Exception ex) { _diagStatus = "Failed: " + ex.Message; Plugin.Logger.LogError(ex); }
        }

        // ------------------------------------------------------------------ tabs

        private string _faceName = "My face";

        private void DrawFaceSets()
        {
            var f = Features.FaceSets;
            Text("Save all face sliders and colors (face shape, eyes, eyebrows, nose, mouth, ears, skin...) as a face set, and apply it to any model, like VRoid's built-in face sets.");
            if (!f.IsMapped(out var err)) Hint("Open a model to save or apply face sets.");
            Hint("Tip: choose the same part presets (e.g. eye type) first; sliders are applied to whatever preset the part currently uses.");

            Ui.BeginRow(143);
            _faceName = Ui.TextField("faceName", _faceName);
            if (Ui.Button("Save current face", 140))
            {
                if (f.Store.Exists(_faceName) && _confirm != "overwrite-face:" + _faceName) { _confirm = "overwrite-face:" + _faceName; f.Status = $"'{_faceName}' exists - click Save again to overwrite."; }
                else { _confirm = null; f.Save(_faceName); }
            }
            Ui.EndRow();
            Status(f.Status);

            Header("Saved face sets");
            var names = f.Store.List();
            if (names.Count == 0) Hint("None yet.");
            foreach (var n in names)
            {
                Ui.BeginRow(126);
                Ui.Label(n, Ui.Wrap);
                if (Ui.Button("Load", 60)) f.Load(n);
                if (DeleteButton("face:" + n)) { f.Store.Delete(n); f.Status = $"Deleted '{n}'."; }
                Ui.EndRow();
            }
            Hint("Files: " + f.Store.Folder);
        }


        private void DrawPhysics()
        {
            var ph = Features.Physics;
            Text("Make hair, skirts, dresses and other swaying parts flowier or springier. VRoid's own collisions stay in place. 100% = VRoid's own settings.");
            Hint("Stiffness, damping and gravity changes affect photo mode, where VRoid runs the physics. Added clothing physics and fitted body collisions also go into exports and VRoid Hub uploads.");
            var mf = ModelFile.Current;
            Hint((mf.Path != null ? $"Settings for {System.IO.Path.GetFileName(mf.Path)}" : "Settings for this new character") +
                 ": saved together with the .vroid file when you save it in VRoid" + (mf.HasUnsavedChanges ? " - you have unsaved VRoid Plus changes." : "."));
            Hint("Status: " + ph.Info);
            if (Ui.Button("Reset all physics to VRoid's defaults", 270)) { ph.ResetAllSettings(); Features.Colliders.ResetSettings(); Features.Jiggle.Reset(); }
            if (Ui.Button("Reset physics (if something looks stuck)", 270)) ph.ResetAll();
            DrawClothPhysics();
            DrawColliders();
            DrawJiggle();
            foreach (var (cat, label) in PhysicsTuning.Categories)
            {
                Ui.BeginRow(130);
                Ui.Label(label + (ph.IsDefault(cat) ? "" : "  (changed)"), Ui.Bold);
                if (Ui.Button("Reset to default", 126)) ph.Reset(cat);
                Ui.EndRow();
                foreach (var (p, plabel, min, max) in PhysicsTuning.Params)
                {
                    var v = ph.Get(cat, p);
                    Ui.BeginRow(110);
                    Ui.Label(plabel, Ui.Wrap, 170);
                    var nv = Ui.Slider(v, min, max);
                    Ui.Label($"{nv * 100:F0}%", Ui.Wrap, 48);
                    if (Ui.Button("Reset", 52)) nv = 1f;
                    Ui.EndRow();
                    nv = Mathf.Round(nv * 100f) / 100f;
                    if (!Mathf.Approximately(nv, v)) ph.Set(cat, p, nv);
                }
            }
        }

        private void DrawColliders()
        {
            var col = Features.Colliders;
            Ui.BeginRow(130);
            Ui.Label("Fitted body collisions" + (col.IsDefault ? "" : "  (changed)"), Ui.Bold);
            if (Ui.Button("Reset to default", 126)) col.ResetSettings();
            Ui.EndRow();
            Hint("Replaces VRoid's rough body colliders with ones fitted to the body's shape (including the body sliders and thigh squish), so skirts, ties and hair run into the body instead of passing through it. Used in photo mode, exports and VRoid Hub uploads. Saved with the .vroid file.");
            Hint("Status: " + col.Info);
            foreach (var (id, label, _) in BodyColliders.Cats)
            {
                var on = col.IsOn(id);
                var nn = Ui.Toggle(on, "Use for " + label);
                if (nn != on) col.SetOn(id, nn);
            }
            Ui.BeginRow(110);
            Ui.Label("Fit (bigger = keeps clothes further out)", Ui.Wrap, 170);
            var f = Ui.Slider(col.Fit, 0.8f, 1.3f);
            Ui.Label($"{f * 100:F0}%", Ui.Wrap, 48);
            if (Ui.Button("Reset", 52)) f = 1f;
            Ui.EndRow();
            f = Mathf.Round(f * 100f) / 100f;
            if (!Mathf.Approximately(f, col.Fit)) col.SetFit(f);
            Ui.BeginRow(190);
            Ui.Label("Detail (more spheres = closer fit, a little more physics work)", Ui.Wrap);
            if (Ui.Button("Detail: " + BodyColliders.DetailLabels[col.Detail], 186)) col.SetDetail((col.Detail + 1) % 3);
            Ui.EndRow();
        }

        private void DrawJiggle()
        {
            var j = Features.Jiggle;
            Header("Butt & thigh jiggle");
            Hint("Off unless you turn it on. Adds a small, very stiff physics bone in each buttock and/or thigh: just the slightest reaction to movement. These never collide with anything (neither do the bust's), so the body collisions can't shove them around. Works in photo mode and goes into exports and VRoid Hub uploads. Saved with the .vroid file.");
            Hint("Status: " + j.Status);
            var b = Ui.Toggle(j.Butt, "Butt jiggle");
            if (b != j.Butt) j.SetButt(b);
            var t = Ui.Toggle(j.Thighs, "Thigh jiggle");
            if (t != j.Thighs) j.SetThighs(t);
            void Amount(string label, float cur, Action<float> set)
            {
                Ui.BeginRow(110);
                Ui.Label(label, Ui.Wrap, 170);
                var a = Ui.Slider(cur, 0.5f, 2f);
                Ui.Label($"{a * 100:F0}%", Ui.Wrap, 48);
                if (Ui.Button("Reset", 52)) a = 1f;
                Ui.EndRow();
                a = Mathf.Round(a * 20f) / 20f;
                if (!Mathf.Approximately(a, cur)) { set(a); Features.Cloth.Changed(); }
            }
            if (j.Butt) Amount("Butt amount", j.ButtAmount, j.SetButtAmount);
            if (j.Thighs)
            {
                Amount("Thigh amount", j.ThighAmount, j.SetThighAmount);
                Hint("The thighs only twist a little around their own length (never more than 10 degrees either way); they never bend. In exports this needs VRM 1.0 (a roll constraint): VRM 0.x files get no thigh jiggle.");
            }
        }

        // ------------------------------------------------------------------ Materials tab

        private string _matSel;
        private float _matListTime;
        private List<(string key, string label)> _matList = new();
        private string _matStatus;

        private void DrawMaterials()
        {
            var me = Features.Materials;
            Text("Change a material: make it see-through, glow, shine like metal or get a rim light. Masks (PNG images laid out like the material's texture) limit an effect to part of it: white = full effect, black = none.");
            Hint("Shown in photo mode and written into exports and VRoid Hub uploads (the editor view uses VRoid's own shaders and doesn't change). Masked see-through only shows in exports. If you export with VRoid's material reduction (atlas) on, the materials get merged and these changes can't find them. Saved with the .vroid file.");
            Hint("Status: " + me.Info);
            var model = ClothPhysics.PickModel(out _);
            if (model == null) { Hint("No model is loaded."); return; }
            if (Time.unscaledTime > _matListTime) { _matListTime = Time.unscaledTime + 1f; _matList = MaterialEdits.List(model); }
            if (_matSel != null)
            {
                DrawMaterial(me, _matSel);
                return;
            }
            Header("Materials");
            foreach (var (key, label) in _matList)
            {
                var r = me.RuleFor(key);
                var mark = r == null || (r.IsEmpty && r.OpacityMask == null && r.GlowMask == null && r.ShineMask == null) ? "" : "  (changed)";
                if (Ui.Button(label + mark)) { _matSel = key; _scroll = 0; _matStatus = null; }
            }
        }

        private void DrawMaterial(MaterialEdits me, string key)
        {
            Ui.BeginRow(130);
            Ui.Label(key.Substring(4), Ui.Bold);
            if (Ui.Button("< Back to list", 126)) { me.Tidy(); _matSel = null; _scroll = 0; return; }
            Ui.EndRow();
            var r = me.RuleFor(key) ?? new MaterialRule { Key = key };
            bool changed = false;
            float Slider(string label, float v, float min, float max, float reset)
            {
                Ui.BeginRow(110);
                Ui.Label(label, Ui.Wrap, 150);
                var nv = Ui.Slider(v, min, max);
                Ui.Label($"{nv * 100:F0}%", Ui.Wrap, 48);
                if (Ui.Button("Reset", 52)) nv = reset;
                Ui.EndRow();
                nv = Mathf.Round(nv * 100f) / 100f;
                if (!Mathf.Approximately(nv, v)) changed = true;
                return nv;
            }
            void ColorRow(float[] c)
            {
                var names = new[] { "Red", "Green", "Blue" };
                for (int i = 0; i < 3; i++)
                {
                    Ui.BeginRow(60);
                    Ui.Label("   " + names[i], Ui.Wrap, 150);
                    var nv = Mathf.Round(Ui.Slider(c[i], 0f, 1f) * 100f) / 100f;
                    Ui.Label($"{nv * 100:F0}%", Ui.Wrap, 48);
                    Ui.EndRow();
                    if (!Mathf.Approximately(nv, c[i])) { c[i] = nv; changed = true; }
                }
            }
            string MaskRow(string label, string current)
            {
                Ui.BeginRow(190);
                Ui.Label(label + ": " + (current == null ? "none (whole material)" : System.IO.Path.GetFileName(current)), Ui.Wrap);
                if (Ui.Button("Load mask...", 100))
                {
                    var path = FileDialog.Open("Load mask image", "PNG images (*.png)|*.png|All files|*.*");
                    if (!string.IsNullOrEmpty(path))
                    {
                        var stored = MaterialEdits.ImportMask(path, out var err);
                        if (stored != null) { current = stored; changed = true; _matStatus = "Mask loaded."; }
                        else _matStatus = "Couldn't use that image: " + err;
                    }
                }
                if (current != null && Ui.Button("Clear", 80)) { current = null; changed = true; }
                Ui.EndRow();
                return current;
            }

            Header("See-through");
            r.Opacity = Slider("Opacity", r.Opacity, 0f, 1f, 1f);
            r.OpacityMask = MaskRow("Mask", r.OpacityMask);

            Header("Glow");
            Hint("The material glows in its own colours, tinted by the colour below.");
            r.Glow = Slider("Strength", r.Glow, 0f, 1f, 0f);
            if (r.Glow > 0) ColorRow(r.GlowColor);
            r.GlowMask = MaskRow("Mask", r.GlowMask);

            Header("Metallic shine");
            Hint("Adds a reflective, metal-like sheen on top of the material. Its mask also limits the rim light (one mask for both in the VRM format).");
            r.Shine = Slider("Strength", r.Shine, 0f, 1f, 0f);
            if (r.Shine > 0) ColorRow(r.ShineColor);
            r.ShineMask = MaskRow("Mask", r.ShineMask);

            Header("Rim light");
            r.Rim = Slider("Strength", r.Rim, 0f, 1f, 0f);
            if (r.Rim > 0) ColorRow(r.RimColor);

            Ui.Space(6);
            if (Ui.Button("Reset this material", 200)) { me.Reset(key); me.Changed(); return; }
            Status(_matStatus);
            if (changed)
            {
                if (me.RuleFor(key) == null) me.Rules.Add(r);
                me.Changed();
            }
        }

        private float _clothListTime;
        private List<SkinnedMeshRenderer> _clothList = new();

        private void DrawClothPhysics()
        {
            var cloth = Features.Cloth;
            Header("Add physics to clothing");
            Hint("Give a skirt or dress more (and softer) physics bones, make a shirt's hem sway, or make a tie hang and swing. The new bones use VRoid's own collisions. Works in photo mode, where VRoid runs the physics. Saved with the .vroid file.");
            var model = ClothPhysics.PickModel(out var running);
            if (model == null) { Hint("No model is loaded."); return; }
            if (!running) Hint("Open photo mode to see it move (items are listed from the editor model).");
            if (Time.unscaledTime > _clothListTime)
            {
                _clothListTime = Time.unscaledTime + 1f;
                _clothList = model.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(x => x != null && ClothPhysics.IsClothingCandidate(x)).ToList();
            }
            if (_clothList.Count == 0) Hint("No clothing items found.");
            foreach (var smr in _clothList)
            {
                if (smr == null) continue;
                var meshName = ClothPhysics.KeyOf(smr);
                var rule = cloth.RuleFor(smr);
                var kind = rule?.Kind ?? "off";
                var kindLabel = ClothPhysics.Kinds.First(k => k.Id == kind).Label;
                Ui.BeginRow(190);
                Ui.Label(ClothPhysics.Label(smr), Ui.Small);
                if (Ui.Button("Type: " + kindLabel, 186))
                {
                    var idx = Array.FindIndex(ClothPhysics.Kinds, k => k.Id == kind);
                    cloth.SetRule(meshName, ClothPhysics.Kinds[(idx + 1) % ClothPhysics.Kinds.Length].Id);
                }
                Ui.EndRow();
                if (rule == null) continue;
                if (rule.Kind != "hanging") rule.Chains = (int)ClothSlider("Chains around", rule.Chains, 4, 24, v => $"{v:F0}", true);
                rule.Joints = (int)ClothSlider("Joints per chain", rule.Joints, 2, 8, v => $"{v:F0}", true);
                rule.Reach = ClothSlider(rule.Kind == "hem" ? "Reach (up from hem)" : "Reach (up from bottom)", rule.Reach, 0.1f, 1f, v => $"{v * 100:F0}%", false);
                if (cloth.Status.TryGetValue(meshName, out var st)) Hint("    " + st);
            }
        }

        private float ClothSlider(string label, float v, float min, float max, Func<float, string> fmt, bool whole)
        {
            Ui.BeginRow(110);
            Ui.Label("    " + label, Ui.Wrap, 150);
            var nv = Ui.Slider(v, min, max);
            if (whole) nv = Mathf.Round(nv); else nv = Mathf.Round(nv * 100f) / 100f;
            Ui.Label(fmt(nv), Ui.Wrap, 48);
            Ui.EndRow();
            if (!Mathf.Approximately(nv, v)) Features.Cloth.Changed();
            return nv;
        }

        private void DrawHairMerge()
        {
            var h = Features.HairMerge;
            Text("Combine hairstyles: add the hair groups of any hairstyle (built-in or custom; Front, Back, Overall Hair, Extensions, Side, Ahoge or Extra) to the hairstyle you're editing.");
            Text("Not working yet. VRoid stores hair groups together with their materials and bones, and copying them safely needs one more diagnostics capture (see the button above, taken in the Hair editor).");
        }

        private bool _showAllParts;
        private List<BoneAnchors.Item> _partsCache = new();
        private float _partsCacheTime;
        private BoneAnchors _partsCacheOwner;

        private void DrawAnchors(BoneAnchors anchors, string what)
        {
            Text($"Pick which bone each {what} follows instead of the one VRoid attaches it to. Pick any bone on the model.");
            Hint("It keeps its current position and follows the chosen bone from then on. VRoid rebuilds items when you edit them; your choice is re-applied automatically. Changes are kept with the .vroid file when you save it in VRoid" +
                 (ModelFile.Current.HasUnsavedChanges ? " - you have unsaved VRoid Plus changes." : "."));
            if (!Avatar.Found) { Text("No model is loaded."); return; }
            if (!string.IsNullOrEmpty(anchors.GroupNote)) Hint(anchors.GroupNote);
            var all = Ui.Toggle(_showAllParts, anchors.Which == BoneAnchors.Kind.Hair ? "List by part and bones instead of by hair group" : "Also show other items (clothing etc.)");
            if (all != _showAllParts) { _showAllParts = all; _partsCacheTime = 0; }

            if (_partsCacheOwner != anchors || Time.unscaledTime > _partsCacheTime)
            {
                _partsCache = anchors.FindItems(_showAllParts);
                _partsCacheOwner = anchors;
                _partsCacheTime = Time.unscaledTime + 1f;
            }
            if (_partsCache.Count == 0) Hint($"No {what}s found on this model.");
            foreach (var item in _partsCache)
            {
                var rule = anchors.RuleFor(item.Id);
                Ui.BeginRow(166);
                Ui.Label($"{item.Label}\n   follows: {(item.CurrentAnchor != null ? item.CurrentAnchor.name : "?")}{(rule != null ? "  (changed)" : "")}", Ui.Small);
                var it = item;
                if (Ui.Button("Choose bone...", 105)) OpenPicker($"Bone for {item.Label}", t => { anchors.SetRule(it, t); _partsCacheTime = 0; });
                if (rule != null && Ui.Button("Reset", 52)) { anchors.SetRule(item, null); _partsCacheTime = 0; }
                Ui.EndRow();
            }
        }

        private void DrawBody()
        {
            var body = Features.Body;
            var s = Settings.Current;
            Text("Extra body sliders. They reshape the body and the clothes on it around the bones, so posing doesn't distort them.");
            if (!Avatar.Found) { Hint("No model is loaded."); return; }

            var file = body.File.Path != null ? System.IO.Path.GetFileName(body.File.Path) : "this new model (not saved yet)";
            Hint($"Values for {file}. They are saved together with the .vroid file when you save it in VRoid" +
                 (body.File.HasUnsavedChanges ? " - you have unsaved VRoid Plus changes." : "."));

            bool changed = false;
            foreach (var def in BodySliders.Sliders.Where(d => !d.Extra)) changed |= Slider(def);

            Ui.Space(4);
            var extras = BodySliders.Sliders.Where(d => d.Extra).ToList();
            int extrasChanged = extras.Count(d => !Mathf.Approximately(body.Get(d.Id), 1f));
            if (Ui.Button(s.ShowMoreBodySliders ? "Hide more sliders" : $"More sliders ({extras.Count}: head, neck, torso, arms, hands, fingers, legs, feet){(extrasChanged > 0 ? $" - {extrasChanged} changed" : "")}...", 0))
            { s.ShowMoreBodySliders = !s.ShowMoreBodySliders; Settings.Save(); }
            if (s.ShowMoreBodySliders)
            {
                string group = null;
                foreach (var def in extras)
                {
                    if (def.Group != group) { group = def.Group; Header(group); }
                    changed |= Slider(def);
                }
            }

            Ui.Space(4);
            var sqOn = body.GetSquish("L", "depth") > 0f || body.GetSquish("R", "depth") > 0f;
            if (Ui.Button(s.ShowThighSquish ? "Hide thigh squish" : $"Thigh squish (sock line)...{(sqOn ? " - on" : "")}", 0))
            { s.ShowThighSquish = !s.ShowThighSquish; Settings.Save(); }
            if (s.ShowThighSquish) changed |= DrawThighSquish(body);

            Ui.Space(4);
            var bulgeOn = BodySliders.Bulges.Any(b => body.GetBulge(b, "amount") > 0f);
            if (Ui.Button(s.ShowBulges ? "Hide bulges" : $"Bulges (stomach, groin)...{(bulgeOn ? " - on" : "")}", 0))
            { s.ShowBulges = !s.ShowBulges; Settings.Save(); }
            if (s.ShowBulges) changed |= DrawBulges(body);

            Header("Nose");
            Ui.BeginRow(110);
            Ui.Label("Round nose tip", Ui.Wrap, 150);
            var nr = Ui.Slider(body.NoseRound, 0f, BodySliders.NoseMax);
            Ui.Label($"{nr * 100:F0}%", Ui.Wrap, 48);
            if (Ui.Button("Reset", 52)) nr = 0f;
            Ui.EndRow();
            nr = Mathf.Round(nr * 100f) / 100f;
            if (!Mathf.Approximately(nr, body.NoseRound)) { body.SetNoseRound(nr); changed = true; }
            Ui.BeginRow(110);
            Ui.Label("Inflate nose tip", Ui.Wrap, 150);
            var ni = Ui.Slider(body.NoseInflate, 0f, BodySliders.NoseMax);
            Ui.Label($"{ni * 100:F0}%", Ui.Wrap, 48);
            if (Ui.Button("Reset", 52)) ni = 0f;
            Ui.EndRow();
            ni = Mathf.Round(ni * 100f) / 100f;
            if (!Mathf.Approximately(ni, body.NoseInflate)) { body.SetNoseInflate(ni); changed = true; }
            Hint("    0% = VRoid's own pointed tip. Round gives the tip a softer cap; Inflate swells the tip into a ball. Both at 100% make a nearly spherical tip; up to 300% for exaggerated noses. The bridge, nostrils and lips stay as they are.");
            if (body.NoseRound > 0f || body.NoseInflate > 0f) Hint("    Status: " + body.NoseInfo);

            Header("Feet");
            var feet = Features.Feet;
            var toes = Ui.Toggle(feet.On, "Keep the toes under socks and bodysuits");
            if (toes != feet.On) feet.Set(toes);
            Hint("    VRoid swaps the foot for a toeless sock shape when it thinks socks are worn, full-body suits included. With this on, the real foot with toes is put back. It's taken from the last time VRoid showed the toes on this model: if there's none yet, take the item off once and put it back. If you change the foot in VRoid while the item is on, take the item off once again to update the copy.");
            Hint("    Status: " + feet.Status);

            Ui.Space(4);
            var seams = Features.Seams;
            if (Ui.Button(s.ShowSeams ? "Hide seam squish" : $"Seam squish (underwear, shorts)...{(seams.Active ? " - on" : "")}", 0))
            { s.ShowSeams = !s.ShowSeams; Settings.Save(); }
            if (s.ShowSeams) DrawSeams();

            Ui.Space(4);
            if (Ui.Button("Reset all to 100%", 140)) { body.ResetAll(); body.SetNoseRound(0f); body.SetNoseInflate(0f); changed = true; }
            if (changed) body.MarkDirty();
        }

        private float _seamListTime;
        private List<SkinnedMeshRenderer> _seamList = new();

        private void DrawSeams()
        {
            var seams = Features.Seams;
            Hint("Tick tight clothing (underwear, shorts...). It keeps its size while the skin just outside its edges bulges a little and fades back to normal. Uses the clothing's own shape from its texture; clothing painted onto the body texture isn't supported.");
            var model = Avatar.Animator;
            if (model == null) { Hint("No model is loaded."); return; }
            if (Time.unscaledTime > _seamListTime)
            {
                _seamListTime = Time.unscaledTime + 1f;
                _seamList = model.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(x => x != null && ClothPhysics.IsClothingCandidate(x)).ToList();
            }
            foreach (var smr in _seamList)
            {
                if (smr == null) continue;
                var on = seams.IsSelected(smr);
                var nn = Ui.Toggle(on, ClothPhysics.Label(smr));
                if (nn != on) seams.Select(smr, nn);
            }
            Ui.BeginRow(110);
            Ui.Label("Amount", Ui.Wrap, 120);
            var a = Ui.Slider(seams.Amount, 0f, 1f);
            Ui.Label($"{seams.Amount * 100:F0}%", Ui.Wrap, 48);
            if (Ui.Button("Reset", 52)) a = 0f;
            Ui.EndRow();
            a = Mathf.Round(a * 100f) / 100f;
            if (!Mathf.Approximately(a, seams.Amount)) seams.SetAmount(a);
            Ui.BeginRow(110);
            Ui.Label("Width", Ui.Wrap, 120);
            var w = Ui.Slider(seams.WidthSetting, 0f, 1f);
            Ui.Label($"{seams.WidthMeters * 100:F1}cm", Ui.Wrap, 48);
            if (Ui.Button("Reset", 52)) w = 0.3f;
            Ui.EndRow();
            w = Mathf.Round(w * 100f) / 100f;
            if (!Mathf.Approximately(w, seams.WidthSetting)) seams.SetWidth(w);
            if (!string.IsNullOrEmpty(seams.Info)) Hint("    " + seams.Info);
        }

        private bool DrawBulges(BodySliders body)
        {
            Hint("Adds a smooth rounded bulge to the front of the body. Tight clothing on the body follows it. Set Amount above 0% to turn one on.");
            bool changed = false;
            foreach (var (b, name) in new[] { ("stomach", "Stomach"), ("groin", "Groin") })
            {
                Header(name);
                changed |= BulgeSlider(body, b, "amount", "Amount", 0f, 1f, v => $"{v * 100:F0}%");
                changed |= BulgeSlider(body, b, "width", "Width", 0.3f, 2f, v => $"{v * 100:F0}%");
                changed |= BulgeSlider(body, b, "height", "Height", 0.3f, 2f, v => $"{v * 100:F0}%");
                changed |= BulgeSlider(body, b, "offset", "Position", -1f, 1f, v => v == 0 ? "0" : $"{(v > 0 ? "up " : "down ")}{Mathf.Abs(v) * 100:F0}%");
                if (b == "stomach") changed |= BulgeSlider(body, b, "round", "Roundness", 0f, 1f, v => $"{v * 100:F0}%");
                if (Ui.Button("Reset " + name.ToLowerInvariant(), 140)) { body.ResetBulge(b); changed = true; }
            }
            return changed;
        }

        private static bool BulgeSlider(BodySliders body, string bulge, string param, string label, float min, float max, Func<float, string> fmt)
        {
            var v = body.GetBulge(bulge, param);
            Ui.BeginRow(130);
            Ui.Label(label, Ui.Wrap, 120);
            var nv = Ui.Slider(v, min, max);
            Ui.Label(fmt(nv), Ui.Wrap, 70);
            if (Ui.Button("Reset", 52)) nv = BodySliders.BulgeDefaults[param];
            Ui.EndRow();
            nv = Mathf.Round(nv * 1000f) / 1000f;
            if (Mathf.Approximately(nv, v)) return false;
            body.SetBulge(bulge, param, nv);
            return true;
        }

        private bool DrawThighSquish(BodySliders body)
        {
            Hint("Slims each leg below a line you set, like the band of a thigh-high sock pressing in. Nothing above the line gets bigger. Set Depth above 0% to turn it on, then move the line to the top of the sock.");
            bool changed = false;
            foreach (var (side, name) in new[] { ("L", "Left leg"), ("R", "Right leg") })
            {
                Header(name);
                changed |= SquishSlider(body, side, "line", "Line height", 0f, 1f, v => $"{v * 100:F0}%", "0% = hip, 100% = knee");
                changed |= SquishSlider(body, side, "depth", "Depth", 0f, 0.3f, v => $"{v * 100:F1}%", null);
                changed |= SquishSlider(body, side, "soft", "Edge softness", 0f, 1f, v => $"{v * 100:F0}%", "0% = crisp, 100% = rounded");
                var fade = body.GetSquish(side, "fade") > 0.5f;
                var nf = Ui.Toggle(fade, "Fade back to normal further down (like an elastic band)");
                if (nf != fade) { body.SetSquish(side, "fade", nf ? 1f : 0f); changed = true; }
                if (nf) changed |= SquishSlider(body, side, "fadelen", "Fade length", 0.05f, 1f, v => $"{v * 100:F0}%", "of the thigh's length");
                Ui.BeginRow(0);
                var other = side == "L" ? "R" : "L";
                if (Ui.Button($"Copy to {(side == "L" ? "right" : "left")} leg", 150)) { body.CopySquish(side, other); changed = true; }
                if (Ui.Button("Reset", 60)) { body.ResetSquish(side); changed = true; }
                Ui.EndRow();
            }
            return changed;
        }

        private static bool SquishSlider(BodySliders body, string side, string param, string label, float min, float max, Func<float, string> fmt, string hint)
        {
            var v = body.GetSquish(side, param);
            Ui.BeginRow(110);
            Ui.Label(label, Ui.Wrap, 120);
            var nv = Ui.Slider(v, min, max);
            Ui.Label(fmt(nv), Ui.Wrap, 48);
            if (Ui.Button("Reset", 52)) nv = BodySliders.SquishDefaults[param];
            Ui.EndRow();
            if (hint != null) Hint("    " + hint);
            nv = Mathf.Round(nv * 1000f) / 1000f;
            if (Mathf.Approximately(nv, v)) return false;
            body.SetSquish(side, param, nv);
            return true;
        }

        private static bool Slider(BodySliders.SliderDef def)
        {
            var body = Features.Body;
            var v = body.Get(def.Id);
            Ui.BeginRow(110);
            Ui.Label(def.Label, Ui.Wrap, 120);
            var nv = Ui.Slider(v, 0.5f, 2f);
            Ui.Label($"{nv * 100:F0}%", Ui.Wrap, 48);
            if (Ui.Button("Reset", 52)) nv = 1f;
            Ui.EndRow();
            nv = Mathf.Round(nv * 100f) / 100f;
            if (Mathf.Approximately(nv, v)) return false;
            body.Set(def.Id, nv);
            return true;
        }

        private void DrawPose()
        {
            var p = Features.Pose;
            var s = Settings.Current;
            Header("Show Controller");
            var off = Ui.Toggle(s.ShowControllerDefaultOff, "Start with 'Show Controller' off when the pose editor opens");
            if (off != s.ShowControllerDefaultOff) { s.ShowControllerDefaultOff = off; Settings.Save(); }
            Hint(p.LastToggleInfo);

            Header("Load Pose (.fbx)");
            Text("Load a pose or animation from an FBX file (Mixamo, Blender, etc.). Animations play like VRoid's built-in ones: play/pause only, the pose can't be edited while loaded.");
            if (!Avatar.Found) Hint("No model is loaded.");
            if (Ui.Button("Load .fbx file...", 160))
            {
                var path = FileDialog.Open("Load pose or animation", "FBX files (*.fbx)|*.fbx|All files|*.*");
                if (!string.IsNullOrEmpty(path)) p.LoadFbx(path);
            }
            Status(p.Status);
            if (!p.Loaded) return;

            var take = p.Take;
            if (p.Scene.Takes.Count > 1)
            {
                Ui.BeginRow(0);
                if (Ui.Button("<", 30)) { p.TakeIndex = (p.TakeIndex - 1 + p.Scene.Takes.Count) % p.Scene.Takes.Count; p.Time0 = 0; }
                if (Ui.Button(">", 30)) { p.TakeIndex = (p.TakeIndex + 1) % p.Scene.Takes.Count; p.Time0 = 0; }
                Ui.Label($"Animation {p.TakeIndex + 1}/{p.Scene.Takes.Count}: {take?.Name}", Ui.Wrap);
                Ui.EndRow();
            }
            if (take != null && take.Length > 0)
            {
                Ui.BeginRow(0);
                if (Ui.Button(p.Paused ? "Play" : "Pause", 90)) p.Paused = !p.Paused;
                Ui.Label($"{p.Time0:F1}s / {take.Length:F1}s", Ui.Wrap);
                Ui.EndRow();
                var loop = Ui.Toggle(s.FbxLoop, "Loop");
                var rm = Ui.Toggle(s.FbxApplyRootMotion, "Allow the model to move around (root motion)");
                if (loop != s.FbxLoop || rm != s.FbxApplyRootMotion) { s.FbxLoop = loop; s.FbxApplyRootMotion = rm; Settings.Save(); }
            }
            var mirror = Ui.Toggle(s.FbxMirror, "Mirror pose (swap left and right)");
            if (mirror != s.FbxMirror) { s.FbxMirror = mirror; Settings.Save(); }
            var freeHead = Ui.Toggle(s.FbxFreeHead, "Let photo mode control the head (the rest of the body keeps the animation/pose)");
            if (freeHead != s.FbxFreeHead) { s.FbxFreeHead = freeHead; Settings.Save(); }
            if (s.FbxFreeHead) Hint(p.Holding
                ? "    While the pose is held (paused or a still pose), VRoid's controller stays available: turn on Show Controller to pose the head."
                : "    Pause the animation to pose the head with VRoid's controller.");
            var freeFingers = Ui.Toggle(s.FbxFreeFingers, "Let photo mode control the fingers (hands and the rest of the body keep the animation/pose)");
            if (freeFingers != s.FbxFreeFingers) { s.FbxFreeFingers = freeFingers; Settings.Save(); }
            if (Ui.Button("Unload (back to VRoid poses)", 220)) p.Unload();
        }

        // ------------------------------------------------------------------ setup / explorer

        private string _explorePath = "";
        private List<Explorer.Row> _rows;
        private string _rowsError;
        private string _keyword = "Face";
        private List<string> _candidates;
        private string _setupStatus;
        private bool _recordingKey;
        private string _shapeStatus;

        private void DrawSetup()
        {
            var m = Mapping.Current;
            Header("Diagnostics");
            Ui.BeginRow(0);
            DiagnosticsButton();
            var show = Ui.Toggle(Settings.Current.ShowDiagnosticsBanner, "Show at the top of every tab");
            if (show != Settings.Current.ShowDiagnosticsBanner) { Settings.Current.ShowDiagnosticsBanner = show; Settings.Save(); }
            Ui.EndRow();
            Status(_diagStatus);

            Header("Upload check");
            Text("If an export or a VRoid Hub upload fails, the diagnostics now say what happened: every step VRoid took, what the plugin changed, the file VRoid sent (checked, and included in the ZIP) and VRoid Hub's reply. Try the upload, then press Save diagnostics.");
            var pass = Ui.Toggle(Settings.Current.ExportPassThrough, "Leave exports and uploads untouched (test: does it work without the plugin's changes?)");
            if (pass != Settings.Current.ExportPassThrough) { Settings.Current.ExportPassThrough = pass; Settings.Save(); }
            if (Settings.Current.ExportPassThrough) Hint("    ON: exports and uploads get no body shape, physics, collisions or material changes from the plugin. Turn it off again afterwards.");
            Hint("    Last uploaded file: " + UploadCheck.LastFileReport.Split('\n')[0]);

            Header("Clothing shape keys");
            Text("VRoid's clothing has shape keys (sleeve length, skirt flare and so on), but VRoid merges the clothing when it exports and keeps only the shape they're set to.");
            Ui.BeginRow(0);
            if (Ui.Button("Scan clothing shape keys", 200))
            {
                try { var p = Features.ShapeKeys.Scan(); _shapeStatus = p != null ? "Saved: " + p : Features.ShapeKeys.ScanInfo; }
                catch (Exception e) { _shapeStatus = "Scan failed: " + e.Message; Plugin.Logger.LogError("Shape key scan: " + e); }
            }
            Ui.EndRow();
            Hint("    Writes every clothing mesh's shape keys (names, current values, and each vertex's offset and position) to a JSON file, so other tools can add them to an exported .vrm by matching vertex positions.");
            if (!string.IsNullOrEmpty(_shapeStatus)) Status(_shapeStatus);
            var keep = Ui.Toggle(Settings.Current.ExportClothingShapeKeys, "Keep clothing shape keys in exports and uploads");
            if (keep != Settings.Current.ExportClothingShapeKeys) { Settings.Current.ExportClothingShapeKeys = keep; Settings.Save(); }
            if (Settings.Current.ExportClothingShapeKeys)
            {
                Hint("    The exported .vrm gets the clothing's shape keys as blend shapes. At 0 the model looks as you exported it; turning a key up moves the clothing from there. Keys whose name is used by more than one clothing item get the item's mesh name in front.");
                Hint("    Last export: " + Features.ShapeKeys.ExportInfo);
            }

            Header("Shortcut");
            Ui.BeginRow(_recordingKey ? 0 : 146);
            Ui.Label("Open/close: " + (_recordingKey ? "press the new keys... (Esc cancels)" : Settings.Current.ToggleKey), Ui.Wrap);
            if (!_recordingKey && Ui.Button("Change...", 80)) _recordingKey = true;
            if (!_recordingKey && Ui.Button("Default", 60)) { Settings.Current.ToggleKey = Hotkey.Default; Settings.Save(); }
            Ui.EndRow();

            Text("Body sliders, anchors and FBX poses work on their own. Face sets and hair merging edit VRoid's internal data, whose names differ between VRoid versions; they are set here (saved in mapping.json).");

            Header("Connections");
            MappingRow("Face data", "map.face", ref m.FaceData);
            MappingRow("Face refresh (optional)", "map.faceRefresh", ref m.FaceRefresh);
            MappingRow("Hair group list", "map.hair", ref m.HairGroupList);
            MappingRow("Hair refresh (optional)", "map.hairRefresh", ref m.HairRefresh);
            Ui.BeginRow(0);
            if (Ui.Button("Save mapping", 120)) { Mapping.Save(); _setupStatus = "Saved " + Mapping.FilePath; }
            if (Ui.Button("Reload from file", 130)) { Mapping.Load(); _setupStatus = "Reloaded."; }
            Ui.EndRow();
            Status(_setupStatus);

            Header("Find VRoid's data");
            if (Ui.Button("Write type dump (for sharing / bug reports)", 300)) _setupStatus = Explorer.DumpTypes();
            Ui.BeginRow(53);
            Ui.Label("Search:", Ui.Wrap, 60);
            _keyword = Ui.TextField("keyword", _keyword);
            if (Ui.Button("Find", 50)) _candidates = Explorer.FindCandidates(_keyword);
            Ui.EndRow();
            if (_candidates != null)
            {
                if (_candidates.Count == 0) Hint("Nothing found.");
                foreach (var c in _candidates.Take(60))
                {
                    Ui.BeginRow(68);
                    Ui.Label(c, Ui.Small);
                    if (Ui.Button("Explore", 65)) Navigate(c);
                    Ui.EndRow();
                }
            }

            Header("Explorer");
            Ui.BeginRow(80);
            _explorePath = Ui.TextField("explore", _explorePath);
            if (Ui.Button("Go", 36)) Navigate(_explorePath);
            if (Ui.Button("Up", 36)) Navigate(Up(_explorePath));
            Ui.EndRow();
            Ui.BeginRow(0);
            if (Ui.Button("Use as Face data", 150)) { m.FaceData = _explorePath; Mapping.Save(); _setupStatus = "Face data set."; }
            if (Ui.Button("Use as Hair group list", 170)) { m.HairGroupList = _explorePath; Mapping.Save(); _setupStatus = "Hair group list set."; }
            Ui.EndRow();
            if (_rowsError != null) Hint(_rowsError);
            if (_rows != null)
            {
                foreach (var r in _rows)
                {
                    Ui.BeginRow(r.Expandable ? 30 : 0);
                    Ui.Label($"{r.Name} : {r.Type} = {r.Value}", Ui.Small);
                    if (r.Expandable && Ui.Button(">", 28))
                        Navigate(r.Name.StartsWith("[") ? _explorePath + r.Name : (_explorePath.Contains("::") ? _explorePath + "." + r.Name : _explorePath + "::" + r.Name));
                    Ui.EndRow();
                }
            }
        }

        private static void MappingRow(string label, string id, ref string value)
        {
            Ui.BeginRow(0);
            Ui.Label(label, Ui.Wrap, 160);
            value = Ui.TextField(id, value ?? "");
            Ui.EndRow();
            if (!string.IsNullOrWhiteSpace(value))
            {
                var o = ReflectionPath.Resolve(value, out var err);
                Hint(o != null ? "    OK: found " + o.GetType().Name + (ListAccess.IsList(o) ? $" ({ListAccess.Count(o)} items)" : "")
                               : value.TrimEnd().EndsWith("()") ? "    (method, runs when used)" : "    Not found: " + err);
            }
        }

        private void Navigate(string path)
        {
            _explorePath = path ?? "";
            var o = ReflectionPath.Resolve(_explorePath, out var err);
            _rowsError = o == null ? err : $"{o.GetType().FullName}";
            _rows = o != null ? Explorer.Describe(o) : null;
        }

        private static string Up(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.EndsWith("]")) { var b = path.LastIndexOf('['); if (b > 0) return path.Substring(0, b); }
            var sep = path.IndexOf("::", StringComparison.Ordinal);
            var dot = path.LastIndexOf('.');
            if (sep >= 0 && dot > sep) return path.Substring(0, dot);
            if (sep >= 0) return path.Substring(0, sep);
            return path;
        }

        // ------------------------------------------------------------------ bone picker

        private Action<Transform> _picker;
        private string _pickerTitle;
        private string _boneFilter = "";
        private bool _humanoidOnly = true;

        private void OpenPicker(string title, Action<Transform> onPick)
        {
            _picker = onPick; _pickerTitle = title; _scroll = 0;
        }

        private void DrawBonePicker()
        {
            Ui.Label(_pickerTitle, Ui.Bold);
            if (Ui.Button("Cancel", 80)) { _picker = null; return; }
            Ui.BeginRow(0);
            Ui.Label("Filter:", Ui.Wrap, 50);
            _boneFilter = Ui.TextField("boneFilter", _boneFilter);
            Ui.EndRow();
            _humanoidOnly = Ui.Toggle(_humanoidOnly, "Main skeleton bones only");

            var bones = Avatar.AllBones.Where(b => b != null);
            if (_humanoidOnly) bones = bones.Where(Avatar.IsHumanoid);
            foreach (var b in bones)
            {
                var human = Avatar.HumanName(b);
                var label = human != null ? $"{human}  ({b.name})" : Avatar.Path(b);
                if (_boneFilter.Length > 0 && label.IndexOf(_boneFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (Ui.Button(label))
                {
                    var pick = _picker; _picker = null;
                    pick(b);
                    return;
                }
            }
        }
    }
}
