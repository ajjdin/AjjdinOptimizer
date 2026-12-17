using System;
using System.Collections.Generic;

namespace AjdinOptimizer.Geometry
{
    /// <summary>
    /// Quadric error metric (Garland-Heckbert) mesh simplifier using half-edge collapses
    /// onto existing vertices ("subset" simplification). Because no new vertices are
    /// created, every kept vertex keeps its original bytes: UVs, normals, tangents,
    /// colours, bone weights - so any GTA vertex layout is supported.
    ///
    /// Safety rules (no holes, no UV stretching, no flipped faces):
    ///  - vertices are welded by position; a position may own several "wedges"
    ///    (same position, different UV/normal = texture seam)
    ///  - interior vertices may collapse to any neighbour
    ///  - border vertices only slide along a straight border (or are locked)
    ///  - seam vertices only slide along their seam, each wedge to its matching wedge
    ///  - complex / non-manifold vertices are locked
    ///  - link condition + normal flip test on every collapse
    ///  - optional wedge compatibility callback (used for bone weights)
    /// </summary>
    public sealed class MeshSimplifier
    {
        public sealed class Options
        {
            public int TargetTriangles;
            public int MinTriangles = 4;
            /// <summary>Maximum allowed (average) distance error in model units. 0 = unlimited.</summary>
            public double MaxError = 0;
            public bool LockBorders = false;
            /// <summary>cos of max angle for sliding along a border (0.985 ~ 10 degrees).</summary>
            public double BorderStraightCos = 0.985;
            public double FlipCos = 0.2;
            public double WeldEpsilon = 1e-5;
        }

        public sealed class Result
        {
            public int[] Indices;        // new triangle list (indices into the new vertex list)
            public int[] VertexRemap;    // new vertex index -> original vertex index
            public int Triangles;
            public double Error;
        }

        private enum Kind : byte { Interior, Border, Seam, Locked }

        private struct Entry { public int U, V, VerU, VerV; }

        // mesh data
        private double[] gp;          // group positions xyz
        private int[] group;          // vertex -> group
        private int[] tri;            // triangle wedges
        private bool[] triAlive;
        private List<int>[] gtris;    // group -> triangles (may contain dead ones)
        private double[] Q;           // 10 per group
        private double[] W;           // area weight per group
        private Kind[] kind;
        private bool[] gAlive;
        private int[] version;
        private int triCount;
        private Options opt;
        private Func<int, int, bool> wedgeOk;

        public static Result Simplify(float[] positions, int vertexCount, int[] indices, Options options, Func<int, int, bool> wedgeCompatible = null)
        {
            var s = new MeshSimplifier();
            return s.Run(positions, vertexCount, indices, options, wedgeCompatible);
        }

