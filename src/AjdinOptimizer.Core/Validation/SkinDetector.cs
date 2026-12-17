using System;
using System.Collections.Generic;
using CodeWalker.GameFiles;

namespace AjdinOptimizer.Validation
{
    public enum SkinVerdict
    {
        NoData,   // could not measure (no geometry / no texture)
        Covered,  // legs covered by fabric (trousers, tracksuit)
        Visible,  // bare legs (shorts, skirt)
        Unsure    // mixed - a human has to look
    }

    public class SkinResult
    {
        public SkinVerdict Verdict;
        public double SkinShare;      // 0..1 share of the lower-leg surface that is skin coloured
        public double ZoneArea;       // m^2 of model surface in the lower-leg zone
        public byte[] Preview;        // BGRA overlay image (texture + zone + skin marks)
        public int PreviewW, PreviewH;
    }

    /// <summary>
    /// Decides whether a lowr (legs) model shows bare legs. Two independent signals:
    ///  1) geometry: the surface in the lower-leg zone (bottom ~40% of the model height, above the ankle)
    ///  2) texture: the colour the texture has exactly where that surface is mapped (skin tone or fabric)
    /// The name/ymt flags are compared afterwards by the validator.
    /// </summary>
    public static class SkinDetector
    {
        public const double VisibleThreshold = 0.55;
        public const double CoveredThreshold = 0.08;

        /// <summary>Skin tone test (HSV). Hue 0-35 deg (red-orange), moderate saturation, not too dark, R &gt;= G &gt;= B.
        /// Khaki / beige fabric (hue ~40 deg+) and grey/black/blue fabrics fall outside.</summary>
        public static bool IsSkin(int r, int g, int b)
        {
            int max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            if (max < 50) return false;                 // too dark to judge
            double v = max / 255.0;
            double s = max == 0 ? 0 : (max - min) / (double)max;
            if (s < 0.12 || s > 0.70) return false;
            if (!(r >= g && g >= b - 5)) return false;
            if (r - b < 20) return false;
            double h;
            double d = max - min;
            if (d < 1) return false;
            if (max == r) h = 60.0 * (((g - b) / d) % 6.0);
            else if (max == g) h = 60.0 * (((b - r) / d) + 2.0);
            else h = 60.0 * (((r - g) / d) + 4.0);
            if (h < 0) h += 360;
            return (h <= 35.0 || h >= 345.0) && v >= 0.2;
        }

        private struct Tri { public double X0, Y0, Z0, X1, Y1, Z1, X2, Y2, Z2; public float U0, V0, U1, V1, U2, V2; }

        private static bool ReadUv(byte[] vb, int o, VertexComponentType type, out float u, out float v)
        {
            u = v = 0;
            switch (type)
            {
                case VertexComponentType.Float2:
                case VertexComponentType.Float3:
                case VertexComponentType.Float4:
                    u = BitConverter.ToSingle(vb, o); v = BitConverter.ToSingle(vb, o + 4); return true;
                case VertexComponentType.Half2:
                case VertexComponentType.Half4:
                    u = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(vb, o));
                    v = (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(vb, o + 2));
                    return true;
                default:
                    return false;
            }
        }

        private static List<Tri> CollectTriangles(DrawableBase d)
        {
            var list = new List<Tri>();
            var models = d?.DrawableModels?.High;
            if (models == null) return list;
            foreach (var m in models)
            {
                if (m?.Geometries == null) continue;
                foreach (var g in m.Geometries)
                {
                    var vd = g?.VertexData ?? g?.VertexBuffer?.Data1;
                    var info = vd?.Info ?? g?.VertexBuffer?.Info;
                    var idx = g?.IndexBuffer?.Indices;
                    if (vd?.VertexBytes == null || info == null || idx == null) continue;
                    int P = (int)VertexSemantics.Position, T = (int)VertexSemantics.TexCoord0;
                    if (((info.Flags >> P) & 1) == 0 || ((info.Flags >> T) & 1) == 0) continue;
                    if (info.GetComponentType(P) != VertexComponentType.Float3) continue;
                    int stride = vd.VertexStride > 0 ? vd.VertexStride : info.Stride;
                    int po = info.GetComponentOffset(P), to = info.GetComponentOffset(T);
                    var tt = info.GetComponentType(T);
                    var vb = vd.VertexBytes;
                    int vc = Math.Min(vd.VertexCount, vb.Length / Math.Max(1, stride));
                    for (int i = 0; i + 2 < idx.Length; i += 3)
                    {
                        int a = idx[i], b = idx[i + 1], c = idx[i + 2];
                        if (a >= vc || b >= vc || c >= vc) continue;
                        var t = new Tri();
                        t.X0 = BitConverter.ToSingle(vb, a * stride + po); t.Y0 = BitConverter.ToSingle(vb, a * stride + po + 4); t.Z0 = BitConverter.ToSingle(vb, a * stride + po + 8);
                        t.X1 = BitConverter.ToSingle(vb, b * stride + po); t.Y1 = BitConverter.ToSingle(vb, b * stride + po + 4); t.Z1 = BitConverter.ToSingle(vb, b * stride + po + 8);
                        t.X2 = BitConverter.ToSingle(vb, c * stride + po); t.Y2 = BitConverter.ToSingle(vb, c * stride + po + 4); t.Z2 = BitConverter.ToSingle(vb, c * stride + po + 8);
                        if (!ReadUv(vb, a * stride + to, tt, out t.U0, out t.V0)) continue;
                        ReadUv(vb, b * stride + to, tt, out t.U1, out t.V1);
                        ReadUv(vb, c * stride + to, tt, out t.U2, out t.V2);
                        list.Add(t);
                    }
                }
            }
            return list;
        }

