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

        /// <summary>0.5 .. 2 (1 = default), separately for the butt and the thighs.</summary>
        public float ButtAmount => Get("phys.jiggle.butt.amount");
        public float ThighAmount => Get("phys.jiggle.thigh.amount");
        public void SetButtAmount(float v) => SetAmount("phys.jiggle.butt.amount", v);
        public void SetThighAmount(float v) => SetAmount("phys.jiggle.thigh.amount", v);
        private static float Get(string key) => File.Values.TryGetValue(key, out var v) ? Math.Clamp(v, 0.5f, 2f) : 1f;
        private static void SetAmount(string key, float v)
        {
            v = Math.Clamp(v, 0.5f, 2f);
            if (Math.Abs(v - 1f) < 0.01f) File.Values.Remove(key); else File.Values[key] = v;
        }

        public void Reset() { foreach (var k in File.Values.Keys.Where(k => k.StartsWith("phys.jiggle.", StringComparison.Ordinal)).ToList()) File.Values.Remove(k); }

        /// <summary>What's wanted now (null = off); the bones are rebuilt when this changes.</summary>
        public string Signature => AnyOn ? $"jiggle4|{(Butt ? 1 : 0)}|{(Thighs ? 1 : 0)}|{ButtAmount:F2}|{ThighAmount:F2}" : null;

        private static float T(float amount) => (amount - 0.5f) / 1.5f;   // 0 at 50%, 1 at 200%

        // Butt: a swinging spring (VRM 0.x terms), stiff and damped, no gravity. 50% is the old 200% (0.1.39).
        // The bone reaches from a pivot far in front of the buttock (ButtReach) instead of 6 cm; a spring's pull
        // back is in world distance, so it's scaled up by the length to feel the same as before.
        public const float ButtReach = 0.2f;
        public float ButtStiffness => (0.5f - 0.3f * T(ButtAmount)) * (ButtReach / 0.06f);
        public float ButtDrag => 0.45f - 0.15f * T(ButtAmount);
        /// <summary>Most skin a butt bone takes from the body's own bones.</summary>
        public float ButtWeight => 0.9f + 0.05f * T(ButtAmount);

        // Thighs: twist only. A hidden spring "driver" sticks out sideways from the thigh; the thigh's jiggle
        // bone copies only its turn around the thigh's own axis (times TwistGain), never more than MaxTwist.
        public float ThighStiffness => 1.4f - 0.9f * T(ThighAmount);
        public float ThighDrag => 0.7f - 0.3f * T(ThighAmount);
        public float TwistGain => 0.4f + 0.6f * T(ThighAmount);
        public const float MaxTwist = 10f;
        public const float ThighWeight = 0.9f;

        public const float HitRadius = 0.01f;

        /// <summary>First bone of each butt jiggle chain made this session (the export hook registers them as springs).</summary>
        public readonly HashSet<string> Roots = new();
        /// <summary>The butt bones' spring drivers (on the thighs) and bone -> driver (VRM 1.0 rotation constraints).</summary>
        public readonly HashSet<string> ButtDrivers = new();
        public readonly Dictionary<string, string> ButtLinks = new();
        /// <summary>The thighs' spring drivers (registered as springs in exports).</summary>
        public readonly HashSet<string> Drivers = new();
        /// <summary>Thigh twist bone name -> its driver's name (exported as VRM 1.0 roll constraints).</summary>
        public readonly Dictionary<string, string> Twists = new();

        public string Status = "off";
    }
}