        private Result Run(float[] positions, int vertexCount, int[] indices, Options options, Func<int, int, bool> wedgeCompatible)
        {
            opt = options;
            wedgeOk = wedgeCompatible;
            int tcount = indices.Length / 3;

            // ---------- weld by position ----------
            group = new int[vertexCount];
            var map = new Dictionary<(long, long, long), int>(vertexCount);
            var gpl = new List<double>(vertexCount * 3);
            double inv = 1.0 / Math.Max(1e-9, opt.WeldEpsilon);
            for (int v = 0; v < vertexCount; v++)
            {
                double x = positions[v * 3], y = positions[v * 3 + 1], z = positions[v * 3 + 2];
                var key = ((long)Math.Round(x * inv), (long)Math.Round(y * inv), (long)Math.Round(z * inv));
                if (!map.TryGetValue(key, out int g))
                {
                    g = gpl.Count / 3;
                    map[key] = g;
                    gpl.Add(x); gpl.Add(y); gpl.Add(z);
                }
                group[v] = g;
            }
            gp = gpl.ToArray();
            int gcount = gp.Length / 3;

            // ---------- triangles ----------
            tri = new int[tcount * 3];
            triAlive = new bool[tcount];
            gtris = new List<int>[gcount];
            for (int g = 0; g < gcount; g++) gtris[g] = new List<int>(6);
            triCount = 0;
            for (int t = 0; t < tcount; t++)
            {
                int a = indices[t * 3], b = indices[t * 3 + 1], c = indices[t * 3 + 2];
                tri[t * 3] = a; tri[t * 3 + 1] = b; tri[t * 3 + 2] = c;
                if (a >= vertexCount || b >= vertexCount || c >= vertexCount) continue;
                int ga = group[a], gb = group[b], gc = group[c];
                if (ga == gb || gb == gc || ga == gc) continue; // degenerate, drop
                triAlive[t] = true;
                triCount++;
                gtris[ga].Add(t); gtris[gb].Add(t); gtris[gc].Add(t);
            }

            int target = Math.Max(opt.MinTriangles, opt.TargetTriangles);
            gAlive = new bool[gcount];
            version = new int[gcount];
            for (int g = 0; g < gcount; g++) gAlive[g] = gtris[g].Count > 0;

            if (triCount <= target)
            {
                return BuildResult(0);
            }

            // ---------- classify ----------
            kind = new Kind[gcount];
            for (int g = 0; g < gcount; g++)
            {
                if (!gAlive[g]) { kind[g] = Kind.Locked; continue; }
                kind[g] = Classify(g);
            }

            // ---------- quadrics ----------
            Q = new double[gcount * 10];
            W = new double[gcount];
            for (int t = 0; t < tcount; t++)
            {
                if (!triAlive[t]) continue;
                int ga = group[tri[t * 3]], gb = group[tri[t * 3 + 1]], gc = group[tri[t * 3 + 2]];
                Normal(ga, gb, gc, out double nx, out double ny, out double nz, out double len);
                if (len < 1e-14) continue;
                nx /= len; ny /= len; nz /= len;
                double d = -(nx * gp[ga * 3] + ny * gp[ga * 3 + 1] + nz * gp[ga * 3 + 2]);
                double area = len * 0.5;
                AddPlane(ga, nx, ny, nz, d, area); AddPlane(gb, nx, ny, nz, d, area); AddPlane(gc, nx, ny, nz, d, area);
                W[ga] += area; W[gb] += area; W[gc] += area;

                // border constraint planes keep the silhouette of open edges
                AddBorderPlane(ga, gb, nx, ny, nz);
                AddBorderPlane(gb, gc, nx, ny, nz);
                AddBorderPlane(gc, ga, nx, ny, nz);
            }

            // ---------- initial candidates ----------
            var heap = new PriorityQueue<Entry, double>();
            for (int g = 0; g < gcount; g++)
            {
                if (!gAlive[g] || kind[g] == Kind.Locked) continue;
                foreach (int n in Neighbours(g)) PushCandidate(heap, g, n);
            }

            double maxErr2 = opt.MaxError > 0 ? opt.MaxError * opt.MaxError : double.MaxValue;
            double worst = 0;
            var tmpMap = new Dictionary<int, int>();

            while (triCount > target && heap.TryDequeue(out Entry e, out double cost))
            {
                if (!gAlive[e.U] || !gAlive[e.V]) continue;
                if (version[e.U] != e.VerU || version[e.V] != e.VerV) continue;
                if (cost > maxErr2) break;
                if (!TryCollapse(e.U, e.V, tmpMap)) continue;
                if (cost > worst) worst = cost;

                // refresh neighbourhood
                int v = e.V;
                if (gtris[v].Count > 24) gtris[v].RemoveAll(t => !triAlive[t]);
                foreach (int n in Neighbours(v))
                {
                    PushCandidate(heap, v, n);
                    PushCandidate(heap, n, v);
                }
            }

            return BuildResult(Math.Sqrt(worst));
        }

        // ------------------------------------------------------------------

        private void Normal(int ga, int gb, int gc, out double nx, out double ny, out double nz, out double len)
        {
            double ax = gp[gb * 3] - gp[ga * 3], ay = gp[gb * 3 + 1] - gp[ga * 3 + 1], az = gp[gb * 3 + 2] - gp[ga * 3 + 2];
            double bx = gp[gc * 3] - gp[ga * 3], by = gp[gc * 3 + 1] - gp[ga * 3 + 1], bz = gp[gc * 3 + 2] - gp[ga * 3 + 2];
            nx = ay * bz - az * by; ny = az * bx - ax * bz; nz = ax * by - ay * bx;
            len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
        }

