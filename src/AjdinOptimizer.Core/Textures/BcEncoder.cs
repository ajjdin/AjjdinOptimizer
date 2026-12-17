using System;
using System.Threading.Tasks;

namespace AjdinOptimizer.Textures
{
    public enum BcFormat
    {
        BC1,  // DXT1 (opaque or 1-bit alpha)
        BC2,  // DXT3 (explicit 4-bit alpha)
        BC3,  // DXT5 (interpolated alpha)
        BC4,  // ATI1 (single channel, red)
        BC5   // ATI2 (two channels, red+green)
    }

    /// <summary>
    /// Self-contained block compressor for the BC formats GTA V uses.
    /// Colour blocks: principal-axis endpoint fit + least-squares refinement
    /// (same idea as stb_dxt / squish "range fit + refine"), with 3-colour
    /// punch-through mode for DXT1 alpha. Alpha/BC4 blocks: min/max fit with
    /// exhaustive index selection.
    /// Input pixels are BGRA8 (CodeWalker's DDSIO.GetPixels order).
    /// </summary>
    public static class BcEncoder
    {
        public static int BlockSize(BcFormat f) => (f == BcFormat.BC1 || f == BcFormat.BC4) ? 8 : 16;

        public static int CompressedSize(BcFormat f, int w, int h)
        {
            int bw = Math.Max(1, (w + 3) / 4);
            int bh = Math.Max(1, (h + 3) / 4);
            return bw * bh * BlockSize(f);
        }

        /// <summary>Compress a BGRA8 image. Multi-threaded over block rows.</summary>
        public static byte[] Compress(byte[] bgra, int w, int h, BcFormat fmt)
        {
            int bw = Math.Max(1, (w + 3) / 4);
            int bh = Math.Max(1, (h + 3) / 4);
            int bs = BlockSize(fmt);
            var output = new byte[bw * bh * bs];

            Action<int> row = by =>
            {
                var block = new byte[64]; // 16 px RGBA
                for (int bx = 0; bx < bw; bx++)
                {
                    // gather 4x4 block (clamp at edges), convert BGRA->RGBA
                    for (int py = 0; py < 4; py++)
                    {
                        int y = Math.Min(by * 4 + py, h - 1);
                        for (int px = 0; px < 4; px++)
                        {
                            int x = Math.Min(bx * 4 + px, w - 1);
                            int si = (y * w + x) * 4;
                            int di = (py * 4 + px) * 4;
                            block[di + 0] = bgra[si + 2];
                            block[di + 1] = bgra[si + 1];
                            block[di + 2] = bgra[si + 0];
                            block[di + 3] = bgra[si + 3];
                        }
                    }
                    int o = (by * bw + bx) * bs;
                    switch (fmt)
                    {
                        case BcFormat.BC1:
                            EncodeColorBlock(block, output, o, allowPunchThrough: true);
                            break;
                        case BcFormat.BC2:
                            EncodeExplicitAlpha(block, output, o);
                            EncodeColorBlock(block, output, o + 8, allowPunchThrough: false);
                            break;
                        case BcFormat.BC3:
                            EncodeAlphaChannel(block, 3, output, o);
                            EncodeColorBlock(block, output, o + 8, allowPunchThrough: false);
                            break;
                        case BcFormat.BC4:
                            EncodeAlphaChannel(block, 0, output, o);
                            break;
                        case BcFormat.BC5:
                            EncodeAlphaChannel(block, 0, output, o);
                            EncodeAlphaChannel(block, 1, output, o + 8);
                            break;
                    }
                }
            };

            if (bh >= 16) Parallel.For(0, bh, row);
            else for (int by = 0; by < bh; by++) row(by);

            return output;
        }

        // ------------------------------------------------------------------
        // colour block (8 bytes)
        // ------------------------------------------------------------------

