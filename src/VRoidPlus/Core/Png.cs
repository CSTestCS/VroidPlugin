using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace VRoidPlus
{
    /// <summary>
    /// Minimal PNG reader/writer (pure .NET): 8/16-bit grey, grey+alpha, RGB, RGBA and 8-bit palette images,
    /// not interlaced. Pixels are RGBA bytes, top row first.
    /// </summary>
    internal sealed class Png
    {
        public int Width, Height;
        public byte[] Rgba;

        public Png(int w, int h) { Width = w; Height = h; Rgba = new byte[w * h * 4]; }

        private static readonly byte[] Sig = { 137, 80, 78, 71, 13, 10, 26, 10 };

        public static bool IsPng(byte[] b) => b != null && b.Length > 8 && b[0] == 137 && b[1] == 80 && b[2] == 78 && b[3] == 71;

        public static Png Decode(byte[] data)
        {
            if (!IsPng(data)) throw new InvalidDataException("not a PNG file");
            int pos = 8, w = 0, h = 0, depth = 0, ctype = 0, interlace = 0;
            byte[] palette = null, trns = null;
            using var idat = new MemoryStream();
            while (pos + 8 <= data.Length)
            {
                int len = (data[pos] << 24) | (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3];
                var type = Encoding.ASCII.GetString(data, pos + 4, 4);
                int at = pos + 8;
                if (len < 0 || at + len > data.Length) break;
                switch (type)
                {
                    case "IHDR":
                        w = BE(data, at); h = BE(data, at + 4); depth = data[at + 8]; ctype = data[at + 9]; interlace = data[at + 12];
                        break;
                    case "PLTE": palette = new byte[len]; Array.Copy(data, at, palette, 0, len); break;
                    case "tRNS": trns = new byte[len]; Array.Copy(data, at, trns, 0, len); break;
                    case "IDAT": idat.Write(data, at, len); break;
                }
                if (type == "IEND") break;
                pos = at + len + 4;
            }
            if (w <= 0 || h <= 0) throw new InvalidDataException("PNG has no size");
            if (interlace != 0) throw new InvalidDataException("interlaced PNGs aren't supported - save it without interlacing");
            int channels = ctype switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new InvalidDataException("unsupported PNG colour type") };
            if (ctype == 3 ? depth != 8 : depth != 8 && depth != 16) throw new InvalidDataException($"unsupported PNG bit depth {depth}");
            int bpp = channels * depth / 8;
            int stride = w * bpp;
            var raw = new byte[(stride + 1) * h];
            idat.Position = 0;
            using (var z = new ZLibStream(idat, CompressionMode.Decompress))
            {
                int read = 0, n;
                while (read < raw.Length && (n = z.Read(raw, read, raw.Length - read)) > 0) read += n;
            }
            var img = new Png(w, h);
            var prev = new byte[stride];
            var cur = new byte[stride];
            for (int y = 0; y < h; y++)
            {
                int f = raw[y * (stride + 1)];
                Array.Copy(raw, y * (stride + 1) + 1, cur, 0, stride);
                for (int x = 0; x < stride; x++)
                {
                    int a = x >= bpp ? cur[x - bpp] : 0, b = prev[x], c = x >= bpp ? prev[x - bpp] : 0;
                    int v = f switch
                    {
                        1 => cur[x] + a,
                        2 => cur[x] + b,
                        3 => cur[x] + ((a + b) >> 1),
                        4 => cur[x] + Paeth(a, b, c),
                        _ => cur[x],
                    };
                    cur[x] = (byte)v;
                }
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    byte S(int ch) => depth == 16 ? cur[x * bpp + ch * 2] : cur[x * bpp + ch];
                    switch (ctype)
                    {
                        case 0: img.Rgba[o] = img.Rgba[o + 1] = img.Rgba[o + 2] = S(0); img.Rgba[o + 3] = 255; break;
                        case 4: img.Rgba[o] = img.Rgba[o + 1] = img.Rgba[o + 2] = S(0); img.Rgba[o + 3] = S(1); break;
                        case 2: img.Rgba[o] = S(0); img.Rgba[o + 1] = S(1); img.Rgba[o + 2] = S(2); img.Rgba[o + 3] = 255; break;
                        case 6: img.Rgba[o] = S(0); img.Rgba[o + 1] = S(1); img.Rgba[o + 2] = S(2); img.Rgba[o + 3] = S(3); break;
                        case 3:
                            int i = cur[x];
                            if (palette != null && i * 3 + 2 < palette.Length) { img.Rgba[o] = palette[i * 3]; img.Rgba[o + 1] = palette[i * 3 + 1]; img.Rgba[o + 2] = palette[i * 3 + 2]; }
                            img.Rgba[o + 3] = trns != null && i < trns.Length ? trns[i] : (byte)255;
                            break;
                    }
                }
                (prev, cur) = (cur, prev);
            }
            return img;
        }

        public byte[] Encode()
        {
            using var ms = new MemoryStream();
            ms.Write(Sig, 0, Sig.Length);
            var hdr = new byte[13];
            WBE(hdr, 0, Width); WBE(hdr, 4, Height); hdr[8] = 8; hdr[9] = 6;
            Chunk(ms, "IHDR", hdr);
            int stride = Width * 4;
            var raw = new byte[(stride + 1) * Height];
            for (int y = 0; y < Height; y++)
            {
                // "Up" filter: compresses texture-like images well and is cheap.
                raw[y * (stride + 1)] = 2;
                for (int x = 0; x < stride; x++)
                {
                    int v = Rgba[y * stride + x] - (y > 0 ? Rgba[(y - 1) * stride + x] : 0);
                    raw[y * (stride + 1) + 1 + x] = (byte)v;
                }
            }
            using (var comp = new MemoryStream())
            {
                using (var z = new ZLibStream(comp, CompressionLevel.Optimal, true)) z.Write(raw, 0, raw.Length);
                Chunk(ms, "IDAT", comp.ToArray());
            }
            Chunk(ms, "IEND", Array.Empty<byte>());
            return ms.ToArray();
        }

        /// <summary>This image's value at (u, v) in 0..1 texture space (v = 0 at the bottom, as in UVs), bilinear.</summary>
        public void Sample(float u, float v, out float r, out float g, out float b, out float a)
        {
            float fx = u * Width - 0.5f, fy = (1f - v) * Height - 0.5f;
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            float tx = fx - x0, ty = fy - y0;
            r = g = b = a = 0;
            for (int j = 0; j < 2; j++)
                for (int i = 0; i < 2; i++)
                {
                    float wt = (i == 0 ? 1 - tx : tx) * (j == 0 ? 1 - ty : ty);
                    int x = Math.Clamp(x0 + i, 0, Width - 1), y = Math.Clamp(y0 + j, 0, Height - 1);
                    int o = (y * Width + x) * 4;
                    r += Rgba[o] * wt; g += Rgba[o + 1] * wt; b += Rgba[o + 2] * wt; a += Rgba[o + 3] * wt;
                }
            r /= 255f; g /= 255f; b /= 255f; a /= 255f;
        }

        /// <summary>A mask's strength at a pixel of another image's size: brightness times alpha (white = full).</summary>
        public float MaskAt(int x, int y, int w, int h)
        {
            Sample((x + 0.5f) / w, 1f - (y + 0.5f) / h, out var r, out var g, out var b, out var a);
            return Math.Clamp((0.2126f * r + 0.7152f * g + 0.0722f * b) * a, 0f, 1f);
        }

        private static int Paeth(int a, int b, int c)
        {
            int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        private static int BE(byte[] d, int i) => (d[i] << 24) | (d[i + 1] << 16) | (d[i + 2] << 8) | d[i + 3];
        private static void WBE(byte[] d, int i, int v) { d[i] = (byte)(v >> 24); d[i + 1] = (byte)(v >> 16); d[i + 2] = (byte)(v >> 8); d[i + 3] = (byte)v; }

        private static void Chunk(Stream s, string type, byte[] body)
        {
            var len = new byte[4]; WBE(len, 0, body.Length); s.Write(len, 0, 4);
            var t = Encoding.ASCII.GetBytes(type);
            s.Write(t, 0, 4); s.Write(body, 0, body.Length);
            uint crc = Crc(Crc(0xFFFFFFFFu, t), body) ^ 0xFFFFFFFFu;
            var c = new byte[4]; WBE(c, 0, (int)crc); s.Write(c, 0, 4);
        }

        private static uint[] _table;
        private static uint Crc(uint crc, byte[] buf)
        {
            if (_table == null)
            {
                var t = new uint[256];
                for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[n] = c; }
                _table = t;
            }
            foreach (var x in buf) crc = _table[(crc ^ x) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        /// <summary>
        /// A "metal" matcap (the colour a surface facing each direction reflects): bright sky above, a dark band at
        /// the horizon, a dim floor below, a sharp highlight up-left and a bright rim - added on top of the material.
        /// </summary>
        public static Png MetalMatcap(int size = 256)
        {
            var img = new Png(size, size);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float nx = (x + 0.5f) / size * 2 - 1, ny = 1 - (y + 0.5f) / size * 2;
                    float r2 = nx * nx + ny * ny;
                    float v = 0;
                    if (r2 <= 1)
                    {
                        float nz = (float)Math.Sqrt(1 - r2);
                        float sky = Smooth(-0.15f, 0.85f, ny) * 0.55f;
                        float horizon = (1 - Smooth(0f, 0.25f, Math.Abs(ny + 0.05f))) * 0.12f;
                        float floor = ny < 0 ? 0.12f * (1 - Smooth(-0.9f, -0.1f, ny)) : 0;
                        float lx = -0.45f, ly = 0.6f, lz = 0.66f;
                        float spec = (float)Math.Pow(Math.Max(0, nx * lx + ny * ly + nz * lz), 60) * 0.9f;
                        float rim = (float)Math.Pow(1 - nz, 3) * 0.35f;
                        v = Math.Clamp(sky - horizon + floor + spec + rim, 0f, 1f);
                    }
                    int o = (y * size + x) * 4;
                    img.Rgba[o] = img.Rgba[o + 1] = img.Rgba[o + 2] = (byte)(v * 255);
                    img.Rgba[o + 3] = 255;
                }
            return img;
        }

        private static float Smooth(float a, float b, float x) { var t = Math.Clamp((x - a) / (b - a), 0f, 1f); return t * t * (3 - 2 * t); }
    }
}