        private void AddPlane(int g, double a, double b, double c, double d, double w)
        {
            int o = g * 10;
            Q[o + 0] += w * a * a; Q[o + 1] += w * a * b; Q[o + 2] += w * a * c; Q[o + 3] += w * a * d;
            Q[o + 4] += w * b * b; Q[o + 5] += w * b * c; Q[o + 6] += w * b * d;
            Q[o + 7] += w * c * c; Q[o + 8] += w * c * d;
            Q[o + 9] += w * d * d;
        }

        private void AddBorderPlane(int ga, int gb, double nx, double ny, double nz)
        {
            if (CountEdgeTris(ga, gb) != 1) return;
            double ex = gp[gb * 3] - gp[ga * 3], ey = gp[gb * 3 + 1] - gp[ga * 3 + 1], ez = gp[gb * 3 + 2] - gp[ga * 3 + 2];
            double len2 = ex * ex + ey * ey + ez * ez;
            if (len2 < 1e-14) return;
            // plane containing the edge, perpendicular to the face
            double mx = ey * nz - ez * ny, my = ez * nx - ex * nz, mz = ex * ny - ey * nx;
            double ml = Math.Sqrt(mx * mx + my * my + mz * mz);
            if (ml < 1e-14) return;
            mx /= ml; my /= ml; mz /= ml;
            double d = -(mx * gp[ga * 3] + my * gp[ga * 3 + 1] + mz * gp[ga * 3 + 2]);
            double w = len2 * 8.0;
            AddPlane(ga, mx, my, mz, d, w);
            AddPlane(gb, mx, my, mz, d, w);
        }

        private double Evaluate(int u, int v)
        {
            int ou = u * 10, ov = v * 10;
            double x = gp[v * 3], y = gp[v * 3 + 1], z = gp[v * 3 + 2];
            double a2 = Q[ou] + Q[ov], ab = Q[ou + 1] + Q[ov + 1], ac = Q[ou + 2] + Q[ov + 2], ad = Q[ou + 3] + Q[ov + 3];
            double b2 = Q[ou + 4] + Q[ov + 4], bc = Q[ou + 5] + Q[ov + 5], bd = Q[ou + 6] + Q[ov + 6];
            double c2 = Q[ou + 7] + Q[ov + 7], cd = Q[ou + 8] + Q[ov + 8], d2 = Q[ou + 9] + Q[ov + 9];
            double e = a2 * x * x + 2 * ab * x * y + 2 * ac * x * z + 2 * ad * x
                     + b2 * y * y + 2 * bc * y * z + 2 * bd * y
                     + c2 * z * z + 2 * cd * z + d2;
            double w = W[u] + W[v];
            if (w < 1e-14) w = 1e-14;
            return Math.Max(0, e / w);
        }

        private IEnumerable<int> Neighbours(int g)
        {
            var seen = new HashSet<int>();
            foreach (int t in gtris[g])
            {
                if (!triAlive[t]) continue;
                for (int k = 0; k < 3; k++)
                {
                    int x = group[tri[t * 3 + k]];
                    if (x != g && seen.Add(x)) yield return x;
                }
            }
        }

        private bool TriHas(int t, int g)
        {
            return group[tri[t * 3]] == g || group[tri[t * 3 + 1]] == g || group[tri[t * 3 + 2]] == g;
        }

        private int CountEdgeTris(int u, int v)
        {
            int c = 0;
            foreach (int t in gtris[u]) if (triAlive[t] && TriHas(t, v)) c++;
            return c;
        }

        private int WedgeIn(int t, int g)
        {
            for (int k = 0; k < 3; k++) { int w = tri[t * 3 + k]; if (group[w] == g) return w; }
            return -1;
        }