        private static ushort To565(float r, float g, float b)
        {
            int ri = (int)Math.Round(Clamp01(r / 255f) * 31f);
            int gi = (int)Math.Round(Clamp01(g / 255f) * 63f);
            int bi = (int)Math.Round(Clamp01(b / 255f) * 31f);
            return (ushort)((ri << 11) | (gi << 5) | bi);
        }

        private static void From565(ushort c, out int r, out int g, out int b)
        {
            int ri = (c >> 11) & 31, gi = (c >> 5) & 63, bi = c & 31;
            r = (ri << 3) | (ri >> 2);
            g = (gi << 2) | (gi >> 4);
            b = (bi << 3) | (bi >> 2);
        }

        private static float Clamp01(float v) => v < 0 ? 0 : (v > 1 ? 1 : v);

        private static void EncodeColorBlock(byte[] px, byte[] dst, int o, bool allowPunchThrough)
        {
            // punch-through alpha: any pixel with alpha < 128 becomes transparent (DXT1 only)
            bool hasTransparent = false;
            if (allowPunchThrough)
            {
                for (int i = 0; i < 16; i++) if (px[i * 4 + 3] < 128) { hasTransparent = true; break; }
            }

            // collect usable pixels
            Span<float> cr = stackalloc float[16];
            Span<float> cg = stackalloc float[16];
            Span<float> cb = stackalloc float[16];
            Span<bool> use = stackalloc bool[16];
            int n = 0;
            float mr = 0, mg = 0, mb = 0;
            for (int i = 0; i < 16; i++)
            {
                bool u = !hasTransparent || px[i * 4 + 3] >= 128;
                use[i] = u;
                cr[i] = px[i * 4 + 0]; cg[i] = px[i * 4 + 1]; cb[i] = px[i * 4 + 2];
                if (u) { mr += cr[i]; mg += cg[i]; mb += cb[i]; n++; }
            }

            if (n == 0)
            {
                // fully transparent block: c0 <= c1 and all indices 3
                WriteColor(dst, o, 0, 0, 0xFFFFFFFFu);
                return;
            }

            mr /= n; mg /= n; mb /= n;

            // covariance
            float xx = 0, xy = 0, xz = 0, yy = 0, yz = 0, zz = 0;
            for (int i = 0; i < 16; i++)
            {
                if (!use[i]) continue;
                float dr = cr[i] - mr, dg = cg[i] - mg, db = cb[i] - mb;
                xx += dr * dr; xy += dr * dg; xz += dr * db;
                yy += dg * dg; yz += dg * db; zz += db * db;
            }

            // principal axis via power iteration
            float ax = 1, ay = 1, az = 1;
            for (int it = 0; it < 8; it++)
            {
                float nx = xx * ax + xy * ay + xz * az;
                float ny = xy * ax + yy * ay + yz * az;
                float nz = xz * ax + yz * ay + zz * az;
                float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                if (len < 1e-6f) { ax = 0.57735f; ay = 0.57735f; az = 0.57735f; break; }
                ax = nx / len; ay = ny / len; az = nz / len;
            }

            // project to find extremes
            float minP = float.MaxValue, maxP = float.MinValue;
            int minI = 0, maxI = 0;
            for (int i = 0; i < 16; i++)
            {
                if (!use[i]) continue;
                float p = (cr[i] - mr) * ax + (cg[i] - mg) * ay + (cb[i] - mb) * az;
                if (p < minP) { minP = p; minI = i; }
                if (p > maxP) { maxP = p; maxI = i; }
            }

            float r0 = cr[maxI], g0 = cg[maxI], b0 = cb[maxI];
            float r1 = cr[minI], g1 = cg[minI], b1 = cb[minI];

            ushort c0 = To565(r0, g0, b0);
            ushort c1 = To565(r1, g1, b1);

            uint bestIdx = 0; ushort bestC0 = c0, bestC1 = c1;
            float bestErr = float.MaxValue;

            // two refinement passes (least squares endpoint fit)
            for (int pass = 0; pass < 3; pass++)
            {
                FitIndices(cr, cg, cb, use, hasTransparent, ref c0, ref c1, out uint idx, out float err);
                if (err < bestErr) { bestErr = err; bestIdx = idx; bestC0 = c0; bestC1 = c1; }
                if (pass == 2 || err <= 0.5f) break;
                if (!Refine(cr, cg, cb, use, idx, hasTransparent, out float nr0, out float ng0, out float nb0, out float nr1, out float ng1, out float nb1)) break;
                c0 = To565(nr0, ng0, nb0);
                c1 = To565(nr1, ng1, nb1);
            }

            WriteColor(dst, o, bestC0, bestC1, bestIdx);
        }

