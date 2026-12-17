using System;
using System.Threading.Tasks;
using CodeWalker.GameFiles;

namespace AjdinOptimizer.Textures
{
    /// <summary>
    /// Measurements that decide whether a change is invisible:
    /// lossless transcoding, solid colour detection, "fake resolution" detection, quality comparison.
    /// </summary>
    public static class TextureAnalysis
    {
        // ------------------------------------------------------------------
        // DXT5 / DXT3 with fully opaque alpha -> DXT1, bit exact
        // ------------------------------------------------------------------

        /// <summary>True if every alpha value of every mip of a DXT3/DXT5 texture is 255.</summary>
        public static bool AlphaFullyOpaque(Texture t)
        {
            var d = t?.Data?.FullData;
            if (d == null) return false;
            if (t.Format != TextureFormat.D3DFMT_DXT5 && t.Format != TextureFormat.D3DFMT_DXT3) return false;
            int need = TextureTools.ChainSize(t.Format, t.Width, t.Height, Math.Max(1, (int)t.Levels));
            if (d.Length < need) return false;
            int blocks = need / 16;
            Span<int> pal = stackalloc int[8];
            for (int b = 0; b < blocks; b++)
            {
                int o = b * 16;
                if (t.Format == TextureFormat.D3DFMT_DXT3)
                {
                    for (int k = 0; k < 8; k++) if (d[o + k] != 0xFF) return false;
                    continue;
                }
                int a0 = d[o], a1 = d[o + 1];
                pal[0] = a0; pal[1] = a1;
                if (a0 > a1) { for (int k = 1; k <= 6; k++) pal[k + 1] = ((7 - k) * a0 + k * a1) / 7; }
                else { for (int k = 1; k <= 4; k++) pal[k + 1] = ((5 - k) * a0 + k * a1) / 5; pal[6] = 0; pal[7] = 255; }
                ulong bits = 0;
                for (int k = 0; k < 6; k++) bits |= (ulong)d[o + 2 + k] << (8 * k);
                for (int i = 0; i < 16; i++)
                {
                    int idx = (int)((bits >> (3 * i)) & 7);
                    if (pal[idx] != 255) return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Converts an opaque DXT5/DXT3 texture to DXT1 by copying the colour blocks.
        /// BC2/BC3 colour blocks are always 4-colour; in BC1 c0 &lt;= c1 would mean 3-colour mode,
        /// so such blocks get their endpoints swapped and indices remapped - decoded colours stay identical.
        /// Halves the memory with zero quality change.
        /// </summary>
        public static bool TryTranscodeToDxt1(Texture t)
        {
            if (!AlphaFullyOpaque(t)) return false;
            var d = t.Data.FullData;
            int need = TextureTools.ChainSize(t.Format, t.Width, t.Height, Math.Max(1, (int)t.Levels));
            int blocks = need / 16;
            var nd = new byte[blocks * 8];
            for (int b = 0; b < blocks; b++)
            {
                int si = b * 16 + 8, di = b * 8;
                ushort c0 = (ushort)(d[si] | (d[si + 1] << 8));
                ushort c1 = (ushort)(d[si + 2] | (d[si + 3] << 8));
                uint idx = (uint)(d[si + 4] | (d[si + 5] << 8) | (d[si + 6] << 16) | (d[si + 7] << 24));
                if (c0 < c1)
                {
                    var tmp = c0; c0 = c1; c1 = tmp;
                    idx ^= 0x55555555u; // 0<->1, 2<->3 for every 2-bit index
                }
                else if (c0 == c1)
                {
                    // every BC3 palette entry equals c0; in BC1 (3-colour mode) index 0 is still c0 and opaque
                    idx = 0;
                }
                nd[di] = (byte)c0; nd[di + 1] = (byte)(c0 >> 8);
                nd[di + 2] = (byte)c1; nd[di + 3] = (byte)(c1 >> 8);
                nd[di + 4] = (byte)idx; nd[di + 5] = (byte)(idx >> 8); nd[di + 6] = (byte)(idx >> 16); nd[di + 7] = (byte)(idx >> 24);
            }
            t.Format = TextureFormat.D3DFMT_DXT1;
            t.Data.FullData = nd;
            t.Stride = TextureTools.ComputeStride(t.Format, t.Width, t.Height);
            return true;
        }

        // ------------------------------------------------------------------
        // solid colour
        // ------------------------------------------------------------------

        public static bool IsSolid(byte[] bgra, int tolerance, out byte b, out byte g, out byte r, out byte a)
        {
            b = g = r = a = 0;
            if (bgra == null || bgra.Length < 4) return false;
            int minB = 255, minG = 255, minR = 255, minA = 255, maxB = 0, maxG = 0, maxR = 0, maxA = 0;
            long sb = 0, sg = 0, sr = 0, sa = 0;
            int n = bgra.Length / 4;
            for (int i = 0; i < bgra.Length; i += 4)
            {
                int B = bgra[i], G = bgra[i + 1], R = bgra[i + 2], A = bgra[i + 3];
                if (B < minB) minB = B; if (B > maxB) maxB = B;
                if (G < minG) minG = G; if (G > maxG) maxG = G;
                if (R < minR) minR = R; if (R > maxR) maxR = R;
                if (A < minA) minA = A; if (A > maxA) maxA = A;
                if (maxB - minB > tolerance || maxG - minG > tolerance || maxR - minR > tolerance || maxA - minA > tolerance) return false;
                sb += B; sg += G; sr += R; sa += A;
            }
            // keep exact values when the texture is exactly constant (DXT colours stay 565-exact)
            if (maxB == minB && maxG == minG && maxR == minR && maxA == minA)
            {
                b = (byte)minB; g = (byte)minG; r = (byte)minR; a = (byte)minA;
            }
            else
            {
                b = (byte)(sb / n); g = (byte)(sg / n); r = (byte)(sr / n); a = (byte)(sa / n);
            }
            return true;
        }

        // ------------------------------------------------------------------
        // quality comparison
        // ------------------------------------------------------------------

        public struct Quality
        {
            public double PsnrRgb;       // whole image
            public double PsnrAlpha;
            public double WorstTilesRgb; // PSNR of the 1% worst 8x8 tiles
            public bool Valid;
        }

        private static double ToDb(double mse) => mse <= 1e-9 ? 99.0 : 10.0 * Math.Log10(255.0 * 255.0 / mse);

        public static Quality Compare(byte[] a, byte[] b, int w, int h)
        {
            var q = new Quality();
            if (a == null || b == null || a.Length != b.Length || a.Length < w * h * 4) return q;
            int tw = (w + 7) / 8, th = (h + 7) / 8;
            var tileMse = new double[tw * th];
            double seRgb = 0, seA = 0;
            object lk = new object();
            Parallel.For(0, th, ty =>
            {
                double localRgb = 0, localA = 0;
                for (int tx = 0; tx < tw; tx++)
                {
                    double tse = 0; int tn = 0;
                    for (int y = ty * 8; y < Math.Min(h, ty * 8 + 8); y++)
                    {
                        for (int x = tx * 8; x < Math.Min(w, tx * 8 + 8); x++)
                        {
                            int i = (y * w + x) * 4;
                            double d0 = a[i] - b[i], d1 = a[i + 1] - b[i + 1], d2 = a[i + 2] - b[i + 2], d3 = a[i + 3] - b[i + 3];
                            double e = (d0 * d0 + d1 * d1 + d2 * d2) / 3.0;
                            tse += e; tn++;
                            localA += d3 * d3;
                        }
                    }
                    localRgb += tse;
                    tileMse[ty * tw + tx] = tn > 0 ? tse / tn : 0;
                }
                lock (lk) { seRgb += localRgb; seA += localA; }
            });
            int n = w * h;
            q.PsnrRgb = ToDb(seRgb / n);
            q.PsnrAlpha = ToDb(seA / n);
            Array.Sort(tileMse);
            int worst = Math.Max(1, tileMse.Length / 100);
            double m = 0;
            for (int i = tileMse.Length - worst; i < tileMse.Length; i++) m += tileMse[i];
            q.WorstTilesRgb = ToDb(m / worst);
            q.Valid = true;
            return q;
        }

        /// <summary>
        /// How many times the texture can be halved without visible loss: the halved version, scaled back up the way
        /// the GPU does it, must match the original (catches upscaled "fake 4K" and blurry / low detail textures).
        /// </summary>
        public static int DetailFreeHalvings(byte[] px, int w, int h, int minSize, int maxHalvings,
            double minPsnr, double minWorstTiles)
        {
            int k = 0;
            int cw = w, ch = h;
            var cur = px;
            while (k < maxHalvings)
            {
                int nw = cw / 2, nh = ch / 2;
                if (Math.Max(nw, nh) < minSize || Math.Min(nw, nh) < 8) break;
                var down = ImageOps.Resize(cur, cw, ch, nw, nh);
                var up = ImageOps.Resize(down, nw, nh, w, h);
                var q = Compare(px, up, w, h);
                if (!q.Valid || q.PsnrRgb < minPsnr || q.WorstTilesRgb < minWorstTiles || q.PsnrAlpha < minPsnr) break;
                cur = down; cw = nw; ch = nh; k++;
            }
            return k;
        }

        // ------------------------------------------------------------------
        // normal maps
        // ------------------------------------------------------------------

        /// <summary>Averaging normals in mipmaps makes them shorter (flatter, darker shading at distance). Re-normalize.</summary>
        public static void RenormalizeNormals(byte[] bgra)
        {
            for (int i = 0; i < bgra.Length; i += 4)
            {
                double x = bgra[i + 2] / 127.5 - 1.0, y = bgra[i + 1] / 127.5 - 1.0, z = bgra[i] / 127.5 - 1.0;
                double len = Math.Sqrt(x * x + y * y + z * z);
                if (len < 1e-4) continue;
                x /= len; y /= len; z /= len;
                bgra[i + 2] = (byte)Math.Clamp((int)Math.Round((x + 1.0) * 127.5), 0, 255);
                bgra[i + 1] = (byte)Math.Clamp((int)Math.Round((y + 1.0) * 127.5), 0, 255);
                bgra[i] = (byte)Math.Clamp((int)Math.Round((z + 1.0) * 127.5), 0, 255);
            }
        }

        /// <summary>A real normal map: average vector is about unit length and points mostly up (+Z).</summary>
        public static bool LooksLikeNormalMap(byte[] bgra)
        {
            if (bgra == null || bgra.Length < 16) return false;
            double sum = 0, zs = 0; int n = 0;
            for (int i = 0; i < bgra.Length; i += 4 * 7)
            {
                double x = bgra[i + 2] / 127.5 - 1.0, y = bgra[i + 1] / 127.5 - 1.0, z = bgra[i] / 127.5 - 1.0;
                sum += Math.Sqrt(x * x + y * y + z * z);
                zs += z; n++;
            }
            if (n == 0) return false;
            double avgLen = sum / n, avgZ = zs / n;
            return avgLen > 0.8 && avgLen < 1.2 && avgZ > 0.5;
        }
    }
}