        private enum EdgeKind { None, Interior, Border, Seam, Complex }

        private EdgeKind GetEdgeKind(int u, int v)
        {
            int c = 0; int wu0 = -1, wv0 = -1; bool seam = false;
            foreach (int t in gtris[u])
            {
                if (!triAlive[t] || !TriHas(t, v)) continue;
                int wu = WedgeIn(t, u), wv = WedgeIn(t, v);
                if (c == 0) { wu0 = wu; wv0 = wv; }
                else if (wu != wu0 || wv != wv0) seam = true;
                c++;
            }
            if (c == 0) return EdgeKind.None;
            if (c == 1) return EdgeKind.Border;
            if (c > 2) return EdgeKind.Complex;
            return seam ? EdgeKind.Seam : EdgeKind.Interior;
        }

        private Kind Classify(int g)
        {
            var wedges = new HashSet<int>();
            int border = 0, seam = 0;
            foreach (int t in gtris[g]) if (triAlive[t]) wedges.Add(WedgeIn(t, g));
            foreach (int n in Neighbours(g))
            {
                switch (GetEdgeKind(g, n))
                {
                    case EdgeKind.Border: border++; break;
                    case EdgeKind.Seam: seam++; break;
                    case EdgeKind.Complex: return Kind.Locked;
                }
            }
            if (border > 0)
            {
                if (opt.LockBorders) return Kind.Locked;
                return (border == 2 && seam == 0 && wedges.Count == 1) ? Kind.Border : Kind.Locked;
            }
            if (wedges.Count > 1)
            {
                return (seam == 2 && wedges.Count == 2) ? Kind.Seam : Kind.Locked;
            }
            return Kind.Interior;
        }

        private bool RuleAllows(int u, int v)
        {
            if (kind[u] == Kind.Locked) return false;
            var ek = GetEdgeKind(u, v);
            switch (kind[u])
            {
                case Kind.Interior:
                    return ek == EdgeKind.Interior || ek == EdgeKind.Seam;
                case Kind.Border:
                    if (ek != EdgeKind.Border) return false;
                    if (kind[v] != Kind.Border && kind[v] != Kind.Locked) return false;
                    return BorderIsStraight(u);
                case Kind.Seam:
                    if (ek != EdgeKind.Seam) return false;
                    return kind[v] == Kind.Seam || kind[v] == Kind.Locked;
            }
            return false;
        }

        private bool BorderIsStraight(int u)
        {
            int a = -1, b = -1;
            foreach (int n in Neighbours(u))
            {
                if (GetEdgeKind(u, n) != EdgeKind.Border) continue;
                if (a < 0) a = n; else if (b < 0) b = n; else return false;
            }
            if (a < 0 || b < 0) return false;
            double ux = gp[u * 3], uy = gp[u * 3 + 1], uz = gp[u * 3 + 2];
            double ax = ux - gp[a * 3], ay = uy - gp[a * 3 + 1], az = uz - gp[a * 3 + 2];
            double bx = gp[b * 3] - ux, by = gp[b * 3 + 1] - uy, bz = gp[b * 3 + 2] - uz;
            double la = Math.Sqrt(ax * ax + ay * ay + az * az), lb = Math.Sqrt(bx * bx + by * by + bz * bz);
            if (la < 1e-12 || lb < 1e-12) return true;
            double cos = (ax * bx + ay * by + az * bz) / (la * lb);
            return cos >= opt.BorderStraightCos;
        }

        private void PushCandidate(PriorityQueue<Entry, double> heap, int u, int v)
        {
            if (!gAlive[u] || !gAlive[v] || kind[u] == Kind.Locked) return;
            if (!RuleAllows(u, v)) return;
            double c = Evaluate(u, v);
            heap.Enqueue(new Entry { U = u, V = v, VerU = version[u], VerV = version[v] }, c);
        }

