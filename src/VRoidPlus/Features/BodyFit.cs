using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace VRoidPlus
{
    /// <summary>A rotation/scale + translation (columns X, Y, Z and T), independent of Unity and glTF conventions.</summary>
    internal struct Affine
    {
        public Vector3 X, Y, Z, T;

        public Vector3 Point(Vector3 p) => X * p.X + Y * p.Y + Z * p.Z + T;
        public Vector3 Dir(Vector3 d) => X * d.X + Y * d.Y + Z * d.Z;

        public Affine Inverse()
        {
            float a00 = X.X, a01 = Y.X, a02 = Z.X, a10 = X.Y, a11 = Y.Y, a12 = Z.Y, a20 = X.Z, a21 = Y.Z, a22 = Z.Z;
            float det = a00 * (a11 * a22 - a12 * a21) - a01 * (a10 * a22 - a12 * a20) + a02 * (a10 * a21 - a11 * a20);
            if (Math.Abs(det) < 1e-12f) return Identity;
            var r = new Affine
            {
                X = new Vector3(a11 * a22 - a12 * a21, a12 * a20 - a10 * a22, a10 * a21 - a11 * a20) / det,
                Y = new Vector3(a02 * a21 - a01 * a22, a00 * a22 - a02 * a20, a01 * a20 - a00 * a21) / det,
                Z = new Vector3(a01 * a12 - a02 * a11, a02 * a10 - a00 * a12, a00 * a11 - a01 * a10) / det,
            };
            r.T = -r.Dir(T);
            return r;
        }

        public static Affine operator *(Affine a, Affine b) => new Affine { X = a.Dir(b.X), Y = a.Dir(b.Y), Z = a.Dir(b.Z), T = a.Point(b.T) };

        public static readonly Affine Identity = new Affine { X = Vector3.UnitX, Y = Vector3.UnitY, Z = Vector3.UnitZ };

        /// <summary>From a column-major 4x4 (glTF's order).</summary>
        public static Affine FromColumnMajor(IReadOnlyList<float> m, int o = 0) => new Affine
        {
            X = new Vector3(m[o + 0], m[o + 1], m[o + 2]),
            Y = new Vector3(m[o + 4], m[o + 5], m[o + 6]),
            Z = new Vector3(m[o + 8], m[o + 9], m[o + 10]),
            T = new Vector3(m[o + 12], m[o + 13], m[o + 14]),
        };

        public static Affine FromTRS(Vector3 t, Quaternion q, Vector3 s)
        {
            var x = Vector3.Transform(Vector3.UnitX, q) * s.X;
            var y = Vector3.Transform(Vector3.UnitY, q) * s.Y;
            var z = Vector3.Transform(Vector3.UnitZ, q) * s.Z;
            return new Affine { X = x, Y = y, Z = z, T = t };
        }
    }

    /// <summary>
    /// Fits collision spheres to a body mesh. Everything happens in the mesh's own space, and each sphere comes
    /// out relative to its bone's own frame - so it is right however the bones are turned (VRoid's exported
    /// skeletons are not axis-aligned, and the editor and the export use different arm poses).
    /// Each sphere is centred in the body's cross-section and sized to the nearest point of the body's surface,
    /// so it never sticks out of the skin.
    /// </summary>
    internal static class BodyFit
    {
        public struct Result { public string Bone; public Vector3 Local; public float Radius; }

        /// <summary>Segments fitted (VRM humanoid names): bone, the bone it points at, torso (wide cross-sections).</summary>
        public static readonly (string A, string B, bool Torso)[] Segments =
        {
            ("hips", "spine", true), ("spine", "chest", true), ("chest", "upperChest", true), ("upperChest", "neck", true), ("neck", "head", false),
            ("leftUpperLeg", "leftLowerLeg", false), ("rightUpperLeg", "rightLowerLeg", false),
            ("leftLowerLeg", "leftFoot", false), ("rightLowerLeg", "rightFoot", false),
            ("leftUpperArm", "leftLowerArm", false), ("rightUpperArm", "rightLowerArm", false),
            ("leftLowerArm", "leftHand", false), ("rightLowerArm", "rightHand", false),
        };

        /// <param name="verts">Body vertices in mesh space (all of them: the surface spheres must stay inside).</param>
        /// <param name="owner">Per vertex, the humanoid bone that mainly moves it (null: not used for centring, e.g. bust).</param>
        /// <param name="frames">Humanoid bone -> its rest frame in mesh space.</param>
        public static List<Result> Fit(Vector3[] verts, string[] owner, IReadOnlyDictionary<string, Affine> frames, int detail, float fitScale, out string info)
        {
            var res = new List<Result>();
            detail = Math.Clamp(detail, 0, 2);
            var byBone = new Dictionary<string, List<int>>();
            for (int i = 0; i < verts.Length; i++)
            {
                var o = owner[i];
                if (o == null) continue;
                if (!byBone.TryGetValue(o, out var l)) byBone[o] = l = new List<int>();
                l.Add(i);
            }
            // Whichever way the model faces, "side to side" is the line between the legs.
            var side = frames.TryGetValue("leftUpperLeg", out var lf) && frames.TryGetValue("rightUpperLeg", out var rf) ? lf.T - rf.T : Vector3.UnitX;
            if (side.LengthSquared() < 1e-8f) side = Vector3.UnitX;
            side = Vector3.Normalize(side);

            // A coarse grid over the surface for the nearest-point search.
            var grid = new Grid(verts, 0.03f);
            foreach (var (A, B, torso) in Segments)
            {
                if (!byBone.TryGetValue(A, out var idx) || !frames.TryGetValue(A, out var fa) || !frames.TryGetValue(B, out var fb)) continue;
                var spheres = FitSegment(verts, idx, fa.T, fb.T, torso, side, detail, grid);
                // Torso slices that only caught part of the body (the bust's vertices belong to its own bones)
                // give small spheres stuck to one side; the big ones around them already cover that.
                if (torso && spheres.Count > 0)
                {
                    float big = spheres.Max(x => x.r);
                    spheres = spheres.Where(x => x.r >= 0.45f * big).ToList();
                }
                var inv = fa.Inverse();
                foreach (var (c, r) in spheres)
                    res.Add(new Result { Bone = A, Local = inv.Point(c), Radius = r * fitScale });
            }
            info = $"{res.Count} spheres on {res.Select(r => r.Bone).Distinct().Count()} bones";
            return res;
        }

        private static float Pct(List<float> sorted, float p) => sorted[Math.Clamp((int)(p * (sorted.Count - 1)), 0, sorted.Count - 1)];

        private static List<(Vector3 c, float r)> FitSegment(Vector3[] verts, List<int> idx, Vector3 a, Vector3 b, bool torso, Vector3 side, int detail, Grid grid)
        {
            var outList = new List<(Vector3, float)>();
            var axis = b - a;
            float L = axis.Length();
            if (L < 1e-4f) return outList;
            var d = axis / L;
            var u = side - d * Vector3.Dot(side, d);
            if (u.LengthSquared() < 0.1f) { var f = Vector3.Cross(d, side); u = f - d * Vector3.Dot(f, d); }
            u = Vector3.Normalize(u);
            var v = Vector3.Cross(d, u);
            float lo = torso ? -0.6f * L : 0f, hi = L;

            var sel = new List<(float t, float x, float y)>(idx.Count);
            foreach (var i in idx)
            {
                var q = verts[i] - a;
                float t = Vector3.Dot(q, d);
                if (t < lo || t > hi) continue;
                sel.Add((t, Vector3.Dot(q, u), Vector3.Dot(q, v)));
            }
            if (sel.Count < 20) return outList;
            var ts = sel.Select(s => s.t).OrderBy(x => x).ToList();
            float tmin = Pct(ts, 0.02f), tmax = Pct(ts, 0.98f);
            var radial = sel.Select(s => (float)Math.Sqrt(s.x * s.x + s.y * s.y)).OrderBy(x => x).ToList();
            float r0 = Math.Max(Pct(radial, 0.3f), 0.01f);
            float spacing = r0 * new[] { 1.5f, 1.0f, 0.7f }[detail];
            int cap = torso ? new[] { 2, 3, 5 }[detail] : new[] { 3, 5, 8 }[detail];
            int n = Math.Clamp((int)Math.Ceiling((tmax - tmin) / Math.Max(spacing, 0.005f)), 1, cap);
            float step = (tmax - tmin) / n;

            for (int k = 0; k < n; k++)
            {
                float tc = tmin + (k + 0.5f) * step;
                float win = Math.Max(step * 0.5f, 0.008f);
                var pts = sel.Where(s => Math.Abs(s.t - tc) <= win).ToList();
                if (pts.Count < 12) continue;
                var xs = pts.Select(p => p.x).OrderBy(x => x).ToList();
                var ys = pts.Select(p => p.y).OrderBy(x => x).ToList();
                float x0 = Pct(xs, 0.04f), x1 = Pct(xs, 0.96f), y0 = Pct(ys, 0.04f), y1 = Pct(ys, 0.96f);
                float w = (x1 - x0) / 2, h = (y1 - y0) / 2;
                float major = Math.Max(w, h), minor = Math.Min(w, h);
                if (minor < 0.006f) continue;
                var centres = new List<(float x, float y)>();
                if (torso && major > 1.3f * minor)
                {
                    // Wide cross-section (hips, waist, chest): spheres side by side, each centred between the
                    // front and the back of the body where it sits (so the back's and the belly's curves are followed).
                    bool alongX = w >= h;
                    float from = (alongX ? x0 : y0) + minor, to = (alongX ? x1 : y1) - minor;
                    int m = Math.Clamp((int)Math.Ceiling((to - from) / (minor * 0.9f)) + 1, 2, new[] { 2, 3, 5 }[detail]);
                    float band = Math.Max((to - from) / (2 * (m - 1)), minor * 0.4f);
                    for (int j = 0; j < m; j++)
                    {
                        float s = from + (to - from) * j / (m - 1);
                        var other = pts.Where(p => Math.Abs((alongX ? p.x : p.y) - s) <= band).Select(p => alongX ? p.y : p.x).OrderBy(x => x).ToList();
                        if (other.Count < 6) continue;
                        float mid = (Pct(other, 0.04f) + Pct(other, 0.96f)) / 2;
                        centres.Add(alongX ? (s, mid) : (mid, s));
                    }
                }
                else centres.Add(((x0 + x1) / 2, (y0 + y1) / 2));

                foreach (var (cx, cy) in centres)
                {
                    var c = a + d * tc + u * cx + v * cy;
                    // As big as fits inside the body: up to the nearest surface points (the 3rd nearest, so a
                    // stray vertex doesn't shrink it).
                    float r = grid.KthNearest(c, 3, major + 0.05f);
                    if (r < 0.006f) continue;
                    outList.Add((c, r));
                }
            }
            return outList;
        }

        /// <summary>Uniform grid over points, for "k-th nearest point" queries.</summary>
        private sealed class Grid
        {
            private readonly Vector3[] _p;
            private readonly float _cell;
            private readonly Dictionary<(int, int, int), List<int>> _cells = new();

            public Grid(Vector3[] p, float cell)
            {
                _p = p; _cell = cell;
                for (int i = 0; i < p.Length; i++)
                {
                    var k = Key(p[i]);
                    if (!_cells.TryGetValue(k, out var l)) _cells[k] = l = new List<int>();
                    l.Add(i);
                }
            }

            private (int, int, int) Key(Vector3 v) => ((int)Math.Floor(v.X / _cell), (int)Math.Floor(v.Y / _cell), (int)Math.Floor(v.Z / _cell));

            public float KthNearest(Vector3 c, int k, float maxR)
            {
                var best = new List<float>();
                int reach = (int)Math.Ceiling(maxR / _cell);
                var (cx, cy, cz) = Key(c);
                for (int ring = 0; ring <= reach; ring++)
                {
                    for (int x = cx - ring; x <= cx + ring; x++)
                    for (int y = cy - ring; y <= cy + ring; y++)
                    for (int z = cz - ring; z <= cz + ring; z++)
                    {
                        if (Math.Max(Math.Abs(x - cx), Math.Max(Math.Abs(y - cy), Math.Abs(z - cz))) != ring) continue;
                        if (!_cells.TryGetValue((x, y, z), out var l)) continue;
                        foreach (var i in l) best.Add(Vector3.Distance(_p[i], c));
                    }
                    // Everything within ring * cell has been seen once this ring is done.
                    if (best.Count >= k)
                    {
                        best.Sort();
                        if (best[k - 1] <= ring * _cell) return best[k - 1];
                    }
                }
                if (best.Count < k) return maxR;
                best.Sort();
                return best[k - 1];
            }
        }
    }
}