        private static double Frac(double x) => x - Math.Floor(x);

        /// <summary>Preview: the lower-leg area of the texture keeps its colour where it is skin and turns blue where it is fabric.</summary>
        private static void PaintTriangle(byte[] prev, byte[] tex, int tw, int th, Tri t)
        {
            double cu = Math.Floor((t.U0 + t.U1 + t.U2) / 3.0), cv = Math.Floor((t.V0 + t.V1 + t.V2) / 3.0);
            double x0 = (t.U0 - cu) * tw, y0 = (t.V0 - cv) * th, x1 = (t.U1 - cu) * tw, y1 = (t.V1 - cv) * th, x2 = (t.U2 - cu) * tw, y2 = (t.V2 - cv) * th;
            int minX = Math.Max(0, (int)Math.Floor(Math.Min(x0, Math.Min(x1, x2)))), maxX = Math.Min(tw - 1, (int)Math.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
            int minY = Math.Max(0, (int)Math.Floor(Math.Min(y0, Math.Min(y1, y2)))), maxY = Math.Min(th - 1, (int)Math.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
            if (maxX - minX > tw || maxY - minY > th) return;
            double area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (Math.Abs(area) < 1e-9) return;
            for (int y = minY; y <= maxY; y++)
                for (int x = minX; x <= maxX; x++)
                {
                    double px = x + 0.5, py = y + 0.5;
                    double w0 = ((x1 - px) * (y2 - py) - (x2 - px) * (y1 - py)) / area;
                    double w1 = ((x2 - px) * (y0 - py) - (x0 - px) * (y2 - py)) / area;
                    double w2 = 1 - w0 - w1;
                    if (w0 < -0.01 || w1 < -0.01 || w2 < -0.01) continue;
                    int i = (y * tw + x) * 4;
                    if (IsSkin(tex[i + 2], tex[i + 1], tex[i])) { prev[i] = tex[i]; prev[i + 1] = tex[i + 1]; prev[i + 2] = tex[i + 2]; }
                    else { prev[i] = (byte)Math.Min(255, 120 + tex[i] / 2); prev[i + 1] = (byte)(tex[i + 1] / 3); prev[i + 2] = (byte)(tex[i + 2] / 4); }
                    prev[i + 3] = 255;
                }
        }

        public static SkinResult Analyze(DrawableBase d, byte[] tex, int tw, int th)
        {
            var res = new SkinResult { Verdict = SkinVerdict.NoData };
            if (tex == null || tw <= 0 || th <= 0) return res;
            var tris = CollectTriangles(d);
            if (tris.Count == 0) return res;

            double zmin = double.MaxValue, zmax = double.MinValue;
            foreach (var t in tris)
            {
                zmin = Math.Min(zmin, Math.Min(t.Z0, Math.Min(t.Z1, t.Z2)));
                zmax = Math.Max(zmax, Math.Max(t.Z0, Math.Max(t.Z1, t.Z2)));
            }
            double height = zmax - zmin;
            if (height < 0.3) return res; // not a full legs model (or not in metres)
            double zLow = zmin + 0.04 * height, zHigh = zmin + 0.40 * height;

            // preview = texture with darkened non-zone parts
            var prev = (byte[])tex.Clone();
            for (int i = 0; i < prev.Length; i += 4) { prev[i] = (byte)(prev[i] / 3); prev[i + 1] = (byte)(prev[i + 1] / 3); prev[i + 2] = (byte)(prev[i + 2] / 3); prev[i + 3] = 255; }

            double area = 0, skinArea = 0;
            foreach (var t in tris)
            {
                double cz = (t.Z0 + t.Z1 + t.Z2) / 3.0;
                if (cz < zLow || cz > zHigh) continue;
                double ax = t.X1 - t.X0, ay = t.Y1 - t.Y0, az = t.Z1 - t.Z0, bx = t.X2 - t.X0, by = t.Y2 - t.Y0, bz = t.Z2 - t.Z0;
                double nx = ay * bz - az * by, ny = az * bx - ax * bz, nz = ax * by - ay * bx;
                double a = 0.5 * Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (a <= 0) continue;
                // 7 samples per triangle (vertices, centroid, edge midpoints)
                double[] us = { t.U0, t.U1, t.U2, (t.U0 + t.U1 + t.U2) / 3, (t.U0 + t.U1) / 2, (t.U1 + t.U2) / 2, (t.U2 + t.U0) / 2 };
                double[] vs = { t.V0, t.V1, t.V2, (t.V0 + t.V1 + t.V2) / 3, (t.V0 + t.V1) / 2, (t.V1 + t.V2) / 2, (t.V2 + t.V0) / 2 };
                int skin = 0;
                for (int k = 0; k < us.Length; k++)
                {
                    int px = Math.Clamp((int)(Frac(us[k]) * tw), 0, tw - 1);
                    int py = Math.Clamp((int)(Frac(vs[k]) * th), 0, th - 1);
                    int i = (py * tw + px) * 4;
                    if (IsSkin(tex[i + 2], tex[i + 1], tex[i])) skin++;
                }
                PaintTriangle(prev, tex, tw, th, t);
                area += a;
                skinArea += a * skin / (double)us.Length;
            }
            res.ZoneArea = area;
            res.Preview = prev; res.PreviewW = tw; res.PreviewH = th;
            if (area < 0.01) return res;
            res.SkinShare = skinArea / area;
            res.Verdict = res.SkinShare >= VisibleThreshold ? SkinVerdict.Visible
                        : res.SkinShare <= CoveredThreshold ? SkinVerdict.Covered
                        : SkinVerdict.Unsure;
            return res;
        }
    }
}