        private bool TryCollapse(int u, int v, Dictionary<int, int> wedgeMap)
        {
            if (!RuleAllows(u, v)) return false;

            // wedge mapping from the triangles on the edge
            wedgeMap.Clear();
            int edgeTris = 0;
            foreach (int t in gtris[u])
            {
                if (!triAlive[t] || !TriHas(t, v)) continue;
                edgeTris++;
                int wu = WedgeIn(t, u), wv = WedgeIn(t, v);
                if (wedgeMap.TryGetValue(wu, out int prev))
                {
                    if (prev != wv) return false;
                }
                else wedgeMap[wu] = wv;
            }
            if (edgeTris == 0) return false;

            // every wedge of u must have a target, and be compatible
            foreach (int t in gtris[u])
            {
                if (!triAlive[t]) continue;
                int wu = WedgeIn(t, u);
                if (!wedgeMap.TryGetValue(wu, out int wv)) return false;
                if (wedgeOk != null && !wedgeOk(wu, wv)) return false;
            }

            // link condition: common neighbours == triangles on the edge
            var nu = new HashSet<int>(Neighbours(u));
            int common = 0;
            foreach (int n in Neighbours(v)) if (nu.Contains(n)) common++;
            if (common != edgeTris) return false;

            // flip test
            double vx = gp[v * 3], vy = gp[v * 3 + 1], vz = gp[v * 3 + 2];
            foreach (int t in gtris[u])
            {
                if (!triAlive[t] || TriHas(t, v)) continue;
                int g0 = group[tri[t * 3]], g1 = group[tri[t * 3 + 1]], g2 = group[tri[t * 3 + 2]];
                Normal(g0, g1, g2, out double ox, out double oy, out double oz, out double ol);
                if (ol < 1e-14) continue;
                double[] p = new double[9];
                int[] gs = { g0, g1, g2 };
                for (int k = 0; k < 3; k++)
                {
                    if (gs[k] == u) { p[k * 3] = vx; p[k * 3 + 1] = vy; p[k * 3 + 2] = vz; }
                    else { p[k * 3] = gp[gs[k] * 3]; p[k * 3 + 1] = gp[gs[k] * 3 + 1]; p[k * 3 + 2] = gp[gs[k] * 3 + 2]; }
                }
                double ax = p[3] - p[0], ay = p[4] - p[1], az = p[5] - p[2];
                double bx = p[6] - p[0], by = p[7] - p[1], bz = p[8] - p[2];
                double nx = ay * bz - az * by, ny = az * bx - ax * bz, nz = ax * by - ay * bx;
                double nl = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                if (nl < 1e-14) return false;
                double cos = (ox * nx + oy * ny + oz * nz) / (ol * nl);
                if (cos < opt.FlipCos) return false;
            }

            // ---- commit ----
            foreach (int t in gtris[u])
            {
                if (!triAlive[t]) continue;
                if (TriHas(t, v))
                {
                    triAlive[t] = false;
                    triCount--;
                    continue;
                }
                for (int k = 0; k < 3; k++)
                {
                    int w = tri[t * 3 + k];
                    if (group[w] == u) tri[t * 3 + k] = wedgeMap[w];
                }
                gtris[v].Add(t);
            }
            for (int k = 0; k < 10; k++) Q[v * 10 + k] += Q[u * 10 + k];
            W[v] += W[u];
            gAlive[u] = false;
            gtris[u].Clear();
            version[u]++;
            version[v]++;
            return true;
        }

        private Result BuildResult(double error)
        {
            var newIdx = new Dictionary<int, int>();
            var remap = new List<int>();
            var outIdx = new List<int>(triCount * 3);
            for (int t = 0; t < triAlive.Length; t++)
            {
                if (!triAlive[t]) continue;
                for (int k = 0; k < 3; k++)
                {
                    int w = tri[t * 3 + k];
                    if (!newIdx.TryGetValue(w, out int ni))
                    {
                        ni = remap.Count;
                        newIdx[w] = ni;
                        remap.Add(w);
                    }
                    outIdx.Add(ni);
                }
            }
            return new Result
            {
                Indices = outIdx.ToArray(),
                VertexRemap = remap.ToArray(),
                Triangles = outIdx.Count / 3,
                Error = error
            };
        }
    }
}