        /// <summary>Orders endpoints for the wanted mode, builds the palette and picks indices.</summary>
        private static void FitIndices(Span<float> cr, Span<float> cg, Span<float> cb, Span<bool> use, bool threeColor,
            ref ushort c0, ref ushort c1, out uint indices, out float error)
        {
            if (threeColor)
            {
                if (c0 > c1) { var t = c0; c0 = c1; c1 = t; }
            }
            else
            {
                if (c0 < c1) { var t = c0; c0 = c1; c1 = t; }
                if (c0 == c1)
                {
                    // solid: use 4-colour mode with all index 0 (c0 > c1 required, so nudge c1 down if possible)
                    if (c1 > 0) c1--; else c0++;
                    if (c0 < c1) { var t = c0; c0 = c1; c1 = t; }
                }
            }

            From565(c0, out int r0, out int g0, out int b0);
            From565(c1, out int r1, out int g1, out int b1);
            Span<int> pr = stackalloc int[4];
            Span<int> pg = stackalloc int[4];
            Span<int> pb = stackalloc int[4];
            pr[0] = r0; pg[0] = g0; pb[0] = b0;
            pr[1] = r1; pg[1] = g1; pb[1] = b1;
            int pcount;
            if (c0 > c1)
            {
                pr[2] = (2 * r0 + r1) / 3; pg[2] = (2 * g0 + g1) / 3; pb[2] = (2 * b0 + b1) / 3;
                pr[3] = (r0 + 2 * r1) / 3; pg[3] = (g0 + 2 * g1) / 3; pb[3] = (b0 + 2 * b1) / 3;
                pcount = 4;
            }
            else
            {
                pr[2] = (r0 + r1) / 2; pg[2] = (g0 + g1) / 2; pb[2] = (b0 + b1) / 2;
                pr[3] = 0; pg[3] = 0; pb[3] = 0;
                pcount = 3; // index 3 = transparent black
            }

            uint idx = 0;
            float err = 0;
            for (int i = 0; i < 16; i++)
            {
                int best = 0;
                if (!use[i])
                {
                    best = 3; // transparent
                }
                else
                {
                    float bd = float.MaxValue;
                    for (int p = 0; p < pcount; p++)
                    {
                        float dr = cr[i] - pr[p], dg = cg[i] - pg[p], db = cb[i] - pb[p];
                        float d = dr * dr * 0.299f + dg * dg * 0.587f + db * db * 0.114f;
                        if (d < bd) { bd = d; best = p; }
                    }
                    err += bd;
                }
                idx |= (uint)best << (i * 2);
            }
            indices = idx;
            error = err;
        }

