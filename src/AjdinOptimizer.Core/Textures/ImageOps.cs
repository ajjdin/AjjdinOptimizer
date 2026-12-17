using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace AjdinOptimizer.Textures
{
    /// <summary>BGRA8 image helpers: high quality resampling and mip chains.</summary>
    public static class ImageOps
    {
        public static bool IsPow2(int v) => v > 0 && (v & (v - 1)) == 0;

        /// <summary>Nearest power of two in log2 space (1000 -> 1024, 700 -> 512, 760 -> 1024).</summary>
        public static int NearestPow2(int v)
        {
            if (v <= 1) return 1;
            int lo = 1;
            while (lo * 2 <= v) lo *= 2;
            int hi = lo * 2;
            // compare ratios (log distance)
            return (v / (double)lo) <= (hi / (double)v) ? lo : hi;
        }

        /// <summary>
        /// Resize with alpha-weighted area averaging when shrinking (no halos on cut-out textures)
        /// and bilinear filtering when enlarging.
        /// </summary>
        public static byte[] Resize(byte[] src, int sw, int sh, int dw, int dh)
        {
            if (sw == dw && sh == dh) return (byte[])src.Clone();
            var dst = new byte[dw * dh * 4];
            double sx = (double)sw / dw;
            double sy = (double)sh / dh;

            if (sx >= 1.0 && sy >= 1.0)
            {
                Parallel.For(0, dh, y =>
                {
                    double y0 = y * sy, y1 = (y + 1) * sy;
                    int iy0 = (int)Math.Floor(y0), iy1 = Math.Min(sh, (int)Math.Ceiling(y1));
                    for (int x = 0; x < dw; x++)
                    {
                        double x0 = x * sx, x1 = (x + 1) * sx;
                        int ix0 = (int)Math.Floor(x0), ix1 = Math.Min(sw, (int)Math.Ceiling(x1));
                        double ar = 0, ag = 0, ab = 0, aa = 0, wsum = 0, awsum = 0;
                        for (int yy = iy0; yy < iy1; yy++)
                        {
                            double wy = Math.Min(yy + 1, y1) - Math.Max(yy, y0);
                            if (wy <= 0) continue;
                            int row = yy * sw;
                            for (int xx = ix0; xx < ix1; xx++)
                            {
                                double wx = Math.Min(xx + 1, x1) - Math.Max(xx, x0);
                                if (wx <= 0) continue;
                                double w = wx * wy;
                                int si = (row + xx) * 4;
                                double a = src[si + 3];
                                double wa = w * (a + 1.0); // +1 so fully transparent areas keep some colour
                                ab += src[si + 0] * wa;
                                ag += src[si + 1] * wa;
                                ar += src[si + 2] * wa;
                                aa += a * w;
                                wsum += w;
                                awsum += wa;
                            }
                        }
                        int di = (y * dw + x) * 4;
                        if (awsum > 0)
                        {
                            dst[di + 0] = ToByte(ab / awsum);
                            dst[di + 1] = ToByte(ag / awsum);
                            dst[di + 2] = ToByte(ar / awsum);
                        }
                        dst[di + 3] = wsum > 0 ? ToByte(aa / wsum) : (byte)255;
                    }
                });
                return dst;
            }

            // bilinear (enlarging on at least one axis)
            Parallel.For(0, dh, y =>
            {
                double fy = (y + 0.5) * sy - 0.5;
                int y0 = Math.Clamp((int)Math.Floor(fy), 0, sh - 1);
                int y1 = Math.Min(y0 + 1, sh - 1);
                double ty = Math.Clamp(fy - y0, 0, 1);
                for (int x = 0; x < dw; x++)
                {
                    double fx = (x + 0.5) * sx - 0.5;
                    int x0 = Math.Clamp((int)Math.Floor(fx), 0, sw - 1);
                    int x1 = Math.Min(x0 + 1, sw - 1);
                    double tx = Math.Clamp(fx - x0, 0, 1);
                    int di = (y * dw + x) * 4;
                    for (int c = 0; c < 4; c++)
                    {
                        double v00 = src[(y0 * sw + x0) * 4 + c];
                        double v10 = src[(y0 * sw + x1) * 4 + c];
                        double v01 = src[(y1 * sw + x0) * 4 + c];
                        double v11 = src[(y1 * sw + x1) * 4 + c];
                        double v = (v00 * (1 - tx) + v10 * tx) * (1 - ty) + (v01 * (1 - tx) + v11 * tx) * ty;
                        dst[di + c] = ToByte(v);
                    }
                }
            });
            return dst;
        }

        private static byte ToByte(double v)
        {
            int i = (int)Math.Round(v);
            return (byte)(i < 0 ? 0 : (i > 255 ? 255 : i));
        }

        /// <summary>Number of mip levels down to 4x4 blocks (GTA style: smallest side >= 4).</summary>
        public static int MipCount(int w, int h, bool blockCompressed)
        {
            int levels = 1;
            int minSide = blockCompressed ? 4 : 1;
            while (true)
            {
                int nw = Math.Max(1, w >> 1), nh = Math.Max(1, h >> 1);
                if (nw < minSide || nh < minSide) break;
                if (nw == w && nh == h) break;
                w = nw; h = nh; levels++;
                if (levels >= 13) break;
            }
            return levels;
        }

        /// <summary>
        /// Builds a mip chain (level 0 = input) by successive 2x box filtering.
        /// preserveCoverage: for alpha-tested (cut-out) textures every mip gets its alpha scaled so the
        /// share of visible pixels (alpha >= alphaRef) stays the same as on level 0 - otherwise lace,
        /// fences, hair cards and foliage get thinner and disappear in the distance.
        /// </summary>
        public static List<(byte[] px, int w, int h)> BuildMips(byte[] top, int w, int h, int levels, bool preserveCoverage = false, int alphaRef = 128, bool renormalize = false)
        {
            var list = new List<(byte[] px, int w, int h)> { (top, w, h) };
            double target = preserveCoverage ? Coverage(top, 1.0, alphaRef) : 0;
            var cur = top; int cw = w, ch = h;   // cur = unscaled level, used as filter source for the next one
            for (int l = 1; l < levels; l++)
            {
                int nw = Math.Max(1, cw >> 1), nh = Math.Max(1, ch >> 1);
                cur = Resize(cur, cw, ch, nw, nh);
                if (renormalize) TextureAnalysis.RenormalizeNormals(cur);
                cw = nw; ch = nh;
                list.Add((preserveCoverage && target > 0 ? ScaleAlphaToCoverage(cur, target, alphaRef) : cur, cw, ch));
            }
            return list;
        }

        public static double Coverage(byte[] bgra, double scale, int alphaRef)
        {
            int n = bgra.Length / 4, c = 0;
            for (int i = 3; i < bgra.Length; i += 4)
            {
                if (Math.Min(255.0, bgra[i] * scale) >= alphaRef) c++;
            }
            return n == 0 ? 0 : (double)c / n;
        }

        private static byte[] ScaleAlphaToCoverage(byte[] src, double target, int alphaRef)
        {
            double lo = 0, hi = 16;
            for (int it = 0; it < 14; it++)
            {
                double mid = (lo + hi) * 0.5;
                if (Coverage(src, mid, alphaRef) < target) lo = mid; else hi = mid;
            }
            double sc = hi;
            if (Math.Abs(sc - 1.0) < 1e-3) return src;
            var dst = (byte[])src.Clone();
            for (int i = 3; i < dst.Length; i += 4)
            {
                dst[i] = (byte)Math.Min(255, (int)Math.Round(dst[i] * sc));
            }
            return dst;
        }

        /// <summary>
        /// Alpha-tested (cut-out) texture: some fully transparent pixels and few half-transparent ones
        /// (anti-aliased edges allowed). Soft decals / glass / shadows are not cut-out.
        /// </summary>
        public static bool IsCutout(byte[] bgra)
        {
            int n = bgra.Length / 4, transparent = 0, mid = 0;
            for (int i = 3; i < bgra.Length; i += 4)
            {
                byte a = bgra[i];
                if (a < 128) transparent++;
                if (a >= 16 && a <= 239) mid++;
            }
            if (n == 0) return false;
            return transparent >= n * 0.01 && mid <= n * 0.15;
        }

        public enum AlphaKind { Opaque, OneBit, Smooth }

        public static AlphaKind AnalyzeAlpha(byte[] bgra)
        {
            bool any = false, smooth = false;
            for (int i = 3; i < bgra.Length; i += 4)
            {
                byte a = bgra[i];
                if (a != 255)
                {
                    any = true;
                    if (a > 8 && a < 247) { smooth = true; break; }
                }
            }
            if (!any) return AlphaKind.Opaque;
            return smooth ? AlphaKind.Smooth : AlphaKind.OneBit;
        }
    }
}
