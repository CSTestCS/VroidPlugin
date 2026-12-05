using System;
using System.Collections.Generic;
using System.Linq;

namespace VRoidPlus
{
    /// <summary>
    /// Butt and thigh jiggle: a small physics bone in each buttock and each thigh, holding a share of the
    /// surrounding skin, driven by a very stiff, heavily damped spring - only the slightest reaction to movement.
    /// Off until turned on; settings belong to the .vroid file. The bones are added by ClothPhysics (same
    /// lifecycle as the clothing chains: photo mode and exports) and are never given body collisions.
    /// </summary>
    internal class Jiggle
    {
        private static ModelFile File => ModelFile.Current;

        public bool Butt => File.Values.ContainsKey("phys.jiggle.butt");
        public bool Thighs => File.Values.ContainsKey("phys.jiggle.thigh");
        public bool AnyOn => Butt || Thighs;

        public void SetButt(bool on) => Set("phys.jiggle.butt", on);
        public void SetThighs(bool on) => Set("phys.jiggle.thigh", on);
        private static void Set(string key, bool on) { if (on) File.Values[key] = 1f; else File.Values.Remove(key); }

        /// <summary>0.5 .. 2 (1 = default).</summary>
        public float Amount => File.Values.TryGetValue("phys.jiggle.amount", out var v) ? Math.Clamp(v, 0.5f, 2f) : 1f;
        public void SetAmount(float v)
        {
            v = Math.Clamp(v, 0.5f, 2f);
            if (Math.Abs(v - 1f) < 0.01f) File.Values.Remove("phys.jiggle.amount"); else File.Values["phys.jiggle.amount"] = v;
        }

        public void Reset() { foreach (var k in File.Values.Keys.Where(k => k.StartsWith("phys.jiggle.", StringComparison.Ordinal)).ToList()) File.Values.Remove(k); }

        /// <summary>What's wanted now (null = off); the bones are rebuilt when this changes.</summary>
        public string Signature => AnyOn ? $"jiggle|{(Butt ? 1 : 0)}|{(Thighs ? 1 : 0)}|{Amount:F2}" : null;

        // Spring settings (VRM 0.x terms): stiff and damped, no gravity. 50% is where 200% used to be (0.1.38).
        private float T => (Amount - 0.5f) / 1.5f;   // 0 at 50%, 1 at 200%
        public float Stiffness => 1.6f - 1.1f * T;
        public float Drag => 0.75f - 0.3f * T;
        public const float HitRadius = 0.01f;
        /// <summary>Most skin a jiggle bone takes from the body's own bones.</summary>
        public float ButtWeight => 0.55f + 0.35f * T;
        public float ThighWeight => 0.4f + 0.35f * T;

        /// <summary>First bone of each jiggle chain made this session (the export hook registers them as springs).</summary>
        public readonly HashSet<string> Roots = new();

        public string Status = "off";
    }
}