        /// <summary>Least-squares solve for the two endpoints given fixed indices.</summary>
        private static bool Refine(Span<float> cr, Span<float> cg, Span<float> cb, Span<bool> use, uint indices, bool threeColor,
            out float r0, out float g0, out float b0, out float r1, out float g1, out float b1)
        {
            float a2 = 0, b2 = 0, ab = 0;
            float axr = 0, axg = 0, axb = 0, bxr = 0, bxg = 0, bxb = 0;
            for (int i = 0; i < 16; i++)
            {
                if (!use[i]) continue;
                int s = (int)((indices >> (i * 2)) & 3);
                float alpha; // weight of endpoint 0
                if (!threeColor)
                {
                    switch (s) { case 0: alpha = 1f; break; case 1: alpha = 0f; break; case 2: alpha = 2f / 3f; break; default: alpha = 1f / 3f; break; }
                }
                else
                {
                    switch (s) { case 0: alpha = 1f; break; case 1: alpha = 0f; break; case 2: alpha = 0.5f; break; default: continue; }
                }
                float beta = 1f - alpha;
                a2 += alpha * alpha; b2 += beta * beta; ab += alpha * beta;
                axr += alpha * cr[i]; axg += alpha * cg[i]; axb += alpha * cb[i];
                bxr += beta * cr[i]; bxg += beta * cg[i]; bxb += beta * cb[i];
            }
            float det = a2 * b2 - ab * ab;
            if (MathF.Abs(det) < 1e-6f)
            {
                r0 = g0 = b0 = r1 = g1 = b1 = 0;
                return false;
            }
            float inv = 1f / det;
            r0 = (axr * b2 - bxr * ab) * inv; g0 = (axg * b2 - bxg * ab) * inv; b0 = (axb * b2 - bxb * ab) * inv;
            r1 = (bxr * a2 - axr * ab) * inv; g1 = (bxg * a2 - axg * ab) * inv; b1 = (bxb * a2 - axb * ab) * inv;
            return true;
        }

        private static void WriteColor(byte[] dst, int o, ushort c0, ushort c1, uint idx)
        {
            dst[o + 0] = (byte)(c0 & 0xFF);
            dst[o + 1] = (byte)(c0 >> 8);
            dst[o + 2] = (byte)(c1 & 0xFF);
            dst[o + 3] = (byte)(c1 >> 8);
            dst[o + 4] = (byte)(idx & 0xFF);
            dst[o + 5] = (byte)((idx >> 8) & 0xFF);
            dst[o + 6] = (byte)((idx >> 16) & 0xFF);
            dst[o + 7] = (byte)((idx >> 24) & 0xFF);
        }

        // ------------------------------------------------------------------
        // alpha / single channel block (8 bytes) - used by BC3 alpha, BC4, BC5
        // ------------------------------------------------------------------

        private static void EncodeAlphaChannel(byte[] px, int channel, byte[] dst, int o)
        {
            int mn = 255, mx = 0;
            for (int i = 0; i < 16; i++)
            {
                int a = px[i * 4 + channel];
                if (a < mn) mn = a;
                if (a > mx) mx = a;
            }

            dst[o + 0] = (byte)mx;
            dst[o + 1] = (byte)mn;
            ulong bits = 0;
            if (mx != mn)
            {
                // 8-value mode (a0 > a1)
                Span<int> pal = stackalloc int[8];
                pal[0] = mx; pal[1] = mn;
                for (int k = 1; k <= 6; k++) pal[k + 1] = ((7 - k) * mx + k * mn) / 7;
                for (int i = 0; i < 16; i++)
                {
                    int a = px[i * 4 + channel];
                    int best = 0, bd = int.MaxValue;
                    for (int p = 0; p < 8; p++)
                    {
                        int d = Math.Abs(a - pal[p]);
                        if (d < bd) { bd = d; best = p; }
                    }
                    bits |= (ulong)best << (3 * i);
                }
            }
            for (int k = 0; k < 6; k++) dst[o + 2 + k] = (byte)((bits >> (8 * k)) & 0xFF);
        }

        private static void EncodeExplicitAlpha(byte[] px, byte[] dst, int o)
        {
            for (int i = 0; i < 8; i++)
            {
                int a0 = (px[(i * 2) * 4 + 3] * 15 + 127) / 255;
                int a1 = (px[(i * 2 + 1) * 4 + 3] * 15 + 127) / 255;
                dst[o + i] = (byte)(a0 | (a1 << 4));
            }
        }
    }
}
